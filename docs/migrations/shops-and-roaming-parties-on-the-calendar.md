# Shops and roaming parties follow the calendar

*Roaming parties have since become ordinary parties, and `roaming_parties`, `update_roaming`, `engage_roaming` and
`roaming_parties()` below are gone: see [any-group-is-a-party.md](any-group-is-a-party.md). When their turns come is as
described here.*

Shops with `restock_days` and the campaign's `roaming_parties` now run as groups of the distant world. They act at set
moments, whether time passes by steps, in one long wait or through a save and reload.

**Shops.** `restock_days: 7` restocks on days 7, 14 and 21, counted from the start of the game. It used to restock at
the end of the first wait, rest or journey that came at least 7 days after the last time, and never while time passed by itself. You need to change nothing. A shop whose stock variable has `"scope": "area"` restocks in every area.

**Roaming parties take one turn an hour.** They used to take a turn for each exploration step, and at least one for each
wait or rest however short, so an hour could be 1 turn or 60. In real-time areas they took none unless the player waited.
A route stop's `wait` counts these turns, and `roaming.turn` is asked at each.

- **To keep parties that move with the player's steps,** set `roaming_turn_minutes` on the campaign to
  `clock.minutes_per_step`, which is 1 unless you set it:

  ```json
  { "type": "campaign", "roaming_turn_minutes": 1, "roaming_parties": [ ... ] }
  ```

- **`tick`, and `pass` where it takes no time,** move an area's actors but no longer roaming parties. In a script or
  test, use `wait 1h`, or the `advance_roaming` operation.
- **`roaming_auto_advance: false`, a rest's `advance_roaming: false` and the `advance_roaming` operation** work as before.
  Turns the operation gives come on top of the calendar's.
- **A stop's `depart` event no longer holds the party back.** If it opened a menu, shop or fight, the party used to stay and
  leave again an hour later. Now it leaves once.
- **When several parties are due at one moment** and the first opens something for the player, the others still take their
  turns. Their events wait until the player is free, and `engage_roaming` is refused until then.

**A party's plan can be changed by a message.** Each party is a group of `actors:roaming` under its own ID, whose state is
`{ stop, wait, next_stop }`. This sends one somewhere else on the turn it would have left anyway, with no extra turn:

```ts
send({ simulation: "actors:roaming", group: "umpani_patrol", message: { next_stop: 2, wait: null } });
```

`next_stop` is where it goes unless that stop's `when` fails, and then the first after it whose `when` holds. `wait` is the
turns until it leaves. `null` leaves one as it is. `roaming.turn` and `roaming_parties()` give `next_stop` too, and
`update_roaming` with `route_index` sets it to the stop after that one.

**Old saves.** The `shop` and `actors` sections are version 2.
