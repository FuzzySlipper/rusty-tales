# Barrow Downs terrain

What makes the downs' terrain area (`world.json`, `downs`) and the files it
draws with. Nothing in this folder is loaded.

- `make_downs.py` (Python 3 with Pillow) writes, from the files here:
  - `terrain/downs_heights.png`: the height map, 121 x 81 samples half a
    metre apart over the 12 x 8 cell map (5 metres a cell). Level =
    (red * 256 + green) / 65535, from 0 to 16 metres. Rolling value noise,
    a ring of high ground toward the edges, the barrow mound and a gentle bed
    for the road, all deterministic.
  - `terrain/downs_grounds.png`: the ground map in the grounds' key colours:
    earth along the road, rock on steep ground, high ground, outcrops and the
    mound's crown, grass elsewhere.
  - `terrain/grass.png`, `earth.png`, `rock.png`: 512 x 512 tiling textures
    from `generated/*.jpg`, their seams hidden by fading toward a copy shifted
    half a tile.
  - `plants/oak.png`, `pine.png`, `bush.png`, `tuft.png`: the vegetation
    pictures from `generated/*.png`, their magenta ground keyed out, cropped
    and sized.
  The area's `terrain` block must agree with its sizes (map, `cell_size`,
  `heights.high`, the grounds' keys).
- `scarecrow.py` (Blender 5) builds the scarecrow from primitives and
  renders it from 8 sides into `sprites/scarecrow.png`, a
  `directional_stills` sheet of 256 x 384 frames: frame v is seen from
  v * 45 degrees clockwise (from above) around its front. Its frames go to
  `build/` first, which is ignored.
- `generated/` holds the textures and plants as GPT image generation made
  them (through `codex exec`), from the prompts in `prompts/`, scaled down to
  keep the folder small. They are experiments outside any authored style set.

To make the files again:

    python3 make_downs.py
    blender --background --factory-startup --python scarecrow.py
