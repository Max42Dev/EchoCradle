using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using EchoCradle.Rpg;
using NUnit.Framework;

namespace EchoCradle.Tests
{
    /// <summary>A save writes only what changed.</summary>
    public sealed class SaveFilesTests
    {
        private string _folder;

        [SetUp]
        public void SetUp() => _folder = Path.Combine(Path.GetTempPath(), "echocradle-save-" + Guid.NewGuid().ToString("N"));

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(_folder)) Directory.Delete(_folder, true);
        }

        [Test]
        public async Task SayingSomething_OnlyAddsLines([Values] bool wholeSave)
        {
            WorldRepository repo = await SavedWorld();
            CharacterRecord npc = Npc(repo);
            repo.AppendTurn(npc.Id, repo.Say(false, "first"));
            repo.RecordEvent("test", "one", npc.Id, "");
            repo.SaveToDisk();
            string talk = Path.Combine(_folder, "conversations", npc.Id + ".ndjson"), events = Path.Combine(_folder, "events", "0001.ndjson");
            string talkBefore = File.ReadAllText(talk), eventsBefore = File.ReadAllText(events);
            Dictionary<string, DateTime> times = Times();

            repo.AppendTurn(npc.Id, repo.Say(false, "second"));
            repo.RecordEvent("test", "two", npc.Id, "");
            if (wholeSave) repo.SaveToDisk();
            else repo.SaveLife();

            Assert.That(File.ReadAllText(talk), Does.StartWith(talkBefore).And.Contain("second"));
            Assert.That(File.ReadAllText(events), Does.StartWith(eventsBefore).And.Contain("two"));
            string[] changed = Times().Where(t => !times.TryGetValue(t.Key, out DateTime was) || was != t.Value).Select(t => t.Key).ToArray();
            Assert.That(changed.Where(f => f.StartsWith("world") || f.StartsWith("characters") || f.StartsWith("items") || f.StartsWith("rules") ||
                                           f.StartsWith("situations")), Is.Empty);
            WorldRepository loaded = WorldRepository.LoadFromDisk(_folder);
            Assert.That(loaded.Conversations[npc.Id].Turns.Select(t => t.Text), Is.EqualTo(new[] { "first", "second" }));
            Assert.That(loaded.Events.Count, Is.EqualTo(repo.Events.Count));
            Assert.That(loaded.Knowledge[npc.Id].Entries.Count, Is.EqualTo(repo.Knowledge[npc.Id].Entries.Count));
        }

        [Test]
        public async Task Positions_WriteOnlyWhoMoved()
        {
            WorldRepository repo = await SavedWorld();
            int before = repo.SavedFileChanges;
            repo.SaveLife();
            Assert.That(repo.SavedFileChanges, Is.EqualTo(before), "Nobody moved.");
            CharacterRecord npc = Npc(repo);
            npc.Position = new Vec3Data(3f, 0f, -4f);
            repo.SaveLife();
            Assert.That(repo.SavedFileChanges, Is.EqualTo(before + 1));
            Assert.That(WorldRepository.LoadFromDisk(_folder).Characters[npc.Id].Position.Z, Is.EqualTo(-4f));
        }

        [Test]
        public async Task LoadedWorld_GoesOnInTheSameFiles_AndDeletesWhatIsGone()
        {
            WorldRepository first = await SavedWorld();
            string id = Npc(first).Id;
            first.AppendTurn(id, first.Say(false, "first"));
            first.SaveToDisk();

            WorldRepository repo = WorldRepository.LoadFromDisk(_folder);
            int before = repo.SavedFileChanges;
            repo.SaveToDisk();
            Assert.That(repo.SavedFileChanges - before, Is.EqualTo(2), "campaign.json and checkpoint.json: the revision.");
            repo.AppendTurn(id, repo.Say(false, "second"));
            string character = Path.Combine(_folder, "characters", id + ".json");
            Assert.That(File.Exists(character), Is.True);
            repo.Characters.Remove(id);
            repo.SaveToDisk();
            Assert.That(File.Exists(character), Is.False);
            Assert.That(WorldRepository.LoadFromDisk(_folder).Conversations[id].Turns.Select(t => t.Text), Is.EqualTo(new[] { "first", "second" }));
        }

        [Test]
        public async Task LineCutOffByACrash_IsLeftOut_AndTheFileIsRepaired()
        {
            WorldRepository first = await SavedWorld();
            first.RecordEvent("test", "whole", "", "");
            first.SaveToDisk();
            File.AppendAllText(Path.Combine(_folder, "events", "0001.ndjson"), "{\"Sequence\":99,\"Summ");

            WorldRepository repo = WorldRepository.LoadFromDisk(_folder);
            Assert.That(repo.Events.Last().Summary, Is.EqualTo("whole"));
            repo.RecordEvent("test", "after", "", "");
            repo.SaveToDisk();
            Assert.That(WorldRepository.LoadFromDisk(_folder).Events.Select(e => e.Summary).TakeLast(2), Is.EqualTo(new[] { "whole", "after" }));
        }

        [Test]
        public async Task PlayingOnFromARestorePoint_ReplacesTheLongerLists()
        {
            WorldRepository repo = await SavedWorld();
            string id = Npc(repo).Id;
            repo.AppendTurn(id, repo.Say(false, "first"));
            repo.SaveToDisk(restorePoint: true);
            repo.AppendTurn(id, repo.Say(false, "later"));
            repo.SaveToDisk();
            string point = Directory.GetDirectories(Path.Combine(_folder, "snapshots")).OrderBy(d => d, StringComparer.Ordinal).Last();

            WorldRepository back = WorldRepository.LoadFromDisk(point);
            back.AppendTurn(id, back.Say(false, "otherwise"));
            back.SaveLife();
            Assert.That(WorldRepository.LoadFromDisk(_folder).Conversations[id].Turns.Last().Text, Is.EqualTo("later"), "Nothing played yet.");
            back.SaveToDisk();
            Assert.That(WorldRepository.LoadFromDisk(_folder).Conversations[id].Turns.Select(t => t.Text), Is.EqualTo(new[] { "first", "otherwise" }));
        }

        [Test]
        public async Task SavingASentence_IsQuick([Values] bool wholeSave)
        {
            WorldRepository repo = await SavedWorld();
            string id = Npc(repo).Id;
            var times = new List<double>();
            for (int i = 0; i < 20; i++)
            {
                repo.AppendTurn(id, repo.Say(false, "A sentence of a usual length, number " + i));
                repo.RecordEvent("test", "Somebody said something " + i, id, "");
                var clock = System.Diagnostics.Stopwatch.StartNew();
                if (wholeSave) repo.SaveToDisk();
                else repo.SaveLife();
                times.Add(clock.Elapsed.TotalMilliseconds);
            }
            times.Sort();
            UnityEngine.Debug.Log($"SAVE_MS whole={wholeSave} median={times[10]:F1} worst={times[19]:F1}");
            Assert.That(times[10], Is.LessThan(100));
        }

        private async Task<WorldRepository> SavedWorld()
        {
            WorldRepository repo = await new WorldGenerationCoordinator(null).BuildCampaignWorldAsync(
                "Max", "Clockwork Fen", "Echo", "Tinkerer", "grounded", 7u, _folder);
            repo.SaveToDisk();
            return repo;
        }

        private static CharacterRecord Npc(WorldRepository repo) => repo.Characters.Values.First(c => c.Kind == EntityKind.Npc);

        private Dictionary<string, DateTime> Times() => Directory.GetFiles(_folder, "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(_folder, f), File.GetLastWriteTimeUtc);
    }
}
