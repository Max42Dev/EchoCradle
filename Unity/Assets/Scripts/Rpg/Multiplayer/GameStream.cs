using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using Newtonsoft.Json;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// Messages to and from one other game. Big ones are cut into pieces, and only so much is on its way at once
    /// that a slow line stays free for what is urgent. Files (3D models) go when nothing else waits. Main thread only.
    /// </summary>
    public sealed class GameStream
    {
        public const int PieceBytes = 16 * 1024;
        /// <summary>The number of the host in every <see cref="IGameLink"/>.</summary>
        public const ulong HostNumber = 0;
        /// <summary>This much may be on its way before the other side confirmed it.</summary>
        private const int Window = 192 * 1024;
        /// <summary>Written in one frame, so that sending a whole world does not stop the picture.</summary>
        private const int FrameBytes = 96 * 1024;
        private const int WorthPacking = 600;
        /// <summary>No message is bigger than this; who sends more is not our game.</summary>
        private const int MostBytes = 64 * 1024 * 1024;

        private enum Piece : byte { Last, More, Loose, Confirmation }

        private static readonly Encoding Utf8 = new UTF8Encoding(false);
        private static readonly JsonSerializer Json = JsonSerializer.Create(new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore });

        private readonly IGameLink _link;
        private readonly ulong _other;
        private readonly Action<GameMessage, byte[]> _received;
        private readonly Queue<(GameMessage kind, object body)> _waiting = new Queue<(GameMessage, object)>();
        private readonly Queue<IEnumerator<byte[]>> _files = new Queue<IEnumerator<byte[]>>();
        private MemoryStream _growing;
        private int _onTheWay, _unconfirmed;

        /// <param name="received">Gets every whole message.</param>
        public GameStream(IGameLink link, ulong other, Action<GameMessage, byte[]> received)
        {
            _link = link;
            _other = other;
            _received = received;
        }

        /// <summary>Arrives for sure, in this order. The body must not change any more.</summary>
        public void Send(GameMessage kind, object body = null) => _waiting.Enqueue((kind, body));

        /// <summary>A file in parts, each a message of the kind <see cref="GameMessage.FilePart"/>.</summary>
        public void SendFile(IEnumerator<byte[]> parts) => _files.Enqueue(parts);

        /// <summary>At once, before everything that waits; small.</summary>
        public void SendLoose(GameMessage kind, byte[] body)
        {
            var piece = new byte[body.Length + 2];
            piece[0] = (byte)Piece.Loose;
            piece[1] = (byte)kind;
            Buffer.BlockCopy(body, 0, piece, 2, body.Length);
            _link.Send(_other, piece);
        }

        /// <summary>Call every frame: sends what waits, as far as the line is free.</summary>
        public void Pump()
        {
            int written = 0;
            while (_onTheWay < Window && written < FrameBytes)
            {
                if (_waiting.Count > 0)
                {
                    (GameMessage kind, object body) = _waiting.Dequeue();
                    byte[] message = Write(kind, body, out int size);
                    written += size;
                    SendPieces(message);
                }
                else if (_files.Count > 0)
                {
                    if (_files.Peek().MoveNext())
                    {
                        byte[] message = Raw(GameMessage.FilePart, _files.Peek().Current);
                        written += message.Length;
                        SendPieces(message);
                    }
                    else _files.Dequeue().Dispose();
                }
                else return;
            }
        }

        /// <summary>The other side is gone.</summary>
        public void Close()
        {
            _waiting.Clear();
            while (_files.Count > 0) _files.Dequeue().Dispose();
        }

        private void SendPieces(byte[] message)
        {
            for (int at = 0; at < message.Length; at += PieceBytes - 1)
            {
                int length = Math.Min(PieceBytes - 1, message.Length - at);
                var piece = new byte[length + 1];
                piece[0] = (byte)(at + length < message.Length ? Piece.More : Piece.Last);
                Buffer.BlockCopy(message, at, piece, 1, length);
                _onTheWay += piece.Length;
                _link.Send(_other, piece);
            }
        }

        /// <summary>A piece came in from the other side.</summary>
        public void Take(byte[] piece)
        {
            if (piece.Length < 2) return;
            switch ((Piece)piece[0])
            {
                case Piece.Loose:
                    _received((GameMessage)piece[1], Part(piece, 2));
                    return;
                case Piece.Confirmation:
                    if (piece.Length == 5) _onTheWay = Math.Max(0, _onTheWay - BitConverter.ToInt32(piece, 1));
                    return;
            }
            _unconfirmed += piece.Length;
            if (_unconfirmed >= Window / 6)
            {
                var confirmation = new byte[5];
                confirmation[0] = (byte)Piece.Confirmation;
                Buffer.BlockCopy(BitConverter.GetBytes(_unconfirmed), 0, confirmation, 1, 4);
                _unconfirmed = 0;
                _link.Send(_other, confirmation);
            }
            bool last = piece[0] == (byte)Piece.Last;
            if (last && _growing == null)
            {
                Open(piece, 1);
                return;
            }
            _growing ??= new MemoryStream();
            if (_growing.Length + piece.Length > MostBytes) throw new InvalidDataException("A message is too big.");
            _growing.Write(piece, 1, piece.Length - 1);
            if (!last) return;
            byte[] whole = _growing.ToArray();
            _growing = null;
            Open(whole, 0);
        }

        private void Open(byte[] message, int at)
        {
            if (message.Length < at + 2) return;
            var kind = (GameMessage)message[at];
            byte[] body = message[at + 1] == 0 ? Part(message, at + 2) : Unpack(message, at + 2);
            _received(kind, body);
        }

        private static byte[] Part(byte[] bytes, int from)
        {
            var part = new byte[bytes.Length - from];
            Buffer.BlockCopy(bytes, from, part, 0, part.Length);
            return part;
        }

        private static byte[] Raw(GameMessage kind, byte[] body)
        {
            var message = new byte[body.Length + 2];
            message[0] = (byte)kind;
            Buffer.BlockCopy(body, 0, message, 2, body.Length);
            return message;
        }

        private static byte[] Write(GameMessage kind, object body, out int size)
        {
            byte[] bytes;
            using (var buffer = new MemoryStream())
            {
                using (var writer = new StreamWriter(buffer, Utf8, 4096, leaveOpen: true)) Json.Serialize(writer, body);
                bytes = buffer.ToArray();
            }
            size = bytes.Length;
            if (bytes.Length < WorthPacking) return Raw(kind, bytes);
            using (var packed = new MemoryStream())
            {
                packed.WriteByte((byte)kind);
                packed.WriteByte(1);
                using (var zip = new GZipStream(packed, CompressionLevel.Fastest, leaveOpen: true)) zip.Write(bytes, 0, bytes.Length);
                return packed.ToArray();
            }
        }

        private static byte[] Unpack(byte[] message, int from)
        {
            using (var zip = new GZipStream(new MemoryStream(message, from, message.Length - from), CompressionMode.Decompress))
            using (var all = new MemoryStream())
            {
                var buffer = new byte[16 * 1024];
                int count;
                while ((count = zip.Read(buffer, 0, buffer.Length)) > 0)
                {
                    all.Write(buffer, 0, count);
                    if (all.Length > MostBytes) throw new InvalidDataException("A message is too big.");
                }
                return all.ToArray();
            }
        }

        public static T Read<T>(byte[] body) where T : class
        {
            using (var reader = new JsonTextReader(new StreamReader(new MemoryStream(body), Utf8)))
                return Json.Deserialize<T>(reader) ?? throw new InvalidDataException("An empty " + typeof(T).Name + " arrived.");
        }
    }
}
