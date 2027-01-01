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
    /// With --scene-asset-smoke-quick it talks, walks into the next place and talks again.
    /// With --scene-asset-smoke-feel it talks with somebody (soft background) and fights until a blow lands.
    /// With --scene-asset-smoke-bag it wishes for things, looks at the bag, gives, drops and carries too much.
    /// With --scene-asset-smoke-npcs the NPCs decide for themselves; in all other runs they stand still.
    /// With --scene-asset-smoke-physics it pushes loose things, falls down, and loads the world again.
    /// With --scene-asset-smoke-motion it stops after the animation checks (everybody's idle, the player's walk, run, jump).
    /// </summary>
    public sealed partial class SceneAssetSmokeDriver : MonoBehaviour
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

            if (Array.IndexOf(args, "--scene-asset-smoke-menus") >= 0)
            {
                float until = Time.realtimeSinceStartup + 180f;
                while (!_game.MenusAreStyled && Time.realtimeSinceStartup < until) yield return new WaitForSeconds(0.5f);
                steps.Add(new JObject { ["step"] = "menus_styled", ["ok"] = _game.MenusAreStyled });
                foreach (HudTab tab in new[] { HudTab.None, HudTab.CharacterSheet, HudTab.Inventory, HudTab.Journal, HudTab.GodMode, HudTab.Map })
                {
                    _game.OpenTab(tab);
                    yield return Shot("menu-" + tab.ToString().ToLowerInvariant());
                }
                Finish(report, steps.All(x => (bool?)x["ok"] == true));
                yield break;
            }

            if (Array.IndexOf(args, "--scene-asset-smoke-sky") >= 0)
            {
                yield return SkyTour(report, steps);
                Finish(report, steps.All(x => (bool?)x["ok"] == true));
                yield break;
            }

            if (Array.IndexOf(args, "--scene-asset-smoke-feel") >= 0)
            {
                yield return CheckFeel(steps);
                Finish(report, steps.All(x => (bool?)x["ok"] == true));
                yield break;
            }

            if (Array.IndexOf(args, "--scene-asset-smoke-physics") >= 0)
            {
                yield return CheckPhysics(report, steps, load);
                Finish(report, steps.All(x => (bool?)x["ok"] == true));
                yield break;
            }

            if (Array.IndexOf(args, "--scene-asset-smoke-bag") >= 0)
            {
                yield return CheckBag(report, steps);
                Finish(report, steps.All(x => (bool?)x["ok"] == true));
                yield break;
            }

            if (Array.IndexOf(args, "--scene-asset-smoke-npcs") >= 0)
            {
                yield return CheckNpcs(steps);
                Finish(report, steps.All(x => (bool?)x["ok"] == true));
                yield break;
            }

            if (Array.IndexOf(args, "--scene-asset-smoke-quick") >= 0)
            {
                yield return QuickRun(report, steps);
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
                         WorldObjectKind.Item, WorldObjectKind.Player })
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

            yield return CheckIdle(steps, characters);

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
            float peak = 0f, floor = player.transform.position.y;
            float until = Time.realtimeSinceStartup + 3f;
            bool shot = false;
            while (_game.PlayerAirborne && Time.realtimeSinceStartup < until)
            {
                peak = Mathf.Max(peak, player.transform.position.y - floor);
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
                ["ok"] = started && clipPlaying && peak > 0.5f && !_game.PlayerAirborne && Mathf.Abs(player.transform.position.y - floor) < 0.01f,
                ["started"] = started, ["clipPlaying"] = clipPlaying, ["peakHeight"] = Math.Round(peak, 2),
                ["landed"] = !_game.PlayerAirborne,
                ["clipWindow"] = playerMotion.TryGetWindow(CharacterMotion.Jump, out ClipWindow jw) ? jw.ToString() : "whole clip"
            });
        }

        /// <summary>
        /// Measures every animated character while it stands: how far its bones turn and its joints
        /// travel over a few seconds, the largest step between two frames (a visible jerk), and the
        /// place in the idle clip (people must not move in step). Two close-ups of each NPC.
        /// </summary>
        private IEnumerator CheckIdle(JArray steps, List<WorldObjectView> characters)
        {
            const float seconds = 6f;
            var tracks = characters.Select(v => (view: v, motion: v.GetComponentInChildren<CharacterMotion>(),
                    skin: v.GetComponentInChildren<SkinnedMeshRenderer>()))
                .Where(t => t.motion != null && t.motion.IsAnimated && t.skin != null)
                .Select(t => new IdleTrack(t.view, t.motion, t.skin.bones.Where(b => b != null).ToArray())).ToList();
            var startTimes = tracks.Select(t => t.Motion.LoopTime).ToList();
            for (float end = Time.time + seconds; Time.time < end;)
            {
                foreach (IdleTrack track in tracks) track.Sample();
                yield return null;
            }
            bool apart = true;
            for (int i = 0; i < startTimes.Count; i++)
                for (int j = i + 1; j < startTimes.Count; j++)
                    apart &= Mathf.Abs(startTimes[i] - startTimes[j]) > 0.05f;
            steps.Add(new JObject
            {
                ["step"] = "characters_idle",
                ["ok"] = tracks.Count > 0 && apart && tracks.All(t => t.Motion.CurrentLoop == CharacterMotion.Idle &&
                    t.Travel >= CharacterIdle.VisibleTravelShare * t.Height && t.LargestStep < 0.03f),
                ["seconds"] = seconds, ["startApart"] = apart,
                ["characters"] = new JArray(tracks.Select((t, i) => new JObject
                {
                    ["entity"] = t.View.EntityId, ["kind"] = t.View.Kind.ToString(), ["loop"] = t.Motion.CurrentLoop,
                    ["startTime"] = Math.Round(startTimes[i], 2), ["boneTurnDegrees"] = Math.Round(t.Turn, 1),
                    ["jointTravelCm"] = Math.Round(t.Travel * 100f, 1), ["largestStepCm"] = Math.Round(t.LargestStep * 100f, 2)
                }))
            });
            foreach (IdleTrack track in tracks.Where(t => t.View.Kind == WorldObjectKind.Npc))
            {
                FrameEntity(track.View);
                string name = "idle-" + track.View.EntityId.Replace('.', '-');
                yield return Shot(name + "-a");
                yield return new WaitForSeconds(1f);
                yield return Shot(name + "-b");
            }
            _game.ClearCameraOverride();
        }

        /// <summary>What the bones of one standing character did, sampled every frame.</summary>
        private sealed class IdleTrack
        {
            public readonly WorldObjectView View;
            public readonly CharacterMotion Motion;
            private readonly Transform[] _bones;
            private readonly Quaternion[] _first;
            private readonly Bounds[] _boxes;
            private readonly Vector3[] _last;
            private bool _sampled;

            /// <summary>Largest turn of a bone away from its first pose, in degrees.</summary>
            public float Turn { get; private set; }
            /// <summary>Largest distance a joint covers, in metres.</summary>
            public float Travel => _boxes.Max(b => b.size.magnitude);
            /// <summary>Largest distance a joint moved between two frames, in metres.</summary>
            public float LargestStep { get; private set; }
            /// <summary>From the lowest to the highest joint, in metres.</summary>
            public float Height => _last.Max(p => p.y) - _last.Min(p => p.y);

            public IdleTrack(WorldObjectView view, CharacterMotion motion, Transform[] bones)
            {
                View = view;
                Motion = motion;
                _bones = bones;
                _first = new Quaternion[bones.Length];
                _boxes = new Bounds[bones.Length];
                _last = new Vector3[bones.Length];
            }

            public void Sample()
            {
                for (int i = 0; i < _bones.Length; i++)
                {
                    Vector3 p = _bones[i].position;
                    if (!_sampled)
                    {
                        _first[i] = _bones[i].localRotation;
                        _boxes[i] = new Bounds(p, Vector3.zero);
                    }
                    else
                    {
                        Turn = Mathf.Max(Turn, Quaternion.Angle(_first[i], _bones[i].localRotation));
                        LargestStep = Mathf.Max(LargestStep, Vector3.Distance(_last[i], p));
                        _boxes[i].Encapsulate(p);
                    }
                    _last[i] = p;
                }
                _sampled = true;
            }
        }

        /// <summary>
        /// --scene-asset-smoke-quick: look around, talk, walk over the border into a place that was
        /// generated in the background meanwhile, talk again. No loading screen may appear.
        /// </summary>
        private IEnumerator QuickRun(JObject report, JArray steps)
        {
            WorldRepository repo = _game.Repository;
            IEnumerator Talk(string label, string message)
            {
                CharacterRecord npc = repo.Characters.Values.FirstOrDefault(c => c.Kind == EntityKind.Npc && !c.IsHostile &&
                                                                                !c.IsDefeated && c.RegionId == repo.CurrentRegion.Id);
                if (npc == null) yield break; // Nobody lives in the wild.
                string before = _game.NarratorBanner;
                Task chat = _game.TalkToNpcForTestAsync(npc.Id, message);
                while (!chat.IsCompleted) yield return null;
                steps.Add(new JObject
                {
                    ["step"] = label, ["ok"] = !chat.IsFaulted && _game.NarratorBanner != before && _game.LastNpcReplySeconds < 60,
                    ["replySeconds"] = Math.Round(_game.LastNpcReplySeconds, 1), ["reply"] = _game.NarratorBanner,
                    ["error"] = chat.Exception?.GetBaseException().Message
                });
                _game.EndConversation();
            }

            yield return LookAround("start");
            yield return Talk("chat_before_walk", "What is the news around here?");

            string from = repo.CurrentRegion.Id;
            int loadingBefore = _game.LoadingScreenShows;
            float started = Time.realtimeSinceStartup, nextLog = 0f;
            IEnumerator walk = _game.WalkToNextPlaceForTest(3600f);
            bool shot = false;
            while (walk.MoveNext())
            {
                if (Time.realtimeSinceStartup > nextLog)
                {
                    nextLog = Time.realtimeSinceStartup + 15f;
                    Debug.Log("SCENE_ASSET_SMOKE_PLACES " + _game.PlacesStatus);
                }
                if (!shot && _game.WalkOverride != null)
                {
                    shot = true;
                    StartCoroutine(Shot("walking"));
                }
                yield return walk.Current;
            }
            RegionRecord now = repo.CurrentRegion;
            steps.Add(new JObject
            {
                ["step"] = "walk_into_next_place",
                ["ok"] = now.Id != from && _game.LoadingScreenShows == loadingBefore && _game.Phase == GamePhase.Exploring,
                ["seconds"] = Math.Round(Time.realtimeSinceStartup - started, 1), ["place"] = now.Name,
                ["square"] = WorldAtlas.Key(now.PlaceX, now.PlaceY), ["loadingScreens"] = _game.LoadingScreenShows - loadingBefore,
                ["placesShown"] = _game.ShownPlaceCount, ["borderMessage"] = _game.LastBorderMessage
            });
            yield return LookAround("next-place");
            _game.OpenTab(HudTab.Map); // Two real neighbours side by side: do they fit together?
            yield return new WaitForSeconds(5f); // The squares are painted on a worker thread.
            yield return Shot("large-map");
            _game.OpenTab(HudTab.None);
            yield return Talk("chat_after_walk", "What happened here before I arrived?");
            repo.SaveToDisk();
            report["saveFolder"] = repo.SaveFolder;
            report["places"] = new JArray(repo.Regions.Values.Select(r => $"{WorldAtlas.Key(r.PlaceX, r.PlaceY)} {r.Name}"));
        }

        /// <summary>--scene-asset-smoke-feel: the soft background of a talk, and the short stop when a blow lands.</summary>
        private IEnumerator CheckFeel(JArray steps)
        {
            WorldObjectView npc = _game.SpawnedViews.Values.FirstOrDefault(v => v != null && v.Kind == WorldObjectKind.Npc);
            if (npc != null)
            {
                FrameEntity(npc);
                yield return Shot("before-talk");
                Task chat = _game.TalkToNpcForTestAsync(npc.EntityId, "What is the news around here?");
                yield return Shot("talk");
                while (!chat.IsCompleted) yield return null;
                steps.Add(new JObject { ["step"] = "talk", ["ok"] = !chat.IsFaulted, ["reply"] = _game.NarratorBanner });
                _game.EndConversation();
            }

            string id = _game.SpawnedViews.Values.FirstOrDefault(v => v != null && v.Kind == WorldObjectKind.Monster)?.EntityId;
            float slowest = 1f, flattest = 1f;
            int strikes = 0;
            for (; id != null && strikes < 12 && slowest >= 1f; strikes++)
            {
                if (!_game.SpawnedViews.TryGetValue(id, out WorldObjectView target) || target == null) break;
                FrameEntity(target);
                yield return new WaitForSeconds(0.3f);
                float tall = target.transform.localScale.y;
                _game.TriggerPrimaryInteraction(target);
                bool shot = false;
                for (float end = Time.unscaledTime + 1.2f; Time.unscaledTime < end;)
                {
                    yield return null;
                    slowest = Mathf.Min(slowest, Time.timeScale);
                    if (_game.SpawnedViews.TryGetValue(id, out target) && target != null) flattest = Mathf.Min(flattest, target.transform.localScale.y / tall);
                    if (shot || flattest > 0.97f) continue;
                    shot = true;
                    StartCoroutine(Shot("blow"));
                }
            }
            steps.Add(new JObject { ["step"] = "blow", ["ok"] = slowest < 0.1f && flattest < 0.97f && Time.timeScale == 1f, ["strikes"] = strikes,
                ["slowestTime"] = slowest, ["flattest"] = Math.Round(flattest, 3), ["message"] = _game.NarratorBanner });
            _game.ClearCameraOverride();
        }

        /// <summary>--scene-asset-smoke-sky: one game day in pictures, a full rest, and the time a frame takes.</summary>
        private IEnumerator SkyTour(JObject report, JArray steps)
        {
            WorldRepository repo = _game.Repository;
            Heavens heavens = repo.Atlas.Heavens;
            report["heavens"] = JObject.FromObject(heavens);
            report["placeSky"] = JObject.FromObject(repo.CurrentRegion.Map.Sky);
            steps.Add(new JObject { ["step"] = "world_has_a_sky", ["ok"] = heavens.Bodies.Count > 0, ["sky"] = heavens.Describe() });
            double half = heavens.Daylight * 12;
            var hours = new (string name, double hour)[] { ("morning", 8), ("noon", 12), ("late", 12 + half - 1.5), ("sunset", 12 + half - 0.2),
                ("dusk", 12 + half + 0.6), ("night", 23), ("midnight", 1), ("sunrise", 12 - half + 0.3) };
            var frames = new JArray();
            foreach ((string name, double hour) in hours)
            {
                int now = (int)(repo.Campaign.WorldMinutes % GameClock.MinutesPerDay);
                repo.AdvanceTime(((int)(hour * 60) - now + GameClock.MinutesPerDay) % GameClock.MinutesPerDay);
                yield return new WaitForSeconds(8f); // The sky runs after the clock.
                yield return Shot("sky-" + name);
                WorldObjectView player = _game.SpawnedViews.Values.First(v => v != null && v.Kind == WorldObjectKind.Player);
                Vector3 p = player.transform.position;
                _game.SetCameraOverride(p + new Vector3(3f, 2.6f, 4.5f), p + new Vector3(-0.5f, 0.8f, -1f));
                yield return Shot("sky-" + name + "-near");
                // Morning looks east, noon south, evening west.
                float turn = (float)((hour - 12) * 15) * Mathf.Deg2Rad;
                _game.SetCameraOverride(p + Vector3.up * 6f, p + new Vector3(-Mathf.Sin(turn) * 30f, 20f, -Mathf.Abs(Mathf.Cos(turn)) * 30f));
                yield return Shot("sky-" + name + "-up");
                _game.ClearCameraOverride();
                yield return new WaitForSeconds(0.5f);
                float worst = 0f, sum = 0f;
                int count = 0;
                for (; sum < 3f; count++) { yield return null; sum += Time.unscaledDeltaTime; worst = Mathf.Max(worst, Time.unscaledDeltaTime); }
                frames.Add(new JObject { ["at"] = name, ["averageMs"] = Math.Round(sum / count * 1000, 2), ["worstMs"] = Math.Round(worst * 1000, 2) });
            }
            report["frames"] = frames;
            long before = repo.Campaign.WorldMinutes;
            SimulationResult rest = RpgSimulation.Rest(repo, repo.Campaign.PlayerEntityId, fullRest: true);
            if (!rest.Ok) repo.AdvanceTime(480); // A monster is near: only the time passes, the sky is the same.
            for (int i = 0; i < 6; i++) yield return Shot("rest-" + i);
            steps.Add(new JObject { ["step"] = "eight_hours_at_once", ["ok"] = repo.Campaign.WorldMinutes - before >= 480, ["message"] = rest.Message });
            repo.SaveToDisk();
            report["saveFolder"] = repo.SaveFolder;
        }

        /// <summary>Pictures from the player's own camera and from above.</summary>
        private IEnumerator LookAround(string name)
        {
            yield return Shot(name + "-follow");
            WorldObjectView player = _game.SpawnedViews.Values.FirstOrDefault(v => v != null && v.Kind == WorldObjectKind.Player);
            if (player == null) yield break;
            Vector3 p = player.transform.position;
            _game.SetCameraOverride(p + new Vector3(0f, 9f, -24f), p + new Vector3(0f, 2f, 10f));
            yield return Shot(name + "-wide");
            _game.SetCameraOverride(new Vector3(-50f, 75f, -85f), Vector3.zero);
            yield return Shot(name + "-above");
            _game.ClearCameraOverride();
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
