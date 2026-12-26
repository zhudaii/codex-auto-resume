using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace CodexAutoResume;

public static class RateLimitsParser
{
    public static LimitsState ParseGetResponse(JsonElement root)
    {
        var state = new LimitsState
        {
            Available = true,
            OrdinaryUsageAllowed = GetBool(root, "ordinaryUsageAllowed"),
            ReadAtUtc = DateTime.UtcNow,
        };
        var snapshots = new Dictionary<string, RateSnapshot>(StringComparer.OrdinalIgnoreCase);
        if (TryGetObject(root, "rateLimitsByLimitId", out var byId))
        {
            foreach (var p in byId.EnumerateObject())
            {
                if (p.Value.ValueKind == JsonValueKind.Object)
                {
                    var snapshot = ParseSnapshot(p.Value);
                    snapshot.LimitId ??= p.Name;
                    snapshots[p.Name] = snapshot;
                }
            }
        }
        RateSnapshot? primary = null;
        if (TryGetObject(root, "rateLimits", out var rl))
            primary = ParseSnapshot(rl);
        if (primary == null && snapshots.TryGetValue("codex", out var codex))
            primary = codex;
        if (primary != null)
        {
            if (primary.LimitId == null) primary.LimitId = "codex";
            if (!snapshots.ContainsKey(primary.LimitId)) snapshots[primary.LimitId] = primary;
            else
            {
                var indexed = snapshots[primary.LimitId];
                state.ConflictingSnapshots = !SameWindow(primary.Primary, indexed.Primary) ||
                    !SameWindow(primary.Secondary, indexed.Secondary) ||
                    primary.SpendControlReached != indexed.SpendControlReached ||
                    primary.RateLimitReachedType != indexed.RateLimitReachedType ||
                    primary.CreditsHasCredits != indexed.CreditsHasCredits || primary.CreditsUnlimited != indexed.CreditsUnlimited ||
                    primary.PlanType != indexed.PlanType || primary.InvalidData || indexed.InvalidData;
                primary = indexed;
            }
        }
        state.Snapshots = snapshots;
        state.PrimarySnapshot = primary;
        state.PlanType = primary?.PlanType;
        if (TryGetObject(root, "rateLimitResetCredits", out var credits))
            state.ResetCreditCount = GetInt(credits, "availableCount");
        return state;
    }

    private static bool SameWindow(RateWindow? a, RateWindow? b) =>
        a?.UsedPercent == b?.UsedPercent && a?.WindowMinutes == b?.WindowMinutes && a?.ResetsAtEpoch == b?.ResetsAtEpoch;

    public static RateSnapshot ParseSnapshot(JsonElement e)
    {
        var s = new RateSnapshot
        {
            LimitId = GetString(e, "limitId") ?? GetString(e, "limit_id"),
            LimitName = GetString(e, "limitName") ?? GetString(e, "limit_name"),
            PlanType = GetString(e, "planType") ?? GetString(e, "plan_type"),
            RateLimitReachedType = GetString(e, "rateLimitReachedType") ?? GetString(e, "rate_limit_reached_type"),
            SpendControlReached = GetBool(e, "spendControlReached") ?? GetBool(e, "spend_control_reached"),
        };
        foreach (var name in new[] { "primary", "secondary" })
        {
            if (!e.TryGetProperty(name, out var window) || window.ValueKind == JsonValueKind.Null) continue;
            if (window.ValueKind != JsonValueKind.Object) { s.InvalidData = true; continue; }
            var w = ParseWindow(window);
            if (!double.IsFinite(w.UsedPercent) || w.UsedPercent is < 0 or > 100 || w.WindowMinutes is not (300 or 10080) ||
                (w.ResetsAtEpoch != null && w.ResetsAtUtc == null)) s.InvalidData = true;
            if (name == "primary") s.Primary = w;
            else s.Secondary = w;
        }
        if (TryGetObject(e, "credits", out var c))
        {
            s.CreditsHasCredits = GetBool(c, "hasCredits") ?? GetBool(c, "has_credits");
            s.CreditsUnlimited = GetBool(c, "unlimited");
        }
        return s;
    }

