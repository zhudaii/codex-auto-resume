using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace CodexAutoResume;

public sealed record CodexInstall(string Path, string Version, string Source);

public static class CodexLocator
{
    // Windows package registration works even when WindowsApps directory enumeration is denied.
    private const string PackageFamily = "OpenAI.Codex_2p2nqsd0c76g0";

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetPackagesByPackageFamily(string family, ref uint count, IntPtr fullNames,
        ref uint bufferLength, IntPtr buffer);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetPackagePathByFullName(string name, ref uint length, StringBuilder? path);

    private static List<string> DesktopBinaries()
    {
        var paths = new List<string>();
        uint count = 0, chars = 0;
        const int InsufficientBuffer = 122;
        if (GetPackagesByPackageFamily(PackageFamily, ref count, IntPtr.Zero, ref chars, IntPtr.Zero) != InsufficientBuffer ||
            count is 0 or > 1000 || chars is 0 or > 1_000_000) return paths;
        var names = Marshal.AllocHGlobal(checked((int)count * IntPtr.Size));
        var buf = Marshal.AllocHGlobal(checked((int)chars * 2));
        try
        {
            if (GetPackagesByPackageFamily(PackageFamily, ref count, names, ref chars, buf) != 0) return paths;
            for (var i = 0; i < count; i++)
            {
                var name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(names, i * IntPtr.Size));
                if (name == null || !name.Contains("_x64__")) continue;
                uint size = 0;
                if (GetPackagePathByFullName(name, ref size, null) != InsufficientBuffer) continue;
                var path = new StringBuilder(checked((int)size));
                if (GetPackagePathByFullName(name, ref size, path) != 0) continue;
                var exe = Path.Combine(path.ToString(), "app", "resources", "codex.exe");
                if (File.Exists(exe)) paths.Add(exe);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
            Marshal.FreeHGlobal(names);
        }
        return paths;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(Microsoft.Win32.SafeHandles.SafeFileHandle file,
        StringBuilder path, uint capacity, uint flags);

    internal static string PhysicalPath(string file)
    {
        using var handle = File.OpenHandle(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var result = new StringBuilder(32768);
        var n = GetFinalPathNameByHandleW(handle, result, (uint)result.Capacity, 0);
        if (n == 0 || n >= result.Capacity) throw new IOException("无法解析官方程序路径。");
        return result.ToString();
    }

    public static async Task<CodexInstall> DiscoverAsync(AppSettings settings, string codexHome, CancellationToken ct)
    {
        var binaries = DesktopBinaries();
        var desired = CommandLine.CodexPath ?? Environment.GetEnvironmentVariable("CODEX_AUTO_RESUME_CODEX_PATH") ??
            settings.CodexPath;
        if (!string.IsNullOrWhiteSpace(desired))
        {
            var path = Path.GetFullPath(desired.Trim().Trim('"'));
            var physical = PhysicalPath(path);
            binaries.RemoveAll(b => !string.Equals(physical, PhysicalPath(b), StringComparison.OrdinalIgnoreCase));
        }
        foreach (var exe in binaries.OrderByDescending(File.GetLastWriteTimeUtc))
        {
            var version = await GetVersionAsync(exe, codexHome, ct).ConfigureAwait(false);
            if (version == null) continue;
            var numeric = version.Split('-')[0];
            if (!Version.TryParse(numeric, out var v) || v < new Version(0, 180, 0))
                throw new InvalidOperationException("桌面内置 Codex 版本过旧，无法验证当前账号与会话。请升级桌面客户端。");
            return new CodexInstall(exe, version, "已注册的官方桌面包");
        }
        throw new InvalidOperationException("未找到当前用户注册的 OpenAI.Codex x64 桌面包，或指定程序与安装包不符。");
    }

    public static async Task<string?> GetVersionAsync(string exe, string codexHome, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("--version");
        psi.Environment["CODEX_HOME"] = codexHome;
        using var p = Process.Start(psi);
        if (p == null) return null;
        var stdout = p.StandardOutput.ReadToEndAsync(ct);
        var stderr = p.StandardError.ReadToEndAsync(ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            await p.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try { p.Kill(entireProcessTree: true); } catch { }
            return null;
        }
        var combined = (await stdout.ConfigureAwait(false)) + "\n" + (await stderr.ConfigureAwait(false));
        if (p.ExitCode != 0) return null;
        var m = Regex.Match(combined, @"codex-cli\s+([A-Za-z0-9][A-Za-z0-9.\-+]*)");
        return m.Success ? m.Groups[1].Value : null;
    }
}

public static class WriterLockProbe
{
    /// <summary>
    /// Non-destructive probe of the official cross-process thread writer lock. Returns true if another
    /// Codex process currently owns the thread. The probe never creates or keeps the lock; the official
    /// app-server performs the authoritative acquisition when resuming.
    /// </summary>
    public static bool IsHeldByExternalWriter(string codexHome, string threadId) => Probe(codexHome, threadId) != false;
    internal static bool ConfirmedHeld(string codexHome, string threadId) => Probe(codexHome, threadId) == true;

    private static bool? Probe(string codexHome, string threadId)
    {
        if (!Guid.TryParseExact(threadId, "D", out var id)) return null;
        var path = Path.Combine(codexHome, "thread-writer-locks", id.ToString("D") + ".lock");
        if (!File.Exists(path)) return false;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite,
                FileShare.ReadWrite | FileShare.Delete);
            try
            {
                fs.Lock(0, 1);
                fs.Unlock(0, 1);
                return false;
            }
            catch (IOException ex)
            {
                // ERROR_LOCK_VIOLATION / ERROR_SHARING_VIOLATION mean the official owner is alive.
                var hr = unchecked((uint)ex.HResult);
                if (hr == 0x80070021 || hr == 0x80070020) return true;
                Logger.Warn($"无法判定会话写锁状态（按占用处理）0x{ex.HResult:X8}");
                return null;
            }
        }
        catch (Exception ex)
        {
            Logger.Warn($"读取会话写锁失败（按占用处理）{ex.GetType().Name}");
            return null;
        }
    }
}
