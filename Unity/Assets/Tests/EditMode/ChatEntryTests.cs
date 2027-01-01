using EchoCradle.Rpg;
using NUnit.Framework;
using UnityEngine;

namespace EchoCradle.Tests
{
    public sealed class ChatEntryTests
    {
        [TestCase(EventType.KeyDown, KeyCode.Return, ExpectedResult = true)]
        [TestCase(EventType.KeyDown, KeyCode.KeypadEnter, ExpectedResult = true)]
        [TestCase(EventType.KeyUp, KeyCode.Return, ExpectedResult = false)]
        [TestCase(EventType.Used, KeyCode.Return, ExpectedResult = false)] // after the text field took it
        [TestCase(EventType.KeyDown, KeyCode.None, ExpectedResult = false)] // the newline character that follows
        [TestCase(EventType.KeyDown, KeyCode.A, ExpectedResult = false)]
        public bool BothEnterKeysCountOnce(EventType type, KeyCode key) =>
            ChatEntry.IsEnter(new Event { type = type, keyCode = key });

        [TestCase(false, true, true, "hello", ExpectedResult = ChatEntry.Action.Send)]
        [TestCase(true, false, true, "hello", ExpectedResult = ChatEntry.Action.Send)]
        [TestCase(false, false, true, "hello", ExpectedResult = ChatEntry.Action.None)]
        [TestCase(false, true, false, "hello", ExpectedResult = ChatEntry.Action.None)] // busy: the text stays
        [TestCase(false, true, true, " ", ExpectedResult = ChatEntry.Action.Close)]
        [TestCase(false, true, false, "", ExpectedResult = ChatEntry.Action.Close)]
        [TestCase(true, false, true, "", ExpectedResult = ChatEntry.Action.None)]
        public ChatEntry.Action EnterSendsTextAndClosesAnEmptyBox(bool button, bool enter, bool canSend, string text) =>
            ChatEntry.Decide(button, enter, canSend, text);
    }
}
