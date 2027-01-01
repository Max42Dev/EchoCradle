using System.Collections.Generic;
using System.Linq;
using EchoCradle.Prompts;
using EchoCradle.Rpg;
using NUnit.Framework;
using UnityEngine;

public sealed class NpcDecisionTests
{
    private static readonly NpcWords Words = new NpcWords(PromptLibrary.Game);

    private static CharacterRecord Pim() => new CharacterRecord
    {
        Id = "npc.pim", Name = "Pim", Role = "ramp keeper", Mood = "busy", Personality = { "blunt" }, Goals = { "Fill every hole." }
    };

    private static NpcBeing Being(string name, float distance = 5f) =>
        new NpcBeing { Id = "id." + name, Name = name, Kind = "person", Distance = distance, Doing = "is standing still" };

    private static NpcSituation Situation(IReadOnlyList<NpcBeing> beings, string memories = "", bool mayMove = true, params (string, string, float)[] things) =>
        NpcSituation.Build(PromptLibrary.Game, Words, Pim(), "is walking around", memories, beings, things, mayMove);

    [Test]
    public void Situation_TellsWhoTheNpcIsAndWhatItSees()
    {
        NpcBeing mara = Being("Mara", 3.2f);
        mara.Angle = -60f;
        mara.Trust = 5;
        string text = Situation(new[] { mara }, "5 seconds ago Mara greeted Pim.", true, ("prop.pump", "Old Pump", 6f)).Text;
        foreach (string part in new[] { "Pim is a person: ramp keeper.", "blunt", "busy", "Fill every hole.", "Old Pump (6 metres)", "Pim is walking around.",
                     "5 seconds ago Mara greeted Pim.", "Mara, a person, 3 metres away on the left. Mara is standing still.", "Pim trusts Mara a lot." })
            Assert.That(text, Does.Contain(part));
        string alone = Situation(new NpcBeing[0]).Text;
        Assert.That(alone, Does.EndWith("sees: nobody.").And.Not.Contain("Nearby"));
    }

    [Test]
    public void Options_AreTheSameForEveryKindOfTarget_AndLeaveOutWhatIsNotPossible()
    {
        NpcBeing player = Being("Max"), monster = Being("Gumjaw");
        monster.Kind = "dangerous_monster";
        player.MayTalk = player.MayGreet = false;
        IReadOnlyList<NpcOption> options = Situation(new[] { player, monster }).Options;
        foreach (string id in new[] { "id.Max", "id.Gumjaw" })
            foreach (NpcAction action in new[] { NpcAction.Attack, NpcAction.Flee, NpcAction.Follow })
                Assert.That(options.Count(o => o.Action == action && o.TargetId == id), Is.EqualTo(1), action + " " + id);
        Assert.That(options.Any(o => o.TargetId == "id.Max" && (o.Action == NpcAction.Talk || o.Action == NpcAction.Greet)), Is.False);
        NpcAction[] standing = { NpcAction.Idle, NpcAction.Greet, NpcAction.Talk, NpcAction.Attack };
        Assert.That(Situation(new[] { monster }, mayMove: false).Options.Select(o => o.Action), Is.SubsetOf(standing));
        Assert.That(Situation(new NpcBeing[0], mayMove: false).Options.Count, Is.EqualTo(2), "A question needs two answers.");
    }

    [Test]
    public void Options_StayWithinTheLimitsOfTheService()
    {
        var crowd = Enumerable.Range(0, 9).Select(i => Being("Somebody with a very long name that goes on and on", i + 1f)).ToList();
        for (int i = 0; i < crowd.Count; i++) crowd[i].Id = "npc." + i;
        var things = Enumerable.Range(0, 9).Select(i => ("t" + i, "Somebody with a very long name that goes on and on", 4f)).ToArray();
        IReadOnlyList<NpcOption> options = Situation(crowd, "", true, things).Options;
        Assert.That(options.Count, Is.InRange(2, 32));
        Assert.That(options.Select(o => o.Name), Is.Unique);
        Assert.That(options.Max(o => o.Name.Length), Is.LessThanOrEqualTo(64));
        Assert.That(options.Where(o => o.Action == NpcAction.Greet).Select(o => o.TargetId).Distinct().Count(), Is.EqualTo(4));
    }

