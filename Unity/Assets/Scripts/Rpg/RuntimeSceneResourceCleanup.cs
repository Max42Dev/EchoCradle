using System.Collections.Generic;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// Owns procedural Texture2D and Material instances created for a scene root so
    /// destroying the scene root deterministically frees all native GPU resources.
    /// </summary>
    public sealed class RuntimeSceneResourceCleanup : MonoBehaviour
    {
        private readonly List<Object> _owned = new List<Object>();

        public T Track<T>(T asset) where T : Object
        {
            if (asset != null) _owned.Add(asset);
            return asset;
        }

        private void OnDestroy()
        {
            for (int i = _owned.Count - 1; i >= 0; i--)
            {
                Object obj = _owned[i];
                if (obj == null) continue;
                if (Application.isPlaying) Destroy(obj);
                else DestroyImmediate(obj);
            }
            _owned.Clear();
        }
    }
}
