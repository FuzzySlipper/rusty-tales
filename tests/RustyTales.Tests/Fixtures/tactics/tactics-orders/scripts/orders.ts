// The catacomb's orders, as a script that acts on the game (Den 11590). The
// GraveOrders C# domain (tests/RustyTales.Tests.Beacons) does the same through
// DomainContext, and the two give one transcript.

// The grave's chill bites whoever of the crew fells one of the dead: a point
// of damage and two seconds chilled, the operations tactics-rules declares.
on("tactics.member_down", (down) => {
    if (down.area === "tactics-crawler:catacomb" && !down.party && down.by === "crew") {
        op({ op: "run_operations", operations: "tactics-rules:grave_chill", creature: down.by_actor });
    }
});

// A dirge rises when a body of the dead is beaten: an event of tactics-rules.
on("tactics.body_defeated", (defeated) => {
    if (defeated.faction === "dead") {
        op({ op: "run_event", event: "tactics-rules:dirge" });
    }
});

// loose: every member of the crew throws a javelin, each where it stands.
command("loose", () => {
    for (const member of party().members) {
        op({ op: "start_action", actor: member.id, action: "tactics-rules:javelin" });
    }

    return undefined;
});
