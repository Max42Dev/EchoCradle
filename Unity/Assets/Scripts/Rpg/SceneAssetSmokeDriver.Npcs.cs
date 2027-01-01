using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace EchoCradle.Rpg
{
    public sealed partial class SceneAssetSmokeDriver
    {
        /// <summary>
        /// --scene-asset-smoke-npcs: everybody decides for themselves. Watches them for a while, asks one to
        /// come along and walks away, then stands near a monster until blows fall.
        /// </summary>
        private IEnumerator CheckNpcs(JArray steps)
        {
            _game.NpcsAreActive = true;
            _game.Repository.BumpSceneVersion(); // Everybody gets their life with the next scene.
            for (float end = Time.time + 40f; !_game.NpcsCanWalk && Time.time < end;) yield return null;
            steps.Add(new JObject { ["step"] = "ways_ready", ["ok"] = _game.NpcsCanWalk, ["npcs"] = _game.Npcs.Count });

            var start = _game.Npcs.Where(n => n.Root != null).ToDictionary(n => n.Id, n => n.Position);
            var far = new Dictionary<string, float>();
            var did = new Dictionary<string, HashSet<string>>();
            float worst = 0f, sum = 0f;
            int frames = 0;
            IEnumerator Watch(float seconds, System.Func<bool> until)
            {
                for (float end = Time.time + seconds; Time.time < end && !until();)
                {
                    foreach (NpcAgent n in _game.Npcs)
                    {
                        if (n.Root == null) continue;
                        if (start.TryGetValue(n.Id, out Vector3 from))
                            far[n.Id] = Mathf.Max(far.TryGetValue(n.Id, out float f) ? f : 0f, Vector3.Distance(from, n.Position));
                        if (!did.TryGetValue(n.Id, out HashSet<string> set)) did[n.Id] = set = new HashSet<string>();
                        set.Add(n.Action.ToString());
                    }
                    worst = Mathf.Max(worst, Time.unscaledDeltaTime);
                    if (Time.unscaledDeltaTime > 0.08f) Debug.Log($"NPC_TEST slow frame {Time.unscaledDeltaTime * 1000f:F0} ms");
                    sum += Time.unscaledDeltaTime;
                    frames++;
                    yield return null;
                }
            }
            for (int i = 0; i < 3; i++)
            {
                yield return Watch(8f, () => false);
                NpcAgent seen = _game.Npcs.FirstOrDefault(n => n.Root != null && n.Action != NpcAction.Idle);
                if (seen != null) Look(seen.Position);
                yield return Shot("npcs-" + i);
                _game.ClearCameraOverride();
            }
            steps.Add(new JObject
            {
                ["step"] = "decide_and_walk", ["ok"] = _game.NpcModelDecisions > 2 && far.Values.Any(f => f > 1.5f),
                ["decisions"] = _game.NpcDecisions, ["byModel"] = _game.NpcModelDecisions, ["metres"] = JObject.FromObject(far),
                ["averageMs"] = System.Math.Round(sum / frames * 1000, 2), ["worstMs"] = System.Math.Round(worst * 1000, 1)
            });

            NpcAgent friend = _game.Npcs.FirstOrDefault(n => n.Root != null && n.Record.Kind == EntityKind.Npc && !n.Record.IsHostile);
            if (friend != null)
            {
                PutPlayerAt(friend.Position, 2.5f);
                yield return null;
                yield return new WaitForSeconds(0.5f);
                while (_game.IsBusy) yield return null;
                Task talk = _game.TalkToNpcForTestAsync(friend.Id, "I found out what is wrong here, and it will help you. It is only a few steps away. Please follow me, I will show you.");
                while (!talk.IsCompleted) yield return null;
                _game.EndConversation();
                yield return Shot("npc-asked");
                Vector3 from = Player.position;
                bool followed = false;
                yield return Watch(14f, () => followed |= friend.Action == NpcAction.Follow);
                // Coming along is their own choice. Here it is about the walking, so who said no comes along too.
                friend.Stop();
                friend.Action = NpcAction.Follow;
                friend.TargetId = _game.Repository.Campaign.PlayerEntityId;
                friend.NextDecisionAt = Time.time + 25f;
                foreach (Vector2 way in new[] { Vector2.down, Vector2.left, Vector2.right, Vector2.up }) // The first that is free.
                {
                    Vector3 setOff = Player.position;
                    _game.WalkOverride = way;
                    yield return Watch(3f, () => false);
                    _game.WalkOverride = null;
                    if (Vector3.Distance(setOff, Player.position) > 6f) break;
                }
                yield return Watch(6f, () => false);
                float gap = friend.Root != null ? Vector3.Distance(friend.Position, Player.position) : -1f;
                yield return Shot("npc-follows");
                steps.Add(new JObject { ["step"] = "follow", ["ok"] = Vector3.Distance(from, Player.position) > 5f && gap < 6f, ["asked"] = friend.Record.Name, ["wantedTo"] = followed, ["reply"] = _game.NarratorBanner,
                    ["playerWalked"] = System.Math.Round(Vector3.Distance(from, Player.position), 1), ["gapAfter"] = System.Math.Round(gap, 1),
                    ["now"] = friend.Action.ToString() });
            }

            NpcAgent monster = _game.Npcs.FirstOrDefault(n => n.Root != null && n.Record.Kind == EntityKind.Monster);
            if (monster != null)
            {
                int before = _game.Repository.Events.Count(e => e.Kind == "combat.exchange");
                bool Fought() => _game.Repository.Events.Count(e => e.Kind == "combat.exchange") > before;
                Vector3 beforeIt = monster.Position + Quaternion.Euler(0f, monster.Yaw, 0f) * Vector3.forward * 5f;
                Debug.Log($"NPC_TEST monster at={monster.Position} yaw={monster.Yaw:F0} walks={monster.Walker != null && monster.Walker.isOnNavMesh}");
                PutPlayerAt(beforeIt, 0f);
                yield return null;
                yield return null;
                Look(monster.Position);
                yield return Shot("monster-met");
                _game.ClearCameraOverride();
                yield return Watch(30f, Fought);
                if (monster.Root != null) Look(monster.Position);
                yield return Shot("monster");
                _game.ClearCameraOverride();
                yield return Watch(10f, () => false);
                steps.Add(new JObject { ["step"] = "monster_fights", ["ok"] = Fought(), ["monster"] = monster.Record.Name,
                    ["playerUp"] = !_game.Repository.Player.IsDefeated,
                    ["events"] = new JArray(_game.Repository.Events.Where(e => e.Kind == "combat.exchange").Skip(before).Take(6).Select(e => e.Summary)) });
            }
            steps.Add(new JObject { ["step"] = "actions_seen", ["ok"] = did.Count > 0,
                ["actions"] = JObject.FromObject(did.ToDictionary(d => d.Key, d => string.Join(", ", d.Value))),
                ["lastSituation"] = _game.LastNpcSituation, ["feed"] = new JArray(_game.FeedLines.Skip(Mathf.Max(0, _game.FeedLines.Count - 25))) });
        }

        private Transform Player => _game.SpawnedViews[_game.Repository.Campaign.PlayerEntityId].transform;

        private void Look(Vector3 at) => _game.SetCameraOverride(at + new Vector3(4.5f, 3.2f, -5.5f), at + Vector3.up);

        /// <summary>A few metres beside a point, on free ground.</summary>
        private void PutPlayerAt(Vector3 point, float metres)
        {
            WorldRepository repo = _game.Repository;
            Vector2 free = repo.GroundOf(repo.CurrentRegion).FreePoint(new Vector2(point.x, point.z - metres), 0.6f, null);
            // The figure itself: a rebuilt scene keeps the place where it stands.
            Player.position = new Vector3(free.x, repo.GroundOf(repo.CurrentRegion).HeightAt(free.x, free.y), free.y);
        }
    }
}
