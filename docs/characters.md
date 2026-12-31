# Characters

Everyone in a game is a **character**: the player's hero, a shopkeeper, a wolf, the wolf a druid calls up, a porter on
another continent. There is one kind of definition, one saved state and one ID for each of them, and one set of
operations that reaches them all. This page explains the model. The exact fields and calls are in
`tales schema character`, `tales schema character-capabilities` and `tales schema scripts`, and the rules in full are in
[design.md](design.md#characters).

## What someone can do comes from the parts they have

There are no monsters, NPCs or area actors in the code. Those are words for what a definition happens to have. A part
that is missing is something that character doesn't do:

| Part of the definition | With it, they |
| --- | --- |
| `vitals` | have health and conditions, can fight, fall and die |
| `stats` | have attributes and values of their own; without it, the ruleset's defaults |
| `progression` | have classes, levels and skills, and can advance |
| `belongings` | wear, carry and own things |
| `faction` | are on a side, and can feel differently from it |
| `spells` | know spells |
| `combat` | have actions, reactions and a way to choose between them of their own |
| `position` | live somewhere: the campaign starts with them there |
| `services` | talk, trade, or do other work for people |
| `behavior` | move, keep a schedule and notice things; can have a body to fight in on a clocked map |
| `temporary` | are gone when their time runs out |

So a wolf that should grow stronger gets `progression` with a `plan` for its choices, and a rat that nobody can hurt has
no `vitals`. Being a beast or a guard is data (`race`, `tags`, `faction`), for the module's own rules to read.

A script can also keep data of its own on any character (`character_data`), which is saved and removed with them.

## A definition, and the people made from it

A definition describes someone. A character is a person in one campaign, with an ID they keep until they leave it.
Some definitions are one person, and others are a pattern for any number:

| Where they come from | How many | ID |
| --- | --- | --- |
| `character` with a `position`, or one who joins a party | the one it describes | `tale.guide` |
| written in an area's `characters` | the one it describes | `tale.market.oda` |
| an encounter, a spawned body, a `summon`, a party's `count` | a new one each time | `tale.wolf.21` |
| `create_character` with a key | one for each key | `tale.porter.reed_house` |
| bespoke TS `create_character` (no key), CLI `character make`, or imported | one | `kara.3` |

Once made, a character is their own: changing one wolf changes no other. IDs survive reordering, renaming, joining,
leaving and reloading, and are never given to someone else. Scripts, facts and saves use only the ID. A player may type
a name or a party number, which the command turns into one.

## Module-owned creation and the opt-in cross-module stable

Tales does **not** impose an out-of-the-box character creation wizard or Party Forge screen. Launching a campaign goes
straight to its `campaign.title_screen` (if declared) or directly into play (`starting_party`, or an empty party when
`campaign.party.min` is `0`/omitted). Modules that want character creation author their own flow in TypeScript using
fullscreen or modal `panel` definitions, `create_character` (which accepts optional `name`, `race`, `class`/`classes`,
`features`, `attributes`, `stat_bonuses`, `traits`, `tags`, `portrait`, `age`, `join_party`, and `wait_in_roster` with
or without a `character` template), and `tales character make` for CLI workflows.

For ruleset ecosystems whose modules want to share characters across campaigns (e.g. sequel campaigns or tavern
imports), Tales provides an **opt-in Cross-Module Character Stable & Interchange Framework** with no forced launcher UI:

- **`stable_characters(compatible_only?: boolean)`** (TS query) lists persisted entries from the host's `IStateStore`
  stable (`GameSession` Engine persistence or `tales play --stable <dir>`), marking each entry's `compatible` flag
  against the active campaign's baseline ruleset ID.
- **`export_to_stable`** persists a campaign character into the stable (updating in place via `character(id).stable_id`
  when already linked, and stamping `origin_campaign` and `ruleset_id`).
- **`import_from_stable`** reconciles a stable entry through `CharacterImport` (enforcing baseline ruleset matching,
  campaign `import` level policies, and fail-open item/spell/portrait logging) into the active party or reserve roster.
- **`remove_from_stable`** deletes an entry from the persistent stable.
- **`character.import`** remains available as a module hook for decoding external or legacy binary character files.

## Where someone is

Everyone is in one place or none, and only one thing says where. The first of these that applies:

1. A member of the player's party is where the party is.
2. A member of a tactics body written for an area, or spawned there, is where that body stands or lies.
3. A member of any other party that travels together is where that party is.
4. Anyone else has a position of their own, and a schedule can move it.

Someone with no position is on no map. They are still in the campaign, with everything they have, but nothing that
happens on a map reaches them. In a real-time or stepped area, someone in case 3 or 4 can also have a body. It belongs
to them: it is made where they are, moves them as it moves, and has their ID.

## Parties

A party is some characters who belong together: the player's, a wolf pack, a repair crew. Each character is in at most
one. A `party` definition starts with the campaign, and `create_party`, `join_party` and `leave_party` work on every
party, the player's too. A party has a leader, an order, and a stash and money in common. It either travels together or
lets its members go their own ways. Any party but the player's ends when its last member leaves.

The player's party is one of these, plus what a player needs: a size limit, commands, and a defeat that
the `party.defeat` hook can turn into waking up somewhere. A campaign can instead have one `player` character and no party.

## Fights

The people who fight are the campaign's own characters, not copies. A wound, a spent spell or a stolen ring is
a change to that character, so nothing has to be written back when the fight ends.

- **On the map** (real-time and stepped areas), people fight where they stand, in their bodies.
- **On its own screen,** a turn-based fight takes in the characters on each side and keeps who acts next to itself. Where they
  are in the world doesn't change. Enemies made for the fight, and summons without time of their own, leave the
  campaign when it ends. Choosing takes no time. Turns do as they play out, on the campaign's clock, so a poison
  or a timer runs in a fight as it does outside.

Whom a creature goes after depends on its **attitude**: `hostile`, `neutral` or `friendly`, one way. Its own attitude to
someone comes before what its faction says of theirs. Attacking someone on the map makes them hostile to the attacker.

## Down, dead and gone

| State | Means |
| --- | --- |
| Down | the combat's `defeated` rule holds. Healing ends it |
| Dead | its `dead` rule held once, or `kill` ran. Only `revive` ends it |
| Gone | no longer in the campaign |

A corpse is the character, so looting takes what they really carried and `revive` brings back that same person. When the
body goes, one of a number (the third wolf) is removed. Someone in particular stays, dead and on no map, unless `keep`
says otherwise. Everyone who leaves the campaign leaves the same way: `character.removed` is raised while they can still
be read, then what they have is put down or goes with them.

A summon is a character with a `temporary` part, bound to whoever called it. It follows them, fights beside them, and
leaves when its time is up, in a fight, during a rest or far from the player.

## While the player is elsewhere

Schedules, routes and conditions follow the calendar wherever the player is. For more than that, a **group** of a simulation can
direct someone: with `claim` it alone decides where they go, and `hand_over` gives them back. The group holds the right to
move them and nothing else. Their wounds, belongings and party stay their own, so nobody has to be turned into
numbers and back. Someone who is directed is never in the area being played: before the player arrives, the group hands
them over or they are taken off the map ([migrations/groups-that-direct-people.md](migrations/groups-that-direct-people.md)).

## One person, from shopkeeper to companion

Oda keeps a stall. She is written once, in the area where she works:

```json
{ "type": "area", "id": "market", "characters": [
  { "id": "oda", "name": "Oda", "position": { "at": [3, 0] },
    "vitals": { "tracks": { "hp": { "current": 5 } } },
    "belongings": { "pack": ["hammer"] },
    "services": { "talk": "greet" },
    "behavior": { "body": "person", "tactics": "defend" } } ] }
```

```ts
const oda = "tale.market.oda";
command("make-peace", () => {
  for (const member of party().members) op({ op: "set_attitude", character: oda, toward: `character:${member.id}`, attitude: "none" });
});
command("hire", () => op({ op: "join_party", party: party().id, character: oda }));
command("part-ways", () => op({ op: "leave_party", character: oda }));
```

1. **She works.** The campaign starts with `tale.market.oda` at her stall. The player can talk to her because she has
   `services`. She is nobody's enemy, so an attack that looks for foes passes her by.
2. **She is attacked.** The player strikes her by name. She loses health and now has a hostile attitude to that
   one character. Because her `behavior` has `tactics`, she fights back from where she stands.
3. **They make peace, and she joins.** `"none"` makes her forget what she held against each of them. She is the same character with the same ID, still wounded, still with her
   hammer. The party is now what says where she is, so the market has no second Oda.
4. **They part.** She stands where the party left her, with the wounds she has now.

At no step was she turned into a monster, a recruit or a copy.
`PeopleBodiesTests.AShopkeeperWhoIsAttackedFightsBackDrinksAPotionAndLaterJoins` plays this story in two rulesets that share
nothing.

## Changing the code

| Question | Owner |
| --- | --- |
| Who is in the campaign, and who is in which party? | `Characters/CharacterCollection.cs`, `CharacterParty.cs` |
| What does someone have? | `Characters/Character.cs`; what lasts between fights is its `Durable` |
| What does a definition's part hold? | `Characters/CharacterDefinitions.cs`; made into a person by `CharacterMaker.cs` |
| Where is someone? | `Domains/Party/Whereabouts.cs`; `Placing.cs` moves them |
| How do they feel about someone? | `Characters/Attitudes.cs` |
| Who joins or leaves a party? | `Domains/Party/Parties.cs` |
| Who leaves the campaign? | `Domains/Party/Temporary.cs`, for everyone |
| What do they do by themselves? | `Domains/Actors/` |
| Who directs them from afar? | `Domains/Party/Claims.cs` |

All of these are in `src/RustyTales.Core/`. [architecture.md](architecture.md) has the rest. When you add something:

- **Ask for the part, not the kind of person.** Code that handles health goes through whoever has `vitals`. If you need to
  know whether someone is a monster or in the player's party, a part or an attitude is probably missing.
- **Give new state to the character.** A domain registers a `CharacterCapability<T>`; `behavior` and `temporary` are the two
  built in. It is then saved, copied and removed with them.
- **Hold an ID, and read the character when you need it.** Don't copy their health, place or things into a record of your own.
- **Ask `Whereabouts` where someone is.** Don't work it out from the party or a body.

Modules written before this model are converted with the guides in [migrations](migrations/), starting with
[one-character-definition.md](migrations/one-character-definition.md).