    public static RateWindow ParseWindow(JsonElement e)
    {
        var w = new RateWindow
        {
            UsedPercent = GetDouble(e, "usedPercent") ?? GetDouble(e, "used_percent") ?? -1,
            WindowMinutes = GetInt(e, "windowDurationMins") ?? GetInt(e, "window_minutes"),
            ResetsAtEpoch = GetLong(e, "resetsAt") ?? GetLong(e, "resets_at"),
        };
        return w;
    }

    public static bool TryGetObject(JsonElement parent, string name, out JsonElement value)
    {
        if (parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out value) &&
            value.ValueKind == JsonValueKind.Object)
            return true;
        value = default;
        return false;
    }

    public static string? GetString(JsonElement parent, string name)
    {
        if (parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var v))
        {
            if (v.ValueKind == JsonValueKind.String) return v.GetString();
            if (v.ValueKind == JsonValueKind.Null) return null;
        }
        return null;
    }

    public static bool? GetBool(JsonElement parent, string name)
    {
        if (parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var v))
        {
            if (v.ValueKind == JsonValueKind.True) return true;
            if (v.ValueKind == JsonValueKind.False) return false;
        }
        return null;
    }

    public static double? GetDouble(JsonElement parent, string name)
    {
        if (parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var v))
        {
            if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)) return d;
        }
        return null;
    }

    public static int? GetInt(JsonElement parent, string name)
    {
        if (parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var v))
        {
            if (v.ValueKind == JsonValueKind.Number)
            {
                if (v.TryGetInt32(out var i)) return i;
                if (v.TryGetDouble(out var d) && d >= int.MinValue && d <= int.MaxValue) return (int)d;
            }
        }
        return null;
    }

    public static long? GetLong(JsonElement parent, string name)
    {
        if (parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var v))
        {
            if (v.ValueKind == JsonValueKind.Number)
            {
                if (v.TryGetInt64(out var l)) return l;
                if (v.TryGetDouble(out var d) && d >= long.MinValue && d <= long.MaxValue) return (long)d;
            }
        }
        return null;
    }
}

