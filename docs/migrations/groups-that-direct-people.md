# Groups can direct people

A group of a simulation can now say where a character or party goes while the player is elsewhere, and hand them over
when the player comes (#12121). Nothing changes for a module that doesn't ask for it.

```ts
simulation("journeys", {
  wake(group) {
    for (const news of group.news) {
      if (news.kind === "player_arrived") {
        group.request("here", { op: "hand_over", party: crew, position: { area: "tale:sluice", at: [4, 2] } });
      }
    }
    return { state: group.state, next: group.planned };
  },
});

op({ op: "start_group", simulation: "journeys", group: "gate", state, areas: ["tale:sluice"] });
op({ op: "claim", party: crew, simulation: "journeys", group: "gate", position: null });
```

`tales schema scripts` has the whole contract. In short:

- **`claim`, `transfer_claim` and `hand_over`** begin, pass on and end a group's right to direct someone. One group directs
  someone at a time. A party that travels together is directed as one, and `split: true` takes a character out of it first.
- **Whoever is directed is never where the player is.** When the player arrives, every group tied to the area (`start_group`'s
  `areas`) or with people there is woken before anything else happens there. Whoever it hands over is there; anyone it still
  directs is taken off the map.
- **Someone who follows another** goes where the group says while it directs them. Handed over in the area of whom they
  follow, they go on after them. Handed over in another, they stay there and follow no longer, as with `set_position`.
- **`cargo`** moves items with them, in the same operation. When any part of it is refused, nothing has changed.
- **`timers: "hold"`** makes their conditions wait, with those on what they wear and carry.
- **`group.news`** tells a group of the player's coming and going, and of a death, fall or removal at the moment it happens.
- **A loss is heard before a delivery is settled.** A wake that asks for `hand_over`, or passes someone on with
  `transfer_claim`, is put off until the other groups due at that moment have woken, and then runs again with their news. Ask
  for either in a `group.request` of its own; inside an action it is refused.
- **`group_people(simulation, group)`** and the `director` of a character or party say who directs whom.

If you kept a list of your own of who is on a journey and moved them with `set_position`, claim them instead: a schedule or
route then leaves them alone, and nobody else can move them.

What changed without you asking for it:

- **`create_party`, `join_party` and `set_party`** refuse to mix people whom different groups direct, or one group and none.
  Someone nobody directs may join a party that a group directs, and comes under its claim.

**Old saves.** The `simulations` section is version 2.
