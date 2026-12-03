# Modular 3D Socket Equipment Props (`_props/`)

Rigid painterly 3D `.glb` props attached to live animated VDTM sockets (`weapon_r`, `weapon_l`, `head_attach`, `shoulder_r`, `shoulder_l`, `back_attach`). Each prop has a `.glb` mesh and a `.prop.json` descriptor specifying its default socket, metric offset, Euler rotation, scale, and optional gripping `hand_pose` (`fist`).

## Current props (2026-12-03)

| Prop | Socket | Dimensions | Notes |
| --- | --- | --- | --- |
| `longsword.glb` | `weapon_r` | `0.98 m` length | Grip-origin normalized, auto-closes `fist_r` |
| `heater_shield.glb` | `weapon_l` | `0.60 m` height | Back-strap origin normalized, auto-closes `fist_l` |
| `steel_helm.glb` | `head_attach` | `0.315 m` brim width | Open-face blued-steel kettle war helm leaving animated Face Fusion unobstructed |

## Rebuild

```bash
python3 modules/placeholder-art/source/puppets/_props/build_props.py --comfy 192.168.1.20:8188
```

Pipeline per prop: Krea 2 Turbo (`rusty-dagger-style-v1-krea2 @ 0.62` + `Retro_Dark_Fantasy_Illustration @ 0.30`) -> BiRefNet matte -> TRELLIS.2 (`trellis_2_int8_convrot`) -> `RemeshMesh (sign_mode="solid")` -> `DecimateMesh (6000)` -> `UnwrapMesh (adaptive)` -> `BakeTextureFromVoxel (512)` -> `MeshSmoothNormals` -> pure-numpy metric/origin normalization.
