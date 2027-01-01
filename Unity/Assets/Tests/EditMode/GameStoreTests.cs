using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using EchoCradle.Interview;
using EchoCradle.Orchestration;
using EchoCradle.Prompts;
using EchoCradle.Rpg;
using EchoCradle.Tests;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

public sealed class GameStoreTests
{
    private string _folder;

    [SetUp]
    public void SetUp() => _folder = Path.Combine(Path.GetTempPath(), "game-store-" + Guid.NewGuid().ToString("N"));

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, true);
    }

    private Task<WorldRepository> World() => new WorldGenerationCoordinator(null).BuildCampaignWorldAsync(
        "Max", "Clockwork Fen", "Echo", "Tinkerer", "grounded", 7u, _folder);

    private static CharacterRecord Npc(WorldRepository repo) => repo.Characters.Values.First(c => c.Kind == EntityKind.Npc);

    private static string Value(PromptValues values, string name)
    {
        Assert.That(values.TryGet(name, out string value), Is.True, name);
        return value;
    }

    private static SummaryKeeper Keeper(Func<string> answer) => new SummaryKeeper(new TextShortener(PromptLibrary.Game,
        (messages, schema, maxTokens, token) => Task.FromResult(new JObject { ["summary"] = answer() })));

    private static PromptValues Empty(PromptValues values, params string[] names)
    {
        foreach (string name in names) values.Set(name, "");
        return values;
    }

    [Test]
    public async Task EveryPromptFile_RendersWithTheValuesTheGameProvides()
    {
        WorldRepository repo = await World();
        string npc = Npc(repo).Id;
        var store = new GameStore(repo);
        PromptValues Player() => store.Values(PromptAudience.PlayerFacing, npc);
        PromptValues Picture() => new PromptValues().Set("self.name", "a").Set("self.appearance", "b").Set("world.art_style", "c");
        var known = new Dictionary<string, PromptValues>
        {
            ["npc/talk"] = Player().Set("input", "Hello"),
            ["npc/greeting"] = Player(),
            ["npc/approach"] = Player().Set("npc.memories", "").Set("npc.sees", "nobody."),
            ["npc/chat"] = Empty(Player(), "npc.memories", "other.name", "other.role", "other.mood", "other.personality", "other.goals"),
            ["npc/decide"] = Empty(Player(), "self.kind", "npc.things", "npc.doing", "npc.memories", "npc.sees"),
            ["narrator/action"] = store.Values(PromptAudience.PlayerFacing).Set("input", "Look"),
            ["storyteller/wake"] = store.Values(PromptAudience.PlayerFacing),
            ["director/beat"] = store.Values(PromptAudience.Author).Set("events.new", "\n- x"),
            ["god/command"] = new PromptValues().Set("god.world", "{}").Set("input", "x"),
            ["world/foundation"] = new PromptValues().Set("world.style", "a").Set("player.name", "n").Set("player.concept", "b").Set("world.tone", "c").Set("retry", ""),
            ["world/foundation_retry"] = new PromptValues(),
            ["world/region"] = store.Values(PromptAudience.Author).Set("area.opening", "x").Set("place.name", "")
                .Set("place.description", "").Set("place.summary", "").Set("place.buildings", "").Set("retry", ""),
            ["world/map"] = store.Values(PromptAudience.Author).Set("area.opening", "x").Set("retry", ""),
            ["world/map_retry"] = new PromptValues(),
            ["world/heavens"] = store.Values(PromptAudience.Author).Set("retry", ""),
            ["world/heavens_retry"] = new PromptValues(),
            ["world/area"] = Empty(store.Values(PromptAudience.Author), "area.opening", "area.description", "area.north", "area.south",
                "area.east", "area.west", "area.names", "retry"),
            ["world/place"] = Empty(store.Values(PromptAudience.Author), "area.opening", "area.name", "place.description", "place.north",
                "place.south", "place.east", "place.west", "place.lines", "place.things", "place.surfaces", "place.sky", "world.heavens", "area.map", "place.edges", "place.arriving", "place.houses", "place.names", "builder.notes", "retry"),
            ["world/build"] = Empty(store.Values(PromptAudience.Author), "place.name", "place.summary", "place.brief", "place.ground",
                "place.ways", "place.finished", "place.arriving", "place.surfaces", "place.assets", "builder.notes"),
            ["world/region_retry"] = new PromptValues(),
            ["interview/turn"] = new PromptValues().Set("opening", "").Set("recorded", "{}").Set("missing", "[]").Set("question", "?"),
            ["text/shorten"] = new PromptValues().Set("text", "x").Set("words", "20"),
            ["image/object"] = Picture(), ["image/character"] = Picture(), ["image/creature"] = Picture(),
            ["image/menu_panel"] = Picture(), ["image/menu_button"] = Picture(),
            ["image/art_style"] = new PromptValues().Set("world.style", "x").Set("world.style.long", ""),
            ["image/menu_look"] = new PromptValues().Set("world.style.long", "x")
        };
        string folder = Path.Combine(PromptLibrary.ProjectRoot(), "Assets", "Data", "Prompts");
        string[] files = Directory.GetFiles(folder, "*.md", SearchOption.AllDirectories)
            .Select(f => f.Substring(folder.Length + 1).Replace('\\', '/').Replace(".md", "")).Where(f => f != "README").ToArray();
        Assert.That(files, Is.EquivalentTo(known.Keys), "Every prompt file is listed here, and only existing ones.");
        foreach (string id in files)
        {
            PromptTemplate template = PromptLibrary.Game.Load(id);
            Assert.That(template.Names.Except(known[id].Names), Is.Empty, id + " uses a placeholder the game does not provide.");
            // A line is left out only when all its values are empty, so a value that may be empty needs its own line.
            foreach (string line in File.ReadAllLines(Path.Combine(folder, id + ".md")))
                if (line.Contains(".summary}") && line.Contains("earlier") || line.Contains("{story.hidden}"))
                    Assert.That(line.Count(c => c == '{'), Is.EqualTo(1), id + ": " + line);
            foreach (JToken message in template.Render(known[id])) Assert.That((string)message["content"], Is.Not.Empty, id);
        }
        foreach (string file in Directory.GetFiles(folder, "*.json", SearchOption.AllDirectories))
            Assert.DoesNotThrow(() => JToken.Parse(File.ReadAllText(file)), file);
        foreach (string tools in new[] { "npc/talk.tools", "narrator/action.tools", "director/beat.tools", "god/command.tools" })
            foreach (JToken tool in PromptLibrary.Game.Json<JArray>(tools))
                Assert.That((string)tool["function"]["description"], Is.Not.Empty, tools);
    }

    [Test]
    public async Task NpcPrompt_ContainsWorldSelfAndEarlierTalk()
    {
        WorldRepository repo = await World();
        CharacterRecord npc = Npc(repo);
        repo.AppendExchange(npc.Id, repo.Say(true, "I am looking for the bell."), "Leave it alone.");
        var store = new GameStore(repo);
        JArray messages = PromptLibrary.Game.Load("npc/talk").Render(
            store.Values(PromptAudience.PlayerFacing, npc.Id).Set("input", GameStore.Marked(repo.Say(true, "Why?"))), store.ConversationHistory(npc.Id));
        Assert.That(messages.Select(m => (string)m["role"]), Is.EqualTo(new[] { "system", "user", "assistant", "system", "user" }));
        Assert.That((string)messages[0]["content"], Does.Contain(npc.Name).And.Contain("Clockwork Fen").And.Contain(npc.Goals[0]));
        Assert.That((string)messages[0]["content"], Does.Not.Contain("talked about earlier"), "No summary yet: the line is left out.");
        Assert.That((string)messages[2]["content"], Is.EqualTo("Leave it alone."));
        Assert.That((string)messages[3]["content"], Does.Contain("Day 1, 08:00").And.Contain(repo.CurrentRegion.Name));
        Assert.That((string)messages[4]["content"], Is.EqualTo($"[Day 1, 08:00, {repo.CurrentRegion.Name}] Why?"));
    }

    [Test]
    public async Task Talk_IsStoredWordForWord_AndSurvivesSaveAndLoad()
    {
        WorldRepository repo = await World();
        CharacterRecord npc = Npc(repo);
        string question = string.Join(" ", Enumerable.Repeat("a long question", 40));
        (string reply, _) = await new GameplayAgentService(new ScriptedModel("Ask the miller.")).ConverseWithNpcAsync(repo, npc.Id, question);
        for (int i = 0; i < 60; i++) repo.AppendKnowledge(npc.Id, "", "rumor", "fact " + i + new string('x', 400), true);
        repo.Story.Hidden = "The mayor did it.";
        repo.Campaign.WorldStyleLong = "Brass and mud.";

        repo.SaveToDisk();
        WorldRepository loaded = WorldRepository.LoadFromDisk(_folder);
        Assert.That(loaded.Conversations[npc.Id].Turns.Select(t => t.Text), Is.EqualTo(new[] { question, reply }));
        DurableEvent talk = loaded.Events.Single(e => e.Kind == GameplayAgentService.DialogueEvent);
        Assert.That(talk.Detail, Does.Contain(question).And.Contain(reply));
        Assert.That(loaded.Knowledge[npc.Id].Entries.Count(e => e.Source == "rumor" && e.Summary.Length > 400), Is.EqualTo(60));
        Assert.That(loaded.Story.Hidden, Is.EqualTo("The mayor did it."));
        Assert.That(loaded.Campaign.WorldStyleLong, Is.EqualTo("Brass and mud."));
        Assert.That(GameStore.MemoryLines(loaded, npc.Id), Has.None.Contains(question.Substring(0, 60)), "Own talks are not repeated as memories.");
    }

    [Test]
    public async Task WithoutAnAnswer_NothingIsMadeUpAndNothingIsStored()
    {
        WorldRepository repo = await World();
        CharacterRecord npc = Npc(repo);
        int events = repo.Events.Count;
        var service = new GameplayAgentService(ScriptedModel.Missing);
        NoAnswerException talk = Assert.ThrowsAsync<NoAnswerException>(() => service.ConverseWithNpcAsync(repo, npc.Id, "Hello?"));
        Assert.That(talk.Message, Does.StartWith("Model not found"));
        Assert.ThrowsAsync<NoAnswerException>(() => service.ResolveFreeformPlayerIntentAsync(repo, "I climb the tower."));
        Assert.ThrowsAsync<NoAnswerException>(() => new GodModeAgentService(new ScriptedModel("")).ExecuteGodCommandAsync(repo, "Give me a key."));
        Assert.That(repo.Conversations, Is.Empty);
        Assert.That(repo.Events.Count, Is.EqualTo(events));
    }

    [Test]
    public async Task EveryPlayerHasAnOwnConversation_WithTheSamePerson()
    {
        WorldRepository repo = await World();
        CharacterRecord npc = Npc(repo);
        var friend = new CharacterRecord { Id = "player.ada", Kind = EntityKind.Player, Name = "Ada", RegionId = repo.CurrentRegionId };
        ProgressionKernel.InitializeEntityProgression(friend, repo.Manifest);
        repo.Characters[friend.Id] = friend;
        string actor = "";
        var service = new GameplayAgentService(new ScriptedModel(tool =>
        {
            actor = repo.PlayerId; // The thread of the connection knows nobody...
            tool("update_my_attitude", new JObject { ["mood"] = "glad", ["trust_delta"] = 1, ["memory_note"] = "kind" }); // ...but the tool does.
            return "Hello.";
        }));
        await service.ConverseWithNpcAsync(repo, npc.Id, "I am Max.");
        using (repo.ActAs(friend.Id)) await service.ConverseWithNpcAsync(repo, npc.Id, "I am Ada.");
        Assert.That(repo.PlayerId, Is.EqualTo("player.main"));
        Assert.That(repo.Conversations[npc.Id].Turns[0].Text, Is.EqualTo("I am Max."));
        Assert.That(repo.Conversations[npc.Id + "@player.ada"].Turns[0].Text, Is.EqualTo("I am Ada."));
        Assert.That(npc.Relationships["player.ada"].Trust, Is.EqualTo(1));
        WorldRepository loaded = WorldRepository.LoadFromDisk(_folder);
        Assert.That(loaded.Conversations.Keys, Is.EquivalentTo(new[] { npc.Id, npc.Id + "@player.ada" }));
    }

    [Test]
    public async Task Summaries_CoverOldTurnsOnly_AndTheFullTextStays()
    {
        WorldRepository repo = await World();
        CharacterRecord npc = Npc(repo);
        string words = string.Concat(Enumerable.Repeat(" word", 20)); // Long enough that every part needs shortening.
        for (int i = 0; i < 25; i++)
            repo.AppendExchange(npc.Id, repo.Say(true, "question " + i + words), "answer " + i + words);
        await Keeper(() => "They talked about the bell.").UpdateAsync(repo, npc.Id);

        ConversationRecord talk = repo.Conversations[npc.Id];
        Assert.That(talk.Turns.Count, Is.EqualTo(50));
        Assert.That(talk.Summary.Covered, Is.EqualTo(50 - SummaryKeeper.Keep));
        var store = new GameStore(repo);
        Assert.That(Value(store.Values(PromptAudience.PlayerFacing, npc.Id), "self.conversation.summary"), Is.EqualTo("They talked about the bell."));
        JArray history = store.ConversationHistory(npc.Id);
        Assert.That(history.Count, Is.EqualTo(SummaryKeeper.Keep));
        Assert.That((string)history[0]["role"], Is.EqualTo("user"));
        Assert.That((string)history.Last["content"], Does.StartWith("answer 24"));

        repo.SaveToDisk();
        Assert.That(WorldRepository.LoadFromDisk(_folder).Conversations[npc.Id].Summary.Covered, Is.EqualTo(talk.Summary.Covered));
    }

    [Test]
    public async Task Summaries_FailedModelStoresNothing_AndPromptsStayBounded()
    {
        WorldRepository repo = await World();
        CharacterRecord npc = Npc(repo);
        for (int i = 0; i < 25; i++) repo.AppendExchange(npc.Id, repo.Say(true, "word word word word word word word"), "word word word word word word word");
        await Keeper(() => "").UpdateAsync(repo, npc.Id);
        Assert.That(repo.Conversations[npc.Id].Summary.Covered, Is.Zero);
        Assert.That(new GameStore(repo).ConversationHistory(npc.Id).Count, Is.EqualTo(GameStore.RecentTurns));
    }

    [Test]
    public void Clock_FortyRealMinutesAreOneGameDay()
    {
        var repo = new WorldRepository();
        long start = repo.Campaign.WorldMinutes;
        int revision = repo.Campaign.Revision;
        var clock = new GameClock(40);
        for (int frame = 0; frame < 40 * 60 * 30; frame++) clock.Tick(repo, 1f / 30f);
        Assert.That(repo.Campaign.WorldMinutes - start, Is.InRange(GameClock.MinutesPerDay - 1, GameClock.MinutesPerDay + 1));
        Assert.That(repo.Campaign.Revision, Is.EqualTo(revision), "Passing time is no change of the world.");
        Assert.Throws<ArgumentOutOfRangeException>(() => new GameClock(0));
    }

    [Test]
    public void Clock_KeepsTheTimeWhileTheWorldIsInUse()
    {
        var repo = new WorldRepository();
        long start = repo.Campaign.WorldMinutes;
        var clock = new GameClock(24); // One game minute per real second.
        using (var held = new System.Threading.ManualResetEventSlim())
        using (var release = new System.Threading.ManualResetEventSlim())
        {
            Task save = Task.Run(() => { lock (repo.SyncRoot) { held.Set(); release.Wait(); } });
            held.Wait();
            clock.Tick(repo, 5.5f);
            Assert.That(repo.Campaign.WorldMinutes, Is.EqualTo(start), "Did not wait for the save.");
            release.Set();
            save.Wait();
        }
        clock.Tick(repo, 0f);
        Assert.That(repo.Campaign.WorldMinutes, Is.EqualTo(start + 5));
    }

    [Test]
    public async Task EveryLine_HasGameTimeAndPlace_AlsoInLaterPrompts()
    {
        WorldRepository repo = await World();
        CharacterRecord npc = Npc(repo);
        string place = repo.CurrentRegion.Name;
        ConversationTurn asked = repo.Say(true, "My brother is missing.");
        repo.AdvanceTime(3); // The answer takes a moment.
        repo.AppendExchange(npc.Id, asked, "I will ask around.");
        repo.RecordEvent("test", "The bell rang.", "", "");
        repo.SaveToDisk();
        repo = WorldRepository.LoadFromDisk(_folder);
        List<ConversationTurn> turns = repo.Conversations[npc.Id].Turns;
        Assert.That(turns.Select(t => t.WorldMinute), Is.EqualTo(new long[] { 480, 483 }));
        Assert.That(turns.Select(t => t.Place), Is.All.EqualTo(place));
        Assert.That(turns.Select(t => t.RegionId), Is.All.EqualTo(repo.CurrentRegion.Id));

        repo.AdvanceTime(8 * GameClock.MinutesPerDay);
        var store = new GameStore(repo);
        JArray history = store.ConversationHistory(npc.Id);
        Assert.That((string)history[0]["content"], Is.EqualTo($"[Day 1, 08:00, {place}] My brother is missing."));
        Assert.That((string)history[1]["content"], Is.EqualTo("I will ask around."));
        Assert.That(Value(store.Values(PromptAudience.PlayerFacing, npc.Id), "self.memories.recent"),
            Does.Contain($"Day 1, 08:03, {place}, witnessed: The bell rang."));
    }

    [Test]
    public async Task Memories_HaveNoDiceAndNoGodModeEdits_ButTheSaveKeepsThem()
    {
        WorldRepository repo = await World();
        CharacterRecord npc = Npc(repo);
        SimulationResult tried = RpgSimulation.PerformPropTask(repo, repo.Player.Id, repo.CurrentRegion.Props[0].Id);
        RpgSimulation.ResolveSocialCheck(repo, repo.Player.Id, npc.Id, "plea");
        CharacterRecord hostile = repo.Characters.Values.First(c => c.IsHostile);
        RpgSimulation.ResolveAttack(repo, repo.Player.Id, hostile.Id);
        repo.RecordEvent("god.move", "[GOD] Moved prop", "god", "x");

        var store = new GameStore(repo);
        PromptValues values = store.Values(PromptAudience.PlayerFacing, npc.Id);
        string memories = Value(values, "self.memories.recent"), story = Value(values, "story.recent");
        foreach (string text in new[] { memories, story })
        {
            Assert.That(text, Does.Contain(repo.CurrentRegion.Props[0].Label));
            Assert.That(text, Does.Contain("plea"));
            Assert.That(text, Does.Not.Contain("[GOD]").And.Not.Contain("2d6").And.Not.Contain("XP"));
        }
        Assert.That(tried.Message, Does.Contain("2d6"), "The player sees the dice.");
        Assert.That(repo.Events.Select(e => e.Detail), Has.Member(tried.Message));
        Assert.That(repo.Events.Last().Summary, Does.Contain("[GOD]"));
    }

    [Test]
    public async Task CharactersDoNotKnowThePlayersStory_AndNoPromptRepeatsThePremise()
    {
        WorldRepository repo = await World();
        repo.Campaign.Premise = "The bells strike false hours.";
        repo.Campaign.PlayerStory = "Max carries a dragon scale.";
        var store = new GameStore(repo);
        string Text(string id, PromptValues values) => string.Join("\n",
            PromptLibrary.Game.Load(id).Render(values).Select(m => (string)m["content"]));
        string talk = Text("npc/talk", store.Values(PromptAudience.PlayerFacing, Npc(repo).Id).Set("input", "x"));
        Assert.That(talk, Does.Contain("false hours").And.Not.Contain("dragon scale"));
        foreach (string text in new[]
        {
            Text("narrator/action", store.Values(PromptAudience.PlayerFacing).Set("input", "x")),
            Text("storyteller/wake", store.Values(PromptAudience.PlayerFacing)),
            Text("director/beat", store.Values(PromptAudience.Author).Set("events.new", "\n- x"))
        })
        {
            Assert.That(text, Does.Contain("dragon scale"));
            Assert.That(text.Split(new[] { "false hours" }, StringSplitOptions.None).Length, Is.EqualTo(2), text);
        }
    }

    [Test]
    public async Task APlaceWrittenAhead_StaysHiddenUntilArrival()
    {
        WorldRepository repo = await World();
        RegionRecord next = await WorldPlaceTests.PeopledPlaceAsync(new WorldGenerationCoordinator(null), repo);
        SituationRecord ahead = repo.Situations.Values.First(s => s.RegionId == next.Id);
        ahead.Description = "Something waits over there.";
        PromptValues values = new GameStore(repo).Values(PromptAudience.PlayerFacing);
        Assert.That(Value(values, "story.situations"), Does.Not.Contain(ahead.Description));
        Assert.That(RpgSimulation.EnterPlace(repo, next.Id).Ok, Is.True);
        Assert.That(Value(values, "story.situations"), Does.Contain(ahead.Description));
    }

    private int RestorePoints() => Directory.GetDirectories(Path.Combine(_folder, "snapshots")).Length;

    [Test]
    public async Task RestorePoints_OnlyAtKeyMoments_AndAllAreKept()
    {
        WorldRepository repo = await World();
        Assert.That(RestorePoints(), Is.EqualTo(1), "The new world.");
        CharacterRecord npc = Npc(repo);
        for (int i = 0; i < 3; i++) await new GameplayAgentService(new ScriptedModel("Ask the miller.")).ConverseWithNpcAsync(repo, npc.Id, "Hello " + i);
        Assert.That(RestorePoints(), Is.EqualTo(1), "Talking only saves.");
        Assert.That(WorldRepository.LoadFromDisk(_folder).Conversations[npc.Id].Turns.Count, Is.EqualTo(6));

        foreach (CharacterRecord hostile in repo.Characters.Values.Where(c => c.IsHostile)) hostile.IsDefeated = true;
        Assert.That(RpgSimulation.Rest(repo, repo.Player.Id, fullRest: false).Ok, Is.True);
        repo.SaveToDisk();
        repo.SaveToDisk();
        Assert.That(RestorePoints(), Is.EqualTo(2), "Resting, once.");
        RegionRecord next = await WorldPlaceTests.PeopledPlaceAsync(new WorldGenerationCoordinator(null), repo);
        Assert.That(RpgSimulation.EnterPlace(repo, next.Id).Ok, Is.True);
        repo.SaveToDisk();
        Assert.That(RestorePoints(), Is.EqualTo(3), "Arriving.");
        for (int i = 0; i < 25; i++) repo.SaveToDisk(restorePoint: true);
        Assert.That(RestorePoints(), Is.EqualTo(28));
    }

    [Test]
    public async Task PlayingOnFromAnOldRestorePoint_KeepsTheLatestState()
    {
        WorldRepository repo = await World();
        CharacterRecord npc = Npc(repo);
        repo.AppendExchange(npc.Id, repo.Say(true, "Only in the latest state."), "Yes.");
        repo.SaveToDisk();
        string old = Directory.GetDirectories(Path.Combine(_folder, "snapshots")).Single();

        WorldRepository rewound = WorldRepository.LoadFromDisk(old);
        Assert.That(rewound.Conversations, Is.Empty);
        rewound.SaveToDisk();
        rewound.SaveToDisk();
        string[] points = Directory.GetDirectories(Path.Combine(_folder, "snapshots"));
        Assert.That(points.Length, Is.EqualTo(2));
        Assert.That(points.Select(p => WorldRepository.LoadFromDisk(p).Conversations.Count), Is.EquivalentTo(new[] { 0, 1 }));
    }

    [Test]
    public async Task RemovedAndChangedRecordsAreKept()
    {
        WorldRepository repo = await World();
        var god = new GodModeAgentService(ScriptedModel.Missing);
        PropRecord prop = repo.CurrentRegion.Props[0];
        god.ExecuteGodTool(repo, "god_delete_object", new JObject { ["target_id"] = prop.Id }, new List<string>());
        SituationRecord situation = repo.Situations.Values.First();
        string before = situation.Description;
        god.ExecuteGodTool(repo, "god_edit_situation",
            new JObject { ["title_or_id"] = situation.Id, ["status"] = "Resolved", ["note"] = "Done." }, new List<string>());
        repo.SaveToDisk();
        WorldRepository loaded = WorldRepository.LoadFromDisk(_folder);
        Assert.That((string)loaded.Removed.Single().Record["Label"], Is.EqualTo(prop.Label));
        Assert.That(loaded.Situations[situation.Id].Description, Is.EqualTo("Done."));
        Assert.That(loaded.Situations[situation.Id].Earlier.Single().Description, Is.EqualTo(before));
    }

    [Test]
    public void InterviewPrompt_UsesQuestionFiles_AndSendsTheLatestMessages()
    {
        var schema = JObject.Parse(@"{""type"":""object"",""additionalProperties"":false,""required"":[""username""],
            ""properties"":{""username"":{""type"":""string"",""maxLength"":40}}}");
        var state = new InterviewState(schema);
        JArray opening = InterviewPrompt.Messages(state, new JArray(), PromptLibrary.Game);
        Assert.That(opening.Count, Is.EqualTo(3), "Rules, opening and state.");
        Assert.That((string)opening[2]["content"], Does.Contain("What is your name?").And.Contain("[\"username\"]"));
        var history = new JArray(Enumerable.Range(0, 30).Select(i => InterviewState.Message(i % 2 == 0 ? "assistant" : "user", "m" + i)));
        JArray later = InterviewPrompt.Messages(state, history, PromptLibrary.Game);
        Assert.That(later.Count, Is.EqualTo(18));
        Assert.That(history.Count, Is.EqualTo(30), "The caller's history is not shortened.");
    }
}
