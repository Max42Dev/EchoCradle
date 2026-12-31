using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>A way or an area as commanded; its points may belong to a thing and then move with it.</summary>
    public sealed class PlaceLine
    {
        public string Name = "";
        public bool IsWay;
        public string Surface = "";
        public float Width;
        public PlaceThing Parent;
        public List<Vector2> Points = new List<Vector2>();

        private List<Vector2> World(IEnumerable<Vector2> points)
        {
            if (Parent == null) return points.ToList();
            PlaceBox box = Parent.Box();
            return points.Select(p => box.Centre + box.Right * p.x + box.Front * p.y).ToList();
        }

        public PlaceWay Way() => new PlaceWay { Name = Name, Surface = Surface, Width = Width, Owner = Parent, Points = PlaceWay.Through(World(Points)) };
        public PlaceArea Area() => new PlaceArea { Name = Name, Surface = Surface, Outline = World(PlaceArea.OutlineOf(Points)) };
    }
}
