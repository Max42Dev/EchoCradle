using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EchoCradle.Prompts;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// Keeps the short versions of growing texts up to date (conversations, a character's memories, the
    /// story so far) so prompts stay small. The full texts are only read, never changed or shortened.
    /// Runs in the background and does not save: the next save stores the new short versions.
    /// </summary>
    public sealed class SummaryKeeper
    {
        /// <summary>Newest entries left out of the short version.</summary>
        public const int Keep = 8;
        /// <summary>An update starts when more than this many entries are not in the short version.</summary>
        public const int Trigger = 16;
        /// <summary>Entries per model call, so that a long backlog fits its context.</summary>
        private const int MostPerCall = 30;

        private readonly TextShortener _shortener;
        private int _running;

        public SummaryKeeper(TextShortener shortener)
        {
            _shortener = shortener ?? throw new ArgumentNullException(nameof(shortener));
        }

        /// <param name="partnerId">The character or other partner the player just talked to.</param>
        public async Task UpdateAsync(WorldRepository repo, string partnerId, CancellationToken token = default)
        {
            if (Interlocked.Exchange(ref _running, 1) == 1) return; // The next call catches up.
            try
            {
                ConversationRecord talk;
                CharacterKnowledge knowledge;
                lock (repo.SyncRoot)
                {
                    repo.Conversations.TryGetValue(repo.TalkId(partnerId), out talk);
                    repo.Knowledge.TryGetValue(partnerId, out knowledge);
                }
                if (talk != null)
                    await UpdateAsync(repo, talk.Summary, TurnLines(repo, partnerId, talk), 120, token).ConfigureAwait(false);
                if (knowledge != null)
                    await UpdateAsync(repo, knowledge.Summary, GameStore.MemoryLines(repo, partnerId), 100, token).ConfigureAwait(false);
                await UpdateAsync(repo, repo.Story.Revealed, GameStore.StoryLines(repo, full: true), 180, token).ConfigureAwait(false);
            }
            finally { Volatile.Write(ref _running, 0); }
        }

        private async Task UpdateAsync(WorldRepository repo, RollingSummary summary, List<string> lines, int words,
            CancellationToken token)
        {
            while (lines.Count - summary.Covered > Trigger)
            {
                int end = Math.Min(summary.Covered + MostPerCall, lines.Count - Keep);
                string source = string.Join("\n", new[] { summary.Text }
                    .Concat(lines.Skip(summary.Covered).Take(end - summary.Covered)));
                (string text, bool complete) = await _shortener.ShortenAsync(source, words, token).ConfigureAwait(false);
                if (!complete) return; // Never store a cut text; tried again after the next conversation.
                lock (repo.SyncRoot)
                {
                    summary.Text = text;
                    summary.Covered = end;
                }
            }
        }

        private static List<string> TurnLines(WorldRepository repo, string partnerId, ConversationRecord talk)
        {
            lock (repo.SyncRoot)
            {
                string partner = repo.Characters.TryGetValue(partnerId, out CharacterRecord character)
                    ? character.Name : repo.Campaign.CompanionName;
                string player = repo.Player?.Name ?? repo.Campaign.PlayerName;
                return talk.Turns.Select(t => GameStore.Mark(t.WorldMinute, t.Place) + ", " + (t.FromPlayer ? player : partner) + ": " + t.Text).ToList();
            }
        }
    }
}
