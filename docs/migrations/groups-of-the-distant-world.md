# Groups of the distant world

A module can declare simulations in `scripts.simulations`: groups that keep a record each and say when they next
matter. Tales wakes them in order with timers and conditions, however time is passed. `tales schema scripts` has the
contract and an example, and `tales sim world <campaign> --days 30 --check-splits` tests a world with nobody playing.

**You need to change nothing** unless a module does one of these:

- **It uses one of these names at the top level of a script:** `simulation`, `send`, `group_state`, `group_value` or
  `group_status`. They are Tales functions now, so rename yours.
- **It registers a command called `simulation`.** That word now shows and settles failed wakes.
- **It simulates its world from timers or `clock.jumped`.** That still works. Moving to groups saves each part
  separately and loads only the one that wakes, where a timer loads all of a module's state.

**Moving a timer-driven world to groups.** Put what one place remembers in the group's state, and return the next time
instead of calling `after`. Times are calendar milliseconds (`read("campaign.game_ms")`), not the simulation clock
that `after` counts in:

```ts
// Before: one state for every town, and a timer that sets itself again
timer("harvest", (state) => { set("towns", state.towns.map(harvest)); after(DAY, "harvest"); });
// After: one group a town
simulation("towns", { wake: (group) => ({ state: harvest(group.state), next: group.now + DAY }) });
```

**A failed wake stops time.** Unlike a broken timer, which is reported and passed over, it stops everything until
`simulation retry` or `simulation set_aside`. `tales play` stops there and exits with a failure, so a test run can't
carry on in a damaged world. If a timer's own `advance_time` or a rest was passing time when it happened, the rest of
that handler or command runs at the stopped moment, and the time still to pass follows the retry. In a fight, the
turn's time stops there too, combat commands are refused, and the fight goes on after the retry without
`combat continue`.

**Rolls after a jump change.** What a wait, rest or `advance_time` sets off when it arrives rolls on dice keyed by the
jump, not by the command. Regenerate transcripts that roll in `clock.jumped`.

**Old saves don't load.** The clock section is version 3.

## Domains in C#

`DomainRegistration.Simulation(new Simulation("domain:name", state, message, wake))` declares one. Start, stop and
message its groups with `Groups`. In a wake, change the world only through `wake.Request` and `wake.Then`.
