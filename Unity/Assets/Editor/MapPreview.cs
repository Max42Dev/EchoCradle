using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using EchoCradle.Rpg;
using UnityEditor;
using UnityEngine;

namespace EchoCradle.Editor
{
    /// <summary>
    /// Pictures of the minimap and the large map of a saved world, without any model and without the game.
    /// Unity.exe -batchmode -projectPath Unity -executeMethod EchoCradle.Editor.MapPreview.Run -save (folder; use a copy) -out (folder)
    /// Without -save: the example maps as five neighbouring squares, one of them built ahead and not visited.
    /// Options: -size 1920x1080, -facing 60, -at 20,-10 (the player, metres from the middle of the place). No -nographics, no -quit.
    /// </summary>
    public static class MapPreview
    {
        private static readonly (string file, int dx, int dy, bool visited)[] Examples =
            { ("valley", 0, 0, true), ("alien", 1, 0, true), ("spaceport", 0, 1, true), ("valley", -1, 0, false), ("alien", -1, -1, true) };

        public static void Run()
        {
            int code = 0;
            try { Draw(); }
            catch (Exception error) { Debug.LogError(error); code = 1; }
            EditorApplication.Exit(code);
        }

        private static string Arg(string name, string fallback)
        {
            string[] args = Environment.GetCommandLineArgs();
            int i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
        }

        private static float[] Numbers(string text, char between) =>
            text.Split(between).Select(n => float.Parse(n, System.Globalization.CultureInfo.InvariantCulture)).ToArray();

        private static void Draw()
        {
            string output = Path.GetFullPath(Arg("-out", "Logs/map-preview")), save = Arg("-save", "");
            Directory.CreateDirectory(output);
            WorldRepository repo = save.Length > 0 ? WorldRepository.LoadFromDisk(Path.GetFullPath(save)) : ExampleWorld();
            RegionRecord here = repo.CurrentRegion;
            PlaceGround ground = repo.GroundOf(here);
            for (int i = 0; i < 3; i++)
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                PlaceMapPainter.Paint(ground);
                Debug.Log($"[map] {here.Name}: painted in {clock.Elapsed.TotalMilliseconds:0} ms (worker thread)");
            }

            using var map = new WorldMapView();
            double longest = 0;
            for (int i = 0; i < 400; i++)
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                map.Squares.Update(repo);
                longest = Math.Max(longest, clock.Elapsed.TotalMilliseconds);
                Thread.Sleep(10);
            }
            Debug.Log($"[map] longest update on the main thread: {longest:0.0} ms");
            float[] at = Numbers(Arg("-at", repo.Player?.Position == null ? "0,0" : FormattableString.Invariant($"{repo.Player.Position.X},{repo.Player.Position.Z}")), ',');
            map.PlayerAt = MapWindow.WorldOf(here.PlaceX, here.PlaceY, at[0], at[1]);
            map.PlayerFacing = Numbers(Arg("-facing", "60"), ',')[0];
            foreach (CharacterRecord somebody in repo.Characters.Values.Where(c => c.Kind != EntityKind.Player && c.Position != null))
                if (repo.Regions.TryGetValue(somebody.RegionId, out RegionRecord region) && SquareMaps.IsExplored(region, here))
                    map.Markers.Add(new MapMarker { At = MapWindow.WorldOf(region.PlaceX, region.PlaceY, somebody.Position.X, somebody.Position.Z), IsCreature = somebody.IsHostile });

