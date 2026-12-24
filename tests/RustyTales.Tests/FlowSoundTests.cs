using System.Numerics;
using System.Text;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Flows;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Game.Presentation;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation.Scene;
using RustyTales.Sdk;

namespace RustyTales.Tests;

/// <summary>What smoke, water and fire sound like (#12483): a mill with a boiler, a wheel pit and a dry loft.</summary>
public sealed class FlowSoundTests
{
    private const string Pit = "mill:pit";

    private const string Flows = """
        { "smoke": { "sources": [{ "id": "boiler", "pos": [2.5, 0.5, 0.5], "heat": 20, "sound": { "sound": "roar", "volume": 0.6, "range": 12, "rolloff": "linear_db" } }] },
          "water": { "fall_sound": { "sound": "roar" }, "wade": "splash" },
          "fire": { "sound": { "sound": "roar", "volume": 1.2 } },
          "wading": { "from": 0.1 } }
        """;

    private const string Script = """
        command("shut-boiler", () => { op({ op: "set_smoke", id: "boiler", on: false }); });
        command("light-boiler", () => { op({ op: "set_smoke", id: "boiler", seconds: 60 }); });
        command("light-jet", () => { op({ op: "set_fire", id: "jet", pos: [4.5, 0.5, 0.5], sound: { sound: "mill:roar", pitch: 1.5, acoustics: "dry" } }); });
        command("to-loft", () => { op({ op: "apply", do: { op: "teleport_party", area: "mill:loft", at: [0, 0], facing: "east" } }); });
        """;

    private static string Write(TempModules scratch, string flows = Flows)
    {
        string dir = scratch.Manifest("mill", """
            {
              "format": 1, "id": "mill", "kind": "campaign", "version": "0.1.0", "title": "Mill", "provenance": "Test.",
              "requires": [{ "id": "classic", "version": "^0.1.0" }, { "id": "placeholder-art", "version": "^0.1.0" }],
              "scripts": { "files": ["scripts/main.ts"] }
            }
            """);
        File.WriteAllBytes(Path.Combine(dir, "tex.png"), TestFiles.SolidPng(4, 4, 90, 90, 95));
        File.WriteAllBytes(Path.Combine(dir, "quiet.wav"), TestFiles.QuietWav());
        const string voxels = """{ "surfaces": "set", "walls": "stone", "floors": "stone", "resolution": 8, "wall_thickness": 1, "ceiling": 16 }""";
        scratch.Write("mill/all.json", $$"""
            [
              { "type": "asset", "id": "tex", "media": "image", "file": "tex.png" },
              { "type": "asset", "id": "roar", "media": "audio", "file": "quiet.wav" },
              { "type": "asset", "id": "drop", "media": "audio", "file": "quiet.wav" },
              { "type": "sound_bank", "id": "splash", "clips": ["drop"] },
              { "type": "surface_set", "id": "set", "surfaces": { "stone": { "texture": "tex", "density": 2400 } } },
              { "type": "character", "id": "hero", "name": "Hero", "race": "classic:human", "stats": { "str": 14, "dex": 12, "con": 12, "int": 10, "wis": 10, "cha": 10 }, "vitals": { "tracks": { "hit_points": { "current": 20, "max": 20 } } }, "progression": { "levels": [{ "class": "classic:fighter", "gain": 20 }] } },
              { "type": "area", "id": "pit", "name": "Pit", "renderer": "voxels", "clock": { "mode": "real_time" }, "voxels": {{voxels}},
                "continuous": { "eye_height": 1.5 }, "flows": {{flows}},
                "map": ["+--+--+--+--+--+--+", "|                 |", "+--+--+--+--+--+--+"], "entries": { "start": { "at": [0, 0], "facing": "east" } } },
              { "type": "area", "id": "loft", "name": "Loft", "renderer": "voxels", "clock": { "mode": "real_time" }, "voxels": {{voxels}},
                "map": ["+--+--+", "|     |", "+--+--+"], "entries": { "start": { "at": [0, 0], "facing": "east" } } },
              { "type": "campaign", "id": "run", "name": "Run", "party": { "min": 1, "max": 1 }, "starting_party": ["hero"], "start": { "area": "pit", "entry": "start" } }
            ]
            """);
        scratch.Write("mill/scripts/main.ts", Script);
        scratch.Write("mill/scripts/out/main.js", Script);
        return dir;
    }

    private static ModuleSet Load(string dir) => ModuleLoader.Load(dir, [Path.Combine(Rules.RepositoryRoot, "modules")]);

