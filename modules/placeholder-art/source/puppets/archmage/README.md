# archmage (cloth test character)

A caped, floor-length-robed, long-bearded figure in the Wizardry Delve style,
made on 2026-12-02 to exercise cloth and hair in the VDTM quality report. The
existing archetypes have no cape and only one long robe.

Prompt, style, colours, seeds and the pick are in `generation.json`
(template `humanoid-armsclear`, style `retro-dark-fantasy`, seed 1001 of
1001-1003). Prompt guidance followed: rusty-tales
`modules/wizardry-art/source/README.md` and
`.claude/skills/puppet-pipeline/SKILL.md` (the subject says what it is; ask
robed figures for close-fitting sleeves).

Rebuild, from the rusty-tales root, with puppet-studio checked out beside it (GPU steps ran on the GPU lab, wrapped in
`art-tools usage run`):

```bash
../puppet-studio/bin/puppet-studio generate modules/placeholder-art/source/puppets/archmage --from-record --comfy 192.168.1.20:8188
../puppet-studio/bin/puppet-studio pick modules/placeholder-art/source/puppets/archmage --seed 1001 --prune
../puppet-studio/bin/puppet-studio orbit guide modules/placeholder-art/source/puppets/archmage --template lineup-front --pitch 25 --hands open --spread 4 --subject "..."
../puppet-studio/bin/puppet-studio orbit run modules/placeholder-art/source/puppets/archmage --comfy 192.168.1.20:8188
../puppet-studio/bin/puppet-studio orbit bank modules/placeholder-art/source/puppets/archmage
../puppet-studio/bin/puppet-studio orbit vdtm-proxy modules/placeholder-art/source/puppets/archmage --comfy 192.168.1.20:8188
(cd studio && python -m puppet_studio.orbit_vdtm_report /home/agent/dev/rusty-tales/modules/placeholder-art/source/puppets/archmage)
```

`orbit guide` needs `--template lineup-front`: the painting's own template,
`humanoid-armsclear`, has no 3D skeleton and the command refuses it. The
orbit subject used is in `orbit/prompt.txt`.

`orbit_views.png` shows the front, right, back and left cutouts;
`vdtm_frames.png` shows rest, walk and attack through the reference renderer.

The proxy was rebuilt on 2026-12-02 with the current pipeline (commit 8d04146):
pitch-corrected views, `h/160` remesh, raw surface thickened by one voxel, and
every facing refined at alignment. From the rusty-tales root, with puppet-studio checked out beside it:

```bash
PUPPET_STUDIO_COMFY=192.168.1.20:8188 ../puppet-studio/bin/puppet run modules/placeholder-art/source/puppets/archmage proxy-mesh
../puppet-studio/bin/puppet run modules/placeholder-art/source/puppets/archmage rig         # writes orbit/vdtm/report.json
../puppet-studio/bin/puppet run modules/placeholder-art/source/puppets/archmage vdtm-pack   # build/vdtm.rvdtm, shown in the Studio
```

`../puppet-studio/bin/puppet run modules/placeholder-art/source/puppets/archmage proxy-mesh -- --remesh-only --voxel-div N --thicken T`
tries another remesh on the kept `orbit/vdtm/proxy_raw.glb` with no GPU.

The first proxy, kept as a specimen of two faults and not as a benchmark,
stayed in puppet-studio's `workspace/specimens/archmage_vdtm_pinned_h96/`: its
mesh is aligned back to front (yaw 163; the painted front lands on the cloak)
and its cloak is perforated by the `h/96` remesh. `alignment_before_after.png`
and `before_after_attack.png` show both.
`orbit/vdtm/cloth.json` declares the cloth pieces.
