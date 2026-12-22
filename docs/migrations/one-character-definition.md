# One character definition

`monster` and `npc` are gone. Everyone is a `character` definition: a rat, a shopkeeper, a companion. The parts a
definition has say what its characters can do, and any of them can fight, talk, join the party or level up if it has
what that takes. `tales schema character` describes it.

## Convert a module

```bash
node scripts/convert-characters.mjs <module folder>
```

This reports what would change. Add `--write` to change the files. It rewrites the definitions and whatever names one:
encounters, bodies, events, figures, patches, and JSON inside scripts and Markdown. It keeps each file's layout. Lines
that start with `look:` are for you to check. It skips `source/` folders and hidden ones, so if a script there writes the
module's monsters or npcs, change that script too. Then run `tales module validate`, which names
anything left, and compile the module's scripts again.

A packed module can't be converted in place: convert its source and release it again.

## Who is who

An area actor will become a character too, so each one is either someone of its own or a person a `character`
definition makes, whom events have join or leave. The converter works out which, before or after it has converted the
module, and changes nothing for it:

```bash
node scripts/convert-characters.mjs --json <module folder>... > report.json
```

Give it every module of the campaign, so it can follow events from one to another. The report has `files` (what is
converted, and `look` for you to check), and:

- `actors`: every area actor with its `module`, `file`, JSON `path` and `is`:
  - `resident`: its conversation leads to an event that has `character` join or leave, and their names agree. `via`
    lists the scenes and events between.
  - `new`: nothing links it to a definition. Two guards with one name are two people.
  - `ambiguous`: `why` says what is unclear, `candidates` who it might be, and `suggest` what is likely. One person may
    be placed several times, someone may have another person join, or a name may match with no event behind it. A name
    alone never makes two people one. Without `--json` these are the ones listed.
- `uses`: every place that names a definition, and what it `means` there: `resident`, the one person it makes for the
  campaign (`join`, `dismiss`, `starting_party`), or `new`, someone new each time (encounter and body members, summons).
  A definition used both ways gives you a thug who can join and other thugs who look like them.

For example, in Ultima IV Unified the actor `u4_britain_30` opens the scene `talk_britain_1`, where `join` runs
`join_iolo`, which names `u4-unified:iolo`. So the actor is that Iolo. Sentri stands in three places, so it asks which.

Keep the report: the next step of the change gives an actor a reference to its character, and these are the actors
that get one. For now, settle the ambiguous ones. Remove an extra placement, or give a different person their own name.

## Generated workspaces

If a program writes the module's files, change the program, or its next run undoes the conversion:

- Write `"type": "character"`, with the blocks in [Definitions](#definitions), wherever it writes a `monster` or `npc`.
- Write `character` for `monster` and `npc` in encounters, bodies, figures and `join`/`dismiss` events.
- Write a `dead` rule in each combat ([down-and-dead.md](down-and-dead.md)).
- Write both directions in `tactics.factions` ([attitudes.md](attitudes.md)).
- Give the actor of someone who can join the same stable key in the source data as their definition, so it can write a
  reference later. Don't match them by name.

To check it, convert the old output with `--write`, run the changed program, and compare the two.

## Definitions

| Before | Now |
| --- | --- |
| `"type": "monster"`, `"type": "npc"` | `"type": "character"` |
| monster `tracks` | `vitals.tracks` |
| monster `stats` | `stats` |
| monster `class`, `level` | `combat.acts_as.class`, `combat.acts_as.level` |
| monster `actions`, `spells`, `reactions`, `behavior`, `location_defense`, `partner`, `loot_table`, `xp` | the same names in `combat` |
| npc `character.name`, `race`, `portrait`, `look`, … | the same names at the top |
| npc `character.attributes` | `stats` |
| npc `character.tracks`, `conditions` and timers | `vitals` |
| npc `character.creation`, `levels`, `experience`, … | `progression` |
| npc `character.equipment`, `pack`, `balances` | `belongings` |
| npc `character.spells`, `memorised`, `prepared` | `spells.known`, `spells.memorised`, `spells.prepared` |
| npc `behavior`, `control` | `combat.behavior`, `combat.control` |

```json
{
  "type": "character",
  "id": "ogre",
  "name": "Ogre",
  "vitals": { "tracks": { "hit_points": "4d8 + 1" } },
  "stats": { "ac": "5" },
  "combat": {
    "acts_as": { "class": "fighter", "level": 6 },
    "actions": [ { "action": "melee_attack", "name": "club", "damage": "1d10" } ],
    "xp": 90
  }
}
```

- Track and currency IDs in a character have no module prefix, as stat IDs don't: `hit_points`, not `rules:hit_points`.
- A monster and an npc with the same ID in one module now clash. Rename one, or write one definition for both.
- `extends` and `patch` go into blocks field by field. A path in a patch's `remove` can name a block's field, such as
  `combat.partner`.
- Anyone in an encounter, a body or the party needs `vitals`. A figure may name someone without it.
- Tags belong to the character. It starts with its definition's, and a tag taken away in play is gone; before, the
  definition's own list still counted.

## Where one is named

| Where | Before | Now |
| --- | --- | --- |
| `encounter` | `monsters: [{ "monster" }]` | `members: [{ "character" }]` |
| tactics body, `spawn_body` | `monster` | `character` |
| `start_combat` | `groups: [{ "monster" }]` | `groups: [{ "character" }]` |
| `figure`, `partner` | `monster` | `character` |
| `join`, `dismiss` events | `npc` | `character` |
| `patch` | `target_type: "monster"` or `"npc"` | `target_type: "character"` |
| `combat` event | `monsters_start`, `surprise: "monsters"` | `enemies_start`, `surprise: "enemies"` |
| encounter trigger `side` | `"monsters"` | `"enemies"` |

## Scripts

| Before | Now |
| --- | --- |
| `Ids["monster"]`, `Ids["npc"]` | `Ids["character"]` |
| `combat.ended`: `monsters`, `defeated_monsters` | `enemies`, `defeated_enemies` |
| `tactics.member_damaged`, `tactics.member_down`: `monster` | `definition` |
| `tactics.body_defeated`: `monsters` | `definitions` |
| `wandering.select_encounter` groups: `monster` | `character` |
| `movement.committed` with `cause: "npc"` | `cause: "character"` |
| `world_interaction` candidates of kind `npc` | kind `character` |

## Tools and saves

`tales character npc` is `tales character definition`. The help text's `ask <npc> about` is `ask <name> about`; the
command itself is the same. In observations a member's `npc` is `definition`, and `tales schema --module --json` lists
`characters` in place of monsters. The UAF and FRUA importers write `characters.json`.

Saves from before this don't load.
