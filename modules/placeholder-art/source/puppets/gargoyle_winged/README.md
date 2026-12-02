# gargoyle_winged (winged biped test character)

The Wizardry Delve gargoyle orbited again on 2026-12-02 for rusty-goldbox
#11339, on the `winged_biped` rig's own guide (a crouched mannequin with bat
wings) in place of the shared standing humanoid guide it was first made on.

`source.png` is the picked Tales painting, copied from rusty-tales
`modules/wizardry-art/source/puppets/gargoyle/source.png`; its prompt, style
and seed are in that folder's `generation.json`. The orbit subject is in
`orbit/prompt.txt`.

Rebuild, from the rusty-tales root, with puppet-studio checked out beside it (GPU steps on the GPU lab, wrapped in
`art-tools usage run`):

```bash
../puppet-studio/bin/puppet-studio orbit guide modules/placeholder-art/source/puppets/gargoyle_winged --rig winged_biped --pitch 25 --subject "stone gargoyle demon, ..."
../puppet-studio/bin/puppet-studio orbit run modules/placeholder-art/source/puppets/gargoyle_winged --comfy 192.168.1.20:8188
../puppet-studio/bin/puppet-studio orbit bank modules/placeholder-art/source/puppets/gargoyle_winged
../puppet-studio/bin/puppet-studio orbit vdtm-proxy modules/placeholder-art/source/puppets/gargoyle_winged --rig winged_biped --comfy 192.168.1.20:8188
(cd studio && python -m puppet_studio.orbit_vdtm_report /home/agent/dev/rusty-tales/modules/placeholder-art/source/puppets/gargoyle_winged)
```

The video model copies the guide mannequin's wing outline closely. A first
guide with plain disc wings came back with disc wings (and the best view
agreement, 82%); the bat-wing guide used here looks right and agrees less
(73%). The old orbit at four mesh resolutions stayed in puppet-studio's
`workspace/gargoyle_sweep/`.

`orbit_views.png` and `vdtm_frames.png` are proofs.
