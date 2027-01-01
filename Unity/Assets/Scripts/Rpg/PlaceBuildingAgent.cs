using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EchoCradle.Orchestration;
using EchoCradle.Prompts;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// Lets the language model build a place: it answers with commands, the program carries them out and shows
    /// the problems and a map from above, until the model says that the place is finished. What a place contains
    /// is only the model's decision; it works from a brief it wrote for itself and may rewrite.
    /// </summary>
    public sealed class PlaceBuildingAgent
    {
        /// <summary>A place that is still not finished then stays as it is.</summary>
        private const int MostRounds = 12;
        private const int DeadlineMs = 5 * 60 * 1000;
        private readonly OrchestratorClient _client;
        private readonly PromptLibrary _prompts;

        public PlaceBuildingAgent(OrchestratorClient client, PromptLibrary prompts)
        {
            _client = client;
            _prompts = prompts;
        }

        /// <summary>
        /// Fills <see cref="GridMap.Steps"/> of the land's map. Only a cancelled call fails: when an answer does not
        /// come, what stands so far stays.
        /// </summary>
        /// <param name="notes">What the model wrote for itself about building in this world.</param>
        /// <returns>The notes, rewritten if the model learned something.</returns>
        public async Task<string> BuildAsync(PlaceGround land, PromptValues values, string notes, Action<string> onProgress,
            CancellationToken token, OrchestratorPriority priority)
        {
            GridMap map = land.Map;
            var place = new PlaceBuilder(land);
            JArray messages = _prompts.Load("world/build").Render(values
                .Set("place.name", map.Name).Set("place.summary", map.Summary).Set("place.brief", map.Brief).Set("builder.notes", notes)
                .Set("place.ground", Ground(map)).Set("place.ways", string.Join("", land.Ways.Select(Way)))
                .Set("place.finished", string.Join(", ", map.FinishedSides))
                .Set("place.arriving", string.Join("", map.Arriving.Select(PlaceSurroundings.Describe)))
                .Set("place.surfaces", string.Join(", ", map.Surfaces.Select(s => s.Name)))
                .Set("place.assets", string.Join("", map.Assets.Select(Asset))));
            string conversation = $"place-{land.X}-{land.Y}";
            var clock = System.Diagnostics.Stopwatch.StartNew();
            bool saidDone = false;
            for (int round = 1; round <= MostRounds; round++)
            {
                onProgress?.Invoke($"Building the place, step {round}…");
                string step;
                try
                {
                    step = await _client.PlainTextAsync(messages, 4000, 0.6f, DeadlineMs, token, priority, OrchestratorReasoning.Low, conversation);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception error)
                {
                    Debug.LogWarning($"PLACE_BUILD at={land.X},{land.Y} round {round} failed: {error.Message}");
                    break;
                }
                int problems = 0;
                (string answer, byte[] picture) = await Task.Run(() =>
                {
                    List<string> done = place.Plan.Run(step);
                    place.Finish();
                    return (PlaceCheck.Answer(place, done, out problems), PlaceTopView.Picture(place));
                }, token);
                map.Steps.Add(step);
                Debug.Log($"PLACE_BUILD at={land.X},{land.Y} round={round} seconds={clock.Elapsed.TotalSeconds:F0} commands={step.Split('\n').Length} " +
                          $"problems={problems} placed={place.Standing.Count} grown={place.Grown.Count} done={place.Plan.Done}\n{step}\n---\n{answer}");
                // Finished with problems left: they are shown once more, then the model has the last word.
                if (place.Plan.Done && (problems == 0 || saidDone)) break;
                saidDone |= place.Plan.Done;
                foreach (JObject old in messages.OfType<JObject>()) // Only the newest map matters.
                    if ((string)old["role"] == "user" && old["content"] is JArray parts) old["content"] = parts[0]["text"];
                messages.Add(new JObject { ["role"] = "assistant", ["content"] = step });
                messages.Add(new JObject
                {
                    ["role"] = "user",
                    ["content"] = new JArray(new JObject { ["type"] = "text", ["text"] = answer }, OrchestratorImages.Part(picture))
                });
            }
            return place.Plan.Lessons.Length > 0 ? place.Plan.Lessons : notes;
        }

        private static string Ground(GridMap map) => "\n" + string.Join("\n", map.Rows) + "\n" + string.Join("\n", map.Legend.Select(l =>
            $"{l.Letter} = {l.Description}, {l.Shape}, {N(l.Height)} m high, {l.Surface}" + (l.Liquid.Length == 0 ? "" : ", " + l.Liquid.Split('#')[0].Trim())));

        private static string Way(PlaceWay way)
        {
            var points = new List<Vector2>();
            for (int i = 0; i < way.Points.Count; i += 12) points.Add(way.Points[i]);
            points.Add(way.Points[way.Points.Count - 1]);
            return $"\n{way.Name} | {string.Join(", ", points.Select(PlacePlan.At))} | width {N(way.Width)} | surface {way.Surface}";
        }

        private static string Asset(MapAsset a) => $"\n{a.Name} | {N(a.Width)} wide, {N(a.Depth)} deep, {N(a.Height)} high" +
            (a.IsBuilding ? $" | building, door {N(a.DoorOffset)} from the middle of its front" : a.Foot > 0f ? $" | {N(a.FootWidth)} at the ground" : "");

        private static string N(float v) => v.ToString("0.##", CultureInfo.InvariantCulture);
    }
}
