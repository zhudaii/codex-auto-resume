using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace CodexAutoResume;

public sealed class RpcException : Exception
{
    public long Code { get; }
    public string Method { get; }
    public string? ErrorData { get; }
    public RpcException(long code, string message, string? data, string method) : base(message)
    {
        Code = code;
        ErrorData = data;
        Method = method;
    }
}

public sealed record ManualActionRequest(string ThreadId, string Method, string TurnId);

public sealed class AppServerClient : IAsyncDisposable
{
    private readonly Process _process;
    private readonly StreamWriter _stdin;
    private readonly StreamReader _stdout;
    private readonly StreamReader _stderr;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<long, PendingRequest> _pending = new();
    private readonly CancellationTokenSource _readerCts = new();
    private readonly Task _readTask;
    private readonly Task _stderrTask;

    private long _nextId;
    private int _stopping;
    private int _exitRaised;

    private sealed class PendingRequest
    {
        public string Method { get; init; } = "";
        public TaskCompletionSource<JsonElement> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public event Action<string, JsonElement>? Notification;
    public event Action<ManualActionRequest>? ManualActionRequired;
    public event Action<int?, string>? Exited;
    public string? UserAgent { get; private set; }
    public string? ReportedCodexHome { get; private set; }
    public bool IsRunning => Volatile.Read(ref _stopping) == 0 && Volatile.Read(ref _exitRaised) == 0 && !_process.HasExited;

    private AppServerClient(Process process)
    {
        _process = process;
        _stdin = process.StandardInput;
        _stdout = process.StandardOutput;
        _stderr = process.StandardError;
        _readTask = Task.Run(ReadLoopAsync);
        _stderrTask = Task.Run(StderrLoopAsync);
    }

    public static AppServerClient Start(string codexPath, string codexHome)
    {
        var psi = new ProcessStartInfo
        {
            FileName = codexPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
            StandardInputEncoding = new UTF8Encoding(false),
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        };
        psi.ArgumentList.Add("app-server");
        psi.ArgumentList.Add("--stdio");
        psi.ArgumentList.Add("--forced-login-method");
        psi.ArgumentList.Add("chatgpt");
        foreach (var key in new[] { "OPENAI_API_KEY", "CODEX_API_KEY", "OPENAI_BASE_URL", "OPENAI_API_BASE",
            "AZURE_OPENAI_API_KEY", "CODEX_THREAD_ID", "CODEX_SESSION_ID", "CODEX_TOOL_CALL_ID", "CODEX_CI" })
            psi.Environment.Remove(key);
        psi.Environment["CODEX_HOME"] = codexHome;
        var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        p.Start();
        return new AppServerClient(p);
    }

    public async Task<JsonElement> InitializeAsync(string clientVersion, CancellationToken ct)
    {
        var result = await RequestAsync("initialize", new Dictionary<string, object?>
        {
            ["clientInfo"] = new Dictionary<string, object?>
            {
                ["name"] = "codex-auto-resume",
                ["title"] = "Codex Auto Resume",
                ["version"] = clientVersion,
            },
            ["capabilities"] = new Dictionary<string, object?>
            {
                // The locally generated v2 protocol requires this for thread/queue/list.
                ["experimentalApi"] = true,
            },
        }, TimeSpan.FromSeconds(40), ct).ConfigureAwait(false);
        UserAgent = RateLimitsParser.GetString(result, "userAgent");
        ReportedCodexHome = RateLimitsParser.GetString(result, "codexHome");
        await SendInitializedAsync(ct).ConfigureAwait(false);
        return result;
    }

    public async Task SendInitializedAsync(CancellationToken ct)
    {
        await WriteObjectAsync(new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["method"] = "initialized",
        }, ct).ConfigureAwait(false);
    }

