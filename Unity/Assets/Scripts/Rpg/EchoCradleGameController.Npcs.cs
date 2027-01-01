using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using EchoCradle.Orchestration;
using EchoCradle.Prompts;
using UnityEngine;
using UnityEngine.AI;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// The life of NPCs and monsters in the place around the player: every few seconds each one looks
    /// around, the decision model chooses what it does next, and it does that until the next decision.
    /// </summary>
    public sealed partial class EchoCradleGameController
    {
        private const float EyeHeight = 1.5f, EarshotOfPlayer = 15f, NpcTurnSpeed = 300f, ModelRetrySeconds = 20f;

        private readonly List<NpcAgent> _npcs = new List<NpcAgent>();
        private readonly RaycastHit[] _sightHits = new RaycastHit[16];
        private NpcTuning _npcTuning;
        private NpcWords _npcWords;
        private NpcVoice _npcVoice;
        private OrchestratorClient _npcVoiceClient;
        private PlaceNavigation _navigation;
        private DeterministicRng _npcRng;
        private int _npcsDeciding, _npcTalksWritten;
        private float _askModelAgainAt, _mercyUntil;
        private Vector3 _playerWasAt, _playerVelocity;
        private (string target, float until) _playerFights = ("", 0f);

        /// <summary>Off in automated play-tests that need everybody to stand still.</summary>
        public bool NpcsAreActive { get; set; } = true;
        public IReadOnlyList<NpcAgent> Npcs => _npcs;
        public bool NpcsCanWalk => _navigation != null && _navigation.Ready;
        /// <summary>Decisions so far, and how many the model made (play-test evidence).</summary>
        public int NpcDecisions { get; private set; }
        public int NpcModelDecisions { get; private set; }
        public string LastNpcSituation { get; private set; } = "";

        // ---------------- Scene ----------------

        /// <summary>The scene was made new: everybody gets their new body and goes on with what they did.</summary>
        private void BindNpcs()
        {
            if (!NpcsAreActive) return;
            _npcTuning ??= NpcTuning.Load();
            _npcWords ??= new NpcWords(PromptLibrary.Game);
            _npcRng ??= new DeterministicRng(_repo.CurrentRegion.Seed ^ 0x4E5043u);
            _navigation ??= new PlaceNavigation(1 << GroundLayer | 1 << StructureLayer, StructureLayer);
            string here = _repo.CurrentRegion.Id;
            foreach (NpcAgent npc in _npcs) DropSolidBody(npc);
            _npcs.RemoveAll(n => n.Record.IsDefeated || !string.Equals(n.Record.RegionId, here, StringComparison.OrdinalIgnoreCase) ||
                                 !_repo.Characters.TryGetValue(n.Id, out CharacterRecord record) || record != n.Record);
            float now = Time.time;
            foreach (CharacterRecord somebody in _repo.Characters.Values)
            {
                if (somebody.Kind == EntityKind.Player || somebody.IsDefeated ||
                    !string.Equals(somebody.RegionId, here, StringComparison.OrdinalIgnoreCase)) continue;
                NpcAgent npc = _npcs.Find(n => n.Id == somebody.Id);
                bool isNew = npc == null;
                // Not all in the same moment, and not before the player has looked around.
                if (isNew) _npcs.Add(npc = new NpcAgent(somebody) { NextDecisionAt = now + 1f + _npcRng.NextFloat() * _npcTuning.DecisionSeconds });
                bool shown = _spawnedViews.TryGetValue(somebody.Id, out WorldObjectView view) && view != null;
                npc.Root = shown ? view.transform : null;
                npc.Motion = shown ? npc.Root.GetComponentInChildren<CharacterMotion>() : null;
                npc.Walker = null;
                npc.HasWay = false;
                if (!shown) continue;
                npc.Root.rotation = Quaternion.Euler(0f, npc.Yaw, 0f);
                if (isNew) npc.Anchor = npc.Position;
            }
        }

        private void ForgetNpcs()
        {
            foreach (NpcAgent npc in _npcs) DropSolidBody(npc);
            _npcs.Clear();
            _navigation?.Dispose();
            _npcRng = null;
            _mercyUntil = 0f;
            _playerFights = ("", 0f);
        }

        /// <summary>Who walks along with the player comes into the next place too. Call before the player is moved.</summary>
        private void TakeFollowersAlong(RegionRecord next, Vector3 shift)
        {
            const float edge = WorldAtlas.PlaceSize * 0.5f - 1.5f;
            string player = _repo.Campaign.PlayerEntityId;
            foreach (NpcAgent npc in _npcs)
            {
                if (npc.Root == null || npc.Action != NpcAction.Follow || npc.TargetId != player ||
                    (npc.Position - _playerObject.transform.position).sqrMagnitude > 400f) continue;
                Vector3 at = npc.Position + shift;
                lock (_repo.SyncRoot)
                {
                    npc.Record.RegionId = next.Id;
                    npc.Record.Position = new Vec3Data(Mathf.Clamp(at.x, -edge, edge), 0f, Mathf.Clamp(at.z, -edge, edge));
                }
                npc.Anchor = new Vector3(npc.Record.Position.X, 0f, npc.Record.Position.Z);
                AppendFeed($"[{npc.Record.Name}] comes along with you.");
            }
        }

        // ---------------- Every frame ----------------

        private void UpdateNpcs()
        {
            if (!NpcsAreActive || _npcs.Count == 0 || _playerObject == null || _navigation == null) return;
            float now = Time.time;
            Vector3 player = _playerObject.transform.position;
            if (Time.deltaTime > 0f) _playerVelocity = Vector3.Lerp(_playerVelocity, (player - _playerWasAt) / Time.deltaTime, 0.2f);
            _playerWasAt = player;
            BuildWays();

            NpcAgent due = null;
            for (int i = 0; i < _npcs.Count; i++)
            {
                NpcAgent npc = _npcs[i];
                if (npc.Root == null || npc.Record.IsDefeated) continue;
                if (npc.Walker == null && _navigation.Ready) GiveLegs(npc);
                bool talks = TalksWithPlayer(npc);
                if (talks)
                {
                    npc.Stop();
                    Face(npc, player);
                    npc.NextDecisionAt = Mathf.Max(npc.NextDecisionAt, now + 0.5f);
                }
                else Act(npc, now);
                if (!talks && !npc.Deciding && now >= npc.NextDecisionAt && !npc.DoesAnErrand(now) && (due == null || npc.NextDecisionAt < due.NextDecisionAt)) due = npc;
            }
            KeepBodiesApart();
            for (int i = 0; i < _npcs.Count; i++)
                if (_npcs[i].Root != null && !_npcs[i].Record.IsDefeated) Walk(_npcs[i]);
            // Several wait for their answers at once; only one a frame looks around.
            if (due != null && _npcsDeciding < _npcTuning.DecisionsAtOnce) _ = DecideAsync(due);
        }

        /// <summary>The ways are made once the houses stand, and again when solid things came or went.</summary>
        private void BuildWays()
        {
            _navigation.Watch();
            RegionRecord here = _repo.CurrentRegion;
            if (_navigation.Key.Length > 0 && _waysFor == _renderedSceneVersion && _navigation.Key.StartsWith(here.Id, StringComparison.Ordinal)) return;
            if (!_places.TryGetValue((here.PlaceX, here.PlaceY), out ShownPlace place) || place.Region != here || place.Things == null) return;
            _waysFor = _renderedSceneVersion;
            var solid = new List<BoxCollider>();
            foreach (WorldObjectView view in _spawnedViews.Values)
                if (view != null && view.Kind == WorldObjectKind.Prop)
                {
                    BoxCollider box = view.GetComponentInChildren<BoxCollider>();
                    if (box != null && !box.isTrigger) solid.Add(box);
                }
            string key = here.Id + ":" + solid.Count;
            if (key == _navigation.Key) return;
            foreach (NpcAgent npc in _npcs)
            {
                if (npc.Walker != null) Destroy(npc.Walker);
                npc.Walker = null;
                npc.HasWay = false;
            }
            _navigation.Build(key, CurrentGround, solid);
        }

        private int _waysFor = -1;

        private void GiveLegs(NpcAgent npc)
        {
            if (!NavMesh.SamplePosition(npc.Position, out NavMeshHit hit, 6f, NavMesh.AllAreas)) return;
            npc.Root.position = hit.position;
            NavMeshAgent walker = npc.Root.gameObject.AddComponent<NavMeshAgent>();
            walker.radius = BodyCrowd.RadiusOf(npc.Record);
            walker.height = 1.7f;
            walker.acceleration = 14f;
            walker.updatePosition = false; // The height comes from the real ground.
            walker.updateRotation = false;
            walker.avoidancePriority = 30 + _npcRng.NextRange(0, 40);
            npc.Walker = walker;
        }

        /// <summary>The body follows the walker, stands on the real ground and looks where it goes.</summary>
        private void Walk(NpcAgent npc)
        {
            if (npc.Walker == null || !npc.Walker.isOnNavMesh)
            {
                npc.Motion?.SetGait(CharacterMotion.Gait.Still);
                return;
            }
            Vector3 at = npc.Walker.nextPosition, velocity = npc.Walker.velocity;
            velocity.y = 0f;
            float height = CurrentGround.HeightAt(at.x, at.z);
            if (Physics.Raycast(new Vector3(at.x, at.y + 0.9f, at.z), Vector3.down, out RaycastHit hit, 3f, 1 << StructureLayer, QueryTriggerInteraction.Ignore))
                height = Mathf.Max(height, hit.point.y);
            at.y = height;
            npc.Root.position = at;
            float speed = velocity.magnitude;
            if (speed < 0.5f) speed = Mathf.Max(speed, Mathf.Min(npc.Nudged.magnitude * 0.5f, 1.5f)); // Who is pushed aside takes steps, and keeps looking where it looked.
            npc.Motion?.SetGait(speed > 4f ? CharacterMotion.Gait.Running : speed > 0.25f ? CharacterMotion.Gait.Walking : CharacterMotion.Gait.Still);
            if (velocity.sqrMagnitude > 0.25f * 0.25f) TurnTo(npc, velocity);
            // Saved with the next save; a scene made new puts everybody back where they are.
            npc.Record.Position.X = at.x;
            npc.Record.Position.Y = 0f;
            npc.Record.Position.Z = at.z;
            npc.Record.FacingYaw = npc.Yaw;
        }

        private static void Face(NpcAgent npc, Vector3 point)
        {
            Vector3 way = point - npc.Position;
            way.y = 0f;
            if (way.sqrMagnitude > 0.01f) TurnTo(npc, way);
        }

        private static void TurnTo(NpcAgent npc, Vector3 direction)
        {
            npc.Yaw = ThirdPersonCamera.TurnToward(npc.Yaw, ThirdPersonCamera.HeadingOf(direction), NpcTurnSpeed, Time.deltaTime);
            npc.Root.rotation = Quaternion.Euler(0f, npc.Yaw, 0f);
        }

        /// <summary>In a talk with the player, who has not walked away from it.</summary>
        private bool TalksWithPlayer(NpcAgent npc) => npc.Id == _activeNpcConversationId && InConversation &&
            (_busy || (npc.Position - _playerObject.transform.position).sqrMagnitude < 36f);

        // ---------------- What they do ----------------

        private void Act(NpcAgent npc, float now)
        {
            Vector3 target = default;
            if (npc.TargetId.Length > 0 && !TryPositionOf(npc.TargetId, out target))
            {
                Finish(npc, now);
                return;
            }
            float distance = npc.TargetId.Length > 0 ? Vector3.Distance(Flat(npc.Position), Flat(target)) : 0f;
            switch (npc.Action)
            {
                case NpcAction.Wander:
                    if (npc.Walker == null) break;
                    if (npc.HasWay && npc.HasArrived) npc.Stop(); // Looks around until the next decision.
                    break;
                case NpcAction.Greet:
                    Face(npc, target);
                    break;
                case NpcAction.Follow:
                    bool company = npc.TargetId != _repo.Campaign.PlayerEntityId && now - npc.ActionSince > _npcTuning.LongestCompanySeconds;
                    if (company) npc.LeftAt[npc.TargetId] = now;
                    if (company || distance > 45f) Finish(npc, now);
                    else if (distance > _npcTuning.FollowDistance + 0.6f)
                        npc.Go(target, distance > 7f ? _npcTuning.RunSpeed : _npcTuning.WalkSpeed + 0.6f, _npcTuning.FollowDistance, now);
                    else if (npc.HasArrived)
                    {
                        npc.Stop();
                        Face(npc, target);
                    }
                    break;
                case NpcAction.MoveTo:
                    npc.Go(target, _npcTuning.WalkSpeed, 1.6f, now);
                    if (!npc.HasArrived) break;
                    npc.Stop();
                    Face(npc, target);
                    npc.ErrandUntil = 0f;
                    npc.VisitedAt[npc.TargetId] = now;
                    break;
                case NpcAction.Flee:
                    if (npc.HasArrived && distance < _npcTuning.FleeDistance) RunFrom(npc, target, now);
                    break;
                case NpcAction.Attack:
                    if (distance > 30f) Finish(npc, now);
                    else if (distance > _npcTuning.StrikeDistance) npc.Go(target, _npcTuning.RunSpeed, _npcTuning.StrikeDistance * 0.8f, now);
                    else
                    {
                        npc.Stop();
                        Face(npc, target);
                        if (now >= npc.NextBlowAt) StrikeBlow(npc, now);
                    }
                    break;
                case NpcAction.Talk:
                    ActTalk(npc, target, distance, now);
                    break;
            }
        }

        /// <summary>Done, or not possible any more: stands and decides soon.</summary>
        private void Finish(NpcAgent npc, float now)
        {
            npc.Stop();
            npc.Action = NpcAction.Idle;
            npc.TargetId = npc.Status = "";
            npc.ErrandUntil = 0f;
            npc.Words = null;
            npc.Chat = null;
            npc.Listens = false;
            npc.Anchor = npc.Position;
            npc.NextDecisionAt = Mathf.Min(npc.NextDecisionAt, now + 1f);
        }

        private void Begin(NpcAgent npc, NpcOption option, float now)
        {
            bool same = npc.Action == option.Action && npc.TargetId == option.TargetId;
            if (same && option.Action != NpcAction.Wander && option.Action != NpcAction.Flee) return;
            if (!same)
            {
                // A stroll stays around one point, also after a stop or a greeting.
                if (npc.Action != NpcAction.Wander && npc.Action != NpcAction.Idle && npc.Action != NpcAction.Greet) npc.Anchor = npc.Position;
                npc.Stop();
                npc.Words = null;
                npc.Chat = null;
                npc.Listens = false;
                npc.ErrandUntil = 0f;
                npc.ActionSince = now;
            }
            npc.Action = option.Action;
            npc.TargetId = option.TargetId;
            string you = option.TargetId == _repo.Campaign.PlayerEntityId ? "you" : NameOf(option.TargetId);
            npc.Status = "";
            switch (option.Action)
            {
                case NpcAction.Wander:
                    if (npc.HasWay || npc.Walker == null) break;
                    for (int i = 0; i < 6; i++)
                    {
                        float angle = _npcRng.NextFloat() * Mathf.PI * 2f, far = Mathf.Sqrt(_npcRng.NextFloat()) * _npcTuning.WanderRadius;
                        Vector3 wish = npc.Anchor + new Vector3(Mathf.Cos(angle), 0f, Mathf.Sin(angle)) * far;
                        if ((Flat(wish) - Flat(npc.Position)).sqrMagnitude < 4f || !NavMesh.SamplePosition(wish, out NavMeshHit hit, 2f, NavMesh.AllAreas)) continue;
                        npc.Go(hit.position, _npcTuning.WanderSpeed, 0.2f, now);
                        break;
                    }
                    break;
                case NpcAction.Greet:
                    npc.Status = "greets " + you;
                    npc.GreetedAt[option.TargetId] = now;
                    if (NearPlayer(npc.Position)) AppendFeed($"[{npc.Record.Name}] greets {you}.");
                    NoteAct(npc.Id, option.TargetId, "greet");
                    break;
                case NpcAction.Follow:
                    npc.Status = "goes with " + you;
                    break;
                case NpcAction.MoveTo:
                    npc.ErrandUntil = now + _npcTuning.LongestErrandSeconds;
                    break;
                case NpcAction.Flee:
                    npc.Status = "runs away";
                    if (!same) NoteAct(npc.Id, option.TargetId, "flee");
                    if (TryPositionOf(option.TargetId, out Vector3 danger)) RunFrom(npc, danger, now);
                    break;
                case NpcAction.Attack:
                    npc.Status = "attacks " + you;
                    npc.NextBlowAt = Mathf.Max(npc.NextBlowAt, now + 0.4f);
                    break;
                case NpcAction.Talk:
                    BeginTalk(npc, option.TargetId, you, now);
                    break;
            }
        }

        private void RunFrom(NpcAgent npc, Vector3 danger, float now)
        {
            if (npc.Walker == null) return;
            Vector3 away = Flat(npc.Position - danger).normalized, best = npc.Position;
            if (away == Vector3.zero) away = Vector3.forward;
            float farthest = Flat(npc.Position - danger).magnitude;
            for (int i = -3; i <= 3; i++)
            {
                Vector3 wish = npc.Position + Quaternion.Euler(0f, i * 35f, 0f) * away * _npcTuning.FleeDistance;
                if (!NavMesh.SamplePosition(wish, out NavMeshHit hit, 4f, NavMesh.AllAreas)) continue;
                float far = Flat(hit.position - danger).magnitude - Mathf.Abs(i) * 0.5f;
                if (far <= farthest) continue;
                farthest = far;
                best = hit.position;
            }
            npc.HasWay = false;
            npc.Go(best, _npcTuning.RunSpeed, 0.5f, now);
        }

        /// <summary>One blow: the same rules for everybody, whoever strikes and whoever is struck.</summary>
        private void StrikeBlow(NpcAgent npc, float now)
        {
            npc.NextBlowAt = now + _npcTuning.SecondsBetweenBlows * (0.85f + _npcRng.NextFloat() * 0.3f);
            string targetId = npc.TargetId, player = _repo.Campaign.PlayerEntityId;
            bool atPlayer = targetId == player;
            if (atPlayer && now < _mercyUntil)
            {
                Finish(npc, now);
                return;
            }
            SimulationResult blow = RpgSimulation.ResolveAttack(_repo, npc.Id, targetId, Witnesses(npc.Id, targetId));
            if (!blow.Ok)
            {
                Finish(npc, now);
                return;
            }
            bool hit = blow.Check.Band != CheckOutcomeBand.Miss;
            npc.Motion?.Trigger(CharacterMotion.Attack);
            if (NearPlayer(npc.Position))
            {
                AppendFeed(blow.Message);
                PlaySfx(_sfxCombat);
            }
            if (atPlayer)
            {
                _narratorBanner = blow.Message;
                if (hit) _playerSquash.Push(-0.8f);
            }
            bool down = _repo.Characters.TryGetValue(targetId, out CharacterRecord target) && target.IsDefeated || blow.PlayerKnockedOut;
            NoteAct(npc.Id, targetId, down ? "down" : hit ? "hit" : "missed");
            if (blow.PlayerKnockedOut) SpareThePlayer(now);
            if (atPlayer || down || npc.Record.IsDefeated) _repo.SaveLife();
            if (down) Finish(npc, now);
        }

        /// <summary>After a knockout everybody lets go of the player for a while.</summary>
        private void SpareThePlayer(float now)
        {
            _mercyUntil = now + _npcTuning.MercySeconds;
            foreach (NpcAgent npc in _npcs)
                if (npc.Action == NpcAction.Attack && npc.TargetId == _repo.Campaign.PlayerEntityId && npc.Root != null) Finish(npc, now);
        }

        /// <summary>The player struck somebody (see TriggerPrimaryInteraction).</summary>
        private void PlayerStruck(string targetId, SimulationResult blow)
        {
            if (!blow.Ok || !NpcsAreActive || _npcWords == null) return;
            _playerFights = (targetId, Time.time + 4f);
            bool down = _repo.Characters.TryGetValue(targetId, out CharacterRecord target) && target.IsDefeated;
            NoteAct(_repo.Campaign.PlayerEntityId, targetId, down ? "down" : blow.Check.Band != CheckOutcomeBand.Miss ? "hit" : "missed");
            if (blow.PlayerKnockedOut) SpareThePlayer(Time.time);
        }

        // ---------------- Talking ----------------

        private NpcVoice Voice()
        {
            OrchestratorClient client = _owner?.Client;
            if (client == null) return null;
            if (_npcVoice == null || _npcVoiceClient != client) _npcVoice = new NpcVoice(PromptLibrary.Game, client);
            _npcVoiceClient = client;
            return _npcVoice;
        }

        private bool PlayerMayBeAddressed => !_busy && !InConversation && !_textFieldFocused && _activeTab == HudTab.None;

        private void BeginTalk(NpcAgent npc, string targetId, string you, float now)
        {
            npc.ErrandUntil = now + _npcTuning.LongestErrandSeconds;
            npc.TalkEndsAt = 0f;
            npc.Status = "wants to talk to " + you;
            if (targetId == _repo.Campaign.PlayerEntityId)
            {
                // Written while it walks: the player never waits for it.
                LookAround(npc, out string memories, out string sees);
                npc.Words = Voice()?.ApproachAsync(_repo, npc.Id, memories, sees, _appCts.Token);
                return;
            }
            NpcAgent other = _npcs.Find(n => n.Id == targetId);
            if (other == null || other.Action != NpcAction.Idle && other.Action != NpcAction.Wander && other.Action != NpcAction.Greet)
            {
                Finish(npc, now);
                return;
            }
            other.Stop();
            other.Action = NpcAction.Talk;
            other.TargetId = npc.Id;
            other.Listens = true;
            other.Status = "";
            other.ErrandUntil = npc.ErrandUntil + 30f;
        }

        private void ActTalk(NpcAgent npc, Vector3 target, float distance, float now)
        {
            if (npc.Listens)
            {
                NpcAgent speaker = _npcs.Find(n => n.Id == npc.TargetId);
                if (speaker == null || speaker.Action != NpcAction.Talk || speaker.TargetId != npc.Id) Finish(npc, now);
                else Face(npc, target);
                return;
            }
            if (now > npc.ErrandUntil)
            {
                Finish(npc, now);
                return;
            }
            if (distance > _npcTuning.TalkDistance + 0.5f)
            {
                npc.Go(target, _npcTuning.WalkSpeed, _npcTuning.TalkDistance, now);
                return;
            }
            npc.Stop();
            Face(npc, target);
            if (npc.TargetId == _repo.Campaign.PlayerEntityId)
            {
                if (npc.Words == null || npc.Words.IsFaulted || npc.Words.IsCanceled) Finish(npc, now);
                else if (npc.Words.IsCompleted && PlayerMayBeAddressed) SayToPlayer(npc, npc.Words.Result, now);
                return;
            }
            if (npc.TalkEndsAt == 0f) // Just met.
            {
                npc.TalkEndsAt = now + 8f;
                npc.Status = "talks with " + NameOf(npc.TargetId);
                npc.TalkedAt[npc.TargetId] = now;
                NpcAgent other = _npcs.Find(n => n.Id == npc.TargetId);
                if (other != null) other.TalkedAt[npc.Id] = now;
                // The language model is for the player first, and nobody hears them from far away: then the two only stand together.
                if (_npcTalksWritten < _npcTuning.TalksAtOnce && MayStartBackgroundAuthoring && (npc.Position - _playerObject.transform.position).sqrMagnitude < 900f && Voice() is NpcVoice voice)
                {
                    npc.Chat = ChatAsync(voice, npc, npc.TargetId);
                    npc.ErrandUntil = now + 40f;
                }
                else NoteAct(npc.Id, npc.TargetId, "talk");
            }
            else if (now > npc.TalkEndsAt && (npc.Chat == null || npc.Chat.IsCompleted)) Finish(npc, now);
        }

        private void SayToPlayer(NpcAgent npc, string text, float now)
        {
            string player = _repo.Campaign.PlayerEntityId;
            npc.TalkedAt[player] = now;
            Finish(npc, now);
            if (text.Length == 0) return;
            _activeNpcConversationId = npc.Id;
            _lastInteractiveAt = Time.realtimeSinceStartup;
            string name = npc.Record.Name;
            _repo.AppendTurn(npc.Id, _repo.Say(false, text));
            _repo.RecordEvent(GameplayAgentService.DialogueEvent, $"{name} came to {NameOf(player)} and said: \"{text}\"", npc.Id, player,
                explicitWitnesses: Witnesses(npc.Id, player));
            AppendFeed($"[{name}] {text}");
            _narratorBanner = $"{name}: {text}";
            if (_voiceEnabled) _ = SpeakTextAsync(text);
            NoteAct(npc.Id, player, "said", text);
            _repo.SaveLife();
            Debug.Log($"NPC_SPEAKS id={npc.Id} text=\"{text}\"");
        }

        /// <summary>The player and an NPC said something to each other (see TalkToNpcInternalAsync).</summary>
        private void PlayerTalked(string npcId, string said, string answer)
        {
            if (!NpcsAreActive || _npcWords == null) return;
            string player = _repo.Campaign.PlayerEntityId;
            NpcAgent npc = _npcs.Find(n => n.Id == npcId);
            if (npc != null) npc.TalkedAt[player] = Time.time;
            NoteAct(player, npcId, "said", said);
            NoteAct(npcId, player, "said", answer);
        }

        private async Task<List<string>> ChatAsync(NpcVoice voice, NpcAgent npc, string otherId)
        {
            WorldRepository repo = _repo;
            string name = npc.Record.Name, other = NameOf(otherId);
            _npcTalksWritten++;
            try
            {
                List<string> lines = await voice.ChatAsync(repo, npc.Id, otherId, npc.Memory.Tell(Time.time, _npcWords), _appCts.Token);
                // Somebody may have been attacked, or the player left, while the words were written.
                if (_repo != repo || npc.Root == null || npc.Action != NpcAction.Talk || npc.TargetId != otherId || lines.Count == 0) return lines;
                List<string> witnesses = Witnesses(npc.Id, otherId);
                var said = lines.Select((line, i) => $"[{(i % 2 == 0 ? name : other)}] {line}").ToList();
                repo.RecordEvent(GameplayAgentService.DialogueEvent, $"{name} talked with {other}: \"{lines[0]}\" \"{(lines.Count > 1 ? lines[1] : "")}\"",
                    npc.Id, otherId, witnesses.Contains(repo.Campaign.PlayerEntityId), witnesses, string.Join(" ", said));
                if (NearPlayer(npc.Position)) foreach (string line in said) AppendFeed(line);
                for (int i = 0; i < lines.Count && i < 2; i++)
                    NoteAct(i == 0 ? npc.Id : otherId, i == 0 ? otherId : npc.Id, "said", lines[i]);
                npc.TalkEndsAt = Time.time + 3f * lines.Count;
                npc.ErrandUntil = npc.TalkEndsAt + 1f;
                Debug.Log($"NPC_CHAT {string.Join(" ", said)}");
                return lines;
            }
            catch (OperationCanceledException) { return new List<string>(); }
            catch (Exception error)
            {
                Debug.LogWarning("NPC talk not written: " + error.Message);
                return new List<string>();
            }
            finally { _npcTalksWritten--; }
        }

        // ---------------- Seeing and hearing ----------------

        /// <summary>Heard close by, or seen in front with no wall in between.</summary>
        private bool Perceives(NpcAgent npc, Vector3 target, out bool onlyHeard)
        {
            bool seen = NpcSenses.InSightCone(npc.Position, npc.Yaw, target) && !WallBetween(npc.Position, target);
            onlyHeard = !seen;
            return seen || NpcSenses.Hears(npc.Position, target);
        }

        private bool WallBetween(Vector3 from, Vector3 to)
        {
            from.y += EyeHeight;
            to.y += EyeHeight;
            Vector3 way = to - from;
            int hits = Physics.RaycastNonAlloc(from, way.normalized, _sightHits, way.magnitude,
                1 << GroundLayer | 1 << StructureLayer | 1, QueryTriggerInteraction.Ignore);
            for (int i = 0; i < hits; i++)
            {
                GameObject thing = _sightHits[i].collider.gameObject;
                if (thing.layer != 0) return true;
                // On the default layer only big things of the story hide somebody, people do not.
                WorldObjectView view = thing.GetComponentInParent<WorldObjectView>();
                if (view != null && view.Kind == WorldObjectKind.Prop) return true;
            }
            return false;
        }

        /// <summary>The NPCs who notice something between these two, both of them, and the player if near.</summary>
        private List<string> Witnesses(string actorId, string targetId)
        {
            var witnesses = new List<string> { actorId, targetId };
            if (!TryPositionOf(actorId, out Vector3 at)) return witnesses;
            foreach (NpcAgent npc in _npcs)
                if (npc.Root != null && npc.Id != actorId && npc.Id != targetId && Perceives(npc, at, out _)) witnesses.Add(npc.Id);
            string player = _repo.Campaign.PlayerEntityId;
            if (actorId != player && targetId != player && NearPlayer(at)) witnesses.Add(player);
            return witnesses;
        }

        /// <summary>Everybody who notices it remembers it for a while; who is struck reacts at once.</summary>
        private void NoteAct(string actorId, string targetId, string act, string words = "")
        {
            float now = Time.time;
            string actor = NameOf(actorId), target = NameOf(targetId);
            if (words.Length > 240) words = words.Substring(0, 240) + "…"; // Only here; the save has every word.
            string text = _npcWords.Get("acts." + act, actor, target, words);
            string forOthers = act == "said" ? _npcWords.Get("acts.talk", actor, target) : text;
            List<string> witnesses = Witnesses(actorId, targetId);
            foreach (NpcAgent npc in _npcs)
            {
                bool takesPart = npc.Id == actorId || npc.Id == targetId;
                if (!takesPart && !witnesses.Contains(npc.Id)) continue;
                npc.Memory.Add(takesPart ? text : forOthers, now, act == "said" && takesPart ? _npcTuning.RememberTalkSeconds : _npcTuning.RememberSeconds);
                if (npc.Id != targetId || act != "hit" && act != "missed") continue;
                npc.StruckBy = actorId;
                if (npc.Action == NpcAction.Attack && npc.TargetId == actorId) continue;
                npc.ErrandUntil = 0f;
                npc.NextDecisionAt = now;
            }
        }

        private bool TryPositionOf(string id, out Vector3 position)
        {
            bool there = _spawnedViews.TryGetValue(id, out WorldObjectView view) && view != null;
            position = there ? view.transform.position : default;
            return there && !(_repo.Characters.TryGetValue(id, out CharacterRecord somebody) && somebody.IsDefeated);
        }

        private bool NearPlayer(Vector3 at) =>
            _playerObject != null && (at - _playerObject.transform.position).sqrMagnitude < EarshotOfPlayer * EarshotOfPlayer;

        private string NameOf(string id) => _repo.Characters.TryGetValue(id, out CharacterRecord somebody) ? somebody.Name
            : _spawnedViews.TryGetValue(id, out WorldObjectView view) && view != null ? view.DisplayLabel : "";

        private static Vector3 Flat(Vector3 v) => new Vector3(v.x, 0f, v.z);

        // ---------------- Deciding ----------------

        private string DoingOf(NpcAgent npc) => _npcWords.Get("doing." + (npc.Action == NpcAction.MoveTo ? "move_to" : npc.Action.ToString().ToLowerInvariant()),
            target: NameOf(npc.TargetId));

        private string DoingOfPlayer(Vector3 observer)
        {
            if (Time.time < _playerFights.until) return _npcWords.Get("doing.attack", target: NameOf(_playerFights.target));
            if (InConversation && _activeNpcConversationId.Length > 0) return _npcWords.Get("doing.talk", target: NameOf(_activeNpcConversationId));
            Vector3 velocity = Flat(_playerVelocity);
            if (velocity.magnitude < 0.5f) return _npcWords.Get("doing.idle");
            float towards = Vector3.Dot(velocity.normalized, Flat(observer - _playerObject.transform.position).normalized);
            return _npcWords.Get(towards > 0.6f ? "doing.comes_closer" : towards < -0.6f ? "doing.goes_away" : velocity.magnitude > 4.5f ? "doing.run" : "doing.walk");
        }

        private NpcSituation LookAround(NpcAgent npc, out string memories, out string sees)
        {
            float now = Time.time;
            string player = _repo.Campaign.PlayerEntityId;
            bool selfIsMonster = npc.Record.Kind == EntityKind.Monster;
            var beings = new List<NpcBeing>();
            void Look(CharacterRecord somebody, Vector3 at, string doing, bool isPlayer)
            {
                if (!Perceives(npc, at, out bool onlyHeard)) return;
                npc.Record.Relationships.TryGetValue(somebody.Id, out RelationshipState feeling);
                bool known = !isPlayer || feeling != null || _repo.Conversations.ContainsKey(npc.Id);
                bool monster = somebody.Kind == EntityKind.Monster;
                Vector3 way = Flat(at - npc.Position);
                beings.Add(new NpcBeing
                {
                    Id = somebody.Id, Name = somebody.Name, Distance = way.magnitude, OnlyHeard = onlyHeard, Doing = doing,
                    Angle = way == Vector3.zero ? 0f : Mathf.DeltaAngle(npc.Yaw, ThirdPersonCamera.HeadingOf(way)),
                    Kind = monster ? selfIsMonster ? "monster" : "dangerous_monster" : somebody.IsHostile ? "enemy" : known ? "person" : "stranger",
                    Trust = feeling?.Trust ?? 0, Fear = feeling?.Fear ?? 0,
                    MayGreet = !NpcAgent.Recently(npc.GreetedAt, somebody.Id, now, _npcTuning.GreetAgainSeconds) &&
                               !NpcAgent.Recently(npc.TalkedAt, somebody.Id, now, _npcTuning.GreetAgainSeconds),
                    MayTalk = !NpcAgent.Recently(npc.TalkedAt, somebody.Id, now, _npcTuning.TalkAgainSeconds) &&
                              (isPlayer ? PlayerMayBeAddressed && Voice() != null : !monster && !selfIsMonster),
                    MayFollow = isPlayer || !NpcAgent.Recently(npc.LeftAt, somebody.Id, now, _npcTuning.VisitAgainSeconds) &&
                                !GoesWith(somebody.Id, npc.Id), // Not in circles.
                    MayAttack = !isPlayer || now >= _mercyUntil
                });
            }

            lock (_repo.SyncRoot)
            {
                if (_repo.Player != null) Look(_repo.Player, _playerObject.transform.position, DoingOfPlayer(npc.Position), true);
                foreach (NpcAgent other in _npcs)
                    if (other != npc && other.Root != null && !other.Record.IsDefeated)
                        Look(other.Record, other.Position, other.Id == _activeNpcConversationId && InConversation
                            ? _npcWords.Get("doing.talk", target: NameOf(player)) : DoingOf(other), false);
                var things = _spawnedViews.Values.Where(v => v != null && (v.Kind == WorldObjectKind.Prop || v.Kind == WorldObjectKind.Item) &&
                        !_repo.Characters.ContainsKey(v.EntityId))
                    .Select(v => (v.EntityId, v.DisplayLabel, distance: (Flat(v.transform.position) - Flat(npc.Position)).magnitude, at: v.transform.position))
                    .Where(t => t.distance > 2.2f && !NpcAgent.Recently(npc.VisitedAt, t.EntityId, now, _npcTuning.VisitAgainSeconds) &&
                                NpcSenses.InSightCone(npc.Position, npc.Yaw, t.at))
                    .OrderBy(t => t.distance).Take(3).Select(t => (t.EntityId, t.DisplayLabel, t.distance)).ToList();
                memories = npc.Memory.Tell(now, _npcWords);
                NpcSituation situation = NpcSituation.Build(PromptLibrary.Game, _npcWords, npc.Record, DoingOf(npc), memories, beings, things, npc.Walker != null);
                sees = situation.Sees;
                return situation;
            }
        }

        private bool GoesWith(string id, string leaderId) => _npcs.Exists(n => n.Id == id && n.Action == NpcAction.Follow && n.TargetId == leaderId);

        private async Task DecideAsync(NpcAgent npc)
        {
            WorldRepository repo = _repo;
            _npcsDeciding++;
            npc.Deciding = true;
            npc.NextDecisionAt = Time.time + _npcTuning.DecisionSeconds;
            try
            {
                NpcSituation situation = LookAround(npc, out _, out _);
                double[] chances = null;
                OrchestratorClient client = _owner?.Client;
                if (client != null && Time.time >= _askModelAgainAt)
                {
                    try
                    {
                        chances = await client.DecideAsync(situation.Text, situation.Question,
                            situation.Options.Select(o => new KeyValuePair<string, string>(o.Name, o.Text)).ToList(), _appCts.Token);
                        NpcModelDecisions++;
                    }
                    catch (OrchestratorException error)
                    {
                        _askModelAgainAt = Time.time + ModelRetrySeconds;
                        Debug.LogWarning("NPC decisions are scripted for a while: " + error.Code);
                    }
                }
                chances ??= NpcChoice.Scripted(situation.Options, npc.Record.IsHostile, npc.StruckBy);
                if (_repo != repo || _phase != GamePhase.Exploring || npc.Root == null || npc.Record.IsDefeated || TalksWithPlayer(npc) ||
                    npc.Action == NpcAction.Talk && npc.DoesAnErrand(Time.time)) return; // Somebody began to talk to it meanwhile.
                npc.StruckBy = "";
                NpcOption choice = NpcChoice.Pick(situation.Options, chances, _npcRng.NextFloat(), _npcTuning.MinShare);
                if (choice.Action == NpcAction.Follow && GoesWith(choice.TargetId, npc.Id))
                {
                    npc.NextDecisionAt = Time.time + 1f; // The other one decided the same in the same moment.
                    return;
                }
                NpcDecisions++;
                LastNpcSituation = situation.Text;
                Debug.Log($"NPC_DECIDES {npc.Record.Name}: {choice.Name} ({string.Join(", ", situation.Options.Select((o, i) => (o.Name, share: chances[i])).OrderByDescending(x => x.share).Take(3).Select(x => x.Name + " " + x.share.ToString("F2")))})");
                Begin(npc, choice, Time.time);
            }
            catch (OperationCanceledException) { }
            catch (Exception error) { Debug.LogWarning("NPC decision failed: " + error); }
            finally
            {
                npc.Deciding = false;
                _npcsDeciding--;
            }
        }

        /// <summary>For the label above somebody's head; empty for everyday things.</summary>
        private string NpcStatus(string entityId)
        {
            for (int i = 0; i < _npcs.Count; i++)
                if (_npcs[i].Id == entityId) return _npcs[i].Status;
            return "";
        }
    }
}
