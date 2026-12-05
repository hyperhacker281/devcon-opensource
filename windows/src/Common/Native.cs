using System.Runtime.InteropServices;

namespace DevCon
{
    /// <summary>Win32 calls used by the host service and the tray.</summary>
    static class Native
    {
        // ---------------------------------------------------------------- power status
        [StructLayout(LayoutKind.Sequential)]
        public struct SYSTEM_POWER_STATUS
        {
            public byte ACLineStatus;          // 0 offline, 1 online, 255 unknown
            public byte BatteryFlag;           // 128 = no battery, 8 = charging, 255 unknown
            public byte BatteryLifePercent;    // 0..100, 255 unknown
            public byte SystemStatusFlag;
            public int BatteryLifeTime;
            public int BatteryFullLifeTime;
        }
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS status);

        // ---------------------------------------------------------------- sessions (WTS)
        public static readonly IntPtr WTS_CURRENT_SERVER_HANDLE = IntPtr.Zero;
        public const int WTSUserName = 5;
        public const int WTSSessionInfoEx = 25;

        [DllImport("kernel32.dll")]
        public static extern uint WTSGetActiveConsoleSessionId();

        [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool WTSQuerySessionInformationW(IntPtr hServer, uint sessionId, int infoClass, out IntPtr buffer, out int bytes);

        [DllImport("wtsapi32.dll")]
        public static extern void WTSFreeMemory(IntPtr memory);

        [DllImport("wtsapi32.dll", SetLastError = true)]
        public static extern bool WTSDisconnectSession(IntPtr hServer, uint sessionId, bool wait);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool LockWorkStation();

        /// <summary>User name signed in on the console session, or null (nobody / session 0).</summary>
        public static string ConsoleUser()
        {
            uint s = WTSGetActiveConsoleSessionId();
            if (s == 0xFFFFFFFF) return null;
            if (!WTSQuerySessionInformationW(WTS_CURRENT_SERVER_HANDLE, s, WTSUserName, out var buf, out _)) return null;
            try { var u = Marshal.PtrToStringUni(buf); return string.IsNullOrEmpty(u) ? null : u; }
            finally { WTSFreeMemory(buf); }
        }

        /// <summary>True when the console session is locked or nobody is signed in.</summary>
        public static bool ConsoleLocked()
        {
            uint s = WTSGetActiveConsoleSessionId();
            if (s == 0xFFFFFFFF || ConsoleUser() == null) return true;
            if (!WTSQuerySessionInformationW(WTS_CURRENT_SERVER_HANDLE, s, WTSSessionInfoEx, out var buf, out int bytes)) return false;
            try
            {
                // WTSINFOEXW { DWORD Level; (8-aligned union) WTSINFOEX_LEVEL1_W { ULONG SessionId; WTS_CONNECTSTATE_CLASS SessionState; LONG SessionFlags; ... } }
                if (bytes < 20 || Marshal.ReadInt32(buf, 0) != 1) return false;
                int flags = Marshal.ReadInt32(buf, 16);
                return flags == 0;                     // WTS_SESSIONSTATE_LOCK = 0, UNLOCK = 1, UNKNOWN = -1
            }
            finally { WTSFreeMemory(buf); }
        }

        // ---------------------------------------------------------------- power actions
        [DllImport("powrprof.dll", SetLastError = true)]
        public static extern bool SetSuspendState(bool hibernate, bool forceCritical, bool disableWakeEvent);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool InitiateSystemShutdownExW(string machineName, string message, uint timeout, bool forceAppsClosed, bool rebootAfterShutdown, uint reason);

        public const uint SHTDN_REASON_MAJOR_OTHER = 0x00000000;
        public const uint SHTDN_REASON_MINOR_OTHER = 0x00000000;
        public const uint SHTDN_REASON_FLAG_PLANNED = 0x80000000;

        [StructLayout(LayoutKind.Sequential)]
        struct LUID { public uint Low; public int High; }
        [StructLayout(LayoutKind.Sequential)]
        struct TOKEN_PRIVILEGES { public int Count; public LUID Luid; public int Attributes; }

        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool OpenProcessToken(IntPtr process, int access, out IntPtr token);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool LookupPrivilegeValueW(string system, string name, out LUID luid);
        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TOKEN_PRIVILEGES state, int len, IntPtr prev, IntPtr retLen);
        [DllImport("kernel32.dll")]
        static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll")]
        static extern bool CloseHandle(IntPtr h);

