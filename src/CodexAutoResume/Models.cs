using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodexAutoResume;

public static class WorkStatus
{
    public const string Waiting = "Waiting";
    public const string WaitingDesktop = "WaitingDesktop";
    public const string Queued = "Queued";
    public const string Resuming = "Resuming";
    public const string Running = "Running";
    public const string DesktopRunning = "DesktopRunning";
    public const string Completed = "Completed";
    public const string Stopped = "Stopped";
    public const string Superseded = "Superseded";
    public const string NeedsAttention = "NeedsAttention";

    public static bool IsActive(string s) =>
        s is Waiting or WaitingDesktop or Queued or Resuming or Running or DesktopRunning;

    public static string Display(string s, bool approval = false) => s switch
    {
        Waiting => "等待额度恢复",
        WaitingDesktop => "等待桌面端释放",
        Queued => "排队待续跑",
        Resuming => "正在恢复会话",
        Running => "续跑执行中",
        DesktopRunning => "桌面端处理中",
        Completed => "已完成",
        Stopped => "已停止",
        Superseded => "已取消/被新进展取代",
        NeedsAttention => approval ? "等待人工审批" : "需人工处理",
        _ => s
    };
}

public sealed class AppSettings
{
    public string? CodexPath { get; set; }
    public string? CodexHome { get; set; }
    public bool Paused { get; set; }
    public bool AutoStart { get; set; }
    public bool UseDesktopQueue { get; set; } = true;
    public int ResumeLookbackHours { get; set; } = 24;
    public double RolloutPollSeconds { get; set; } = 5.0;
    public double RecoveryPollSeconds { get; set; } = 15.0;
    public double DesktopRetrySeconds { get; set; } = 3.0;
    [JsonIgnore] public string? LoadError { get; set; }

    [JsonIgnore] public string DataDir { get; set; } = "";
    [JsonIgnore] public string LogDir => Path.Combine(DataDir, "logs");
    [JsonIgnore] public string SettingsFile => Path.Combine(DataDir, "settings.json");
    [JsonIgnore] public string StateFile => Path.Combine(DataDir, "state.json");

    public static AppSettings Load(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        var path = Path.Combine(dataDir, "settings.json");
        AppSettings s;
        try
        {
            s = File.Exists(path)
                ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), JsonOptions.Compact) ?? throw new JsonException()
                : new AppSettings();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            s = new AppSettings { Paused = true, LoadError = "设置读取失败，已暂停。请检查 settings.json 后重启。" };
        }
        s.DataDir = dataDir;
        s.RolloutPollSeconds = Math.Clamp(s.RolloutPollSeconds, 0.3, 30);
        s.RecoveryPollSeconds = Math.Clamp(s.RecoveryPollSeconds, 2, 3600);
        s.DesktopRetrySeconds = Math.Clamp(s.DesktopRetrySeconds, 1, 300);
        s.ResumeLookbackHours = Math.Clamp(s.ResumeLookbackHours, 1, 24 * 30);
        return s;
    }

    public void Save()
    {
        if (LoadError != null) throw new InvalidOperationException(LoadError);
        Directory.CreateDirectory(DataDir);
        AtomicFile.WriteAllText(SettingsFile, JsonSerializer.Serialize(this, JsonOptions.Indented));
    }
}

public static class JsonOptions
{
    public static readonly JsonSerializerOptions Indented = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };
    public static readonly JsonSerializerOptions Compact = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
    };
}

public static class AtomicFile
{
    public static void WriteAllText(string path, string text)
    {
        var dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);
        var tmp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(System.Text.Encoding.UTF8.GetBytes(text));
                stream.Flush(flushToDisk: true);
            }
            // Windows readers that omit FileShare.Delete temporarily prevent an atomic replacement.
            // Retry the rename only, never the operation whose result is being persisted.
            for (var retry = 0; ; retry++)
            {
                try
                {
                    File.Move(tmp, path, true);
                    break;
                }
                catch (Exception ex) when (retry < 8 && (ex is IOException or UnauthorizedAccessException) &&
                    (ex.HResult & 0xffff) is 5 or 32 or 33)
                {
                    Thread.Sleep(Math.Min(250, 10 << retry));
                }
            }
        }
        finally { if (File.Exists(tmp)) File.Delete(tmp); }
    }
}

