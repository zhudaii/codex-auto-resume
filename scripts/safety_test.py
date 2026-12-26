#!/usr/bin/env python3
"""Run an isolated multi-session, restart, offline takeover and approval regression.

python -B safety_test.py --exe PATH --codex-exe PATH --work-dir EMPTY_DIRECTORY
Only locally synthesized credentials are installed in the test home. The official
binary manages all thread records. No rollout or Codex databases are edited.
"""
from __future__ import annotations

import time
import uuid

from isolated_run import IsolatedRun, arguments, start, wait_for


def main() -> int:
    with IsolatedRun(arguments().parse_args()) as run:
        r = run.connect()
        threads = {}
        for marker in ("ONE", "TWO", "ASK_APPROVAL", "TAKEN_OVER", "STOPPED", "QUEUED", "ARCHIVED",
                       "GOAL_PAUSED", "GOAL_CHANGED"):
            tid = r.request("thread/start", {"cwd": str(run.work)})["thread"]["id"]
            threads[marker] = tid
            turn = start(r, tid, f"QUOTA_FAILURE_PROBE: ORIGINAL_CONTEXT_4242 {marker}")
            done = r.wait_terminal(tid, turn, 20)
            run.check(done["status"] == "failed" and done["error"]["codexErrorInfo"] == "usageLimitExceeded",
                  f"{marker} original quota failure")
        for key in ("GOAL_PAUSED", "GOAL_CHANGED"):
            r.request("thread/goal/set", {"threadId": threads[key], "origin": "user",
                                        "status": "usageLimited", "objective": "Initial objective"})
        # Holding the desktop side is intentional here. The other process must only read history.
        read = run.daemon(4, "--no-auto-resume")
        run.check(wait_for(lambda: len(run.queue()) == len(threads), 4), "all nine independent threads discovered")
        duplicate = run.daemon(1, directory=run.root / "other-data")
        run.check(duplicate.wait(5) == 2, "same home cannot start a second daemon even with another data directory")
        run.check(read.wait(12) == 0, "observer exits normally")
        run.check(all(v["Status"] == "Waiting" and v["LimitKind"] == "周" for v in run.queue().values()),
              "weekly waits persisted")
        run.check(len(run.calls()) == len(threads), "observer sent no new model request")
        # Now the monitor is offline. A later human turn/interrupt/queue/archive must win on restart.
        tid = threads["TAKEN_OVER"]
        turn = start(r, tid, "Manual completion ORIGINAL_CONTEXT_4242")
        run.check(r.wait_terminal(tid, turn, 15)["status"] == "completed", "human took over offline and completed")
        tid = threads["STOPPED"]
        turn = start(r, tid, "SLOW_FOR_INTERRUPT")
        run.check(wait_for(lambda: any(e["status"] == "hanging_for_user_interrupt" for e in run.calls())),
              "human turn actually started before interrupt")
        r.request("turn/interrupt", {"threadId": tid, "turnId": turn})
        run.check(r.wait_terminal(tid, turn, 15)["status"] == "interrupted", "human interrupted offline")
        r.request("thread/goal/set", {"threadId": threads["GOAL_PAUSED"], "origin": "user", "status": "paused"})
        r.request("thread/goal/set", {"threadId": threads["GOAL_CHANGED"], "origin": "user",
                                      "status": "usageLimited", "objective": "Different objective"})
        r.request("thread/archive", {"threadId": threads["ARCHIVED"]})
        r.close()
        # A loaded, idle app-server drains its own queue immediately. Use an unloaded
        # client here to represent a pending desktop submission without starting it.
        r = run.connect()
        r.request("thread/queue/add", {"threadId": threads["QUEUED"], "clientUserMessageId": str(uuid.uuid4()),
                  "input": [{"type": "text", "text": "User input in queue", "text_elements": []}]})
        run.check(len(r.request("thread/queue/list", {"threadId": threads["QUEUED"]})["data"]) == 1,
              "pending user input saved on the unloaded thread")
        r.close()
        run.check(wait_for(lambda: time.time() > run.mock.exhausted_until + 2, timeout=12),
              "local reset elapsed before observing enabled permission")
        before = len(run.calls())
        # First verify the immutable observation flag when permission is already true and locks are free.
        run.check(run.daemon(3, "--no-auto-resume").wait(12) == 0 and len(run.calls()) == before,
              "hard observe-only mode does not send even after backend recovery")
        active = run.daemon(13)
        run.check(active.wait(28) == 0, "daemon completed after offline changes")
        q = run.queue()
        run.check(len(q) == len(threads), "one work item per failed thread across restarts")
        run.check(all(q[threads[k]]["Status"] == "Completed" and q[threads[k]]["StartedTurns"] == 1
                  and q[threads[k]]["Cwd"] == str(run.work) for k in ("ONE", "TWO")),
              "two independent sessions completed exactly once in original Unicode cwd")
        run.check(q[threads["TAKEN_OVER"]]["Status"] == "Superseded", "later completed work excluded")
        run.check(q[threads["STOPPED"]]["Status"] == "Stopped", "later interrupt excluded")
        run.check(q[threads["GOAL_PAUSED"]]["Status"] == "Stopped", "explicitly paused goal excluded")
        for key in ("QUEUED", "ARCHIVED", "GOAL_CHANGED"):
            run.check(q[threads[key]]["Status"] == "Superseded", f"{key} skipped without new input")
        manual = q[threads["ASK_APPROVAL"]]
        run.check(manual["Status"] == "NeedsAttention" and manual["ApprovalRequired"], "approval requires a human")
        run.check(len(run.calls()) == before + 3, "only two successful starts and one approval request reached the upstream")
        lines = (run.data / "logs" / "codex-auto-resume.log").read_text(encoding="utf8")
        run.check("item/commandExecution/requestApproval" in lines, "official app-server emitted real approval RPC")
        run.check("APPROVAL_MUST_NOT_RUN" not in lines and "ORIGINAL_CONTEXT" not in lines, "no command or prompt logged")
        run.check(not any(e.get("kind") == "FORBIDDEN_CREDIT_CONSUME" for e in run.events()), "no credit consumption")
        run.check(run.daemon(4).wait(12) == 0 and len(run.calls()) == before + 3, "no approval or terminal replay after restart")
        run.check(run.queue()[threads["ASK_APPROVAL"]]["Status"] == "NeedsAttention", "manual disposition is durable")
        r = run.connect()
        queued = r.request("thread/queue/list", {"threadId": threads["QUEUED"]})
        run.check(len(queued["data"]) == 1, "existing official queued input was preserved")
        r.close()
        return 0


if __name__ == "__main__":
    raise SystemExit(main())
