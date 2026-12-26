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
    /// </summary>
    public static class WorldPreview
    {
        private static readonly (string file, int x, int y)[] Examples = { ("valley", 52, 54), ("spaceport", 57, 57), ("alien", 58, 53) };

        public static void Run()
        {
            int code = 0;
            try { Render(); }
            catch (Exception error) { Debug.LogError(error); code = 1; }
            EditorApplication.Exit(code);
        }

        private static void Render()
        {
            string output = Path.GetFullPath("Logs/world-preview");
            Directory.CreateDirectory(output);
            foreach ((string file, int x, int y) in Examples)
            {
                EditorSceneManager.NewScene(NewSceneSetup.EmptyScene);
                Light sun = new GameObject("Sun").AddComponent<Light>();
                sun.type = LightType.Directional;
                sun.shadows = LightShadows.Soft;
                sun.transform.rotation = Quaternion.Euler(38f, -35f, 0f);
                var atlas = new WorldAtlas { Seed = 4711 };
                GridMap area = Read("area");
                atlas.AddArea(5, 5, area);
                var maps = new Dictionary<(int, int), GridMap>();
                GridMap map = Read(file);
                GridMapReader.LinkSurfaces(map, Array.Empty<SurfaceRecipe>());
                foreach (CrossingLine line in atlas.LinesThrough(x, y))
                    line.Line.Surface = map.Surfaces.Any(s => s.Name == line.Line.Surface) ? line.Line.Surface : map.SteepSurface;
                maps[(x, y)] = map;
                var library = new SurfaceLibrary();
                var clock = System.Diagnostics.Stopwatch.StartNew();
                PlaceGround ground = PlaceGroundBuilder.Build(atlas, x, y, map);
                long groundMs = clock.ElapsedMilliseconds;
                var view = new PlaceView(ground, library);
                IEnumerator build = view.Build(atlas.Seed, (px, py) => maps.TryGetValue((px, py), out GridMap m) ? m : null);
                while (build.MoveNext()) System.Threading.Thread.Sleep(1);
                Debug.Log($"[preview] {file}: ground {groundMs} ms, all {clock.ElapsedMilliseconds} ms, heights {ground.Heights.Min():0.0}..{ground.Heights.Max():0.0}, " +
                          $"{ground.Scatter.Count} scattered, {ground.Bridges.Count} bridges, {ground.Liquids.Count} liquids");
                Scatter(view);
                Material sky = null;
                PlaceView.ApplySky(map.Sky, map.Sky, 1f, sun, ref sky);
                Camera camera = new GameObject("Camera").AddComponent<Camera>();
                camera.clearFlags = CameraClearFlags.Skybox;
                camera.farClipPlane = 600f;
                camera.fieldOfView = 60f;
                RenderSettings.fog = false;
                Shoot(camera, ground, new Vector3(-62f, 48f, -78f), Vector3.zero, output, file + "-over");
                RenderSettings.fog = true;
                Shoot(camera, ground, new Vector3(6f, 3f, -34f), new Vector3(2f, 2f, 10f), output, file + "-walk1");
                Shoot(camera, ground, new Vector3(-30f, 3f, 4f), new Vector3(30f, 1f, 10f), output, file + "-walk2");
                view.Dispose();
                library.Clear();
            }
        }

        /// <summary>Plain stand-ins where the game puts generated models.</summary>
        private static void Scatter(PlaceView view)
        {
            foreach (PlacedScatter s in view.Ground.Scatter)
            {
                GameObject o = GameObject.CreatePrimitive(s.Kind.Size > 3f ? PrimitiveType.Capsule : PrimitiveType.Sphere);
                float size = s.Kind.Size * s.Scale;
                o.transform.localScale = new Vector3(size * 0.5f, s.Kind.Size > 3f ? size * 0.5f : size, size * 0.5f);
                o.transform.position = new Vector3(s.Position.x, view.Ground.HeightAt(s.Position.x, s.Position.y) + size * 0.3f, s.Position.y);
            }
        }

        private static GridMap Read(string name) => GridMapReader.Read(File.ReadAllText("Assets/Tests/Maps/" + name + ".txt"));

        private static void Shoot(Camera camera, PlaceGround ground, Vector3 from, Vector3 to, string output, string name)
        {
            from.y += Mathf.Max(ground.HeightAt(from.x, from.z), ground.WaterAt(from.x, from.z));
            to.y += ground.HeightAt(to.x, to.z);
            camera.transform.position = from;
            camera.transform.LookAt(to);
            var target = new RenderTexture(1280, 720, 24) { antiAliasing = 4 };
            camera.targetTexture = target;
            camera.Render();
            RenderTexture.active = target;
            var picture = new Texture2D(1280, 720, TextureFormat.RGB24, false);
            picture.ReadPixels(new Rect(0, 0, 1280, 720), 0, 0);
            File.WriteAllBytes(Path.Combine(output, name + ".png"), picture.EncodeToPNG());
            camera.targetTexture = null;
            RenderTexture.active = null;
        }
    }
}
