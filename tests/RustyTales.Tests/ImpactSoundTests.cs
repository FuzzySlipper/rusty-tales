using System.Numerics;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Game.Presentation;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation;
using RustyTales.Presentation.Scene;
using RustyTales.Presentation.Spatial;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Tests;

/// <summary>What surfaces sound like (#12501): a yard with an oak post, iron plates and a clay floor nobody hears.</summary>
public sealed class ImpactSoundTests
{
    private const string Sounding = """
        { "oak": { "texture": "tex", "density": 600, "sounds": { "like": "wood", "hollow": 0.5, "hits": ["knock"] } },
          "iron": { "texture": "tex", "density": 7800, "sounds": { "like": "metal", "pitch": 0.8 } },
          "plate": { "texture": "tex", "density": 7000, "sounds": { "like": "metal", "pitch": 0.8 } },
          "clay": { "texture": "tex" } }
        """;

    private const string Silent = """
        { "oak": { "texture": "tex", "density": 600 }, "iron": { "texture": "tex" }, "plate": { "texture": "tex" }, "clay": { "texture": "tex" } }
        """;

    private const string Script = """
        command("cut", () => { op({ op: "carve_voxels", pos: { x: 2.5, y: 1.5, z: 0.4 }, radius_voxels: 3 }); });
        command("shoot-wall", () => { op({ op: "carve_voxels", pos: { x: 3, y: 1.5, z: 0.8 }, radius_voxels: 2, preserve_perimeter: false }); });
        command("knock-iron", () => { op({ op: "strike", pos: [1, 2, 0.5], surface: "iron", kilograms: 2, speed: 3 }); });
        command("knock-clay", () => { op({ op: "strike", pos: [1, 2, 0.5], surface: "clay", kilograms: 2, speed: 3 }); });
        command("jar", () => { op({ op: "strike", pos: [1, 2, 0.5], like: "glass", kilograms: 0.5, speed: 4 }); });
        command("bone", () => { op({ op: "strike", pos: [1, 2, 0.5], like: "bone", kilograms: 0.7, speed: 4 }); });
        command("to-shed", () => { op({ op: "apply", do: { op: "teleport_party", area: "yard:shed", at: [0, 0], facing: "east" } }); });
        command("to-loft", () => { op({ op: "apply", do: { op: "teleport_party", area: "yard:loft", at: [0, 0], facing: "east" } }); });
        command("to-porch", () => { op({ op: "apply", do: { op: "teleport_party", area: "yard:porch", at: [0, 0], facing: "east" } }); });
        command("bad-surface", () => { op({ op: "strike", pos: [1, 2, 0.5], surface: "gold", kilograms: 2, speed: 3 }); });
        command("bad-both", () => { op({ op: "strike", pos: [1, 2, 0.5], surface: "iron", like: "metal", kilograms: 2, speed: 3 }); });
        command("bad-weight", () => { op({ op: "strike", pos: [1, 2, 0.5], like: "metal", kilograms: 0, speed: 3 }); });
        """;

