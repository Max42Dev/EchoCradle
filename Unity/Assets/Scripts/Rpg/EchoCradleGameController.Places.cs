using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EchoCradle.Orchestration;
using UnityEngine;
using Screen = UnityEngine.Device.Screen; // The same, and BagPreview can set its size.

namespace EchoCradle.Rpg
{
    /// <summary>
    /// The land around the player. The current place lies at the Unity origin and its eight neighbours
    /// around it. They are written, built and furnished in the background; a place that is not ready
    /// blocks its border. Walking over a border moves everything by one place, so nobody notices it.
    /// </summary>
    public sealed partial class EchoCradleGameController
    {
        private const int GroundLayer = 8, StructureLayer = 9, SmallLayer = 10, MediumLayer = 11;
        private const float Place = WorldAtlas.PlaceSize;
        private const int MaxModelTries = 2;
        /// <summary>Metres; fixed things smaller than this do not stop the player.</summary>
        private const float WalkThrough = 1.2f;

        private sealed class ShownPlace
        {
            public RegionRecord Region;
            public PlaceView View;
            /// <summary>Plants, rocks and other things of the map; null until built.</summary>
            public GameObject Things;
            public bool ThingsComplete;
            /// <summary>Those of them that can be pushed; null until built.</summary>
            public LooseThings Loose;
            /// <summary>People and objects as seen from the neighbouring place (not touchable).</summary>
            public GameObject Entities;
            /// <summary>Who of them can move, and a number that changes when somebody or something came or went.</summary>
            public readonly Dictionary<string, DistantBody> Bodies = new Dictionary<string, DistantBody>(StringComparer.OrdinalIgnoreCase);
            public int Crowd;
            public bool Gone;
        }

        /// <summary>One kind of background work and the square it is for.</summary>
        private sealed class PlaceTrack
        {
            /// <summary>"" when nothing is done.</summary>
            public string Work = "";
            public (int x, int y) At;

            public void Begin(int x, int y, string work) => (At, Work) = ((x, y), work);
            public bool Serves(int x, int y) => Work.Length > 0 && At == (x, y);
        }

        private readonly Dictionary<(int, int), ShownPlace> _places = new Dictionary<(int, int), ShownPlace>();
        private readonly Dictionary<string, int> _modelTries = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private readonly SurfaceLibrary _surfaces = new SurfaceLibrary();
        private SkyRecipe _skyTo;
        /// <summary>The air on the way from one place to the next.</summary>
        private SkyAir _airFrom, _airTo;
        private float _skyBlend = 1f;
        /// <summary>Game time the sky shows. It runs after the world's time, so a rest is a fast flight of the sun.</summary>
        private double _skyMinutes;
        private CancellationTokenSource _placesCts;
        private Task _placesTask;
        private bool _placesSuspended;
        private string _placesStatus = "";
        /// <summary>These go on side by side: the language model writes the next place while the models of the others are made.</summary>
        private readonly PlaceTrack _showing = new PlaceTrack(), _writing = new PlaceTrack(), _making = new PlaceTrack();
        /// <summary>The models being made are only those of people and creatures.</summary>
        private bool _makingPeople;
        private float _placesStatusAt;
        /// <summary>The square whose closed border the player ran into: it comes first, even before the language model.</summary>
        private (int, int)? _wantedPlace;
        private (int, int) _pushedPlace;
        private float _pushedSince, _lastPush;
        private CancellationTokenSource _modelsCts;
        private string _borderMessage = "";
        private float _borderMessageUntil;
        /// <summary>Height of whatever the player stands on.</summary>
        private float _groundY;
        /// <summary>The place <see cref="_groundY"/> belongs to: a rebuilt scene keeps the player on the bridge.</summary>
        private string _groundRegionId = "";

        /// <summary>Automated play-tests walk in this direction (x, z) as if a key was held.</summary>
        public Vector2? WalkOverride { get; set; }
        /// <summary>The HUD line about the squares around the player ("" when all are ready).</summary>
        public string PlacesStatus => _placesStatus;
        public int ShownPlaceCount => _places.Values.Count(p => p.View.Built);
        /// <summary>The border message shown last (play-test evidence).</summary>
        public string LastBorderMessage => _borderMessage;

        // ---------------- Show ----------------

        private PlaceGround CurrentGround => _repo?.CurrentRegion == null ? PlaceGround.Flat : _repo.GroundOf(_repo.CurrentRegion);

        private bool IsPlaceShown(RegionRecord region) =>
            region != null && _places.TryGetValue((region.PlaceX, region.PlaceY), out ShownPlace place) && place.Region == region && place.View.Built;

        /// <summary>Builds the ground of a place in small steps; waits if that already runs.</summary>
        private async Task ShowPlaceAsync(RegionRecord region, CancellationToken token)
        {
            WorldRepository repo = _repo;
            var key = (region.PlaceX, region.PlaceY);
            if (_places.TryGetValue(key, out ShownPlace running) && running.Region == region)
            {
                while (!running.View.Built && !running.Gone) await Awaitable.NextFrameAsync(token);
                if (!running.Gone) return;
            }
            PlaceGround ground = await Task.Run(() => repo.GroundOf(region), token);
            if (_repo != repo) return;
            var place = new ShownPlace { Region = region, View = new PlaceView(ground, _surfaces) };
            _places[key] = place;
            PutPlace(place);
            try
            {
                IEnumerator steps = place.View.Build(repo.Atlas.Seed, MapAt);
                while (!place.Gone && steps.MoveNext()) await Awaitable.NextFrameAsync(token);
            }
            catch (Exception)
            {
                Forget(key);
                throw;
            }
            if (place.Gone) return;
            // The neighbours now know what to mix with at the border.
            foreach (ShownPlace other in _places.Values.ToList())
            {
                if (other == place || !other.View.Built || Mathf.Abs(other.Region.PlaceX - region.PlaceX) > 1 ||
                    Mathf.Abs(other.Region.PlaceY - region.PlaceY) > 1) continue;
                IEnumerator paint = other.View.Repaint(repo.Atlas.Seed, MapAt);
                while (!other.Gone && paint.MoveNext()) await Awaitable.NextFrameAsync(token);
            }
        }

