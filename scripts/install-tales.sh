#!/bin/sh
# Install the `tales` command, which runs prebuilt Tales releases: no .NET SDK,
# Node.js, rusty or Tales checkout needed.
#
#   curl -fsSL https://raw.githubusercontent.com/FuzzySlipper/rusty-tales/main/scripts/install-tales.sh | sh
#   curl -fsSL .../install-tales.sh | sh -s -- 0.1.0
#
# Puts scripts/release/tales.sh in ~/.local/bin as `tales` (TALES_BIN_DIR
# elsewhere) and installs the newest Tales release (or the version given) into
# the Tales cache as the default. A workspace's tales.json pin picks its own
# release; `tales` fetches a pinned release the first time it's needed.
# On Windows, use install-tales.ps1.
set -eu

bin=${TALES_BIN_DIR:-$HOME/.local/bin}
launcher=${TALES_LAUNCHER_URL:-https://raw.githubusercontent.com/FuzzySlipper/rusty-tales/main/scripts/release/tales.sh}

mkdir -p "$bin"
curl -fsSL "$launcher" -o "$bin/tales.download"
chmod +x "$bin/tales.download"
mv "$bin/tales.download" "$bin/tales"
"$bin/tales" --install-release "${1:-latest}"

case ":$PATH:" in
  *":$bin:"*) ;;
  *) echo "Add $bin to PATH to run \`tales\`." ;;
esac
