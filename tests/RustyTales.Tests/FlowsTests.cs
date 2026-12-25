using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Flows;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Generation;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Generation;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation;
using RustyTales.Presentation.Scene;
using RustyTales.Presentation.Spatial;
using RustyTales.Sdk;

namespace RustyTales.Tests;

/// <summary>Smoke and water in voxel areas (#12338): a brewery's cellar, walked freely, and its loft, walked cell by cell.</summary>
public sealed class FlowsTests
{
    private const string Cellar = "brewery:cellar";

    /// <summary>What a host would answer, set by hand: smoke as thick everywhere, and water as deep over every floor.</summary>
    private sealed class StillFlows(string area) : IAreaFlows
    {
        public double Seen { get; set; } = 1;

        public double Depth { get; set; }

        /// <summary>World units a second east and south.</summary>
        public (double X, double Y) Current { get; set; } = (0.5, 0);

        /// <summary>From where on east the water is; all over by default.</summary>
        public double From { get; set; } = double.NegativeInfinity;

        public string Area => area;

        public bool Pending { get; set; }

        public AirAt Air(WorldPoint at) => new(0.25, 12);

        public WaterAt Water(WorldPoint at) => at.Z < Depth && at.X >= From ? new WaterAt(Depth - at.Z, Current.X, Current.Y, 0) : default;

        public FireAt Fire(WorldPoint at) => default;

        public IReadOnlyList<double?> Shock(WorldPoint from, double reach, IReadOnlyList<WorldPoint> feet) => [.. feet.Select(_ => (double?)null)];

        public double SeenThrough(WorldPoint from, WorldPoint to) => Seen;
    }

