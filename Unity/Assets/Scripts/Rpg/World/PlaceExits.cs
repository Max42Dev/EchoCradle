using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// Makes the ways of a new place fit its finished neighbours, which never change: across a finished border a way
    /// leads only where one of theirs arrives, and every way that arrives goes on.
    /// </summary>
    public static class PlaceExits
    {
        /// <summary>A way that ends this close to the border, or nearer, is meant to leave the place. Metres.</summary>
        private const float Leaves = 8f;
        /// <summary>An end this close to an arriving way is meant for it. Metres.</summary>
        private const float Joins = 10f;
        /// <summary>Free metres between a finished border and a way that may not cross it.</summary>
        private const float Stops = 4f;

        /// <summary>Leads the ends of a way to the border or keeps them off it. Returns the finished sides it may not cross.</summary>
        public static List<string> Fit(PlaceWay way, GridMap map)
        {
            var closed = new List<string>();
            if (way.Points.Count == 0) return closed;
            ArrivingWay first = Meant(map, way.Points[0]), last = Meant(map, way.Points[way.Points.Count - 1]);
            foreach ((string side, int dx, int dy) in WorldAtlas.Sides)
            {
                if (!map.FinishedSides.Contains(side)) continue;
                if (first?.Side != side && PlaceWay.SideOf(way.Points[0]) == side ||
                    last?.Side != side && PlaceWay.SideOf(way.Points[way.Points.Count - 1]) == side) closed.Add(side);
                float most = PlaceGround.Half - Stops - way.Width * 0.5f;
                for (int i = 0; i < way.Points.Count; i++)
                {
                    Vector2 p = way.Points[i];
                    float over = dx * p.x + dy * p.y - most;
                    if (over > 0f) way.Points[i] = p - new Vector2(dx, dy) * over;
                }
            }
            if (last != null) LeadTo(way.Points, last.At); else ToBorder(way.Points, map);
            way.Points.Reverse();
            if (first != null) LeadTo(way.Points, first.At); else ToBorder(way.Points, map);
            way.Points.Reverse();
            return closed;
        }

        private static ArrivingWay Meant(GridMap map, Vector2 end) =>
            map.Arriving.Where(a => (a.At - end).magnitude <= Joins).OrderBy(a => (a.At - end).sqrMagnitude).FirstOrDefault();

        private static void LeadTo(List<Vector2> points, Vector2 to)
        {
            Vector2 from = points[points.Count - 1];
            int n = Mathf.CeilToInt((to - from).magnitude);
            for (int k = 1; k <= n; k++) points.Add(Vector2.Lerp(from, to, k / (float)n));
        }

        /// <summary>An end that runs toward a near open border goes on to it, so that the next place can go on with the way.</summary>
        private static void ToBorder(List<Vector2> points, GridMap map)
        {
            if (points.Count < 2) return;
            Vector2 last = points[points.Count - 1], runs = (last - points[Mathf.Max(0, points.Count - 4)]).normalized;
            foreach ((string side, int dx, int dy) in WorldAtlas.Sides)
            {
                float left = PlaceGround.Half - (dx * last.x + dy * last.y);
                if (map.FinishedSides.Contains(side) || left <= 0.01f || left > Leaves || dx * runs.x + dy * runs.y < 0.6f) continue;
                LeadTo(points, last + new Vector2(dx, dy) * left);
                return;
            }
        }

        /// <summary>The ways of the neighbours that no way of this place goes on with.</summary>
        public static List<ArrivingWay> NotContinued(PlaceBuilder place) => place.Ground.Map.Arriving.Where(a =>
            place.Ways.All(w => w.Points.Count == 0 || w.Distance(a.At) > 1f)).ToList();

        /// <summary>
        /// Builds what the language model left out: every arriving way is led to the nearest way of this place, or to
        /// its heart. Returns the commands, to be saved as a step; "" when nothing was missing.
        /// </summary>
        public static string Complete(PlaceBuilder place)
        {
            var steps = new List<string>();
            foreach (ArrivingWay arriving in NotContinued(place))
            {
                if (NotContinued(place).All(a => a != arriving)) continue; // The way before it served it too.
                string name = arriving.Name;
                for (int n = 2; place.Ways.Any(w => string.Equals(w.Name, name, System.StringComparison.OrdinalIgnoreCase)); n++) name = arriving.Name + " " + n;
                string surface = place.Plan.Map.Surfaces.Any(s => s.Name == arriving.Surface) ? arriving.Surface : place.Plan.Map.Legend[0].Surface;
                string step = $"way {name} | {string.Join(", ", Route(place, arriving).Select(PlacePlan.At))} | width {PlacePlan.Text(arriving.Width)} | surface {surface}";
                place.Plan.Run(step);
                place.Finish();
                steps.Add(step);
            }
            return string.Join("\n", steps);
        }

        /// <summary>The cheapest walk from the border: around things, rather not through liquid or up steep slopes. Never fails.</summary>
        private static List<Vector2> Route(PlaceBuilder place, ArrivingWay arriving)
        {
            const int n = PlaceGround.Half * 2 + 1;
            PlaceGround ground = place.Ground;
            Vector2 At(int i) => new Vector2(i % n - PlaceGround.Half, i / n - PlaceGround.Half);
            int Cell(Vector2 p) => Mathf.Clamp(Mathf.RoundToInt(p.y) + PlaceGround.Half, 0, n - 1) * n + Mathf.Clamp(Mathf.RoundToInt(p.x) + PlaceGround.Half, 0, n - 1);

            var price = new float[n * n];
            for (int i = 0; i < price.Length; i++)
            {
                Vector2 p = At(i);
                price[i] = 1f + 4f * ground.Slope(p.x, p.y) + (ground.IsDry(p.x, p.y) ? 0f : 5f);
                // Along the border there is nothing to walk to.
                if (Mathf.Max(Mathf.Abs(p.x), Mathf.Abs(p.y)) > PlaceGround.Half - Stops - arriving.Width) price[i] += 3f;
            }
            foreach (PlaceThing thing in place.Standing.Where(t => !t.InRow && t.Up <= 0f))
            {
                PlaceBox box = thing.Box();
                (Vector2 low, Vector2 high) = box.Cover();
                float reach = arriving.Width * 0.5f + 0.5f;
                for (float z = Mathf.Floor(low.y - reach); z <= high.y + reach; z++)
                for (float x = Mathf.Floor(low.x - reach); x <= high.x + reach; x++)
                    if (Mathf.Abs(x) <= PlaceGround.Half && Mathf.Abs(z) <= PlaceGround.Half && box.Distance(new Vector2(x, z)) < reach) price[Cell(new Vector2(x, z))] = 60f;
            }

            var goal = new bool[n * n];
            List<Vector2> ends = place.Ways.SelectMany(w => w.Points).Where(p => (p - arriving.At).magnitude > 1f).ToList();
            if (ends.Count == 0) ends.Add(ground.FreePoint(ground.Heart, arriving.Width, null));
            foreach (Vector2 end in ends) goal[Cell(end)] = true;

            int start = Cell(arriving.At), found = start;
            var cost = new float[n * n];
            var from = new int[n * n];
            for (int i = 0; i < cost.Length; i++) cost[i] = float.MaxValue;
            cost[start] = 0f;
            from[start] = -1;
            var open = new SortedSet<(float cost, int cell)> { (0f, start) };
            while (open.Count > 0)
            {
                (float c, int i) = open.Min;
                open.Remove((c, i));
                found = i;
                if (goal[i] && i != start) break;
                for (int dz = -1; dz <= 1; dz++)
                for (int dx = -1; dx <= 1; dx++)
                {
                    int x = i % n + dx, z = i / n + dz, j = z * n + x;
                    if (x < 0 || z < 0 || x >= n || z >= n || j == i) continue;
                    float total = c + (dx != 0 && dz != 0 ? 1.4142f : 1f) * 0.5f * (price[i] + price[j]);
                    if (total >= cost[j]) continue;
                    if (cost[j] < float.MaxValue) open.Remove((cost[j], j));
                    cost[j] = total;
                    from[j] = i;
                    open.Add((total, j));
                }
            }
            var cells = new List<int>();
            for (int i = found; i >= 0; i = from[i]) cells.Add(i);
            cells.Reverse();

            // Straight pieces wherever they cost hardly more than the walk from cell to cell.
            float Straight(int a, int b)
            {
                Vector2 p = At(a), q = At(b);
                float length = (q - p).magnitude, sum = 0f;
                int steps = Mathf.Max(1, Mathf.CeilToInt(length));
                for (int k = 0; k < steps; k++) sum += price[Cell(Vector2.Lerp(p, q, (k + 0.5f) / steps))];
                return sum * length / steps;
            }
            var route = new List<Vector2> { arriving.At };
            for (int a = 0; a < cells.Count - 1;)
            {
                int b = cells.Count - 1;
                while (b > a + 1 && Straight(cells[a], cells[b]) > (cost[cells[b]] - cost[cells[a]]) * 1.05f + 0.5f) b--;
                route.Add(At(cells[b]));
                a = b;
            }
            return route;
        }
    }
}
