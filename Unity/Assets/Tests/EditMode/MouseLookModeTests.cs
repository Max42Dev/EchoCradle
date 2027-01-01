using EchoCradle.Rpg;
using NUnit.Framework;

namespace EchoCradle.Tests
{
    public sealed class MouseLookModeTests
    {
        private MouseLookMode _mode;

        [SetUp]
        public void SetUp() => _mode = new MouseLookMode();

        [Test]
        public void EscFreesTheCursorAndEscAgainTakesItBack()
        {
            Assert.That(_mode.Enabled, Is.True);
            Assert.That(_mode.Escape(false, false), Is.EqualTo(MouseLookMode.EscapeAction.None));
            Assert.That(_mode.Enabled, Is.False);
            _mode.Escape(false, false);
            Assert.That(_mode.Enabled, Is.True);
        }

        [Test]
        public void AClickIntoTheWorldTakesTheMouseBackAndSelectsNothing()
        {
            _mode.Escape(false, false);
            Assert.That(_mode.Click(false, true, false, false), Is.EqualTo(MouseLookMode.ClickAction.Recapture));
            Assert.That(_mode.Enabled, Is.True);
            Assert.That(_mode.Click(true, true, false, false), Is.EqualTo(MouseLookMode.ClickAction.SelectAtCrosshair),
                "the next click selects again");
        }

        [Test]
        public void AClickOnTheHudKeepsTheCursorFree()
        {
            _mode.Escape(false, false);
            Assert.That(_mode.Click(false, false, false, false), Is.EqualTo(MouseLookMode.ClickAction.None));
            Assert.That(_mode.Enabled, Is.False);
        }

        [Test]
        public void TheClickThatFocusesTheWindowSelectsNothing()
        {
            // Mouse look stayed wanted while the window was in the background; the cursor was not captured.
            Assert.That(_mode.Click(false, true, false, false), Is.EqualTo(MouseLookMode.ClickAction.Recapture));
            Assert.That(_mode.Enabled, Is.True);
        }

        [TestCase(true, false)] // panel open
        [TestCase(false, true)] // Alt held
        public void WhileThePanelOrAltKeepsTheCursorFreeAClickSelectsUnderIt(bool panelOpen, bool altHeld)
        {
            _mode.Escape(false, false);
            Assert.That(_mode.Click(false, true, panelOpen, altHeld), Is.EqualTo(MouseLookMode.ClickAction.SelectAtCursor));
            Assert.That(_mode.Enabled, Is.False);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void EscInATextFieldOnlyLeavesIt(bool panelOpen)
        {
            Assert.That(_mode.Escape(true, panelOpen), Is.EqualTo(MouseLookMode.EscapeAction.LeaveTextField));
            Assert.That(_mode.Enabled, Is.True);
            _mode.Toggle(false);
            _mode.Escape(true, panelOpen);
            Assert.That(_mode.Enabled, Is.False, "the cursor stays as it was");
        }

        [TestCase(true)]
        [TestCase(false)]
        public void EscClosesAPanelAndLeadsBackToMouseLook(bool freedBefore)
        {
            if (freedBefore) _mode.Escape(false, false);
            Assert.That(_mode.Escape(false, true), Is.EqualTo(MouseLookMode.EscapeAction.ClosePanel));
            Assert.That(_mode.Enabled, Is.True);
        }

        [Test]
        public void TabTogglesExceptBehindAPanel()
        {
            _mode.Toggle(false);
            Assert.That(_mode.Enabled, Is.False);
            _mode.Toggle(true);
            Assert.That(_mode.Enabled, Is.False);
            _mode.Toggle(false);
            Assert.That(_mode.Enabled, Is.True);
        }

        [Test]
        public void ANewGameStartsWithMouseLook()
        {
            _mode.Escape(false, false);
            _mode.Reset();
            Assert.That(_mode.Enabled, Is.True);
        }
    }
}