public static class RecoveryPolicy
{
    public static string NormalizeCode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var chars = raw.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant);
        return new string(chars.ToArray());
    }

    public static string? ExtractErrorCode(JsonElement error)
    {
        if (error.ValueKind != JsonValueKind.Object) return null;
        if (error.TryGetProperty("codexErrorInfo", out var info) || error.TryGetProperty("codex_error_info", out info))
            return ErrorInfoName(info);
        return null;
    }

    public static string? ErrorInfoName(JsonElement info)
    {
        if (info.ValueKind == JsonValueKind.String) return info.GetString();
        if (info.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in info.EnumerateObject()) return p.Name;
        }
        return null;
    }

    public static bool IsQuotaExhaustedError(string? raw)
    {
        // rateLimitExceeded also describes transient throttling. Only a terminal subscription error counts.
        return raw is "usageLimitExceeded" or "usage_limit_exceeded";
    }

    public static string FriendlyCode(string? raw)
    {
        var c = NormalizeCode(raw);
        return c switch
        {
            "usagelimitexceeded" => "usageLimitExceeded",
            "ratelimitexceeded" => "rateLimitExceeded",
            "gatewayspendlimitexceeded" => "gatewaySpendLimitExceeded",
            "sessionbudgetexceeded" => "sessionBudgetExceeded",
            "contextwindowexceeded" => "contextWindowExceeded",
            "unauthorized" => "unauthorized",
            "" => "未提供结构化错误码",
            _ => raw ?? "",
        };
    }

    /// <summary>Rates recovery strictly from the official backend permission, never from the clock alone.</summary>
    public static RecoveryDecision Classify(LimitsState? limits, DateTime nowUtc, DateTime? previousResetUtc = null, string? previousKind = null)
    {
        if (limits == null || !limits.Available)
        {
            return new RecoveryDecision(RecoveryDecisionKind.Wait,
                previousResetUtc,
                "待确认", "无法读取官方额度状态，确认前不会续跑");
        }

        var snap = limits.PrimarySnapshot;
        if (snap == null || snap.LimitId != "codex" || (snap.Primary == null && snap.Secondary == null) ||
            snap.InvalidData || limits.ConflictingSnapshots || (snap.Primary != null && snap.Primary.WindowMinutes == snap.Secondary?.WindowMinutes))
            return new RecoveryDecision(RecoveryDecisionKind.Blocked, null, "未知", "普通额度窗口缺失、异常或互相冲突，已停止自动操作");

        foreach (var s in limits.Snapshots.Values.Append(snap).Distinct())
        {
            if (!string.IsNullOrWhiteSpace(s.RateLimitReachedType) &&
                !string.Equals(s.RateLimitReachedType, "rate_limit_reached", StringComparison.Ordinal))
            {
                return new RecoveryDecision(RecoveryDecisionKind.Blocked, null, "非周期额度限制",
                    $"后端报告 {s.RateLimitReachedType}，可能涉及工作区/额度点数上限，需人工处理或升级套餐");
            }
            if (s.SpendControlReached == true)
            {
                return new RecoveryDecision(RecoveryDecisionKind.Blocked, null, "支出上限",
                    "官方报告已触及支出上限（spendControlReached），不自动重试，也不会消耗付费点数");
            }
        }

        if (limits.OrdinaryUsageAllowed == null)
            return new RecoveryDecision(RecoveryDecisionKind.Blocked, null, "未知", "官方未明确返回普通额度许可，已停止自动操作");
        if (snap.CreditsHasCredits != false || snap.CreditsUnlimited != false ||
            snap.PlanType is not ("free" or "go" or "plus" or "pro" or "prolite" or "promax" or
                "team" or "self_serve_business_prolite" or "business" or "enterprise" or "edu" or "edu_plus" or "edu_pro"))
            return new RecoveryDecision(RecoveryDecisionKind.Blocked, null, "需确认计费", "存在额外点数、按量计费或套餐信息不完整，无法确认只使用普通额度");

        var exhausted = new[] { snap.Primary, snap.Secondary }
            .Where(w => w != null && w.IsExhausted).Select(w => w!).ToList();
        if (exhausted.Count > 0)
        {
            var label = string.Join(" + ", exhausted.Select(w => w.WindowLabel()).Distinct());
            if (exhausted.Any(w => w.ResetsAtEpoch == null))
            {
                return new RecoveryDecision(RecoveryDecisionKind.Wait, null, label,
                    "官方额度窗口已用尽但未提供重置时间，仅在官方明确允许后继续");
            }
            var reset = exhausted.Max(w => w.ResetsAtEpoch!.Value);
            DateTime resetUtc;
            try { resetUtc = DateTimeOffset.FromUnixTimeSeconds(reset).UtcDateTime; }
            catch (ArgumentOutOfRangeException)
            {
                return new RecoveryDecision(RecoveryDecisionKind.Blocked, null, label, "官方重置时间超出可表示范围，不自动等待");
            }
            if (resetUtc > nowUtc.AddDays(9))
            {
                return new RecoveryDecision(RecoveryDecisionKind.Blocked, null, label,
                    "官方重置时间超过 9 天，疑似账户策略或系统时钟异常，不自动等待");
            }
            return new RecoveryDecision(RecoveryDecisionKind.Wait, resetUtc, label, "额度窗口已用尽，等待重置");
        }

        if (limits.OrdinaryUsageAllowed == false || snap.RateLimitReachedType == "rate_limit_reached")
        {
            return new RecoveryDecision(RecoveryDecisionKind.Wait, null, "待确认",
                "官方仍报告额度受限，等待重新确认");
        }

        if (previousResetUtc is DateTime pending && pending > nowUtc)
        {
            // A new server-issued window can supersede an old estimate before its deadline.
            // Never interpret a later *different* bucket (e.g. weekly vs 5 h) as a rollover.
            var required = previousKind?.Split(" + ") ?? [];
            var rolled = required.Length != 0 && required.All(label =>
                new[] { snap.Primary, snap.Secondary }.Any(w => w != null && w.WindowLabel() == label &&
                    w.ResetsAtUtc is DateTime next && next - pending > TimeSpan.FromMinutes(1) &&
                    next <= nowUtc.AddMinutes(w.WindowMinutes!.Value + 2)));
            if (!rolled)
                return new RecoveryDecision(RecoveryDecisionKind.Wait, pending, "待确认", "未到已记录的官方重置时间");
        }

        // Explicit permission plus no exhausted rolling window. This is the only path that unlocks execution.
        return new RecoveryDecision(RecoveryDecisionKind.Allowed, null, "已恢复", "官方普通额度许可已恢复");
    }

    public static string FormatReset(DateTime? utc)
    {
        if (utc == null) return "时间未知";
        return utc.Value.ToLocalTime().ToString("MM-dd HH:mm:ss");
    }
}
