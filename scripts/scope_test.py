#!/usr/bin/env python3
"""Run the EXE against two isolated official threads and measure idle state writes.

python -B scope_test.py --exe PATH --codex-exe PATH --work-dir EMPTY_DIRECTORY
"""
import time

from integration_test import read_json
from isolated_run import IsolatedRun, arguments, start, wait_for


def main():
    with IsolatedRun(arguments().parse_args(), reset=7) as run:
        holder = run.connect()
        ids = []
        for n in (1, 2):
            tid = holder.request("thread/start", {"cwd": str(run.work)})["thread"]["id"]
            ids.append(tid)
            turn = start(holder, tid, f"QUOTA_FAILURE_PROBE ORIGINAL_CONTEXT_4242 session {n}")
            done = holder.wait_terminal(tid, turn, 15)
            run.check(done["error"]["codexErrorInfo"] == "usageLimitExceeded", f"quota failure {n}")
        holder.close()
        target, other = ids
        proc = run.daemon(24, "--thread", target)
        state = run.data / "single" / target / "state.json"
        run.check(wait_for(lambda: (read_json(state) or {}).get("Items")), "scoped state created")
        first = read_json(state)
        run.check(first["ScopeThreadId"] == target and first["MonitoredCount"] == 1, "exact scope")
        run.check(wait_for(lambda: read_json(state)["Items"][0]["Status"] == "Completed", 16),
                  "selected thread completed")
        time.sleep(1.5)
        stamp = state.stat().st_mtime_ns
        time.sleep(6)
        run.check(state.stat().st_mtime_ns == stamp, "no state rewrite during quiet scans")
        run.check(proc.wait(20) == 0 and len(run.calls()) == 3, "one recovery only")
        run.check(not (run.data / "state.json").exists() and len(read_json(state)["Items"]) == 1,
                  "default queue unchanged")
        run.check(run.daemon(3, directory=state.parent).wait(12) == 0 and len(run.calls()) == 3,
                  "saved panel selection survives a restart without a command-line filter")
        run.check(read_json(state)["ScopeThreadId"] == target and read_json(state)["MonitoredCount"] == 1,
                  "persisted selection still tracks only the chosen session")
        run.check(run.daemon(2, "--thread", "not-a-thread").wait(8) == 1 and len(run.calls()) == 3,
                  "invalid scope cannot fall back to all threads")
        check = run.connect()
        last = check.request("thread/turns/list", {"threadId": other, "sortDirection": "desc",
                             "limit": 2, "itemsView": "notLoaded"})["data"]
        run.check(len(last) == 1 and last[0]["status"] == "failed", "other thread untouched")
        check.close()


if __name__ == "__main__":
    main()
