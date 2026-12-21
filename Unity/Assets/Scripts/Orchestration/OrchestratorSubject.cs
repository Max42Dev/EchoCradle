namespace EchoCradle.Orchestration
{
    /// <summary>
    /// What an <c>image_to_3d</c> job models. The orchestrator makes each with its own
    /// pipeline: objects as several jobs at once (Dust), living subjects with the
    /// reconstruction that the animation chain can rig.
    /// </summary>
    public enum OrchestratorSubject
    {
        /// <summary>Props, items, furniture, structures: static models.</summary>
        Object,
        /// <summary>Characters and creatures; only these can be animated.</summary>
        Living
    }

    internal static class OrchestratorSubjects
    {
        internal static string Wire(OrchestratorSubject subject)
        {
            switch (subject)
            {
                case OrchestratorSubject.Object: return "object";
                case OrchestratorSubject.Living: return "living";
                default: throw new OrchestratorException("INVALID_SPEC");
            }
        }
    }
}
