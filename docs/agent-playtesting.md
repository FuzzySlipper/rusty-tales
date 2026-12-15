# Agent Playtesting, QA Notes & Replay Cookbook

This guide is for **module-authoring agents and campaign repos** (such as
`tales-ultima`, `tales-enroth`, `tales-doom`, `tales-rifles`, `tales-shorts`,
or `classic-tales`) that want to complement hand-written `tales play --script`
smoke tests by sending an autonomous AI player through a campaign, collecting
live QA notes, and turning the run into a deterministic regression script or a
visual inspection checkpoint.

For deep reference on individual surfaces, see
[docs/solo-agent-play.md](solo-agent-play.md) (full `tales live` / Pi harness
flags) and [docs/pair-gaming-sherpa.md](pair-gaming-sherpa.md) (human + seated
companion co-op).

---

## 1. What Is Integrated in `rusty-tales` `main`

Everything needed for blind playtesting, QA notes, and deterministic replay
already lives on `main` — split cleanly between the C# `tales` binary and thin
Node runner scripts:

| Layer | Status on `main` | What it owns |
| --- | --- | --- |
| **`tales playtest`** (`src/RustyTales.Cli/PlaytestCommand.cs`) | **Built into CLI** | `stage` builds the Game bundle once; `spawn` launches isolated `rusty-product-host` instances in ~1–3 s with dedicated persistence roots, session log dirs, and `--workspace` mounting (`list`, `stop`, `status`). |
| **`tales live`** (`src/RustyTales.Cli/LiveCommand.cs`) | **Built into CLI** | Player-scoped proxy CLI over any running `rusty dev` or `tales playtest spawn` host: `list`, `observe`, `play`, `act`, `history`, `wake`, `watch`, `seat`, `cmd`. |
| **`tales notes`** (`src/RustyTales.Cli/NotesCommand.cs`) | **Built into CLI** | Per-session Markdown mini-wiki (`sessions`, `list`, `get`, `set`, `tag`, `delete`, `search`) stored as plain `.md` files with YAML-like tag frontmatter. |
| **`SessionRecorder` & `tales replay`** (`src/RustyTales.Game/SessionRecorder.cs`, `src/RustyTales.Cli/ReplayCommand.cs`) | **Built into Game & CLI** | Automatically records every live command, rolled starting party, save-reload branch, and exact real-time clock `wait <N>ms` step to JSONL, and exports runnable `tales play --script` files. |
| **In-game Journal (`journal`)** (`src/RustyTales.Game/SessionProjection.cs`) | **Built into Game & Core** | Structured campaign overview (`campaign`, `location`, `history`, `party`, `activeQuests`, `completedQuests`, `currencies`) exposed via `tales live observe --section journal --json` and persisted in saves. |
| **`scripts/tales-pi-agent.ts` + `scripts/pi-tales-harness.ts`** | **In `scripts/` on `main`** | One-command autonomous Pi runner with typed `tales_*` tools (no shell quoting), pinned `[LIVE GAME STATE]`, fog-safe `tales_walk_to`, mid-run compaction, runaway-thinking spiral recovery, `--interview` debriefs, and `--trace-out` JSONL. |
| **`scripts/tales-eval.ts`** | **In `scripts/` on `main`** | Multi-campaign eval runner, 1:1 `SessionRecorder` trace validator, `--verify-replay` gate, and benchmark table formatter. |
| **`scripts/playtest-env.sh`** | **In `scripts/` on `main`** | Optional pinned detached worktree (`../rusty-tales-playtest`) so active edits on `main` never interrupt long playtest runs. |
| **`scripts/playtest-clip.sh`** | **In `scripts/` on `main`** | Exact-step frame capture + MP4 encoding from a crew `playtest` browser session. |
| **`scripts/tales-smart-play.ts` & `scripts/interaction-coverage.ts`** | **In `scripts/` on `main` (optional)** | Experimental 3-tier local semantic router (`Parser v2` + `Model B v3` via Lemonade) and SQLite systemic interaction Coverage DB. |

---

## 2. Quick Start: Send a Blind Agent into Any Campaign

From `/home/agent/dev/rusty-tales` (replace paths/IDs with your workspace and
campaign):

