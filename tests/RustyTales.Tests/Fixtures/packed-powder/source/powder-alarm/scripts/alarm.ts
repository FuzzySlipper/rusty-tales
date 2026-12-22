// A reusable camp alarm another module sounds through the exported action powder-alarm:sound.

exportAction("sound", (args, state) => {
    if (args.blasts < 1) {
        return `The alarm needs at least one blast (got ${args.blasts}).`;
    }
    for (let blast = 1; blast <= args.blasts; blast++) {
        say(`Alarm ${blast}/${args.blasts}: ${args.message}`);
    }
    set("soundings", state.soundings + 1);
    return undefined;
});

exportQuery("soundings", (_args, state) => state.soundings);
