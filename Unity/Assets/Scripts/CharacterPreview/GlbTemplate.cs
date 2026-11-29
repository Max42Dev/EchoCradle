using System;
using System.IO;
using System.Threading.Tasks;
using GLTFast;
using UnityEngine;
using UnityEngine.Rendering;

namespace EchoCradle.CharacterPreview
{
    /// <summary>
    /// One decoded static GLB kept as a template under an inactive holder. <see cref="Spawn"/>
    /// clones it synchronously; clones share the imported meshes, materials and textures,
    /// which this object owns. Dispose only after every clone is gone (or being destroyed
    /// this frame). Main thread only.
    /// </summary>
    public sealed class GlbTemplate : IDisposable
    {
        private GltfImport _importer;
        private GameObject _root;

        public Bounds LocalBounds { get; }
        public int TriangleCount { get; }
        public bool IsDisposed => _root == null;

        private GlbTemplate(GltfImport importer, GameObject root, Bounds bounds, int triangles)
        {
            _importer = importer;
            _root = root;
            LocalBounds = bounds;
            TriangleCount = triangles;
        }

        /// <param name="holder">Inactive transform at the origin that parents templates.</param>
        public static async Task<GlbTemplate> CreateAsync(byte[] bytes, Transform holder, string name, int maximumBytes)
        {
            if (holder == null) throw new ArgumentNullException(nameof(holder));
            EmbeddedGlbImport.ValidateContainer(bytes, maximumBytes);
            GltfImport importer = null;
            GameObject root = null;
            try
            {
                root = new GameObject(name);
                root.transform.SetParent(holder, false);
                importer = await EmbeddedGlbImport.LoadAsync(bytes);
                if (root == null) throw new OperationCanceledException("Template holder was destroyed during import.");
                await EmbeddedGlbImport.InstantiateAsync(importer, root.transform, holder.gameObject.layer, includeAnimation: false);
                if (root == null) throw new OperationCanceledException("Template holder was destroyed during import.");

                Bounds bounds = default;
                bool any = false;
                int triangles = 0;
                Matrix4x4 toRoot = root.transform.worldToLocalMatrix;
                foreach (MeshFilter filter in root.GetComponentsInChildren<MeshFilter>(true))
                {
                    Mesh mesh = filter.sharedMesh;
                    if (mesh == null) continue;
                    for (int s = 0; s < mesh.subMeshCount; s++) triangles += (int)(mesh.GetIndexCount(s) / 3);
                    Matrix4x4 m = toRoot * filter.transform.localToWorldMatrix;
                    Bounds b = mesh.bounds;
                    Vector3 c = b.center, e = b.extents;
                    for (int i = 0; i < 8; i++)
                    {
                        Vector3 corner = c + new Vector3((i & 1) == 0 ? -e.x : e.x, (i & 2) == 0 ? -e.y : e.y, (i & 4) == 0 ? -e.z : e.z);
                        Vector3 p = m.MultiplyPoint3x4(corner);
                        if (!any) { bounds = new Bounds(p, Vector3.zero); any = true; }
                        else bounds.Encapsulate(p);
                    }
                }
                if (!any) throw new InvalidDataException("GLB contains no mesh filters.");
                Vector3 size = bounds.size;
                if (triangles <= 0 || float.IsNaN(size.x) || float.IsNaN(size.y) || float.IsNaN(size.z) ||
                    float.IsInfinity(size.x) || float.IsInfinity(size.y) || float.IsInfinity(size.z) ||
                    size.x < 1e-3f || size.y < 1e-3f || size.z < 1e-3f)
                    throw new InvalidDataException("GLB mesh is empty, flat or has non-finite bounds.");
                foreach (Renderer renderer in root.GetComponentsInChildren<Renderer>(true))
                {
                    renderer.shadowCastingMode = ShadowCastingMode.On;
                    renderer.receiveShadows = true;
                }
                var template = new GlbTemplate(importer, root, bounds, triangles);
                importer = null;
                root = null;
                return template;
            }
            finally
            {
                if (root != null) UnityEngine.Object.Destroy(root);
                importer?.Dispose();
            }
        }

        public GameObject Spawn(Transform parent)
        {
            if (_root == null) throw new ObjectDisposedException(nameof(GlbTemplate));
            return UnityEngine.Object.Instantiate(_root, parent, false);
        }

        public void Dispose()
        {
            if (_root != null) UnityEngine.Object.Destroy(_root);
            _root = null;
            _importer?.Dispose();
            _importer = null;
        }
    }
}
