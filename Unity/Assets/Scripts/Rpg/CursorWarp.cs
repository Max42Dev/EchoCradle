using System.Runtime.InteropServices;
using UnityEngine;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// Moves the OS cursor to the centre of the game window (Windows). Mouse look uses it instead
    /// of <see cref="CursorLockMode.Locked"/> so it also works over remote desktops that send
    /// absolute pointer positions (see <see cref="MouseLookPointer"/>).
    /// </summary>
    public static class CursorWarp
    {
#if UNITY_STANDALONE_WIN || UNITY_EDITOR_WIN
        public const bool Supported = true;

        [StructLayout(LayoutKind.Sequential)]
        private struct Point
        {
            public int X;
            public int Y;
        }

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out Point point);

        [DllImport("user32.dll")]
        private static extern bool SetCursorPos(int x, int y);

        /// <summary>Warps by the offset between the cursor's window position and the window centre.</summary>
        public static void ToWindowCenter()
        {
            if (!GetCursorPos(out Point screen)) return;
            Vector3 window = Input.mousePosition; // origin bottom-left; screen coordinates grow downwards
            int dx = Mathf.RoundToInt(Screen.width * 0.5f - window.x);
            int dy = Mathf.RoundToInt(Screen.height * 0.5f - window.y);
            SetCursorPos(screen.X + dx, screen.Y - dy);
        }
#else
        public const bool Supported = false;

        public static void ToWindowCenter() { }
#endif
    }
}