public sealed class WorkItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string ThreadId { get; set; } = "";
    public string Title { get; set; } = "";
    public string Cwd { get; set; } = "";
    public string FailedTurnId { get; set; } = "";
    public string ErrorCode { get; set; } = "";
    public string Status { get; set; } = WorkStatus.Waiting;
    public string LimitKind { get; set; } = "待确认";
    public DateTime? ResetAtUtc { get; set; }
    public DateTime NextCheckUtc { get; set; } = DateTime.UtcNow;
    public DateTime DetectedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public int Attempts { get; set; }
    public string ResumeTurnId { get; set; } = "";
    public string LastError { get; set; } = "";
    public string ManualReason { get; set; } = "";
    public DateTime? CompletedAtUtc { get; set; }
    public string? Provider { get; set; }
    public string? Model { get; set; }
    public string? OwnerHash { get; set; }
    public string? GoalHash { get; set; }
    public long? FailureEpoch { get; set; }
    public DateTime? BackoffUntilUtc { get; set; }
    public int StartedTurns { get; set; }
    public bool ViaDesktop { get; set; }
    public bool CheckPendingMessage { get; set; }
    public string? ClientMessageId { get; set; }
    public bool ApprovalRequired { get; set; }

    [JsonIgnore] public bool NeedsApproval => ApprovalRequired || ManualReason.Contains("审批", StringComparison.Ordinal);
}

public sealed class RateWindow
{
    public double UsedPercent { get; set; }
    public int? WindowMinutes { get; set; }
    public long? ResetsAtEpoch { get; set; }
    [JsonIgnore] public DateTime? ResetsAtUtc => ResetsAtEpoch is > 0 and <= 253402300799
        ? DateTimeOffset.FromUnixTimeSeconds(ResetsAtEpoch.Value).UtcDateTime : null;
    [JsonIgnore] public bool IsExhausted => UsedPercent >= 100;

    public string WindowLabel()
    {
        if (WindowMinutes == 300) return "5小时";
        if (WindowMinutes == 10080) return "周";
        if (WindowMinutes is > 0) return WindowMinutes % 1440 == 0 ? $"{WindowMinutes / 1440}天" : $"{WindowMinutes}分钟";
        return "额度窗口";
    }
}

public sealed class RateSnapshot
{
    public string? LimitId { get; set; }
    public string? LimitName { get; set; }
    public RateWindow? Primary { get; set; }
    public RateWindow? Secondary { get; set; }
    public bool? SpendControlReached { get; set; }
    public string? RateLimitReachedType { get; set; }
    public string? PlanType { get; set; }
    public bool? CreditsHasCredits { get; set; }
    public bool? CreditsUnlimited { get; set; }
    public bool InvalidData { get; set; }
}

