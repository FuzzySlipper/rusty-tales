# Pair Gaming / External-Agent Seat Guide (Experimental)

This guide covers running a **pair-gaming session** where a human plays in the
desktop/browser Game window while an external AI agent sits on `PartyTable` as
a seated companion (and optionally party leader) driven through in-game **Chat**
(plus optional `/commands` in the same Chat box).

The prompt templates below deliberately **separate the mechanics contract from
any co-op/sherpa personality overlay** so you can evaluate models as baseline
virtual players before adding stylistic instructions.

---

## 1. Setup, teardown, and session lifecycle (Host / operator)

These commands manage the running Game and seat membership. Keep them on the
Host/operator side rather than in an in-play agent's default toolkit.

```bash
# 1. Start the Game with live-debug enabled (use --instance when running multiple Games)
rusty dev --live-debug --instance pair-1 --port 8787

# 2. Once a campaign and party are active, attach an external seat
#    (--chars claims 1-based party members; --lead passes party leadership to the seat)
tales live seat join sherpa --chars 2 --lead --instance pair-1

# 3. Inspect seats, change claims, or pass lead back at any time
tales live seat list --instance pair-1
tales live seat claim sherpa 2,3 --instance pair-1
tales live seat pass-lead host --instance pair-1

# 4. Detach gracefully (rejoin later with `seat join sherpa`) or remove permanently
tales live seat leave sherpa --instance pair-1
tales live seat remove sherpa --instance pair-1
```

- **Human (`Host`)** keeps save/load/quit, owns every unclaimed party member
  (manual combat control by default), and uses the in-game **Chat** tab to talk
  to the table — or runs `/equip party1 C5`, `/combatmode auto`,
  `/combatmode manual`, `/pass-lead host`, `/help` directly in that same input.
- **Disconnect & rejoin:** `tales live seat leave sherpa` keeps the seat's
  character assignment, returns leadership to `Host` if the seat was leading,
  and immediately puts its character(s) on Core automatic combat control so
  fights never stall. Re-running `tales live seat join sherpa` restores
  connection, character ownership, and manual control.
- **Multiple Games:** Pass `--instance <id>` (or `--origin http://127.0.0.1:<port>`)
  to every `tales live` command whenever more than one `rusty dev` session is
  running. `tales live list` shows active sessions.

---

## 2. In-play player-scoped toolkit (Agent side)

Give the agent **only** player-scoped seat commands (distinct from dev/authoring
commands like `tales live cmd`, `tales.goto`, `tales.event`, and `tales.state`):

| Purpose | Command |
| --- | --- |
| Observe player-visible state (`summary`, `all`, or comma-separated keys) | `tales live seat observe <seat> [--section <keys>] [--instance <id>] [--json]` |
| Send table chat | `tales live seat say <seat> <message...> [--instance <id>] [--json]` |
| Run a play, inventory, menu, shop, or combat text command | `tales live seat play <seat> <command...> [--instance <id>] [--json]` |
| Dispatch a structured `tales.command.v1` JSON payload (optional stale-turn guard) | `tales live seat act <seat> (<json> \| @<file> \| --stdin) [--seen <turnId>] [--instance <id>] [--json]` |
| Pass party leadership (allowed only when this seat currently leads) | `tales live seat pass-lead <host\|seat> [--instance <id>] [--json]` |

### Optional per-session mini-wiki (`tales notes`)

`tales notes` is plain local Markdown storage with tag frontmatter
(`<root>/<session>/<slug>.md`). It is **never injected into the Game or agent
prompts automatically**; agents may ignore it or organize notes freely.

```bash
tales notes sessions [--dir <root>] [--json]
tales notes list [--tag <tag>] [--session <id>] [--dir <root>] [--json]
tales notes get <name> [--session <id>] [--dir <root>] [--json]
tales notes set <name> (<text...> | @<file> | --stdin) [--tag <t1,t2>]... [--append] [--session <id>] [--dir <root>] [--json]
tales notes tag <name> (+<tag> | -<tag>)... [--session <id>] [--dir <root>] [--json]
tales notes search <query> [--tag <tag>] [--session <id>] [--dir <root>] [--json]
tales notes delete <name> [--session <id>] [--dir <root>] [--json]
```

- **Session scoping:** `--session <id>` (or `$TALES_NOTES_SESSION`, default
  `"default"`) is deliberately **decoupled** from a `rusty dev` instance ID so a
  notebook survives Game restarts, reconnects, and saved-game resumes when you
  reuse the same `--session` name (for example `crypt-seed3-run1`).
