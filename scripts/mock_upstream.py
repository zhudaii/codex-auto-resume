#!/usr/bin/env python3
"""Local, synthetically-authenticated mock of the ChatGPT Codex upstream.

Integration tests only. No real OpenAI credentials or network egress are used.
The mock emulates:
  * GET /backend-api/wham/usage -> ordinary_usage_allowed flips only after the reset instant.
  * POST .../responses -> first model call succeeds, the next call before reset returns
    HTTP 429 usage_limit_reached, and calls after reset succeed with the final text.
"""
from __future__ import annotations

import argparse
import json
import re
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from typing import Any


class MockState:
    def __init__(self, args: argparse.Namespace) -> None:
        self.lock = threading.Lock()
        self.started_at = time.time()
        self.reset_at = int(self.started_at + args.reset_delay_seconds)
        self.exhausted_until = float(self.reset_at)
        self.retrigger_pending = args.retrigger_delay_seconds > 0
        self.args = args
        self.response_calls = 0
        self.usage_calls = 0
        self.usage_override: dict[str, Any] = {}
        self.log_file = Path(args.log_file) if args.log_file else None
        if self.log_file:
            self.log_file.parent.mkdir(parents=True, exist_ok=True)
            self.log_file.write_text("", encoding="utf-8")

    def log(self, record: dict[str, Any]) -> None:
        if not self.log_file:
            return
        record = {"ts": round(time.time(), 3), **record}
        with self.lock:
            with self.log_file.open("a", encoding="utf-8") as fh:
                fh.write(json.dumps(record, ensure_ascii=False) + "\n")

    def quota_allowed(self) -> bool:
        return time.time() >= self.exhausted_until


def build_usage_payload(state: MockState) -> dict[str, Any]:
    allowed = state.quota_allowed()
    now = int(time.time())
    current_reset = int(state.exhausted_until)
    mode = state.args.quota_mode
    primary_exhausted = (not allowed) and mode in ("five_hour", "both")
    weekly_exhausted = (not allowed) and mode in ("weekly", "both")
    primary_reset = current_reset if primary_exhausted else now + 5 * 3600
    weekly_reset = current_reset if weekly_exhausted else now + 6 * 86400
    primary_used = 100 if primary_exhausted else (20 if mode == "weekly" else 10)
    secondary_used = 100 if weekly_exhausted else (5 if not weekly_exhausted and mode != "five_hour" else (90 if not allowed else 5))
    payload: dict[str, Any] = {
        "account_id": "account-mock-001",
        "user_id": "user-mock-001",
        "plan_type": "plus",
        "rate_limit": {
            "allowed": allowed,
            "limit_reached": not allowed,
            "primary_window": {
                "used_percent": primary_used,
                "limit_window_seconds": 300 * 60,  # 5 hours
                "reset_after_seconds": max(0, primary_reset - now),
                "reset_at": primary_reset,
            },
            "secondary_window": {
                "used_percent": secondary_used,
                "limit_window_seconds": 10080 * 60,  # weekly
                "reset_after_seconds": max(0, weekly_reset - now),
                "reset_at": weekly_reset,
            },
        },
        # An earned reset credit exists and must never be consumed by the daemon.
        "rate_limit_reset_credits": {"available_count": 1},
        "credits": {"has_credits": False, "unlimited": False, "balance": "0"},
    }
    if not allowed:
        payload["rate_limit_reached_type"] = {"type": "rate_limit_reached"}
    payload.update(state.usage_override)
    return payload


def extract_context(body: dict[str, Any]) -> list[str]:
    """Extract only synthetic test markers / text snippets for assertions."""
    snippets: list[str] = []
    for item in body.get("input", []) if isinstance(body.get("input"), list) else []:
        if not isinstance(item, dict):
            continue
        content = item.get("content")
        role = item.get("role", item.get("type", ""))
        texts: list[str] = []
        if isinstance(content, str):
            texts.append(content)
        elif isinstance(content, list):
            for part in content:
                if isinstance(part, dict) and isinstance(part.get("text"), str):
                    texts.append(part["text"])
        for text in texts:
            if any(marker in text for marker in ("ORIGINAL_CONTEXT_", "CONTINUE_WITH_", "CONTINUED_OK", "QUOTA_FAILURE_PROBE", "usage limit reset", "SLOW_FOR_INTERRUPT")):
                snippets.append(f"{role}:{text[:280]}")
    return snippets[:12]


