# The people of an area are its characters

An area's `actors` are gone. An area writes its people in `characters`, each an ordinary `character` definition, and
they are characters of the campaign like the party and its enemies: one ID, one state, wherever they go. They can have
health, belongings, a faction, spells or anything else a character can have, and `character(id)`, `apply`, `set_position`
and every other operation reach them. A person who stood on a map and also joined the party is now one person.

## Convert a module

```bash
node scripts/convert-characters.mjs --write <module folder>...
```

Give it every module of the campaign together, so that it can tell which actors are people another file defines. It
changes the areas, whatever names an actor, and expressions inside text and scripts. Lines that start with `look:` are for you
to decide. Then run `tales module validate`, which names anything left. A packed module can't be converted in place:
convert its source and release it again. Older saves aren't read.

## The fields

| Before, on an actor | Now, on a character |
| --- | --- |
| `at`, `pos` | `position.at`, `position.pos` (the area is the one it is written in) |
| `sprite` | `look.sprite` |
| `event` or `scene` | `services.talk`, which takes either |
| `movement`, `radius`, `waypoints`, `chase_range`, `chase_sight`, `on_contact`, `acts_every_turns`, `initial_state`, `state_sprites`, `when`, `awareness_radius`, `on_witness` | the same names in `behavior` |
| `schedule` | `behavior.schedule`, with `talk` for `event` or `scene` |
| `items` | `belongings.pack` |
| `owner: "faction:watch"` | `faction: { "id": "watch" }` |

```json
{ "type": "area", "id": "market", "characters": [
  { "id": "guard", "name": "Guard", "position": { "at": [1, 1] }, "look": { "sprite": "art:guard" },
    "services": { "talk": "halt" }, "behavior": { "movement": "patrol", "waypoints": [[1, 1], [4, 1]] } } ] }
```

`extends` works here too, so thirty guards can share one definition. Someone who joins the party can also be written on
their own, with `"position": { "area": "market", "at": [2, 2] }`. The converter does that for an actor who stood for a
resident. A generated area's `emit.actors` is `emit.characters`.

## IDs

Someone written in an area is `<module>.<area>.<id>`: the guard above is `town.market.guard`, or `town:market.guard` where a
definition is named. They keep it when they visit another area, so nothing has to say which area they are in.

| Before | Now |
| --- | --- |
| `actor:guard`, `actor:town:market@guard` | `character:town.market.guard` |
| `actoritem:town:market@guard:0` | `pack:town.market.guard:0` or `worn:...`, as `items_in("character:town.market.guard")` lists them |
| target kind `"actor"` in interactions and queries | `"character"`, which is also the party's |
| event `move_actor` (`actor`, `area`, `at`) | event `set_position` (`character`, `position`); `"position": {}` is where the party stands |
| operation `move_actor` | `move_character` to walk within the area, `set_position` to be put anywhere |
| event `set_actor_state` (`actor`, `key`, `value`) | `set_memory` (`who`, which can be `faction:<id>`) |
| operation `set_actor_state` | `set_behavior` for `state`, `sprite` and `acts_every_turns`; `set_character_tag` with `character` for tags |
| `observe` with `actor` | `observe` with `subject` |
| script event `actor.turn` | `character.turn`, with `character` |
| `world.cell(x, y).actor` | `.character` |

In expressions:

| Before | Now |
| --- | --- |
| `actor_present`, `actor_area`, `actor_position`, `actor_x`, `actor_y`, `actor_has_tag` | `character_present`, `character_area`, `character_position`, `character_x`, `character_y`, `character_has_tag` |
| `actor_state`, `actor_flag`, `actor_note` | `memory`, `memory_flag`, `memory_note` |
| `actor_behavior_state` | `behavior_state` |

They take a character's ID and no longer an area.

## People on a clocked map

In a real-time or stepped area, someone can stand in a tactics body of their own while the party is there: they walk at
the body's pace, block the way, can be hit, and fight back when they are hostile to someone.

| Before | Now |
| --- | --- |
| a tactics body with `"actor": "guard"` | no body in `bodies`; the person says `"behavior": { "body": "rules:guard_body", "tactics": "rules:guard_ai" }` |
| every person of an area given such a body | `"people": { "body": ..., "behavior": ... }` in the area's `tactics`, for whoever names no body |
| `area_actors()` in expressions and scripts | `characters({ area: "town:market" })`, or `character(id)` for one |
| an event that names `"actor": "guard"` for its body | the person's ID, `town.market.guard`; their body has the same ID |

Without a body, someone stands on the map where they are put and can't be struck there; one who should walk there (`movement`) needs a body, and validation says so. In a turn-based area nobody has one.

## What plays differently

- Striking or killing someone who stands by themselves is an `attack` or `kill` fault whoever does it, with the attacker
  in `by` and the victim in `subject`, so a wolf that bites a porter is reported too.
- An action that hits `foes` now goes by whom its actor is hostile to. It passes over neutral people, who can still be struck by
  naming them (`act slash at guard`) or with `"hits": "any"`.

- Everyone is in the campaign from its start, not from the first visit to their area. What a script does to someone the
  party has never met stays.
- `set_position` holds someone where it puts them until their schedule moves on to another part.
- Someone without `vitals` has no health, and can't be hurt or fall.
- A rule for `"kind": "character"` can now apply to a party member as well. Add `tags` if it shouldn't.
- `world.nearby` without `kinds` lists the people of the area and still leaves out the party.
- Taking something from a person outside the party by its place counts as taking it from them, like stealing it.
- An `owner` other than a faction is dropped, since what a character carries is its own.
