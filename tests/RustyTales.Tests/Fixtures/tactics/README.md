# Tactics fixtures

Original test fixture modules for the real-time tactics domain
(`src/RustyTales.Core/Domains/Tactics`, Den task 11542 and its slices). They
copy no published rules, text or tables.

- `tactics-rules/` — a small ruleset both campaigns build on: attributes,
  hit points, a fighter, slot layouts and the bodies they share.
- `tactics-crawler/` — a Grimrock-style real-time crawler: the party moves as
  one body with timed steps, turns and dodges through a crypt where skeletons
  and rats walk routes, contest cells and are knocked back.
- `tactics-skirmish/` — a squad skirmish (from slice 2.2b).

Each later slice extends these modules and their golden transcripts
(`tests/RustyTales.Tests/Golden/tactics-*.txt`) and scripts
(`tests/RustyTales.Tests/Fixtures/scripts/tactics-*.script`).
