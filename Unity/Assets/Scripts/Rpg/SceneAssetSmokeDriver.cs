using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// Opt-in real-service play-test (--scene-asset-smoke): creates a world (or loads
    /// --scene-asset-smoke-load &lt;slot&gt;), waits for the loading screen to finish, captures
    /// screenshots, selects and interacts with a generated prop and NPC through the normal
    /// raycast/interaction paths, saves and writes scene-asset-smoke.json. No fakes.
    /// With --scene-asset-smoke-nextarea it instead measures background preparation of the
    /// next area: NPC chats while the frontier region is authored and its models are built,
    /// then travel through that exit (loading screen? generation calls? arrival time?).
    /// With --scene-asset-smoke-motion it stops after the animation checks (walk, run, jump).
    /// </summary>
    public sealed class SceneAssetSmokeDriver : MonoBehaviour
    {
        private EchoCradleGameController _game;
        private string _out;
        private int _shot;

        private IEnumerator Start()
        {
            _game = GetComponent<EchoCradleGameController>();
            string[] args = Environment.GetCommandLineArgs();
            _out = Path.GetFullPath(Arg(args, "--scene-asset-smoke-output") ??
                                    Path.Combine(Application.persistentDataPath, "SceneAssetSmoke", DateTime.UtcNow.ToString("yyyyMMdd-HHmmss")));
            Directory.CreateDirectory(_out);
            string load = Arg(args, "--scene-asset-smoke-load");
            string theme = Arg(args, "--scene-asset-smoke-theme") ?? "Overgrown clockwork marsh kingdom";
            uint seed = uint.TryParse(Arg(args, "--scene-asset-smoke-seed"), out uint s) ? s : 4242u;
            var report = new JObject { ["mode"] = load == null ? "new_world" : "load", ["theme"] = theme, ["seed"] = seed,
                ["startedUtc"] = DateTime.UtcNow.ToString("O") };
            var steps = new JArray();
            report["steps"] = steps;
            Debug.Log("SCENE_ASSET_SMOKE_START " + _out);

            float boot = Time.realtimeSinceStartup + 300f;
            while (!_game.CompanionReady && Time.realtimeSinceStartup < boot) yield return new WaitForSeconds(0.5f);
            report["companionReady"] = _game.CompanionReady;
            report["objectMeshPipeline"] = _game.SceneAssets.ObjectMeshPipelineId;
            report["livingMeshPipeline"] = _game.SceneAssets.LivingMeshPipelineId;
            report["imagePipeline"] = _game.SceneAssets.ImagePipelineId;

            float started = Time.realtimeSinceStartup;
            Task enter = load != null
                ? _game.LoadSavedWorldAsync(load)
                : _game.CreateCampaignWorldAsync("Aldric", theme, "Wandering Tinkerer", "Vesper", seed);
            float nextShot = Time.realtimeSinceStartup + 20f;
            bool preparingShot = false;
            while (!enter.IsCompleted)
            {
                if (_game.Phase == GamePhase.PreparingRegion && (!preparingShot || Time.realtimeSinceStartup >= nextShot))
                {
                    StartCoroutine(Shot("loading"));
                    preparingShot = true;
                    nextShot = Time.realtimeSinceStartup + 300f;
                }
                if (_game.PendingPreparationFailure != null)
                {
                    steps.Add(new JObject { ["step"] = "preparation_blocked", ["ok"] = false, ["error"] = _game.PendingPreparationFailure.Error });
                    StartCoroutine(Shot("blocked"));
                    _game.ChoosePreparation(PreparationChoice.Back);
                }
                yield return new WaitForSeconds(0.5f);
            }
            report["enterSeconds"] = Math.Round(Time.realtimeSinceStartup - started, 1);
            report["enterStorytellerWakeSeconds"] = Math.Round(_game.LastWakeSeconds, 1);
            if (enter.IsFaulted) report["enterError"] = enter.Exception?.GetBaseException().ToString();
            PreparationReport prep = _game.LastPreparation;
            int generationsWhileEntering = _game.SceneAssets.GenerationsStarted;
            report["generationCallsWhileEntering"] = generationsWhileEntering;
            if (prep != null)
            {
                report["preparation"] = new JObject
                {
                    ["region"] = prep.RegionId, ["entities"] = prep.EntityCount, ["uniqueAppearances"] = prep.UniqueAppearances,
                    ["cached"] = prep.Cached, ["generated"] = prep.Generated, ["generationCalls"] = prep.GenerationCalls,
                    ["seconds"] = Math.Round(prep.Seconds, 1), ["ok"] = prep.Ok, ["failure"] = prep.Failure,
                    ["timings"] = JArray.FromObject(prep.Timings.Select(t => new
                    {
                        t.Name, t.Seed, t.SeedAttempts, t.TransientWaits, image_s = Math.Round(t.ImageSeconds, 1),
                        mesh_s = Math.Round(t.MeshSeconds, 1), animation_s = Math.Round(t.AnimationSeconds, 1),
                        total_s = Math.Round(t.TotalSeconds, 1), t.MeshPipelineId
                    })),
                    ["attemptLog"] = new JArray(prep.AttemptLog)
                };
            }
            bool exploring = _game.Phase == GamePhase.Exploring && _game.Repository != null;
            steps.Add(new JObject { ["step"] = "region_shown", ["ok"] = exploring, ["phase"] = _game.Phase.ToString() });
            if (!exploring)
            {
                Finish(report, false);
                yield break;
            }

            yield return Shot("region");

            if (Array.IndexOf(args, "--scene-asset-smoke-quick") >= 0)
            {
                yield return QuickRun(report, steps);
                Finish(report, steps.All(x => (bool?)x["ok"] == true));
                yield break;
            }

            if (Array.IndexOf(args, "--scene-asset-smoke-nextarea") >= 0)
            {
                yield return NextAreaRun(report, steps);
                Finish(report, steps.All(x => (bool?)x["ok"] == true));
                yield break;
            }

            // No box anywhere: every spawned entity has a generated visual and no box renderer.
            int views = 0, generated = 0, boxes = 0;
            foreach (WorldObjectView v in _game.SpawnedViews.Values)
            {
                if (v == null) continue;
                views++;
                if (v.transform.Find(SceneAssetLibrary.VisualName) != null) generated++;
                Transform box = v.transform.Find("BoxVisual");
                if (box != null) boxes++;
            }
            steps.Add(new JObject { ["step"] = "all_generated", ["ok"] = views > 0 && views == generated && boxes == 0,
                ["entities"] = views, ["generatedVisuals"] = generated, ["boxes"] = boxes,
                ["decodedTemplates"] = _game.SceneAssets.DecodedTemplateCount });

            yield return CheckAnimations(steps);
            if (Array.IndexOf(args, "--scene-asset-smoke-motion") >= 0) // animation checks only; no save
            {
                Finish(report, steps.All(x => (bool?)x["ok"] == true));
                yield break;
            }

            // Close-ups of several kinds, then selection through the real raycast path.
            foreach (WorldObjectKind kind in new[] { WorldObjectKind.Prop, WorldObjectKind.Npc, WorldObjectKind.Monster,
                         WorldObjectKind.Item, WorldObjectKind.Exit, WorldObjectKind.Player })
            {
                WorldObjectView v = _game.SpawnedViews.Values.FirstOrDefault(x => x != null && x.Kind == kind);
                if (v == null) continue;
                FrameEntity(v);
                yield return Shot("closeup-" + kind.ToString().ToLowerInvariant());
            }

            foreach (WorldObjectKind kind in new[] { WorldObjectKind.Prop, WorldObjectKind.Npc })
            {
                WorldObjectView v = _game.SpawnedViews.Values.FirstOrDefault(x => x != null && x.Kind == kind);
                if (v == null)
                {
                    steps.Add(new JObject { ["step"] = "select_" + kind, ["ok"] = false, ["error"] = "none in region" });
                    continue;
                }
                FrameEntity(v);
                yield return new WaitForSeconds(0.3f);
                BoxCollider col = v.GetComponentInChildren<BoxCollider>();
                string colliderSize = col.size.ToString("F2"); // the interaction may rebuild the scene
                string entityId = v.EntityId, label = v.DisplayLabel;
                Vector3 screen = _game.MainCamera.WorldToScreenPoint(col.bounds.center);
                WorldObjectView hit = _game.TrySelectAtScreenPoint(screen);
                bool selected = hit != null && hit.EntityId == entityId;
                yield return Shot("selected-" + kind.ToString().ToLowerInvariant());
                int feedBefore = _game.FeedLines.Count;
                string bannerBefore = _game.NarratorBanner;
                if (selected) _game.TriggerPrimaryInteraction(hit);
                yield return new WaitForSeconds(0.3f);
                float until = Time.realtimeSinceStartup + 3600f; // an interaction can add entities (preparation)
                while ((_game.IsBusy || _game.Phase != GamePhase.Exploring) && Time.realtimeSinceStartup < until) yield return null;
                steps.Add(new JObject
                {
                    ["step"] = "select_and_interact_" + kind.ToString().ToLowerInvariant(),
                    ["ok"] = selected && (_game.FeedLines.Count > feedBefore || _game.NarratorBanner != bannerBefore),
                    ["entity"] = entityId, ["label"] = label, ["selected"] = selected,
                    ["colliderSize"] = colliderSize, ["banner"] = _game.NarratorBanner,
                    ["feedTail"] = new JArray(_game.FeedLines.Skip(Math.Max(0, _game.FeedLines.Count - 3)))
                });
            }
            _game.ClearCameraOverride();
            yield return Shot("after-interaction");
            yield return Shot("follow-camera");

            _game.Repository.SaveToDisk();
            report["saveFolder"] = _game.Repository.SaveFolder;
            report["storeFolder"] = _game.SceneAssets.StoreFolder;
            report["storedAssets"] = JArray.FromObject(_game.SceneAssets.StoredEntries().Select(e => new
            {
                e.Key, e.Status, e.Kind, e.Prompt, e.Seed, e.Sha256, e.ByteLength, e.ImagePipelineId, e.MeshPipelineId,
                e.Backend, e.ImageSeconds, e.MeshSeconds, e.LastError, e.AnimatedSha256, e.AnimationPipelineId,
                e.AnimationSeconds, e.AnimationAttempts, e.AnimationError
            }));
            report["generationCallsThisRun"] = _game.SceneAssets.GenerationsStarted;
            if (load != null)
                steps.Add(new JObject { ["step"] = "reload_without_regeneration", ["ok"] = generationsWhileEntering == 0 &&
                    prep != null && prep.Cached == prep.UniqueAppearances, ["generationCalls"] = generationsWhileEntering });
            Finish(report, steps.All(x => (bool?)x["ok"] == true));
        }

        /// <summary>
        /// Every standing character is animated (its skeleton actually moves over time) or was
        /// given up as static after its animation attempts; the player also walks, runs and jumps.
        /// </summary>
        private IEnumerator CheckAnimations(JArray steps)
        {
            var standing = _game.SpawnedViews.Values.Where(v => v != null &&
                (v.Kind == WorldObjectKind.Npc || v.Kind == WorldObjectKind.Monster || v.Kind == WorldObjectKind.Player)).ToList();
            // Humanoids get the character toolchain; creatures are static by design.
            bool Creature(WorldObjectView v) => v.Kind != WorldObjectKind.Player &&
                _game.Repository.Characters.TryGetValue(v.EntityId, out CharacterRecord c) && c.Body == BodyShape.Creature;
            var characters = standing.Where(v => !Creature(v)).ToList();
            var creatures = standing.Where(Creature).ToList();
            var entries = _game.SceneAssets.StoredEntries().Where(e => e.Kind == "Character").ToList();
            var details = new JArray();
            int animated = 0, moving = 0;
            var poses = new Dictionary<Transform, Quaternion>();
            foreach (WorldObjectView v in characters)
            {
                CharacterMotion motion = v.GetComponentInChildren<CharacterMotion>();
                SkinnedMeshRenderer skin = v.GetComponentInChildren<SkinnedMeshRenderer>();
                details.Add(new JObject { ["entity"] = v.EntityId, ["kind"] = v.Kind.ToString(), ["label"] = v.DisplayLabel,
                    ["animated"] = motion != null && motion.IsAnimated, ["bones"] = skin != null ? skin.bones.Length : 0 });
                if (motion != null && motion.IsAnimated) animated++;
                if (skin != null)
                    foreach (Transform bone in skin.bones)
                        if (bone != null) poses[bone] = bone.localRotation;
            }
            yield return new WaitForSeconds(1.0f);
            foreach (WorldObjectView v in characters)
            {
                SkinnedMeshRenderer skin = v.GetComponentInChildren<SkinnedMeshRenderer>();
                if (skin != null && skin.bones.Any(b => b != null && poses.TryGetValue(b, out Quaternion was) &&
                                                         Quaternion.Angle(was, b.localRotation) > 0.5f))
                    moving++;
            }
            int givenUp = entries.Count(e => !e.IsAnimated && e.AnimationAttempts >= RegionAssetPreparer.MaxAnimationAttempts);
            bool canAnimate = _game.SceneAssets.CanAnimate;
            steps.Add(new JObject
            {
                ["step"] = "characters_animated",
                ["ok"] = canAnimate && characters.Count > 0 && animated + givenUp >= characters.Count && moving == animated &&
                         creatures.All(v => v.GetComponentInChildren<CharacterMotion>() == null),
                ["animationPipeline"] = _game.SceneAssets.AnimationPipelineId, ["canAnimate"] = canAnimate,
                ["characters"] = characters.Count, ["animated"] = animated, ["skeletonMoving"] = moving,
                ["givenUpStatic"] = givenUp, ["details"] = details,
                ["creaturesStatic"] = new JArray(creatures.Select(v => v.DisplayLabel)),
                ["creaturesAnimated"] = creatures.Count(v => v.GetComponentInChildren<CharacterMotion>() != null),
                ["storedCharacters"] = JArray.FromObject(entries.Select(e => new
                {
                    e.Prompt, e.IsAnimated, e.AnimationAttempts, e.AnimationSeconds, e.AnimationError
                }))
            });

            WorldObjectView player = characters.FirstOrDefault(v => v.Kind == WorldObjectKind.Player);
            CharacterMotion playerMotion = player != null ? player.GetComponentInChildren<CharacterMotion>() : null;
            if (playerMotion == null || !playerMotion.IsAnimated) yield break;
            FrameEntity(player);
            yield return Shot("player-idle");
            var gaits = new JObject();
            var windows = new JObject();
            foreach (CharacterMotion.Gait gait in new[] { CharacterMotion.Gait.Walking, CharacterMotion.Gait.Running })
            {
                _game.PlayerGaitOverride = gait; // What WASD (and Shift) would set.
                string clip = gait == CharacterMotion.Gait.Running ? CharacterMotion.Run : CharacterMotion.Walk;
                // Long enough to cross a loop seam (the steady stretch of a generated clip is about a second).
                yield return new WaitForSeconds(1.6f);
                Animation anim = player.GetComponentInChildren<Animation>();
                gaits[clip] = anim != null && anim.isPlaying && playerMotion.CurrentLoop == clip;
                windows[clip] = playerMotion.TryGetWindow(clip, out ClipWindow w) ? w.ToString() : "whole clip";
                yield return Shot("player-" + clip.ToLowerInvariant());
            }
            _game.PlayerGaitOverride = null;
            steps.Add(new JObject { ["step"] = "player_walk_run", ["ok"] = gaits.Properties().All(p => (bool)p.Value),
                ["clips"] = gaits, ["loopWindows"] = windows });

            // Jump: the player leaves the ground, the Jump clip plays, and the player lands again.
            yield return new WaitForSeconds(0.3f);
            bool started = _game.TryJump();
            bool clipPlaying = playerMotion.IsPlayingOneShot;
            float peak = 0f;
            float until = Time.realtimeSinceStartup + 3f;
            bool shot = false;
            while (_game.PlayerAirborne && Time.realtimeSinceStartup < until)
            {
                peak = Mathf.Max(peak, player.transform.position.y);
                if (!shot && peak > 0.5f)
                {
                    shot = true;
                    yield return Shot("player-jump");
                }
                else yield return null;
            }
            steps.Add(new JObject
            {
                ["step"] = "player_jump",
                ["ok"] = started && clipPlaying && peak > 0.5f && !_game.PlayerAirborne && player.transform.position.y == 0f,
                ["started"] = started, ["clipPlaying"] = clipPlaying, ["peakHeight"] = Math.Round(peak, 2),
                ["landed"] = !_game.PlayerAirborne,
                ["clipWindow"] = playerMotion.TryGetWindow(CharacterMotion.Jump, out ClipWindow jw) ? jw.ToString() : "whole clip"
            });
        }

        /// <summary>Background preparation of the next area, measured on the real game paths.</summary>
        private IEnumerator NextAreaRun(JObject report, JArray steps)
        {
            WorldRepository repo = _game.Repository;
            NearbyAreaPreparation nearby = _game.NearbyPreparation;
            float runStarted = Time.realtimeSinceStartup;
            var timeline = new JArray();
            report["nextAreaTimeline"] = timeline;
            List<NearbyTarget> atEntry = NearbyAreaPlanner.Plan(repo, repo.Player?.Position);
            NearbyTarget frontier = atEntry.FirstOrDefault(t => t.IsFrontier);
            report["sourceRegion"] = repo.CurrentRegion.Id;
            report["frontierExit"] = frontier?.ExitId;
            report["nearbyTargetsAtEntry"] = new JArray(atEntry.Select(t => t.ToString()));
            if (frontier == null)
            {
                steps.Add(new JObject { ["step"] = "frontier_exit", ["ok"] = false, ["error"] = "no unlocked frontier exit" });
                yield break;
            }
            int generationsAtEntry = _game.SceneAssets.GenerationsStarted;
            float lastSample = -100f;
            CharacterRecord npc = repo.Characters.Values.FirstOrDefault(c => c.Kind == EntityKind.Npc && !c.IsHostile &&
                                                                            !c.IsDefeated && c.RegionId == repo.CurrentRegion.Id);

            void Sample(string note)
            {
                PreparationStatus bg = _game.SceneAssets.Background.Status;
                timeline.Add(new JObject
                {
                    ["t"] = Math.Round(Time.realtimeSinceStartup - runStarted, 1), ["note"] = note ?? "",
                    ["running"] = nearby.RunningKind.ToString(), ["runningRegion"] = nearby.RunningRegionId,
                    ["status"] = _game.NearbyStatus, ["phase"] = _game.Phase.ToString(),
                    ["bgUnique"] = bg?.UniqueCount ?? 0, ["bgCached"] = bg?.Cached ?? 0, ["bgGenerated"] = bg?.Generated ?? 0,
                    ["bgCurrent"] = bg?.CurrentName ?? "", ["bgStep"] = bg?.CurrentStep ?? "", ["bgWaiting"] = bg?.WaitingReason ?? "",
                    ["backgroundGenerations"] = _game.SceneAssets.BackgroundGenerationsStarted
                });
            }

            // Background work that waits for memory beside the resident LLM makes no progress
            // during play (it runs behind the loading screen on travel): stop waiting then.
            string progressKey = "";
            float progressAt = Time.realtimeSinceStartup;
            const float StallSeconds = 600f;
            bool Stalled()
            {
                PreparationStatus bg = _game.SceneAssets.Background.Status;
                string key = nearby.RunningKind + "|" + nearby.RunningRegionId + "|" + (bg?.Generated ?? 0) + "|" +
                             (bg?.CurrentName ?? "") + "|" + (bg?.CurrentStep ?? "") + "|" +
                             _game.SceneAssets.BackgroundGenerationsStarted + "|" + nearby.Completed.Count;
                if (key != progressKey) { progressKey = key; progressAt = Time.realtimeSinceStartup; }
                return !string.IsNullOrEmpty(bg?.WaitingReason) && Time.realtimeSinceStartup - progressAt > StallSeconds;
            }

            string FrontierTarget() =>
                repo.CurrentRegion.Exits.FirstOrDefault(e => e.ExitId == frontier.ExitId)?.TargetRegionId ?? "";

            JObject Chat(string label, float startedAt, Task task, string replyBefore, string backgroundAtStart)
            {
                return new JObject
                {
                    ["step"] = label, ["ok"] = task.IsCompleted && !task.IsFaulted && _game.NarratorBanner != replyBefore,
                    ["npc"] = npc?.Name, ["replySeconds"] = Math.Round(_game.LastNpcReplySeconds, 1),
                    ["secondsIncludingDirectorBeat"] = Math.Round(Time.realtimeSinceStartup - startedAt, 1),
                    ["backgroundAtStart"] = backgroundAtStart, ["reply"] = _game.NarratorBanner,
                    ["error"] = task.IsFaulted ? task.Exception?.GetBaseException().Message : null
                };
            }

            // 1) Chat while the world director authors the frontier region in the background.
            float until = Time.realtimeSinceStartup + 120f;
            while (nearby.RunningKind != NearbyAreaPreparation.WorkKind.Author && Time.realtimeSinceStartup < until &&
                   FrontierTarget().Length == 0)
                yield return null;
            Sample("before chat 1");
            if (npc != null)
            {
                string before = _game.NarratorBanner;
                string background = nearby.RunningKind.ToString();
                float t0 = Time.realtimeSinceStartup;
                Task chat = _game.TalkToNpcForTestAsync(npc.Id, "What do you know about the land beyond the edge of this place?");
                yield return Shot("chat1-thinking");
                while (!chat.IsCompleted) yield return null;
                steps.Add(Chat("chat_during_frontier_authoring", t0, chat, before, background));
                _game.EndConversation();
            }
            Sample("after chat 1");

            // 2) Chat while a background 3D model is being built.
            until = Time.realtimeSinceStartup + 900f;
            while (Time.realtimeSinceStartup < until &&
                   !(nearby.RunningKind == NearbyAreaPreparation.WorkKind.Assets &&
                     _game.SceneAssets.Background.Status?.CurrentStep == "3D model"))
            {
                if (Time.realtimeSinceStartup - lastSample > 10f) { Sample(null); lastSample = Time.realtimeSinceStartup; }
                if (nearby.IsIdle) break;
                if (Stalled()) { report["stalledBeforeChat2"] = _game.SceneAssets.Background.Status?.WaitingReason; break; }
                yield return null;
            }
            Sample("before chat 2");
            yield return Shot("region-preparing-nearby");
            if (npc != null && nearby.RunningKind == NearbyAreaPreparation.WorkKind.Assets)
            {
                string before = _game.NarratorBanner;
                float t0 = Time.realtimeSinceStartup;
                string current = _game.SceneAssets.Background.Status?.CurrentName;
                Task chat = _game.TalkToNpcForTestAsync(npc.Id, "Is it safe to travel there tonight?");
                while (!chat.IsCompleted) yield return null;
                JObject step = Chat("chat_during_background_mesh", t0, chat, before, "Assets (3D model)");
                step["meshBeingBuilt"] = current;
                steps.Add(step);
                _game.EndConversation();
            }
            Sample("after chat 2");

            // 3) Wait (bounded) until the frontier region is authored and all its models are ready.
            string frontierRegion = "";
            float prepStarted = Time.realtimeSinceStartup;
            until = Time.realtimeSinceStartup + 60f * 60f;
            while (Time.realtimeSinceStartup < until)
            {
                if (Time.realtimeSinceStartup - lastSample > 10f) { Sample(null); lastSample = Time.realtimeSinceStartup; }
                frontierRegion = FrontierTarget();
                if (frontierRegion.Length > 0 && nearby.Completed.Contains(frontierRegion)) break;
                if (nearby.IsIdle && nearby.LastError.Length > 0) break;
                if (Stalled()) { report["stalledInBackground"] = _game.SceneAssets.Background.Status?.WaitingReason; break; }
                yield return new WaitForSeconds(0.5f);
            }
            Sample("background done");
            RegionRecord ahead = frontierRegion.Length == 0 ? null : repo.Regions[frontierRegion];
            report["backgroundSecondsSinceEntry"] = Math.Round(Time.realtimeSinceStartup - runStarted, 1);
            report["backgroundGenerationCalls"] = _game.SceneAssets.BackgroundGenerationsStarted;
            report["nearbyLastError"] = nearby.LastError;
            steps.Add(new JObject
            {
                ["step"] = "frontier_prepared_in_background", ["ok"] = ahead != null && nearby.Completed.Contains(ahead.Id),
                ["region"] = ahead?.Id, ["name"] = ahead?.Name, ["stillUnvisited"] = ahead?.Unvisited,
                ["hiddenFromJournal"] = ahead != null && !repo.DiscoveredRegions().Contains(ahead),
                ["exitLabelShown"] = _game.SpawnedViews.TryGetValue(frontier.ExitId, out WorldObjectView exitView) && exitView != null
                    ? exitView.DisplayLabel : null,
                ["waitedSeconds"] = Math.Round(Time.realtimeSinceStartup - prepStarted, 1)
            });
            yield return Shot("region-nearby-ready");

            // 4) Travel through the prepared exit through the normal path.
            int loadingBefore = _game.LoadingScreenShows;
            int generationsBefore = _game.SceneAssets.GenerationsStarted;
            float travelStarted = Time.realtimeSinceStartup;
            Task travel = _game.TravelThroughExitForTestAsync(frontier.ExitId);
            bool sawLoading = false;
            until = Time.realtimeSinceStartup + 60f * 60f;
            while (!travel.IsCompleted && Time.realtimeSinceStartup < until)
            {
                if (_game.Phase == GamePhase.PreparingRegion && !sawLoading)
                {
                    sawLoading = true;
                    StartCoroutine(Shot("travel-loading"));
                }
                yield return null;
            }
            float arrivalSeconds = Time.realtimeSinceStartup - travelStarted;
            EchoCradleGameController.TravelReport tr = _game.LastTravel;
            report["travel"] = tr == null ? null : JObject.FromObject(tr);
            report["travelStorytellerWakeSeconds"] = Math.Round(_game.LastWakeSeconds, 1);
            report["hiddenUntilPrepared"] = _game.PendingAppearances;
            bool arrived = _game.Phase == GamePhase.Exploring && repo.CurrentRegion.Id == frontierRegion;
            steps.Add(new JObject
            {
                ["step"] = "travel_uses_prepared_area", ["ok"] = arrived && tr != null && tr.Ok,
                ["arrivalSeconds"] = Math.Round(arrivalSeconds, 2),
                ["loadingScreenShown"] = _game.LoadingScreenShows != loadingBefore || sawLoading,
                ["generationCallsDuringTravel"] = _game.SceneAssets.GenerationsStarted - generationsBefore,
                ["frontierAuthoredAhead"] = tr?.FrontierAuthoredAhead, ["adoptedBackground"] = tr?.AdoptedBackgroundAssets,
                ["arrivedRegion"] = repo.CurrentRegion.Id, ["visitedNow"] = !repo.CurrentRegion.Unvisited
            });
            yield return new WaitForSeconds(1f);
            yield return Shot("arrived-region");
            int views = 0, generated = 0;
            foreach (WorldObjectView v in _game.SpawnedViews.Values)
            {
                if (v == null) continue;
                views++;
                if (v.transform.Find(SceneAssetLibrary.VisualName) != null) generated++;
            }
            steps.Add(new JObject { ["step"] = "arrived_all_generated", ["ok"] = views > 0 && views == generated,
                ["entities"] = views, ["generatedVisuals"] = generated });
            WorldObjectView close = _game.SpawnedViews.Values.FirstOrDefault(x => x != null && x.Kind == WorldObjectKind.Npc) ??
                                    _game.SpawnedViews.Values.FirstOrDefault(x => x != null && x.Kind == WorldObjectKind.Prop);
            if (close != null)
            {
                FrameEntity(close);
                yield return Shot("arrived-closeup");
                _game.ClearCameraOverride();
            }
            // Preparation of the next areas starts from the new region.
            yield return new WaitForSeconds(3f);
            Sample("after arrival");
            yield return Shot("arrived-follow-camera");
            // 5) Chat in the new region: the LLM was restored after the loading screen.
            CharacterRecord arrivedNpc = repo.Characters.Values.FirstOrDefault(c => c.Kind == EntityKind.Npc && !c.IsHostile &&
                                                                                   !c.IsDefeated && c.RegionId == repo.CurrentRegion.Id);
            if (arrivedNpc != null)
            {
                npc = arrivedNpc;
                string before = _game.NarratorBanner;
                float t0 = Time.realtimeSinceStartup;
                Task chat = _game.TalkToNpcForTestAsync(npc.Id, "What happened here before I arrived?");
                while (!chat.IsCompleted) yield return null;
                steps.Add(Chat("chat_after_travel", t0, chat, before, nearby.RunningKind.ToString()));
                _game.EndConversation();
                Sample("after chat 3");
            }
            report["nearbyTargetsAfterArrival"] = new JArray(NearbyAreaPlanner.Plan(repo, repo.Player?.Position).Select(t => t.ToString()));
            report["generationCallsTotal"] = _game.SceneAssets.GenerationsStarted - generationsAtEntry;
            _game.Repository.SaveToDisk();
            report["saveFolder"] = _game.Repository.SaveFolder;
        }

        /// <summary>
        /// --scene-asset-smoke-quick (about 10 min): is the language model loaded during play?
        /// No background preparation; chat, then travel to a neighbour with exactly one model
        /// missing, so the loading screen generates one model (may evict the LLM) and wakes the
        /// LLM before play resumes; then chat again. Both replies should come within seconds.
        /// A loaded save travels to a prepared neighbour; a new game first writes one and shows
        /// it with this region's models (all but one).
        /// </summary>
        private IEnumerator QuickRun(JObject report, JArray steps)
        {
            _game.SuspendNearbyPreparationForTest();
            WorldRepository repo = _game.Repository;
            JObject ChatStep(string label, float t0, Task chat, string before) => new JObject
            {
                ["step"] = label, ["ok"] = chat.IsCompleted && !chat.IsFaulted && _game.NarratorBanner != before &&
                                         _game.LastNpcReplySeconds < 60,
                ["replySeconds"] = Math.Round(_game.LastNpcReplySeconds, 1),
                ["secondsIncludingDirectorBeat"] = Math.Round(Time.realtimeSinceStartup - t0, 1),
                ["reply"] = _game.NarratorBanner,
                ["error"] = chat.IsFaulted ? chat.Exception?.GetBaseException().Message : null
            };
            IEnumerator Talk(string label, string message)
            {
                CharacterRecord npc = repo.Characters.Values.FirstOrDefault(c => c.Kind == EntityKind.Npc && !c.IsHostile &&
                                                                                !c.IsDefeated && c.RegionId == repo.CurrentRegion.Id);
                if (npc == null)
                {
                    steps.Add(new JObject { ["step"] = label, ["ok"] = false, ["error"] = "no NPC here" });
                    yield break;
                }
                string before = _game.NarratorBanner;
                float t0 = Time.realtimeSinceStartup;
                Task chat = _game.TalkToNpcForTestAsync(npc.Id, message);
                while (!chat.IsCompleted) yield return null;
                steps.Add(ChatStep(label, t0, chat, before));
                _game.EndConversation();
            }

            yield return Talk("chat_before_travel", "What is the news around here?");

            RegionExit exit = repo.CurrentRegion.Exits.FirstOrDefault(e => !e.IsLocked && !string.IsNullOrEmpty(e.TargetRegionId) &&
                                                                          repo.Regions.ContainsKey(e.TargetRegionId) &&
                                                                          e.TargetRegionId != repo.CurrentRegion.Id);
            if (exit == null)
            {
                exit = repo.CurrentRegion.Exits.FirstOrDefault(e => !e.IsLocked && string.IsNullOrEmpty(e.TargetRegionId));
                if (exit == null)
                {
                    steps.Add(new JObject { ["step"] = "travel", ["ok"] = false, ["error"] = "no unlocked exit" });
                    yield break;
                }
                float authorStarted = Time.realtimeSinceStartup;
                Task<RegionRecord> author = _game.AuthorFrontierForTestAsync(exit);
                while (!author.IsCompleted) yield return null;
                steps.Add(new JObject
                {
                    ["step"] = "neighbour_written", ["ok"] = !author.IsFaulted && !author.IsCanceled,
                    ["seconds"] = Math.Round(Time.realtimeSinceStartup - authorStarted, 1),
                    ["error"] = author.Exception?.GetBaseException().Message
                });
                if (author.IsFaulted || author.IsCanceled) yield break;
                List<AppearanceRequest> stock = RegionAppearancePlan.Build(repo, repo.CurrentRegion.Id).Unique.ToList();
                foreach (AppearanceRequest request in RegionAppearancePlan.Build(repo, exit.TargetRegionId).Unique)
                {
                    if (stock.Any(s => s.Key == request.Key)) continue; // The player, or the same thing here.
                    AppearanceRequest source = stock.FirstOrDefault(s => s.Kind == request.Kind) ??
                                               stock.First(s => s.Kind == AppearanceKind.Object);
                    _game.SceneAssets.ReuseForTest(source.Key, request);
                }
            }
            AppearanceRequest dropped = RegionAppearancePlan.Build(repo, exit.TargetRegionId).Unique
                .FirstOrDefault(r => r.Kind == AppearanceKind.Object);
            if (dropped != null) _game.SceneAssets.ForgetForTest(dropped.Key);
            report["droppedAppearance"] = dropped?.DisplayName;

            int generationsBefore = _game.SceneAssets.GenerationsStarted;
            float travelStarted = Time.realtimeSinceStartup;
            Task travel = _game.TravelThroughExitForTestAsync(exit.ExitId);
            bool sawLoading = false;
            while (!travel.IsCompleted)
            {
                if (_game.Phase == GamePhase.PreparingRegion && !sawLoading)
                {
                    sawLoading = true;
                    StartCoroutine(Shot("travel-loading"));
                }
                yield return null;
            }
            EchoCradleGameController.TravelReport tr = _game.LastTravel;
            steps.Add(new JObject
            {
                ["step"] = "travel_with_one_generation", ["ok"] = tr != null && tr.Ok && repo.CurrentRegion.Id == exit.TargetRegionId,
                ["seconds"] = Math.Round(Time.realtimeSinceStartup - travelStarted, 1), ["loadingScreenShown"] = sawLoading,
                ["generationCalls"] = _game.SceneAssets.GenerationsStarted - generationsBefore,
                ["storytellerWakeSeconds"] = Math.Round(_game.LastWakeSeconds, 1), ["error"] = tr?.Error
            });
            yield return Shot("arrived");
            yield return Talk("chat_after_travel", "What happened here before I arrived?");
            yield return Talk("chat_again", "Thank you. Anything else I should know?");
            _game.Repository.SaveToDisk();
        }

        private void FrameEntity(WorldObjectView v)
        {
            BoxCollider col = v.GetComponentInChildren<BoxCollider>();
            Bounds b = col != null ? col.bounds : new Bounds(v.transform.position + Vector3.up, Vector3.one);
            float size = Mathf.Max(b.size.x, b.size.y, b.size.z);
            Vector3 eye = b.center + new Vector3(0.35f, 0.45f, -1f).normalized * Mathf.Max(2.6f, size * 2.2f);
            _game.SetCameraOverride(eye, b.center);
        }

        /// <summary>Captures after the camera settled and waits until the file exists (captures complete frames later).</summary>
        private IEnumerator Shot(string name)
        {
            yield return new WaitForSeconds(0.3f);
            string path = Path.Combine(_out, $"{++_shot:D2}-{name}.png");
            if (File.Exists(path)) File.Delete(path);
            ScreenCapture.CaptureScreenshot(path);
            float until = Time.realtimeSinceStartup + 5f;
            while (!File.Exists(path) && Time.realtimeSinceStartup < until) yield return null;
            yield return new WaitForSeconds(0.2f);
            Debug.Log("SCENE_ASSET_SMOKE_SHOT " + path);
        }

        private void Finish(JObject report, bool ok)
        {
            report["success"] = ok;
            report["completedUtc"] = DateTime.UtcNow.ToString("O");
            File.WriteAllText(Path.Combine(_out, "scene-asset-smoke.json"), report.ToString(Formatting.Indented));
            Debug.Log((ok ? "SCENE_ASSET_SMOKE_PASSED " : "SCENE_ASSET_SMOKE_FAILED ") + _out);
            if (Array.IndexOf(Environment.GetCommandLineArgs(), "--quit-after-smoke") >= 0) StartCoroutine(QuitSoon());
        }

        private IEnumerator QuitSoon()
        {
            yield return new WaitForSeconds(1.5f); // let the last screenshot flush
            _game.ExitGame();
        }

        private static string Arg(string[] args, string key)
        {
            int i = Array.IndexOf(args, key);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }
    }
}
