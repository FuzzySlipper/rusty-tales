# Voxels on Grid Maps: Authoring Guide

This guide situates module authors and agents building **3D voxel areas over edge-wall grid maps** (`area.renderer: "voxels"`). It covers how the layers fit together, the exact scale and validation math, **what voxel pieces to make**, how to generate relief kits cleanly, and when to use `voxel_tileset`, `voxel_kit`, `prop_set`, and `.cubeobject` furniture.

For exact field-by-field contracts at any time, run:

```bash
tales schema surface_set
tales schema voxel_kit
tales schema voxel_tileset
tales schema prop_set
tales schema area
```

For a complete worked example in the sibling `tales-shorts` showcase repo, inspect `../tales-shorts/modules/wizardry-art/crypt_relief.json` and its Python generator `../tales-shorts/modules/wizardry-art/source/relief/{make_kit.py,draw.py}` (or the compact test copy in [crypt_relief.json](../tests/RustyTales.Tests/Fixtures/test-rig-art/crypt_relief.json)).

---

## 1. The Four-Layer Stack

A grid voxel area separates **layout**, **materials**, **architectural relief**, and **props/furniture**:

| Layer | Definition type | Responsibility |
| --- | --- | --- |
| **1. Materials** | `surface_set` | Textures, tint/roughness/glow, per-voxel `tones` variation, physical properties (`density`, `stands`, `burns`, `conducts`), and optional `surface_mode` (`greedy_cubes` / `dual_contouring`). Supports multi-parent `extends`. |
| **2. Architecture** | `voxel_kit` + `voxel_tileset` | Relief pieces carved into or projecting from walls, floors, ceilings, and doorways (`voxel_kit`), bundled into compact per-biome dungeon presets (`voxel_tileset`) or room `themes`. Supports multi-parent `extends` and ordered `area.voxels.kits`. |
| **3. Props & Furniture** | `prop_set` + `.cubeobject` / `.glb` | Reusable tagged prop catalogs (`shapes` voxel boxes, breakable `.cubeobject` furniture, or solid static `.glb` meshes), shared across hand-authored areas (`area.voxels.prop_sets`) and procedural generators (`place_props`). |
| **4. Grid Area** | `area` (`renderer: "voxels"`) | The logical edge-wall `map` (walls `-`/`|`, doors `D`, secrets `S`, illusions `I`), `entries`, `doors`, `interactables`, and `voxels` block (`tileset`/`tilesets`, `profiles`, `cells`, `props`, `objects`, `meshes`, `pieces`, `brushes`). |

**Key mental model:** The grid `map` remains the logical topology (connectivity, doors, secrets, turn-based step movement). `area.voxels` turns those edges and cells into thick 3D voxel geometry. In dressed areas, **shots and line of sight hit the visible relief**, while **walking uses a plain collision pass (`VoxelWalked`)** so players and NPCs never snag on wall trim.

---

## 2. Scale, Resolution, and Validation Math

Pick your cell scale first — every piece dimension and clearance limit flows from it:

| Preset | `cell_size` | `resolution` | `detail` | Effective grid (`res * detail`) | Cube size | Typical use |
| --- | --- | --- | --- | --- | --- | --- |
| **Classic grid dungeon (medium relief)** | `3` m | `8` | `2` | `16` | `18.75` cm | Fast to author, crisp retro dungeon-crawler look (`kit.resolution: 16`) |
| **Detailed grid dungeon (Wizardry crypt)** | `3` m | `8` | `4` (or `32`×`1`) | `32` | `9.375` cm | Rich carved relief, skulls, ribs, recessed alcoves (`kit.resolution: 32`, like `crypt_relief`) |
| **Compact FPS / tactile corridor** | `1` m | `8` | `2` | `16` | `6.25` cm | Close-up destructible interiors, small-cube debris (`kit.resolution: 16`, like `tales-doom`) |

### The 7 rules `tales module validate` enforces

Keep these formulas in mind while designing pieces so validation passes on the first try:

