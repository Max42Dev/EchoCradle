using System;
using System.Collections.Generic;
using System.IO;

namespace EchoCradle.Rpg
{
    /// <summary>A file on its way to another PC: every part begins with the hash and the size of the whole file.</summary>
    public static class FileParts
    {
        public const int HeadBytes = 36;
        private const int PartBytes = 48 * 1024;

        /// <summary>The parts of a file, read while they are sent.</summary>
        public static IEnumerator<byte[]> Of(string path, string sha256)
        {
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, PartBytes))
            {
                int left = checked((int)file.Length);
                byte[] head = Head(sha256, left);
                while (left > 0)
                {
                    var part = new byte[HeadBytes + Math.Min(PartBytes, left)];
                    Buffer.BlockCopy(head, 0, part, 0, HeadBytes);
                    int at = HeadBytes;
                    while (at < part.Length)
                    {
                        int count = file.Read(part, at, part.Length - at);
                        if (count == 0) throw new EndOfStreamException(path);
                        at += count;
                    }
                    left -= part.Length - HeadBytes;
                    yield return part;
                }
            }
        }

        private static byte[] Head(string sha256, int size)
        {
            var head = new byte[HeadBytes];
            for (int i = 0; i < 32; i++) head[i] = Convert.ToByte(sha256.Substring(2 * i, 2), 16);
            Buffer.BlockCopy(BitConverter.GetBytes(size), 0, head, 32, 4);
            return head;
        }

        public static (string sha256, int size) ReadHead(byte[] part)
        {
            if (part.Length <= HeadBytes) throw new InvalidDataException("A part of a file is empty.");
            return (BitConverter.ToString(part, 0, 32).Replace("-", "").ToLowerInvariant(), BitConverter.ToInt32(part, 32));
        }
    }
}
