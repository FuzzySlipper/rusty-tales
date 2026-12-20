using System.IO.Compression;
using System.Text;
using Rusty.Engine.Testing;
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
using RustyTales.Presentation.Spatial;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Tests;

/// <summary>
/// The read-only <c>world.*</c> script queries over the existing spatial owners, and keyed
/// runtime modifiers (<c>set_modifier</c>/<c>clear_modifier</c>) beside the formula hooks.
/// </summary>
public sealed class WorldQueriesAndModifiersTests
{
    /// <summary>
    /// A 5x3 hall: a wall between (1,0) and (2,0), a locked door between (1,1) and (2,1), walls
    /// south of (3,0) and (2,1). The party starts at (0,1) facing east.
    /// </summary>
    private const string Hall = """
        [
          "+--+--+--+--+--+",
          "|     |        |",
          "+  +  +  +--+  +",
          "|     D        |",
          "+  +  +--+  +  +",
          "|              |",
          "+--+--+--+--+--+"
        ]
        """;

    private static string CreateFixture(TempModules scratch, string campaignScript, string rulesScript = "")
    {
        string artDir = Path.Combine(scratch.Root, "wq-art");
        Directory.CreateDirectory(Path.Combine(artDir, "art"));
        File.WriteAllBytes(Path.Combine(artDir, "art", "npc.png"), SolidPng(16, 16));
        File.WriteAllBytes(Path.Combine(artDir, "art", "tiles.png"), SolidPng(32, 16));
        scratch.Write("wq-art/module.json", """
            { "format": 1, "id": "wq-art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Original test fixture." }
            """);
        scratch.Write("wq-art/assets.json", """
            [
              { "type": "asset", "id": "npc", "media": "sheet", "file": "art/npc.png", "frame_size": [16, 16], "faces": "right", "height": 0.9 },
              { "type": "asset", "id": "tiles", "media": "sheet", "file": "art/tiles.png", "frame_size": [16, 16] }
            ]
            """);

        scratch.Write("wq-rules/module.json", $$"""
            {
              "format": 1, "id": "wq-rules", "kind": "ruleset", "version": "0.1.0", "title": "Rules", "requires": [], "provenance": "Original test fixture.",
              "scripts": { "files": ["scripts/rules.ts"], "state": { "loot_hook": 0 } }
            }
            """);
        scratch.Write("wq-rules/rules.json", """
            [
              { "type": "attribute", "id": "might", "name": "Might", "min": 1, "max": 99, "default": 14 },
              { "type": "derived", "id": "power", "name": "Power", "value": "self.might * 2" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "economy", "id": "econ", "sell_fraction": 0.5 },
              { "type": "item", "id": "blade", "name": "Steel Blade", "kind": "weapon", "cost": 100, "currency": "gold", "weight": 3 },
              { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["might"], "method": "roll", "attribute_roll": "14" },
              { "type": "class", "id": "knight", "name": "Knight", "levels": [{ "xp": 0, "hp": "30" }, { "xp": 100000, "hp": "10" }] },
              { "type": "check", "id": "sneak", "name": "Sneak", "roll": "10", "target": "12", "succeeds": "at-least" },
              { "type": "loot-table", "id": "pouch", "name": "Coin Pouch", "currency": "gold", "amount": "40" }
            ]
            """);
        scratch.Write("wq-rules/scripts/rules.ts", """
            hook("loot.currency_multiplier", (_q, state) => state.loot_hook > 0 ? state.loot_hook : undefined);
            command("loot-hook", (w) => { set("loot_hook", Number(w[1] ?? "0")); });
            """ + rulesScript);

        string campDir = Path.Combine(scratch.Root, "wq-camp");
        scratch.Write("wq-camp/module.json", """
            {
              "format": 1, "id": "wq-camp", "kind": "campaign", "version": "0.1.0", "title": "Camp", "provenance": "Original test fixture.",
              "requires": [{ "id": "wq-rules", "version": "^0.1.0" }, { "id": "wq-art", "version": "^0.1.0" }],
              "scripts": { "files": ["scripts/camp.ts"] }
            }
            """);
        scratch.Write("wq-camp/scripts/camp.ts", campaignScript);
        scratch.Write("wq-camp/campaign.json", $$"""
            [
              {
                "type": "npc", "id": "roland",
                "character": {
                  "name": "Roland", "creation": "wq-rules:std", "levels": [{ "class": "wq-rules:knight", "gain": 30 }],
                  "experience": 0, "attributes": { "might": 14 }, "tracks": { "hp": { "current": 30, "max": 30 } },
                  "balances": { "gold": 0 }, "equipment": [], "pack": [], "spells": [], "conditions": []
                }
              },
              {
                "type": "area", "id": "hall", "name": "Hall", "map": {{Hall}},
                "entries": { "start": { "at": [0, 1], "facing": "east" } },
                "doors": [{ "id": "gate", "at": [1, 1], "facing": "east", "locked": true, "pick": "wq-rules:sneak" }],
                "objects": [{ "id": "statue", "name": "Statue", "at": [2, 2], "blocking": true }],
                "actors": [{ "id": "guard", "name": "Guard", "at": [4, 2], "sprite": "wq-art:npc", "movement": "still", "event": "greet" }]
              },
              { "type": "event", "id": "greet", "kind": "text", "text": "Halt." },
              { "type": "event", "id": "chest", "kind": "treasure", "currency": "wq-rules:gold", "amount": "100", "loot_table": "wq-rules:pouch" },
              { "type": "event", "id": "quest_xp", "kind": "experience", "text": "Quest complete.", "amount": "200" },
              { "type": "event", "id": "bazaar", "kind": "shop", "text": "Wares.", "items": [{ "item": "wq-rules:blade" }] },
              {
                "type": "event", "id": "guild", "kind": "effect",
                "operations": [
                  { "op": "set_modifier", "source": "guild", "scope": "loot", "value": 1.5 },
                  { "op": "set_modifier", "source": "guild", "scope": "xp", "value": 1.25 }
                ]
              },
              { "type": "event", "id": "leave_guild", "kind": "effect", "operations": [{ "op": "clear_modifier", "source": "guild" }] },
              {
                "type": "campaign", "id": "main", "name": "Main", "start": { "area": "hall", "entry": "start" },
                "party": { "min": 1, "max": 4 }, "starting_party": ["roland"]
              }
            ]
            """);
        return campDir;
    }