        /// <summary>Enables SeShutdownPrivilege on this process (SYSTEM has it, disabled).</summary>
        public static void EnableShutdownPrivilege()
        {
            const int TOKEN_ADJUST_PRIVILEGES = 0x20, TOKEN_QUERY = 0x8, SE_PRIVILEGE_ENABLED = 2;
            if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out var tok)) return;
            try
            {
                if (!LookupPrivilegeValueW(null, "SeShutdownPrivilege", out var luid)) return;
                var tp = new TOKEN_PRIVILEGES { Count = 1, Luid = luid, Attributes = SE_PRIVILEGE_ENABLED };
                AdjustTokenPrivileges(tok, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
            }
            finally { CloseHandle(tok); }
        }

        // ---------------------------------------------------------------- shell thumbnails
        [StructLayout(LayoutKind.Sequential)]
        public struct SIZE { public int cx; public int cy; }

        [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IShellItemImageFactory
        {
            [PreserveSig] int GetImage(SIZE size, int flags, out IntPtr phbm);
        }

        public const int SIIGBF_BIGGERSIZEOK = 0x1, SIIGBF_THUMBNAILONLY = 0x8;

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
        public static extern int SHCreateItemFromParsingName(string path, IntPtr pbc, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory ppv);

        [DllImport("gdi32.dll")]
        public static extern bool DeleteObject(IntPtr hObject);

        // ---------------------------------------------------------------- pipe client process
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetNamedPipeClientProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint processId);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr OpenProcess(uint access, bool inherit, uint processId);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, char[] name, ref uint size);

        /// <summary>Full image path (Win32 form) of the process at the other end of a server pipe, or null.</summary>
        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

        /// <summary>
        /// Account (SID, name) of the process at the other end of the pipe, read from its process token.
        /// (Impersonating the client only works after the server has read from the pipe, so it isn't used.)
        /// </summary>
        public static (string sid, string name) PipeClientUser(Microsoft.Win32.SafeHandles.SafePipeHandle pipe)
        {
            const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000, TOKEN_QUERY = 0x0008;
            if (!GetNamedPipeClientProcessId(pipe, out var pid) || pid == 0) return (null, null);
            var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero) return (null, null);
            try
            {
                if (!OpenProcessToken(h, TOKEN_QUERY, out var tok)) return (null, null);
                try
                {
                    using var id = new System.Security.Principal.WindowsIdentity(tok);
                    return (id.User?.Value, id.Name);
                }
                finally { CloseHandle(tok); }
            }
            finally { CloseHandle(h); }
        }

        public static string PipeClientImage(Microsoft.Win32.SafeHandles.SafePipeHandle pipe)
        {
            const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
            if (!GetNamedPipeClientProcessId(pipe, out var pid) || pid == 0) return null;
            var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero) return null;
            try
            {
                var buf = new char[32768];
                uint n = (uint)buf.Length;
                return QueryFullProcessImageNameW(h, 0, buf, ref n) && n > 0 ? new string(buf, 0, (int)n) : null;
            }
            finally { CloseHandle(h); }
        }

        // ---------------------------------------------------------------- final (link-resolved) paths
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern uint GetFinalPathNameByHandleW(Microsoft.Win32.SafeHandles.SafeFileHandle file, char[] path, uint size, uint flags);

        /// <summary>
        /// The real path of an existing file or folder with junctions, symbolic links and 8.3 short names resolved
        /// (GetFinalPathNameByHandle, drive-letter form); null if it can't be opened or isn't on a lettered local volume.
        /// </summary>
        public static string FinalPath(string path)
        {
            const uint FILE_READ_ATTRIBUTES = 0x80, SHARE_ALL = 7, OPEN_EXISTING = 3, FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
            using var h = CreateFileW(path, FILE_READ_ATTRIBUTES, SHARE_ALL, IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero);
            if (h.IsInvalid) return null;
            var buf = new char[1024];
            uint n = GetFinalPathNameByHandleW(h, buf, (uint)buf.Length, 0);
            if (n >= buf.Length)
            {
                buf = new char[n + 1];
                n = GetFinalPathNameByHandleW(h, buf, (uint)buf.Length, 0);
                if (n >= buf.Length) return null;
            }
            if (n == 0) return null;
            var s = new string(buf, 0, (int)n);
            if (s.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return null;
            if (s.StartsWith(@"\\?\")) s = s.Substring(4);
            if (s.Length < 3 || s[1] != ':' || s[2] != '\\') return null;
            return s;
        }
    }
}
