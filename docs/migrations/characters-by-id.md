# Characters have one permanent ID

A character gets an ID when it enters a campaign and keeps it. Reordering, renaming, dismissing, leaving a
character behind and reloading don't change it, and a removed character's ID is never given to someone else.
Scripts and saved addresses now use that ID ([characters-in-scripts.md](characters-in-scripts.md) covers reading one). Before, they could also use a name or a party number, which could
reach the wrong person after a reorder or when two characters shared a name.

`tales module validate` doesn't see most of this, because a name in a script is only text. Search a module for the
old forms below, then play it. A script that still uses a name is refused, and the message lists the IDs that work.

## The IDs

| Character | ID | Example |
| --- | --- | --- |
| Someone who joins the party from a `character` definition | `<module>.<id>` | `tale.guide` |
| Made by a player, or imported | `<name>.<number>` | `kara.3` |
| An enemy or a summons in a fight on its own screen | `<module>.<id>.<number>` | `tale.goblin.17` |
| The only member of a body written in an area's tactics | `<module>.<area>.<body>` | `tale.cave.ogre` |
| One of several members of such a body | `<module>.<area>.<body>.<member>` | `tale.cave.rats.2` |
| A member of a spawned body (`spawns`, `spawn_body`) | `<module>.<id>.<number>` | `tale.wolf.21` |

Take an ID from what the game gives you, and don't build one for a player's character: `party().members[i].id`,
`roster_members()[i].id`, or `character_id`, `actor_id` and `caster_id` in hooks and events. To
write such a person's ID, use a dot where the definition has a colon: `tale:guide` is `tale.guide`.

**Players still type names and numbers.** `equip 2 sword` and `equip Kara sword` work as before. A command that a
script registers gets the words as typed, so turn a number into an ID yourself: `party().members[Number(words[1]) - 1]?.id`.

## In a fight on its own screen

A fighter's ID is its character's. The IDs that gave a side and a place, `side-1-member-2` and `s0:sum:1`, are gone, so
change scripts, `combat` commands and tests that wrote them. `combat inspect` and `combat_orders()` list the IDs, and a
fight's `actor`, `target` and `targets` fields take them.

Enemies and summons are characters of the campaign while the fight lasts. `character(id)` reads one, `character:<id>`
names one to a systemic operation, and each has a pack, where a thief keeps what it took. They leave the campaign when
the fight ends, and their IDs aren't used again. One felled in another shape gives its own experience and loot, not the
shape's.

A keyed map or bitset in the `character` or `auto` scope belongs to whoever acts. An enemy's action used to reach the
party leader's. It now reaches the enemy's own, and `auto` then tries the area and the campaign. Write
`"scope": "campaign"`, or `character:<id>`, for one that the party keeps.

## On the map

The members of a tactics body are characters of the campaign, like the party's. Their old IDs (`ogre`, `rats.2`) are
now only what a player may type, in `act`, `ready` and the other commands. Data, facts, hooks and scripts use the
character ID:

- `actor` and `by_actor` in the `tactics.*` hooks and events, `member` in `tactics.member_down` and formations, the
  `id` of a member in `tactics()`, and `actor` and `member` in facts, are character IDs. A body with no
  members still acts under its body ID.
- `run_operations`, `apply`, `start_action`, `interrupt_action` and `expr(text, member)` take the character ID. Body IDs
  haven't changed, so a script that passed a lone member's body ID as `actor` or `creature` needs the new one.
- `character(id)` reads a member.

```ts
// Before
op({ op: "start_action", actor: "ogre", action: "tale:slam" });
// After
op({ op: "start_action", actor: "tale.cave.ogre", action: "tale:slam" });
```

A member written in the area's tactics stays the same person through a save, their defeat and the area's respawn.
A spawned body's members leave the campaign when the body is gone, and their IDs aren't used again.

**Down is read from the tracks.** A downed member whose body still stands gets up when something heals them, as party
members do. Before, they stayed down.

**`commit` and `effect` operations run for any member**, not only the party's, so an enemy can spend its own tracks on
an action. Only a body with no members refuses them.

**Damage that names a `damage_type` stimulus delivers that stimulus to whoever is hurt**, party member or not.

**Targets have one kind for people.** `character` replaces the target kinds `party` and `bodymember`. Change them in
`world.nearby`'s `kinds`, a verb's or an emission's `kinds`, and scripts that compare `target_kind` or `kind`. It
includes the party, so leave out `party().members` where you want only the others.

## Script operations and reads

These fields take a character ID only. Those marked * also take what they took before other than a member.

