using System;
using EchoCradle.Orchestration;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// The local AI gave no answer. Nothing was made up in its place and nothing was stored, so the player can
    /// try again. The message is meant to be read by the player.
    /// </summary>
    public sealed class NoAnswerException : Exception
    {
        private NoAnswerException(string message, Exception inner = null) : base(message, inner) { }

        public static NoAnswerException NotRunning() =>
            new NoAnswerException("Model not found: the local AI is not running. Try again when it is ready.");

        public static NoAnswerException Empty() => new NoAnswerException("The model gave no answer. Try again.");

        /// <summary>For the player: what went wrong, and whether trying again helps.</summary>
        public static NoAnswerException Because(Exception error)
        {
            if (error is NoAnswerException known) return known;
            string code = (error as OrchestratorException)?.Code ?? "";
            switch (code)
            {
                case "ORCHESTRATOR_NOT_RUNNING":
                case "CONNECT_FAILED":
                case "TRANSPORT_ERROR":
                case "ORCHESTRATOR_STOPPED":
                    return NotRunning();
                case "NO_ELIGIBLE_PIPELINE":
                case "UNKNOWN_PIPELINE":
                case "INELIGIBLE_PIPELINE":
                case "ASSET_NOT_READY":
                case "INSUFFICIENT_RESOURCES":
                case "UNSUPPORTED_CAPABILITY":
                    return new NoAnswerException("Model not found: none of the PCs in this game can run it. (" + code + ")", error);
            }
            return new NoAnswerException("No answer. Try again. (" + (code.Length > 0 ? code : error.GetType().Name) + ")", error);
        }
    }
}
