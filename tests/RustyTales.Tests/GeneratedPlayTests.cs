using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk.Presentation;
using static RustyTales.Tests.TempModules;

namespace RustyTales.Tests;

/// <summary>Generated areas in play: runtime instances, saves, load-time expansion and seeded variable picks.</summary>
public sealed class GeneratedPlayTests
{
    private static readonly string FirstPartyModules = Path.Combine(Rules.RepositoryRoot, "modules");

    private static string TestCatacombs => CampaignTests.Script("test-crypt-catacombs.script");

    [OptionalSiblingRepoFact("tales-shorts", "modules/sample-crypt/module.json")]
    public void The_crypt_descends_into_generated_floors_and_climbs_back_through_the_same_ones()
    {
        using TempModules scratch = new();
        CampaignTests.WriteParty(scratch, Rules.ClassicPath);
        string showcaseCrypt = Path.Combine(Rules.TalesShortsModulesRoot, "sample-crypt");

        // The first command shows floor 1 as the campaign's seed makes it: the map the script follows.
        Golden.VerifyAt(
            Path.Combine(Rules.TalesShortsRoot, "golden", "sample-crypt-catacombs.txt"),
            CliTranscript.Run(scratch.Root,
                ["gen", "run", "catacombs", "--module", showcaseCrypt, "--seed", "1", "--instance", "1", "--param", "depth=1"],
                ["play", "--campaign", showcaseCrypt, "--party", "ada.json,brom.json", "--seed", "1", "--script", Path.Combine(Rules.TalesShortsRoot, "scripts", "sample-crypt-catacombs.script")]));
    }

    [Fact]
    public void A_save_inside_a_generated_floor_resumes_exactly_as_an_unbroken_run()
    {
        using TempModules scratch = new();
        CampaignTests.WriteParty(scratch, Rules.ClassicPath);
        string[] lines = File.ReadAllLines(TestCatacombs);
        int split = Array.FindIndex(lines, line => line.Contains("into generated floor 2", StringComparison.Ordinal)) + 1;
        File.WriteAllLines(Path.Combine(scratch.Root, "first.script"), lines[..split]);
        File.WriteAllLines(Path.Combine(scratch.Root, "second.script"), lines[split..]);

        JsonElement whole = Play(scratch, "--party", "ada.json,brom.json", "--seed", "1", "--script", TestCatacombs, "--save", "whole.json");
        Play(scratch, "--party", "ada.json,brom.json", "--seed", "1", "--script", "first.script", "--save", "half.json");
        string halfText = File.ReadAllText(Path.Combine(scratch.Root, "half.json"));
        using (JsonDocument half = JsonDocument.Parse(halfText))
        {
            Assert.Equal("test-crypt:catacombs_2", half.RootElement.GetProperty("sections").GetProperty("position").GetProperty("state").GetProperty("area").GetString());
            Assert.Equal(["1", "2"], half.RootElement.GetProperty("sections").GetProperty("generated").GetProperty("state").GetProperty("areas").EnumerateArray().Select(made => made.GetProperty("instance").GetString()));
        }

        // Floor 1 is made again from the seed on load, so climbing back reaches it as it was.
        JsonElement resumed = Play(scratch, "--load", "half.json", "--script", "second.script", "--save", "resumed.json");
        List<string> resumedCommands = Commands(resumed);
        Assert.Equal(Commands(whole).TakeLast(resumedCommands.Count), resumedCommands);
        Assert.Contains("depth is now 0.", string.Join("\n", resumedCommands), StringComparison.Ordinal);
        Assert.Equal(File.ReadAllText(Path.Combine(scratch.Root, "whole.json")), File.ReadAllText(Path.Combine(scratch.Root, "resumed.json")));
        Assert.True(resumed.GetProperty("ended").GetBoolean());

        // A save naming a generator the modules don't have says which entry is wrong.
        File.WriteAllText(Path.Combine(scratch.Root, "broken.json"), halfText.Replace("\"generator\": \"test-crypt:catacombs\"", "\"generator\": \"test-crypt:warrens\"", StringComparison.Ordinal));
        (int code, string output) = CampaignTests.Run(scratch, "play", "--campaign", CampaignTests.SampleCrypt, "--load", "broken.json", "--script", "second.script");
        Assert.NotEqual(0, code);
        Assert.Contains("$.sections.generated.state.areas[0].generator", output, StringComparison.Ordinal);
    }

