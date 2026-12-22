# Any group can be a party

A party is some characters who belong together: the player's own, a wolf pack, a patrol, a merchant's crew. They all
work the same way. A campaign's `roaming_parties` are gone, and so is everything that read or changed them. Older saves
aren't read.

## Convert a roaming party

Write each one as a definition of its own, and its people as characters:

```json
[
  { "type": "character", "id": "trooper", "name": "Trooper", "look": { "sprite": "art:trooper" },
    "faction": { "id": "umpani" }, "vitals": { "tracks": { "my-rules:hit_points": "2d8" } } },
  { "type": "party", "id": "patrol", "name": "Umpani patrol", "members": [{ "character": "trooper", "count": 3 }],
    "items": ["my-rules:flare"], "money": { "my-rules:gold": 50 }, "talk": "patrol_talk",
    "route": [{ "area": "road", "at": [2, 0] }, { "area": "camp", "at": [1, 1], "wait": 2 }] }
]
```

Its ID is now `<module>.<id>` (`tale.patrol`), wherever a script, a message to `actors:roaming` or a command names it.

| Before, on a roaming party | Now |
| --- | --- |
| `name`, `route`, `combat`, `on_contact`, `location` | the same names on the party |
| `sprite` | `look.sprite` of its leader, or `sprite` on the party |
| `event`, `scene` | `talk`, or its leader's `services.talk` |
| `faction` | `faction.id` of its characters |
| `hostile: true` | an attitude: its faction's in `tactics.factions`, its characters' `faction.attitudes`, or `set_attitude` |
| `attitude` (a number) | `set_speaker_attitude` when they first talk; it starts at 0 |
| `passable` | `behavior.passable` of its leader; `set_behavior` changes it |
| `members` | `members`, each with a `character` and perhaps a `count`. Without `count` it is the one person the definition describes |
| `encounter` | the party's own members fight; `start_combat` can add an encounter to them |
| `items`, `currency`, `currency_amount` | `items`, `money` |
| `state: "waiting"` | `set_party` with `"on_route": false` |
| `state: "departed"` | `set_position` with `"party"` and `"position": null` |
| `state: "defeated"`, `"joined"` | nothing to write: its people are dead, or in the player's party |
| `activity`, `health`, `log`, `data` | the module's own state, by party ID. Wounds are the members' own tracks |

## Scripts

| Before | Now |
| --- | --- |
| `roaming_parties()`, `slice("roaming_parties")` | `parties()`, `party(id)`, `party_exists(id)`. `parties()` has the player's too |
| `move_roaming_party`, `update_roaming` with `area`, `x`, `y` | `set_position` with `party` |
| `update_roaming`, `set_roaming_state` with `location`, `target_location` | `set_party` |
| `update_roaming` with `route_index` | `send({ simulation: "actors:roaming", group: id, message: { next_stop, wait } })` |
| `update_roaming` with `items` or currency | `give_item` and `give_currency` with `"place": "party:<id>"` |
| `engage_roaming` to talk or trade | `engage` with `who` and `event` |
| `engage_roaming` to fight | `start_combat` with `"against": [id]` |
| `speaker_roaming_party()` | `speaker_party()` |
| `roaming_party_id` in hooks and slices | `speaker_party` |
| `roaming.turn` with `activity`, `status`, `hostile`, `faction`, `health`, `items`, `log`, `data` | `members`, `leader` and `on_route`; read the rest from `party(party)` and `character(leader)` |

`create_party` makes a party while the game runs, `join_party` and `leave_party` move people between parties, and
`set_party` renames one, picks its leader or lets its members travel apart. All of them reach the player's party, whose
size the campaign still limits.

## What plays differently

- **A fight with a party is with its people.** Whoever survives keeps their wounds, and the dead lie there with what they
  carried. There is no separate reward: loot them, or give one in an event.
- **A dead member is carried** and stays in the party. With `"fallen": "left"` they stay where they fell, with their
  belongings, and the others go on. The last one down stays its member.
- **Experience for a kill on the map goes to the killer's party,** which may not be the player's.
- **Characters nobody plays take levels.** One with `progression` that can earn experience needs `progression.plan` for
  each level with a choice; module validation names the first one missing. `experience`, `milestone` and `improve` events
  take `"to": [ids]` for characters and parties other than the player's.
- **Someone who is dismissed stands where the party was,** and can be talked to there. `set_position` puts them elsewhere.
  The fact kind `dismissed` is gone; the character's `position` says where they are.
- **`give_item` to someone outside the player's party** goes to their own pack and no longer to the shared one.
- **When a party ends,** because its last member left, its stash is put down there.

## A game with one character

`"player": "<character>"` on the campaign plays that one character with no party. It goes without `party`,
`starting_party`, `starting_roster` and `wipe`. `party()` then has an empty `id` and that character as its only member.

## What defeat costs

`party.defeat` can still answer `"<area>/<entry>"`, which brings everyone back whole. It can also answer an object:

```ts
hook("party.defeat", () => ({
  to: "tale:infirmary/bed",
  tracks: { "my-rules:hit_points": 1 },
  conditions: ["my-rules:poisoned"],
  pass_ms: 8 * 60 * 60 * 1000,
}));
```

`tracks` is how much each track recovers: one not listed keeps what it has, and without `tracks` every one is filled.
`conditions` are the ones that end; without it, every one they fell with does. `pass_ms` is the time that goes by before they
arrive. While it does they are on no map, and what they still have ages and hurts as usual. An answer that can't be followed, such as an unknown place or one that would leave
nobody standing, is reported and the defeat stands. The hook is asked for the player's side only. For another party, handle
`character.down` or `character.died` and use the operations above.

On a real-time or stepped map, a party brought down by a script's own damage is now defeated at the next moment of play. It
used to go on with nobody standing.
