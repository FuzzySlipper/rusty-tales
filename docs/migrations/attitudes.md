# Attitudes go one way

Hostility used to be mutual: if either faction was hostile to the other, both were. Now each side's feelings are its
own, and a character can have attitudes that differ from its faction's.

## Say both directions

`tactics.factions` is read one way. For two factions to fight, each must name the other:

```json
"factions": {
  "party": { "hostile_to": ["goblins"] },
  "goblins": { "hostile_to": ["party"] }
}
```

With only the second line, goblins attack the party, but the party's foes-only actions pass goblins by until they have
struck. `allies` goes one way too. `node scripts/convert-characters.mjs <module folder>` lists each pair that is written
in one direction only. An area with no `factions` is as before: every faction but `neutral` fights every other.

## What else changes

| Before | Now |
| --- | --- |
| Attacking a body set its whole faction against the attacker's | Those in the body struck, and allies within `provocation_radius`, are hostile to the attacker. The rest aren't |
| The companions of whoever attacked were enemies too | Only the attacker is. Use `character.provoked` and `set_attitude` toward `"party"` to widen it |
| A behavior's `foes_seen` counted anyone at odds with the body | It counts those the body is hostile to. `threats_seen` counts those hostile to it. A prey animal that should run needs `behavior.threats_seen > 0` |
| `disposition` in `slice("tactics")` was hostile if either side was | It is how that body feels about the party |
| A save kept `provoked_factions` | Attitudes are saved with each character. Saves with a tactics section from before are refused |

## New

- `"faction": { "id": "watch", "attitudes": [ { "toward": "party", "attitude": "neutral", "reason": "they freed her" } ] }`
  in a `character` definition. `toward` is `character:<id>`, `party` or `faction:<id>`.
- `set_attitude`, in operation lists (`"toward": "self"` for a charm) and in scripts (`character` names whose it is).
  `"attitude": "none"` forgets one.
- `attitude(a, b)`, `threats(id)`, and `character(id).faction` in scripts.
- `character.provoked`, raised when an attack makes someone hostile.

In a turn-based fight, a creature that chooses for itself leaves alone anyone it has its own neutral or friendly attitude
to. If it has no one else to fight, it does nothing, and the fight goes on until it is beaten or someone leaves.
