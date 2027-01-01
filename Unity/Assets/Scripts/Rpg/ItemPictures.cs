using System;
using System.Collections.Generic;
using EchoCradle.CharacterPreview;
using UnityEngine;
using UnityEngine.Rendering;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// Photos of generated models for the bag, and the slowly turning model of the chosen item. The graphics card
    /// draws them directly, without a camera and without the lights of the world. Every photo is made once and kept
    /// until <see cref="Dispose"/>. Main thread only.
    /// </summary>
    public sealed class ItemPictures : IDisposable
    {
        private const int PixelsPerSquare = 96, TurningPixels = 320, Samples = 4;
        private const float Margin = 0.07f;

        private static readonly int ToPhoto = Shader.PropertyToID("_ToPhoto"), ToClip = Shader.PropertyToID("_ToClip");
        private static readonly int[] Maps = { Shader.PropertyToID("_MainTex"), Shader.PropertyToID("_Surface"), Shader.PropertyToID("_GlowTex") };
        private static readonly int[] Colors = { Shader.PropertyToID("_Color"), Shader.PropertyToID("_GlowColor") };
        private static readonly int[] Numbers = { Shader.PropertyToID("_Roughness"), Shader.PropertyToID("_Metal") };

        private struct Piece
        {
            public Mesh Mesh;
            public int Part;
            public Matrix4x4 Place;
            public MaterialPropertyBlock Look;
        }

        private readonly Dictionary<(string, ItemSize), RenderTexture> _photos = new Dictionary<(string, ItemSize), RenderTexture>();
        private readonly Material _material = new Material(Shader.Find("Hidden/EchoCradle/ItemPhoto")) { hideFlags = HideFlags.HideAndDontSave };
        private readonly CommandBuffer _commands = new CommandBuffer { name = "Item photo" };
        private readonly List<Piece> _turningPieces = new List<Piece>();
        private GlbTemplate _turningModel;
        private RenderTexture _turning;

        public int PhotosMade { get; private set; }

        /// <summary>The photo of a model for an item of this size, lying as it lies when not turned; null while it is not made.</summary>
        public Texture Photo(string appearanceKey, ItemSize size) =>
            _photos.TryGetValue((appearanceKey, size), out RenderTexture photo) && photo.IsCreated() ? photo : null;

        /// <summary>Makes the photo. About a millisecond; make at most one per frame.</summary>
        public void Take(string appearanceKey, ItemSize size, GlbTemplate model)
        {
            (int width, int height) = ItemMeasures.Squares(size);
            var pieces = new List<Piece>();
            Collect(model, pieces);
            Quaternion pose = Pose(model.LocalBounds.size, width, height);
            Bounds seen = Seen(pieces, model.LocalBounds, pose);
            if (!_photos.TryGetValue((appearanceKey, size), out RenderTexture photo) || photo == null)
                _photos[(appearanceKey, size)] = photo = Target(width * PixelsPerSquare, height * PixelsPerSquare, 0, 1);
            if (!photo.IsCreated())
            {
                photo.useMipMap = true; // Shown at less than half its size.
                photo.filterMode = FilterMode.Trilinear;
            }
            RenderTexture raw = Target(photo.width, photo.height, 24, Samples);
            RenderTexture before = RenderTexture.active;
            try
            {
                float half = Mathf.Max(seen.extents.y, seen.extents.x * height / width) * (1f + 2f * Margin);
                Draw(raw, pieces, Matrix4x4.Translate(-seen.center) * Matrix4x4.Rotate(pose), half * width / height, half, seen.extents.magnitude + 0.1f);
                Graphics.Blit(raw, photo, _material, 1);
                PhotosMade++;
            }
            finally
            {
                RenderTexture.active = before;
                Free(raw);
            }
        }

        /// <summary>Draws the model turned by this angle and returns the picture. The same picture is used every time.</summary>
        public Texture Turning(GlbTemplate model, float degrees)
        {
            if (model != _turningModel)
            {
                Collect(model, _turningPieces);
                _turningModel = model;
            }
            if (_turning == null) _turning = Target(TurningPixels, TurningPixels, 24, Samples);
            Bounds bounds = model.LocalBounds;
            // The whole model stays inside at every angle.
            float round = new Vector2(bounds.extents.x, bounds.extents.z).magnitude;
            float half = Mathf.Max(round, bounds.extents.y * 0.95f + round * 0.3f) * (1f + Margin);
            RenderTexture before = RenderTexture.active;
            Draw(_turning, _turningPieces, Matrix4x4.Rotate(Quaternion.Euler(-17f, 0f, 0f) * Quaternion.Euler(0f, degrees, 0f)) * Matrix4x4.Translate(-bounds.center),
                half, half, bounds.extents.magnitude + 0.1f);
            RenderTexture.active = before;
            return _turning;
        }

        /// <summary>
        /// How the model lies in the photo: its long side along the long side of its squares, a long thing in a
        /// square field from corner to corner, and always a little from the side and from above.
        /// </summary>
        public static Quaternion Pose(Vector3 size, int width, int height)
        {
            // First the longest side upright and the thinnest towards the camera...
            Quaternion stand = Quaternion.identity;
            if (size.x > size.y * 1.15f && size.x >= size.z) stand = Quaternion.Euler(0f, 0f, -90f); // Its upper side looks at us, not its bottom.
            else if (size.z > size.y * 1.15f && size.z > size.x) stand = Quaternion.Euler(90f, 0f, 0f);
            float longest = Mathf.Max(size.x, Mathf.Max(size.y, size.z));
            float second = size.x + size.y + size.z - longest - Mathf.Min(size.x, Mathf.Min(size.y, size.z));
            bool thin = longest > second * 2f;
            // ...but only thin things, and things in long fields, may lie otherwise than they stand in the world.
            if (!thin && width == height) return Quaternion.Euler(-20f, 0f, 0f) * Quaternion.Euler(0f, 180f - 28f, 0f);
            if (!thin && height > width && size.y >= longest * 0.6f) return Quaternion.Euler(-16f, 0f, 0f) * Quaternion.Euler(0f, 180f - 28f, 0f);
            float lean = width == height ? -45f : width > height ? -90f : 0f;
            return Quaternion.Euler(0f, 0f, lean) * Quaternion.Euler(0f, 180f - 25f, 0f) * stand;
        }

        private static Bounds Seen(List<Piece> pieces, Bounds model, Quaternion pose)
        {
            var seen = new Bounds();
            bool any = false;
            void Add(Vector3 p)
            {
                if (any) seen.Encapsulate(p);
                else seen = new Bounds(p, Vector3.zero);
                any = true;
            }
            foreach (Piece piece in pieces)
            {
                if (!piece.Mesh.isReadable) { any = false; break; }
                if (piece.Part > 0) continue; // All parts share the corners of the mesh.
                Matrix4x4 place = Matrix4x4.Rotate(pose) * piece.Place;
                foreach (Vector3 corner in piece.Mesh.vertices) Add(place.MultiplyPoint3x4(corner));
            }
            return any ? seen : SceneAssetFit.RotatedAabb(model, pose);
        }

        private static void Collect(GlbTemplate model, List<Piece> pieces)
        {
            pieces.Clear();
            foreach ((Mesh mesh, Material[] materials, Matrix4x4 place) in model.Parts())
                for (int part = 0; part < mesh.subMeshCount; part++)
                {
                    var look = new MaterialPropertyBlock();
                    Material from = materials.Length == 0 ? null : materials[Mathf.Min(part, materials.Length - 1)];
                    if (from != null)
                    {
                        foreach (int map in Maps)
                            if (from.HasProperty(map) && from.GetTexture(map) != null) look.SetTexture(map, from.GetTexture(map));
                        foreach (int color in Colors)
                            look.SetColor(color, from.HasProperty(color) ? from.GetColor(color) : Color.black);
                        foreach (int number in Numbers)
                            look.SetFloat(number, from.HasProperty(number) ? from.GetFloat(number) : 0.5f);
                    }
                    else look.SetColor(Colors[0], Color.gray);
                    pieces.Add(new Piece { Mesh = mesh, Part = part, Place = place, Look = look });
                }
        }

        private void Draw(RenderTexture target, List<Piece> pieces, Matrix4x4 place, float halfWidth, float halfHeight, float depth)
        {
            // The camera stands at -depth and looks along +z.
            Matrix4x4 view = Matrix4x4.Scale(new Vector3(1f, 1f, -1f)) * Matrix4x4.Translate(new Vector3(0f, 0f, depth));
            Matrix4x4 clip = GL.GetGPUProjectionMatrix(Matrix4x4.Ortho(-halfWidth, halfWidth, -halfHeight, halfHeight, 0f, 2f * depth), true) * view;
            _commands.Clear();
            _commands.SetRenderTarget(target);
            _commands.ClearRenderTarget(true, true, Color.clear);
            for (int i = 0; i < pieces.Count; i++)
            {
                Piece piece = pieces[i];
                piece.Look.SetMatrix(ToPhoto, place * piece.Place);
                piece.Look.SetMatrix(ToClip, clip);
                _commands.DrawMesh(piece.Mesh, Matrix4x4.identity, _material, piece.Part, 0, piece.Look);
            }
            Graphics.ExecuteCommandBuffer(_commands);
        }

        private static RenderTexture Target(int width, int height, int depth, int samples) =>
            new RenderTexture(width, height, depth, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB)
            {
                antiAliasing = samples, hideFlags = HideFlags.HideAndDontSave, wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear
            };

        private static void Free(UnityEngine.Object thing)
        {
            if (thing == null) return;
            if (thing is RenderTexture texture) texture.Release();
            if (Application.isPlaying) UnityEngine.Object.Destroy(thing);
            else UnityEngine.Object.DestroyImmediate(thing);
        }

        public void Dispose()
        {
            foreach (RenderTexture photo in _photos.Values) Free(photo);
            _photos.Clear();
            Free(_turning);
            Free(_material);
            _turning = null;
            _turningModel = null;
            _turningPieces.Clear();
            _commands.Dispose();
        }
    }
}
