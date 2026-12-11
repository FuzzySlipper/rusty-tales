// The sergeant's drill, as a script beside the volley domain's C# rules.
// Data declares, the script decides: the misfire hook replaces the dice
// while powder smoke hangs over the rank, and a timer on the kernel clock
// clears the smoke.

hook("volley.misfires", (shot, state) => {
    if (state.smoke) {
        // A shot fired blind through the smoke always hangs fire.
        return true;
    }

    return roll(100) <= shot.chance * 100;
});

on("volley.fired", (shot, state) => {
    set("volleys", state.volleys + 1);
    if (shot.misfired) {
        say("The sergeant barks: clear the pan, and start the pistol's drill again too!");
        op({ op: "volley_unload", firearm: "volley:pistol" });
        return;
    }

    set("smoke", true);
    say(`Powder smoke hangs over the rank after volley ${state.volleys + 1}.`);
    after(1500, "clear_smoke");
});

timer("clear_smoke", () => {
    set("smoke", false);
    say("The smoke clears.");
});
