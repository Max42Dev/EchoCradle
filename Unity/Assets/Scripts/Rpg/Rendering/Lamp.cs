using System.Collections.Generic;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>Marks a thing that gives light in the dark. <see cref="LampLights"/> lights the nearest ones.</summary>
    [ExecuteAlways]
    public sealed class Lamp : MonoBehaviour
    {
        public static readonly List<Lamp> All = new List<Lamp>();
        [SerializeField] private Vector3 at;
        [SerializeField] private Color color = Color.white;
        [SerializeField] private float reach = 6f;

        public Vector3 Position => transform.TransformPoint(at);
        public Color Color => color;
        public float Reach => reach;

        public static void Add(GameObject thing, Vector3 localPosition, string color, float reach)
        {
            Lamp lamp = thing.AddComponent<Lamp>();
            lamp.at = localPosition;
            lamp.color = SurfaceBaker.ToColor(color);
            lamp.reach = reach;
        }

        private void OnEnable() => All.Add(this);
        private void OnDisable() => All.Remove(this);
    }
}
