using System.Text;
using System.Text.Json;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Tests;

/// <summary>
/// Milestone 2.2 (#11935): reusable data-attached TypeScript behaviors. A module declares a behavior's
/// config and per-instance state in module.json and implements it with behavior(); campaigns attach it
/// to board objects with per-placement config. Tales checks configs, keys instance state and timers by
/// (owner, behavior), scopes timer tags to the instance, moves them with carried objects, clears them
/// when the owner is destroyed, and dispatches verbs to the target's own behaviors.
/// </summary>
public sealed class ScriptBehaviorsTests
{
    private static readonly DomainRegistry BuiltIn = TalesDomains.Default;

    private const string Room = """["+--+--+--+", "|        |", "+  +  +  +", "|        |", "+  +  +  +", "|        |", "+--+--+--+"]""";

    private const string ExplosivesScript = """
        behavior("timed_explosive", {
            verb: {
                decide: (q, self) => {
                    if (q.verb === "light") {
                        return self.state.armed ? { kind: "refuse", reason: `${self.owner.name} is already lit.` } : "take";
                    }
                    if (q.verb === "douse") {
                        return self.state.armed ? "take" : "pass";
                    }
                    return q.verb === "plant" ? "take" : "pass";
                },
                run: (q, self) => {
                    if (q.verb === "plant") {
                        op({ op: "spawn_object", id: "planted", kind: "plate", name: "Planted Plate", at: [0, 2],
                             behaviors: [{ id: "pkg-traps:pressure_plate", config: { damage: 7 } }] });
                        return;
                    }
                    if (q.verb === "douse") {
                        self.cancel_timer("fuse");
                        self.set("armed", false);
                        say(`doused ${self.owner.object}@${self.owner.area}`);
                        return;
                    }
                    self.set("armed", true);
                    self.set("lit_count", self.state.lit_count + 1);
                    self.after(self.config.fuse_ms, "fuse", { tag: "fuse", payload: { lit: self.state.lit_count + 1 } });
                    say(`lit ${self.owner.object}@${self.owner.area} fuse=${self.config.fuse_ms} cue=${self.config.cue ?? "none"}`);
                },
            },
            timers: {
                fuse: (self, payload) => {
                    const p = payload as { lit: number };
                    say(`boom ${self.owner.object}@${self.owner.area} r=${self.config.radius} lit=${p.lit}`);
                    if (self.config.chain !== null) {
                        op({ op: "destroy_object", id: self.config.chain, area: self.owner.area });
                    }
                    op({ op: "destroy_object", id: self.owner.object, area: self.owner.area });
                },
            },
        });
        """;

    private const string TrapsScript = """
        behavior("fragile", {
            verb: {
                decide: (q, self) => q.verb === "smash" || q.verb === "swap" || q.verb === "haul" ? "take" : "pass",
                run: (q, self) => {
                    if (q.verb === "smash") {
                        op({ op: "destroy_object", id: self.owner.object, area: self.owner.area });
                    } else if (q.verb === "swap") {
                        op({ op: "destroy_object", id: self.owner.object, area: self.owner.area });
                        op({ op: "spawn_object", id: self.owner.object, kind: "crate", name: "New Crate", at: [2, 2],
                             behaviors: [{ id: "pkg-traps:fragile" }] });
                    } else {
                        // A campaign event this module can't name in its types: the test's way to carry the owner mid-handler.
                        op({ op: "run_event", event: "bx-camp:to_cellar" as never });
                    }
                    self.set("hits", self.state.hits + 1);
                    self.after(100, "echo");
                },
            },
            timers: {
                echo: (self) => { say(`echo ${self.owner.object}@${self.owner.area} hits=${self.state.hits}`); },
            },
        });
        behavior("pressure_plate", {
            verb: {
                decide: (q, self) => q.verb === "light" || q.verb === "push" ? "take" : "pass",
                run: (q, self) => {
                    self.set("sprung", true);
                    say(`trap ${self.owner.object} ${q.verb} dmg=${self.config.damage}`);
                },
            },
        });
        """;

    private static (int Code, string Output) RunCli(TempModules scratch, params string[] args)
    {
        using StringWriter output = new();
        int code = TalesCli.Run(args, output, scratch.Root, BuiltIn);
        return (code, output.ToString());
    }