```bash
TALES=/home/agent/dev/rusty-tales/src/RustyTales.Cli/bin/Debug/net10.0/tales

# 1. Build CLI + stage the Game host once (skip if already staged)
dotnet build src/RustyTales.Cli/RustyTales.Cli.csproj -nologo
"$TALES" playtest stage

# 2. Spawn an isolated host pointing at your campaign workspace
#    Note: stagger concurrent spawns on the same workspace by ~5s to avoid staging races.
"$TALES" playtest spawn \
  --instance qa-run-1 \
  --workspace /home/agent/dev/tales-ultima \
  --campaign u4-hythloth-overhead \
  --seed 42 \
  --json

# 3. Send a blind player agent in (typed tales_* tools, QA notes enabled, exit interview saved)
node scripts/tales-pi-agent.ts --solo \
  --instance qa-run-1 \
  --tales "$TALES" \
  --model deepseek/deepseek-flash \
  --thinking low \
  --notes-dir /tmp/qa-run-1/notes \
  --notes-session qa-run-1 \
  --trace-out /tmp/qa-run-1/trace.jsonl \
  --interview /tmp/qa-run-1/exit-interview.md \
  --goal "Play this campaign blind like a real player. Explore thoroughly, solve objectives, and use tales_notes to jot down every bug, softlock, confusing message, missing verb, or UX friction you hit (tag them qa,bug,ux) as you go."

# 4. Snapshot final in-game journal before teardown, then stop the host
"$TALES" live observe --instance qa-run-1 --section journal --json > /tmp/qa-run-1/journal.json
"$TALES" playtest stop qa-run-1
```

**Fast checks before running:**
- If your campaign has no fixed `starting_party`, `tales playtest spawn --campaign <id>`
  uses `tales.start` (which auto-rolls a valid starting party and records the
  rolled party JSON alongside the session log).
- Need zero harness abstraction (raw CLI canary)? Point any coding agent (DSH,
  Claude Code, Codex, Pi with `bash`) at `"$TALES" live observe|play --instance qa-run-1`
  using the player prompt template in [docs/solo-agent-play.md](solo-agent-play.md).

---

## 3. Extracting QA Observations, Notes & In-Game Journals

There are **four distinct artifacts** produced by a playtest run, each easy to
extract and inspect programmatically:

### A. Agent QA Notebook (`tales notes` / `tales_notes`) — Best for In-Progress QA

During play, the agent can freely create, append, tag, and search its own
Markdown pages (`tales_notes` inside `tales-pi-agent.ts`, or `tales notes` from
any shell agent). Telling the agent in `--goal` to log bugs, dead ends, unclear
descriptions, or map layouts with tags like `qa`, `bug`, `ux`, `map` gives you a
timestamped QA log even if the run stalls or hits a softlock mid-way.

Every note is stored directly on disk as a plain Markdown file with tag
frontmatter at `<notes-dir>/<session>/<slug>.md` (default
`.runtime/notebooks/<session>/`). Extract them either via CLI or plain file
reads:

```bash
# List all note pages and tags as JSON
"$TALES" notes list --dir /tmp/qa-run-1/notes --session qa-run-1 --json

# Filter by QA / bug tags or keyword search
"$TALES" notes list --dir /tmp/qa-run-1/notes --session qa-run-1 --tag bug --json
"$TALES" notes search "softlock" --dir /tmp/qa-run-1/notes --session qa-run-1 --json

# Read one note or dump every Markdown page directly
"$TALES" notes get qa-issues --dir /tmp/qa-run-1/notes --session qa-run-1
cat /tmp/qa-run-1/notes/qa-run-1/*.md
```

### B. In-Game Campaign Journal (`journal`) — Core Game State & Quest History

This is the **player-facing campaign journal** maintained by Core (location,
elapsed days/steps, calendar date, chronological `history` entries, party HP/MP/
conditions, `activeQuests`, `completedQuests`, `currencies`).

Extract it **before** calling `tales playtest stop`:

```bash
# Structured JSON (best for automated assertions / QA scripts)
"$TALES" live observe --instance qa-run-1 --section journal --json > /tmp/qa-run-1/journal.json

# Human-readable text summary (same view a player sees)
"$TALES" live play --instance qa-run-1 journal
```

> **Note:** `tales playtest stop` shuts down the live host. If you forgot to
> capture `journal.json` while the instance was alive, you can reconstruct the
> exact same final journal afterward by replaying the recorded session into a
> save (`tales play ... --save end.json`) or running `journal` at the end of the
> exported replay script.

