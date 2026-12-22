# Down and dead

A character that is down can be healed. One that is dead can't: only a `revive` operation brings it back.

## Say when someone is dead

Every `combat` definition needs `dead`, beside `defeated`:

```json
{ "type": "combat", "id": "standard", "defeated": "self.hit_points <= 0", "dead": "self.hit_points <= -10" }
```

It is an expression over `self`, or `"never"`. With `"never"`, a ruleset plays as it did before, and only a `kill`
operation kills. `node scripts/convert-characters.mjs --write <module folder>` adds `"dead": "never"` where it is
missing and lists each one, so you can write the rule where the ruleset has death. If it already has a condition for the
dead, name it: `"dead": "self.condition.dead"`.

The rule only has to hold once. From then on:

- `heal`, a rest and an area's recovery do nothing for that character. `set_track` still sets the number.
- It is down, whatever its tracks say, in every kind of fight and outside one.
- Saves keep it (`"dead": true` in the character).

A campaign that respawns a defeated party (the `party.defeat` hook) brings its dead back with it.

## New operations

| Operation | What it does |
| --- | --- |
| `{ "op": "kill" }` | Kills, whatever the tracks say |
| `{ "op": "revive", "amount": "1", "track": "hit_points" }` | Ends being dead and raises the track to at least `amount`. Both fields are optional: 1, on the combat's track |

A spell or temple that raised the dead by healing or by removing a condition needs a `revive` after that. Remove the
condition first: if the `dead` rule still holds, the character dies again at once.

## New for scripts and expressions

- `character.down` and `character.died` are raised with the character's ID, once for each fall, for anyone, in a fight
  or outside one. A turn-based fight raises them at the end of the turn. `party.defeated` still says the whole party fell.
- `self.dead` in expressions and `character(id).vitals.dead` in scripts.
