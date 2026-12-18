// The sergeant's drill for the skirmish's musket squad: a script over the
// tactics domain's hook points, with no definitions of its own.

// Each musket aims along its own file: a member right of the board's centre
// takes the nearest raider right of the line or straight on, one left of it
// the nearest left or straight on, and the centre file the nearest of all.
// Candidates come nearest first, so the first that fits is the one.
hook("tactics.select_target", (query) => {
    const fits = query.candidates.filter((candidate) =>
        candidate.faction === "raiders" && (query.at.x === 0 || candidate.side === 0 || Math.sign(candidate.side) === Math.sign(query.at.x)));
    return fits[0]?.body;
});

// When a shot is done, the sergeant calls a hold: for a second and a half the
// squad finishes its loads, and a reload isn't cut short by another order.
// A small state machine: ready -> hold on a shot, hold -> ready on the timer.
hook("tactics.follow_up", (query, state) => {
    if (query.action === "tactics-rules:fire" && state.drill === "ready") {
        set("drill", "hold");
        say("The sergeant calls a hold: finish your loads.");
        after(1500, "steady");
        return query.ready[0] ?? null;
    }

    return undefined;
});

timer("steady", () => {
    set("drill", "ready");
    say("The sergeant lifts the hold.");
});

hook("tactics.interrupt", (query, state) => {
    if (state.drill === "hold" && query.action === "tactics-rules:reload" && query.cause === "action") {
        return false;
    }

    return undefined;
});
