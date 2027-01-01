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
        /// <param name="includeAnimation">Keep the GLB's legacy animation clips (rigged characters).</param>
        public static async Task<GlbTemplate> CreateAsync(byte[] bytes, Transform holder, string name, int maximumBytes,
            bool includeAnimation = false)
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
                await EmbeddedGlbImport.InstantiateAsync(importer, root.transform, holder.gameObject.layer, includeAnimation);
                if (root == null) throw new OperationCanceledException("Template holder was destroyed during import.");
                if (includeAnimation && root.GetComponentInChildren<Animation>(true) == null)
                    throw new InvalidDataException("GLB has no animation clips.");

                Bounds bounds = default;
                bool any = false;
                int triangles = 0;
                Matrix4x4 toRoot = root.transform.worldToLocalMatrix;
                var meshes = new System.Collections.Generic.List<(Mesh mesh, Matrix4x4 toWorld)>();
                foreach (MeshFilter filter in root.GetComponentsInChildren<MeshFilter>(true))
                    meshes.Add((filter.sharedMesh, filter.transform.localToWorldMatrix));
                // Rigged characters: skinned vertices are drawn through bone * bind pose, not the
                // renderer's own transform. The template is in rest pose, so bone 0 gives that matrix.
                foreach (SkinnedMeshRenderer skinned in root.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                {
                    Mesh mesh = skinned.sharedMesh;
                    bool bound = mesh != null && skinned.bones.Length > 0 && skinned.bones[0] != null &&
                                 mesh.bindposes.Length > 0;
                    meshes.Add((mesh, bound ? skinned.bones[0].localToWorldMatrix * mesh.bindposes[0]
                        : skinned.transform.localToWorldMatrix));
                }
                foreach ((Mesh mesh, Matrix4x4 toWorld) in meshes)
                {
                    if (mesh == null) continue;
                    for (int s = 0; s < mesh.subMeshCount; s++) triangles += (int)(mesh.GetIndexCount(s) / 3);
                    Matrix4x4 m = toRoot * toWorld;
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

        /// <summary>The meshes of a static model with their materials and their place in the model.</summary>
        public System.Collections.Generic.List<(Mesh Mesh, Material[] Materials, Matrix4x4 Place)> Parts()
        {
            if (_root == null) throw new ObjectDisposedException(nameof(GlbTemplate));
            var parts = new System.Collections.Generic.List<(Mesh, Material[], Matrix4x4)>();
            Matrix4x4 toRoot = _root.transform.worldToLocalMatrix;
            foreach (MeshFilter filter in _root.GetComponentsInChildren<MeshFilter>(true))
                if (filter.sharedMesh != null && filter.TryGetComponent(out MeshRenderer renderer))
                    parts.Add((filter.sharedMesh, renderer.sharedMaterials, toRoot * filter.transform.localToWorldMatrix));
            return parts;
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
