using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using EchoCradle.CharacterPreview;
using EchoCradle.Orchestration;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// Unity host for scene appearances. <see cref="PrepareRegionAsync"/> makes every
    /// appearance of a region generated, stored and imported before the region is built;
    /// <see cref="TrySpawn"/> then clones the decoded template synchronously. One decoded
    /// template per GLB hash is kept (meshes/materials/textures shared by clones) and
    /// released when no longer needed. Main thread only.
    /// One foreground preparation (loading screen, blocking priority) and one background
    /// preparation (nearby areas, background priority) may run at the same time; they share
    /// the store and <see cref="AppearanceClaims"/>, so no appearance is generated twice at once.
    /// </summary>
    public sealed class SceneAssetLibrary : MonoBehaviour
    {
        public const string VisualName = "GeneratedVisual";

        public enum Stage
        {
            Idle,
            Checking,
            Importing
        }

        /// <summary>Progress of one preparation (the loading screen reads the foreground one).</summary>
        public sealed class Progress
        {
            public Stage CurrentStage { get; internal set; }
            public int ImportIndex { get; internal set; }
            public int ImportTotal { get; internal set; }
            public string RegionId { get; internal set; } = "";
            internal RegionAssetPreparer Preparer;
            public PreparationStatus Status => Preparer?.Status;
            public double Now => Preparer?.Now ?? 0d;
        }

        private readonly Dictionary<string, GlbTemplate> _templates = new Dictionary<string, GlbTemplate>(StringComparer.Ordinal);
        private readonly Progress _foreground = new Progress();
        private readonly Progress _background = new Progress();
        private Transform _holder;
        private SceneAssetStore _store;
        private AppearanceClaims _claims = new AppearanceClaims();
        private RegionAssetPreparer _preparer;
        /// <summary>A fresh background preparer per preparation, so a promotion (travel) never outlives it.</summary>
        private Func<RegionAssetPreparer> _createBackgroundPreparer;
        private WorldRepository _repo;
        private OrchestratorClient _client;
        private string _imagePipelineId = "";
        private string _meshPipelineId = "";
        private string _unavailableReason = "The local AI orchestrator is not running, so 3D models cannot be generated.";
        private int _epoch;
        private bool _preparing;
        private bool _preparingBackground;

        /// <summary>Checking covers both the stored-asset pass and generation (see Status). Foreground.</summary>
        public Stage CurrentStage => _foreground.CurrentStage;
        public int ImportIndex => _foreground.ImportIndex;
        public int ImportTotal => _foreground.ImportTotal;
        public PreparationStatus Status => _foreground.Status ?? _preparer?.Status;
        public double Now => _preparer?.Now ?? 0d;
        /// <summary>The nearby-area (background) preparation, for the HUD and travel hand-off.</summary>
        public Progress Background => _background;
        public Progress Foreground => _foreground;
        public bool IsPreparingBackground => _preparingBackground;
        public AppearanceClaims Claims => _claims;
        /// <summary>Generation attempts started by both preparations.</summary>
        public int GenerationsStarted { get; private set; }
        public int BackgroundGenerationsStarted { get; private set; }
        public int ForegroundGenerationsStarted => GenerationsStarted - BackgroundGenerationsStarted;
        public int ImportsCompleted { get; private set; }
        public int DecodedTemplateCount => _templates.Count;
        public string MeshPipelineId => _meshPipelineId;
        public string ImagePipelineId => _imagePipelineId;
        public string StoreFolder => _store?.Folder ?? "";
        public int StoredCount => _store?.Count ?? 0;

        private void Awake()
        {
            var holder = new GameObject("SceneAssetTemplates");
            holder.SetActive(false);
            holder.transform.SetParent(transform, false);
            _holder = holder.transform;
        }

        /// <summary>Generation needs both visual stages on real (non-placeholder) pipelines.</summary>
        public void Configure(OrchestratorClient client, string imagePipelineId, string meshPipelineId)
        {
            _client = client;
            _imagePipelineId = imagePipelineId ?? "";
            _meshPipelineId = meshPipelineId ?? "";
            if (client == null)
                _unavailableReason = "The local AI orchestrator is not running, so 3D models cannot be generated.";
            else if (_imagePipelineId.Length == 0 || _meshPipelineId.Length == 0)
                _unavailableReason = "The orchestrator did not report image and 3D pipelines.";
            else if (IsPlaceholder(_imagePipelineId) || IsPlaceholder(_meshPipelineId))
                _unavailableReason = "The configured visual pipelines are placeholders (" + _imagePipelineId + ", " +
                                     _meshPipelineId + "); real 3D models cannot be generated.";
            else if (Array.IndexOf(ContractMeshPipelines, _meshPipelineId) < 0)
                _unavailableReason = "The selected 3D pipeline " + _meshPipelineId +
                                     " does not produce normalised scene meshes (needs " + string.Join(" or ", ContractMeshPipelines) + ").";
            else _unavailableReason = "";
            if (_repo != null) CreatePreparer();
        }

        /// <summary>Reconstruction pipelines that emit the echocradle-scene-mesh/1 contract (TripoSR does not).</summary>
        public static readonly string[] ContractMeshPipelines = { "trellis-image-large:cuda", "triposg:cuda" };

        public static bool IsPlaceholder(string pipelineId) =>
            pipelineId != null && pipelineId.StartsWith("placeholder", StringComparison.OrdinalIgnoreCase);

        /// <summary>Binds to a world; another save slot releases every template.</summary>
        public void BindWorld(WorldRepository repo)
        {
            if (repo == null) throw new ArgumentNullException(nameof(repo));
            if (string.IsNullOrWhiteSpace(repo.SaveFolder)) throw new InvalidOperationException("World has no save folder.");
            var store = new SceneAssetStore(repo.SaveFolder);
            bool sameSlot = _store != null && string.Equals(store.Folder, _store.Folder, StringComparison.OrdinalIgnoreCase);
            _repo = repo;
            if (!sameSlot)
            {
                ReleaseAll();
                _store = store;
                _claims = new AppearanceClaims();
            }
            try { _store.Load(); }
            catch (Exception error) { Debug.LogWarning("Scene asset index unreadable; treating it as empty: " + error.Message); }
            // Same slot: keep the preparers, a background preparation may be running on them.
            if (!sameSlot || _preparer == null) CreatePreparer();
        }

        private void CreatePreparer()
        {
            if (_store == null) return;
            int epoch = _epoch;
            RegionAssetPreparer Create(OrchestratorPriority priority, string tag)
            {
                ISceneAssetGenerator generator = _unavailableReason.Length == 0
                    ? new OrchestratorSceneAssetGenerator(_client, _imagePipelineId, priority)
                    : null;
                return new RegionAssetPreparer(_store, generator, _unavailableReason,
                    log: line => Debug.Log(tag + line), accept: (request, glb, token) => AcceptGeneratedAsync(glb, epoch, token),
                    claims: _claims);
            }
            _preparer = Create(OrchestratorPriority.Blocking, "SCENE_ASSET ");
            _preparer.PromoteWhenWaiting = true;
            _createBackgroundPreparer = () => Create(OrchestratorPriority.Background, "SCENE_ASSET_BG ");
        }

        /// <summary>True when every appearance of the plan is stored (decoded or not).</summary>
        public bool IsStored(RegionAppearancePlan plan)
        {
            if (plan == null || _store == null) return false;
            foreach (AppearanceRequest request in plan.Unique)
                if (!_store.TryGet(request.Key, out SceneAssetIndexEntry e) || e.Status != SceneAssetIndexEntry.StatusReady)
                    return false;
            return true;
        }

        /// <summary>How many of the given appearance keys are stored ready.</summary>
        public int CountStored(IEnumerable<string> keys)
        {
            if (_store == null || keys == null) return 0;
            int count = 0;
            foreach (string key in keys)
                if (_store.TryGet(key, out SceneAssetIndexEntry e) && e.Status == SceneAssetIndexEntry.StatusReady) count++;
            return count;
        }

        /// <summary>The player now waits for the running background preparation: raise it to blocking.</summary>
        public Task PromoteBackgroundAsync(CancellationToken token) =>
            _background.Preparer == null ? Task.CompletedTask : _background.Preparer.PromoteAsync(token);

        /// <summary>True when every appearance of the plan is stored and decoded.</summary>
        public bool IsReady(RegionAppearancePlan plan)
        {
            if (plan == null || _store == null) return false;
            foreach (AppearanceRequest request in plan.Unique)
            {
                if (!_store.TryGet(request.Key, out SceneAssetIndexEntry e) || e.Status != SceneAssetIndexEntry.StatusReady ||
                    !_templates.ContainsKey(e.Sha256))
                    return false;
            }
            return true;
        }

        /// <summary>
        /// Generates (or reuses) and imports every appearance of the plan. Returns a failure
        /// for the loading screen; throws only on cancellation.
        /// </summary>
        /// <param name="background">Nearby-area preparation at background priority (no loading screen).</param>
        public async Task<PreparationResult> PrepareRegionAsync(RegionAppearancePlan plan, CancellationToken token,
            bool background = false)
        {
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            if (_preparer == null) throw new InvalidOperationException("BindWorld must be called first.");
            if (background ? _preparingBackground : _preparing)
                throw new InvalidOperationException("A region is already being prepared.");
            if (background) _preparingBackground = true;
            else _preparing = true;
            int epoch = _epoch;
            RegionAssetPreparer preparer = background ? _createBackgroundPreparer() : _preparer;
            Progress progress = background ? _background : _foreground;
            progress.Preparer = preparer;
            progress.RegionId = plan.RegionId;
            SceneAssetStore store = _store;
            try
            {
                // A stored file that no longer imports is forgotten and regenerated once.
                for (int pass = 1; ; pass++)
                {
                    progress.CurrentStage = Stage.Checking;
                    int before = preparer.GenerationsStarted;
                    // The loading screen reads Status: GenerateIndex > 0 means generation is running.
                    PreparationResult result;
                    try
                    {
                        result = await preparer.PrepareAsync(plan.Unique, token, sha => _templates.ContainsKey(sha));
                    }
                    finally
                    {
                        GenerationsStarted += preparer.GenerationsStarted - before;
                        if (background) BackgroundGenerationsStarted += preparer.GenerationsStarted - before;
                    }
                    if (!result.Ok) return result;
                    CheckEpoch(epoch, token);

                    progress.CurrentStage = Stage.Importing;
                    progress.ImportTotal = plan.Unique.Count;
                    progress.ImportIndex = 0;
                    AppearanceRequest broken = null;
                    string brokenError = "";
                    foreach (AppearanceRequest request in plan.Unique)
                    {
                        progress.ImportIndex++;
                        if (!store.TryGet(request.Key, out SceneAssetIndexEntry entry) || entry.Status != SceneAssetIndexEntry.StatusReady)
                        {
                            broken = request;
                            brokenError = "stored row disappeared";
                            break;
                        }
                        if (_templates.ContainsKey(entry.Sha256)) continue;
                        try
                        {
                            string sha = entry.Sha256;
                            byte[] bytes = await Task.Run(() =>
                            {
                                byte[] b = store.ReadVerifiedGlb(sha);
                                SceneMeshValidator.ValidateStrict(b, null);
                                return b;
                            }, token);
                            await ImportTemplateAsync(sha, bytes, epoch, token);
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested || epoch != _epoch)
                        {
                            throw;
                        }
                        catch (Exception error)
                        {
                            broken = request;
                            brokenError = error.Message;
                            break;
                        }
                    }
                    if (broken == null) return result;
                    Debug.LogWarning("SCENE_ASSET stored model for '" + broken.DisplayName + "' did not import (" + brokenError +
                                     "); regenerating it.");
                    try { store.Forget(broken.Key); }
                    catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
                    {
                        result.Failure = new PreparationFailure(broken, "Cannot write the 3D asset folder: " + error.Message, 0);
                        return result;
                    }
                    if (pass >= 3)
                    {
                        result.Failure = new PreparationFailure(broken, "3D model import keeps failing: " + brokenError, pass);
                        return result;
                    }
                }
            }
            finally
            {
                if (background) _preparingBackground = false;
                else _preparing = false;
                progress.CurrentStage = Stage.Idle;
            }
        }

        /// <summary>Trial import of a freshly generated mesh; failures make the preparer try the next seed.</summary>
        private async Task AcceptGeneratedAsync(byte[] glb, int epoch, CancellationToken token)
        {
            string sha = SceneAppearance.Sha256Hex(glb);
            if (_templates.ContainsKey(sha)) return;
            try
            {
                await ImportTemplateAsync(sha, glb, epoch, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested || epoch != _epoch)
            {
                throw;
            }
            catch (Exception error)
            {
                throw new InvalidDataException("Generated mesh did not import: " + error.Message);
            }
        }

        private async Task ImportTemplateAsync(string sha, byte[] bytes, int epoch, CancellationToken token)
        {
            CheckEpoch(epoch, token);
            GlbTemplate template = await GlbTemplate.CreateAsync(bytes, _holder, "SceneAsset:" + sha.Substring(0, 12),
                SceneAssetStore.MaxGlbBytes);
            if (epoch != _epoch || this == null)
            {
                template.Dispose(); // Stale: world switched or library destroyed during import.
                throw new OperationCanceledException("World changed during import.");
            }
            if (_templates.ContainsKey(sha))
            {
                // Imported meanwhile by the other preparation: keep the one clones may already use.
                template.Dispose();
                return;
            }
            _templates[sha] = template;
            ImportsCompleted++;
            Debug.Log("SCENE_ASSET_IMPORTED sha=" + sha + " triangles=" + template.TriangleCount +
                      " bounds=" + template.LocalBounds.size.ToString("F3"));
        }

        private void CheckEpoch(int epoch, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (epoch != _epoch) throw new OperationCanceledException("World changed during preparation.");
        }

        /// <summary>
        /// Clones the entity's decoded appearance under <paramref name="root"/>, fitted into
        /// <paramref name="footprint"/> with <paramref name="rotation"/>. Returns false when the
        /// plan has no ready template for the entity (the caller must not show the region).
        /// </summary>
        public bool TrySpawn(RegionAppearancePlan plan, string entityId, Transform root, Vector3 footprint,
            Quaternion rotation, AppearanceKind? fitAs, out Bounds fittedBounds)
        {
            fittedBounds = default;
            if (plan == null || root == null || _store == null || !plan.TryGet(entityId, out AppearanceRequest request)) return false;
            if (!_store.TryGet(request.Key, out SceneAssetIndexEntry entry) || entry.Status != SceneAssetIndexEntry.StatusReady ||
                !_templates.TryGetValue(entry.Sha256, out GlbTemplate template))
                return false;
            SceneAssetPlacement placement;
            try { placement = SceneAssetFit.Compute(footprint, template.LocalBounds, fitAs ?? request.Kind, rotation); }
            catch (InvalidDataException error)
            {
                Debug.LogWarning("SCENE_ASSET fit rejected for " + entityId + ": " + error.Message);
                return false;
            }
            GameObject visual = template.Spawn(root);
            visual.name = VisualName;
            visual.transform.localPosition = placement.LocalPosition;
            visual.transform.localRotation = placement.LocalRotation;
            visual.transform.localScale = new Vector3(placement.Scale, placement.Scale, placement.Scale);
            fittedBounds = placement.FittedBounds;
            return true;
        }

        /// <summary>
        /// Releases decoded templates used by none of <paramref name="plans"/> (after the new region
        /// is built: the current region plus the nearby areas prepared for instant travel).
        /// </summary>
        public void RetainOnly(params RegionAppearancePlan[] plans)
        {
            if (_store == null) return;
            var keep = new HashSet<string>(StringComparer.Ordinal);
            foreach (RegionAppearancePlan plan in plans)
            {
                if (plan == null) continue;
                foreach (AppearanceRequest request in plan.Unique)
                    if (_store.TryGet(request.Key, out SceneAssetIndexEntry e) && e.Status == SceneAssetIndexEntry.StatusReady)
                        keep.Add(e.Sha256);
            }
            var drop = new List<string>();
            foreach (string sha in _templates.Keys) if (!keep.Contains(sha)) drop.Add(sha);
            foreach (string sha in drop)
            {
                _templates[sha].Dispose();
                _templates.Remove(sha);
            }
        }

        public List<SceneAssetIndexEntry> StoredEntries() => _store?.Snapshot() ?? new List<SceneAssetIndexEntry>();

        private void ReleaseAll()
        {
            _epoch++;
            foreach (GlbTemplate template in _templates.Values) template.Dispose();
            _templates.Clear();
        }

        private void OnDestroy()
        {
            ReleaseAll();
            _preparer = null;
            _createBackgroundPreparer = null;
            _store = null;
        }
    }
}
