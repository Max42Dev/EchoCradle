using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using EchoCradle.Orchestration;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// Playing with friends. The host's game owns the world; a friend's game shows a copy of it. What a player does is
    /// a <see cref="PlayerCommand"/>, carried out here when alone or as the host, and by the host for a friend.
    /// </summary>
    public sealed partial class EchoCradleGameController
    {
        public const int DefaultMultiplayerPort = 5020;
        /// <summary>Raise it when the games say something new to each other: both sides need the same.</summary>
        private const int TalkVersion = 1;

        private HostSession _host;
        private FriendSession _friend;
        private MultiplayerState _line;
        private WorldActions _actions;
        private WorldRepository _actionsOf;
        private PlayerAgents _agents;
        private string _sessionEnded = "";
        private bool _opening;
        private int _commandsUnderWay;
        private int _joinPercent = -1;
        /// <summary>Squares whose closed border a friend ran into.</summary>
        private readonly Dictionary<string, (int x, int y)> _friendsWant = new Dictionary<string, (int x, int y)>(StringComparer.OrdinalIgnoreCase);

        public bool IsHosting => _host != null;
        public bool IsFriend => _friend != null;
        public int FriendCount => _host?.FriendCount ?? 0;
        private bool PlaysWithOthers => _friend != null || _host != null;
        /// <summary>What friends type in to join in the home network; empty while not hosting.</summary>
        public string Invitation => _host != null && _line != null ? _line.Invitation(_line.HomeAddress.Length > 0 ? _line.HomeAddress : "127.0.0.1") : "";

        private static string GameVersion => Application.version + "-" + TalkVersion;

        // ---------------- Doing things ----------------

        private WorldActions Actions
        {
            get
            {
                if (_actionsOf == _repo) return _actions;
                var actions = new WorldActions(_repo);
                actions.Noticed += notice => { if (_actions == actions) ShowNotice(notice); };
                actions.PlaceWanted += (player, x, y) => { if (_actions == actions) _friendsWant[player] = (x, y); };
                (_actions, _actionsOf) = (actions, _repo);
                return actions;
            }
        }

        /// <summary>Alone and as the host everything that needs no language model is done when this returns.</summary>
        private async Task<ActResult> DoAsync(PlayerCommand command)
        {
            if (_friend == null) return await Actions.DoAsync(_repo.PlayerId, command, _agents, _appCts.Token);
            _commandsUnderWay++;
            try { return await _friend.DoAsync(command); }
            finally { _commandsUnderWay--; }
        }

        /// <summary>A friend waits for the host's answer to what was done last.</summary>
        private bool WaitsForHost => _commandsUnderWay > 0;

        /// <summary>Does it and tells the player what came of it.</summary>
        private async Task<ActResult> DoAndTellAsync(PlayerCommand command, string prefix = "", bool quietSuccess = false)
        {
            WorldRepository repo = _repo;
            ActResult result = await DoAsync(command);
            if (_repo != repo || quietSuccess && result.Ok) return result;
            AppendFeed(prefix + result.Message);
            if (prefix.Length == 0) _narratorBanner = result.Message;
            return result;
        }

        private async Task SayToFriendAsync(string playerId, string words)
        {
            WorldRepository repo = _repo;
            string me = repo.PlayerId;
            ActResult result = await DoAsync(new PlayerCommand { Kind = CommandKind.Say, Target = playerId, Text = words, Witnesses = Witnesses(me, playerId) });
            if (_repo != repo) return;
            AppendFeed(result.Message);
            if (!result.Ok && _chatInput.Length == 0) _chatInput = words;
        }

        /// <summary>The rules, or a god, put the player somewhere.</summary>
        private void MovePlayerTo(string place, Vec3Data at)
        {
            if (at == null || _repo.Player == null) return;
            if (_friend != null) _repo.MovePlayer(place, new Vec3Data(at.X, 0f, at.Z));
            if (_playerObject == null || !string.Equals(place, _renderedRegionId, StringComparison.OrdinalIgnoreCase)) return;
            _playerObject.transform.position = new Vector3(at.X, _groundY, at.Z);
            StandOnGround();
        }

        // ---------------- What others see and hear ----------------

        private void ShowNotice(WorldNotice n)
        {
            if (_repo == null || _phase != GamePhase.Exploring) return;
            string me = _repo.PlayerId;
            if (n.KnockedOut.Length > 0)
            {
                if (_repo.IsCopy && n.KnockedOut == me) _repo.CountKnockout(me); // The rules ran at the host.
                Spare(n.KnockedOut, Time.time);
                return;
            }
            bool known = n.KnownTo == me, atMe = n.Target == me;
            bool here = n.Place.Length > 0 && string.Equals(n.Place, _repo.CurrentRegionId, StringComparison.OrdinalIgnoreCase);
            bool seen = here && _spawnedViews.TryGetValue(n.Actor, out WorldObjectView actor) && actor != null && NearPlayer(actor.transform.position);
            if (here && n.Act != WorldNotice.News && NpcsAreActive && _npcWords != null)
            {
                RememberTalk(n);
                NoteAct(n.Actor, n.Target, n.Act, n.Words);
            }
            if (here && n.IsBlow && n.Actor != me)
            {
                _npcs.Find(a => a.Id == n.Actor)?.Motion?.Trigger(CharacterMotion.Attack);
                if (seen || atMe) PlaySfx(_sfxCombat);
                if (atMe)
                {
                    _narratorBanner = n.Line;
                    if (n.Act != WorldNotice.Missed) _playerSquash.Push(-0.8f);
                }
            }
            if (n.Act == WorldNotice.Greet && seen) AppendFeed($"[{NameOf(n.Actor)}] greets {(atMe ? "you" : NameOf(n.Target))}.");
            if (known) return;
            if (n.Line.Length > 0 && (n.Place.Length == 0 || atMe || seen)) AppendFeed(n.Line);
            if (n.Actor.Length == 0 && n.Place.Length == 0 && n.Words.Length > 0) _narratorBanner = n.Words; // The world itself.
            if (!n.Addresses || !atMe) return;
            _activeNpcConversationId = n.Actor;
            _lastInteractiveAt = Time.realtimeSinceStartup;
            _narratorBanner = $"{NameOf(n.Actor)}: {n.Words}";
            if (_voiceEnabled) _ = SpeakTextAsync(n.Words);
            Debug.Log($"NPC_SPEAKS id={n.Actor} text=\"{n.Words}\"");
        }

        private void OnFriendCame(string id) => AppendFeed($"[Friends] {NameOf(id)} joined the game.");

        private void OnFriendLeft(string id)
        {
            _friendsWant.Remove(id);
            AppendFeed($"[Friends] {NameOf(id)} left the game.");
            if (_activeNpcConversationId == id) _activeNpcConversationId = "";
        }

        // ---------------- Host ----------------

        /// <summary>Opens the world of this game to friends. Returns "" or what is wrong.</summary>
        public async Task<string> OpenToFriendsAsync(int port)
        {
            if (_repo == null || _phase != GamePhase.Exploring || PlaysWithOthers || _opening) return "Not possible now.";
            OrchestratorClient client = _owner?.Client;
            if (client == null) return NoAnswerException.NotRunning().Message;
            WorldRepository repo = _repo;
            _opening = true;
            NetcodeLink link = null;
            try
            {
                await LeaveLineAsync(client); // Left over from a game that did not end well.
                int gamePort = FreePort();
                link = NetcodeLink.Host((ushort)gamePort);
                MultiplayerState line = await client.HostAsync(port, gamePort, _appCts.Token);
                if (_repo != repo || _phase == GamePhase.MainMenu)
                {
                    await LeaveLineAsync(client);
                    return "";
                }
                _line = line;
                _host = new HostSession(repo, Actions, link, new HostModels(repo, _sceneAssets), NewAgentsAsync, GameVersion, _sceneAssets.CanAnimate);
                link = null;
                _host.Came += OnFriendCame;
                _host.Left += OnFriendLeft;
                _host.Moved += TakeMotionOfFriend;
                Debug.Log("MULTIPLAYER_HOST port=" + line.Port);
                return "";
            }
            catch (OperationCanceledException) when (_appCts.IsCancellationRequested) { return ""; }
            catch (Exception error)
            {
                Debug.LogWarning("MULTIPLAYER not opened: " + error);
                return WhatIsWrong(error);
            }
            finally
            {
                link?.Dispose();
                _opening = false;
            }
        }

        private async Task<PlayerAgents> NewAgentsAsync()
        {
            OrchestratorClient client = _owner?.Client;
            return new PlayerAgents(client == null ? null : await client.AnotherAsync(_appCts.Token));
        }

        private static int FreePort()
        {
            var finder = new TcpListener(IPAddress.Loopback, 0);
            finder.Start();
            try { return ((IPEndPoint)finder.LocalEndpoint).Port; }
            finally { finder.Stop(); }
        }

        // ---------------- Friend ----------------

        /// <summary>Joins the game of a friend. Returns "" or what is wrong.</summary>
        public async Task<string> JoinFriendAsync(string invitation, string playerName, string concept)
        {
            if (_phase != GamePhase.MainMenu || _busy || PlaysWithOthers) return "Not possible now.";
            invitation = (invitation ?? "").Trim();
            if (invitation.Length == 0) return "Type in the invitation the host gave you.";
            if (string.IsNullOrWhiteSpace(playerName)) return "Choose a name.";
            _phase = GamePhase.GeneratingWorld;
            _busy = true;
            _joinPercent = -1;
            ClosePlaces();
            FriendSession session = null;
            try
            {
                _busyMessage = "Starting the local AI service…";
                if (_companionBootstrapTask != null && !_companionBootstrapTask.IsCompleted) await _companionBootstrapTask;
                OrchestratorClient client = _owner?.Client ?? throw NoAnswerException.NotRunning();
                _busyMessage = "Connecting to the host…";
                await LeaveLineAsync(client);
                _line = await client.JoinAsync(invitation, playerName.Trim(), _appCts.Token);
                NetcodeLink link = NetcodeLink.Join((ushort)_line.GamePort);
                session = new FriendSession(link, new JoinRequest { Name = playerName.Trim(), Concept = concept ?? "", Version = GameVersion },
                    world => Path.Combine(Application.persistentDataPath, "FriendWorlds", SaveFiles.FileName(world)));
                _friend = session;
                _sessionEnded = "";
                session.Ended += why => _sessionEnded = why; // Seen to in the next frame: not in the middle of a message.
                session.Noticed += ShowNotice;
                session.Moved += TakeMotionOfHost;
                session.Came += OnFriendCame;
                session.Left += OnFriendLeft;
                WorldRepository repo = await session.Joined;
                if (_friend != session) return "";
                repo.MovedHere = id => _npcs.Exists(n => !n.IsPuppet && string.Equals(n.Id, id, StringComparison.OrdinalIgnoreCase));
                _sceneAssets.UseHost(new HostModelGenerator(session, () => _phase == GamePhase.PreparingRegion), session.Welcome.Animated);
                _repo = repo;
                _busy = false;
                if (!await EnterExplorationFromRepoAsync("Joining " + session.Welcome.HostName)) return "";
                session.Ready();
                Debug.Log("MULTIPLAYER_JOINED as=" + repo.PlayerId);
                return "";
            }
            catch (OperationCanceledException) when (_appCts.IsCancellationRequested) { return ""; }
            catch (Exception error)
            {
                Debug.LogWarning("MULTIPLAYER not joined: " + error);
                if (session != null && _friend != session) return ""; // Left meanwhile.
                LeaveMultiplayer();
                _phase = GamePhase.MainMenu;
                return WhatIsWrong(error);
            }
            finally
            {
                _busy = false;
                _busyMessage = "";
            }
        }

        private static string WhatIsWrong(Exception error)
        {
            if (!(error is OrchestratorException known)) return error is NoAnswerException || error is IOException ? error.Message : "It did not work: " + error.Message;
            switch (known.Code)
            {
                case "WRONG_CODE": return "The code in the invitation is wrong. Ask the host for the current one.";
                case "GAME_FULL": return "The game is full.";
                case "HOST_UNREACHABLE": return "The host's PC does not answer. Is the address right, the port open in the host's router and allowed by the firewall?";
                case "INVALID_INVITATION": return "This is no invitation. It looks like 203.0.113.7:5020#CODE.";
                case "PORT_IN_USE": return "Another program uses this port. Choose another one.";
                default: return "The AI service said: " + known.Code;
            }
        }

        // ---------------- Both ----------------

        /// <summary>Call every frame, in every phase: the others go on while this player sees a loading screen.</summary>
        private void PumpMultiplayer()
        {
            if (!PlaysWithOthers) return;
            _host?.Pump(Time.unscaledTime);
            if (_friend == null) return;
            _friend.Pump();
            if (_sessionEnded.Length > 0)
            {
                string why = _sessionEnded;
                _sessionEnded = "";
                if (_repo == null || !_repo.IsCopy) return; // Still joining: that says it itself.
                ReturnToMainMenu(why);
                return;
            }
            if (_friend.Joined.IsCompleted) return;
            int percent = _friend.Welcome == null ? -1 : (int)(_friend.Progress * 100f);
            if (percent == _joinPercent) return;
            _joinPercent = percent;
            _busyMessage = $"Getting the world of {_friend.Welcome.HostName}: {percent} %";
        }

        /// <summary>The own part of the game with others is over. The host's friends are told by their lost connection.</summary>
        private void LeaveMultiplayer()
        {
            if (!PlaysWithOthers && _line == null) return;
            bool wasFriend = _friend != null;
            _host?.Dispose();
            _friend?.Dispose();
            _host = null;
            _friend = null;
            _line = null;
            _sessionEnded = "";
            _friendsWant.Clear();
            _guided.Clear();
            _sceneAssets.UseHost(null, false);
            if (wasFriend) _repo = null; // The copy is worth nothing without its host.
            if (_owner?.Client != null) _ = LeaveLineAsync(_owner.Client);
        }

        private static async Task LeaveLineAsync(OrchestratorClient client)
        {
            try { await client.LeaveAsync(); }
            catch (Exception error) { Debug.LogWarning("MULTIPLAYER line not closed: " + error.Message); }
        }
    }
}
