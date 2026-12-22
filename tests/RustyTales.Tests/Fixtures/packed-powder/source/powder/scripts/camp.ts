// Campaign A's own glue: carrying kegs, the yard, and a bell and horn on this
// module's own timers to check cross-module timer order across a clock jump.

command("carry", (words) => {
    op({ op: "attach_object", id: words[1] ?? "" });
    say(`You heave up the ${words[1] ?? "nothing"}.`);
});

command("yard", () => {
    op({ op: "run_event", event: "powder:to_yard" });
});

command("bells", () => {
    after(2000, "bell");
    after(4000, "horn");
    say("The quarry foreman sets his bell for 2 s and his horn for 4 s.");
});

command("nap", () => {
    op({ op: "advance_time", minutes: 1, reason: "nap" });
});

command("tally", (_words, state) => {
    say(`Detonations so far: ${query("powder-fuse:detonations")}; the camp heard ${state.heard}.`);
});

timer("bell", () => say("The foreman's bell rings."));
timer("horn", () => say("The foreman's horn sounds."));

on("powder-fuse:detonated", (blast, state) => {
    set("heard", state.heard + 1);
    const hits = blast.destroyed.length > 0 ? ` and took ${blast.destroyed.join(", ")} with it` : "";
    say(`Camp: ${blast.object} went up in ${blast.area} at ${blast.x},${blast.y}, wounding ${blast.wounded}${hits}.`);
});