    private static string Write(TempModules scratch, string surfaces, string events = "")
    {
        string dir = scratch.Manifest("yard", """
            {
              "format": 1, "id": "yard", "kind": "campaign", "version": "0.1.0", "title": "Yard", "provenance": "Test.",
              "requires": [{ "id": "classic", "version": "^0.1.0" }, { "id": "placeholder-art", "version": "^0.1.0" }],
              "scripts": { "files": ["scripts/main.ts"] }
            }
            """);
        File.WriteAllBytes(Path.Combine(dir, "tex.png"), TestFiles.SolidPng(4, 4, 90, 90, 95));
        File.WriteAllBytes(Path.Combine(dir, "knock.wav"), TestFiles.QuietWav());
        scratch.Write("yard/all.json", $$"""
            [
              { "type": "asset", "id": "tex", "media": "image", "file": "tex.png" },
              { "type": "asset", "id": "knock", "media": "audio", "file": "knock.wav" },
              { "type": "sound_bank", "id": "knocks", "clips": ["knock"] },
              { "type": "surface_set", "id": "set", "surfaces": {{surfaces}} },
              { "type": "character", "id": "hero", "name": "Hero", "race": "classic:human", "stats": { "str": 14, "dex": 12, "con": 12, "int": 10, "wis": 10, "cha": 10 }, "vitals": { "tracks": { "hit_points": { "current": 20, "max": 20 } } }, "progression": { "levels": [{ "class": "classic:fighter", "gain": 20 }] } },
              { "type": "event", "id": "pipe_rings", "kind": "effect", "operations": [{ "op": "strike", "pos": [1, 2, 0.5], "surface": "iron", "kilograms": 2, "speed": 3 }] },
              {{events}}
              {
                "type": "area", "id": "court", "name": "Court", "renderer": "voxels", "clock": { "mode": "real_time" },
                "voxels": { "surfaces": "set", "walls": "plate", "floors": "clay", "resolution": 8, "wall_thickness": 1, "ceiling": 16, "breakable": true,
                  "prop_shapes": { "post": [{ "min": [-0.125, -0.125, 0], "max": [0.125, 0.125, 1.5], "surface": "oak" }] },
                  "props": [{ "shape": "post", "at": [2, 1] }] },
                "continuous": { "bounds": { "min": [0, 0, 0], "max": [4, 3, 2] }, "eye_height": 1.5 },
                "map": ["+--+--+--+--+", "|           |", "+  +  +  +  +", "|        |  |", "+  +  +  +  +", "|           |", "+--+--+--+--+"],
                "entries": { "start": { "at": [0, 1], "facing": "east" } }
              },
              {
                "type": "area", "id": "loft", "name": "Loft", "renderer": "voxels", "camera": { "preset": "overhead" },
                "voxels": { "surfaces": "set", "walls": "plate", "floors": "clay", "ceiling": 16 },
                "map": ["+--+--+", "|     |", "+--+--+"], "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              { "type": "area", "id": "shed", "name": "Shed", "map": ["+--+--+", "|     |", "+--+--+"], "entries": { "start": { "at": [0, 0], "facing": "east" } } },
              { "type": "area", "id": "porch", "name": "Porch", "map": ["+--+--+", "|     |", "+--+--+"], "entries": { "start": { "at": [0, 0], "facing": "east" } } },
              { "type": "campaign", "id": "run", "name": "Run", "party": { "min": 1, "max": 1 }, "starting_party": ["hero"], "start": { "area": "court", "entry": "start" } }
            ]
            """);
        scratch.Write("yard/scripts/main.ts", Script);
        scratch.Write("yard/scripts/out/main.js", Script);
        return dir;
    }

    private static ModuleSet Load(string dir) => ModuleLoader.Load(dir, [Path.Combine(Rules.RepositoryRoot, "modules")]);

