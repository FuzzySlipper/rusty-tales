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

A campaign that respawns a defeated party (the `party.defeat` hook) brings its dead back with it, as long as what they recover
lets them stand ([any-group-is-a-party.md](any-group-is-a-party.md#what-defeat-costs)).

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

## A corpse is the character

On the map, `corpse_ttl_ms` now leaves the defeated characters themselves to be searched. The separate corpse, with its
own ID and items, is gone.

| Before | Now |
| --- | --- |
| Place `corpse:<area>@<corpse>` | `character:<id>`, still of kind `corpse` in `world.nearby` and interaction rules |
| Place `corpseitem:<area>@<corpse>:<n>` | The character's own `pack:<id>:<cell>` and `worn:<id>:<slot>:<position>` |
| `slice("tactics").corpses[].id` is `corpse_1` | It is the character's ID; `body` is the body's |
| `loot corpse_1` | `loot <character ID>`, or the body's ID for everyone in it |
| The corpse was gone once emptied | The body lies there until its time is up, and can be revived |

- **Everything the character carried can be taken,** its gear included, not only its `loot_table`. Take natural weapons
  and anything the party shouldn't get out of `belongings`.
- Each member of a body is a corpse of its own, so a group of three gives three `corpse_dropped` facts.
- `"unlooted": "drop"` in the area's `tactics` puts what no one took on the ground when the time is up. Without it, it
  vanishes.
- Someone healed or revived gets up where the body fell, and beating them again pays again. `run_operations` takes a
  fallen character's ID, so a script can `revive` one.
- Where no body is left to search (a turn-based fight, or no `corpse_ttl_ms`), the party also gets what the defeated had
  in their packs and purses. What they wore is not taken.
- An area that respawns gives the characters written in it what they started with again.
