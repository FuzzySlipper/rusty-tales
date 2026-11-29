#!/usr/bin/env bash
# Paint candidate enemies and weapons from puppet-studio templates (needs a ComfyUI host; check `art-tools status`).
# usage: modules/wizardry-art/source/puppets/regenerate.sh HOST:PORT   (from the repository root)
# Then pick with rebuild.sh, or rank new candidates first: puppet-studio pick <char> --score --weapon-seed N
set -euo pipefail
PS=${PUPPET_STUDIO:-../puppet-studio}/bin/puppet-studio
W=modules/wizardry-art/source/puppets
HOST=$1
STYLE=retro-dark-fantasy

$PS generate "$W/bone_guard" --template humanoid-armsclear --style $STYLE --name "Wizardry Delve: Bone Guard" --comfy "$HOST" --seeds 9101,9102,9103 \
  --subject "undead skeleton warrior, yellowed cracked bones and grinning skull with hollow dark eye sockets, bony ribcage under a rotted blackened chainmail shirt, rusted iron shoulder plates, tattered dark crimson tabard, bony arms and bony legs, skeletal bony hands" \
  --colour head=#d8ceb0 --colour skin=#cec4a6 --colour torso=#363840 --colour belt=#3e2a1c --colour tabard=#601e20 \
  --colour thigh=#beb496 --colour shin=#c4ba9c --colour upperarm=#c0b698 --colour forearm=#c8bea0 --colour pauldron=#625242 \
  --weapon-kind sword --weapon-seeds 9501,9502 \
  --weapon-subject "notched rusty iron longsword with a pitted blade, a corroded crossguard and a grip wrapped in rotting black leather" \
  --weapon-colour blade=#786858 --weapon-colour handle=#3c2e24 --weapon-colour guard=#605040

$PS generate "$W/dread_knight" --template humanoid-armsclear --style $STYLE --name "Wizardry Delve: Dread Knight" --comfy "$HOST" --seeds 9201,9202,9203 \
  --subject "towering dread knight in spiked blackened full plate armour, closed horned great helm with a narrow visor slit glowing faint red, ragged deep purple surcoat, black chainmail skirt, armoured gauntlets and sabatons" \
  --colour head=#3e404a --colour skin=#42444e --colour torso=#2a2c34 --colour belt=#3c2220 --colour tabard=#361e42 \
  --colour thigh=#34363e --colour shin=#26282e --colour upperarm=#3a3c46 --colour forearm=#484a56 --colour pauldron=#545864 \
  --weapon-kind greatsword --weapon-seeds 9601,9602 \
  --weapon-subject "huge blackened steel greatsword with a long broad blade, a spiked black iron crossguard and a long dark leather grip" \
  --weapon-colour blade=#464a56 --weapon-colour handle=#2a2020 --weapon-colour guard=#32343c

$PS generate "$W/cultist" --template humanoid-armsclear --style $STYLE --name "Wizardry Delve: Shadow Cultist" --comfy "$HOST" --seeds 9301,9302,9303 \
  --subject "hooded dark cultist priest in long tattered blood-red robes with close-fitting sleeves, deep hood over a gaunt pale face with sunken eyes, black sash with a tarnished brass skull amulet, pale bony hands" \
  --colour head=#541216 --colour skin=#b8a490 --colour torso=#761a1e --colour belt=#20181c --colour tabard=#6c181c \
  --colour thigh=#6c181c --colour shin=#361416 --colour upperarm=#741a1e --colour forearm=#661618 --colour pauldron=#801e22 \
  --weapon-kind staff --weapon-seeds 9701,9702 \
  --weapon-subject "gnarled black wooden ritual staff topped with a yellowed human skull bound in rusty wire, with a red cloth ribbon" \
  --weapon-colour handle=#2c2420 --weapon-colour head=#c8be96

$PS generate "$W/gargoyle" --template beast-crouched-winged --style $STYLE --name "Wizardry Delve: Crypt Gargoyle" --comfy "$HOST" --seeds 9401,9402,9403 \
  --subject "stone gargoyle demon, cracked grey granite skin, horned snarling demonic head with glowing amber eyes, bat wings, muscular stone arms, clawed stone feet, mossy weathered stone"
