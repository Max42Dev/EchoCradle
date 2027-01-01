using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading.Tasks;
using EchoCradle.CharacterPreview;
using EchoCradle.Rpg;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace EchoCradle.Editor
{
    /// <summary>
    /// Pictures of the bag over a saved world, drawn by the game's own code. No model runs and no window opens.
    /// Unity.exe -batchmode -projectPath Unity -executeMethod EchoCradle.Editor.BagPreview.Run -save (folder; use a copy, it is changed) -out (folder)
    /// [-size 1280x720] [-items "name|size|weight|pieces|start of the prompt of a stored model;..."] (no -nographics, no -quit)
    /// </summary>
    public static class BagPreview
    {
        private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
        private static EchoCradleGameController _game;
        private static RenderTexture _target;
        private static string _output;
        private static object _state;

        private static string Arg(string name, string fallback)
        {
            string[] args = Environment.GetCommandLineArgs();
            int i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
        }

        private static void Set(string field, object value) => typeof(EchoCradleGameController).GetField(field, Hidden).SetValue(_game, value);

        private static object Get(string field) => typeof(EchoCradleGameController).GetField(field, Hidden).GetValue(_game);

        private static object Call(object on, string method, params object[] with) =>
            on.GetType().GetMethods(Hidden).First(m => m.Name == method && m.GetParameters().Length == with.Length).Invoke(on, with);

        public static async void Run()
        {
            int code = 0;
            ShaderUtil.allowAsyncCompilation = false;
            try { await DrawAsync(); }
            catch (Exception error) { Debug.LogError(error); code = 1; }
            EditorApplication.Exit(code);
        }

        private static async Task DrawAsync()
        {
            GLTFast.GltfImport.SetDefaultDeferAgent(new GLTFast.UninterruptedDeferAgent());
            _output = Path.GetFullPath(Arg("-out", "Logs/bag"));
            Directory.CreateDirectory(_output);
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene);
            WorldRepository repo = WorldRepository.LoadFromDisk(Path.GetFullPath(Arg("-save", "")));
            var sceneStore = new SceneAssetStore(repo.SaveFolder);
            sceneStore.Load();
            var stage = new PreviewStage(repo, sceneStore, new SurfaceLibrary());
            await stage.AddAsync(repo.CurrentRegion);

            _game = new GameObject("Game").AddComponent<EchoCradleGameController>(); // Edit mode: nothing of it runs by itself.
            SceneAssetLibrary library = _game.gameObject.AddComponent<SceneAssetLibrary>();
            Call(library, "Awake");
            library.BindWorld(repo);
            foreach (string line in Arg("-items", "").Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string[] p = line.Split('|');
                SceneAssetIndexEntry model = library.StoredEntries().FirstOrDefault(e => p[4].Length > 0 && e.Prompt.StartsWith(p[4], StringComparison.OrdinalIgnoreCase));
                for (int i = 0; i < int.Parse(p[3]); i++)
                {
                    var item = new ItemRecord
                    {
                        Id = "preview." + repo.Items.Count, Name = p[0], Description = p.Length > 5 ? p[5] : "It lay beside the road.",
                        Size = ItemMeasures.ParseSize(p[1]), Weight = ItemMeasures.ParseWeight(p[2]), Consumable = p[1] == "tiny"
                    };
                    repo.Items[item.Id] = item;
                    if (model != null) library.ReuseForTest(model.Key, SceneAppearance.ForItem(item, repo.Campaign));
                    Debug.Log("[bag] " + p[0] + (model == null ? ": no model" : "") + RpgSimulation.Receive(repo, repo.Player, item));
                }
            }
            RpgSimulation.PackBag(repo);
            foreach (ItemRecord item in RpgSimulation.Carried(repo, repo.Player))
                await library.PrepareRegionAsync(RegionAppearancePlan.Of(item.Id, SceneAppearance.ForItem(item, repo.Campaign)), default);

            CharacterRecord friend = repo.Characters.Values.First(c => c.Kind == EntityKind.Npc && c.RegionId == repo.CurrentRegion.Id);
            PlaceGround ground = repo.GroundOf(repo.CurrentRegion);
            Vector3 On(float x, float z, float up) => new Vector3(x, ground.HeightAt(x, z) + up, z);
            Vector3 there = On(friend.Position.X, friend.Position.Z, 0f);
            Camera camera = new GameObject("Camera").AddComponent<Camera>();
            camera.tag = "MainCamera";
            camera.farClipPlane = 600f;
            camera.clearFlags = CameraClearFlags.Skybox;
            camera.transform.position = On(there.x + 1.2f, there.z + 5.5f, 2.1f);
            camera.transform.LookAt(there + new Vector3(-0.3f, 1.1f, 0f));
            SceneLook.Prepare(camera);
            var sky = new SkyView(new GameObject("Sky").transform) { Air = repo.CurrentRegion.Map.Sky.Air, Eye = camera.transform.position };
            sky.Show(repo.Atlas.Heavens, SkyAir.Of(repo.CurrentRegion.Map.Sky), repo.Atlas.Seed, 2040);

            string[] size = Arg("-size", "1280x720").Split('x');
            PretendScreen(int.Parse(size[0]), int.Parse(size[1]));
            _target = new RenderTexture(int.Parse(size[0]), int.Parse(size[1]), 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            camera.targetTexture = _target;
            var player = new GameObject("Player");
            player.transform.position = there + new Vector3(0.5f, 0f, 2.5f);

            Set("_repo", repo);
            Set("_phase", GamePhase.Exploring);
            Set("_sceneAssets", library);
            Set("_mainCamera", camera);
            Set("_playerObject", player);
            string menu = Path.Combine(repo.SaveFolder, "menu");
            string panel = Directory.Exists(menu) ? Directory.GetFiles(menu, "*-panel.png").FirstOrDefault() : null;
            if (panel != null) Set("_skin", new MenuSkin(File.ReadAllBytes(panel), File.ReadAllBytes(panel.Replace("-panel.png", "-button.png"))));
            _game.OpenTab(HudTab.Inventory);

            // The library's models are made one photo per frame.
            for (int i = 0; i < 40; i++) Call(_game, "UpdateBag");
            var piles = ((System.Collections.IEnumerable)Get("_bagPiles")).Cast<object>().ToList();
            Debug.Log("[bag] piles " + piles.Count + ", " + Get("_bagWeightText"));
            Shoot(camera, "1-open");
            object Of(object pile, string field) => pile.GetType().GetField(field, Hidden).GetValue(pile);
            for (int i = 0; i < Math.Min(3, piles.Count); i++)
            {
                Set("_bagSelectedId", ((ItemRecord)Of(piles[i], "First")).Id);
                for (int k = 0; k < 2; k++) Call(_game, "UpdateBag");
                Shoot(camera, "2-chosen" + i);
            }
            foreach ((string name, float x, float y) in new[] { ("4-fits", 6f, 4.5f), ("5-does-not-fit", 3f, 2f) })
            {
                _game.HoldItem(((ItemRecord)Of(piles[1], "First")).Id);
                _game.BagPointer = _game.BagSquare(x, y);
                Call(_game, "UpdateBag");
                Shoot(camera, name);
            }
            Call(_game, "CancelBagDrag");
            _game.OpenTab(HudTab.None);
            Call(_game, "UpdateBag");
            Shoot(camera, "3-closed");
            camera.targetTexture = null;
            Call(_game, "CloseBag");
            sky.Dispose();
        }

        /// <summary>Sets the size of UnityEngine.Device.Screen, which the HUD uses; without a window they are always 640 x 480.</summary>
        private static void PretendScreen(int width, int height)
        {
            Assembly core = typeof(Screen).Assembly;
            Type parent = core.GetType("UnityEngine.ScreenShimBase");
            // The name is one of those Unity shares its internals with.
            TypeBuilder type = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("Unity.InternalAPIEngineBridge.024"), AssemblyBuilderAccess.Run)
                .DefineDynamicModule("m").DefineType("PretendedScreen", TypeAttributes.Public, parent);
            type.DefineDefaultConstructor(MethodAttributes.Public);
            foreach ((string name, int value) in new[] { ("get_width", width), ("get_height", height) })
            {
                MethodBuilder method = type.DefineMethod(name, MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig, typeof(int), Type.EmptyTypes);
                ILGenerator code = method.GetILGenerator();
                code.Emit(OpCodes.Ldc_I4, value);
                code.Emit(OpCodes.Ret);
            }
            object screen = Activator.CreateInstance(type.CreateType());
            core.GetType("UnityEngine.ShimManager").GetMethods(Hidden).First(m => m.Name == "UseShim" && m.GetParameters()[0].ParameterType == parent)
                .Invoke(null, new[] { screen });
            if (UnityEngine.Device.Screen.width != width) Debug.LogWarning("[bag] The screen is still " + UnityEngine.Device.Screen.width + " wide.");
        }

        /// <summary>The world, and over it what the game draws in OnGUI.</summary>
        private static void Shoot(Camera camera, string name)
        {
            for (int i = 0; i < 3; i++) camera.Render();
            // Two passes: some heights are only known after the first one.
            for (int pass = 0; pass < 2; pass++) Gui(EventType.Layout, null);
            Gui(EventType.Repaint, _target);
            var picture = new Texture2D(_target.width, _target.height, TextureFormat.RGB24, false);
            RenderTexture.active = _target;
            picture.ReadPixels(new Rect(0, 0, _target.width, _target.height), 0, 0);
            RenderTexture.active = null;
            File.WriteAllBytes(Path.Combine(_output, name + ".png"), picture.EncodeToPNG());
            UnityEngine.Object.DestroyImmediate(picture);
        }

        /// <summary>Runs the HUD once outside a window. Unity offers this only to itself, hence the reflection.</summary>
        private static void Gui(EventType type, RenderTexture target)
        {
            Event before = Event.current;
            RenderTexture.active = target;
            GL.PushMatrix();
            GL.LoadPixelMatrix(0, _target.width, _target.height, 0);
            Event.current = new Event { type = type, mousePosition = new Vector2(-100f, -100f) };
            Type clip = typeof(GUIUtility).Assembly.GetType("UnityEngine.GUIClip");
            Assembly imgui = typeof(GUIUtility).Assembly;
            _state ??= Activator.CreateInstance(imgui.GetType("UnityEngine.ObjectGUIState"), true);
            typeof(GUIUtility).GetMethod("BeginContainer", Hidden).Invoke(null, new[] { _state });
            typeof(GUIUtility).GetMethod("ResetGlobalState", Hidden).Invoke(null, null);
            try
            {
                clip.GetMethods(Hidden).First(m => m.Name == "Internal_Push" || m.Name == "Push").Invoke(null,
                    new object[] { new Rect(0f, 0f, _target.width, _target.height), Vector2.zero, Vector2.zero, true });
                try { Call(_game, "OnGUI"); }
                finally { clip.GetMethods(Hidden).First(m => m.Name == "Internal_Pop" || m.Name == "Pop").Invoke(null, null); }
            }
            finally
            {
                typeof(GUIUtility).GetMethod("Internal_EndContainer", Hidden).Invoke(null, null);
                Event.current = before;
                GL.PopMatrix();
                RenderTexture.active = null;
            }
        }
    }
}
