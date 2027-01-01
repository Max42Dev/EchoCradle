using System.Collections.Generic;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// Where the others are. About ten times a second every PC tells what it moves: its own player, the NPCs of the place
    /// it looks after, and loose things that were pushed. The others are shown gliding to where they were last seen.
    /// </summary>
    public sealed partial class EchoCradleGameController
    {
        private const float MotionSeconds = 0.1f, GlidesPerSecond = 12f, SnapMetres = 5f;

        /// <summary>Somebody seen in a neighbouring place.</summary>
        private sealed class DistantBody
        {
            public Transform Root;
            public CharacterMotion Motion;
            public Vector3 ShouldBe;
            public float ShouldYaw;
        }

        /// <summary>A loose thing another PC moves.</summary>
        private sealed class GuidedThing
        {
            public LooseThing Thing;
            public Vector3 ShouldBe;
            public Quaternion ShouldTurn;
            public bool Rests;
        }

        private readonly MotionFrame _ownMotion = new MotionFrame();
        private readonly List<GuidedThing> _guided = new List<GuidedThing>();
        private float _motionAt;
        /// <summary>This PC decides what the NPCs here do and moves them.</summary>
        private bool _keepsPlace = true;

        private void UpdateMotion()
        {
            if (!PlaysWithOthers)
            {
                if (!_keepsPlace) KeepPlace(true);
                return;
            }
            bool keeps = _repo.KeeperOf(_repo.CurrentRegionId) == _repo.PlayerId;
            if (keeps != _keepsPlace) KeepPlace(keeps);
            Glide();
            if (Time.unscaledTime < _motionAt || _playerObject == null) return;
            _motionAt = Time.unscaledTime + MotionSeconds;
            TellMotion();
        }

        /// <summary>The player who looked after this place came or left.</summary>
        private void KeepPlace(bool keeps)
        {
            _keepsPlace = keeps;
            foreach (NpcAgent npc in _npcs)
            {
                if (npc.IsPlayer) continue;
                npc.IsPuppet = !keeps;
                if (npc.Walker != null) Destroy(npc.Walker);
                npc.Walker = null;
                if (npc.Root == null) continue;
                Finish(npc, Time.time);
                npc.ShouldBe = npc.Position;
                npc.ShouldYaw = npc.Yaw;
                npc.ShouldGait = CharacterMotion.Gait.Still;
            }
            Debug.Log("MULTIPLAYER keeps_place=" + keeps);
        }

        // ---------------- Telling ----------------

        private void TellMotion()
        {
            if (_host != null && _host.FriendCount == 0) return;
            _ownMotion.Clear();
            _ownMotion.WorldMinutes = _host != null ? _repo.Campaign.WorldMinutes + _clock.Pending : -1;
            string here = _repo.CurrentRegionId;
            PlaceGround ground = CurrentGround;
            Vector3 at = _playerObject.transform.position;
            bool fights = Time.time < _playerFights.until, talks = InConversation && _activeNpcConversationId.Length > 0;
            _ownMotion.Bodies.Add(new BodyMotion
            {
                Id = _repo.PlayerId, Place = here, X = at.x, Y = at.y - ground.HeightAt(at.x, at.z), Z = at.z, Yaw = _playerYaw,
                Gait = _playerMotion != null ? _playerMotion.CurrentGait : CharacterMotion.Gait.Still,
                Action = fights ? NpcAction.Attack : talks ? NpcAction.Talk : NpcAction.Idle,
                Target = fights ? _playerFights.target : talks ? _activeNpcConversationId : "",
                InTheAir = PlayerAirborne, Lies = _ragdoll != null && _ragdoll.IsDown, MayBeAddressed = PlayerMayBeAddressed
            });
            for (int i = 0; i < _npcs.Count; i++)
            {
                NpcAgent npc = _npcs[i];
                if (npc.IsPuppet || npc.Root == null || npc.Record.IsDefeated) continue;
                at = npc.Position;
                _ownMotion.Bodies.Add(new BodyMotion
                {
                    Id = npc.Id, Place = here, X = at.x, Y = at.y - ground.HeightAt(at.x, at.z), Z = at.z, Yaw = npc.Yaw,
                    Gait = npc.Motion != null ? npc.Motion.CurrentGait : CharacterMotion.Gait.Still, Action = npc.Action, Target = npc.TargetId
                });
            }
            foreach (ShownPlace place in _places.Values)
            {
                if (place.Loose == null) continue;
                for (int i = 0; i < place.Loose.All.Count; i++)
                {
                    LooseThing thing = place.Loose.All[i];
                    if (thing == null || !thing.IsMoving && !thing.WasTold) continue;
                    thing.WasTold = thing.IsMoving; // Once more when it lies still.
                    Vector3 lies = thing.transform.localPosition, turn = thing.transform.localEulerAngles;
                    _ownMotion.Things.Add(new ThingMotion
                    {
                        Place = place.Region.Id, Index = thing.Index, Name = place.Loose.NameOf(thing), X = lies.x, Y = lies.y, Z = lies.z,
                        TurnX = turn.x, TurnY = turn.y, TurnZ = turn.z, Rests = !thing.IsMoving
                    });
                }
            }
            if (_host != null) _host.SendMotion(_ownMotion);
            else _friend.SendMotion(_ownMotion);
        }

        // ---------------- Hearing ----------------

        private void TakeMotionOfFriend(MotionFrame frame, string friend) => TakeMotion(frame);

        private void TakeMotionOfHost(MotionFrame frame)
        {
            if (_repo == null || !_repo.IsCopy) return; // Still loading.
            if (frame.WorldMinutes >= 0) _clock.Follow(_repo, frame.WorldMinutes);
            TakeMotion(frame);
        }

        private void TakeMotion(MotionFrame frame)
        {
            string here = _repo.CurrentRegionId, me = _repo.PlayerId;
            for (int i = 0; i < frame.Bodies.Count; i++)
            {
                BodyMotion b = frame.Bodies[i];
                if (b.Id == me) continue;
                NpcAgent agent = null;
                for (int n = 0; n < _npcs.Count && agent == null; n++)
                    if (_npcs[n].Id == b.Id) agent = _npcs[n];
                if (agent != null && !agent.IsPuppet) continue; // This PC moves it, or does so again.
                lock (_repo.SyncRoot)
                {
                    if (!_repo.Characters.TryGetValue(b.Id, out CharacterRecord somebody) || !string.Equals(somebody.RegionId, b.Place, System.StringComparison.OrdinalIgnoreCase)) continue;
                    (somebody.Position.X, somebody.Position.Y, somebody.Position.Z, somebody.FacingYaw) = (b.X, 0f, b.Z, b.Yaw);
                }
                if (_phase != GamePhase.Exploring) continue;
                if (b.Place == here) TakeMotion(agent, b);
                else if (PlaceOf(b.Place) is ShownPlace place && place.Bodies.TryGetValue(b.Id, out DistantBody body) && body.Root != null)
                {
                    body.ShouldBe = new Vector3(b.X, place.View.Ground.HeightAt(b.X, b.Z) + b.Y, b.Z);
                    body.ShouldYaw = b.Yaw;
                    body.Motion?.SetGait(b.Gait);
                }
            }
            for (int i = 0; i < frame.Things.Count; i++) TakeMotion(frame.Things[i]);
        }

        private void TakeMotion(NpcAgent agent, BodyMotion b)
        {
            if (agent == null) return;
            agent.ShouldBe = new Vector3(b.X, CurrentGround.HeightAt(b.X, b.Z) + b.Y, b.Z);
            agent.ShouldYaw = b.Yaw;
            agent.ShouldGait = b.Gait;
            agent.MayBeAddressed = b.MayBeAddressed;
            agent.Lies = b.Lies;
            if (b.InTheAir && !agent.InTheAir) agent.Motion?.PlayJump(_cameraTuning.JumpAirSeconds);
            agent.InTheAir = b.InTheAir;
            if (agent.Action == b.Action && agent.TargetId == b.Target) return;
            (agent.Action, agent.TargetId) = (b.Action, b.Target);
            agent.Status = StatusOf(b.Action, b.Target);
        }

        private string StatusOf(NpcAction action, string targetId)
        {
            string target = targetId == _repo.PlayerId ? "you" : NameOf(targetId);
            switch (action)
            {
                case NpcAction.Greet: return "greets " + target;
                case NpcAction.Follow: return "goes with " + target;
                case NpcAction.Flee: return "runs away";
                case NpcAction.Attack: return "attacks " + target;
                case NpcAction.Talk: return "talks with " + target;
                default: return "";
            }
        }

        private void TakeMotion(ThingMotion t)
        {
            LooseThing thing = PlaceOf(t.Place)?.Loose?.Find(t.Index);
            if (thing == null || thing.IsMoving) return; // Pushed here as well: where it comes to rest last counts.
            thing.WasMoved = true;
            GuidedThing guided = null;
            for (int i = 0; i < _guided.Count && guided == null; i++)
                if (_guided[i].Thing == thing) guided = _guided[i];
            if (guided == null) _guided.Add(guided = new GuidedThing { Thing = thing });
            guided.ShouldBe = new Vector3(t.X, t.Y, t.Z);
            guided.ShouldTurn = Quaternion.Euler(t.TurnX, t.TurnY, t.TurnZ);
            guided.Rests = t.Rests;
        }

        private ShownPlace PlaceOf(string regionId)
        {
            foreach (ShownPlace place in _places.Values)
                if (string.Equals(place.Region.Id, regionId, System.StringComparison.OrdinalIgnoreCase)) return place;
            return null;
        }

        // ---------------- Showing ----------------

        private void Glide()
        {
            float share = 1f - Mathf.Exp(-GlidesPerSecond * Time.deltaTime);
            foreach (ShownPlace place in _places.Values)
                foreach (DistantBody body in place.Bodies.Values)
                {
                    if (body.Root == null) continue;
                    body.Root.localPosition = Towards(body.Root.localPosition, body.ShouldBe, share);
                    body.Root.localRotation = Quaternion.Slerp(body.Root.localRotation, Quaternion.Euler(0f, body.ShouldYaw, 0f), share);
                }
            for (int i = _guided.Count - 1; i >= 0; i--)
            {
                GuidedThing guided = _guided[i];
                if (guided.Thing == null || guided.Thing.IsMoving)
                {
                    _guided.RemoveAt(i);
                    continue;
                }
                Transform thing = guided.Thing.transform;
                bool there = guided.Rests && (thing.localPosition - guided.ShouldBe).sqrMagnitude < 1e-4f && Quaternion.Angle(thing.localRotation, guided.ShouldTurn) < 1f;
                thing.localPosition = there ? guided.ShouldBe : Towards(thing.localPosition, guided.ShouldBe, share);
                thing.localRotation = there ? guided.ShouldTurn : Quaternion.Slerp(thing.localRotation, guided.ShouldTurn, share);
                if (there) _guided.RemoveAt(i);
            }
        }

        private static Vector3 Towards(Vector3 from, Vector3 to, float share) =>
            (to - from).sqrMagnitude > SnapMetres * SnapMetres ? to : Vector3.Lerp(from, to, share);

        /// <summary>Another player, or an NPC that another PC moves.</summary>
        private void FollowPuppet(NpcAgent puppet)
        {
            if (puppet.Lies)
            {
                if (puppet.Ragdoll == null && puppet.Motion != null) Fall(puppet);
                return;
            }
            if (puppet.Ragdoll != null)
            {
                if (puppet.Ragdoll.IsDown) GetUp(puppet);
                if (puppet.Ragdoll.IsRising) return;
                puppet.Ragdoll = null;
            }
            float share = 1f - Mathf.Exp(-GlidesPerSecond * Time.deltaTime);
            Vector3 before = puppet.Position, now = Towards(before, puppet.ShouldBe, share);
            puppet.Root.position = now;
            if (Time.deltaTime > 0f) puppet.Velocity = Vector3.Lerp(puppet.Velocity, (now - before) / Time.deltaTime, 0.2f);
            puppet.Yaw = Mathf.LerpAngle(puppet.Yaw, puppet.ShouldYaw, share);
            puppet.Root.rotation = Quaternion.Euler(0f, puppet.Yaw, 0f);
            puppet.Motion?.SetGait(puppet.ShouldGait);
        }

        private void Fall(NpcAgent puppet)
        {
            if (!puppet.Motion.TryGetComponent(out puppet.Ragdoll)) puppet.Ragdoll = puppet.Motion.gameObject.AddComponent<CharacterRagdoll>();
            DropSolidBody(puppet); // The limbs need its room.
            puppet.Ragdoll.Fall(puppet.Root.forward * -2.5f + Vector3.up);
        }

        private static void GetUp(NpcAgent puppet) => puppet.Ragdoll.Rise(() => puppet.Root.position = puppet.ShouldBe);
    }
}
