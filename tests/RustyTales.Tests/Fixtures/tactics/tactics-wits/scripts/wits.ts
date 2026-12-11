// The lurker's judgement in the crawler's crossing: it pounces on a foe that
// comes within two steps and otherwise skulks back into the dark. The lurk
// behavior's own scores always pounce; this scores the pounce 3 - distance,
// so it wins (or ties, and is listed first) at two steps or nearer, and the
// skulk's 1 wins farther off. The same rule is written as data and in C# in
// TacticsScriptTests, to the same transcript.
hook("tactics.behavior_score", (query) => {
    if (query.behavior === "tactics-rules:lurk" && query.to === "pounce") {
        return 3 - query.distance;
    }

    return undefined;
});
