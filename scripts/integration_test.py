#!/usr/bin/env python3
"""End-to-end integration test using the real official Codex app-server binary.

No production credentials or real API calls are used. A synthetic local OAuth token and a
local mock upstream exercise the same official JSON-RPC methods as production:
  thread/start -> successful turn -> second turn hits 429 usage_limit_reached ->
  daemon waits -> first reset -> resumed turn hits quota AGAIN -> waits -> second reset ->
  same thread completes -> normal completion is persisted, no further attempts.

The test asserts on official app-server responses, official rollout JSONL records, the
daemon's persisted state and logs, and upstream request logs.
"""
from __future__ import annotations

import argparse
import base64
import json
import os
import subprocess
import sys
import tempfile
import threading
import time
from pathlib import Path
from typing import Any


HERE = Path(__file__).resolve().parent
REPO = HERE.parent


def b64(data: dict[str, Any]) -> str:
    return base64.urlsafe_b64encode(json.dumps(data, separators=(",", ":")).encode()).rstrip(b"=").decode()


def make_fake_jwt(now: int) -> str:
    header = b64({"alg": "none", "typ": "JWT"})
    claims = {
        "email": "mock@example.invalid",
        "exp": now + 30 * 86400,
        "https://api.openai.com/profile": {"email": "mock@example.invalid"},
        "https://api.openai.com/auth": {
            "chatgpt_plan_type": "plus",
            "chatgpt_user_id": "user-mock-001",
            "chatgpt_account_id": "account-mock-001",
            "chatgpt_account_is_fedramp": False,
        },
    }
    return f"{header}.{b64(claims)}.c2ln"


def new_run(directory: str) -> Path:
    """Never delete caller-owned files, even when an earlier test used this directory."""
    root = Path(directory).resolve()
    root.mkdir(parents=True, exist_ok=True)
    if any(root.iterdir()):
        root = Path(tempfile.mkdtemp(prefix="run-", dir=root))
    return root


def isolated_env(home: Path, data: Path, port: int) -> dict[str, str]:
    """Use the official provider protocol with both endpoints confined to a loopback fixture."""
    now = int(time.time())
    jwt = make_fake_jwt(now)
    (home / "auth.json").write_text(json.dumps({
        "auth_mode": "chatgpt", "OPENAI_API_KEY": None,
        "tokens": {"id_token": jwt, "access_token": jwt, "refresh_token": "mock-refresh-unused",
                   "account_id": "account-mock-001"},
        "last_refresh": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime(now)),
    }), encoding="utf-8")
    (home / "config.toml").write_text(f'''model = "mock-model"
model_provider = "openai"
openai_base_url = "http://127.0.0.1:{port}/v1"
chatgpt_base_url = "http://127.0.0.1:{port}/backend-api"
features.enable_request_compression = false
approval_policy = "on-request"
approvals_reviewer = "user"
sandbox_mode = "read-only"
''', encoding="utf-8")
    env = {k: v for k, v in os.environ.items() if not k.upper().startswith(
        ("CODEX", "OPENAI", "AZURE_OPENAI", "ANTHROPIC", "MOCK_API_KEY"))}
    env.update(CODEX_HOME=str(home), NO_PROXY="127.0.0.1,localhost", HTTP_PROXY="http://127.0.0.1:1",
               HTTPS_PROXY="http://127.0.0.1:1", ALL_PROXY="http://127.0.0.1:1")
    (data / "settings.json").write_text(json.dumps({
        "Paused": False, "AutoStart": False, "ResumeLookbackHours": 24,
        "RolloutPollSeconds": 0.45, "RecoveryPollSeconds": 2, "DesktopRetrySeconds": 1,
    }), encoding="utf-8")
    return env


