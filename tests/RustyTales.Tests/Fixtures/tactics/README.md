# Tactics fixtures

Original test fixture modules for the real-time tactics domain
(`src/RustyTales.Core/Domains/Tactics`, Den task 11542 and its slices). They
copy no published rules, text or tables.

- `tactics-rules/` — a small ruleset both campaigns build on: attributes,
  hit points, a fighter, slot layouts, the bodies they share, weapons with
  per-copy state (`loaded`, `bayonet_fixed`) and the timed actions (slash,
  bash, parry; fire, reload, fix and unfix bayonet, thrust; howl). Its
  `formations.json` holds the party formations, at local coordinates (`rows`,
  two files abreast at x -1 and 1 with the centre line between them, two
  deep; `square`, three by three around a fixed commander at 0,0; both with
  `strikeable: self.hp > 0`) and the `reform` action they re-form with.
- `tactics-crawler/` — a Grimrock-style real-time crawler: the party moves as
  one body with timed steps, turns and dodges through a crypt where skeletons
  and rats walk routes, contest cells and are knocked back. Ada and Brom
  attack with windups, recoveries and cooldowns; a loose stone at [0, 1]
  interrupts what they are winding up.
- `tactics-skirmish/` — a musket squad of three on a hedge field: shots
  followed by automatic reloads, a fixed bayonet cutting a reload short, and
  a raider walking a route.
- Targeting (11557), in its own files: `tactics-rules/targeting.json` (the
  bodies, aimed actions and hit events), `tactics-crawler/corridor.json` (a
  bone corridor through the interactable stairs cell, where a crossbow and a
  bone archer shoot along the passages and a rat's route crosses a weighted
  plate that looses darts) and `tactics-skirmish/ridge.json` (a cart ridge
  through the interactable hedge cell, with lane and cone targeting, a hedge
  that blocks sight and an overturned cart that blocks shots).
- Blows through the formation board (11581), in their own files:
  `tactics-rules/blows.json` (a brute and its cudgel, a cone that strikes at
  once) and a `yard.json` in each campaign (an open yard with the party at
  its centre and a brute the script steers; the blow tests start the
  campaign there).
- Behaviors (11559), in their own files: `tactics-rules/behaviors.json` (a
  warden, a thicket, a carrion rat, a club, and the sentry, sniper and
  skittish behaviors), `tactics-skirmish/orchard.json` (a walled orchard
  past the ridge, where a warden patrols, notices the squad, chases it and
  searches behind a thicket) and `tactics-crawler/ossuary.json` (an ossuary
  past the corridor, where a bone sniper holds its range and a rat flees).
- Members (11585), in their own files: `tactics-rules/members.json`
  (monsters, the spear line and lantern crew party bodies, a bandit, the
  brigands, a ghoul, a rat pack, their actions and behaviors, a brigand
  formation and on_defeat events), `tactics-skirmish/bandit_yard.json` (a
  bandit yard past the orchard: a lone bandit and three brigands as one body) and
  `tactics-crawler/catacomb.json` (a catacomb past the ossuary: a lone
  ghoul and three tomb rats as one body).

- Script hooks (11561): two extension modules of TypeScript over the
  domain's hook points, used with `--extension`, so every other test runs
  the fixtures as data alone. `tactics-drill/` gives the skirmish a
  targeting preference (`tactics.select_target`: each musket aims along its
  own file of the board), a follow-up (`tactics.follow_up`) that calls a
  hold on a script timer after each shot, and an interrupt rule
  (`tactics.interrupt`: no reload is cut short while the hold stands).
  `tactics-wits/` gives the crawler an AI score (`tactics.behavior_score`)
  for the lurker in `tactics-crawler/crossing.json` (past the catacomb's
  [0, 1]; its body and `lurk` behavior are `tactics-rules/wits.json`), and
  an objective in the catacomb kept from the domain's events
  (`tactics.member_down`, `tactics.body_defeated`): it counts the monsters
  felled and is met when both bodies are beaten. The
  hooks are asked when a decision comes up (an action ends, starts or aims,
  a body thinks), never once per clock step. Validating compiles the
  scripts beside their sources, so tests copy the fixtures first.

- Acting on the game (11590): `tactics-orders/` is a script that acts on the
  catacomb through operations, and `GraveOrders`
  (`tests/RustyTales.Tests.Beacons/GraveOrders.cs`) its C# twin through
  `DomainContext`: whoever of the crew fells one of the dead runs
  `tactics-rules:grave_chill` (a point of damage and two seconds of
  `chilled`, `tactics-rules/orders.json`), a body of the dead beaten runs the
  `dirge` event, and `loose` starts a javelin for each crew member. The
  scripts also order `act <action> all`.

Scripts: `tactics-crawler.script` (movement), `tactics-crawler-actions.script`
and `tactics-skirmish.script` (actions); `tactics-corridor.script` and
`tactics-ridge.script` (targeting); `tactics-crawler-formation.script` and
`tactics-skirmish-formation.script` (formations); `tactics-orchard.script` and
`tactics-ossuary.script` (behaviors); `tactics-crawler-blows.script` and
`tactics-skirmish-blows.script` (blows from every side, cast through the
board); `tactics-bandit-yard.script` and `tactics-catacomb.script` (members);
`tactics-drill.script`, `tactics-drill-after.script` and
`tactics-drill-aim.script` (the drill), `tactics-crossing.script` (the
lurker) and `tactics-orders.script` with `tactics-orders-after.script` (the
orders).

Each later slice extends these modules and their golden transcripts
(`tests/RustyTales.Tests/Golden/tactics-*.txt`) and scripts
(`tests/RustyTales.Tests/Fixtures/scripts/tactics-*.script`).

The formation planner (11547) is `tactics-rules/panels.json`, a module panel
over the `formation` slice. Its board shows the positions by coordinate, a
member picked and placed on a position sends `formation place <member>
<x,y>`, a second board shows who a blow from each side strikes and which
approaches are exposed, as the domain reports them, and its buttons send
`formation preview`, `execute` and `cancel` (F opens it). A role goes with
its position: `command_line` (in `formations.json`) has a commander position
that isn't fixed, and the planner's tests stand the skirmish's squad in it to
give Hale the commander's role by placing him there.