    /// <summary>A ruleset, two unrelated behavior extensions and a campaign with two areas that both hold barrel_1.</summary>
    private static string CreateFixture(TempModules scratch, string? hallObjects = null, string campaignScript = "")
    {
        scratch.Manifest("bx-art", """
            { "format": 1, "id": "bx-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test." }
            """);
        scratch.Manifest("bx-rules", """
            { "format": 1, "id": "bx-rules", "kind": "ruleset", "version": "0.1.0", "title": "Rules", "requires": [], "provenance": "Test." }
            """);
        scratch.Write(Path.Combine("bx-rules", "core.json"), """
            [
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 20, "default": 12 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "class", "id": "fighter", "name": "Fighter", "levels": [{ "xp": 0, "hp": "10" }] },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "12" },
              {
                "type": "spell", "id": "vanish", "name": "Vanish", "lists": { "fighter": 1 },
                "range": "3", "duration": "instant", "area": "1 object", "casting_time": "1",
                "field": { "target": "object", "range": "3", "operations": [{ "op": "set_object_visibility", "action": "remove" }] },
                "description": "Removes an object."
              }
            ]
            """);

        scratch.Manifest("pkg-explosives", """
            {
              "format": 1, "id": "pkg-explosives", "kind": "extension", "version": "0.1.0", "title": "Explosives",
              "requires": [{ "id": "bx-rules", "version": "^0.1.0" }], "provenance": "Test.",
              "scripts": {
                "files": ["scripts/explosives.ts"],
                "behaviors": {
                  "timed_explosive": {
                    "description": "Lit with `light`, doused with `douse`; explodes when its fuse runs out.",
                    "config": { "fuse_ms": "number", "radius": "number", "cue": "string?", "chain": "string?" },
                    "state": { "armed": false, "lit_count": 0 }
                  }
                }
              }
            }
            """);
        scratch.Write(Path.Combine("pkg-explosives", "scripts", "explosives.ts"), ExplosivesScript);

        scratch.Manifest("pkg-traps", """
            {
              "format": 1, "id": "pkg-traps", "kind": "extension", "version": "0.1.0", "title": "Traps",
              "requires": [{ "id": "bx-rules", "version": "^0.1.0" }], "provenance": "Test.",
              "scripts": {
                "files": ["scripts/traps.ts"],
                "behaviors": {
                  "pressure_plate": {
                    "config": { "damage": "number" },
                    "state": { "sprung": false }
                  },
                  "fragile": {
                    "description": "smash and swap remove the object, haul carries it to the cellar; each then queues self effects.",
                    "state": { "hits": 0 }
                  }
                }
              }
            }
            """);
        scratch.Write(Path.Combine("pkg-traps", "scripts", "traps.ts"), TrapsScript);

        string objects = hallObjects ?? """
            [
              { "id": "barrel_1", "name": "Red Barrel", "at": [1, 0],
                "behaviors": [{ "id": "pkg-explosives:timed_explosive", "config": { "fuse_ms": 1000, "radius": 2, "cue": "hiss" } }] },
              { "id": "barrel_2", "name": "Blue Barrel", "at": [2, 1],
                "behaviors": [{ "id": "pkg-explosives:timed_explosive", "config": { "fuse_ms": 1000, "radius": 3 } }] },
              { "id": "plate_1", "name": "Pressure Plate", "at": [0, 1],
                "behaviors": [{ "id": "pkg-traps:pressure_plate", "config": { "damage": 4 } }] },
              { "id": "keg", "name": "Powder Keg", "at": [1, 2],
                "behaviors": [{ "id": "pkg-explosives:timed_explosive", "config": { "fuse_ms": 5000, "radius": 1 } }] }
            ]
            """;

        string campDir = scratch.Manifest("bx-camp", """
            {
              "format": 1, "id": "bx-camp", "kind": "campaign", "version": "0.1.0", "title": "Camp",
              "requires": [
                { "id": "bx-rules", "version": "^0.1.0" },
                { "id": "bx-art", "version": "^0.1.0" },
                { "id": "pkg-explosives", "version": "^0.1.0" },
                { "id": "pkg-traps", "version": "^0.1.0" }
              ],
              "provenance": "Test.",
              "scripts": { "files": ["scripts/camp.ts"] }
            }
            """);
        scratch.Write(Path.Combine("bx-camp", "scripts", "camp.ts"), """
            command("carry", (w) => { op({ op: "attach_object", id: w[1] ?? "" }); });
            command("cellar", () => { op({ op: "run_event", event: "bx-camp:to_cellar" }); });
            command("hall", () => { op({ op: "run_event", event: "bx-camp:to_hall" }); });
            command("field", () => { op({ op: "run_event", event: "bx-camp:to_field" }); });
            """ + campaignScript);
        scratch.Write(Path.Combine("bx-camp", "field.json"), """
            {
              "type": "generator", "id": "field", "size": [6, 5],
              "terrain": { "rock": { "glyph": "#", "solid": true }, "floor": { "glyph": "." } },
              "layers": [
                { "id": "open", "step": "fill", "terrain": "floor", "where": "cell.border > 0" },
                { "id": "gate", "step": "place", "feature": "gate", "where": "cell.is.floor" },
                { "id": "mine", "step": "place", "feature": "mine", "pick": "best", "weight": "20 - cell.distance.gate", "where": "cell.is.floor and cell.distance.gate > 0" }
              ],
              "emit": {
                "view": "first_person", "area": { "name": "Field" }, "entries": { "gate": "gate" },
                "objects": { "mine": { "name": "Buried Mine",
                  "behaviors": [{ "id": "pkg-explosives:timed_explosive", "config": { "fuse_ms": 400, "radius": 3 } }] } }
              }
            }
            """);
        scratch.Write(Path.Combine("bx-camp", "campaign.json"), $$"""
            [
              {
                "type": "area", "id": "hall", "name": "Hall", "map": {{Room}},
                "entries": { "start": { "at": [1, 1], "facing": "north" } },
                "objects": {{objects}}
              },
              {
                "type": "area", "id": "cellar", "name": "Cellar", "map": {{Room}},
                "entries": { "start": { "at": [1, 1], "facing": "north" } },
                "objects": [
                  { "id": "barrel_1", "name": "Cellar Barrel", "at": [1, 0],
                    "behaviors": [{ "id": "pkg-explosives:timed_explosive", "config": { "fuse_ms": 3000, "radius": 9 } }] }
                ]
              },
              { "type": "event", "id": "to_cellar", "kind": "teleport", "area": "cellar", "entry": "start" },
              { "type": "event", "id": "to_hall", "kind": "teleport", "area": "hall", "entry": "start" },
              { "type": "event", "id": "to_field", "kind": "teleport", "generator": "field", "instance": "'pit'", "entry": "gate" },
              { "type": "campaign", "id": "quest", "name": "Quest", "start": { "area": "hall", "entry": "start" }, "party": { "min": 1, "max": 4 } }
            ]
            """);
        return campDir;
    }

