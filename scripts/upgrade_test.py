#!/usr/bin/env python3
"""Upgrade an isolated waiting queue between two Windows releases.

python -B upgrade_test.py --baseline OLD_EXE --exe NEW_EXE --codex-exe OFFICIAL_EXE --work-dir EMPTY_DIR
Both processes use the same synthetic home. The official writer stays open throughout.
"""
from pathlib import Path

from integration_test import read_json
from isolated_run import IsolatedRun, arguments, start, wait_for


def main():
    parser = arguments()
    parser.add_argument("--baseline", required=True, type=Path)
    args = parser.parse_args()
    if not args.baseline.is_file() or args.baseline.samefile(args.exe):
        parser.error("Supply a separate previous release for --baseline.")
    with IsolatedRun(args, reset=12) as run:
        run.mock.args.quota_mode = "five_hour"
        holder = run.connect()
        tid = holder.request("thread/start", {"cwd": str(run.work)})["thread"]["id"]
        turn = start(holder, tid, "QUOTA_FAILURE_PROBE ORIGINAL_CONTEXT_4242")
        failed = holder.wait_terminal(tid, turn, 15)
        run.check(failed["error"]["codexErrorInfo"] == "usageLimitExceeded", "official quota failure")

        def item():
            return run.queue().get(tid, {})

        candidate = run.binary
        run.binary = str(args.baseline.resolve())
        previous = run.daemon(6)
        run.check(wait_for(lambda: item().get("Status") == "Waiting" and item().get("ResetAtUtc"), 5),
                  "previous release persisted the waiting job")
        before = item()
        run.binary = candidate
        run.check(run.daemon(2).wait(8) == 2 and previous.poll() is None,
                  "second version refused simultaneous monitoring")
        run.check(previous.wait(12) == 0 and len(run.calls()) == 1, "clean shutdown before reset")

        upgraded = run.daemon(23)
        run.check(wait_for(lambda: (read_json(run.data / "state.json") or {}).get("Connected"), 5),
                  "new version connected with the existing queue")
        run.check(item()["Status"] == "Waiting" and item()["Id"] == before["Id"] and
                  item()["FailedTurnId"] == turn and len(run.calls()) == 1, "same job and failure before reset")
        run.check(wait_for(lambda: item().get("Status") == "Completed", 20), "writer completed after upgrade")
        after = item()
        run.check(after["Id"] == before["Id"] and after["StartedTurns"] == 1 and after["ViaDesktop"],
                  "exactly one handoff using original queue id")
        run.check(after["Cwd"] == str(run.work) and after["ThreadId"] == tid, "thread and directory unchanged")
        run.check(len(run.calls()) == 2 and run.calls()[1]["ts"] >= run.mock.reset_at and
                  "ORIGINAL_CONTEXT_4242 PRESERVED" in run.calls()[1]["answer"], "context intact after reset")
        run.check(upgraded.wait(30) == 0 and run.daemon(3).wait(12) == 0, "clean shutdown and restart")
        state = read_json(run.data / "state.json")
        run.check(len(state["Items"]) == 1 and tid + "/" + turn in state["HandledTurns"],
                  "deduplication record survived restart")
        run.check(item()["Status"] == "Completed" and len(run.calls()) == 2 and
                  not holder.request("thread/queue/list", {"threadId": tid})["data"], "no replay or pending request")
        run.check(not any(e.get("kind") == "FORBIDDEN_CREDIT_CONSUME" for e in run.events()), "no credit calls")


if __name__ == "__main__":
    main()
