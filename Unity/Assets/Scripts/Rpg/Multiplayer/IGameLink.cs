using System;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// Carries pieces of messages between the game of the host and the games of the friends; they arrive for sure
    /// and in order. Everything happens on the main thread, and nothing arrives while something is sent. For a
    /// friend the host is the only other side, with the number <see cref="GameStream.HostNumber"/>.
    /// </summary>
    public interface IGameLink : IDisposable
    {
        event Action<ulong> Arrived;
        event Action<ulong> Left;
        event Action<ulong, byte[]> Received;

        void Send(ulong other, byte[] piece);

        void Drop(ulong other);
    }
}
