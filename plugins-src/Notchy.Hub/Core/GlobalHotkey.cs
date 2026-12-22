using System.Runtime.InteropServices;

namespace Notchy.Hub.Core;

/// <summary>
/// One system-wide hotkey on its own thread, blocked in GetMessage (no CPU until it is pressed).
/// The callback runs on that thread, which keeps pumping messages, so it may create windows.
/// </summary>
internal sealed class GlobalHotkey : IDisposable
{
    public const uint Alt = 0x1, Ctrl = 0x2;
    private const uint NoRepeat = 0x4000, WM_HOTKEY = 0x0312, WM_QUIT = 0x0012;

    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new();
    private uint _threadId;

    public GlobalHotkey(uint modifiers, uint key, Action pressed)
    {
        _thread = new Thread(() => Run(modifiers, key, pressed)) { IsBackground = true, Name = "Notchy hotkey" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(2));
    }

    /// <summary>False when another program already owns the combination.</summary>
    public bool Registered { get; private set; }

    private void Run(uint modifiers, uint key, Action pressed)
    {
        _threadId = GetCurrentThreadId();
        PeekMessage(out _, IntPtr.Zero, 0, 0, 0);   // creates this thread's message queue
        Registered = RegisterHotKey(IntPtr.Zero, 1, modifiers | NoRepeat, key);
        _ready.Set();
        if (!Registered) return;
        while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            if (msg.message == WM_HOTKEY)
            {
                try { pressed(); } catch (Exception ex) { HubLog.Error("hotkey", ex); }
                continue;
            }
            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }
        UnregisterHotKey(IntPtr.Zero, 1);
    }

    public void Dispose()
    {
        if (_thread.IsAlive) PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        if (Thread.CurrentThread != _thread) _thread.Join(TimeSpan.FromSeconds(1));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam; public IntPtr lParam; public uint time; public int x; public int y; }

    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hwnd, int id);
    [DllImport("user32.dll")] private static extern int GetMessage(out MSG msg, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool PeekMessage(out MSG msg, IntPtr hwnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref MSG msg);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint thread, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
}
