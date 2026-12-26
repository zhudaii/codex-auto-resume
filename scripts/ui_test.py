#!/usr/bin/env python3
"""Exercise the real Windows dashboard by accessibility IDs in a synthetic loopback home.

Run on an interactive Windows 11 desktop with PowerShell 7 or Windows PowerShell:
    python -B ui_test.py --exe PATH --codex-exe PATH --work-dir EMPTY_DIRECTORY
An isolated window opens, resizes and returns to its tray. No real startup setting is touched.
"""
import json
import shutil
import subprocess
from pathlib import Path

from integration_test import read_json
from isolated_run import IsolatedRun, arguments, start, wait_for


def main():
    shell = shutil.which("pwsh.exe") or shutil.which("powershell.exe")
    if not shell:
        raise RuntimeError("The UI check requires PowerShell on Windows.")
    script = Path(__file__).with_name("inspect_ui.ps1")
    with IsolatedRun(arguments().parse_args(), reset=3900) as run:
        holder = run.connect()
        for n in range(9):
            tid = holder.request("thread/start", {"cwd": str(run.work)})["thread"]["id"]
            text = ("QUOTA_FAILURE_PROBE " if n == 8 else "") + "ORIGINAL_CONTEXT_4242"
            turn = start(holder, tid, text)
            done = holder.wait_terminal(tid, turn, 15)
            if n == 8:
                run.check(done["error"]["codexErrorInfo"] == "usageLimitExceeded", "isolated quota failure")
            elif done["status"] != "completed":
                raise AssertionError("unexpected session state")
            title = "UI-target" if n == 8 else f"测试会话 · long title and mixed language {n}"
            holder.request("thread/name/set", {"threadId": tid, "name": title})
        # UI Automation can take several seconds per invocation on a background desktop.
        # Leave enough time for both inspections before the first process exits normally.
        first_lifetime, restart_lifetime = 100, 25
        params = [run.binary, "--show", "--isolated-test", "--codex-home", str(run.home),
                  "--data-dir", str(run.data), "--codex-path", run.official, "--exit-after-seconds"]
        first_launch = [*params, str(first_lifetime)]
        app = subprocess.Popen(first_launch, env=run.env)
        run.procs.append(app)
        run.check(wait_for(lambda: run.queue().get(tid, {}).get("Status") == "Waiting", 12),
                  "UI process is waiting on its own queue")

        def inspect(phase):
            result = subprocess.run([shell, "-NoProfile", "-NonInteractive", "-File", str(script),
                                     "-AppPid", str(app.pid), "-Binary", run.binary, "-HomePath", str(run.home),
                                     "-DataDir", str(run.data), "-Phase", phase],
                                    capture_output=True, timeout=75 if phase == "dashboard" else 20, env=run.env)
            if result.returncode:
                raise RuntimeError(result.stderr.decode(errors="replace")[-850:])
            checks = json.loads(result.stdout.decode("utf-8-sig").strip())
            if not isinstance(checks, list) or not checks:
                raise AssertionError("no UI checks returned")
            for name in checks:
                run.check(True, name)

        inspect("dashboard")
        run.check(subprocess.run(first_launch, env=run.env, timeout=10).returncode == 2, "relaunch signals the same instance")
        inspect("reopened")
        state = read_json(run.data / "state.json")
        run.check(state["ScopeThreadId"] == tid and state["MonitoredCount"] == 1, "chosen UI scope committed")
        run.check(not state["Paused"] and (run.data / "theme.txt").read_text(encoding="utf8") == "dark",
                  "resume and theme saved independently")
        run.check(app.wait(first_lifetime + 5) == 0, "normal shutdown after minimizing to tray")
        app = subprocess.Popen([*params, str(restart_lifetime)], env=run.env)
        run.procs.append(app)
        inspect("restarted")
        run.check(app.wait(restart_lifetime + 5) == 0 and (run.data / "theme.txt").read_text(encoding="utf8") == "light",
                  "light preference persisted after changing back")
        run.check(len(run.calls()) == 9 and run.queue()[tid]["StartedTurns"] == 0, "no premature model request")
        logs = (run.data / "logs" / "codex-auto-resume.log").read_text(encoding="utf-8-sig")
        run.check("界面异常" not in logs and "[ERROR]" not in logs, "UI log clean")


if __name__ == "__main__":
    main()