def make_handler(state: MockState):
    class Handler(BaseHTTPRequestHandler):
        server_version = "CodexAutoResumeMock/1.0"
        protocol_version = "HTTP/1.1"

        def handle(self) -> None:
            try:
                super().handle()
            except (ConnectionAbortedError, ConnectionResetError, BrokenPipeError):
                # The interruption/exit cases intentionally close an in-flight HTTP connection.
                return

        def log_message(self, fmt: str, *args: Any) -> None:
            return

        def _send_json(self, status: int, payload: dict[str, Any], extra_headers: dict[str, str] | None = None) -> None:
            body = json.dumps(payload, ensure_ascii=False).encode("utf-8")
            self.send_response(status)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(body)))
            for k, v in (extra_headers or {}).items():
                self.send_header(k, v)
            self.end_headers()
            self.wfile.write(body)

        def do_GET(self) -> None:  # noqa: N802
            path = self.path.split("?", 1)[0]
            if path.endswith("/responses"):
                # Signal HTTP fallback to the official WebSocket-capable client.
                self._send_json(426, {"error": "use HTTP for this isolated test"})
                return
            if path.endswith("/wham/usage"):
                with state.lock:
                    state.usage_calls += 1
                payload = build_usage_payload(state)
                state.log({"kind": "usage", "path": path, "allowed": payload["rate_limit"]["allowed"],
                           "reset_at": payload["rate_limit"]["primary_window"]["reset_at"],
                           "primary_reset_at": payload["rate_limit"]["primary_window"]["reset_at"],
                           "secondary_reset_at": payload["rate_limit"]["secondary_window"]["reset_at"],
                           "primary_used": payload["rate_limit"]["primary_window"]["used_percent"],
                           "secondary_used": payload["rate_limit"]["secondary_window"]["used_percent"],
                           "reset_credits": payload["rate_limit_reset_credits"]})
                self._send_json(200, payload)
                return
            if path.endswith("/wham/rate-limit-reset-credits"):
                state.log({"kind": "reset_credit_details", "path": path})
                self._send_json(200, {"credits": [], "available_count": 1, "total_earned_count": 1})
                return
            if path.endswith("/wham/accounts/check") or path.endswith("/wham/config/bundle") or path.endswith("/wham/profiles/me"):
                state.log({"kind": "aux_get", "path": path})
                if path.endswith("/wham/accounts/check"):
                    self._send_json(200, {
                        "inventory_complete": True,
                        "accounts": [{
                            "id": "account-mock-001", "account_id": "account-mock-001",
                            "plan_type": "plus", "account_routing_override": "NO_CONSTRAINT",
                            "workspace_backend_origin": "https://chatgpt.com",
                            "name": "Local fixture",
                        }],
                        "account_ordering": ["account-mock-001"],
                        "default_account_id": "account-mock-001",
                    })
                elif path.endswith("/wham/config/bundle"):
                    self._send_json(404, {"error": "not found in mock"})
                else:
                    self._send_json(404, {"error": "not found in mock"})
                return
            state.log({"kind": "unhandled_get", "path": path})
            self._send_json(404, {"error": "not found in mock"})

        def do_POST(self) -> None:  # noqa: N802
            path = self.path.split("?", 1)[0]
            length = int(self.headers.get("Content-Length", "0") or 0)
            raw = self.rfile.read(length) if length > 0 else b""
            if path.endswith("/rate-limit-reset-credits/consume"):
                state.log({"kind": "FORBIDDEN_CREDIT_CONSUME", "path": path})
                self._send_json(403, {"error": "mock test requires that reset credits are never consumed"})
                return
            if not path.endswith("/responses"):
                state.log({"kind": "unhandled_post", "path": path})
                self._send_json(404, {"error": "not found in mock"})
                return
            try:
                body = json.loads(raw.decode("utf-8"))
            except Exception:
                body = {}
            with state.lock:
                state.response_calls += 1
                call = state.response_calls
            allowed = state.quota_allowed()
            context = extract_context(body if isinstance(body, dict) else {})
            # Classify only the newest user message, not markers retained in older context.
            last_user = next((x for x in reversed(context) if x.startswith("user:")), "")
            is_probe_turn = "QUOTA_FAILURE_PROBE" in last_user
            is_continuation = "usage limit reset" in last_user
            entry = {
                "kind": "responses",
                "call": call,
                "path": path,
                "model": body.get("model") if isinstance(body, dict) else None,
                "tools": [t.get("name") for t in body.get("tools", []) if isinstance(t, dict)],
                "quota_allowed": allowed,
                "context": context,
            }
            if state.args.hang_marker and state.args.hang_marker in last_user:
                entry.update(status="hanging_for_user_interrupt", answer=None)
                state.log(entry)
                # Deliberately keep the model turn active so the test can issue turn/interrupt.
                time.sleep(60)
                return
            def reject_as_quota(reset_epoch: int) -> None:
                nonlocal entry
                retry_after = max(1, reset_epoch - int(time.time()))
                header_mode = state.args.quota_mode
                primary_pct = "100" if header_mode in ("five_hour", "both") else "20"
                secondary_pct = "100" if header_mode in ("weekly", "both") else "5"
                primary_reset_hdr = reset_epoch if header_mode in ("five_hour", "both") else int(time.time()) + 18000
                secondary_reset_hdr = reset_epoch if header_mode in ("weekly", "both") else int(time.time()) + 604800
                entry.update(status=429, error="usage_limit_reached", reset_at=reset_epoch)
                state.log(entry)
                self._send_json(
                    429,
                    {"error": {
                        "type": "usage_limit_reached",
                        "message": "You've hit your usage limit. Try again after the mock reset.",
                        "plan_type": "plus",
                        "resets_at": reset_epoch,
                        "resets_in_seconds": retry_after,
                    }},
                    {
                        "x-codex-primary-used-percent": primary_pct,
                        "x-codex-primary-window-minutes": "300",
                        "x-codex-primary-reset-at": str(primary_reset_hdr),
                        "x-codex-secondary-used-percent": secondary_pct,
                        "x-codex-secondary-window-minutes": "10080",
                        "x-codex-secondary-reset-at": str(secondary_reset_hdr),
                        "x-codex-rate-limit-reached-type": "rate_limit_reached",
                    },
                )

            if not allowed and (is_probe_turn or is_continuation):
                reject_as_quota(int(state.exhausted_until))
                return
            if is_continuation and not is_probe_turn and state.retrigger_pending and allowed:
                # Simulate quota being consumed again between the usage poll and this retry.
                with state.lock:
                    state.retrigger_pending = False
                    state.exhausted_until = float(int(time.time()) + state.args.retrigger_delay_seconds)
                    new_reset = int(state.exhausted_until)
                entry["retriggered"] = True
                reject_as_quota(new_reset)
                return
            if (not is_probe_turn) and (not is_continuation) and (not state.args.skip_initial_success):
                text = "FIRST_TURN_OK ORIGINAL_CONTEXT_4242: analyzed the task and prepared a partial draft."
            else:
                saw_original = any("ORIGINAL_CONTEXT_4242" in x for x in context)
                saw_continuation = is_continuation
                text = ("CONTINUED_OK ORIGINAL_CONTEXT_4242 PRESERVED" if saw_original else "CONTINUED_CONTEXT_MISSING")
                if not saw_continuation:
                    text += " BUT_CONTINUATION_PROMPT_MISSING"
            approval = is_continuation and any("ASK_APPROVAL" in s for s in context)
            entry.update(status=200, answer="ASK_APPROVAL" if approval else text)
            state.log(entry)
            events = [
                {"type": "response.created", "response": {"id": f"resp_mock_{call}"}},
                {
                    "type": "response.output_item.done",
                    "item": {
                        "id": f"msg_mock_{call}",
                        "type": "message",
                        "role": "assistant",
                        "status": "completed",
                        "content": [{"type": "output_text", "text": text}],
                    },
                },
                {
                    "type": "response.completed",
                    "response": {
                        "id": f"resp_mock_{call}",
                        "usage": {
                            "input_tokens": 50,
                            "input_tokens_details": {"cached_tokens": 0},
                            "output_tokens": 12,
                            "output_tokens_details": {"reasoning_tokens": 0},
                            "total_tokens": 62,
                        },
                    },
                },
            ]
            if approval:
                events[1]["item"] = {
                    "id": f"fc_mock_{call}", "call_id": f"call_{call}", "type": "function_call",
                    "name": "exec_command", "status": "completed",
                    "arguments": json.dumps({"cmd": "Write-Output 'APPROVAL_MUST_NOT_RUN'",
                                              "sandbox_permissions": "require_escalated",
                                              "justification": "Isolated approval regression test"}),
                }
            payload = "".join(f"event: {ev['type']}\ndata: {json.dumps(ev, ensure_ascii=False)}\n\n" for ev in events).encode("utf-8")
            self.send_response(200)
            self.send_header("Content-Type", "text/event-stream")
            self.send_header("Cache-Control", "no-cache")
            self.send_header("Content-Length", str(len(payload)))
            self.end_headers()
            self.wfile.write(payload)

    return Handler


