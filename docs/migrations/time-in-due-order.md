# Time runs in due order

Steps, `wait`, rests, `advance_time` and turn-based exploration steps now move time the same way. The clock stops
at each moment something is due, runs it, and carries on. Before, a jump moved the clock to its end first and then
caught up. `tales module validate` can't see most of what follows, so check a campaign that uses timers, timed
conditions or a calendar.

**A handler sees the time it was due.** In a jump, `read("campaign.now_ms")`, hit points and positions inside a timer
are those of that moment, not of the jump's end. Remove any code that worked out the real time from the payload.

**A timer set by a timer can run in the same jump.** `wait 1h` runs a chain of `after(60000, ...)` timers 60 times.
Before, each jump ran one link. The same is true of a timer that calls `advance_time`: whatever falls due on the
way runs before `advance_time` returns, so call `cancel_timer` before it, not after.

**A jump inside passing time is added to it.** If a timer advances an hour during `wait 8h`, nine hours pass, and
`clock.jumped` is raised for the one hour and then for the eight.

**At one moment,** conditions and pulses run before calendar periods and script timers.

**`clock.periodic` is raised once per period,** and `periods_crossed` is gone. A handler that multiplied by it should
do its work once:

```ts
// Before
on("clock.periodic", (event) => { set("coal", state.coal - event.periods_crossed); });
// After
on("clock.periodic", () => { set("coal", state.coal - 1); });
```

**Exploration steps count toward `campaign.days`.** A step in a turn-based area already took a minute of
`game_ms`; now days, timers and conditions in game milliseconds move with it. After five steps and a day's rest
`campaign.days` is 1.0035, not 1, so compare with `>=`. `"clock": { "minutes_per_step": 0 }` still turns step time
off.

**Rolls change.** Dice for scheduled work are keyed by the work and its due time, not by the command that passed the
time. Regenerate transcripts and check that only rolled numbers moved.

**`wait 250ms` waits 250 ms.** It used to stop at the last whole step (240 ms with 20 ms steps). The rest is kept on
the clock and saved.

**Old saves don't load.** The clock section is version 2.

## Domains in C#

`ClockWork` replaces most uses of `ClockStep` and `ClockJump`. Give the next time something is due and what to do
then:

```csharp
domain.ClockWork(new ClockWork("beacons.fade", ClockPhase.Effects,
    context => NextFade(context) is long at ? new ClockDeadline(ClockTimeBasis.Simulation, at) : null,
    context => Fade(context)));
```

The runner asks again after each run, so the work must clear or move its own deadline. Work out the deadline and
the check in one place. If a rounded copy of the check disagrees, the work stays due, and the game stops with
`clock.stuck`. `KernelClock.Advance` and `CatchingUpAtMs` are gone; read `context.NowMs`.
