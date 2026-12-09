# Provenance: sample-crypt

All content in this module (areas, events, variables and the campaign definition) is original, written for Rusty Tales as a small sample campaign. It uses the classic ruleset's monsters and items and the placeholder-art assets by their logical IDs.

The gate shrine and its five-gold healing fee are original sample content.
Its heal operation uses the required ruleset's track and the existing
operation vocabulary.

The roadside rest option and its one-in-six rat encounter are original sample
content. Recovery uses Classic's licensed natural resting policy.

The gate guide NPC and recruitment/dismissal events are original characters
and sample content. Its character data uses the required Classic ruleset.

The altar's dagger offering is original sample content. It is offered only
while the party owns a dagger and consumes one copy before the rest event.
The guards give the dagger through a separate inventory event after their
money treasure.

The catacombs generator (`generators/catacombs.json`), its ossuary fragment
and the area baked from it (`areas/catacombs.json`, recipe in
`source/gen/catacombs.json`) are original sample content showing a layered
first-person generator. The baked area itself is not reachable in play.

The catacomb floors below the crypt (the `depth` and `relic_floor`
variables, the stair at the depths' south-west cell and the climb, delve,
ossuary and relic events) are original sample content. Each floor is made by
the catacombs generator for the campaign's seed, keyed by its depth.
