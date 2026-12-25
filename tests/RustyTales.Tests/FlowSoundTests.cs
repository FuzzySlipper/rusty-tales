using System.Numerics;
using System.Text;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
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

    private const string Campaign = """{ "type": "campaign", "id": "run", "name": "Run", "party": { "min": 1, "max": 1 }, "starting_party": ["hero"], "start": { "area": "pit", "entry": "start" } }""";

    private static string Write(TempModules scratch, string flows = Flows, string kind = "campaign")
    {
        string dir = scratch.Manifest("mill", $$"""
            {
              "format": 1, "id": "mill", "kind": "{{kind}}", "version": "0.1.0", "title": "Mill", "provenance": "Test.",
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
              {{(kind == "campaign" ? Campaign : """{ "type": "asset", "id": "gust", "media": "audio", "file": "quiet.wav" }""")}}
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
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single(one => one.Id == "run");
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
                [new FlowSound("mill:roar", 0.6, 1, 12, "linear_db", null), new FlowSound("mill:roar", 0.85, 1.5, 8, null, "dry")],
                FlowsDomain.StateOf(state.Domains).SourcesIn(state.Area).Select(source => source.Sound));
        }
    }

    /// <summary>The mill has a clip "roar" and a sound_bank "splash", and the campaign of the tower beside it a clip of each name.</summary>
    [Fact]
    public void ASoundIsOfTheModuleThatNamedIt()
    {
        using TempModules scratch = new();
        Write(scratch, kind: "extension");
        string tower = scratch.Manifest("tower", """
            {
              "format": 1, "id": "tower", "kind": "campaign", "version": "0.1.0", "title": "Tower", "provenance": "Test.",
              "requires": [{ "id": "classic", "version": "^0.1.0" }, { "id": "placeholder-art", "version": "^0.1.0" }, { "id": "mill", "version": "^0.1.0" }], "scripts": { "files": ["scripts/main.ts"] }
            }
            """);
        File.WriteAllBytes(Path.Combine(tower, "quiet.wav"), TestFiles.QuietWav());
        scratch.Write("tower/all.json", $$"""
            [
              {{Campaign.Replace("\"hero\"", "\"mill:hero\"", StringComparison.Ordinal).Replace("\"pit\"", "\"mill:pit\"", StringComparison.Ordinal)}},
              { "type": "asset", "id": "roar", "media": "audio", "file": "quiet.wav" },
              { "type": "asset", "id": "splash", "media": "audio", "file": "quiet.wav" },
              { "type": "event", "id": "bell_rings", "kind": "set_flows", "area": "mill:pit",
                "smoke": [{ "id": "boiler", "sound": { "sound": "mill:splash" } }, { "id": "bell", "pos": [1.5, 0.5, 0.5], "sound": { "sound": "splash" } }],
                "fire": [{ "id": "jet", "pos": [4.5, 0.5, 0.5], "sound": { "sound": "roar" } }] },
              { "type": "patch", "id": "stack", "target_type": "area", "target": "mill:loft", "set": {
                "flows": { "smoke": { "sources": [{ "id": "stack", "pos": [0.5, 0.5, 0.5], "sound": { "sound": "roar" } }] }, "fire": { "sound": { "sound": "splash" } } }
              } }
            ]
            """);
        const string script = """
            command("own-splash", () => { op({ op: "set_smoke", id: "boiler", sound: { sound: "splash" } }); });
            command("their-drop", () => { op({ op: "set_smoke", id: "boiler", sound: { sound: "drop" } }); });
            command("no-clang", () => { op({ op: "set_smoke", id: "boiler", sound: { sound: "clang" } }); });
            """;
        scratch.Write("tower/scripts/main.ts", script);
        scratch.Write("tower/scripts/out/main.js", script);
        ModuleSet set = ModuleLoader.Load(tower, [scratch.Root, Path.Combine(Rules.RepositoryRoot, "modules")]);
        CampaignRunner runner = Start(set);
        RuleSet rules = set.Rules!;

        runner.RunEvent(rules.Find(DefinitionTypes.Event, "tower:bell_rings", out _)!, DeterministicRandom.Shared);
        Assert.Equal(["bell tower:splash", "boiler mill:splash", "jet tower:roar"], Heard(runner.State));
        List<ModuleDiagnostic> problems = [];
        Assert.Equal(["bell tower:splash", "boiler mill:splash", "jet tower:roar"], Heard(SaveFile.Read(Encoding.UTF8.GetBytes(SaveFile.ToJson(runner.State, set)), "save.json", set, problems)!));

        runner.Execute("own-splash", DeterministicRandom.Shared);
        Assert.Contains("boiler tower:splash", Heard(runner.State));
        Assert.Contains(runner.Execute("no-clang", DeterministicRandom.Shared), fact => fact.Describe().Contains("no audio asset or sound_bank 'clang'", StringComparison.Ordinal));
        runner.Execute("their-drop", DeterministicRandom.Shared);
        Assert.Contains("boiler mill:drop", Heard(runner.State));

        AreaFlows loft = AreaFlows.Of(rules.Find(DefinitionTypes.Area, "mill:loft", out _)!)!;
        Assert.Equal(("tower:roar", "tower:splash"), (loft.SmokeSources[0].Sound!.Id, loft.Fire!.Sound!.Id));

        Assert.Null(rules.FindSound("splash", null, out string? whose));
        Assert.Contains("more than one module", whose, StringComparison.Ordinal);

        // What is played for a name is that module's too, though only the mill has a sound_bank so called.
        Assert.Equal(DefinitionTypes.Asset, rules.FindSound("tower:splash", null, out _)!.Type);
        Assert.Equal(DefinitionTypes.SoundBank, rules.FindSound("mill:splash", null, out _)!.Type);

        static List<string> Heard(CampaignState state) => [.. FlowsDomain.StateOf(state.Domains).SourcesIn(state.Area).Select(source => $"{source.Id} {source.Sound!.Id}")];
    }

    /// <summary>Strict TypeScript takes a clip and a sound_bank by name, in an operation and in an event written in the script, and nothing else.</summary>
    [Fact]
    public void AScriptMayNameAClipOrASoundBank()
    {
        using TempModules scratch = new();
        string dir = Write(scratch);
        scratch.Write("mill/scripts/main.ts", """
            command("bank-op", () => { op({ op: "set_smoke", id: "boiler", sound: { sound: "mill:splash" } }); });
            command("clip-op", () => { op({ op: "set_fire", id: "jet", pos: [4.5, 0.5, 0.5], sound: { sound: "mill:drop" } }); });
            command("both-event", () => {
                op({ op: "event", event: { kind: "set_flows", smoke: [{ id: "boiler", sound: { sound: "mill:drop" } }], fire: [{ id: "jet", pos: [4.5, 0.5, 0.5], sound: { sound: "mill:splash" } }] } });
            });
            """);
        (int code, string said) = Validate();
        Assert.True(code == TalesCli.Ok, said);

        CampaignRunner runner = Start(Load(dir));
        Assert.Equal(["boiler mill:splash"], Heard("bank-op"));
        Assert.Equal(["boiler mill:splash", "jet mill:drop"], Heard("clip-op"));
        Assert.Equal(["boiler mill:drop", "jet mill:splash"], Heard("both-event"));

        scratch.Write("mill/scripts/main.ts", """command("no-sound", () => { op({ op: "set_smoke", id: "boiler", sound: { sound: "mill:tex2" } }); });""");
        (code, said) = Validate();
        Assert.NotEqual(TalesCli.Ok, code);
        Assert.Contains("mill:tex2", said, StringComparison.Ordinal);

        (int Code, string Said) Validate()
        {
            using StringWriter output = new();
            int result = TalesCli.Run(["module", "validate", dir, "--json", "--modules", Path.Combine(Rules.RepositoryRoot, "modules")], output, scratch.Root, TalesDomains.Default);
            return (result, output.ToString());
        }

        List<string> Heard(string command)
        {
            runner.Execute(command, DeterministicRandom.Shared);
            return [.. FlowsDomain.StateOf(runner.State.Domains).SourcesIn(runner.State.Area).Select(source => $"{source.Id} {source.Sound!.Id}")];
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
        FlowNoise noise = new("fire", new FlowSound("mill:roar", 1, 1, 60, null, null), full: 100);
        (Vector3 At, float Power)[] crate = [(new(10, 0, 0), 20), (new(11, 0, 0), 5)];
        (FlowLoop Loop, float Loudness) alone = Assert.Single(noise.Gather(crate, Vector3.Zero));
        Assert.Equal((new Vector3(10.2f, 0, 0), 0.5f), (alone.Loop.At, alone.Loudness));

        // It grows a little to one side: louder, and the same loop.
        (FlowLoop Loop, float Loudness) grown = Assert.Single(noise.Gather([.. crate, (new(12, 0, 0), 11)], Vector3.Zero));
        Assert.Equal((alone.Loop, 0.6f), grown);

        // It moves on, and many more burn: the loudest from where one stands, no louder than the sound says.
        List<(FlowLoop Loop, float Loudness)> many = [.. noise.Gather([(new(13, 0, 0), 900), .. Enumerable.Range(1, 9).Select(i => (new Vector3(0, 0, i * 10), 36f))], Vector3.Zero)];
        Assert.Equal(FlowNoise.Most, many.Count);
        Assert.Equal((new Vector3(13, 0, 0), 1f), (many[0].Loop.At, many[0].Loudness));
        Assert.Equal([10, 20, 30], many.Skip(1).Select(one => one.Loop.At.Z));
        Assert.Empty(noise.Gather([], Vector3.Zero));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("linear_db")]
    public void ALoudNoiseTooFarToHearTakesNoLoopFromAQuietOneThatIsNear(string? rolloff)
    {
        (Vector3 At, float Power)[] around(float far) => [(new(far, 0, 0), 1000), (new(-far, 0, 0), 1000), (new(0, 0, far), 1000), (new(0, 0, -far), 1000)];
        (Vector3 At, float Power) near = (new(0, 4, 0), 25);
        FlowNoise noise = new("fall", new FlowSound("mill:roar", 1, 1, 8, rolloff, null), full: 100);
        Assert.Equal((near.At, 0.5f), Assert.Single(noise.Gather([.. around(10), near], Vector3.Zero).Select(one => (one.Loop.At, one.Loudness))));

        // Just within range they are fainter than it, and it stays while three of them join.
        List<(FlowLoop Loop, float Loudness)> heard = [.. noise.Gather([.. around(7.5f), near], Vector3.Zero)];
        Assert.Equal((FlowNoise.Most, near.At), (heard.Count, heard[0].Loop.At));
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
        Assert.Equal("mill:splash", Walk(1.4));
        Assert.Null(Walk(2.2));
        Assert.Equal("mill:splash", Walk(2.8));
        Assert.Null(Walk(4.3, grounded: false));
        Assert.Equal("mill:splash", steps.Of(runner, new MovedFact(0, 0, Facing.East))?.QualifiedId);

        string? Walk(double x, bool grounded = true) =>
            steps.Of(runner, new ContinuousMovedFact(Pit, x, 0.5, 0, 90, 0, grounded, Flying: false, null))?.QualifiedId;
    }

    private sealed class Flooded : IAreaFlows
    {
        public double Depth { get; set; }

        public string Area => Pit;

        public bool Pending => false;

        public AirAt Air(WorldPoint at) => default;

        public WaterAt Water(WorldPoint at) => at.Z < Depth ? new WaterAt(Depth - at.Z, 0, 0, 0) : default;

        public FireAt Fire(WorldPoint at) => default;

        public IReadOnlyList<double?> Shock(WorldPoint from, double reach, IReadOnlyList<WorldPoint> feet) => [];

        public double SeenThrough(WorldPoint from, WorldPoint to) => 1;
    }
}
