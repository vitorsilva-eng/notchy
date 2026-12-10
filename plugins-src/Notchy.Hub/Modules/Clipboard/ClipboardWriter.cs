using System.Runtime.InteropServices;
using SkiaSharp;

namespace Notchy.Hub.Modules.Clipboard;

/// <summary>
/// Puts text or an image on the Windows clipboard. Remembers the clipboard sequence number of
/// its own writes so the history listener does not record them again.
/// </summary>
internal static class ClipboardWriter
{
    private const uint CF_UNICODETEXT = 13, CF_DIB = 8, GMEM_MOVEABLE = 0x0002;

    private static uint _lastOwnSequence;
    public static uint LastOwnSequence => Volatile.Read(ref _lastOwnSequence);

    public static bool SetText(string text) => SetData(CF_UNICODETEXT, System.Text.Encoding.Unicode.GetBytes(text + "\0"));

    /// <summary>As a 32-bit top-down CF_DIB, which every app that pastes images understands.</summary>
    public static bool SetImage(SKBitmap bitmap)
    {
        using var bgra = bitmap.ColorType == SKColorType.Bgra8888 ? null : bitmap.Copy(SKColorType.Bgra8888);
        var src = bgra ?? bitmap;
        int w = src.Width, h = src.Height;
        var dib = new byte[40 + w * h * 4];
        BitConverter.GetBytes(40).CopyTo(dib, 0);
        BitConverter.GetBytes(w).CopyTo(dib, 4);
        BitConverter.GetBytes(-h).CopyTo(dib, 8);       // negative height = top-down rows
        BitConverter.GetBytes((short)1).CopyTo(dib, 12);
        BitConverter.GetBytes((short)32).CopyTo(dib, 14);
        BitConverter.GetBytes(w * h * 4).CopyTo(dib, 20);
        Marshal.Copy(src.GetPixels(), dib, 40, w * h * 4);
        return SetData(CF_DIB, dib);
    }

    private static bool SetData(uint format, byte[] data)
    {
        if (!ClipboardListener.OpenClipboardRetry(IntPtr.Zero)) return false;
        try
        {
            if (!EmptyClipboard()) return false;
            IntPtr h = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)data.Length);
            if (h == IntPtr.Zero) return false;
            IntPtr p = GlobalLock(h);
            Marshal.Copy(data, 0, p, data.Length);
            GlobalUnlock(h);
            if (SetClipboardData(format, h) == IntPtr.Zero) return false;   // on success Windows owns h
            Volatile.Write(ref _lastOwnSequence, GetClipboardSequenceNumber());
            return true;
        }
        finally { CloseClipboard(); }
    }

    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern bool EmptyClipboard();
    [DllImport("user32.dll")] private static extern IntPtr SetClipboardData(uint format, IntPtr h);
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr h);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr h);
}
