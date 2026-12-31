using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using EchoCradle.Rpg;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace EchoCradle.Editor
{
    /// <summary>
    /// Renders written example maps (Assets/Tests/Maps) to pictures in Logs/world-preview, without any model.
    /// Unity.exe -batchmode -projectPath Unity -executeMethod EchoCradle.Editor.WorldPreview.Run (no -nographics)
    /// Options: -only valley (one map), -shots over,h12 (pictures whose names contain one of these; "none"), -flicker (measure the shadows)
    /// </summary>
    public static class WorldPreview
    {
        private static readonly (string file, int x, int y)[] Examples = { ("valley", 52, 54), ("spaceport", 57, 57), ("alien", 58, 53) };

        public static void Run()
        {
            int code = 0;
            ShaderUtil.allowAsyncCompilation = false; // Else the first pictures show unfinished materials.
            try { Render(); }
            catch (Exception error) { Debug.LogError(error); code = 1; }
            EditorApplication.Exit(code);
        }

        private static void Render()
        {
            string output = Path.GetFullPath("Logs/world-preview");
            Directory.CreateDirectory(output);
            string only = Arg("-only", "");
            foreach ((string file, int x, int y) in Examples.Where(e => only.Length == 0 || e.file == only))
            {
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene);
                var sky = new SkyView(new GameObject("Sky").transform);
                var tracks = new GroundTracks();
                var atlas = new WorldAtlas { Seed = 4711 };
                GridMap area = Read("area");
                atlas.AddArea(5, 5, area);
                var maps = new Dictionary<(int, int), GridMap>();
                GridMap map = Read(file);
                GridMapReader.LinkSurfaces(map, Array.Empty<SurfaceRecipe>(), atlas.LinesThrough(x, y).Select(l => l.Line).Where(l => !l.IsChannel).ToList());
                maps[(x, y)] = map;
                var library = new SurfaceLibrary();
                var clock = System.Diagnostics.Stopwatch.StartNew();
                PlaceGround ground = PlaceGroundBuilder.Build(atlas, x, y, map);
                long groundMs = clock.ElapsedMilliseconds;
                var view = new PlaceView(ground, library);
                IEnumerator build = view.Build(atlas.Seed, (px, py) => maps.TryGetValue((px, py), out GridMap m) ? m : null);
                while (build.MoveNext()) System.Threading.Thread.Sleep(1);
                Debug.Log($"[preview] {file}: ground {groundMs} ms, all {clock.ElapsedMilliseconds} ms, heights {ground.Heights.Min():0.0}..{ground.Heights.Max():0.0}, " +
                          $"{ground.Things.Count} things, {ground.Bridges.Count} bridges, {ground.Liquids.Count} liquids");
                Scatter(view);
                Heavens heavens = HeavensReader.Read(File.ReadAllText("Assets/Tests/Maps/sky-" + file + ".txt"));
                SkyAir air = SkyAir.Of(map.Sky);
                sky.Air = map.Sky.Air;
                Trail(tracks);
                void At(double hour)
                {
                    sky.Eye = new Vector3(0f, 5f, 0f);
                    sky.Show(heavens, air, atlas.Seed, hour * 60 + 1e-6);
                }
                At(10);
                Camera camera = new GameObject("Camera").AddComponent<Camera>();
                camera.clearFlags = CameraClearFlags.Skybox;
                camera.farClipPlane = 600f;
                camera.fieldOfView = 60f;
                SceneLook.Prepare(camera);
                var visible = new float[32];
                visible[PlaceGrowth.Layer] = 45f; // As in the game.
                camera.layerCullDistances = visible;
                camera.layerCullSpherical = true;
                RenderSettings.fog = false;
                Shoot(camera, ground, new Vector3(-62f, 48f, -78f), Vector3.zero, output, file + "-over");
                RenderSettings.fog = true;
                Shoot(camera, ground, new Vector3(8.5f, 1.7f, -14f), new Vector3(9f, 0f, -9f), output, file + "-prints");
                Shoot(camera, ground, new Vector3(6f, 3f, -34f), new Vector3(2f, 2f, 10f), output, file + "-walk1");
                Shoot(camera, ground, new Vector3(-30f, 3f, 4f), new Vector3(30f, 1f, 10f), output, file + "-walk2");
                foreach (double hour in new[] { 0, 3, 5, 6, 8, 12, 17, 18.8, 19.5, 20.5, 22 })
                {
                    At(hour + 24);
                    string name = $"{file}-h{hour:00.0}".Replace('.', '_');
                    Shoot(camera, ground, new Vector3(-30f, 3f, 4f), new Vector3(30f, 14f, hour < 12 ? 10f : 0f), output, name);
                    // The middle of the sky: east in the morning, south at noon, west in the evening.
                    float turn = (float)((hour - 12) * 15 * Mathf.Deg2Rad);
                    Shoot(camera, ground, new Vector3(0f, 6f, 0f), new Vector3(-Mathf.Sin(turn) * 30f, 22f, -Mathf.Abs(Mathf.Cos(turn)) * 30f), output, name + "-sky");
                }
                if (file == "valley" && Array.IndexOf(Environment.GetCommandLineArgs(), "-flicker") >= 0)
                {
                    // Grass, specks and mist move by themselves: still air, so that only shadows can move.
                    SkyAir windy = air;
                    air.Wind = air.Mist = 0f;
                    sky.Air = null;
                    Flicker(camera, ground, heavens, air, atlas.Seed, At);
                    air = windy;
                    sky.Air = map.Sky.Air;
                }
                view.Dispose();
                sky.Dispose();
                tracks.Dispose();
                library.Clear();
            }
        }

        /// <summary>
        /// How much the picture of the ground trembles while the light moves for two game minutes: the sum of all
        /// changes between frames, minus the change from the first to the last one. 0 = only smooth changes.
        /// Compared with one light that turns a little every frame, and with frozen time. Also the time one picture takes.
        /// </summary>
        private static void Flicker(Camera camera, PlaceGround ground, Heavens heavens, SkyAir air, uint seed, Action<double> at)
        {
            RenderSettings.fog = false;
            // Water moves by itself; only light and shadow are measured.
            foreach (Renderer r in UnityEngine.Object.FindObjectsByType<Renderer>(FindObjectsInactive.Exclude))
                if (r.sharedMaterial != null && r.sharedMaterial.shader.name == "EchoCradle/PlaceLiquid") r.enabled = false;
            var from = new Vector3(6f, 14f, -34f);
            var to = new Vector3(6f, 0f, -14f);
            from.y += ground.HeightAt(from.x, from.z);
            to.y += ground.HeightAt(to.x, to.z);
            camera.transform.position = from;
            camera.transform.LookAt(to);
            var target = new RenderTexture(1280, 720, 24) { antiAliasing = 4 };
            var picture = new Texture2D(1280, 720, TextureFormat.RGB24, false);
            camera.targetTexture = target;
            byte[] Frame()
            {
                camera.Render();
                RenderTexture.active = target;
                picture.ReadPixels(new Rect(0, 0, 1280, 720), 0, 0);
                RenderTexture.active = null;
                return picture.GetRawTextureData();
            }
            Light[] lights = UnityEngine.Object.FindObjectsByType<Light>(FindObjectsInactive.Include).Where(l => l.type == LightType.Directional).ToArray();
            Light first = lights.First(l => l.name == "Sky Light"), second = lights.First(l => l != first);
            void Pose(string way, double minutes)
            {
                at((way == "frozen time" ? Math.Floor(minutes / 60) * 60 : minutes) / 60);
                if (way == "still light") FadingShadows.Towards = -RenderSettings.sun.transform.forward;
                if (way == "no fade") FadingShadows.Fade = 0f;
                if (way != "one turning light") return;
                SkyLight light = SkyState.Light(heavens, air, seed, minutes);
                first.transform.rotation = Quaternion.LookRotation(-light.Direction);
                first.color = light.Color;
                first.intensity = RenderSettings.sun.intensity;
                first.enabled = true;
                second.enabled = false;
            }
            foreach (float hour in Arg("-flickerhours", "8,17").Split(',').Select(float.Parse))
            foreach (string way in new[] { "frozen time", "one turning light", "two fading lights" }.Concat(Arg("-ways", "").Split(',').Where(w => w.Length > 0)))
            {
                byte[] start = null, held = null;
                long all = 0, net = 0, jump = 0;
                var moved = new int[1280 * 720];
                for (int i = 0; i <= 100; i++)
                {
                    Pose(way, hour * 60 + i / 50.0);
                    byte[] now = Frame();
                    if (start == null) { start = now; held = (byte[])now.Clone(); continue; }
                    long before = all;
                    for (int p = 0; p < now.Length; p++)
                    {
                        int step = Math.Abs(now[p] - held[p]);
                        if (step < 3) continue; // Rounding: nobody sees it.
                        all += step;
                        moved[p / 3] += step;
                        held[p] = now[p];
                    }
                    jump = Math.Max(jump, all - before);
                }
                for (int p = 0; p < held.Length; p++) net += Math.Abs(held[p] - start[p]);
                // Where it trembles: white = much.
                for (int p = 0; p < moved.Length; p++) for (int c = 0; c < 3; c++) moved[p] -= Math.Abs(held[p * 3 + c] - start[p * 3 + c]);
                picture.SetPixels32(moved.Select(m => new Color32((byte)Mathf.Min(255, m * 4), (byte)Mathf.Min(255, m), (byte)Mathf.Min(255, m / 4), 255)).ToArray());
                File.WriteAllBytes(Path.Combine("Logs/world-preview", $"tremble-{hour}-{way}.png"), picture.EncodeToPNG());
                Debug.Log($"[flicker] hour {hour} {way}: trembling {(all - net) / (double)held.Length:0.0000}, smooth change {net / (double)held.Length:0.0000}, biggest jump {jump / (double)held.Length:0.0000}");
            }
            foreach (string way in new[] { "no shadows", "one turning light", "two fading lights", "no shadows", "one turning light", "two fading lights" })
            {
                foreach (Light light in lights) light.shadows = way == "no shadows" ? LightShadows.None : LightShadows.Soft;
                Pose(way == "no shadows" ? "one turning light" : way, 480.5);
                Frame();
                var clock = System.Diagnostics.Stopwatch.StartNew();
                for (int i = 0; i < 200; i++) camera.Render();
                Frame(); // Waits for the graphics card.
                Debug.Log($"[speed] {way}: {clock.Elapsed.TotalMilliseconds / 201:0.00} ms per picture");
            }
            camera.targetTexture = null;
        }

        /// <summary>Plain stand-ins where the game puts generated models.</summary>
        private static void Scatter(PlaceView view)
        {
            foreach (PlacedThing s in view.Ground.Things.Where(t => !t.Asset.IsBuilding))
            {
                GameObject o = GameObject.CreatePrimitive(PrimitiveType.Cube);
                o.transform.localScale = new Vector3(s.Asset.Width * s.Stretch, s.Asset.Height, s.Asset.Depth) * s.Scale;
                o.transform.position = new Vector3(s.Box.Centre.x, s.Height + s.Asset.Height * s.Scale * 0.5f, s.Box.Centre.y);
                o.transform.rotation = Quaternion.Euler(0f, s.Box.Facing, s.Pitch);
            }
        }

        /// <summary>Somebody walked here.</summary>
        private static void Trail(GroundTracks tracks)
        {
            for (float t = 0f; t < 24f; t += 0.1f)
                tracks.Walk(new Vector3(9f + Mathf.Sin(t * 0.35f) * 1.5f, 0f, -18f + t), new Vector3(Mathf.Cos(t * 0.35f) * 0.5f, 0f, 1f), true, t);
            tracks.Impact(new Vector3(8.2f, 0f, -9.5f), 0.45f, 24f);
        }

        private static string Arg(string name, string fallback)
        {
            string[] args = Environment.GetCommandLineArgs();
            int i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
        }

        private static GridMap Read(string name) => GridMapReader.Read(File.ReadAllText("Assets/Tests/Maps/" + name + ".txt"));

        private static void Shoot(Camera camera, PlaceGround ground, Vector3 from, Vector3 to, string output, string name)
        {
            string shots = Arg("-shots", "");
            if (shots.Length > 0 && !shots.Split(',').Any(name.Contains)) return;
            from.y += Mathf.Max(ground.HeightAt(from.x, from.z), ground.WaterAt(from.x, from.z));
            to.y += ground.HeightAt(to.x, to.z);
            camera.transform.position = from;
            camera.transform.LookAt(to);
            var target = new RenderTexture(1280, 720, 24) { antiAliasing = 4 };
            camera.targetTexture = target;
            camera.Render();
            camera.Render(); // The very first picture can miss textures.
            RenderTexture.active = target;
            var picture = new Texture2D(1280, 720, TextureFormat.RGB24, false);
            picture.ReadPixels(new Rect(0, 0, 1280, 720), 0, 0);
            File.WriteAllBytes(Path.Combine(output, name + ".png"), picture.EncodeToPNG());
            camera.targetTexture = null;
            RenderTexture.active = null;
        }
    }
}