class OfficialRpc:
    """Minimal official JSON-RPC client used only to prepare/verify the fixture thread."""

    def __init__(self, exe: str, home: Path, cwd: Path, env: dict[str, str], stderr_file: Path) -> None:
        if (env.get("CODEX_HOME") != str(home) or home.resolve() == (Path.home() / ".codex").resolve()
                or not (home / "config.toml").is_file() or "http://127.0.0.1:" not in (home / "config.toml").read_text()):
            raise ValueError("fixture requires an isolated loopback CODEX_HOME")
        self.proc = subprocess.Popen(
            [exe, "app-server"],
            cwd=str(cwd),
            env=env,
            stdin=subprocess.PIPE,
            stdout=subprocess.PIPE,
            stderr=open(stderr_file, "w", encoding="utf-8"),
            text=True,
            encoding="utf-8",
            errors="replace",
            bufsize=1,
        )
        self.messages: list[dict[str, Any]] = []
        self.cond = threading.Condition()
        self.next_id = 0
        self.reader = threading.Thread(target=self._read, daemon=True)
        self.reader.start()

    def _read(self) -> None:
        assert self.proc.stdout is not None
        for line in self.proc.stdout:
            try:
                msg = json.loads(line)
            except Exception:
                continue
            with self.cond:
                self.messages.append(msg)
                self.cond.notify_all()

    def send(self, payload: dict[str, Any]) -> None:
        assert self.proc.stdin is not None
        self.proc.stdin.write(json.dumps(payload, ensure_ascii=False) + "\n")
        self.proc.stdin.flush()

    def request(self, method: str, params: dict[str, Any], timeout: float = 30) -> Any:
        self.next_id += 1
        rid = self.next_id
        self.send({"jsonrpc": "2.0", "id": rid, "method": method, "params": params})
        deadline = time.time() + timeout
        with self.cond:
            while True:
                for m in self.messages:
                    if "method" not in m and m.get("id") == rid:
                        if "error" in m:
                            raise RuntimeError(f"{method} -> {m['error']}")
                        return m.get("result")
                if self.proc.poll() is not None:
                    raise RuntimeError(f"app-server exited early ({self.proc.returncode}) waiting for {method}")
                remaining = deadline - time.time()
                if remaining <= 0:
                    raise TimeoutError(f"timeout waiting for {method}")
                self.cond.wait(min(remaining, 0.2))

    def initialize(self) -> dict[str, Any]:
        res = self.request("initialize", {
            "clientInfo": {"name": "Codex Desktop", "title": "Integration Fixture", "version": "1.0.0"},
            "capabilities": {"experimentalApi": True},
        })
        self.send({"jsonrpc": "2.0", "method": "initialized"})
        return res

    def wait_terminal(self, thread_id: str, turn_id: str, timeout: float) -> dict[str, Any]:
        deadline = time.time() + timeout
        with self.cond:
            while True:
                for m in self.messages:
                    if m.get("method") == "turn/completed":
                        p = m.get("params") or {}
                        t = p.get("turn") or {}
                        if p.get("threadId") == thread_id and t.get("id") == turn_id:
                            return t
                if self.proc.poll() is not None:
                    raise RuntimeError("app-server exited before turn/completed")
                remaining = deadline - time.time()
                if remaining <= 0:
                    raise TimeoutError(f"timeout waiting for turn/completed {turn_id}")
                self.cond.wait(min(remaining, 0.2))

    def close(self) -> None:
        try:
            if self.proc.stdin:
                self.proc.stdin.close()
        except Exception:
            pass
        try:
            self.proc.wait(timeout=8)
        except subprocess.TimeoutExpired:
            self.proc.kill()
            self.proc.wait(timeout=5)


