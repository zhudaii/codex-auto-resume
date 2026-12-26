using System.Text.Json;
using static CodexAutoResume.RateLimitsParser;

namespace CodexAutoResume;

/// <summary>
/// An unloaded app-server submits one durable message to the verified desktop owner.
/// It never runs thread/resume, queue/start, turn/start or turn/interrupt on this path.
/// </summary>
internal sealed class DesktopHandoff(CodexProtocol api, WorkItem item, string executable, string home)
{
    public bool Submitted { get; private set; }

    private static bool IsOurs(JsonElement entry, string clientId, string? submissionId)
    {
        var id = GetString(entry, "id");
        if (string.IsNullOrEmpty(id) || (submissionId != null && id != submissionId) ||
            GetString(entry, "clientUserMessageId") != clientId ||
            !entry.TryGetProperty("input", out var inputs) || inputs.ValueKind != JsonValueKind.Array ||
            inputs.GetArrayLength() != 1) return false;
        return GetString(inputs[0], "type") == "text" && GetString(inputs[0], "text") == Runner.ContinuationPrompt;
    }

    internal static async Task<bool> WithdrawAsync(CodexProtocol api, WorkItem item, string? submissionId, CancellationToken ct)
    {
        if (CommandLine.NoAutoResume || !item.ViaDesktop || item.OwnerHash != api.OwnerHash ||
            !Guid.TryParseExact(item.ClientMessageId, "D", out _)) return false;
        var threadId = item.ThreadId;
        var queue = await api.Call("thread/queue/list", new { threadId, limit = 100 }, ct, 4);
        var owned = CodexProtocol.Rows(queue).EnumerateArray()
            .Where(q => IsOurs(q, item.ClientMessageId, submissionId)).ToArray();
        if (owned.Length != 1) return false;
        var result = await api.Call("thread/queue/delete", new
        {
            threadId, queuedSubmissionId = GetString(owned[0], "id")
        }, ct, 4);
        return GetBool(result, "deleted") == true;
    }

    // clientTurnId is not populated for queued messages. Match the actual user item.
    private async Task<bool?> OurTurnAsync(string turnId, CancellationToken ct)
    {
        var result = await api.Call("thread/items/list", new
        {
            threadId = item.ThreadId, turnId, limit = 4, sortDirection = "asc", deferImages = true
        }, ct, 5);
        foreach (var row in CodexProtocol.Rows(result).EnumerateArray())
        {
            if (GetString(row, "turnId") != turnId || !TryGetObject(row, "item", out var message) ||
                GetString(message, "type") != "userMessage") continue;
            return GetString(message, "clientId") == item.ClientMessageId;
        }
        return null;
    }

    public async Task<Outcome> SendAsync(Func<bool> canStart, CancellationToken ct)
    {
        var threadId = item.ThreadId;
        if (!Guid.TryParseExact(item.ClientMessageId, "D", out _))
            throw new SafetyException("缺少本次消息标识，未提交。");
        var limits = await api.LimitsAsync(null, ct);
        var decision = RecoveryPolicy.Classify(limits, DateTime.UtcNow, item.ResetAtUtc, item.LimitKind);
        if (decision.Kind != RecoveryDecisionKind.Allowed)
            return new(decision.Kind == RecoveryDecisionKind.Blocked ? WorkStatus.NeedsAttention : WorkStatus.Waiting,
                decision.Note, limits);
        if (!DesktopWriter.OwnsLock(home, threadId, executable)) return new(WorkStatus.WaitingDesktop);
        if (CodexProtocol.Rows(await api.Call("thread/loaded/list", new { }, ct)).GetArrayLength() != 0)
            throw new SafetyException("提交进程意外加载了会话，未向桌面端发送消息。");
        await api.VerifyAsync(item, false, ct);
        ct.ThrowIfCancellationRequested();
        if (!canStart()) return new(WorkStatus.Waiting, "已暂停，未向桌面端提交。");

        string? submissionId = null;
        try
        {
            Submitted = true;
            var result = await api.Call("thread/queue/add", new
            {
                threadId, clientUserMessageId = item.ClientMessageId, input = Runner.ContinuationInput()
            }, ct, 10);
            if (!TryGetObject(result, "queuedSubmission", out var sent) || !IsOurs(sent, item.ClientMessageId, null))
                throw new SafetyException("无法确认桌面端排队回执，禁止重发。");
            submissionId = GetString(sent, "id");
            Logger.Info($"会话 {threadId[^8..]} 已通过官方队列提交，等待桌面端接收。");
            var expires = Environment.TickCount64 + 30000;
            long? disappeared = null;
            var ownerCheck = Environment.TickCount64 + 2000;
            while (Environment.TickCount64 < expires)
            {
                ct.ThrowIfCancellationRequested();
                var last = await api.LatestAsync(threadId, ct);
                if (last != null && last.Id != item.FailedTurnId)
                {
                    var ours = await OurTurnAsync(last.Id, ct);
                    if (ours == true)
                    {
                        if (!Guid.TryParseExact(last.Id, "D", out _)) throw new SafetyException("桌面端返回异常轮次编号。");
                        return new(WorkStatus.DesktopRunning, "桌面端已接管，执行、停止和审批请在原会话处理。",
                            limits, DesktopTurn: last.Id);
                    }
                    if (ours == false) throw new ChangedException("用户或桌面端已启动其他轮次，已取消续跑计划。");
                }
                else
                {
                    var queue = await api.Call("thread/queue/list", new { threadId, limit = 2 }, ct, 5);
                    if (CodexProtocol.Rows(queue).EnumerateArray().Any(q => !IsOurs(q, item.ClientMessageId, submissionId)))
                        throw new ChangedException("发现其他排队消息，已停止本次续跑。");
                    if (CodexProtocol.Rows(queue).GetArrayLength() == 0)
                    {
                        disappeared ??= Environment.TickCount64;
                        if (Environment.TickCount64 - disappeared > 4000)
                            throw new ChangedException("排队消息已撤销或未确认执行，不再自动提交。", true);
                    }
                    if (last is not { QuotaFailure: true } || last.Completed != item.FailureEpoch ||
                        await api.GoalAsync(threadId, ct) != item.GoalHash)
                        throw new ChangedException("原任务或末轮状态已变更。");
                    if (Environment.TickCount64 >= ownerCheck)
                    {
                        if (!DesktopWriter.OwnsLock(home, threadId, executable))
                            throw new SafetyException("桌面端已释放会话，未确认接收，禁止重发。");
                        ownerCheck = Environment.TickCount64 + 2000;
                    }
                }
                if (!canStart()) throw new ChangedException("暂停或账号状态变化，已停止本次续跑。", true);
                await Task.Delay(400, ct);
            }
            throw new SafetyException("桌面端未在 30 秒内确认接收，请人工检查原会话。");
        }
        catch
        {
            // A lost response does not authorize a retry. Only an exact match can be withdrawn.
            try
            {
                if (api.IsConnected && await WithdrawAsync(api, item, submissionId, CancellationToken.None))
                {
                    Submitted = false;
                    Logger.Info($"已撤回会话 {threadId[^8..]} 尚未开始的本次继续消息。");
                }
            }
            catch { Logger.Warn("无法确认撤回结果，请在桌面端检查队列。"); }
            throw;
        }
    }
}
