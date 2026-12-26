#!/usr/bin/env python3
"""Check fail-closed behavior and early official rollover with the actual Windows executable.

python -B guard_test.py --exe PATH --codex-exe PATH --work-dir EMPTY_DIRECTORY
Only the upstream usage/model responses and test credentials are synthetic.
"""
from __future__ import annotations

import json
import time

from integration_test import read_json
from isolated_run import IsolatedRun, arguments, start


def main() -> int:
    with IsolatedRun(arguments().parse_args(), reset=3600) as run:
        client = run.connect()
        tid = client.request("thread/start", {"cwd": str(run.work)})["thread"]["id"]
        turn = start(client, tid, "QUOTA_FAILURE_PROBE ORIGINAL_CONTEXT_4242")
        first = client.wait_terminal(tid, turn, 15)
        run.check(first["status"] == "failed" and first["error"]["codexErrorInfo"] == "usageLimitExceeded",
                  "seeded a genuine app-server quota terminal")
        client.close()
        run.check(run.daemon(3).wait(15) == 0 and run.queue()[tid]["Status"] == "Waiting",
                  "weekly deadline persisted")
        state = run.data / "state.json"
        waiting = state.read_bytes()
        settings = run.data / "settings.json"
        settings_good = settings.read_bytes()
        run.mock.exhausted_until = time.time() - 1

        # Corrupt only private test data. Official files stay under app-server management.
        state.write_bytes(b'{"Items":')
        run.check(run.daemon(2).wait(12) == 3 and state.read_bytes() == b'{"Items":',
                  "corrupt private state is left untouched and no job starts")
        state.write_bytes(waiting)
        settings.write_bytes(b'{"Paused":')
        run.check(run.daemon(2).wait(12) == 0 and read_json(state)["ObserveOnly"] and
                  settings.read_bytes() == b'{"Paused":', "corrupt settings force read-only operation")
        settings.write_bytes(settings_good)
        changed = json.loads(waiting)
        changed["Items"][0]["OwnerHash"] = "another-workspace"
        state.write_text(json.dumps(changed), encoding="utf8")
        run.check(run.daemon(2).wait(12) == 0 and run.queue()[tid]["Status"] == "NeedsAttention",
                  "mismatched account refused")
        for override, label in (
            ({"credits": {"has_credits": True, "unlimited": False, "balance": "5"}}, "paid credits"),
            ({"credits": None}, "missing credit state"),
            ({"plan_type": "self_serve_business_usage_based"}, "usage-based plan"),
        ):
            state.write_bytes(waiting)
            run.mock.usage_override = override
            run.check(run.daemon(2).wait(15) == 0 and run.queue()[tid]["Status"] == "NeedsAttention",
                      label + " blocks submission")
        run.mock.usage_override = {}
        run.check(len(run.calls()) == 1, "no model traffic for any blocked recovery")
        state.write_bytes(waiting)
        settings.write_text(json.dumps({**json.loads(settings_good), "Paused": True}), encoding="utf8")
        run.check(run.daemon(2).wait(15) == 0 and len(run.calls()) == 1 and read_json(state)["Paused"],
                  "user pause respected even when official permission has recovered")
        settings.write_bytes(settings_good)
        run.check(run.daemon(6).wait(18) == 0 and run.queue()[tid]["Status"] == "Completed",
                  "fresh later weekly window and positive backend permission allow recovery")
        run.check(len(run.calls()) == 2 and time.time() < run.mock.reset_at, "one start before superseded estimate")
        run.check(not any(e.get("kind") == "FORBIDDEN_CREDIT_CONSUME" for e in run.events()),
                  "never invoked a credit endpoint")
        return 0


if __name__ == "__main__":
    raise SystemExit(main())
