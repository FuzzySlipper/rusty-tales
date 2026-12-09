using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core;
using RustyTales.Core.Definitions;
using RustyTales.Core.Generation;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;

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
        File.Copy(Path.Combine(Rules.RepositoryRoot, "modules", "ultima-vale", "tiles", "oakvale_tiles.png"), Path.Combine(modules.Root, "dungeon", "art", "tiles.png"));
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
    public void Gen_commands_run_bake_and_sample_the_first_party_generators()
    {
        string transcript = CliTranscript.Run(
            Rules.RepositoryRoot,
            ["gen", "run", "catacombs", "--module", "modules/sample-crypt", "--seed", "7", "--through", "halls", "--trace"],
            ["gen", "sample", "catacombs", "--module", "modules/sample-crypt", "--seeds", "1..12", "--check"],
            ["gen", "run", "wildwood", "--module", "modules/ultima-vale", "--seed", "3"],
            ["gen", "run", "wildwood", "--module", "modules/ultima-vale", "--seed", "3", "--param", "depth=2"]);

        Golden.Verify("gen-commands.txt", transcript);
    }

    [Fact]
    public void Baked_areas_match_their_recipes()
    {
        foreach ((string module, string area) in new[] { ("sample-crypt", "catacombs"), ("ultima-vale", "wildwood") })
        {
            string directory = Path.Combine(Rules.RepositoryRoot, "modules", module);
            using JsonDocument recipe = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "source", "gen", $"{area}.json")));
            ModuleSet set = ModuleLoader.Load(directory, [Path.Combine(Rules.RepositoryRoot, "modules")]);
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
}