    public async Task<JsonElement> RequestAsync(string method, object? parameters, TimeSpan timeout, CancellationToken ct)
    {
        if (!IsRunning) throw new RpcException(-32000, "Codex app-server 进程未运行", null, method);
        var id = Interlocked.Increment(ref _nextId);
        var pending = new PendingRequest { Method = method };
        if (!_pending.TryAdd(id, pending))
            throw new RpcException(-32000, "无法分配 JSON-RPC 请求 ID", null, method);
        try
        {
            var msg = new Dictionary<string, object?>
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["method"] = method,
            };
            if (parameters != null) msg["params"] = parameters;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(timeout);
            try
            {
                await WriteObjectAsync(msg, linked.Token).ConfigureAwait(false);
                return await pending.Completion.Task.WaitAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new RpcException(-32000, $"等待 {method} 响应超时（{timeout.TotalSeconds:0}s）", null, method);
            }
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    private async Task WriteObjectAsync(Dictionary<string, object?> message, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message);
        var text = Encoding.UTF8.GetString(bytes);
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!IsRunning) throw new IOException("app-server stdin is closed");
            await _stdin.WriteLineAsync(text.AsMemory(), ct).ConfigureAwait(false);
            await _stdin.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task WriteRawLineAsync(string line)
    {
        await _writeLock.WaitAsync(_readerCts.Token).ConfigureAwait(false);
        try
        {
            await _stdin.WriteLineAsync(line.AsMemory(), _readerCts.Token).ConfigureAwait(false);
            await _stdin.FlushAsync(_readerCts.Token).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (!_readerCts.IsCancellationRequested)
            {
                var line = await _stdout.ReadLineAsync(_readerCts.Token).ConfigureAwait(false);
                if (line == null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;
                JsonElement root;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    root = doc.RootElement.Clone();
                }
                catch (Exception ex)
                {
                    Logger.Warn($"忽略 app-server 非 JSON 输出：{ex.Message}");
                    continue;
                }
                if (root.ValueKind != JsonValueKind.Object) continue;
                var hasMethod = root.TryGetProperty("method", out var methodEl) && methodEl.ValueKind == JsonValueKind.String;
                var hasId = root.TryGetProperty("id", out var idEl);

                if (hasMethod && hasId)
                {
                    await HandleServerRequestAsync(methodEl.GetString() ?? "", idEl, root).ConfigureAwait(false);
                }
                else if (hasMethod)
                {
                    var p = root.TryGetProperty("params", out var pp) ? pp : default;
                    TryFire(() => Notification?.Invoke(methodEl.GetString() ?? "", p));
                }
                else if (hasId)
                {
                    if (idEl.ValueKind != JsonValueKind.Number || !idEl.TryGetInt64(out var id)) continue;
                    if (!_pending.TryRemove(id, out var pending)) continue;
                    if (root.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object)
                    {
                        var code = err.TryGetProperty("code", out var c) && c.TryGetInt64(out var c64) ? c64 : -32000;
                        var message = RateLimitsParser.GetString(err, "message") ?? "app-server 返回未知错误";
                        string? data = null;
                        if (err.TryGetProperty("data", out var d))
                            data = d.GetRawText();
                        pending.Completion.TrySetException(new RpcException(code, message, data, pending.Method));
                    }
                    else if (root.TryGetProperty("result", out var result))
                    {
                        pending.Completion.TrySetResult(result);
                    }
                    else
                    {
                        pending.Completion.TrySetResult(default);
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex)
        {
            Logger.Warn($"app-server 读取循环异常：{ex.Message}");
        }
        finally
        {
            OnProcessEnded(null);
        }
    }

    private async Task HandleServerRequestAsync(string method, JsonElement idEl, JsonElement root)
    {
        var p = root.TryGetProperty("params", out var pp) && pp.ValueKind == JsonValueKind.Object ? pp : default;
        var threadId = RateLimitsParser.GetString(p, "threadId") ?? RateLimitsParser.GetString(p, "thread_id") ?? "";
        var turnId = RateLimitsParser.GetString(p, "turnId") ?? RateLimitsParser.GetString(p, "turn_id") ?? "";
        if (IsApprovalLike(method))
        {
            Logger.Warn($"收到人工交互请求 {method}，守护进程不会自动批准/回答。");
            // Leave the request unanswered while the owner interrupts its own turn.
            // Sending a synthetic rejection first could let the model continue with another tool.
            TryFire(() => ManualActionRequired?.Invoke(new ManualActionRequest(threadId, method, turnId)));
            return;
        }
        else
        {
            Logger.Warn("收到不支持的客户端请求，停止本轮，禁止代为执行。");
            TryFire(() => ManualActionRequired?.Invoke(new ManualActionRequest(threadId, method, turnId)));
        }
        try
        {
            var response = new Dictionary<string, object?>
            {
                ["jsonrpc"] = "2.0",
                ["id"] = idEl,
                ["error"] = new Dictionary<string, object?>
                {
                    ["code"] = -32001,
                    ["message"] = "Manual user action required. Codex Auto Resume never auto-approves or answers requests.",
                    ["data"] = new Dictionary<string, object?> { ["reason"] = "manualActionRequired" },
                },
            };
            await WriteRawLineAsync(JsonSerializer.Serialize(response)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            Logger.Warn("无法回复人工交互请求（连接可能已关闭）。");
        }
    }

    public static bool IsApprovalLike(string method) => method is
        "item/commandExecution/requestApproval" or
        "item/fileChange/requestApproval" or
        "item/tool/requestUserInput" or
        "mcpServer/elicitation/request" or
        "item/permissions/requestApproval" or
        "execCommandApproval" or
        "applyPatchApproval";

    private async Task StderrLoopAsync()
    {
        try
        {
            while (!_readerCts.IsCancellationRequested)
            {
                var line = await _stderr.ReadLineAsync(_readerCts.Token).ConfigureAwait(false);
                if (line == null) break;
                // Drain the pipe without copying model output, headers, command text or credentials into local logs.
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch { }
    }

    private void OnProcessEnded(int? code)
    {
        if (Interlocked.Exchange(ref _exitRaised, 1) != 0) return;
        int? exitCode = code;
        if (!exitCode.HasValue)
        {
            try { exitCode = _process.HasExited ? _process.ExitCode : null; } catch { }
        }
        var detail = $"codex app-server 已退出（exit={(exitCode.HasValue ? exitCode.Value.ToString() : "unknown")}）";
        foreach (var kv in _pending.ToArray())
        {
            if (_pending.TryRemove(kv.Key, out var pending))
                pending.Completion.TrySetException(new RpcException(-32000, detail, null, pending.Method));
        }
        if (Volatile.Read(ref _stopping) == 0)
        {
            Logger.Warn(detail);
            TryFire(() => Exited?.Invoke(exitCode, detail));
        }
    }

    private static void TryFire(Action a)
    {
        try { a(); } catch (Exception ex) { Logger.Warn($"回调异常：{ex.Message}"); }
    }

    public async Task StopAsync()
    {
        if (Interlocked.Exchange(ref _stopping, 1) != 0) return;
        try { _stdin.Close(); } catch { }
        try
        {
            if (!_process.HasExited)
            {
                using var waitCts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                try { await _process.WaitForExitAsync(waitCts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException)
                {
                    try { _process.Kill(entireProcessTree: true); } catch { }
                    try
                    {
                        using var killCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                        await _process.WaitForExitAsync(killCts.Token).ConfigureAwait(false);
                    }
                    catch { }
                }
            }
        }
        catch { }
        OnProcessEnded(null);
        _readerCts.Cancel();
        try { await Task.WhenAny(Task.WhenAll(_readTask, _stderrTask), Task.Delay(1000)).ConfigureAwait(false); } catch { }
        try { _process.Dispose(); } catch { }
        _writeLock.Dispose();
        _readerCts.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
    }
}
