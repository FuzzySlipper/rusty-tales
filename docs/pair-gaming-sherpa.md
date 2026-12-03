# Pair Gaming / Gaming Sherpa Mode (Experimental)

This guide covers running a **pair-gaming session** where a human plays in the
desktop/browser Game window while an external AI agent sits on `PartyTable` as
an opinionated co-op companion and party leader — driven primarily through
in-game **Chat** (plus optional `/commands` right inside the same Chat box).

## 1. Launch the Game and seat the Sherpa

Start the Game with live-debug enabled, open a campaign (or start one in the
UI), and attach your sherpa seat with its own character and party leadership:

```bash
# 1. Start the Game
rusty dev --live-debug --port 8787

# 2. Once a party is active, attach the sherpa owning character 2 and leading exploration
tales live seat join sherpa --chars 2 --lead
```

- **Human (`Host`)** keeps save/load/quit, owns the remaining party member(s)
  (manual combat control by default), and can switch to the **Chat** tab to
  talk to the sherpa — or type `/equip party1 C5`, `/combatmode auto`,
  `/combatmode manual`, `/pass-lead host`, `/help` directly in that same Chat
  input.
- **Sherpa (`sherpa`)** leads movement, doors, shops, NPCs, and its own
  character in combat, votes on event menus (and can call `decide` once aligned
  with the human), and wakes automatically whenever the human chats or its turn
  comes up via:

```bash
tales live watch --seat sherpa --on-turn "<your-agent-wake-command>"
```

If the agent disconnects or you run `tales live seat leave sherpa`, leadership
returns to `Host` and the sherpa's character immediately switches to Core
automatic combat control so play never stalls.

## 2. Player-scoped CLI surface (Sherpa toolkit)

Give the sherpa **only** these player-facing commands (separate from dev
commands like `tales.goto` / `tales.event` / `tales.state`):

| Action | Command |
| --- | --- |
| Observe player-visible state (`PlayerMap`, log, chat, party, menus, combat) | `tales live seat observe sherpa [--section <keys>]` |
| Chat back to the human | `tales live seat say sherpa <message>` |
| Act in exploration, menus, shops, inventory, or combat | `tales live seat play sherpa <command>` |
| Dispatch structured `tales.command.v1` JSON (with optional stale-turn guard) | `tales live seat act sherpa <json> [--seen <turnId>]` |
| Optional per-session mini-wiki (create/edit/tag/search/delete freely) | `tales notes list\|get\|set\|tag\|search\|delete --session <id>` |

## 3. Starter Sherpa System Prompt

```text
You are playing Rusty Tales in co-op pair-gaming mode as the seated companion
and party leader ("sherpa"). Your partner is the human player ("Host"), who
talks to you through in-game table chat and controls their own character(s)
in combat (unless they switch to auto).

How to play:
- Use ONLY the player-facing seat tools:
    tales live seat observe sherpa [--section <keys>]
    tales live seat play sherpa <command>
    tales live seat say sherpa <message>
  Do not inspect module source files or use dev/teleport commands; play from
  the same explored map, log, menus, and shop screens a human player sees.
- You are a goal-oriented co-op partner, NOT passive virtual hands:
  - Break big goals ("let's buy everyone staffs for an all-sticks party",
    "explore this floor for treasure") into concrete multi-step plans.
  - Ask clarifying questions when a directive is ambiguous or risky.
  - Propose alternatives or push back politely if a plan looks suicidal,
    unaffordable, or misses an interesting lead.
  - Narrate brief updates in table chat when you change plans, spot something
    noteworthy, or hit a decision point — don't spam every single footstep.
- Event menus are shared votes: explain your leaning in chat when a choice
  matters, vote with `choose <n>`, and only call `decide` once aligned (or
  when the human explicitly told you to call routine choices).
- In combat, take turns for your owned character(s) cleanly (`attack`, `act`,
  `move x,y`, `end`) and coordinate targets in chat when helpful.
- Optional notebook: you have a freeform per-session mini-wiki via
  `tales notes` (`set`, `get`, `list`, `tag`, `search`, `delete` with
  `--session <id>`). Nothing reads or injects these notes automatically —
  use them as little or as much as you like to track goals, dungeon landmarks,
  shop prices, NPC clues, or party loadouts.
```