def read_json(path: Path) -> dict[str, Any] | None:
    try:
        return json.loads(path.read_text(encoding="utf-8"))
    except Exception:
        return None


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--exe", required=True, help="CodexAutoResume.exe under test")
    ap.add_argument("--codex-exe", required=True, help="official Codex desktop-bundled codex.exe")
    ap.add_argument("--work-dir", default=str(REPO / "artifacts" / "tests" / "integration"))
    ap.add_argument("--initial-reset-delay", type=float, default=15.0)
    ap.add_argument("--retrigger-delay", type=float, default=7.0)
    ap.add_argument("--daemon-exit-after", type=int, default=38)
    ap.add_argument("--quota-mode", choices=("five_hour", "weekly", "both"), default="five_hour")
    ap.add_argument("--expected-limit-kind", default="5小时")
    args = ap.parse_args()

    exe = str(Path(args.exe).resolve())
    codex_exe = str(Path(args.codex_exe).resolve())
    root = new_run(args.work_dir)
    home = root / "codex-home"
    work = root / "workspace"
    data = root / "daemon-data"
    home.mkdir()
    work.mkdir()
    data.mkdir()

    ready = root / "mock-ready.json"
    mock_log = root / "mock-requests.jsonl"
    mock_stdout = root / "mock-stdout.txt"
    mock = subprocess.Popen(
        [sys.executable, str(HERE / "mock_upstream.py"), "--ready-file", str(ready),
         "--log-file", str(mock_log), "--reset-delay-seconds", str(args.initial_reset_delay),
         "--retrigger-delay-seconds", str(args.retrigger_delay), "--quota-mode", args.quota_mode],
        stdout=open(mock_stdout, "w", encoding="utf-8"), stderr=subprocess.STDOUT,
    )
    daemon: subprocess.Popen[Any] | None = None
    rpc: OfficialRpc | None = None
    result: dict[str, Any] = {"root": str(root), "passes": [], "failures": []}

    def check(condition: bool, description: str, detail: Any = None) -> None:
        if condition:
            result["passes"].append(description)
            print("PASS", description)
        else:
            result["failures"].append({"description": description, "detail": detail})
            print("FAIL", description, ("" if detail is None else str(detail)[:700]))

    try:
        deadline = time.time() + 12
        while not ready.exists() and time.time() < deadline:
            time.sleep(0.1)
        if not ready.exists():
            raise RuntimeError("mock upstream did not become ready: " + mock_stdout.read_text(encoding="utf-8", errors="replace")[:1000])
        ready_info = json.loads(ready.read_text(encoding="utf-8"))
        port = int(ready_info["port"])
        reset1 = int(ready_info["reset_at"])
        result["mock_port"] = port
        result["reset1_epoch"] = reset1
        env = isolated_env(home, data, port)

        print("Preparing failed session with the real official Codex app-server…")
        rpc = OfficialRpc(codex_exe, home, work, env, root / "fixture-appserver.stderr.log")
        init = rpc.initialize()
        result["official_user_agent"] = init.get("userAgent")
        ts = rpc.request("thread/start", {"cwd": str(work), "approvalPolicy": "untrusted",
                                          "approvalsReviewer": "user", "sandbox": "read-only"})
        thread = ts["thread"]
        thread_id = thread["id"]
        result["thread_id"] = thread_id
        check(thread.get("cwd", "").lower() == str(work).lower(), "official thread/start preserved generated cwd", thread.get("cwd"))
        check(thread.get("cliVersion", "").startswith("0.180."), "official desktop-bundled Codex version used", thread.get("cliVersion"))

        t1 = rpc.request("turn/start", {
            "threadId": thread_id,
            "input": [{"type": "text", "text": "Synthetic original task. Keep marker ORIGINAL_CONTEXT_4242 and finish the remaining work.", "text_elements": []}],
            "clientUserMessageId": "11111111-1111-4111-8111-111111111111",
        })["turn"]
        done1 = rpc.wait_terminal(thread_id, t1["id"], 30)
        result["first_turn"] = {"id": t1["id"], "status": done1.get("status"), "error": done1.get("error")}
        check(done1.get("status") == "completed" and done1.get("error") is None, "first setup turn completed normally with text response", done1.get("error"))

        t2 = rpc.request("turn/start", {
            "threadId": thread_id,
            "input": [{"type": "text", "text": "QUOTA_FAILURE_PROBE: continue after preparing the draft.", "text_elements": []}],
            "clientUserMessageId": "22222222-2222-4222-8222-222222222222",
        })["turn"]
        done2 = rpc.wait_terminal(thread_id, t2["id"], 30)
        result["second_turn"] = {"id": t2["id"], "status": done2.get("status"), "error": done2.get("error")}
        err2 = done2.get("error") or {}
        code2 = err2.get("codexErrorInfo")
        check(done2.get("status") == "failed" and code2 == "usageLimitExceeded",
              "second turn failed with structured usageLimitExceeded (not a synthetic UI label)", done2)
        check(any(e.get("status") == 429 and e.get("error") == "usage_limit_reached" and e.get("reset_at") == reset1
                  for e in map(json.loads, mock_log.read_text(encoding="utf-8").splitlines())),
              "official client received HTTP 429 usage_limit_reached from the loopback upstream", err2)

        goal = rpc.request("thread/goal/set", {"threadId": thread_id, "status": "usageLimited",
                           "origin": "user", "objective": "Preserve the original test marker."})["goal"]
        check(goal["status"] == "usageLimited", "fixture has a structured usage-limited objective")

        # Stop fixture app-server so the daemon runs the only independent process for this thread.
        rpc.close()
        rpc = None
        time.sleep(0.8)
        before_rollouts = sorted(home.glob("sessions/**/*.jsonl"))
        check(len(before_rollouts) == 1, "exactly one official rollout persisted for the thread", [str(p) for p in before_rollouts])
        rollout_path = before_rollouts[0]
        original_rollout_size = rollout_path.stat().st_size

        print("Launching CodexAutoResume.exe headless against isolated CODEX_HOME…")
        daemon_stdout = open(root / "daemon.stdout.log", "w", encoding="utf-8")
        daemon_stderr = open(root / "daemon.stderr.log", "w", encoding="utf-8")
        daemon_started = time.time()
        daemon = subprocess.Popen([
            exe, "--headless", "--isolated-test", "--data-dir", str(data), "--codex-home", str(home),
            "--codex-path", codex_exe, "--exit-after-seconds", str(args.daemon_exit_after),
        ], stdout=daemon_stdout, stderr=daemon_stderr, env=env)
        state_path = data / "state.json"
        snapshots: list[dict[str, Any]] = []
        completed_snapshot: dict[str, Any] | None = None
        retrigger_wait: dict[str, Any] | None = None
        first_wait: dict[str, Any] | None = None
        poll_deadline = daemon_started + args.daemon_exit_after + 20
        last_sig = ""
        while time.time() < poll_deadline:
            st = read_json(state_path)
            if st:
                items = st.get("Items") or []
                if items:
                    i = items[0]
                    sig = f"{i.get('Status')}|{i.get('Attempts')}|{i.get('ResetAtUtc')}|{i.get('NextCheckUtc')}"
                    if sig != last_sig:
                        last_sig = sig
                        snap = {
                            "at": round(time.time(), 3), "elapsed": round(time.time() - daemon_started, 2),
                            "status": i.get("Status"), "attempts": i.get("Attempts"),
                            "limit": i.get("LimitKind"), "reset": i.get("ResetAtUtc"),
                            "next": i.get("NextCheckUtc"), "lastError": i.get("LastError"),
                            "manual": i.get("ManualReason"), "threadId": i.get("ThreadId"),
                            "codexVersion": st.get("CodexVersion"),
                        }
                        snapshots.append(snap)
                        print("  STATE", json.dumps(snap, ensure_ascii=False))
                        if first_wait is None and snap["status"] == "Waiting" and snap["limit"] == args.expected_limit_kind and snap["attempts"] == 0:
                            first_wait = snap
                        if snap["status"] == "Waiting" and snap["attempts"] == 1 and snap["limit"] == args.expected_limit_kind:
                            retrigger_wait = snap
                    if i.get("Status") == "Completed":
                        completed_snapshot = st
                        break
                    if i.get("Status") in ("NeedsAttention", "Stopped", "Superseded"):
                        completed_snapshot = st
                        break
            if daemon.poll() is not None:
                break
            time.sleep(0.25)

        try:
            daemon.wait(timeout=args.daemon_exit_after + 15)
        except subprocess.TimeoutExpired:
            daemon.kill()
            daemon.wait(timeout=5)
        result["daemon_exit_code"] = daemon.returncode
        result["snapshots"] = snapshots
        daemon_stdout.close()
        daemon_stderr.close()

        final_state = read_json(state_path) or {}
        items = final_state.get("Items") or []
        result["final_state"] = final_state
        item = items[0] if items else {}
        check(final_state.get("CodexVersion", "").startswith("0.180."), "daemon auto-resolved official Codex version through --codex-path", final_state.get("CodexVersion"))
        check(daemon.returncode == 0, "daemon exited cleanly", daemon.returncode)
        check(item.get("StartedTurns") == 2, "both real attempts were counted", item.get("StartedTurns"))
        check(len(items) == 1, "monitor/queue contains exactly one deduplicated item for repeated quota failures", len(items))
        check(item.get("ThreadId") == thread_id, "resumed thread keeps the original session/thread ID", item.get("ThreadId"))
        check(bool(first_wait), "daemon detected official quota failure and entered waiting before reset", snapshots)
        if first_wait:
            check(first_wait["reset"].startswith(time.strftime("%Y-%m-%dT%H:%M:%S", time.gmtime(reset1))),
                  "wait uses the exhausted official quota bucket's reset timestamp", (first_wait["reset"], reset1))
            check(first_wait["elapsed"] < args.initial_reset_delay, "detected/waiting occurred before reset time (no early retry)", first_wait)
        check(item.get("Status") == "Completed", "resumed turn completed normally and was not restarted", item.get("Status"))
        check(item.get("Attempts") == 1, "quota re-trigger during first resumed attempt was counted (1) and re-queued", item.get("Attempts"))
        check(item.get("ManualReason") in ("", None), "no manual intervention was required for quota-only flow", item.get("ManualReason"))
        check(item.get("ErrorCode") == "usageLimitExceeded", "structured error code recorded", item.get("ErrorCode"))
        check(item.get("LimitKind") == args.expected_limit_kind, "quota window bucket recorded", item.get("LimitKind"))
        retrigger_reset_epoch: int | None = None
        from datetime import datetime, timezone
        for snap in snapshots:
            if snap["status"] == "Waiting" and snap["attempts"] == 1 and snap.get("reset"):
                retrigger_reset_epoch = int(datetime.fromisoformat(snap["reset"].replace("Z", "+00:00")).timestamp())
        result["retrigger_reset_epoch"] = retrigger_reset_epoch
        check(bool(retrigger_wait) and retrigger_reset_epoch is not None and retrigger_reset_epoch > reset1 + 2,
              "second quota failure entered waiting again using the newly reported reset", retrigger_wait)
        if item.get("ResetAtUtc") and retrigger_reset_epoch:
            final_epoch = int(datetime.fromisoformat(item["ResetAtUtc"].replace("Z", "+00:00")).timestamp())
            check(final_epoch == retrigger_reset_epoch, "stored reset timestamp updated from first to second exhaustion", (item.get("ResetAtUtc"), retrigger_reset_epoch))
        limits = final_state.get("Limits") or {}
        check(limits.get("OrdinaryUsageAllowed") is True, "resumed only after official ordinaryUsageAllowed became true", limits.get("OrdinaryUsageAllowed"))
        check(limits.get("ResetCreditCount") == 1, "earned reset credit remains unconsumed", limits.get("ResetCreditCount"))
        check(limits.get("PlanType") == "plus", "official plan type parsed", limits.get("PlanType"))

        entries = [json.loads(x) for x in mock_log.read_text(encoding="utf-8").splitlines() if x.strip()]
        result["upstream_events"] = entries
        resp_events = [e for e in entries if e.get("kind") == "responses"]
        usage_events = [e for e in entries if e.get("kind") == "usage"]
        result["upstream_responses_summary"] = [{k: e.get(k) for k in ("ts", "status", "reset_at", "retriggered", "quota_allowed", "answer")} for e in resp_events]
        check(not any(e.get("kind") == "FORBIDDEN_CREDIT_CONSUME" for e in entries), "mock observed zero reset-credit consumption calls")
        check(any(e.get("status") == 429 and e.get("reset_at") == reset1 and not e.get("retriggered") for e in resp_events),
              "official Codex upstream saw first quota exhaustion", result["upstream_responses_summary"])
        retrigger_events = [e for e in resp_events if e.get("retriggered") and e.get("status") == 429]
        check(len(resp_events) == 4, "two fixture calls and exactly two continuation calls", len(resp_events))
        check(len(retrigger_events) == 1, "daemon made exactly one resumed attempt after first reset which hit quota again", retrigger_events)
        if retrigger_events:
            re_ts = retrigger_events[0]["ts"]
            r2 = retrigger_events[0]["reset_at"]
            check(re_ts >= reset1 + 1.0, "first resumed attempt waited until after first reset (plus grace)", (re_ts, reset1))
            check(r2 > reset1, "re-trigger carried a later reset timestamp", (r2, reset1))
            final_ok = [e for e in resp_events if e.get("status") == 200 and "CONTINUED_OK" in (e.get("answer") or "")]
            check(len(final_ok) >= 1, "resumed turn eventually received a model response", final_ok)
            if final_ok:
                ok = final_ok[0]
                check(ok["ts"] >= r2 + 1.0, "second attempt waited until the new reset time plus grace", (ok["ts"], r2))
                check("ORIGINAL_CONTEXT_4242 PRESERVED" in ok.get("answer", ""), "mock saw original context marker in the resumed request", ok)
                check(any("CONTINUE" in x or "Continue the original task" in x or "usage limit reset" in x for x in ok.get("context", [])),
                      "resumed request contains the continuation instruction", ok.get("context"))
            check(all(x.get("ts", 0) < reset1 for x in resp_events if x.get("status") == 200 and "FIRST_TURN_OK" in (x.get("answer") or "")),
                  "fixture first turn occurred before reset and is distinct from daemon attempts")
            result["reset2_epoch"] = r2
        allowed_after_reset = [e for e in usage_events if e.get("allowed") is True and e.get("reset_at", 0) > time.time()]
        check(len(allowed_after_reset) >= 1, "official usage read reported ordinary permission only after reset", usage_events)
        check(any(e.get("allowed") is False and retrigger_reset_epoch in
                  (e.get("primary_reset_at"), e.get("secondary_reset_at"), e.get("reset_at")) for e in usage_events),
              "daemon observed backend still denied during second wait", usage_events)

        log_path = data / "logs" / "codex-auto-resume.log"
        log_text = log_path.read_text(encoding="utf-8", errors="replace") if log_path.exists() else ""
        result["daemon_log"] = log_text
        for marker in ("检测到会话", f"等待 {args.expected_limit_kind} 额度重置", "再次触发额度限制", "重新进入等待状态", "已恢复并开始续跑原会话", "续跑正常完成"):
            check(marker in log_text, f"local log records: {marker}")
        check("access_token" not in log_text and "mock-refresh-unused" not in log_text and "sk-mock-integration-only" not in log_text,
              "local log contains no credential material")

        after_rollouts = sorted(home.glob("sessions/**/*.jsonl"))
        check(after_rollouts == before_rollouts and rollout_path.stat().st_size > original_rollout_size,
              "same rollout file extended; no new/forked thread file created", [p.name for p in after_rollouts])
        contexts = []
        meta_ids = set()
        completed_events = []
        started_events = []
        for line in rollout_path.read_text(encoding="utf-8", errors="replace").splitlines():
            try:
                rec = json.loads(line)
            except Exception:
                continue
            typ = rec.get("type")
            payload = rec.get("payload") or {}
            if typ == "turn_context":
                contexts.append(payload)
            if typ == "session_meta":
                meta_ids.add(payload.get("id"))
            if typ == "event_msg" and isinstance(payload, dict):
                if payload.get("type") == "task_complete":
                    err = payload.get("error") or {}
                    completed_events.append({
                        "turn_id": payload.get("turn_id"),
                        "error_code": err.get("codex_error_info") if isinstance(err, dict) else None,
                        "last_agent_message": payload.get("last_agent_message"),
                    })
                if payload.get("type") == "task_started":
                    started_events.append(payload.get("turn_id"))
        result["rollout_completed_events"] = completed_events
        check(meta_ids == {thread_id}, "official rollout keeps the single original session ID", list(meta_ids))
        quota_event_count = sum(1 for e in completed_events if str(e.get("error_code") or "").lower().replace("_", "") == "usagelimitexceeded")
        check(quota_event_count >= 2, "official rollout records initial exhaustion + daemon retry exhaustion", completed_events)
        final_events = [e for e in completed_events if e.get("error_code") is None and "CONTINUED_OK" in (e.get("last_agent_message") or "")]
        check(len(final_events) >= 1, "official rollout's final completed turn contains continued result", completed_events)

        check(len(contexts) == 4 and all(c["approval_policy"] == "untrusted" and
              c["sandbox_policy"]["type"] == "read-only" and c["approvals_reviewer"] == "user" and
              c["model"] == "mock-model" for c in contexts), "approval policy, reviewer, sandbox and model retained")
        rpc = OfficialRpc(str(Path(args.codex_exe).resolve()), home, work, env, root / "verify.stderr.log")
        rpc.initialize()
        after_goal = rpc.request("thread/goal/get", {"threadId": thread_id})["goal"]
        check(all(after_goal[k] == goal[k] for k in ("threadId", "objective", "createdAt", "tokenBudget")),
              "original goal and budget remained associated with this thread")

        result["ok"] = not result["failures"]
        (root / "summary.json").write_text(json.dumps(result, ensure_ascii=False, indent=2), encoding="utf-8")
        print(f"RESULT {'PASS' if result['ok'] else 'FAIL'} passes={len(result['passes'])} failures={len(result['failures'])}")
        if not result["ok"]:
            print("--- DAEMON LOG ---")
            print(log_text[-6000:])
            print("--- UPSTREAM EVENTS ---")
            print(json.dumps(result["upstream_responses_summary"], ensure_ascii=False, indent=2))
        return 0 if result["ok"] else 1
    except Exception as exc:
        result["ok"] = False
        result["failures"].append({"description": "test harness exception", "detail": repr(exc)})
        print("HARNESS ERROR", repr(exc))
        log_path = data / "logs" / "codex-auto-resume.log"
        if log_path.exists():
            print("--- daemon log tail ---\n" + log_path.read_text(encoding="utf-8", errors="replace")[-5000:])
        (root / "summary.json").write_text(json.dumps(result, ensure_ascii=False, indent=2), encoding="utf-8")
        return 1
    finally:
        if rpc is not None:
            rpc.close()
        if daemon is not None and daemon.poll() is None:
            daemon.kill()
            try:
                daemon.wait(timeout=5)
            except Exception:
                pass
        if mock.poll() is None:
            mock.terminate()
            try:
                mock.wait(timeout=5)
            except Exception:
                mock.kill()


if __name__ == "__main__":
    raise SystemExit(main())
