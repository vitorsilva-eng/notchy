using System.Runtime.InteropServices;
using System.Text;

namespace Notchy.Hub.Core;

/// <summary>
/// Secrets (API keys, OAuth refresh tokens) in Windows Credential Manager, as generic credentials
/// named "Notchy/&lt;module&gt;/&lt;name&gt;". Windows encrypts them with the user's login (DPAPI), they
/// never touch the registry or our own files, and the user can see or delete them under
/// Control Panel → Credential Manager → Windows Credentials.
/// </summary>
internal sealed class TokenVault
{
    private const string Prefix = "Notchy/";
    private const int CRED_TYPE_GENERIC = 1;
    private const int CRED_PERSIST_LOCAL_MACHINE = 2;
    private const int ERROR_NOT_FOUND = 1168;
    private const int MaxBlobBytes = 5 * 512;   // CRED_MAX_CREDENTIAL_BLOB_SIZE

    internal static string TargetName(string module, string name) => $"{Prefix}{module}/{name}";

    /// <summary>Returns the stored secret, or null when there is none.</summary>
    public string? Read(string module, string name)
    {
        if (!CredReadW(TargetName(module, name), CRED_TYPE_GENERIC, 0, out IntPtr p))
        {
            int err = Marshal.GetLastWin32Error();
            if (err != ERROR_NOT_FOUND) HubLog.Warn($"vault read {module}/{name} failed ({err})");
            return null;
        }
        try
        {
            var cred = Marshal.PtrToStructure<CREDENTIAL>(p);
            if (cred.CredentialBlob == IntPtr.Zero || cred.CredentialBlobSize == 0) return "";
            return Marshal.PtrToStringUni(cred.CredentialBlob, (int)cred.CredentialBlobSize / 2);
        }
        finally { CredFree(p); }
    }

    public bool Has(string module, string name) => !string.IsNullOrEmpty(Read(module, name));

    /// <summary>Stores (or replaces) a secret. Returns false if Windows refused it.</summary>
    public bool Write(string module, string name, string secret)
    {
        byte[] blob = Encoding.Unicode.GetBytes(secret);
        if (blob.Length > MaxBlobBytes)
        {
            HubLog.Warn($"vault write {module}/{name}: secret too long ({blob.Length} bytes)");
            return false;
        }
        IntPtr mem = Marshal.AllocHGlobal(Math.Max(blob.Length, 1));
        try
        {
            Marshal.Copy(blob, 0, mem, blob.Length);
            var cred = new CREDENTIAL
            {
                Type = CRED_TYPE_GENERIC,
                TargetName = TargetName(module, name),
                CredentialBlobSize = (uint)blob.Length,
                CredentialBlob = mem,
                Persist = CRED_PERSIST_LOCAL_MACHINE,
                UserName = Environment.UserName,
                Comment = "Notchy",
            };
            if (CredWriteW(ref cred, 0)) return true;
            HubLog.Warn($"vault write {module}/{name} failed ({Marshal.GetLastWin32Error()})");
            return false;
        }
        finally
        {
            // Clear our copy of the secret before releasing the buffer.
            for (int i = 0; i < blob.Length; i++) Marshal.WriteByte(mem, i, 0);
            Array.Clear(blob);
            Marshal.FreeHGlobal(mem);
        }
    }

    public void Delete(string module, string name)
    {
        if (!CredDeleteW(TargetName(module, name), CRED_TYPE_GENERIC, 0))
        {
            int err = Marshal.GetLastWin32Error();
            if (err != ERROR_NOT_FOUND) HubLog.Warn($"vault delete {module}/{name} failed ({err})");
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CREDENTIAL
    {
        public uint Flags;
        public int Type;
        public string TargetName;
        public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public int Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string? UserName;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredReadW(string target, int type, int flags, out IntPtr credential);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWriteW(ref CREDENTIAL credential, int flags);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDeleteW(string target, int type, int flags);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr buffer);
}
