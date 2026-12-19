// A reusable timed explosive. A verb lights it; each lit object holds its own fuse
// timer tagged "fuse", so dousing one never touches another. When the fuse burns down
// the blast reads the spatial world: party members in its radius that it can see are
// wounded, other objects in its radius are destroyed when chain is set (their own
// fuses die with them), and powder-fuse:detonated tells the campaign what happened.

type Explosive = BehaviorSelfOf<"timed_explosive">;

function armVerb(self: Explosive): string {
    return self.config.arm_verb ?? "light";
}

function defuseVerb(self: Explosive): string {
    return self.config.defuse_verb ?? "douse";
}

behavior("timed_explosive", {
    verb: {
        decide: (q, self) => {
            if (q.verb === armVerb(self)) {
                return self.state.armed ? { kind: "refuse", reason: `${self.owner.name} is already burning.` } : "take";
            }
            if (q.verb === defuseVerb(self)) {
                return self.state.armed ? "take" : { kind: "refuse", reason: `${self.owner.name} isn't lit.` };
            }
            return "pass";
        },
        run: (q, self) => {
            if (q.verb === armVerb(self)) {
                self.set("armed", true);
                self.after(self.config.fuse_ms, "fuse", { tag: "fuse" });
                say(self.config.cue ?? `${self.owner.name} starts to hiss.`);
                return;
            }
            self.cancel_timer("fuse");
            self.set("armed", false);
            say(`You put out ${self.owner.name}'s fuse.`);
        },
    },
    timers: {
        fuse: (self) => {
            const at = [self.owner.x, self.owner.y];
            const area = self.owner.area;
            say(`${self.owner.name} explodes!`);

            let wounded = 0;
            if (self.owner.here) {
                const party = slice("board").party;
                const dx = party.x - self.owner.x;
                const dy = party.y - self.owner.y;
                const reach = Math.sqrt(dx * dx + dy * dy);
                if (reach <= self.config.radius && world.in_sight(at, [party.x, party.y], area)) {
                    for (const member of slice("party")) {
                        if (member.alive) {
                            op({ op: "apply", creature: member.name, do: { op: "damage", amount: self.config.damage } });
                            wounded++;
                        }
                    }
                }
            }

            const destroyed: string[] = [];
            if (self.config.chain === true) {
                for (const thing of world.nearby(at, self.config.radius, { kinds: ["object"], in_sight: true, area })) {
                    if (thing.id !== self.owner.object) {
                        op({ op: "destroy_object", id: thing.id, area });
                        destroyed.push(thing.id);
                    }
                }
            }
            if (destroyed.length > 0) {
                say(`The blast destroys ${destroyed.join(", ")}.`);
            }

            op({ op: "destroy_object", id: self.owner.object, area });
            set("detonations", query("powder-fuse:detonations") + 1);
            emitEvent("detonated", { object: self.owner.object, area, x: self.owner.x, y: self.owner.y, wounded, destroyed });
        },
    },
});

exportQuery("detonations", (_args, state) => state.detonations);