    [Test]
    public void Pick_FollowsTheChances_AndNeverTakesWhatIsFarFetched()
    {
        NpcOption[] options = { new NpcOption("a", "", NpcAction.Wander), new NpcOption("b", "", NpcAction.Greet), new NpcOption("c", "", NpcAction.Attack) };
        double[] chances = { 0.6, 0.35, 0.05 };
        var rng = new DeterministicRng(7);
        var counts = Enumerable.Range(0, 2000).Select(_ => NpcChoice.Pick(options, chances, rng.NextFloat(), 0.2).Name).GroupBy(n => n).ToDictionary(g => g.Key, g => g.Count());
        Assert.That(counts.ContainsKey("c"), Is.False);
        Assert.That(counts["a"] / 2000.0, Is.EqualTo(0.6 / 0.95).Within(0.05));
        Assert.That(NpcChoice.Pick(options, chances, 0.99999, 0.2).Name, Is.EqualTo("b"));
        Assert.That(NpcChoice.Pick(options, new double[3], 0.5, 0.2).Name, Is.EqualTo("a"), "No chances at all: the first one.");
    }

    [Test]
    public void Scripted_PeopleRunFromWhoStruckThem_EnemiesAttack()
    {
        IReadOnlyList<NpcOption> options = Situation(new[] { Being("Max") }).Options;
        NpcAction Best(bool hostile, string attacker) =>
            options[NpcChoice.Scripted(options, hostile, attacker).Select((c, i) => (c, i)).OrderByDescending(x => x.c).First().i].Action;
        Assert.That(Best(false, ""), Is.EqualTo(NpcAction.Wander));
        Assert.That(Best(false, "id.Max"), Is.EqualTo(NpcAction.Flee));
        Assert.That(Best(true, ""), Is.EqualTo(NpcAction.Attack));
    }

    [Test]
    public void Memory_ForgetsAfterAWhile_AndRepeatsNothing()
    {
        var memory = new NpcMemory();
        memory.Add("Gumjaw hit Mara.", 0f, 90f);
        memory.Add("Gumjaw hit Mara.", 10f, 90f);
        memory.Add("Max said to Pim: \"Follow me.\"", 12f, 600f);
        Assert.That(memory.Tell(20f, Words), Is.EqualTo("10 seconds ago Gumjaw hit Mara. 8 seconds ago Max said to Pim: \"Follow me.\""));
        Assert.That(memory.Tell(140f, Words), Is.EqualTo("2 minutes ago Max said to Pim: \"Follow me.\""));
        Assert.That(memory.Tell(700f, Words), Is.Empty);
    }

    [Test]
    public void Words_HaveEveryActionKindAndAct_AndTheNumbersLoad()
    {
        foreach (string path in new[] { "beings.person", "beings.stranger", "beings.enemy", "beings.monster", "beings.dangerous_monster", "acts.greet", "acts.talk",
                     "acts.said", "acts.hit", "acts.missed", "acts.down", "acts.flee", "doing.idle", "doing.wander", "doing.greet", "doing.talk", "doing.follow",
                     "doing.move_to", "doing.attack", "doing.flee", "doing.walk", "doing.run", "doing.comes_closer", "doing.goes_away" })
            Assert.That(Words.Get(path), Is.Not.Empty, path);
        NpcTuning tuning = NpcTuning.Load();
        Assert.That(tuning.DecisionSeconds, Is.EqualTo(5f));
        Assert.That(tuning.WanderRadius, Is.EqualTo(10f));
        Assert.That(tuning.DecisionsAtOnce, Is.EqualTo(4));
        Assert.That(tuning.TalksAtOnce, Is.EqualTo(2));
    }

    [Test]
    public void DeepPools_CoverDeepWaterExactlyOnce()
    {
        var ground = new PlaceGround();
        for (int x = -10; x < 10; x++)
            for (int z = -5; z < 15; z++)
                ground.Water[PlaceGround.Index(x + PlaceGround.Half + 1, z + PlaceGround.Half + 1)] = ground.HeightAt(x, z) + (x < 5 ? 2f : 0.2f);
        List<RectInt> pools = PlaceNavigation.DeepPools(ground);
        Assert.That(pools.Count, Is.InRange(1, 40));
        for (int x = -20; x < 20; x++)
            for (int z = -20; z < 20; z++)
            {
                bool deep = ground.WaterAt(x + 0.5f, z + 0.5f) - ground.HeightAt(x + 0.5f, z + 0.5f) > 0.4f;
                Assert.That(pools.Count(p => p.Contains(new Vector2Int(x, z))), Is.EqualTo(deep ? 1 : 0), x + "," + z);
            }
    }
}