### C. Exit Interview (`--interview <path.md>`)

When `--interview` is passed to `scripts/tales-pi-agent.ts`, the runner prompts
the agent at completion (or goal stop) to write a structured Markdown debrief
covering what worked, blockers/bugs, parser friction, and polish suggestions.

### D. Structured Harness Trace (`--trace-out <path.jsonl>`)

Emits `trace_header`, per-turn `trace_step` records (pinned state packet,
agent reasoning/plan, tool call, commands, acceptance/wall-bump flags, outcome
delta), and `trace_summary` aligned 1:1 by `seq` with `SessionRecorder`. Inspect
or summarize multiple runs with:

```bash
node scripts/tales-eval.ts summary /tmp/qa-run-1/trace.jsonl --extended
```

---

## 4. Turning Any Agent Run into a Deterministic Replay Test

Every live `GameSession` automatically records a harness-independent JSONL log
via `SessionRecorder`:

- Under **`tales playtest spawn`**: logs live inside that instance's isolated
  persistence root at
  `~/.local/state/rusty-tales/playtest-persistence/<instance>-.../sessions/<session-id>.jsonl`
  (the exact `persistenceRoot` is printed in `tales playtest spawn --json` and
  `tales playtest list --json`).
- Under **`rusty dev`**: logs live in `.runtime/sessions/<session-id>.jsonl` (or
  `$TALES_SESSION_LOG_DIR`).

Export any recorded run into a clean, runnable `tales play --script` file:

```bash
SESS_DIR="<persistenceRoot>/sessions"   # or .runtime/sessions for rusty dev

# List recorded sessions
"$TALES" replay list --dir "$SESS_DIR"

# Export the latest session to a deterministic script + print the exact replay command
"$TALES" replay export latest --dir "$SESS_DIR" --out /tmp/qa-run-1/regression.script --json

# Run the exported script headlessly (fails immediately if any command is refused)
"$TALES" play \
  --campaign /home/agent/dev/tales-ultima/modules/u4-hythloth-overhead \
  --modules /home/agent/dev/tales-ultima/modules \
  --seed 42 \
  --combat-control manual \
  --script /tmp/qa-run-1/regression.script \
  --fail-on-refusal
```

*(If the campaign rolled a starting party, `tales replay export` automatically
includes `--party <session>.party/member-1.json,...` in its generated
`playCommand`.)*

### How Tight Is Replay Determinism?

**Very tight — verified down to JSON-deep-equal final saves in CI**
(`tests/RustyTales.Tests/SessionRecorderTests.cs` and
`tests/RustyTales.Tests/RealTimeClockTests.cs`):

1. **Shared pure-C# RNG across CLI and Game:** Both `RustyTales.Game` and
   `tales play` use `DeterministicRandom.Shared` with explicit per-command RNG
   scopes (`seed` + command slot).
2. **Refused-command RNG alignment:** By default, `tales replay export` replaces
   skipped refused play commands with `status` placeholders (disable with
   `--no-preserve-rng`) so wandering NPCs and encounters roll on the exact same
   command indices under `--fail-on-refusal`.
3. **Real-time / RTWP clock fidelity:** `SessionRecorder.AddClockSteps` records
   autonomous Game clock ticks as exact `wait <N>ms` lines (including trailing
   sub-step `RemainderMs`), so even real-time sessions reproduce identical clock
   ticks and JSON-deep-equal saves when replayed through `tales play`.
4. **Known caveats to watch for:**
   - **Debug jumps** (`tales.goto`, `tales.event`) are omitted from player
     replay scripts (a warning is emitted on export).
   - **In-session save reloads** create numbered branches (`--branch latest|all|n`);
     replaying a post-reload branch requires starting from that save via `--load`.
   - **Out-of-combat `combat-mode` toggles** emit an export warning; pass
     `--combat-control auto` or `--combat-control manual` to match the session.
   - **Module edits invalidate old scripts** only when map geometry, IDs, or RNG
     call counts change — which is exactly what makes exported scripts useful as
     regression tests.
   - **Live RTWP timing variance:** Replaying a *recorded* RTWP session is
     deterministic down to the millisecond; running a *new* live agent on a
     real-time campaign still depends on when the LLM submits commands unless
     the campaign uses `superhot` (step-on-command) mode.