    private static CampaignRunner Start(ModuleSet set)
    {
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => $"{d.JsonPath}: {d.Message}")));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single(one => one.Module == "mill");
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1));
        runner.Begin(DeterministicRandom.Shared);
        return runner;
    }

    [Fact]
    public void ASourceKeepsItsSoundUntilItIsGivenAnotherAndInASave()
    {
        using TempModules scratch = new();
        ModuleSet set = Load(Write(scratch));
        CampaignRunner runner = Start(set);
        runner.Execute("shut-boiler", DeterministicRandom.Shared);
        runner.Execute("light-boiler", DeterministicRandom.Shared);
        runner.Execute("light-jet", DeterministicRandom.Shared);

        List<ModuleDiagnostic> problems = [];
        CampaignState? loaded = SaveFile.Read(Encoding.UTF8.GetBytes(SaveFile.ToJson(runner.State, set)), "save.json", set, problems);
        Assert.True(loaded is not null && problems.Count == 0, string.Join("\n", problems.Select(problem => problem.Message)));
        foreach (CampaignState state in (CampaignState[])[runner.State, loaded])
        {
            Assert.Equal(
                [new FlowSound("roar", 0.6, 1, 12, "linear_db", null), new FlowSound("mill:roar", 0.85, 1.5, 8, null, "dry")],
                FlowsDomain.StateOf(state.Domains).SourcesIn(state.Area).Select(source => source.Sound));
        }
    }

    [Theory]
    [InlineData("""{ "smoke": { "sources": [{ "id": "a", "pos": [0, 0, 0] }, { "id": "b", "pos": [1, 0, 0], "sound": { "sound": "roar", "range": 0 } }] } }""", "flows.smoke.sources[1].sound.range")]
    [InlineData("""{ "fire": { "sound": { "sound": "roar", "volume": 3 } } }""", "flows.fire.sound.volume")]
    [InlineData("""{ "water": { "fall_sound": { "sound": "roar", "pitch": 9 } } }""", "flows.water.fall_sound.pitch")]
    [InlineData("""{ "water": { "wade": "tex" } }""", "flows.water.wade")]
    public void ASoundThatCannotBeIsNamed(string flows, string path)
    {
        using TempModules scratch = new();
        Assert.Contains(path, Assert.Single(Load(Write(scratch, flows)).Diagnostics).JsonPath);
    }

    /// <summary>The boiler is heard while it burns, comes and goes softly, and stays behind when the party leaves.</summary>
    [Fact]
    public void ALoopPlaysWhereSomethingRuns()
    {
        using TempModules scratch = new();
        string dir = Write(scratch);
        List<string> containers = [.. ((string[])[Path.Combine(Rules.RepositoryRoot, "modules", "classic"), Path.Combine(Rules.RepositoryRoot, "modules", "placeholder-art"), dir]).Select(path => EngineContentTests.Pack(path, scratch))];
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            const float moment = 0.2f;
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("mill", "1").Succeeded);
            using SceneView view = new(engine, library);
            using GameAudio audio = new(engine, library);

            Assert.Equal(1u, Play(null));
            Assert.Equal(2u, Play("light-jet"));
            Assert.Equal(2u, Play("shut-boiler"));
            Assert.Equal(1u, Play(null, 5));
            Assert.Equal(2u, Play("light-boiler"));
            Assert.Equal(0u, Play("to-loft"));
            Assert.Empty(engine.Audio.Read().Diagnostics.ToArray());

            uint Play(string? command, int moments = 1)
            {
                if (command is not null)
                {
                    session.Execute(engine, command);
                }

                for (int i = 0; i < moments; i++)
                {
                    view.Show(session);
                    view.Advance(1, 1, moment, moment);
                    view.Tick();
                    audio.Update(session, moment);
                }

                return engine.Audio.Read().ActiveVoices;
            }
        });
    }

    [Fact]
    public void NoiseInManyPlacesIsHeardFromTheLoudestFewThatKeepTheirPlace()
    {
        FlowNoise noise = new("fire", new FlowSound("roar", 1, 1, 8, null, null), full: 100);
        (Vector3 At, float Power)[] crate = [(new(10, 0, 0), 20), (new(11, 0, 0), 5)];
        (FlowLoop Loop, float Loudness) alone = Assert.Single(noise.Gather(crate, Vector3.Zero));
        Assert.Equal((new Vector3(10.2f, 0, 0), 0.5f), (alone.Loop.At, alone.Loudness));

        // It grows a little to one side: louder, and the same loop.
        (FlowLoop Loop, float Loudness) grown = Assert.Single(noise.Gather([.. crate, (new(12, 0, 0), 11)], Vector3.Zero));
        Assert.Equal((alone.Loop, 0.6f), grown);

        // It moves on, and many more burn: the loudest from where one stands, no louder than the sound says.
        List<(FlowLoop Loop, float Loudness)> many = [.. noise.Gather([(new(13, 0, 0), 900), .. Enumerable.Range(1, 9).Select(i => (new Vector3(0, 0, i * 10), 90f))], Vector3.Zero)];
        Assert.Equal(FlowNoise.Most, many.Count);
        Assert.Equal((new Vector3(13, 0, 0), 1f), (many[0].Loop.At, many[0].Loudness));
        Assert.Equal([10, 20, 30], many.Skip(1).Select(one => one.Loop.At.Z));
        Assert.Empty(noise.Gather([], Vector3.Zero));
    }

    [Fact]
    public void AStepInWaterIsHeardOncePerStride()
    {
        using TempModules scratch = new();
        CampaignRunner runner = Start(Load(Write(scratch)));
        Flooded water = new();
        runner.Flows = water;
        WadingSteps steps = new();
        Assert.Null(Walk(0));
        water.Depth = 0.6;
        Assert.Null(Walk(0.5));
        Assert.Equal("mill:splash", Walk(0.8));
        Assert.Null(Walk(1.2));
        Assert.Equal("mill:splash", Walk(1.6));
        Assert.Null(Walk(2.6, grounded: false));
        Assert.Equal("mill:splash", steps.Of(runner, new MovedFact(0, 0, Facing.East))?.QualifiedId);

        string? Walk(double x, bool grounded = true) =>
            steps.Of(runner, new ContinuousMovedFact(Pit, x, 0.5, 0, 90, 0, grounded, Flying: false, null))?.QualifiedId;
    }

    private sealed class Flooded : IAreaFlows
    {
        public double Depth { get; set; }

        public string Area => Pit;

        public AirAt Air(WorldPoint at) => default;

        public WaterAt Water(WorldPoint at) => at.Z < Depth ? new WaterAt(Depth - at.Z, 0, 0, 0) : default;

        public FireAt Fire(WorldPoint at) => default;

        public IReadOnlyList<double?> Shock(WorldPoint from, double reach, IReadOnlyList<WorldPoint> feet) => [];

        public double SeenThrough(WorldPoint from, WorldPoint to) => 1;
    }
}
