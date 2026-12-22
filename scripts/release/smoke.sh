#!/usr/bin/env bash
# Checks a packaged Tales release the way an outside author meets it:
#
#   scripts/release/smoke.sh <archive-dir> <version> <rid>
#
# <archive-dir> holds rusty-tales-<version>-<rid>.tar.gz and its .sha256, as
# the release workflow makes them. The script serves them and the launchers
# from a local mirror laid out like GitHub Releases (HTTP where Python 3 runs,
# file:// otherwise), installs `tales` with the public installer
# (install-tales.sh, or install-tales.ps1 under Windows PowerShell),
# then stops the mirror and puts stubs that refuse to run (and are checked
# for at the end) first on PATH for Node.js, npx, the .NET SDK, rusty and
# any other tsc. With only the installed release, it then:
#
#   - makes a workspace from a kit and checks it pins this release,
#   - checks the release is a window build (product.json's renderer output),
#   - checks a command on a workspace pinned to another release is handed to
#     that release (which, offline, it can't fetch),
#   - gives the ruleset a TypeScript script, checks a type error comes back as
#     the bundled compiler's script.ts2322, fixes it and validates,
#   - builds, plays the kit's smoke script, and exports,
#   - checks the packed ruleset carries the compiled script and not its .ts,
#     and plays the campaign against the packed modules alone,
#   - exports the workspace as a browser page and checks the page carries and
#     lists the campaign and isn't a playtest page (not that a browser plays it),
#   - starts the desktop player on the workspace and checks it opens a
#     window and stays up, saving a screenshot as player.png in the work
#     folder: on Windows a window the release's processes own; on macOS (or
#     Linux with a display) the player still up with no host error. On Linux
#     with no display it checks only that the player asks for a window, and on
#     a Windows machine where neither Vulkan nor DX12 makes a device only that
#     it asks for one, and says so. A Windows machine with no GPU (GitHub's
#     runners) draws with DX12 on WARP, so it sees the window too.
#
# Run in CI by .github/workflows/release.yml; needs bash, curl, tar and sed,
# and Git Bash on Windows.
set -euo pipefail

archives=$(cd "$1" && pwd)
version=$2
rid=$3
repo=$(cd "$(dirname "$0")/../.." && pwd)
work=${RUNNER_TEMP:-$(mktemp -d)}/tales-smoke

fail() {
  echo "smoke: $*" >&2
  exit 1
}

step() {
  echo "smoke: $*"
}

case "$rid" in
  win-x64) windows=1; exe=.exe ;;
  *) windows=0; exe= ;;
esac

native() {
  if [ "$windows" = 1 ]; then cygpath -w "$1"; else printf '%s' "$1"; fi
}

[ ! -e "$work" ] || fail "$work already exists; remove it or set RUNNER_TEMP elsewhere."
mkdir -p "$work/mirror/tales-v$version" "$work/bin"
name="rusty-tales-$version-$rid"
cp "$archives/$name.tar.gz" "$archives/$name.tar.gz.sha256" "$work/mirror/tales-v$version/"
cp "$repo/scripts/release/tales.sh" "$repo/scripts/release/tales.ps1" "$work/mirror/"

# Serve the mirror over HTTP, as GitHub does, where Python 3 runs; elsewhere
# (a Windows machine with only the Store's python alias) read it as file://,
# which curl and Windows PowerShell both fetch.
server=""
python=$(command -v python3 || command -v python || true)
if [ -n "$python" ] && "$python" -c 'import http.server' > /dev/null 2>&1; then
  port=$("$python" -c 'import socket; s = socket.socket(); s.bind(("127.0.0.1", 0)); print(s.getsockname()[1])')
  "$python" -m http.server "$port" --bind 127.0.0.1 --directory "$(native "$work/mirror")" > "$work/mirror.log" 2>&1 &
  server=$!
  trap 'kill "$server" 2> /dev/null || true' EXIT
  for _ in $(seq 1 50); do
    kill -0 "$server" 2> /dev/null || fail "the release mirror didn't start: $(cat "$work/mirror.log")"
    curl -fsS "http://127.0.0.1:$port/tales-v$version/$name.tar.gz.sha256" > /dev/null 2>&1 && break
    sleep 0.2
  done
  mirror="http://127.0.0.1:$port"
elif [ "$windows" = 1 ]; then
  mirror="file:///$(cygpath -m "$work/mirror")"
else
  mirror="file://$work/mirror"
fi

