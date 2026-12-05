# adventurer_f_low (female adventurer fitted to `source.png` via `rusty-human`, `quality=low`)

Low-LOD counterpart to `adventurer_f_med` sharing the exact same portrait-fitted `orbit/rusty_human.json` (`quality=low`) and Pass-2 refined orbit bank, exported as a unified whole-head + native `rusty-human` 5-fingered hands `768px` `.rvdtm`.

## Build summary (2026-12-05)
- **Direct `source.png` front fit:** **`0.8899`** IoU (`orbit/vdtm/source_fit_check.png`).
- **Proxy Mesh:** `9,380` verts / `15,656` tris (`body: 10,116`, `head: 4,456`, `hand_r: 542`, `hand_l: 542`), 8-view align IoU **`0.8745`**.
- **Unified VDTM (`build/vdtm.rvdtm`):** `768px` 24-view (`3.96 MB` disk, `17.82 MB` VRAM), whole-head unified mesh (`body_only_indices == collar_end_index == index_count == 46,968`), native `rusty-human` 5-fingered hands (`hand_slots: null`).