        private GridMap MapAt(int x, int y) => _repo?.RegionAt(x, y)?.Map;

        private void PutPlace(ShownPlace place)
        {
            RegionRecord here = _repo?.CurrentRegion;
            if (here == null) return;
            place.View.Root.transform.position = new Vector3((place.Region.PlaceX - here.PlaceX) * Place, 0f, (place.Region.PlaceY - here.PlaceY) * Place);
        }

        private void Forget((int, int) key)
        {
            if (!_places.TryGetValue(key, out ShownPlace place)) return;
            place.Gone = true;
            StoreLoose(place);
            place.View.Dispose();
            place.Loose?.Dispose();
            _places.Remove(key);
        }

        /// <summary>One model, ready to be copied, and how much each side must grow to have the size the place was built for.</summary>
        private struct ThingPattern
        {
            public GameObject Model;
            public Vector3 Scale;
        }

        /// <summary>
        /// Copies of everything that stands in the place, each kind from one model. Kinds without a model yet
        /// are left out; the caller builds again when the models are ready.
        /// </summary>
        private async Task FurnishAsync(ShownPlace place, CancellationToken token)
        {
            RegionAppearancePlan plan = RegionAppearancePlan.Build(_repo, place.Region.Id);
            var root = new GameObject("Things");
            root.transform.SetParent(place.View.Root.transform, false);
            var holder = new GameObject("Patterns");
            holder.transform.SetParent(root.transform, false);
            holder.SetActive(false);
            var patterns = new Dictionary<MapAsset, ThingPattern>();
            bool complete = true;
            int count = 0;
            List<PlacedThing> things = place.View.Ground.Things;
            var loose = new List<(GameObject copy, int index)>();
            bool anyLoose = things.Any(t => t.Loose);
            for (int i = 0; i < things.Count; i++)
            {
                PlacedThing thing = things[i];
                if (thing.Asset.IsBuilding) continue;
                if (!patterns.TryGetValue(thing.Asset, out ThingPattern pattern))
                {
                    patterns[thing.Asset] = pattern = MakePattern(plan, thing.Asset, holder.transform);
                    complete &= pattern.Model != null;
                }
                if (pattern.Model == null) continue;
                GameObject copy = Instantiate(pattern.Model, root.transform, false);
                Vector2 at = thing.Box.Centre;
                // Grown things have their roots in the ground.
                copy.transform.localPosition = new Vector3(at.x, thing.Height - (thing.Grown ? 0.03f * thing.Asset.Height : 0f), at.y);
                copy.transform.localRotation = Quaternion.Euler(0f, thing.Box.Facing, 0f) * Quaternion.Euler(0f, 0f, thing.Pitch);
                copy.transform.localScale = Vector3.Scale(pattern.Scale, new Vector3(thing.Stretch, 1f, 1f)) * thing.Scale;
                if (thing.Loose) loose.Add((copy, i));
                else if (anyLoose && !thing.Grown && thing.Asset.Longest < WalkThrough) AddSupport(copy, thing.Asset);
                if (++count % 80 == 0) await Awaitable.NextFrameAsync(token);
                if (place.Gone) return;
            }
            // All at once, so that the old ones cannot bump into the new ones.
            StoreLoose(place);
            if (place.Things != null)
            {
                place.Things.SetActive(false);
                Destroy(place.Things);
            }
            place.Loose?.Dispose();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            place.Loose = new LooseThings(place.View.Ground, place.Region);
            foreach ((GameObject copy, int index) in loose)
            {
                Transform body = copy.transform.Find("Body"); // The wall it would be if it was fixed.
                if (body != null) body.gameObject.SetActive(false);
                place.Loose.Add(copy, index);
            }
            place.Loose.Continue();
            if (loose.Count > 0) Debug.Log($"LOOSE_THINGS place=\"{place.Region.Name}\" count={loose.Count} ms={clock.ElapsedMilliseconds}");
            place.Things = root;
            place.ThingsComplete = complete;
        }

        /// <summary>People walk through a small fixed thing, but a cup on a low table must not fall through it.</summary>
        private static void AddSupport(GameObject copy, MapAsset asset)
        {
            foreach (MeshFilter filter in copy.GetComponentsInChildren<MeshFilter>())
            {
                if (filter.sharedMesh == null) continue;
                var support = new GameObject("Support") { layer = LooseThing.HelperLayer };
                support.transform.SetParent(filter.transform, false);
                BoxCollider box = support.AddComponent<BoxCollider>();
                box.center = filter.sharedMesh.bounds.center;
                box.size = filter.sharedMesh.bounds.size;
            }
        }

