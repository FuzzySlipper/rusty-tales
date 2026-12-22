// Campaign B: a minefield. The mines are powder-fuse's timed_explosive, attached with
// this campaign's own verbs (trip/disarm, prime/cut) and fuses.

command("carry", (words) => {
    op({ op: "attach_object", id: words[1] ?? "" });
    say(`You shoulder the ${words[1] ?? "nothing"}.`);
});

command("bunker", () => {
    op({ op: "run_event", event: "mines:to_bunker" });
});

command("siren", () => {
    after(1000, "siren");
    after(2000, "all_clear");
    say("The range officer winds the siren: 1 s to the wail, 2 s to the all-clear.");
});

command("dig", () => {
    op({ op: "advance_time", minutes: 5, reason: "digging in" });
});

command("count", (_words, state) => {
    say(`Craters: ${state.craters}; powder-fuse counts ${query("powder-fuse:detonations")}.`);
});

timer("siren", () => say("The siren wails."));
timer("all_clear", () => say("All clear."));

on("powder-fuse:detonated", (blast, state) => {
    set("craters", state.craters + 1);
    say(`A crater opens at ${blast.x},${blast.y} in ${blast.area} (${blast.wounded} hurt, ${blast.destroyed.length} more destroyed).`);
});
