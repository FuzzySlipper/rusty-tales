# dire_wolf (quadruped test character)

The first four-legged figure on Bone-Local VDTM, in the Wizardry Delve style,
made on 2026-12-02 for rusty-goldbox #11339. It uses the `quadruped` rig in
`studio/puppet_studio/orbit_vdtm_rig.py`.

A quadruped has no 2D puppet stage (no template, RTMW measure or `.clm`), so
there is no `generation.json`. `reference.json` records the style (the same
`retro-dark-fantasy` Krea 2 Turbo recipe as the other Wizardry figures), the
subject, the prompt, the seeds and the pick (2002 of 2001-2003). The drafts
are painted over the rig's own mannequin seen three-quarters on
(`mannequin.png`), which fixes the stance the orbit guide then asks for.

Rebuild, from the rusty-tales root, with puppet-studio checked out beside it (GPU steps ran on the GPU lab, wrapped in
`art-tools usage run`):

```bash
../puppet-studio/bin/puppet-studio orbit reference modules/placeholder-art/source/puppets/dire_wolf --rig quadruped --subject "..." --seeds 2001,2002,2003 --comfy 192.168.1.20:8188
../puppet-studio/bin/puppet-studio orbit reference modules/placeholder-art/source/puppets/dire_wolf --pick 2002
../puppet-studio/bin/puppet-studio orbit guide modules/placeholder-art/source/puppets/dire_wolf --rig quadruped --pitch 25
../puppet-studio/bin/puppet-studio orbit run modules/placeholder-art/source/puppets/dire_wolf --comfy 192.168.1.20:8188
../puppet-studio/bin/puppet-studio orbit bank modules/placeholder-art/source/puppets/dire_wolf
../puppet-studio/bin/puppet-studio orbit vdtm-proxy modules/placeholder-art/source/puppets/dire_wolf --voxel-div 96 --comfy 192.168.1.20:8188
../puppet-studio/bin/puppet-studio orbit vdtm-export modules/placeholder-art/source/puppets/dire_wolf --clips idle,walk,attack,recoil,death
(cd studio && python -m puppet_studio.orbit_vdtm_report /home/agent/dev/rusty-tales/modules/placeholder-art/source/puppets/dire_wolf)
```

Subject wording: say what the creature is (build, coat, head, markings, tail).
The reference prompt already asks for all four legs and the tail apart on the
green ground; the orbit prompt (`orbit/prompt.txt`) asks for a square
four-legged stance.

`--voxel-div 96` because the remesh voxel is a fraction of the mesh's height
and a wolf is about half as tall as it is long; 96 gives about the same
absolute voxel a biped gets at the default 160.

`reference_drafts.png`, `orbit_views.png`, `vdtm_frames.png` and
`dire_wolf_vdtm_clips.mp4` are proofs from the first, two-bone-leg build.

## Four-bone legs (2026-12-02, commit 5548f96)

The `quadruped` rig now has upper, lower, foot and paw bones in each leg, and
a jaw (23 bones; the jaw came in commit 85dbac2, see below). This wolf's
bank was drawn on the first, two-segment mannequin; the
rig places the missing joints along those legs when the proxy loads, so
nothing was painted again. Rebuilt with the stage runner:

```bash
../puppet-studio/bin/puppet run modules/placeholder-art/source/puppets/dire_wolf rig
../puppet-studio/bin/puppet run modules/placeholder-art/source/puppets/dire_wolf vdtm-pack -- --clips idle,walk,attack,recoil,death
../puppet-studio/bin/puppet run modules/placeholder-art/source/puppets/dire_wolf vdtm-export -- --name dire_wolf
```

`build/vdtm.rvdtm` and `export/` are the current asset. `legs_before_after.mp4` plays every clip with the old
legs above the new ones, from the side and three-quarters on.

## Jaw (2026-12-02)

The rig cuts a lower jaw out of the head along the lips and opens it in the
attack. It works well here because the painting has a snarl, so the 3D model
left a groove between the lips. For a new biting creature, ask the reference
for parted jaws with the teeth showing; a mouth painted shut gives a fused
muzzle, and the jaw then only stretches the skin where the lips would part.

`bite.mp4` plays the attack at full speed and then slowed, whole body beside
two head close-ups. `bite_tactical.png` is the GPU bake at a 96 px frame and
40 degrees of pitch, three times enlarged above and at true size below.

