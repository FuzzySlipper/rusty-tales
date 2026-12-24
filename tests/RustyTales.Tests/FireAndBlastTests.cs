using System.Text;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Flows;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation;
using RustyTales.Presentation.Scene;
using RustyTales.Presentation.Spatial;
using RustyTales.Sdk;
using BlastCharge = RustyTales.Core.Domains.Flows.BlastCharge;

namespace RustyTales.Tests;

/// <summary>Fire, charges and currents in voxel areas (#12500): a foundry whose data alone burns, bursts and sparks.</summary>
public sealed class FireAndBlastTests
{
    private const string Forge = "foundry:forge";
    private const decimal Whole = 100;

    /// <summary>What a host would answer, set by hand.</summary>
    private sealed class StillFlows : IAreaFlows
    {
        /// <summary>Kilowatts a square metre west of the door.</summary>
        public double Heat { get; set; }

        public string Area => Forge;

        public AirAt Air(WorldPoint at) => default;

        public WaterAt Water(WorldPoint at) => default;

        public FireAt Fire(WorldPoint at) => new(Heat > 0, at.X < 4 ? Heat : 0);

        public IReadOnlyList<double?> Shock(WorldPoint from, double reach, IReadOnlyList<WorldPoint> feet) =>
            [.. feet.Select(at => Math.Abs(at.X - from.X) <= reach ? Math.Abs(at.X - from.X) : (double?)null)];

        public double SeenThrough(WorldPoint from, WorldPoint to) => 1;
    }

    private const string Surfaces = """
        { "brick": { "texture": "brick", "density": 1800, "stands": 25 },
          "oak": { "texture": "brick", "density": 600, "stands": 8, "burns": { "like": "timber", "chars": "coal", "seconds": 40 } },
          "coal": { "texture": "brick", "density": 300, "stands": 4, "burns": { "like": "char" } },
          "iron": { "texture": "brick", "density": 7800, "conducts": true } }
        """;

    private const string Flows = """
        { "fire": { "hurts": { "from": 5, "every": 0.5, "operations": [{ "op": "damage", "track": "foundry-rules:hp", "amount": "3", "damage_type": "fire" }] },
                    "sources": [{ "id": "hearth", "pos": [0.5, 0.5, 0.5], "heat": 20, "on": false, "fx": "jet" }] },
          "blasts": { "throws": 3, "hurts": { "from": 10, "full": 60 } } }
        """;

