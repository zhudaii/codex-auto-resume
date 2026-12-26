"""Shared test-only harness. All model traffic is routed to a loopback HTTP fixture."""
from __future__ import annotations

import argparse
import json
import subprocess
import threading
import time
from http.server import ThreadingHTTPServer
from pathlib import Path

from integration_test import OfficialRpc, isolated_env, new_run, read_json
from mock_upstream import MockState, make_handler


def arguments() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser()
    parser.add_argument("--exe", required=True)
    parser.add_argument("--codex-exe", required=True)
    parser.add_argument("--work-dir", required=True)
    return parser


def start(r: OfficialRpc, thread_id: str, text: str) -> str:
    resp = r.request("turn/start", {"threadId": thread_id,
                     "input": [{"type": "text", "text": text, "text_elements": []}]})
    return resp["turn"]["id"]


def wait_for(predicate, timeout=10):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if result := predicate():
            return result
        time.sleep(0.1)
    return predicate()


class IsolatedRun:
    def __init__(self, args, reset=9, retrigger=0, hang="SLOW_FOR_INTERRUPT"):
        self.root = new_run(args.work_dir)
        self.home = self.root / "codex-home"
        self.work = self.root / "工作目录 with spaces"
        self.data = self.root / "daemon-data"
        for directory in (self.home, self.work, self.data):
            directory.mkdir()
        self.request_log = self.root / "requests.jsonl"
        self.mock = MockState(argparse.Namespace(reset_delay_seconds=reset, retrigger_delay_seconds=retrigger,
            quota_mode="weekly", skip_initial_success=False, hang_marker=hang, log_file=str(self.request_log)))
        self.server = ThreadingHTTPServer(("127.0.0.1", 0), make_handler(self.mock))
        self.env = isolated_env(self.home, self.data, self.server.server_port)
        self.official = str(Path(args.codex_exe).resolve())
        self.binary = str(Path(args.exe).resolve())
        self.checks = []
        self.procs = []
        self.clients = []

    def __enter__(self):
        threading.Thread(target=self.server.serve_forever, daemon=True).start()
        return self

    def __exit__(self, *exc):
        for p in self.procs:
            if p.poll() is None:
                p.terminate()
                p.wait(10)
        for r in self.clients:
            if r.proc.poll() is None:
                r.close()
        self.server.shutdown()
        self.server.server_close()
        (self.root / "checks.json").write_text(json.dumps(self.checks, indent=2), encoding="utf8")
        if exc[0] is None:
            print(f"RESULT PASS passes={len(self.checks)} failures=0")

    def check(self, predicate: bool, label: str):
        if not predicate:
            raise AssertionError(label)
        self.checks.append(label)
        print("PASS", label, flush=True)

    def connect(self):
        r = OfficialRpc(self.official, self.home, self.work, self.env, self.root / f"server-{len(self.clients)}.log")
        self.clients.append(r)
        r.initialize()
        return r

    def events(self):
        with self.mock.lock:
            return [json.loads(line) for line in self.request_log.read_text(encoding="utf8").splitlines()]

    def calls(self):
        return [e for e in self.events() if e.get("kind") == "responses"]

    def daemon(self, seconds, *extra, directory=None):
        p = subprocess.Popen([self.binary, "--headless", "--isolated-test", "--codex-path", self.official,
                              "--codex-home", str(self.home), "--data-dir", str(directory or self.data),
                              "--exit-after-seconds", str(seconds), *extra], env=self.env)
        self.procs.append(p)
        return p

    def queue(self):
        return {i["ThreadId"]: i for i in (read_json(self.data / "state.json") or {}).get("Items", [])}