    private static (ModuleSet Set, CampaignRunner Runner) Start(TempModules scratch, string campDir)
    {
        foreach (string dir in new[] { Path.Combine(scratch.Root, "wq-rules"), campDir })
        {
            using StringWriter output = new();
            int code = TalesCli.Run(["module", "validate", dir], output, scratch.Root);
            Assert.True(code == TalesCli.Ok, output.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 42);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        return (set, runner);
    }

    private static List<string> Said(IEnumerable<PlayFact> facts) => facts.OfType<ScriptSaidFact>().Select(fact => fact.Text).ToList();

    private static CampaignRunner Reload(ModuleSet set, CampaignRunner runner)
    {
        string saved = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> problems = [];
        List<ModuleDiagnostic> warnings = [];
        CampaignState? state = SaveFile.Read(Encoding.UTF8.GetBytes(saved), "modifiers.save.json", set, problems, warnings);
        Assert.Empty(problems);
        Assert.Empty(warnings);
        return new CampaignRunner(set.Rules!, state!);
    }

    private const string Probe = """
        command("probe", () => {
          const c = world.cell(1, 1)!;
          say(`cell ${c.x},${c.y} party=${c.party} east=${c.edges.east.kind} locked=${c.edges.east.locked} cross=${c.edges.east.crossable} north=${c.edges.north.kind} pass=${c.passable} lit=${c.light !== null}`);
          const s = world.cell(2, 2, "wq-camp:hall")!;
          say(`statue ${s.object} blocks=${s.object_blocks} guard=${world.cell(4, 2)!.actor} outside=${world.cell(9, 9) === null}`);
          const p = world.path([0, 1], [3, 1]);
          say(`path ${p ? p.cost + ":" + p.steps.map(step => step.x + "," + step.y).join(" ") : "none"}`);
          const through = world.path([0, 1], [3, 1], { avoid_occupied: false });
          say(`through ${through ? through.cost + ":" + through.steps.map(step => step.x + "," + step.y).join(" ") : "none"}`);
          const blocked = world.path([0, 2], [3, 2]);
          const open = world.path([0, 2], [3, 2], { avoid_occupied: false });
          say(`around ${blocked ? blocked.cost : "none"} open ${open ? open.cost : "none"} capped ${world.path([0, 1], [4, 0], { max_cost: 2 }) === null}`);
          const ray = world.raycast([0, 1], [4, 1]);
          say(`ray blocked=${ray.blocked} reached=${ray.points.map(pt => pt.x).join(",")}`);
          say(`sight row2=${world.in_sight([0, 2], [4, 2])} door=${world.in_sight([0, 1], [3, 1])}`);
          for (const t of world.nearby([0, 1], 3)) say(`near ${t.kind} ${t.id} d=${t.distance} v=${t.visible}`);
          say(`seen ${world.nearby([0, 2], 10, { kinds: ["actor", "object"], in_sight: true }).map(t => t.id).join(",")}`);
        });
        command("peek", () => { say(`peek ${world.cell(0, 1)!.party}`); });
        """;

    [Fact]
    public void World_queries_read_cells_paths_sight_and_nearby_things_over_the_existing_owners()
    {
        using TempModules scratch = new();
        string campDir = CreateFixture(scratch, Probe);
        (_, CampaignRunner runner) = Start(scratch, campDir);

        string[] expected =
        [
            "cell 1,1 party=false east=door locked=true cross=false north=open pass=true lit=true",
            "statue statue blocks=true guard=guard outside=true",

            // The locked door and the blocking statue seal the east side: no path avoiding occupants...
            "path none",

            // ...and through the statue it goes down to row 2, along it and up (ties broken deterministically).
            "through 5:1,1 1,2 2,2 3,2 3,1",
            "around none open 3 capped true",

            // The line stops in (1,1): the closed door is between it and (2,1).
            "ray blocked=true reached=1",
            "sight row2=true door=false",

            // The door's canonical edge is (2,1)'s west side, behind itself; the guard at (4,2) is beyond 3.
            "near door 2,1,west d=2 v=false",
            "near object statue d=2.236 v=true",
            "seen statue,guard",
        ];
        Assert.Equal(expected, Said(runner.Execute("probe", DeterministicRandom.Shared)));
        Assert.Equal(["peek true"], Said(runner.Execute("peek", DeterministicRandom.Shared)));

        // tales play runs the same queries through the CLI host.
        scratch.Write("probe.script", "probe\n");
        using StringWriter playOut = new();
        int playCode = TalesCli.Run(["play", "--campaign", campDir, "--seed", "42", "--script", Path.Combine(scratch.Root, "probe.script")], playOut, scratch.Root);
        Assert.True(playCode == TalesCli.Ok, playOut.ToString());
        foreach (string line in expected)
        {
            Assert.Contains(line, playOut.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void World_queries_refuse_bad_points_and_unknown_areas_and_are_typed_in_tales_d_ts()
    {
        using TempModules scratch = new();
        string campDir = CreateFixture(scratch, """
            command("bad-point", () => { world.path([0, 1, 2] as unknown as number[], [1, 1]); });
            command("bad-area", () => { world.cell(0, 0, "wq-camp:nowhere"); });
            """);
        (_, CampaignRunner runner) = Start(scratch, campDir);

        Assert.Contains(runner.Execute("bad-point", DeterministicRandom.Shared), fact => fact is ScriptFailedFact failed && failed.Describe().Contains("world.path's from must be a cell [x, y]", StringComparison.Ordinal));
        Assert.Contains(runner.Execute("bad-area", DeterministicRandom.Shared), fact => fact is ScriptFailedFact failed && failed.Describe().Contains("no area \"wq-camp:nowhere\"", StringComparison.Ordinal));

        string declarations = File.ReadAllText(Path.Combine(campDir, "scripts", "out", "tales.d.ts"));
        Assert.Contains("declare namespace world {", declarations, StringComparison.Ordinal);
        Assert.Contains("function path(from: readonly number[], to: readonly number[], opts?:", declarations, StringComparison.Ordinal);
        Assert.Contains("interface WorldCell", declarations, StringComparison.Ordinal);

        using StringWriter schema = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "scripts"], schema, scratch.Root));
        Assert.Contains("world.nearby(pos: readonly number[], radius: number, filter?:", schema.ToString(), StringComparison.Ordinal);
        Assert.Contains("example: const p = world.path([1, 1], [5, 3]", schema.ToString(), StringComparison.Ordinal);
    }

    private const string ModifierCommands = """
        command("bless", (w) => { op({ op: "set_modifier", source: "blessing", scope: "stat", target: "might", value: Number(w[1] ?? "3") }); });
        command("steady", () => { op({ op: "set_modifier", source: "blessing", scope: "check", target: "wq-rules:sneak", member: "Roland", value: 2 }); });
        command("haggle", () => { op({ op: "set_modifier", source: "charm", scope: "price", on: "buy", value: 0.5 }); });
        command("tip", () => { op({ op: "set_modifier", source: "charm", scope: "loot", mode: "add", on: "treasure", value: 5 }); });
        command("unbless", () => { op({ op: "clear_modifier", source: "blessing" }); });
        command("uncharm", () => { op({ op: "clear_modifier", source: "charm", scope: "price" }); });
        command("power", () => { say(`power=${slice("party")[0]!.derived["power"]}`); });
        command("bad-mod", () => { op({ op: "set_modifier", source: "x", scope: "stat", target: "nope", value: 1 }); });
        """;

    private static decimal Gold(CampaignRunner runner) => runner.State.Party[0].Balances.GetValueOrDefault("gold");

    private static void Run(CampaignRunner runner, string evt) =>
        runner.RunEvent(runner.Rules.Find(DefinitionTypes.Event, $"wq-camp:{evt}", out _)!, DeterministicRandom.Shared);

    [Fact]
    public void Keyed_loot_and_xp_modifiers_replace_multiplier_hook_boilerplate_persist_and_clear_by_source()
    {
        using TempModules scratch = new();
        string campDir = CreateFixture(scratch, ModifierCommands);
        (ModuleSet set, CampaignRunner runner) = Start(scratch, campDir);

        // The same numbers the economy-hook fixture gets from loot.currency_multiplier 1.5 and
        // progression.xp_multiplier 1.25, from two data operations and no hook at all.
        Run(runner, "guild");
        runner = Reload(set, runner);
        Assert.Equal(2, runner.State.Domains.Get(ModifiersDomain.Section).Entries.Count);
        Run(runner, "chest");
        Assert.Equal(210m, Gold(runner));
        Run(runner, "quest_xp");
        Assert.Equal(250m, runner.State.Party[0].Experience);

        // Clearing the source removes both, and the next awards are plain.
        Run(runner, "leave_guild");
        Assert.Empty(runner.State.Domains.Get(ModifiersDomain.Section).Entries);
        Run(runner, "chest");
        Assert.Equal(350m, Gold(runner));
        Run(runner, "quest_xp");
        Assert.Equal(450m, runner.State.Party[0].Experience);
        Assert.Empty(Reload(set, runner).State.Domains.Get(ModifiersDomain.Section).Entries);
    }

    [Fact]
    public void Keyed_modifiers_apply_after_the_formula_hooks_without_replacing_them()
    {
        using TempModules scratch = new();
        string campDir = CreateFixture(scratch, ModifierCommands);
        (_, CampaignRunner runner) = Start(scratch, campDir);

        // The ruleset's loot.currency_multiplier hook (2x) alone.
        runner.Execute("loot-hook 2", DeterministicRandom.Shared);
        Run(runner, "chest");
        Assert.Equal(280m, Gold(runner));

        // The hook first, then the guild's 1.5x: 100 * 3 + 40 * 3.
        Run(runner, "guild");
        Run(runner, "chest");
        Assert.Equal(280m + 420m, Gold(runner));

        // An "add" loot modifier narrowed to treasure awards (not the loot table's): +5 after the multipliers.
        runner.Execute("tip", DeterministicRandom.Shared);
        Run(runner, "chest");
        Assert.Equal(700m + 305m + 120m, Gold(runner));
    }

    [Fact]
    public void Keyed_stat_check_and_price_modifiers_persist_with_the_game_and_clear_by_source()
    {
        using TempModules scratch = new();
        string campDir = CreateFixture(scratch, ModifierCommands);
        (ModuleSet set, CampaignRunner runner) = Start(scratch, campDir);
        Definition sneak = runner.Rules.Find(DefinitionTypes.Check, "wq-rules:sneak", out _)!;
        bool Sneaks(CampaignRunner r) => new Evaluator(r.Rules, null).Check(sneak, r.State.Party[0].ToCreature(), null).Success;

        Assert.Equal(["power=28"], Said(runner.Execute("power", DeterministicRandom.Shared)));
        Assert.False(Sneaks(runner));

        runner.Execute("bless", DeterministicRandom.Shared);
        runner.Execute("bless 4", DeterministicRandom.Shared);
        runner.Execute("steady", DeterministicRandom.Shared);
        runner.Execute("haggle", DeterministicRandom.Shared);
        Assert.Single(runner.State.Party[0].KeyedModifiers, keyed => keyed.Scope == KeyedModifier.StatScope);

        runner = Reload(set, runner);
        Assert.Equal(["power=36"], Said(runner.Execute("power", DeterministicRandom.Shared)));
        Assert.True(Sneaks(runner));

        // Half price on buying: the 100-gold blade costs 50.
        Run(runner, "chest");
        Run(runner, "bazaar");
        runner.Execute("buy 1", DeterministicRandom.Shared);
        Assert.Equal(140m - 50m, Gold(runner));
        runner.Execute("leave", DeterministicRandom.Shared);

        // Clearing "blessing" takes the stat and check modifiers off; "charm" keeps its price modifier until cleared by scope.
        List<PlayFact> cleared = runner.Execute("unbless", DeterministicRandom.Shared);
        Assert.Contains(cleared, fact => fact is ModifierFact { Action: "clear", Source: "blessing", Removed: 2 });
        Assert.Equal(["power=28"], Said(runner.Execute("power", DeterministicRandom.Shared)));
        Assert.False(Sneaks(runner));
        Assert.Single(runner.State.Domains.Get(ModifiersDomain.Section).Entries);
        runner.Execute("uncharm", DeterministicRandom.Shared);
        Assert.Empty(runner.State.Domains.Get(ModifiersDomain.Section).Entries);

        Assert.Contains(runner.Execute("bad-mod", DeterministicRandom.Shared), fact => fact is ScriptRefusedFact refused && refused.Reason.Contains("'nope' is not a stat", StringComparison.Ordinal));
    }

    private static byte[] SolidPng(int width, int height)
    {
        using MemoryStream raw = new();
        for (int y = 0; y < height; y++)
        {
            raw.WriteByte(0);
            for (int x = 0; x < width; x++)
            {
                raw.Write([0x99, 0x77, 0x55, 255]);
            }
        }

        using MemoryStream compressed = new();
        using (ZLibStream zlib = new(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            raw.Position = 0;
            raw.CopyTo(zlib);
        }

        using MemoryStream png = new();
        png.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        WriteChunk(png, "IHDR", [(byte)(width >> 24), (byte)(width >> 16), (byte)(width >> 8), (byte)width, (byte)(height >> 24), (byte)(height >> 16), (byte)(height >> 8), (byte)height, 8, 6, 0, 0, 0]);
        WriteChunk(png, "IDAT", compressed.ToArray());
        WriteChunk(png, "IEND", []);
        return png.ToArray();
    }

    private static void WriteChunk(Stream dst, string type, byte[] data)
    {
        byte[] typeBytes = Encoding.ASCII.GetBytes(type);
        dst.Write([(byte)(data.Length >> 24), (byte)(data.Length >> 16), (byte)(data.Length >> 8), (byte)data.Length]);
        dst.Write(typeBytes);
        dst.Write(data);
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in typeBytes.Concat(data))
        {
            crc ^= b;
            for (int i = 0; i < 8; i++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }

        crc ^= 0xFFFFFFFFu;
        dst.Write([(byte)(crc >> 24), (byte)(crc >> 16), (byte)(crc >> 8), (byte)crc]);
    }

    /// <summary>Calls a registered <c>world.*</c> query from C#, with JSON arguments (missing trailing ones are null).</summary>
    private static ScriptArg World(CampaignRunner runner, string name, string argsJson)
    {
        ScriptNamespaceQuery query = runner.Rules.Domains.ScriptNamespaceQueries.Single(candidate => candidate.QualifiedName == name);
        using System.Text.Json.JsonDocument document = System.Text.Json.JsonDocument.Parse(argsJson);
        List<System.Text.Json.JsonElement> args = document.RootElement.EnumerateArray().Select(arg => arg.Clone()).ToList();
        while (args.Count < query.Parameters.Count)
        {
            args.Add(RustyTales.Kernel.Scripts.ScriptSchema.NullElement);
        }

        return query.Call(new CampaignContext(runner, null, []), args);
    }

    private static ScriptArg Field(ScriptArg record, string name) => record.RecordFields!.First(field => field.Name == name).Value;

    private static ScriptArg Field(IReadOnlyList<(string Name, ScriptArg Value)> record, string name) => record.First(field => field.Name == name).Value;

    private const string Annex = """
        [
          { "type": "variable", "id": "bridge_down", "value_type": "boolean", "initial": "false" },
          {
            "type": "tileset", "id": "annex_tiles", "name": "Annex Tiles", "sheet": "wq-art:tiles",
            "tiles": {
              ".": { "name": "Flagstone", "passable": true, "tile": 0 },
              "B": { "name": "Drawbridge", "passable": false, "passable_when": "campaign.var.bridge_down", "tile": 1 },
              "D": { "name": "Oak Door", "passable": true, "door": true, "tile": 1 }
            }
          },
          {
            "type": "area", "id": "vault", "name": "Vault",
            "tilemap": { "tileset": "annex_tiles", "layers": [["...", "D..", "..."]] },
            "entries": { "start": { "at": [2, 2], "facing": "north" } }
          },
          {
            "type": "area", "id": "annex", "name": "Annex", "map": HALL,
            "tilemap": { "tileset": "annex_tiles", "layers": [["B....", ".....", "....."]] },
            "entries": { "start": { "at": [0, 1], "facing": "east" } },
            "doors": [{ "id": "gate", "at": [1, 1], "facing": "east", "locked": true, "pick": "wq-rules:sneak" }],
            "cells": [{ "at": [3, 2], "passable_from": ["west"] }]
          }
        ]
        """;

    [Fact]
    public void World_queries_read_the_asked_areas_doors_live_locks_and_named_impassable_tiles()
    {
        using TempModules scratch = new();
        string campDir = CreateFixture(scratch, "");
        scratch.Write("wq-camp/annex.json", Annex.Replace("HALL", Hall, StringComparison.Ordinal));
        (_, CampaignRunner runner) = Start(scratch, campDir);
        Definition hall = runner.Rules.Find(DefinitionTypes.Area, "wq-camp:hall", out _)!;
        Definition annex = runner.Rules.Find(DefinitionTypes.Area, "wq-camp:annex", out _)!;
        AreaEdge gate = new AreaEdge(1, 1, Facing.East).Canonical;
        ScriptArg EastOf(string area) => Field(Field(World(runner, "world.cell", $$"""[1, 1, "{{area}}"]"""), "edges"), "east");

        // The hall's gate is open; the annex's identical gate is still shut and locked, so a path goes the long way round.
        runner.State.OpenedDoors.Add(runner.State.EdgeKey(hall, gate));
        Assert.Equal("open", Field(EastOf("wq-camp:hall"), "kind").One!.Value.Text);
        Assert.Equal("door", Field(EastOf("wq-camp:annex"), "kind").One!.Value.Text);
        Assert.True(Field(EastOf("wq-camp:annex"), "locked").One!.Value.Boolean);
        Assert.Equal(6m, Field(World(runner, "world.path", """[[0, 1], [2, 1], { "area": "wq-camp:annex" }]"""), "cost").One!.Value.Number);

        // Unlocking the annex gate in place (as set_lock records it) opens the way at once.
        runner.State.Features.UnlockedDoors.Add(runner.State.EdgeKey(annex, gate));
        Assert.False(Field(EastOf("wq-camp:annex"), "locked").One!.Value.Boolean);
        Assert.True(Field(EastOf("wq-camp:annex"), "crossable").One!.Value.Boolean);
        Assert.Equal(1m, Field(World(runner, "world.path", """[[1, 1], [2, 1], { "area": "wq-camp:annex" }]"""), "cost").One!.Value.Number);

        // A walkable named tile keeps its name; the raised drawbridge is named and impassable.
        ScriptArg flag = World(runner, "world.cell", """[1, 0, "wq-camp:annex"]""");
        Assert.Equal("Flagstone", Field(flag, "label").One!.Value.Text);
        Assert.True(Field(flag, "passable").One!.Value.Boolean);
        ScriptArg bridge = World(runner, "world.cell", """[0, 0, "wq-camp:annex"]""");
        Assert.Equal("Drawbridge", Field(bridge, "label").One!.Value.Text);
        Assert.False(Field(bridge, "passable").One!.Value.Boolean);

        // An impassable goal tile is unreachable whether or not occupants are avoided, until the bridge comes down.
        Assert.Null(World(runner, "world.path", """[[0, 1], [0, 0], { "area": "wq-camp:annex" }]""").RecordFields);
        Assert.Null(World(runner, "world.path", """[[0, 1], [0, 0], { "area": "wq-camp:annex", "avoid_occupied": false }]""").RecordFields);
        runner.State.Variables["bridge_down"] = RustyTales.Kernel.Expressions.Value.Of(true);
        Assert.Equal(1m, Field(World(runner, "world.path", """[[0, 1], [0, 0], { "area": "wq-camp:annex" }]"""), "cost").One!.Value.Number);

        // [3, 2] is entered only from its west side, as party movement has it: the step in from the east across
        // the open ASCII edge is refused, the step in from the west is allowed, and the step back out west (the
        // entry-only side) is refused.
        Assert.Null(World(runner, "world.path", """[[4, 2], [3, 2], { "area": "wq-camp:annex", "max_cost": 1 }]""").RecordFields);
        Assert.Equal(1m, Field(World(runner, "world.path", """[[2, 2], [3, 2], { "area": "wq-camp:annex" }]"""), "cost").One!.Value.Number);
        Assert.Null(World(runner, "world.path", """[[3, 2], [2, 2], { "area": "wq-camp:annex", "max_cost": 1 }]""").RecordFields);
        Assert.Equal(1m, Field(World(runner, "world.path", """[[3, 2], [3, 1], { "area": "wq-camp:annex" }]"""), "cost").One!.Value.Number);

        // world.cell's crossable says the same, from either side of each edge.
        bool Crossable(int x, int y, string side) =>
            Field(Field(Field(World(runner, "world.cell", $$"""[{{x}}, {{y}}, "wq-camp:annex"]"""), "edges"), side), "crossable").One!.Value.Boolean;
        Assert.False(Crossable(4, 2, "west"));
        Assert.True(Crossable(2, 2, "east"));
        Assert.False(Crossable(3, 2, "west"));
        Assert.True(Crossable(3, 2, "north"));
        Assert.True(Crossable(3, 2, "east"));
        runner.State.Area = annex;
        runner.State.X = 4;
        runner.State.Y = 2;
        runner.State.Facing = Facing.West;
        Assert.Contains(runner.Execute("forward", DeterministicRandom.Shared), fact => fact is RefusedFact);
        Assert.Equal((4, 2), (runner.State.X, runner.State.Y));
        runner.State.X = 2;
        runner.State.Facing = Facing.East;
        runner.Execute("forward", DeterministicRandom.Shared);
        Assert.Equal((3, 2), (runner.State.X, runner.State.Y));
        runner.State.Facing = Facing.West;
        Assert.Contains(runner.Execute("forward", DeterministicRandom.Shared), fact => fact is RefusedFact);

        // A tilemap-only area's door tile at [0, 1] is a door to nearby on each side it opens to, as world.cell
        // and movement see the synthesized edges.
        List<string> doors = World(runner, "world.nearby", """[[1, 1], 2, { "area": "wq-camp:vault", "kinds": ["door"] }]""").RecordList!
            .Select(thing => Field(thing, "id").One!.Value.Text!)
            .ToList();
        Assert.Equal(["1,1,west", "0,1,north", "0,2,north"], doors);
        Assert.Equal("door", Field(Field(Field(World(runner, "world.cell", """[1, 1, "wq-camp:vault"]"""), "edges"), "west"), "kind").One!.Value.Text);
    }

    [Fact]
    public void World_nearby_in_a_continuous_area_keeps_height_finds_place_mesh_doors_and_reads_lights_where_they_are_now()
    {
        using TempModules scratch = new();
        string campDir = PlaceMesh3DTests.WriteIndoorDungeonFixture(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 19))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            runner.Begin(DeterministicRandom.Shared);
            List<string> Near(string argsJson) => World(runner, "world.nearby", argsJson).RecordList!
                .Select(thing => $"{Field(thing, "kind").One!.Value.Text}:{Field(thing, "id").One!.Value.Text}@{Field(thing, "distance").One!.Value.Number}")
                .ToList();

            // brazier_near hangs at [2, 5, 2.2]: within 1 of a point at its height, not of the floor below it.
            Assert.Contains("light:brazier_near@0", Near("""[[2, 5, 2.2], 1, { "kinds": ["light"] }]"""));
            Assert.DoesNotContain(Near("""[[2, 5, 0], 1, { "kinds": ["light"] }]"""), entry => entry.StartsWith("light:brazier_near", StringComparison.Ordinal));
            Assert.Contains("light:brazier_near@2.2", Near("""[[2, 5, 0], 3, { "kinds": ["light"] }]"""));

            // A light moved at runtime is found where it is now, and a runtime light is found at all.
            runner.State.Features.LightOverrides["pm:dungeon@brazier_near"] = new() { PosX = 60, PosY = 5, PosZ = 2.2 };
            runner.State.Features.LightOverrides["pm:dungeon@lantern"] = new() { Dynamic = true, PosX = 2, PosY = 5, PosZ = 1 };
            List<string> moved = Near("""[[2, 5, 1], 1.5, { "kinds": ["light"] }]""");
            Assert.DoesNotContain(moved, entry => entry.StartsWith("light:brazier_near", StringComparison.Ordinal));
            Assert.Contains("light:lantern@0", moved);
            Assert.Contains("light:brazier_near@0", Near("""[[60, 5, 2.2], 0.5, { "kinds": ["light"] }]"""));

            // The mapless area's place_mesh door comes from the continuous interaction owner.
            Assert.Contains(Near("""[[2, 5, 0], 100, { "kinds": ["door"] }]"""), entry => entry.StartsWith("door:portcullis@", StringComparison.Ordinal));

            // The closed portcullis is seen up to its own face, not hidden by its own slab; the solid barrier
            // between the far room and it still hides it.
            Assert.Contains(Near("""[[2, 5, 1.75], 6, { "kinds": ["door"], "in_sight": true }]"""), entry => entry.StartsWith("door:portcullis@", StringComparison.Ordinal));
            Assert.Contains(Near("""[[17, 5, 1.75], 15, { "kinds": ["door"] }]"""), entry => entry.StartsWith("door:portcullis@", StringComparison.Ordinal));
            Assert.DoesNotContain(Near("""[[17, 5, 1.75], 15, { "kinds": ["door"], "in_sight": true }]"""), entry => entry.StartsWith("door:portcullis@", StringComparison.Ordinal));
        });
    }

    [Fact]
    public void World_nearby_judges_each_door_interaction_point_by_its_own_position()
    {
        using TempModules scratch = new();
        string campDir = PlaceMesh3DTests.WriteIndoorDungeonFixture(scratch);
        string dungeonPath = Path.Combine(scratch.Root, "pm", "dungeon.json");
        File.WriteAllText(dungeonPath, File.ReadAllText(dungeonPath).Replace(
            "\"entries\": {",
            """
            "interactables": [
              { "id": "gate_near", "name": "Portcullis (west)", "kind": "door", "door": "portcullis", "pos": [5.2, 5, 1.5] },
              { "id": "gate_far", "name": "Portcullis (sanctum side)", "kind": "door", "door": "portcullis", "pos": [16, 5, 1.5] }
            ],
            "entries": {
            """,
            StringComparison.Ordinal));
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 23))
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };
            runner.Begin(DeterministicRandom.Shared);
            List<string> Near(string argsJson) => World(runner, "world.nearby", argsJson).RecordList!
                .Select(thing => $"{Field(thing, "name").One!.Value.Text}@{Field(thing, "distance").One!.Value.Number}/{Field(thing, "anchor_distance").One!.Value.Number}")
                .ToList();

            // Both points name the same door (default radius 0.5). The near one is in sight from the west room; the far one, behind
            // the closed portcullis and the barrier, is not, and doesn't decide the near one's sight.
            Assert.Equal(["Portcullis (west)@2.7/3.2", "Portcullis (sanctum side)@13.5/14"], Near("""[[2, 5, 1.5], 20, { "kinds": ["door"] }]"""));
            Assert.Equal(["Portcullis (west)@2.7/3.2"], Near("""[[2, 5, 1.5], 20, { "kinds": ["door"], "in_sight": true }]"""));
            Assert.Equal(["Portcullis (west)@2.7/3.2"], Near("""[[2, 5, 1.5], 4, { "kinds": ["door"], "in_sight": true }]"""));
        });
    }

    [Fact]
    public void A_data_effects_later_checks_see_keyed_modifiers_it_set_or_cleared()
    {
        using TempModules scratch = new();
        string campDir = CreateFixture(scratch, "");
        scratch.Write("wq-camp/steady.json", """
            [
              {
                "type": "event", "id": "steady", "kind": "effect",
                "operations": [
                  { "op": "check", "check": "wq-rules:sneak", "by": "self", "outcomes": { "success": [{ "op": "give_currency", "currency": "wq-rules:gold", "amount": "1" }] } },
                  { "op": "set_modifier", "source": "focus", "scope": "check", "target": "wq-rules:sneak", "value": 2 },
                  { "op": "check", "check": "wq-rules:sneak", "by": "self", "outcomes": { "success": [{ "op": "give_currency", "currency": "wq-rules:gold", "amount": "10" }] } },
                  { "op": "clear_modifier", "source": "focus" },
                  { "op": "check", "check": "wq-rules:sneak", "by": "self", "outcomes": { "success": [{ "op": "give_currency", "currency": "wq-rules:gold", "amount": "100" }] } }
                ]
              }
            ]
            """);
        (_, CampaignRunner runner) = Start(scratch, campDir);

        // Sneak rolls 10 against 12: it fails, passes with the +2 the effect just set, and fails again once it clears.
        Run(runner, "steady");
        Assert.Equal(10m, Gold(runner));
        Assert.Empty(runner.State.Party[0].KeyedModifiers);
    }

    [Fact]
    public void Experience_awards_keep_fractions_without_an_xp_modifier_even_beside_other_modifiers()
    {
        using TempModules scratch = new();
        string campDir = CreateFixture(scratch, """
            command("charm", () => { op({ op: "set_modifier", source: "charm", scope: "price", value: 0.5 }); });
            """);
        scratch.Write("wq-camp/bit.json", """
            [{ "type": "event", "id": "bit_xp", "kind": "experience", "text": "A little wiser.", "amount": "2.5", "each": true }]
            """);
        (_, CampaignRunner runner) = Start(scratch, campDir);
        runner.Execute("charm", DeterministicRandom.Shared);
        Run(runner, "bit_xp");
        Assert.Equal(2.5m, runner.State.Party[0].Experience);
    }
}
