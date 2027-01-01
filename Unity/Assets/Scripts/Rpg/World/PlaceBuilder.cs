using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// Builds one place step by step: carries out the commands of a step, shapes the ground for them, stands
    /// everything on it and lets the spread things grow. The same map, seed and steps always give the same
    /// place. Never moves a deliberate thing. Safe on any thread, one at a time.
    /// </summary>
    public sealed class PlaceBuilder
    {
        /// <summary>Metres; bigger things get level ground.</summary>
        public const float Big = 3f;
        /// <summary>Metres two things may press into each other.</summary>
        public const float Touch = 0.08f;

        public readonly PlacePlan Plan;
        private readonly PlaceGround _land;
        public PlaceGround Ground { get; private set; }
        /// <summary>The ways that were here before, then the builder's own.</summary>
        public readonly List<PlaceWay> Ways = new List<PlaceWay>();
        public readonly List<PlaceArea> Areas = new List<PlaceArea>();
        /// <summary>Which ways may not leave the place as commanded, in words.</summary>
        public readonly List<string> KeptIn = new List<string>();
        /// <summary>The deliberate things without the pieces of rows that were left out.</summary>
        public readonly List<PlaceThing> Standing = new List<PlaceThing>();
        public readonly List<PlaceThing> Grown = new List<PlaceThing>();
        private readonly Dictionary<PlaceThing, (PlaceBox box, float height)> _houses = new Dictionary<PlaceThing, (PlaceBox, float)>();

        /// <param name="land">The ground without anything built, from <see cref="PlaceGroundBuilder.Land"/>.</param>
        public PlaceBuilder(PlaceGround land)
        {
            _land = land;
            Plan = new PlacePlan(land.Map);
        }

        /// <summary>The finished ground of a saved place.</summary>
        public static PlaceGround Replay(PlaceGround land) => Rebuild(land).Ground;

        /// <summary>The land with all saved steps carried out.</summary>
        public static PlaceBuilder Rebuild(PlaceGround land)
        {
            var builder = new PlaceBuilder(land);
            foreach (string step in land.Map.Steps) builder.Plan.Run(step);
            builder.Finish();
            return builder;
        }

        public void Finish()
        {
            Ways.Clear();
            Areas.Clear();
            Standing.Clear();
            Grown.Clear();
            Areas.AddRange(Plan.Lines.Where(l => !l.IsWay).Select(l => l.Area()));
            List<PlaceWay> own = Plan.Lines.Where(l => l.IsWay).Select(l => l.Way()).ToList();
            KeptIn.Clear();
            foreach (PlaceWay way in own)
                KeptIn.AddRange(PlaceExits.Fit(way, _land.Map).Select(side => $"way {way.Name} ends inside: the finished place in the {side} has no way at that point"));
            Ways.AddRange(_land.Ways);
            Ways.AddRange(own);
            LeaveOpen();
            Standing.AddRange(Plan.Things.Where(t => t.LeftOutFor.Length == 0));
            Ground = _land.Copy();
            Ground.Roads.AddRange(Ways);
            PlaceGroundBuilder.Shape(Ground, Areas, own,
                Standing.Where(t => !t.InRow && t.Up <= 0f && (t.Asset.IsBuilding || Mathf.Max(t.Asset.FootWidth, t.Asset.FootDepth) > Big)).Select(t => t.Box()).ToList());
            StandHouses();
            foreach (PlaceSpread spread in Plan.Spreads) Grow(spread);
            foreach (PlaceThing thing in Standing) Stand(thing);
            foreach (PlaceThing thing in Grown) Stand(thing);
            foreach (MapAsset asset in Ground.Map.Assets) asset.Placed = Ground.Things.Count(t => t.Asset == asset);
        }

        /// <summary>Fences open where a way or a door is; planted rows also where anything else stands.</summary>
        private void LeaveOpen()
        {
            List<(PlaceThing thing, PlaceBox box)> others = Plan.Things.Where(t => !t.Planted).Select(t => (t, t.Box())).ToList();
            List<(PlaceThing thing, PlaceBox box)> doors = Plan.Things.Where(t => t.Asset.IsBuilding).Select(t => (t, t.DoorBox())).ToList();
            foreach (PlaceThing t in Plan.Things)
            {
                t.LeftOutFor = "";
                if (!t.Joined && !t.Planted) continue;
                PlaceBox box = t.Box();
                foreach (PlaceWay way in Ways)
                    if (way.DepthIn(box) > 0.1f) { t.LeftOutFor = way.Name; break; }
                if (t.LeftOutFor.Length > 0) continue;
                foreach ((PlaceThing thing, PlaceBox door) in doors)
                    if (box.Overlap(door) > 0.02f) { t.LeftOutFor = "the door of " + thing.Id; break; }
                if (t.LeftOutFor.Length > 0 || !t.Planted) continue;
                foreach ((PlaceThing thing, PlaceBox other) in others)
                    if (box.Overlap(other) > Touch) { t.LeftOutFor = thing.Id; break; }
            }
        }

        /// <summary>
        /// The height of every building: its lowest corner touches the ground, and no ground comes up through its
        /// floor. Buildings that touch or overlap are moved apart by a few centimetres, up and aside, so their walls
        /// and roofs never lie in the same plane.
        /// </summary>
        private void StandHouses()
        {
            const float apart = 0.045f, roof = 1.3f; // Two roofs stand out this far together.
            var aside = new Vector2(0.0275f, 0.0125f); // Askew: it moves the walls of every usual direction. No distance between two parts of a building is the same.
            _houses.Clear();
            var done = new List<(PlaceBox box, float height, int step)>();
            foreach (PlaceThing house in Standing.Where(t => t.Asset.IsBuilding))
            {
                PlaceBox box = house.Box(), wide = new PlaceBox(box.Centre, box.Width + 2f * roof, box.Depth + 2f * roof, box.Facing);
                List<(PlaceBox box, float height, int step)> near = done.Where(d => wide.Overlap(d.box) > 0f).ToList();
                int step = 0;
                while (near.Any(d => d.step == step)) step++;
                box = new PlaceBox(box.Centre + aside * step, box.Width, box.Depth, box.Facing);
                float height = Lowest(box) + house.Up, rise = BuildingBuilder.RoofRise(house.Asset);
                bool Free((PlaceBox box, float height, int step) d)
                {
                    float up = Mathf.Abs(height - d.height), over = rise * Mathf.Abs(Vector2.Dot(box.Centre - d.box.Centre, box.Width < box.Depth ? box.Right : box.Front));
                    return up > apart && Mathf.Abs(up - over) > 0.01f; // Everything level, then the slopes of the roofs.
                }
                for (int i = 0; i < 100 && !near.All(Free); i++) height += 0.01f;
                done.Add((box, height, step));
                _houses[house] = (box, height);
            }
            foreach (KeyValuePair<PlaceThing, (PlaceBox box, float height)> house in _houses)
                if (house.Key.Up <= 0f) PlaceGroundBuilder.Sink(Ground, house.Value.box, house.Value.height + 0.03f);
        }

        private float Lowest(PlaceBox box) => box.Samples().Min(p => Ground.HeightAt(p.x, p.y));

        private void Stand(PlaceThing t)
        {
            PlaceBox box = t.Box();
            var placed = new PlacedThing { Asset = t.Asset, Box = box, Stretch = t.Stretch, Scale = t.Scale, Grown = t.Grown,
                Loose = t.Asset.Movable && !t.Asset.IsBuilding && !t.Grown && !t.Joined };
            if (t.Joined) // Fence pieces follow the slope.
            {
                Vector2 left = box.At(-0.5f, 0f), right = box.At(0.5f, 0f);
                float low = Ground.HeightAt(left.x, left.y), high = Ground.HeightAt(right.x, right.y);
                placed.Height = (low + high) * 0.5f;
                placed.Pitch = Mathf.Atan2(high - low, box.Width) * Mathf.Rad2Deg;
            }
            else if (_houses.TryGetValue(t, out (PlaceBox box, float height) house)) (placed.Box, placed.Height) = house;
            // On a slope the lowest corner touches the ground, so nothing hangs in the air.
            else placed.Height = Lowest(box) + t.Up;
            Ground.Things.Add(placed);
        }

        /// <summary>At random in natural groups; keeps off ways, doors, other areas (unless a rectangle was given), liquid, steep ground and everything that stands.</summary>
        private void Grow(PlaceSpread spread)
        {
            MapAsset asset = spread.Asset;
            uint seed = TerrainNoise.Hash(Ground.X, Ground.Y, Ground.Seed) + TerrainNoise.HashText(spread.Id) + spread.Seed * 131u;
            float size = Mathf.Max(asset.Width, asset.Depth), foot = Mathf.Max(asset.FootWidth, asset.FootDepth);
            PlaceArea area = spread.Area == null ? spread.Rectangle : Areas.Find(a => a.Name == spread.Area.Name);
            const float edge = PlaceGround.Half - 1f;
            (Vector2 low, Vector2 high) = area?.Cover() ?? (new Vector2(-edge, -edge), new Vector2(edge, edge));
            List<PlaceThing> solid = Standing.Concat(Grown).ToList();
            List<PlaceBox> boxes = solid.Select(t => t.Box()).ToList(), doors = Standing.Where(t => t.Asset.IsBuilding).Select(t => t.DoorBox()).ToList();
            var own = new List<PlaceBox>();
            spread.Placed = 0;
            for (int i = 0; i < 60 * spread.Count + 400 && spread.Placed < spread.Count && solid.Count + own.Count < PlacePlan.MostThings; i++)
            {
                float Random(int what) => TerrainNoise.Random(i, what, seed);
                var p = new Vector2(Mathf.Lerp(low.x, high.x, Random(1)), Mathf.Lerp(low.y, high.y, Random(2)));
                float crowd = 0.5f + 0.5f * TerrainNoise.Smooth(p.x / 14f, p.y / 14f, seed + 7u);
                if (Random(3) > TerrainNoise.Step(0.35f, 0.75f, crowd) + 0.04f) continue;
                if (Mathf.Abs(p.x) > edge || Mathf.Abs(p.y) > edge || area != null && !area.Contains(p)) continue;
                if (spread.Letter.Length > 0 && PlacePainter.LegendAt(Ground, p.x, p.y).Letter != spread.Letter) continue;
                if (!Ground.IsDry(p.x, p.y) || !IsLevel(p, foot)) continue;
                if (Ways.Any(w => w.Distance(p) < w.Width * 0.5f + foot * 0.6f + 0.2f)) continue;
                if (spread.Rectangle == null && Areas.Any(a => a != area && a.Distance(p) < foot * 0.5f)) continue;
                var thing = new PlaceThing { Id = spread.Id, Asset = asset, Position = p, Facing = 360f * Random(4), Scale = 0.7f + 0.5f * Random(5), Grown = true };
                PlaceBox box = thing.Box();
                if (own.Any(o => (o.Centre - p).magnitude < 0.5f * size || box.Overlap(o) > 0f)) continue;
                var crown = new PlaceBox(p, size * thing.Scale * 0.8f, size * thing.Scale * 0.8f, 0f);
                bool free = true;
                for (int k = 0; k < boxes.Count && free; k++)
                    free = box.Overlap(boxes[k]) <= 0f && !(solid[k].Asset.IsBuilding && crown.Overlap(boxes[k]) > 0f);
                if (!free || doors.Any(d => box.Overlap(d) > 0f)) continue;
                own.Add(box);
                Grown.Add(thing);
                spread.Placed++;
            }
        }

        private bool IsLevel(Vector2 p, float foot)
        {
            float low = float.MaxValue, high = float.MinValue;
            foreach (Vector2 q in new PlaceBox(p, foot, foot, 0f).Samples())
            {
                float h = Ground.HeightAt(q.x, q.y);
                low = Mathf.Min(low, h);
                high = Mathf.Max(high, h);
            }
            return high - low < 0.25f + 0.08f * foot;
        }
    }
}
