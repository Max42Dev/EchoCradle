using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.AI;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// One NPC or monster while its place is played: what it does and what it noticed. It outlives the
    /// scene objects, which are made new whenever the scene changes. Not saved.
    /// </summary>
    public sealed class NpcAgent
    {
        public readonly string Id;
        public readonly CharacterRecord Record;
        public readonly NpcMemory Memory = new NpcMemory();
        /// <summary>When this NPC last greeted or talked with somebody, looked at a thing, or stopped going with somebody.</summary>
        public readonly Dictionary<string, float> GreetedAt = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase),
            TalkedAt = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase),
            VisitedAt = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase),
            LeftAt = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);

        // The scene objects, or null.
        public Transform Root;
        public CharacterMotion Motion;
        public NavMeshAgent Walker;

        /// <summary>Another player's character.</summary>
        public bool IsPlayer => Record.Kind == EntityKind.Player;
        /// <summary>Another PC moves it: here it only goes where that one saw it last.</summary>
        public bool IsPuppet;
        public Vector3 ShouldBe, Velocity;
        public float ShouldYaw;
        public CharacterMotion.Gait ShouldGait;
        public bool InTheAir, Lies, MayBeAddressed;
        public CharacterRagdoll Ragdoll;

        /// <summary>Its number among the bodies of this frame, or -1.</summary>
        public int Crowd = -1;
        /// <summary>Its body for physics, or null.</summary>
        public NpcBody Solid;
        /// <summary>How fast a thing shoves it, metres per second.</summary>
        public Vector2 Shoved;
        /// <summary>How fast others push it aside, metres per second.</summary>
        public Vector2 Nudged;

        public NpcAction Action = NpcAction.Idle;
        public string TargetId = "";
        /// <summary>What the label above the head says about it; empty for everyday things.</summary>
        public string Status = "";
        public float NextDecisionAt;
        /// <summary>It has asked what to do next and waits for the answer.</summary>
        public bool Deciding;
        /// <summary>A talk or a walk to a thing is not given up before this time.</summary>
        public float ErrandUntil;
        /// <summary>Strolls stay around this point.</summary>
        public Vector3 Anchor;
        public float Yaw;
        public float ActionSince;

        public Vector3 WalksTo;
        public bool HasWay;
        public float NextWayAt, NextBlowAt;
        public string StruckBy = "";

        /// <summary>What it will say to the player, or the talk with another NPC; being written.</summary>
        public Task<string> Words;
        public Task<List<string>> Chat;
        /// <summary>The other one started this talk.</summary>
        public bool Listens;
        public float TalkEndsAt;

        public NpcAgent(CharacterRecord record)
        {
            Record = record;
            Id = record.Id;
            Yaw = record.FacingYaw;
        }

        public Vector3 Position => Root.position;

        public bool DoesAnErrand(float now) => now < ErrandUntil && (Action == NpcAction.Talk || Action == NpcAction.MoveTo);

        public static bool Recently(Dictionary<string, float> times, string id, float now, float seconds) =>
            times.TryGetValue(id, out float at) && now - at < seconds;

        public void Stop()
        {
            HasWay = false;
            if (Walker != null && Walker.isOnNavMesh) Walker.ResetPath();
        }

        /// <summary>Walks there; asks for a new way only when the goal moved.</summary>
        public void Go(Vector3 to, float speed, float stopAt, float now)
        {
            if (Walker == null || !Walker.isOnNavMesh) return;
            Walker.speed = speed;
            Walker.stoppingDistance = stopAt;
            if (HasWay && (now < NextWayAt || (to - WalksTo).sqrMagnitude < 0.25f)) return;
            NextWayAt = now + 0.3f;
            WalksTo = to;
            HasWay = Walker.SetDestination(to);
        }

        public bool HasArrived => Walker == null || !Walker.isOnNavMesh ||
            HasWay && !Walker.pathPending && (!Walker.hasPath || Walker.remainingDistance <= Walker.stoppingDistance + 0.1f);
    }
}
