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

// An objective over the domain's events: clear the catacomb of its ghoul and
// its pack of tomb rats. Each monster member that goes down is counted with
// who felled it; each body defeated (raised last, after its spoils and its
// on_defeat event) counts toward the two, and the second meets the objective.
on("tactics.member_down", (down, state) => {
    if (down.area !== "tactics-crawler:catacomb" || down.party) {
        return;
    }

    set("felled", state.felled + 1);
    const by = down.by_actor === "" ? "something" : party().members.find(member => member.id === down.by_actor)?.name ?? down.by_actor;
    say(`Objective: ${by} fells ${down.member} of ${down.body} at ${down.now_ms} ms (${state.felled + 1} felled).`);
});

on("tactics.body_defeated", (defeated, state) => {
    if (defeated.area !== "tactics-crawler:catacomb" || defeated.faction === "party") {
        return;
    }

    set("cleared", state.cleared + 1);
    say(`Objective: ${defeated.body} is beaten (${defeated.definitions.length} ${defeated.definitions.length === 1 ? "member" : "members"}), ${state.cleared + 1} of 2.`);
    if (state.cleared + 1 === 2) {
        set("clear", true);
        say(`Objective met at ${defeated.now_ms} ms: the catacomb is clear, ${state.felled} felled.`);
    }
});
