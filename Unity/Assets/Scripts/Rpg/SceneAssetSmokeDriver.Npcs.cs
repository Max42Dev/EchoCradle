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

            yield return CheckBodies(steps);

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

        /// <summary>Everybody walks to the same point, then the player walks through the first person.</summary>
        private IEnumerator CheckBodies(JArray steps)
        {
            List<NpcAgent> all = _game.Npcs.Where(n => n.Root != null && n.Walker != null && n.Walker.isOnNavMesh).ToList();
            if (all.Count < 2) yield break;
            float Inside(NpcAgent a, Vector3 at, float radius) =>
                radius + BodyCrowd.RadiusOf(a.Record) - Vector2.Distance(new Vector2(a.Position.x, a.Position.z), new Vector2(at.x, at.z));
            NpcAgent person = all.FirstOrDefault(n => n.Record.Kind == EntityKind.Npc) ?? all[0];
            Vector3 middle = person.Position;
            PutPlayerAt(middle, 12f);
            foreach (NpcAgent n in all)
            {
                n.Stop();
                n.Action = NpcAction.Idle;
                n.TargetId = "";
                if (n != person) n.Walker.Warp(middle + Quaternion.Euler(0f, all.IndexOf(n) * 360f / all.Count, 0f) * Vector3.forward * 5f);
            }
            yield return null;
            float deepest = 0f, nearest = float.MaxValue;
            bool shot = false;
            for (float end = Time.time + 6f; Time.time < end;)
            {
                foreach (NpcAgent n in all)
                {
                    if (n.Root == null) continue;
                    n.NextDecisionAt = Time.time + 20f;
                    n.Go(middle, 3f, 0f, Time.time);
                }
                yield return null;
                for (int i = 0; i < all.Count; i++)
                    for (int j = i + 1; j < all.Count; j++)
                    {
                        float inside = Inside(all[i], all[j].Position, BodyCrowd.RadiusOf(all[j].Record));
                        deepest = Mathf.Max(deepest, inside);
                        nearest = Mathf.Min(nearest, -inside);
                    }
                if (shot || end - Time.time > 2f) continue;
                shot = true;
                Look(middle);
                StartCoroutine(Shot("bodies-meet"));
            }
            steps.Add(new JObject { ["step"] = "bodies_keep_apart", ["ok"] = deepest < 0.1f && nearest < 0.3f, ["bodies"] = all.Count,
                ["deepestMetres"] = System.Math.Round(deepest, 3), ["nearestMetres"] = System.Math.Round(nearest, 3) });

            foreach (NpcAgent n in all)
            {
                n.Stop();
                if (n != person) n.Walker.Warp(middle + Vector3.right * (8f + 2f * all.IndexOf(n)));
            }
            yield return new WaitForSeconds(0.5f);
            Vector3 stood = person.Position;
            PutPlayerAt(stood, 2f);
            yield return null;
            Vector3 from = Player.position, way = (stood - from).normalized;
            float own = BodyCrowd.RadiusOf(_game.Repository.Player);
            deepest = 0f;
            _game.WalkOverride = new Vector2(way.x, way.z);
            Look(stood);
            for (float end = Time.time + 1.5f; Time.time < end;)
            {
                yield return null;
                deepest = Mathf.Max(deepest, Inside(person, Player.position, own));
                if (!shot || end - Time.time > 0.9f) continue;
                shot = false;
                StartCoroutine(Shot("body-nudged"));
            }
            _game.WalkOverride = null;
            _game.ClearCameraOverride();
            float aside = Vector3.Distance(stood, person.Position), walked = Vector3.Distance(from, Player.position);
            steps.Add(new JObject { ["step"] = "player_nudges", ["ok"] = deepest < 0.35f && aside > 0.2f && walked > 1.5f,
                ["deepestMetres"] = System.Math.Round(deepest, 3), ["asideMetres"] = System.Math.Round(aside, 2), ["playerWalked"] = System.Math.Round(walked, 2) });

            // Around a loose thing, where it was built and where it was pushed to.
            LooseThing thing = _game.CurrentLooseThings?.All.Where(t => t.Bounds.size.y > 0.4f).OrderBy(t => (t.Bounds.center - stood).sqrMagnitude).FirstOrDefault();
            if (thing != null)
            {
                float closest = float.MaxValue, left = float.MaxValue;
                for (int turn = 0; turn < 2; turn++)
                {
                    if (turn == 1)
                    {
                        thing.Wake();
                        thing.Body.position += Vector3.right * 1.5f;
                        yield return new WaitForSeconds(3f);
                    }
                    Vector3 centre = thing.Bounds.center, side = Vector3.forward * (thing.Bounds.extents.z + 2.5f);
                    PutPlayerAt(centre, 15f);
                    person.Walker.Warp(centre - side);
                    yield return new WaitForSeconds(0.3f);
                    Look(centre);
                    bool seen = false;
                    for (float end = Time.time + 5f; Time.time < end;)
                    {
                        person.NextDecisionAt = Time.time + 20f;
                        person.Go(centre + side, 3f, 0.2f, Time.time);
                        yield return null;
                        closest = Mathf.Min(closest, Vector2.Distance(new Vector2(person.Position.x, person.Position.z), new Vector2(centre.x, centre.z)));
                        if (seen || end - Time.time > 4.1f) continue;
                        seen = true;
                        StartCoroutine(Shot("around-thing"));
                    }
                    left = turn == 0 ? Vector3.Distance(person.Position, centre + side) : Mathf.Max(left, Vector3.Distance(person.Position, centre + side));
                    person.Stop();
                }
                yield return PushInto(steps, person);
                _game.ClearCameraOverride();
                float half = Mathf.Min(thing.Bounds.extents.x, thing.Bounds.extents.z);
                steps.Add(new JObject { ["step"] = "walks_around_things", ["ok"] = closest > half && left < 1.5f, ["thing"] = thing.name,
                    ["halfWidth"] = System.Math.Round(half, 2), ["closestMetres"] = System.Math.Round(closest, 2), ["fromGoal"] = System.Math.Round(left, 2) });
            }
            foreach (NpcAgent n in all) n.NextDecisionAt = Time.time;
        }

        /// <summary>The player pushes a loose thing against somebody: both go on together, and nobody is inside the thing.</summary>
        private IEnumerator PushInto(JArray steps, NpcAgent person)
        {
            LooseThing thing = _game.CurrentLooseThings.All.Where(t => t.Body.mass < 45f).OrderBy(t => t.transform.position.sqrMagnitude).FirstOrDefault();
            if (thing == null) yield break;
            Vector3 centre = thing.Bounds.center;
            Vector2 way = FreeWay(thing);
            var direction = new Vector3(way.x, 0f, way.y);
            float half = thing.Bounds.extents.magnitude;
            person.Stop();
            person.Walker.Warp(centre + direction * (half + 1.2f));
            _game.PlacePlayerForTest(new Vector3(centre.x, thing.transform.position.y, centre.z) - direction * (half + 1f));
            Vector3 side = Vector3.Cross(Vector3.up, direction);
            _game.SetCameraOverride(centre + side * 5.5f + Vector3.up * 2.4f, centre + direction);
            yield return new WaitForSeconds(0.5f);
            Vector3 stood = person.Position, lay = thing.transform.position;
            float deepest = 0f;
            int shots = 0;
            _game.WalkOverride = way;
            for (float start = Time.time; Time.time < start + 5f;)
            {
                person.NextDecisionAt = Time.time + 20f;
                yield return null;
                foreach (Collider hull in thing.GetComponentsInChildren<Collider>())
                {
                    Vector3 middle = person.Position;
                    middle.y = Mathf.Clamp(thing.Bounds.center.y, middle.y, middle.y + 1.5f);
                    Vector3 near = hull.ClosestPoint(middle);
                    deepest = Mathf.Max(deepest, BodyCrowd.RadiusOf(person.Record) - Vector2.Distance(new Vector2(near.x, near.z), new Vector2(middle.x, middle.z)));
                }
                if (Time.time < start + 1.2f * (shots + 1) || shots >= 3) continue;
                shots++;
                StartCoroutine(Shot("thing-into-person"));
            }
            _game.WalkOverride = null;
            float shoved = Vector3.Distance(stood, person.Position);
            steps.Add(new JObject { ["step"] = "thing_pushes_person", ["ok"] = deepest < 0.15f && shoved > 0.3f, ["thing"] = thing.name, ["kilograms"] = System.Math.Round(thing.Body.mass),
                ["deepestMetres"] = System.Math.Round(deepest, 3), ["personShoved"] = System.Math.Round(shoved, 2), ["thingMoved"] = System.Math.Round(Vector3.Distance(lay, thing.transform.position), 2) });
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
