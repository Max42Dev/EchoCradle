using System.IO;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>Local transform for a generated visual under an entity root (root pivot = ground centre).</summary>
    public struct SceneAssetPlacement
    {
        public float Scale;
        public Vector3 LocalPosition;
        public Quaternion LocalRotation;
        /// <summary>Axis-aligned bounds of the placed visual in root space (collider/label sizing).</summary>
        public Bounds FittedBounds;
    }

    /// <summary>
    /// Uniform fit of a generated model into an entity's footprint box. Objects fit inside
    /// the box; characters fit the box height (width capped so wide creatures stay near
    /// their footprint). After rotation the base sits on y = 0, centred on X/Z.
    /// </summary>
    public static class SceneAssetFit
    {
        /// <summary>Characters may be up to this many box footprints wide.</summary>
        public const float CharacterWidthAllowance = 2f;

        /// <param name="boxSize">Target extents in root space.</param>
        /// <param name="modelBounds">Model bounds in its own root space.</param>
        /// <param name="rotation">Rotation applied to the model (e.g. yaw 180 = front toward a camera on -Z).</param>
        public static SceneAssetPlacement Compute(Vector3 boxSize, Bounds modelBounds, AppearanceKind kind, Quaternion rotation)
        {
            Vector3 size = modelBounds.size;
            if (!Finite(size) || !Finite(modelBounds.center) || size.x <= 1e-4f || size.y <= 1e-4f || size.z <= 1e-4f)
                throw new InvalidDataException("Model has empty or non-finite bounds.");
            if (!Finite(boxSize) || boxSize.x <= 0f || boxSize.y <= 0f || boxSize.z <= 0f)
                throw new InvalidDataException("Box has empty or non-finite size.");

            Bounds rotated = RotatedAabb(modelBounds, rotation);
            Vector3 r = rotated.size;
            float scale;
            if (kind == AppearanceKind.Character)
            {
                scale = boxSize.y / r.y;
                float widthCap = CharacterWidthAllowance * Mathf.Max(boxSize.x, boxSize.z) / Mathf.Max(r.x, r.z);
                scale = Mathf.Min(scale, widthCap);
            }
            else
            {
                scale = Mathf.Min(boxSize.x / r.x, Mathf.Min(boxSize.y / r.y, boxSize.z / r.z));
            }

            Vector3 offset = new Vector3(-rotated.center.x * scale, -rotated.min.y * scale, -rotated.center.z * scale);
            return new SceneAssetPlacement
            {
                Scale = scale,
                LocalRotation = rotation,
                LocalPosition = offset,
                FittedBounds = new Bounds(new Vector3(0f, r.y * scale * 0.5f, 0f), r * scale)
            };
        }

        public static Bounds RotatedAabb(Bounds b, Quaternion rotation)
        {
            Vector3 c = b.center, e = b.extents;
            Bounds result = default;
            for (int i = 0; i < 8; i++)
            {
                Vector3 corner = c + new Vector3((i & 1) == 0 ? -e.x : e.x, (i & 2) == 0 ? -e.y : e.y, (i & 4) == 0 ? -e.z : e.z);
                Vector3 p = rotation * corner;
                if (i == 0) result = new Bounds(p, Vector3.zero);
                else result.Encapsulate(p);
            }
            return result;
        }

        private static bool Finite(Vector3 v) =>
            !float.IsNaN(v.x) && !float.IsInfinity(v.x) && !float.IsNaN(v.y) && !float.IsInfinity(v.y) &&
            !float.IsNaN(v.z) && !float.IsInfinity(v.z);
    }
}
