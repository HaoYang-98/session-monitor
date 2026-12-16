#!/usr/bin/env bash
set -euo pipefail

# Run as the Linux user who runs Codex. No root or Python packages are needed.
agent_dir="${XDG_DATA_HOME:-$HOME/.local/share}/brimdeck-codex"
unit_dir="${XDG_CONFIG_HOME:-$HOME/.config}/systemd/user"
source_dir="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
collector_port="${BRIMDECK_COLLECTOR_PORT:-8765}"
python_bin=""
try_python() {
  local candidate="$1"
  [ -n "$candidate" ] || return 1
  if "$candidate" -c 'import sys; sys.exit(0 if sys.version_info >= (3, 10) else 1)' >/dev/null 2>&1; then
    python_bin="$candidate"
    return 0
  fi
  return 1
}
if [ -n "${BRIMDECK_PYTHON:-}" ]; then
  if ! try_python "$BRIMDECK_PYTHON"; then
    printf '%s\n' 'The selected Python cannot run or is older than 3.10. System Python was not changed.' >&2
    exit 20
  fi
else
  if [ -n "${VIRTUAL_ENV:-}" ]; then try_python "$VIRTUAL_ENV/bin/python" || true; fi
  if [ -z "$python_bin" ] && [ -n "${CONDA_PREFIX:-}" ]; then try_python "$CONDA_PREFIX/bin/python" || true; fi
  if [ -z "$python_bin" ] && [ -r "$agent_dir/python-path" ]; then
    IFS= read -r saved_python < "$agent_dir/python-path" || true
    try_python "${saved_python:-}" || true
  fi
  if [ -z "$python_bin" ]; then try_python "$(command -v python3 || true)" || true; fi
  if [ -z "$python_bin" ] && [ -r "$HOME/.conda/environments.txt" ]; then
    while IFS= read -r environment || [ -n "$environment" ]; do
      if try_python "${environment%$'\r'}/bin/python"; then break; fi
    done < "$HOME/.conda/environments.txt"
  fi
  for candidate in "$HOME/miniconda3/bin/python" "$HOME/anaconda3/bin/python" "$HOME/miniforge3/bin/python" "$HOME/mambaforge/bin/python"; do
    [ -z "$python_bin" ] || break
    try_python "$candidate" || true
  done
  if [ -z "$python_bin" ]; then
    printf '%s\n' 'No Python 3.10+ found. Set BRIMDECK_PYTHON to your Conda or virtual environment Python executable.' >&2
    exit 21
  fi
fi
# Store an absolute executable path so background starts do not depend on PATH
# or an activated terminal. Do not replace or upgrade the system interpreter.
python_bin="$("$python_bin" -c 'import sys; print(sys.executable)')"
mkdir -p "$agent_dir" "$unit_dir"
cp "$source_dir/agent.py" "$agent_dir/agent.py"
chmod 700 "$agent_dir"
if [ -z "${CODEX_HOME:-}" ] && [ -r "$agent_dir/codex-home" ]; then
  IFS= read -r CODEX_HOME < "$agent_dir/codex-home"
  export CODEX_HOME
fi
"$python_bin" "$agent_dir/agent.py" install-hooks
(umask 077; printf '%s\n' "$python_bin" > "$agent_dir/python-path")

# Quote systemd's ExecStart independently of shell quoting.
"$python_bin" - "$agent_dir/agent.py" "$unit_dir/brimdeck-codex.service" <<'PY'
import json, os, pathlib, shutil, sys
script, unit = sys.argv[1:]
python = sys.executable
def quote(value):
    return json.dumps(value.replace('%', '%%'), ensure_ascii=False)
port = int(os.environ.get('BRIMDECK_COLLECTOR_PORT', '8765'))
if not 1 <= port <= 65535:
    raise ValueError('Invalid collector port')
lines = ['[Unit]', 'Description=BrimDeck remote Codex collector', '', '[Service]', 'Type=simple',
         'ExecStart=' + quote(python) + ' ' + quote(script) + ' serve --port ' + str(port),
         'Restart=on-failure', 'RestartSec=5', 'UMask=0077']
if os.environ.get('CODEX_HOME'):
    lines.append('Environment=' + quote('CODEX_HOME=' + os.environ['CODEX_HOME']))
    pathlib.Path(script).with_name('codex-home').write_text(
        str(pathlib.Path(os.environ['CODEX_HOME']).expanduser().resolve()) + '\n')
if os.environ.get('BRIMDECK_STATE_HOME'):
    lines.append('Environment=' + quote('BRIMDECK_STATE_HOME=' + os.environ['BRIMDECK_STATE_HOME']))
# A service does not inherit the terminal's network proxy. Keep the small,
# private environment file across SSH reinstalls that have no proxy variables.
proxy_file = pathlib.Path(script).parent / 'network.env'
proxy_keys = ('HTTPS_PROXY', 'HTTP_PROXY', 'ALL_PROXY', 'NO_PROXY', 'https_proxy', 'http_proxy', 'all_proxy', 'no_proxy')
proxies = {key: os.environ[key] for key in proxy_keys if os.environ.get(key)}
if proxies:
    fd = os.open(proxy_file, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
    os.fchmod(fd, 0o600)
    with os.fdopen(fd, 'w') as stream:
        stream.write('\n'.join(key + '=' + json.dumps(value, ensure_ascii=False) for key, value in proxies.items()) + '\n')
lines += ['', '[Install]', 'WantedBy=default.target', '']
pathlib.Path(unit).write_text('\n'.join(lines))
PY
if systemctl --user daemon-reload && systemctl --user enable --now brimdeck-codex.service && systemctl --user restart brimdeck-codex.service; then
  printf 'Collector installed on 127.0.0.1:%s. Review the observer hooks using /hooks in Codex.\n' "$collector_port"
elif [ "${BRIMDECK_AUTOSTART:-0}" = 1 ]; then
  collector_log=$(mktemp "$agent_dir/collector.XXXXXX")
  (umask 077; exec nohup "$python_bin" "$agent_dir/agent.py" serve --port "$collector_port") > "$collector_log" 2>&1 < /dev/null &
  collector_pid=$!
  started=0
  for attempt in {1..50}; do
    kill -0 "$collector_pid" 2>/dev/null || break
    if grep -Eq '^SessionMonitor collector listening on 127\.0\.0\.1:[0-9]+$' "$collector_log"; then
      started=1
      break
    fi
    sleep 0.1
  done
  mv -f -- "$collector_log" "$agent_dir/collector.log"
  if [ "$started" = 0 ]; then
    kill "$collector_pid" 2>/dev/null || true
    printf '%s\n' 'Collector failed to start. Check the port and collector.log.' >&2
    exit 22
  fi
  printf '%s\n' 'Collector started without systemd. Review the observer hooks using /hooks in Codex.'
else
  printf '%s\n' 'User systemd is unavailable. Start the collector in a persistent terminal:'
  printf '%q %q serve --port %q\n' "$python_bin" "$agent_dir/agent.py" "$collector_port"
fi
