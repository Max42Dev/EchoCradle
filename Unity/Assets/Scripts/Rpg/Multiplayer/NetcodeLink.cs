using System;
using Unity.Collections;
using Unity.Netcode;
using Unity.Netcode.Transports.UTP;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// The line between two games: Unity's Netcode for GameObjects on Unity Transport. It only ever speaks to this
    /// PC; the orchestrators carry it, encrypted, to the other one. That tunnel is a stream, hence WebSockets.
    /// </summary>
    public sealed class NetcodeLink : IGameLink
    {
        private const string Channel = "EchoCradle";
        /// <summary>So long a game may stand still, for example while a big model is loaded. A closed line is noticed at once.</summary>
        private const int SilentMilliseconds = 60000;

        private readonly NetworkManager _manager;
        private readonly bool _hosts;
        private bool _closed, _left;

        public event Action<ulong> Arrived;
        public event Action<ulong> Left;
        public event Action<ulong, byte[]> Received;

        private NetcodeLink(ushort port, bool hosts)
        {
            _hosts = hosts;
            var holder = new GameObject("Multiplayer");
            holder.SetActive(false); // Configured before it wakes up.
            UnityEngine.Object.DontDestroyOnLoad(holder);
            UnityTransport transport = holder.AddComponent<UnityTransport>();
            transport.UseWebSockets = true;
            transport.MaxPayloadSize = GameStream.PieceBytes + 1024;
            transport.MaxPacketQueueSize = 2048; // What comes in while the picture stands still.
            transport.ConnectTimeoutMS = 1000;
            transport.MaxConnectAttempts = 15;
            transport.DisconnectTimeoutMS = SilentMilliseconds;
            transport.SetConnectionData(true, "127.0.0.1", port, "127.0.0.1");
            _manager = holder.AddComponent<NetworkManager>();
            _manager.NetworkConfig = new NetworkConfig { NetworkTransport = transport, EnableSceneManagement = false, ConnectionApproval = false };
            _manager.RunInBackground = true;
            holder.SetActive(true);
            _manager.OnClientConnectedCallback += OnConnected;
            _manager.OnClientDisconnectCallback += OnDisconnected;
            _manager.OnTransportFailure += OnFailure;
        }

        /// <summary>Waits for friends on this port of this PC.</summary>
        public static NetcodeLink Host(ushort port) => Started(new NetcodeLink(port, true));

        /// <summary>Goes to the host's game through this port of this PC.</summary>
        public static NetcodeLink Join(ushort port) => Started(new NetcodeLink(port, false));

        private static NetcodeLink Started(NetcodeLink link)
        {
            if (link._hosts ? link._manager.StartServer() : link._manager.StartClient())
            {
                link._manager.CustomMessagingManager.RegisterNamedMessageHandler(Channel, link.OnMessage);
                return link;
            }
            link.Dispose();
            throw new InvalidOperationException("The connection between the games could not be opened.");
        }

        private void OnConnected(ulong id) => Arrived?.Invoke(_hosts ? id : GameStream.HostNumber);

        private void OnDisconnected(ulong id)
        {
            if (_closed) return;
            Debug.Log($"MULTIPLAYER line closed: {(_hosts ? "friend " + id : "host")}, {_manager.DisconnectReason}");
            if (_hosts) Left?.Invoke(id);
            else LeaveOnce();
        }

        private void OnFailure()
        {
            if (!_closed && !_hosts) LeaveOnce();
        }

        private void LeaveOnce()
        {
            if (_left) return;
            _left = true;
            Left?.Invoke(GameStream.HostNumber);
        }

        private void OnMessage(ulong sender, FastBufferReader reader)
        {
            if (_closed) return;
            var piece = new byte[reader.Length - reader.Position];
            reader.ReadBytesSafe(ref piece, piece.Length);
            Received?.Invoke(_hosts ? sender : GameStream.HostNumber, piece);
        }

        public void Send(ulong other, byte[] piece)
        {
            if (_closed || _left || !_manager.IsListening || !_hosts && !_manager.IsConnectedClient) return;
            using (var writer = new FastBufferWriter(piece.Length, Allocator.Temp))
            {
                writer.WriteBytesSafe(piece);
                _manager.CustomMessagingManager.SendNamedMessage(Channel, _hosts ? other : NetworkManager.ServerClientId, writer,
                    NetworkDelivery.ReliableFragmentedSequenced);
            }
        }

        public void Drop(ulong other)
        {
            if (!_closed && _hosts) _manager.DisconnectClient(other);
        }

        public void Dispose()
        {
            if (_closed) return;
            _closed = true;
            _manager.OnClientConnectedCallback -= OnConnected;
            _manager.OnClientDisconnectCallback -= OnDisconnected;
            _manager.OnTransportFailure -= OnFailure;
            GameObject holder = _manager.gameObject;
            if (!_manager.IsListening)
            {
                UnityEngine.Object.Destroy(holder);
                return;
            }
            // It shuts down at the end of the frame. Destroyed before that, it would use its closed transport and crash.
            _manager.OnClientStopped += _ => UnityEngine.Object.Destroy(holder);
            _manager.OnServerStopped += _ => UnityEngine.Object.Destroy(holder);
            _manager.Shutdown();
        }
    }
}
