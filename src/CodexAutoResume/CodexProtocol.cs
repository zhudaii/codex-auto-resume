using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static CodexAutoResume.RateLimitsParser;

namespace CodexAutoResume;

internal sealed class SafetyException(string explanation) : Exception(explanation);
internal sealed class ChangedException(string explanation, bool stopped = false) : Exception(explanation)
{
    public bool Stopped { get; } = stopped;
}

internal sealed record DesktopThread(string Id, string Cwd, string Name, string? Model, long Updated, string Status);
internal sealed record LastTurn(string Id, string Status, string? Code, long? Completed)
{
    public bool QuotaFailure => Status == "failed" && RecoveryPolicy.IsQuotaExhaustedError(Code) &&
        Guid.TryParseExact(Id, "D", out _) && Completed is > 0 and <= 253402300799;
}

/// <summary>The only interface that can read account data or resume an existing desktop conversation.</summary>
internal sealed class CodexProtocol(AppServerClient client, string home)
{
    public static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public static string NormalizePath(string path)
    {
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) path = @"\\" + path[8..];
        else if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) path = path[4..];
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)).ToUpperInvariant();
    }

    public static bool SamePath(string? a, string? b) => !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b) &&
        Path.IsPathFullyQualified(a) && Path.IsPathFullyQualified(b) && NormalizePath(a) == NormalizePath(b);

    private string? _accountId;
    public string? OwnerHash { get; private set; }
    public bool IsConnected => client.IsRunning;

    public Task<JsonElement> Call(string method, object parameters, CancellationToken ct, int seconds = 20)
    {
        if (CommandLine.NoAutoResume && method is "thread/resume" or "turn/start" or "turn/interrupt" or "thread/queue/add" or "thread/queue/delete")
            throw new SafetyException("只读模式禁止发送执行请求。");
        return client.RequestAsync(method, parameters, TimeSpan.FromSeconds(seconds), ct);
    }

    private static JsonElement RequiredObject(JsonElement value, string name) =>
        TryGetObject(value, name, out var obj) ? obj : throw new SafetyException($"官方协议未返回 {name} 对象。");

    internal static JsonElement Rows(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("data", out var data) ||
            data.ValueKind != JsonValueKind.Array) throw new SafetyException("官方协议未返回有效列表。");
        return data;
    }

    public async Task AuthenticateAsync(string? cwd, CancellationToken ct)
    {
        if (!SamePath(client.ReportedCodexHome, home))
            throw new SafetyException("App Server 的会话目录与监控目录不一致。");

        var config = RequiredObject(await Call("config/read", new { cwd, includeLayers = false, excludeOrigins = true }, ct), "config");
        if (GetString(config, "model_provider") is not (null or "openai") ||
            GetString(config, "forced_login_method") != "chatgpt" ||
            (TryGetObject(config, "model_providers", out var providers) && providers.TryGetProperty("openai", out _)))
            throw new SafetyException("当前配置不是官方 ChatGPT 登录与 OpenAI 提供方，已禁止发起任务。");

        var backend = GetString(config, "chatgpt_base_url")?.TrimEnd('/');
        var custom = GetString(config, "openai_base_url");
        if (CommandLine.IsolatedTest)
        {
            // Only synthetic fixtures, never the user's CODEX_HOME, are allowed to use loopback.
            if (CommandLine.CodexHome == null || CommandLine.DataDir == null ||
                SamePath(home, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex")) ||
                !Uri.TryCreate(backend, UriKind.Absolute, out var uri) || uri.Host != "127.0.0.1" ||
                backend != $"http://127.0.0.1:{uri.Port}/backend-api" || custom != $"http://127.0.0.1:{uri.Port}/v1" ||
                GetString(config, "model") != "mock-model")
                throw new SafetyException("测试需要独立目录和本机模拟服务。");
        }
        else if (backend != "https://chatgpt.com/backend-api" || !string.IsNullOrWhiteSpace(custom))
            throw new SafetyException("检测到非官方服务地址或自定义接口，不自动续跑。");

        var result = await Call("account/read", new { refreshToken = false }, ct);
        if (!TryGetObject(result, "account", out var account) || GetString(account, "type") != "chatgpt" ||
            GetBool(result, "requiresOpenaiAuth") != true)
            throw new SafetyException("仅支持桌面端 ChatGPT 登录。请先在官方客户端登录。");
        var user = GetString(result, "userId");
        var routing = RequiredObject(result, "workspaceRouting");
        var workspace = GetString(routing, "chatgptAccountId");
        if (string.IsNullOrWhiteSpace(workspace) || string.IsNullOrWhiteSpace(user))
            throw new SafetyException("无法确认当前 ChatGPT 用户或工作区。");
        if (CommandLine.IsolatedTest && (workspace != "account-mock-001" || user != "user-mock-001"))
            throw new SafetyException("本地模拟服务只允许合成账号。");
        var hash = Digest(user + "\n" + workspace);
        if (OwnerHash != null && OwnerHash != hash)
            throw new SafetyException("登录账号或工作区已切换。");
        OwnerHash = hash;
        _accountId = workspace;
    }

    public async Task<LimitsState> LimitsAsync(string? threadId, CancellationToken ct)
    {
        var response = await Call("account/rateLimits/read", new { excludeResetCreditDetails = true, threadId }, ct);
        if (string.IsNullOrEmpty(_accountId) || GetString(response, "accountId") != _accountId)
            throw new SafetyException("额度快照不属于当前登录工作区，无法自动续跑。");
        return ParseGetResponse(response);
    }

    private static DesktopThread? ParseThread(JsonElement t)
    {
        var id = GetString(t, "id");
        var cwd = GetString(t, "cwd");
        if (!Guid.TryParseExact(id, "D", out _) || string.IsNullOrEmpty(cwd) || !Path.IsPathFullyQualified(cwd) ||
            GetBool(t, "ephemeral") != false || GetString(t, "originator") != "Codex Desktop" ||
            GetString(t, "source") != "vscode" || GetString(t, "modelProvider") != "openai" ||
            GetString(t, "parentThreadId") != null || GetString(t, "attachedToThreadId") != null ||
            GetString(t, "agentRole") != null || GetString(t, "agentNickname") != null ||
            GetString(t, "threadSource") != null) return null;
        var name = GetString(t, "name")?.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (string.IsNullOrWhiteSpace(name)) name = "会话 " + id[^8..];
        var status = GetString(RequiredObject(t, "status"), "type") ?? "unknown";
        return new DesktopThread(id, cwd, name.Length > 90 ? name[..90] + "…" : name, GetString(t, "model"),
            GetLong(t, "updatedAt") ?? 0, status);
    }

    public async Task<List<DesktopThread>> ListAsync(long cutoff, string[]? ids, CancellationToken ct)
    {
        var found = new List<DesktopThread>();
        var cursors = new HashSet<string>();
        string? cursor = null;
        do
        {
            var response = await Call("thread/list", new
            {
                limit = 100, sortKey = "updated_at", sortDirection = "desc", archived = false,
                currentAccountOnly = true, modelProviders = new[] { "openai" }, sourceKinds = new[] { "vscode" },
                useStateDbOnly = true, includedThreadIds = ids, cursor,
            }, ct);
            foreach (var row in Rows(response).EnumerateArray())
            {
                if (ParseThread(row) is not { } thread) continue;
                if (thread.Updated > 0 && thread.Updated < cutoff) return found;
                if (ids == null || ids.Contains(thread.Id)) found.Add(thread);
            }
            cursor = GetString(response, "nextCursor");
            if (cursor != null && !cursors.Add(cursor)) throw new SafetyException("会话分页未前进，暂停本次扫描。");
        } while (!string.IsNullOrWhiteSpace(cursor));
        return found;
    }

    public async Task<LastTurn?> LatestAsync(string id, CancellationToken ct)
    {
        var response = await Call("thread/turns/list", new
        {
            threadId = id, limit = 1, sortDirection = "desc", itemsView = "notLoaded"
        }, ct);
        var data = Rows(response);
        if (data.GetArrayLength() == 0) return null;
        var t = data[0];
        return new LastTurn(GetString(t, "id") ?? "", GetString(t, "status") ?? "",
            TryGetObject(t, "error", out var e) ? RecoveryPolicy.ExtractErrorCode(e) : null, GetLong(t, "completedAt"));
    }

    public async Task<string> CheckIntentAsync(string threadId, CancellationToken ct)
    {
        var queue = await Call("thread/queue/list", new { threadId, limit = 1 }, ct);
        if (Rows(queue).GetArrayLength() != 0 || GetString(queue, "nextCursor") != null)
            throw new ChangedException("桌面端已有排队的用户输入，已取消本次续跑。");
        return await GoalAsync(threadId, ct);
    }

    internal async Task<string> GoalAsync(string threadId, CancellationToken ct)
    {
        var result = await Call("thread/goal/get", new { threadId }, ct);
        if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("goal", out var goal))
            throw new SafetyException("无法检查原会话目标。");
        if (goal.ValueKind == JsonValueKind.Null) return "none";
        var status = GetString(goal, "status");
        if (status is not ("active" or "usageLimited"))
            throw new ChangedException("会话目标已完成、暂停、受阻或预算受限，已取消续跑。", status == "paused");
        var objective = GetString(goal, "objective");
        if (string.IsNullOrEmpty(objective) || GetString(goal, "threadId") != threadId)
            throw new SafetyException("无法核对原任务目标。");
        return Digest(objective + "\n" + GetLong(goal, "createdAt") + "\n" + GetLong(goal, "tokenBudget"));
    }

    private void CheckThread(DesktopThread? t, WorkItem item)
    {
        if (OwnerHash == null || item.OwnerHash != OwnerHash) throw new SafetyException("任务账号与当前登录账号不符。");
        if (t == null || t.Id != item.ThreadId || t.Status is not ("idle" or "notLoaded") ||
            !SamePath(t.Cwd, item.Cwd) || !Directory.Exists(item.Cwd) ||
            string.IsNullOrWhiteSpace(item.Model) || t.Model != item.Model || item.Provider != "openai")
            throw new ChangedException("会话不可用、已归档、正在执行，或原目录与模型发生变化。");
    }

    public async Task VerifyAsync(WorkItem item, bool loaded, CancellationToken ct)
    {
        var threadId = item.ThreadId;
        var listed = await ListAsync(0, [threadId], ct);
        CheckThread(listed.SingleOrDefault(), item);
        if (loaded)
        {
            var t = RequiredObject(await Call("thread/read", new { threadId, includeTurns = false }, ct), "thread");
            CheckThread(ParseThread(t), item);
            if (GetBool(t, "canAcceptDirectInput") != true || GetString(RequiredObject(t, "status"), "type") != "idle")
                throw new ChangedException("会话未空闲或正在等待人工处理。");
        }
        if (await CheckIntentAsync(threadId, ct) != item.GoalHash)
            throw new ChangedException("原会话任务目标已更改，已取消续跑。");
        var last = await LatestAsync(threadId, ct);
        if (last is not { QuotaFailure: true } || last.Id != item.FailedTurnId || last.Completed != item.FailureEpoch)
            throw new ChangedException("末轮已改变、停止或完成，不再发送继续指令。", last?.Status == "interrupted");
    }

    public async Task ResumeAsync(WorkItem item, CancellationToken ct)
    {
        var resume = await Call("thread/resume", new { threadId = item.ThreadId, excludeTurns = true }, ct, 50);
        var t = RequiredObject(resume, "thread");
        CheckThread(ParseThread(t), item);
        if (!SamePath(GetString(resume, "cwd"), item.Cwd) || GetString(resume, "modelProvider") != "openai" ||
            GetString(resume, "model") != item.Model || !resume.TryGetProperty("approvalPolicy", out var policy) ||
            policy.ValueKind is not (JsonValueKind.String or JsonValueKind.Object) ||
            !TryGetObject(resume, "sandbox", out _) || GetBool(t, "canAcceptDirectInput") != true)
            throw new SafetyException("原目录、模型、沙箱或审批策略无法确认，未发起新轮次。");
    }
}
