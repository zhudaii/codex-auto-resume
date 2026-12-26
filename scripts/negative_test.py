#!/usr/bin/env python3
"""Real official-Codex negative-path test: normally completed and user-interrupted
sessions must never be picked up by the daemon. Synthetic local upstream only."""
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
    args = ap.parse_args()
    root = new_run(args.work_dir)
    home, work, data = root / "codex-home", root / "workspace", root / "daemon-data"
    for d in (home, work, data):
        d.mkdir()
    ready, log, mock_out = root / "mock-ready.json", root / "mock-requests.jsonl", root / "mock-stdout.txt"
    mock = subprocess.Popen(
        [sys.executable, str(HERE / "mock_upstream.py"), "--ready-file", str(ready),
         "--log-file", str(log), "--reset-delay-seconds", "3600", "--hang-marker", "SLOW_FOR_INTERRUPT"],
        stdout=open(mock_out, "w", encoding="utf-8"), stderr=subprocess.STDOUT,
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
            print("FAIL", desc, str(detail)[:1200])

    try:
        deadline = time.time() + 10
        while not ready.exists() and time.time() < deadline:
            time.sleep(0.1)
        if not ready.exists():
            raise RuntimeError("mock not ready")
        port = json.loads(ready.read_text(encoding="utf-8"))["port"]
        env = isolated_env(home, data, port)

        rpc = OfficialRpc(str(Path(args.codex_exe).resolve()), home, work, env, root / "fixture.stderr.log")
        rpc.initialize()

        completed_id = rpc.request("thread/start", {"cwd": str(work)})["thread"]["id"]
        cturn = rpc.request("turn/start", {"threadId": completed_id,
                                           "input": [{"type": "text", "text": "Normal completed task ORIGINAL_CONTEXT_4242", "text_elements": []}]})["turn"]
        cdone = rpc.wait_terminal(completed_id, cturn["id"], 25)
        check(cdone.get("status") == "completed" and cdone.get("error") is None, "fixture normal task completed normally", cdone.get("status"))

        stopped_id = rpc.request("thread/start", {"cwd": str(work)})["thread"]["id"]
        sturn = rpc.request("turn/start", {"threadId": stopped_id,
                                           "input": [{"type": "text", "text": "SLOW_FOR_INTERRUPT: waiting indefinitely for the model", "text_elements": []}]})["turn"]
        # Wait until the mock has actually received this hanging request.
        hung = False
        for _ in range(80):
            entries = [json.loads(x) for x in log.read_text(encoding="utf-8").splitlines() if x.strip()]
            if any(e.get("status") == "hanging_for_user_interrupt" for e in entries):
                hung = True
                break
            time.sleep(0.1)
        check(hung, "fixture turn is actively streaming before user interrupt")
        intr = rpc.request("turn/interrupt", {"threadId": stopped_id, "turnId": sturn["id"]})
        sdone = rpc.wait_terminal(stopped_id, sturn["id"], 15)
        check(sdone.get("status") == "interrupted", "official turn/interrupt ended the turn in interrupted state", sdone)
        evidence["completed_thread"] = completed_id
        evidence["interrupted_thread"] = stopped_id
        evidence["interrupt_response"] = intr
        rpc.close()
        rpc = None
        time.sleep(0.6)

        # Verify official persisted states before starting the daemon.
        files = sorted(home.glob("sessions/**/*.jsonl"))
        check(len(files) == 2, "two official rollouts persisted: one completed, one user-interrupted", [f.name for f in files])
        persisted = {}
        for f in files:
            last_kind = None
            for line in f.read_text(encoding="utf-8", errors="replace").splitlines():
                try:
                    rec = json.loads(line)
                    payload = rec.get("payload") or {}
                    if rec.get("type") == "session_meta":
                        tid = payload.get("id")
                    if rec.get("type") == "event_msg" and payload.get("type") == "task_complete":
                        last_kind = "completed" if not payload.get("error") else "failed"
                    if rec.get("type") == "event_msg" and payload.get("type") == "turn_aborted":
                        last_kind = ("aborted", payload.get("reason"))
                except Exception:
                    pass
            persisted[tid] = last_kind
        evidence["persisted_terminal"] = persisted
        check(persisted.get(completed_id) == "completed", "completed thread has no quota failure on disk", persisted)
        check(persisted.get(stopped_id) == ("aborted", "interrupted"), "user-stopped thread persisted as turn_aborted/interrupted", persisted)

        dstarted = time.time()
        dout = open(root / "daemon.stdout.log", "w", encoding="utf-8")
        derr = open(root / "daemon.stderr.log", "w", encoding="utf-8")
        daemon = subprocess.Popen([str(Path(args.exe).resolve()), "--headless", "--isolated-test", "--data-dir", str(data),
                                   "--codex-home", str(home), "--codex-path", str(Path(args.codex_exe).resolve()),
                                   "--exit-after-seconds", "7"], stdout=dout, stderr=derr, env=env)
        daemon.wait(timeout=20)
        dout.close()
        derr.close()
        final_state = read_json(data / "state.json") or {}
        evidence["final_state"] = final_state
        check(daemon.returncode == 0, "daemon completed short observation window", daemon.returncode)
        check((final_state.get("CodexVersion") or "").startswith("0.180."), "daemon successfully attached to official Codex", final_state.get("CodexVersion"))
        check(final_state.get("Limits") is not None, "daemon read official quota state during observation", final_state.get("Limits"))
        items = final_state.get("Items") or []
        check(items == [], "no queue item or automatic restart for normally completed / user-interrupted sessions", items)
        entries = [json.loads(x) for x in log.read_text(encoding="utf-8").splitlines() if x.strip()]
        resp = [e for e in entries if e.get("kind") == "responses"]
        evidence["upstream_responses"] = [{k: e.get(k) for k in ("ts", "status", "answer")} for e in resp]
        check(len(resp) == 2, "upstream saw only the fixture's two calls; daemon generated zero model calls", evidence["upstream_responses"])
        check(not any(e.get("kind") == "FORBIDDEN_CREDIT_CONSUME" for e in entries), "no reset-credit consumption")
        dlog = (data / "logs" / "codex-auto-resume.log").read_text(encoding="utf-8", errors="replace")
        evidence["daemon_log"] = dlog
        check("检测到会话" not in dlog and "开始通过官方 app-server 恢复" not in dlog, "daemon log shows no quota pickup or resume", dlog[-2000:])
        check("access_token" not in dlog and "sk-mock-integration-only" not in dlog, "no credentials in daemon log")
        evidence["ok"] = not failures
        (root / "summary.json").write_text(json.dumps(evidence, ensure_ascii=False, indent=2), encoding="utf-8")
        print(f"RESULT {'PASS' if not failures else 'FAIL'} passes={len(passes)} failures={len(failures)}")
        return 0 if not failures else 1
    except Exception as exc:
        print("HARNESS ERROR", repr(exc))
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
