namespace CodexAutoResume;

internal static class AppDesign
{
    internal static readonly Icon Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? SystemIcons.Application;
}

internal static class QuotaPanel
{
    internal static string Countdown(DateTime? reset, DateTime now)
    {
        if (reset == null) return "时间待定";
        var remaining = reset.Value - now;
        if (remaining <= TimeSpan.Zero) return "等待官方确认";
        var days = remaining.Days > 0 ? $"{remaining.Days} 天 " : "";
        return days + remaining.ToString(@"hh\:mm\:ss");
    }

    internal static double? Remaining(RateWindow? window) =>
        window?.UsedPercent is >= 0 and <= 100 ? 100 - window.UsedPercent : null;

    internal static RateWindow? Find(LimitsState? limits, int minutes)
    {
        if (limits is not { Available: true, ConflictingSnapshots: false, PrimarySnapshot: { InvalidData: false } s })
            return null;
        if (s.Primary?.WindowMinutes == minutes && s.Secondary?.WindowMinutes != minutes) return s.Primary;
        return s.Secondary?.WindowMinutes == minutes && s.Primary?.WindowMinutes != minutes ? s.Secondary : null;
    }
}

internal record Banner(string Title, string Note, string Tone, bool Lit = true);

internal sealed record SessionRow(string Key, string Id, string ThreadId, string Title, string Folder, string Cwd,
    string Model, string Status, string Label, string Reason, string Icon, string Tone, string Recent,
    string Next, string Limit, string Reset, string Checks, int Started, bool ViaDesktop)
{
    public string Description => $"{Title}，{Folder}，{Label}，{Next}";
    public string Hint => $"{Title}\n{Cwd}\n{ThreadId}";
    public bool Active => WorkStatus.IsActive(Status);

    public bool Matches(string search) => search.Length == 0 ||
        new[] { Title, Cwd, ThreadId, Model, Label }.Any(v => v?.Contains(search, StringComparison.OrdinalIgnoreCase) == true);
}

internal static class Dashboard
{
    internal static string ShortId(string id) => id.Length <= 8 ? id : id[^8..];

    internal static string When(DateTime? utc, bool seconds = false, bool compact = false)
    {
        if (utc == null || utc <= DateTime.UnixEpoch || utc == DateTime.MaxValue) return "—";
        var local = utc.Value.ToLocalTime();
        var day = local.Date == DateTime.Today ? "今天" : local.Date == DateTime.Today.AddDays(1)
            ? "明天" : local.Date == DateTime.Today.AddDays(-1) ? "昨天" : local.ToString(compact ? "MM/dd" : "MM 月 dd 日");
        return day + local.ToString(seconds ? " HH:mm:ss" : " HH:mm");
    }

    internal static string TrayCapacity(LimitsState? limits)
    {
        var five = QuotaPanel.Remaining(QuotaPanel.Find(limits, 300));
        var week = QuotaPanel.Remaining(QuotaPanel.Find(limits, 10080));
        if (five == null && week == null) return "";
        static string Label(double? remaining) => remaining == null ? "—" : $"{remaining:0.#}%";
        return $"\n剩余    5 小时 {Label(five)}   ·   周 {Label(week)}";
    }

    internal static Banner Describe(PersistentState state, WorkItem[] history, DateTime now)
    {
        var policy = RecoveryPolicy.Classify(state.Limits, now);
        var scope = state.ScopeThreadId is string id
            ? $"仅监控 {ShortId(id)}" : $"正在监控 {state.MonitoredCount} 个会话";
        if ((state.LastError ?? state.ScanError) is string error) return new("需要检查", error, "Warning", false);
        if (!state.Connected) return new("正在连接 Codex", "正在读取本机账号与套餐额度", "Muted", false);
        if (state.ObserveOnly) return new("只读监控", $"{scope}，不会发起自动续跑", "Muted", false);
        if (state.Paused) return new("自动续跑已暂停", "继续监控额度，已开始的任务不受影响", "Warning", false);
        if (policy.Kind == RecoveryDecisionKind.Blocked) return new("自动续跑已受限", policy.Note, "Warning", false);
        int active = history.Count(i => i.Status is WorkStatus.DesktopRunning or WorkStatus.Running or WorkStatus.Resuming);
        if (active > 0) return new("正在续跑", $"{active} 个任务已进入恢复流程，可在原会话查看进度", "Accent");
        int review = history.Count(i => i.Status == WorkStatus.NeedsAttention);
        int waiting = history.Count(i => i.Status == WorkStatus.Waiting);
        if (waiting > 0)
        {
            var message = policy.ResetAtUtc > now ? $"{When(policy.ResetAtUtc, seconds: true)} 重置后复核额度" : "等待官方确认后继续";
            return new("等待额度恢复", $"{waiting} 个会话排队中，{message}", "Warning");
        }
        if (history.Any(i => i.Status == WorkStatus.WaitingDesktop))
            return new("等待会话空闲", "其他进程正在使用该会话，释放后会重新检查", "Warning");
        if (history.Any(i => i.Status == WorkStatus.Queued))
            return new("准备续跑", "正在核对账号、工作目录和最新进度", "Accent");
        if (policy.Kind == RecoveryDecisionKind.Wait)
            return new("等待额度确认", policy.Note, "Warning");
        if (review > 0) return new("需要人工处理", $"续跑记录中有 {review} 项需要确认，相关任务不会自动重启", "Warning");
        return new("自动续跑已开启", $"{scope}，仅接续因额度耗尽而中断的任务", "Accent");
    }

