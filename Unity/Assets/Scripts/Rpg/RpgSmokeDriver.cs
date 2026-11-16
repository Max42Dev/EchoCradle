using System;
using System.Collections;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// End-to-end PlayMode / standalone build automation driver (--rpg-smoke) that
    /// tests live interview -> world generation -> prop check -> item pickup ->
    /// NPC dialogue -> God Mode unstuck/spawn -> frontier region travel -> save/reload!
    /// </summary>
    public sealed class RpgSmokeDriver : MonoBehaviour
    {
        private EchoCradleGameController _game;

        private IEnumerator Start()
        {
            _game = GetComponent<EchoCradleGameController>();
            string[] args = Environment.GetCommandLineArgs();
            if (Array.IndexOf(args, "--rpg-smoke") < 0)
            {
                enabled = false;
                yield break;
            }

            string outDir = GetArg(args, "--rpg-smoke-output")
                ?? Path.Combine(Application.persistentDataPath, "RpgSmoke", DateTime.UtcNow.ToString("yyyyMMdd-HHmmss"));
            outDir = Path.GetFullPath(outDir);
            Directory.CreateDirectory(outDir);
            _game.SaveRootOverride = Path.Combine(outDir, "Saves");
            string theme = GetArg(args, "--rpg-smoke-theme") ?? "High Medieval Dragonwilds & Clockwork Forges";

            Debug.Log("RPG_SMOKE_START " + outDir);
            var report = new JObject { ["theme"] = theme, ["steps"] = new JArray() };
            JArray steps = (JArray)report["steps"];

            // Wait for orchestrator bootstrap + model warmup
            float bootWait = Time.realtimeSinceStartup + 140f;
            while (!_game.CompanionReady && Time.realtimeSinceStartup < bootWait)
                yield return new WaitForSeconds(0.25f);
            report["companionReady"] = _game.CompanionReady;

            // Step 1: Interview -> World Creation
            _game.StartNewWorldInterview();
            yield return WaitWhileBusy(60f);
            ScreenCapture.CaptureScreenshot(Path.Combine(outDir, "01-interview.png"));

            var interviewTask = _game.SubmitInterviewOrChatAsync(
                $"My name is Aldric. The world style is {theme}. My character concept is a Dragonscale Artificer. Your narrator name is Vesper. Please record all four preferences.");
            yield return WaitTask(interviewTask, 120f);

            if (_game.Phase == GamePhase.Interview)
            {
                var finishTask = _game.SubmitInterviewOrChatAsync(
                    $"username: Aldric; style: {theme}; character_concept: Dragonscale Artificer; ai_name: Vesper");
                yield return WaitTask(finishTask, 120f);
            }

            yield return WaitWhileBusy(180f);
            bool inWorld = _game.Phase == GamePhase.Exploring && _game.Repository != null;
            steps.Add(new JObject
            {
                ["step"] = "world_created",
                ["ok"] = inWorld,
                ["phase"] = _game.Phase.ToString(),
                ["region"] = _game.Repository?.CurrentRegion?.Name ?? "",
                ["attributes"] = _game.Repository != null ? new JArray(_game.Repository.Manifest.Attributes.Select(a => a.Name)) : new JArray(),
                ["skills"] = _game.Repository != null ? new JArray(_game.Repository.Manifest.Skills.Select(s => s.Name)) : new JArray(),
                ["feedTail"] = new JArray(_game.FeedLines.Skip(Math.Max(0, _game.FeedLines.Count - 6)))
            });
            if (!inWorld)
            {
                WriteResult(outDir, report, false);
                QuitIfRequested(args);
                yield break;
            }

            yield return new WaitForSeconds(0.5f);
            ScreenCapture.CaptureScreenshot(Path.Combine(outDir, "02-starting-region.png"));

            // Step 2: Pickup ground item & interact with prop
            WorldRepository repo = _game.Repository;
            ItemRecord groundItem = repo.Items.Values.FirstOrDefault(i => i.RegionId == repo.CurrentRegion.Id);
            if (groundItem != null)
            {
                SimulationResult pick = RpgSimulation.PickupItem(repo, repo.Campaign.PlayerEntityId, groundItem.Id);
                steps.Add(new JObject { ["step"] = "pickup_item", ["ok"] = pick.Ok, ["msg"] = pick.Message });
            }

            PropRecord prop = repo.CurrentRegion.Props.FirstOrDefault();
            if (prop != null)
            {
                SimulationResult propRes = RpgSimulation.PerformPropTask(repo, repo.Campaign.PlayerEntityId, prop.Id);
                steps.Add(new JObject { ["step"] = "prop_check", ["ok"] = propRes.Ok, ["msg"] = propRes.Message });
            }

            // Step 3: Talk directly to an NPC via scoped NPC agent + perform a freeform narrator action
            CharacterRecord npc = repo.Characters.Values.FirstOrDefault(c => c.Kind == EntityKind.Npc && !c.IsHostile && c.RegionId == repo.CurrentRegion.Id);
            if (npc != null)
            {
                var npcViewGo = new GameObject("TempNpcTarget");
                WorldObjectView npcView = npcViewGo.AddComponent<WorldObjectView>();
                npcView.Kind = WorldObjectKind.Npc;
                npcView.EntityId = npc.Id;
                _game.TriggerPrimaryInteraction(npcView);
                Destroy(npcViewGo);
                yield return new WaitForSeconds(0.15f);
                yield return WaitWhileBusy(90f);
                steps.Add(new JObject
                {
                    ["step"] = "npc_dialogue",
                    ["ok"] = !string.IsNullOrEmpty(_game.NarratorBanner),
                    ["npc"] = npc.Name,
                    ["banner"] = _game.NarratorBanner
                });
                // End conversation and also test freeform narrator intent
                var freeTask = _game.PerformFreeformIntentForTestAsync("Survey the area carefully for clues or leverage regarding the local situation.");
                yield return WaitTask(freeTask, 90f);
                steps.Add(new JObject
                {
                    ["step"] = "freeform_narrator_action",
                    ["ok"] = !string.IsNullOrEmpty(_game.NarratorBanner),
                    ["banner"] = _game.NarratorBanner
                });
            }

            // Step 4: Agentic God / Cheat Mode (spawn missing item + fix clipping + grant XP/LP)
            var godTask = _game.SubmitGodCommandAsync("Spawn item \"Wyrmglass Seal Key\" into player inventory, unstuck any clipping props, and grant 150 XP and 3 LP to player.main.");
            yield return WaitTask(godTask, 90f);
            yield return new WaitForSeconds(0.4f);
            ScreenCapture.CaptureScreenshot(Path.Combine(outDir, "03-after-god-mode.png"));
            steps.Add(new JObject
            {
                ["step"] = "god_mode",
                ["ok"] = repo.Player.InventoryItemIds.Count >= 1,
                ["inventoryCount"] = repo.Player.InventoryItemIds.Count,
                ["playerLevel"] = repo.Player.Progression.Level,
                ["playerXp"] = repo.Player.Progression.Xp
            });

            // Step 5: Frontier expansion — travel through frontier exit to newly generated area!
            RegionExit frontier = repo.CurrentRegion.Exits.FirstOrDefault(e => string.IsNullOrEmpty(e.TargetRegionId))
                                  ?? repo.CurrentRegion.Exits.FirstOrDefault();
            string startRegId = repo.CurrentRegion.Id;
            if (frontier != null)
            {
                frontier.IsLocked = false;
                var viewGo = new GameObject("TempExitTarget");
                WorldObjectView exitView = viewGo.AddComponent<WorldObjectView>();
                exitView.Kind = WorldObjectKind.Exit;
                exitView.EntityId = frontier.ExitId;
                _game.TriggerPrimaryInteraction(exitView);
                Destroy(viewGo);
                yield return new WaitForSeconds(0.2f);
                yield return WaitWhileBusy(180f);
            }

            yield return new WaitForSeconds(0.5f);
            ScreenCapture.CaptureScreenshot(Path.Combine(outDir, "04-frontier-region.png"));
            bool movedRegion = repo.CurrentRegion.Id != startRegId && repo.Regions.Count >= 2;
            steps.Add(new JObject
            {
                ["step"] = "frontier_travel",
                ["ok"] = movedRegion,
                ["newRegion"] = repo.CurrentRegion.Name,
                ["totalRegions"] = repo.Regions.Count
            });

            // Step 6: Live TTS -> STT round-trip + Placeholder Visual/3D/Animation pipeline verification
            var client = _game.ActiveOrchestratorClient;
            if (client != null)
            {
                var audioVisualStep = new JObject { ["step"] = "tts_stt_and_placeholder_visuals" };
                var ttsTask = client.SynthesizeAsync("Welcome to Echo Cradle. The frontier awaits your decision.");
                yield return WaitTask(ttsTask, 60f);
                if (ttsTask.IsCompletedSuccessfully)
                {
                    EchoCradle.Orchestration.PcmAudio ttsPcm = ttsTask.Result;
                    byte[] pcm16k = Downsample24kTo16k(ttsPcm.Samples);
                    var sttTask = client.TranscribeAsync(pcm16k);
                    yield return WaitTask(sttTask, 60f);
                    string transcript = sttTask.IsCompletedSuccessfully ? sttTask.Result : "";
                    audioVisualStep["ttsSamples"] = ttsPcm.Samples.Length / 2;
                    audioVisualStep["sttTranscript"] = transcript;
                    audioVisualStep["voiceOk"] = ttsPcm.Samples.Length > 1000 && !string.IsNullOrWhiteSpace(transcript);
                }
                else
                {
                    audioVisualStep["voiceOk"] = false;
                    audioVisualStep["voiceError"] = ttsTask.Exception?.GetBaseException().Message ?? "timeout";
                }

                var imgTask = client.GenerateImageAsync($"{theme}: {repo.Player.Name}", repo.Campaign.Seed, "", 30000);
                yield return WaitTask(imgTask, 30f);
                if (imgTask.IsCompletedSuccessfully)
                {
                    var imgRes = imgTask.Result;
                    var boxTask = client.Generate3DAsync(imgRes.Payload, repo.Campaign.Seed, 30000);
                    yield return WaitTask(boxTask, 30f);
                    var animTask = boxTask.IsCompletedSuccessfully
                        ? client.Animate3DAsync(boxTask.Result.Payload, repo.Campaign.Seed, 30000)
                        : null;
                    if (animTask != null) yield return WaitTask(animTask, 30f);

                    bool visOk = animTask != null && animTask.IsCompletedSuccessfully && animTask.Result.ByteLength > 256;
                    audioVisualStep["visualOk"] = visOk;
                    audioVisualStep["pngBytes"] = imgRes.ByteLength;
                    audioVisualStep["animatedGlbBytes"] = visOk ? animTask.Result.ByteLength : 0;

                    yield return WaitTask(client.ReleaseArtifactAsync(imgRes.ArtifactId), 5f);
                    if (boxTask.IsCompletedSuccessfully) yield return WaitTask(client.ReleaseArtifactAsync(boxTask.Result.ArtifactId), 5f);
                    if (visOk) yield return WaitTask(client.ReleaseArtifactAsync(animTask.Result.ArtifactId), 5f);
                }
                else
                {
                    audioVisualStep["visualOk"] = false;
                }
                audioVisualStep["ok"] = ((bool?)audioVisualStep["voiceOk"] ?? false) && ((bool?)audioVisualStep["visualOk"] ?? false);
                steps.Add(audioVisualStep);
            }

            // Step 7: Save & reload verification
            string saveFolder = repo.SaveFolder;
            repo.SaveToDisk();
            WorldRepository reloaded = WorldRepository.LoadFromDisk(saveFolder);
            bool reloadOk = reloaded.Regions.Count == repo.Regions.Count &&
                            reloaded.Campaign.WorldTheme == repo.Campaign.WorldTheme &&
                            reloaded.Player.Progression.Xp == repo.Player.Progression.Xp;
            steps.Add(new JObject { ["step"] = "save_reload", ["ok"] = reloadOk, ["saveFolder"] = saveFolder });

            bool allStepsOk = steps.All(s => (bool?)s["ok"] == true);
            WriteResult(outDir, report, inWorld && movedRegion && reloadOk && allStepsOk);
            QuitIfRequested(args);
        }

        private static byte[] Downsample24kTo16k(byte[] pcm24k)
        {
            int inSamples = pcm24k.Length / 2;
            int outSamples = (int)(inSamples * (16000.0 / 24000.0));
            var outBytes = new byte[outSamples * 2];
            for (int i = 0; i < outSamples; i++)
            {
                int srcIdx = Math.Min(inSamples - 1, (int)(i * 1.5));
                outBytes[i * 2] = pcm24k[srcIdx * 2];
                outBytes[i * 2 + 1] = pcm24k[srcIdx * 2 + 1];
            }
            return outBytes;
        }

        private static void QuitIfRequested(string[] args)
        {
            if (Array.IndexOf(args, "--quit-after-smoke") < 0) return;
#if UNITY_EDITOR
            UnityEditor.EditorApplication.isPlaying = false;
#else
            Application.Quit();
#endif
        }

        private IEnumerator WaitWhileBusy(float timeoutSec)
        {
            float end = Time.realtimeSinceStartup + timeoutSec;
            while (_game.IsBusy && Time.realtimeSinceStartup < end)
                yield return null;
        }

        private static IEnumerator WaitTask(System.Threading.Tasks.Task task, float timeoutSec)
        {
            float end = Time.realtimeSinceStartup + timeoutSec;
            while (!task.IsCompleted && Time.realtimeSinceStartup < end)
                yield return null;
        }

        private static void WriteResult(string outDir, JObject report, bool success)
        {
            report["success"] = success;
            report["completedUtc"] = DateTime.UtcNow.ToString("O");
            File.WriteAllText(Path.Combine(outDir, "rpg-smoke-result.json"), report.ToString(Formatting.Indented));
            Debug.Log((success ? "RPG_SMOKE_PASSED " : "RPG_SMOKE_FAILED ") + outDir);
        }

        private static string GetArg(string[] args, string key)
        {
            int idx = Array.IndexOf(args, key);
            return idx >= 0 && idx + 1 < args.Length ? args[idx + 1] : null;
        }
    }
}
