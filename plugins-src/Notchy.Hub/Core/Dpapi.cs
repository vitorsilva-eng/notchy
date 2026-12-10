using System.Runtime.InteropServices;

namespace Notchy.Hub.Core;

/// <summary>
/// Windows DPAPI (CryptProtectData, current user): what the Hub stores on disk that the user
/// copied or typed is encrypted with their Windows login, so another account or a copied disk
/// cannot read it.
/// </summary>
internal static class Dpapi
{
    private const int CRYPTPROTECT_UI_FORBIDDEN = 0x1;

    public static byte[] Protect(ReadOnlySpan<byte> plain) => Run(plain, protect: true);

    /// <summary>Returns null when the data cannot be decrypted (another user, corrupt file).</summary>
    public static byte[]? Unprotect(ReadOnlySpan<byte> cipher)
    {
        try { return Run(cipher, protect: false); }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }

    private static byte[] Run(ReadOnlySpan<byte> input, bool protect)
    {
        IntPtr inPtr = Marshal.AllocHGlobal(Math.Max(1, input.Length));
        try
        {
            CopyIn(input, inPtr);
            var inBlob = new DATA_BLOB { cbData = input.Length, pbData = inPtr };
            bool ok = protect
                ? CryptProtectData(ref inBlob, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out var outBlob)
                : CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out outBlob);
            if (!ok) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                var result = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
                if (!protect) Zero(outBlob.pbData, outBlob.cbData);
                return result;
            }
            finally { LocalFree(outBlob.pbData); }
        }
        finally
        {
            Zero(inPtr, input.Length);
            Marshal.FreeHGlobal(inPtr);
        }
    }

    private static void CopyIn(ReadOnlySpan<byte> src, IntPtr dst)
    {
        const int chunk = 64 * 1024;
        for (int off = 0; off < src.Length; off += chunk)
        {
            var part = src.Slice(off, Math.Min(chunk, src.Length - off)).ToArray();
            Marshal.Copy(part, 0, dst + off, part.Length);
        }
    }

    private static void Zero(IntPtr p, int length)
    {
        if (p == IntPtr.Zero || length <= 0) return;
        var zeros = new byte[Math.Min(length, 64 * 1024)];
        for (int off = 0; off < length; off += zeros.Length)
            Marshal.Copy(zeros, 0, p + off, Math.Min(zeros.Length, length - off));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB { public int cbData; public IntPtr pbData; }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(ref DATA_BLOB pDataIn, string? szDataDescr, IntPtr pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", SetLastError = true)]
    private static extern bool CryptUnprotectData(ref DATA_BLOB pDataIn, IntPtr ppszDataDescr, IntPtr pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DATA_BLOB pDataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);
}