    private static (ModuleSet Set, CampaignRunner Runner) Start(TempModules scratch, string campDir)
    {
        (int code, string output) = RunCli(scratch, "module", "validate", campDir);
        Assert.True(code == TalesCli.Ok, output);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: BuiltIn);
        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.Find(DefinitionTypes.Campaign, "bx-camp:quest", out _)!;
        List<ModuleDiagnostic> problems = [];
        Character hero = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest("Hero", "bx-rules:fighter", "bx-rules:human", Attributes: new Dictionary<string, decimal> { ["str"] = 12 }),
            new DiceRoller(DeterministicRandom.Shared, 7, "test.hero"),
            problems)!;
        Assert.Empty(problems);
        CampaignState state = CampaignRunner.NewState(rules, campaign, [hero], seed: 7);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        return (set, runner);
    }

    private static List<string> Said(IEnumerable<PlayFact> facts) => facts.OfType<ScriptSaidFact>().Select(fact => fact.Text).ToList();

    private static List<PlayFact> Fire(ModuleSet set, CampaignRunner runner, long untilMs)
    {
        List<PlayFact> facts = [];
        CampaignContext context = new(runner, new DiceRoller(DeterministicRandom.Shared, 3, "behavior.test"), facts);
        set.Rules!.Scripts.RunTimers(context, untilMs);
        return facts;
    }

    private static CampaignRunner Reload(ModuleSet set, CampaignRunner runner)
    {
        string saved = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> problems = [];
        List<ModuleDiagnostic> warnings = [];
        CampaignState? state = SaveFile.Read(Encoding.UTF8.GetBytes(saved), "behaviors.save.json", set, problems, warnings);
        Assert.Empty(problems);
        Assert.Empty(warnings);
        return new CampaignRunner(set.Rules!, state!);
    }

    [Fact]
    public void Bad_behavior_config_fails_validate_naming_the_file_and_json_path()
    {
        using TempModules scratch = new();
        string campDir = CreateFixture(scratch, hallObjects: """
            [
              { "id": "barrel_1", "name": "Red Barrel", "at": [1, 0],
                "behaviors": [{ "id": "pkg-explosives:timed_explosive", "config": { "radius": "big", "fuse": 3 } }] },
              { "id": "barrel_2", "name": "Blue Barrel", "at": [2, 1],
                "behaviors": [{ "id": "pkg-explosives:no_such_thing" }, { "id": "pkg-traps:pressure_plate", "config": { "damage": 1 } }, { "id": "pkg-traps:pressure_plate", "config": { "damage": 2 } }] }
            ]
            """);

        (int code, string output) = RunCli(scratch, "module", "validate", campDir);
        Assert.NotEqual(TalesCli.Ok, code);
        Assert.Contains("campaign.json", output, StringComparison.Ordinal);
        Assert.Contains("$.objects[0].behaviors[0].config.fuse_ms", output, StringComparison.Ordinal);
        Assert.Contains("$.objects[0].behaviors[0].config.radius", output, StringComparison.Ordinal);
        Assert.Contains("$.objects[0].behaviors[0].config.fuse", output, StringComparison.Ordinal);
        Assert.Contains("$.objects[1].behaviors[0].id", output, StringComparison.Ordinal);
        Assert.Contains("$.objects[1].behaviors[2].id", output, StringComparison.Ordinal);
        Assert.Contains("\"pkg-explosives:timed_explosive\"", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Attachment_naming_a_module_not_required_is_refused()
    {
        using TempModules scratch = new();
        string campDir = CreateFixture(scratch);
        string manifest = Path.Combine(campDir, "module.json");
        File.WriteAllText(manifest, File.ReadAllText(manifest).Replace("""{ "id": "pkg-traps", "version": "^0.1.0" }""", """{ "id": "bx-art", "version": "^0.1.0" }""", StringComparison.Ordinal)
            .Replace("""{ "id": "bx-art", "version": "^0.1.0" },""", "", StringComparison.Ordinal));

        (int code, string output) = RunCli(scratch, "module", "validate", campDir);
        Assert.NotEqual(TalesCli.Ok, code);
        Assert.Contains("which this module does not require", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Ts_stripped_packed_behavior_modules_still_describe_behaviors_for_inspect_tales_d_ts_and_play()
    {
        using TempModules scratch = new();
        string campDir = CreateFixture(scratch);
        (int code, string output) = RunCli(scratch, "module", "validate", campDir);
        Assert.True(code == TalesCli.Ok, output);

        // Pack every dependency, the behavior packages without their TypeScript, and keep only the .rpaks.
        string rpakDir = Path.Combine(scratch.Root, "packed");
        Directory.CreateDirectory(rpakDir);
        foreach (string id in new[] { "bx-art", "bx-rules", "pkg-explosives", "pkg-traps" })
        {
            string dir = Path.Combine(scratch.Root, id);
            scratch.Write(Path.Combine(id, ".rusty-exclude"), "source/**\nscripts/*.ts\n");
            (int packCode, string packOut) = RunCli(scratch, "module", "pack", dir, "--output", Path.Combine(rpakDir, $"{id}-0.1.0.rpak"));
            Assert.True(packCode == TalesCli.Ok, packOut);
        }

        foreach (string id in new[] { "bx-art", "bx-rules", "pkg-explosives", "pkg-traps" })
        {
            Directory.Delete(Path.Combine(scratch.Root, id), recursive: true);
        }

        string consumer = Path.Combine(scratch.Root, "consumer", "bx-camp");
        Directory.CreateDirectory(Path.GetDirectoryName(consumer)!);
        Directory.Move(campDir, consumer);
        Directory.Delete(Path.Combine(consumer, "scripts", "out"), recursive: true);

        (int inspectCode, string inspect) = RunCli(scratch, "module", "inspect", Path.Combine(rpakDir, "pkg-explosives-0.1.0.rpak"), "behaviors", "--json");
        Assert.True(inspectCode == TalesCli.Ok, inspect);
        Assert.Contains("\"qualified\": \"pkg-explosives:timed_explosive\"", inspect, StringComparison.Ordinal);
        Assert.Contains("fuse_ms", inspect, StringComparison.Ordinal);
        Assert.Contains("\"example\"", inspect, StringComparison.Ordinal);

        (int textCode, string text) = RunCli(scratch, "module", "inspect", Path.Combine(rpakDir, "pkg-explosives-0.1.0.rpak"), "behaviors");
        Assert.True(textCode == TalesCli.Ok, text);
        Assert.Contains("attach: { \"id\": \"pkg-explosives:timed_explosive\", \"config\": { \"fuse_ms\": 1, \"radius\": 1 } }", text, StringComparison.Ordinal);

        // The campaign validates against the stripped packs; its generated tales.d.ts names their behaviors and configs.
        (int again, string againOut) = RunCli(scratch, "module", "validate", consumer, "--modules", rpakDir);
        Assert.True(again == TalesCli.Ok, againOut);
        string declarations = File.ReadAllText(Path.Combine(consumer, "scripts", "out", "tales.d.ts"));
        Assert.Contains("\"pkg-explosives:timed_explosive\": { readonly fuse_ms: number; readonly radius: number; readonly cue?: string | null; readonly chain?: string | null; }", declarations, StringComparison.Ordinal);
        Assert.Contains("\"pkg-traps:pressure_plate\"", declarations, StringComparison.Ordinal);
        Assert.Contains("declare function behavior<K extends keyof OwnBehaviors>", declarations, StringComparison.Ordinal);

        // And it plays: the packed behavior's compiled JavaScript answers the verb.
        string heroPath = Path.Combine(scratch.Root, "hero.json");
        (int charCode, string charOut) = RunCli(scratch, "character", "new", "--module", Path.Combine(rpakDir, "bx-rules-0.1.0.rpak"), "--name", "Hero", "--class", "bx-rules:fighter", "--race", "bx-rules:human", "--seed", "5", "--out", heroPath);
        Assert.True(charCode == TalesCli.Ok, charOut);
        string playScript = Path.Combine(scratch.Root, "light.script");
        File.WriteAllText(playScript, "light red barrel\nlight pressure plate\n");
        (int playCode, string playOut) = RunCli(scratch, "play", "--campaign", consumer, "--modules", rpakDir, "--party", heroPath, "--seed", "5", "--script", playScript);
        Assert.True(playCode == TalesCli.Ok, playOut);
        Assert.Contains("lit barrel_1@bx-camp:hall fuse=1000 cue=hiss", playOut, StringComparison.Ordinal);
        Assert.Contains("trap plate_1 light dmg=4", playOut, StringComparison.Ordinal);

        (int schemaCode, string schema) = RunCli(scratch, "schema", "scripts");
        Assert.True(schemaCode == TalesCli.Ok, schema);
        Assert.Contains("behavior(\"timed_explosive\"", schema, StringComparison.Ordinal);
        Assert.Contains("board_object:", schema, StringComparison.Ordinal);
    }

    [Fact]
    public void Same_named_objects_in_two_areas_and_same_local_tags_stay_independent_across_save_and_load()
    {
        using TempModules scratch = new();
        string campDir = CreateFixture(scratch);
        (ModuleSet set, CampaignRunner runner) = Start(scratch, campDir);

        Assert.Equal(["lit barrel_1@bx-camp:hall fuse=1000 cue=hiss"], Said(runner.Execute("light red barrel", DeterministicRandom.Shared)));
        Assert.Equal(["lit barrel_2@bx-camp:hall fuse=1000 cue=none"], Said(runner.Execute("light blue barrel", DeterministicRandom.Shared)));

        // A second light on the same barrel is refused by that barrel's own state.
        List<PlayFact> again = runner.Execute("light red barrel", DeterministicRandom.Shared);
        Assert.Contains(again, fact => fact is RefusedFact refused && refused.Reason.Contains("Red Barrel is already lit", StringComparison.Ordinal));

        // Both barrels hold the local tag "fuse"; dousing one cancels only its own.
        Assert.Equal(["doused barrel_2@bx-camp:hall"], Said(runner.Execute("douse blue barrel", DeterministicRandom.Shared)));
        ScriptState scripts = runner.State.Domains.Get(ScriptsSection.Instance);
        Assert.Single(scripts.FindInstance("board_object:bx-camp:hall@barrel_1", "pkg-explosives:timed_explosive")!.Timers);
        Assert.Empty(scripts.FindInstance("board_object:bx-camp:hall@barrel_2", "pkg-explosives:timed_explosive")!.Timers);

        // The cellar's barrel_1 has its own instance: not lit, so lighting it succeeds.
        runner.Execute("cellar", DeterministicRandom.Shared);
        Assert.Equal("bx-camp:cellar", runner.State.Area.QualifiedId);
        Assert.Equal(["lit barrel_1@bx-camp:cellar fuse=3000 cue=none"], Said(runner.Execute("light cellar barrel", DeterministicRandom.Shared)));

        // Save mid-fuse and reload; each fuse detonates exactly once.
        string saved = SaveFile.ToJson(runner.State, set);
        Assert.Contains("\"board_object:bx-camp:hall@barrel_1\"", saved, StringComparison.Ordinal);
        Assert.Contains("\"board_object:bx-camp:cellar@barrel_1\"", saved, StringComparison.Ordinal);
        CampaignRunner reloaded = Reload(set, runner);

        List<string> first = Said(Fire(set, reloaded, 2000));
        Assert.Equal(["boom barrel_1@bx-camp:hall r=2 lit=1"], first);
        Assert.Null(reloaded.Board.Find(reloaded.Rules.Find(DefinitionTypes.Area, "bx-camp:hall", out _)!, "barrel_1"));
        Assert.NotNull(reloaded.Board.Find(reloaded.Rules.Find(DefinitionTypes.Area, "bx-camp:hall", out _)!, "barrel_2"));

        List<string> second = Said(Fire(set, reloaded, 4000));
        Assert.Equal(["boom barrel_1@bx-camp:cellar r=9 lit=1"], second);
        Assert.Empty(Said(Fire(set, reloaded, 10000)));

        // Destroyed owners keep no behavior state.
        ScriptState after = reloaded.State.Domains.Get(ScriptsSection.Instance);
        Assert.False(after.Behaviors.ContainsKey("board_object:bx-camp:hall@barrel_1"));
        Assert.False(after.Behaviors.ContainsKey("board_object:bx-camp:cellar@barrel_1"));
        Assert.True(after.Behaviors.ContainsKey("board_object:bx-camp:hall@barrel_2"));
    }

    [Fact]
    public void Carried_armed_object_keeps_its_state_and_fuse_across_an_area_transition()
    {
        using TempModules scratch = new();
        string campDir = CreateFixture(scratch);
        (ModuleSet set, CampaignRunner runner) = Start(scratch, campDir);

        Assert.Equal(["lit keg@bx-camp:hall fuse=5000 cue=none"], Said(runner.Execute("light powder keg", DeterministicRandom.Shared)));
        runner.Execute("carry keg", DeterministicRandom.Shared);
        List<PlayFact> moved = runner.Execute("cellar", DeterministicRandom.Shared);
        Assert.Contains(moved, fact => fact is BehaviorOwnerFact { Action: "move", Owner: "board_object:bx-camp:hall@keg", To: "board_object:bx-camp:cellar@keg", Timers: 1 });

        ScriptState scripts = runner.State.Domains.Get(ScriptsSection.Instance);
        Assert.False(scripts.Behaviors.ContainsKey("board_object:bx-camp:hall@keg"));
        BehaviorInstanceState keg = scripts.FindInstance("board_object:bx-camp:cellar@keg", "pkg-explosives:timed_explosive")!;
        Assert.Single(keg.Timers);

        // The promoted keg still answers its own verbs in the new area, with its carried state.
        List<PlayFact> relight = runner.Execute("light powder keg", DeterministicRandom.Shared);
        Assert.Contains(relight, fact => fact is RefusedFact refused && refused.Reason.Contains("Powder Keg is already lit", StringComparison.Ordinal));

        CampaignRunner reloaded = Reload(set, runner);
        Assert.Equal(["boom keg@bx-camp:cellar r=1 lit=1"], Said(Fire(set, reloaded, 6000)));
        Assert.Empty(Said(Fire(set, reloaded, 9000)));
    }

    [Fact]
    public void Generator_emitted_objects_carry_their_behaviors_into_the_generated_area()
    {
        using TempModules scratch = new();
        string campDir = CreateFixture(scratch);
        (ModuleSet set, CampaignRunner runner) = Start(scratch, campDir);

        runner.Execute("field", DeterministicRandom.Shared);
        Definition field = runner.State.Area;
        Assert.StartsWith("bx-camp:field", field.QualifiedId, StringComparison.Ordinal);
        JsonElement mine = field.Json.GetProperty("objects").EnumerateArray().Single(obj => obj.GetProperty("name").GetString() == "Buried Mine");
        string mineId = mine.GetProperty("id").GetString()!;
        Assert.Single(runner.Board.BehaviorsOf(field, mineId));

        Assert.Equal([$"lit {mineId}@{field.QualifiedId} fuse=400 cue=none"], Said(runner.Execute("light buried mine", DeterministicRandom.Shared)));
        CampaignRunner reloaded = Reload(set, runner);
        Assert.Equal([$"boom {mineId}@{field.QualifiedId} r=3 lit=1"], Said(Fire(set, reloaded, 1000)));
    }

    [Fact]
    public void Bad_generator_emitted_attachment_config_is_refused_at_its_json_path()
    {
        using TempModules scratch = new();
        string campDir = CreateFixture(scratch);
        string generator = Path.Combine(campDir, "field.json");
        File.WriteAllText(generator, File.ReadAllText(generator).Replace("\"fuse_ms\": 400", "\"fuse_ms\": \"soon\"", StringComparison.Ordinal));

        (int code, string output) = RunCli(scratch, "module", "validate", campDir);
        Assert.NotEqual(TalesCli.Ok, code);
        Assert.Contains("$.emit.objects.mine.behaviors[0].config.fuse_ms", output, StringComparison.Ordinal);
        Assert.Contains("field.json", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Spawned_objects_take_behaviors_like_authored_ones_and_bad_runtime_config_is_refused()
    {
        using TempModules scratch = new();
        string campDir = CreateFixture(scratch, campaignScript: """
            command("drop-mine", () => {
                op({ op: "spawn_object", id: "mine", kind: "mine", name: "Iron Mine", at: [1, 1],
                     behaviors: [{ id: "pkg-explosives:timed_explosive", config: { fuse_ms: 700, radius: 5, cue: "click" } }] });
            });
            command("drop-dud", () => {
                op({ op: "spawn_object", id: "dud", kind: "mine", at: [0, 0],
                     behaviors: [{ id: "pkg-explosives:timed_explosive", config: { fuse_ms: "soon" } as unknown as { fuse_ms: number; radius: number } }] });
            });
            """);
        (ModuleSet set, CampaignRunner runner) = Start(scratch, campDir);

        List<PlayFact> dropped = runner.Execute("drop-mine", DeterministicRandom.Shared);
        Assert.True(runner.Board.Find(runner.State.Area, "mine") is not null, string.Join("\n", dropped.Select(fact => fact.Describe())));
        Assert.Equal(["lit mine@bx-camp:hall fuse=700 cue=click"], Said(runner.Execute("light iron mine", DeterministicRandom.Shared)));

        List<PlayFact> dud = runner.Execute("drop-dud", DeterministicRandom.Shared);
        Assert.Contains(dud, fact => fact is ScriptRefusedFact refused
            && refused.Reason.Contains("spawn_object.behaviors[0].config.fuse_ms", StringComparison.Ordinal)
            && refused.Reason.Contains("spawn_object.behaviors[0].config.radius", StringComparison.Ordinal));
        Assert.Null(runner.Board.Find(runner.State.Area, "dud"));

        // The spawned mine's attachment persists with the object; its fuse fires after reload.
        CampaignRunner reloaded = Reload(set, runner);
        Assert.Equal(["boom mine@bx-camp:hall r=5 lit=1"], Said(Fire(set, reloaded, 1000)));
        Assert.Null(reloaded.Board.Find(reloaded.State.Area, "mine"));
    }

    [Fact]
    public void Unrelated_behavior_modules_on_different_objects_load_and_answer_without_colliding()
    {
        using TempModules scratch = new();
        string campDir = CreateFixture(scratch);
        (_, CampaignRunner runner) = Start(scratch, campDir);

        // Both packages answer "light", each only on its own objects.
        Assert.Equal(["trap plate_1 light dmg=4"], Said(runner.Execute("light pressure plate", DeterministicRandom.Shared)));
        Assert.Equal(["lit barrel_1@bx-camp:hall fuse=1000 cue=hiss"], Said(runner.Execute("light red barrel", DeterministicRandom.Shared)));
        Assert.DoesNotContain(runner.Execute("push pressure plate", DeterministicRandom.Shared), fact => fact is ScriptFailedFact);
    }

    [Fact]
    public void Destroying_an_object_in_the_same_tick_cancels_its_pending_fuse()
    {
        using TempModules scratch = new();
        string campDir = CreateFixture(scratch, hallObjects: """
            [
              { "id": "barrel_1", "name": "Red Barrel", "at": [1, 0],
                "behaviors": [{ "id": "pkg-explosives:timed_explosive", "config": { "fuse_ms": 1000, "radius": 2, "chain": "barrel_2" } }] },
              { "id": "barrel_2", "name": "Blue Barrel", "at": [2, 1],
                "behaviors": [{ "id": "pkg-explosives:timed_explosive", "config": { "fuse_ms": 1000, "radius": 3 } }] }
            ]
            """);
        (ModuleSet set, CampaignRunner runner) = Start(scratch, campDir);

        runner.Execute("light red barrel", DeterministicRandom.Shared);
        runner.Execute("light blue barrel", DeterministicRandom.Shared);
        CampaignRunner reloaded = Reload(set, runner);

        // Both fuses are due at the same time; barrel_1's blast destroys barrel_2 first, so barrel_2's fuse never fires.
        List<PlayFact> facts = Fire(set, reloaded, 1000);
        Assert.Equal(["boom barrel_1@bx-camp:hall r=2 lit=1"], Said(facts));
        Assert.Contains(facts, fact => fact is BehaviorOwnerFact { Action: "clear", Owner: "board_object:bx-camp:hall@barrel_2", Timers: 1 });
        Assert.Empty(reloaded.State.Domains.Get(ScriptsSection.Instance).Behaviors);
        Assert.Empty(Said(Fire(set, reloaded, 5000)));
    }

    private static Definition Area(CampaignRunner runner, string id) => runner.Rules.Find(DefinitionTypes.Area, $"bx-camp:{id}", out _)!;

    [Fact]
    public void Runtime_spawn_attachments_obey_the_spawning_modules_direct_requirements()
    {
        using TempModules scratch = new();
        string campDir = CreateFixture(scratch);
        (_, CampaignRunner runner) = Start(scratch, campDir);

        // pkg-explosives' script names pkg-traps:pressure_plate, but pkg-explosives doesn't require pkg-traps.
        List<PlayFact> refused = runner.Execute("plant red barrel", DeterministicRandom.Shared);
        Assert.Contains(refused, fact => fact is ScriptRefusedFact r && r.Reason.Contains("which this module does not require", StringComparison.Ordinal));
        Assert.Null(runner.Board.Find(runner.State.Area, "planted"));

        // Requiring it directly admits the same spawn.
        string manifest = Path.Combine(scratch.Root, "pkg-explosives", "module.json");
        File.WriteAllText(manifest, File.ReadAllText(manifest).Replace(
            "[{ \"id\": \"bx-rules\", \"version\": \"^0.1.0\" }]",
            "[{ \"id\": \"bx-rules\", \"version\": \"^0.1.0\" }, { \"id\": \"pkg-traps\", \"version\": \"^0.1.0\" }]",
            StringComparison.Ordinal));
        (_, runner) = Start(scratch, campDir);
        runner.Execute("plant red barrel", DeterministicRandom.Shared);
        Assert.NotNull(runner.Board.Find(runner.State.Area, "planted"));
        Assert.Equal("pkg-traps:pressure_plate", Assert.Single(runner.Board.BehaviorsOf(runner.State.Area, "planted")).Behavior);
    }

    [Fact]
    public void Systemic_interaction_verbs_reach_the_target_objects_behaviors_before_the_rule_and_its_hook()
    {
        using TempModules scratch = new();
        string campDir = CreateFixture(scratch, campaignScript: """
            hook("interaction.handle", (q) => { say(`hook ${q.verb} ${q.target}`); return "The rule ran."; });
            """);
        scratch.Write(Path.Combine("bx-camp", "systemic.json"), """
            [
              { "type": "interaction", "id": "light_barrel", "verbs": ["light", "douse"],
                "target": { "kind": "object", "id": "barrel_1" }, "handler": "bx-camp:barrel" }
            ]
            """);
        (_, CampaignRunner runner) = Start(scratch, campDir);

        // take: the barrel's behavior lights it; the rule's module-wide hook never runs.
        Assert.Equal(["lit barrel_1@bx-camp:hall fuse=1000 cue=hiss"], Said(runner.Execute("light red barrel", DeterministicRandom.Shared)));

        // refuse: the behavior's refusal stands, still without the hook.
        List<PlayFact> again = runner.Execute("light red barrel", DeterministicRandom.Shared);
        Assert.Empty(Said(again));
        Assert.Contains(again, fact => fact is RefusedFact r && r.Reason.Contains("Red Barrel is already lit", StringComparison.Ordinal));

        // pass: an unlit barrel's behavior passes douse, so the interaction rule and its hook run as before.
        runner.Execute("hall", DeterministicRandom.Shared);
        Assert.Equal(["doused barrel_1@bx-camp:hall"], Said(runner.Execute("douse red barrel", DeterministicRandom.Shared)));
        List<PlayFact> passed = runner.Execute("douse red barrel", DeterministicRandom.Shared);
        Assert.Contains("hook douse", Said(passed).Select(text => text[..Math.Min(text.Length, 10)]));
    }

    [Fact]
    public void Object_ids_containing_an_at_sign_keep_their_behaviors_across_dispatch_and_reload()
    {
        using TempModules scratch = new();
        string campDir = CreateFixture(scratch, campaignScript: """
            command("drop-mine", () => {
                op({ op: "spawn_object", id: "mine@west", kind: "mine", name: "Iron Mine", at: [1, 1],
                     behaviors: [{ id: "pkg-explosives:timed_explosive", config: { fuse_ms: 700, radius: 5 } }] });
            });
            """);
        (ModuleSet set, CampaignRunner runner) = Start(scratch, campDir);

        runner.Execute("drop-mine", DeterministicRandom.Shared);
        Assert.Equal(["lit mine@west@bx-camp:hall fuse=700 cue=none"], Said(runner.Execute("light iron mine", DeterministicRandom.Shared)));
        CampaignRunner reloaded = Reload(set, runner);
        Assert.Equal(["boom mine@west@bx-camp:hall r=5 lit=1"], Said(Fire(set, reloaded, 1000)));
        Assert.Empty(reloaded.State.Domains.Get(ScriptsSection.Instance).Behaviors);
    }

    [Fact]
    public void Hiding_an_object_keeps_its_behaviors_and_removing_it_clears_them_at_once()
    {
        using TempModules scratch = new();
        string campDir = CreateFixture(scratch, campaignScript: """
            command("claim", (w) => { op({ op: "spawn_object", id: w[1] ?? "", kind: "crate", at: [0, 2] }); });
            """);
        scratch.Write(Path.Combine("bx-camp", "systemic.json"), """
            [
              { "type": "interaction", "id": "kick_away", "verbs": ["kick"],
                "target": { "kind": "object", "id": "barrel_2" }, "operations": [{ "op": "remove_object", "to": "target" }] }
            ]
            """);
        (ModuleSet set, CampaignRunner runner) = Start(scratch, campDir);
        Definition hall = Area(runner, "hall");

        // A hidden barrel still exists: its ID can't be claimed by a spawn, which would take its fuse.
        runner.Execute("light red barrel", DeterministicRandom.Shared);
        runner.State.Features.ObjectStates[BoardObjects.KeyOf(hall.QualifiedId, "barrel_1")] = new() { Hidden = true };
        Assert.Null(runner.Board.Find(hall, "barrel_1"));
        Assert.Contains(runner.Execute("claim barrel_1", DeterministicRandom.Shared), fact => fact is ScriptRefusedFact r && r.Reason.Contains("already exists", StringComparison.Ordinal));
        Assert.Empty(runner.State.Features.DynamicObjects);

        // Its fuse runs out: it explodes, and its own destroy_object takes it and its state away.
        List<PlayFact> blast = Fire(set, runner, 2000);
        Assert.Equal(["boom barrel_1@bx-camp:hall r=2 lit=1"], Said(blast));
        Assert.DoesNotContain(blast, fact => fact is ScriptRefusedFact or ScriptFailedFact);
        Assert.Null(runner.Board.FindExisting(hall, "barrel_1"));
        Assert.False(runner.State.Domains.Get(ScriptsSection.Instance).Behaviors.ContainsKey("board_object:bx-camp:hall@barrel_1"));

        // A removed barrel is gone: its state and fuse leave the save straight away, not when the fuse comes due.
        runner.Execute("light blue barrel", DeterministicRandom.Shared);
        List<PlayFact> kicked = runner.Execute("kick blue barrel", DeterministicRandom.Shared);
        Assert.Contains(kicked, fact => fact is BehaviorOwnerFact { Action: "clear", Owner: "board_object:bx-camp:hall@barrel_2", Timers: 1 });
        Assert.DoesNotContain("board_object:bx-camp:hall@barrel_2", SaveFile.ToJson(runner.State, set), StringComparison.Ordinal);
        Assert.Empty(Said(Fire(set, runner, 9000)));
    }

    [Fact]
    public void Carrying_an_object_into_an_area_with_the_same_id_leaves_it_behind_and_both_keep_their_state()
    {
        using TempModules scratch = new();
        string campDir = CreateFixture(scratch);
        (ModuleSet set, CampaignRunner runner) = Start(scratch, campDir);

        runner.Execute("cellar", DeterministicRandom.Shared);
        Assert.Equal(["lit barrel_1@bx-camp:cellar fuse=3000 cue=none"], Said(runner.Execute("light cellar barrel", DeterministicRandom.Shared)));
        runner.Execute("hall", DeterministicRandom.Shared);
        Assert.Equal(["lit barrel_1@bx-camp:hall fuse=1000 cue=hiss"], Said(runner.Execute("light red barrel", DeterministicRandom.Shared)));
        runner.Execute("carry barrel_1", DeterministicRandom.Shared);
        List<PlayFact> moved = runner.Execute("cellar", DeterministicRandom.Shared);
        Assert.DoesNotContain(moved, fact => fact is BehaviorOwnerFact);

        // The hall barrel stayed in the hall; the cellar's own barrel_1 is untouched.
        Assert.NotNull(runner.Board.Find(Area(runner, "hall"), "barrel_1"));
        Assert.Equal("Cellar Barrel", runner.Board.Find(Area(runner, "cellar"), "barrel_1")!.Name);
        Assert.Empty(runner.State.Features.DynamicObjects);

        CampaignRunner reloaded = Reload(set, runner);
        Assert.Equal(["boom barrel_1@bx-camp:hall r=2 lit=1"], Said(Fire(set, reloaded, 2000)));
        Assert.Equal(["boom barrel_1@bx-camp:cellar r=9 lit=1"], Said(Fire(set, reloaded, 4000)));
    }

    [Fact]
    public void Queued_self_effects_follow_the_live_instance_and_die_with_a_removed_owner()
    {
        using TempModules scratch = new();
        string campDir = CreateFixture(scratch, hallObjects: """
            [
              { "id": "crate", "name": "Crate", "at": [1, 0], "behaviors": [{ "id": "pkg-traps:fragile" }] },
              { "id": "jar", "name": "Jar", "at": [0, 1], "behaviors": [{ "id": "pkg-traps:fragile" }] },
              { "id": "box", "name": "Box", "at": [2, 1], "behaviors": [{ "id": "pkg-traps:fragile" }] }
            ]
            """);
        (ModuleSet set, CampaignRunner runner) = Start(scratch, campDir);
        ScriptState scripts = runner.State.Domains.Get(ScriptsSection.Instance);

        // Destroyed by its own verb: the self.set and self.after queued after the destroy don't bring it back.
        runner.Execute("smash jar", DeterministicRandom.Shared);
        Assert.Null(runner.Board.Find(runner.State.Area, "jar"));
        Assert.Empty(scripts.Behaviors);

        // Destroyed and replaced by a new object of the same ID: the old handler's effects don't arm the replacement.
        runner.Execute("swap box", DeterministicRandom.Shared);
        Assert.Equal("New Crate", runner.Board.Find(runner.State.Area, "box")!.Name);
        Assert.Empty(scripts.Behaviors);

        // Vanishing the replacement leaves the destroyed Box destroyed: neither comes back, then or after a reload.
        runner.State.Party[0].Spells.Add(runner.Rules.Find(DefinitionTypes.Spell, "bx-rules:vanish", out _)!);
        Assert.Contains(runner.Execute("cast 1 vanish at new crate", DeterministicRandom.Shared), fact => fact is BoardObjectFact { Action: "destroy", ObjectId: "box" });
        Assert.Null(runner.Board.FindExisting(runner.State.Area, "box"));
        Assert.Null(Reload(set, runner).Board.FindExisting(runner.State.Area, "box"));

        // Carried to the cellar by an operation earlier in its own handler: the effects follow it there.
        runner.Execute("carry crate", DeterministicRandom.Shared);
        runner.Execute("haul crate", DeterministicRandom.Shared);
        Assert.Equal("bx-camp:cellar", runner.State.Area.QualifiedId);
        Assert.Equal(["board_object:bx-camp:cellar@crate"], scripts.Behaviors.Keys);
        CampaignRunner reloaded = Reload(set, runner);
        Assert.Equal(["echo crate@bx-camp:cellar hits=1"], Said(Fire(set, reloaded, 1000)));
    }

    [Fact]
    public void A_carried_authored_object_can_return_to_its_own_area_and_detonates_once_there()
    {
        using TempModules scratch = new();
        string campDir = CreateFixture(scratch);
        (ModuleSet set, CampaignRunner runner) = Start(scratch, campDir);

        runner.Execute("light powder keg", DeterministicRandom.Shared);
        runner.Execute("carry keg", DeterministicRandom.Shared);
        Assert.Contains(runner.Execute("cellar", DeterministicRandom.Shared), fact => fact is BehaviorOwnerFact { Action: "move", Owner: "board_object:bx-camp:hall@keg", To: "board_object:bx-camp:cellar@keg" });

        // Home again: the hall's removed authored keg is the one being carried, not another object.
        CampaignRunner reloaded = Reload(set, runner);
        Assert.Contains(reloaded.Execute("hall", DeterministicRandom.Shared), fact => fact is BehaviorOwnerFact { Action: "move", Owner: "board_object:bx-camp:cellar@keg", To: "board_object:bx-camp:hall@keg", Timers: 1 });
        Assert.NotNull(reloaded.Board.Find(Area(reloaded, "hall"), "keg"));
        Assert.Null(reloaded.Board.Find(Area(reloaded, "cellar"), "keg"));
        Assert.Equal(["boom keg@bx-camp:hall r=1 lit=1"], Said(Fire(set, reloaded, 6000)));
        Assert.Empty(Said(Fire(set, reloaded, 9000)));
    }

    [Fact]
    public void A_removal_spell_on_a_carried_object_back_home_keeps_the_authored_object_removed()
    {
        using TempModules scratch = new();
        string campDir = CreateFixture(scratch);
        (ModuleSet set, CampaignRunner runner) = Start(scratch, campDir);
        runner.State.Party[0].Spells.Add(runner.Rules.Find(DefinitionTypes.Spell, "bx-rules:vanish", out _)!);

        runner.Execute("light powder keg", DeterministicRandom.Shared);
        runner.Execute("carry keg", DeterministicRandom.Shared);
        runner.Execute("cellar", DeterministicRandom.Shared);
        runner.Execute("hall", DeterministicRandom.Shared);
        Definition hall = Area(runner, "hall");
        Assert.NotNull(runner.Board.Find(hall, "keg"));

        // The promoted copy shares the authored keg's key: removing it leaves the authored keg removed too.
        List<PlayFact> cast = runner.Execute("cast 1 vanish at powder keg", DeterministicRandom.Shared);
        Assert.Contains(cast, fact => fact is BehaviorOwnerFact { Action: "clear", Owner: "board_object:bx-camp:hall@keg", Timers: 1 });
        Assert.Null(runner.Board.FindExisting(hall, "keg"));
        Assert.Empty(Said(runner.Execute("light powder keg", DeterministicRandom.Shared)));

        CampaignRunner reloaded = Reload(set, runner);
        Assert.Null(reloaded.Board.FindExisting(Area(reloaded, "hall"), "keg"));
        Assert.Null(reloaded.Board.FindExisting(Area(reloaded, "cellar"), "keg"));
        Assert.Empty(Said(Fire(set, reloaded, 9000)));
    }

    [Fact]
    public void A_removal_spell_takes_a_spawned_object_out_of_play_with_its_behaviors()
    {
        using TempModules scratch = new();
        string campDir = CreateFixture(scratch, campaignScript: """
            command("drop-mine", () => {
                op({ op: "spawn_object", id: "mine", kind: "mine", name: "Iron Mine", at: [1, 1],
                     behaviors: [{ id: "pkg-explosives:timed_explosive", config: { fuse_ms: 700, radius: 5 } }] });
            });
            """);
        (ModuleSet set, CampaignRunner runner) = Start(scratch, campDir);
        runner.State.Party[0].Spells.Add(runner.Rules.Find(DefinitionTypes.Spell, "bx-rules:vanish", out _)!);

        runner.Execute("drop-mine", DeterministicRandom.Shared);
        runner.Execute("light iron mine", DeterministicRandom.Shared);
        List<PlayFact> cast = runner.Execute("cast 1 vanish at iron mine", DeterministicRandom.Shared);
        Assert.Contains(cast, fact => fact is BehaviorOwnerFact { Action: "clear", Owner: "board_object:bx-camp:hall@mine", Timers: 1 });

        // Gone from play, not just its fuse: it can't be found or lit again, and the save keeps nothing of it.
        Assert.Null(runner.Board.FindExisting(runner.State.Area, "mine"));
        Assert.Empty(Said(runner.Execute("light iron mine", DeterministicRandom.Shared)));
        string saved = SaveFile.ToJson(runner.State, set);
        Assert.DoesNotContain("hall@mine", saved, StringComparison.Ordinal);
        Assert.Empty(Said(Fire(set, Reload(set, runner), 5000)));
    }

    [Fact]
    public void A_reachable_objects_behaviors_answer_before_a_spatially_blocked_systemic_rule()
    {
        using TempModules scratch = new();
        string campDir = CreateFixture(scratch);
        scratch.Write(Path.Combine("bx-camp", "systemic.json"), """
            [
              { "type": "interaction", "id": "light_facing", "verbs": ["light", "douse"],
                "target": { "kind": "object", "id": "barrel_2", "facing": true }, "text": "The rule ran." }
            ]
            """);
        (_, CampaignRunner runner) = Start(scratch, campDir);

        // The party faces north at [1, 1]; the Blue Barrel at [2, 1] is in reach but not faced. Its behavior
        // lights it although the facing-only rule is blocked...
        Assert.Equal(["lit barrel_2@bx-camp:hall fuse=1000 cue=none"], Said(runner.Execute("light blue barrel", DeterministicRandom.Shared)));

        // ...and once it passes (douse on an unlit barrel), the rule's own spatial refusal stands.
        runner.Execute("douse blue barrel", DeterministicRandom.Shared);
        List<PlayFact> passed = runner.Execute("douse blue barrel", DeterministicRandom.Shared);
        Assert.Empty(Said(passed));
        Assert.Contains(passed, fact => fact is RefusedFact);
        Assert.DoesNotContain(passed, fact => fact is TextFact text && text.Text.Contains("The rule ran.", StringComparison.Ordinal));
    }
}
