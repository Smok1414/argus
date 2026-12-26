using System.Runtime.InteropServices;

namespace Argus.Core;

/// <summary>
/// Process integrity levels. Windows (UIPI) silently drops synthetic clicks and keys aimed at a window that runs with
/// higher privileges than the sender — SendInput still reports success. So the server must know, and say so, instead
/// of "clicking" into nothing.
/// </summary>
public static class Elevation
{
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool GetTokenInformation(IntPtr token, int cls, IntPtr info, int len, out int retLen);
    [DllImport("advapi32.dll")] private static extern IntPtr GetSidSubAuthorityCount(IntPtr sid);
    [DllImport("advapi32.dll")] private static extern IntPtr GetSidSubAuthority(IntPtr sid, uint index);
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();

    private const uint TOKEN_QUERY = 0x0008;
    private const int TokenIntegrityLevel = 25;
    private const int HighIntegrity = 0x3000;

    private static readonly Dictionary<uint, (bool above, long tick)> Cache = [];

    /// <summary>This server's own integrity level (0x2000 = medium, 0x3000 = high / elevated).</summary>
    public static readonly int Own = Level(GetCurrentProcess(), out _) ?? 0x2000;

    public static bool WeAreElevated => Own >= HighIntegrity;

    private static int? Level(IntPtr process, out bool denied)
    {
        denied = false;
        if (!OpenProcessToken(process, TOKEN_QUERY, out var token)) { denied = Marshal.GetLastWin32Error() == 5; return null; }
        try
        {
            GetTokenInformation(token, TokenIntegrityLevel, IntPtr.Zero, 0, out int len);
            if (len <= 0) return null;
            var buf = Marshal.AllocHGlobal(len);
            try
            {
                if (!GetTokenInformation(token, TokenIntegrityLevel, buf, len, out _)) return null;
                IntPtr sid = Marshal.ReadIntPtr(buf); // TOKEN_MANDATORY_LABEL.Label.Sid
                int count = Marshal.ReadByte(GetSidSubAuthorityCount(sid));
                return count > 0 ? Marshal.ReadInt32(GetSidSubAuthority(sid, (uint)(count - 1))) : null;
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        finally { Native.CloseHandle(token); }
    }

    /// <summary>Does that process run as administrator? For the elevated helper, which may read every token.</summary>
    internal static bool IsAdmin(uint pid)
    {
        var h = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return false;
        try { return Level(h, out bool denied) is int lvl ? lvl >= HighIntegrity : denied; }
        finally { Native.CloseHandle(h); }
    }

    /// <summary>True when input from this server to that process would be blocked (it runs with higher privileges).</summary>
    public static bool AboveUs(uint pid)
    {
        if (WeAreElevated) return false;
        lock (Cache)
            if (Cache.TryGetValue(pid, out var c) && Environment.TickCount64 - c.tick < 30_000) return c.above;
        bool above = false;
        var h = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h != IntPtr.Zero)
        {
            // A medium-integrity caller is refused the token of an elevated process: that refusal is the answer.
            try { above = Level(h, out bool denied) is int lvl ? lvl > Own : denied; }
            finally { Native.CloseHandle(h); }
        }
        lock (Cache) Cache[pid] = (above, Environment.TickCount64);
        return above;
    }
}