1. **Resolution divisibility:** `(area.voxels.resolution * area.voxels.detail) % kit.resolution == 0`. Let `scale = (resolution * detail) / kit.resolution`. Authored heights (`ceiling`, `door_height`, `wall_thickness`, profile `floor`/`ceiling`/`rise`) are in **authored voxels** (`resolution`) and are automatically multiplied by `detail`.
2. **Wall protrusion (`Proud`):** A wall piece may project at most `clear = max(1, floor(radius * effectiveRes / scale) - 1)` kit voxels into the open cell, where `radius` is `continuous.body_radius` (default `0.4` cells) or `0.5 - wall_thickness / effectiveRes` in pure grid areas. Anything deeper than `clear` would clip the camera — make it a prop instead.
3. **Wall recess depth (`Cut`):** Negative `from` cuts may go at most `(wall_thickness * detail + effectiveRes / 2 - 1) / scale` kit voxels into the wall so alcoves cannot punch through into the adjacent cell.
4. **Floor tile protrusion:** Floor tiles (`style.floor` / `tileset.floor`) may stand up at most `max(1, kit.resolution / 8)` kit voxels (`2` at `kit.resolution: 16`, `4` at `32`). Feet walk on the plain floor plane — stand taller obstacles as props.
5. **Doorway opening dimensions:** At kit scale, a doorway is `doorWidth = (effectiveRes - 2 * wallThickness * detail) / scale` wide by `doorHeight = (door_height * detail) / scale` tall. `doorway.leaf` must either match `(doorWidth, doorHeight)` exactly or declare `repeat.columns` and `repeat.rows`.
6. **Sliding/lifting door leaf thickness:** For `door_motion: "slide"` or `"lift"`, `(leaf.Proud + 1) * scale <= wallThickness * detail` (the leaf retracts *inside* the wall thickness). `"swing"` (default) has no thickness cap.
7. **Floor/ceiling/lamp tile size:** Every piece used in `floor`, `ceiling`, or `voxel_tileset.lamp.piece` must be **exactly `kit.resolution × kit.resolution`** voxels.

---

## 3. What Voxel Pieces to Make (Piece Checklist)

You do **not** need dozens of bespoke wall meshes. A grid dungeon reads cleanly and richly from a small, structured kit where each piece fills one architectural role.

### Tier 1 — Starter Kit (6 pieces, minimum to look architectural)

Start here when prototyping a new dungeon theme:

| Role (`voxel_tileset` / `voxel_kit` style) | Suggested size (`kit.res = 16`) | `repeat` required? | What to draw |
| --- | --- | --- | --- |
| **Base band** (`base` / `bands` at `0`) | `8×2` or `16×3` | No (tiles horizontally automatically) | Stone plinth, skirting board, or kerb sticking out `1..2` voxels (`n = 0..1`). |
| **Top band** (`top` / `bands` at `-H`) | `8×2` or `16×3` | No (tiles horizontally automatically) | Cornice, wall plate, or tie-beam sticking out `1..2` voxels under the ceiling. |
| **Wall panel** (`wall` / `panels`) | `8×8` or `16×16` | **Yes: `columns` AND `rows`** | Subtle coursed ashlar mortar (`from: -1, to: 0` cut lines), paneling seams, or recessed framing. Keep shallow (`±1` voxel) so bays stay readable. |
| **Inner corner post** (`corner` / `post`) | `2×4` | **Yes: `rows`** | Vertical timber/stone post where two walls meet inside a room. **Draw for the wall's left end (`u = 0` at the corner)** — Tales mirrors it for the right end. |
| **Bay pillar / rib** (`pillar` / `rib`, with `bay: 1..2`) | `4×12` | **Yes: `rows`** | Vertical pilaster/buttress dividing walls into bays (`bay: 1` = every cell, `bay: 2` = every 2 cells), with a stepped base and capital outside `repeat.rows`. |
| **Doorway frame** (`door.frame` / `doorway.frame`) | `8×8` | **Yes: `columns` AND `rows`** | Jambs on left/right, lintel/arch across top. **Important:** every cell inside `repeat.columns` from the bottom row up through the top repeating row **must be blank (`" "`)** — that region stretches to become the open doorway. |

### Tier 2 — Full Dungeon Kit (+5 pieces for atmosphere and lighting)

Once the starter kit validates and looks right in-game, add these high-impact pieces:

