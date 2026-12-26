using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace CodexAutoResume;

/// <summary>Read-only Restart Manager query. Do not acquire a session lock on the desktop's behalf.</summary>
internal static class DesktopWriter
{
    [StructLayout(LayoutKind.Sequential)]
    private struct UniqueProcess
    {
        internal uint Pid;
        internal System.Runtime.InteropServices.ComTypes.FILETIME Started;
        internal readonly long StartFileTime => ((long)Started.dwHighDateTime << 32) | (uint)Started.dwLowDateTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessInfo
    {
        internal UniqueProcess Identity;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] internal string Application;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] internal string Service;
        internal uint Type, Status, Session, Restartable;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        internal uint Size, Usage, Pid;
        internal UIntPtr Heap;
        internal uint Module, Threads, Parent;
        internal int Priority;
        internal uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] internal string Filename;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RmStartSession(out uint session, int flags, StringBuilder key);
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int RmRegisterResources(uint session, uint count, string[] files, uint n, IntPtr applications,
        uint m, IntPtr services);
    [DllImport("rstrtmgr.dll", ExactSpelling = true)]
    private static extern int RmGetList(uint session, out uint needed, ref uint available,
        [In, Out] ProcessInfo[] processes, out uint reason);
    [DllImport("rstrtmgr.dll", ExactSpelling = true)]
    private static extern int RmEndSession(uint session);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32FirstW(IntPtr snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32NextW(IntPtr snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool CloseHandle(IntPtr handle);

    private static int ParentId(int pid)
    {
        var snapshot = CreateToolhelp32Snapshot(2, 0);
        if (snapshot == new IntPtr(-1)) return 0;
        try
        {
            var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
            if (Process32FirstW(snapshot, ref entry))
                do { if (entry.Pid == pid) return (int)entry.Parent; } while (Process32NextW(snapshot, ref entry));
            return 0;
        }
        finally { CloseHandle(snapshot); }
    }

    internal static bool OwnsLock(string home, string threadId, string executable)
    {
        if (!Guid.TryParseExact(threadId, "D", out _)) return false;
        var file = Path.Combine(home, "thread-writer-locks", threadId + ".lock");
        try
        {
            if (!File.Exists(file) || RmStartSession(out var session, 0, new StringBuilder(33)) != 0) return false;
            try
            {
                if (RmRegisterResources(session, 1, [file], 0, IntPtr.Zero, 0, IntPtr.Zero) != 0) return false;
                var owners = new ProcessInfo[4];
                uint count = (uint)owners.Length;
                if (RmGetList(session, out _, ref count, owners, out _) != 0 || count != 1) return false;
                var identity = owners[0].Identity;
                using var owner = Process.GetProcessById((int)identity.Pid);
                using var current = Process.GetCurrentProcess();
                if (owner.SessionId != current.SessionId || owner.StartTime.ToFileTimeUtc() != identity.StartFileTime ||
                    owner.MainModule?.FileName is not string ownerPath ||
                    !SameFile(ownerPath, executable)) return false;
                // Real sessions also require the parent to be the registered desktop application.
                if (!CommandLine.IsolatedTest)
                {
                    var parentId = ParentId(owner.Id);
                    if (parentId <= 0) return false;
                    using var parent = Process.GetProcessById(parentId);
                    var app = Path.GetDirectoryName(Path.GetDirectoryName(executable))!;
                    if (parent.StartTime > owner.StartTime || parent.SessionId != current.SessionId ||
                        parent.MainModule?.FileName is not string gui || !SameFile(gui, Path.Combine(app, "ChatGPT.exe")))
                        return false;
                }
                return !owner.HasExited && WriterLockProbe.ConfirmedHeld(home, threadId);
            }
            finally { RmEndSession(session); }
        }
        catch (Exception ex)
        {
            Logger.Warn($"无法识别写锁持有者（{ex.GetType().Name}），等待释放。");
            return false;
        }
    }

    private static bool SameFile(string a, string b) => string.Equals(CodexLocator.PhysicalPath(a),
        CodexLocator.PhysicalPath(b), StringComparison.OrdinalIgnoreCase);
}
