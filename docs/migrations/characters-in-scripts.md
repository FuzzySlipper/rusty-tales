# Scripts hold characters by ID

`party()` used to rebuild every member in full, and only the party. A script now asks for one character by its
permanent ID and reads only the fields it uses. It can also keep its own data on any character, and create one.
`party()` still exists but returns something else, and `slice("party")` is gone. `tales module validate` finds most of
the old uses in TypeScript. `tales schema scripts` lists every call, under Characters.

## Reading

| Before | Now |
| --- | --- |
| `party()` | `party().members` |
| `party()[0]`, `slice("party")[0]` | `party().members[0]` |
| `party().find((m) => m.id === id)` | `character(id)`, after `character_exists(id)` if it may be gone |
| `party().length` | `party().members.length` |
| `project("x", { reads: ["party"] }, (state, reads) => reads.party)` | the same calls inside the view |
| a panel's `"source": "party"` | `"source": "view:<name>"`, a view of your own (below), or another source if the panel shows nothing of the party |

A member's fields have moved into parts. `id`, `name`, `tags` and `traits` stay where they were.

| Before | Now |
| --- | --- |
| `m.tracks.find((t) => t.id === "hp")?.current`, or `tracks.hp` in the slice | `m.vitals.tracks["hp"]?.current` |
| `m.pools`, `m.conditions` | `m.vitals.pools`, `m.vitals.conditions` |
| `m.down`, `m.alive` | `m.vitals.down`, `!m.vitals.down` |
| `m.race_id`, `m.age`, `m.attributes`, `m.derived`, `m.skills` | `m.stats.<the same>` |
| `m.class_id`, `m.class_text`, `m.classes`, `m.level`, `m.experience` | `m.progression.<the same>` |
| `m.items`, `m.equipment` | `m.belongings.equipment` |
| `m.pack`, `m.balances` | `m.belongings.pack`, `m.belongings.balances` |
| `m.spells`, `m.memorised`, `m.memorised_chosen`, `m.prepared` | `m.spells.known`, `m.spells.memorised`, `m.spells.memorised_chosen`, `m.spells.prepared` |
| `m.field_spells` | `m.spells.field` |
| `m.busy`, `m.action`, `m.phase` | `m.combat.busy`, `m.combat.action`, `m.combat.phase` |
| `m.formation_at`, `m.roles`, `m.fixed`, `m.reforming` | `formation()`, by member ID |
| `m.index` | the position in `party().members`, from 0 |

- `tracks` is keyed by ID, not a list. A `derived` value that needs a fight or dice is left out, where it was null.
- Some characters lack a part: a wolf without a class has no `progression`. Ask `m.has("progression")` first. Reading
  a field of a part that isn't there is an error.
- `position` is null for someone who is on no map.
- A handle looks each field up when it is read, so it is always current. During a fight that includes the wounds
  taken so far. Your own changes still show only after the handler has finished.
- Keep IDs in state, not handles. As data, a handle is only `{ "id": "..." }`.
- A view that reads characters is worked out afresh each time, like one that calls `read()`.

```ts
// panels.json: "source": "view:crew"
project("crew", {}, () => ({
  members: party().members.map((m) => ({ name: m.name, hp: m.vitals.tracks["hp"]?.current ?? 0 })),
}));
```

## Why the ID matters

Two soldiers may both be called Sentry. An order that looks for the name always reaches the first:

```ts
// Before
const soldier = party().find((m) => m.name === words[1]);
// After: the command, panel or event passes the ID
const soldier = character(words[1]);
op({ op: "start_action", actor: soldier.id, action: "rules:fire" });
```

A record kept by party position, or in a map keyed by name, goes to someone else after a reorder. Attach it to the
character instead, and it follows them through the party, the roster and a reload:

```json
"scripts": {
  "character_data": {
    "practice": { "type": { "map": { "record": { "ranks": "number" } } }, "default": {} }
  }
}
```

```ts
// Before
set("practice", { ...state.practice, [String(index)]: { ranks: 3 } });
// After
const known = character(id).data("practice") ?? {};
set_character_data(id, "practice", { ...known, locks: { ranks: 3 } });
```

- `data(name)` is null until something is attached. Reading, and listing with `characters({ data: "practice" })`, never
  attach anything.
- `set_character_data(id, name)` with no value attaches the declared default. With a value, it must be complete: only
  nullable fields may be left out.
- The data goes with the character when they are removed. `remove_character_data(id, name)` takes it off sooner.
- Each module sees only its own. Give others an exported query.

## Members of `tactics()` bodies

`tactics().bodies[n].members` is a list of character IDs. Ask `character(id)` for the rest:

| Before | Now |
| --- | --- |
| `body.members[0].name` | `character(body.members[0]).name` |
| `member.alive` | `!character(id).vitals.down` |
| `member.tracks.find(track => track.id === "hp")` | `character(id).vitals.tracks["hp"]` |
| `member.conditions` | `character(id).vitals.conditions` |
| `member.busy`, `member.action`, `member.phase` | `character(id).combat.busy`, `.action`, `.phase` |

A body can have no members, so check the list isn't empty first. `standing` and `total` count them as before.

## Creating characters

```ts
const porter = character_id("rules:porter", "reed_house");
op({ op: "create_character", definition: "rules:porter", key: "reed_house", data: { person: { household: "reed" } } });
```

`character_id` gives the ID before anyone exists, so store it at once. A key can be used once for each definition, even
after the character is removed. The new character is in no party and on no map. To remove one, use
`op({ op: "manage_roster", action: "delete", member: id })`.

A behavior can belong to a character. List `"character"` in its `owners` and pass it in `create_character`'s
`behaviors`. Its `start(self)` runs once, `self.owner.character` is the ID, and timers work as for objects. A behavior
that lists both kinds of owner must check `self.owner.kind`.

## Not changed yet

`area_actors()` and `roaming_parties()` stay until their people become characters too. Old saves
load, but a packed module that calls `party()` or `slice("party")` needs the changes above and a new release.
