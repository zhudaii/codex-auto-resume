using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace CodexAutoResume;

public static class SelfTests
{
    private static int _failed;

    private static void Check(bool condition, string name)
    {
        Console.WriteLine((condition ? "PASS " : "FAIL ") + name);
        if (!condition) _failed++;
    }

    public static int Run()
    {
        var json = """
        {
          "ordinaryUsageAllowed": false,
          "rateLimits": {
            "limitId":"codex","limitName":null,"planType":"plus",
            "primary":{"usedPercent":100,"windowDurationMins":300,"resetsAt":1798198995},
            "secondary":{"usedPercent":90,"windowDurationMins":10080,"resetsAt":1798335896},
            "credits":{"hasCredits":false,"unlimited":false,"balance":"0"},
            "spendControlReached":false,"rateLimitReachedType":"rate_limit_reached"
          },
          "rateLimitsByLimitId":{"codex":{"limitId":"codex","planType":"plus","credits":{"hasCredits":false,"unlimited":false},
            "primary":{"usedPercent":100,"windowDurationMins":300,"resetsAt":1798198995},
            "secondary":{"usedPercent":90,"windowDurationMins":10080,"resetsAt":1798335896},
            "spendControlReached":false,"rateLimitReachedType":"rate_limit_reached"}},
          "rateLimitResetCredits":{"availableCount":1,"credits":[]}
        }
        """;
        using var doc = JsonDocument.Parse(json);
        var limits = RateLimitsParser.ParseGetResponse(doc.RootElement);
        Check(limits.Available && limits.OrdinaryUsageAllowed == false, "parse ordinaryUsageAllowed=false");
        Check(limits.PrimarySnapshot?.Primary?.WindowMinutes == 300, "parse 5-hour primary window");
        Check(limits.PrimarySnapshot?.Secondary?.WindowMinutes == 10080, "parse weekly secondary window");
        Check(limits.ResetCreditCount == 1, "parse reset credit count without consuming");
        var now = new DateTime(2026, 12, 25, 9, 0, 0, DateTimeKind.Utc);
        var wait = RecoveryPolicy.Classify(limits, now);
        Check(wait.Kind == RecoveryDecisionKind.Wait && wait.ResetAtUtc == DateTimeOffset.FromUnixTimeSeconds(1798198995).UtcDateTime,
            "exhausted 5h only schedules its reset, not clock-only resume");
        Check(wait.LimitKind == "5小时", "limit kind is 5h");

        var bothJson = JsonDocument.Parse("""{"ordinaryUsageAllowed":false,"rateLimits":{"planType":"plus","credits":{"hasCredits":false,"unlimited":false},"primary":{"usedPercent":100,"windowDurationMins":300,"resetsAt":1798198995},"secondary":{"usedPercent":100,"windowDurationMins":10080,"resetsAt":1798335896},"spendControlReached":false,"rateLimitReachedType":"rate_limit_reached"},"rateLimitsByLimitId":null}""");
        var both = RateLimitsParser.ParseGetResponse(bothJson.RootElement);
        var bothWait = RecoveryPolicy.Classify(both, now);
        Check(bothWait.Kind == RecoveryDecisionKind.Wait && bothWait.ResetAtUtc == DateTimeOffset.FromUnixTimeSeconds(1798335896).UtcDateTime,
            "both 5h and weekly exhausted waits for the later reset");
        Check(bothWait.LimitKind.Contains("5小时") && bothWait.LimitKind.Contains("周"), "both limit kinds retained");

        var availJson = JsonDocument.Parse("""{"ordinaryUsageAllowed":true,"rateLimits":{"planType":"plus","credits":{"hasCredits":false,"unlimited":false},"primary":{"usedPercent":0,"windowDurationMins":300,"resetsAt":1798198995},"secondary":{"usedPercent":10,"windowDurationMins":10080,"resetsAt":1798335896},"spendControlReached":false,"rateLimitReachedType":null},"rateLimitsByLimitId":null}""");
        var avail = RateLimitsParser.ParseGetResponse(availJson.RootElement);
        Check(RecoveryPolicy.Classify(avail, now).Kind == RecoveryDecisionKind.Allowed, "explicit backend permission + no exhausted window allows resume");
        Check(RecoveryPolicy.Classify(limits, DateTimeOffset.FromUnixTimeSeconds(1798198995 + 10).UtcDateTime).Kind == RecoveryDecisionKind.Wait,
            "clock passing reset alone does not allow when backend still denies");

        var unknownJson = JsonDocument.Parse("""{"ordinaryUsageAllowed":null,"rateLimits":{"planType":"plus","credits":{"hasCredits":false,"unlimited":false},"primary":{"usedPercent":0,"windowDurationMins":300,"resetsAt":1798198995},"adverse":false,"secondary":null,"spendControlReached":false,"rateLimitReachedType":null},"rateLimitsByLimitId":null}""");
        var unknown = RateLimitsParser.ParseGetResponse(unknownJson.RootElement);
        Check(RecoveryPolicy.Classify(unknown, now).Kind == RecoveryDecisionKind.Blocked, "ordinaryUsageAllowed=null fails closed");
        Check(RecoveryPolicy.Classify(null, now).Kind == RecoveryDecisionKind.Wait, "missing limits never unlocks");

        var hardJson = JsonDocument.Parse("""{"ordinaryUsageAllowed":true,"rateLimits":{"planType":"plus","credits":{"hasCredits":false,"unlimited":false},"primary":{"usedPercent":100,"windowDurationMins":300,"resetsAt":1798198995},"spendControlReached":false,"rateLimitReachedType":"workspace_owner_credits_depleted"},"rateLimitsByLimitId":null}""");
        var hard = RateLimitsParser.ParseGetResponse(hardJson.RootElement);
        Check(RecoveryPolicy.Classify(hard, now).Kind == RecoveryDecisionKind.Blocked, "hard credits-limit type needs manual handling");

        var spendJson = JsonDocument.Parse("""{"ordinaryUsageAllowed":true,"rateLimits":{"planType":"plus","credits":{"hasCredits":false,"unlimited":false},"primary":{"usedPercent":20,"windowDurationMins":300,"resetsAt":1798198995},"spendControlReached":true,"rateLimitReachedType":null},"rateLimitsByLimitId":null}""");
        Check(RecoveryPolicy.Classify(RateLimitsParser.ParseGetResponse(spendJson.RootElement), now).Kind == RecoveryDecisionKind.Blocked, "spend cap never auto-retried");

        foreach (var code in new[] { "usageLimitExceeded", "usage_limit_exceeded" })
            Check(RecoveryPolicy.IsQuotaExhaustedError(code), "quota error normalized: " + code);
        foreach (var code in new[] { "rateLimitExceeded", "rate_limit_reached", "gatewaySpendLimitExceeded", "sessionBudgetExceeded", "unauthorized", "contextWindowExceeded", "other", "" })
            Check(!RecoveryPolicy.IsQuotaExhaustedError(code), "non-quota error never retried: " + code);

        var err = JsonDocument.Parse("""{"message":"You've hit your usage limit","codex_error_info":"usage_limit_exceeded"}""").RootElement;
        Check(RecoveryPolicy.ExtractErrorCode(err) == "usage_limit_exceeded", "rollout error code extracted");
        var errCamel = JsonDocument.Parse("""{"message":"x","codexErrorInfo":"usageLimitExceeded"}""").RootElement;
        Check(RecoveryPolicy.IsQuotaExhaustedError(RecoveryPolicy.ExtractErrorCode(errCamel)), "app-server camelCase quota error extracted");
        var errObj = JsonDocument.Parse("""{"codexErrorInfo":{"usageLimitExceeded":{}}}""").RootElement;
        Check(RecoveryPolicy.IsQuotaExhaustedError(RecoveryPolicy.ExtractErrorCode(errObj)), "object-form error info extracted");

        foreach (var method in new[]
                 {
                     "item/commandExecution/requestApproval", "item/fileChange/requestApproval",
                     "item/tool/requestUserInput", "mcpServer/elicitation/request",
                     "item/permissions/requestApproval", "execCommandApproval", "applyPatchApproval",
                 })
            Check(AppServerClient.IsApprovalLike(method), "manual-interaction request never auto-approved: " + method);
        foreach (var method in new[] { "account/rateLimits/updated", "turn/completed", "item/commandExecution/outputDelta", "thread/start" })
            Check(!AppServerClient.IsApprovalLike(method), "non-interaction notification/method not classified as approval: " + method);

        Check(RecoveryPolicy.Classify(avail, now, now.AddMinutes(2)).Kind == RecoveryDecisionKind.Wait, "future deadline prevents premature dispatch");
        var snapshot = avail.PrimarySnapshot!;
        var week = DateTimeOffset.FromUnixTimeSeconds(1798335896).UtcDateTime;
        Check(RecoveryPolicy.Classify(avail, now, week, "周").Kind == RecoveryDecisionKind.Wait,
            "same weekly deadline cannot trigger early recovery");
        Check(RecoveryPolicy.Classify(avail, now, now.AddHours(4), "5小时").Kind == RecoveryDecisionKind.Wait,
            "a later weekly reset cannot override a five-hour deadline");
        snapshot.Secondary!.ResetsAtEpoch = 1798815147;
        var recovered = new DateTime(2026, 12, 25, 14, 52, 20, DateTimeKind.Utc);
        Check(RecoveryPolicy.Classify(avail, recovered, week, "周").Kind == RecoveryDecisionKind.Allowed,
            "a fresh official weekly window and positive ordinary permission supersede an earlier estimate");
        avail.OrdinaryUsageAllowed = false;
        Check(RecoveryPolicy.Classify(avail, recovered, week, "周").Kind == RecoveryDecisionKind.Wait,
            "even a new window cannot override a denial");
        avail.OrdinaryUsageAllowed = true;
        snapshot.Primary!.UsedPercent = 100;
        Check(RecoveryPolicy.Classify(avail, recovered).Kind == RecoveryDecisionKind.Wait,
            "a full bucket vetoes a contradictory positive permission");
        snapshot.Primary.UsedPercent = 2;
        snapshot.CreditsHasCredits = true;
        Check(RecoveryPolicy.Classify(avail, now).Kind == RecoveryDecisionKind.Blocked, "paid credits present");
        snapshot.CreditsHasCredits = null;
        Check(RecoveryPolicy.Classify(avail, now).Kind == RecoveryDecisionKind.Blocked, "unknown credit state");
        snapshot.CreditsHasCredits = false;
        snapshot.CreditsUnlimited = true;
        Check(RecoveryPolicy.Classify(avail, now).Kind == RecoveryDecisionKind.Blocked, "unlimited credits present");
        snapshot.CreditsUnlimited = false;
        snapshot.PlanType = "self_serve_business_usage_based";
        Check(RecoveryPolicy.Classify(avail, now).Kind == RecoveryDecisionKind.Blocked, "metered plan blocked");
        snapshot.PlanType = "plus";
        avail.ConflictingSnapshots = true;
        Check(RecoveryPolicy.Classify(avail, now).Kind == RecoveryDecisionKind.Blocked, "conflicting quota snapshots");
        avail.ConflictingSnapshots = false;
        snapshot.Primary = snapshot.Secondary = null;
        Check(RecoveryPolicy.Classify(avail, now).Kind == RecoveryDecisionKind.Blocked, "missing usage windows");
        Check(!new LastTurn(Guid.NewGuid().ToString(), "failed", "usageLimitExceeded", null).QuotaFailure,
            "missing completedAt cannot prove terminal failure");
        Check(!new LastTurn(Guid.NewGuid().ToString(), "interrupted", "usageLimitExceeded", 1).QuotaFailure,
            "a user stop cannot be treated as an exhausted turn");
        Check(!RecoveryPolicy.IsQuotaExhaustedError("usage-limit-exceeded"), "unknown error spelling fails closed");
        Check(QuotaPanel.Countdown(now.AddSeconds(61), now).EndsWith("00:01:01"), "countdown before reset");
        Check(QuotaPanel.Countdown(now.AddDays(2), now).Contains("2 天"), "multi-day countdown");
        Check(QuotaPanel.Countdown(now, now).Contains("确认"), "countdown cannot grant usage");
        Check(QuotaPanel.Countdown(null, now) == "时间待定", "unknown deadlines never become zero");
        Check(QuotaPanel.Remaining(QuotaPanel.Find(limits, 300)) == 0, "empty five-hour window has zero remaining");
        Check(QuotaPanel.Remaining(QuotaPanel.Find(limits, 10080)) == 10, "week reports remaining, not used");
        Check(QuotaPanel.Remaining(new RateWindow { UsedPercent = 101 }) == null &&
              QuotaPanel.Remaining(new RateWindow { UsedPercent = double.NaN }) == null, "invalid percentages hidden");
        Check(QuotaPanel.Find(avail, 300) == null && Dashboard.TrayCapacity(avail) == "", "no guessed quotas in tray");
        Check(Dashboard.TrayCapacity(limits).Contains("5 小时 0%") && Dashboard.TrayCapacity(limits).Contains("周 10%"),
            "tray and cards use the same units");
        var endOfMinute = now.AddSeconds(59);
        limits.PrimarySnapshot!.Primary!.ResetsAtEpoch = new DateTimeOffset(endOfMinute).ToUnixTimeSeconds();
        var target = Guid.NewGuid().ToString("D");
        var other = Guid.NewGuid().ToString("D");
        var job = new WorkItem { ThreadId = target, FailedTurnId = "before", Title = "限额测试", Status = WorkStatus.Waiting,
            LimitKind = "5小时", ResetAtUtc = endOfMinute, NextCheckUtc = endOfMinute.AddSeconds(2), UpdatedAtUtc = now };
        var display = new PersistentState { Connected = true, Limits = limits, MonitoredCount = 2, Items = [job],
            Watched = [new(target, "旧标题", "", null, now, "before", "已跳过", ""),
                new(other, "项目回顾", "docs", "test", now, "ordinary", "正常结束", "")] };
        var monitor = Dashboard.Rows(display, [job], false);
        Check(monitor.Length == 2 && monitor[0].Id == job.Id && monitor[0].Active, "pending job takes priority without duplicate row");
        Check(monitor[1].Matches("DOCS") && monitor[1].Matches("回顾") && !monitor[1].Matches("限额测试"), "filter uses title and directory");
        Check(Dashboard.Describe(display, [job], now).Title == "等待额度恢复", "wait headline for limited account");
        Check(monitor[0].Next.EndsWith(job.NextCheckUtc.ToLocalTime().ToString("HH:mm:ss")) &&
            Dashboard.Describe(display, [job], now).Note.Contains(job.ResetAtUtc!.Value.ToLocalTime().ToString("HH:mm:ss")),
            "reset and follow-up time keep their separate seconds across a minute boundary");
        display.Paused = true;
        Check(!Dashboard.Describe(display, [job], now).Lit && Dashboard.Rows(display, [job], false)[0].Next == "仅监控",
            "paused indicator cannot promise a new start");
        display.Paused = false;
        display.ScopeThreadId = target;
        Check(Dashboard.Rows(display, [job], false).Length == 1, "scope hides unrelated sessions from overview");
        job.Status = WorkStatus.Completed;
        job.ResumeTurnId = "resumed";
        display.Watched = [new(target, "继续之后", "", null, now, "later", "监控中", "")];
        Check(Dashboard.Rows(display, [job], false).Single().Title == "继续之后" &&
              Dashboard.Rows(display, [job], true).Single().Id == job.Id, "later work supersedes history only in overview");
        display.Limits = null;
        display.LastError = "无法连接";
        Check(!Dashboard.Describe(display, [job], now).Lit, "offline beacon is unlit");
        display.LastError = null;
        display.ObserveOnly = true;
        Check(!Dashboard.Describe(display, [job], now).Lit, "read-only beacon is unlit");
        var appearanceDir = Directory.CreateTempSubdirectory("CodexAutoResume-theme-");
        var theme = Path.Combine(appearanceDir.FullName, "theme.txt");
        try
        {
            Check(Appearance.IsDay(appearanceDir.FullName) && !File.Exists(theme), "fresh launch defaults to light without writing a preference");
            File.WriteAllText(theme, "unknown");
            Check(Appearance.IsDay(appearanceDir.FullName) && File.ReadAllText(theme) == "unknown", "invalid preference falls back to light without overwriting");
            File.WriteAllText(theme, "light");
            Check(Appearance.IsDay(appearanceDir.FullName), "saved light theme stays light");
            File.WriteAllText(theme, "dark");
            using (File.Open(theme, FileMode.Open, FileAccess.Read, FileShare.None))
                Check(Appearance.IsDay(appearanceDir.FullName), "unreadable preference falls back to light");
            Check(!Appearance.IsDay(appearanceDir.FullName), "saved dark theme survives a read failure");
        }
        finally
        {
            File.Delete(theme);
            appearanceDir.Delete();
        }
        var shared = Path.Combine(Path.GetTempPath(), "CodexAutoResume-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            AtomicFile.WriteAllText(shared, "first");
            using var held = new FileStream(shared, FileMode.Open, FileAccess.Read, FileShare.Read);
            var release = Task.Run(async () =>
            {
                await Task.Delay(160);
                held.Dispose();
            });
            AtomicFile.WriteAllText(shared, "second");
            release.GetAwaiter().GetResult();
            Check(File.ReadAllText(shared) == "second", "atomic state replacement tolerates a transient Windows reader");
        }
        finally { File.Delete(shared); }
        Console.WriteLine(_failed == 0 ? "SELF-TEST OK" : $"SELF-TEST FAILED ({_failed})");
        return _failed == 0 ? 0 : 1;
    }
}
