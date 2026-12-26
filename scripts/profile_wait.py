#!/usr/bin/env python3
"""Measure two real tray builds waiting on independent official local fixtures.

python -B profile_wait.py --baseline OLD_EXE --exe NEW_EXE --codex-exe OFFICIAL_EXE --work-dir EMPTY_DIR
Requires a Windows desktop session. No external API calls or nonstandard Python packages.
"""
from __future__ import annotations

import argparse
import ctypes
import json
import subprocess
import time
from contextlib import ExitStack
from pathlib import Path

from integration_test import new_run, read_json
from isolated_run import IsolatedRun, arguments, start, wait_for


def counters(pid: int) -> tuple[int, int]:
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel.OpenProcess.restype = ctypes.c_void_p
    handle = ctypes.c_void_p(kernel.OpenProcess(0x1000, False, pid))
    if not handle:
        raise ctypes.WinError(ctypes.get_last_error())
    try:
        times = [ctypes.c_uint64() for _ in range(4)]
        io = (ctypes.c_uint64 * 6)()
        if not kernel.GetProcessTimes(handle, *[ctypes.byref(v) for v in times]):
            raise ctypes.WinError(ctypes.get_last_error())
        if not kernel.GetProcessIoCounters(handle, ctypes.byref(io)):
            raise ctypes.WinError(ctypes.get_last_error())
        return times[2].value + times[3].value, io[4]
    finally:
        kernel.CloseHandle(handle)


def main():
    parser = arguments()
    parser.add_argument("--baseline", required=True)
    parser.add_argument("--seconds", type=int, default=65)
    args = parser.parse_args()
    if not 15 <= args.seconds <= 180:
        parser.error("choose 15 to 180 seconds")
    directory = new_run(args.work_dir)
    with ExitStack() as stack:
        fixtures = {}
        for label, exe in (("baseline", args.baseline), ("candidate", args.exe)):
            config = argparse.Namespace(exe=exe, codex_exe=args.codex_exe, work_dir=directory / label)
            run = stack.enter_context(IsolatedRun(config, reset=3600))
            settings = run.data / "settings.json"
            settings.write_text(json.dumps({"RolloutPollSeconds": 5}), encoding="utf8")
            r = run.connect()
            tid = r.request("thread/start", {"cwd": str(run.work)})["thread"]["id"]
            turn = start(r, tid, "QUOTA_FAILURE_PROBE ORIGINAL_CONTEXT_4242")
            run.check(r.wait_terminal(tid, turn, 15)["error"]["codexErrorInfo"] == "usageLimitExceeded",
                      label + " subscription failure")
            r.close()
            fixtures[label] = run
        samples = {}
        for label, run in fixtures.items():
            proc = subprocess.Popen([run.binary, "--minimized", "--isolated-test", "--codex-path", run.official,
                                     "--codex-home", str(run.home), "--data-dir", str(run.data),
                                     "--exit-after-seconds", str(args.seconds + 12)], env=run.env,
                                     creationflags=subprocess.CREATE_NO_WINDOW)
            run.procs.append(proc)
            state = run.data / "state.json"
            samples[label] = {"state": state, "proc": proc, "updates": 0}
        for label, f in samples.items():
            fixtures[label].check(wait_for(lambda: any(i["Status"] == "Waiting" and i["ResetAtUtc"]
                                  for i in fixtures[label].queue().values()), 9), label + " waiting")
        time.sleep(1)
        for f in samples.values():
            f["before"] = counters(f["proc"].pid)
            f["modified"] = f["state"].stat().st_mtime_ns
        began = time.monotonic()
        while time.monotonic() - began < args.seconds:
            time.sleep(0.05)
            for f in samples.values():
                stamp = f["state"].stat().st_mtime_ns
                if stamp != f["modified"]:
                    f["updates"] += 1
                    f["modified"] = stamp
        result = {"seconds": round(time.monotonic() - began, 2), "poll_seconds": 5}
        for label, f in samples.items():
            cpu, count = counters(f["proc"].pid)
            result[label] = dict(cpu_ms=round((cpu - f["before"][0]) / 10000, 2),
                                 process_write_bytes=count - f["before"][1], state_updates=f["updates"])
        for label, f in samples.items():
            run = fixtures[label]
            run.check(f["proc"].wait(20) == 0 and len(run.calls()) == 1, label + " no extra execution")
            state = read_json(f["state"])
            run.check(not state.get("LastError") and state["Items"][0]["Status"] == "Waiting",
                      label + " still safely waiting")
        print(json.dumps(result, indent=2))
        (directory / "profile.json").write_text(json.dumps(result, indent=2) + "\n", encoding="utf8")


if __name__ == "__main__":
    main()
