using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// Carries out what players and NPCs want to do, by the same rules for everybody. It runs on the PC of the host,
    /// for the host's own player too, and alone. Call it on the main thread; what needs no language model is done
    /// when the call returns.
    /// </summary>
    public sealed class WorldActions
    {
        private readonly WorldRepository _repo;
        private readonly Dictionary<string, int> _knockoutsTold = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Something others can see or hear.</summary>
        public event Action<WorldNotice> Noticed;
        /// <summary>The world takes one turn at a time, whoever caused it.</summary>
        private readonly SemaphoreSlim _worldTurn = new SemaphoreSlim(1, 1);
        /// <summary>A player stands at the closed border of this square.</summary>
        public event Action<string, int, int> PlaceWanted;

        public WorldActions(WorldRepository repo) => _repo = repo ?? throw new ArgumentNullException(nameof(repo));

        /// <param name="playerId">Who does it, or whose PC moves the NPC who does it.</param>
        /// <param name="agents">The language model at work for this player.</param>
        public async Task<ActResult> DoAsync(string playerId, PlayerCommand command, PlayerAgents agents, CancellationToken token)
        {
            using (_repo.ActAs(playerId))
            {
                ActResult result;
                try { result = await CarryOutAsync(playerId, command, agents, token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception error)
                {
                    Debug.LogWarning("NO_ANSWER " + command.Kind + " by " + playerId + ": " + error);
                    return new ActResult { NoAnswer = true, Message = NoAnswerException.Because(error).Message };
                }
                TellKnockouts();
                if (result.Ok) AfterAct(playerId, command, agents, token);
                return result;
            }
        }

        private async Task<ActResult> CarryOutAsync(string player, PlayerCommand c, PlayerAgents agents, CancellationToken token)
        {
            switch (c.Kind)
            {
                case CommandKind.PickUp: return ActResult.Of(RpgSimulation.PickupItem(_repo, player, c.Target));
                case CommandKind.UseProp: return ActResult.Of(RpgSimulation.PerformPropTask(_repo, player, c.Target));
                case CommandKind.Rest: return ActResult.Of(RpgSimulation.Rest(_repo, player, fullRest: false));
                case CommandKind.Study: return ActResult.Of(RpgSimulation.StudySkillRank(_repo, player, c.Target));
                case CommandKind.SpendPoint: return SpendPoint(c.Target);
                case CommandKind.Arrange: return ActResult.Of(RpgSimulation.ArrangeItems(_repo, Ids(c), c.X, c.Y, c.Turned));
                case CommandKind.Give: return ActResult.Of(RpgSimulation.TransferItems(_repo, player, c.Target, Ids(c)));
                case CommandKind.Drop: return ActResult.Of(RpgSimulation.DropItems(_repo, player, Ids(c), c.At));
                case CommandKind.UseItem: return ActResult.Of(RpgSimulation.UseConsumableOrItem(_repo, player, c.Target));
                case CommandKind.Attack: return Blow(player, c.Target, null, player);
                case CommandKind.NpcBlow: return IsNpc(c.Npc) ? Blow(c.Npc, c.Target, c.Witnesses, "") : ActResult.Failed("Nobody strikes.");
                case CommandKind.EnterPlace: return EnterPlace(c);
                case CommandKind.WantPlace:
                    PlaceWanted?.Invoke(player, c.X, c.Y);
                    return new ActResult { Ok = true };
                case CommandKind.Talk: return await TalkAsync(player, c, agents, token);
                case CommandKind.Act: return await ActAsync(player, c, agents, token);
                case CommandKind.God: return await ActAsGodAsync(c, agents, token);
                case CommandKind.Say: return Say(player, c);
                case CommandKind.NpcSays: return NpcSays(c);
                case CommandKind.NpcChat: return NpcChat(c);
                case CommandKind.NpcActs:
                    Notice(c.Npc, c.Target, c.Text);
                    return new ActResult { Ok = true };
                default: throw new InvalidDataException("Unknown command " + c.Kind);
            }
        }

        private static List<string> Ids(PlayerCommand command) => command.Ids ?? new List<string>();

        private bool IsNpc(string id)
        {
            lock (_repo.SyncRoot) return _repo.Characters.ContainsKey(id ?? "") && !_repo.IsPlayer(id);
        }

        // ---------------- Without the language model ----------------

        private ActResult SpendPoint(string attributeId)
        {
            lock (_repo.SyncRoot)
            {
                CharacterRecord player = _repo.Player;
                if (!ProgressionKernel.SpendAttributePoint(player, _repo.Manifest, attributeId, out string error)) return ActResult.Failed(error);
                string name = _repo.Manifest.Attributes.First(a => a.Id == attributeId).Name;
                return new ActResult { Ok = true, Message = $"Increased {name} to {player.Progression.Attributes[attributeId]}." };
            }
        }

        private ActResult Blow(string attackerId, string targetId, List<string> witnesses, string knownTo)
        {
            SimulationResult blow = RpgSimulation.ResolveAttack(_repo, attackerId, targetId, witnesses);
            ActResult result = ActResult.Of(blow);
            if (!blow.Ok) return result;
            lock (_repo.SyncRoot)
                result.Down = _repo.Characters[targetId].IsDefeated || blow.PlayerKnockedOut && _repo.IsPlayer(targetId) && !_repo.IsPlayer(attackerId);
            Notice(attackerId, targetId, result.Down ? WorldNotice.Down : result.Missed ? WorldNotice.Missed : WorldNotice.Hit, line: blow.Message, knownTo: knownTo);
            return result;
        }

        private ActResult EnterPlace(PlayerCommand c)
        {
            SimulationResult result;
            lock (_repo.SyncRoot)
            {
                if (!_repo.Regions.TryGetValue(c.Target ?? "", out RegionRecord place)) return ActResult.Failed("This place is not generated yet.");
                foreach (PlayerCommand.Follower follower in c.Followers ?? new List<PlayerCommand.Follower>())
                    if (IsNpc(follower.Id) && _repo.Characters[follower.Id] is CharacterRecord npc && !npc.IsDefeated)
                        (npc.RegionId, npc.Position) = (place.Id, follower.At ?? new Vec3Data());
                result = RpgSimulation.EnterPlace(_repo, place.Id, c.At);
            }
            return ActResult.Of(result);
        }

        /// <summary>A player says something to another player, or to everybody.</summary>
        private ActResult Say(string player, PlayerCommand c)
        {
            string words = (c.Text ?? "").Trim(), name = NameOf(player);
            if (words.Length == 0) return ActResult.Failed("Nothing was said.");
            bool toOne = _repo.IsPlayer(c.Target);
            string line = toOne ? $"[{name} to {NameOf(c.Target)}] {words}" : $"[{name}] {words}";
            _repo.RecordEvent(GameplayAgentService.DialogueEvent, toOne ? $"{name} said to {NameOf(c.Target)}: \"{words}\"" : $"{name} said: \"{words}\"",
                player, toOne ? c.Target : player, explicitWitnesses: c.Witnesses ?? new List<string> { player });
            // Friends hear each other wherever they are.
            Raise(new WorldNotice { Actor = player, Target = toOne ? c.Target : "", Act = WorldNotice.Said, Words = words, Line = line, KnownTo = player });
            return new ActResult { Ok = true, Message = line };
        }

        private ActResult NpcSays(PlayerCommand c)
        {
            if (!IsNpc(c.Npc) || !_repo.IsPlayer(c.Target) || string.IsNullOrWhiteSpace(c.Text)) return ActResult.Failed("Nobody speaks.");
            using (_repo.ActAs(c.Target)) _repo.AppendTurn(c.Npc, _repo.Say(false, c.Text));
            string name = NameOf(c.Npc);
            _repo.RecordEvent(GameplayAgentService.DialogueEvent, $"{name} came to {NameOf(c.Target)} and said: \"{c.Text}\"", c.Npc, c.Target,
                explicitWitnesses: c.Witnesses);
            Notice(c.Npc, c.Target, WorldNotice.Said, c.Text, $"[{name}] {c.Text}", addresses: true);
            return new ActResult { Ok = true };
        }

        private ActResult NpcChat(PlayerCommand c)
        {
            List<string> lines = c.Lines ?? new List<string>();
            if (!IsNpc(c.Npc) || !IsNpc(c.Target) || lines.Count == 0) return ActResult.Failed("Nobody speaks.");
            string name = NameOf(c.Npc), other = NameOf(c.Target);
            List<string> said = lines.Select((line, i) => $"[{(i % 2 == 0 ? name : other)}] {line}").ToList();
            _repo.RecordEvent(GameplayAgentService.DialogueEvent, $"{name} talked with {other}: \"{lines[0]}\" \"{(lines.Count > 1 ? lines[1] : "")}\"",
                c.Npc, c.Target, c.Witnesses != null && c.Witnesses.Any(_repo.IsPlayer), c.Witnesses, string.Join(" ", said));
            for (int i = 0; i < lines.Count; i++)
                Notice(i % 2 == 0 ? c.Npc : c.Target, i % 2 == 0 ? c.Target : c.Npc, i < 2 ? WorldNotice.Said : WorldNotice.News, lines[i], said[i]);
            return new ActResult { Ok = true };
        }

        // ---------------- With the language model ----------------

        private async Task<ActResult> TalkAsync(string player, PlayerCommand c, PlayerAgents agents, CancellationToken token)
        {
            if (!IsNpc(c.Target)) return ActResult.Failed("Nobody is there.");
            string reply;
            List<string> effects;
            await agents.Turn.WaitAsync(token);
            try { (reply, effects) = await agents.Story.ConverseWithNpcAsync(_repo, c.Target, c.Text, null, token); }
            finally { agents.Turn.Release(); }
            string name = NameOf(player), npc = NameOf(c.Target);
            Notice(player, c.Target, WorldNotice.Said, c.Text, $"[{name} to {npc}] {c.Text}", knownTo: player);
            Notice(c.Target, player, WorldNotice.Said, reply, $"[{npc} to {name}] {reply}", knownTo: player);
            return new ActResult { Ok = true, Message = reply, Effects = effects };
        }

        private async Task<ActResult> ActAsync(string player, PlayerCommand c, PlayerAgents agents, CancellationToken token)
        {
            string narration;
            List<string> effects;
            await agents.Turn.WaitAsync(token);
            try { (narration, effects) = await agents.Story.ResolveFreeformPlayerIntentAsync(_repo, c.Text, null, token); }
            finally { agents.Turn.Release(); }
            Notice(player, "", WorldNotice.News, line: $"[{NameOf(player)}] {c.Text} — {narration}", knownTo: player);
            return new ActResult { Ok = true, Message = narration, Effects = effects };
        }

        private async Task<ActResult> ActAsGodAsync(PlayerCommand c, PlayerAgents agents, CancellationToken token)
        {
            string place = _repo.CurrentRegionId;
            Vec3Data at = _repo.Player.Position;
            string reply;
            List<string> mutations;
            await agents.Turn.WaitAsync(token);
            try { (reply, mutations) = await agents.God.ExecuteGodCommandAsync(_repo, c.Text, null, token); }
            finally { agents.Turn.Release(); }
            await ArtDirector.EnsureAsync(agents.Client, _repo.Campaign, token); // The command may have changed the world.
            var result = new ActResult { Ok = true, Message = reply, Effects = mutations };
            if (ReferenceEquals(at, _repo.Player.Position) && place == _repo.CurrentRegionId) return result;
            result.MovedToPlace = _repo.CurrentRegionId; // A new position object: the rules put the player there.
            result.MovedTo = _repo.Player.Position;
            return result;
        }

        // ---------------- What follows ----------------

        private void AfterAct(string player, PlayerCommand command, PlayerAgents agents, CancellationToken token)
        {
            switch (command.Kind)
            {
                case CommandKind.NpcBlow: // Every blow of a fight: only what changed for those who fight.
                case CommandKind.NpcSays:
                case CommandKind.Say:
                    _repo.SaveLife();
                    return;
                case CommandKind.NpcActs:
                case CommandKind.NpcChat:
                case CommandKind.WantPlace:
                    return;
            }
            if (!string.IsNullOrEmpty(_repo.SaveFolder)) _repo.SaveToDisk();
            switch (command.Kind)
            {
                case CommandKind.Arrange:
                case CommandKind.Rest:
                case CommandKind.SpendPoint:
                case CommandKind.Study:
                case CommandKind.EnterPlace:
                case CommandKind.God:
                    return;
            }
            string partner = command.Kind == CommandKind.Talk ? command.Target : command.Kind == CommandKind.Act ? ConversationRecord.NarratorId : null;
            if (agents != null) _ = GoOnAsync(player, partner, agents, token);
        }

        /// <summary>The world's own turn after what a player did, and the short versions of the talk. Nobody waits for it.</summary>
        private async Task GoOnAsync(string player, string partner, PlayerAgents agents, CancellationToken token)
        {
            try
            {
                string beat;
                await _worldTurn.WaitAsync(token);
                try { beat = await agents.World.RunDirectorBeatIfDueAsync(_repo, token); }
                finally { _worldTurn.Release(); }
                if (!string.IsNullOrEmpty(beat)) Raise(new WorldNotice { Line = "[World Consequence] " + beat, Words = beat });
                if (partner != null && agents.Summaries != null) await agents.Summaries.UpdateAsync(_repo, partner, token);
            }
            catch (OperationCanceledException) { }
            catch (Exception error) { Debug.LogWarning($"No turn of the world after {player}: {error.Message}"); } // It comes the next time.
        }

        private void TellKnockouts()
        {
            List<string> down = null;
            lock (_repo.SyncRoot)
                foreach (CharacterRecord somebody in _repo.Characters.Values)
                {
                    if (somebody.Kind != EntityKind.Player) continue;
                    int count = _repo.KnockoutsOf(somebody.Id);
                    _knockoutsTold.TryGetValue(somebody.Id, out int told);
                    if (count == told) continue;
                    _knockoutsTold[somebody.Id] = count;
                    (down ??= new List<string>()).Add(somebody.Id);
                }
            if (down == null) return;
            foreach (string id in down) Raise(new WorldNotice { KnockedOut = id, Target = id });
        }

        /// <summary>Who shows it is the player of this PC, whoever acts right now.</summary>
        private void Raise(WorldNotice notice)
        {
            using (_repo.ActAs(null)) Noticed?.Invoke(notice);
        }

        private void Notice(string actor, string target, string act, string words = "", string line = "", string knownTo = "", bool addresses = false)
        {
            string place;
            lock (_repo.SyncRoot) place = _repo.Characters.TryGetValue(actor ?? "", out CharacterRecord somebody) ? somebody.RegionId : "";
            Raise(new WorldNotice
            {
                Place = place, Actor = actor ?? "", Target = target ?? "", Act = act, Words = words ?? "", Line = line, KnownTo = knownTo, Addresses = addresses
            });
        }

        private string NameOf(string id)
        {
            lock (_repo.SyncRoot) return _repo.Characters.TryGetValue(id ?? "", out CharacterRecord somebody) ? somebody.Name : "";
        }
    }
}