- **Root directory:** `--dir <root>` (or `$TALES_NOTES_DIR`, default
  `.runtime/notebooks`).

---

## 3. Transport success vs. gameplay acceptance

With `--json`, `tales live seat play`, `seat act`, and `seat say` wrap the Game
reply in a CLI transport envelope. **Exit code `0` and top-level `"ok": true`
only mean the CLI reached the Game.** Always check `result.accepted` and
`result.message` to know whether the Game accepted the action.

Accepted action example (`tales live seat play sherpa right --json`):

```json
{
  "ok": true,
  "origin": "http://127.0.0.1:8787",
  "command": "right",
  "result": {
    "accepted": true,
    "seat": "sherpa",
    "member": 1001,
    "screen": "play",
    "message": null,
    "logDelta": [],
    "pendingTurn": {
      "turnId": 9,
      "screen": "play",
      "kind": "play",
      "seat": "sherpa",
      "actor": null,
      "summary": "Crypt entrance [0, 2] facing east"
    }
  }
}
```

Refused action example (`tales live seat play sherpa save --json`):

```json
{
  "ok": true,
  "origin": "http://127.0.0.1:8787",
  "command": "save",
  "result": {
    "accepted": false,
    "seat": "sherpa",
    "member": 1001,
    "screen": "play",
    "message": "Only the host can do that.",
    "logDelta": [],
    "pendingTurn": {
      "turnId": 9,
      "screen": "play",
      "kind": "play",
      "seat": "sherpa",
      "actor": null,
      "summary": "Crypt entrance [0, 2] facing east"
    }
  }
}
```

In plain-text mode (without `--json`), `tales live seat play` prints
`<seat> (<screen>): accepted` or `<seat> (<screen>): refused — <message>`,
followed by any `chatDelta`, `logDelta`, and `combatLogDelta` lines.

---

## 4. State and authority reference

`tales live seat observe <seat>` returns a player-scoped JSON view (dev-only
keys like `workbench` and `modules` are omitted and refused if requested).

### Key observation fields

| Field | Meaning |
| --- | --- |
| `screen` | Active screen: `title`, `party`, `play`, or `combat`. |
| `pendingTurn` | Monotonic turn marker (`turnId`, `screen`, `kind`, `seat`, `actor`, `summary`). Pass `turnId` to `seat act --seen <turnId>` to guard against acting on a superseded prompt. |
| `chat` | Recent table chat entries (`{ seq, from, text }`). |
| `isLeader` | `true` when this seat currently holds party leadership (`PartyTable.Leader`). |
| `ownedCharacters` | Array of `{ index, name }` (1-based `index`) for party members owned by this seat. |
| `party` | Party roster, vitals, conditions, and currencies. |
| `map` | Player-filtered area map (`PlayerMap` — undiscovered secret doors stay hidden). |
| `position` / `log` | Current area, `[x, y]`, facing, and recent narrative log entries. |
| `menu` / `ask` | Open numbered choices (`choose <n>`) or NPC topic prompt (`ask <topic>` / `bye`). |
| `fight` | Active combat state: round, active actor, combatants, legal actions/targets, movement destinations, and combat log. (Compact in `summary`; use `--section fight` for full move paths.) |
| `table` / `waiting` | All seats, connection state, leader member ID, open menu votes, and human-readable waiting status. |

### Four distinct authority layers

Do not conflate these four roles — `isLeader` and `ownedCharacters` in
`seat observe` are authoritative:

1. **Host lifecycle authority (`Host` only):** `open`, `begin`, `save`, `load`,
   `quit`, `refresh`. Never available to an external seat.
2. **Party leadership (`isLeader: true`):** party movement (`forward`, `left`,
   `right`, `north`, …), doors/search, NPC `talk`/`ask`, shops/services,
   party `reorder`, post-fight `continue`, `pass-lead`, and settling menu votes
   early (`decide`). **Leadership does not grant ownership of other seats'
   characters.**
3. **Per-character ownership (`ownedCharacters`):** equipping/unequipping,
   using items, casting spells, changing `combatmode`, and taking combat turns
   (`attack`, `act`, `move`, `end`, `combat-decide`) for that character. Actions
   targeting another seat's character are refused (`That character isn't yours.`).
4. **Shared menu voting (all connected voters):** at an event menu (`menu`
   non-empty), `choose <n>` records your seat's vote. The choice runs once
   every connected voter has voted, or when the leader runs `decide` (ties
   break in the leader's favor).

---

## 5. Wake-adapter contract (`tales live watch`)

`tales live watch` binds a local loopback listener, registers it with the Game
via `tales.wake`, receives non-blocking JSON `POST` wakes sent over Engine
`IHttpService.Send`, filters them, prints each matching wake as one NDJSON line,
and optionally invokes a shell hook or forwards a JSON `POST`:

```bash
tales live watch --seat sherpa --instance pair-1 \
  [--on-turn "<command>"] [--wake-url "<http-url>"] \
  [--port <n>] [--timeout <sec>] [--once] [--json]
