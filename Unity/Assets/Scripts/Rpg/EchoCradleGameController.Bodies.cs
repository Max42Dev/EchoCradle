using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>People, monsters and the player do not walk through each other.</summary>
    public sealed partial class EchoCradleGameController
    {
        private const float NudgeSpeed = 8f, AmongPeople = 0.55f;

        private float _pushesSomebodyUntil;

        private readonly BodyCrowd _crowd = new BodyCrowd();

        /// <summary>Somebody standing is easier to shift than a crate of the same weight, because they step aside.</summary>
        private bool CanNudge(NpcAgent npc) => BodyCrowd.KilogramsOf(npc.Record) <= PlayerStrength * NpcBody.GivesWayFactor;

        /// <summary>Moves the walkers of everybody who overlaps. The ways decide where they can go, so nobody is pushed into a wall.</summary>
        private void KeepBodiesApart()
        {
            _crowd.Clear();
            for (int i = 0; i < _npcs.Count; i++)
            {
                NpcAgent npc = _npcs[i];
                npc.Crowd = -1;
                if (npc.Root == null || npc.Record.IsDefeated) continue;
                bool walks = npc.Walker != null && npc.Walker.isOnNavMesh;
                Vector3 at = walks ? npc.Walker.nextPosition : npc.Position, velocity = walks ? npc.Walker.desiredVelocity : Vector3.zero;
                npc.Crowd = _crowd.Add(new BodyCrowd.Body
                {
                    At = new Vector2(at.x, at.z), Velocity = new Vector2(velocity.x, velocity.z), Height = npc.Position.y, Stays = !walks,
                    Radius = BodyCrowd.RadiusOf(npc.Record), Kilograms = BodyCrowd.KilogramsOf(npc.Record)
                });
            }
            // The player goes where the player wants; what stands in the way too firmly is seen to in CanStand.
            Vector3 feet = _playerObject.transform.position;
            _crowd.Add(new BodyCrowd.Body
            {
                At = new Vector2(feet.x, feet.z), Velocity = new Vector2(_playerVelocity.x, _playerVelocity.z), Height = _groundY + _jumpOffset, Stays = true,
                Radius = BodyCrowd.RadiusOf(_repo.Player)
            });
            _crowd.Separate(NudgeSpeed * Time.deltaTime);
            for (int i = 0; i < _npcs.Count; i++)
            {
                NpcAgent npc = _npcs[i];
                npc.Nudged = npc.Shoved;
                if (npc.Crowd < 0) continue;
                Vector2 push = _crowd.PushOn(npc.Crowd);
                if (push.sqrMagnitude < 1e-8f || npc.Walker == null || !npc.Walker.isOnNavMesh) continue;
                npc.Walker.Move(new Vector3(push.x, 0f, push.y));
                if (Time.deltaTime > 0f) npc.Nudged += push / Time.deltaTime;
            }
        }

        /// <summary>Call in every physics step: the bodies follow the figures, and things that run into them shove them.</summary>
        private void MoveSolidBodies()
        {
            for (int i = 0; i < _npcs.Count; i++)
            {
                NpcAgent npc = _npcs[i];
                npc.Shoved = Vector2.zero;
                if (npc.Root == null || npc.Record.IsDefeated || npc.Lies)
                {
                    DropSolidBody(npc);
                    continue;
                }
                if (npc.Solid == null)
                    npc.Solid = NpcBody.Make(BodyCrowd.RadiusOf(npc.Record), npc.Record.Scale.Y, BodyCrowd.KilogramsOf(npc.Record), npc.Position, step => HasRoom(npc, step));
                Vector3 feet = npc.Position;
                if (npc.Walker != null && npc.Walker.isOnNavMesh)
                {
                    Vector3 at = npc.Walker.nextPosition;
                    feet = new Vector3(at.x, feet.y, at.z);
                    Vector3 shove = npc.Solid.Shove(feet, Time.fixedDeltaTime);
                    if (shove != Vector3.zero)
                    {
                        npc.Walker.Move(shove * Time.fixedDeltaTime);
                        npc.Shoved = new Vector2(shove.x, shove.z);
                        if (Push.PushesSomebody) _pushesSomebodyUntil = Time.time + 0.1f;
                        at = npc.Walker.nextPosition;
                        feet = new Vector3(at.x, feet.y, at.z);
                    }
                }
                npc.Solid.Follow(feet);
            }
        }

        private static bool HasRoom(NpcAgent npc, Vector3 step) =>
            npc.Walker != null && npc.Walker.isOnNavMesh && !npc.Walker.Raycast(npc.Walker.nextPosition + step, out _);

        private void DropSolidBody(NpcAgent npc)
        {
            if (npc.Solid != null) Destroy(npc.Solid.gameObject);
            npc.Solid = null;
        }

        /// <summary>The body the player walks into, or null.</summary>
        private NpcAgent BodyAhead(Vector3 from, Vector3 to, float closer)
        {
            if (!NpcsAreActive || _repo?.Player == null) return null;
            float own = BodyCrowd.RadiusOf(_repo.Player), feet = _groundY + _jumpOffset;
            for (int i = 0; i < _npcs.Count; i++)
            {
                NpcAgent npc = _npcs[i];
                if (npc.Root == null || npc.Record.IsDefeated || npc.Lies || Mathf.Abs(npc.Position.y - feet) > 1.6f) continue;
                float apart = Flat(npc.Position - to).magnitude;
                // Walking away is always possible.
                if (apart < (own + BodyCrowd.RadiusOf(npc.Record)) * (CanNudge(npc) ? closer : 1f) && apart < Flat(npc.Position - from).magnitude) return npc;
            }
            return null;
        }

        /// <summary>Somebody too heavy, or somebody who cannot give way because a wall is behind them.</summary>
        private bool BodyBlocks(Vector3 from, Vector3 to) => BodyAhead(from, to, 0.6f) != null;

        /// <summary>Who makes their way between people is slower.</summary>
        private float SpeedAmongBodies(Vector3 from, Vector3 direction, float speed) =>
            Time.time < _pushesSomebodyUntil || BodyAhead(from, from + direction * 0.1f, 1.05f) != null ? speed * AmongPeople : speed;
    }
}
