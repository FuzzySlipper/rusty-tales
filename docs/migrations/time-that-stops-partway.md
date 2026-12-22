# Waits, rest, travel and training can stop partway

Something in the distant world can now ask for the player while time passes, and what the party was doing stops there:

```ts
group.request("call", { op: "interrupt", reason: "A rider catches up with you.", event: "road:rider" });
```

`tales schema scripts` says what it stops. `wait` and rest stop without any change to your module, but only
when a script uses `interrupt`, or something that comes due opens a menu, service or fight.

**To let a journey be interrupted,** say where that leaves the party. The same fields work on a fare route, a `travel` event,
a trigger's `travel` and the `travel` operation:

```json
{ "id": "mist", "area": "isle", "entry": "quay", "cost": 250, "currency": "rules:gold", "days": 2,
  "interrupted_at": { "area": "open_sea", "entry": "deck" },
  "arrive_when": "campaign.var.harbor_open", "closed_event": "turned_back" }
```

**To let a lesson be interrupted,** set `"interruptible": true` on the training event. `unfinished_event` runs when the
trainee can't take the level at the end.

The party goes on with `continue`, or gives up with `abandon`. Events that your event or script put after the journey or lesson
wait for its real end: they run once it is over, and not at all when it is abandoned. One journey or lesson waits at a time, so
another that begins meanwhile isn't interrupted. If your module has a command with either name, rename it.

What changed without you asking for it:

- **A trainer gives the level at the end of the lesson,** not before its days pass. The line "trains for" comes first, and
  "'s training is done" last. A trainee who dies, leaves the party or loses the experience meanwhile gets no level, and
  the fee is spent.
- **On a journey the party is on no map.** Roaming parties can't meet it, and a hazard where it set out can't hurt it. Its own conditions go on.
- **If something on the way moves the party to another area,** it stays there and doesn't also arrive.
- **A `travel` event's `next` and a rest's `next`** run when the journey or rest ends, also if a failed wake held it up.
- **A script's `travel` with `days`, and a rest that a script begins, start once the handler is done.** Operations after one in the
  same handler run before its time passes, not after. Events after it (`run_event`, `event`) wait for its end. To
  do something on arrival, use an event, a `travel` event's `next`, or `on("area.entered")`.
- **The exploration turn of a command that begins a journey or rest** is counted before the time passes, and `exploration.pass` comes after.
- **Events after a journey or rest that was begun from a conversation** no longer have the speaker. The conversation
  itself opens again with everything it knew.
- **In a Superhot or stepped area, a request for the player waits until the action has finished.**
- **A Superhot area is still Superhot after a save is loaded.** Before, its time ran freely until the party left and came back.
  A choice made with `superhot on` or `superhot off` is saved too, and lasts until the party enters another area.
- **Rest rolls its own dice** for each period, so a seeded game can meet other wandering monsters than before.
- **`rest.completed`** has `reason`, and its `hours` count part of a period. **`clock.jumped`** has `left_game_ms`.

**Hosts.** `CampaignRunner.WorkPerTurn` spreads a lot of scheduled work over several calls. A host that sets it calls
`ContinuePassing` while `StillPassing` is true.

**Old saves.** The `clock` section is version 5.
