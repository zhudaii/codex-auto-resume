#!/usr/bin/env python3
"""Cross-process writer-lock compatibility test with the real official Codex app-server.

An independent official app-server keeps the fixture thread loaded (and therefore holds
Codex's official cross-process thread writer lock). The daemon must queue as
WaitingDesktop instead of racing or bypassing the lock. Releasing the app-server must
allow the daemon to re-check official quota permission and complete the same thread.
"""
from __future__ import annotations

import argparse
import json
import subprocess
import sys
import time
from pathlib import Path

from integration_test import HERE, OfficialRpc, new_run, isolated_env, read_json


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--exe", required=True)
    ap.add_argument("--codex-exe", required=True)
    ap.add_argument("--work-dir", required=True)
    ap.add_argument("--reset-delay", type=float, default=10.0)
    ap.add_argument("--hold-seconds", type=float, default=3.0)
    ap.add_argument("--daemon-exit-after", type=int, default=30)
    args = ap.parse_args()

    root = new_run(args.work_dir)
    home = root / "codex-home"
    work = root / "workspace"
    data = root / "daemon-data"
    for d in (home, work, data):
        d.mkdir()

    ready = root / "mock-ready.json"
    mock_log = root / "mock-requests.jsonl"
    mock = subprocess.Popen(
        [sys.executable, str(HERE / "mock_upstream.py"), "--ready-file", str(ready),
         "--log-file", str(mock_log), "--reset-delay-seconds", str(args.reset_delay),
         "--retrigger-delay-seconds", "0"],
        stdout=open(root / "mock-stdout.txt", "w", encoding="utf-8"), stderr=subprocess.STDOUT,
    )
    rpc = None
    daemon = None
    passes: list[str] = []
    failures: list[dict] = []
    evidence: dict = {"root": str(root)}

    def check(cond: bool, desc: str, detail=None) -> None:
        if cond:
            passes.append(desc)
            print("PASS", desc)
        else:
            failures.append({"description": desc, "detail": detail})
            print("FAIL", desc, str(detail)[:1000])

    try:
        deadline = time.time() + 10
        while not ready.exists() and time.time() < deadline:
            time.sleep(0.1)
        if not ready.exists():
            raise RuntimeError("mock not ready")
        info = json.loads(ready.read_text(encoding="utf-8"))
        port = info["port"]
        reset1 = int(info["reset_at"])
        evidence["reset1"] = reset1
        env = isolated_env(home, data, port)
        settings = data / "settings.json"
        settings.write_text(json.dumps({**read_json(settings), "UseDesktopQueue": False}), encoding="utf8")

        rpc = OfficialRpc(str(Path(args.codex_exe).resolve()), home, work, env, root / "holder-appserver.stderr.log")
        rpc.initialize()
        thread_id = rpc.request("thread/start", {"cwd": str(work)})["thread"]["id"]
        t1 = rpc.request("turn/start", {"threadId": thread_id, "input": [{"type": "text", "text": "Original task marker ORIGINAL_CONTEXT_4242.", "text_elements": []}]})["turn"]
        done1 = rpc.wait_terminal(thread_id, t1["id"], 25)
        check(done1.get("status") == "completed", "fixture first turn completed while official app-server owns writer", done1.get("status"))
        t2 = rpc.request("turn/start", {"threadId": thread_id, "input": [{"type": "text", "text": "QUOTA_FAILURE_PROBE: hit the quota now.", "text_elements": []}]})["turn"]
        done2 = rpc.wait_terminal(thread_id, t2["id"], 25)
        check(done2.get("status") == "failed" and (done2.get("error") or {}).get("codexErrorInfo") == "usageLimitExceeded",
              "fixture recorded structured quota failure", done2.get("error"))
        evidence["thread_id"] = thread_id
        evidence["holder_pid"] = rpc.proc.pid

        # Ensure independent official app-server is alive and still holds the thread loaded.
        check(rpc.proc.poll() is None, "official app-server remains alive, holding the official writer lock", rpc.proc.poll())
        # Wait for official rollouts to be durably readable for daemon tailing.
        rollout = next(home.glob("sessions/**/*.jsonl"))
        found_terminal = False
        for _ in range(40):
            txt = rollout.read_text(encoding="utf-8", errors="replace")
            if "usage_limit_exceeded" in txt and txt.endswith("\n"):
                found_terminal = True
                break
            time.sleep(0.1)
        check(found_terminal, "official rollout persisted quota failure while holder remains alive")

        dout = open(root / "daemon.stdout.log", "w", encoding="utf-8")
        derr = open(root / "daemon.stderr.log", "w", encoding="utf-8")
        started = time.time()
        daemon = subprocess.Popen([
            str(Path(args.exe).resolve()), "--headless", "--isolated-test", "--data-dir", str(data),
            "--codex-home", str(home), "--codex-path", str(Path(args.codex_exe).resolve()),
            "--exit-after-seconds", str(args.daemon_exit_after),
        ], stdout=dout, stderr=derr, env=env)
        state_path = data / "state.json"
        states: list[dict] = []
        saw_waiting_desktop = None
        completed = None
        deadline = started + args.daemon_exit_after + 15
        last_sig = ""
        while time.time() < deadline:
            st = read_json(state_path)
            if st and st.get("Items"):
                i = st["Items"][0]
                sig = f"{i.get('Status')}|{i.get('Attempts')}|{i.get('NextCheckUtc')}"
                if sig != last_sig:
                    last_sig = sig
                    rec = {"at": round(time.time(), 3), "elapsed": round(time.time() - started, 2),
                           "status": i.get("Status"), "attempts": i.get("Attempts"),
                           "reset": i.get("ResetAtUtc"), "lastError": i.get("LastError")}
                    states.append(rec)
                    print("  STATE", json.dumps(rec, ensure_ascii=False))
                    if rec["status"] == "WaitingDesktop" and saw_waiting_desktop is None:
                        saw_waiting_desktop = rec
                        break
                    if rec["status"] == "Completed":
                        completed = rec
                        break
                    if rec["status"] in ("NeedsAttention", "Stopped", "Superseded"):
                        break
            if daemon.poll() is not None:
                break
            time.sleep(0.15)
        evidence["states"] = states
        check(saw_waiting_desktop is not None, "daemon queued as WaitingDesktop instead of resuming while official writer lock held", states)
        if saw_waiting_desktop:
            check(saw_waiting_desktop["at"] >= reset1 + 1.5, "WaitingDesktop only reached after reset time / official permission check", saw_waiting_desktop)
            check("官方写锁" in (saw_waiting_desktop.get("lastError") or ""), "waiting state explains official desktop writer lock", saw_waiting_desktop)
        check(completed is None, "daemon did not complete or bypass while lock holder stayed alive", completed)

        # Verify no daemon continuation hit upstream while lock is held, then deliberately release.
        time.sleep(args.hold_seconds)
        events_before = [json.loads(x) for x in mock_log.read_text(encoding="utf-8").splitlines() if x.strip()]
        resp_before = [e for e in events_before if e.get("kind") == "responses"]
        evidence["responses_before_release"] = len(resp_before)
        check(len(resp_before) == 2, "while lock held: only fixture's two upstream calls, no daemon attempt", [(e.get("ts"), e.get("status"), e.get("retriggered")) for e in resp_before])
        check(not any(e.get("kind") == "FORBIDDEN_CREDIT_CONSUME" for e in events_before), "reset credits were not consumed while waiting")

        rpc.close()
        rpc = None
        released = time.time()
        evidence["released_at"] = round(released, 3)
        print("  Official writer lock released at", round(released, 3))

        deadline = time.time() + 18
        while time.time() < deadline:
            st = read_json(state_path)
            if st and st.get("Items"):
                i = st["Items"][0]
                if not states or states[-1]["status"] != i.get("Status"):
                    rec = {"at": round(time.time(), 3), "elapsed": round(time.time() - started, 2),
                           "status": i.get("Status"), "attempts": i.get("Attempts"),
                           "reset": i.get("ResetAtUtc"), "lastError": i.get("LastError")}
                    states.append(rec)
                    print("  STATE", json.dumps(rec, ensure_ascii=False))
                if i.get("Status") == "Completed":
                    completed = {"at": round(time.time(), 3), "status": "Completed", "attempts": i.get("Attempts"),
                                 "reset": i.get("ResetAtUtc")}
                    evidence["final"] = st
                    break
            time.sleep(0.15)
        check(completed is not None, "after official writer released, daemon rechecked and completed same thread", states[-4:])
        if completed:
            check(completed.get("attempts") == 0, "uncontended recovery after wait succeeded on first actual resume", completed)
            final = evidence["final"]["Items"][0]
            check(final.get("ThreadId") == thread_id and final.get("LimitKind") == "5小时", "identity and 5h bucket preserved", final)

        events_after = [json.loads(x) for x in mock_log.read_text(encoding="utf-8").splitlines() if x.strip()]
        resp_after = [e for e in events_after if e.get("kind") == "responses"]
        ok_events = [e for e in resp_after if e.get("status") == 200 and "CONTINUED_OK ORIGINAL_CONTEXT_4242 PRESERVED" in (e.get("answer") or "")]
        check(len(ok_events) == 1, "exactly one resumed upstream request after lock release", [(e.get("ts"), e.get("status")) for e in resp_after])
        if ok_events:
            check(ok_events[0]["ts"] >= released, "upstream resumed request timestamp is not earlier than lock release", (ok_events[0]["ts"], released))
            check("usage limit reset" in " ".join(ok_events[0].get("context") or []), "continuation was sent through holder-free official session with context", ok_events[0].get("context"))
        check(len(resp_after) == 3, "no duplicate/retry requests occurred after release", len(resp_after))
        final_state = read_json(state_path) or {}
        check((final_state.get("Limits") or {}).get("OrdinaryUsageAllowed") is True, "final retained explicit backend ordinaryUsageAllowed=true")
        log = (data / "logs" / "codex-auto-resume.log").read_text(encoding="utf-8", errors="replace") if (data / "logs" / "codex-auto-resume.log").exists() else ""
        evidence["daemon_log"] = log
        check("已恢复并开始续跑原会话" in log and "续跑正常完成" in log, "daemon logged recovery and normal completion")
        check("桌面端" in log and "官方写锁" in log, "daemon logged official desktop writer-lock wait", log[-1500:])
        check("access_token" not in log and "mock-refresh-unused" not in log and "sk-mock-integration-only" not in log, "no credentials in logs")

        evidence["ok"] = not failures
        (root / "summary.json").write_text(json.dumps(evidence, ensure_ascii=False, indent=2), encoding="utf-8")
        print(f"RESULT {'PASS' if not failures else 'FAIL'} passes={len(passes)} failures={len(failures)}")
        if failures:
            print("--- log tail ---\n" + log[-5000:])
        return 0 if not failures else 1
    except Exception as exc:
        print("HARNESS ERROR", repr(exc))
        failures.append({"description": "exception", "detail": repr(exc)})
        return 1
    finally:
        if rpc is not None:
            rpc.close()
        if daemon is not None and daemon.poll() is None:
            daemon.kill()
            try: daemon.wait(timeout=5)
            except Exception: pass
        if mock.poll() is None:
            mock.terminate()
            try: mock.wait(timeout=5)
            except Exception: mock.kill()


if __name__ == "__main__":
    raise SystemExit(main())
