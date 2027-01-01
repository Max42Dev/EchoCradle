using System;
using System.Collections;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// --scene-asset-smoke-physics: the player pushes one loose thing of every kind, is thrown over and gets up, then
    /// the world is saved and loaded, and everything must lie where it was left. Needs a saved world with loose things.
    /// </summary>
    public sealed partial class SceneAssetSmokeDriver
    {
        private IEnumerator CheckPhysics(JObject report, JArray steps, string slot)
        {
            float until = Time.realtimeSinceStartup + 120f;
            while ((_game.CurrentLooseThings == null || _game.CurrentLooseThings.All.Count == 0) && Time.realtimeSinceStartup < until) yield return null;
            _game.SuspendPlacesForTest();
            LooseThings things = _game.CurrentLooseThings;
            int count = things?.All.Count ?? 0;
            steps.Add(new JObject { ["step"] = "loose_things", ["ok"] = count > 0, ["count"] = count });
            if (count == 0) yield break;
            yield return new WaitForSeconds(1f);
            steps.Add(new JObject { ["step"] = "nothing_moves_by_itself", ["ok"] = things.All.All(t => !t.IsMoving) });

            foreach (LooseThing thing in things.All.GroupBy(t => t.name).Select(g => g.OrderBy(t => t.transform.position.sqrMagnitude).First()).ToList())
            {
                Vector3 start = thing.transform.position, middle = thing.Bounds.center;
                Vector2 way = FreeWay(thing);
                var direction = new Vector3(way.x, 0f, way.y);
                Vector3 side = Vector3.Cross(Vector3.up, direction);
                float away = thing.Bounds.extents.magnitude + 1f;
                _game.PlacePlayerForTest(new Vector3(middle.x, start.y, middle.z) - direction * away);
                _game.SetCameraOverride(middle + side * 5f + Vector3.up * 2.2f - direction, middle + direction);
                yield return Shot("push-before");
                float slowest = 0f;
                _game.WalkOverride = way;
                for (float end = Time.time + 2f; Time.time < end;)
                {
                    yield return null;
                    slowest = Mathf.Max(slowest, Time.unscaledDeltaTime);
                }
                StartCoroutine(Shot("push-during"));
                yield return new WaitForSeconds(0.4f);
                _game.WalkOverride = null;
                Vector3 feet = _game.PlayerPosition;
                float still = Time.time + 12f;
                while (things.All.Any(t => t.IsMoving) && Time.time < still) yield return null;
                yield return Shot("push-after");
                float moved = (thing.transform.position - start).magnitude;
                bool heavy = thing.Body.mass > _game.PlayerStrength;
                steps.Add(new JObject
                {
                    ["step"] = "push_" + thing.name, ["ok"] = heavy ? moved < 0.01f : moved > 0.3f && !thing.IsMoving, ["strength"] = Math.Round(_game.PlayerStrength), ["kilograms"] = Math.Round(thing.Body.mass, 1),
                    ["movedMetres"] = Math.Round(moved, 2), ["fromUpright"] = Math.Round(Vector3.Angle(thing.transform.up, Vector3.up)),
                    ["playerMetres"] = Math.Round(Vector3.Dot(feet - middle, direction) + away, 2), ["stillMoving"] = things.All.Count(t => t.IsMoving),
                    ["alsoMoved"] = things.All.Count(t => t != thing && t.WasMoved), ["speedNow"] = Math.Round(thing.Body.linearVelocity.magnitude, 2), ["downhill"] = Math.Round(start.y - thing.transform.position.y, 2), ["slowestFrameMs"] = Math.Round(slowest * 1000f)
                });
            }

            Vector3 before = _game.PlayerPosition;
            _game.SetCameraOverride(before + new Vector3(3.2f, 1.8f, -2.2f), before + Vector3.up * 0.7f);
            yield return Shot("down-before");
            _game.Repository.CountKnockout(_game.Repository.PlayerId); // What a lost fight does.
            float wait = Time.time + 2f;
            while (!_game.PlayerDown && Time.time < wait) yield return null;
            bool fell = _game.PlayerDown;
            int limbs = fell ? _game.PlayerRagdoll.LimbCount : 0;
            float fastest = 0f, lowest = float.MaxValue, since = Time.time;
            int shots = 0;
            bool rising = false;
            while (_game.PlayerDown && Time.time - since < 12f)
            {
                fastest = Mathf.Max(fastest, _game.PlayerRagdoll.Speed);
                lowest = Mathf.Min(lowest, _game.PlayerRagdoll.Hips.y - before.y);
                if (shots == 0 || shots == 1 && Time.time - since > 0.9f || !rising && _game.PlayerRagdoll.IsRising)
                {
                    rising = _game.PlayerRagdoll.IsRising;
                    StartCoroutine(Shot(shots++ == 0 ? "down-falling" : rising ? "down-rising" : "down-lying"));
                }
                yield return null;
            }
            float down = Time.time - since;
            yield return Shot("down-after");
            steps.Add(new JObject
            {
                ["step"] = "knocked_down", ["ok"] = fell && !_game.PlayerDown && fastest < 12f && lowest < 0.5f, ["limbs"] = limbs, ["seconds"] = Math.Round(down, 1),
                ["fastest"] = Math.Round(fastest, 1), ["lowestHips"] = Math.Round(lowest, 2), ["movedMetres"] = Math.Round((_game.PlayerPosition - before).magnitude, 2)
            });

            _game.ClearCameraOverride();
            yield return new WaitForSeconds(1.5f);
            var left = things.All.Where(t => t.WasMoved).ToDictionary(t => t.Index, t => t.transform.localPosition);
            _game.Repository.SaveToDisk();
            Task load = _game.LoadSavedWorldAsync(slot);
            while (!load.IsCompleted) yield return null;
            _game.ResumePlacesForTest();
            until = Time.realtimeSinceStartup + 120f;
            while ((_game.CurrentLooseThings == null || _game.CurrentLooseThings == things) && Time.realtimeSinceStartup < until) yield return null;
            LooseThings again = _game.CurrentLooseThings;
            float off = again == null || again == things ? float.PositiveInfinity
                : left.Max(l => (again.All.First(t => t.Index == l.Key).transform.localPosition - l.Value).magnitude);
            steps.Add(new JObject { ["step"] = "positions_after_loading", ["ok"] = left.Count > 0 && off < 0.02f, ["things"] = left.Count, ["mostOffMetres"] = float.IsInfinity(off) ? -1 : Math.Round(off, 4) });
            yield return Shot("after-loading");
        }

        /// <summary>The direction with the most room behind and in front of a thing.</summary>
        private static Vector2 FreeWay(LooseThing thing)
        {
            Vector3 middle = thing.Bounds.center;
            float best = -1f;
            Vector2 way = Vector2.up;
            for (int i = 0; i < 16; i++)
            {
                Vector3 d = Quaternion.Euler(0f, i * 22.5f, 0f) * Vector3.forward;
                float Room(Vector3 to) => Physics.RaycastAll(middle, to, 6f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore)
                    .Where(h => LooseThing.Of(h.collider) != thing).Select(h => h.distance).DefaultIfEmpty(6f).Min();
                float room = Mathf.Min(Room(d), Room(-d));
                if (room <= best) continue;
                best = room;
                way = new Vector2(d.x, d.z);
            }
            return way;
        }
    }
}