public sealed class LimitsState
{
    public bool Available { get; set; }
    public bool ConflictingSnapshots { get; set; }
    public bool? OrdinaryUsageAllowed { get; set; }
    public Dictionary<string, RateSnapshot> Snapshots { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public RateSnapshot? PrimarySnapshot { get; set; }
    public string? PlanType { get; set; }
    public int? ResetCreditCount { get; set; }
    public DateTime ReadAtUtc { get; set; }
    public string? Error { get; set; }

    [JsonIgnore] public IEnumerable<RateSnapshot> All => Snapshots.Values;
}

public sealed record SessionSummary(string ThreadId, string Name, string Cwd, string? Model, DateTime LastActivityUtc,
    string? LastTurnId, string Status, string Detail);

public sealed class PersistentState
{
    public int SchemaVersion { get; set; } = 2;
    public string? HomeHash { get; set; }
    public Dictionary<string, DateTime> HandledTurns { get; set; } = new();
    public HashSet<string> UncertainThreads { get; set; } = new();
    public bool ObserveOnly { get; set; }
    public bool Connected { get; set; }
    [JsonIgnore] public SessionSummary[] Watched { get; set; } = [];
    public string? ScopeThreadId { get; set; }
    public int MonitoredCount { get; set; }
    public DateTime? LastScanUtc { get; set; }
    public string? ScanError { get; set; }
    public List<WorkItem> Items { get; set; } = new();
    public string? CodexPath { get; set; }
    public string? CodexVersion { get; set; }
    public LimitsState? Limits { get; set; }
    public string? LastAuthMode { get; set; }
    public bool Paused { get; set; }
    public string? LastError { get; set; }
    public DateTime? LastHeartbeatUtc { get; set; }
}

public enum RecoveryDecisionKind { Allowed, Wait, Blocked }

public sealed record RecoveryDecision(
    RecoveryDecisionKind Kind,
    DateTime? ResetAtUtc,
    string LimitKind,
    string Note);

public static class CommandLine
{
    public static bool Headless { get; private set; }
    public static bool SelfTest { get; private set; }
    public static int ExitAfterSeconds { get; private set; }
    public static string? DataDir { get; private set; }
    public static string? CodexHome { get; private set; }
    public static string? CodexPath { get; private set; }
    public static bool NoPause { get; private set; }
    public static bool NoAutoResume { get; private set; }
    public static bool IsolatedTest { get; private set; }
    public static string? ScopeThreadId { get; private set; }
    public static string? ProbeWriter { get; private set; }
    public static bool Show { get; private set; } = true;

    public static void Parse(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            var a = args[i];
            string Next() => i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal) &&
                !string.IsNullOrWhiteSpace(args[i + 1]) ? args[++i] : throw new ArgumentException("启动参数不完整。");
            switch (a)
            {
                case "--thread":
                    if (ScopeThreadId != null || !Guid.TryParseExact(Next(), "D", out var scope) || scope == Guid.Empty)
                        throw new ArgumentException("限定会话编号无效。");
                    ScopeThreadId = scope.ToString("D");
                    break;
                case "--probe-writer": ProbeWriter = Next(); Headless = NoAutoResume = true; break;
                case "--headless": Headless = true; break;
                case "--self-test": SelfTest = true; Headless = true; break;
                case "--data-dir": DataDir = Next(); break;
                case "--codex-home": CodexHome = Next(); break;
                case "--codex-path": CodexPath = Next(); break;
                case "--exit-after-seconds":
                    if (!int.TryParse(Next(), out var n) || n is <= 0 or > 604800)
                        throw new ArgumentException("退出时间无效。");
                    ExitAfterSeconds = n;
                    break;
                case "--no-pause": NoPause = true; break;
                case "--no-auto-resume": NoAutoResume = true; break;
                case "--isolated-test": IsolatedTest = true; break;
                case "--minimized":
                case "--background": Show = false; break;
                case "--show": Show = true; break;
                default: throw new ArgumentException("无法识别的启动参数，未启动守护进程。");
            }
        }
    }

    public static string ResolveDataDir()
    {
        var folder = ResolveBaseDir();
        return ScopeThreadId == null ? folder : Path.Combine(folder, "single", ScopeThreadId);
    }

    private static string ResolveBaseDir()
    {
        if (!string.IsNullOrWhiteSpace(DataDir)) return Path.GetFullPath(DataDir);
        var env = Environment.GetEnvironmentVariable("CODEX_AUTO_RESUME_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(env)) return Path.GetFullPath(env);
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexAutoResume");
    }

    public static string ResolveCodexHome(AppSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(CodexHome)) return Path.GetFullPath(CodexHome);
        if (!string.IsNullOrWhiteSpace(settings.CodexHome)) return Path.GetFullPath(settings.CodexHome);
        var env = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (!string.IsNullOrWhiteSpace(env)) return Path.GetFullPath(env);
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
    }
}
