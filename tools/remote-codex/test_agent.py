import contextlib
import importlib.util
import io
import json
import os
from pathlib import Path
import socket
import sqlite3
import subprocess
import shlex
import sys
import tempfile
import threading
import unittest
from unittest.mock import patch
from urllib.error import HTTPError
from urllib.request import build_opener, ProxyHandler

urlopen = build_opener(ProxyHandler({})).open

spec = importlib.util.spec_from_file_location("agent", Path(__file__).with_name("agent.py"))
agent = importlib.util.module_from_spec(spec)
spec.loader.exec_module(agent)


class CollectorTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.root = Path(self.temp.name)
        self.home, self.state = self.root / "codex", self.root / "state"
        self.collector = agent.Collector(self.home, self.state)
        self.collector.gpu = dict(available=False, devices=[], error="not_found", fetchedAt=None)
        self.collector.gpu_due = float("inf")

    def tearDown(self):
        self.temp.cleanup()

    def session(self, sid="one", events=(), archived=False):
        path = self.home / ("archived_sessions" if archived else "sessions/2026/11/08") / (sid + ".jsonl")
        path.parent.mkdir(parents=True, exist_ok=True)
        rows = [{"type": "session_meta", "payload": {"id": sid, "cwd": "/project/" + sid}}]
        rows += [{"type": "event_msg", "timestamp": "2026-11-08T10:00:00Z", "payload": {"type": e}} for e in events]
        path.write_text("".join(json.dumps(r) + "\n" for r in rows))
        return path

    def test_catalog_includes_old_archived_and_index_titles_without_prompts(self):
        self.session("old", archived=True)
        self.session("new")
        (self.home / "session_index.jsonl").write_text(json.dumps({"id": "new", "thread_name": "我的项目"}) + "\n{broken\n")
        result = self.collector.sessions()
        self.assertEqual({r["id"] for r in result}, {"old", "new"})
        self.assertEqual(next(r["title"] for r in result if r["id"] == "new"), "我的项目")
        self.assertTrue(next(r["archived"] for r in result if r["id"] == "old"))
        self.assertNotIn("path", result[0])

    def test_discussion_recency_survives_rename_and_uses_millisecond_precision(self):
        path = self.session()
        database = self.home / 'state_5.sqlite'
        with contextlib.closing(sqlite3.connect(database)) as connection, connection:
            connection.execute('CREATE TABLE threads (id TEXT, rollout_path TEXT, title TEXT, updated_at INTEGER, recency_at_ms INTEGER)')
            connection.execute('INSERT INTO threads VALUES (?,?,?,?,?)', ('one', str(path), 'Renamed', 1900000000, 1794210000123))
        first = self.collector.sessions()[0]['lastDiscussedAt']
        self.assertEqual(first, agent.stamp(1794210000.123))
        with contextlib.closing(sqlite3.connect(database)) as connection, connection:
            connection.execute('UPDATE threads SET title=?,updated_at=?', ('Another name', 1950000000))
        self.collector.catalog(force=True)
        self.assertEqual(self.collector.sessions()[0]['lastDiscussedAt'], first)

    def test_legacy_discussion_time_ignores_file_touch_and_hook_activity(self):
        path = self.session()
        with path.open('a') as stream:
            stream.write(json.dumps({'type': 'response_item', 'timestamp': '2026-11-08T11:00:00Z', 'payload': {'type': 'message', 'role': 'user'}}) + '\n')
        agent.record_hook({'session_id': 'one', 'hook_event_name': 'PreToolUse'}, self.state)
        first = self.collector.sessions()[0]['lastDiscussedAt']
        os.utime(path, (1900000000, 1900000000))
        self.collector.catalog(force=True)
        self.assertEqual(first, '2026-11-08T11:00:00+00:00')
        self.assertEqual(self.collector.sessions()[0]['lastDiscussedAt'], first)

    def test_turn_start_survives_long_output_restart_and_changes_only_on_new_turn(self):
        path = self.session(events=['task_started'])
        self.append_records(path, {'type': 'function_call_output', 'call_id': 'bulk', 'output': 'x' * 900_000}, {'type': 'reasoning'})
        with patch.object(self.collector, 'live_rollouts', return_value={path}):
            first = self.collector.sessions(['one'])[0]['runStartedAt']
            self.assertEqual(first, '2026-11-08T10:00:00+00:00')
            self.append_records(path, {'type': 'function_call_output', 'output': 'ok'})
            self.assertEqual(self.collector.sessions(['one'])[0]['runStartedAt'], first)
        restarted = agent.Collector(self.home, self.state)
        with patch.object(restarted, 'live_rollouts', return_value={path}):
            self.assertEqual(restarted.sessions(['one'])[0]['runStartedAt'], first)
            with path.open('a') as stream:
                stream.write(json.dumps({'type': 'event_msg', 'timestamp': '2026-11-08T11:00:00Z', 'payload': {'type': 'task_complete'}}) + '\n')
            self.assertIsNone(restarted.sessions(['one'])[0]['runStartedAt'])
            with path.open('a') as stream:
                stream.write(json.dumps({'type': 'event_msg', 'timestamp': '2026-11-08T12:00:00Z', 'payload': {'type': 'task_started'}}) + '\n')
            self.assertEqual(restarted.sessions(['one'])[0]['runStartedAt'], '2026-11-08T12:00:00+00:00')

    def test_hook_start_is_preserved_across_tools_without_changing_legacy_state_schema(self):
        self.session()
        owner = (os.getpid(), agent.process_start(os.getpid()))
        agent.record_hook({'session_id': 'one', 'hook_event_name': 'UserPromptSubmit'}, self.state, owner)
        first = self.collector.sessions(['one'])[0]['runStartedAt']
        self.assertIsNotNone(first)
        for kind in ['PreToolUse', 'PostToolUse', 'PreModelRequest']:
            agent.record_hook({'session_id': 'one', 'hook_event_name': kind}, self.state, owner)
            self.assertEqual(self.collector.sessions(['one'])[0]['runStartedAt'], first)
        with contextlib.closing(sqlite3.connect(self.state/'events.sqlite')) as connection:
            self.assertEqual(len(list(connection.execute('PRAGMA table_info(states)'))), 6)

    def test_repeated_start_and_question_reply_preserve_the_execution_origin(self):
        path = self.session(events=['task_started'])
        original = '2026-11-08T10:00:00+00:00'
        with patch.object(self.collector, 'live_rollouts', return_value={path}):
            self.assertEqual(self.collector.sessions(['one'])[0]['runStartedAt'], original)
            self.append_records(path, {'type': 'function_call', 'name': 'request_user_input_async', 'call_id': 'q'})
            self.assertEqual(self.collector.sessions(['one'])[0]['runStartedAt'], original)
            self.append_records(path, {'type': 'function_call_output', 'call_id': 'q', 'output': '{"answers":{}}'})
            with path.open('a') as stream:
                stream.write(json.dumps({'type': 'event_msg', 'timestamp': '2026-11-08T11:00:00Z', 'payload': {'type': 'task_started'}})+'\n')
                stream.write(json.dumps({'type': 'event_msg', 'timestamp': '2026-11-08T11:01:00Z', 'payload': {'type': 'turn_started'}})+'\n')
            self.assertEqual(self.collector.sessions(['one'])[0]['runStartedAt'], original)
            restarted = agent.Collector(self.home, self.state)
            with patch.object(restarted, 'live_rollouts', return_value={path}):
                self.assertEqual(restarted.sessions(['one'])[0]['runStartedAt'], original)

    def test_hook_reply_and_steering_do_not_reset_active_origin_but_next_turn_does(self):
        self.session()
        owner = (os.getpid(), agent.process_start(os.getpid()))
        def hook(kind, now):
            with patch.object(agent.time, 'time', return_value=now):
                agent.record_hook({'session_id': 'one', 'hook_event_name': kind}, self.state, owner)
        hook('UserPromptSubmit', 1900000000)
        first = self.collector.sessions(['one'])[0]['runStartedAt']
        hook('PermissionRequest', 1900000010); hook('UserPromptSubmit', 1900000020)
        self.assertEqual(self.collector.sessions(['one'])[0]['runStartedAt'], first)
        hook('PreToolUse', 1900000030); hook('UserPromptSubmit', 1900000040)
        self.assertEqual(self.collector.sessions(['one'])[0]['runStartedAt'], first)
        hook('Stop', 1900000050); hook('UserPromptSubmit', 1900000060)
        self.assertEqual(self.collector.sessions(['one'])[0]['runStartedAt'], agent.stamp(1900000060))

    def test_old_hook_origin_cannot_be_reused_after_newer_log_completion(self):
        path = self.session(events=['task_started', 'task_complete'])
        owner = (os.getpid(), agent.process_start(os.getpid()))
        with patch.object(agent.time, 'time', return_value=agent.seconds('2026-11-08T09:59:00Z')):
            agent.record_hook({'session_id': 'one', 'hook_event_name': 'UserPromptSubmit'}, self.state, owner)
        with patch.object(agent.time, 'time', return_value=1900000000):
            agent.record_hook({'session_id': 'one', 'hook_event_name': 'PreToolUse'}, self.state, owner)
        self.assertIsNone(self.collector.sessions(['one'])[0]['runStartedAt'])

    def test_gpu_inventory_groups_mixed_physical_models(self):
        output = '\n'.join(['NVIDIA GeForce RTX 4090']*4 + ['NVIDIA RTX A6000']*6)
        result = subprocess.CompletedProcess([], 0, output)
        with patch.object(agent.shutil, 'which', return_value='/usr/bin/nvidia-smi'), patch.object(agent.subprocess, 'run', return_value=result) as run:
            inventory = agent.Collector.query_gpu_inventory()
        self.assertTrue(inventory['available'])
        self.assertEqual({d['model']:d['count'] for d in inventory['devices']}, {'NVIDIA GeForce RTX 4090':4, 'NVIDIA RTX A6000':6})
        self.assertEqual(run.call_args.args[0], ['/usr/bin/nvidia-smi','--query-gpu=name','--format=csv,noheader'])
        self.assertEqual(run.call_args.kwargs['timeout'], 2)

    def test_missing_or_timed_out_gpu_driver_does_not_invent_zero_or_free_cards(self):
        with patch.object(agent.shutil, 'which', return_value=None):
            self.assertFalse(agent.Collector.query_gpu_inventory()['available'])
        with patch.object(agent.shutil, 'which', return_value='/usr/bin/nvidia-smi'), patch.object(agent.subprocess, 'run', side_effect=subprocess.TimeoutExpired('nvidia-smi',2)):
            result = agent.Collector.query_gpu_inventory()
        self.assertFalse(result['available']); self.assertEqual(result['devices'],[])

    def test_gpu_refresh_is_single_background_job_and_does_not_block_sessions(self):
        self.session(events=['task_complete'])
        began, proceed = threading.Event(), threading.Event()
        ready = dict(available=True, devices=[dict(model='NVIDIA RTX A6000',count=1)], error='', fetchedAt=agent.stamp())
        def query():
            began.set(); proceed.wait(2); return ready
        self.collector.gpu = None; self.collector.gpu_due = 0
        with patch.object(self.collector, 'query_gpu_inventory', side_effect=query) as run:
            try:
                self.assertEqual(self.collector.gpu_inventory()['error'],'loading')
                self.assertTrue(began.wait(1))
                for _ in range(10): self.collector.gpu_inventory()
                self.assertEqual(run.call_count,1)
                self.assertEqual(self.collector.sessions(['one'])[0]['state'],'completed')
            finally:
                proceed.set()
                for worker in threading.enumerate():
                    if worker.name == 'brimdeck-gpu': worker.join(2)
            self.assertEqual(self.collector.gpu_inventory(),ready)
            self.assertEqual(run.call_count,1)

    def test_legacy_hook_database_has_unknown_start_instead_of_guessed_elapsed(self):
        self.session(); self.state.mkdir()
        with contextlib.closing(sqlite3.connect(self.state/'events.sqlite')) as connection, connection:
            connection.execute('CREATE TABLE states (id TEXT PRIMARY KEY, state TEXT, updated REAL, cwd TEXT, pid INTEGER, start TEXT)')
            connection.execute('INSERT INTO states VALUES (?,?,?,?,?,?)', ('one', 'running', 1900000000, '/project', os.getpid(), agent.process_start(os.getpid())))
        self.assertIsNone(self.collector.sessions(['one'])[0]['runStartedAt'])

    def test_selected_ids_are_the_only_dashboard_sessions(self):
        self.session("one", ["task_complete"])
        self.session("two", ["task_started"])
        self.assertEqual([r["id"] for r in self.collector.sessions(["one"])], ["one"])
        self.assertEqual(self.collector.sessions([]), [])
        self.assertEqual(self.collector.sessions(["missing"]), [])

    def test_precise_turn_states(self):
        for state, expected in [("task_complete", "completed"), ("turn_aborted", "interrupted"), ("task_failed", "failed")]:
            with self.subTest(state=state):
                self.session(state, ["task_started", state])
                self.collector.catalog(force=True)
                self.assertEqual(self.collector.sessions([state])[0]["state"], expected)

    def test_silent_long_running_turn_is_not_paused(self):
        path = self.session(events=["task_started"])
        with patch.object(self.collector, "live_rollouts", return_value={path}):
            self.assertEqual(self.collector.sessions(["one"])[0]["state"], "running")
        with patch.object(self.collector, "live_rollouts", return_value=set()):
            self.assertEqual(self.collector.sessions(["one"])[0]["state"], "inactive")

    def test_hook_approval_and_interrupt_signals(self):
        self.session()
        payload = {"session_id": "one", "hook_event_name": "PermissionRequest", "cwd": "/project", "prompt": "NEVER_STORE_PROMPT"}
        agent.record_hook(payload, self.state, (os.getpid(), agent.process_start(os.getpid())))
        self.assertEqual(self.collector.sessions(["one"])[0]["state"], "waiting_approval")
        self.assertNotIn(b"NEVER_STORE_PROMPT", (self.state / "events.sqlite").read_bytes())
        agent.record_hook({**payload, "hook_event_name": "Interrupt"}, self.state)
        self.assertEqual(self.collector.sessions(["one"])[0]["state"], "interrupted")

    def test_partial_lines_growth_and_truncation(self):
        path = self.session(events=["task_started"])
        with patch.object(self.collector, "live_rollouts", return_value={path}):
            self.assertEqual(self.collector.sessions(["one"])[0]["state"], "running")
            with path.open("a") as stream:
                stream.write('{"type":"event_msg","timestamp":"2026-11-08T11:00:00Z","payload":{"type":"task_complete"}}')
            self.assertEqual(self.collector.sessions(["one"])[0]["state"], "running")
            with path.open("a") as stream:
                stream.write("\n")
            self.assertEqual(self.collector.sessions(["one"])[0]["state"], "completed")
            path.write_text('{"type":"event_msg","payload":{"type":"turn_aborted"}}\n')
            self.assertEqual(self.collector.sessions(["one"])[0]["state"], "interrupted")

    def test_large_tool_output_does_not_erase_active_turn(self):
        path = self.session(events=["task_started"])
        with patch.object(self.collector, "live_rollouts", return_value={path}):
            self.collector.sessions(["one"])
            with path.open("a") as stream:
                stream.write(json.dumps({"type": "response_item", "payload": {"output": "x" * 600_000}}) + "\n")
            self.assertEqual(self.collector.sessions(["one"])[0]["state"], "running")

    def test_symlinks_outside_codex_are_not_read(self):
        outside = self.root / "secret.jsonl"
        outside.write_text('{"type":"session_meta","payload":{"id":"secret"}}\n')
        folder = self.home / "sessions"
        folder.mkdir(parents=True)
        (folder / "link.jsonl").symlink_to(outside)
        self.assertEqual(self.collector.sessions(), [])

    def test_sqlite_index_is_read_only_and_names_sessions(self):
        path = self.session()
        database = self.home / "state_5.sqlite"
        with contextlib.closing(sqlite3.connect(database)) as connection, connection:
            connection.execute("CREATE TABLE threads (id TEXT, rollout_path TEXT, title TEXT, cwd TEXT, archived INTEGER, updated_at INTEGER)")
            connection.execute("INSERT INTO threads VALUES (?,?,?,?,?,?)", ("one", str(path), "Indexed title", "/indexed", 0, 123))
        before = database.read_bytes()
        self.assertEqual(self.collector.sessions()[0]["title"], "Indexed title")
        self.assertEqual(database.read_bytes(), before)

    def test_hooks_install_merge_and_repeat_preserve_existing(self):
        self.home.mkdir()
        existing = {"hooks": {"Stop": [{"hooks": [{"type": "command", "command": "existing-script"}]}]}}
        (self.home / "hooks.json").write_text(json.dumps(existing))
        with contextlib.redirect_stdout(io.StringIO()):
            agent.install_hooks(self.home, Path(agent.__file__), self.state)
            once = (self.home / "hooks.json").read_text()
            agent.install_hooks(self.home, Path(agent.__file__), self.state)
        self.assertEqual(once, (self.home / "hooks.json").read_text())
        self.assertEqual(json.loads(once)["hooks"]["Stop"][0], existing["hooks"]["Stop"][0])
        self.assertIn(str(self.state), once)
        self.assertTrue(list(self.home.glob("*.bak")))

    def test_quota_only_returns_sanitized_numbers_and_caches(self):
        self.home.mkdir()
        (self.home / "auth.json").write_text(json.dumps({"tokens": {"access_token": "SECRET_ACCESS_TOKEN", "account_id": "ACCOUNT_ID"}}))
        data = {"plan_type": "plus", "rate_limit": {"primary_window": {"used_percent": 25, "limit_window_seconds": 18000, "reset_at": 1800000000}}, "secret": "DO_NOT_RETURN"}
        class Response(io.BytesIO):
            pass
        class Opener:
            def open(inner, request, timeout):
                self.assertEqual(request.host, "chatgpt.com")
                self.assertEqual(request.get_header("Authorization"), "Bearer SECRET_ACCESS_TOKEN")
                return Response(json.dumps(data).encode())
        with patch.object(agent, "build_opener", return_value=Opener()) as mock:
            self.collector._refresh_quota()
            result = self.collector.quota_reading()
            self.assertEqual(mock.call_count, 1)
        self.assertEqual(result["windows"][0]["usedPercent"], 25)
        self.assertEqual(result["windows"][0]["label"], "5h")
        self.assertNotIn("SECRET", json.dumps(result))
        self.assertNotIn("ACCOUNT_ID", json.dumps(result))
        self.assertNotIn("DO_NOT_RETURN", json.dumps(result))

    def test_quota_timeout_does_not_block_session_snapshots(self):
        self.session("one", ["task_complete"])
        started, release, finished = threading.Event(), threading.Event(), threading.Event()
        refresh = self.collector._refresh_quota

        def query(proxy):
            self.assertIsNone(proxy)
            started.set()
            release.wait()
            raise TimeoutError()

        def refresh_and_signal(proxy):
            try:
                refresh(proxy)
            finally:
                finished.set()

        server = agent.ThreadingHTTPServer(("127.0.0.1", 0), agent.handler(self.collector))
        worker = threading.Thread(target=server.serve_forever, daemon=True)
        worker.start()
        url = f"http://127.0.0.1:{server.server_port}/v1/snapshot?ids=one&quota=1"
        with patch.object(self.collector, "_query_quota", side_effect=query) as read, \
             patch.object(self.collector, "_refresh_quota", side_effect=refresh_and_signal):
            try:
                for attempt in range(2):
                    with urlopen(url, timeout=2) as response:
                        snapshot = json.load(response)
                    self.assertTrue(started.wait(2))
                    self.assertIsNone(snapshot["quota"])
                    self.assertEqual(snapshot["sessions"][0]["state"], "completed")
                self.assertEqual(read.call_count, 1)
            finally:
                release.set()
                server.shutdown()
                server.server_close()
                worker.join(timeout=2)
            self.assertTrue(finished.wait(2))
            self.assertTrue(self.collector.quota_reading()["error"])

    def test_explicit_http_proxy_sets_up_tls_tunnel_to_quota_host(self):
        headers = {"Authorization": "Bearer TEST_ONLY"}
        with patch.object(agent, "HTTPSConnection") as factory:
            connection = factory.return_value
            response = connection.getresponse.return_value.__enter__.return_value
            response.status = 200
            response.read.return_value = b"{}"
            self.assertEqual(agent.read_quota_response(headers, ("127.0.0.1", 7890)), b"{}")
            factory.assert_called_once_with("127.0.0.1", 7890, timeout=4)
            connection.set_tunnel.assert_called_once_with("chatgpt.com", 443)
            connection.request.assert_called_once_with("GET", "/backend-api/wham/usage", headers=headers)
            connection.connect.side_effect = ConnectionRefusedError()
            with self.assertRaises(agent.QuotaProxyError):
                agent.read_quota_response(headers, ("127.0.0.1", 7890))

    def test_quota_proxy_changes_invalidate_cached_reading_without_restarting_collector(self):
        path = self.root / "quota-proxy.json"
        collector = agent.Collector(self.home, self.state, path)
        collector.quota = {"error": "cached"}
        collector.quota_due = agent.time.monotonic() + 60
        collector.quota_busy = True
        agent.set_quota_proxy(path, ("127.0.0.1", 7890))
        self.assertEqual(path.stat().st_mode & 0o777, 0o600)
        self.assertIsNone(collector.quota_reading())
        self.assertEqual(collector.quota_proxy, ("127.0.0.1", 7890))
        collector.quota = {"error": "previous proxy"}
        agent.set_quota_proxy(path, None)
        self.assertFalse(path.exists())
        self.assertIsNone(collector.quota_reading())
        self.assertIsNone(collector.quota_proxy)

    def test_http_catalog_pagination_selected_state_and_errors(self):
        self.session("one", ["task_complete"])
        self.session("two")
        server = agent.ThreadingHTTPServer(("127.0.0.1", 0), agent.handler(self.collector))
        worker = threading.Thread(target=server.serve_forever, daemon=True)
        worker.start()
        root = f"http://127.0.0.1:{server.server_port}"
        try:
            with urlopen(root + "/v1/sessions?limit=1") as response:
                first = json.load(response)
            self.assertEqual(len(first["sessions"]), 1)
            self.assertEqual(first["nextCursor"], 1)
            with patch.object(self.collector, "quota_reading", return_value={"error": "not signed in"}):
                with urlopen(root + "/v1/snapshot?ids=one") as response:
                    snapshot = json.load(response)
            self.assertEqual([s["id"] for s in snapshot["sessions"]], ["one"])
            self.assertEqual(snapshot["sessions"][0]["state"], "completed")
            self.assertEqual(snapshot["protocolVersion"], 1)
            with patch.object(self.collector, "quota_reading", side_effect=AssertionError("Other servers must not fetch quota")):
                with urlopen(root + "/v1/snapshot?ids=one&quota=0") as response:
                    state_only = json.load(response)
            self.assertIsNone(state_only["quota"])
            self.assertEqual(state_only["sessions"][0]["state"], "completed")
            with self.assertRaises(HTTPError) as caught:
                urlopen(root + "/v1/sessions?limit=invalid")
            self.assertEqual(caught.exception.code, 400)
            with self.assertRaises(HTTPError) as caught:
                urlopen(root + "/auth.json")
            self.assertEqual(caught.exception.code, 404)
        finally:
            server.shutdown()
            server.server_close()
            worker.join()

    def test_installer_preserves_private_proxy_for_background_service(self):
        fake_bin = self.root / "bin"
        fake_bin.mkdir()
        systemctl = fake_bin / "systemctl"
        systemctl.write_text("#!/bin/sh\nexit 0\n")
        systemctl.chmod(0o700)
        env = {key: value for key, value in os.environ.items() if 'proxy' not in key.lower()}
        env.update(HOME=str(self.root), CODEX_HOME=str(self.home), BRIMDECK_STATE_HOME=str(self.state),
                   XDG_DATA_HOME=str(self.root / "data"), XDG_CONFIG_HOME=str(self.root / "config"),
                   PATH=str(fake_bin) + os.pathsep + env["PATH"], HTTPS_PROXY="http://127.0.0.1:18999")
        installer = str(Path(agent.__file__).with_name("install.sh"))
        subprocess.run(["bash", installer], env=env, check=True, stdout=subprocess.DEVNULL)
        proxy_file = self.root / "data/brimdeck-codex/network.env"
        self.assertEqual(proxy_file.stat().st_mode & 0o777, 0o600)
        original = proxy_file.read_text()
        self.assertIn('HTTPS_PROXY="http://127.0.0.1:18999"', original)
        unit = (self.root / "config/systemd/user/brimdeck-codex.service").read_text()
        self.assertNotIn("18999", unit)
        with patch.dict(os.environ, {}, clear=True):
            agent.load_network_environment(proxy_file)
            self.assertEqual(os.environ['HTTPS_PROXY'], 'http://127.0.0.1:18999')
        del env["HTTPS_PROXY"]
        subprocess.run(["bash", installer], env=env, check=True, stdout=subprocess.DEVNULL)
        self.assertEqual(proxy_file.read_text(), original)

    def test_installer_reports_bind_failure_when_systemd_is_unavailable(self):
        fake_bin = self.root / "bin"
        fake_bin.mkdir()
        systemctl = fake_bin / "systemctl"
        systemctl.write_text("#!/bin/sh\nexit 1\n")
        systemctl.chmod(0o700)
        with socket.socket() as listener:
            listener.bind(("127.0.0.1", 0))
            listener.listen()
            port = str(listener.getsockname()[1])
            env = {**os.environ, "HOME": str(self.root), "CODEX_HOME": str(self.home),
                   "XDG_DATA_HOME": str(self.root / "data"), "XDG_CONFIG_HOME": str(self.root / "config"),
                   "PATH": str(fake_bin) + os.pathsep + os.environ["PATH"],
                   "BRIMDECK_PYTHON": sys.executable, "BRIMDECK_AUTOSTART": "1", "BRIMDECK_COLLECTOR_PORT": port}
            command = ["bash", str(Path(agent.__file__).with_name("install.sh"))]
            result = subprocess.run(command, env=env, capture_output=True, text=True, timeout=15)
            self.assertEqual(result.returncode, 22, result.stderr)
            self.assertNotIn("Collector started", result.stdout)
            log = self.root / "data/brimdeck-codex/collector.log"
            self.assertIn("Address already in use", log.read_text())
            env["BRIMDECK_AUTOSTART"] = "0"
            result = subprocess.run(command, env=env, capture_output=True, text=True, check=True, timeout=15)
            self.assertIn(f"serve --port {port}", result.stdout)

    def test_restart_during_long_turn_recognizes_activity_after_start_leaves_tail(self):
        path = self.session(events=["task_started"])
        with path.open('a') as stream:
            stream.write(json.dumps({"type": "response_item", "payload": {"type": "custom_tool_call_output", "output": "x" * 900_000}}) + '\n')
            stream.write(json.dumps({"type": "response_item", "payload": {"type": "reasoning"}}) + '\n')
        with patch.object(self.collector, 'live_rollouts', return_value={path}):
            self.assertEqual(self.collector.sessions(['one'])[0]['state'], 'running')

    def test_initial_tail_expands_past_large_tool_output(self):
        path = self.session(events=["task_started"])
        with path.open('a') as stream:
            stream.write(json.dumps({"type": "response_item", "payload": {"type": "custom_tool_call_output", "output": "x" * 900_000}}) + '\n')
        with patch.object(self.collector, 'live_rollouts', return_value={path}):
            self.assertEqual(self.collector.sessions(['one'])[0]['state'], 'running')

    def test_final_answer_without_completion_marker_survives_restart(self):
        path = self.session(events=['task_started'])
        with path.open('a') as stream:
            stream.write(json.dumps({'type': 'response_item', 'payload': {'type': 'message', 'role': 'assistant', 'phase': 'final_answer'}}) + '\n')
        self.assertEqual(self.collector.sessions(['one'])[0]['state'], 'completed')
        restarted = agent.Collector(self.home, self.state)
        self.assertEqual(restarted.sessions(['one'])[0]['state'], 'completed')

    def test_approval_remains_waiting_for_live_owner_even_without_open_rollout(self):
        self.session(events=['task_started'])
        agent.record_hook({'session_id': 'one', 'hook_event_name': 'PermissionRequest'}, self.state, (os.getpid(), agent.process_start(os.getpid())))
        with patch.object(self.collector, 'live_rollouts', return_value=set()):
            self.assertEqual(self.collector.sessions(['one'])[0]['state'], 'waiting_approval')

    def test_stop_hook_cannot_leave_finished_turn_stuck_finishing(self):
        self.session(events=['task_started', 'task_complete'])
        agent.record_hook({'session_id': 'one', 'hook_event_name': 'Stop'}, self.state, (os.getpid(), agent.process_start(os.getpid())))
        self.assertEqual(self.collector.sessions(['one'])[0]['state'], 'completed')

    def test_installer_keeps_existing_trusted_observer_across_python_paths(self):
        self.home.mkdir()
        script = Path(agent.__file__).resolve()
        command = shlex.join(['/usr/bin/python3', str(script), 'hook', '--state-home', str(self.state.resolve())])
        duplicate = shlex.join(['/opt/another-python/bin/python3', str(script), 'hook', '--state-home', str(self.state.resolve())])
        observer = {'hooks': [{'type': 'command', 'command': command, 'timeout': 1}]}
        config = {'hooks': {event: [observer, {'hooks': [{'type': 'command', 'command': duplicate, 'timeout': 1}]}] for event in agent.HOOKS}}
        (self.home / 'hooks.json').write_text(json.dumps(config))
        with contextlib.redirect_stdout(io.StringIO()):
            agent.install_hooks(self.home, script, self.state)
        result = json.loads((self.home / 'hooks.json').read_text())
        for event in agent.HOOKS:
            self.assertEqual(result['hooks'][event], [observer])

    def append_records(self, path, *records):
        with path.open('a') as stream:
            for record in records:
                stream.write(json.dumps({'type': 'response_item', 'payload': record}) + '\n')

    def test_async_question_stays_waiting_through_tool_output_and_other_work(self):
        path = self.session(events=['task_started'])
        self.append_records(path,
            {'type': 'function_call', 'name': 'functions.request_user_input_async', 'call_id': 'question-1', 'arguments': json.dumps({'questions': [{'title': 'PRIVATE_QUESTION'}]})},
            {'type': 'function_call_output', 'call_id': 'question-1', 'output': '{"accepted":true}'},
            {'type': 'function_call', 'name': 'functions.exec', 'call_id': 'work-1'},
            {'type': 'function_call_output', 'call_id': 'work-1', 'output': 'PRIVATE_OUTPUT'})
        agent.record_hook({'session_id': 'one', 'hook_event_name': 'PostToolUse'}, self.state, (os.getpid(), agent.process_start(os.getpid())))
        with patch.object(self.collector, 'live_rollouts', return_value={path}):
            row = self.collector.sessions(['one'])[0]
            self.assertEqual(row['state'], 'waiting_input')
            self.assertEqual(row['source'], 'question')
            self.assertNotIn('PRIVATE', json.dumps(row))
            reply = [{'answer': 'PRIVATE_ANSWER', 'questionItemId': json.dumps(['request_user_input_async', 'question-1', 0])}]
            self.append_records(path, {'type': 'message', 'role': 'user', 'content': [{'type': 'input_text', 'text': '<send_user_message_question_reply>\n' + json.dumps(reply) + '\n</send_user_message_question_reply>'}]})
            self.assertEqual(self.collector.sessions(['one'])[0]['state'], 'running')

    def test_question_before_tail_survives_restart_and_partial_answers(self):
        path = self.session(events=['task_started'])
        self.append_records(path, {'type': 'function_call', 'name': 'request_user_input_async', 'call_id': 'question-2', 'arguments': json.dumps({'questions': [{}, {}]})},
            {'type': 'function_call_output', 'call_id': 'bulk', 'output': 'x' * 900_000},
            {'type': 'reasoning'})
        with patch.object(self.collector, 'live_rollouts', return_value={path}):
            self.assertEqual(self.collector.sessions(['one'])[0]['state'], 'waiting_input')
            for index in [0, 1]:
                reply = [{'answer': 'ok', 'questionItemId': json.dumps(['request_user_input_async', 'question-2', index])}]
                self.append_records(path, {'type': 'message', 'role': 'user', 'content': [{'text': '<send_user_message_question_reply>' + json.dumps(reply) + '</send_user_message_question_reply>'}]})
                self.assertEqual(self.collector.sessions(['one'])[0]['state'], 'waiting_input' if index == 0 else 'running')

    def test_rejected_question_and_synchronous_answer_do_not_stay_waiting(self):
        for output in ['{"accepted":false}', '{"answers":{"one":"ok"}}']:
            pending = {}
            agent.question_event(pending, {'type': 'response_item', 'payload': {'type': 'function_call', 'name': 'request_user_input', 'call_id': 'sync'}})
            agent.question_event(pending, {'type': 'response_item', 'payload': {'type': 'function_call_output', 'call_id': 'sync', 'output': output}})
            self.assertEqual(pending, {})

    def test_completed_turn_clears_historical_questions_before_tail_and_after_restart(self):
        path = self.session(events=['task_started'])
        self.append_records(path, {'type': 'function_call', 'name': 'request_user_input_async', 'call_id': 'old-question'})
        with path.open('a') as stream:
            stream.write(json.dumps({'type': 'event_msg', 'timestamp': '2026-11-09T10:00:00Z', 'payload': {'type': 'task_complete'}}) + '\n')
        self.append_records(path, {'type': 'function_call_output', 'call_id': 'bulk', 'output': 'x' * 900_000})
        for collector in [self.collector, agent.Collector(self.home, self.state)]:
            log = collector.log_state(collector.catalog()['one'])
            self.assertFalse(log.get('pending'))
            self.assertEqual(collector.sessions(['one'])[0]['state'], 'completed')

    def test_final_answer_clears_unanswered_question_without_turn_marker(self):
        path = self.session(events=['task_started'])
        self.append_records(path, {'type': 'function_call', 'name': 'request_user_input_async', 'call_id': 'old-question'},
            {'type': 'message', 'role': 'assistant', 'phase': 'final_answer'})
        self.assertEqual(self.collector.sessions(['one'])[0]['state'], 'completed')

    def test_session_exit_then_reopen_does_not_restore_an_old_question(self):
        path = self.session(events=['task_started'])
        self.append_records(path, {'type': 'function_call', 'name': 'request_user_input_async', 'call_id': 'old-question'})
        owner = (os.getpid(), agent.process_start(os.getpid()))
        for hook, expected in [('SessionEnd', 'closed'), ('SessionStart', 'idle')]:
            agent.record_hook({'session_id': 'one', 'hook_event_name': hook}, self.state, owner)
            self.assertEqual(self.collector.sessions(['one'])[0]['state'], expected)

    def test_installer_uses_explicit_or_registered_conda_python_with_old_default(self):
        fake_bin = self.root / 'bin'; fake_bin.mkdir()
        for name, body in [('python3', '#!/bin/sh\nexit 1\n'), ('systemctl', '#!/bin/sh\nexit 0\n')]:
            script = fake_bin / name; script.write_text(body); script.chmod(0o700)
        env_dir = self.root / 'conda environment'; (env_dir / 'bin').mkdir(parents=True)
        interpreter = env_dir / 'bin/python'; interpreter.symlink_to(sys.executable)
        base = {key: value for key, value in os.environ.items() if key not in ['VIRTUAL_ENV', 'CONDA_PREFIX', 'BRIMDECK_PYTHON']}
        base.update(HOME=str(self.root), PATH=str(fake_bin) + os.pathsep + base['PATH'], CODEX_HOME=str(self.home), BRIMDECK_STATE_HOME=str(self.state),
                    XDG_DATA_HOME=str(self.root/'data'), XDG_CONFIG_HOME=str(self.root/'config'))
        installer = str(Path(agent.__file__).with_name('install.sh'))
        for explicit in [True, False]:
            env = dict(base)
            if explicit:env['BRIMDECK_PYTHON'] = str(interpreter)
            else:
                (self.root/'.conda').mkdir(exist_ok=True)
                (self.root/'.conda/environments.txt').write_text(str(env_dir) + '\n')
                (self.root/'data/brimdeck-codex/python-path').unlink()
            subprocess.run(['bash', installer], env=env, check=True, stdout=subprocess.DEVNULL)
            unit = (self.root/'config/systemd/user/brimdeck-codex.service').read_text()
            self.assertIn('ExecStart=' + json.dumps(str(interpreter)), unit)
            self.assertEqual((self.root/'data/brimdeck-codex/python-path').read_text().strip(), str(interpreter))
        env = dict(base, BRIMDECK_PYTHON='/missing/python')
        result = subprocess.run(['bash', installer], env=env, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        self.assertEqual(result.returncode, 20)


if __name__ == "__main__":
    unittest.main()