    private static CampaignRunner Start(ModuleSet set, IEngineContext? engine = null)
    {
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single(one => one.Module == "yard");
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1))
        {
            HostFillsVoxels = engine is not null,
        };
        if (engine is not null)
        {
            runner.SpatialBackend = new EngineSpatialBackend(engine.Spatial);
        }

        runner.Begin(DeterministicRandom.Shared);
        return runner;
    }

    [Fact]
    public void DataAndScriptsAskForABlowAndMistakesNameWhatIsWrong()
    {
        using TempModules scratch = new();
        ModuleSet set = Load(Write(scratch, Sounding));
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => $"{d.JsonPath}: {d.Message}")));
        CampaignRunner runner = Start(set);

        StrikeFact iron = new("yard:court", "iron", null, 1, 2, 0.5, 2, 3);
        Assert.Equal(iron, Assert.Single(runner.Execute("knock-iron", DeterministicRandom.Shared).OfType<StrikeFact>()));
        Definition rings = runner.Rules.Find(DefinitionTypes.Event, "yard:pipe_rings", out _)!;
        Assert.Equal(iron, Assert.Single(runner.RunEvent(rings, DeterministicRandom.Shared).OfType<StrikeFact>()));
        Assert.Contains("'gold' is not a surface of yard:set", Failure("bad-surface"));
        Assert.Contains("needs one of \"surface\" and \"like\"", Failure("bad-both"));
        Assert.Contains("kilograms is above 0", Failure("bad-weight"));

        string Failure(string command) => Assert.Single(runner.Execute(command, DeterministicRandom.Shared).OfType<ScriptFailedFact>()).Reason;
    }

    [Fact]
    public void ATranscriptLeavesABlowOutUnlessItShowsTraces()
    {
        using TempModules scratch = new();
        string dir = Write(scratch, Sounding);
        File.WriteAllText(Path.Combine(scratch.Root, "knock.script"), "knock-iron\n");
        string[] play = ["play", "--campaign", dir, "--modules", Path.Combine(Rules.RepositoryRoot, "modules"), "--seed", "1", "--script", "knock.script"];
        (int code, string output) = CampaignTests.Run(scratch, play);
        Assert.True(code == 0, output);
        Assert.Contains("> knock-iron", output);
        Assert.DoesNotContain("strike", output);
        Assert.Contains("[strike iron @1,2,0.5]", CampaignTests.Run(scratch, [.. play, "--trace"]).Output);
    }

    [Fact]
    public void ABlowThatWaitsIsHeardOnlyWhereItWasStruck()
    {
        using TempModules scratch = new();
        List<string> containers = Pack(scratch, Write(scratch, Silent));
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("yard", "1").Succeeded);
            using SceneView view = new(engine, library);
            Do("to-shed");
            Do("jar");
            Assert.Null(view.Sounds.LastStrike);
            Do("to-porch");
            view.Sounds.Step(1);
            Assert.Null(view.Sounds.LastStrike);

            Do("bone");
            view.Show(session);
            Assert.Null(view.Sounds.LastStrike);
            view.Sounds.Step(1);
            Assert.Equal(0.7f, view.Sounds.LastStrike!.Value.Mass);

            void Do(string command)
            {
                session.Execute(engine, command);
                view.Show(session);
            }
        });
    }

    [Fact]
    public void WallsStandBetweenASoundAndTheEarOnlyWhereTheEarIsAmongThem()
    {
        using TempModules scratch = new();
        List<string> containers = Pack(scratch, Write(scratch, Silent));
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("yard", "1").Succeeded);
            using SceneView view = new(engine, library);
            view.Show(session);
            Assert.NotNull(view.HeardThrough);
            Go("to-shed");
            Assert.Null(view.HeardThrough);

            // Of voxels too, but seen from over its ceiling.
            Go("to-loft");
            Assert.Null(view.HeardThrough);

            void Go(string command)
            {
                session.Execute(engine, command);
                view.Show(session);
            }
        });
    }

    private static List<string> Pack(TempModules scratch, string dir) =>
        [.. ((string[])[Path.Combine(Rules.RepositoryRoot, "modules", "classic"), Path.Combine(Rules.RepositoryRoot, "modules", "placeholder-art"), dir]).Select(path => EngineContentTests.Pack(path, scratch))];

    /// <summary>Shows the yard in a running Engine.</summary>
    private static void Show(string surfaces, Action<IEngineContext, ModuleSet, CampaignRunner, VoxelAreaRenderer, ImpactSounds, Action> play)
    {
        using TempModules scratch = new();
        List<string> containers = Pack(scratch, Write(scratch, surfaces));
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            ModuleSet set = library.Load(library.NewestBundleOf("yard")!, []);
            Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => $"{d.JsonPath}: {d.Message}")));
            CampaignRunner runner = Start(set, engine);
            using SceneArt art = new(engine, library);
            SceneServices services = new(engine, new SceneIds(), art);
            using VoxelAreaRenderer renderer = new(services);
            Definition area = runner.State.Area;
            Draw();
            play(engine, set, runner, renderer, services.Sounds, Draw);
            renderer.Leave();
            services.Sounds.Dispose();
            runner.DisposeSpatial();

            void Draw() => renderer.Show(
                GameAreaScene.Create(set.Rules!, set, runner, area, AreaViewMode.FirstPerson, dark: false, runner.Lighting.EvaluateLighting(area)),
                new SceneFacts([], []));
        });
    }

    [Theory]
    [InlineData("""{ "like": "tin" }""", "surfaces.oak.sounds.like")]
    [InlineData("""{ "pitch": 2 }""", "surfaces.oak.sounds")]
    [InlineData("""{ "like": "wood", "pitch": 0 }""", "surfaces.oak.sounds.pitch")]
    [InlineData("""{ "like": "wood", "volume": -1 }""", "surfaces.oak.sounds.volume")]
    [InlineData("""{ "like": "wood", "hollow": 1.5 }""", "surfaces.oak.sounds.hollow")]
    [InlineData("""{ "like": "wood", "hits": ["knocks"] }""", "surfaces.oak.sounds.hits[0]")]
    [InlineData("""{ "like": "wood", "hits": ["tex"] }""", "surfaces.oak.sounds.hits[0]")]
    public void SoundsThatCannotBeAreReported(string sounds, string path)
    {
        using TempModules scratch = new();
        ModuleSet set = Load(Write(scratch, $$"""{ "oak": { "texture": "tex", "sounds": {{sounds}} }, "iron": { "texture": "tex" }, "plate": { "texture": "tex" }, "clay": { "texture": "tex" } }"""));
        Assert.Contains(set.Diagnostics, problem => problem.JsonPath!.EndsWith(path, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(""" "kilograms": 1, "speed": 1 """)]
    [InlineData(""" "like": "wood", "kilograms": 1, "speed": 0 """)]
    [InlineData(""" "like": "wood", "kilograms": 1 """)]
    [InlineData(""" "like": "wood", "kilograms": "1", "speed": 1 """)]
    public void AStrikeInDataIsCheckedAsTheModuleLoads(string fields)
    {
        using TempModules scratch = new();
        ModuleSet set = Load(Write(scratch, Sounding, $$"""{ "type": "event", "id": "wrong", "kind": "effect", "operations": [{ "op": "strike", "pos": [1, 1, 1], {{fields}} }] },"""));
        Assert.Contains(set.Diagnostics, problem => problem.JsonPath!.Contains("operations[0]", StringComparison.Ordinal));
    }

    [Fact]
    public void WhatIsCutAndWhatFallsSoundsAsItsSurface() => Show(Sounding, (engine, set, runner, renderer, sounds, show) =>
    {
        // Iron and plate sound alike, so they are one material; clay is silent.
        Assert.Equal(2, sounds.Materials);
        Assert.Null(sounds.LastStrike);
        runner.Execute("cut", DeterministicRandom.Shared);
        show();
        const float step = 1 / 60f;
        renderer.Step(step);
        Assert.Null(sounds.LastStrike);
        sounds.Step(1);
        ImpactStrike cut = Assert.IsType<ImpactStrike>(sounds.LastStrike);
        Assert.InRange(cut.At.X, 2.3f, 2.7f);

        // The post is two voxels wide each way, and the cut takes six or seven of its layers.
        const float layer = 4 * 600 / 512f;
        Assert.InRange(cut.Mass, 5 * layer, 7 * layer);
        List<uint> heard = [];
        for (int i = 0; i < 90; i++)
        {
            renderer.Step(step);
            foreach (Impact touched in engine.Impacts.Read(renderer.Falling!).Span)
            {
                heard.AddRange([touched.FirstMaterial, touched.SecondMaterial]);
            }
        }

        // The stump that fell on the clay, which has no sound of its own.
        Assert.Contains(cut.Material, heard);
        Assert.Contains(0u, heard);

        runner.Execute("shoot-wall", DeterministicRandom.Shared);
        show();
        ImpactStrike wall = Assert.IsType<ImpactStrike>(sounds.LastStrike);
        Assert.NotEqual(cut.Material, wall.Material);
        Assert.True(wall.Mass > cut.Mass, $"{wall.Mass} kg of plate, {cut.Mass} kg of oak");

        Strike("knock-iron");
        Assert.Equal((wall.Material, 2f, 3f), (sounds.LastStrike!.Value.Material, sounds.LastStrike.Value.Mass, sounds.LastStrike.Value.Speed));
        Assert.Equal(new Vector3(1, 0.5f, 2), sounds.LastStrike.Value.At);
        ImpactStrike? before = sounds.LastStrike;
        Strike("knock-clay");
        Assert.Equal(before, sounds.LastStrike);

        // Nothing here is of glass, so the jar waits until the Engine has made its sound.
        Strike("jar");
        Assert.Equal(before, sounds.LastStrike);
        sounds.Step(1);
        Assert.Equal((3, 0.5f), (sounds.Materials, sounds.LastStrike!.Value.Mass));

        renderer.Leave();
        Assert.Equal(0, sounds.Materials);

        void Strike(string command) =>
            sounds.Play(runner.Rules, set, runner.State.Area, Assert.Single(runner.Execute(command, DeterministicRandom.Shared).OfType<StrikeFact>()));
    });

    [Fact]
    public void WhatWasFallingInASaveWeighsWhatItIsOf() => Show(Sounding, (engine, _, runner, renderer, _, show) =>
    {
        // Nothing else in the court is of iron, so the piece is the first to bring it.
        renderer.Leave();
        runner.State.Features.FallenPieces[runner.State.Area.QualifiedId] =
            [new FallenPiece(2, 2, 2, ["iron"], [1, 1, 1, 1, 1, 1, 1, 1], (1.5f, 1.5f, 1.5f), (0, 0, 0, 1), (0, 0, 0), Falling: true, Breaks: 0)];
        show();
        DynamicsBodyFact piece = Assert.Single(engine.Dynamics.ReadWorld(new(renderer.Falling!)).Bodies.ToArray());
        Assert.Equal(7800 / 64f, piece.Readout.MassProperties.Mass, 0.5f);
    });

    [Fact]
    public void WithoutSoundsInItsDataAnAreaIsSilent() => Show(Silent, (engine, _, runner, renderer, sounds, show) =>
    {
        runner.Execute("cut", DeterministicRandom.Shared);
        show();
        for (int i = 0; i < 90; i++)
        {
            renderer.Step(1 / 60f);
            Assert.True(engine.Impacts.Read(renderer.Falling!).IsEmpty);
        }

        sounds.Step(1);
        Assert.Equal((0, null), (sounds.Materials, sounds.LastStrike));
    });
}
