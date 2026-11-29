#!/usr/bin/env bash
# Rebuild the four enemy rigs from their picked candidates and export them into wizardry-art.
# No GPU: every input is in this folder (generation.json records template, style, prompts, seeds,
# picks and fixes). Byte-reproducible. Run from the repository root.
#   modules/wizardry-art/source/puppets/rebuild.sh
# Needs ../puppet-studio (or PUPPET_STUDIO) with its core built and `bin/puppet-studio setup-measure` run once.
set -euo pipefail
PS=${PUPPET_STUDIO:-../puppet-studio}/bin/puppet-studio
D=modules/wizardry-art/source/puppets

# RTMW scores the gargoyle's right shoulder just under its floor (2.89 < 3, the wing behind it), so
# PS11 asks for a check: its point sits on the painted shoulder and is kept as a recorded fix.
$PS pick $D/bone_guard --seed 9103 --weapon-seed 9501 > /dev/null
$PS pick $D/dread_knight --seed 9202 --weapon-seed 9601 > /dev/null
$PS pick $D/cultist --seed 9301 --weapon-seed 9701 > /dev/null
$PS pick $D/gargoyle --seed 9401 --pivot r_shoulder=316,469 > /dev/null

for spec in bone_guard:0.8 gargoyle:0.69 cultist:0.98 dread_knight:1.15; do
  id=${spec%%:*}
  height=${spec##*:}
  status=$(python3 -c "import json,sys; print(json.load(open(sys.argv[1]))['status'])" "$D/$id/audit.json")
  echo "$id audit: $status"
  dotnet run --project src/RustyTales.Cli -- puppet export-sheet "$D/$id" --module modules/wizardry-art \
    --defs puppets.json --puppet --height 192 --world-height "$height" --faces right --rebake > /dev/null
done

# The Engine stages every file under modules/: drop rig build output before running the Game.
rm -rf "${D:?}"/*/build "${D:?}"/*/baked "${D:?}"/*/parts "${D:?}"/*/label_overlay.png