    [Fact]
    public void A_picked_variable_follows_the_seed_and_keys_a_generated_area()
    {
        using TempModules modules = new();
        string tale = WriteTale(modules);
        CampaignTests.WriteParty(modules, Rules.ClassicPath);
        modules.Write("pick.script", """
            north
            west
            west          # the notice
            west
            north         # the well, to the fields of the picked town
            look
            """);

        List<string[]> commands = [["map", "render", "square", "--module", tale, "--modules", FirstPartyModules, "--modules", Rules.FixturesRoot]];
        foreach (string seed in new[] { "1", "2", "3" })
        {
            commands.Add(["play", "--campaign", tale, "--modules", FirstPartyModules, "--modules", Rules.FixturesRoot, "--party", "ada.json", "--seed", seed, "--script", "pick.script"]);
        }

        Golden.Verify("variable-pick.txt", CliTranscript.Run(modules.Root, [.. commands]));
    }

    [Fact]
    public void A_pick_is_keyed_by_its_variable_so_other_draws_leave_it_alone()
    {
        using TempModules modules = new();
        string tale = WriteTale(modules);
        List<string> Towns()
        {
            ModuleSet set = ModuleLoader.Load(tale, Rules.TestSearchPaths);
            Assert.Empty(set.Diagnostics);
            Definition campaign = set.Rules!.Find(DefinitionTypes.Campaign, "tale", out _)!;
            return Enumerable.Range(1, 24).Select(seed => CampaignRunner.NewState(set.Rules, campaign, [], (ulong)seed).Variables["town"].Text).ToList();
        }

        List<string> before = Towns();
        Assert.Equal(["ashford", "brindle", "corrow"], before.Distinct().Order());
        modules.Write("tale/weather.json", """{ "type": "variable", "id": "weather", "value_type": "text", "pick": [{ "value": "'rain'" }, { "value": "'sun'" }] }""");
        modules.Write("tale/omens.json", """{ "type": "variable", "id": "omens", "value_type": "number", "pick": [{ "value": "1" }, { "value": "2" }, { "value": "3", "weight": 4 }] }""");
        Assert.Equal(before, Towns());
    }

    [Fact]
    public void Generated_teleports_and_picks_are_checked_when_the_module_loads()
    {
        using TempModules modules = new();
        string tale = WriteTale(modules);
        modules.Write("tale/both.json", """{ "type": "event", "id": "both", "kind": "teleport", "area": "square", "generator": "field", "entry": "gate" }""");
        modules.Write("tale/nowhere.json", """{ "type": "event", "id": "nowhere", "kind": "teleport", "generator": "field", "entry": "cellar", "params": { "depth": "1" } }""");
        modules.Write("tale/flag.json", """{ "type": "variable", "id": "flag", "value_type": "boolean", "initial": "false", "pick": [{ "value": "true" }] }""");
        modules.Write("tale/local.json", """{ "type": "variable", "id": "local", "value_type": "number", "scope": "area", "pick": [{ "value": "'one'", "weight": 0 }] }""");

        ModuleSet set = ModuleLoader.Load(tale, Rules.TestSearchPaths);
        Assert.Contains(set.Diagnostics, problem => problem.Rule == "event.teleport" && problem.File!.EndsWith("both.json", StringComparison.Ordinal) && problem.Message.Contains("exactly one of", StringComparison.Ordinal));
        Assert.Contains(set.Diagnostics, problem => problem.Rule == "area.entry" && problem.JsonPath == "$.entry" && problem.Message.Contains("emits no entry 'cellar'. Its emit.entries: gate.", StringComparison.Ordinal));
        Assert.Contains(set.Diagnostics, problem => problem.JsonPath == "$.params.depth" && problem.Message.Contains("'depth' is not a parameter of tale:field. It declares none.", StringComparison.Ordinal));
        Assert.Contains(set.Diagnostics, problem => problem.Rule == "variable.initial" && problem.File!.EndsWith("flag.json", StringComparison.Ordinal));
        Assert.Contains(set.Diagnostics, problem => problem.Rule == "variable.pick" && problem.Message.Contains("pick is for campaign variables", StringComparison.Ordinal));
        Assert.Contains(set.Diagnostics, problem => problem.Rule == "variable.pick" && problem.JsonPath == "$.pick[0].weight");
        Assert.Contains(set.Diagnostics, problem => problem.Rule == "expression.type" && problem.JsonPath == "$.pick[0].value");
    }

