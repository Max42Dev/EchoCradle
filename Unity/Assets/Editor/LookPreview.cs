using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using EchoCradle.CharacterPreview;
using EchoCradle.Rpg;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace EchoCradle.Editor
{
    /// <summary>
    /// Pictures of a saved world with its real models, and the time one picture takes. No model runs.
    /// Unity.exe -batchmode -projectPath Unity -executeMethod EchoCradle.Editor.LookPreview.Run -save (folder; use a copy) -out (folder)
    /// [-hours 10,21.5] [-views 0,2] [-tag name] [-size 1280x720] [-speed] [-focus] (no -nographics, no -quit)
    /// </summary>
    public static class LookPreview
    {
        private static string Arg(string name, string fallback)
        {
            string[] args = Environment.GetCommandLineArgs();
            int i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
        }

        public static async void Run()
        {
            int code = 0;
            ShaderUtil.allowAsyncCompilation = false;
            try { await RenderAsync(); }
            catch (Exception error) { Debug.LogError(error); code = 1; }
            EditorApplication.Exit(code);
        }

        private static async Task RenderAsync()
        {
            GLTFast.GltfImport.SetDefaultDeferAgent(new GLTFast.UninterruptedDeferAgent()); // The usual one needs play mode.
            string output = Path.GetFullPath(Arg("-out", "Logs/look")), tag = Arg("-tag", "");
            Directory.CreateDirectory(output);
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene);
            WorldRepository repo = WorldRepository.LoadFromDisk(Path.GetFullPath(Arg("-save", "")));
            RegionRecord here = repo.CurrentRegion;
            var store = new SceneAssetStore(repo.SaveFolder);
            store.Load();
            var library = new SurfaceLibrary();
            var stage = new PreviewStage(repo, store, library);
            var sky = new SkyView(new GameObject("Sky").transform);
            foreach (RegionRecord region in repo.Regions.Values.Where(r => r.Map != null && Mathf.Abs(r.PlaceX - here.PlaceX) <= 1 && Mathf.Abs(r.PlaceY - here.PlaceY) <= 1).ToList())
                await stage.AddAsync(region);
            Camera camera = new GameObject("Camera").AddComponent<Camera>();
            camera.farClipPlane = 600f;
            camera.fieldOfView = 60f;
            camera.clearFlags = CameraClearFlags.Skybox;
            var visible = new float[32];
            visible[PlaceGrowth.Layer] = 45f; // As in the game.
            camera.layerCullDistances = visible;
            camera.layerCullSpherical = true;
            SceneLook.Prepare(camera);
            PlaceGround ground = repo.GroundOf(here);
            Vector2 heart = ground.Heart;
            string[] size = Arg("-size", "1280x720").Split('x');
            var target = new RenderTexture(int.Parse(size[0]), int.Parse(size[1]), 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB) { antiAliasing = 4 };
            var picture = new Texture2D(target.width, target.height, TextureFormat.RGB24, false);
            camera.targetTexture = target;
            SkyAir air = SkyAir.Of(here.Map.Sky);
            sky.Air = here.Map.Sky.Air;
            foreach (string hour in Arg("-hours", "10").Split(','))
            foreach (string view in Arg("-views", "0,1,2,3").Split(','))
            {
                double minutes = double.Parse(hour, CultureInfo.InvariantCulture) * 60 + 1440.4;
                (Vector3 from, Vector3 to) = Spot(stage, ground, heart, int.Parse(view));
                camera.transform.position = from;
                camera.transform.LookAt(to);
                sky.Eye = from;
                sky.Show(repo.Atlas.Heavens, air, repo.Atlas.Seed, minutes);
                sky.Look.Focus(Array.IndexOf(Environment.GetCommandLineArgs(), "-focus") < 0 ? 0f : Vector3.Distance(from, to));
                for (int i = 0; i < 4; i++) camera.Render(); // Effects that build up over a few pictures.
                RenderTexture.active = target;
                picture.ReadPixels(new Rect(0, 0, target.width, target.height), 0, 0);
                RenderTexture.active = null;
                File.WriteAllBytes(Path.Combine(output, $"{tag}v{view}-h{hour.Replace('.', '_')}.png"), picture.EncodeToPNG());
                if (Array.IndexOf(Environment.GetCommandLineArgs(), "-speed") < 0) continue;
                var clock = System.Diagnostics.Stopwatch.StartNew();
                for (int i = 0; i < 100; i++) camera.Render();
                RenderTexture.active = target;
                picture.ReadPixels(new Rect(0, 0, 1, 1), 0, 0); // Waits for the graphics card.
                RenderTexture.active = null;
                Debug.Log($"[look-speed] {tag}v{view}-h{hour}: {clock.Elapsed.TotalMilliseconds / 100:0.00} ms per picture at {target.width}x{target.height}");
            }
            camera.targetTexture = null;
            sky.Dispose();
        }

        /// <summary>0-3: from four sides at the height of the game camera; 4: close to a thing; 5: over the nearest water; 6: from above;
        /// 7: into a window from outside; 8: out of it from inside; 9: along the wall with the window.</summary>
        private static (Vector3, Vector3) Spot(PreviewStage stage, PlaceGround ground, Vector2 heart, int view)
        {
            Vector3 On(float x, float z, float up) => new Vector3(x, Mathf.Max(ground.HeightAt(x, z), ground.WaterAt(x, z)) + up, z);
            if (view >= 7)
            {
                (Vector3 pane, Vector3 outward) = stage.Window(heart);
                Vector3 aside = Vector3.Cross(Vector3.up, outward);
                if (view == 7) return (pane + outward * 2.6f + aside * 0.9f, pane);
                if (view == 8) return (pane - outward * 1.9f - aside * 0.5f, pane);
                return (pane + outward * 1.3f + aside * 3.2f, pane);
            }
            if (view < 4)
            {
                float a = (view * 90f + 25f) * Mathf.Deg2Rad;
                return (On(heart.x + Mathf.Sin(a) * 24f, heart.y + Mathf.Cos(a) * 24f, 3.2f), On(heart.x, heart.y, 2f));
            }
            if (view == 4)
            {
                PlacedThing near = ground.Things.Where(t => !t.Asset.IsBuilding && t.Asset.Longest > 0.7f).OrderBy(t => (t.Box.Centre - heart).sqrMagnitude).FirstOrDefault();
                Vector2 c = near.Asset == null ? heart : near.Box.Centre;
                float r = near.Asset == null ? 5f : near.Asset.Longest * 1.3f + 1.5f;
                return (On(c.x + r * 0.7f, c.y - r * 0.7f, 1.7f), On(c.x, c.y, near.Asset == null ? 1f : near.Asset.Height * 0.5f));
            }
            if (view == 5)
            {
                Vector2 best = heart;
                float nearest = float.MaxValue;
                for (int z = -66; z <= 66; z += 2)
                for (int x = -66; x <= 66; x += 2)
                    if (ground.WaterAt(x, z) > ground.HeightAt(x, z) + 0.4f && (new Vector2(x, z) - heart).sqrMagnitude < nearest)
                    { best = new Vector2(x, z); nearest = (best - heart).sqrMagnitude; }
                Vector2 back = (best - heart).normalized;
                if (back == Vector2.zero) back = Vector2.up;
                return (On(best.x - back.x * 7f, best.y - back.y * 7f, 2.4f), On(best.x + back.x * 9f, best.y + back.y * 9f, 0f));
            }
            return (On(heart.x - 55f, heart.y - 60f, 45f), On(heart.x, heart.y, 0f));
        }
    }

    /// <summary>Places, things and people of a saved world, shown in the editor as the game shows them.</summary>
    internal sealed class PreviewStage
    {
        private readonly WorldRepository _repo;
        private readonly SceneAssetStore _store;
        private readonly SurfaceLibrary _library;
        private readonly Transform _holder;
        private readonly HashSet<string> _dressed = new HashSet<string>();
        private readonly List<MeshFilter> _houses = new List<MeshFilter>();
        private readonly Dictionary<string, GlbTemplate> _models = new Dictionary<string, GlbTemplate>();

        public PreviewStage(WorldRepository repo, SceneAssetStore store, SurfaceLibrary library)
        {
            _repo = repo;
            _store = store;
            _library = library;
            var holder = new GameObject("Templates");
            holder.SetActive(false);
            _holder = holder.transform;
        }

        public async Task AddAsync(RegionRecord region)
        {
            RegionRecord here = _repo.CurrentRegion;
            PlaceGround ground = _repo.GroundOf(region);
            var view = new PlaceView(ground, _library);
            IEnumerator build = view.Build(_repo.Atlas.Seed, (x, y) => _repo.RegionAt(x, y)?.Map);
            while (build.MoveNext()) await Task.Delay(1);
            var root = view.Root.transform;
            root.position = new Vector3((region.PlaceX - here.PlaceX) * WorldAtlas.PlaceSize, 0f, (region.PlaceY - here.PlaceY) * WorldAtlas.PlaceSize);
            if (region == here) _houses.AddRange(view.Root.GetComponentsInChildren<MeshFilter>().Where(m => m.sharedMesh.subMeshCount == 3));
            RegionAppearancePlan plan = RegionAppearancePlan.Build(_repo, region.Id);
            int shown = 0, missing = 0;
            foreach (PlacedThing thing in ground.Things.Where(t => !t.Asset.IsBuilding))
            {
                GlbTemplate model = await ModelAsync(plan, RegionAppearancePlan.ThingId(thing.Asset.Name));
                if (model == null) { missing++; continue; }
                Bounds b = model.LocalBounds;
                GameObject copy = model.Spawn(root);
                if (_dressed.Add(thing.Asset.Name)) ThingLook.Dress(copy, thing.Asset, thing.Asset.Height / b.size.y);
                else if (thing.Asset.Light.Length > 0) Lamp.Add(copy, new Vector3(0f, 0.8f * b.size.y, 0f), thing.Asset.Light, thing.Asset.LightReach);
                Quaternion turn = (b.size.x - b.size.z) * (thing.Asset.Width - thing.Asset.Depth) < 0f ? Quaternion.Euler(0f, 90f, 0f) : Quaternion.identity;
                float scale = Mathf.Min(thing.Asset.Height / b.size.y, Mathf.Max(thing.Asset.Width, thing.Asset.Depth) / Mathf.Max(b.size.x, b.size.z)) * thing.Scale;
                copy.transform.localScale = Vector3.one * scale;
                copy.transform.localRotation = Quaternion.Euler(0f, thing.Box.Facing, thing.Pitch) * turn;
                copy.transform.localPosition = new Vector3(thing.Box.Centre.x, thing.Height - b.min.y * scale, thing.Box.Centre.y);
                shown++;
            }
            foreach (CharacterRecord person in _repo.Characters.Values.Where(c => c.RegionId == region.Id))
            {
                GlbTemplate model = await ModelAsync(plan, person.Id);
                if (model == null || person.Position == null) { missing++; continue; }
                GameObject copy = model.Spawn(root);
                float scale = 1.8f / model.LocalBounds.size.y;
                copy.transform.localScale = Vector3.one * scale;
                copy.transform.localPosition = new Vector3(person.Position.X, ground.HeightAt(person.Position.X, person.Position.Z) - model.LocalBounds.min.y * scale, person.Position.Z);
                shown++;
            }
            Debug.Log($"[look] {region.Name}: {shown} models shown, {missing} missing");
        }

        /// <summary>The middle of a window on a ground floor with the most room in front of it, if possible over water, and the way out of the house.</summary>
        public (Vector3 pane, Vector3 outward) Window(Vector2 heart)
        {
            (Vector3, Vector3) best = (new Vector3(heart.x, 2f, heart.y), Vector3.forward);
            float widest = -1f;
            PlaceGround ground = _repo.GroundOf(_repo.CurrentRegion);
            foreach (MeshFilter house in _houses)
            {
                Vector3[] corners = house.sharedMesh.vertices;
                int[] glass = house.sharedMesh.GetTriangles(2);
                for (int i = 0; i < glass.Length; i += 6) // Two triangles per face.
                {
                    Vector3 a = corners[glass[i]], b = corners[glass[i + 1]], c = corners[glass[i + 2]], middle = (a + c) * 0.5f;
                    Vector3 outward = Vector3.Cross(b - a, c - a);
                    if (outward.magnitude < 0.8f || Mathf.Abs(outward.y) > 0.1f || middle.y > 3f || Vector3.Dot(outward, middle) < 0f) continue;
                    middle = house.transform.TransformPoint(middle);
                    outward = house.transform.TransformDirection(outward.normalized);
                    var front = new Vector2(middle.x + outward.x * 3f, middle.z + outward.z * 3f);
                    float room = Mathf.Min(8f, ground.Things.Min(t => t.Box.Distance(front)));
                    for (int far = 4; far <= 12; far += 2)
                        if (room > 1.5f && ground.WaterAt(middle.x + outward.x * far, middle.z + outward.z * far) > ground.HeightAt(middle.x + outward.x * far, middle.z + outward.z * far)) room += 2f;
                    if (room > widest) { widest = room; best = (middle, outward); }
                }
            }
            Debug.Log($"[look] window at {best.Item1}");
            return best;
        }

        private async Task<GlbTemplate> ModelAsync(RegionAppearancePlan plan, string id)
        {
            if (!plan.TryGet(id, out AppearanceRequest request) || !_store.TryGet(request.Key, out SceneAssetIndexEntry entry) ||
                entry.Status != SceneAssetIndexEntry.StatusReady) return null;
            if (_models.TryGetValue(entry.Sha256, out GlbTemplate model)) return model;
            return _models[entry.Sha256] = await GlbTemplate.CreateAsync(_store.ReadVerifiedGlb(entry.Sha256), _holder, entry.Sha256, 256 << 20);
        }
    }
}
