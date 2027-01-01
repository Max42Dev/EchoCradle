namespace EchoCradle.Rpg
{
    /// <summary>
    /// Whether the player wants mouse look, and what Esc, Tab and a left click do to it. Esc frees
    /// the cursor; Esc again or a click into the 3D world takes the mouse back, and that click does
    /// nothing else. Plain C# so it is unit-testable; the controller reads the input and captures
    /// the cursor (see <see cref="ThirdPersonCamera.ShouldCaptureCursor"/>).
    /// </summary>
    public sealed class MouseLookMode
    {
        public enum EscapeAction { None, LeaveTextField, ClosePanel }

        public enum ClickAction { None, SelectAtCrosshair, SelectAtCursor, Recapture }

        public bool Enabled { get; private set; } = true;

        public void Reset() => Enabled = true;

        /// <summary>Esc leaves the innermost thing first: a text field, then an open panel, then mouse look.</summary>
        public EscapeAction Escape(bool typing, bool panelOpen)
        {
            if (typing) return EscapeAction.LeaveTextField;
            if (panelOpen)
            {
                Enabled = true; // Closing the panel leads back into the game.
                return EscapeAction.ClosePanel;
            }
            Enabled = !Enabled;
            return EscapeAction.None;
        }

        /// <summary>Tab. An open panel keeps the cursor free anyway, so nothing changes unseen behind it.</summary>
        public void Toggle(bool panelOpen)
        {
            if (!panelOpen) Enabled = !Enabled;
        }

        /// <summary>
        /// A left click that hit no HUD control. <paramref name="wasCaptured"/> is the state before
        /// this frame, so the click that brings the window back to the front selects nothing either.
        /// An open panel or held Alt keeps the cursor free: then a click selects what it points at.
        /// </summary>
        public ClickAction Click(bool wasCaptured, bool overWorld, bool panelOpen, bool freeCursorHeld)
        {
            if (wasCaptured) return ClickAction.SelectAtCrosshair;
            if (!overWorld) return ClickAction.None;
            if (panelOpen || freeCursorHeld) return ClickAction.SelectAtCursor;
            Enabled = true;
            return ClickAction.Recapture;
        }
    }
}
