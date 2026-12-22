# Fights take game time

A fight on its own screen now runs on the campaign's clock. Choosing takes no time. Each round takes the combat's
`round_seconds`, shared among its turns as they play out. Before, the clock stood still for the whole fight.

**Say what a turn effect does outside a fight.** `tales module validate` reports `condition.outside-combat` for a
condition that has `each_turn` or `end_of_turn` and neither `each_step` nor `each_action_turn`. Add one of:

```json
"outside_combat": "end"
"outside_combat": "continue"
```

`end` removes it when the fight ends. Use it for a stun or a grapple. `continue` runs `each_turn` and then
`end_of_turn` on the game clock, once per `round_seconds`, until it ends. Use it for poison, burning or dying. Its
operations must also work outside a fight, so `damage` and `heal` need a `track`, expressions can't read `combat`,
and operations such as `flee` are refused. Before, such a condition stayed on the character and did nothing until
the next fight.

**`rounds` works everywhere.** Events, items, spells and tile effects may now apply a condition with `rounds` and
`values`. Outside a fight a round is `round_seconds` of game time. In a fight nothing changes: the holder's turns are
counted, as `rounds_end` says.

**Timers and pulses go off during a fight.** They run between turns, at the moment they are due. An `effect` event
lands at once, and can put a fighter down before their turn. Any other event waits until the fight is over. A module
that relied on a fight stopping the clock should check timers set shortly before one.

**`campaign.days` and the calendar move with fights.** Two one-minute rounds add two minutes. Compare with `>=`.

**Regenerate transcripts** that show the time after a fight.

**Old saves don't load.** The combat section is version 3. The character field `condition_rounds` is gone, and
`condition_next_turn_ms` is new. Remove `condition_rounds` from character files.

**`combat continue`** goes on with a fight that stopped partway through a turn's time, because something due then
failed. The turn isn't taken again.

## When everyone falls

A fight in which every fighter on both sides is defeated is now lost for the party: the event runs `on_lose`, and
the party's defeat is dealt with as in any lost fight. Before, it ran `on_draw`. `on_draw` is left for fights that
run out of rounds with someone standing on both sides. If a module's `on_draw` dealt with both sides falling, move
that part to `on_lose`.
