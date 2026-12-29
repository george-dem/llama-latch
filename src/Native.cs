using System.Runtime.InteropServices;
using System.Text;

namespace Latch;

/// <summary>Asks Windows who owns a connection, and what that process is.</summary>
static class Native
{
    [DllImport("iphlpapi.dll")] static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool order, int family, int cls, uint reserved);
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageNameW(IntPtr h, int flags, StringBuilder name, ref int size);
    [DllImport("kernel32.dll")] static extern bool ReadProcessMemory(IntPtr h, IntPtr addr, byte[] buf, nint size, out nint read);
    [DllImport("ntdll.dll")] static extern int NtQueryInformationProcess(IntPtr h, int cls, IntPtr buf, int len, out int ret);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CommandLineToArgvW(string cmd, out int n);
    [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr p);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateJobObjectW(IntPtr attr, string? name);
    [DllImport("kernel32.dll")] static extern bool SetInformationJobObject(IntPtr job, int cls, IntPtr info, int len);
    [DllImport("kernel32.dll")] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr proc);

    const uint QueryLimited = 0x1000, Query = 0x400, VmRead = 0x10;

    record struct Row(uint State, int LocalPort, int RemotePort, int Pid);

    static List<Row> Table()
    {
        int size = 0;
        GetExtendedTcpTable(IntPtr.Zero, ref size, false, 2, 5, 0);
        for (int attempt = 0; attempt < 5; attempt++)
        {
            size += 4096;
            var p = Marshal.AllocHGlobal(size);
            try
            {
                if (GetExtendedTcpTable(p, ref size, false, 2, 5, 0) != 0) continue;
                int n = Marshal.ReadInt32(p);
                var rows = new List<Row>(n);
                for (int i = 0; i < n; i++)
                {
                    var r = p + 4 + i * 24;
                    rows.Add(new((uint)Marshal.ReadInt32(r), Port(Marshal.ReadInt32(r, 8)), Port(Marshal.ReadInt32(r, 16)), Marshal.ReadInt32(r, 20)));
                }
                return rows;
            }
            finally { Marshal.FreeHGlobal(p); }
        }
        return [];
    }

    static int Port(int v) => ((v & 0xFF) << 8) | ((v >> 8) & 0xFF);

    /// <summary>The process at the client end of a loopback connection (0 = not found).</summary>
    public static int ClientPid(int clientPort, int serverPort) =>
        Table().FirstOrDefault(r => r.LocalPort == clientPort && r.RemotePort == serverPort && r.Pid != 0).Pid;

    public static int ListenerPid(int port) => Table().FirstOrDefault(r => r.State == 2 && r.LocalPort == port).Pid;

    public static bool HasClients(int port) => Table().Any(r => r.State == 5 && r.RemotePort == port);

    public record ProcInfo(int Pid, string Exe, string[] Args, string? Cwd, int Parent);

    public static ProcInfo? Inspect(int pid)
    {
        if (pid <= 4) return null;
        bool canRead = true;
        var h = OpenProcess(Query | VmRead, false, pid);
        if (h == IntPtr.Zero) { canRead = false; h = OpenProcess(QueryLimited, false, pid); }
        if (h == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(2048); int n = sb.Capacity;
            string exe = QueryFullProcessImageNameW(h, 0, sb, ref n) ? sb.ToString() : "";
            var pbi = Marshal.AllocHGlobal(48);
            IntPtr peb = 0; int parent = 0;
            try
            {
                if (NtQueryInformationProcess(h, 0, pbi, 48, out _) == 0)
                { peb = Marshal.ReadIntPtr(pbi, 8); parent = (int)Marshal.ReadIntPtr(pbi, 40); }
            }
            finally { Marshal.FreeHGlobal(pbi); }
            return new(pid, exe, SplitArgs(CommandLine(h)), canRead && peb != 0 ? Cwd(h, peb) : null, parent);
        }
        finally { CloseHandle(h); }
    }

    static string CommandLine(IntPtr h)
    {
        NtQueryInformationProcess(h, 60, IntPtr.Zero, 0, out int len);
        if (len <= 0) return "";
        var p = Marshal.AllocHGlobal(len);
        try
        {
            if (NtQueryInformationProcess(h, 60, p, len, out _) != 0) return "";
            return Marshal.PtrToStringUni(Marshal.ReadIntPtr(p, 8), (ushort)Marshal.ReadInt16(p) / 2) ?? "";
        }
        finally { Marshal.FreeHGlobal(p); }
    }

    static string? Cwd(IntPtr h, IntPtr peb)
    {
        var b = new byte[16];
        if (!ReadProcessMemory(h, peb + 0x20, b, 8, out _)) return null;
        var pars = (IntPtr)BitConverter.ToInt64(b);
        if (!ReadProcessMemory(h, pars + 0x38, b, 16, out _)) return null;
        int len = BitConverter.ToUInt16(b);
        if (len == 0) return null;
        var s = new byte[len];
        return ReadProcessMemory(h, (IntPtr)BitConverter.ToInt64(b, 8), s, len, out _) ? Encoding.Unicode.GetString(s) : null;
    }

    static string[] SplitArgs(string cmd)
    {
        if (cmd.Length == 0) return [];
        var p = CommandLineToArgvW(cmd, out int n);
        if (p == IntPtr.Zero) return [];
        try { return [.. Enumerable.Range(0, n).Select(i => Marshal.PtrToStringUni(Marshal.ReadIntPtr(p, i * IntPtr.Size)) ?? "")]; }
        finally { LocalFree(p); }
    }

    static readonly IntPtr Job = MakeJob();

    static IntPtr MakeJob()
    {
        var job = CreateJobObjectW(IntPtr.Zero, null);
        const int size = 144;                       // JOBOBJECT_EXTENDED_LIMIT_INFORMATION, x64
        var p = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.Copy(new byte[size], 0, p, size);
            Marshal.WriteInt32(p, 16, 0x2000);      // kill the children when this program ends, however it ends
            SetInformationJobObject(job, 9, p, size);
        }
        finally { Marshal.FreeHGlobal(p); }
        return job;
    }

    public static void TieToUs(System.Diagnostics.Process p) => AssignProcessToJobObject(Job, p.Handle);
}
