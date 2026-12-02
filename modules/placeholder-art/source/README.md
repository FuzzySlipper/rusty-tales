# placeholder-art sources

What made this module's files but does not run. Nothing here is loaded,
bundled or counted in the module's identity (`.rusty-exclude`).

## `puppets/`: VDTM test figures

Four Bone-Local VDTM figures, made in puppet-studio on 2026-12-02 to exercise
parts of the pipeline and kept here so they can be inspected in the Tales
Workbench. They are test figures, not module assets: nothing in `assets/`
refers to them and there are no runtime files for them outside `source/`.

| Folder | What it is | What it exercises |
| --- | --- | --- |
| `dire_wolf` | A dire wolf on the `quadruped` rig (23 bones) | Four-bone legs with planted paws, a jaw that opens for the bite, clips `idle`, `walk`, `attack`, `recoil`, `death` |
| `archmage` | A caped, robed, bearded mage on the `humanoid` rig with cloth bones | Cape, robe skirt and beard cloth pieces; thin-sheet remeshing; proxy alignment of a near-symmetric body |
| `gargoyle_winged` | The Wizardry Delve gargoyle orbited again on the `winged_biped` rig's own winged guide | Wings carried by the upper spine, a crouched guide mannequin |
| `adventurer_base` | A modular neutral base adventurer in the `rusty-dagger-concept` LoRA mix (Brom + Elmore + Retro Dark Fantasy) | Full 9-stage Lineage including the 3D `mannequin` stage; higher-resolution `32k tris / h/160 / 384px` pack; unarmed base body with `weapon_l`/`weapon_r`/`head_attach` sockets and Engine `vdtm-export` admission |

Each folder's `README.md` has its prompts, seeds and rebuild commands.

### Looking at them

Open the Workbench (`rusty-tales-workbench.service`, port 4173), choose the
**Placeholder art** module, and open its Puppets tab. The embedded Puppet
Studio's VDTM 3D Orbit page lists `<figure>/build/vdtm.rvdtm` for each; that
viewer orbits, zooms and plays the clips. Pipeline Lineage shows each
figure's stages and files.

### What is in git and what is only on disk

In git: the picked paintings and drafts, prompts and seeds, guide cameras, the
proxy mesh with its alignment and quality report, the proofs and READMEs.

On disk only (git-ignored): `build/` (the `.rvdtm` the viewer plays),
`orbit/frames/`, the guide's frame dumps, `orbit/vdtm/proxy_raw.glb`, run
logs, and `orbit/bank/`, the 24 cut-out paintings each figure is textured
from (about 30 MB a figure). A clone without `orbit/bank/` cannot rebuild a
figure's pack; the orbit video that the bank is cut from does not repeat
exactly, so a new orbit run gives a slightly different figure.

### Rebuilding a pack

With puppet-studio checked out beside this repository, from the rusty-tales
root:

```bash
../puppet-studio/bin/puppet adopt modules/placeholder-art/source/puppets --all
../puppet-studio/bin/puppet run modules/placeholder-art/source/puppets/dire_wolf vdtm-pack -- --clips idle,walk,attack,recoil,death
../puppet-studio/bin/puppet run modules/placeholder-art/source/puppets/archmage vdtm-pack
../puppet-studio/bin/puppet run modules/placeholder-art/source/puppets/gargoyle_winged vdtm-pack
../puppet-studio/bin/puppet run modules/placeholder-art/source/puppets/adventurer_base vdtm-pack -- --max-tex-dim 384 --clips idle,walk,attack,recoil
```

### Making one a module asset

A VDTM figure becomes a module asset through the engine bundle
(`puppet run <figure> vdtm-export` writes `<name>.vdtm`, `.vdtm.glb` and its
atlases) placed in the module's `puppets/`, and a sheet asset definition whose
`vdtm` field names it, as `wizardry-art` does. That has not been done for
these test figures.
