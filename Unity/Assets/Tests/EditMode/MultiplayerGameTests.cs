using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EchoCradle.Rpg;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace EchoCradle.Tests
{
    /// <summary>Two and three games in one world, without a network and without models.</summary>
    public sealed class MultiplayerGameTests
    {
        private sealed class NoModels : IModelSource
        {
            public Func<string, ModelWish, Action<ModelOffer>, Task> Find = (player, wish, found) => Task.CompletedTask;
            public Func<string, string> Path = sha => null;
            public Task FindAsync(string playerId, ModelWish wish, Action<ModelOffer> found, CancellationToken token) => Find(playerId, wish, found);
            public string FileOf(string sha256) => Path(sha256);
        }

        private string _folder;
        private WorldRepository _world;
        private WorldActions _actions;
        private MemoryLink _line;
        private HostSession _host;
        private NoModels _models;
        private readonly List<FriendSession> _friends = new List<FriendSession>();
        private Func<IAgentModel> _model;
        private IAgentModel _background;
        private float _time;

        [SetUp]
        public void SetUp()
        {
            _folder = Path.Combine(Path.GetTempPath(), "echocradle-friends-" + Guid.NewGuid().ToString("N"));
            _model = () => new ScriptedModel("Good day.");
            _background = new ScriptedModel("");
        }

        [TearDown]
        public void TearDown()
        {
            foreach (FriendSession friend in _friends) friend.Dispose();
            _friends.Clear();
            _host?.Dispose();
            _host = null;
            if (Directory.Exists(_folder)) Directory.Delete(_folder, true);
        }

        private void Play(Func<Task> test) => OneThread.Run(async () =>
        {
            _world = await new WorldGenerationCoordinator(null).BuildCampaignWorldAsync("Max", "Clockwork Fen", "Echo", "Tinkerer", "grounded", 7u, Path.Combine(_folder, "host"));
            _world.SaveToDisk();
            _actions = new WorldActions(_world);
            _line = new MemoryLink();
            _models = new NoModels();
            _host = new HostSession(_world, _actions, _line, _models, () => Task.FromResult(new PlayerAgents(_model(), _background, null)), "1.0", false);
            await test();
        }, Frame);

        private void Frame()
        {
            _line?.Deliver();
            _host?.Pump(_time += 0.02f);
            foreach (FriendSession friend in _friends) friend.Pump();
        }

        private FriendSession Knock(string name, string version = "1.0")
        {
            var friend = new FriendSession(_line.Connect(), new JoinRequest { Name = name, Version = version, Concept = "a wandering cook" },
                world => Path.Combine(_folder, name));
            _friends.Add(friend);
            return friend;
        }

        private async Task<(FriendSession, WorldRepository)> Join(string name)
        {
            FriendSession friend = Knock(name);
            WorldRepository copy = await friend.Joined;
            friend.Ready();
            await OneThread.Until(() => copy.Friends.Contains(copy.LocalPlayerId), name + " is in the world");
            return (friend, copy);
        }

        private static string All(WorldRepository repo)
        {
            lock (repo.SyncRoot)
                return JsonConvert.SerializeObject(new object[]
                {
                    repo.Regions.Values.OrderBy(r => r.Id), repo.Characters.Values.OrderBy(c => c.Id), repo.Items.Values.OrderBy(i => i.Id),
                    repo.Situations.Values.OrderBy(s => s.Id), repo.Events, repo.Knowledge.Values.OrderBy(k => k.CharacterId),
                    repo.Conversations.Values.Where(c => c.Turns.Count > 0).OrderBy(c => c.Id), repo.Atlas, repo.Manifest
                });
        }

        private CharacterRecord Npc => _world.Characters.Values.First(c => c.Kind == EntityKind.Npc);

        [Test]
        public void AFriend_GetsTheWholeWorld_AndAnOwnCharacter() => Play(async () =>
        {
            (FriendSession friend, WorldRepository copy) = await Join("Anna");
            await OneThread.Until(() => copy.SceneVersion == _world.SceneVersion, "same scene");
            Assert.That(friend.Progress, Is.EqualTo(1f));
            Assert.That(All(copy), Is.EqualTo(All(_world)));
            CharacterRecord anna = _world.Characters["player.anna"];
            Assert.That(copy.PlayerId, Is.EqualTo(anna.Id));
            Assert.That(copy.Player.Role, Is.EqualTo("a wandering cook"));
            Assert.That(copy.CurrentRegionId, Is.EqualTo(_world.CurrentRegionId));
            Assert.That(anna.Progression.Attributes, Is.Not.Empty);
            Assert.That(_world.IsAway(anna), Is.False);
            Assert.That(WorldRepository.LoadFromDisk(Path.Combine(_folder, "host")).Characters, Does.ContainKey(anna.Id), "She is in the save.");
        });

        [Test]
        public void WhatAFriendDoes_ChangesTheWorldForEverybody() => Play(async () =>
        {
            (FriendSession annas, WorldRepository anna) = await Join("Anna");
            (_, WorldRepository bert) = await Join("Bert");
            string item;
            lock (_world.SyncRoot)
            {
                var thing = new ItemRecord { Id = "item.test", Name = "Tin cup", Description = "small", RegionId = _world.CurrentRegionId, Position = new Vec3Data() };
                _world.Items[item = thing.Id] = thing;
                _world.BumpSceneVersion();
            }
            await OneThread.Until(() => anna.Items.ContainsKey(item), "Anna sees the cup");

            ActResult result = await annas.DoAsync(new PlayerCommand { Kind = CommandKind.PickUp, Target = item });
            Assert.That(result.Ok, Is.True, result.Message);
            Assert.That(anna.Items[item].OwnerEntityId, Is.EqualTo("player.anna"), "Her copy has changed when the answer is there.");
            Assert.That(_world.Items[item].OwnerEntityId, Is.EqualTo("player.anna"));
            await OneThread.Until(() => bert.Items[item].OwnerEntityId == "player.anna", "Bert sees it too");

            result = await annas.DoAsync(new PlayerCommand { Kind = CommandKind.Give, Target = "player.bert", Ids = new List<string> { item } });
            Assert.That(result.Ok, Is.True, result.Message);
            await OneThread.Until(() => bert.Items[item].OwnerEntityId == "player.bert", "Bert has it");
            Assert.That((await annas.DoAsync(new PlayerCommand { Kind = CommandKind.PickUp, Target = "item.none" })).Ok, Is.False);
            Assert.That(All(anna), Is.EqualTo(All(_world)));
        });

        [Test]
        public void EverybodyTalksForThemselves_AndOthersHearIt() => Play(async () =>
        {
            (FriendSession annas, WorldRepository anna) = await Join("Anna");
            (FriendSession berts, _) = await Join("Bert");
            var heard = new List<WorldNotice>();
            berts.Noticed += heard.Add;
            ActResult result = await annas.DoAsync(new PlayerCommand { Kind = CommandKind.Talk, Target = Npc.Id, Text = "Hello there" });
            Assert.That((result.Ok, result.Message), Is.EqualTo((true, "Good day.")));
            Assert.That(_world.Conversations[Npc.Id + "@player.anna"].Turns.Select(t => t.Text), Is.EqualTo(new[] { "Hello there", "Good day." }));
            Assert.That(anna.Conversations[anna.TalkId(Npc.Id)].Turns.Count, Is.EqualTo(2), "In her copy already.");
            await OneThread.Until(() => heard.Count(n => n.Act == WorldNotice.Said) == 2, "Bert hears both");
            Assert.That(heard[0].Line, Is.EqualTo($"[Anna to {Npc.Name}] Hello there"));
            Assert.That(heard[0].KnownTo, Is.EqualTo("player.anna"));

            string shownTo = "";
            _actions.Noticed += n => shownTo = _world.PlayerId;
            await berts.DoAsync(new PlayerCommand { Kind = CommandKind.Say, Text = "Over here!" });
            Assert.That(shownTo, Is.EqualTo("player.main"), "On the host's screen the player is the host, also while Bert acts.");
            Assert.That(_world.Events.Last().Summary, Does.Contain("Over here!"));
        });

        [Test]
        public void ATalk_DoesNotWaitForTheWorldsOwnTurn() => Play(async () =>
        {
            using (var go = new System.Threading.ManualResetEventSlim())
            {
                var slow = new ScriptedModel(_ => { go.Wait(10000); return "The wind turns."; });
                _background = slow;
                (FriendSession annas, _) = await Join("Anna");
                for (int i = 0; i < 4; i++) await annas.DoAsync(new PlayerCommand { Kind = CommandKind.Say, Text = "Hello " + i });
                try
                {
                    Assert.That((await annas.DoAsync(new PlayerCommand { Kind = CommandKind.Talk, Target = Npc.Id, Text = "Hello" })).Ok, Is.True);
                    await OneThread.Until(() => slow.Calls == 1, "the world begins its turn");
                    Assert.That((await annas.DoAsync(new PlayerCommand { Kind = CommandKind.Talk, Target = Npc.Id, Text = "And now?" })).Ok, Is.True);
                    Assert.That(go.IsSet, Is.False, "The answer came while the world still thinks.");
                }
                finally { go.Set(); }
            }
        });

        [Test]
        public void WithoutAModel_AFriendIsToldSo() => Play(async () =>
        {
            _model = () => ScriptedModel.Missing;
            (FriendSession annas, _) = await Join("Anna");
            int events = _world.Events.Count;
            ActResult result = await annas.DoAsync(new PlayerCommand { Kind = CommandKind.Talk, Target = Npc.Id, Text = "Hello" });
            Assert.That((result.Ok, result.NoAnswer), Is.EqualTo((false, true)));
            Assert.That(result.Message, Does.StartWith("Model not found"));
            Assert.That(_world.Events.Count, Is.EqualTo(events));
        });

        [Test]
        public void TwoFriends_TalkAtTheSameTime() => Play(async () =>
        {
            int running = 0, most = 0;
            _model = () => new ScriptedModel(_ =>
            {
                lock (_folder) most = Math.Max(most, ++running);
                Thread.Sleep(150);
                lock (_folder) running--;
                return "Yes.";
            });
            (FriendSession annas, _) = await Join("Anna");
            (FriendSession berts, _) = await Join("Bert");
            await Task.WhenAll(annas.DoAsync(new PlayerCommand { Kind = CommandKind.Talk, Target = Npc.Id, Text = "A?" }),
                berts.DoAsync(new PlayerCommand { Kind = CommandKind.Talk, Target = Npc.Id, Text = "B?" }));
            Assert.That(most, Is.GreaterThanOrEqualTo(2));
        });

        [Test]
        public void Motion_ReachesEverybody_AndNobodyMovesSomebodyElse() => Play(async () =>
        {
            (FriendSession annas, WorldRepository anna) = await Join("Anna");
            (FriendSession berts, _) = await Join("Bert");
            string place = _world.CurrentRegionId;
            var seenByHost = new List<BodyMotion>();
            var seenByBert = new List<BodyMotion>();
            _host.Moved += (frame, from) => seenByHost.AddRange(frame.Bodies);
            berts.Moved += frame => seenByBert.AddRange(frame.Bodies);
            var motion = new MotionFrame();
            motion.Bodies.Add(new BodyMotion { Id = "player.anna", Place = place, X = 3f, Y = 1.5f, Z = -4f, Yaw = 90f, Gait = CharacterMotion.Gait.Running, Action = NpcAction.Talk, Target = Npc.Id, MayBeAddressed = true });
            motion.Bodies.Add(new BodyMotion { Id = "player.main", Place = place, X = 50f });
            motion.Bodies.Add(new BodyMotion { Id = Npc.Id, Place = place, X = 50f });
            annas.SendMotion(motion);
            await OneThread.Until(() => seenByBert.Count > 0, "Bert sees Anna move");
            Assert.That(seenByHost.Select(b => b.Id), Is.EqualTo(new[] { "player.anna" }), "The host is here and looks after the NPCs.");
            BodyMotion seen = seenByBert.Single();
            Assert.That((seen.X, seen.Z, seen.Yaw, seen.Gait, seen.Action, seen.Target, seen.MayBeAddressed),
                Is.EqualTo((3f, -4f, 90f, CharacterMotion.Gait.Running, NpcAction.Talk, Npc.Id, true)));
            Assert.That(_world.Characters["player.anna"].Position.X, Is.EqualTo(3f));
            Assert.That(_world.FloorOf("player.anna"), Is.EqualTo(1.5f));
            Assert.That(anna.KeeperOf(place), Is.EqualTo("player.main"));
        });

        [Test]
        public void AloneInAPlace_TheFriendLooksAfterIt() => Play(async () =>
        {
            (FriendSession annas, WorldRepository anna) = await Join("Anna");
            RegionRecord next = new RegionRecord { Id = "region.next", Name = "Next", PlaceX = _world.CurrentRegion.PlaceX + 1, PlaceY = _world.CurrentRegion.PlaceY, Unvisited = true };
            CharacterRecord npc = Npc;
            lock (_world.SyncRoot)
            {
                _world.Regions[next.Id] = next;
                _world.BumpSceneVersion();
            }
            await OneThread.Until(() => anna.Regions.ContainsKey(next.Id), "the new place");
            anna.MovePlayer(next.Id, new Vec3Data(-70f, 0f, 2f));
            ActResult result = await annas.DoAsync(new PlayerCommand
            {
                Kind = CommandKind.EnterPlace, Target = next.Id, At = new Vec3Data(-70f, 0f, 2f),
                Followers = new List<PlayerCommand.Follower> { new PlayerCommand.Follower { Id = npc.Id, At = new Vec3Data(-71f, 0f, 2f) } }
            });
            Assert.That(result.Ok, Is.True, result.Message);
            Assert.That(_world.Characters["player.anna"].RegionId, Is.EqualTo(next.Id));
            Assert.That(npc.RegionId, Is.EqualTo(next.Id));
            Assert.That(_world.CurrentRegionId, Is.Not.EqualTo(next.Id), "The host stays.");
            Assert.That(_world.KeeperOf(next.Id), Is.EqualTo("player.anna"));

            anna.MovedHere = id => id == npc.Id;
            var motion = new MotionFrame();
            motion.Bodies.Add(new BodyMotion { Id = npc.Id, Place = next.Id, X = 9f, Z = 9f });
            annas.SendMotion(motion);
            await OneThread.Until(() => npc.Position.X == 9f, "her PC moves the NPC");

            // What the host saves does not put back who is moved here.
            anna.Characters[npc.Id].Position = new Vec3Data(12f, 0f, 12f);
            npc.Mood = "proud";
            _world.BumpSceneVersion();
            await OneThread.Until(() => anna.Characters[npc.Id].Mood == "proud", "the mood arrives");
            Assert.That(anna.Characters[npc.Id].Position.X, Is.EqualTo(12f));
            Assert.That(anna.Player.Position.X, Is.EqualTo(-70f));
        });

        [Test]
        public void ABlowAgainstAFriend_FollowsTheSameRules_AndTellsTheKnockout() => Play(async () =>
        {
            (FriendSession annas, WorldRepository anna) = await Join("Anna");
            var heard = new List<WorldNotice>();
            annas.Noticed += heard.Add;
            for (int i = 0; i < 300 && _world.KnockoutsOf("player.anna") == 0; i++)
            {
                lock (_world.SyncRoot) foreach (ResourcePoolState pool in Npc.Progression.Resources.Values) pool.Current = pool.Maximum;
                await _actions.DoAsync("player.main", new PlayerCommand { Kind = CommandKind.NpcBlow, Npc = Npc.Id, Target = "player.anna" }, null, default);
            }
            Assert.That(_world.KnockoutsOf("player.anna"), Is.EqualTo(1));
            await OneThread.Until(() => heard.Any(n => n.KnockedOut == "player.anna"), "she is told");
            Assert.That(heard.Count(n => n.KnockedOut.Length > 0), Is.EqualTo(1));
            Assert.That(heard.Any(n => n.Act == WorldNotice.Down && n.Target == "player.anna" && n.Actor == Npc.Id));
        });

        [Test]
        public void WhoMayNotComeIn_IsToldWhy() => Play(async () =>
        {
            async Task<string> Refused(FriendSession friend)
            {
                try { await friend.Joined; }
                catch (IOException error) { return error.Message; }
                return "";
            }
            Assert.That(await Refused(Knock("Anna", "0.9")), Does.Contain("version 1.0"));
            Assert.That(await Refused(Knock("max")), Does.Contain("already has the name"));
            Assert.That(await Refused(Knock("  ")), Does.Contain("name"));
            await Join("Anna");
            Assert.That(await Refused(Knock("ANNA")), Does.Contain("already has the name"));
            Assert.That(_world.Characters.Values.Count(c => c.Kind == EntityKind.Player), Is.EqualTo(2));
        });

        [Test]
        public void WhoLeaves_IsGone_AndComesBackAsTheSameCharacter() => Play(async () =>
        {
            (FriendSession annas, _) = await Join("Anna");
            (_, WorldRepository bert) = await Join("Bert");
            await OneThread.Until(() => bert.Friends.Count == 2, "both are known");
            _world.Characters["player.anna"].Position = new Vec3Data(8f, 0f, 8f);
            annas.Dispose();
            _friends.Remove(annas);
            await OneThread.Until(() => bert.Friends.Count == 1, "Bert sees her go");
            Assert.That(_world.IsAway(_world.Characters["player.anna"]), Is.True);
            Assert.That(bert.IsAway(bert.Characters["player.anna"]), Is.True);
            (_, WorldRepository again) = await Join("Anna");
            Assert.That(again.Player.Position.X, Is.EqualTo(8f));
        });

        [Test]
        public void TheHostLeaves_TheFriendIsTold() => Play(async () =>
        {
            (FriendSession annas, _) = await Join("Anna");
            string why = "";
            annas.Ended += reason => why = reason;
            _host.Dispose();
            _host = null;
            await OneThread.Until(() => why.Length > 0, "the end");
            Assert.That(why, Does.Contain("The world is saved there"));
            Assert.That((await annas.DoAsync(new PlayerCommand { Kind = CommandKind.Rest })).NoAnswer, Is.True);
        });

        [Test]
        public void WhatChangesWhileSomebodyJoins_IsNotLost() => Play(async () =>
        {
            (_, WorldRepository anna) = await Join("Anna");
            FriendSession berts = Knock("Bert");
            for (int i = 0; i < 40 && !berts.Joined.IsCompleted; i++)
            {
                _world.RecordEvent("test", "event " + i, "player.main");
                Npc.Mood = "mood " + i;
                _world.SaveToDisk();
                await Task.Delay(1);
            }
            WorldRepository bert = await berts.Joined;
            _world.RecordEvent("test", "the last one", "player.main");
            _world.BumpSceneVersion();
            await OneThread.Until(() => bert.Events.Last().Summary == "the last one" && anna.Events.Last().Summary == "the last one", "the last event");
            Assert.That(All(bert), Is.EqualTo(All(_world)));
            Assert.That(All(anna), Is.EqualTo(All(_world)));
        });

        [Test]
        public void TheLand_IsNotBuiltAgain_WhenOnlyAThingOfThePlaceChanged() => Play(async () =>
        {
            (_, WorldRepository anna) = await Join("Anna");
            GridMap map = anna.CurrentRegion.Map;
            RegionRecord place = anna.CurrentRegion;
            _world.CurrentRegion.MovedThings.Add(new MovedThing { Index = 3, Name = "crate" });
            _world.BumpSceneVersion();
            await OneThread.Until(() => anna.CurrentRegion.MovedThings.Count == 1, "the moved crate");
            Assert.That(anna.CurrentRegion, Is.SameAs(place));
            Assert.That(anna.CurrentRegion.Map, Is.SameAs(map));
        });

        [Test]
        public void Models_ComeFromTheHost_InOnePiece() => Play(async () =>
        {
            (FriendSession annas, _) = await Join("Anna");
            var bytes = new byte[900_000];
            new Random(3).NextBytes(bytes);
            string sha = SceneAppearance.Sha256Hex(bytes), path = Path.Combine(_folder, "model.glb");
            File.WriteAllBytes(path, bytes);
            _models.Path = wanted => wanted == sha ? path : null;
            _models.Find = async (player, wish, found) =>
            {
                Assert.That(player, Is.EqualTo("player.anna"));
                await Task.Delay(30);
                found(new ModelOffer { Key = "ready", Model = sha });
            };
            Dictionary<string, Task<ModelOffer>> offers = annas.WishModels(new[] { "ready", "broken" }, urgent: true);
            Assert.That((await offers["ready"]).Model, Is.EqualTo(sha));
            Assert.That((await offers["broken"]).Error, Is.Not.Empty, "Never waits for ever.");
            Assert.That(await annas.FileAsync(sha), Is.EqualTo(bytes));
        });

        [Test]
        public void ALongFile_DoesNotHoldUpWhatIsUrgent() => Play(async () =>
        {
            (FriendSession annas, _) = await Join("Anna");
            var bytes = new byte[8_000_000];
            string sha = SceneAppearance.Sha256Hex(bytes), path = Path.Combine(_folder, "big.glb");
            File.WriteAllBytes(path, bytes);
            _models.Path = _ => path;
            Task<byte[]> file = annas.FileAsync(sha);
            await Task.Delay(20);
            Assert.That((await annas.DoAsync(new PlayerCommand { Kind = CommandKind.Say, Text = "Quick!" })).Ok, Is.True);
            Assert.That(file.IsCompleted, Is.False);
            Assert.That((await file).Length, Is.EqualTo(bytes.Length));
        });

        [Test]
        public void Prompts_NameThePlayerWhoIsMeant_AndCharactersRememberTheOthers() => Play(async () =>
        {
            (FriendSession annas, _) = await Join("Anna");
            string npc = Npc.Id;
            Assert.That((await annas.DoAsync(new PlayerCommand { Kind = CommandKind.Talk, Target = npc, Text = "I lost my red boots." })).Ok, Is.True);

            string Value(string name, string player)
            {
                using (_world.ActAs(player))
                    return new GameStore(_world).Values(PromptAudience.PlayerFacing, npc).TryGet(name, out string value) ? value : null;
            }
            Assert.That(Value("player.name", "player.anna"), Is.EqualTo("Anna"));
            Assert.That(Value("player.name", "player.main"), Is.EqualTo("Max"));
            Assert.That(Value("players.names", "player.main"), Does.Contain("Max").And.Contains("Anna").And.Contains(" and "));
            Assert.That(Value("players.others", "player.main"), Does.Contain("Anna").And.Not.Contains("Max"));
            Assert.That(Value("talks.others", "player.main"), Is.Null);
            Assert.That(Value("self.talks.others", "player.main"), Does.Contain("Anna: \"I lost my red boots.\""), "Max talks to somebody who knows it from Anna.");
            Assert.That(Value("self.talks.others", "player.anna"), Is.Empty, "Her own talk is in the conversation.");

            annas.Dispose();
            await OneThread.Until(() => _host.FriendCount == 0, "Anna left");
            Assert.That(Value("players.names", "player.main"), Is.EqualTo("Max"));
            Assert.That(Value("self.nearby", "player.main"), Does.Not.Contain("Anna"), "She is not there any more.");
        });

        [Test]
        public void PeopleWhoTalkAboutAHouseWithoutRoom_AreFound()
        {
            var people = new JObject { ["npcs"] = new JArray(new JObject { ["goal"] = "She wants to sell the Old Mill." }) };
            Assert.That(WorldGenerationCoordinator.TalksAbout(people, new[] { "old mill" }), Is.True);
            Assert.That(WorldGenerationCoordinator.TalksAbout(people, new[] { "barn", "" }), Is.False);
        }
    }
}
