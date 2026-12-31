using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using EchoCradle.Rpg;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace EchoCradle.Editor
{
    /// <summary>Creates the render settings of the game (URP) and keeps the project pointed at them.</summary>
    public static class GraphicsSetup
    {
        private const string Folder = "Assets/Settings", PipelinePath = Folder + "/EchoCradle_URP.asset", RendererPath = Folder + "/EchoCradle_Renderer.asset";

        public static void Ensure()
        {
            if (PlayerSettings.colorSpace != ColorSpace.Linear) PlayerSettings.colorSpace = ColorSpace.Linear;
            Directory.CreateDirectory(Folder);
            var renderer = AssetDatabase.LoadAssetAtPath<UniversalRendererData>(RendererPath);
            if (renderer == null)
            {
                renderer = ScriptableObject.CreateInstance<UniversalRendererData>();
                AssetDatabase.CreateAsset(renderer, RendererPath);
                ResourceReloader.ReloadAllNullIn(renderer, UniversalRenderPipelineAsset.packagePath);
            }
            if (renderer.postProcessData == null)
                renderer.postProcessData = AssetDatabase.LoadAssetAtPath<PostProcessData>(UniversalRenderPipelineAsset.packagePath + "/Runtime/Data/PostProcessData.asset");
            renderer.renderingMode = RenderingMode.ForwardPlus;
            // The editor finds this shader by name; a build only has it when the asset points to it.
            Shader screenShadows = Shader.Find("Hidden/Universal Render Pipeline/ScreenSpaceShadows");
            if (screenShadows == null) throw new InvalidOperationException("The shader of the screen space shadows is missing.");
            Set(Feature(renderer, UrpType("ScreenSpaceShadows")), "m_Shader", p => p.objectReferenceValue = screenShadows);
            Feature(renderer, typeof(FadingShadows));
            ScriptableRendererFeature corners = Feature(renderer, typeof(ScreenSpaceAmbientOcclusion));
            Set(corners, "m_Settings.AOMethod", p => p.intValue = 1); // Noise that stands still; the other kind trembles.
            Set(corners, "m_Settings.Intensity", p => p.floatValue = 1.6f);
            Set(corners, "m_Settings.Radius", p => p.floatValue = 0.35f);
            Set(corners, "m_Settings.DirectLightingStrength", p => p.floatValue = 0.2f);
            Set(corners, "m_Settings.Falloff", p => p.floatValue = 80f);
            Feature(renderer, typeof(Mist));
            EditorUtility.SetDirty(renderer);

            var pipeline = AssetDatabase.LoadAssetAtPath<UniversalRenderPipelineAsset>(PipelinePath);
            if (pipeline == null)
            {
                pipeline = UniversalRenderPipelineAsset.Create(renderer);
                AssetDatabase.CreateAsset(pipeline, PipelinePath);
            }
            pipeline.supportsHDR = true;
            pipeline.msaaSampleCount = 4;
            pipeline.supportsCameraDepthTexture = true;
            pipeline.supportsCameraOpaqueTexture = true;
            pipeline.shadowDistance = 150f;
            pipeline.shadowCascadeCount = 4;
            pipeline.mainLightShadowmapResolution = 4096;
            Set(pipeline, "m_SoftShadowsSupported", p => p.boolValue = true);
            Set(pipeline, "m_SoftShadowQuality", p => p.intValue = 2);
            Set(pipeline, "m_Cascade4Split", p => p.vector3Value = new Vector3(0.067f, 0.2f, 0.467f));
            EditorUtility.SetDirty(pipeline);

            GraphicsSettings.defaultRenderPipeline = pipeline;
            int level = QualitySettings.GetQualityLevel();
            for (int i = 0; i < QualitySettings.names.Length; i++)
            {
                QualitySettings.SetQualityLevel(i, false);
                QualitySettings.renderPipeline = null; // All levels use the project's pipeline.
            }
            QualitySettings.SetQualityLevel(level, false);
            AssetDatabase.SaveAssets();
        }

        private static Type UrpType(string name) =>
            typeof(UniversalRendererData).Assembly.GetType("UnityEngine.Rendering.Universal." + name, true);

        /// <summary>Adds a renderer feature if it is missing.</summary>
        private static ScriptableRendererFeature Feature(UniversalRendererData renderer, Type type)
        {
            ScriptableRendererFeature feature = renderer.rendererFeatures.FirstOrDefault(f => f != null && f.GetType() == type);
            if (feature != null) return feature;
            feature = (ScriptableRendererFeature)ScriptableObject.CreateInstance(type);
            feature.name = type.Name;
            AssetDatabase.AddObjectToAsset(feature, renderer);
            AssetDatabase.TryGetGUIDAndLocalFileIdentifier(feature, out string _, out long id);
            var asset = new SerializedObject(renderer);
            SerializedProperty list = asset.FindProperty("m_RendererFeatures"), map = asset.FindProperty("m_RendererFeatureMap");
            list.arraySize++;
            list.GetArrayElementAtIndex(list.arraySize - 1).objectReferenceValue = feature;
            map.arraySize = list.arraySize;
            map.GetArrayElementAtIndex(map.arraySize - 1).longValue = id;
            asset.ApplyModifiedPropertiesWithoutUndo();
            return feature;
        }

        private static void Set(UnityEngine.Object target, string property, Action<SerializedProperty> change)
        {
            var asset = new SerializedObject(target);
            SerializedProperty found = asset.FindProperty(property);
            if (found == null) throw new InvalidOperationException(target.GetType().Name + " has no " + property);
            change(found);
            asset.ApplyModifiedPropertiesWithoutUndo();
        }
    }
}