export TALES_RELEASES="$mirror"
export TALES_CACHE
TALES_CACHE=$(native "$work/cache")

step "installing Tales $version with the public installer from $mirror"
if [ "$windows" = 1 ]; then
  # Windows PowerShell 5.1, which every Windows has, as an author's would run it.
  powershell=$(command -v powershell || command -v pwsh) || fail "no PowerShell found."
  TALES_LAUNCHER_URL="$mirror/tales.ps1" "$powershell" -NoProfile -ExecutionPolicy Bypass -File "$(native "$repo/scripts/install-tales.ps1")" -Version "$version" -BinDir "$(native "$work/bin")"
  tales() { "$work/bin/tales.cmd" "$@"; }
  # The installer adds its folder to the user PATH, as it should for an author;
  # take this throwaway one back out so the machine's PATH is left as it was.
  "$powershell" -NoProfile -Command "\$bin = '$(native "$work/bin")'; \$kept = ([Environment]::GetEnvironmentVariable('Path', 'User') -split ';') | Where-Object { \$_ -ne \$bin }; [Environment]::SetEnvironmentVariable('Path', (\$kept -join ';'), 'User')"
else
  TALES_LAUNCHER_URL="$mirror/tales.sh" TALES_BIN_DIR="$work/bin" sh "$repo/scripts/install-tales.sh" "$version"
  tales() { "$work/bin/tales" "$@"; }
fi

release="$work/cache/pairs/$version"
[ -x "$release/typescript/tsc$exe" ] || fail "the installed release has no typescript/tsc$exe."

step "going offline: taking the mirror away, and putting stubs that refuse to run first on PATH for node, npx, dotnet, rusty and tsc"
if [ -n "$server" ]; then
  kill "$server"
  wait "$server" 2> /dev/null || true
  trap - EXIT
fi
mv "$work/mirror" "$work/mirror.gone"
mkdir -p "$work/blocked"
blocked_log="$work/blocked.log"
for tool in node npx dotnet rusty tsc; do
  printf '#!/bin/sh\necho "%s $*" >> "%s"\necho "smoke: %s is not available on a clean machine" >&2\nexit 97\n' "$tool" "$blocked_log" "$tool" > "$work/blocked/$tool"
  chmod +x "$work/blocked/$tool"
  if [ "$windows" = 1 ]; then
    printf '@echo %s %%* >> "%s"\r\n@echo smoke: %s is not available on a clean machine 1>&2\r\n@exit /b 97\r\n' "$tool" "$(native "$blocked_log")" "$tool" > "$work/blocked/$tool.cmd"
  fi
done
export PATH="$work/blocked:$work/bin:$PATH"
unset DOTNET_ROOT DOTNET_ROOT_X64 DOTNET_HOST_PATH NODE_PATH

cd "$work"
reported=$(tales --version)
case "$reported" in
  *"$version"*) ;;
  *) fail "tales --version says $reported, not $version." ;;
esac

step "making a workspace from the tactical-dungeon kit"
tales workspace new smoke --kit tactical-dungeon
cd smoke
tr -d '\n\r ' < tales.json | grep -q "\"tales\":{\"version\":\"$version\"}" || fail "the new workspace doesn't pin Tales $version: $(cat tales.json)"

step "handing a command on a workspace pinned to another release to that release"
# A copy pinned to a release this machine doesn't have (and, offline, can't
# fetch): this release's CLI hands the command back to the launcher, which
# then tries to fetch the pinned one. Options come before the subcommand, as
# the CLI allows.
mkdir -p "$work/elsewhere"
sed "s/\"version\": *\"$version\"/\"version\": \"9.9.9\"/" tales.json > "$work/elsewhere/tales.json"
grep -q '"9.9.9"' "$work/elsewhere/tales.json" || fail "couldn't pin the copy to 9.9.9: $(cat "$work/elsewhere/tales.json")"
if (cd "$work" && tales workspace --json build elsewhere) > "$work/handoff.txt" 2>&1; then
  fail "a workspace pinned to 9.9.9 built with Tales $version: $(cat "$work/handoff.txt")"
fi
grep -q "Tales 9.9.9" "$work/handoff.txt" || fail "the launcher didn't go for Tales 9.9.9: $(cat "$work/handoff.txt")"
# --version inside that workspace describes the release it uses, not the default.
if (cd "$work/elsewhere" && tales --version --json) > "$work/handoff-version.txt" 2>&1; then
  fail "--version in a workspace pinned to 9.9.9 answered for another release: $(cat "$work/handoff-version.txt")"
