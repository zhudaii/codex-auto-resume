namespace CodexAutoResume;

/// <summary>Read the desktop index through official APIs. This includes paginated and compressed history.</summary>
internal sealed class ThreadMonitor(AppSettings settings)
{
    private readonly Dictionary<string, (long Revision, DateTime Probed)> _quiet = new();
    private readonly Dictionary<string, LastTurn> _recent = new();
    private string? _lastOwner;

    public static string Key(string id, string turn) => id + "/" + turn;

    public static void Finish(PersistentState state, WorkItem item, string status, string reason, DateTime now)
    {
        item.Status = status;
        item.LastError = reason;
        item.ManualReason = status == WorkStatus.NeedsAttention ? reason : "";
        item.CompletedAtUtc = now;
        item.UpdatedAtUtc = now;
        state.HandledTurns[Key(item.ThreadId, item.FailedTurnId)] = now;
        if (!string.IsNullOrEmpty(item.ResumeTurnId)) state.HandledTurns[Key(item.ThreadId, item.ResumeTurnId)] = now;
    }

    public static void Rearm(PersistentState state, WorkItem item, string failure, long? completed, DateTime now)
    {
        state.HandledTurns[Key(item.ThreadId, item.FailedTurnId)] = now;
        item.Attempts++;
        item.FailedTurnId = failure;
        item.FailureEpoch = completed;
        item.Status = WorkStatus.Waiting;
        item.UpdatedAtUtc = now;
        item.ResetAtUtc = null;
        item.LimitKind = "待确认";
        item.NextCheckUtc = now;
        item.BackoffUntilUtc = now.AddSeconds(Math.Min(900, 30 * Math.Pow(2, Math.Min(item.Attempts - 1, 5))));
        item.LastError = "再次触发额度限制，重新进入等待状态。";
        Logger.Warn($"会话 {item.ThreadId[^8..]} {item.LastError}");
    }

    private static void ObserveDesktop(PersistentState state, WorkItem item, LastTurn last, DateTime now)
    {
        // An active turn viewed by a different process can say "interrupted" without completedAt.
        // Only a terminal record for the exact previously matched message can trigger another wait.
        if (last.Completed == null) return;
        if (last.QuotaFailure) Rearm(state, item, last.Id, last.Completed, now);
        else
        {
            var (status, note) = last.Status switch
            {
                "completed" when last.Code == null => (WorkStatus.Completed, "桌面端续跑正常完成。"),
                "interrupted" => (WorkStatus.Stopped, "桌面端已停止，不自动重启。"),
                _ => (WorkStatus.NeedsAttention, "桌面端返回其他错误，请人工检查。")
            };
            Finish(state, item, status, note, now);
            Logger.Info($"会话 {item.ThreadId[^8..]} {note}");
        }
    }

