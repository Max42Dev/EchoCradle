namespace EchoCradle.Rpg
{
    /// <summary>One thing an NPC can choose: an action, and whom or what it is aimed at.</summary>
    public readonly struct NpcOption
    {
        /// <summary>What the decision model reads and answers with, for example "greet Mara".</summary>
        public readonly string Name;
        public readonly string Text;
        public readonly NpcAction Action;
        /// <summary>A character, thing or item; empty for actions without a target.</summary>
        public readonly string TargetId;

        public NpcOption(string name, string text, NpcAction action, string targetId = "")
        {
            Name = name;
            Text = text;
            Action = action;
            TargetId = targetId;
        }
    }
}
