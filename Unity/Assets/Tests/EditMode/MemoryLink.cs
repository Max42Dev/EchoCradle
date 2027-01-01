using System;
using System.Collections.Generic;
using EchoCradle.Rpg;

namespace EchoCradle.Tests
{
    /// <summary>Stands in for the network: the host's end, and one end for every friend. What is sent arrives with the next <see cref="Deliver"/>.</summary>
    public sealed class MemoryLink : IGameLink
    {
        private readonly Queue<Action> _onTheWay;
        private readonly Dictionary<ulong, MemoryLink> _others = new Dictionary<ulong, MemoryLink>();
        private readonly ulong _me;
        private ulong _next = 1;

        public event Action<ulong> Arrived;
        public event Action<ulong> Left;
        public event Action<ulong, byte[]> Received;

        /// <summary>Bytes this end sent.</summary>
        public long Sent { get; private set; }

        public MemoryLink() : this(GameStream.HostNumber, new Queue<Action>()) { }

        private MemoryLink(ulong me, Queue<Action> onTheWay) => (_me, _onTheWay) = (me, onTheWay);

        /// <summary>A friend's end; it arrives at the host with the next delivery.</summary>
        public MemoryLink Connect()
        {
            var friend = new MemoryLink(_next++, _onTheWay);
            friend._others[GameStream.HostNumber] = this;
            _others[friend._me] = friend;
            _onTheWay.Enqueue(() => Arrived?.Invoke(friend._me));
            _onTheWay.Enqueue(() => friend.Arrived?.Invoke(GameStream.HostNumber));
            return friend;
        }

        public void Deliver()
        {
            for (int count = _onTheWay.Count; count > 0; count--) _onTheWay.Dequeue()();
        }

        public void Send(ulong other, byte[] piece)
        {
            if (!_others.TryGetValue(other, out MemoryLink to)) return;
            Sent += piece.Length;
            _onTheWay.Enqueue(() => { if (_others.ContainsKey(other)) to.Received?.Invoke(_me, piece); });
        }

        public void Drop(ulong other)
        {
            if (!_others.TryGetValue(other, out MemoryLink to)) return;
            _others.Remove(other);
            to._others.Remove(_me);
            _onTheWay.Enqueue(() => to.Left?.Invoke(_me));
        }

        public void Dispose()
        {
            foreach (ulong other in new List<ulong>(_others.Keys)) Drop(other);
        }
    }
}
