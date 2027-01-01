using System;
using System.Threading;
using System.Threading.Tasks;

namespace EchoCradle.Rpg
{
    /// <summary>Where the host's game gets the 3D models a friend asks for.</summary>
    public interface IModelSource
    {
        /// <summary>
        /// Calls <paramref name="found"/> once for every key as soon as its model is finished, on the caller's
        /// context; models that are missing are made first.
        /// </summary>
        Task FindAsync(string playerId, ModelWish wish, Action<ModelOffer> found, CancellationToken token);

        /// <summary>The stored file with this hash, or null.</summary>
        string FileOf(string sha256);
    }
}
