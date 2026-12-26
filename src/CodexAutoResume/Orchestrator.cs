using System.Collections.Concurrent;
using System.Text.Json;

namespace CodexAutoResume;

/// <summary>One state writer. The execution child owns only its own Codex thread and never mutates this queue.</summary>
public sealed class Runner(AppSettings settings, string codexHome)
{
    public const string AppVersion = "1.3.1";
    public const string ContinuationPrompt =
        "Continue the original task from the existing conversation context after the Codex usage limit reset. " +
        "Resume from the last confirmed step. Check existing work before repeating anything, especially external actions. " +
        "Preserve the user's goal, original working directory, constraints and approval requirements. " +
        "If already complete or waiting for a human, stop without changes. Never bypass usage limits, use paid APIs, " +
        "purchase credits, or grant approvals.";

    internal static object[] ContinuationInput() =>
        [new { type = "text", text = ContinuationPrompt, text_elements = Array.Empty<object>() }];

    internal const string WriterBusy = "其他进程持有官方写锁，暂不能通过桌面端排队。释放后会自动复查。";

    private readonly ThreadMonitor _monitor = new(settings);
    private readonly List<WorkItem> _cleanup = [];
    private readonly ConcurrentDictionary<string, byte> _stop = new();
    private readonly string _homeHash = CodexProtocol.Digest(CodexProtocol.NormalizePath(codexHome));
    private PersistentState _state = new();
    private PersistentState _snapshot = new();
    private CodexProtocol? _api;
    private AppServerClient? _reader;
    private WorkItem? _active;
    private ResumeAttempt? _attempt;
    private Task<Outcome>? _job;
    private CancellationTokenSource? _jobCts;
    private int _pause = settings.Paused ? 1 : 0;
    private int _refresh;
    private int _authChanged;
    private sealed record ScopeRequest(string? ThreadId, TaskCompletionSource<string?> Result);
    private ScopeRequest? _scopeRequest;
    private bool _storeInvalid;
    private bool _dirty;
    private bool _refreshView;
    private bool _canDispatch;
    private DateTime _nextConnect, _nextScan, _nextRefresh, _nextDiscovery, _lastSave;
    private string? _lastProblem;

    public PersistentState GetSnapshot() => Volatile.Read(ref _snapshot);
    public void RequestPause(bool paused) => Volatile.Write(ref _pause, paused ? 1 : 0);
    public void RequestImmediateRefresh() => Interlocked.Exchange(ref _refresh, 1);
    public Task<string?> SelectScopeAsync(string? threadId)
    {
        var result = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (Interlocked.CompareExchange(ref _scopeRequest, new ScopeRequest(threadId, result), null) != null)
            result.TrySetResult("正在切换监控范围，请稍候。");
        return result.Task;
    }

