#!/usr/bin/env python3
"""BrimDeck Codex collector. Python 3.10+, standard library, loopback HTTP only.

The collector reads Codex metadata/transcripts, but serves only session identity,
title, working directory, state and sanitized quota numbers. Authentication never
leaves this machine except in the request to OpenAI's own account endpoint.
"""
from __future__ import annotations

import argparse
import contextlib
import datetime as dt
import ipaddress
import json
import math
import os
from pathlib import Path
import re
import shlex
import shutil
import sqlite3
import subprocess
import sys
import tempfile
import threading
import time
from http.client import HTTPException, HTTPSConnection
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.error import HTTPError
from urllib.parse import parse_qs, urlsplit
from urllib.request import Request, build_opener, HTTPRedirectHandler

UTC = dt.timezone.utc
ACTIVE = {"running", "finishing", "waiting_approval", "waiting_input"}
EVENTS = {"task_started": "running", "turn_started": "running",
          "task_complete": "completed", "turn_complete": "completed",
          "task_completed": "completed", "turn_completed": "completed",
          "turn_aborted": "interrupted", "task_failed": "failed", "turn_failed": "failed"}
HOOKS = {"SessionStart": "idle", "UserPromptSubmit": "running", "PreToolUse": "running",
         "PostToolUse": "running", "PreModelRequest": "running", "PermissionRequest": "waiting_approval",
         "Stop": "finishing", "Interrupt": "interrupted", "SessionEnd": "closed"}


def stamp(value=None):
    return dt.datetime.fromtimestamp(value if value is not None else time.time(), UTC).isoformat()


def seconds(value):
    try:
        if isinstance(value, (int, float)):
            result = float(value)
        else:
            result = dt.datetime.fromisoformat(value.replace("Z", "+00:00")).timestamp()
        return result if math.isfinite(result) else 0.0
    except (ValueError, TypeError, AttributeError):
        return 0.0


def codex_home():
    return Path(os.environ.get("CODEX_HOME", str(Path.home() / ".codex"))).expanduser().resolve()


def state_home():
    return Path(os.environ.get("BRIMDECK_STATE_HOME", str(Path.home() / ".local/state/brimdeck-codex"))).expanduser()


def event_db(folder):
    folder.mkdir(parents=True, exist_ok=True, mode=0o700)
    connection = sqlite3.connect(folder / "events.sqlite", timeout=0.2)
    connection.execute("CREATE TABLE IF NOT EXISTS states (id TEXT PRIMARY KEY, state TEXT, updated REAL, cwd TEXT, pid INTEGER, start TEXT)")
    connection.execute("CREATE TABLE IF NOT EXISTS runs (id TEXT PRIMARY KEY, started REAL)")
    return connection


def process_start(pid):
    try:
        # comm may contain spaces or parentheses. Field 22 follows the final ')'.
        fields = Path(f"/proc/{pid}/stat").read_text().rsplit(")", 1)[1].split()
        return fields[19] if fields[0] not in ("Z", "X") else ""
    except (OSError, IndexError):
        return ""


def codex_parent():
    pid = os.getppid()
    for _ in range(12):
        try:
            name = Path(f"/proc/{pid}/comm").read_text().strip().lower()
            if "codex" in name:
                return pid, process_start(pid)
            status = Path(f"/proc/{pid}/status").read_text()
            pid = int(re.search(r"^PPid:\s+(\d+)", status, re.M).group(1))
            if pid <= 1:
                break
        except (OSError, AttributeError, ValueError):
            break
    return 0, ""


def record_hook(payload, folder, owner=None):
    sid, event = payload.get("session_id"), payload.get("hook_event_name")
    if not isinstance(sid, str) or not sid or len(sid) > 256 or event not in HOOKS:
        return
    state = HOOKS[event]
    if event == "PreToolUse" and tool_leaf(payload.get("tool_name", "")) in ("request_user_input", "request_user_input_async"):
        state = "waiting_input"
    pid, start = owner if owner is not None else codex_parent()
    with contextlib.closing(event_db(folder)) as connection, connection:
        previous = connection.execute("SELECT started FROM runs WHERE id=?", (sid,)).fetchone()
        prior_state = connection.execute("SELECT state FROM states WHERE id=?", (sid,)).fetchone()
        began = previous[0] if previous else 0
        if event == "UserPromptSubmit" and (not began or not prior_state or prior_state[0] not in ("running", "waiting_input", "waiting_approval")):
            began = time.time()
        elif event in ("SessionStart", "SessionEnd", "Interrupt"):
            began = 0
        connection.execute("INSERT OR REPLACE INTO runs VALUES (?,?)", (sid, began))
        connection.execute("INSERT OR REPLACE INTO states VALUES (?,?,?,?,?,?)",
                           (sid, state, time.time(), str(payload.get("cwd", ""))[:4096], pid, start))