    public async Task<bool> ScanAsync(CodexProtocol api, PersistentState state, string? executing, CancellationToken ct)
    {
        var changed = false;
        var now = DateTime.UtcNow;
        if (_lastOwner != api.OwnerHash)
        {
            _quiet.Clear();
            _recent.Clear();
            _lastOwner = api.OwnerHash;
        }
        var cutoff = new DateTimeOffset(now.AddHours(-settings.ResumeLookbackHours)).ToUnixTimeSeconds();
        var scope = state.ScopeThreadId;
        var current = (await api.ListAsync(scope == null ? cutoff : 0, scope == null ? null : [scope], ct))
            .Where(t => scope == null || t.Id == scope).DistinctBy(t => t.Id).ToDictionary(t => t.Id);
        var watched = state.Items.Where(i => WorkStatus.IsActive(i.Status) && i.ThreadId != executing).ToList();
        // Already-enqueued weekly waits survive the discovery lookback and machine restarts.
        foreach (var group in watched.Select(i => i.ThreadId).Where(id => !current.ContainsKey(id)).Distinct().Chunk(100))
            foreach (var t in await api.ListAsync(0, group, ct)) current[t.Id] = t;
        foreach (var old in watched)
        {
            if (old.OwnerHash != api.OwnerHash)
                Finish(state, old, WorkStatus.NeedsAttention, "登录用户或工作区不匹配，未自动切换账号。", now);
            else if (!current.ContainsKey(old.ThreadId))
                Finish(state, old, WorkStatus.Superseded, "原会话不再可见或已归档。", now);
        }

        changed |= watched.Any(i => !WorkStatus.IsActive(i.Status));
        var missed = 0;
        foreach (var t in current.Values.OrderBy(t => t.Updated))
        {
            ct.ThrowIfCancellationRequested();
            if (t.Id == executing) continue;
            var old = watched.FirstOrDefault(i => i.ThreadId == t.Id && WorkStatus.IsActive(i.Status));
            if (old == null && _quiet.TryGetValue(t.Id, out var seen) && seen.Revision == t.Updated &&
                now - seen.Probed < TimeSpan.FromMinutes(2) && t.Updated < DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 3)
                continue;
            try
            {
                var last = await api.LatestAsync(t.Id, ct);
                if (last == null) { _recent.Remove(t.Id); continue; }
                _recent[t.Id] = last;
                if (old?.Status == WorkStatus.DesktopRunning && last.Id == old.ResumeTurnId)
                {
                    ObserveDesktop(state, old, last, now);
                    changed |= last.Completed != null;
                    continue;
                }
                if (old != null && (last.Id != old.FailedTurnId || !last.QuotaFailure))
                {
                    var stopped = last.Status == "interrupted";
                    Finish(state, old, stopped ? WorkStatus.Stopped : WorkStatus.Superseded,
                        stopped ? "会话已停止或被用户接管。" : "检测到更新的轮次，取消旧的续跑计划。", now);
                    Logger.Info($"会话 {t.Id[^8..]} 已有新的进展，取消旧计划。");
                    changed = true;
                    old = null;
                }
                if (last.Status == "completed") changed |= state.UncertainThreads.Remove(t.Id);
                if (!last.QuotaFailure || state.HandledTurns.ContainsKey(Key(t.Id, last.Id)) ||
                    state.UncertainThreads.Contains(t.Id))
                {
                    if (last.Completed != null) _quiet[t.Id] = (t.Updated, now);
                    else _quiet.Remove(t.Id);
                    continue;
                }
                if (old != null)
                {
                    if (!CodexProtocol.SamePath(old.Cwd, t.Cwd) || t.Model != old.Model)
                    {
                        Finish(state, old, WorkStatus.Superseded, "原会话目录或模型已改变。", now);
                        changed = true;
                    }
                    else if (old.FailureEpoch == null)
                    {
                        old.FailureEpoch = last.Completed;
                        changed = true;
                    }
                    continue;
                }
                if (last.Completed < cutoff || last.Completed > DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 60)
                    continue;
                if (t.Status is not ("notLoaded" or "idle" or "systemError")) continue;
                var item = new WorkItem
                {
                    ThreadId = t.Id, Title = t.Name, Cwd = t.Cwd, Model = t.Model, Provider = "openai",
                    OwnerHash = api.OwnerHash, FailedTurnId = last.Id, FailureEpoch = last.Completed,
                    ErrorCode = RecoveryPolicy.FriendlyCode(last.Code), DetectedAtUtc = now,
                    NextCheckUtc = now, UpdatedAtUtc = now
                };
                try
                {
                    item.GoalHash = await api.CheckIntentAsync(t.Id, ct);
                    Logger.Info($"检测到会话 {t.Id[^8..]} 因普通额度中断，等待官方确认。");
                }
                catch (ChangedException ex)
                {
                    Finish(state, item, ex.Stopped ? WorkStatus.Stopped : WorkStatus.Superseded, ex.Message, now);
                }
                state.Items.Add(item);
                changed = true;
            }
            catch (RpcException) when (api.IsConnected)
            {
                // An index entry can be ahead of the last committed turn. Retry it on the next scan.
                missed++;
            }
        }
        foreach (var id in _quiet.Keys.Where(k => !current.ContainsKey(k)).ToArray()) _quiet.Remove(id);
        foreach (var id in _recent.Keys.Where(k => !current.ContainsKey(k)).ToArray()) _recent.Remove(id);
        state.ScanError = scope != null && !current.ContainsKey(scope) ? "指定会话不可见，请检查登录账号或归档状态。" :
            missed == 0 ? null : $"有 {missed} 个会话的末轮暂时不可读，正在重试。";
        // Lightweight display-only records never enter the persistent queue or affect eligibility.
        state.Watched = current.Values.OrderByDescending(t => t.Updated).Take(100)
            .Select(t =>
            {
                _recent.TryGetValue(t.Id, out var last);
                var (status, note) = last switch
                {
                    { QuotaFailure: true } => ("已跳过", "本次中断不符合续跑条件，或已处理。"),
                    { Completed: null } => ("监控中", "末轮尚未结束。仅在官方确认额度中断后才会排队。"),
                    { Status: "completed" } => ("正常结束", "末轮正常完成，无需续跑。"),
                    { Status: "interrupted" } => ("已停止", "末轮已中止，不会自动重启。"),
                    { Status: "failed" } => ("其他错误", "末轮失败原因不属于套餐额度耗尽。"),
                    _ => ("等待状态", "尚未读到末轮记录。")
                };
                var updated = t.Updated is > 0 and <= 253402300799
                    ? DateTimeOffset.FromUnixTimeSeconds(t.Updated).UtcDateTime : DateTime.UnixEpoch;
                return new SessionSummary(t.Id, t.Name, t.Cwd, t.Model, updated, last?.Id, status, note);
            }).ToArray();
        changed |= state.LastScanUtc == null || state.MonitoredCount != current.Count;
        state.MonitoredCount = current.Count;
        state.LastScanUtc = DateTime.UtcNow;
        return changed;
    }
}