        private ThingPattern MakePattern(RegionAppearancePlan plan, MapAsset asset, Transform holder)
        {
            var model = new GameObject(asset.Name);
            model.transform.SetParent(holder, false);
            var size = new Vector3(asset.Width, asset.Height, asset.Depth);
            if (!_sceneAssets.TrySpawn(plan, RegionAppearancePlan.ThingId(asset.Name), model.transform, size, Quaternion.identity, null, out Bounds bounds))
            {
                Destroy(model);
                return default;
            }
            // The picture model decides which side is long: a quarter turn when it is the other one.
            if ((bounds.size.x - bounds.size.z) * (size.x - size.z) < 0f && Mathf.Abs(size.x - size.z) > 0.15f * Mathf.Max(size.x, size.z))
            {
                Transform visual = model.transform.GetChild(0);
                Quaternion turn = Quaternion.Euler(0f, 90f, 0f);
                visual.localPosition = turn * visual.localPosition;
                visual.localRotation = turn * visual.localRotation;
                bounds = SceneAssetFit.RotatedAabb(bounds, turn);
            }
            Vector3 full = new Vector3(size.x / bounds.size.x, size.y / bounds.size.y, size.z / bounds.size.z);
            float even = Mathf.Min(full.x, Mathf.Min(full.y, full.z));
            float longest = asset.Longest;
            int layer = longest < 1.2f ? SmallLayer : longest < 3f ? MediumLayer : StructureLayer;
            foreach (Renderer renderer in model.GetComponentsInChildren<Renderer>(true))
            {
                renderer.gameObject.layer = layer;
                if (longest < 1.2f) renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            }
            ThingLook.Dress(model, asset, full.y);
            if (longest >= WalkThrough)
            {
                var body = new GameObject("Body") { layer = StructureLayer };
                body.transform.SetParent(model.transform, false);
                BoxCollider box = body.AddComponent<BoxCollider>();
                box.center = bounds.center;
                box.size = Vector3.Scale(bounds.size, new Vector3(0.95f * asset.FootWidth / asset.Width, 0.95f, 0.95f * asset.FootDepth / asset.Depth));
            }
            // A little out of shape is better than a gap; much would look wrong.
            float Side(float wanted, float most) => Mathf.Min(wanted, even * most);
            return new ThingPattern { Model = model, Scale = new Vector3(Side(full.x, 1.35f), Side(full.y, 1.6f), Side(full.z, 1.35f)) };
        }

        /// <summary>The scene of the current place was built: everything around it follows.</summary>
        private void ArrangePlaces()
        {
            RegionRecord here = _repo.CurrentRegion;
            foreach ((int, int) key in _places.Keys.ToList())
                if (Mathf.Abs(key.Item1 - here.PlaceX) > 1 || Mathf.Abs(key.Item2 - here.PlaceY) > 1) Forget(key);
            foreach (ShownPlace place in _places.Values) place.Loose?.Smooth(false);
            foreach (ShownPlace place in _places.Values)
            {
                PutPlace(place);
                if (place.Region != here) continue;
                if (place.Entities != null) Destroy(place.Entities);
                place.Entities = null;
                place.Bodies.Clear();
            }
            Physics.SyncTransforms();
            foreach (ShownPlace place in _places.Values) place.Loose?.Smooth(true);
            GridMap map = here.Map;
            if (map == null || map.Sky == _skyTo) return;
            bool opening = _skyTo == null;
            _airFrom = opening ? SkyAir.Of(map.Sky) : SkyAir.Lerp(_airFrom, _airTo, _skyBlend);
            _airTo = SkyAir.Of(map.Sky);
            _skyTo = map.Sky;
            _skyBlend = opening ? 1f : 0f;
            if (opening) _skyMinutes = _repo.Campaign.WorldMinutes + _clock.Pending;
            _sky.Show(_repo.Atlas.Heavens, SkyAir.Lerp(_airFrom, _airTo, _skyBlend), _repo.Atlas.Seed, _skyMinutes);
            _mainCamera.clearFlags = CameraClearFlags.Skybox;
        }

        private void UpdateSky()
        {
            if (_skyTo == null) return;
            _skyBlend = Mathf.Min(1f, _skyBlend + Time.deltaTime / 5f);
            double now = _repo.Campaign.WorldMinutes + _clock.Pending;
            _skyMinutes = now < _skyMinutes ? now : _skyMinutes + (now - _skyMinutes) * (1.0 - Math.Exp(-1.2 * Time.deltaTime));
            _sky.Eye = _mainCamera.transform.position;
            _sky.Air = _repo.CurrentRegion?.Map?.Sky?.Air;
            _sky.Show(_repo.Atlas.Heavens, SkyAir.Lerp(_airFrom, _airTo, _skyBlend), _repo.Atlas.Seed, _skyMinutes);
        }

        /// <summary>Leaving the world: no work, no land.</summary>
        private void ClosePlaces()
        {
            CloseBag();
            _placesCts?.Cancel();
            _placesCts = null;
            foreach ((int, int) key in _places.Keys.ToList()) Forget(key);
            _modelTries.Clear();
            foreach (PlaceJobs plan in _plans.Values) _ = plan.CloseAsync();
            _plans.Clear();
            _sketch = null;
            _surfaces.Clear();
            _map.Dispose();
            ForgetFeel();
            ForgetNpcs();
            _skyTo = null;
            _sky?.ShowMenu();
            _wantedPlace = null;
            _placesStatus = _borderMessage = _groundRegionId = "";
            if (_mainCamera != null) _mainCamera.clearFlags = CameraClearFlags.SolidColor;
        }

        // ---------------- Background work ----------------

        private void StartPlacesWork()
        {
            if (_placesCts != null || _placesSuspended) return;
            _placesCts = CancellationTokenSource.CreateLinkedTokenSource(_appCts.Token);
            _placesTask = Task.WhenAll(RunTrackAsync(_showing, ShowNextAsync, _repo, _placesCts.Token),
                RunTrackAsync(_writing, WriteNextAsync, _repo, _placesCts.Token), RunTrackAsync(_making, MakeNextAsync, _repo, _placesCts.Token));
            _ = BagWorkAsync(_placesCts.Token);
        }

        /// <summary>Automated play-tests: nothing happens in the background.</summary>
        public void SuspendPlacesForTest()
        {
            _placesSuspended = true;
            _placesCts?.Cancel();
        }

