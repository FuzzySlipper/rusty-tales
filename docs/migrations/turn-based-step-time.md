# Turn-based steps take game time

In a turn-based area each exploration step now adds a minute of game time by itself. Before, a step took no
time unless the module added some, usually by running `advance_time` from an `exploration.pass` handler. A
campaign that still does that counts every step twice.

`tales module validate` can't see this. Look for `exploration.pass` in the campaign's scripts and in those of
the modules it requires, then do one of these.

**Let the campaign's clock do it.** Remove the `advance_time` call. If a step should take something other than a
minute, say so on the campaign definition:

```json
{ "type": "campaign", "id": "quest", "clock": { "minutes_per_step": 10 } }
```

**Keep advancing time in the script**, for example because a step's length depends on the terrain. Turn the
built-in time off:

```json
{ "type": "campaign", "id": "quest", "clock": { "minutes_per_step": 0 } }
```

Real-time and stepped areas are unaffected: their time comes from the game clock.
