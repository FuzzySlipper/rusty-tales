#!/usr/bin/env bash
# Records an exact-step video clip from a crew playtest session of the Game.
#
#   scripts/playtest-clip.sh SESSION OUT.mp4 FRAMES [STEP_MS]
#
# Holds the session's time, then for each frame advances STEP_MS (default 66,
# four of the Game's 60 Hz steps) and captures the page, so every frame shows a known
# simulation step and the clip plays at real speed. Drive the game between
# clips with live-debug `tales.*` commands or `playtest browser ... click`.
# (The playtest `record` op needs a product-side `playtest.action` adapter,
# which the Game doesn't register.)
#
# Note: When capturing directly via an external Playwright browser against a
# `rusty dev` stream URL, start `rusty dev start --live-debug` WITHOUT
# `--headless` so its internal headless Chromium client does not compete with
# Playwright's viewport aspect ratio on the same stream surface (#11723).
set -euo pipefail

if [[ $# -lt 3 ]]; then
  sed -n '2,11p' "$0"
  exit 2
fi

session=$1
out=$2
frames=$3
step_ms=${4:-66}
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

playtest assist "$session" --json '{"op":"time","mode":"manual"}' > /dev/null
for ((i = 0; i < frames; i++)); do
  playtest assist "$session" --json "{\"op\":\"advance\",\"ms\":$step_ms}" > /dev/null
  playtest capture "$session" | python3 -I -c '
import json, sys
d = json.load(sys.stdin)
correlation = d.get("frame_correlation")
if correlation != "frame-sequence":
    print("warning: capture", d.get("capture_id"), "is", correlation, file=sys.stderr)
print(d["observation"]["path"])
' >> "$work/frames.txt"
done

seconds=$(python3 -I -c "print($step_ms / 1000)")
while read -r frame; do
  printf "file '%s'\nduration %s\n" "$frame" "$seconds"
done < "$work/frames.txt" > "$work/list.ffc"
printf "file '%s'\n" "$(tail -1 "$work/frames.txt")" >> "$work/list.ffc"
ffmpeg -loglevel error -y -f concat -safe 0 -i "$work/list.ffc" \
  -vf "fps=15,format=yuv420p" -c:v libx264 -crf 18 -movflags +faststart "$out"
echo "$out: $frames frames, $(wc -l < "$work/frames.txt") captured"
