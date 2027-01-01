using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// Two real games in one world, each with an orchestrator of its own (--multiplayer-smoke host|friend). Both get the
    /// same --multiplayer-smoke-output folder and find each other through the invitation the host writes there.
    /// The host loads --multiplayer-smoke-load (give it a copy of a save). With --multiplayer-smoke-talk the friend also
    /// talks to somebody, which needs the language model.
    /// </summary>
    public sealed class MultiplayerSmokeDriver : MonoBehaviour
    {
        private const float StepSeconds = 90f;

        private readonly JArray _steps = new JArray();
        private EchoCradleGameController _game;
        private string _out, _role;
        private bool _ok;

        private WorldRepository World => _game.Repository;

        private IEnumerator Start()
        {
            _game = GetComponent<EchoCradleGameController>();
            string[] args = Environment.GetCommandLineArgs();
            _role = Arg(args, "--multiplayer-smoke");
            _out = Path.GetFullPath(Arg(args, "--multiplayer-smoke-output") ?? throw new ArgumentException("--multiplayer-smoke-output is missing"));
            Directory.CreateDirectory(_out);
            Debug.Log("MULTIPLAYER_SMOKE_START " + _role);
            yield return Until("service_ready", () => _game.CompanionReady, 300f);
            if (_ok) yield return _role == "host" ? Host(args) : Friend(args);
            bool success = _steps.All(s => (bool)s["ok"]);
            File.WriteAllText(Path.Combine(_out, _role + "-result.json"),
                new JObject { ["success"] = success, ["steps"] = _steps, ["feed"] = new JArray(_game.FeedLines) }.ToString(Formatting.Indented));
            Debug.Log((success ? "MULTIPLAYER_SMOKE_PASSED " : "MULTIPLAYER_SMOKE_FAILED ") + _role);
            Tell(_role + "-finished", "");
            if (Array.IndexOf(args, "--quit-after-smoke") >= 0) Application.Quit();
        }

        private IEnumerator Host(string[] args)
        {
            _ = _game.LoadSavedWorldAsync(Arg(args, "--multiplayer-smoke-load"));
            yield return Until("world_shown", () => _game.Phase == GamePhase.Exploring, 900f);
            if (!_ok) yield break;
            int port = int.TryParse(Arg(args, "--multiplayer-smoke-port"), out int given) ? given : EchoCradleGameController.DefaultMultiplayerPort;
            Task<string> open = _game.OpenToFriendsAsync(port);
            yield return Until("opened", () => open.IsCompleted, StepSeconds);
            Note("open_without_error", open.IsCompleted && !open.IsFaulted && open.Result == "", open.IsFaulted ? open.Exception.ToString() : open.IsCompleted ? open.Result : "");
            if (!_game.IsHosting) yield break;
            Tell("invitation", _game.Invitation);

            yield return Until("friend_came", () => _game.FriendCount == 1, 900f);
            if (!_ok) yield break;
            string friend = World.PlayersHere().First(p => p.Id != World.PlayerId).Id;
            yield return Until("friend_shown", () => Seen(friend) != null, 900f);
            yield return Shot("friend");
            _game.ShowFriendsForTest();
            yield return Shot("panel");
            _game.ShowFriendsForTest();
            _game.NpcsAreActive = true;
            yield return WalkAndWatch(friend);
            if (!_ok) yield break;
            yield return Until("friend_says", () => _game.FeedLines.Any(l => l.Contains("Hello host")), StepSeconds);
            yield return Until("friend_finished", () => Told("friend-acted"), 900f);
            string taken = Told("friend-took") ? Heard("friend-took") : "";
            if (taken.Length > 0) Note("item_belongs_to_friend", World.Items[taken].OwnerEntityId == friend, taken);
            yield return Until("friend_left", () => _game.FriendCount == 0 && Seen(friend) == null, StepSeconds);
            Note("friend_is_kept", World.Characters.ContainsKey(friend) && World.IsAway(World.Characters[friend]), friend);
        }

        private IEnumerator Friend(string[] args)
        {
            _game.ShowFriendsForTest();
            yield return Shot("menu");
            yield return Until("invited", () => Told("invitation"), 900f);
            if (!_ok) yield break;
            string invitation = Heard("invitation");
            Task<string> join = _game.JoinFriendAsync("127.0.0.1" + invitation.Substring(invitation.LastIndexOf(':')), "Mira", "Wandering herbalist");
            yield return Until("joined", () => join.IsCompleted, 1200f);
            Note("joined_without_error", join.IsCompleted && !join.IsFaulted && join.Result == "", join.IsFaulted ? join.Exception.ToString() : join.IsCompleted ? join.Result : "");
            if (_game.Phase != GamePhase.Exploring) yield break;
            string me = World.PlayerId, host = World.PlayersHere().First(p => p.Id != me).Id;
            Note("own_character", World.IsCopy && World.Player.Name == "Mira", me);
            yield return Until("host_shown", () => Seen(host) != null, StepSeconds);
            yield return Shot("host");
            _game.NpcsAreActive = true;
            yield return WalkAndWatch(host);
            if (!_ok || _game.Phase != GamePhase.Exploring) yield break;

            _game.TriggerPrimaryInteraction(Seen(host));
            Task said = _game.SubmitInterviewOrChatAsync("Hello host, here I am.");
            yield return Until("said", () => said.IsCompleted, StepSeconds);
            _game.EndConversation();

            ItemRecord item = World.Items.Values.FirstOrDefault(i => string.IsNullOrEmpty(i.OwnerEntityId) && i.RegionId == World.CurrentRegionId && Seen(i.Id) != null);
            if (item != null)
            {
                _game.PlacePlayerBeside(Seen(item.Id));
                yield return new WaitForSeconds(0.5f); // The host has to know where this player stands.
                _game.TriggerPrimaryInteraction(Seen(item.Id));
                yield return Until("picked_up", () => World.Items[item.Id].OwnerEntityId == me, StepSeconds);
                if (_ok) Tell("friend-took", item.Id);
            }
            if (Array.IndexOf(args, "--multiplayer-smoke-talk") >= 0)
            {
                CharacterRecord npc = World.Characters.Values.FirstOrDefault(c => c.Kind == EntityKind.Npc && !c.IsHostile && Seen(c.Id) != null);
                Note("somebody_to_talk_to", npc != null, npc?.Name ?? "");
                if (npc != null)
                {
                    _game.PlacePlayerBeside(Seen(npc.Id));
                    Task talk = _game.TalkToNpcForTestAsync(npc.Id, "Good day! Do you know my name, and who else is here?");
                    yield return Until("npc_answers", () => talk.IsCompleted, 300f);
                    Note("npc_answer", _game.NarratorBanner.StartsWith(npc.Name), _game.NarratorBanner);
                    yield return Shot("talk");
                }
            }
            Tell("friend-acted", "");
            yield return new WaitForSeconds(2f);
            _game.ReturnToMainMenu();
            yield return Until("back_in_menu", () => _game.Phase == GamePhase.MainMenu && !_game.IsFriend, 10f);
        }

        /// <summary>Walks a few metres and back, and looks whether the other one is seen moving as well.</summary>
        private IEnumerator WalkAndWatch(string other)
        {
            Tell(_role + "-walks", "");
            yield return Until("both_walk", () => Told("host-walks") && Told("friend-walks"), StepSeconds);
            if (!_ok || _game.Phase != GamePhase.Exploring) yield break;
            Vector3 start = _game.PlayerPosition, seenAt = Seen(other) != null ? Seen(other).transform.position : Vector3.zero;
            float farthest = 0f;
            // The two games start walking at different times: both walk until the other one was seen, and a round more.
            float from = Time.realtimeSinceStartup;
            for (float t = 0f; t < 6f || farthest < 1.5f && Time.realtimeSinceStartup - from < 30f; t += Time.deltaTime)
            {
                _game.PlacePlayerForTest(start + new Vector3(Mathf.Abs(Mathf.Sin(t * Mathf.PI / 6f)) * 3f, 0f, 0f));
                if (Seen(other) != null) farthest = Mathf.Max(farthest, Vector3.Distance(Seen(other).transform.position, seenAt));
                yield return null;
            }
            Note("other_seen_walking", farthest > 1.5f && farthest < 5f, farthest.ToString("0.00") + " m");
        }

        private WorldObjectView Seen(string id) => _game.SpawnedViews.TryGetValue(id, out WorldObjectView view) && view != null ? view : null;

        private IEnumerator Until(string step, Func<bool> done, float seconds)
        {
            float from = Time.realtimeSinceStartup;
            while (!done() && Time.realtimeSinceStartup - from < seconds) yield return null;
            _ok = done();
            Note(step, _ok, (Time.realtimeSinceStartup - from).ToString("0.0") + " s, " + _game.Phase);
        }

        private void Note(string step, bool ok, string detail)
        {
            _steps.Add(new JObject { ["step"] = step, ["ok"] = ok, ["detail"] = detail });
            Debug.Log($"MULTIPLAYER_SMOKE {_role} {step} ok={ok} {detail}");
        }

        private IEnumerator Shot(string name)
        {
            yield return new WaitForSeconds(0.5f);
            ScreenCapture.CaptureScreenshot(Path.Combine(_out, $"{_role}-{name}.png"));
            yield return null;
        }

        private void Tell(string what, string text)
        {
            string path = Path.Combine(_out, what + ".txt");
            File.WriteAllText(path + ".part", text);
            File.Delete(path);
            File.Move(path + ".part", path);
        }

        private bool Told(string what) => File.Exists(Path.Combine(_out, what + ".txt"));
        private string Heard(string what) => File.ReadAllText(Path.Combine(_out, what + ".txt"));

        private static string Arg(string[] args, string key)
        {
            int at = Array.IndexOf(args, key);
            return at >= 0 && at + 1 < args.Length ? args[at + 1] : null;
        }
    }
}