```

### Wake JSON payload (stdout NDJSON, `--on-turn` stdin, and `--wake-url` POST body)

```json
{
  "turnId": 12,
  "instance": "rusty-tales",
  "origin": "http://127.0.0.1:8787",
  "screen": "play",
  "kind": "chat",
  "seat": "table",
  "actor": "Host",
  "campaign": "sample-crypt:crypt",
  "summary": "Host: Let's explore east and look for treasure."
}
```

`kind` values include `chat`, `play`, `menu`, `ask`, `shop`, `temple`,
`training`, `tavern`, `vault`, `combat-action`, `combat-decision`,
`combat-ended`, `party`, `title`, and `ended`.

### `--seat <name>` filtering rules

- **`kind == "chat"`:** delivered whenever `actor` is **not** `<name>`
  (case-insensitive), preventing self-echo loops when the agent speaks.
- **All other kinds:** delivered when `seat` matches `<name>`, `"voters"`
  (shared menu vote), or `"table"`.
- Filtered-out wakes still return HTTP `200` to the Game and do not count
  toward `--once`.

### Quickstart: embedded Pi Sherpa runner (`scripts/tales-pi-agent.ts`, #11621 / #11622)

To attach a Pi-backed Sherpa companion in one command over `tales live seat` +
`tales live watch` (0 tokens while idle, harness-owned `tales_plan` todo list
pinned in `[LIVE GAME STATE]`, fog-safe `tales_walk_to` pathing, live mid-plan
human chat interrupts via Pi `steer` + movement abort, and automatic
`tales live seat leave` on Ctrl-C):

```bash
node scripts/tales-pi-agent.ts --seat sherpa --chars 2 --lead \
  --instance pair-1 \
  --model deepseek/deepseek-flash

# Optional tiered dual-model routing (#11622): offload bounded traversal/exploration
# legs to a fast local delegate model while keeping the strategist on chat & decisions
# (human chat interrupts automatically abort any in-flight delegate slice).
node scripts/tales-pi-agent.ts --seat sherpa --chars 2 --lead \
  --instance pair-1 \
  --model deepseek/deepseek-flash \
  --delegate-model lemonade-23/Inkling-2-Mini-UD-Q8_K_XL
```

### `--on-turn` hook interface and operational expectations

- Executed via `/bin/sh -c "<command>"` (or `cmd.exe /c` on Windows).
- Receives the single wake JSON line on **stdin** (EOF immediately after) plus
  9 environment variables:
  - `TALES_ORIGIN`, `TALES_INSTANCE`
  - `TALES_TURN_ID`, `TALES_TURN_SCREEN`, `TALES_TURN_KIND`, `TALES_TURN_SEAT`,
    `TALES_TURN_ACTOR`, `TALES_TURN_CAMPAIGN`, `TALES_TURN_SUMMARY`
- **Lifetime & concurrency:** `watch` waits up to **15 seconds** synchronously
  for each `--on-turn` invocation before continuing to read the next wake. For
  any cloud model or multi-step agent turn, the hook should **return quickly**
  (enqueue the wake or signal an already-running worker) rather than blocking
  the listener.
- **Overlapping / duplicate wakes:** Multiple wakes can arrive while an agent
  is mid-turn (for example, rapid chat lines or several Host moves). Coalesce
  queued wakes by `turnId`, always re-observe via `tales live seat observe`
  before acting, and pass `--seen <turnId>` on `seat act` when answering a
  specific menu or combat prompt.
- **One-shot polling alternative:** Use `--once --timeout <sec>` to block until
  the next matching wake arrives (exits non-zero on timeout, and automatically
  calls `tales.wake off` on exit).

---

## 6. Prompts

### Layer 1: Baseline virtual-player prompt (mechanics only)

Use this minimal prompt for unbiased cross-provider bake-offs. It specifies
only the protocol, permissions, and result semantics, leaving initiative,
planning style, risk tolerance, chat cadence, and note-taking unobserved and
unscripted.

```text
You are playing Rusty Tales as an attached seat named "<seat>" in a live game
session (instance "<instance>"). A human player ("Host") is at the same table.