    private static ModuleSet Load(TempModules scratch, string flows = Flows, string surfaces = Surfaces, string charge = """{ "kilograms": 0.5, "smoke": 40, "lights": 1 }""", bool valid = true)
    {
        scratch.Module("foundry-rules", "ruleset");
        scratch.Write("foundry-rules/rules.json", """
            [
              { "type": "attribute", "id": "aim", "name": "Aim", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "Hit Points", "min": 0, "max": "100", "from_levels": true },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["aim"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "smith", "name": "Smith", "levels": [{ "xp": 0, "hp": "100" }] },
              { "type": "action", "id": "shove", "name": "Shove", "cost": { "action": 1 }, "target": "enemy", "always": [{ "op": "damage", "track": "hp", "amount": "5" }] },
              { "type": "character", "id": "keg", "name": "Keg", "vitals": { "tracks": { "hp": "20" } }, "stats": { "aim": 1 }, "combat": { "actions": [{ "action": "shove" }] } },
              { "type": "character", "id": "guard", "name": "Guard", "vitals": { "tracks": { "hp": "100" } }, "stats": { "aim": 5 }, "combat": { "actions": [{ "action": "shove" }], "xp": 10 } },
              { "type": "combat", "id": "fight", "name": "Combat", "track": "hp", "round_seconds": 6, "budget": [{ "id": "action", "per_turn": 1 }], "initiative": "self.aim",
                "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat", "defeated": "self.hp <= 0", "dead": "never" }
            ]
            """);
        scratch.Module("foundry-art", "assets");
        string dir = scratch.Module("foundry", "campaign", requires: """{ "id": "foundry-rules", "version": "^0.1.0" }, { "id": "foundry-art", "version": "^0.1.0" }""");
        File.WriteAllBytes(Path.Combine(dir, "brick.png"), TestFiles.SolidPng(4, 4, 120, 70, 60));
        scratch.Write("foundry/all.json", $$"""
            [
              { "type": "asset", "id": "brick", "media": "image", "file": "brick.png" },
              { "type": "fx", "id": "jet", "name": "Jet", "particles": [{ "sprite": "brick" }] },
              { "type": "surface_set", "id": "set", "surfaces": {{surfaces}} },
              { "type": "character", "id": "ada", "name": "Ada", "vitals": { "tracks": { "hp": { "current": 100, "max": 100 } } }, "stats": { "aim": 10 },
                "progression": { "creation": "foundry-rules:standard", "levels": [{ "class": "foundry-rules:smith", "gain": 100 }], "experience": 0 }, "belongings": { "balances": { "gold": 0 } } },
              { "type": "event", "id": "keg_bursts", "kind": "blast", "radius": 3, "damage": "40", "charge": {{charge}} },
              { "type": "event", "id": "shell_bursts", "kind": "blast", "radius": 3, "damage": "40", "origin": [1.5, 0.5, 0.5], "charge": {{charge}} },
              { "type": "event", "id": "cable_falls", "kind": "shock", "pos": [1.5, 0.5, 0.1], "reach": 2, "operations": [{ "op": "damage", "track": "foundry-rules:hp", "amount": "7" }], "text": "The cable falls." },
              { "type": "event", "id": "lamp_falls", "kind": "set_flows", "fire": [{ "id": "hearth" }, { "id": "lamp", "pos": [2.5, 0.5, 0.2], "heat": 9, "seconds": 30 }],
                "flares": [{ "pos": [2.5, 0.5, 0.3], "size": [1, 1, 1] }], "douses": [{ "pos": [6.5, 0.5, 0.5], "size": [1, 1, 1], "litres": 20 }] },
              { "type": "body", "id": "smith_body", "name": "Smith", "faction": "party", "step_ms": 300, "radius": 0.3, "height": 1.7 },
              { "type": "body", "id": "guard_body", "name": "Guard", "faction": "guards", "step_ms": 300, "radius": 0.3, "height": 1.7 },
              { "type": "body", "id": "keg_body", "name": "Keg", "faction": "props", "step_ms": 1000, "radius": 0.3, "height": 1 },
              {
                "type": "area", "id": "forge", "name": "Forge", "renderer": "voxels", "clock": { "mode": "real_time" },
                "continuous": { "body_radius": 0.25, "body_height": 1.7, "eye_height": 1.5, "walk_speed": 4, "strafe_speed": 4 },
                "voxels": { "surfaces": "set", "walls": "brick", "floors": "brick", "doors": "oak", "resolution": 8, "ceiling": 24, "door_height": 16, "cell_size": 1, "eye_height": 1.5, "breakable": true },
                "flows": {{flows}},
                "map": ["+--+--+--+--+--+--+--+--+", "|           D        D  |", "+--+--+--+--+--+--+--+--+"],
                "doors": [{ "id": "gate", "at": [3, 0], "facing": "east", "locked": true, "blasts": true, "open_when": "false" }, { "id": "vault", "at": [6, 0], "facing": "east", "locked": true, "open_when": "false" }],
                "entries": { "start": { "at": [0, 0], "pos": [0.5, 0.5, 0], "facing": "east", "yaw": 90 } }
              },
              { "type": "tactics", "id": "forge_people", "area": "forge", "bodies": [
                { "id": "smith", "body": "smith_body", "party": true },
                { "id": "guard", "body": "guard_body", "pos": [2.5, 0.5, 0], "members": [{ "id": "m1", "character": "foundry-rules:guard", "name": "Guard" }] },
                { "id": "keg", "body": "keg_body", "pos": [5.5, 0.5, 0], "on_defeat": "keg_bursts", "members": [{ "id": "m1", "character": "foundry-rules:keg", "name": "Keg" }] } ] },
              { "type": "campaign", "id": "run", "name": "Run", "clock": { "step_ms": 50 }, "party": { "min": 1, "max": 1 }, "starting_party": ["ada"], "start": { "area": "forge", "entry": "start" } }
            ]
            """);
        ModuleSet set = ModuleLoader.Load(dir, [scratch.Root]);
        Assert.True(set.IsValid == valid, string.Join("\n", set.Diagnostics.Select(d => $"{d.JsonPath}: {d.Message}")));
        return set;
    }

