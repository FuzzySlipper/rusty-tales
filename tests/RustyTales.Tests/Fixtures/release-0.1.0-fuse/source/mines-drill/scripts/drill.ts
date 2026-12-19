// Campaign C: sounds powder-alarm's exported action, found with `tales module inspect deps/powder-alarm-0.1.0.rpak exports`.

command("drill", () => {
    action("powder-alarm:sound", { message: "Clear the range!", blasts: 2 });
    say("You pull the drill cord.");
});

command("misfire", () => {
    action("powder-alarm:sound", { message: "Nobody hears this.", blasts: 0 });
    say("You tug the cord half-heartedly.");
});

command("tally", () => {
    say(`The alarm has sounded ${query("powder-alarm:soundings")} time(s).`);
});
