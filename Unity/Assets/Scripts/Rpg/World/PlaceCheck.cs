using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// Names what cannot be in a finished step: things inside each other, on ways, in liquid, on slopes, in
    /// the air, closed doors. It never says what a place should contain.
    /// </summary>
    public static class PlaceCheck
    {
        private sealed class Finding
        {
            public float Worst;
            public readonly List<PlaceThing> Things = new List<PlaceThing>();
            public Func<float, string> Text;
        }

        /// <summary>The program's answer to one step.</summary>
        public static string Answer(PlaceBuilder place, List<string> done, out int problems)
        {
            var lines = new List<string> { "Done:" };
            lines.AddRange(done);
            foreach (PlaceSpread s in place.Plan.Spreads)
                if (s.Placed < s.Count) lines.Add($"{s.Id}: only {s.Placed} of {s.Count} found room");
            List<string> open = place.Plan.Things.Select(t => t.LeftOutFor).Where(o => o.Length > 0).Distinct().OrderBy(o => o, StringComparer.Ordinal).ToList();
            if (open.Count > 0) lines.Add("Rows are left open at: " + string.Join(", ", open));
            lines.AddRange(place.KeptIn);
            List<string> found = Problems(place, out List<string> wading);
            found.AddRange(PlaceExits.NotContinued(place).Select(w => $"way {w.Name} of the neighbour in the {w.Side} ends at {PlacePlan.At(w.At)}: no way goes on from there"));
            problems = found.Count + done.Count(d => d.StartsWith("NOT DONE"));
            lines.Add("Problems: " + (found.Count == 0 ? "none" : found.Count.ToString()));
            lines.AddRange(found);
            if (wading.Count > 0) lines.Add("In liquid, no problem for what belongs there: " + string.Join("; ", wading));
            List<PlaceThing> big = place.Standing.Where(t => t.Asset.IsBuilding || !t.InRow && Mathf.Max(t.Asset.FootWidth, t.Asset.FootDepth) > PlaceBuilder.Big).ToList();
            if (big.Count > 0) lines.Add("Big things: " + string.Join("; ", big.Select(t => t.Id + " " + PlacePlan.Cover(t.Box().Cover()))));
            lines.Add($"Things placed: {place.Standing.Count}, grown: {place.Grown.Count}");
            return string.Join("\n", lines);
        }

        /// <param name="wading">What stands in liquid and is no house; a post or a boat may, a table may not.</param>
        public static List<string> Problems(PlaceBuilder place, out List<string> wading)
        {
            var found = new Dictionary<(string, int, string), Finding>();
            void Note(PlaceThing thing, string other, float depth, Func<float, string> text)
            {
                var key = (thing.Asset.Name, thing.Group, other);
                if (!found.TryGetValue(key, out Finding finding)) found[key] = finding = new Finding { Text = text };
                finding.Worst = Mathf.Max(finding.Worst, depth);
                if (!finding.Things.Contains(thing)) finding.Things.Add(thing);
            }

            List<PlaceThing> things = place.Standing;
            PlaceBox[] boxes = things.Select(t => t.Box()).ToArray();
            PlaceGround ground = place.Ground;
            for (int i = 0; i < things.Count; i++)
            {
                PlaceThing t = things[i];
                PlaceBox box = boxes[i];
                for (int k = 0; k < i; k++)
                {
                    PlaceThing o = things[k];
                    if (t.InRow && t.Group == o.Group) continue;
                    if (t.Up >= o.Up + o.Asset.Height * 0.8f || o.Up >= t.Up + t.Asset.Height * 0.8f) continue;
                    float depth = box.Overlap(boxes[k]);
                    string name = o.InRow ? o.Asset.Name : o.Id;
                    if (depth > PlaceBuilder.Touch) Note(t, name, depth, d => $"overlaps {name} by {M(d)} m");
                }
                (Vector2 low, Vector2 high) = box.Cover();
                float over = Mathf.Max(Mathf.Max(-low.x, -low.y), Mathf.Max(high.x, high.y)) - PlaceGround.Half;
                if (over > 0.01f) Note(t, "outside", over, d => $"stands {M(d)} m outside the place");
                foreach (PlaceWay way in place.Ways)
                {
                    float depth = way.Owner == t ? 0f : way.DepthIn(box); // A path starts at its own house.
                    if (depth > 0.1f) Note(t, way.Name, depth, d => $"stands on way {way.Name}, {M(d)} m in from its edge");
                }
                float wet = 0f, bottom = float.MaxValue, top = float.MinValue;
                foreach (Vector2 p in box.Samples())
                {
                    float h = ground.HeightAt(p.x, p.y);
                    bottom = Mathf.Min(bottom, h);
                    top = Mathf.Max(top, h);
                    wet = Mathf.Max(wet, ground.WaterAt(p.x, p.y) - h);
                }
                bool inLiquid = wet > 0.02f;
                if (inLiquid) Note(t, "liquid", wet, d => $"stands in liquid, {M(d)} m deep");
                if (!t.Joined && t.Up <= 0f && top - bottom > 0.4f && (!inLiquid || t.Asset.IsBuilding)) Note(t, "slope", top - bottom, d => $"stands on a slope, {M(d)} m between its corners");
                if (t.Up > 0f && !IsCarried(things, boxes, i)) Note(t, "air", t.Up, d => $"floats at height {M(d)} m, nothing below carries it");
            }
            foreach (PlaceThing house in things.Where(t => t.Asset.IsBuilding))
            {
                PlaceBox door = house.DoorBox();
                for (int k = 0; k < things.Count; k++)
                {
                    float depth = things[k] == house ? 0f : boxes[k].Overlap(door);
                    if (depth > 0.02f) Note(things[k], "door of " + house.Id, depth, d => "blocks the door of " + house.Id);
                }
            }
            string Line(Finding f) => PlacePlan.Range(f.Things) + " " + f.Text(f.Worst);
            bool Wades(KeyValuePair<(string, int, string other), Finding> f) => f.Key.other == "liquid" && !f.Value.Things[0].Asset.IsBuilding;
            wading = found.Where(Wades).Select(f => Line(f.Value)).ToList();
            return found.Where(f => !Wades(f)).Select(f => Line(f.Value)).Concat(ClosedDoors(place, boxes)).ToList();
        }

        private static string M(float v) => PlacePlan.Text(Mathf.Max(0.1f, v));

        private static bool IsCarried(List<PlaceThing> things, PlaceBox[] boxes, int i)
        {
            var middle = new PlaceBox(boxes[i].Centre, 0.05f, 0.05f, 0f);
            for (int k = 0; k < things.Count; k++)
                if (k != i && Mathf.Abs(things[k].Up + things[k].Asset.Height - things[i].Up) < 0.12f &&
                    (boxes[i].Overlap(boxes[k]) > 0.1f || middle.Overlap(boxes[k]) > 0f)) return true;
            return false;
        }

        /// <summary>A walker 0.6 m wide starts on every way and at the edge of the place.</summary>
        private static List<string> ClosedDoors(PlaceBuilder place, PlaceBox[] boxes)
        {
            var closed = new List<string>();
            if (!place.Standing.Any(t => t.Asset.IsBuilding)) return closed;
            const int n = PlaceGround.Half * 4; // Two cells per metre.
            int Cell(float v) => Mathf.Clamp(Mathf.FloorToInt((v + PlaceGround.Half) * 2f), 0, n - 1);
            var taken = new bool[n * n]; // Blocked or already walked.
            foreach (PlaceBox b in boxes.Concat(place.Grown.Where(t => t.Asset.Longest >= 1.2f).Select(t => t.Box())))
            {
                float r = b.Reach + 0.5f;
                for (int y = Cell(b.Centre.y - r); y <= Cell(b.Centre.y + r); y++)
                for (int x = Cell(b.Centre.x - r); x <= Cell(b.Centre.x + r); x++)
                    if (b.Distance(new Vector2((x + 0.5f) * 0.5f - PlaceGround.Half, (y + 0.5f) * 0.5f - PlaceGround.Half)) <= 0.3f) taken[y * n + x] = true;
            }
            var walked = new bool[n * n];
            var next = new Stack<int>();
            void Visit(int i)
            {
                if (taken[i]) return;
                taken[i] = walked[i] = true;
                next.Push(i);
            }
            for (int i = 0; i < n; i++) { Visit(i); Visit((n - 1) * n + i); Visit(i * n); Visit(i * n + n - 1); }
            foreach (PlaceWay way in place.Ways)
            foreach (Vector2 p in way.Points) Visit(Cell(p.y) * n + Cell(p.x));
            while (next.Count > 0)
            {
                int i = next.Pop();
                if (i % n > 0) Visit(i - 1);
                if (i % n < n - 1) Visit(i + 1);
                if (i >= n) Visit(i - n);
                if (i < n * (n - 1)) Visit(i + n);
            }
            foreach (PlaceThing house in place.Standing.Where(t => t.Asset.IsBuilding))
            {
                Vector2 p = house.DoorPoint(1f);
                bool reached = false;
                for (int dy = -1; dy <= 1; dy++)
                for (int dx = -1; dx <= 1; dx++)
                    reached |= walked[Cell(p.y + dy * 0.5f) * n + Cell(p.x + dx * 0.5f)];
                if (!reached) closed.Add($"the door of {house.Id} cannot be reached on foot");
            }
            return closed;
        }
    }
}
