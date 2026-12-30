using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Cli;
using RustyTales.Core;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Generation;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Generation;
using RustyTales.Kernel.Grids;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

public sealed class GenerationTests
{
    private const string Terrain = """
        "terrain": { "rock": { "glyph": "#", "solid": true }, "floor": { "glyph": "." }, "moss": { "glyph": "m" } }
        """;

    private static (RuleSet Rules, Definition Generator) Load(TempModules modules, string directory, string layers, string extra = "", string emit = """{ "view": "first_person" }""")
    {
        if (!Directory.Exists(Path.Combine(modules.Root, "rules")))
        {
            Rules.WriteSmallRuleset(modules);
        }

        modules.Module("dungeon", "extension", requires: TempModules.Require("rules", "^0.1.0"), directory: directory);
        modules.Write($"{directory}/cave.json", $$"""
            {
              "type": "generator",
              "id": "cave",
              "size": [20, 14],
              {{Terrain}},
              "layers": [{{layers}}],
              {{extra}}
              "emit": {{emit}}
            }
            """);
        RuleSet rules = Rules.LoadValid(Path.Combine(modules.Root, directory));
        return (rules, rules.Find(DefinitionTypes.Generator, "cave", out _)!);
    }

    private const string Cave = """
        { "id": "walls", "step": "cellular", "solid": "rock", "open": "floor", "fill": 0.45, "passes": 4 },
        { "id": "damp", "step": "noise", "channel": "wet", "noise": { "kind": "fbm", "octaves": 3, "base": { "kind": "gradient", "scale": 5 } } },
        { "id": "moss", "step": "scatter", "chance": "if cell.is.floor and cell.value.wet > 0.5 then 0.3 else 0", "terrain": "moss" }
        """;

    private static GenResult Run(RuleSet rules, Definition generator, ulong seed, string instance = "main") =>
        GeneratorRunner.Run(rules, new GenRequest(generator, seed, instance), DeterministicRandom.Shared);

    [Fact]
    public void A_seed_and_instance_always_make_the_same_canvas()
    {
        using TempModules modules = new();
        (RuleSet rules, Definition generator) = Load(modules, "dungeon", Cave);

        GenCanvas first = Run(rules, generator, 42).Canvas;
        GenCanvas again = Run(rules, generator, 42).Canvas;
        GenCanvas other = Run(rules, generator, 42, "floor_2").Canvas;

        Assert.Equal(first.GlyphRows(), again.GlyphRows());
        Assert.Equal(first.ChannelRows("wet"), again.ChannelRows("wet"));
        Assert.NotEqual(first.GlyphRows(), other.GlyphRows());
        Assert.Contains(first.GlyphRows(), row => row.Contains('m'));
    }

    [Fact]
    public void Adding_a_layer_leaves_the_other_layers_draws_alone()
    {
        using TempModules modules = new();
        (RuleSet rules, Definition generator) = Load(modules, "before", Cave);
        (RuleSet moreRules, Definition more) = Load(modules, "after", """
            { "id": "flood", "step": "noise", "channel": "flood", "noise": { "kind": "value", "scale": 3 } },
            """ + Cave);

        GenCanvas canvas = Run(rules, generator, 9).Canvas;
        GenCanvas moreCanvas = Run(moreRules, more, 9).Canvas;

        Assert.Equal(canvas.GlyphRows(), moreCanvas.GlyphRows());
        Assert.Equal(canvas.ChannelRows("wet"), moreCanvas.ChannelRows("wet"));
    }

    [Fact]
    public void Noises_stay_between_zero_and_one_and_give_the_same_bits()
    {
        string[] noises =
        [
            """{ "kind": "value", "scale": 4 }""",
            """{ "kind": "gradient", "scale": 4 }""",
            """{ "kind": "cellular", "scale": 4 }""",
            """{ "kind": "cellular", "scale": 4, "metric": "manhattan", "output": "cell" }""",
            """{ "kind": "white" }""",
            """{ "kind": "fbm", "octaves": 5, "mode": "ridged", "base": { "kind": "gradient", "scale": 8 } }""",
            """{ "kind": "fbm", "octaves": 4, "mode": "billow", "base": { "kind": "value", "scale": 8 } }""",
            """{ "kind": "warp", "amount": 3, "base": { "kind": "gradient", "scale": 6 }, "by": { "kind": "value", "scale": 4 } }""",
        ];
        foreach (string json in noises)
        {
            INoise noise = Noises.Create(JsonDocument.Parse(json).RootElement, new GenRandom(DeterministicRandom.Shared, 5, "test"));
            long lowest = long.MaxValue;
            long highest = long.MinValue;
            for (int y = -20; y < 60; y++)
            {
                for (int x = -20; x < 60; x++)
                {
                    long sample = noise.Sample(Fixed.FromInt(x) + Fixed.Half, Fixed.FromInt(y) + Fixed.Half);
                    lowest = Math.Min(lowest, sample);
                    highest = Math.Max(highest, sample);
                }
            }

            Assert.InRange(lowest, 0, Fixed.One);
            Assert.InRange(highest, 0, Fixed.One);
            Assert.True(highest - lowest > Fixed.One / 4, $"{json} barely varies ({lowest}..{highest}).");
        }

        // Fixed point: these exact bits on every host.
        INoise gradient = Noises.Create(JsonDocument.Parse("""{ "kind": "fbm", "base": { "kind": "gradient", "scale": 6 } }""").RootElement, new GenRandom(DeterministicRandom.Shared, 5, "test"));
        Assert.Equal(GradientBits, gradient.Sample(Fixed.From(3.5m), Fixed.From(7.5m)));
    }