    private static CampaignRunner Start(ModuleSet set, IEngineContext engine, IAreaFlows? flows, bool host = true)
    {
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 1))
        {
            SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            HostFillsVoxels = host,
        };
        runner.Begin(DeterministicRandom.Shared);
        runner.Flows = flows;
        return runner;
    }

    /// <summary>Plays in a foundry with a host whose answers are set by hand.</summary>
    private static void Play(Action<ModuleSet, CampaignRunner, StillFlows, AreaFlowState> play)
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch);
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            StillFlows flows = new();
            CampaignRunner runner = Start(set, engine, flows);
            play(set, runner, flows, FlowsDomain.StateOf(runner.State.Domains).For(runner.State.Area));
            runner.DisposeSpatial();
        });
    }

    private static IReadOnlyList<PlayFact> Run(CampaignRunner runner, string evt) =>
        runner.RunEvent(runner.Rules.Find(DefinitionTypes.Event, $"foundry:{evt}", out _)!, DeterministicRandom.Shared);

    private static IReadOnlyList<PlayFact> Wait(CampaignRunner runner, int ms) => runner.Advance(ms, DeterministicRandom.Shared);

    private static decimal Health(CampaignRunner runner, string body) =>
        runner.Execute("members", DeterministicRandom.Shared).OfType<MembersFact>().Single().Members.Single(member => member.Body == body).Tracks.Single(track => track.Id == "hp").Current!.Value;

    [Fact]
    public void FireHurtsWhoeverStandsInItsHeat() => Play((_, runner, flows, _) =>
    {
        flows.Heat = 4;
        Wait(runner, 1000);
        Assert.Equal(Whole, Health(runner, "smith"));
        flows.Heat = 12;
        Wait(runner, 1000);
        Assert.Equal((Whole - 6, Whole - 6), (Health(runner, "smith"), Health(runner, "guard")));
        Assert.Equal(20, Health(runner, "keg"));
    });

    [Fact]
    public void AFrontHurtsByItsPressureAndTheWindBehindItThrows() => Play((_, runner, _, state) =>
    {
        BlastFact went = Assert.Single(Run(runner, "shell_bursts").OfType<BlastFact>());
        Assert.Equal((0.5, 1.5), (went.Kilograms, went.X));
        BlastCharge charge = Assert.Single(state.Charges);
        Assert.Equal((0.5, 40, 1), (charge.Kilograms, charge.Smoke, charge.Lights));
        Assert.Equal(Whole, Health(runner, "guard"));

        // Halfway from what hurts to what does it all; under it; and only wind.
        state.Fronts.Add(new BlastFront("guard", charge, 35, 15));
        state.Fronts.Add(new BlastFront("smith", charge, 9, 5));
        state.Pushes.Add(new BlastPush("guard", charge, 3, 0));
        ContinuousPoseState pose = ContinuousWorldDomain.StateOf(runner.State.Domains);
        (double partyX, double guardX) = (pose.X, At(runner, "guard"));
        BlastHitFact hit = Assert.Single(Wait(runner, 1000).OfType<BlastHitFact>());
        Assert.Equal(("guard", "foundry:shell_bursts", 20m), (hit.Body, hit.Event, hit.Damage));
        Assert.Equal((Whole - 20, Whole), (Health(runner, "guard"), Health(runner, "smith")));
        Assert.InRange(At(runner, "guard") - guardX, 0.4, 0.9);
        Assert.Equal(partyX, pose.X, 3);

        state.Fronts.Add(new BlastFront("party", charge, 5, 30));
        state.Pushes.Add(new BlastPush("party", charge, 2.5, 0));
        BlastHitFact thrown = Assert.Single(Wait(runner, 1000).OfType<BlastHitFact>());
        Assert.Equal(("party", 0m), (thrown.Body, thrown.Damage));
        Assert.InRange(pose.X - partyX, 0.3, 0.7);
        Assert.Empty(state.Thrown);

        static double At(CampaignRunner runner, string who) => runner.World.Occupants(Forge).Single(one => one.Id == who).Pose.Point.X;
    });

    [Fact]
    public void WhatAFrontKillsGoesOffWhereItStood() => Play((_, runner, _, state) =>
    {
        Run(runner, "shell_bursts");
        BlastCharge first = Assert.Single(state.Charges);
        state.Charges.Clear();
        state.Fronts.Add(new BlastFront("keg", first, 80, 40));
        Wait(runner, 100);
        BlastCharge second = Assert.Single(state.Charges);
        Assert.Equal(("foundry:keg_bursts", "keg", 5.5), (second.Event.QualifiedId, second.By, second.At.X));
    });

    [Theory]
    [InlineData(false, Flows)]
    [InlineData(true, """{ "fire": {} }""")]
    public void WhereNoChargeCanRunTheRadiusSaysWhomItHurts(bool hosted, string flows)
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch, flows);
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            CampaignRunner runner = Start(set, engine, hosted ? new StillFlows() : null, hosted);
            BlastFact blast = Assert.Single(Run(runner, "shell_bursts").OfType<BlastFact>());
            Assert.Null(blast.Kilograms);
            Assert.Contains("guard", blast.HitBodies);
            Assert.InRange(Health(runner, "guard"), 1, Whole - 1);
            Assert.Empty(FlowsDomain.StateOf(runner.State.Domains).For(runner.State.Area).Charges);
            runner.DisposeSpatial();
        });
    }

    [Fact]
    public void ACurrentRunsThroughWhoeverItComesTo() => Play((_, runner, _, _) =>
    {
        IReadOnlyList<PlayFact> facts = Run(runner, "cable_falls");
        Assert.Equal(["guard", "party"], facts.OfType<ShockHitFact>().Select(hit => hit.Body).Order());
        Assert.Equal((Whole - 7, Whole - 7, 20m), (Health(runner, "smith"), Health(runner, "guard"), Health(runner, "keg")));
    });

    [Fact]
    public void WhatBurnsIsKeptAndDamagedPartsOfItAreLeftOut() => Play((set, runner, _, state) =>
    {
        Definition area = runner.State.Area;
        FlowState flows = FlowsDomain.StateOf(runner.State.Domains);
        Run(runner, "lamp_falls");
        long now = runner.State.Clock.ElapsedMs;
        Assert.Equal([("hearth", 20.0), ("lamp", 9.0)], flows.FireIn(area).Where(source => source.RunsAt(now)).Select(source => (source.Id, source.Heat)));
        FireBurst flare = Assert.Single(state.Flares);
        Assert.Equal((FireBurst.DefaultHeat, FireBurst.DefaultSeconds), (flare.Heat, flare.Seconds));
        Assert.Equal(20, Assert.Single(state.Douses).Litres);
        VoxelBox[] burning = [new(3, 0, 4, 2, 1, 3), new(40, 8, 1, 1, 1, 1)];
        flows.Keep = () => state.Burning = burning;

        string saved = SaveFile.ToJson(runner.State, set);
        FlowState again = Read(saved, []);
        Assert.Equal(flows.FireIn(area), again.FireIn(area));
        Assert.Equal(burning, again.For(area).Burning);

        JsonNode damaged = JsonNode.Parse(saved)!;
        JsonObject here = Assert.Single(Within(damaged), node => node.ContainsKey("burning"));
        here["burning"]!.AsArray()[0] = new JsonArray(1, 2, 3);
        here["burning"]!.AsArray().Add(new JsonArray(1, 2, 3, 4, 0, 4));
        here["fire"]!.AsArray().Single(source => (string?)source!["id"] == "lamp")!["heat"] = "hot";
        List<ModuleDiagnostic> warnings = [];
        again = Read(damaged.ToJsonString(), warnings);
        Assert.Equal(3, warnings.Count);
        Assert.Equal([burning[1]], again.For(area).Burning);
        Assert.Equal(["hearth"], again.FireIn(area).Select(source => source.Id));

        FlowState Read(string json, List<ModuleDiagnostic> warnings)
        {
            List<ModuleDiagnostic> problems = [];
            CampaignState? loaded = SaveFile.Read(Encoding.UTF8.GetBytes(json), "save.json", set, problems, warnings);
            Assert.True(loaded is not null && problems.Count == 0, string.Join("\n", problems.Select(problem => problem.Message)));
            return FlowsDomain.StateOf(loaded.Domains);
        }

        static IEnumerable<JsonObject> Within(JsonNode? node) => node switch
        {
            JsonObject fields => fields.SelectMany(field => Within(field.Value)).Prepend(fields),
            JsonArray items => items.SelectMany(Within),
            _ => [],
        };
    });

    [Fact]
    public void ALockedDoorStandsUnlessItSaysThatBlastsBreakIt() => Play((_, runner, _, _) =>
    {
        Definition area = runner.State.Area;
        AreaEdge gate = new(3, 0, Facing.East), vault = new(6, 0, Facing.East);
        Assert.Equal((false, true, false), (runner.Doors.Breaks(area, gate, byBlast: false), runner.Doors.Breaks(area, gate, byBlast: true), runner.Doors.Breaks(area, vault, byBlast: true)));
        Assert.False(runner.Doors.Break(area, vault, byBlast: true));
        Assert.True(runner.Doors.Break(area, gate, byBlast: true));
        Assert.False(runner.Doors.Breaks(area, gate, byBlast: true));
    });

    [Theory]
    [InlineData("""{ "fire": { "hurts": { "from": 0, "operations": [] } } }""", null, null, "flows.fire.hurts.from")]
    [InlineData("""{ "fire": { "sources": [{ "id": "a", "pos": [0, 0, 0] }, { "id": "a", "pos": [1, 0, 0] }] } }""", null, null, "flows.fire.sources[1].id")]
    [InlineData("""{ "blasts": { "hurts": { "from": 50, "full": 20 } } }""", null, null, "flows.blasts.hurts")]
    [InlineData("""{ "blasts": { "volume": -1 } }""", null, null, "flows.blasts.volume")]
    [InlineData(null, """{ "brick": { "texture": "brick", "stands": 0 }, "oak": { "texture": "brick" } }""", null, "surfaces.brick.stands")]
    [InlineData(null, """{ "brick": { "texture": "brick" }, "oak": { "texture": "brick", "burns": { "like": "timber", "chars": "ash" } } }""", null, "surfaces.oak.burns.chars")]
    [InlineData(null, """{ "brick": { "texture": "brick" }, "oak": { "texture": "brick", "burns": { "like": "steam" } } }""", null, "surfaces.oak.burns.like")]
    [InlineData(null, null, """{ "kilograms": 0 }""", "charge.kilograms")]
    public void AModuleIsToldWhatIsWrong(string? flows, string? surfaces, string? charge, string path)
    {
        using TempModules scratch = new();
        ModuleSet set = Load(scratch, flows ?? Flows, surfaces ?? Surfaces, charge ?? """{ "kilograms": 0.5 }""", valid: false);
        Assert.All(set.Diagnostics, problem => Assert.EndsWith(path, problem.JsonPath, StringComparison.Ordinal));
    }

    [Fact]
    public void AFloorBurnsAsItsOwnSurfaceAndNeverGoes() => Play((_, runner, _, _) =>
    {
        const string wood = "oak", stone = "brick";
        Dictionary<VoxelBlock, uint> slots = [];
        uint wall = Slot(new VoxelBlock(wood)), floor = Slot(new VoxelBlock(stone, Top: wood)), ceiling = Slot(new VoxelBlock(wood, Bottom: stone));
        VoxelMatters matters = new((Definition)((IDefinitionLookup)runner.Rules).Find("surface_set", "foundry:set")!, slots, Slot, breakable: true, burns: true);

        Assert.Equal((8000f, 600f), (matters[wall].Breaks.Pressure, matters[wall].Breaks.Density));
        Assert.Equal((default, default), (matters[floor].Breaks, matters[ceiling].Breaks));
        Assert.Equal(default, matters[ceiling].Burns);
        FireMatter burns = matters[floor].Burns;
        Assert.Equal(new VoxelBlock("coal", Top: "coal"), slots.Single(entry => entry.Value == burns.CharSlot).Key);
        Assert.Equal((FireRemains.Same, FireRemains.Nothing), (burns.Remains, matters[wall].Burns.Remains));

        // The slots of char are in the table with the rest, and what conducts weighs what its surface says.
        uint girder = Slot(new VoxelBlock("iron"));
        Assert.Equal((300f, 7800f), (matters.DensityOf(matters[wall].Burns.CharSlot), matters.DensityOf(girder)));
        Assert.Equal([girder], matters.Table.Conducting);
        Assert.Equal(slots.Count, (int)matters.Count);

        uint Slot(VoxelBlock block) => slots.TryGetValue(block, out uint slot) ? slot : slots[block] = (uint)slots.Count + 1;
    });

    [Fact]
    public void TheEngineTakesWhatIsLitAndSetOff()
    {
        using TempModules scratch = new();
        Load(scratch);
        string[] ids = ["foundry-rules", "foundry-art", "foundry"];
        List<string> containers = [.. ids.Select(id => EngineContentTests.Pack(Path.Combine(scratch.Root, id), scratch))];
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            ModuleSet packed = library.Load(library.NewestBundleOf("foundry")!, []);
            Assert.True(packed.IsValid, string.Join("\n", packed.Diagnostics.Select(d => d.Message)));
            CampaignRunner runner = Start(packed, engine, null);
            using SceneArt art = new(engine, library);
            using VoxelAreaRenderer renderer = new(new SceneServices(engine, new SceneIds(), art));
            Definition area = runner.State.Area;
            AreaScene scene = GameAreaScene.Create(packed.Rules!, packed, runner, area, AreaViewMode.FirstPerson, dark: false, runner.Lighting.EvaluateLighting(area));
            FlowState state = FlowsDomain.StateOf(runner.State.Domains);
            AreaFlowState here = state.For(area);
            here.Burning = [new VoxelBox(0, 0, 0, 2, 1, 2)];
            renderer.Show(scene, new SceneFacts([], []));
            IAreaFlows flows = Assert.IsAssignableFrom<IAreaFlows>(runner.Flows);

            Run(runner, "lamp_falls");
            Run(runner, "shell_bursts");
            Run(runner, "cable_falls");
            const float step = 0.05f, longEnough = 0.4f;
            for (float at = 0; at < longEnough; at += step)
            {
                renderer.Step(step);
            }

            Assert.Empty(here.Flares);
            Assert.Empty(here.Douses);
            Assert.Empty(here.Charges);
            Assert.InRange(flows.Fire(new WorldPoint(Forge, 7.5, 0.5, 1)).Heat, 0, 1);
            uint emitters = engine.Presentation.Read().ActiveEmitters;
            using EnvironmentalFx fx = new(engine, new SceneIds());
            fx.Show(packed.Rules!, packed, runner, area, Forge, art.TextureFor, false, runner.Lighting.EvaluateLighting(area), []);
            Assert.Equal(emitters + 1, engine.Presentation.Read().ActiveEmitters);
            Assert.Equal([null], flows.Shock(new WorldPoint(Forge, 7.5, 0.5, 1), 1, [new WorldPoint(Forge, 0.5, 0.5, 0)]));

            // A load and a way to another area close the rooms first, and the renderer leaves them after.
            runner.DisposeSpatial();
            Assert.Null(state.Keep);
            renderer.Step(step);
            renderer.Leave();
            Assert.Null(runner.Flows);
        });
    }
}
