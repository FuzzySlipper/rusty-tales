# Tactics fixtures

Original test fixture modules for the real-time tactics domain
(`src/RustyTales.Core/Domains/Tactics`, Den task 11542 and its slices). They
copy no published rules, text or tables.

- `tactics-rules/` — a small ruleset both campaigns build on: attributes,
  hit points, a fighter, slot layouts, the bodies they share, weapons with
  per-copy state (`loaded`, `bayonet_fixed`) and the timed actions (slash,
  bash, parry; fire, reload, fix and unfix bayonet, thrust; howl).
- `tactics-crawler/` — a Grimrock-style real-time crawler: the party moves as
  one body with timed steps, turns and dodges through a crypt where skeletons
  and rats walk routes, contest cells and are knocked back. Ada and Brom
  attack with windups, recoveries and cooldowns; a loose stone at [0, 1]
  interrupts what they are winding up.
- `tactics-skirmish/` — a musket squad of three on a hedge field: shots
  followed by automatic reloads, a fixed bayonet cutting a reload short, and
  a raider walking a route.

Scripts: `tactics-crawler.script` (movement), `tactics-crawler-actions.script`
and `tactics-skirmish.script` (actions).

Each later slice extends these modules and their golden transcripts
(`tests/RustyTales.Tests/Golden/tactics-*.txt`) and scripts
(`tests/RustyTales.Tests/Fixtures/scripts/tactics-*.script`).