fi
grep -q "Tales 9.9.9" "$work/handoff-version.txt" || fail "--version didn't go for Tales 9.9.9: $(cat "$work/handoff-version.txt")"

step "giving the ruleset a TypeScript script"
rules=modules/smoke-rules
mkdir -p "$rules/scripts"
sed -e 's|"requires": \[\],|"requires": [],\
  "scripts": { "files": ["scripts/rules.ts"], "state": { "rests": 0 } },|' "$rules/module.json" > "$rules/module.json.new"
mv "$rules/module.json.new" "$rules/module.json"
printf 'scripts/*.ts\n' >> "$rules/.rusty-exclude"
printf 'const restBonus: number = "two";\non("signal:rested", (_payload, state) => {\n    set("rests", state.rests + restBonus);\n});\n' > "$rules/scripts/rules.ts"
if tales module validate "$rules" > "$work/type-error.txt" 2>&1; then
  fail "a type error in rules.ts validated: $(cat "$work/type-error.txt")"
fi
grep -q "script.ts2322" "$work/type-error.txt" || fail "the type error didn't come back as script.ts2322: $(cat "$work/type-error.txt")"
sed -e 's/restBonus: number = "two"/restBonus: number = 2/' "$rules/scripts/rules.ts" > "$rules/scripts/rules.ts.new"
mv "$rules/scripts/rules.ts.new" "$rules/scripts/rules.ts"
tales module validate "$rules"

step "building, playing and exporting"
tales workspace build
tales play --campaign modules/smoke --modules modules --script scripts/smoke.txt --seed 1 --fail-on-refusal > /dev/null
tales workspace export

step "checking the packed ruleset carries compiled scripts and no TypeScript"
"$release/bin/rusty$exe" inspect-content "$(native "$PWD/exports/smoke-rules-0.1.0.rpak")" > "$work/rules-contents.json"
grep -q '"scripts/out/rules.js"' "$work/rules-contents.json" || fail "the packed ruleset has no scripts/out/rules.js."
! grep -q '"scripts/rules.ts"' "$work/rules-contents.json" || fail "the packed ruleset still carries scripts/rules.ts."
tales play --campaign modules/smoke --modules exports --script scripts/smoke.txt --seed 1 --fail-on-refusal > /dev/null

step "exporting the workspace as a browser page"
tales workspace export --web site
[ -f site/index.html ] || fail "the browser export has no index.html."
[ -f site/modules/smoke-0.1.0.rpak ] || fail "the browser export doesn't carry the campaign."
tr -d '\n\r ' < site/product-bootstrap.json | grep -q '"containers":\["modules/smoke' \
  || fail "the page's bootstrap doesn't list the campaign: $(cat site/product-bootstrap.json)"
! tr -d '\n\r ' < site/product-bootstrap.json | grep -q '"liveDebug":true' || fail "the release's page is a playtest page."

# On Windows and macOS the player writes its host's output to last-run.log in
# its data directory, not just the console (rusty-engine #11957 on macOS).
player_log() {
  if [ "$windows" = 1 ] && [ -f "${LOCALAPPDATA:-}/rusty-tales/last-run.log" ]; then
    printf '\n--- %s ---\n' "$LOCALAPPDATA/rusty-tales/last-run.log"
    cat "$LOCALAPPDATA/rusty-tales/last-run.log"
  elif [ "$rid" = osx-arm64 ] && [ -f "$HOME/Library/Application Support/rusty-tales/last-run.log" ]; then
    printf '\n--- %s ---\n' "$HOME/Library/Application Support/rusty-tales/last-run.log"
    cat "$HOME/Library/Application Support/rusty-tales/last-run.log"
  fi
}

step "checking the release draws in a window of its own"
"$release/bin/rusty$exe" unpack-content "$(native "$release/product.rpak")" --output "$(native "$work/product")" > /dev/null
tr -d '\n\r ' < "$work/product/product.json" | grep -q '"renderer":{"output":"window"' \
  || fail "the release isn't a window build: $(grep -o '"output": *"[a-z]*"' "$work/product/product.json")"
if [ "$rid" = osx-arm64 ]; then
  tr -d '\n\r ' < "$work/product/product.json" | grep -q '"windowUi":"chromium"' \
    || fail "the macOS release must use Chromium window UI: $(grep -o '"windowUi": *"[a-z]*"' "$work/product/product.json")"
fi