        /// <summary>Takes one step after another until the world is left.</summary>
        private async Task RunTrackAsync(PlaceTrack track, Func<WorldRepository, CancellationToken, Task<bool>> step, WorldRepository repo, CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                bool worked = false;
                try
                {
                    worked = _phase == GamePhase.Exploring && await step(repo, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch (Exception error) { Debug.LogWarning("PLACES step failed: " + error); }
                finally { track.Work = ""; }
                try { if (!worked) await Task.Delay(400, token); }
                catch (OperationCanceledException) { return; }
            }
        }

        /// <summary>This place and the eight around it: the wanted one first, then the nearest.</summary>
        private List<(int x, int y)> SquaresToPrepare(RegionRecord here) =>
            PlaceOrder.Around(here.PlaceX, here.PlaceY, _playerObject.transform.position).Prepend((here.PlaceX, here.PlaceY))
                .OrderBy(p => _wantedPlace == p ? 0 : 1).ToList(); // Stable: nearest first.

        /// <summary>Nobody waits at a border for models that are still missing.</summary>
        private bool NoModelsWanted(WorldRepository repo)
        {
            RegionRecord wanted = _wantedPlace == null ? null : repo.RegionAt(_wantedPlace.Value.Item1, _wantedPlace.Value.Item2);
            return wanted == null || ModelTries(wanted) >= MaxModelTries || _sceneAssets.IsReady(RegionAppearancePlan.Build(repo, wanted.Id));
        }

        /// <summary>Shows what is finished: written land at once, its things and its people as soon as their models are there.</summary>
        private async Task<bool> ShowNextAsync(WorldRepository repo, CancellationToken token)
        {
            RegionRecord here = repo.CurrentRegion;
            if (here?.Map == null || _playerObject == null) return false;
            List<(int x, int y)> squares = SquaresToPrepare(here);
            foreach ((int x, int y) in squares)
            {
                RegionRecord region = repo.RegionAt(x, y);
                if (region == null || region == here || IsPlaceShown(region)) continue;
                _showing.Begin(x, y, "building the land");
                await ShowPlaceAsync(region, token);
                return true;
            }
            foreach ((int x, int y) in squares)
            {
                RegionRecord region = repo.RegionAt(x, y);
                if (region == null || !_places.TryGetValue((x, y), out ShownPlace place) || !place.View.Built) continue;
                RegionAppearancePlan plan = RegionAppearancePlan.Build(repo, region.Id);
                bool ready = _sceneAssets.IsReady(plan.Things());
                if (ready ? place.Things == null || !place.ThingsComplete : place.Things == null && ModelTries(region) >= MaxModelTries)
                {
                    _showing.Begin(x, y, "placing its things");
                    await FurnishAsync(place, token);
                    return true;
                }
                if (region != here && repo.CurrentRegion == here && (place.Entities == null || place.Crowd != CrowdOf(region)) && _sceneAssets.IsReady(plan)) ShowEntitiesOf(place);
            }
            LetThingsPass(repo, squares);
            return false;
        }

        /// <summary>People who only wait for memory step aside when another place needs things, which fit beside the language model.</summary>
        private void LetThingsPass(WorldRepository repo, List<(int x, int y)> squares)
        {
            if (!_makingPeople || _wantedPlace != null || _modelsCts == null || string.IsNullOrEmpty(_sceneAssets.Background.Status?.WaitingReason)) return;
            if (squares.Any(p => NeedOf(repo, p).Things)) _modelsCts.Cancel(); // What is finished stays stored.
        }

        /// <summary>
        /// Writes the next place. The models of the places before it are made meanwhile (<see cref="MakeNextAsync"/>);
        /// only a player who waits at a border for models comes first.
        /// </summary>
        private async Task<bool> WriteNextAsync(WorldRepository repo, CancellationToken token)
        {
            RegionRecord here = repo.CurrentRegion;
            if (repo.IsCopy || here?.Map == null || _playerObject == null || !NoModelsWanted(repo)) return false;
            List<(int x, int y)> squares = SquaresToWrite(repo, here, out bool friendWaits);
            if (!MayStartBackgroundAuthoring && !(friendWaits && _phase == GamePhase.Exploring)) return false;
            foreach ((int x, int y) in squares)
            {
                if (repo.RegionAt(x, y) != null) continue;
                var clock = System.Diagnostics.Stopwatch.StartNew();
                _writing.Begin(x, y, "inventing and building it");
                foreach ((int x, int y) ahead in squares.Where(p => repo.RegionAt(p.x, p.y) == null).Take(PlansAhead))
                    if (!_plans.ContainsKey(ahead))
                        _ = (_plans[ahead] = new PlaceJobs(_owner?.Client, OrchestratorPriority.Background, newArea: false)).TellAsync();
                PlaceJobs plan = _plans[(x, y)];
                await plan.TellAsync(); // Again: it may have been forgotten in the meantime.
                RegionRecord region;
                try
                {
                    region = await _worldArchitect.AuthorPlaceAsync(repo, x, y, "", null, token, OrchestratorPriority.Background, plan,
                        map => _sketch = (x, y, map));
                }
                finally { _sketch = null; }
                plan.IsWritten(MissingModels(RegionAppearancePlan.Build(repo, region.Id)));
                Debug.Log($"PLACE_WRITTEN at={x},{y} name=\"{region.Name}\" seconds={clock.Elapsed.TotalSeconds:F1}");
                return true;
            }
            return false;
        }

        /// <summary>Around every player: first where somebody waits at the border.</summary>
        private List<(int x, int y)> SquaresToWrite(WorldRepository repo, RegionRecord here, out bool friendWaits)
        {
            List<(int x, int y)> squares = SquaresToPrepare(here);
            friendWaits = false;
            if (_host == null) return squares;
            var waiting = _friendsWant.Values.Where(p => WorldAtlas.Inside(p.x, p.y) && repo.RegionAt(p.x, p.y) == null).ToList();
            friendWaits = waiting.Count > 0;
            var around = new List<List<(int x, int y)>> { squares };
            foreach (CharacterRecord friend in repo.PlayersHere())
                if (friend.Id != repo.PlayerId && repo.Regions.TryGetValue(friend.RegionId ?? "", out RegionRecord there))
                    around.Add(PlaceOrder.Around(there.PlaceX, there.PlaceY, ToVector3(friend.Position)));
            // In turns, so that nobody's surroundings wait for all of somebody else's.
            IEnumerable<(int x, int y)> turns = Enumerable.Range(0, 9).SelectMany(i => around.Where(a => i < a.Count).Select(a => a[i]));
            return (_wantedPlace is (int, int) mine ? new[] { mine } : Array.Empty<(int x, int y)>()).Concat(waiting).Concat(turns).Distinct().ToList();
        }

        private ModelNeed NeedOf(WorldRepository repo, (int x, int y) square)
        {
            RegionRecord region = repo.RegionAt(square.x, square.y);
            if (region == null || ModelTries(region) >= MaxModelTries) return default;
            RegionAppearancePlan plan = RegionAppearancePlan.Build(repo, region.Id);
            if (_sceneAssets.IsReady(plan)) return default;
            bool things = !_sceneAssets.IsReady(plan.Things());
            return new ModelNeed { Things = things, People = !things, Stored = _sceneAssets.IsStored(plan) };
        }

        /// <summary>Makes the next 3D models: slow.</summary>
        private async Task<bool> MakeNextAsync(WorldRepository repo, CancellationToken token)
        {
            RegionRecord here = repo.CurrentRegion;
            if (here?.Map == null || _playerObject == null) return false;
            bool noneWanted = NoModelsWanted(repo);
            List<(int x, int y)> squares = SquaresToPrepare(here);
            List<ModelNeed> needs = squares.Select(p => NeedOf(repo, p)).ToList();
            bool thingsHere = NeedOf(repo, (here.PlaceX, here.PlaceY)).Things;
            // New people here wait for the things of other places too, or they would take turns with them for ever.
            if (noneWanted && PendingAppearances > 0 && ModelTries(here) < MaxModelTries && (thingsHere || !needs.Any(n => n.Things)))
            {
                _making.Begin(here.PlaceX, here.PlaceY, "making new things");
                await PrepareModelsAsync(here, thingsHere, token);
                RequestSceneRefresh();
                return true;
            }
            int next = PlaceOrder.NextModels(needs, !noneWanted);
            if (next < 0) return await MakeSketchedAsync(repo, token);
            (int nx, int ny) = squares[next];
            bool thingsOnly = needs[next].Things && noneWanted && !needs[next].Stored;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            _making.Begin(nx, ny, thingsOnly ? "making its things" : "making its 3D models");
            PreparationResult result = await PrepareModelsAsync(repo.RegionAt(nx, ny), thingsOnly, token);
            Debug.Log($"PLACE_MODELS at={nx},{ny} things_only={thingsOnly} ok={result?.Ok} cached={result?.Cached} generated={result?.Timings.Count} seconds={clock.Elapsed.TotalSeconds:F1}");
            return true;
        }

        /// <summary>Everything that is done right now, models last; "" when nothing is.</summary>
        private string PlacesWork => string.Join("; ", new[] { _showing, _writing, _making }.Where(t => t.Work.Length > 0)
            .Select(t => $"({t.At.x}, {t.At.y}): {t.Work}"));

        private string WorkAt(int x, int y) =>
            _showing.Serves(x, y) ? _showing.Work : _writing.Serves(x, y) ? _writing.Work : _making.Serves(x, y) ? _making.Work : null;

        private int ModelTries(RegionRecord region) => _modelTries.TryGetValue(region.Id, out int n) ? n : 0;

        private async Task<PreparationResult> PrepareModelsAsync(RegionRecord region, bool thingsOnly, CancellationToken token)
        {
            while (_sceneAssets.IsPreparingBackground || _bagIsWaiting) await Awaitable.NextFrameAsync(token);
            using (var stop = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                _modelsCts = stop;
                try
                {
                    RegionAppearancePlan plan = RegionAppearancePlan.Build(_repo, region.Id);
                    _makingPeople = !thingsOnly && _sceneAssets.IsReady(plan.Things());
                    if (thingsOnly) plan = plan.Things();
                    Task<PreparationResult> preparing;
                    using (PlanOf(region.Id, null)?.Doing()) preparing = _sceneAssets.PrepareRegionAsync(plan, stop.Token, background: true);
                    if (IsUrgent(region)) await RaiseModelsAsync(token);
                    PreparationResult result = await preparing;
                    // Without the AI service a stored animation cannot be shown: that is a failed try too, or it would be tried forever.
                    if (!thingsOnly) ClosePlan(region.Id);
                    if (result.Ok && _sceneAssets.IsReady(plan)) _modelTries.Remove(region.Id);
                    else _modelTries[region.Id] = ModelTries(region) + 1;
                    return result;
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; } // Another place is wanted first.
                finally
                {
                    _modelsCts = null;
                    _makingPeople = false;
                    // Wanted models may have pushed the language model out of memory: load it again for the next talk.
                    if (IsUrgent(region) && (PendingAppearances == 0 || region == _repo?.CurrentRegion)) _ = WakeStorytellerAsync();
                }
            }
        }

        // ---------------- The job list ----------------

        /// <summary>So many unwritten places are announced to the orchestrator.</summary>
        private const int PlansAhead = 4;

        private readonly Dictionary<(int x, int y), PlaceJobs> _plans = new Dictionary<(int x, int y), PlaceJobs>();
        /// <summary>The map of the place that is being built.</summary>
        private (int x, int y, GridMap map)? _sketch;
        private GridMap _sketchMade;

        /// <param name="corrected">What the place needs, if that became known just now.</param>
        private PlaceJobs PlanOf(string regionId, RegionAppearancePlan corrected)
        {
            if (!_repo.Regions.TryGetValue(regionId, out RegionRecord region) || !_plans.TryGetValue((region.PlaceX, region.PlaceY), out PlaceJobs plan)) return null;
            if (corrected != null) plan.IsWritten(MissingModels(corrected));
            return plan;
        }

        private void ClosePlan(string regionId)
        {
            if (PlanOf(regionId, null) is not PlaceJobs plan) return;
            _ = plan.CloseAsync();
            RegionRecord region = _repo.Regions[regionId];
            _plans.Remove((region.PlaceX, region.PlaceY));
        }

        private List<AppearanceRequest> MissingModels(RegionAppearancePlan plan) =>
            plan.Unique.Where(r => _sceneAssets.FinishedModel(r.Key, r.Kind == AppearanceKind.Character) == null).ToList();

        /// <summary>While the place is still being built: its things are known from the map. Each map is tried once.</summary>
        private async Task<bool> MakeSketchedAsync(WorldRepository repo, CancellationToken token)
        {
            if (!(_sketch is (int x, int y, GridMap map)) || map == _sketchMade || _sceneAssets.IsPreparingBackground || _bagIsWaiting) return false;
            _sketchMade = map;
            _making.Begin(x, y, "making its things");
            using (var stop = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                _modelsCts = stop;
                try { await MakeEarlyAsync(repo, map, _plans[(x, y)], stop.Token); }
                finally { _modelsCts = null; }
            }
            return true;
        }

        /// <summary>Makes the things of a map before the place is finished. What does not work out is made again later.</summary>
        private async Task MakeEarlyAsync(WorldRepository repo, GridMap map, PlaceJobs plan, CancellationToken token)
        {
            try
            {
                _sceneAssets.BindWorld(repo);
                await ArtDirector.EnsureAsync(_owner?.Client, repo.Campaign, token); // Every picture needs it.
                var clock = System.Diagnostics.Stopwatch.StartNew();
                PreparationResult result;
                using (plan.Doing()) result = await _sceneAssets.PrepareRegionAsync(RegionAppearancePlan.OfMap(map, repo.Campaign), token, background: true);
                Debug.Log($"PLACE_MODELS early place=\"{map.Name}\" ok={result.Ok} cached={result.Cached} generated={result.Timings.Count} seconds={clock.Elapsed.TotalSeconds:F1}");
            }
            catch (OperationCanceledException) { }
            catch (Exception error) { Debug.LogWarning("PLACE_MODELS early failed: " + error.Message); }
        }

        /// <summary>The wanted place; and while the language model has made room anyway, new things right here.</summary>
        private bool IsUrgent(RegionRecord region) =>
            _wantedPlace != null && (_wantedPlace == (region.PlaceX, region.PlaceY) || region == _repo?.CurrentRegion);

        private async Task RaiseModelsAsync(CancellationToken token)
        {
            try { await _sceneAssets.PromoteBackgroundAsync(token); }
            catch (Exception error) when (!token.IsCancellationRequested) { Debug.LogWarning("PLACES raise failed: " + error.Message); }
        }

        /// <summary>The player keeps pushing against the closed border of this square.</summary>
        private void WantPlace(int x, int y)
        {
            float now = Time.realtimeSinceStartup;
            if (_pushedPlace != (x, y) || now - _lastPush > 0.5f) _pushedSince = now;
            _pushedPlace = (x, y);
            _lastPush = now;
            if (_wantedPlace == (x, y) || now - _pushedSince < 1f) return;
            _wantedPlace = (x, y);
            if (_friend != null) _ = DoAsync(new PlayerCommand { Kind = CommandKind.WantPlace, X = x, Y = y });
            _bagCts?.Cancel();
            if (_modelsCts == null) return;
            if (_making.Serves(x, y)) _ = RaiseModelsAsync(_placesCts.Token);
            else _modelsCts.Cancel(); // What is finished stays stored.
        }

        private void ShowEntitiesOf(ShownPlace place)
        {
            RegionAppearancePlan plan = RegionAppearancePlan.Build(_repo, place.Region.Id);
            if (place.Entities != null) Destroy(place.Entities);
            place.Bodies.Clear();
            place.Crowd = CrowdOf(place.Region);
            place.Entities = new GameObject("Entities");
            place.Entities.transform.SetParent(place.View.Root.transform, false);
            PlaceGround ground = place.View.Ground;
            lock (_repo.SyncRoot)
                ForEachEntity(place.Region, (id, kind, label, subtitle, position, footprint, rotation, solid, fitAs) =>
                {
                    if (id == _repo.PlayerId) return;
                    bool moves = kind == WorldObjectKind.Npc || kind == WorldObjectKind.Monster || kind == WorldObjectKind.Player;
                    var go = new GameObject(label);
                    go.transform.SetParent(place.Entities.transform, false);
                    go.transform.localPosition = OnGround(ground, position);
                    float yaw = moves ? _repo.Characters[id].FacingYaw : 0f;
                    if (moves) go.transform.localRotation = Quaternion.Euler(0f, yaw, 0f);
                    if (!_sceneAssets.TrySpawn(plan, id, go.transform, footprint, rotation, fitAs, out _)) Destroy(go);
                    else if (moves)
                        place.Bodies[id] = new DistantBody
                        {
                            Root = go.transform, Motion = go.GetComponentInChildren<CharacterMotion>(), ShouldBe = go.transform.localPosition, ShouldYaw = yaw
                        };
                });
        }

        /// <summary>Another number as soon as somebody or something in the place came, went, fell or got up.</summary>
        private int CrowdOf(RegionRecord region)
        {
            int all = 0;
            lock (_repo.SyncRoot)
                ForEachEntity(region, (id, kind, label, subtitle, position, footprint, rotation, solid, fitAs) =>
                {
                    if (id != _repo.PlayerId) all += id.GetHashCode() * 31 + (int)kind;
                });
            return all;
        }

        private static Vector3 OnGround(PlaceGround ground, Vec3Data p) =>
            new Vector3(p.X, ground.HeightAt(p.X, p.Z) + Mathf.Max(0f, p.Y), p.Z);

        // ---------------- Borders ----------------

        /// <summary>Written, built, and its models are there (or were given up after two tries).</summary>
        public bool IsPlaceReady(int x, int y)
        {
            RegionRecord region = _repo?.RegionAt(x, y);
            return region != null && IsPlaceShown(region) && _places[(x, y)].Things != null &&
                   (ModelTries(region) >= MaxModelTries || _sceneAssets.IsReady(RegionAppearancePlan.Build(_repo, region.Id)));
        }

        /// <summary>The player stepped over the border: go on into the next place, or stop there.</summary>
        private Vector3 CrossBorder(Vector3 position)
        {
            const float half = Place * 0.5f;
            int dx = position.x > half ? 1 : position.x < -half ? -1 : 0, dy = position.z > half ? 1 : position.z < -half ? -1 : 0;
            if (dx == 0 && dy == 0) return position;
            RegionRecord here = _repo.CurrentRegion;
            int x = here.PlaceX + dx, y = here.PlaceY + dy;
            if (WorldAtlas.Inside(x, y) && IsPlaceReady(x, y))
            {
                EnterNextPlace(_repo.RegionAt(x, y), dx, dy, position);
                return _playerObject.transform.position;
            }
            if (WorldAtlas.Inside(x, y) && (dx == 0 || dy == 0)) WantPlace(x, y); // A corner is not meant.
            if (Time.realtimeSinceStartup > _borderMessageUntil - 2.5f)
            {
                _borderMessage = !WorldAtlas.Inside(x, y) ? "The world ends here."
                    : $"Square ({x}, {y}) is not ready yet" + (WorkAt(x, y) is string work ? ": " + work + "…" : ".");
                _borderMessageUntil = Time.realtimeSinceStartup + 3f;
            }
            const float stop = half - 0.05f;
            return new Vector3(Mathf.Clamp(position.x, -stop, stop), position.y, Mathf.Clamp(position.z, -stop, stop));
        }

        private void EnterNextPlace(RegionRecord next, int dx, int dy, Vector3 position)
        {
            var shift = new Vector3(-dx * Place, 0f, -dy * Place);
            position += shift;
            bool first = next.Unvisited;
            if (_wantedPlace != null) _ = WakeStorytellerAsync();
            _wantedPlace = null;
            _borderMessageUntil = 0f;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var enter = new PlayerCommand { Kind = CommandKind.EnterPlace, Target = next.Id, At = new Vec3Data(position.x, 0f, position.z), Followers = TakeFollowersAlong(shift) };
            if (_friend != null) // At once here; the host does the same a moment later.
                lock (_repo.SyncRoot)
                {
                    next.Unvisited = false;
                    foreach (PlayerCommand.Follower npc in enter.Followers) (_repo.Characters[npc.Id].RegionId, _repo.Characters[npc.Id].Position) = (next.Id, npc.At);
                    _repo.MovePlayer(next.Id, new Vec3Data(position.x, 0f, position.z));
                }
            _ = DoAsync(enter);
            _groundRegionId = next.Id; // Same height on both sides of the border.
            _camera.Shift(shift);
            _tracks?.Shift(shift);
            _mainCamera.transform.position += shift;
            _selectedTarget = null;
            _activeNpcConversationId = "";
            Rebuild3DRegionScene(RegionAppearancePlan.Build(_repo, next.Id), allowPending: true);
            _narratorBanner = $"{next.Name} — {next.Summary}";
            AppendFeed(first ? $"[New place] {next.Name}. {next.Summary}" : $"[Place] {next.Name}");
            if (first && _voiceEnabled) _ = SpeakTextAsync(_narratorBanner);
            Debug.Log($"PLACE_ENTERED at={next.PlaceX},{next.PlaceY} name=\"{next.Name}\" first={first} ms={clock.ElapsedMilliseconds}");
        }

        // ---------------- Walking ----------------

        /// <summary>One step on the land, on bridges and into buildings; slides along walls. False when blocked.</summary>
        private bool WalkStep(Vector3 direction, float speed)
        {
            PlaceGround ground = CurrentGround;
            Vector3 from = _playerObject.transform.position;
            float height = ground.HeightAt(from.x, from.z);
            bool onLand = _groundY < height + 0.1f;
            float rise = (ground.HeightAt(from.x + direction.x * 0.5f, from.z + direction.z * 0.5f) - height) * 2f;
            if (onLand && rise > 0f) speed /= 1f + 1.4f * rise;
            if (onLand && ground.WaterAt(from.x, from.z) > height + 1f) speed *= 0.45f;
            speed = SpeedAmongBodies(from, direction, Push.Push(from, direction, speed));
            Vector3 step = direction * (speed * Time.deltaTime);
            return TryStep(ground, from, step, onLand) || TryStep(ground, from, new Vector3(step.x, 0f, 0f), onLand) ||
                   TryStep(ground, from, new Vector3(0f, 0f, step.z), onLand);
        }

        private bool TryStep(PlaceGround ground, Vector3 from, Vector3 step, bool onLand)
        {
            if (step.sqrMagnitude < 1e-9f || !CanStand(ground, from, from + step, onLand)) return false;
            Vector3 position = CrossBorder(from + step);
            _playerObject.transform.position = position;
            StandOnGround();
            StorePlayerPosition(position);
            return true;
        }

        private void StorePlayerPosition(Vector3 position)
        {
            Vec3Data stored = _repo.Player?.Position;
            if (stored == null) return;
            stored.X = position.x; // The height comes from the ground.
            stored.Y = 0f;
            stored.Z = position.z;
        }

        private bool CanStand(PlaceGround ground, Vector3 from, Vector3 to, bool onLand)
        {
            Vector3 way = (to - from).normalized * 0.5f;
            if (onLand && (ground.HeightAt(from.x + way.x, from.z + way.z) - ground.HeightAt(from.x, from.z)) * 2f > 1.8f) return false; // A cliff.
            if (WouldCollideWithSolidProp(_repo.CurrentRegion, to, 0.55f)) return false;
            if (Push.Blocks(to, to - from) || BodyBlocks(from, to)) return false;
            return !TouchesStructure(to) || TouchesStructure(from); // Never stuck inside something.
        }

        private bool TouchesStructure(Vector3 at)
        {
            float feet = _groundY + _jumpOffset;
            return Physics.CheckCapsule(new Vector3(at.x, feet + 0.8f, at.z), new Vector3(at.x, feet + 1.5f, at.z), 0.32f,
                1 << StructureLayer, QueryTriggerInteraction.Ignore);
        }

        /// <summary>Feet on the land, the floor or the bridge below; a drop becomes a fall.</summary>
        private void StandOnGround()
        {
            Vector3 at = _playerObject.transform.position;
            PlaceGround ground = CurrentGround;
            float height = ground.HeightAt(at.x, at.z);
            float water = ground.WaterAt(at.x, at.z);
            if (water > height + 1.2f) height = water - 1.2f; // Swimming.
            float floor = 0f;
            if (Physics.Raycast(new Vector3(at.x, _groundY + _jumpOffset + 0.75f, at.z), Vector3.down, out RaycastHit hit, 60f,
                    1 << StructureLayer | 1 << LooseThing.Layer, QueryTriggerInteraction.Ignore) && hit.point.y > height)
            {
                height = hit.point.y;
                floor = height - ground.HeightAt(at.x, at.z);
            }
            _repo.SetFloor(_repo.PlayerId, floor);
            float drop = _groundY - height;
            if (_jumpOffset > 0f || drop > 0.6f) _jumpOffset = Mathf.Max(0f, _jumpOffset + drop);
            _groundY = height;
            at.y = _groundY + _jumpOffset;
            _playerObject.transform.position = at;
        }

        // ---------------- HUD ----------------

        private void UpdatePlacesStatus()
        {
            float now = Time.realtimeSinceStartup;
            if (now < _placesStatusAt) return;
            _placesStatusAt = now + 1f;
            RegionRecord here = _repo.CurrentRegion;
            if (here?.Map == null) return;
            int ready = 0, all = 0;
            for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
            {
                if (dx == 0 && dy == 0 || !WorldAtlas.Inside(here.PlaceX + dx, here.PlaceY + dy)) continue;
                all++;
                if (IsPlaceReady(here.PlaceX + dx, here.PlaceY + dy)) ready++;
            }
            bool waiting = _modelsCts != null && !string.IsNullOrEmpty(_sceneAssets.Background.Status?.WaitingReason);
            string work = PlacesWork;
            work = work.Length > 0 ? " — " + work + (waiting ? " (waits for free memory; walk to a border to make that place now)" : "")
                : InConversation || _busy ? " — paused while you talk" : "";
            _placesStatus = ready == all ? "" : $"Square ({here.PlaceX}, {here.PlaceY}), {ready} of {all} around it ready{work}";
        }

        private void DrawBorderMessage()
        {
            if (Time.realtimeSinceStartup < _borderMessageUntil)
                DrawBox(new Rect(Screen.width * 0.5f - 230f, Screen.height * 0.62f, 460f,
                    TextHeight(_borderMessage, _bannerStyle, 460f, 34f)), _borderMessage, _bannerStyle);
        }

        // ---------------- Play-tests ----------------

        public Vector3 PlayerPosition => _playerObject != null ? _playerObject.transform.position : Vector3.zero;

        public void PlacePlayerForTest(Vector3 position)
        {
            _groundY = position.y + 0.5f;
            _playerObject.transform.position = position;
            StandOnGround();
            _jumpOffset = _jumpVelocity = 0f;
            StorePlayerPosition(position);
        }

        public void ResumePlacesForTest()
        {
            _placesSuspended = false;
            _placesCts = null;
            StartPlacesWork();
        }

        /// <summary>Walks to a border and over it as soon as the place behind it is ready.</summary>
        public IEnumerator WalkToNextPlaceForTest(float timeoutSeconds)
        {
            float until = Time.realtimeSinceStartup + timeoutSeconds;
            RegionRecord start = _repo.CurrentRegion;
            while (_repo.RegionAt(start.PlaceX + 1, start.PlaceY) == null && Time.realtimeSinceStartup < until) yield return null;
            (int dx, int dy)? way = (1, 0);
            foreach ((string _, int dx, int dy) in WorldAtlas.Sides)
                if (IsPlaceReady(start.PlaceX + dx, start.PlaceY + dy)) way = (dx, dy);
            float side = 0f, turned = 0f;
            Vector3 last = _playerObject.transform.position;
            while (way != null && _repo.CurrentRegion == start && Time.realtimeSinceStartup < until)
            {
                // Around obstacles: a little sideways whenever it does not get on.
                Vector3 at = _playerObject.transform.position;
                if (Time.realtimeSinceStartup > turned)
                {
                    bool atBorder = Mathf.Max(Mathf.Abs(at.x), Mathf.Abs(at.z)) > Place * 0.5f - 1f;
                    side = !atBorder && (at - last).magnitude < 1f ? (side <= 0f ? 1.5f : -1.5f) : 0f;
                    last = at;
                    turned = Time.realtimeSinceStartup + 0.8f;
                }
                WalkOverride = new Vector2(way.Value.dx + way.Value.dy * side, way.Value.dy + way.Value.dx * side).normalized;
                yield return null;
            }
            WalkOverride = null;
        }
    }
}
