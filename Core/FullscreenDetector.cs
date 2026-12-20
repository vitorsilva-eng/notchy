using System.Runtime.InteropServices;
using System.Text;

namespace NotchPeninsula
{
    /// <summary>
    /// Notchy: "borderless windowed" full screen, which SHQueryUserNotificationState does not
    /// report. Games such as League of Legends run that way by default: a window with no title bar
    /// whose bounds cover the whole monitor. True when the foreground window is such a window on the
    /// island's monitor. Desktop, taskbar and Task View are ignored, and so are normal windows
    /// (they have a title bar, maximized or not), so a maximized browser keeps the island.
    /// Called from the render loop at most every 0.8 s; a handful of cheap user32 calls.
    /// </summary>
    internal static class FullscreenDetector
    {
        private const int GWL_STYLE = -16;
        private const long WS_CAPTION = 0x00C00000L;
        private const uint MONITOR_DEFAULTTONEAREST = 2;
        private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;

        private static readonly HashSet<string> IgnoredClasses = new(StringComparer.Ordinal)
        {
            "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
            "MultitaskingViewFrame", "XamlExplorerHostIslandWindow", "ForegroundStaging",
            "Windows.UI.Core.CoreWindow", "LockScreenControllerProxyWindow",
        };

        public static bool IsBorderlessFullscreen(IntPtr islandHwnd) => Covers(GetForegroundWindow(), islandHwnd, skipOwnProcess: true);

        /// <summary>The same test for any window (split out so it can be tested without taking the focus).</summary>
        internal static bool Covers(IntPtr fg, IntPtr islandHwnd, bool skipOwnProcess)
        {
            if (fg == IntPtr.Zero || fg == islandHwnd) return false;
            GetWindowThreadProcessId(fg, out uint pid);
            if (skipOwnProcess && pid == (uint)Environment.ProcessId) return false;   // our own windows (settings, plugin windows)
            if (!IsWindowVisible(fg) || IsIconic(fg)) return false;

            var cls = new StringBuilder(64);
            if (GetClassName(fg, cls, cls.Capacity) > 0 && IgnoredClasses.Contains(cls.ToString())) return false;

            long style = (long)GetWindowLongPtr(fg, GWL_STYLE);
            if ((style & WS_CAPTION) == WS_CAPTION) return false;   // a normal window, maximized or not

            IntPtr mon = MonitorFromWindow(fg, MONITOR_DEFAULTTONEAREST);
            if (islandHwnd != IntPtr.Zero && mon != MonitorFromWindow(islandHwnd, MONITOR_DEFAULTTONEAREST)) return false;

            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfo(mon, ref mi)) return false;
            if (DwmGetWindowAttribute(fg, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT r, Marshal.SizeOf<RECT>()) != 0
                && !GetWindowRect(fg, out r)) return false;

            return Covers(r, mi.rcMonitor);
        }

        internal static bool Covers(RECT w, RECT m)
            => w.Left <= m.Left && w.Top <= m.Top && w.Right >= m.Right && w.Bottom >= m.Bottom;

        [StructLayout(LayoutKind.Sequential)]
        internal struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO { public int cbSize; public RECT rcMonitor; public RECT rcWork; public uint dwFlags; }

        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hWnd, StringBuilder name, int max);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int index);
        [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hWnd, uint flags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(IntPtr hMon, ref MONITORINFO mi);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out RECT r);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hWnd, int attr, out RECT value, int size);
    }
}