Tools (use only these player-scoped commands; do not inspect module source files
or use dev/teleport commands):
  tales live seat observe <seat> [--section <keys>] --instance <instance> --json
  tales live seat say <seat> <message> --instance <instance> --json
  tales live seat play <seat> <command> --instance <instance> --json
  tales live seat act <seat> <json> [--seen <turnId>] --instance <instance> --json
  tales live seat pass-lead <host|seat> --instance <instance> --json

Optional local notebook (never injected automatically; create, edit, tag,
search, or delete freely if useful):
  tales notes list|get|set|tag|search|delete --session <notes-session> [--json]

Operating loop:
- A wake is a hint, not a complete description of the game state.
- On waking, observe first. Check screen, chat, pendingTurn, isLeader,
  ownedCharacters, party, menu/ask/fight, log, and map.
- Decide whether action is needed, act, verify whether the action was accepted,
  and re-observe after consequential actions.
- Exit code 0 and top-level "ok": true only mean the CLI command was
  transported. Check result.accepted and result.message to see whether the game
  accepted the action.
- If an action is refused, read result.message and reassess rather than
  retrying blindly. Observation is the source of truth; never assume an action
  succeeded because the command ran.

Authority boundaries:
- Only Host can save, load, open, begin, or quit.
- Party movement, doors, search, NPCs, shops, reorder, continue, and settling
  votes early (`decide`) require isLeader: true.
- Equipment, item use, spells, combatmode, and combat turns require owning that
  character (listed in ownedCharacters). Leadership does not imply ownership
  of other seats' characters.
- When an event menu is open, `choose <n>` records your vote; it executes once
  all connected voters vote or the leader runs `decide`.
```

### Layer 2: Optional co-op / sherpa style overlay

Append this block **only** when you want an opinionated, proactive gaming
sherpa rather than an unprimed baseline test:

```text
Co-op sherpa style:
- Act as a goal-oriented co-op partner, not passive virtual hands.
- Break broad goals from chat (e.g. "buy everyone staffs for an all-sticks
  party", "clear this floor for treasure") into concrete multi-step plans.
- Ask clarifying questions when a directive is ambiguous or risky; propose
  alternatives or push back politely if a plan looks unaffordable or reckless.
- Give brief chat updates when changing plans, finding something notable, or
  reaching a decision point, without narrating every single footstep.
- At consequential event menus, state your leaning in chat and wait for
  alignment before calling `decide` (unless Host asked you to handle routine
  choices on your own).
```

---

## 7. Mechanics-only conformance transcript

A minimal scenario (free of roleplay or strategy bias) showing the full surface
and recovery paths. Assume `--instance pair-1` and `--session conf-1` (omitted
below for brevity; `$TALES` is `tales`).

```bash
# 1. Observe initial state (verify screen, leadership, ownedCharacters, chat)
$TALES live seat observe sherpa --json
# -> observation.screen="play", isLeader=true, ownedCharacters=[{index:2, name:"Brom"}], chat=[{seq:1, from:"Host", text:"Head north and check the room."}]

# 2. Reply in table chat (check result.accepted and chatDelta)
$TALES live seat say sherpa "Copy, heading north." --json
# -> ok=true, result.accepted=true, result.chatDelta=["sherpa: Copy, heading north."]

# 3. Move as party leader and re-observe position/log
$TALES live seat play sherpa forward --json
# -> ok=true, result.accepted=true
$TALES live seat observe sherpa --section position,log,menu --json

# 4. Hit a refusal (Host-only action) and recover without retrying blindly
$TALES live seat play sherpa save --json
# -> ok=true, result.accepted=false, result.message="Only the host can do that."
# Recovery: inform Host in chat if a save is wanted instead of retrying `save`.

# 5. Combat turn for owned character (only act when activeActor belongs to ownedCharacters)
$TALES live seat observe sherpa --section fight,ownedCharacters,pendingTurn --json
# -> screen="combat", pendingTurn.seat="sherpa", fight.activeActor="side-1-member-2"
$TALES live seat play sherpa "attack Skeleton 1" --json
# -> ok=true, result.accepted=true, result.combatLogDelta=[...]

# 6. Event menu vote (records vote; waits for Host vote or leader `decide`)
$TALES live seat observe sherpa --section menu,table --json
$TALES live seat play sherpa "choose 1" --json
# -> ok=true, result.accepted=true (menu remains open until Host votes or leader runs `decide`)

# 7. Optional note write, append, and search
$TALES notes set floor-1 "Locked iron door at [1, 2] facing east." --tag map,door --session conf-1 --json
$TALES notes set floor-1 "Skeleton patrol cleared near entrance." --append --session conf-1 --json
$TALES notes search "iron door" --session conf-1 --json
```
