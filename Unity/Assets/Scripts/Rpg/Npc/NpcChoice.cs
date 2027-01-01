using System;
using System.Collections.Generic;

namespace EchoCradle.Rpg
{
    /// <summary>From the chances of the decision model to one choice.</summary>
    public static class NpcChoice
    {
        /// <summary>
        /// Draws by chance, with a roll in [0, 1). Options far less likely than the best one
        /// (<paramref name="minShare"/> of it) never happen: together they would be common, and look mad.
        /// </summary>
        public static NpcOption Pick(IReadOnlyList<NpcOption> options, IReadOnlyList<double> chances, double roll, double minShare)
        {
            double best = 0, total = 0;
            foreach (double chance in chances) best = Math.Max(best, chance);
            foreach (double chance in chances) if (chance >= best * minShare) total += chance;
            double left = roll * total;
            NpcOption last = options[0];
            for (int i = 0; i < options.Count; i++)
            {
                if (chances[i] < best * minShare || chances[i] <= 0) continue;
                last = options[i];
                left -= chances[i];
                if (left < 0) break;
            }
            return last;
        }

        /// <summary>Chances without a model: people stroll, greet and run from danger; enemies attack.</summary>
        public static double[] Scripted(IReadOnlyList<NpcOption> options, bool isHostile, string attackerId)
        {
            var chances = new double[options.Count];
            for (int i = 0; i < chances.Length; i++)
            {
                NpcOption option = options[i];
                bool struckByIt = option.TargetId.Length > 0 && option.TargetId == attackerId;
                switch (option.Action)
                {
                    case NpcAction.Wander: chances[i] = 0.4; break;
                    case NpcAction.Idle: chances[i] = 0.3; break;
                    case NpcAction.MoveTo: chances[i] = 0.1; break;
                    case NpcAction.Greet: chances[i] = isHostile ? 0 : 0.2; break;
                    case NpcAction.Attack: chances[i] = isHostile ? 3 : 0; break;
                    case NpcAction.Flee: chances[i] = struckByIt && !isHostile ? 6 : 0; break;
                }
            }
            return chances;
        }
    }
}