    [Fact]
    public void A_generate_area_is_expanded_at_load_with_problems_named_at_its_own_file()
    {
        using TempModules modules = new();
        string tale = WriteTale(modules);
        ModuleSet set = ModuleLoader.Load(tale, Rules.TestSearchPaths);
        Assert.Empty(set.Diagnostics);
        Definition square = set.Rules!.Find(DefinitionTypes.Area, "tale:square", out _)!;
        Assert.EndsWith("square.json", square.File, StringComparison.Ordinal);
        Assert.Equal("Market square", square.Name);
        Assert.Equal([4, 3], square.Json.GetProperty("entries").GetProperty("gate").GetProperty("at").EnumerateArray().Select(at => at.GetInt32()));
        Assert.Equal("notice", square.Json.GetProperty("cells").EnumerateArray().Single(cell => cell.GetProperty("at")[0].GetInt32() == 2).GetProperty("event").GetString());
        Assert.False(square.Json.TryGetProperty("generate", out _));

        modules.Write("tale/square.json", """
            { "type": "area", "id": "square", "name": "Market square", "generate": { "generator": "meadow", "seed": 4, "params": { "size": 2 }, "flavour": 1 } }
            """);
        set = ModuleLoader.Load(tale, Rules.TestSearchPaths);
        Assert.Contains(set.Diagnostics, problem => problem.Rule == "area.generate" && problem.JsonPath == "$.generate.generator" && problem.File!.EndsWith("square.json", StringComparison.Ordinal));
        Assert.Contains(set.Diagnostics, problem => problem.JsonPath == "$.generate.flavour" && problem.Message.Contains("Fields: generator, seed, instance, params.", StringComparison.Ordinal));

        modules.Write("tale/square.json", """
            { "type": "area", "id": "square", "name": "Market square", "generate": { "generator": "field", "seed": 4, "params": { "size": 2 } } }
            """);
        set = ModuleLoader.Load(tale, Rules.TestSearchPaths);
        ModuleDiagnostic unknown = Assert.Single(set.Diagnostics);
        Assert.Equal("$.generate.params.size", unknown.JsonPath);
        Assert.Contains("'size' is not a parameter of tale:field", unknown.Message, StringComparison.Ordinal);

        // The authored fields are written over the generated area and read with it.
        modules.Write("tale/square.json", """
            { "type": "area", "id": "square", "name": "Market square", "generate": { "generator": "field", "seed": 4 }, "entries": { "gate": { "at": [9, 9], "facing": "north" } } }
            """);
        set = ModuleLoader.Load(tale, Rules.TestSearchPaths);
        Assert.Contains(set.Diagnostics, problem => problem.JsonPath == "$.entries.gate.at" && problem.Message.StartsWith("In the area tale:field generates for it (seed 4, instance 'main')", StringComparison.Ordinal));
    }

