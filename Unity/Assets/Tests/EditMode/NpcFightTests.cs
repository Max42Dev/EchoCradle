using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using EchoCradle.Rpg;
using NUnit.Framework;

public sealed class NpcFightTests
{
    private string _folder;

    [SetUp]
    public void SetUp() => _folder = Path.Combine(Path.GetTempPath(), "npc-fight-" + Guid.NewGuid().ToString("N"));

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, true);
    }

    private Task<WorldRepository> World() => new WorldGenerationCoordinator(null).BuildCampaignWorldAsync(
        "Max", "Clockwork Fen", "Echo", "Tinkerer", "grounded", 7u, _folder);

    [Test]
    public async Task Monster_StrikesThePlayerDown_WhoWakesUpAgain()
    {
        WorldRepository repo = await World();
        CharacterRecord monster = repo.Characters.Values.First(c => c.IsHostile);
        string integrity = ProgressionKernel.GetIntegrityResourceId(repo.Manifest);
        SimulationResult last = null;
        int scene = repo.SceneVersion, blows = 0;
        for (; blows < 200 && last?.PlayerKnockedOut != true; blows++)
        {
            monster.Progression.Resources[integrity].Current = monster.Progression.Resources[integrity].Maximum;
            long minute = repo.Campaign.WorldMinutes;
            last = RpgSimulation.ResolveAttack(repo, monster.Id, repo.Player.Id, new[] { monster.Id, repo.Player.Id });
            Assert.That(last.Ok, Is.True, last.Message);
            if (last.PlayerKnockedOut) break;
            Assert.That(repo.Campaign.WorldMinutes, Is.EqualTo(minute), "The clock already counts the time of others.");
            Assert.That(repo.SceneVersion, Is.EqualTo(scene), "A blow does not make the scene new.");
        }
        Assert.That(last.PlayerKnockedOut, Is.True);
        Assert.That(repo.Player.IsDefeated, Is.False);
        Assert.That(repo.Player.Progression.Resources[integrity].Current, Is.GreaterThan(0));
    }

    [Test]
    public async Task OnlyWhoFightsWithThePlayerIsHostile_AndOnlyWitnessesKnow()
    {
        WorldRepository repo = await World();
        List<CharacterRecord> people = repo.Characters.Values.Where(c => c.Kind == EntityKind.Npc && c.RegionId == repo.CurrentRegion.Id).ToList();
        CharacterRecord monster = repo.Characters.Values.First(c => c.IsHostile), victim = people[0];
        SimulationResult blow = RpgSimulation.ResolveAttack(repo, monster.Id, victim.Id, new[] { monster.Id, victim.Id });
        Assert.That(blow.Ok, Is.True, blow.Message);
        Assert.That(victim.IsHostile, Is.False, "It can still be talked to.");
        DurableEvent seen = repo.Events.Last();
        Assert.That(seen.WitnessIds, Is.EquivalentTo(new[] { monster.Id, victim.Id }));
        Assert.That(seen.RevealableToPlayer, Is.False);

        int scene = repo.SceneVersion;
        RpgSimulation.ResolveAttack(repo, victim.Id, repo.Player.Id, new[] { victim.Id, repo.Player.Id });
        Assert.That(victim.IsHostile, Is.True, "The player can strike back.");
        Assert.That(repo.SceneVersion, Is.GreaterThan(scene));
    }
}
