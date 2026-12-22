using System.Runtime.InteropServices;
using Notchy.Hub.Core;
using SkiaSharp;

namespace Notchy.Hub.Modules.Clipboard;

/// <summary>What was on the clipboard: text or an image (decoded), never both.</summary>
internal sealed record ClipContent(string? Text, SKBitmap? Image);

/// <summary>
/// Watches the clipboard with <c>AddClipboardFormatListener</c> on a message-only window that
/// lives on its own thread (blocked in GetMessage: no CPU while nothing is copied). Items marked
/// by password managers and similar apps as "keep out of history" are skipped
/// (ExcludeClipboardContentFromMonitorProcessing, CanIncludeInClipboardHistory = 0,
/// "Clipboard Viewer Ignore"), the same rules Windows' own Win+V history follows.
/// Copies made by Notchy itself are ignored too.
/// </summary>
internal sealed class ClipboardListener : IDisposable
{
    private const uint WM_CLIPBOARDUPDATE = 0x031D, WM_APP_STOP = 0x8001, WM_DESTROY = 0x0002;
    private const uint CF_UNICODETEXT = 13, CF_DIB = 8;
    private const int MaxTextChars = 20_000;
    private const long MaxImagePixels = 40_000_000;

    private static readonly uint FmtExclude = RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing");
    private static readonly uint FmtCanInclude = RegisterClipboardFormat("CanIncludeInClipboardHistory");
    private static readonly uint FmtViewerIgnore = RegisterClipboardFormat("Clipboard Viewer Ignore");

    private readonly Action<ClipContent> _onCopy;
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new();
    private WndProc? _proc;   // kept alive: the window calls it
    private IntPtr _hwnd;

    public ClipboardListener(Action<ClipContent> onCopy)
    {
        _onCopy = onCopy;
        _thread = new Thread(Run) { IsBackground = true, Name = "Notchy clipboard listener" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(5));
    }

    public long Skipped => Interlocked.Read(ref _skipped);
    private long _skipped;