---

## 5. Visually "Watching" a Replay or Inspecting Graphics at Step `N`

Agents play through text/JSON projections, not screenshots — so when an agent
flags a bug or interesting scene at command `N`, you have **two ways today** to
see the exact 3D/2D graphics rendered by `RustyTales.Game`:

### Method A — Instant Checkpoint Jump (Fastest for Inspecting One Moment)

Replay the first `N` commands headlessly in milliseconds and write a save slot
directly into the Game's Engine persistence store (`--store`), then open the
graphical Game and load that slot:

```bash
# 1. Cut the exported script right at the moment you want to inspect (e.g. first 45 lines)
grep -v '^#' /tmp/qa-run-1/regression.script | sed '/^$/d' | head -n 45 > /tmp/qa-run-1/step45.script

# 2. Replay headlessly and save directly into the Game's persistence store
"$TALES" play \
  --campaign /home/agent/dev/tales-ultima/modules/u4-hythloth-overhead \
  --modules /home/agent/dev/tales-ultima/modules \
  --seed 42 \
  --combat-control manual \
  --script /tmp/qa-run-1/step45.script \
  --save inspect-step45 \
  --store /home/agent/dev/rusty-tales/.runtime/persistence

# 3. Open the graphical Game (browser URL printed by rusty dev) and load the slot!
TALES_WORKSPACES=/home/agent/dev/tales-ultima \
  rusty dev start --output stream --live-debug --instance visual-check --port 8787
"$TALES" live cmd --instance visual-check tales.start u4-hythloth-overhead 42
"$TALES" live play --instance visual-check "load inspect-step45"
```

Open `http://127.0.0.1:8787` (or capture a screenshot via `playtest capture`) —
you are now standing on the **exact tile, facing, party state, quest state, and
visual scene** the agent experienced at step 45, with full interactive camera
and UI.

### Method B — Live Step-by-Step Playback & MP4 Video Capture

To **watch** a full replay unfold visually (or capture an exact-step video clip
for review):

```bash
# Start a graphical streamed host (or a crew `playtest` session for capture/video)
TALES_WORKSPACES=/home/agent/dev/tales-ultima \
  rusty dev start --output stream --live-debug --instance watch-replay --port 8787
"$TALES" live cmd --instance watch-replay tales.start u4-hythloth-overhead 42

# Open http://127.0.0.1:8787 in a browser, then step through the exported script:
grep -v '^#' /tmp/qa-run-1/regression.script | sed '/^$/d' | while IFS= read -r cmd; do
  echo ">>> $cmd"
  "$TALES" live play --instance watch-replay "$cmd" >/dev/null
  sleep 0.4   # adjust pacing for human viewing
done
```

For automated visual proofs (stills or MP4 video posted to Asset Studio Hub),
drive the same commands against a crew `playtest` session (`rusty-tales-hosted`)
and record any sequence of frames with:

```bash
# Captures 60 deterministic frames (4 x 60 Hz steps per frame) into an MP4
scripts/playtest-clip.sh <playtest-session> /tmp/step45-clip.mp4 60 66
```

> **Current limitation:** There is not yet a single built-in `tales replay watch`
> CLI subcommand that automates opening the host, pacing `wait <N>ms` lines, and
> snapping periodic screenshots at step milestones. Today, use **Method A**
> (`--save` + `--store` + `load`) to jump straight to any step in <1 s, or
> **Method B**'s shell loop for continuous visual playback.

---

## 6. Recommended QA Workflow for Campaign Repos

1. **Keep small deterministic scripts for fast CI smoke checks** (validate
   startup, core quest gates, and known bug regressions in <1 s with
   `tales play --fail-on-refusal`).
2. **Use blind agent runs (`tales-pi-agent.ts --solo`) for real player QA** —
   especially after major map, parser, dialogue, or systemic changes:
   - Prompt the agent to record observations in `tales_notes` tagged `qa`/`bug`/`ux`.
   - Collect `--interview`, `tales notes list --json`, and `journal.json`.
   - Export any interesting or bug-triggering session via `tales replay export`
     directly into your repo's deterministic regression suite!
3. **Jump straight into graphics for visual bugs** using Method A
   (`tales play --script cut.script --save inspect-N --store ...` → `load`).
