#!/usr/bin/env bash
# Runs the Tales Workbench as a systemd user service: one Studio for every
# module in modules/ (plus any --modules <dir> roots such as ../tales-shorts/modules),
# each at http://HOST:4173/m/<id>/ with a module menu.
#
#   scripts/workbench-service.sh install [--port N] [--host ADDR]
#       Writes ~/.config/systemd/user/rusty-tales-workbench.service and starts it
#       (default port 4173, host 0.0.0.0 so the LAN can open it; the playtest
#       games and puppet-studio it starts then listen on the LAN too).
#   scripts/workbench-service.sh restart    Rebuilds the CLI and restarts; run after Workbench or Core changes.
#   scripts/workbench-service.sh status     Shows the unit and its last log lines.
#   scripts/workbench-service.sh run ...    What the unit runs: publish the CLI, then serve.
#
# Module files reload from disk with the Studio's Reload button; only code
# changes need a restart. The CLI is published into its own folder so builds
# in the checkout don't swap files under the running server.
set -euo pipefail

repo=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
unit=rusty-tales-workbench.service
out=${XDG_DATA_HOME:-$HOME/.local/share}/rusty-tales-workbench

case "${1:-}" in
  install)
    shift
    port=4173
    host=0.0.0.0
    extra_modules=()
    while [[ $# -gt 0 ]]; do
      case "$1" in
        --port) port=$2; shift 2 ;;
        --host) host=$2; shift 2 ;;
        --modules) extra_modules+=(--modules "$2"); shift 2 ;;
        *) echo "Unknown option '$1'." >&2; exit 2 ;;
      esac
    done
    mkdir -p "$HOME/.config/systemd/user"
    cat > "$HOME/.config/systemd/user/$unit" <<EOF
[Unit]
Description=Rusty Tales Workbench (every module in $repo/modules)
After=network-online.target
Wants=network-online.target

[Service]
Type=simple
Environment=DOTNET_ROOT=%h/.dotnet
Environment=PATH=%h/.dotnet:%h/.local/bin:/usr/local/bin:/usr/bin:/bin
WorkingDirectory=$repo
ExecStart=$repo/scripts/workbench-service.sh run --modules $repo/modules ${extra_modules[*]} --host $host --port $port
Restart=on-failure
RestartSec=5

[Install]
WantedBy=default.target
EOF
    systemctl --user daemon-reload
    systemctl --user enable --now "$unit"
    echo "Installed $unit: http://$( [[ $host == 0.0.0.0 ]] && echo 127.0.0.1 || echo "$host" ):$port/"
    ;;
  restart)
    systemctl --user restart "$unit"
    ;;
  status)
    systemctl --user --no-pager status "$unit" || true
    ;;
  run)
    shift
    dotnet publish "$repo/src/RustyTales.Cli/RustyTales.Cli.csproj" -c Release -o "$out" --nologo -v quiet -m:2
    exec dotnet "$out/tales.dll" workbench --no-open "$@"
    ;;
  *)
    sed -n '2,15p' "$0"
    exit 2
    ;;
esac