def main() -> None:
    parser = argparse.ArgumentParser(description="Synthetic local Codex upstream for integration tests")
    parser.add_argument("--port", type=int, default=0)
    parser.add_argument("--port-file", default="")
    parser.add_argument("--log-file", default="")
    parser.add_argument("--reset-delay-seconds", type=float, default=9.0)
    parser.add_argument("--retrigger-delay-seconds", type=float, default=0.0,
                        help="after the first reset, reject the first continuation once more and exhaust quota for this many seconds")
    parser.add_argument("--quota-mode", choices=("five_hour", "weekly", "both"), default="five_hour",
                        help="which official quota window(s) the exhausted snapshot reports")
    parser.add_argument("--skip-initial-success", action="store_true")
    parser.add_argument("--hang-marker", default="", help="keep a turn open when the newest user prompt contains this marker")
    parser.add_argument("--ready-file", default="")
    args = parser.parse_args()
    state = MockState(args)
    server = ThreadingHTTPServer(("127.0.0.1", args.port), make_handler(state))
    port = server.server_address[1]
    if args.port_file:
        Path(args.port_file).write_text(str(port), encoding="utf-8")
    if args.ready_file:
        Path(args.ready_file).write_text(json.dumps({
            "port": port, "reset_at": state.reset_at, "pid": __import__("os").getpid(),
        }), encoding="utf-8")
    try:
        server.serve_forever(poll_interval=0.2)
    except KeyboardInterrupt:
        pass
    finally:
        server.server_close()


if __name__ == "__main__":
    main()