    private void Run()
    {
        _proc = Proc;
        var wc = new WNDCLASSEX
        {
            cbSize = Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_proc),
            hInstance = GetModuleHandle(null),
            lpszClassName = "NotchyClipboardListener_" + Environment.ProcessId,
        };
        RegisterClassEx(ref wc);
        _hwnd = CreateWindowEx(0, wc.lpszClassName, "", 0, 0, 0, 0, 0, new IntPtr(-3) /* HWND_MESSAGE */, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
        if (_hwnd == IntPtr.Zero || !AddClipboardFormatListener(_hwnd))
        {
            HubLog.Warn($"[clip] listener could not start ({Marshal.GetLastWin32Error()})");
            _ready.Set();
            return;
        }
        _ready.Set();
        while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }
        UnregisterClass(wc.lpszClassName, wc.hInstance);
    }

    private IntPtr Proc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_CLIPBOARDUPDATE:
                try { OnUpdate(); }
                catch (Exception ex) { HubLog.Warn($"[clip] read failed: {ex.GetType().Name}"); }
                return IntPtr.Zero;
            case WM_APP_STOP:
                RemoveClipboardFormatListener(hwnd);
                DestroyWindow(hwnd);
                return IntPtr.Zero;
            case WM_DESTROY:
                PostQuitMessage(0);
                return IntPtr.Zero;
        }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private void OnUpdate()
    {
        if (GetClipboardSequenceNumber() == ClipboardWriter.LastOwnSequence) return;   // Notchy's own copy
        if (!OpenClipboardRetry(_hwnd)) return;
        ClipContent? content = null;
        try
        {
            if (IsExcluded()) { Interlocked.Increment(ref _skipped); return; }
            if (IsClipboardFormatAvailable(CF_UNICODETEXT))
            {
                string? text = ReadText();
                if (!string.IsNullOrWhiteSpace(text))
                    content = new ClipContent(text.Length > MaxTextChars ? text[..MaxTextChars] : text, null);
            }
            else if (IsClipboardFormatAvailable(CF_DIB))
            {
                var bmp = ReadDib();
                if (bmp != null) content = new ClipContent(null, bmp);
            }
        }
        finally { CloseClipboard(); }
        if (content != null) _onCopy(content);
    }

    /// <summary>What is on the clipboard now, when the user asks for it. The caller owns the image.</summary>
    internal static ClipContent? ReadNow()
    {
        if (!OpenClipboardRetry(IntPtr.Zero)) return null;
        try
        {
            if (IsClipboardFormatAvailable(CF_UNICODETEXT) && ReadText() is { } text && !string.IsNullOrWhiteSpace(text))
                return new ClipContent(text, null);
            return IsClipboardFormatAvailable(CF_DIB) && ReadDib() is { } bmp ? new ClipContent(null, bmp) : null;
        }
        finally { CloseClipboard(); }
    }

    private static bool IsExcluded()
    {
        if (FmtExclude != 0 && IsClipboardFormatAvailable(FmtExclude)) return true;
        if (FmtViewerIgnore != 0 && IsClipboardFormatAvailable(FmtViewerIgnore)) return true;
        if (FmtCanInclude != 0 && IsClipboardFormatAvailable(FmtCanInclude))
        {
            IntPtr h = GetClipboardData(FmtCanInclude);
            IntPtr p = h == IntPtr.Zero ? IntPtr.Zero : GlobalLock(h);
            if (p != IntPtr.Zero)
            {
                try { if (GlobalSize(h) >= 4 && Marshal.ReadInt32(p) == 0) return true; }
                finally { GlobalUnlock(h); }
            }
        }
        return false;
    }

    private static string? ReadText()
    {
        IntPtr h = GetClipboardData(CF_UNICODETEXT);
        if (h == IntPtr.Zero) return null;
        IntPtr p = GlobalLock(h);
        if (p == IntPtr.Zero) return null;
        try { return Marshal.PtrToStringUni(p); }
        finally { GlobalUnlock(h); }
    }

    /// <summary>CF_DIB → BMP file in memory → Skia decode (Skia reads BMP natively).</summary>
    private static SKBitmap? ReadDib()
    {
        IntPtr h = GetClipboardData(CF_DIB);
        if (h == IntPtr.Zero) return null;
        IntPtr p = GlobalLock(h);
        if (p == IntPtr.Zero) return null;
        try
        {
            int size = (int)GlobalSize(h);
            if (size < 40) return null;
            int headerSize = Marshal.ReadInt32(p);
            int width = Marshal.ReadInt32(p, 4), height = Math.Abs(Marshal.ReadInt32(p, 8));
            if (width <= 0 || height <= 0 || (long)width * height > MaxImagePixels) return null;
            short bitCount = Marshal.ReadInt16(p, 14);
            int compression = Marshal.ReadInt32(p, 16);
            int clrUsed = Marshal.ReadInt32(p, 32);
            int masks = compression == 3 /* BI_BITFIELDS */ && headerSize == 40 ? 12 : 0;
            int palette = bitCount <= 8 ? (clrUsed != 0 ? clrUsed : 1 << bitCount) * 4 : clrUsed * 4;
            int pixelOffset = 14 + headerSize + masks + palette;

            var file = new byte[14 + size];
            file[0] = (byte)'B'; file[1] = (byte)'M';
            BitConverter.GetBytes(file.Length).CopyTo(file, 2);
            BitConverter.GetBytes(pixelOffset).CopyTo(file, 10);
            Marshal.Copy(p, file, 14, size);
            return SKBitmap.Decode(file);
        }
        finally { GlobalUnlock(h); }
    }

    internal static bool OpenClipboardRetry(IntPtr owner)
    {
        for (int i = 0; i < 10; i++)
        {
            if (OpenClipboard(owner)) return true;
            Thread.Sleep(15);   // another app holds it for a moment
        }
        return false;
    }

    public void Dispose()
    {
        if (_hwnd != IntPtr.Zero) PostMessage(_hwnd, WM_APP_STOP, IntPtr.Zero, IntPtr.Zero);
        _thread.Join(TimeSpan.FromSeconds(2));
        _ready.Dispose();
    }

    // ---- Win32 ----

    private delegate IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public int cbSize; public uint style; public IntPtr lpfnWndProc; public int cbClsExtra; public int cbWndExtra;
        public IntPtr hInstance; public IntPtr hIcon; public IntPtr hCursor; public IntPtr hbrBackground;
        public string? lpszMenuName; public string lpszClassName; public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam; public IntPtr lParam; public uint time; public int x; public int y; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool UnregisterClass(string cls, IntPtr hInstance);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(int exStyle, string cls, string name, int style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern int GetMessage(out MSG msg, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref MSG msg);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int code);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool AddClipboardFormatListener(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormat(string name);
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool OpenClipboard(IntPtr owner);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern IntPtr GetClipboardData(uint format);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr h);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr h);
    [DllImport("kernel32.dll")] private static extern UIntPtr GlobalSize(IntPtr h);
}
