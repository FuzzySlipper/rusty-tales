# Tales Specialist Training & Eval Hygiene Pipeline

Tools under `scripts/training/` harden data harvesting, invariant checking, combat eval hygiene, and deployment gating for **Sir**, **Osiris**, **Porter**, and unified **Tales-Omni** fine-tunes.

## Components

1. **`porter_hygiene.py`** — Invariant-checked, forward-progress-gated Porter harvester & auditor:
   - Rejects `escalate_low_hp` rows where party `min_hp% > goal low_hp<=X%` threshold.
   - Rejects passive combat `end_turn` rows when active attack/spell/move options exist.
   - Filters 2-step `A↔B` / 4-step `A-B-A-B` corridor oscillations, repeated refusals, and non-progress stalls (`--no-progress-filter` to disable).
   - Provides `cap_campaigns()` (`<=22%` per campaign) and `audit` CLI (verifies zero invariant violations and `decision_mode` prior drift `<=2.0 pts` vs baseline).
   ```bash
   python3 scripts/training/porter_hygiene.py harvest run.trace.porter.jsonl --campaign tales-rifles --domain superhot --out out.jsonl
   python3 scripts/training/porter_hygiene.py clean porter-v5b/train.jsonl --out porter-v5b/train.clean.jsonl --max-campaign-share 0.22
   python3 scripts/training/porter_hygiene.py audit porter-v5b/train.clean.jsonl --baseline porter-v4/train.jsonl
   ```

2. **`sir_harvester.py`** — Live `.sir.jsonl` harvester, rewrite invariant verifier & class-prior guard:
   - Harvests real live Sir telemetry logged by `scripts/pi-tales-harness.ts` (which now records `room_context`, `screen`, and `area` on every Sir call).
   - Strictly requires `auto_accepted: true` for `command` rows (execution-verified against `tales`), mirrors `validateSirRewrite` (`yes`/`no` polarity flip guard + vertical-to-cardinal guard), deduplicates, and enforces 3-way class-prior drift `<=1.5 pts` vs organic `parser-v3`.
   ```bash
   python3 scripts/training/sir_harvester.py harvest wave*.sir.jsonl --out sir-live-harvest.jsonl
   python3 scripts/training/sir_harvester.py audit sir-v3b/train.jsonl --baseline parser-v3/train.jsonl
   ```

3. **`refresh_combat_eval.py`** — Builds clean `eval_combat_active.jsonl`:
   - Extracts all `combat_action` eval rows and separates out stale pre-`c81be6d1` lazy `end_turn` gold labels (`gold_choice == "end_turn"` while active options were offered), so combat accuracy measures active tactical decisions honestly.
   ```bash
   python3 scripts/training/refresh_combat_eval.py eval_heldout_seed.jsonl eval_unseen_camp.jsonl --out eval_combat_active.jsonl
   ```

4. **`eval_gate.py`** — Automated **SHIP / HOLD** regression gate:
   - Compares any candidate model against the currently deployed baseline across every shared Porter/Sir/Osiris split, checks `>=99.5%` JSON validity and per-split max-drop ceilings, prints a Markdown diff table, and exits `0` (`SHIP`) or `1` (`HOLD`).
   ```bash
   python3 scripts/training/eval_gate.py omni_v3b_eval.json --baseline omni-v2-qwen35-Q6_K --candidate omni-v3b-qwen35-Q6_K --markdown
   ```

5. **`test_pipeline.py`** — Unit tests for every invariant, progress filter, campaign cap, Sir harvester, combat cleaner, and Ship/Hold gate:
   ```bash
   python3 -m unittest scripts/training/test_pipeline.py -v
   ```