class NoRedirect(HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


class QuotaSignInError(ValueError):
    pass


class QuotaProxyError(OSError):
    pass


def validate_quota_proxy(host, port):
    if not isinstance(port, int) or isinstance(port, bool) or not 1 <= port <= 65535 or "%" in host:
        raise ValueError("Invalid quota proxy address or port")
    return str(ipaddress.ip_address(host)), port


def read_quota_proxy(path):
    if path is None:
        return None
    try:
        with path.open() as stream:
            return validate_quota_proxy(*json.loads(stream.read(1024)))
    except (OSError, ValueError, TypeError):
        return None


def set_quota_proxy(path, proxy):
    if proxy is None:
        path.unlink(missing_ok=True)
        return
    with tempfile.NamedTemporaryFile(mode="w", dir=path.parent, delete=False) as stream:
        temporary = Path(stream.name)
        try:
            json.dump(proxy, stream)
            stream.close()
            temporary.replace(path)
        finally:
            temporary.unlink(missing_ok=True)


def read_quota_response(headers, proxy):
    host = "chatgpt.com"
    route = "/backend-api/wham/usage"
    url = f"https://{host}{route}"
    if proxy is None:
        with build_opener(NoRedirect).open(Request(url, headers=headers), timeout=4) as response:
            return response.read(1_000_001)
    # The explicit HTTP proxy uses CONNECT. TLS is validated for chatgpt.com inside the tunnel.
    connection = HTTPSConnection(*proxy, timeout=4)
    connection.set_tunnel(host, 443)
    try:
        try:
            connection.connect()
        except (OSError, HTTPException) as error:
            raise QuotaProxyError("Could not reach chatgpt.com through the configured HTTP proxy") from error
        connection.request("GET", route, headers=headers)
        with connection.getresponse() as response:
            if response.status != 200:
                raise HTTPError(url, response.status, "", response.headers, None)
            return response.read(1_000_001)
    finally:
        connection.close()


def load_network_environment(path):
    # Some older systemd releases do not support quoted EnvironmentFile paths.
    # Read only our own proxy settings; never evaluate shell code from this file.
    allowed = {"HTTPS_PROXY", "HTTP_PROXY", "ALL_PROXY", "NO_PROXY", "https_proxy", "http_proxy", "all_proxy", "no_proxy"}
    try:
        for line in path.read_text().splitlines():
            key, sep, value = line.partition("=")
            if sep and key in allowed:
                decoded = json.loads(value)
                if isinstance(decoded, str):
                    os.environ.setdefault(key, decoded)
    except (OSError, ValueError):
        pass


def event_state(event):
    payload = event.get("payload") or {}
    if not isinstance(payload, dict):
        return None
    kind, outer = payload.get("type"), event.get("type")
    if outer == "event_msg":
        if kind in EVENTS:
            return EVENTS[kind]
        if kind in ("user_message", "agent_reasoning", "agent_reasoning_raw_content", "exec_command_begin", "mcp_tool_call_begin", "web_search_begin"):
            return "running"
        if kind in ("item_started", "item_completed"):
            item = payload.get("item") or {}
            if isinstance(item, dict):
                if item.get("type") == "AgentMessage" and item.get("phase") == "final_answer":
                    return "completed"
                if item.get("type") in ("UserMessage", "Reasoning", "CommandExecution", "FileChange", "McpToolCall", "WebSearch", "ImageView"):
                    return "running"
    elif outer == "response_item":
        if kind == "message":
            if payload.get("role") == "assistant" and payload.get("phase") == "final_answer":
                return "completed"
            if payload.get("role") in ("user", "assistant"):
                return "running"
        if kind in ("function_call", "custom_tool_call"):
            if tool_leaf(payload.get("name", "")) in ("request_user_input", "request_user_input_async"):
                return "waiting_input"
            return "running"
        if kind in ("reasoning", "function_call_output", "custom_tool_call_output", "local_shell_call"):
            return "running"
    elif outer == "turn_context":
        return "running"
    return None


def tool_leaf(name):
    return re.split(r"__|[./]", str(name))[-1]


def question_event(pending, event):
    """Track only question call IDs and item numbers, never question/answer text."""
    payload = event.get("payload") or {}
    if not isinstance(payload, dict):
        return
    outer, kind = event.get("type"), payload.get("type")
    if outer == "event_msg" and kind in ("task_complete", "turn_complete", "task_completed", "turn_completed", "turn_aborted", "task_failed", "turn_failed"):
        pending.clear()
    if outer != "response_item":
        return
    call_id = payload.get("call_id")
    if kind in ("function_call", "custom_tool_call") and tool_leaf(payload.get("name", "")) in ("request_user_input", "request_user_input_async"):
        if not isinstance(call_id, str) or len(call_id) > 256 or len(pending) >= 512:
            return
        try:
            args = payload.get("arguments", payload.get("input", {}))
            args = json.loads(args) if isinstance(args, str) else args
            count = len(args.get("questions", [])) if isinstance(args, dict) else 1
        except (ValueError, TypeError):
            count = 1
        pending[call_id] = set(range(min(32, max(1, count))))
    elif kind in ("function_call_output", "custom_tool_call_output") and call_id in pending:
        try:
            output = payload.get("output", {})
            output = json.loads(output) if isinstance(output, str) else output
            # Async tool acceptance means the question was displayed, not answered.
            if isinstance(output, dict) and (output.get("accepted") is False or output.get("isError") is True or "answers" in output):
                pending.pop(call_id, None)
        except (ValueError, TypeError):
            pass
    elif kind == "message" and payload.get("role") == "user":
        for item in payload.get("content", []):
            text = item.get("text", "") if isinstance(item, dict) else ""
            match = re.search(r"<send_user_message_question_reply>\s*(.*?)\s*</send_user_message_question_reply>", text, re.S)
            if not match:
                continue
            try:
                replies = json.loads(match.group(1))
                for reply in replies if isinstance(replies, list) else []:
                    key = reply.get("questionItemId") if isinstance(reply, dict) else None
                    key = json.loads(key) if isinstance(key, str) else key
                    if isinstance(key, list) and len(key) >= 3 and isinstance(key[1], str) and isinstance(key[2], int):
                        if key[1] in pending:
                            pending[key[1]].discard(key[2])
                            if not pending[key[1]]:
                                pending.pop(key[1])
            except (ValueError, TypeError):
                continue
    elif kind == "message" and payload.get("role") == "assistant" and payload.get("phase") == "final_answer":
        pending.clear()


def run_start_event(started, event):
    payload = event.get("payload") or {}
    if not isinstance(payload, dict):
        return started
    outer, kind = event.get("type"), payload.get("type")
    if outer == "event_msg":
        if kind in ("task_started", "turn_started"):
            # A resumed question, steering message or duplicate start is still the
            # same unfinished execution. Only an explicit end clears its origin.
            return started or seconds(event.get("timestamp"))
        if kind in ("task_complete", "turn_complete", "task_completed", "turn_completed", "turn_aborted", "task_failed", "turn_failed"):
            return 0
        if kind in ("item_started", "item_completed"):
            item = payload.get("item") or {}
            if isinstance(item, dict) and item.get("type") == "AgentMessage" and item.get("phase") == "final_answer":
                return 0
        if kind == "user_message" and not started and "send_user_message_question_reply" not in str(payload.get("message", "")):
            return seconds(event.get("timestamp"))
    elif outer == "response_item" and kind == "message":
        if payload.get("role") == "assistant" and payload.get("phase") == "final_answer":
            return 0
        if payload.get("role") == "user" and not started:
            text = "".join(item.get("text", "") for item in payload.get("content", []) if isinstance(item, dict))
            if "send_user_message_question_reply" not in text:
                return seconds(event.get("timestamp"))
    return started


def controls_before(path, offset):
    # A question may predate the regular tail, even after a collector restart.
    # Scan control records once, without decoding unrelated conversation text.
    pending, started = {}, 0
    with path.open("rb") as stream:
        while stream.tell() < offset:
            line = stream.readline(256 * 1024)
            if not line:
                break
            if not line.endswith(b"\n"):
                while line and not line.endswith(b"\n"):
                    line = stream.readline(256 * 1024)
                continue
            if not any(marker in line for marker in (b"request_user_input", b"send_user_message_question_reply", b"task_started", b"turn_started", b"user_message", b'"role"', b"task_complete", b"turn_complete", b"turn_aborted", b"task_failed", b"turn_failed", b"final_answer")) and not (
                    pending and (b"function_call_output" in line or b"custom_tool_call_output" in line)):
                continue
            try:
                event = json.loads(line)
                question_event(pending, event)
                started = run_start_event(started, event)
            except (ValueError, TypeError, AttributeError):
                continue
    return pending, started


class Collector:
    def __init__(self, home, folder, quota_proxy_file=None):
        self.home, self.folder = home.resolve(), folder
        self.lock, self.quota_lock = threading.RLock(), threading.Lock()
        self.catalog_cache, self.catalog_time, self.log_cache = {}, 0.0, {}
        self.discussion_cache = {}
        self.quota, self.quota_due, self.quota_busy = None, 0.0, False
        self.quota_proxy_file, self.quota_proxy = quota_proxy_file, None
        self.gpu_lock = threading.Lock()
        self.gpu, self.gpu_due, self.gpu_busy = None, 0.0, False

    @staticmethod
    def query_gpu_inventory():
        executable = shutil.which("nvidia-smi")
        if not executable:
            return dict(available=False, devices=[], error="not_found", fetchedAt=stamp())
        try:
            result = subprocess.run([executable, "--query-gpu=name", "--format=csv,noheader"],
                                    stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True, timeout=2, check=True)
            if len(result.stdout) > 65536:
                raise ValueError("Oversized GPU inventory")
            counts = {}
            for line in result.stdout.splitlines()[:512]:
                model = line.strip()
                if not model or len(model) > 200 or any(ord(c) < 32 for c in model):
                    continue
                counts[model] = counts.get(model, 0) + 1
            return dict(available=True, devices=[dict(model=model, count=count) for model, count in sorted(counts.items())],
                        error="", fetchedAt=stamp())
        except (OSError, subprocess.SubprocessError, ValueError, UnicodeError):
            return dict(available=False, devices=[], error="query_failed", fetchedAt=stamp())

    def _refresh_gpu_inventory(self):
        try:
            result = self.query_gpu_inventory()
        except Exception:
            result = dict(available=False, devices=[], error="query_failed", fetchedAt=stamp())
        with self.gpu_lock:
            self.gpu = result
            self.gpu_due = time.monotonic() + (300 if result["available"] else 60)
            self.gpu_busy = False

    def gpu_inventory(self):
        # One short-lived background query per five minutes; never block state,
        # quota or question reminders on a GPU driver process.
        with self.gpu_lock:
            if not self.gpu_busy and time.monotonic() >= self.gpu_due:
                self.gpu_busy = True
                threading.Thread(target=self._refresh_gpu_inventory, daemon=True, name="brimdeck-gpu").start()
            return self.gpu or dict(available=False, devices=[], error="loading", fetchedAt=None)

    def safe_rollout(self, path):
        try:
            path = Path(path).resolve()
            if any(path.is_relative_to(self.home / name) for name in ("sessions", "archived_sessions")) and path.suffix == ".jsonl":
                return path
        except (OSError, ValueError):
            pass
        return None

    def catalog(self, force=False):
        with self.lock:
            if not force and time.monotonic() - self.catalog_time < 30:
                return self.catalog_cache
            found = {}
            previous = {r["path"]: r for r in self.catalog_cache.values()}
            # Codex's index provides names without reading chat content. Fall back
            # to rollout headers if this optional, version-dependent index changes.
            for database in sorted(self.home.glob("state_*.sqlite"), reverse=True):
                try:
                    with contextlib.closing(sqlite3.connect(database.as_uri() + "?mode=ro", uri=True, timeout=0.1)) as db:
                        db.row_factory = sqlite3.Row
                        columns = {r[1] for r in db.execute("PRAGMA table_info(threads)")}
                        wanted = [c for c in ("id", "rollout_path", "cwd", "title", "updated_at", "updated_at_ms", "recency_at", "recency_at_ms", "archived") if c in columns]
                        if not {"id", "rollout_path"}.issubset(columns):
                            continue
                        for record in db.execute("SELECT " + ",".join(wanted) + " FROM threads"):
                            row = dict(record)
                            path = self.safe_rollout(row.get("rollout_path", ""))
                            if path is None:
                                continue
                            sid = str(row["id"])
                            found[sid] = {"id": sid, "title": str(row.get("title") or "")[:200],
                                          "cwd": str(row.get("cwd") or ""), "path": path,
                                          "archived": bool(row.get("archived", False)), "updated": seconds(row.get("updated_at")),
                                          "discussed": seconds(row.get("recency_at_ms")) / 1000 or seconds(row.get("recency_at"))
                                          or self.discussion_time(path) or seconds(row.get("updated_at_ms")) / 1000 or seconds(row.get("updated_at"))}
                    break
                except (sqlite3.Error, OSError):
                    continue
            # Also include sessions not indexed yet, including existing old chats.
            known_paths = {r["path"] for r in found.values()}
            for name in ("sessions", "archived_sessions"):
                for filename in (self.home / name).rglob("*.jsonl"):
                    path = self.safe_rollout(filename)
                    if path is None or path in known_paths:
                        continue
                    try:
                        if path in previous:
                            found[previous[path]["id"]] = {**previous[path], "updated": path.stat().st_mtime,
                                "discussed": self.discussion_time(path) or previous[path].get("discussed", 0)}
                            continue
                        with path.open("rb") as stream:
                            first = json.loads(stream.readline(64 * 1024))
                        meta = first.get("payload", {})
                        if first.get("type") != "session_meta" or not isinstance(meta.get("id"), str):
                            continue
                        sid = meta["id"]
                        found[sid] = {"id": sid, "title": "", "cwd": str(meta.get("cwd", "")), "path": path,
                                      "archived": name == "archived_sessions", "updated": path.stat().st_mtime,
                                      "discussed": self.discussion_time(path) or seconds(first.get("timestamp"))}
                    except (OSError, ValueError, TypeError, AttributeError):
                        continue
            try:
                with (self.home / "session_index.jsonl").open() as stream:
                    for line in stream:
                        try:
                            row = json.loads(line)
                            if row.get("id") in found and isinstance(row.get("thread_name"), str):
                                found[row["id"]]["title"] = row["thread_name"][:200]
                        except (ValueError, AttributeError, TypeError):
                            continue
            except OSError:
                pass
            for row in found.values():
                row["title"] = row["title"].strip() or (Path(row["cwd"]).name or "Codex") + " · " + row["id"][:8]
            self.catalog_cache, self.catalog_time = found, time.monotonic()
            self.log_cache = {k: v for k, v in self.log_cache.items() if k in found}
            paths = {row["path"] for row in found.values()}
            self.discussion_cache = {k: v for k, v in self.discussion_cache.items() if k in paths}
            return found

    def discussion_time(self, path):
        # Older indexes lack a conversation-recency field. Inspect a bounded tail
        # only when its file changes; never use polling or rename time as activity.
        try:
            stat = path.stat()
            signature = (stat.st_ino, stat.st_size, stat.st_mtime_ns)
            cached = self.discussion_cache.get(path)
            if cached and cached[0] == signature:
                return cached[1]
            latest = cached[1] if cached and cached[0][0] == stat.st_ino and stat.st_size >= cached[0][1] else 0
            with path.open('rb') as stream:
                start = max(0, stat.st_size - 64 * 1024)
                stream.seek(start)
                if start:
                    stream.readline(64 * 1024)
                for _ in range(1024):
                    line = stream.readline(64 * 1024)
                    if not line:
                        break
                    if not line.endswith(b'\n'):
                        continue
                    try:
                        event = json.loads(line); payload = event.get('payload') or {}
                        if not isinstance(payload, dict):
                            continue
                        message = event.get('type') == 'response_item' and payload.get('type') == 'message' and payload.get('role') in ('user', 'assistant')
                        message = message or event.get('type') == 'event_msg' and payload.get('type') in ('user_message', 'agent_message', 'task_complete', 'turn_complete')
                        if message:
                            latest = max(latest, seconds(event.get('timestamp')))
                    except (ValueError, TypeError, AttributeError):
                        continue
            self.discussion_cache[path] = (signature, latest)
            return latest
        except OSError:
            return 0

    def hook_states(self):
        try:
            path = (self.folder / "events.sqlite").resolve()
            if not path.exists():
                return {}
            with contextlib.closing(sqlite3.connect(path.as_uri() + "?mode=ro", uri=True, timeout=0.1)) as db:
                try:
                    rows = list(db.execute("SELECT states.*, COALESCE(runs.started,0) FROM states LEFT JOIN runs ON states.id=runs.id"))
                except sqlite3.Error:
                    rows = [(*row, 0) for row in db.execute("SELECT * FROM states")]
                return {r[0]: dict(state=r[1], updated=r[2], cwd=r[3], pid=r[4], start=r[5], turn_started=r[6]) for r in rows}
        except (sqlite3.Error, OSError):
            return {}

    def log_state(self, row, tail_bytes=512 * 1024):
        path, sid = row["path"], row["id"]
        try:
            stat = path.stat()
            cached = self.log_cache.get(sid)
            signature = (stat.st_ino, stat.st_mtime_ns, stat.st_size)
            if cached and cached[0] == signature:
                return cached[1]
            growing = cached and cached[0][0] == stat.st_ino and stat.st_size >= cached[0][2]
            state = cached[1].copy() if growing else dict(state="unknown", updated=0, source="history")
            if growing:
                pending = {key: set(items) for key, items in state.get("pending", {}).items()}
                started = state.get("started", 0)
            else:
                pending, started = controls_before(path, max(0, stat.st_size - tail_bytes))
            # Tail only selected sessions. File timestamps never determine state.
            with path.open("rb") as stream:
                offset = cached[2] if growing else max(0, stat.st_size - tail_bytes)
                stream.seek(offset)
                if offset and not growing:
                    fragment = stream.readline(256 * 1024)
                    while fragment and not fragment.endswith(b"\n"):
                        fragment = stream.readline(256 * 1024)
                position = stream.tell()
                while True:
                    start = stream.tell()
                    line = stream.readline(256 * 1024)
                    if not line:
                        break
                    if not line.endswith(b"\n"):
                        # Keep a partial final event for the next read. Skip a
                        # huge complete line in bounded chunks without parsing it.
                        if len(line) == 256 * 1024:
                            while line and not line.endswith(b"\n"):
                                line = stream.readline(256 * 1024)
                            position = stream.tell() if line else start
                        continue
                    position = stream.tell()
                    try:
                        event = json.loads(line)
                        payload = event.get("payload", {})
                        question_event(pending, event)
                        started = run_start_event(started, event)
                        detected = event_state(event)
                        if detected:
                            state = dict(state=detected, updated=seconds(event.get("timestamp")), source="event")
                    except (ValueError, AttributeError, TypeError):
                        continue
            # A long tool result can hide the turn's start beyond the usual tail.
            # Expand only on the first read; subsequent polls remain incremental.
            if not growing and state["state"] == "unknown" and offset and tail_bytes < 8 * 1024 * 1024:
                return self.log_state(row, tail_bytes * 4)
            state["pending"] = pending
            state["started"] = started
            self.log_cache[sid] = (signature, state, position)
            return state
        except OSError:
            return dict(state="unknown", updated=0, source="unavailable")

    def live_rollouts(self):
        # Older CLI versions may not have hooks. Open rollout descriptors give a
        # conservative liveness check, never infer 'paused' from a silent log.
        live = set()
        for entry in Path("/proc").iterdir():
            if not entry.name.isdigit():
                continue
            try:
                if entry.stat().st_uid != os.getuid() or "codex" not in (entry / "comm").read_text().lower():
                    continue
                for fd in (entry / "fd").iterdir():
                    try:
                        target = Path(os.readlink(fd))
                        if target.suffix == ".jsonl":
                            live.add(target)
                    except OSError:
                        pass
            except OSError:
                continue
        return live

    def sessions(self, ids=None):
        with self.lock:
            catalog, hooks = self.catalog(), self.hook_states()
            rows = list(catalog.values()) if ids is None else [catalog[sid] for sid in ids if sid in catalog]
            live = self.live_rollouts() if ids else set()
            result = []
            for row in rows:
                log = self.log_state(row) if ids is not None else dict(state="unknown", updated=0, source="history")
                state = log.copy()
                hook = hooks.get(row["id"])
                if hook and hook["updated"] > state["updated"] and not (hook["state"] == "finishing" and state["state"] == "completed"):
                    state = dict(state=hook["state"], updated=hook["updated"], source="hook")
                if state["state"] in ("interrupted", "failed", "closed", "idle"):
                    log.get("pending", {}).clear()
                if log.get("pending") and state["state"] not in ("interrupted", "failed", "closed"):
                    state = dict(state="waiting_input", updated=state["updated"], source="question")
                if state["state"] in ACTIVE:
                    alive = hook and hook["pid"] and hook["start"] and process_start(hook["pid"]) == hook["start"]
                    if not alive and row["path"] not in live:
                        state = dict(state="inactive", updated=state["updated"], source="process-unavailable")
                began = log.get("started", 0)
                if not began and hook:
                    candidate = hook.get("turn_started", 0)
                    # Never recycle a previous hook run after a newer explicit
                    # completion. Wait for a current log start instead of jumping.
                    if log["state"] not in ("completed", "failed", "interrupted", "closed") or candidate > log["updated"]:
                        began = candidate
                result.append({"id": row["id"], "title": row["title"], "cwd": row["cwd"],
                               "archived": row["archived"], "state": state["state"], "source": state["source"],
                               "lastDiscussedAt": stamp(row["discussed"]) if row.get("discussed") else None,
                               "runStartedAt": stamp(began) if began and state["state"] in ACTIVE else None,
                               "updatedAt": stamp(state["updated"] or row["updated"]) if state["updated"] or row["updated"] else None})
            return sorted(result, key=lambda r: r["updatedAt"] or "", reverse=True)

    def quota_reading(self):
        # An HTTPS timeout must not delay session state or notifications.
        with self.quota_lock:
            proxy = read_quota_proxy(self.quota_proxy_file)
            if proxy != self.quota_proxy:
                self.quota_proxy = proxy
                self.quota, self.quota_due = None, 0.0
            if not self.quota_busy and time.monotonic() >= self.quota_due:
                self.quota_busy = True
                threading.Thread(target=self._refresh_quota, args=(proxy,), daemon=True, name="sessionmonitor-quota").start()
            return self.quota

    def _refresh_quota(self, proxy=None):
        retry_after = 60
        reading = None
        error = "Quota unavailable: check Linux Codex ChatGPT sign-in and network access."
        try:
            reading = self._query_quota(proxy)
        except HTTPError as response:
            if response.code == 429:
                retry_after = 120
            error = f"OpenAI HTTP {response.code}; check the Linux Codex sign-in and network access."
        except QuotaProxyError:
            error = "Cannot connect to chatgpt.com through the configured Linux HTTP proxy."
        except (OSError, HTTPException, ValueError, TypeError, AttributeError, OverflowError):
            pass
        finally:
            with self.quota_lock:
                if proxy == self.quota_proxy:
                    self.quota = reading if reading is not None else {**(self.quota or {}), "error": error}
                    self.quota_due = time.monotonic() + retry_after
                self.quota_busy = False

    def _query_quota(self, proxy=None):
        try:
            with (self.home / "auth.json").open() as stream:
                auth = json.load(stream)
        except (OSError, ValueError) as error:
            raise QuotaSignInError("No readable Codex sign-in") from error
        tokens = auth.get("tokens") or {}
        token = tokens.get("access_token")
        if not isinstance(token, str) or not token:
            raise QuotaSignInError("No ChatGPT sign-in in auth.json; sign in using Codex on Linux.")
        headers = {"Authorization": "Bearer " + token, "Accept": "application/json", "User-Agent": "SessionMonitor-Remote/1"}
        if tokens.get("account_id"):
            headers["ChatGPT-Account-Id"] = str(tokens["account_id"])
        data = json.loads(read_quota_response(headers, proxy))
        windows = []
        for key in ("primary_window", "secondary_window"):
            window = (data.get("rate_limit") or {}).get(key) or {}
            percent = window.get("used_percent")
            if not isinstance(percent, (int, float)) or isinstance(percent, bool) or not math.isfinite(percent):
                continue
            length = window.get("limit_window_seconds") or 0
            label = f"{length // 86400}d" if length and length % 86400 == 0 else f"{length // 3600}h" if length else key
            reset = seconds(window.get("reset_at"))
            if not reset and window.get("reset_after_seconds") is not None:
                reset = time.time() + float(window["reset_after_seconds"])
            windows.append({"label": label, "usedPercent": max(0, min(100, percent)), "resetAt": stamp(reset) if reset else None})
        if not windows:
            raise ValueError("Account endpoint did not return recognizable quota windows.")
        return {"plan": str(data.get("plan_type") or ""), "windows": windows, "fetchedAt": stamp(), "error": ""}


def handler(collector):
    class Handler(BaseHTTPRequestHandler):
        def do_GET(self):
            if self.headers.get("Host", "").split(":", 1)[0].lower() not in ("127.0.0.1", "localhost"):
                self.reply(403, {"error": "Loopback Host required"})
                return
            parts, now = urlsplit(self.path), stamp()
            query = parse_qs(parts.query, keep_blank_values=True)
            try:
                if parts.path == "/v1/sessions":
                    cursor = max(0, int(query.get("cursor", ["0"])[0]))
                    limit = min(200, max(1, int(query.get("limit", ["200"])[0])))
                    if cursor == 0:
                        collector.catalog(force=True)
                    rows = collector.sessions()
                    end = cursor + limit
                    data = dict(protocolVersion=1, collectedAt=now, sessions=rows[cursor:end],
                                nextCursor=end if end < len(rows) else None)
                elif parts.path == "/v1/snapshot":
                    ids = list(dict.fromkeys(query.get("ids", [""])[0].split(",")))
                    ids = [sid for sid in ids if sid]
                    if len(ids) > 512 or any(len(sid) > 256 for sid in ids):
                        self.reply(400, {"error": "Too many or invalid session ids"})
                        return
                    quota = collector.quota_reading() if query.get("quota", ["1"])[0] != "0" else None
                    data = dict(protocolVersion=1, collectedAt=now, sessions=collector.sessions(ids), quota=quota,
                                gpu=collector.gpu_inventory())
                elif parts.path == "/health":
                    data = dict(service="brimdeck-codex", protocolVersion=1, collectedAt=now, quotaProxy=True)
                else:
                    self.reply(404, {"error": "Unknown route"})
                    return
                if "collectedAt" in data:
                    data["collectedAt"] = stamp()
                self.reply(200, data)
            except (ValueError, TypeError):
                self.reply(400, {"error": "Invalid query"})
            except Exception:
                self.reply(500, {"error": "Collector could not read state"})

        def reply(self, code, data):
            encoded = json.dumps(data, ensure_ascii=False, allow_nan=False).encode()
            self.send_response(code)
            self.send_header("Content-Type", "application/json; charset=utf-8")
            self.send_header("Content-Length", str(len(encoded)))
            self.send_header("Cache-Control", "no-store")
            self.end_headers()
            try:
                self.wfile.write(encoded)
            except (BrokenPipeError, ConnectionResetError):
                pass

        def log_message(self, *_):
            pass  # Paths contain session IDs. Do not put them in HTTP logs.
    return Handler


def install_hooks(home, script, folder=None):
    home.mkdir(parents=True, exist_ok=True)
    path = home / "hooks.json"
    config = json.loads(path.read_text()) if path.exists() else {}
    hooks = config.setdefault("hooks", {})
    observer_args = [str(script.resolve()), "hook", "--state-home", str((folder or state_home()).resolve())]
    command = shlex.join([sys.executable, *observer_args])
    # Each installation is idempotent, preserving unrelated hooks exactly.
    # SSH and a terminal may select different Python interpreters. Preserve the
    # first existing observer (and its trust), removing only duplicate observers
    # with the exact same script, operation and state directory.
    for event in HOOKS:
        groups = hooks.setdefault(event, [])
        found, normalized = False, []
        for group in groups:
            kept = []
            removed = False
            for item in group.get("hooks", []):
                try:
                    args = shlex.split(item.get("command", "")) if item.get("type") == "command" else []
                except ValueError:
                    args = []
                ours = len(args) == 5 and args[1:] == observer_args
                if ours and found:
                    removed = True
                    continue
                if ours:
                    found = True
                kept.append(item)
            if removed:
                if kept:
                    normalized.append({**group, "hooks": kept})
            else:
                normalized.append(group)
        hooks[event] = groups = normalized
        if not found:
            groups.append({"hooks": [{"type": "command", "command": command, "timeout": 1}]})
    if path.exists():
        backup = path.with_name("hooks.json.brimdeck-" + str(time.time_ns()) + ".bak")
        shutil.copy2(path, backup)
    temp = path.with_name("hooks.json.brimdeck.tmp")
    temp.write_text(json.dumps(config, ensure_ascii=False, indent=2) + "\n")
    os.chmod(temp, 0o600)
    temp.replace(path)
    print("Hooks installed. Open /hooks in Codex to review and trust them, then start or resume the sessions to monitor.")


def test_quota(collector, proxy):
    try:
        collector._query_quota(proxy)
        return "ok"
    except QuotaSignInError:
        return "sign-in"
    except QuotaProxyError:
        return "proxy"
    except HTTPError as error:
        return f"http-{error.code}"
    except (OSError, HTTPException, ValueError, TypeError, AttributeError, OverflowError):
        return "unavailable"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("command", choices=["serve", "hook", "install-hooks", "set-quota-proxy", "test-quota"])
    parser.add_argument("--codex-home", type=Path, default=codex_home())
    parser.add_argument("--state-home", type=Path, default=state_home())
    parser.add_argument("--port", type=int, default=8765)
    parser.add_argument("--proxy-ip", default="127.0.0.1")
    parser.add_argument("--proxy-port", type=int)
    args = parser.parse_args()
    agent_dir = Path(__file__).resolve().parent
    quota_proxy_file = agent_dir / "quota-proxy.json"
    if args.command == "hook":
        try:
            record_hook(json.loads(sys.stdin.buffer.read(1_000_000)), args.state_home)
        except Exception:
            pass  # An optional observer never blocks or changes Codex behavior.
        print("{}")
    elif args.command == "install-hooks":
        install_hooks(args.codex_home, Path(__file__), args.state_home)
    elif args.command in ("set-quota-proxy", "test-quota"):
        proxy = validate_quota_proxy(args.proxy_ip, args.proxy_port) if args.proxy_port is not None else None
        if args.command == "set-quota-proxy":
            set_quota_proxy(quota_proxy_file, proxy)
        else:
            load_network_environment(agent_dir / "network.env")
            configured_home = agent_dir / "codex-home"
            home = Path(configured_home.read_text().strip()) if configured_home.is_file() else args.codex_home
            print(test_quota(Collector(home, args.state_home), proxy))
    else:
        load_network_environment(agent_dir / "network.env")
        server = ThreadingHTTPServer(("127.0.0.1", args.port), handler(Collector(args.codex_home, args.state_home, quota_proxy_file)))
        server.daemon_threads = True
        print(f"SessionMonitor collector listening on 127.0.0.1:{server.server_port}", flush=True)
        try:
            server.serve_forever()
        except KeyboardInterrupt:
            pass
        finally:
            server.server_close()


if __name__ == "__main__":
    main()
