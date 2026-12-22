# Solo Agent Playthrough Guide (Experimental)

This guide covers pointing an external AI agent (or human keyboard-only
playtester) at a running Rusty Tales campaign to play **solo** from start to
finish through the `tales live` CLI — useful for blind playtesting, UX/feedback
sweeps, and cross-provider evaluation.

For a quick-start cookbook aimed at campaign/module-authoring agents (QA notes,
journal extraction, deterministic replay export, and visual replay inspection),
see [agent-playtesting.md](agent-playtesting.md). For co-op pair-gaming where a
human shares the table with a seated companion, see
[pair-gaming-sherpa.md](pair-gaming-sherpa.md).

---

## 1. Launch the Game (Operator / Host side)

### Fast Staged Host (Recommended for Concurrent Agents & Training)

Stage the `RustyTales.Game` binary **once**, then spawn as many isolated
instances as you want in ~1–3 seconds each (zero MSBuild, isolated
`--persistence-root` saves/stables and session logs per instance, immune to
edits on `main`):

```bash
# Stage once (or whenever RustyTales C# changes)
tales playtest stage

# Spawn concurrent isolated instances across different workspaces
tales playtest spawn --instance agent-a --workspace /home/agent/dev/tales-doom --campaign doom-e1m1 --seed 1 --json
tales playtest spawn --instance agent-b --workspace /home/agent/dev/tales-enroth --campaign enroth-world --seed 1 --json

# All `tales live` commands discover staged instances automatically
tales live list
tales live observe --instance agent-a

# Hot-switch a running host to another workspace without restarting
tales live cmd --instance agent-a tales.workspace /home/agent/dev/tales-rifles
tales live cmd --instance agent-a tales.start rifles-garrison 1

# Stop one or all staged instances
tales playtest stop agent-a
tales playtest stop --all
```

### Live `rusty dev` Host (When Actively Editing Tales C#)

Start the Game with `--live-debug` and an explicit `--instance` name. If you
want to load campaigns from another workspace (such as `../classic-tales`),
pass `TALES_WORKSPACES`:

```bash
# Start the Game (bundled modules + optional extra workspace)
TALES_WORKSPACES=/home/agent/dev/classic-tales \
  rusty dev start --output stream --live-debug --instance solo-play --port 0

# Optional: inspect available campaigns and pre-start one before handing off
tales live list
tales live act '{"action":"open","campaign":"britannia-cover","seed":"7"}' --instance solo-play
# Or auto-roll a valid party and jump straight into play:
tales live cmd --instance solo-play tales.start sample-crypt 3
```

- **Opening campaigns:** `{"action":"open","campaign":"<id>","seed":"<n>"}`
  accepts either a campaign's short `id` (e.g. `britannia-cover`,
  `sample-crypt`) or its full `bundle` path.
- **Fast CLI calls:** During long playthroughs (100+ commands), invoke the
  built CLI binary directly (`src/RustyTales.Cli/bin/Debug/net10.0/tales`)
  instead of `dotnet run` so each turn takes milliseconds instead of seconds.
- **Teardown:** Stop the instance cleanly when done:
  `rusty dev stop --instance solo-play`.
- **Concurrent playtests:** Multiple `rusty dev --instance <name>` processes
  run side by side cleanly (separate ports, logs, session `.jsonl` files, and
  `tales notes --session <name>` notebooks). Note that `.runtime/persistence`
  is shared across `rusty dev` instances of the same checkout, so give parallel
  agents distinct save slot names (e.g. `save <instance>-1`) instead of bare
  `save`.

### Optional Pi mid-run compaction & notebook helper (`scripts/pi-playtest-compact.ts`)

Long single-prompt playthroughs on local models can slow down or lose spatial
coherence well before hitting an advertised 262K–1M context limit. When driving
`pi` in headless `-p` mode, load `scripts/pi-playtest-compact.ts` alongside
`--no-session` (zero disk session bloat) and expose `playtest_compact` in
`--tools`:

