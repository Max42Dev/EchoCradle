using System.IO;
using EchoCradle.Interview;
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
                scenes = new[] { "Assets/Scenes/Game.unity", "Assets/Scenes/Start.unity" },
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
            InterviewSettings settings = AssetDatabase.LoadAssetAtPath<InterviewSettings>("Assets/Data/InterviewSettings.asset");
            if (settings == null)
            {
                settings = ScriptableObject.CreateInstance<InterviewSettings>();
                var serializedSettings = new SerializedObject(settings);
                serializedSettings.FindProperty("configuration").objectReferenceValue =
                    AssetDatabase.LoadAssetAtPath<TextAsset>("Assets/Data/Interview.json");
                serializedSettings.FindProperty("playerDescription").objectReferenceValue =
                    AssetDatabase.LoadAssetAtPath<TextAsset>("Assets/Data/PlayerDescription.json");
                serializedSettings.ApplyModifiedPropertiesWithoutUndo();
                AssetDatabase.CreateAsset(settings, "Assets/Data/InterviewSettings.asset");
                AssetDatabase.SaveAssets();
                settings = AssetDatabase.LoadAssetAtPath<InterviewSettings>("Assets/Data/InterviewSettings.asset");
            }

            const string startScenePath = "Assets/Scenes/Start.unity";
            if (!File.Exists(startScenePath))
            {
                Scene scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                var cameraObject = new GameObject("Camera");
                Camera camera = cameraObject.AddComponent<Camera>();
                camera.clearFlags = CameraClearFlags.SolidColor;
                camera.backgroundColor = Color.black;
                cameraObject.AddComponent<AudioListener>();
                var screen = new GameObject("Start screen");
                screen.AddComponent<AudioSource>();
                InterviewController controller = screen.AddComponent<InterviewController>();
                var serializedController = new SerializedObject(controller);
                serializedController.FindProperty("settings").objectReferenceValue = settings;
                serializedController.ApplyModifiedPropertiesWithoutUndo();
                EditorSceneManager.SaveScene(scene, startScenePath);
            }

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
                EchoCradleGameController gameController = host.AddComponent<EchoCradleGameController>();
                var serializedGame = new SerializedObject(gameController);
                serializedGame.FindProperty("interviewSettings").objectReferenceValue = settings;
                serializedGame.ApplyModifiedPropertiesWithoutUndo();
                EditorSceneManager.SaveScene(gameScene, gameScenePath);
            }

            EditorBuildSettings.scenes = new[]
            {
                new EditorBuildSettingsScene(gameScenePath, true),
                new EditorBuildSettingsScene(startScenePath, true)
            };
            PlayerSettings.companyName = "EchoCradle";
            PlayerSettings.productName = "EchoCradle";
            PlayerSettings.defaultScreenWidth = 1280;
            PlayerSettings.defaultScreenHeight = 720;
            PlayerSettings.fullScreenMode = FullScreenMode.Windowed;
            AssetDatabase.SaveAssets();
        }
    }
}