    private static ModuleSet Load(TempModules scratch, string flows = DefaultFlows, bool valid = true, string rounds = "")
    {
        string dir = scratch.Module("brewery", "campaign", requires: TempModules.Require("classic", "^0.1.0"));
        File.WriteAllBytes(Path.Combine(dir, "brick.png"), TestFiles.SolidPng(4, 4, 120, 70, 60));
        File.WriteAllBytes(Path.Combine(dir, "cooper.png"), TestFiles.SolidPng(24, 16, 90, 90, 60));
        scratch.Write("brewery/module.json", $$"""
            { "format": 1, "id": "brewery", "kind": "campaign", "version": "0.1.0", "title": "Brewery", "requires": [{{TempModules.Require("classic", "^0.1.0")}}, {{TempModules.Require("placeholder-art", "^0.1.0")}}], "provenance": "Test fixture.", "scripts": { "files": ["scripts/cellar.ts"] } }
            """);
        const string script = """
            command("light-stove", () => { op({ op: "set_smoke", id: "stove", heat: 60, smoke: 1.5, fx: "brewery:embers", seconds: 2 }); });
            command("burst-pipe", () => { op({ op: "set_water", id: "pipe", pos: [1.5, 0.5, 1], rate: 40 }); });
            command("kick-ash", () => { op({ op: "puff_smoke", pos: [1.5, 0.5, 0.5], smoke: 12 }); });
            command("sniff-air", () => {
              const air = world.air_at([1.5, 0.5, 1.5]), water = world.water_at([1.5, 0.5, 0.1]);
              say(`smoke ${air.smoke} warmth ${air.warmth} deep ${water.depth} east ${water.flow.x} clear ${world.seen_through([0.5, 0.5, 1.5], [5.5, 0.5, 1.5])} seen ${world.in_sight([0.5, 0.5, 1.5], [5.5, 0.5, 1.5])}`);
            });
            """;
        scratch.Write("brewery/scripts/cellar.ts", script);
        scratch.Write("brewery/scripts/out/cellar.js", script);
        scratch.Write("brewery/all.json", $$"""
            [
              { "type": "asset", "id": "brick", "media": "image", "file": "brick.png" },
              { "type": "surface_set", "id": "set", "surfaces": { "brick": { "texture": "brick", "density": 1800 }, "oak": { "texture": "brick", "density": 600 } } },
              { "type": "fx", "id": "embers", "name": "Embers", "lights": [{ "color": "#ff8a34", "intensity": 2, "range": 4 }] },
              { "type": "event", "id": "vat_bursts", "kind": "set_flows", "water": [{ "id": "vat", "pos": [2.5, 0.5, 1], "rate": 25, "seconds": 3 }], "pours": [{ "pos": [2.5, 0.5, 0.5], "litres": 300 }], "text": "The vat bursts." },
              { "type": "event", "id": "gutter_leaks", "kind": "set_flows", "area": "attic", "pours": [{ "pos": [0.5, 0.5, 0.5], "size": [1, 1, 0.5], "litres": 80 }] },
              { "type": "body", "id": "walker", "name": "Walker", "faction": "party", "step_ms": 500, "radius": 0.3, "height": 1.7, "actions": ["throw_hook", "loose_bolt"] },
              { "type": "timed_action", "id": "throw_hook", "name": "Throw Hook", "effect_ms": "50", "target": { "shape": "line", "range": 8 } },
              { "type": "timed_action", "id": "loose_bolt", "name": "Loose Bolt", "effect_ms": "50", "target": { "shape": "line", "range": 8, "aim": "crosshair", "require_target": false, "vertical_assist_deg": 40 } },
              { "type": "body", "id": "cooper", "name": "Cooper", "faction": "foe", "step_ms": 500, "radius": 0.3, "height": 1.7 },
              { "type": "asset", "id": "cooper_sheet", "media": "sheet", "file": "cooper.png", "frame_size": [8, 16], "faces": "right", "height": 1.7, "animations": { "idle": { "frames": [0], "fps": 4, "loop": true }, "walk": { "frames": [1, 2], "fps": 6, "loop": true } } },
              { "type": "figure", "id": "cooper_figure", "body": "cooper", "sprite": "cooper_sheet" },
              {
                "type": "area", "id": "cellar", "name": "Cellar", "renderer": "voxels", "clock": { "mode": "real_time" },
                "continuous": { "body_radius": 0.25, "body_height": 1.7, "eye_height": 1.5, "walk_speed": 4, "strafe_speed": 4 },
                "voxels": { "surfaces": "set", "walls": "brick", "floors": "brick", "doors": "oak", "resolution": 8, "ceiling": 24, "door_height": 16, "cell_size": 1, "eye_height": 1.5, "breakable": true },
                {{flows}}
                "map": ["+--+--+--+--+--+--+", "|                 |", "+--+--+--+--+--+--+"],
                "entries": { "start": { "at": [0, 0], "pos": [0.5, 0.5, 0], "facing": "east", "yaw": 90 } }
              },
              {
                "type": "area", "id": "loft", "name": "Loft", "renderer": "voxels", "clock": { "mode": "real_time" },
                "voxels": { "surfaces": "set", "walls": "brick", "floors": "brick", "resolution": 8 },
                "flows": { "smoke": {} },
                "map": ["+--+--+--+--+--+--+", "|                 |", "+--+--+--+--+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "area", "id": "attic", "name": "Attic", "renderer": "voxels", "clock": { "mode": "real_time" },
                "voxels": { "surfaces": "set", "walls": "brick", "floors": "brick", "resolution": 8 },
                "flows": { "water": {}, "wading": { "from": 0 } },
                "map": ["+--+--+", "|     |", "+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              { "type": "tactics", "id": "cellar_people", "area": "cellar", "bodies": [
                { "id": "party", "body": "walker", "name": "Brewer", "party": true },
                { "id": "cooper", "body": "cooper", "name": "Cooper", "at": [5, 0], "pos": [5.5, 0.5, 0]{{rounds}} } ] },
              { "type": "tactical_behavior", "id": "rounds", "name": "Rounds", "think_ms": 200, "sight": 1, "start": "go", "states": { "go": { "do": "patrol" } } },
              {
                "type": "generator", "id": "brewhouse", "size": [9, 6],
                "terrain": { "rock": { "glyph": "#", "solid": true }, "floor": { "glyph": "." } },
                "layers": [
                  { "id": "room", "step": "rooms", "count": "1", "width": [6, 6], "height": [4, 4], "terrain": "floor" },
                  { "id": "entry", "step": "place", "feature": "entry" },
                  { "id": "stove", "step": "place", "feature": "stove", "count": "2" },
                  { "id": "pipe", "step": "place", "feature": "pipe", "count": "1" },
                  { "id": "vat", "step": "place", "feature": "vat", "count": "1" } ],
                "emit": {
                  "view": "first_person",
                  "area": {
                    "renderer": "voxels", "clock": { "mode": "real_time" },
                    "continuous": { "body_radius": 0.25, "body_height": 1.7, "eye_height": 1.5, "walk_speed": 4, "strafe_speed": 4 },
                    "voxels": { "surfaces": "brewery:set", "walls": "brick", "floors": "brick", "resolution": 8, "ceiling": 24, "cell_size": 1, "eye_height": 1.5 },
                    "flows": { "smoke": { "settles": 90 }, "wading": { "speed": 0.5 } }
                  },
                  "entries": { "start": "entry" },
                  "flows": {
                    "smoke": { "stove": { "heat": 40, "smoke": 1, "height": 0.75, "fx": "brewery:embers" } },
                    "water": { "pipe": { "id": "main", "rate": 30, "on": false } },
                    "fills": { "vat": { "size": [0.5, 0.5, 1], "height": 0.25 } }
                  }
                }
              },
              { "type": "campaign", "id": "run", "name": "Run", "clock": { "step_ms": 50 }, "party": { "min": 1, "max": 4 }, "start": { "area": "cellar", "entry": "start" } }
            ]
            """);
        ModuleSet set = ModuleLoader.Load(dir, [Path.Combine(Rules.RepositoryRoot, "modules")]);
        Assert.True(set.IsValid == valid, string.Join("\n", set.Diagnostics.Select(d => $"{d.JsonPath}: {d.Message}")));
        return set;
    }

    private const string DefaultFlows = """
        "flows": {
          "smoke": { "sources": [{ "id": "stove", "pos": [2.5, 0.5, 0.5], "heat": 20, "smoke": 0.2, "on": false }] },
          "water": { "fills": [{ "min": [3, 0, 0], "max": [6, 1, 0.5] }] },
          "wading": { "from": 0.1, "to": 1, "speed": 0.4 }
        },
        """;

