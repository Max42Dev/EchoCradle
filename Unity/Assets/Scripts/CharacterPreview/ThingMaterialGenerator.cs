using GLTFast;
using GLTFast.Materials;
using GLTFast.Schema;
using UnityEngine;
using Material = UnityEngine.Material;

namespace EchoCradle.CharacterPreview
{
    /// <summary>Gives every imported model the game's own material: the maps of the file on the shader "EchoCradle/Thing".</summary>
    public sealed class ThingMaterialGenerator : MaterialGenerator
    {
        private const string ShaderName = "EchoCradle/Thing";

        protected override Material GenerateDefaultMaterial(bool pointsSupport = false) => new Material(Shader.Find(ShaderName)) { name = "Thing" };

        public override Material GenerateMaterial(MaterialBase source, IGltfReadable gltf, bool pointsSupport = false)
        {
            Material material = GenerateDefaultMaterial();
            material.name = string.IsNullOrEmpty(source.name) ? "Thing" : source.name;
            if (source.PbrMetallicRoughness != null)
            {
                material.SetColor("_Color", source.PbrMetallicRoughness.BaseColor.gamma);
                material.SetFloat("_Roughness", source.PbrMetallicRoughness.roughnessFactor);
                material.SetFloat("_Metal", source.PbrMetallicRoughness.metallicFactor);
                Picture(material, "_MainTex", source.PbrMetallicRoughness.BaseColorTexture, gltf);
                Picture(material, "_Surface", source.PbrMetallicRoughness.MetallicRoughnessTexture, gltf);
            }
            Picture(material, "_GlowTex", source.EmissiveTexture, gltf);
            Color glow = source.Emissive.gamma;
            material.SetColor("_GlowColor", new Color(glow.r, glow.g, glow.b, 1f));
            return material;
        }

        private static void Picture(Material material, string property, TextureInfoBase info, IGltfReadable gltf)
        {
            if (info == null || info.index < 0) return;
            Texture2D texture = gltf.GetTexture(info.index);
            if (texture != null) material.SetTexture(property, texture);
        }
    }
}