            string menu = Path.Combine(save, "menu");
            string panel = save.Length > 0 && Directory.Exists(menu) ? Directory.GetFiles(menu, "*-panel.png").FirstOrDefault() : null;
            using MenuSkin skin = panel == null ? null : new MenuSkin(File.ReadAllBytes(panel), File.ReadAllBytes(panel.Replace("-panel", "-button")));
            void Box(Rect rect)
            {
                if (skin != null) skin.DrawPanel(rect); else GUI.Box(rect, "");
            }
            Rect Inside(Rect rect) => new Rect(rect.x + 8f, rect.y + 8f, rect.width - 16f, rect.height - 16f);
            float[] size = Numbers(Arg("-size", "1920x1080"), 'x');
            float high = size[1] - 68f - 44f - 130f, small = Mathf.Round(Mathf.Clamp(size[1] * 0.22f, 150f, 250f));
            Picture(Path.Combine(output, "large.png"), (int)(high - 48f) + 40, (int)high + 40, style =>
            {
                var rect = new Rect(20f, 20f, high - 48f, high);
                Box(rect);
                map.DrawLarge(Inside(rect), here, style);
            });
            Picture(Path.Combine(output, "minimap.png"), (int)small + 40, (int)small + 40, style =>
            {
                var rect = new Rect(20f, 20f, small, small);
                Box(rect);
                map.DrawMinimap(Inside(rect), style);
            });
        }

        /// <summary>The GUI of the game draws only inside OnGUI, which a batch run never calls: this opens the same state by hand.</summary>
        private static void Picture(string path, int width, int height, Action<GUIStyle> draw)
        {
            var target = new RenderTexture(width, height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
            const BindingFlags any = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            Type stateType = typeof(GUIUtility).Assembly.GetType("UnityEngine.ObjectGUIState");
            object state = Activator.CreateInstance(stateType, true);
            Event before = Event.current;
            RenderTexture.active = target;
            GL.PushMatrix();
            typeof(GUIUtility).GetMethod("BeginContainer", any).Invoke(null, new[] { state });
            try
            {
                Event.current = new Event { type = EventType.Repaint };
                GL.Clear(true, true, new Color(0.3f, 0.42f, 0.35f));
                GL.LoadPixelMatrix(0f, width, height, 0f);
                GUI.skin = EditorGUIUtility.GetBuiltinSkin(EditorSkin.Game);
                GUI.matrix = Matrix4x4.identity;
                GUI.color = GUI.contentColor = Color.white;
                draw(new GUIStyle(GUI.skin.label) { fontSize = 14 });
                var picture = new Texture2D(width, height, TextureFormat.RGB24, false);
                picture.ReadPixels(new Rect(0, 0, width, height), 0, 0);
                File.WriteAllBytes(path, picture.EncodeToPNG());
            }
            finally
            {
                typeof(GUIUtility).GetMethod("Internal_EndContainer", any)?.Invoke(null, null);
                Event.current = before;
                GL.PopMatrix();
                RenderTexture.active = null;
            }
        }

        private static WorldRepository ExampleWorld()
        {
            string folder = Path.Combine(Path.GetTempPath(), "EchoCradleMapPreview-" + Guid.NewGuid().ToString("N"));
            WorldRepository repo = Task.Run(() => new WorldGenerationCoordinator(null).BuildCampaignWorldAsync("Ada", "Any World", "Echo", "Walker", "calm", 7u, folder)).Result;
            RegionRecord here = repo.CurrentRegion;
            foreach ((string file, int dx, int dy, bool visited) in Examples)
            {
                int x = here.PlaceX + dx, y = here.PlaceY + dy;
                GridMap map = GridMapReader.Read(File.ReadAllText("Assets/Tests/Maps/" + file + ".txt"));
                GridMapReader.LinkSurfaces(map, Array.Empty<SurfaceRecipe>(), repo.Atlas.LinesThrough(x, y).Select(l => l.Line).Where(l => !l.IsChannel).ToList());
                repo.Atlas.DecideEdges(x, y, map);
                RegionRecord region = dx == 0 && dy == 0 ? here : new RegionRecord { Id = $"region.example.{x}.{y}", PlaceX = x, PlaceY = y };
                region.Name = map.Name;
                region.Map = map;
                region.Unvisited = !visited;
                repo.Regions[region.Id] = region;
                repo.KeepGround(region.Id, PlaceGroundBuilder.Build(repo.Atlas, x, y, map));
            }
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
            return repo;
        }
    }
}
