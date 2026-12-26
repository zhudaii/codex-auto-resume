using System.Text.Json;
using static CodexAutoResume.RateLimitsParser;

namespace CodexAutoResume;

internal sealed record Outcome(string Status, string Note = "", LimitsState? Limits = null,
    string? FailureTurn = null, long? CompletedAt = null, bool Manual = false, string? DesktopTurn = null);

/// <summary>One official writer per attempt. Dispose the child and release its lock before the next job.</summary>
internal sealed class ResumeAttempt(string executable, string home, WorkItem item)
{
    private readonly TaskCompletionSource<string> _manual = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<JsonElement> _terminal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _lost = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string? _started;
    public string? TurnId => Volatile.Read(ref _started);
    public bool Submitted { get; private set; }

    private void Notify(string method, JsonElement p)
    {
        if (GetString(p, "threadId") != item.ThreadId) return;
        if (method == "thread/status/changed" && TryGetObject(p, "status", out var status) &&
            status.TryGetProperty("activeFlags", out var flags) && flags.ValueKind == JsonValueKind.Array &&
            flags.EnumerateArray().Any(f => f.GetString() is "waitingOnApproval" or "waitingOnUserInput"))
            _manual.TrySetResult("需要人工审批或输入，已停止后台操作。");
        if (method == "turn/completed" && TryGetObject(p, "turn", out var turn))
            _terminal.TrySetResult(turn);
    }

    private static async Task InterruptAsync(CodexProtocol api, string threadId, string turnId)
    {
        if (!api.IsConnected) return;
        try { await api.Call("turn/interrupt", new { threadId, turnId }, CancellationToken.None, 5); }
        catch { Logger.Warn("本工具发起的轮次未确认中断，关闭独立 App Server 并禁止重试。"); }
    }

    private Outcome NeedsHuman() => new(WorkStatus.NeedsAttention, _manual.Task.Result, Manual: true);

