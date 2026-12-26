#!/usr/bin/env python3
"""Test two independent official processes while the original writer stays loaded.

python -B desktop_queue_test.py --exe PATH --codex-exe PATH --work-dir EMPTY_DIRECTORY
Only locally synthesized credentials are installed in the test home. The official
binary manages all thread records. No rollout or Codex databases are edited.
"""
from __future__ import annotations

import subprocess
import time
import uuid

from isolated_run import IsolatedRun, arguments, start, wait_for


def main() -> int:
    ap = arguments()
    ap.add_argument("--case", choices=["complete", "approval", "delete", "interrupt", "crash"], default="complete")
    args = ap.parse_args()
    with IsolatedRun(args, reset=5, retrigger=5 if args.case == "complete" else 0,
                     hang="usage limit reset" if args.case == "interrupt" else None) as run:
        holder = run.connect()
        observer = run.connect()
        tid = holder.request("thread/start", {"cwd": str(run.work)})["thread"]["id"]
        marker = " ASK_APPROVAL" if args.case == "approval" else ""
        t = start(holder, tid, "QUOTA_FAILURE_PROBE: ORIGINAL_CONTEXT_4242" + marker)
        first = holder.wait_terminal(tid, t, 15)
        run.check(first["status"] == "failed" and first["error"]["codexErrorInfo"] == "usageLimitExceeded",
              "official holder persisted a subscription quota failure")
        probe = subprocess.run([run.binary, "--probe-writer", tid, "--data-dir", str(run.data), "--codex-home", str(run.home)],
                               env=run.env, timeout=15, capture_output=True)
        run.check(probe.returncode == 4, "real owner verification refuses a fixture whose parent is Python")
        proc = run.daemon(43 if args.case == "complete" else 26)

        def item():
            return run.queue().get(tid, {})

        def pending():
            return observer.request("thread/queue/list", {"threadId": tid})["data"]

        def turns():
            return observer.request("thread/turns/list", {"threadId": tid, "limit": 10,
                                    "sortDirection": "asc", "itemsView": "notLoaded"})["data"]

        def any_message(method):
            return any(m.get("method") == method for m in holder.messages)

        def state_is(status):
            return item().get("Status") == status

        run.check(wait_for(lambda: state_is("Waiting") and item().get("LimitKind") == "周", 5),
              "wait detected without releasing writer")
        run.check(len(run.calls()) == 1 and not pending(), "no premature or queued attempt")
        run.check(wait_for(lambda: item().get("ViaDesktop") and item().get("ClientMessageId"), 15),
              "intent persisted before handoff")
        first_id = item()["ClientMessageId"]
        run.check(time.time() >= run.mock.reset_at, "submission only after reset")
        if args.case == "crash":
            run.check(wait_for(pending, 3), "desktop has not consumed the message at crash time")
            proc.kill()  # only this test's own daemon, never the official client
            proc.wait(10)
            holder.close()
            run.check(len(pending()) == 1 and pending()[0]["clientUserMessageId"] == first_id,
                  "crash left the daemon message durably queued on an unloaded thread")
            human = str(uuid.uuid4())
            observer.request("thread/queue/add", {"threadId": tid, "clientUserMessageId": human,
                             "input": [{"type": "text", "text": "Human followup", "text_elements": []}]})
            run.check(len(pending()) == 2, "a second message belongs to the user")
            run.check(run.daemon(3, "--no-auto-resume").wait(12) == 0 and len(pending()) == 2,
                  "observation mode did not mutate the queue even after an interrupted send")
            run.check(run.daemon(4).wait(12) == 0 and state_is("NeedsAttention"),
                  "restart quarantined the ambiguous submission")
            run.check([entry["clientUserMessageId"] for entry in pending()] == [human],
                  "withdrawal removed only the daemon's submission")
            run.check(len(run.calls()) == 1 and not item()["CheckPendingMessage"], "no replay and cleanup confirmed")
            return 0
        if args.case == "delete":
            run.check(wait_for(pending, 3), "not-yet-consumed submission visible to a second official client")
            submitted = pending()[0]
            run.check(submitted["clientUserMessageId"] == first_id, "exact original message id in queue")
            run.check(observer.request("thread/queue/delete", {"threadId": tid,
                  "queuedSubmissionId": submitted["id"]})["deleted"], "human canceled pending submission")
        elif args.case == "complete":
            run.check(wait_for(lambda: item().get("Attempts") == 1 and state_is("Waiting"), 18),
                  "held thread hit the quota again and returned to waiting")
            run.check(len(run.calls()) == 2 and run.calls()[1].get("retriggered"), "second 429 reached the actual writer")
            run.check(wait_for(lambda: state_is("Completed"), 22), "desktop completed without releasing writer")
            run.check(item()["StartedTurns"] == 2 and item()["Attempts"] == 1,
                  "one attempt per fresh quota failure")
            run.check(item()["ClientMessageId"] != first_id, "different confirmation id after repeat quota failure")
            run.check(item()["ThreadId"] == tid and item()["Cwd"] == str(run.work), "same thread and cwd")
            run.check(len(run.calls()) == 3 and "ORIGINAL_CONTEXT_4242 PRESERVED" in run.calls()[2].get("answer", ""),
                  "exactly one final continuation with the original context")
            run.check(run.calls()[2]["ts"] >= run.mock.exhausted_until, "no request before later reset")
            recorded = turns()
            run.check([r["status"] for r in recorded] == ["failed", "failed", "completed"], "official terminal history")
            for step, key in zip(recorded[1:], [first_id, item()["ClientMessageId"]]):
                msgs = observer.request("thread/items/list", {"threadId": tid, "turnId": step["id"],
                                        "limit": 4, "sortDirection": "asc", "deferImages": True})
                run.check(any(v["item"].get("clientId") == key for v in msgs["data"]), "message id matched turn")
        else:
            run.check(wait_for(lambda: state_is("DesktopRunning"), 16), "active turn is tracked by id")
            if args.case == "approval":
                run.check(wait_for(lambda: any_message("item/commandExecution/requestApproval")),
                      "approval delivered to the desktop owner only")
            time.sleep(1.6)
            run.check(state_is("DesktopRunning") and len(run.calls()) == 2 and not pending(),
                  "while active or awaiting approval no duplicate turn or forced answers")
            turn_id = item()["ResumeTurnId"]
            holder.request("turn/interrupt", {"threadId": tid, "turnId": turn_id})
            run.check(holder.wait_terminal(tid, turn_id, 10)["status"] == "interrupted",
                  "user stopped this exact desktop turn")
            run.check(wait_for(lambda: state_is("Stopped")), "daemon observed interruption")
        run.check(holder.proc.poll() is None and tid in holder.request("thread/loaded/list", {})["data"],
              "original writer remained loaded")
        run.check(not observer.request("thread/loaded/list", {})["data"], "independent observer never loaded the thread")
        run.check(proc.wait(40) == 0, "daemon exited normally")
        if args.case == "delete":
            run.check(state_is("Stopped"), "user withdrawal detected before daemon shutdown")
            run.check(len(run.calls()) == 1 and item()["StartedTurns"] == 0, "withdrawn message never triggered a turn")
        else:
            count = 3 if args.case == "complete" else 2
            run.check(sum(m.get("method") == "turn/started" for m in holder.messages) == count,
                  "every actual start occurred once on the original writer")
            run.check(len(run.calls()) == count, "no later duplicate attempts")
        run.check(not pending(), "no orphaned queue entry")
        run.check(not any(e.get("kind") == "FORBIDDEN_CREDIT_CONSUME" for e in run.events()), "no credit calls")
        before = len(run.calls())
        run.check(run.daemon(3).wait(12) == 0 and len(run.calls()) == before and not pending(), "no replay on restart")
        return 0


if __name__ == "__main__":
    raise SystemExit(main())
