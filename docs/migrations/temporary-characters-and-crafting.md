# Temporary characters, and work anyone can do

Someone who is only there for a while is now an ordinary character with a time that runs out, in a fight or out of one.
Anyone can work at a recipe, from the places a module names. Saves are still read.

## What plays differently

- **The dead who are one of a number leave the campaign with their bodies.** The third wolf of a pack is removed once its
  corpse is gone, and `character("<id>")` no longer finds it. Characters written in a module, made by a script with a `key` or
  once in the player's party stay, on no map. Put `"keep": true` on a definition whose counted characters a script still
  reads after that, or `"keep": false` on one that should go.
- **Summons in a fight raise `character.removed`** when they leave with it. One given `lasts_ms` outlives the fight and stands
  beside its summoner afterwards. When its summoner escapes, it escapes too.
- **Someone who is down can't craft.** The `craft` and `mix` commands refuse them.
- **Everyone who may take levels without a player needs a plan.** `tales module validate` reports `character.plan` for a
  definition with `progression` whose levels offer a choice, when it stands somewhere, belongs to a party, an encounter or
  a tactical body, is someone's `partner`, or is named by a `summon` or `spawn_body` operation. Add `progression.plan`.
  Someone a script calls up can't be seen there; they wait at the choice, and a line says why.
- **What a recipe makes has to fit `to` all together**, before anything is used up.
- **A recipe's check gives practice** when it names a `skill`, as an event's check does.

## Summon and send away

| To | Write |
| --- | --- |
| call someone up outside a fight | `summon` in a spell, item, event or `apply` operation. They stand beside whoever acts and follow them |
| limit how long they stay | `"lasts_ms"` on `summon`, or a `"temporary": { "lasts_ms": 60000 }` block on the definition |
| have what they carry go with them | `"items": "vanish"`. Without it, it drops where they stood |
| give them longer, or send them away | `set_temporary` with `lasts_ms`: more time, `0` to go now, `null` to stay for good |
| bind someone to a character, or free them | `set_temporary` with `bound_to` |
| have anyone follow someone | `set_behavior` with `"follow": "<character ID>"`, `""` to stop |
| act as someone goes | `on("character.removed", ...)`. They can still be read there, their things moved, and more time given |

A script that kept its own timer to delete a summoned character can drop it.

## Work

```ts
const work = { character: smith, recipe: "mine:hinge", from: [`character:${smith}`, `party:${crew}`], to: `party:${crew}` };
const plan = can_craft(work);
if (plan.possible) op({ op: "craft", ...work });
else say(plan.reason);
```

Items come only from the places in `from`, in that order. Without `from`, the crafter uses what they carry, and the player's
characters what their party carries too. Track costs, the check and the practice are the crafter's. `craft.finished` says how it
went and what it used and made.

| New on a recipe | Means |
| --- | --- |
| `requires`, `requires_text` | what the crafter has to be, such as `"self.smithing >= 40"`, and what anyone else is told |
| `tools` | items the crafter needs at hand, worn or in a place supplies come from, and keeps |

`transfer_item` takes the same places: it can now also take from `floor:<x>,<y>`, and from an object in another area as
`object:<area>@<id>`.