step "starting the desktop player on the workspace"
tales workspace launch > "$work/launch.log" 2>&1 &
launch=$!
# Chromium on a cold macOS VM initializes its persistent CEF profile asynchronously
# before creating the UI page (rusty-engine #11950); give it time to draw the menu.
wait_seconds=20
if [ "$rid" = osx-arm64 ]; then
  wait_seconds=55
fi
for _ in $(seq 1 "$wait_seconds"); do
  kill -0 "$launch" 2> /dev/null || break
  sleep 1
done
if [ "$rid" = linux-x64 ] && [ -z "${DISPLAY:-}${WAYLAND_DISPLAY:-}" ]; then
  # No display: the player must fail asking for one; a streaming build keeps running instead.
  if kill -0 "$launch" 2> /dev/null; then
    pkill -f "$release/" || true
    kill "$launch" 2> /dev/null || true
    wait "$launch" 2> /dev/null || true
    fail "the player kept running with no display, so it isn't drawing in a window: $(cat "$work/launch.log")"
  fi
  wait "$launch" 2> /dev/null || true
  grep -q "WAYLAND_DISPLAY nor WAYLAND_SOCKET nor DISPLAY is set" "$work/launch.log" \
    || fail "the player didn't ask for a window: $(cat "$work/launch.log")"
  step "no display here: checked the player asks for a window, not that it shows one"
  launch=""
elif ! kill -0 "$launch" 2> /dev/null; then
  wait "$launch" || true
  # Only the host's own words for "no device at all": a host that fell back to
  # DX12 (WARP on a runner with no GPU) quotes Vulkan's "no wgpu adapter" in a
  # line saying what it draws with, and then shows its window.
  if [ "$windows" = 1 ] && player_log | grep -q "neither Vulkan nor DX12 made a device"; then
    # The window build got as far as asking for a graphics device.
    step "no graphics device here: checked the window build starts and asks for one, not that it shows a window"
    launch=""
  else
    fail "the player exited within $wait_seconds seconds: $(cat "$work/launch.log")$(player_log)"
  fi
fi

if [ -z "$launch" ]; then
  : # already exited, asking for a display or a graphics adapter
elif [ "$windows" = 1 ]; then
  # A window the release's own processes own, and a screenshot of the screen it's on.
  # (The host writes its output to last-run.log, not the console, on Windows.)
  window=$("$powershell" -NoProfile -Command "
    \$release = '$(native "$release")'
    \$owned = Get-Process | Where-Object { \$_.Path -and \$_.Path.StartsWith(\$release, [StringComparison]::OrdinalIgnoreCase) -and \$_.MainWindowHandle -ne 0 }
    Add-Type -AssemblyName System.Windows.Forms, System.Drawing
    \$screen = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    \$shot = New-Object System.Drawing.Bitmap \$screen.Width, \$screen.Height
    [System.Drawing.Graphics]::FromImage(\$shot).CopyFromScreen(\$screen.Location, [System.Drawing.Point]::Empty, \$screen.Size)
    \$shot.Save('$(native "$work/player.png")')
    \$owned | ForEach-Object { \$_.ProcessName + ': ' + \$_.MainWindowTitle }")
  [ -n "$window" ] || fail "the player opened no window; screenshot in $work/player.png$(player_log)"
  step "the player's window: $window (screenshot in $work/player.png)"
  # A child already on its way out "could not be terminated"; the check is done, so that's no failure.
  taskkill //F //T //PID "$(cat "/proc/$launch/winpid")" > /dev/null 2>&1 || true
else
  # macOS, or Linux with a display: the player is still up with no host error,
  # and a screenshot of the screen shows its window.
  if grep -q "^Error:" "$work/launch.log"; then
    fail "the player reported an error: $(cat "$work/launch.log")$(player_log)"
  fi
  if [ "$rid" = osx-arm64 ]; then
    screencapture -x "$work/player.png" || true
  elif command -v import > /dev/null; then
    import -window root "$work/player.png" || true
  fi
  step "the player is up with no errors (screenshot in $work/player.png)"
  if [ -s "$work/launch.log" ]; then
    echo "--- launch.log ---"
    cat "$work/launch.log"
  fi
  player_log
  pkill -f "$release/" || true
  kill "$launch" 2> /dev/null || true
fi

if [ -n "$launch" ]; then
  wait "$launch" 2> /dev/null || true
fi

[ ! -s "$blocked_log" ] || fail "something ran a tool a clean machine doesn't have: $(cat "$blocked_log")"
step "Tales $version ($rid) installed and ran on its own."
