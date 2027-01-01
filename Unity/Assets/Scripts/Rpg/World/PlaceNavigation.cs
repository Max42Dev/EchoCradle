using System;
using System.Collections.Generic;
using Unity.AI.Navigation;
using UnityEngine;
using UnityEngine.AI;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// Where NPCs can walk in the place around the player: land and floors, without deep water, steep
    /// slopes, walls and solid things. Built in the background from the colliders of the scene.
    /// </summary>
    public sealed class PlaceNavigation : IDisposable
    {
        private const float DeepWater = 0.4f;
        private const int NotWalkable = 1; // Unity's built-in area.

        private readonly int _layers, _blockerLayer;
        private GameObject _root;
        private NavMeshSurface _surface;
        private AsyncOperation _work;
        private float _startedAt;
        private bool _told;

        /// <summary>Names what was built last, to see whether it still fits.</summary>
        public string Key { get; private set; } = "";
        public bool Ready => _work != null && _work.isDone;

        /// <param name="layers">Colliders to walk on and around.</param>
        /// <param name="blockerLayer">One of them, for the helper objects.</param>
        public PlaceNavigation(int layers, int blockerLayer)
        {
            _layers = layers;
            _blockerLayer = blockerLayer;
        }

        public void Build(string key, PlaceGround ground, IEnumerable<BoxCollider> solidThings)
        {
            Dispose();
            Key = key;
            _startedAt = Time.realtimeSinceStartup;
            _told = false;
            float low = float.MaxValue, high = float.MinValue;
            foreach (float h in ground.Heights) { low = Mathf.Min(low, h); high = Mathf.Max(high, h); }

            _root = new GameObject("Navigation");
            _surface = _root.AddComponent<NavMeshSurface>();
            _surface.collectObjects = CollectObjects.Volume;
            _surface.useGeometry = NavMeshCollectGeometry.PhysicsColliders;
            _surface.layerMask = _layers;
            _surface.center = new Vector3(0f, (low + high) * 0.5f, 0f);
            _surface.size = new Vector3(WorldAtlas.PlaceSize, high - low + 60f, WorldAtlas.PlaceSize);

            var blockers = new GameObject("Blockers") { layer = _blockerLayer };
            blockers.transform.SetParent(_root.transform, false);
            foreach (RectInt pool in DeepPools(ground))
                Block(blockers, new Vector3(pool.center.x, 0f, pool.center.y), Quaternion.identity,
                    new Vector3(pool.width, 0f, pool.height), low - 1f, ground.WaterAt(pool.center.x, pool.center.y) + 0.1f);
            foreach (BoxCollider thing in solidThings)
            {
                Bounds b = thing.bounds;
                Vector3 size = Vector3.Scale(thing.size, thing.transform.lossyScale);
                Block(blockers, new Vector3(b.center.x, 0f, b.center.z), Quaternion.Euler(0f, thing.transform.eulerAngles.y, 0f), size, b.min.y - 1f, b.max.y + 0.2f);
            }

            Physics.SyncTransforms(); // The place may have moved in this frame.
            var data = new NavMeshData(_surface.agentTypeID);
            _surface.navMeshData = data;
            _surface.AddData();
            _work = _surface.UpdateNavMesh(data);
            UnityEngine.Object.Destroy(blockers); // Already read.
        }

        private void Block(GameObject parent, Vector3 at, Quaternion turn, Vector3 size, float from, float to)
        {
            var box = new GameObject("Blocker") { layer = _blockerLayer };
            box.transform.SetParent(parent.transform, false);
            box.transform.SetPositionAndRotation(new Vector3(at.x, (from + to) * 0.5f, at.z), turn);
            NavMeshModifierVolume volume = box.AddComponent<NavMeshModifierVolume>();
            volume.center = Vector3.zero;
            volume.size = new Vector3(size.x, to - from, size.z);
            volume.area = NotWalkable;
        }

        /// <summary>Square metres of water too deep to wade, as few rectangles of equal water level.</summary>
        public static List<RectInt> DeepPools(PlaceGround ground)
        {
            int half = (int)(WorldAtlas.PlaceSize / 2), side = half * 2;
            bool Deep(int x, int z) => ground.WaterAt(x + 0.5f, z + 0.5f) - ground.HeightAt(x + 0.5f, z + 0.5f) > DeepWater;
            var open = new bool[side, side];
            for (int x = 0; x < side; x++)
                for (int z = 0; z < side; z++) open[x, z] = Deep(x - half, z - half);
            var pools = new List<RectInt>();
            for (int z = 0; z < side; z++)
                for (int x = 0; x < side; x++)
                {
                    if (!open[x, z]) continue;
                    float level = ground.WaterAt(x - half + 0.5f, z - half + 0.5f);
                    bool Fits(int cx, int cz) => open[cx, cz] && Mathf.Abs(ground.WaterAt(cx - half + 0.5f, cz - half + 0.5f) - level) < 0.3f;
                    int width = 1, depth = 1;
                    while (x + width < side && Fits(x + width, z)) width++;
                    for (; z + depth < side; depth++)
                    {
                        bool row = true;
                        for (int i = 0; row && i < width; i++) row = Fits(x + i, z + depth);
                        if (!row) break;
                    }
                    for (int i = 0; i < width; i++)
                        for (int j = 0; j < depth; j++) open[x + i, z + j] = false;
                    pools.Add(new RectInt(x - half, z - half, width, depth));
                }
            return pools;
        }

        /// <summary>Call while waiting; writes once how long it took.</summary>
        public void Watch()
        {
            if (_told || !Ready) return;
            _told = true;
            Debug.Log($"NPC_WAYS_READY key={Key} seconds={Time.realtimeSinceStartup - _startedAt:F1}");
        }

        public void Dispose()
        {
            if (_surface != null)
            {
                NavMeshData data = _surface.navMeshData;
                if (data != null && !Ready) NavMeshBuilder.Cancel(data);
                _surface.RemoveData();
                if (data != null) UnityEngine.Object.Destroy(data);
            }
            if (_root != null) UnityEngine.Object.Destroy(_root);
            _root = null;
            _surface = null;
            _work = null;
            Key = "";
        }
    }
}
