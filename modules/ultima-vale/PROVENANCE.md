# Ultima Vale Provenance

Original first-party Rusty Tales showcase module (no external game text copied).

- **Ruleset:** `classic` (OGL 1.0a; see `modules/classic/PROVENANCE.md`).
- **Base Art:** `placeholder-art` (original first-party pixel art for figures, portraits, dungeon wall set, and UI skin).
- **Tileset (`tiles/oakvale_tiles.png`):** Original 128×96 (8×6 frames of 16×16) 8-bit RGBA pixel-art tileset created for this showcase, demonstrating:
  - Coordinate-seeded grass variants (`0..3`)
  - 3/4 `wall_top` half-timbered cottages (`front`, `top`, `cap`)
  - 16-tile `4bit` auto-tiled cobblestone paths (`16..31`) connecting seamlessly to doors, bridges, and stairs
  - 16-tile `4bit` auto-tiled river & shoreline banks (`32..47`)
  - Transparent overlay tiles (pine trees, village sign, lanterns, wildflowers, town well)
- **Baked Puppet Sprites (`sprites/hero_sword.png`, `sprites/mage_staff.png`, `sprites/goblin_axe.png`, `puppets.json`):** Exported via `tales puppet export-sheet` from `puppet-studio` (`examples/poselock-trio`, dual-licensed MIT OR Apache-2.0), demonstrating multi-clip (`idle`, `attack`, `hit`) tight-union baked sprite sheets with projected world `(0,0)` ground anchors.
- **Wildwood generator (`generators/wildwood.json`, baked to `areas/wildwood.json`, recipe in `source/gen/wildwood.json`):** Original first-party overhead generator (cellular pine clumps, a fixed-point noise pond and scattered wildflowers) drawn with the Oakvale tileset; the area is not yet reachable in play.
- **Brookside generator (`generators/brookside.json`, baked to `areas/brookside.json` with seed 6, recipe in `source/gen/brookside.json`):** Original first-party overhead generator: fixed-point noise marks wet and wooded ground, a `wfc` layer lays grass, wildflowers, pines and water so that neighbours match its own original example grid, and a fill grows over one-cell puddles; drawn with the Oakvale tileset. The area is not yet reachable in play (`tales.goto brookside` reaches it in the Game).
- **Barrow Downs terrain (`terrain/`, `plants/`, `terrain.json`, the `downs` area in `world.json`, recipe in `source/terrain/`):** Original first-party showcase for the `terrain` area renderer. The height and ground maps are made by `source/terrain/make_downs.py` from its own deterministic noise; the ground textures and plant pictures were generated with GPT image generation from the prompts in `source/terrain/prompts/` (originals in `source/terrain/generated/`) and keyed, cropped and tiled by the same script.
- **Scarecrow (`sprites/scarecrow.png`):** Original first-party `directional_stills` sheet: a scarecrow built from primitives and rendered from 8 sides by `source/terrain/scarecrow.py` in Blender.