    private const long GradientBits = 38337;

    [Fact]
    public void First_person_output_walls_off_rock_and_keeps_doors_and_entries()
    {
        using TempModules modules = new();
        modules.Write("dungeon/hall.json", """
            { "type": "fragment", "id": "hall", "rows": ["..", ".E"], "legend": { ".": "floor", "E": "floor" }, "features": { "E": "entry" } }
            """);
        modules.Write("dungeon/pray.json", """{ "type": "event", "id": "pray", "kind": "text", "text": "You kneel." }""");
        modules.Write("dungeon/shrine.json", """
            { "type": "fragment", "id": "shrine", "rows": ["S"], "legend": { "S": "floor" }, "features": { "S": "shrine" } }
            """);
        (RuleSet rules, Definition generator) = Load(
            modules,
            "dungeon",
            """
            { "id": "hall", "step": "stamp", "fragments": [{ "fragment": "hall" }], "at": [1, 1] },
            { "id": "shrine", "step": "stamp", "fragments": [{ "fragment": "shrine" }], "at": [4, 2] },
            { "id": "join", "step": "connect", "terrain": "floor", "doors": 1 }
            """,
            emit: """
            { "view": "first_person", "area": { "name": "Shrine" }, "entries": { "start": "entry" }, "cells": { "shrine": { "event": "pray" } } }
            """);

        JsonObject area = GenEmitter.Area(generator, Run(rules, generator, 1).Canvas);

        Assert.Equal("Shrine", (string?)area["name"]);
        Assert.Equal(
            [
                "+--+--+--+--+--+--+--+--+--+--+--+--+--+--+--+--+--+--+--+--+",
                "|                                                           |",
                "+  +--+--+  +  +  +  +  +  +  +  +  +  +  +  +  +  +  +  +  +",
                "|  |     |                                                  |",
                "+  +  +  +--+--+  +  +  +  +  +  +  +  +  +  +  +  +  +  +  +",
                "|  |     D  D  |                                            |",
                "+  +--+--+--+--+  +  +  +  +  +  +  +  +  +  +  +  +  +  +  +",
            ],
            area["map"]!.AsArray().Select(row => (string)row!).Take(7));
        Assert.Equal("""[{"at":[4,2],"event":"pray"}]""", area["cells"]!.ToJsonString());
        Assert.Equal("""{"start":{"at":[2,2],"facing":"north"}}""", area["entries"]!.ToJsonString());
    }

    [Fact]
    public void Overhead_output_draws_terrain_on_a_ground_layer()
    {
        using TempModules modules = new();
        Directory.CreateDirectory(Path.Combine(modules.Root, "dungeon", "art"));
        File.Copy(Path.Combine(Rules.FixturesRoot, "test-terrain", "tiles", "oakvale_tiles.png"), Path.Combine(modules.Root, "dungeon", "art", "tiles.png"));
        modules.Write("dungeon/tiles.json", """
            [
              { "type": "asset", "id": "sheet", "media": "sheet", "file": "art/tiles.png", "frame_size": [16, 16] },
              { "type": "tileset", "id": "tiles", "name": "Tiles", "sheet": "sheet", "tiles": {
                  "g": { "name": "Grass", "tile": 0 },
                  "T": { "name": "Tree", "tile": 11, "passable": false },
                  "o": { "name": "Floor", "tile": 4 } } }
            ]
            """);
        (RuleSet rules, Definition generator) = Load(
            modules,
            "dungeon",
            """
            { "id": "meadow", "step": "fill", "terrain": "moss" },
            { "id": "trees", "step": "fill", "terrain": "rock", "where": "cell.border == 0" },
            { "id": "path", "step": "fill", "terrain": "floor", "where": "cell.y == 5 and cell.border > 0" }
            """,
            emit: """{ "view": "overhead", "tileset": "tiles", "ground": "g", "tiles": { "rock": "T", "floor": "o", "moss": "g" } }""");

        JsonObject area = GenEmitter.Area(generator, Run(rules, generator, 1).Canvas);
        JsonArray layers = area["tilemap"]!["layers"]!.AsArray();

        Assert.Equal(2, layers.Count);
        Assert.All(layers[0]!.AsArray(), row => Assert.Equal(new string('g', 20), (string?)row));
        Assert.Equal(new string('T', 20), (string?)layers[1]![0]);
        Assert.Equal("T" + new string(' ', 18) + "T", (string?)layers[1]![1]);
        Assert.Equal("T" + new string('o', 18) + "T", (string?)layers[1]![5]);
    }