| Role | Suggested size (`kit.res = 16`) | `repeat` required? | What to draw |
| --- | --- | --- | --- |
| **Outer corner trim** (`edge` / `edge`) | `3×6` | **Yes: `rows`** | Quoins or corner casing wrapping protruding corners (`u = 0` at the corner edge; mirrored automatically). |
| **Door leaf** (`door.leaf` / `doorway.leaf`) | Match `doorWidth × doorHeight` or add `repeat` | Optional (required if smaller than opening) | Planked/strapped door relief (`n >= 0` is mirrored symmetrically onto both faces of the 2-voxel-thick leaf). Include iron bands, rivets, or a pull ring. |
| **Height-drop lip** (`door.lip` / `doorway.lip`) | `8×3` | No | Lintel trim along the underside of a wall where a tall room opens into a lower ceiling without a door frame. |
| **Wall inserts** (`style.inserts`, e.g. `every: 2..4`) | `4×8` to `12×12` | Optional | Wall torches/sconces (attach a `light` block with `mode: "flicker"` and `spent` surface swap so shooting them puts them out), vents, pipes, recessed burial alcoves/niches (negative `from` cuts with dark back face). |
| **Floor & ceiling tiles** (`floor`, `ceiling`, `lamp`) | **`16×16` exact** (`kit.res × kit.res`) | No | Floor: sunken flagstones, drains, mosaic borders (`Proud <= 2` at `res 16`). Ceiling: rafters/beams, coffers, or a ceiling lantern piece with `light` (placed automatically via `voxel_tileset.lamp: { piece, every: 3 }`). |

### Tier 3 — Multi-Theme Reuse (`extends`, `themes`, `voxel_tileset`)

Avoid duplicating pieces across dungeon zones:

- **Share geometry, swap materials:** Put shared structural pieces (plinth, cornice, ribs, frames, alcoves) in a base `voxel_kit` using role names (`"main"`, `"trim"`, `"metal"`, `"dark"`). Child kits inherit via `"extends": ["base_kit"]` (single or ordered array of same-resolution kits) and only override `materials` or add biome-specific inserts.
- **For hand-authored grid dungeons, wrap styles in `voxel_tileset`:** A `voxel_tileset` bundles `kit`, `surface_set`, default `surfaces` (`wall`/`floor`/`ceiling`/`door`/`jamb`/`inside`), `height`, `door_motion`, and piece slots (`wall`, `floor`, `ceiling`, `door`, `corner`, `edge`, `pillar`, `bay`, `base`, `top`, `lamp`) so an area only needs `"tileset": "crypt"` or per-cell `"tilesets": { ".": "crypt", "g": "sanctum" }`.
- **For multi-room or generated areas, declare `themes` on `voxel_kit`:** Map roles (`hall`, `atrium`, `passage`, `duct`, `pillar`, `doorway`, `floor`, `ceiling`) to style names so areas and profiles can pick `"theme": "crypt", "role": "atrium"`.

---

## 4. Authoring Pieces Cleanly (Coordinates & Generator Script)

### Piece coordinate system

A piece is a small depth-layered elevation view:

- `rows`: array of equal-length strings, **top row first** (`row 0` is top; last row is bottom). One character = one kit voxel.
- `' '` (space): leaves the underlying wall/floor/ceiling untouched.
- `legend`: maps each single non-space character to an ordered list of depth layers `{ "from": int, "to": int, "surface"?: string }`:
  - `from = 0, to = 2`: stands **2 voxels out** into the open room (`n = 0, 1`).
  - `from = -3, to = 0` (omitting `surface`): **cuts 3 voxels inward** into the wall (`n = -3, -2, -1`).
  - `from = -4, to = -3, "surface": "dark"`: paints the back wall of that 3-deep recess.
  - `"surface": "main"`: inherits whatever surface the wall itself wears (crucial for reusable kits!).
- `repeat`: `{ "columns": [first, last], "rows": [first, last] }` — **0-based inclusive indices from the top-left of `rows`**. Rows/columns outside the repeat band act as fixed end caps (e.g., pillar base and capital).
- `light`: `{ "at": [col, row], "out": voxels, "color": "#ff9e42", "intensity": 6, "range": 2.5, "mode": "flicker", "spent": { "flame": "soot" } }`. Shooting away the voxel at `at` extinguishes the light and swaps `spent` materials automatically.

### Don't hand-edit complex ASCII `rows`

Hand-editing multi-layer ASCII strings and legends gets error-prone quickly. Keep a small Python generator in `modules/<id>/source/relief/` (excluded from `.rpak` via `.rusty-exclude`) using the `Piece` helper pattern from `../tales-shorts/modules/wizardry-art/source/relief/draw.py`:

```python
from draw import Piece

# 16-voxel-per-cell crypt kit (u = right, v = up from bottom, n = out from wall face)
plinth = Piece(8, 2)
plinth.put(0, 0, 0, 8, 1, 2, "main").put(0, 1, 0, 8, 1, 1, "main")

pillar = Piece(4, 10)
pillar.put(1, 0, 0, 2, 10, 2, "trim")    # shaft
pillar.put(0, 0, 0, 4, 2, 3, "main")     # base
pillar.put(0, 8, 0, 4, 2, 3, "trim")     # capital
pillar.grows(rows=(3, 6))                # v=3..6 repeats vertically (draw.py flips to top-down rows)

frame = Piece(8, 8)
frame.put(0, 0, 0, 2, 8, 2, "trim").put(6, 0, 0, 2, 8, 2, "trim")  # left & right jambs
frame.put(0, 6, 0, 8, 2, 2, "trim")                                # lintel
frame.grows(columns=(2, 5), rows=(0, 5))                           # blank opening stretches!

sconce = Piece(4, 8)
sconce.put(1, 0, 0, 2, 4, 1, "iron").put(1, 4, 1, 2, 2, 2, "flame")
sconce.shines(1, 5, "#ffaa44", intensity=6, reach=2.5, mode="flicker", spent={"flame": "dark"})
```

`piece.json()` emits exact `rows`, compact `legend`, flipped top-down `repeat.rows`, and `light` JSON ready to paste or write directly into your kit file.

---

## 5. Shaping Variety on a Grid Map (`cells`, `profiles`, `tilesets`, `pieces`)

A grid `map` does not have to be flat 1-height box corridors. Combine these tools inside `area.voxels`:

- **Multi-biome zones with `voxels.tilesets` + `voxels.cells`:** Map single characters in `cells` (same dimensions as the grid `map`) directly to different `voxel_tileset` IDs — doors straddling two zones inherit door surface/jamb/motion cleanly.
- **Elevation, slopes, diagonals, and pillars with `voxels.profiles`:**
  - `"shape": "open"` (default): custom `floor`, `ceiling` (in authored voxels), surface overrides, `style` / `theme` / `role` / `tileset`.
  - `"sky": true` (mixed indoor/outdoor courtyards & atriums): when the area declares `area.sky` and at least one profile sets `"sky": true`, Tales renders the `area.sky` panorama/skybox overhead and omits ceiling slabs, ceiling dressing/lamps, and ceiling colliders **only** on `sky: true` cells while indoor rooms keep solid roofs, ceiling dressing, and ceiling-anchored props. (If `area.sky` is set and *no* profile sets `"sky": true`, the whole area stays open-air as before.)
  - `"shape": "solid"`: full-height stone pillar or rock mass inside a grid cell; `style` dresses the faces it shows to neighboring open cells.
  - `"shape": "slope"` (`rises`: `"north" | "south" | "east" | "west"`, `rise`: voxels): stairs/ramps connecting split-level floor heights smoothly.
  - `"shape": "diagonal"` (`open`: `"north_east" | "north_west" | "south_east" | "south_west"`): 45° chamfered corners and diagonal cavern walls.
- **Hand-placed wall features (`voxels.pieces`):** Place a specific `voxel_kit` piece (a unique relief mural, secret switch niche, or wall torch) at exact `[x, y]`, `side` (`"north" | "south" | "east" | "west"`), and `height` (in kit voxels), optionally with `id` and `on_break` (and swappable at runtime via TS `set_voxel_piece`).
- **Organic caves (`surface_mode: "dual_contouring"` + `brushes`):** Set `"surface_mode": "dual_contouring"` (area-wide or per surface in `surface_set`) and carve arches, grottos, or worn rock with static `voxels.brushes` (`sphere` / `box`, `add` / `subtract` / `smooth` / `paint`).

---

## 6. Props, Furniture, and Pickups (`prop_set` vs `.cubeobject` vs `interactables`)

Keep architectural shell in `voxel_kit`/`voxel_tileset` and room contents in **`prop_set`** (and `area.interactables` for pickups):

