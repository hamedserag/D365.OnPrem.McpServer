using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace D365.OnPrem.McpServer.Config
{
    /// <summary>Windows Credential Manager (generic credentials), current user only.</summary>
    public static class CredentialStore
    {
        private const int CRED_TYPE_GENERIC = 1;
        private const int CRED_PERSIST_LOCAL_MACHINE = 2;
        private const int ERROR_NOT_FOUND = 1168;

        public static string TargetFor(string profileName) => "D365McpServer:" + profileName;

        public static void Save(string target, string userName, string secret)
        {
            if (string.IsNullOrEmpty(secret)) throw new ArgumentException("Password is empty.");
            var blob = Encoding.Unicode.GetBytes(secret);
            var cred = new CREDENTIAL
            {
                Type = CRED_TYPE_GENERIC,
                TargetName = target,
                UserName = userName ?? string.Empty,
                CredentialBlobSize = blob.Length,
                CredentialBlob = Marshal.AllocCoTaskMem(blob.Length),
                Persist = CRED_PERSIST_LOCAL_MACHINE
            };
            try
            {
                Marshal.Copy(blob, 0, cred.CredentialBlob, blob.Length);
                if (!CredWrite(ref cred, 0)) throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            finally
            {
                Array.Clear(blob, 0, blob.Length);
                Marshal.FreeCoTaskMem(cred.CredentialBlob);
            }
        }

        public static string Read(string target)
        {
            if (!CredRead(target, CRED_TYPE_GENERIC, 0, out var ptr))
            {
                var err = Marshal.GetLastWin32Error();
                if (err == ERROR_NOT_FOUND) return null;
                throw new Win32Exception(err);
            }
            try
            {
                var cred = (CREDENTIAL)Marshal.PtrToStructure(ptr, typeof(CREDENTIAL));
                if (cred.CredentialBlob == IntPtr.Zero || cred.CredentialBlobSize == 0) return null;
                return Marshal.PtrToStringUni(cred.CredentialBlob, cred.CredentialBlobSize / 2);
            }
            finally
            {
                CredFree(ptr);
            }
        }

        public static bool Exists(string target)
        {
            try { return Read(target) != null; }
            catch { return false; }
        }

        public static void Delete(string target)
        {
            if (!CredDelete(target, CRED_TYPE_GENERIC, 0))
            {
                var err = Marshal.GetLastWin32Error();
                if (err != ERROR_NOT_FOUND) throw new Win32Exception(err);
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct CREDENTIAL
        {
            public int Flags;
            public int Type;
            public string TargetName;
            public string Comment;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
            public int CredentialBlobSize;
            public IntPtr CredentialBlob;
            public int Persist;
            public int AttributeCount;
            public IntPtr Attributes;
            public string TargetAlias;
            public string UserName;
        }

        [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CredWrite(ref CREDENTIAL credential, int flags);

        [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CredRead(string target, int type, int flags, out IntPtr credential);

        [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CredDelete(string target, int type, int flags);

        [DllImport("advapi32.dll", SetLastError = false)]
        private static extern void CredFree(IntPtr buffer);
    }
}