    [Fact]
    public void Running_out_of_attempts_names_the_check_seed_and_instance()
    {
        using TempModules modules = new();
        (RuleSet rules, Definition generator) = Load(
            modules,
            "dungeon",
            Cave,
            extra: """ "attempts": 3, "require": [{ "holds": "gen.cells.floor > 1000", "message": "Not enough floor." }], """);

        RuleFailure failure = Assert.Throws<RuleFailure>(() => Run(rules, generator, 4, "deep"));

        Assert.Equal("gen.require", failure.Diagnostic.Rule);
        Assert.Contains("seed 4, instance 'deep', in 3 attempts", failure.Diagnostic.Message);
        Assert.Contains("Not enough floor.", failure.Diagnostic.Message);
        Assert.Equal("$.require", failure.Diagnostic.JsonPath);
    }

    [Fact]
    public void Loading_checks_terrains_channels_fragments_and_where_generators_live()
    {
        using TempModules modules = new();
        modules.Module("rules", "ruleset");
        modules.Write("rules/stray.json", """
            { "type": "generator", "id": "stray", "size": [4, 4], "terrain": { "rock": { "glyph": "#" } }, "layers": [], "emit": { "view": "first_person" } }
            """);
        modules.Module("dungeon", "extension", requires: TempModules.Require("rules", "^0.1.0"));
        modules.Write("dungeon/bad_fragment.json", """
            { "type": "fragment", "id": "bad_fragment", "rows": ["#x", "#"], "legend": { "#": "lava" } }
            """);
        modules.Write("dungeon/cave.json", $$"""
            {
              "type": "generator",
              "id": "cave",
              "size": [10, 10],
              {{Terrain}},
              "layers": [
                { "id": "walls", "step": "cellular", "solid": "floor", "open": "floor" },
                { "id": "walls", "step": "fill", "terrain": "lava", "where": "cell.value.heat > 0.5" },
                { "id": "vault", "step": "stamp", "fragments": [{ "fragment": "bad_fragment" }] }
              ],
              "emit": { "view": "first_person", "door": "d" }
            }
            """);

        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "dungeon"), []);
        List<string> found = set.Diagnostics.Select(diagnostic => $"{diagnostic.Rule} {diagnostic.JsonPath}").ToList();

        Assert.Contains("generator.module $", found);
        Assert.Contains("generator.terrain $.layers[0].solid", found);
        Assert.Contains("generator.layer $.layers[1].id", found);
        Assert.Contains("generator.terrain $.layers[1].terrain", found);
        Assert.Contains("fragment.rows $.rows[1]", found);
        Assert.Contains("fragment.legend $.legend", found);
        Assert.Contains("generator.stamp $.layers[2].fragments[0].fragment", found);
        Assert.Contains("generator.emit $.emit.door", found);
        ModuleDiagnostic channel = Assert.Single(set.Diagnostics, diagnostic => diagnostic.JsonPath == "$.layers[1].where");
        Assert.Contains("heat", channel.Message);
    }

    [Fact]
    public void Running_onto_an_authored_area_keeps_its_hand_made_cells_and_edges()
    {
        using TempModules modules = new();
        (RuleSet rules, Definition generator) = Load(modules, "dungeon", """
            { "id": "flood", "step": "fill", "terrain": "moss", "where": "cell.locked" },
            { "id": "rooms", "step": "rooms", "count": 4, "width": [2, 3], "height": [2, 3], "terrain": "floor", "feature": "room" },
            { "id": "halls", "step": "connect", "terrain": "floor" },
            { "id": "chest", "step": "place", "feature": "chest", "where": "cell.locked and cell.is.floor" }
            """);

        // A hand-made gate room in the top-left corner: 3 by 2 cells with a secret door inside,
        // an entry and a cell event; the rest of the 20 by 14 map is blank.
        HashSet<(int X, int Y)> room = [(0, 0), (1, 0), (2, 0), (0, 1), (1, 1), (2, 1)];
        List<string> map = [];
        for (int y = 0; y <= 14; y++)
        {
            System.Text.StringBuilder edges = new("+");
            for (int x = 0; x < 20; x++)
            {
                edges.Append(y is 0 or 14 || room.Contains((x, y - 1)) != room.Contains((x, y)) ? "--" : "  ").Append('+');
            }

            map.Add(edges.ToString());
            if (y == 14)
            {
                break;
            }

            System.Text.StringBuilder cells = new();
            for (int x = 0; x <= 20; x++)
            {
                cells.Append(x is 0 or 20 || room.Contains((x - 1, y)) != room.Contains((x, y)) ? "|" : (y, x) == (0, 1) ? "S" : " ");
                if (x < 20)
                {
                    cells.Append("  ");
                }
            }

            map.Add(cells.ToString());
        }

        JsonObject authored = new()
        {
            ["type"] = "area",
            ["id"] = "gate",
            ["name"] = "Gate",
            ["map"] = new JsonArray(map.Select(row => (JsonNode)row).ToArray()),
            ["cells"] = new JsonArray(new JsonObject { ["at"] = new JsonArray(2, 1), ["event"] = "pray" }),
            ["entries"] = new JsonObject { ["in"] = new JsonObject { ["at"] = new JsonArray(0, 0), ["facing"] = "east" } },
        };
        Assert.True(map.All(row => row.Length == 61), string.Join("\n", map));

        GenCanvas onto = GenOnto.Read(generator, JsonDocument.Parse(authored.ToJsonString()).RootElement);
        Assert.True(onto.IsLocked(0, 0) && onto.IsLocked(2, 1));
        Assert.False(onto.IsLocked(5, 5));
        Assert.Equal(6, Enumerable.Range(0, 20).Sum(x => Enumerable.Range(0, 14).Count(y => onto.IsLocked(x, y))));

        GenResult result = GeneratorRunner.Run(rules, new GenRequest(generator, 9, Onto: onto), DeterministicRandom.Shared);
        GenCanvas canvas = result.Canvas;
        // The fill can't paint moss over hand-made floor, and a chest lands on it, but not on its event cell.
        Assert.All(new[] { (0, 0), (1, 0), (2, 0), (0, 1), (1, 1), (2, 1) }, cell => Assert.Equal("floor", canvas.TerrainAt(cell.Item1, cell.Item2).Name));
        GenFeature chest = Assert.Single(canvas.Features, feature => feature.Kind == "chest");
        Assert.True(canvas.IsLocked(chest.X, chest.Y));
        Assert.NotEqual((2, 1), (chest.X, chest.Y));
        Assert.True(canvas.CountFeatures("room") >= 1);

        JsonObject area = GenOnto.Emit(generator, canvas, authored);
        List<string> rows = area["map"]!.AsArray().Select(row => row!.GetValue<string>()).ToList();
        Assert.Equal("+--+--+--+", rows[0][..10]);
        Assert.Equal("|  S     |", rows[1][..10]);
        Assert.Equal("pray", area["cells"]!.AsArray().Single(cell => cell!["at"]![0]!.GetValue<int>() == 2 && cell["at"]![1]!.GetValue<int>() == 1)!["event"]!.GetValue<string>());
        Assert.Equal("Gate", area["name"]!.GetValue<string>());
        Assert.Equal("gate", area["id"]!.GetValue<string>());
        Assert.Equal(0, area["entries"]!["in"]!["at"]![0]!.GetValue<int>());

        // Every generated room and hall reaches the gate room through an opening the halls made.
        AreaMap made = AreaMap.Parse(rows, [])!;
        HashSet<GridCell> reached = GridSearch.FloodFill(made, new GridCell(0, 1));
        Assert.All(canvas.Features.Where(feature => feature.Kind == "room"), chamber =>
            Assert.True(reached.Contains(new GridCell(chamber.X, chamber.Y)), $"the room at ({chamber.X}, {chamber.Y}) is cut off"));
    }

    private static readonly string[] TileExample = ["##..##", "#.mm.#", "#.mm.#", "##..##"];

    private static string Colours(int tries) => $$"""
        { "id": "edge", "step": "fill", "terrain": "rock", "where": "cell.border == 0" },
        { "id": "tiles", "step": "wfc", "neighbours": { "rock": ["floor", "moss"], "floor": ["moss"] }, "where": "cell.border >= 1", "tries": {{tries}} }
        """;

    /// <summary>Every two glyphs side by side (Across) or one above the other in the rows.</summary>
    private static HashSet<(char First, char Second, bool Across)> Pairs(IReadOnlyList<string> rows)
    {
        HashSet<(char, char, bool)> pairs = [];
        for (int y = 0; y < rows.Count; y++)
        {
            for (int x = 0; x < rows[y].Length; x++)
            {
                if (x + 1 < rows[y].Length)
                {
                    pairs.Add((rows[y][x], rows[y][x + 1], true));
                }

                if (y + 1 < rows.Count)
                {
                    pairs.Add((rows[y][x], rows[y + 1][x], false));
                }
            }
        }

        return pairs;
    }

    [Fact]
    public void Wfc_places_only_pairs_its_example_shows_and_a_seed_always_places_the_same_tiles()
    {
        using TempModules modules = new();
        (RuleSet rules, Definition generator) = Load(modules, "dungeon", $$"""
            { "id": "tiles", "step": "wfc", "example": {{JsonSerializer.Serialize(TileExample)}}, "weights": { "moss": "if cell.x < 10 then 4 else 0" } }
            """);

        GenCanvas canvas = Run(rules, generator, 5).Canvas;
        List<string> rows = canvas.GlyphRows();

        Assert.Equal(rows, Run(rules, generator, 5).Canvas.GlyphRows());
        Assert.NotEqual(rows, Run(rules, generator, 5, "floor_2").Canvas.GlyphRows());
        HashSet<(char, char, bool)> shown = Pairs(TileExample);
        Assert.DoesNotContain(Pairs(rows), pair => !shown.Contains(pair));
        Assert.Contains(rows, row => row[..10].Contains('m'));
        Assert.DoesNotContain(rows, row => row[10..].Contains('m'));
        JsonObject area = GenEmitter.Area(generator, canvas);
        Assert.Equal(canvas.Height * 2 + 1, area["map"]!.AsArray().Count);
    }

    [Fact]
    public void Wfc_fits_around_kept_and_locked_cells_and_starts_again_after_a_contradiction()
    {
        using TempModules modules = new();
        (RuleSet once, Definition oneTry) = Load(modules, "once", Colours(1));
        (RuleSet ten, Definition tenTries) = Load(modules, "ten", Colours(10));
        (RuleSet twenty, Definition twentyTries) = Load(modules, "twenty", Colours(20));

        // The first seed whose first try runs into a cell with no colour left.
        ulong seed = Enumerable.Range(1, 100).Select(n => (ulong)n).First(n =>
        {
            try
            {
                Run(once, oneTry, n);
                return false;
            }
            catch (RuleFailure)
            {
                return true;
            }
        });
        RuleFailure failure = Assert.Throws<RuleFailure>(() => Run(once, oneTry, seed));
        Assert.Equal("gen.layer", failure.Diagnostic.Rule);
        Assert.Equal("$.layers[1]", failure.Diagnostic.JsonPath);
        Assert.Contains($"seed {seed}, instance 'main'", failure.Diagnostic.Message);
        Assert.Contains("Layer 'tiles' hit a contradiction in each of its 1 try;", failure.Diagnostic.Message);

        // Tries are keyed: allowing more of them changes nothing once one succeeds.
        List<string> rows = Run(ten, tenTries, seed).Canvas.GlyphRows();
        Assert.Equal(rows, Run(twenty, twentyTries, seed).Canvas.GlyphRows());
        Assert.Equal(new string('#', 20), rows[0]);
        for (int y = 1; y < 13; y++)
        {
            for (int x = 1; x < 19; x++)
            {
                Assert.NotEqual(rows[y][x], rows[y][x + 1]);
                Assert.NotEqual(rows[y][x], rows[y + 1][x]);
            }
        }

        // A locked moss cell stays, and nothing beside it is moss.
        GenCanvas onto = new(20, 14, GeneratorRunner.Terrains(tenTries));
        onto.SetTerrain(6, 6, onto.Terrains[2]);
        onto.Lock(6, 6);
        List<string> locked = GeneratorRunner.Run(ten, new GenRequest(tenTries, seed, Onto: onto), DeterministicRandom.Shared).Canvas.GlyphRows();
        Assert.Equal('m', locked[6][6]);
        Assert.All(new[] { locked[5][6], locked[7][6], locked[6][5], locked[6][7] }, glyph => Assert.NotEqual('m', glyph));
    }

    [Fact]
    public void Wfc_says_where_kept_cells_leave_no_tile_and_load_checks_its_rules()
    {
        using TempModules modules = new();
        (RuleSet rules, Definition generator) = Load(modules, "dungeon", """
            { "id": "edge", "step": "fill", "terrain": "moss", "where": "cell.x == 0" },
            { "id": "tiles", "step": "wfc", "neighbours": { "moss": ["floor"], "rock": ["rock"], "floor": ["floor"] }, "where": "cell.x == 1", "tries": 50 }
            """);

        RuleFailure failure = Assert.Throws<RuleFailure>(() => Run(rules, generator, 3));
        Assert.Equal("gen.layer", failure.Diagnostic.Rule);
        Assert.Contains("Layer 'tiles' can't fill (1, 0) (beside the rock to the east and the moss to the west): no tile its rules and weights allow fits there, before any draw", failure.Diagnostic.Message);

        modules.Write("dungeon/cave.json", $$"""
            {
              "type": "generator",
              "id": "cave",
              "size": [10, 10],
              {{Terrain}},
              "layers": [
                { "id": "nothing", "step": "wfc" },
                { "id": "ragged", "step": "wfc", "example": ["#.", "#x."], "weights": { "lava": 1, "moss": 2 }, "tries": 0 },
                { "id": "declared", "step": "wfc", "neighbours": { "lava": ["floor"] }, "weights": { "floor": "cell.value.heat" } }
              ],
              "emit": { "view": "first_person" }
            }
            """);
        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "dungeon"), []);
        List<string> found = set.Diagnostics.Select(diagnostic => $"{diagnostic.Rule} {diagnostic.JsonPath}").ToList();

        Assert.Contains("generator.wfc $.layers[0]", found);
        Assert.Contains("generator.wfc $.layers[1].example[1]", found);
        Assert.Contains(set.Diagnostics, diagnostic => diagnostic.JsonPath == "$.layers[1].example[1]" && diagnostic.Message.Contains("Glyph 'x'"));
        Assert.Contains("generator.wfc $.layers[1].weights.lava", found);
        Assert.Contains("generator.wfc $.layers[1].weights.moss", found);
        Assert.Contains("generator.layer $.layers[1].tries", found);
        Assert.Contains("generator.terrain $.layers[2].neighbours.lava", found);
        Assert.Contains(set.Diagnostics, diagnostic => diagnostic.JsonPath == "$.layers[2].weights.floor" && diagnostic.Message.Contains("heat"));
    }

    [OptionalSiblingRepoFact("tales-shorts", "modules/ultima-vale/module.json")]
    public void Gen_commands_run_bake_and_sample_the_first_party_generators()
    {
        string transcript = CliTranscript.Run(
            Rules.TalesShortsRoot,
            ["gen", "run", "catacombs", "--module", "modules/sample-crypt", "--seed", "7", "--through", "halls", "--trace"],
            ["gen", "sample", "catacombs", "--module", "modules/sample-crypt", "--seeds", "1..12", "--check"],
            ["gen", "run", "wildwood", "--module", "modules/ultima-vale", "--seed", "3"],
            ["gen", "run", "wildwood", "--module", "modules/ultima-vale", "--seed", "3", "--param", "depth=2"],
            ["gen", "run", "brookside", "--module", "modules/ultima-vale", "--seed", "1", "--through", "meadow"]);

        Golden.VerifyAt(Path.Combine(Rules.TalesShortsRoot, "golden", "gen-commands.txt"), transcript);
    }

    [OptionalSiblingRepoFact("tales-shorts", "modules/ultima-vale/module.json")]
    public void Baked_areas_match_their_recipes()
    {
        foreach ((string module, string area) in new[] { ("sample-crypt", "catacombs"), ("ultima-vale", "wildwood"), ("ultima-vale", "brookside") })
        {
            string directory = Path.Combine(Rules.TalesShortsModulesRoot, module);
            using JsonDocument recipe = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "source", "gen", $"{area}.json")));
            ModuleSet set = ModuleLoader.Load(directory, [Rules.TalesShortsModulesRoot]);
            Assert.Empty(set.Diagnostics);
            Definition generator = set.Rules!.Find(DefinitionTypes.Generator, recipe.RootElement.GetProperty("generator").GetString()!, out _)!;
            Dictionary<string, decimal> parameters = recipe.RootElement.GetProperty("params").EnumerateObject().ToDictionary(entry => entry.Name, entry => entry.Value.GetDecimal());
            GenResult result = GeneratorRunner.Run(
                set.Rules,
                new GenRequest(generator, recipe.RootElement.GetProperty("seed").GetUInt64(), recipe.RootElement.GetProperty("instance").GetString()!, parameters),
                DeterministicRandom.Shared);

            string baked = File.ReadAllText(Path.Combine(directory, recipe.RootElement.GetProperty("out").GetString()!));
            Assert.Equal(baked, GenEmitter.FileText(GenEmitter.Area(generator, result.Canvas)));
        }
    }

    [Fact]
    public void Lock_aware_reachability_and_los_sightline_predicates_work_across_seeds()
    {
        // Schema documents the new require options and cell.* predicates.
        using (StringWriter genSchema = new())
        {
            Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "generator"], genSchema, Rules.RepositoryRoot));
            Assert.Contains("avoid_locked_doors (optional)", genSchema.ToString(), StringComparison.Ordinal);
            Assert.Contains("through_doors (optional)", genSchema.ToString(), StringComparison.Ordinal);
        }

        using (StringWriter stepsSchema = new())
        {
            Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "gen-steps"], stepsSchema, Rules.RepositoryRoot));
            Assert.Contains("cell.sightline", stepsSchema.ToString(), StringComparison.Ordinal);
            Assert.Contains("cell.los.<feature>", stepsSchema.ToString(), StringComparison.Ordinal);
        }

        // Direct canvas LOS and cardinal sightline geometry checks (walls, doors, and region walls).
        GenTerrain rock = new("rock", '#', true, 0);
        GenTerrain floor = new("floor", '.', false, 1);
        GenCanvas probe = new(7, 3, [rock, floor]) { RegionWalls = true };
        for (int x = 0; x < 7; x++)
        {
            probe.SetTerrain(x, 1, floor);
            probe.SetRegion(x, 1, x < 5 ? 1 : 2);
        }

        probe.AddFeature("entry", 0, 1);
        // Open 5-cell corridor [0..4, 1]; unmarked region boundary between [4,1] (reg 1) and [5,1] (reg 2) acts as a wall.
        Assert.Equal(4, probe.Sightline(0, 1));
        Assert.Equal(2, probe.Sightline(2, 1));
        Assert.True(probe.HasLineOfSightTo("entry", 4, 1));
        Assert.False(probe.HasLineOfSightTo("entry", 5, 1));

        // Marking a door between [2,1] and [3,1] blocks sight and shortens sightline to 2.
        probe.MarkEdge(2, 1, 3, 1, GenEdge.Door);
        Assert.Equal(2, probe.Sightline(0, 1));
        Assert.True(probe.HasLineOfSightTo("entry", 2, 1));
        Assert.False(probe.HasLineOfSightTo("entry", 3, 1));

        // Lock-and-key + ranged-encounter generator: 20 seeds via `tales gen sample --seeds 1..20 --check`.
        using TempModules modules = new();
        modules.Module("garrison-rules", "ruleset");
        modules.Write("garrison-rules/defs.json", """
            [
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "item", "id": "brass_key", "name": "Brass Key", "kind": "gear", "cost": 1, "currency": "gold", "weight": 0.1 }
            ]
            """);
        modules.Module("garrison-art", "assets");
        string modDir = modules.Manifest("garrison", $$"""
            {
              "format": 1,
              "id": "garrison",
              "kind": "extension",
              "version": "0.1.0",
              "title": "Garrison",
              "requires": [{{TempModules.Require("garrison-rules", "*")}}, {{TempModules.Require("garrison-art", "*")}}],
              "provenance": "Test fixture."
            }
            """);
        modules.Write("garrison/garrison.json", $$"""
            {
              "type": "generator",
              "id": "garrison",
              "size": [22, 16],
              {{Terrain}},
              "attempts": 40,
              "layers": [
                { "id": "rooms", "step": "rooms", "count": 6, "width": [3, 5], "height": [3, 5], "terrain": "floor", "feature": "room" },
                { "id": "halls", "step": "connect", "terrain": "floor", "loops": 0.2, "doors": 0.35, "door_fields": { "locked": true, "key": "garrison-rules:brass_key" } },
                { "id": "entry", "step": "place", "feature": "entry" },
                { "id": "exit", "step": "place", "feature": "exit", "pick": "best", "weight": "cell.distance.entry" },
                { "id": "key", "step": "place", "feature": "key", "where": "cell.distance.entry >= 2" },
                { "id": "ranged_foe", "step": "place", "feature": "ranged_foe", "count": 3, "spacing": 3, "where": "cell.los.entry == 0 and cell.sightline >= 2", "weight": "cell.sightline" }
              ],
              "require": [
                { "connected": ["entry", "exit"] },
                { "connected": ["entry", "key"], "avoid_locked_doors": true, "message": "key must lie on the entry side of locked doors" }
              ],
              "emit": {
                "view": "first_person",
                "entries": { "in": "entry" }
              }
            }
            """);

        using (StringWriter sampleOut = new())
        {
            int code = TalesCli.Run(["gen", "sample", "garrison", "--module", modDir, "--modules", modules.Root, "--seeds", "1..20", "--check"], sampleOut, modules.Root);
            Assert.True(code == TalesCli.Ok, sampleOut.ToString());
        }

        // Verify every single seed 1..20 directly: key reachable without locked doors, zero foes in entry LOS, sightline >= 2.
        ModuleSet loaded = ModuleLoader.Load(modDir, [modules.Root]);
        Assert.Empty(loaded.Diagnostics);
        Definition generator = loaded.Rules!.Find(DefinitionTypes.Generator, "garrison", out _)!;
        for (ulong seed = 1; seed <= 20; seed++)
        {
            GenResult result = GeneratorRunner.Run(loaded.Rules, new GenRequest(generator, seed), DeterministicRandom.Shared);
            GenCanvas canvas = result.Canvas;
            GenFeature entry = canvas.Features.Single(f => f.Kind == "entry");
            GenFeature key = canvas.Features.Single(f => f.Kind == "key");
            List<GenFeature> foes = canvas.Features.Where(f => f.Kind == "ranged_foe").ToList();
            Assert.Equal(3, foes.Count);
            foreach (GenFeature foe in foes)
            {
                Assert.False(canvas.HasLineOfSightTo("entry", foe.X, foe.Y), $"Seed {seed}: ranged_foe at ({foe.X},{foe.Y}) is in LOS of entry ({entry.X},{entry.Y}).");
                Assert.True(canvas.Sightline(foe.X, foe.Y) >= 2, $"Seed {seed}: ranged_foe sightline < 2.");
            }

            // BFS without crossing locked doors must reach key from entry.
            HashSet<(int, int)> seen = [(entry.X, entry.Y)];
            Queue<(int X, int Y)> queue = new([(entry.X, entry.Y)]);
            while (queue.Count > 0)
            {
                (int cx, int cy) = queue.Dequeue();
                foreach ((int nx, int ny) in canvas.Orthogonal(cx, cy))
                {
                    if (!canvas.Passable(nx, ny) || seen.Contains((nx, ny)))
                    {
                        continue;
                    }

                    GenEdge? edge = canvas.EdgeBetween(cx, cy, nx, ny);
                    if (edge == GenEdge.Wall || (edge is null && canvas.RegionAt(cx, cy) != canvas.RegionAt(nx, ny)))
                    {
                        continue;
                    }

                    if (edge == GenEdge.Door && canvas.EdgeFieldsBetween(cx, cy, nx, ny) is not null)
                    {
                        continue;
                    }

                    seen.Add((nx, ny));
                    queue.Enqueue((nx, ny));
                }
            }

            Assert.Contains((key.X, key.Y), seen);
        }

        // Impossible lock check (every door locked, key behind it) fails cleanly with a clear diagnostic,
        // and through_doors: false also rejects crossing an unlocked door.
        modules.Write("garrison/blocked.json", $$"""
            {
              "type": "generator",
              "id": "blocked",
              "size": [12, 7],
              {{Terrain}},
              "attempts": 2,
              "layers": [
                { "id": "r1", "step": "fill", "terrain": "floor", "where": "cell.x >= 1 and cell.x <= 3 and cell.y >= 1 and cell.y <= 5" },
                { "id": "r2", "step": "fill", "terrain": "floor", "where": "cell.x >= 8 and cell.x <= 10 and cell.y >= 1 and cell.y <= 5" },
                { "id": "regs", "step": "regions" },
                { "id": "conn", "step": "connect", "terrain": "floor", "doors": 1, "door_fields": { "locked": true, "key": "garrison-rules:brass_key" } },
                { "id": "entry", "step": "place", "feature": "entry", "where": "cell.x == 2 and cell.y == 3" },
                { "id": "key", "step": "place", "feature": "key", "where": "cell.x == 9 and cell.y == 3" }
              ],
              "require": [
                { "connected": ["entry", "key"], "avoid_locked_doors": true }
              ],
              "emit": { "view": "first_person" }
            }
            """);
        modules.Write("garrison/no_doors.json", $$"""
            {
              "type": "generator",
              "id": "no_doors",
              "size": [12, 7],
              {{Terrain}},
              "attempts": 2,
              "layers": [
                { "id": "r1", "step": "fill", "terrain": "floor", "where": "cell.x >= 1 and cell.x <= 3 and cell.y >= 1 and cell.y <= 5" },
                { "id": "r2", "step": "fill", "terrain": "floor", "where": "cell.x >= 8 and cell.x <= 10 and cell.y >= 1 and cell.y <= 5" },
                { "id": "regs", "step": "regions" },
                { "id": "conn", "step": "connect", "terrain": "floor", "doors": 1 },
                { "id": "entry", "step": "place", "feature": "entry", "where": "cell.x == 2 and cell.y == 3" },
                { "id": "key", "step": "place", "feature": "key", "where": "cell.x == 9 and cell.y == 3" }
              ],
              "require": [
                { "connected": ["entry", "key"], "through_doors": false }
              ],
              "emit": { "view": "first_person" }
            }
            """);
        modules.Write("garrison/unlocked_ok.json", $$"""
            {
              "type": "generator",
              "id": "unlocked_ok",
              "size": [12, 7],
              {{Terrain}},
              "attempts": 2,
              "layers": [
                { "id": "r1", "step": "fill", "terrain": "floor", "where": "cell.x >= 1 and cell.x <= 3 and cell.y >= 1 and cell.y <= 5" },
                { "id": "r2", "step": "fill", "terrain": "floor", "where": "cell.x >= 8 and cell.x <= 10 and cell.y >= 1 and cell.y <= 5" },
                { "id": "regs", "step": "regions" },
                { "id": "conn", "step": "connect", "terrain": "floor", "doors": 1 },
                { "id": "entry", "step": "place", "feature": "entry", "where": "cell.x == 2 and cell.y == 3" },
                { "id": "key", "step": "place", "feature": "key", "where": "cell.x == 9 and cell.y == 3" }
              ],
              "require": [
                { "connected": ["entry", "key"], "avoid_locked_doors": true }
              ],
              "emit": { "view": "first_person" }
            }
            """);
        ModuleSet checkedSet = ModuleLoader.Load(modDir, [modules.Root]);
        Assert.Empty(checkedSet.Diagnostics);
        RuleFailure blockedFail = Assert.Throws<RuleFailure>(() =>
            GeneratorRunner.Run(checkedSet.Rules!, new GenRequest(checkedSet.Rules!.Find(DefinitionTypes.Generator, "blocked", out _)!, 1), DeterministicRandom.Shared));
        Assert.Contains("without crossing a locked door", blockedFail.Diagnostic.Message, StringComparison.Ordinal);

        RuleFailure doorFail = Assert.Throws<RuleFailure>(() =>
            GeneratorRunner.Run(checkedSet.Rules!, new GenRequest(checkedSet.Rules!.Find(DefinitionTypes.Generator, "no_doors", out _)!, 1), DeterministicRandom.Shared));
        Assert.Contains("without crossing a door", doorFail.Diagnostic.Message, StringComparison.Ordinal);

        // Unlocked door passes avoid_locked_doors: true.
        GenResult ok = GeneratorRunner.Run(checkedSet.Rules!, new GenRequest(checkedSet.Rules!.Find(DefinitionTypes.Generator, "unlocked_ok", out _)!, 1), DeterministicRandom.Shared);
        Assert.NotNull(ok.Canvas);

        // Validation rejects avoid_locked_doors / through_doors on a holds check.
        modules.Write("garrison/bad_require.json", $$"""
            {
              "type": "generator",
              "id": "bad_require",
              "size": [8, 8],
              {{Terrain}},
              "layers": [{ "id": "open", "step": "fill", "terrain": "floor" }],
              "require": [{ "holds": "gen.width > 0", "avoid_locked_doors": true }],
              "emit": { "view": "first_person" }
            }
            """);
        ModuleSet invalid = ModuleLoader.Load(modDir, [modules.Root]);
        Assert.Contains(invalid.Diagnostics, d => d.Rule == "generator.require" && d.Message.Contains("apply only to a \"connected\" check", StringComparison.Ordinal));
    }
}
