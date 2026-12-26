#!/usr/bin/env python3
"""Run all isolated regressions against the Windows release, without touching live sessions.

Example from the repository root on Windows with the desktop-bundled CLI on PATH:
    python -B scripts/verify_release.py
Pass --ui for an interactive dashboard test on a Windows desktop. Output stays local.
Pass --baseline PATH to also test migration from a previous release.
Override --exe, --codex-exe, --work-dir or --jobs if needed.
"""
from __future__ import annotations

import argparse
import hashlib
import json
import re
import shutil
import subprocess
import sys
from concurrent.futures import ThreadPoolExecutor, as_completed
from pathlib import Path

from integration_test import HERE, REPO, new_run


OUTPUT = REPO / "artifacts"
SCENARIOS = {
    "desktop": ("desktop_queue_test", "--case", "complete"),
    "safety": ("safety_test",),
    "five": ("integration_test", "--quota-mode", "five_hour", "--expected-limit-kind", "5小时"),
    "week": ("integration_test", "--quota-mode", "weekly", "--expected-limit-kind", "周"),
    "both": ("integration_test", "--quota-mode", "both", "--expected-limit-kind", "5小时 + 周"),
    "approval": ("desktop_queue_test", "--case", "approval"),
    "interrupt": ("desktop_queue_test", "--case", "interrupt"),
    "delete": ("desktop_queue_test", "--case", "delete"),
    "lock": ("desktop_lock_test", "--reset-delay", "10", "--daemon-exit-after", "30"),
    "guards": ("guard_test",),
    "crash": ("desktop_queue_test", "--case", "crash"),
    "scope": ("scope_test",),
    "negative": ("negative_test",),
}


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--exe", default=OUTPUT / "publish" / "CodexAutoResume.exe", type=Path)
    parser.add_argument("--baseline", type=Path, help="optional older EXE for the upgrade test")
    parser.add_argument("--codex-exe", default=shutil.which("codex.exe"), type=Path)
    parser.add_argument("--work-dir", default=OUTPUT / "tests" / "verification", type=Path)
    parser.add_argument("--jobs", type=int, choices=range(1, 7), default=4)
    parser.add_argument("--ui", action="store_true", help="open and check an isolated Windows dashboard")
    args = parser.parse_args()
    # The UI check waits for two normal exits. Start it alongside the first backend tests.
    scenarios = {"ui": ("ui_test",), **SCENARIOS} if args.ui else SCENARIOS.copy()
    if not args.exe.is_file() or not args.codex_exe or not args.codex_exe.is_file():
        parser.error("Supply the existing release --exe and official desktop --codex-exe.")
    if args.baseline:
        if not args.baseline.is_file() or args.baseline.samefile(args.exe):
            parser.error("Supply a previous release for --baseline to test upgrade compatibility.")
        scenarios["upgrade"] = ("upgrade_test",)
    else:
        print("SKIP upgrade (use --baseline to include it)", flush=True)
    root = new_run(str(args.work_dir))
    exe, cli = str(args.exe.resolve()), str(args.codex_exe.resolve())
    digest = hashlib.sha256(Path(exe).read_bytes()).hexdigest().upper()
    baseline_digest = hashlib.sha256(args.baseline.read_bytes()).hexdigest().upper() if args.baseline else None
    print(f"SHA-256 {digest}", flush=True)
    result = subprocess.run([exe, "--self-test"], capture_output=True, timeout=40)
    if result.returncode or b"SELF-TEST OK" not in result.stdout:
        print("Self-test failed", result.stdout[-600:], result.stderr[-300:])
        return 1
    passed = {"self_test": result.stdout.count(b"PASS ")}
    print("PASS self_test", passed["self_test"], flush=True)

    def scenario(name):
        script, *params = scenarios[name]
        if script == "upgrade_test":
            params.extend(["--baseline", str(args.baseline.resolve())])
        if script == "integration_test":
            params.extend(["--initial-reset-delay", "10", "--retrigger-delay", "7", "--daemon-exit-after", "30"])
        cmd = [sys.executable, "-B", "-X", "utf8", "-u", str(HERE / (script + ".py")),
               "--exe", exe, "--codex-exe", cli, "--work-dir", str(root / name), *params]
        with (root / f"{name}.txt").open("wb") as out:
            process = subprocess.run(cmd, stdout=out, stderr=subprocess.STDOUT)
        log = (root / f"{name}.txt").read_text(encoding="utf8", errors="replace")
        match = re.search(r"^RESULT PASS passes=(\d+) failures=0$", log, re.MULTILINE)
        return int(match.group(1)) if match and process.returncode == 0 else 0

    with ThreadPoolExecutor(max_workers=args.jobs) as pool:
        futures = {pool.submit(scenario, name): name for name in scenarios}
        for future in as_completed(futures):
            name = futures[future]
            passed[name] = future.result()
            print("PASS" if passed[name] else "FAIL", name, passed[name], flush=True)
    ok = all(passed.values()) and hashlib.sha256(Path(exe).read_bytes()).hexdigest().upper() == digest
    if args.baseline:
        ok = ok and hashlib.sha256(args.baseline.read_bytes()).hexdigest().upper() == baseline_digest
    evidence = {"sha256": digest, "baseline_sha256": baseline_digest, "all_passed": ok,
                "checks": passed, "total": sum(passed.values())}
    (root / "verification.json").write_text(json.dumps(evidence, indent=2, sort_keys=True), encoding="utf8")
    print("RESULT", "PASS" if ok else "FAIL", "checks", evidence["total"], flush=True)
    return 0 if ok else 1


if __name__ == "__main__":
    raise SystemExit(main())
