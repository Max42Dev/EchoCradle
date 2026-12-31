using System;
using System.IO;
using System.Threading.Tasks;
using GLTFast;
using GLTFast.Materials;
using UnityEngine;

namespace EchoCradle.CharacterPreview
{
    /// <summary>
    /// Shared glTFast import for self-contained GLB 2.0 bytes (materials: <see cref="ThingMaterialGenerator"/>).
    /// External file/network resources are refused. Call on Unity's main thread and
    /// do not mutate the bytes until the returned task settles. The caller owns the
    /// returned <see cref="GltfImport"/>: it owns every imported mesh, material and
    /// texture, and <see cref="GltfImport.Dispose"/> destroys them.
    /// </summary>
    public static class EmbeddedGlbImport
    {
        /// <summary>Container check only (magic, version 2, declared length).</summary>
        public static void ValidateContainer(byte[] bytes, int maximumBytes)
        {
            if (bytes == null) throw new ArgumentNullException(nameof(bytes));
            if (bytes.Length == 0 || bytes.Length > maximumBytes)
                throw new InvalidDataException("GLB byte count is empty or exceeds its limit.");
            if (bytes.Length < 20 || bytes[0] != 0x67 || bytes[1] != 0x6c ||
                bytes[2] != 0x54 || bytes[3] != 0x46 || ReadUInt32(bytes, 4) != 2 ||
                ReadUInt32(bytes, 8) != (uint)bytes.Length)
                throw new InvalidDataException("A complete GLB 2.0 file is required.");
        }

        /// <summary>
        /// Loads (but does not instantiate) the GLB. Cancellation is deliberately not
        /// passed into glTFast: its native job stages must settle before disposal. On
        /// failure the importer is disposed and an exception is thrown.
        /// </summary>
        public static async Task<GltfImport> LoadAsync(byte[] bytes)
        {
            var importer = new GltfImport(
                downloadProvider: new EmbeddedOnlyDownloadProvider(),
                materialGenerator: new ThingMaterialGenerator());
            var settings = new ImportSettings
            {
                AnimationMethod = AnimationMethod.Legacy,
                NodeNameMethod = NameImportMethod.OriginalUnique
            };
            bool ok = false;
            try
            {
#pragma warning disable CS0618 // LoadGltfBinary(byte[]) is the 6.20 binary entry point used since 0110.
                bool loaded = await importer.LoadGltfBinary(bytes, importSettings: settings);
#pragma warning restore CS0618
                if (!loaded) throw new InvalidDataException("glTFast could not load the GLB.");
                ok = true;
                return importer;
            }
            finally
            {
                if (!ok) importer.Dispose();
            }
        }

        /// <summary>
        /// Instantiates the main scene under <paramref name="parent"/> with meshes only
        /// (plus legacy animation when requested). No colliders, cameras or lights are
        /// created. Throws when instantiation fails or yields no renderer.
        /// </summary>
        public static async Task<GameObjectInstantiator> InstantiateAsync(GltfImport importer, Transform parent,
            int layer, bool includeAnimation)
        {
            if (importer == null) throw new ArgumentNullException(nameof(importer));
            if (parent == null) throw new ArgumentNullException(nameof(parent));
            var instantiator = new GameObjectInstantiator(importer, parent,
                settings: new InstantiationSettings
                {
                    Layer = layer,
                    Mask = includeAnimation ? ComponentType.Mesh | ComponentType.Animation : ComponentType.Mesh,
                    SkinUpdateWhenOffscreen = true
                });
            bool instantiated = await importer.InstantiateMainSceneAsync(instantiator);
            if (!instantiated) throw new InvalidDataException("glTFast could not instantiate the GLB main scene.");
            if (parent.GetComponentsInChildren<Renderer>(true).Length == 0)
                throw new InvalidDataException("GLB main scene contains no renderable meshes.");
            return instantiator;
        }

        private static uint ReadUInt32(byte[] bytes, int offset)
        {
            return (uint)(bytes[offset] | bytes[offset + 1] << 8 |
                bytes[offset + 2] << 16 | bytes[offset + 3] << 24);
        }
    }
}