```bash
TALES_NOTES_DIR=/home/agent/dev/rusty-tales/.runtime/notebooks \
TALES_PLAYTEST_NOTES_SESSION=solo-play \
TALES_PLAYTEST_INSTANCE=solo-play \
TALES_PLAYTEST_TALES_BIN=/home/agent/dev/rusty-tales/src/RustyTales.Cli/bin/Debug/net10.0/tales \
TALES_PLAYTEST_COMPACT_TOKENS=36000 \
  pi -p --no-session --no-mcp \
    -e /home/agent/dev/rusty-tales/scripts/pi-playtest-compact.ts \
    --tools bash,write,playtest_compact \
    --model lemonade-24/Inkling-2-Mini-UD-Q8_K_XL \
    "$(cat prompt.txt)"
```

Between tool rounds (`turn_end`), the extension watches active context tokens
and:
1. Injects a soft nudge at `min(TALES_PLAYTEST_COMPACT_PCT%, TALES_PLAYTEST_COMPACT_TOKENS)`
   (default `35%` / `36000` tokens) asking the agent to save its map, clues,
   and plan to `tales notes` and call `playtest_compact`.
2. Compacts instantaneously in-line (`firstKeptEntryId: null`, zero LLM
   summarization call) when `playtest_compact` is called with
   `notes_updated: true` and a concise `handoff` summary, preserving the
   original setup/goal prompt, the handoff text, and the saved notebook page
   index, then resumes automatically in the same `-p` run. (Set
   `TALES_PLAYTEST_COMPACT_MODE=llm` to force LLM summarization instead.)
3. Fires a hard safety-valve LLM compaction (`TALES_PLAYTEST_HARD_COMPACT_TOKENS`,
   default `~1.5x` soft / `60000`) if the model ignores nudges.
4. Automatically recovers from truncated `stopReason: "length"` reasoning turns
   (up to `TALES_PLAYTEST_MAX_LENGTH_RECOVERIES`, default `3` consecutive) by
   dropping the truncated attempt with `context_edit` and nudging the model to
   emit a concise next tool call.

### Optional Pi typed CLI harness (`scripts/pi-tales-harness.ts`, #11619)

To drive `pi` **without `bash`** (eliminating shell-quoting issues, redundant
`observe` turns, and batched bash loop encounter refusals) while keeping the
`tales` CLI as the canonical semantic surface, load `scripts/pi-tales-harness.ts`
instead of `scripts/pi-playtest-compact.ts`:

```bash
TALES_NOTES_DIR=/home/agent/dev/rusty-tales/.runtime/notebooks \
TALES_PLAYTEST_NOTES_SESSION=solo-play \
TALES_PLAYTEST_INSTANCE=solo-play \
TALES_PLAYTEST_TALES_BIN=/home/agent/dev/rusty-tales/src/RustyTales.Cli/bin/Debug/net10.0/tales \
TALES_PLAYTEST_COMPACT_TOKENS=36000 \
  pi -p --no-session --no-mcp \
    -e /home/agent/dev/rusty-tales/scripts/pi-tales-harness.ts \
    --tools tales_play,tales_move_steps,tales_observe,tales_journal,tales_act,tales_notes,playtest_compact,write \
    --model lemonade-24/Qwen4-35B-A3B-GGUF-UD-Q8_K_XL \
    "$(cat prompt.txt)"
```

It wraps `tales live` / `tales notes` directly via `execFileSync` (no shell,
dev cheat commands blocked) and registers `tales_play` (with automatic post-action
deltas), `tales_walk_to` (fog-safe BFS shortest path over already-revealed
`terrainMap` tiles — refuses unrevealed fog, blocked tiles, hazards unless
`allow_hazards: true`, and occupied tiles unless `adjacent: true`, stopping
immediately on ambush, area transition, refusal, hazard damage, modal prompt,
or human interrupt), `tales_move_steps` (1–20 steps stopping immediately on wall,
area transition, combat, modal prompt, hazard damage, or ending), `tales_observe`,
`tales_journal`, `tales_act`, `tales_notes`, `tales_plan`, `tales_say`,
`tales_delegate` (when `TALES_DELEGATE_MODEL` is set), and `playtest_compact`
(sharing the same compaction + length-recovery engine as
`scripts/pi-playtest-compact.ts`). Set `TALES_PLAYTEST_SEAT=<name>` to route
play/observe/act through `tales live seat ...`.

