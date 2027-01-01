using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>What Enter and the send button do in the text boxes: interview, game bar and God mode.</summary>
    public static class ChatEntry
    {
        public enum Action { None, Send, Close }

        /// <summary>
        /// Enter or keypad Enter goes down. Ask before the text field is drawn: a focused field
        /// uses the event up, and afterwards it is no key press any more.
        /// </summary>
        public static bool IsEnter(Event current) =>
            current.type == EventType.KeyDown &&
            (current.keyCode == KeyCode.Return || current.keyCode == KeyCode.KeypadEnter);

        /// <summary>
        /// Text is sent only when something can take it, and stays in the box otherwise. Enter on
        /// an empty line asks to close the box (only the game bar does that).
        /// </summary>
        public static Action Decide(bool buttonPressed, bool enterInBox, bool canSend, string text)
        {
            if (!buttonPressed && !enterInBox) return Action.None;
            if (string.IsNullOrWhiteSpace(text)) return enterInBox ? Action.Close : Action.None;
            return canSend ? Action.Send : Action.None;
        }
    }
}