| Operation or read | Field |
| --- | --- |
| `apply`, `run_operations` | `creature` * |
| `start_action`, `interrupt_action` | `actor` * (or the ID of a body with no members) |
| `set_combat_order`, `schedule_slot`, `adjust_slot` | `actor` (anyone in the fight) |
| `equip_item`, `unequip_item`, `use_item`, `identify_item`, `recharge_item` | `member`, and `target` * of `use_item` |
| `cast_spell`, `memorise_spells`, `learn_spell`, `forget_spell`, `inscribe_spell`, `set_pool`, `restore_pools` | `member`, and `target` * of `cast_spell` |
| `set_ranked_skill`, `raise_skill`, `teach_skill`, `promote_class`, `grant_skill_points`, `change_class`, `advance_levels`, `grant_feature`, `remove_feature`, `reclass_character` | `member` |
| `set_character_trait`, `manage_roster`, `roster_add`, `roster_remove`, `roster_swap` | `member`, `roster` |
| `buy_offer`, `sell_item`, `shop_service` | `member`, `payer` * and `recipient` * |
| `set_modifier`, `hotbar_bind`, `hotbar_clear`, `quickspell_set` | `member`, which may be left out |
| `set_figure_parts`, `set_figure_clips`, `ragdoll_figure`, `sever_figure_part` | `target` *: `character:<id>`, not `member:<n>` |
| `expr(text, member)`, `pool_get`, `pools_of` | the member |
| `items_in` | `member:<id>` and `equipment:<id>` |

```ts
// Before
op({ op: "apply", creature: member.name, do: { op: "damage", track: "rules:hp", amount: "1" } });
// After
op({ op: "apply", creature: member.id, do: { op: "damage", track: "rules:hp", amount: "1" } });
```

## What hooks and views give

- `spell.field_cast` and `spell.cast` have `caster_id`. Those two and `spell.cast_context` have `target_id`, the
  party member aimed at or `""`. `target` is still a label to show.
- The numbered `member` is gone from `shop.transaction` and the `advancement.*` hooks and events. Use `member_id` and
  `character_id`, which they already had.
- `shop.theft` and `shop.theft_resolved` have `member_id` and `member_name` in place of `member`, which was the name.
- `item.use`'s `target` is the member's ID, where it was the name.
- `progression.xp_distribute` answers keyed by name or number no longer count: key them by ID.
- Formation slots, moves and coverage, and tactics members and stations, give an ID in `member` or `id`.
  Formations add `member_name` to show.
- `by_member` in the `pack` and `balances` slices is keyed by character ID.
- `Creatures()` in a C# domain returns IDs, and the calls beside it take them.

## Addresses

| Before | Now |
| --- | --- |
| `party:<n>` | `character:<id>` |
| `bodymember:<area>@<body>:<member>` | `character:<id>` |
| `worn:<n>:<slot>:<i>` | `worn:<id>:<slot>:<i>` |
| `pack:<n>:<cell>` | `pack:<id>:<cell>` |
| `pack:-1:<cell>`, the shared pack | `stash:<party id>:<cell>` |
| body `party_member_<n>` | body `party_member_<id>` |
| figure `member:<n>` | figure `character:<id>` |

An address keeps its owner when the party changes, but still names a cell or slot, so read it again after moving the
item. Body IDs that start with `party_member_` are kept for the party's own bodies. `actor:` and `body:` addresses
haven't changed.

## Templates, residents and references

- **A resident** is a `character` definition someone joins from. It joins as one person, once per campaign. Naming it in several places names
  the same person.
- **A template** is the same kind of definition, used by encounters and bodies to make as many people as they need.
  Having the definition creates nobody.
- **A reference** is a qualified definition ID in data (`"character": "tale:guide"`), or the character ID in a script.

So one recruit named from an area, a schedule and a conversation is written once:

```json
[
  { "type": "character", "id": "guide", "name": "Mira", "race": "rules:folk", "vitals": { "tracks": { "hit_points": { "current": 6, "max": 6 } } } },
  { "type": "event", "id": "recruit", "kind": "join", "character": "guide", "on_refused": "already_left" },
  { "type": "area", "id": "hall", "actors": [
      { "id": "mira", "name": "Mira", "at": [2, 1], "event": "recruit", "when": "not vars.mira_joined",
        "schedule": [ { "when": "campaign.hour >= 20", "at": [5, 3] } ] } ] }
]
```

```ts
// In the conversation, wherever Mira is in the marching order:
if (character_exists("tale.guide")) { op({ op: "set_character_trait", member: "tale.guide", trait: "mood", value: "glad" }); }
```

For now the figure standing in the hall is still an area actor (`actor:tale:hall@mira`) and separate from the
character who joins, so the module hides it with the actor's `when`. A later step makes them one.

Two modules may each have a `character` called `porter`: they are `town.porter` and `inn.porter`. If two characters would
get the same ID, the second is refused with a message that names both, so rename one.

## Class and race

A character definition in a ruleset with classes and races may now leave out `race`, and `levels` or the class of every level. A
character's levels all have a class or all have none. `self.class` and `self.race` read `""` for a character without
one. A character that names a `creation` still needs both.

## Saves and packed modules

Old saves don't load: the `party`, `formation`, `tactics`, `hotbar` and `combat` sections changed. In a saved character
`definition` replaces `npc`, and names the definition it was made from. Hotbars and figure changes
now follow the character, not the position.

A packed module whose script names a creature by its name needs the change above and a new release. That includes
modules packed with Tales 0.1.0.