    [Fact]
    public void Generated_floors_carry_feature_and_door_fields_and_emit_tactics()
    {
        using TempModules modules = new();
        string tacticsFixtures = Path.Combine(Rules.RepositoryRoot, "tests", "RustyTales.Tests", "Fixtures", "tactics");
        string campaign = modules.Module("gen-tactics", "campaign", requires: $"{Require("tactics-rules", "*")}, {Require("tactics-art", "*")}");
        modules.Write("gen-tactics/key.json", """{ "type": "item", "id": "passkey", "name": "Passkey", "kind": "gear", "cost": 0, "currency": "tactics-rules:gold", "weight": 0 }""");
        modules.Write("gen-tactics/note.json", """{ "type": "event", "id": "beacon", "kind": "text", "text": "A relay beacon pulses softly." }""");
        modules.Write("gen-tactics/descend.json", """{ "type": "event", "id": "descend", "kind": "teleport", "generator": "wing", "instance": "'b1'", "entry": "airlock" }""");
        modules.Write("gen-tactics/wing.json", """
            {
              "type": "generator",
              "id": "wing",
              "size": [12, 9],
              "terrain": { "rock": { "glyph": "#", "solid": true }, "floor": { "glyph": "." } },
              "attempts": 10,
              "layers": [
                { "id": "rooms", "step": "rooms", "count": "2", "width": [3, 4], "height": [3, 4], "terrain": "floor", "feature": "room" },
                { "id": "halls", "step": "connect", "terrain": "floor", "doors": 1, "door_fields": { "id": "bulkhead", "key": "passkey" } },
                { "id": "airlock", "step": "place", "feature": "airlock" },
                { "id": "beacon", "step": "place", "feature": "beacon", "fields": { "event": "beacon", "once": true } },
                { "id": "patrol", "step": "place", "feature": "sentry", "count": "2", "spacing": 2, "weight": "cell.distance.airlock" }
              ],
              "require": [{ "connected": ["airlock", "beacon", "sentry"] }],
              "emit": {
                "view": "first_person",
                "area": { "name": "Detention wing", "clock": { "mode": "real_time" } },
                "entries": { "airlock": "airlock" },
                "tactics": {
                  "party": { "body": "tactics-rules:party" },
                  "bodies": {
                    "sentry": { "id": "drone", "body": "tactics-rules:skeleton", "patrol": 3 }
                  }
                }
              }
            }
            """);
        modules.Write("gen-tactics/hub.json", """
            {
              "type": "area",
              "id": "hub",
              "name": "Entry wing",
              "generate": { "generator": "wing", "seed": 2, "instance": "hub" }
            }
            """);
        modules.Write("gen-tactics/campaign.json", """
            [
              {
                "type": "character",
                "id": "ada",
                "name": "Ada",
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "stats": { "might": 12 },
                "progression": {
                  "creation": "tactics-rules:standard",
                  "levels": [{ "class": "tactics-rules:fighter", "gain": 20 }],
                  "experience": 0
                },
                "belongings": { "balances": { "gold": 0 }, "equipment": ["tactics-rules:sword"] }
              },
              {
                "type": "campaign",
                "id": "gen_tactics",
                "name": "Generated Tactics",
                "start": { "area": "hub", "entry": "airlock" },
                "cell_slots": "tactics-rules:quad",
                "clock": { "mode": "real_time", "step_ms": 20 },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["ada"]
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(campaign, [tacticsFixtures, .. Rules.TestSearchPaths]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));
        Definition hub = set.Rules!.Find(DefinitionTypes.Area, "gen-tactics:hub", out _)!;
        Assert.True(hub.Json.TryGetProperty("doors", out JsonElement doors) && doors.GetArrayLength() > 0);
        Assert.Contains(hub.Json.GetProperty("cells").EnumerateArray(), cell => cell.TryGetProperty("event", out JsonElement e) && e.GetString() == "beacon");
        Definition hubTactics = set.Rules.Find(RustyTales.Core.Domains.Tactics.TacticsTypes.Tactics, "gen-tactics:hub", out _)!;
        Assert.Equal("gen-tactics:hub", set.Rules.Reference(hubTactics, "$.area").QualifiedId);

        modules.Write("run.script", """
            bodies
            wait 600ms
            bodies
            """);
        modules.Write("save-part1.script", """
            bodies
            wait 600ms
            """);
        modules.Write("save-part2.script", """
            bodies
            wait 600ms
            bodies
            """);

        Golden.Verify("generated-tactics.txt", CliTranscript.Run(modules.Root,
            ["gen", "run", "wing", "--module", campaign, "--modules", tacticsFixtures, "--modules", FirstPartyModules, "--seed", "2", "--instance", "hub"],
            ["play", "--campaign", campaign, "--modules", tacticsFixtures, "--modules", FirstPartyModules, "--seed", "2", "--script", "run.script"]));

        // Save/load preserves generated tactics areas and bodies identically.
        (int c1, string o1) = CampaignTests.Run(modules, "play", "--campaign", campaign, "--modules", tacticsFixtures, "--modules", FirstPartyModules, "--seed", "2", "--script", "save-part1.script", "--save", "mid.json");
        Assert.True(c1 == 0, o1);
        (int c2, string o2) = CampaignTests.Run(modules, "play", "--campaign", campaign, "--modules", tacticsFixtures, "--modules", FirstPartyModules, "--load", "mid.json", "--script", "save-part2.script");
        Assert.True(c2 == 0, o2);
        Assert.Contains("drone_1", o2, StringComparison.Ordinal);
        Assert.Contains("drone_2", o2, StringComparison.Ordinal);
    }

    [Fact]
    public void A_generated_dungeon_with_lamps_and_no_renderer_shows_its_walls_and_its_lamps()
    {
        using TempModules modules = new();
        string tacticsFixtures = Path.Combine(Rules.RepositoryRoot, "tests", "RustyTales.Tests", "Fixtures", "tactics");
        string campaign = modules.Manifest("lamp-camp", $$"""
            {
              "format": 1,
              "id": "lamp-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Lamps",
              "provenance": "Original test fixture.",
              "requires": [{{Require("tactics-rules", "*")}}, {{Require("test-art", "*")}}],
              "scripts": { "files": ["scripts/lamps.ts"] }
            }
            """);
        const string Look = """command("lamplight", () => { say([1.5, 6.5].map((x) => light_at(x, 1.5) > 0.5 ? "light" : "dark").join(" ")); });""";
        modules.Write("lamp-camp/scripts/lamps.ts", Look);
        modules.Write("lamp-camp/scripts/out/lamps.js", Look);
        modules.Write("lamp-camp/cellar.json", """
            {
              "type": "generator",
              "id": "cellar",
              "size": [9, 3],
              "terrain": { "rock": { "glyph": "#", "solid": true }, "floor": { "glyph": "." } },
              "layers": [
                { "id": "hall", "step": "fill", "terrain": "floor", "where": "cell.y == 1 and cell.x >= 1 and cell.x <= 7" },
                { "id": "entry", "step": "place", "feature": "entry", "where": "cell.x == 1 and cell.y == 1" },
                { "id": "lamp", "step": "place", "feature": "lamp", "where": "cell.x == 6 and cell.y == 1" }
              ],
              "emit": {
                "view": "first_person",
                "area": { "name": "Cellar", "lighting": { "ambient": 0.1 } },
                "entries": { "start": "entry" },
                "lights": { "lamp": { "color": "#ffaa44", "intensity": 2.0, "range": 3.0, "height": 0.8 } }
              }
            }
            """);
        modules.Write("lamp-camp/campaign.json", """
            [
              { "type": "area", "id": "hub", "name": "Cellar", "generate": { "generator": "cellar", "seed": 2, "instance": "hub" } },
              {
                "type": "character",
                "id": "ada",
                "name": "Ada",
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "stats": { "might": 12 },
                "progression": { "creation": "tactics-rules:standard", "levels": [{ "class": "tactics-rules:fighter", "gain": 20 }], "experience": 0 }
              },
              {
                "type": "campaign",
                "id": "lamp_camp",
                "name": "Lamps",
                "start": { "area": "hub", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["ada"]
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(campaign, [tacticsFixtures, .. Rules.TestSearchPaths]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));
        Definition hub = set.Rules!.Find(DefinitionTypes.Area, "lamp-camp:hub", out _)!;
        Assert.Equal(RendererKinds.EdgeWalls, RendererKinds.AreaKindOf(hub));

        Definition start = set.Rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(set.Rules, CampaignRunner.NewState(set.Rules, start, CampaignRunner.StartingParty(set.Rules, start)!, 2));
        runner.Begin(DeterministicRandom.Shared);
        AreaLight lamp = Assert.Single(PlaceMeshDomain.ActiveLights(runner, hub));
        Assert.Equal((6.5f, 1.5f), (lamp.Position.X, lamp.Position.Z));

        // The rules see by the same lamp, until it is put out.
        Assert.Contains("dark light", Say("lamplight"), StringComparison.Ordinal);
        Say($"light {lamp.Id} off");
        Assert.Empty(PlaceMeshDomain.ActiveLights(runner, hub));
        Assert.Contains("dark dark", Say("lamplight"), StringComparison.Ordinal);

        string Say(string command) => string.Join("\n", runner.Execute(command, DeterministicRandom.Shared).Select(fact => fact.Describe()));
    }

    [Fact]
    public void Runtime_generated_areas_preserve_module_script_commands_hooks_and_saves()
    {
        using TempModules scratch = new();
        CampaignTests.WriteParty(scratch, Rules.ClassicPath);

        string camp = scratch.Manifest("crystal-camp", $$"""
            {
              "format": 1,
              "id": "crystal-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Crystal Clearing",
              "provenance": "Original test fixture.",
              "requires": [{{Require("classic", "*")}}, {{Require("test-art", "*")}}],
              "scripts": {
                "files": ["scripts/crystal.ts"],
                "state": { "probes": 0, "turns": 0 }
              }
            }
            """);

        scratch.Write("crystal-camp/scripts/crystal.ts", """
            command("probe", (_args, state) => {
                const next = state.probes + 1;
                set("probes", next);
                say(`probe:${next}@${read("campaign.area")} turns:${state.turns}`);
            });
            on("turn.after", (_ev, state) => {
                set("turns", state.turns + 1);
            });
            """);
        scratch.Write("crystal-camp/scripts/out/crystal.js", """
            "use strict";
            command("probe", function (_args, state) {
                var next = state.probes + 1;
                set("probes", next);
                say("probe:" + next + "@" + read("campaign.area") + " turns:" + state.turns);
            });
            on("turn.after", function (_ev, state) {
                set("turns", state.turns + 1);
            });
            """);

        scratch.Write("crystal-camp/forest_world.json", """
            {
              "type": "generator",
              "id": "forest_world",
              "size": [4, 3],
              "terrain": { "rock": { "glyph": "#", "solid": true }, "floor": { "glyph": "." } },
              "layers": [
                { "id": "open", "step": "fill", "terrain": "floor", "where": "cell.border > 0" },
                { "id": "gate", "step": "place", "feature": "gate", "where": "cell.x == 1 and cell.y == 1" },
                { "id": "return_portal", "step": "place", "feature": "return_portal", "where": "cell.x == 2 and cell.y == 1" }
              ],
              "emit": {
                "view": "first_person",
                "area": { "name": "Crystal Forest" },
                "entries": { "gate": "gate" },
                "cells": {
                  "return_portal": { "event": "return_glade" }
                }
              }
            }
            """);

        scratch.Write("crystal-camp/campaign.json", """
            [
              {
                "type": "area",
                "id": "glade",
                "name": "Crystal Glade",
                "map": [
                  "+--+--+",
                  "|     |",
                  "+--+--+"
                ],
                "entries": {
                  "start": { "at": [0, 0], "facing": "east" }
                },
                "cells": [
                  { "at": [1, 0], "event": "enter_forest" }
                ]
              },
              {
                "type": "event",
                "id": "enter_forest",
                "kind": "teleport",
                "generator": "forest_world",
                "instance": "'run_1'",
                "entry": "gate"
              },
              {
                "type": "event",
                "id": "return_glade",
                "kind": "teleport",
                "area": "glade",
                "entry": "start"
              },
              {
                "type": "campaign",
                "id": "crystal",
                "name": "Crystal Clearing",
                "start": { "area": "glade", "entry": "start" },
                "party": { "min": 1, "max": 4 }
              }
            ]
            """);

        // 1. Before entering generated area, then enter generated area, run probe + turn.after, and save.
        scratch.Write("part1.script", """
            probe
            pass
            east
            probe
            pass
            probe
            """);

        (int c1, string o1) = CampaignTests.Run(
            scratch,
            "play",
            "--campaign", camp,
            "--modules", FirstPartyModules, "--modules", Rules.FixturesRoot,
            "--party", "ada.json",
            "--seed", "1",
            "--script", "part1.script",
            "--fail-on-refusal",
            "--save", "mid.json");
        Assert.True(c1 == 0, o1);
        Assert.Contains("probe:1@crystal-camp:glade turns:0", o1, StringComparison.Ordinal);
        Assert.Contains("probe:2@crystal-camp:forest_world_run_1 turns:3", o1, StringComparison.Ordinal);
        Assert.Contains("probe:3@crystal-camp:forest_world_run_1 turns:5", o1, StringComparison.Ordinal);

        // 2. Load save inside generated area, verify probe + turn.after, leave back to glade,
        //    verify probe in glade, then re-enter generated area and verify probe + turn.after again.
        scratch.Write("part2.script", """
            probe
            pass
            east
            probe
            east
            probe
            pass
            probe
            """);

        (int c2, string o2) = CampaignTests.Run(
            scratch,
            "play",
            "--campaign", camp,
            "--modules", FirstPartyModules, "--modules", Rules.FixturesRoot,
            "--load", "mid.json",
            "--script", "part2.script",
            "--fail-on-refusal");
        Assert.True(c2 == 0, o2);
        Assert.Contains("probe:4@crystal-camp:forest_world_run_1 turns:6", o2, StringComparison.Ordinal);
        Assert.Contains("probe:5@crystal-camp:glade turns:9", o2, StringComparison.Ordinal);
        Assert.Contains("probe:6@crystal-camp:forest_world_run_1 turns:11", o2, StringComparison.Ordinal);
        Assert.Contains("probe:7@crystal-camp:forest_world_run_1 turns:13", o2, StringComparison.Ordinal);
    }

    /// <summary>
    /// A small original campaign: a picked town, a market square generated at
    /// load (seed 4) with an authored notice, and a well that leads to the
    /// fields generated for the town this campaign picked.
    /// </summary>
    private static string WriteTale(TempModules modules)
    {
        string tale = modules.Module("tale", "campaign", requires: $"{Require("classic", "*")}, {Require("test-art", "*")}");
        modules.Write("tale/town.json", """{ "type": "variable", "id": "town", "value_type": "text", "pick": [{ "value": "'ashford'", "weight": 2 }, { "value": "'brindle'" }, { "value": "'corrow'" }] }""");
        modules.Write("tale/field.json", """
            {
              "type": "generator",
              "id": "field",
              "size": [6, 5],
              "terrain": { "rock": { "glyph": "#", "solid": true }, "floor": { "glyph": "." } },
              "layers": [
                { "id": "open", "step": "fill", "terrain": "floor", "where": "cell.border > 0" },
                { "id": "gate", "step": "place", "feature": "gate", "where": "cell.is.floor" },
                { "id": "well", "step": "place", "feature": "well", "pick": "best", "weight": "cell.distance.gate", "where": "cell.is.floor" }
              ],
              "emit": { "view": "first_person", "area": { "name": "Field" }, "entries": { "gate": "gate" }, "cells": { "well": { "event": "well" } } }
            }
            """);
        modules.Write("tale/square.json", """
            { "type": "area", "id": "square", "name": "Market square", "generate": { "generator": "field", "seed": 4, "instance": "square" }, "cells": [{ "at": [2, 2], "event": "notice" }] }
            """);
        modules.Write("tale/campaign.json", """{ "type": "campaign", "id": "tale", "name": "Tale", "start": { "area": "square", "entry": "gate" }, "party": { "min": 1, "max": 4 }, "intro": "announce" }""");
        modules.Write("tale/announce.json", """
            { "type": "event", "id": "announce", "kind": "branch", "branches": [{ "when": "campaign.var.town == 'ashford'", "next": "to_ashford" }, { "when": "campaign.var.town == 'brindle'", "next": "to_brindle" }], "otherwise": "to_corrow" }
            """);
        foreach (string town in new[] { "ashford", "brindle", "corrow" })
        {
            modules.Write($"tale/to_{town}.json", $$"""{ "type": "event", "id": "to_{{town}}", "kind": "text", "text": "The road sign points to {{char.ToUpperInvariant(town[0]) + town[1..]}}." }""");
        }

        modules.Write("tale/notice.json", """{ "type": "event", "id": "notice", "kind": "text", "text": "A notice is nailed to a post." }""");
        modules.Write("tale/well.json", """{ "type": "event", "id": "well", "kind": "teleport", "generator": "field", "instance": "campaign.var.town", "entry": "gate", "next": "arrive" }""");
        modules.Write("tale/arrive.json", """{ "type": "event", "id": "arrive", "kind": "text", "text": "Fields open out around the town." }""");
        return tale;
    }

    private static JsonElement Play(TempModules scratch, params string[] args)
    {
        (int code, string output) = CampaignTests.Run(scratch, ["play", "--campaign", CampaignTests.SampleCrypt, "--json", .. args]);
        Assert.True(code == 0, output);
        return JsonDocument.Parse(output).RootElement.Clone();
    }

    private static List<string> Commands(JsonElement transcript)
    {
        return transcript.GetProperty("transcript").EnumerateArray()
            .Where(step => step.GetProperty("command").ValueKind == JsonValueKind.String)
            .Select(step => step.GetRawText())
            .ToList();
    }
}