    public void RequestStop(string itemId)
    {
        _stop.TryAdd(itemId, 0);
        if (Volatile.Read(ref _active)?.Id == itemId)
        {
            try { Volatile.Read(ref _jobCts)?.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    private bool Paused => Volatile.Read(ref _pause) == 1 || CommandLine.NoAutoResume || _storeInvalid || settings.LoadError != null;
    private IEnumerable<WorkItem> Pending => _state.Items.Where(i => WorkStatus.IsActive(i.Status) && i != _active);

    private void Restore()
    {
        try
        {
            if (File.Exists(settings.StateFile))
            {
                _state = JsonSerializer.Deserialize<PersistentState>(File.ReadAllText(settings.StateFile), JsonOptions.Compact)
                    ?? throw new JsonException();
                if (_state.SchemaVersion is not (1 or 2) || _state.Items == null || _state.HandledTurns == null ||
                    _state.UncertainThreads == null || (_state.HomeHash != null && _state.HomeHash != _homeHash) ||
                    (CommandLine.ScopeThreadId != null && _state.ScopeThreadId != CommandLine.ScopeThreadId) ||
                    (_state.ScopeThreadId != null && !Guid.TryParseExact(_state.ScopeThreadId, "D", out _)) ||
                    _state.Items.Any(i => i == null || (_state.ScopeThreadId != null && i.ThreadId != _state.ScopeThreadId &&
                        (WorkStatus.IsActive(i.Status) || i.CheckPendingMessage)) || !Guid.TryParse(i.Id, out _) || !Guid.TryParseExact(i.ThreadId, "D", out _) ||
                        string.IsNullOrEmpty(i.FailedTurnId) || string.IsNullOrEmpty(i.Status)) ||
                    _state.Items.Select(i => i.Id).Distinct().Count() != _state.Items.Count)
                    throw new InvalidDataException();
            }
        }
        catch
        {
            _storeInvalid = true;
            _state = new PersistentState { LastError = "状态文件无效或属于其他会话目录。已保留原文件并禁止自动续跑。" };
            Logger.Error(_state.LastError);
        }
        var now = DateTime.UtcNow;
        _state.SchemaVersion = 2;
        _state.ScopeThreadId ??= CommandLine.ScopeThreadId;
        _state.HomeHash = _homeHash;
        _state.LastAuthMode = null;
        _state.Connected = false;
        _state.Limits = null;
        _state.LastScanUtc = null;
        _state.ScanError = null;
        _state.MonitoredCount = 0;
        _state.CodexPath = null; // Never execute a path from mutable state.
        _state.CodexVersion = null;
        _state.ObserveOnly = CommandLine.NoAutoResume || _storeInvalid || settings.LoadError != null;
        _state.Paused = Paused;
        var open = new HashSet<string>();
        foreach (var item in _state.Items.OrderByDescending(i => i.UpdatedAtUtc))
        {
            if (!WorkStatus.IsActive(item.Status))
            {
                if (item.CheckPendingMessage && item.ViaDesktop) _cleanup.Add(item);
                _state.HandledTurns.TryAdd(ThreadMonitor.Key(item.ThreadId, item.FailedTurnId), item.UpdatedAtUtc);
                continue;
            }
            if (item.Status is WorkStatus.Resuming or WorkStatus.Running)
            {
                if (item.ViaDesktop && item.ClientMessageId != null)
                {
                    item.CheckPendingMessage = true;
                    _cleanup.Add(item);
                }
                _state.UncertainThreads.Add(item.ThreadId);
                ThreadMonitor.Finish(_state, item, WorkStatus.NeedsAttention, "上次退出时执行结果未确认。请在桌面端检查，不自动重启。", now);
            }
            else if (!open.Add(item.ThreadId) || item.OwnerHash == null || item.GoalHash == null ||
                _state.HandledTurns.ContainsKey(ThreadMonitor.Key(item.ThreadId, item.FailedTurnId)))
                ThreadMonitor.Finish(_state, item, WorkStatus.NeedsAttention, "重复项或旧版任务缺少身份信息，请在桌面端确认。", now);
            else if (item.Status == WorkStatus.DesktopRunning)
            {
                if (!item.ViaDesktop || !Guid.TryParseExact(item.ResumeTurnId, "D", out _) ||
                    !Guid.TryParseExact(item.ClientMessageId, "D", out _))
                    ThreadMonitor.Finish(_state, item, WorkStatus.NeedsAttention, "缺少桌面端回执，请人工检查。", now);
            }
            else
            {
                item.Status = WorkStatus.Waiting;
                item.NextCheckUtc = now;
            }
        }
        _dirty = true;
    }

    private void Trim(DateTime now)
    {
        var expired = now.AddHours(-721);
        foreach (var k in _state.HandledTurns.Where(kv => kv.Value < expired).Select(kv => kv.Key).ToArray())
            _state.HandledTurns.Remove(k);
        foreach (var old in _state.Items.Where(i => !i.CheckPendingMessage && !WorkStatus.IsActive(i.Status))
                     .OrderByDescending(i => i.UpdatedAtUtc).Skip(60).ToArray()) _state.Items.Remove(old);
    }

    private bool Publish(bool force = false)
    {
        var now = DateTime.UtcNow;
        if (!force && !_dirty && now - _lastSave < TimeSpan.FromMinutes(1))
        {
            if (_refreshView) UpdateView();
            return true;
        }
        _state.LastHeartbeatUtc = now;
        _state.Paused = Paused;
        Trim(now);
        if (settings.LoadError != null) _state.LastError = settings.LoadError;
        var ok = !_storeInvalid;
        if (ok)
        {
            try { AtomicFile.WriteAllText(settings.StateFile, JsonSerializer.Serialize(_state, JsonOptions.Indented)); }
            catch (Exception ex)
            {
                _storeInvalid = true;
                ok = false;
                _state.LastError = "无法保存队列，已暂停。请检查磁盘空间与数据目录权限后重启。";
                _state.Paused = _state.ObserveOnly = true;
                Logger.Error(_state.LastError + " " + ex.GetType().Name);
            }
        }
        UpdateView();
        _lastSave = now;
        _dirty = false;
        return ok;
    }

    private void UpdateView()
    {
        var view = Clone(_state);
        // Entries are display-only and replaced as a whole. No private title is persisted for ordinary sessions.
        view.Watched = _state.Watched;
        Volatile.Write(ref _snapshot, view);
        _refreshView = false;
    }

    private static T Clone<T>(T value) => JsonSerializer.Deserialize<T>(
        JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions.Compact), JsonOptions.Compact)!;

    public async Task RunAsync(CancellationToken ct)
    {
        Restore();
        Publish(true);
        Logger.Info($"Codex Auto Resume {AppVersion} 已启动。回溯 {(_state.ObserveOnly ? "（只读）" : "")}{settings.ResumeLookbackHours} 小时。");
        try
        {
            while (!ct.IsCancellationRequested && !_storeInvalid)
            {
                ApplyControls();
                await CollectAttemptAsync();
                try { await TickAsync(ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    var reason = ex switch
                    {
                        SafetyException or InvalidOperationException => ex.Message,
                        RpcException rpc => $"官方接口 {rpc.Method} 暂不可用（{rpc.Code}）。",
                        _ => $"无法连接或读取官方客户端（{ex.GetType().Name}）。"
                    };
                    await DisconnectAsync();
                    _state.LastError = reason;
                    _state.Limits = null;
                    _nextConnect = DateTime.UtcNow.AddSeconds(Math.Max(settings.RecoveryPollSeconds, 5));
                    _dirty = true;
                    if (_lastProblem != reason) Logger.Warn(reason + " 未启动新轮次，稍后重试。");
                    _lastProblem = reason;
                }
                Publish();
                await Task.Delay(_job == null && settings.RolloutPollSeconds >= 2 ? 750 : 250, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            if (_job != null)
            {
                _jobCts?.Cancel();
                await _job;
                await CollectAttemptAsync();
            }
            await DisconnectAsync();
            Publish(true);
            Logger.Info("守护已停止。");
        }
    }

    // Process scope changes on the state writer. Keep the same dedupe history across UI switches.
    private string? ApplyScope(string? target)
    {
        if (_state.ObserveOnly || CommandLine.ScopeThreadId != null || _storeInvalid)
            return "本次启动已固定监控范围。";
        if (target != null)
        {
            if (!Guid.TryParseExact(target, "D", out _) ||
                !_state.Watched.Any(i => i.ThreadId == target) && !_state.Items.Any(i =>
                    i.ThreadId == target && WorkStatus.IsActive(i.Status)))
                return "该会话已离开监控列表，请刷新后重试。";
            if (_state.Items.Any(i => i.ThreadId != target && (WorkStatus.IsActive(i.Status) || i.CheckPendingMessage)))
                return "其他会话还有正在执行或等待的任务。请先处理这些任务，再缩小范围。";
        }
        _state.ScopeThreadId = target;
        _state.Watched = [];
        _state.MonitoredCount = 0;
        _state.LastScanUtc = null;
        _canDispatch = false;
        if (!Publish(true)) return "监控范围未能保存，已停止新任务。";
        _nextScan = DateTime.MinValue;
        Logger.Info(target == null ? "已恢复监控全部近期会话。" : $"已限定监控会话 {target[^8..]}。");
        return null;
    }

    private void ApplyControls()
    {
        var now = DateTime.UtcNow;
        if (Interlocked.Exchange(ref _scopeRequest, null) is { } request)
            request.Result.TrySetResult(ApplyScope(request.ThreadId));
        if (!_state.ObserveOnly && _state.Paused != Paused)
        {
            settings.Paused = Paused;
            try { settings.Save(); }
            catch
            {
                RequestPause(true);
                settings.Paused = true;
                settings.LoadError = "无法保存设置，已停止新任务。请检查目录权限。";
                _state.ObserveOnly = true;
            }
            _state.Paused = Paused;
            foreach (var item in Pending.Where(i => i.Status == WorkStatus.Queued))
            {
                item.Status = WorkStatus.Waiting;
                item.NextCheckUtc = now;
            }
            if (!Paused) RequestImmediateRefresh();
            Logger.Info(Paused ? "已暂停自动续跑，继续监控。" : "已恢复自动续跑。");
            _dirty = true;
        }
        foreach (var id in _stop.Keys)
        {
            var item = _state.Items.FirstOrDefault(i => i.Id == id);
            if (item != null && WorkStatus.IsActive(item.Status))
            {
                if (item == _active)
                {
                    _jobCts?.Cancel();
                    continue;
                }
                ThreadMonitor.Finish(_state, item, WorkStatus.Stopped, item.Status == WorkStatus.DesktopRunning
                    ? "已停止跟踪。正在执行的轮次请在桌面端停止。" : "用户已取消本次自动续跑。", now);
                Logger.Info($"用户已取消会话 {item.ThreadId[^8..]} 的等待。");
                _dirty = true;
            }
            _stop.TryRemove(id, out _);
        }
    }

    private async Task DisconnectAsync()
    {
        _canDispatch = false;
        _api = null;
        _state.Connected = false;
        if (_reader != null) await _reader.DisposeAsync();
        _reader = null;
    }

    private async Task ConnectAsync(CancellationToken ct, bool allowReuse = false)
    {
        var install = await CodexLocator.DiscoverAsync(settings, codexHome, ct);
        if (allowReuse && _api?.IsConnected == true && _state.CodexVersion == install.Version &&
            CodexProtocol.SamePath(_state.CodexPath, install.Path))
        {
            // Validate the login again without tearing down a healthy reader every 15 minutes.
            await _api.AuthenticateAsync(null, ct);
            _nextDiscovery = DateTime.UtcNow.AddMinutes(15);
            return;
        }
        await DisconnectAsync();
        _state.CodexVersion = install.Version;
        _state.CodexPath = install.Path;
        _reader = AppServerClient.Start(install.Path, codexHome);
        _reader.Notification += (name, p) =>
        {
            if (name == "account/updated" && RateLimitsParser.GetString(p, "reason") != "workspaceRoutingReady")
                Interlocked.Exchange(ref _authChanged, 1);
        };
        await _reader.InitializeAsync(AppVersion, ct);
        var api = new CodexProtocol(_reader, codexHome);
        await api.AuthenticateAsync(null, ct);
        _state.LastAuthMode = "chatgpt";
        _state.Connected = true;
        _state.LastError = null;
        _lastProblem = null;
        _api = api;
        _nextScan = _nextRefresh = DateTime.MinValue;
        _nextDiscovery = DateTime.UtcNow.AddMinutes(15);
        _dirty = true;
        Logger.Info($"已连接官方 Codex {install.Version}，已确认 ChatGPT 账号。");
    }

    private async Task TickAsync(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var refresh = Interlocked.Exchange(ref _refresh, 0) == 1;
        if (refresh) _nextScan = _nextRefresh = _nextConnect = DateTime.MinValue;
        var reconnect = Interlocked.Exchange(ref _authChanged, 0) != 0 || _api?.IsConnected != true ||
            !File.Exists(_state.CodexPath);
        if (reconnect || (now >= _nextDiscovery && _job == null))
        {
            if (now < _nextConnect) return;
            await ConnectAsync(ct, allowReuse: !reconnect);
        }
        var api = _api!;
        if (_cleanup.Count > 0 && !_state.ObserveOnly)
        {
            foreach (var old in _cleanup.ToArray())
            {
                if (old.OwnerHash != api.OwnerHash) continue;
                if (await DesktopHandoff.WithdrawAsync(api, old, null, ct))
                    old.ManualReason = old.LastError = "已撤回上次未运行的继续消息。请人工确认。";
                old.CheckPendingMessage = false;
                old.UpdatedAtUtc = DateTime.UtcNow;
                _dirty = true;
                _cleanup.Remove(old);
            }
        }
        if (now >= _nextScan)
        {
            _canDispatch = false;
            var priorError = _state.ScanError;
            var changed = await _monitor.ScanAsync(api, _state, _active?.ThreadId, ct);
            _canDispatch = true;
            _nextScan = DateTime.UtcNow.AddSeconds(settings.RolloutPollSeconds);
            _dirty |= changed || priorError != _state.ScanError;
            _refreshView = true;
        }
        now = DateTime.UtcNow;
        foreach (var item in Pending.Where(i => i.Status == WorkStatus.WaitingDesktop && i.NextCheckUtc <= now))
        {
            if (WriterLockProbe.IsHeldByExternalWriter(codexHome, item.ThreadId) &&
                (!settings.UseDesktopQueue || !DesktopWriter.OwnsLock(codexHome, item.ThreadId, _state.CodexPath!)))
                item.NextCheckUtc = now.AddSeconds(settings.DesktopRetrySeconds);
            else
            {
                item.Status = WorkStatus.Waiting;
                item.NextCheckUtc = now;
                item.LastError = "会话可用，正在重新核对额度。";
                _dirty = true;
            }
        }
        var due = Pending.Any(i => i.Status == WorkStatus.Waiting && i.NextCheckUtc <= now);
        var periodic = now >= _nextRefresh;
        if (due || periodic)
        {
            // The execution client always re-checks independently before submitting.
            var limits = await api.LimitsAsync(null, ct);
            now = DateTime.UtcNow;
            _state.Limits = limits;
            _state.LastError = null;
            _nextRefresh = now.AddMinutes(5);
            foreach (var item in Pending.Where(i => i.Status == WorkStatus.Waiting && (periodic || i.NextCheckUtc <= now)).ToArray())
                ApplyLimits(item, limits, now);
            _dirty = true;
        }
        if (!_canDispatch || Volatile.Read(ref _scopeRequest) != null || Paused || _active != null || _state.CodexPath == null || Volatile.Read(ref _authChanged) != 0) return;
        foreach (var item in Pending.Where(i => i.Status == WorkStatus.Queued && i.NextCheckUtc <= now)
                     .OrderBy(i => i.ResetAtUtc ?? DateTime.MaxValue).ThenBy(i => i.DetectedAtUtc).ToArray())
        {
            if (_stop.ContainsKey(item.Id) || (_state.ScopeThreadId is string only && item.ThreadId != only)) continue;
            if (_state.UncertainThreads.Contains(item.ThreadId) ||
                _state.HandledTurns.ContainsKey(ThreadMonitor.Key(item.ThreadId, item.FailedTurnId)))
            {
                ThreadMonitor.Finish(_state, item, WorkStatus.NeedsAttention, "本轮已处理或历史结果不确定，未自动执行。", now);
                _dirty = true;
                continue;
            }
            item.ViaDesktop = WriterLockProbe.IsHeldByExternalWriter(codexHome, item.ThreadId);
            if (item.ViaDesktop && (!settings.UseDesktopQueue ||
                !DesktopWriter.OwnsLock(codexHome, item.ThreadId, _state.CodexPath)))
            {
                WaitForDesktop(item, now);
                continue;
            }
            Dispatch(item, _state.CodexPath, ct);
            break;
        }
    }

    private void ApplyLimits(WorkItem item, LimitsState limits, DateTime now)
    {
        var decision = RecoveryPolicy.Classify(limits, now, item.ResetAtUtc, item.LimitKind);
        item.UpdatedAtUtc = now;
        if (decision.Kind == RecoveryDecisionKind.Blocked)
        {
            ThreadMonitor.Finish(_state, item, WorkStatus.NeedsAttention, decision.Note, now);
            Logger.Warn($"会话 {item.ThreadId[^8..]} 已转人工。{decision.Note}");
            return;
        }
        if (decision.Kind == RecoveryDecisionKind.Allowed)
        {
            item.Status = WorkStatus.Queued;
            item.NextCheckUtc = item.BackoffUntilUtc > now ? item.BackoffUntilUtc.Value : now;
            item.LastError = item.NextCheckUtc > now ? "刚收到重复的额度错误，短暂等待后复核。" : "";
            return;
        }
        item.Status = WorkStatus.Waiting;
        item.LastError = decision.Note;
        if (decision.ResetAtUtc is DateTime reset)
        {
            var changed = item.ResetAtUtc != reset;
            item.ResetAtUtc = reset;
            if (decision.LimitKind != "待确认") item.LimitKind = decision.LimitKind;
            if (changed) Logger.Info($"会话 {item.ThreadId[^8..]} 等待 {item.LimitKind} 额度重置，预计 {RecoveryPolicy.FormatReset(reset)}。");
            if (reset.AddSeconds(2) > now)
            {
                item.NextCheckUtc = reset.AddSeconds(2);
                item.BackoffUntilUtc = null;
                return;
            }
        }
        item.NextCheckUtc = now.AddSeconds(settings.RecoveryPollSeconds);
    }

    private void WaitForDesktop(WorkItem item, DateTime now)
    {
        item.Status = WorkStatus.WaitingDesktop;
        item.UpdatedAtUtc = now;
        item.NextCheckUtc = now.AddSeconds(settings.DesktopRetrySeconds);
        item.LastError = WriterBusy;
        Logger.Info($"会话 {item.ThreadId[^8..]} 等待桌面端释放官方写锁。");
        _dirty = true;
    }

    private void Dispatch(WorkItem item, string executable, CancellationToken ct)
    {
        item.Status = WorkStatus.Resuming;
        item.UpdatedAtUtc = DateTime.UtcNow;
        item.LastError = "";
        item.ResumeTurnId = "";
        item.ClientMessageId = Guid.NewGuid().ToString("D");
        // Persist intent *before* acquiring the writer or sending input. A crash cannot silently replay a turn.
        if (!Publish(true) || Paused)
        {
            item.Status = WorkStatus.Waiting;
            return;
        }
        var attempt = new ResumeAttempt(executable, codexHome, Clone(item));
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _jobCts = cts;
        _active = item;
        _attempt = attempt;
        Logger.Info($"开始通过官方 app-server 恢复会话 {item.ThreadId[^8..]}，核对末轮与账号。");
        _job = attempt.RunAsync(() => !Paused && !_stop.ContainsKey(item.Id) && Volatile.Read(ref _authChanged) == 0, cts.Token);
    }

    private async Task CollectAttemptAsync()
    {
        if (_job == null || _attempt == null || _active == null) return;
        var item = _active;
        if (_attempt.TurnId is string started && item.Status != WorkStatus.Running)
        {
            item.Status = WorkStatus.Running;
            item.ResumeTurnId = started;
            item.StartedTurns++;
            item.UpdatedAtUtc = DateTime.UtcNow;
            Publish(true);
        }
        if (!_job.IsCompleted) return;
        var result = await _job;
        var now = DateTime.UtcNow;
        if (_attempt.TurnId is string id && string.IsNullOrEmpty(item.ResumeTurnId))
        {
            item.ResumeTurnId = id;
            item.StartedTurns++;
        }
        if (result.DesktopTurn != null)
        {
            item.ResumeTurnId = result.DesktopTurn;
            item.StartedTurns++;
        }
        if (_attempt.Submitted && string.IsNullOrEmpty(item.ResumeTurnId))
        {
            _state.UncertainThreads.Add(item.ThreadId);
            if (item.ViaDesktop)
            {
                item.CheckPendingMessage = true;
                _cleanup.Add(item);
            }
        }
        var cancelled = _stop.TryRemove(item.Id, out _);
        _jobCts?.Dispose();
        _jobCts = null;
        _job = null;
        _active = null;
        _attempt = null;
        item.UpdatedAtUtc = now;
        if (result.Limits != null) _state.Limits = result.Limits;
        if (cancelled && result.Status != WorkStatus.Completed)
            result = new(WorkStatus.Stopped, "用户已停止自动续跑。");
        if (result.FailureTurn != null)
            ThreadMonitor.Rearm(_state, item, result.FailureTurn, result.CompletedAt, now);
        else if (result.Status == WorkStatus.DesktopRunning)
        {
            item.Status = result.Status;
            item.LastError = result.Note;
            Logger.Info($"会话 {item.ThreadId[^8..]} {item.LastError}");
        }
        else if (result.Status == WorkStatus.WaitingDesktop) WaitForDesktop(item, now);
        else if (result.Status == WorkStatus.Waiting)
        {
            item.Status = WorkStatus.Waiting;
            item.LastError = result.Note;
            item.NextCheckUtc = now.AddSeconds(settings.RecoveryPollSeconds);
            if (result.Limits != null) ApplyLimits(item, result.Limits, now);
            else Logger.Warn($"会话 {item.ThreadId[^8..]} {result.Note}");
        }
        else
        {
            item.ApprovalRequired = result.Manual;
            ThreadMonitor.Finish(_state, item, result.Status, result.Note, now);
            Logger.Info($"会话 {item.ThreadId[^8..]} {result.Note}");
        }
        _nextScan = DateTime.MinValue;
        _nextRefresh = DateTime.MinValue;
        Publish(true);
    }
}