| Backing form | Where declared | Physics & collision | Best used for |
| --- | --- | --- | --- |
| **`shapes`** (+ optional `light`) | `prop_set.props.<id>.shapes` (or legacy `voxels.prop_shapes`) | Baked into the area's voxel grid; breaks when `area.voxels.breakable: true` (unless `breakable: false`). | Coarse architectural built-ins: stone altars, plinths, pillars, hanging chandeliers/braziers (`anchor: "ceiling"`), low barricades. |
| **`object`** (`.cubeobject`) | `prop_set.props.<id>.object` or `voxels.objects[]` (asset `media: "cube_object"`) | Dedicated small-cube `VoxelBody` with arbitrary `yaw`/`offset`, optional `loose` gravity, built-in lamps, and Engine `VoxelDebris`. **Breaks and burns independently of `area.voxels.breakable`!** | Breakable furniture: crates, barrels, tables, chairs, benches, bookcases, chests, statues, consoles. Pack from voxel models via `rusty asset cube-objects` or Asset Studio Voxel Lab. |
| **`mesh`** (static `.glb`) | `prop_set.props.<id>.mesh` or `voxels.meshes[]` | Non-breakable (`breakable` ignored). **`solid: true` by default** with oriented 3D collider (`collider: [w, d, h]` cells before `scale`, default `[0.6, 0.6, 0.8]`) blocking movement and shots; set `solid: false` for pass-through clutter. | Ornate indestructible hero props: fountains, iron gates, intricate statues, shrines. |
| **Pickups / interactables** | `area.interactables[]` (`cube_object` or `mesh` + `surfaces`/`materials`) | Non-solid collectible / interactive trigger. | Keys, potions, ammo, levers, treasure chests you open rather than smash. |

### `breakable: false` terrain + breakable furniture

In classic RPG grid dungeons, you often want **dungeon walls indestructible** (`area.voxels.breakable: false`) while still letting players smash wooden crates, barrels, and tables. `.cubeobject` props (`breakable: true`) automatically carry their own breakable/burnable material slots and physics world even when `area.voxels.breakable` is `false`.

### Pictures on `.cubeobject` props

A label, a poster or a dial is one picture laid over chosen cubes. The voxel model has the place for it (`pictures`, set in the Voxel Lab), and the asset names the image for each:

```json
[
  { "type": "asset", "id": "wine_label", "media": "image", "file": "objects/wine.png", "sampling": "linear" },
  { "type": "asset", "id": "case", "media": "cube_object", "file": "objects/case.cubeobject", "pictures": { "wine": "wine_label" } },
  { "type": "asset", "id": "cider_case", "media": "cube_object", "file": "objects/case.cubeobject", "pictures": { "wine": "cider_label" } }
]
```

- The keys are what the model calls its pictures: `shows`, or the picture's own name. `tales module validate` names each one that has no image.
- They show wherever the asset does: props, `voxels.objects`, `spawn_voxel_object`, pickups and figures.
- Each cube keeps its part of the picture when the object is shot, breaks, or is saved and loaded.
- For the same object with another label, add another asset with the same `file`, as `cider_case` above.
- Pictures are drawn opaque, so fill what is transparent. Use `"sampling": "linear"` unless the image is pixel art.
- Asset Studio's prop-set export writes the images and these definitions.

### Slopes on `.cubeobject` props

Cubes in a `.cubeobject` may be cut at 45 degrees (slopes, outer corners, inner corners) for roofs, lids, cushions, brackets, and bevels. Author `"slope"` on legend marks in the Voxel Lab model JSON and pack with `rusty asset cube-objects` — Tales passes the packed cell states straight through to the Engine renderer, so sloped `.cubeobject` props, pickups, figures, and terrain structures work automatically with no extra Tales configuration.

- Slopes are visual only (collision, shots, fire, blasts, and walking remain whole cubes) and survive cutting, breakage, charring, and save/reload.
- Plain material variants must stay in `0..2047` (`2048..4095` are reserved for sloped cubes; `4096..8191` for pictures). A cube cannot have both a slope and a picture, and transparent (`clear` / `alpha < 1`) surfaces draw whole.
- Foundation skirts extruded beneath `.cubeobject` structures on sloped terrain automatically strip slope bits so foundation rows stay solid whole cubes.

### Naming props cleanly

- Every `shapes` prop with `on_break` is keyed by explicit `id` (or by `(x, y)` + `#ceiling` when `anchor: "ceiling"`). Give an explicit `id` whenever you place multiple breakable props in the same cell.
- Every `.cubeobject` prop across `voxels.props` and `voxels.objects` must have a unique `id` in the area (auto-generated from cell coordinates when omitted on `voxels.props`).