    private static CampaignRunner Start(ModuleSet set, IEngineContext? engine = null, bool host = false)
    {
        RuleSet rules = set.Rules!;
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, rules.OfType(DefinitionTypes.Campaign).Single(definition => definition.Id == "run"), [Hero(set)], seed: 1)) { HostFillsVoxels = host };
        if (engine is not null)
        {
            runner.SpatialBackend = new EngineSpatialBackend(engine.Spatial);
        }

        runner.Begin(DeterministicRandom.Shared);
        return runner;
    }

    private static Character Hero(ModuleSet set)
    {
        using TempModules scratch = new();
        string path = Path.Combine(scratch.Root, "hero.json");
        Assert.Equal(TalesCli.Ok, TalesCli.Run(
            ["character", "new", "--module", "modules/classic", "--class", "fighter", "--race", "human", "--name", "Ada", "--attributes", "str=16,dex=13,con=15,int=10,wis=9,cha=11", "--seed", "2", "--out", path],
            new StringWriter(),
            Rules.RepositoryRoot));
        return CharacterFile.Read(path, set, [])!;
    }

    private static string Say(CampaignRunner runner, string command) =>
        string.Join("\n", runner.Execute(command, DeterministicRandom.Shared).Select(fact => fact.Describe()));

    [Fact]
    public void WhatPlayTurnsOnIsSavedAndGoesOutByItself()
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch);
        CampaignRunner runner = Start(set);
        Definition area = runner.State.Area;
        FlowState flows = FlowsDomain.StateOf(runner.State.Domains);
        Assert.False(Assert.Single(flows.SmokeIn(area)).RunsAt(0));

        Say(runner, "light-stove");
        Say(runner, "burst-pipe");
        long now = runner.State.Clock.ElapsedMs;
        SmokeEmitter stove = Assert.Single(flows.SmokeIn(area));
        Assert.Equal((60, 1.5, 2.5, true, false), (stove.Heat, stove.Smoke, stove.Box.X, stove.RunsAt(now), stove.RunsAt(now + 2000)));
        Assert.Equal("brewery:embers", stove.Fx);
        Assert.Equal(40, Assert.Single(flows.WaterIn(area)).Rate);

        byte[] cell = [.. Enumerable.Range(1, AreaFlowState.StandingCell).Select(part => (byte)part)];
        flows.Keep = () => flows.For(area).Standing = cell;
        List<ModuleDiagnostic> problems = [];
        CampaignState? loaded = SaveFile.Read(Encoding.UTF8.GetBytes(SaveFile.ToJson(runner.State, set)), "save.json", set, problems);
        Assert.True(loaded is not null && problems.Count == 0, string.Join("\n", problems.Select(problem => problem.Message)));
        FlowState again = FlowsDomain.StateOf(loaded.Domains);
        Assert.Equal(stove, Assert.Single(again.SmokeIn(area)));
        Assert.Equal(flows.WaterIn(area), again.WaterIn(area));
        Assert.Equal(cell, again.For(area).Standing!);
        Assert.Contains("smoke stove", Say(new CampaignRunner(set.Rules!, loaded), "flows"), StringComparison.Ordinal);
    }

    [Fact]
    public void AnEventDoesWhatTheOperationsDo()
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch);
        CampaignRunner runner = Start(set, host: true);
        string told = string.Join("\n", runner.RunEvent(set.Rules!.Find(DefinitionTypes.Event, "brewery:vat_bursts", out _)!, DeterministicRandom.Shared).Select(fact => fact.Describe()));
        Assert.Contains("The vat bursts.", told, StringComparison.Ordinal);
        FlowState flows = FlowsDomain.StateOf(runner.State.Domains);
        Assert.Equal(25, Assert.Single(flows.WaterIn(runner.State.Area)).Rate);
        Assert.Equal(300, Assert.Single(flows.For(runner.State.Area).Pours).Litres);
        Say(runner, "kick-ash");
        Assert.Equal(12, Assert.Single(flows.For(runner.State.Area).Puffs).Smoke);
    }

    [Fact]
    public void WhatIsPouredInElsewhereWaitsThereInTheSaveToo()
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch);
        CampaignRunner runner = Start(set, host: true);
        Definition attic = set.Rules!.Find(DefinitionTypes.Area, "brewery:attic", out _)!;
        runner.RunEvent(set.Rules!.Find(DefinitionTypes.Event, "brewery:gutter_leaks", out _)!, DeterministicRandom.Shared);
        WaterPour poured = new(new FlowBox(0.5, 0.5, 0.5, 1, 1, 0.5), 80);
        Assert.Equal([poured], FlowsDomain.StateOf(runner.State.Domains).For(attic).Pours);

        List<ModuleDiagnostic> problems = [];
        CampaignState? loaded = SaveFile.Read(Encoding.UTF8.GetBytes(SaveFile.ToJson(runner.State, set)), "save.json", set, problems);
        Assert.True(loaded is not null && problems.Count == 0, string.Join("\n", problems.Select(problem => problem.Message)));
        Assert.Equal([poured], FlowsDomain.StateOf(loaded.Domains).For(attic).Pours);
    }

    [Theory]
    [InlineData("""[]""", "flows")]
    [InlineData("""{ "brewery:cellar": 3 }""", "flows['brewery:cellar']")]
    [InlineData("""{ "brewery:cellar": { "smoke": 3 } }""", "smoke")]
    [InlineData("""{ "brewery:cellar": { "smoke": [{ "id": "stove", "pos": [1, 2], "heat": 5 }] } }""", "smoke[0]")]
    [InlineData("""{ "brewery:cellar": { "water": [{ "pos": [1, 0, 1], "rate": 5 }] } }""", "water[0]")]
    [InlineData("""{ "brewery:cellar": { "water": [{ "id": "pipe", "pos": [1, 0, 1], "rate": "much" }] } }""", "water[0]")]
    [InlineData("""{ "brewery:cellar": { "pours": [{ "pos": [1, 0, 1] }] } }""", "pours[0]")]
    [InlineData("""{ "brewery:cellar": { "standing": 7 } }""", "standing")]
    [InlineData("""{ "brewery:cellar": { "standing": "not base64" } }""", "standing")]
    [InlineData("""{ "brewery:cellar": { "standing": "AQID" } }""", "standing")]
    [InlineData("""{ "brewery:cellar": { "air": 7, "air_at": 50 } }""", "air")]
    [InlineData("""{ "brewery:cellar": { "air": "AQID", "air_at": 50 } }""", "air")]
    [InlineData("""{ "brewery:cellar": { "air": "AAAAAAAAAAAAAAAA" } }""", "air_at")]
    [InlineData("""{ "brewery:cellar": { "air": "AAAAAAAAAAAAAAAA", "air_at": null } }""", "air_at")]
    [InlineData("""{ "brewery:cellar": { "air": "AAAAAAAAAAAAAAAA", "air_at": 1.5 } }""", "air_at")]
    public void ADamagedSaveGoesOnWithoutWhatIsDamaged(string flows, string path)
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch);
        CampaignRunner runner = Start(set);
        Definition area = runner.State.Area;
        Say(runner, "burst-pipe");
        JsonNode save = JsonNode.Parse(SaveFile.ToJson(runner.State, set))!;
        JsonObject features = Assert.Single(Within(save), node => node.ContainsKey("flows"));
        features["flows"] = JsonNode.Parse(flows);

        List<ModuleDiagnostic> problems = [], warnings = [];
        CampaignState? loaded = SaveFile.Read(Encoding.UTF8.GetBytes(save.ToJsonString()), "save.json", set, problems, warnings);
        Assert.True(loaded is not null && problems.Count == 0, string.Join("\n", problems.Select(problem => problem.Message)));
        Assert.EndsWith(path, Assert.Single(warnings).JsonPath, StringComparison.Ordinal);
        FlowState state = FlowsDomain.StateOf(loaded.Domains);
        Assert.Empty(state.WaterIn(area));
        Assert.Null(state.For(area).Standing);
        Assert.Null(state.For(area).Air);

        static IEnumerable<JsonObject> Within(JsonNode? node) => node switch
        {
            JsonObject fields => fields.SelectMany(field => Within(field.Value)).Prepend(fields),
            JsonArray items => items.SelectMany(Within),
            _ => [],
        };
    }

    [Fact]
    public void ADryFloorSlowsNobody()
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch);
        CampaignRunner runner = Start(set);
        Definition attic = set.Rules!.Find(DefinitionTypes.Area, "brewery:attic", out _)!;
        StillFlows flows = new("brewery:attic");
        runner.Flows = flows;
        WorldPoint feet = new("brewery:attic", 0.5, 0.5, 0);
        Assert.Equal(1, FlowsDomain.Wading(runner, attic, feet).Speed);
        flows.Depth = 0.2;
        Assert.InRange(FlowsDomain.Wading(runner, attic, feet).Speed, 0.8, 0.95);
    }

    [Fact]
    public void ThickSmokeHidesAndDeepWaterSlowsWhoeverIsInIt()
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch);
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignRunner runner = Start(set, engine);
            Assert.Contains("smoke 0 warmth 0 deep 0 east 0 clear 1 seen true", Say(runner, "sniff-air"), StringComparison.Ordinal);
            Assert.Contains("can see Cooper", Say(runner, "sight cooper"), StringComparison.Ordinal);

            StillFlows flows = new(Cellar) { Seen = 0.05 };
            runner.Flows = flows;
            Assert.Contains("smoke 0.25 warmth 12 deep 0 east 0 clear 0.05 seen false", Say(runner, "sniff-air"), StringComparison.Ordinal);
            Assert.Contains("smoke is in the way", Say(runner, "sight cooper"), StringComparison.Ordinal);
            Assert.Contains("smoke is in the way", Say(runner, "sight cooper party"), StringComparison.Ordinal);
            flows.Seen = 0.5;
            Assert.Contains("can see Cooper", Say(runner, "sight cooper"), StringComparison.Ordinal);

            double dry = Walked(runner);
            flows.Depth = 0.55;
            double knee = Walked(runner);
            flows.Depth = 1.4;
            double chest = Walked(runner);
            Assert.True(knee < dry * 0.8 && chest < knee * 0.8, $"walked {dry:0.00} dry, {knee:0.00} knee deep, {chest:0.00} chest deep");
            Assert.Contains("deep 1.3 east 0.5", Say(runner, "sniff-air"), StringComparison.Ordinal);
            runner.DisposeSpatial();
        });

        static double Walked(CampaignRunner runner)
        {
            ContinuousPoseState pose = ContinuousWorldDomain.StateOf(runner.State.Domains);
            (pose.X, pose.Y, pose.Z, pose.Yaw) = (0.5, 0.5, 0, 90);
            Say(runner, "hold forward");
            for (int i = 0; i < 10; i++)
            {
                runner.Advance(50, DeterministicRandom.Shared);
            }

            Say(runner, "release forward");
            double far = pose.X - 0.5;
            runner.Advance(500, DeterministicRandom.Shared);
            return far;
        }
    }

    private const string Carrying = """
        "flows": { "water": {}, "wading": { "from": 0, "to": 1, "speed": 0.5, "carries": 0.5 } },
        """;

    /// <summary>Whoever a current takes along glides without walking, and goes on from where they are drawn when it takes them in the middle of a step.</summary>
    [Fact]
    public void WhoeverIsCarriedGlidesAndDoesNotWalk()
    {
        using TempModules scratch = new();
        Load(scratch, Carrying);
        string modules = Path.Combine(Rules.RepositoryRoot, "modules");
        List<string> packs = [];
        foreach (string dir in new[] { Path.Combine(scratch.Root, "brewery"), Path.Combine(modules, "classic"), Path.Combine(modules, "placeholder-art") })
        {
            packs.Add(Path.Combine(scratch.Root, Path.GetFileName(dir) + ".rpak"));
            (int code, string printed) = CampaignTests.Run(scratch, "module", "pack", dir, "--output", packs[^1], "--modules", modules);
            Assert.True(code == 0, printed);
        }

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => packs.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            session.Refresh();
            ModuleSet set = library.Load(session.Campaigns.Single(campaign => campaign.Bundle.Contains("brewery", StringComparison.Ordinal)).Bundle, []);
            CampaignRunner runner = Start(set, engine);
            StillFlows flows = new(Cellar) { Current = (-2, 0) };
            runner.Flows = flows;
            SceneIds ids = new();
            using SceneArt art = new(engine, library);
            using SceneRenderers renderers = GameRenderers.BuiltIn().Open(new SceneServices(engine, ids, art));
            using EnvironmentalFx around = new(engine, ids);
            using CombatChoreography fx = new(engine, ids, around, art.TextureFor);
            using Appearance shot = engine.Graphics.CreatePrimitive(new PrimitiveAppearanceRequest(PrimitiveGeometry.Cube, false, new Color(1f, 1f, 0f, 1f)));
            using TacticalFigures figures = new(engine, ids, renderers, fx, (_, _) => { }, shot, shot);
            Definition area = runner.State.Area;
            AreaScene scene = GameAreaScene.Create(set.Rules!, set, runner, area, AreaViewMode.FirstPerson, false, runner.Lighting.EvaluateLighting(area));
            TacticalBody cooper = TacticsDomain.StateOf(runner.State.Domains).Areas[Cellar]["cooper"];
            const double step = 0.5;
            const int thinkMs = 200, frameMs = 50;

            runner.Advance(frameMs, DeterministicRandom.Shared);
            Show();
            double before = cooper.WorldX!.Value;
            flows.Depth = 1;
            runner.Advance(frameMs, DeterministicRandom.Shared);
            Show();
            Assert.True(cooper.WorldX < before, "the current took nobody");
            Assert.Equal("idle", figures.StandingOf("cooper"));

            // A step of its own, and the current in the middle of it.
            flows.Depth = 0;
            runner.Advance(thinkMs, DeterministicRandom.Shared);
            Show();
            double from = Drawn();
            Assert.Equal(cooper.WorldX!.Value, from, 0.001);
            cooper.SetWorldPose(from - step, cooper.WorldY!.Value, cooper.WorldZ!.Value, 270);
            Show();
            Assert.Equal("walk", figures.StandingOf("cooper"));
            flows.Depth = 1;
            runner.Advance(frameMs, DeterministicRandom.Shared);
            Assert.True(cooper.WorldX < from - step, "the current took nobody");
            Show();
            Assert.Equal(from - (step * frameMs / thinkMs), Drawn(), 0.01);
            Assert.Equal("walk", figures.StandingOf("cooper"));
            runner.DisposeSpatial();

            void Show() => figures.Show(scene, [], (_, _) => 0f, Vector3.Zero, Vector3.UnitZ);
            double Drawn() => figures.DrawnAt("cooper", runner.State.Clock.ElapsedMs)!.Value.Ground.X;
        });
    }

    /// <summary>A current takes whoever stands in it along, the party and a foe alike, as deep and as fast as it is, until a wall stops them.</summary>
    [Fact]
    public void ACurrentCarriesWhoeverStandsInIt()
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch, Carrying);
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignRunner runner = Start(set, engine);
            StillFlows flows = new(Cellar);
            runner.Flows = flows;
            const double pace = 1, tolerance = 0.12, fromWall = 0.4;

            flows.Current = (2 * pace, 0);
            Assert.Equal((0, 0), Drifted(runner, seconds: 1));

            flows.Depth = 1;
            (double party, double cooper) = Drifted(runner, seconds: 1);
            Assert.InRange(party, pace - tolerance, pace + tolerance);
            Assert.InRange(cooper, pace - tolerance, pace + tolerance);

            flows.Depth = 0.5;
            (party, cooper) = Drifted(runner, seconds: 1);
            Assert.InRange(party, (pace / 2) - tolerance, (pace / 2) + tolerance);
            Assert.InRange(cooper, (pace / 2) - tolerance, (pace / 2) + tolerance);

            // Hardly any current is none, and the wall at the end holds against any.
            (flows.Depth, flows.Current) = (1, (WadingRules.Still * 0.9, 0));
            Assert.Equal((0, 0), Drifted(runner, seconds: 1));
            flows.Current = (4, 0);
            (party, cooper) = Drifted(runner, seconds: 4);
            Assert.InRange(3.5 + cooper, 6 - fromWall, 6);
            Assert.InRange(party, 3, 6 - 0.5);

            // Whoever leaves the water stands still at once.
            flows.Depth = 0;
            double x = Party(runner).X;
            runner.Advance(500, DeterministicRandom.Shared);
            Assert.Equal(x, Party(runner).X, 0.05);
            runner.DisposeSpatial();
        });
    }

    /// <summary>Whoever a current takes against someone comes to rest beside them, not inside them, whichever of the two is the player.</summary>
    [Theory]
    [InlineData(4)]
    [InlineData(-4)]
    public void WhoeverIsCarriedStopsAtWhoeverStandsInTheirWay(double current)
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch, Carrying);
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignRunner runner = Start(set, engine);
            StillFlows flows = new(Cellar) { Depth = 1, Current = (current, 0) };
            runner.Flows = flows;
            const double radii = 0.6, tolerance = 0.05;
            Drifted(runner, seconds: 4);
            Assert.Equal(radii, Cooper(runner).WorldX!.Value - Party(runner).X, tolerance);

            // Nor does a wall beside them turn the one who slides past into the other.
            TacticalBody cooper = Cooper(runner);
            (Party(runner).X, Party(runner).Y) = (current > 0 ? 5.6 : 0.4, 0.65);
            cooper.SetWorldPose(3.5, 0.3, 0, 90);
            Steps(runner, 4);
            Assert.InRange(Math.Sqrt(Math.Pow(cooper.WorldX!.Value - Party(runner).X, 2) + Math.Pow(cooper.WorldY!.Value - Party(runner).Y, 2)), radii - 0.01, radii + 0.2);
            Drifted(runner, seconds: 4);

            // They come apart again as soon as the water lets them.
            flows.Current = (-current, 0);
            Steps(runner, 4);
            Assert.Equal(radii, Cooper(runner).WorldX!.Value - Party(runner).X, tolerance);
            Assert.True(current > 0 ? Party(runner).X < 1 : Cooper(runner).WorldX > 5, $"at {Party(runner).X:0.00} and {Cooper(runner).WorldX:0.00}");
            runner.DisposeSpatial();
        });
    }

    /// <summary>Water that runs over an edge takes a foe over it, and they land on the floor below, dry as it is.</summary>
    [Fact]
    public void WhoeverIsCarriedOverAnEdgeFalls()
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch, Carrying);
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignRunner runner = Start(set, engine);
            const double edge = 3, high = 1.2;
            runner.Flows = new StillFlows(Cellar) { Depth = high + 1, From = edge, Current = (-4, 0) };
            TacticalBody cooper = Cooper(runner);
            cooper.SetWorldPose(edge + 0.1, 0.5, high, 90);
            Steps(runner, 0.1);
            Assert.True(cooper.WorldX < edge && cooper.WorldZ > high / 2, $"at {cooper.WorldX:0.00}, {cooper.WorldZ:0.00} high");

            // Saved in the air, they come down in the loaded game too.
            List<ModuleDiagnostic> problems = [];
            CampaignState? saved = SaveFile.Read(Encoding.UTF8.GetBytes(SaveFile.ToJson(runner.State, set)), "save.json", set, problems);
            Assert.Empty(problems);
            ComesDown();
            IAreaFlows flows = runner.Flows;
            runner = new CampaignRunner(set.Rules!, saved!) { SpatialBackend = new EngineSpatialBackend(engine.Spatial), Flows = flows };
            cooper = Cooper(runner);
            Assert.True(cooper.WorldX < edge && cooper.WorldZ > high / 2);
            ComesDown();

            void ComesDown()
            {
                Steps(runner, 1);
                Assert.InRange(cooper.WorldZ!.Value, -0.05, 0.05);
                double x = cooper.WorldX!.Value;
                Steps(runner, 0.5);
                Assert.Equal(x, cooper.WorldX!.Value, 0.02);
                runner.DisposeSpatial();
            }
        });
    }

    /// <summary>Nobody is carried where the area says nothing of it, nor while turns are taken.</summary>
    [Theory]
    [InlineData(DefaultFlows, false)]
    [InlineData(Carrying, true)]
    public void ACurrentCarriesNobodyUnlessItIsAskedToNorInTurns(string flows, bool turns)
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch, flows);
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignRunner runner = Start(set, engine);
            runner.Flows = new StillFlows(Cellar) { Depth = 1, Current = (2, 0) };
            if (turns)
            {
                TacticsPacingState pacing = TacticsDomain.StateOf(runner.State.Domains).Pacing;
                (pacing.TurnBased, pacing.Phase) = (true, "landing");
            }

            Definition cellar = runner.State.Area;
            Assert.False(FlowsDomain.Wading(runner, cellar, new WorldPoint(Cellar, 0.5, 0.5, 0)).Carried);
            Assert.True(FlowsDomain.Wading(runner, cellar, new WorldPoint(Cellar, 0.5, 0.5, 0)).Speed < 1);
            if (!turns)
            {
                Assert.Equal((0, 0), Drifted(runner, seconds: 1));
            }

            runner.DisposeSpatial();
        });
    }

    /// <summary>Wading with a current is quicker than against it, and against a strong one whoever wades goes backwards.</summary>
    [Fact]
    public void WhoeverWadesIsCarriedToo()
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch, Carrying);
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignRunner runner = Start(set, engine);
            StillFlows flows = new(Cellar) { Depth = 1, Current = (0, 0) };
            runner.Flows = flows;
            double still = Waded(1.5);
            flows.Current = (1, 0);
            double with = Waded(1.5);
            flows.Current = (-1, 0);
            double against = Waded(1.5);
            flows.Current = (-6, 0);
            double swept = Waded(4.5);
            const double tolerance = 0.12;
            Assert.InRange(with - still, 0.25 - tolerance, 0.25 + tolerance);
            Assert.InRange(still - against, 0.25 - tolerance, 0.25 + tolerance);
            Assert.True(swept < -0.2, $"went {swept:0.00}");
            runner.DisposeSpatial();

            double Waded(double from)
            {
                ContinuousPoseState pose = Party(runner);
                (pose.X, pose.Y, pose.Z, pose.Yaw, pose.Continuation) = (from, 0.5, 0, 90, default);
                Say(runner, "hold forward");
                Steps(runner, 0.5);
                Say(runner, "release forward");
                double far = pose.X - from;
                Steps(runner, 0.5);
                return far;
            }
        });
    }

    /// <summary>A foe on its rounds turns back at water it could not wade back out of, and struggles on when it stands in it.</summary>
    [Fact]
    public void WhoeverMindsHazardsKeepsOutOfWaterThatWouldSweepThemAway()
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch, Carrying, rounds: """, "behavior": "rounds", "waypoints": [[1.5, 0.5], [5.5, 0.5]]""");
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignRunner runner = Start(set, engine);
            const double shore = 3;
            StillFlows flows = new(Cellar) { Depth = 1, From = shore };
            runner.Flows = flows;

            // On dry ground the cooper walks two cells a second, in a metre of water one, and half of the current carries them.
            flows.Current = (1.8, 0);
            Assert.True(Farthest(from: 1.5, seconds: 3) > shore + 1);
            flows.Current = (2.4, 0);
            Assert.InRange(Farthest(from: 1.5, seconds: 3), shore - 0.6, shore);

            // Alone, the current would take them 1.2 cells further.
            Assert.InRange(Farthest(from: 3.8, seconds: 1), 3.8, 4.6);
            runner.DisposeSpatial();

            double Farthest(double from, double seconds)
            {
                TacticalBody cooper = Cooper(runner);
                cooper.SetWorldPose(from, 0.5, 0, 90);
                double far = from;
                for (double s = 0; s < seconds; s += 0.1)
                {
                    Steps(runner, 0.1);
                    far = Math.Max(far, cooper.WorldX!.Value);
                }

                return far;
            }
        });
    }

    private static ContinuousPoseState Party(CampaignRunner runner) => ContinuousWorldDomain.StateOf(runner.State.Domains);

    private static TacticalBody Cooper(CampaignRunner runner) =>
        TacticsDomain.StateOf(runner.State.Domains).Areas[Cellar]["cooper"];

    private static void Steps(CampaignRunner runner, double seconds)
    {
        const int step = 50;
        for (int ms = 0; ms < seconds * 1000; ms += step)
        {
            runner.Advance(step, DeterministicRandom.Shared);
        }
    }

    /// <summary>How far east the party and the cooper have gone, without a step of their own, from [0.5, 0.5] and [3.5, 0.5].</summary>
    private static (double Party, double Cooper) Drifted(CampaignRunner runner, double seconds)
    {
        ContinuousPoseState pose = Party(runner);
        TacticalBody cooper = Cooper(runner);
        (pose.X, pose.Y, pose.Z, pose.Yaw, pose.Continuation) = (0.5, 0.5, 0, 90, default);
        cooper.SetWorldPose(3.5, 0.5, 0, 90);
        Steps(runner, seconds);
        return (Math.Round(pose.X - 0.5, 2), Math.Round(cooper.WorldX!.Value - 3.5, 2));
    }

    /// <summary>What picks its own target finds nobody in smoke. A shot along the way the player looks still strikes whoever stands there.</summary>
    [Fact]
    public void NobodyIsAimedAtThroughSmokeButAFreeShotStillHits()
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch);
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignRunner runner = Start(set, engine);
            StillFlows flows = new(Cellar);
            runner.Flows = flows;
            const int level = 0, down = -30;

            flows.Seen = 0.05;
            TargetsFact hidden = Targets(runner);
            TargetsFact.Candidate cooper = Assert.Single(hidden.Candidates);
            Assert.Equal(("cooper", false, "smoke", null), (cooper.Body, cooper.Seen, cooper.BlockedBy, hidden.Chosen));
            Assert.False(Offered(runner));
            Assert.Contains("nothing in reach", Say(runner, "act throw_hook"), StringComparison.Ordinal);
            Assert.Contains("can't be seen past the smoke", Say(runner, "act throw_hook at cooper"), StringComparison.Ordinal);
            Assert.Equal("cooper", Struck(runner, "loose_bolt", level));
            Assert.Null(Struck(runner, "loose_bolt", down));

            flows.Seen = 0.5;
            Assert.Equal("cooper", Targets(runner).Chosen);
            Assert.True(Offered(runner));
            Assert.Equal("cooper", Struck(runner, "throw_hook", level));
            Assert.Equal("cooper", Struck(runner, "loose_bolt", down));
            runner.DisposeSpatial();
        });

        static TargetsFact Targets(CampaignRunner runner) =>
            runner.Execute("targets throw_hook", DeterministicRandom.Shared).OfType<TargetsFact>().Single();

        static bool Offered(CampaignRunner runner) => runner.Rules.Domains.Slices.Single(slice => slice.Key == "tactics").Project(new CampaignContext(runner, null, []))!["actions"]!.AsArray()
            .Single(action => (string?)action!["id"] == "throw_hook")!["targets"] is JsonArray { Count: > 0 };

        static string? Struck(CampaignRunner runner, string action, int pitch)
        {
            ContinuousWorldDomain.StateOf(runner.State.Domains).Pitch = pitch;
            runner.Execute($"act {action}", DeterministicRandom.Shared);
            return runner.Execute("wait 1s", DeterministicRandom.Shared).OfType<BodyHitFact>().SingleOrDefault()?.Struck;
        }
    }

    [Fact]
    public void SmokeHidesFromCellToCellToo()
    {
        using TempModules scratch = new();
        CampaignRunner runner = Start(Load(scratch));
        WorldPoint near = new("brewery:loft", 0, 0), far = new("brewery:loft", 5, 0);
        StillFlows flows = new("brewery:loft") { Seen = 0.5 };
        runner.Flows = flows;
        Assert.True(runner.World.InSight(near, far));
        flows.Seen = 0.1;
        Assert.False(runner.World.InSight(near, far));
        Assert.False(runner.World.Trace(near, far).Blocked);
    }

    [Theory]
    [InlineData("""{ "smoke": { "sources": [{ "id": "a", "pos": [0, 0, 0] }, { "id": "a", "pos": [1, 0, 0] }] } }""", "flows.smoke.sources[1].id")]
    [InlineData("""{ "smoke": { "color": "soot" } }""", "flows.smoke.color")]
    [InlineData("""{ "water": {}, "wading": { "carries": 1.5 } }""", "flows.wading.carries")]
    [InlineData("""{ "smoke": { "sight_threshold": 2 } }""", "flows.smoke.sight_threshold")]
    [InlineData("""{ "water": { "fills": [{ "min": [1, 0, 0], "max": [1, 1, 1] }] } }""", "flows.water.fills[0]")]
    [InlineData("""{ "smoke": { "settles": 0 } }""", "flows.smoke.settles")]
    [InlineData("""{ "wading": { "speed": -1 } }""", "flows.wading.speed")]
    public void AnAreaIsToldWhatIsWrongWithItsFlows(string flows, string path)
    {
        using TempModules scratch = new();
        Assert.EndsWith(path, Assert.Single(Load(scratch, $"\"flows\": {flows},", valid: false).Diagnostics).JsonPath, StringComparison.Ordinal);
    }

    [Fact]
    public void AGeneratorPutsThemWhereItsFeaturesStand()
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch);
        Definition generator = set.Rules!.Find(DefinitionTypes.Generator, "brewery:brewhouse", out _)!;
        GenCanvas canvas = GeneratorRunner.Run(set.Rules, new GenRequest(generator, 3), DeterministicRandom.Shared).Canvas;
        JsonObject flows = GenEmitter.Area(generator, canvas, "brewhouse_1")["flows"]!.AsObject();
        Assert.Equal(90, flows["smoke"]!["settles"]!.GetValue<double>());

        GenFeature[] stoves = [.. canvas.Features.Where(feature => feature.Kind == "stove")];
        JsonArray smoke = flows["smoke"]!["sources"]!.AsArray();
        Assert.Equal(2, smoke.Select(source => source!["id"]!.GetValue<string>()).Distinct().Count());
        Assert.Equal(
            stoves.Select(stove => (stove.X + 0.5, stove.Y + 0.5, 0.75)),
            smoke.Select(source => FlowBox.Point(JsonSerializer.SerializeToElement(source!["pos"]))));
        Assert.All(smoke, source => Assert.Equal("brewery:embers", source!["fx"]!.GetValue<string>()));
        Assert.Equal("main", Assert.Single(flows["water"]!["sources"]!.AsArray())!["id"]!.GetValue<string>());

        GenFeature vat = canvas.Features.Single(feature => feature.Kind == "vat");
        JsonNode fill = Assert.Single(flows["water"]!["fills"]!.AsArray())!;
        Assert.Equal((vat.X + 0.25, vat.Y + 0.25, 0.25), FlowBox.Point(JsonSerializer.SerializeToElement(fill["min"])));
        Assert.Equal((vat.X + 0.75, vat.Y + 0.75, 1.25), FlowBox.Point(JsonSerializer.SerializeToElement(fill["max"])));
    }

    [Fact]
    public void TheEngineRunsThemThroughTheRoomsAndTheWaterIsThereAgainAfterLeaving()
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch);
        string[] ids = ["classic", "placeholder-art"];
        foreach (string id in ids)
        {
            CampaignTests.Copy(Path.Combine(Rules.RepositoryRoot, "modules", id), Path.Combine(scratch.Root, id));
        }

        List<string> containers = [.. ids.Append("brewery").Select(id => EngineContentTests.Pack(Path.Combine(scratch.Root, id), scratch))];
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            ModuleSet packed = library.Load(library.NewestBundleOf("brewery")!, []);
            Assert.True(packed.IsValid, string.Join("\n", packed.Diagnostics.Select(d => d.Message)));
            CampaignRunner runner = Start(packed, engine, host: true);
            using SceneArt art = new(engine, library);
            using VoxelAreaRenderer renderer = new(new SceneServices(engine, new SceneIds(), art));
            Definition area = runner.State.Area;
            AreaScene scene = GameAreaScene.Create(packed.Rules!, packed, runner, area, AreaViewMode.FirstPerson, dark: false, runner.Lighting.EvaluateLighting(area));
            renderer.Show(scene, new SceneFacts([], []));

            IAreaFlows flows = Assert.IsAssignableFrom<IAreaFlows>(runner.Flows);
            Assert.Equal(Cellar, flows.Area);
            FlowState state = FlowsDomain.StateOf(runner.State.Domains);
            state.Keep!();
            byte[] standing = state.For(area).Standing!;
            Assert.NotEmpty(standing);

            renderer.Leave();
            Assert.Null(runner.Flows);
            Assert.Null(state.Keep);
            renderer.Show(scene, new SceneFacts([], []));
            state.Keep!();
            Assert.Equal(standing, state.For(area).Standing);
            renderer.Leave();
            runner.DisposeSpatial();
        });
    }
}
