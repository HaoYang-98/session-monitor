"""Optional real SSH transport check: requires Paramiko and a built test DLL.

Uses an in-memory host key, fixture-only credentials, and ephemeral loopback
ports. No user SSH credentials, SSH configuration, or Codex state are read.
"""
import argparse
import json
import logging
import os
from pathlib import Path
import select
import shutil
import socket
import subprocess
import threading
import time
import tempfile
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

import paramiko


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("test_dll", type=Path)
    parser.add_argument("--dotnet", default=shutil.which("dotnet"))
    args = parser.parse_args()
    logging.getLogger("paramiko").setLevel(logging.CRITICAL)
    class Http(BaseHTTPRequestHandler):
        def do_GET(self):
            data = json.dumps({"service": "brimdeck-codex", "protocolVersion": 1, "quotaProxy": True,
                               "sessions": [{"id": "ssh-fixture", "title": "Fixture", "state": "completed"}]}).encode()
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(data)))
            self.end_headers()
            self.wfile.write(data)

        def log_message(self, *_):
            pass

    http = ThreadingHTTPServer(("127.0.0.1", 0), Http)
    threading.Thread(target=http.serve_forever, daemon=True).start()
    listener = socket.socket()
    listener.bind(("127.0.0.1", 0))
    listener.listen(8)
    listener.settimeout(0.5)
    stopped = threading.Event()
    transports = []
    key = paramiko.RSAKey.generate(2048)
    temporary = tempfile.TemporaryDirectory(prefix="brimdeck-ssh-fixture-")
    uploaded, commands, bad_password_attempts = {}, [], []

    class Sftp(paramiko.SFTPServerInterface):
        def canonicalize(self, path):
            return "/fixture" if path in (".", "") else path

        def local(self, path):
            result = Path(temporary.name) / path.removeprefix("/fixture/").removeprefix("/fixture")
            if not result.resolve().is_relative_to(Path(temporary.name).resolve()):
                raise OSError("Outside fixture")
            return result

        def stat(self, path):
            try:
                return paramiko.SFTPAttributes.from_stat(self.local(path).stat())
            except OSError as error:
                return paramiko.SFTPServer.convert_errno(error.errno)

        lstat = stat

        def mkdir(self, path, attr):
            self.local(path).mkdir()
            return paramiko.SFTP_OK

        def rmdir(self, path):
            self.local(path).rmdir()
            return paramiko.SFTP_OK

        def remove(self, path):
            uploaded[Path(path).name] = self.local(path).read_bytes()
            self.local(path).unlink()
            return paramiko.SFTP_OK

        def open(self, path, flags, attr):
            descriptor = os.open(self.local(path), flags, 0o600)
            mode = "wb" if flags & os.O_WRONLY else "r+b" if flags & os.O_RDWR else "rb"
            stream = os.fdopen(descriptor, mode)
            handle = paramiko.SFTPHandle(flags)
            handle.readfile = stream
            handle.writefile = stream
            return handle

    class Ssh(paramiko.ServerInterface):
        def __init__(self):
            self.forwarded = set()

        def check_auth_password(self, username, password):
            if password == "incorrect-password":
                bad_password_attempts.append(True)
            return paramiko.AUTH_SUCCESSFUL if (username, password) == ("fixture", "fixture-password") else paramiko.AUTH_FAILED

        def get_allowed_auths(self, _):
            return "password"

        def check_channel_request(self, kind, channel_id):
            return paramiko.OPEN_SUCCEEDED if kind == "session" else paramiko.OPEN_FAILED_ADMINISTRATIVELY_PROHIBITED

        def check_channel_exec_request(self, channel, command):
            command = command.decode()
            commands.append(command)
            def finish():
                time.sleep(0.05)
                if 'test-quota' in command:
                    channel.sendall(b"ok\n")
                channel.send_exit_status(0)
                channel.shutdown_write()
                channel.close()
            threading.Thread(target=finish, daemon=True).start()
            return True

        def check_channel_direct_tcpip_request(self, channel_id, origin, destination):
            self.forwarded.add(channel_id)
            return paramiko.OPEN_SUCCEEDED if destination == ("127.0.0.1", http.server_port) else paramiko.OPEN_FAILED_ADMINISTRATIVELY_PROHIBITED

    def relay(channel):
        with socket.create_connection(("127.0.0.1", http.server_port)) as target:
            try:
                while not stopped.is_set():
                    ready, _, _ = select.select([channel, target], [], [], 0.5)
                    for source in ready:
                        data = source.recv(65536)
                        if not data:
                            return
                        (target if source is channel else channel).sendall(data)
            except (OSError, EOFError):
                pass
            finally:
                channel.close()

    def serve(connection):
        transport = paramiko.Transport(connection)
        transports.append(transport)
        transport.add_server_key(key)
        transport.set_subsystem_handler("sftp", paramiko.SFTPServer, Sftp)
        try:
            interface = Ssh()
            transport.start_server(server=interface)
            while transport.is_active() and not stopped.is_set():
                channel = transport.accept(0.5)
                if channel is not None and channel.chanid in interface.forwarded:
                    threading.Thread(target=relay, args=(channel,), daemon=True).start()
        except (paramiko.SSHException, EOFError, OSError):
            pass
        finally:
            transport.close()

    def accept():
        while not stopped.is_set():
            try:
                connection, _ = listener.accept()
                threading.Thread(target=serve, args=(connection,), daemon=True).start()
            except socket.timeout:
                continue
            except OSError:
                break

    threading.Thread(target=accept, daemon=True).start()
    environment = os.environ.copy()
    environment["BRIMDECK_SSH_TEST_PORT"] = str(listener.getsockname()[1])
    environment["BRIMDECK_COLLECTOR_TEST_PORT"] = str(http.server_port)
    try:
        result = subprocess.run([args.dotnet, str(args.test_dll.resolve()), "--remote-codex"], env=environment, timeout=60)
        if result.returncode == 0:
            for filename in ("agent.py", "install.sh"):
                assert uploaded.get(filename) == Path(__file__).with_name(filename).read_bytes(), filename + " upload differs"
            assert any("BRIMDECK_AUTOSTART=1" in command and "/install.sh" in command for command in commands)
            assert any("test-quota --proxy-ip '127.0.0.1' --proxy-port 7890" in command for command in commands)
            assert any("set-quota-proxy --proxy-ip '127.0.0.1' --proxy-port 7890" in command for command in commands)
            assert any(command.endswith(" set-quota-proxy") for command in commands)
            assert any("BRIMDECK_PYTHON='/fixture/conda environment/bin/python3'" in command for command in commands), "Python path was not passed as one quoted value"
            assert len(bad_password_attempts) == 1, "Repeated bad-password requests were not backed off"
            print("SSH integration: uploaded collector resources verified; fixture installer command received.")
        raise SystemExit(result.returncode)
    finally:
        stopped.set()
        listener.close()
        for transport in transports:
            transport.close()
        http.shutdown()
        http.server_close()
        temporary.cleanup()


if __name__ == "__main__":
    main()