---

## 7. Minimal Working Grid Example

Below is a complete pattern combining a `voxel_tileset`, a `prop_set`, per-cell `tilesets`/`profiles`, and placed props on a 5×3 grid map:

```json
[
  {
    "type": "voxel_tileset",
    "id": "crypt_hall",
    "name": "Crypt Hall",
    "kit": "my-art:crypt_relief",
    "tags": ["crypt"],
    "cell_size": 3,
    "resolution": 16,
    "height": 3.0,
    "wall_thickness": 2,
    "door_motion": "swing",
    "surfaces": { "wall": "stone", "floor": "flags", "ceiling": "stone", "door": "oak", "jamb": "timber" },
    "wall": "ashlar",
    "base": "plinth",
    "top": "cornice",
    "corner": "post",
    "edge": "quoin",
    "pillar": "rib",
    "bay": 2,
    "door": { "frame": "frame", "leaf": "leaf", "lip": "lintel" },
    "floor": "flagstone",
    "ceiling": "rafters",
    "lamp": { "piece": "ceiling_brazier", "every": 3 }
  },
  {
    "type": "prop_set",
    "id": "crypt_props",
    "surfaces": "my-art:crypt_surfaces",
    "props": {
      "crate": { "tags": ["universal"], "anchor": "floor", "spacing": 1, "object": "my-art:crate_cube", "breakable": true },
      "brazier": { "tags": ["crypt"], "anchor": "floor", "shapes": [{ "min": [-0.2, -0.2, 0], "max": [0.2, 0.2, 0.45], "surface": "iron" }], "light": { "at": [0, 0, 0.55], "color": "#ff9e42", "intensity": 5, "range": 3, "mode": "flicker" } },
      "statue": { "tags": ["crypt"], "anchor": "alcove", "mesh": "my-art:gargoyle_glb", "solid": true, "collider": [0.5, 0.5, 0.9] }
    }
  },
  {
    "type": "area",
    "id": "entry_crypt",
    "name": "Entry Crypt",
    "renderer": "voxels",
    "map": [
      "+--+--+--+--+--+",
      "|        D     |",
      "+  +--+--+  +  +",
      "|              |",
      "+--+--+--+--+--+"
    ],
    "entries": { "start": { "at": [0, 0], "facing": "east" } },
    "voxels": {
      "tileset": "crypt_hall",
      "tilesets": { "s": "sanctum_hall" },
      "profiles": {
        "r": { "shape": "slope", "rises": "east", "rise": 4 },
        "u": { "floor": 4, "ceiling": 20 },
        "p": { "shape": "solid" }
      },
      "cells": [
        "...ss",
        ".rpru"
      ],
      "prop_sets": ["crypt_props"],
      "props": [
        { "prop": "crate", "at": [1, 0], "yaw": 20 },
        { "prop": "brazier", "at": [3, 0] },
        { "prop": "statue", "at": [4, 1], "facing": "west" }
      ]
    }
  }
]
```

*(For procedural voxel levels, use the same `voxel_kit` themes and `prop_set` definitions inside a `generator` with `place_props` and `emit.voxels`; see `tales schema generator`.)*

---

## 8. Agent Authoring & Verification Loop

1. **Author surfaces & relief:** Create `surface_set` (with `tones` so large walls never look flat-tiled) and generate your `voxel_kit` via a small script in `source/relief/`, then wrap it in a `voxel_tileset`.
2. **Pack furniture:** Author or fetch small-cube furniture models, pack them with `rusty asset cube-objects` (or Asset Studio Voxel Lab), register them as `"media": "cube_object"`, and list them in a `prop_set`.
3. **Validate fast and often:**
   ```bash
   tales module validate modules/<id> --json
   ```
   Validation catches resolution mismatches, protrusion/recess violations, missing `repeat` bounds, bad door-leaf clearances, surface typos, and prop identity collisions before launching the game.
4. **Inspect in-game:** Launch in `rusty-tales-hosted` (`tales.start` / `tales.go`), walk down corridors and through doorways to check eye-height clearance, relief depth, lighting mood, and breakable props, and capture stills/clips (`scripts/playtest-clip.sh`) to the Asset Studio Hub feed.
