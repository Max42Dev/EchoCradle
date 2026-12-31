using System.IO;
using EchoCradle.Rpg;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace EchoCradle.Editor
{
    [InitializeOnLoad]
    public static class ProjectSetup
    {
        static ProjectSetup() { EditorApplication.delayCall += EnsureProject; }

        public static void BuildWindows()
        {
            EnsureProject();
            Directory.CreateDirectory("Builds/Windows");
            UnityEditor.Build.Reporting.BuildReport report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
            {
                scenes = new[] { "Assets/Scenes/Game.unity" },
                locationPathName = "Builds/Windows/EchoCradle.exe",
                target = BuildTarget.StandaloneWindows64,
                options = BuildOptions.Development
            });
            if (report.summary.result != UnityEditor.Build.Reporting.BuildResult.Succeeded)
                throw new System.InvalidOperationException("Windows build failed.");
        }

        public static void EnsureProject()
        {
            Directory.CreateDirectory("Assets/Scenes");
            const string gameScenePath = "Assets/Scenes/Game.unity";
            if (!File.Exists(gameScenePath))
            {
                Scene gameScene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                var camObj = new GameObject("Main Camera");
                camObj.tag = "MainCamera";
                Camera cam = camObj.AddComponent<Camera>();
                cam.clearFlags = CameraClearFlags.SolidColor;
                cam.backgroundColor = new Color(0.09f, 0.11f, 0.16f, 1f);
                camObj.AddComponent<AudioListener>();

                var host = new GameObject("EchoCradleGame");
                host.AddComponent<AudioSource>();
                host.AddComponent<EchoCradleGameController>();
                EditorSceneManager.SaveScene(gameScene, gameScenePath);
            }

            EditorBuildSettings.scenes = new[]
            {
                new EditorBuildSettingsScene(gameScenePath, true)
            };
            PlayerSettings.companyName = "EchoCradle";
            PlayerSettings.productName = "EchoCradle";
            PlayerSettings.defaultScreenWidth = 1280;
            PlayerSettings.defaultScreenHeight = 720;
            PlayerSettings.fullScreenMode = FullScreenMode.Windowed;
            GraphicsSetup.Ensure();
            AssetDatabase.SaveAssets();
        }
    }
}