    internal static WorkItem[] History(PersistentState state) => state.Items
        .Where(i => state.ScopeThreadId == null || i.ThreadId == state.ScopeThreadId).ToArray();

    private static IEnumerable<WorkItem> Overview(PersistentState state, WorkItem[] history)
    {
        var latest = history.GroupBy(i => i.ThreadId).ToDictionary(g => g.Key,
            g => g.OrderByDescending(i => WorkStatus.IsActive(i.Status)).ThenByDescending(i => i.UpdatedAtUtc).First());
        foreach (var session in state.Watched)
        {
            if (state.ScopeThreadId != null && session.ThreadId != state.ScopeThreadId) continue;
            if (latest.Remove(session.ThreadId, out var job) &&
                (WorkStatus.IsActive(job.Status) ||
                 session.LastTurnId == job.ResumeTurnId && !string.IsNullOrEmpty(job.ResumeTurnId) ||
                 session.LastTurnId == job.FailedTurnId && session.Status == "已跳过"))
            {
                yield return job;
                continue;
            }
            yield return new WorkItem
            {
                Id = session.ThreadId, ThreadId = session.ThreadId, Title = session.Name, Cwd = session.Cwd,
                Model = session.Model, LastError = session.Detail, Status = session.Status,
                UpdatedAtUtc = session.LastActivityUtc, NextCheckUtc = DateTime.UnixEpoch
            };
        }
        foreach (var item in latest.Values.Where(i => WorkStatus.IsActive(i.Status))) yield return item;
    }

    internal static SessionRow[] Rows(PersistentState state, WorkItem[] history, bool showHistory)
    {
        var items = showHistory ? history.AsEnumerable() : Overview(state, history);
        return items.OrderBy(i => Priority(i.Status)).ThenByDescending(i => i.UpdatedAtUtc)
            .Select(i => DescribeRow(i, showHistory, state.Paused || state.ObserveOnly)).ToArray();
    }

    private static int Priority(string status) => status switch
    {
        WorkStatus.Running or WorkStatus.DesktopRunning or WorkStatus.Resuming => 0, WorkStatus.Queued => 1,
        WorkStatus.WaitingDesktop => 2, WorkStatus.Waiting => 3, WorkStatus.NeedsAttention => 4,
        "监控中" => 5, _ => 6
    };

    private static SessionRow DescribeRow(WorkItem item, bool history, bool paused)
    {
        var (icon, tone) = item.Status switch
        {
            WorkStatus.Waiting or WorkStatus.WaitingDesktop => ("Hourglass", "Warning"),
            WorkStatus.Queued or WorkStatus.Resuming or WorkStatus.Running or WorkStatus.DesktopRunning => ("Resume", "Accent"),
            WorkStatus.Completed or "正常结束" => ("Check", "Accent"),
            "监控中" => ("Pulse", "Blue"),
            WorkStatus.NeedsAttention or "其他错误" => ("Alert", "Warning"),
            _ => ("Message", "Muted")
        };
        var problem = item.Status switch
        {
            WorkStatus.Running => "已接回原会话，暂停自动续跑不会中止当前轮次。",
            WorkStatus.DesktopRunning => "已由桌面端接收。请回到原会话审批、回答或停止任务。",
            WorkStatus.Resuming when item.ViaDesktop => "正在核对额度并等待桌面端接收。",
            WorkStatus.Resuming => "正在核对会话、末轮、任务目标和官方额度。",
            WorkStatus.Queued when string.IsNullOrEmpty(item.LastError) => "等待执行，启动前会再次核对额度。",
            _ => item.LastError
        };
        var pending = item.Status is WorkStatus.Waiting or WorkStatus.WaitingDesktop or WorkStatus.Queued;
        var next = item.Status switch
        {
            _ when pending && paused => "仅监控",
            WorkStatus.Waiting or WorkStatus.WaitingDesktop => When(item.NextCheckUtc, seconds: true, compact: true),
            WorkStatus.Queued => "准备续跑",
            WorkStatus.DesktopRunning => "桌面端处理",
            WorkStatus.Resuming or WorkStatus.Running => "跟踪执行",
            WorkStatus.NeedsAttention => "请人工确认",
            "监控中" => "等待结束",
            _ => "无需操作"
        };
        var folder = string.IsNullOrWhiteSpace(item.Cwd) ? "—" : Path.GetFileName(Path.TrimEndingDirectorySeparator(item.Cwd));
        var title = string.IsNullOrWhiteSpace(item.Title) ? "会话 " + ShortId(item.ThreadId)
            : item.Title.ReplaceLineEndings(" ").Trim();
        var label = item.Status == WorkStatus.Superseded ? "已取消" : WorkStatus.Display(item.Status, item.NeedsApproval);
        return new SessionRow(history ? item.Id : item.ThreadId, item.Id, item.ThreadId, title,
            folder.Length == 0 ? item.Cwd : folder, item.Cwd, item.Model ?? "Codex", item.Status, label,
            string.IsNullOrWhiteSpace(problem) ? next : problem, icon, tone, When(item.UpdatedAtUtc), next,
            item.Id == item.ThreadId ? "—" : item.LimitKind, When(item.ResetAtUtc, true),
            pending ? When(item.NextCheckUtc, true) : "—", item.StartedTurns, item.ViaDesktop);
    }
}