    public async Task<Outcome> RunAsync(Func<bool> canStart, CancellationToken ct)
    {
        var threadId = item.ThreadId;
        try
        {
            await using var server = AppServerClient.Start(executable, home);
            server.Exited += (_, _) => _lost.TrySetResult();
            server.Notification += Notify;
            server.ManualActionRequired += request =>
            {
                var approval = AppServerClient.IsApprovalLike(request.Method);
                _manual.TrySetResult(approval ? "收到人工审批或输入请求，未代答。请在桌面端处理。" :
                    "收到后台无法处理的交互请求，请在桌面端检查。");
            };
            await server.InitializeAsync(Runner.AppVersion, ct);
            var api = new CodexProtocol(server, home);
            await api.AuthenticateAsync(item.Cwd, ct);
            await api.VerifyAsync(item, false, ct);
            if (!canStart()) return new(WorkStatus.Waiting, "暂停期间未提交继续指令。");
            if (_manual.Task.IsCompleted) return NeedsHuman();
            if (item.ViaDesktop)
            {
                var handoff = new DesktopHandoff(api, item, executable, home);
                try
                {
                    return await handoff.SendAsync(() => canStart() && !_manual.Task.IsCompleted, ct);
                }
                finally { Submitted = handoff.Submitted; }
            }
            if (WriterLockProbe.IsHeldByExternalWriter(home, threadId))
                return new(WorkStatus.WaitingDesktop, Runner.WriterBusy);
            await api.ResumeAsync(item, ct);
            if (_manual.Task.IsCompleted) return NeedsHuman();
            // The account-wide snapshot might have expired while another session was running.
            // Only a fresh permission for this loaded thread can authorize turn/start.
            var limits = await api.LimitsAsync(threadId, ct);
            var decision = RecoveryPolicy.Classify(limits, DateTime.UtcNow, item.ResetAtUtc, item.LimitKind);
            if (decision.Kind != RecoveryDecisionKind.Allowed)
                return new(decision.Kind == RecoveryDecisionKind.Blocked ? WorkStatus.NeedsAttention : WorkStatus.Waiting,
                    decision.Note, limits);
            await api.VerifyAsync(item, true, ct);
            if (_manual.Task.IsCompleted) return NeedsHuman();
            if (_terminal.Task.IsCompleted || _lost.Task.IsCompleted)
                return new(WorkStatus.NeedsAttention, "提交前收到意外的轮次或连接变化，未发送继续指令。");

            ct.ThrowIfCancellationRequested();
            if (!canStart()) return new(WorkStatus.Waiting, "暂停期间未提交继续指令。");
            Submitted = true;
            var response = await api.Call("turn/start", new
            {
                threadId,
                input = Runner.ContinuationInput(),
                clientUserMessageId = item.ClientMessageId
            }, ct, 60);
            if (!TryGetObject(response, "turn", out var started) ||
                GetString(started, "id") is not { Length: > 0 } turnId || !Guid.TryParseExact(turnId, "D", out _) ||
                turnId == item.FailedTurnId)
                return new(WorkStatus.NeedsAttention, "提交后没有收到有效的新轮次编号，不自动重试。");
            Volatile.Write(ref _started, turnId);
            Logger.Info($"已恢复并开始续跑原会话 {threadId[^8..]}，轮次 {turnId[^8..]}。");
            try
            {
                await Task.WhenAny(_manual.Task, _terminal.Task, _lost.Task).WaitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                await InterruptAsync(api, threadId, turnId);
                throw;
            }
            if (_manual.Task.IsCompleted)
            {
                if (!_terminal.Task.IsCompleted) await InterruptAsync(api, threadId, turnId);
                return NeedsHuman();
            }
            if (!_terminal.Task.IsCompleted) return new(WorkStatus.NeedsAttention, "执行中连接中断，结果未知，禁止重复提交。");
            var turn = await _terminal.Task;
            if (GetString(turn, "id") != turnId)
                return new(WorkStatus.NeedsAttention, "收到不同轮次的结束事件，需要人工确认。");
            var error = TryGetObject(turn, "error", out var te) ? RecoveryPolicy.ExtractErrorCode(te) : null;
            return GetString(turn, "status") switch
            {
                "completed" when te.ValueKind != JsonValueKind.Object => new(WorkStatus.Completed, "续跑正常完成。", limits),
                "interrupted" => new(WorkStatus.Stopped, "会话已停止，不自动重启。", limits),
                "failed" when RecoveryPolicy.IsQuotaExhaustedError(error) =>
                    new(WorkStatus.Waiting, "再次触发额度限制，重新进入等待状态。", null, turnId, GetLong(turn, "completedAt")),
                _ => new(WorkStatus.NeedsAttention, "续跑出现其他错误或返回未知状态，不自动重试。", limits)
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new(WorkStatus.Stopped, "已停止本工具的续跑，不再自动重启。");
        }
        catch (ChangedException ex)
        {
            return new(ex.Stopped ? WorkStatus.Stopped : WorkStatus.Superseded, ex.Message);
        }
        catch (SafetyException ex) { return new(WorkStatus.NeedsAttention, ex.Message); }
        catch (RpcException ex) when (!Submitted && ex.Method == "thread/resume" && ex.Code == -32600 &&
            (ex.Message.Contains("active writer", StringComparison.OrdinalIgnoreCase) ||
             ex.Message.Contains("writer lock", StringComparison.OrdinalIgnoreCase)))
        {
            return new(WorkStatus.WaitingDesktop, Runner.WriterBusy);
        }
        catch (Exception ex)
        {
            if (_manual.Task.IsCompleted) return NeedsHuman();
            var details = ex is RpcException rpc ? $"{rpc.Method} ({rpc.Code})" : ex.GetType().Name;
            if (Submitted)
                return new(WorkStatus.NeedsAttention, $"已提交继续指令，但没有确认结果。禁止重发。{details}");
            if (ex is RpcException { Code: -32600 or -32601 or -32602 })
                return new(WorkStatus.NeedsAttention, $"官方协议拒绝请求，未提交继续指令。{details}");
            return new(WorkStatus.Waiting, $"连接或读取失败，未发送继续指令。稍后复查。{details}");
        }
    }
}