Slice 2 (#11620) game-state-aware context management is enabled by default in
`scripts/pi-tales-harness.ts` and can be toggled cleanly for A/B benchmarks:

- `TALES_HARNESS_PIN_STATE=1|0` (default `1`): appends one transient
  `[LIVE GAME STATE]` snapshot (journal summary, ruler-aligned map, visible
  actors/objects, and live combat members/actions) onto the trailing message in
  Pi's `context` hook — preserving prefix KV-cache reuse while eliminating
  redundant `tales_observe` calls.
- `TALES_HARNESS_PRUNE_OBSERVE=1|0` (default `1`, `TALES_HARNESS_KEEP_OBSERVES=1`):
  shrinks superseded `tales_observe` / `tales_journal` tool results via Pi's
  `context_edit` hook in `turn_end`.
- `TALES_HARNESS_SEMANTIC_COMPACT=1|0` (default `1`,
  `TALES_PLAYTEST_SEMANTIC_MIN_TOKENS` defaults to ~55% of soft threshold):
  fires instant 0ms `mode=handoff` compaction nudges at clean gameplay
  milestones (`combat_victory`, `quest_progress`, `area_transition`).

Keep periodic vanilla `bash` + `tales live` runs as a QA canary so harness
ergonomics never mask real CLI friction.

### One-command embedded Pi runner (`scripts/tales-pi-agent.ts`, #11621)

Instead of wiring `pi` flags and env vars manually, `scripts/tales-pi-agent.ts`
drives a persistent `pi --mode rpc` session loaded with `scripts/pi-tales-harness.ts`
(including `tales_plan` for durable multi-step goal tracking and `tales_say` for
table chat):

```bash
# Autonomous solo run with optional exit interview, reasoning level, and spiral guard
node scripts/tales-pi-agent.ts --solo \
  --instance solo-play \
  --model lemonade-23/Inkling-2-Mini-UD-Q8_K_XL \
  --thinking low \
  --max-thinking-chars 14000 \
  --max-thinking-sec 180 \
  --goal "Play Citadel of the Dark Pools to full victory." \
  --interview /tmp/interview.md

# Tiered dual-model routing (#11622): cloud/large strategist + fast local delegate
# Exposes `tales_delegate(directive, max_steps?, stop_on?, low_hp_pct?)`, which runs
# a bounded sub-agent over `tales_walk_to`/`tales_move_steps`/`tales_play`/`tales_act`
# with hard harness escalation guards (combat, npc_dialogue, menu, area_transition,
# low_hp, hazard_damage, step_limit, refusal_limit, human_interrupt).
node scripts/tales-pi-agent.ts --solo \
  --instance solo-play \
  --model deepseek/deepseek-flash \
  --delegate-model lemonade-23/Inkling-2-Mini-UD-Q8_K_XL

# Co-op / Sherpa companion seat (0 tokens while idle, wakes via tales live watch,
# interrupts mid-plan walks on human chat, and leaves the seat cleanly on Ctrl-C)
node scripts/tales-pi-agent.ts --seat sherpa --chars 2 --lead \
  --instance pair-1 \
  --model deepseek/deepseek-flash \
  --delegate-model lemonade-23/Inkling-2-Mini-UD-Q8_K_XL
```

### Structured trace export & deterministic eval harness (`scripts/tales-eval.ts`, #11623)

Pass `--trace-out <path.jsonl>` to `scripts/tales-pi-agent.ts` to emit an opt-in
structured trajectory JSONL (`trace_header`, per-turn `trace_step` packets with
`pinned_state_packet`, `active_goal`, `reasoning_or_plan`, `tool_call`,
`commands`, `accepted`, `wallBump`, `outcome_delta`, and `escalation_label`,
plus `trace_summary`) linked **1:1 by `sessionId` and `seq`** to Core's
`.runtime/sessions/<session-id>.jsonl`:

```bash
# Run a reproducible held-out campaign eval (boots/stops its own rusty dev instance,
# emits trace JSONL, checks 1:1 SessionRecorder seq alignment, verifies deterministic
# replay, and prints a wiki-matching benchmark table)
node scripts/tales-eval.ts run \
  --campaign qfg-cover --seed 7 \
  --model deepseek/deepseek-flash \
  --verify-replay

# Or run a multi-campaign held-out suite JSON:
# { "runs": [
#     { "label": "brit-s7", "campaign": "britannia-cover", "seed": 7, "model": "deepseek/deepseek-flash" },
#     { "label": "qfg-s7",  "campaign": "qfg-cover",       "seed": 7, "model": "deepseek/deepseek-flash" },
#     { "label": "crypt-s3","campaign": "sample-crypt",    "seed": 3, "model": "deepseek/deepseek-flash", "autoParty": true }
# ] }
node scripts/tales-eval.ts run --suite my-suite.json --verify-replay

# Validate trace schema + 1:1 SessionRecorder seq alignment + deterministic replay
node scripts/tales-eval.ts validate run.trace.jsonl --verify-replay

# Export clean zero-scrubbing fine-tuning datasets for either track
node scripts/tales-eval.ts export-sft run.trace.jsonl --out delegate-sft.jsonl --track delegate
node scripts/tales-eval.ts export-sft run.trace.jsonl --out surrogate-sft.jsonl --track surrogate

# Compare harness traces and raw SessionRecorder canary logs side-by-side
node scripts/tales-eval.ts summary run.trace.jsonl .runtime/sessions/<canary>.jsonl --extended --verify-replay
```

#### Vanilla CLI canary policy

Keep periodic blind runs on **vanilla `pi` + raw `bash` / `tales live`** (or
raw external agents such as DSH / Claude / Codex) alongside embedded-harness
runs, and compare both in `scripts/tales-eval.ts summary`. The embedded Pi
harness layers strictly over `tales live` / `tales notes` and must never become
a substitute for fixing real CLI syntax, refusal phrasing, or game UX friction
surfaced by raw-CLI canaries.

---

## 2. Player-facing CLI surface

Give a blind playtesting agent **only** these commands — keep dev/authoring
shortcuts (`tales live cmd`, `tales.goto`, `tales.tp`, `tales.event`,
`tales.heal`, `tales.state`) strictly out of the agent's toolkit:

| Purpose | Command |
| --- | --- |
| Discover running Game instances | `tales live list [--json]` |
| Read compact screen summary (default) | `tales live observe --instance <id> [--json]` |
| Read specific sections | `tales live observe --section <keys> --instance <id> [--json]` |
| Run any exploration, shop, inventory, or combat command | `tales live play "<command>" --instance <id> [--json]` |
| Dispatch a structured `tales.command.v1` JSON payload | `tales live act '<json>' --instance <id> [--json]` |
| Optional per-session scratchpad / mini-wiki | `tales notes list\|get\|set\|tag\|search\|delete --session <name> [--json]` |

### Key `observe --section` keys

- **`summary` (default):** screen, status, notes, `hud`, `position`,
  `terrainMap` (on 2D tilemap areas), `menu`, `ask`, `actors`, active
  shop/temple/tavern/vault/training, `campaignActions`, `party`, recent `log`,
  and compact `fight` (trimmed pathfinding arrays).
- **Navigation & sight:** `position`, `terrainMap` (2D overhead terrain &
  landmark glyphs with fog-of-war and a legend), `map` (3D edge-wall ASCII map),
  `mapFog`, `actors`, `objects` (visible area objects with coordinates,
  `distance`, `bearing`, `adjacent`, and available `verbs` once in reach),
  `interactions`.
- **State & progression:** `hud`, `journal` (campaign, location, party,
  HUD status, active/completed quests with step checkmarks, and clues),
  `party`, `packs`, `recipes`, `codex`, `commands`, `campaignActions`,
  `elapsedSteps`, `ended`.
- **Combat:** `fight` (full tactical grid, terrain, combatants, legal actions,
  targets, and movement paths).

### Common `tales live play` commands

- **Explore & anchor:** `north`/`south`/`east`/`west` (2D overhead),
  `forward`/`back`/`left`/`right`/`around` (3D first-person), `look`, `map`,
  `journal [category]` (compact "who am I & what am I doing" anchor: location,
  party, HUD, active/completed quests, clues — works in menus and combat too),
  `codex [category]`, `inspect [dir | x y]`, `search [dir]`, `open [dir]`,
  `interact [dir]`.
- **NPCs & choices:** `talk [name|dir]`, `service [name] [service]`, `ask <topic>`, `bye`, `choose <n>`,
  `act <campaign-action-id>` (e.g. `act camp`, `act disembark`).
- **Gear, shops & crafting:** `inv [member|close]`, `equip <member> <item|C5>`,
  `unequip <member> <item|slot>`, `move <from> <to>`, `use <member> <item>`,
  `cast <member> <spell> [target]`, `buy <n> [qty]`, `sell <n>`, `leave`,
  `recipes`, `mix <recipe>` (supports full ID, display name, or unique
  shorthand like `mix light`).
- **Combat:** `inspect`, `journal`, `attack`/`strike`/`shoot` `<target>`,
  `act`/`cast`/`use` `[actor] <action> [target]`, `move <x,y>` (or
  `act <move-action> <x,y>`), `end`/`end turn`/`pass`/`wait`,
  `auto [actor|all]`, `manual [actor|all]`, `combatmode <auto|manual> [member]`,
  `continue` (once combat ends).
- **Saves:** `save <slot>` and `load <slot>` (lowercase letters, digits, and
  hyphens, starting with a letter — e.g. `slot-1`, `before-boss`).

---

## 3. Baseline solo virtual-player prompt (mechanics only)

Use this minimal prompt for blind solo playthroughs. It defines the rules and
CLI contract without prescribing strategy, personality, or spoilers:

```text
You are an independent blind playtester playing a live Rusty Tales campaign
solo through the CLI.

Setup:
- Live instance: `--instance <instance>`
- CLI binary: `<path-to-tales> live ... --instance <instance>`
- Start by running `tales live --help` and `tales live observe --instance <instance>`.
- Optional scratchpad (never injected automatically):
  `tales notes list|get|set|tag|search|delete --session <notes-session>`

Strict blind-play rules:
- Do NOT read, search, or list module JSON, source code, tests, or docs.
- Do NOT use dev cheat commands (`tales.goto`, `tales.tp`, `tales.event`,
  `tales.heal`, `tales.state`). Play strictly through `observe`, `play`, and `act`.

Operating loop:
- Observe first (`observe` / `observe --section ...`). On 2D overhead maps,
  check `terrainMap` (or `play map`) for revealed terrain, landmarks, and
  coordinates. On 3D dungeons, use `map`, `look`, and `inspect`.
- Act with `tales live play "<cmd>"` (or `tales live act '<json>'`).
- Read the output and refusals carefully; never retry a refused command blindly.
  Re-observe after consequential actions (area transitions, menus, combat).
- Use `save <slot>` before risky encounters or dungeons so you can recover
  cleanly if the party wipes.

Goal:
<state the concrete campaign completion target or playtest objective here>
```

---

## 4. Session recording & deterministic replay export

Every campaign run in the live Game is automatically logged (independently of
which agent harness drives it) to `.runtime/sessions/<session-id>.jsonl`
(override with `TALES_SESSION_LOG_DIR`, or set `TALES_SESSION_LOG_DIR=off` to
disable). For campaigns without a fixed `starting_party`, the initial rolled
party is also snapshotted beside the log in `<session-id>.party/member-*.json`.

```bash
# Inspect commands and refusals in a running session
tales live history --tail 30 --instance solo-play
tales live history --refusals --instance solo-play

# List recorded sessions on disk
tales replay list

# Export the latest recorded session (skipping refused commands by default)
# into a runnable deterministic `tales play --fail-on-refusal` script
tales replay export latest --out playtest-replay.script
```

Save reloads increment the session's `branch` counter so `--branch latest`
(the default) exports only the latest branch, while `--branch all` or
`--branch 0` selects earlier branches and `--include-refused` keeps refused
commands for regression tests.

---

## 5. Optional exit interview template

When running a solo playthrough to evaluate controls, CLI ergonomics, or module
design, ask the agent to drop a candid Markdown writeup at the end (which can
then be posted to the `rusty-tales` feedback thread):

```markdown
## 1. Outcome & Final State
- Cleared goal or stopped where (with final `hud`, `party`, `elapsedSteps`,
  key items/relics, combats fought).

## 2. What Worked Smoothly
- Commands, `observe` sections, map/NPC/shop/recipe/combat readouts that were
  clear on the first try.

## 3. Difficulties, Friction & Bugs Encountered
- Exact moments of confusion, guessed syntax, missing information in `observe`
  or `play`, navigation/combat friction, or bugs (quoting exact commands and
  outputs).

## 4. Prioritized Suggestions for Polish
- P0 (blockers/bugs), P1 (major friction), P2/P3 (quality-of-life).
```
