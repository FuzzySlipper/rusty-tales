using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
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

/// <summary>
/// Focused tests for #12968 (cube_object figure without icon in SessionProjection)
/// and #12987-#12995 (area flow summary, cube-object water buoyancy, burning doors,
/// hydrostatic water breaks, area/runtime wind, thermal glass + clear slots,
/// unlit fuel covers, exterior smoke drift + steam sound, and push_voxels impulses).
/// </summary>
public sealed class VoxelFlowsAndPhysicsExtensionsTests
{
    private const string LightCrateCubeObject =
        """{"id":"wood_crate","cellSize":0.0625,"stands":"floor","surfaces":["oak"],"looks":[{"surface":0}],"bodies":[{"size":[4,4,4],"corner":[-2,0,-2],"runs":[[64,1]]}]}""";

    private const string HeavyCrateCubeObject =
        """{"id":"iron_crate","cellSize":0.0625,"stands":"floor","surfaces":["iron"],"looks":[{"surface":0}],"bodies":[{"size":[4,4,4],"corner":[-2,0,-2],"runs":[[64,1]]}]}""";

    private sealed class StubFlows(string area, FlowSummary summary) : IAreaFlows
    {
        public string Area => area;
        public bool Pending => false;
        public AirAt Air(WorldPoint at) => default;
        public WaterAt Water(WorldPoint at) => default;
        public FireAt Fire(WorldPoint at) => default;
        public FlowSummary Summary() => summary;
        public IReadOnlyList<double?> Shock(WorldPoint from, double reach, IReadOnlyList<WorldPoint> feet) =>
            [.. feet.Select(_ => (double?)null)];
        public double SeenThrough(WorldPoint from, WorldPoint to) => 1;
    }

    private static byte[] SilentWav(int sampleRate = 8000, int samples = 800)
    {
        int dataBytes = samples * 2;
        using MemoryStream ms = new();
        using BinaryWriter bw = new(ms, Encoding.ASCII, leaveOpen: true);
        bw.Write(Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(36 + dataBytes);
        bw.Write(Encoding.ASCII.GetBytes("WAVE"));
        bw.Write(Encoding.ASCII.GetBytes("fmt "));
        bw.Write(16);
        bw.Write((short)1);
        bw.Write((short)1);
        bw.Write(sampleRate);
        bw.Write(sampleRate * 2);
        bw.Write((short)2);
        bw.Write((short)16);
        bw.Write(Encoding.ASCII.GetBytes("data"));
        bw.Write(dataBytes);
        bw.Write(new byte[dataBytes]);
        bw.Flush();
        return ms.ToArray();
    }

    private static CampaignRunner StartRunner(ModuleSet set, ulong seed = 7)
    {
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed);
        return new CampaignRunner(rules, state);
    }

    [Fact]
    public void CubeObjectFigureWithoutIcon_ProjectsNullIconWithoutKeyNotFoundException()
    {
        using TempModules scratch = new();
        string repoModules = Path.Combine(Rules.RepositoryRoot, "modules");
        string dir = scratch.Module(
            "fig-icon-test",
            "campaign",
            requires: TempModules.Require("classic", "^0.1.0") + "," + TempModules.Require("test-art", "^0.1.0"));
        File.WriteAllText(Path.Combine(dir, "crate.cubeobject"), LightCrateCubeObject);
        scratch.Write("fig-icon-test/all.json", """
            [
              { "type": "asset", "id": "crate", "media": "cube_object", "file": "crate.cubeobject" },
              { "type": "character", "id": "hero", "name": "Hero", "race": "classic:human",
                "stats": { "str": 12, "dex": 10, "con": 10, "int": 10, "wis": 10, "cha": 10 },
                "vitals": { "tracks": { "hit_points": { "current": 10, "max": 10 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 10 }] } },
              { "type": "body", "id": "crate_body", "name": "Crate Body", "step_ms": 1000 },
              { "type": "figure", "id": "crate_fig", "body": "crate_body", "cube_object": "crate", "scale": 1.0 },
              { "type": "area", "id": "hall", "name": "Hall",
                "map": ["+--+--+", "|     |", "+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } } },
              { "type": "tactics", "id": "hall_tactics", "area": "hall",
                "bodies": [{ "id": "b1", "body": "crate_body", "name": "Crate", "at": [1, 0] }] },
              { "type": "campaign", "id": "run", "name": "Icon Test", "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"], "start": { "area": "hall", "entry": "start" } }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(dir, Rules.TestSearchPaths);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition crateAsset = rules.Find(DefinitionTypes.Asset, "fig-icon-test:crate", out _)!;
        Assert.Null(rules.PictureStill(crateAsset));

        List<string> containers = new[]
        {
            Path.Combine(repoModules, "classic"),
            Path.Combine(Rules.FixturesRoot, "test-art"),
            dir,
        }.Select(path => EngineContentTests.Pack(path, scratch)).ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("fig-icon-test", "1").Succeeded);

            JsonObject proj = SessionProjection.Build(session, (_, asset) => $"/{asset.QualifiedId}");
            Assert.Contains("Icon Test", proj.ToJsonString(), StringComparison.Ordinal);
        });
    }

    [Fact]
    public void FlowsSummary_Wind_FuelCovers_And_PushVoxels_WorkInHeadlessCoreAndSaveLoad()
    {
        using TempModules scratch = new();
        string repoModules = Path.Combine(Rules.RepositoryRoot, "modules");
        string dir = scratch.Module(
            "flows-ext",
            "campaign",
            requires: TempModules.Require("classic", "^0.1.0") + "," + TempModules.Require("test-art", "^0.1.0"));
        File.WriteAllBytes(Path.Combine(dir, "tex.png"), TestFiles.SolidPng(4, 4, 150, 150, 150));
        File.WriteAllBytes(Path.Combine(dir, "hiss.wav"), SilentWav());
        scratch.Write("flows-ext/module.json", """
            {
              "format": 1, "id": "flows-ext", "kind": "campaign", "version": "0.1.0", "title": "Flows Ext",
              "requires": [{ "id": "classic", "version": "^0.1.0" }, { "id": "test-art", "version": "^0.1.0" }],
              "provenance": "Test.",
              "scripts": { "files": ["scripts/main.ts"] }
            }
            """);
        scratch.Write("flows-ext/all.json", """
            [
              { "type": "asset", "id": "tex", "media": "image", "file": "tex.png" },
              { "type": "asset", "id": "hiss", "media": "audio", "file": "hiss.wav" },
              {
                "type": "surface_set", "id": "set",
                "surfaces": {
                  "stone": { "texture": "tex", "density": 2200 },
                  "oak": { "texture": "tex", "density": 500, "stands": 8, "burns": { "like": "timber", "chars": "charred" } },
                  "charred": { "texture": "tex", "density": 350, "stands": 4, "burns": { "like": "char" } },
                  "glass": { "texture": "tex", "density": 2500, "stands": 2.5, "alpha": 0.35, "clear": true, "burns": { "like": "glass" } }
                }
              },
              { "type": "character", "id": "hero", "name": "Hero", "race": "classic:human",
                "stats": { "str": 12, "dex": 10, "con": 10, "int": 10, "wis": 10, "cha": 10 },
                "vitals": { "tracks": { "hit_points": { "current": 20, "max": 20 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 20 }] } },
              {
                "type": "area", "id": "hall", "name": "Hall", "renderer": "voxels",
                "continuous": { "bounds": { "min": [0, 0, 0], "max": [4, 2, 3] }, "push_objects": true },
                "voxels": { "surfaces": "set", "walls": "stone", "floors": "stone", "doors": "oak", "resolution": 8, "ceiling": 16, "cell_size": 1, "breakable": true },
                "atmosphere": { "wind": { "vector": [2, 1, 0] } },
                "flows": {
                  "wind": [3, -1, 0],
                  "smoke": {},
                  "water": {},
                  "fire": {
                    "covers": [{ "pos": [1.5, 1.0, 0.1], "size": [1, 1, 0.3], "seconds": 15 }],
                    "steam_sound": { "sound": "hiss", "volume": 0.8, "range": 10 }
                  }
                },
                "map": ["+--+--+--+--+", "|           |", "+  +  +  +  +", "|           |", "+--+--+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              { "type": "campaign", "id": "run", "name": "Run", "party": { "min": 1, "max": 1 },
                "starting_party": ["hero"], "start": { "area": "hall", "entry": "start" } }
            ]
            """);
        scratch.Write("flows-ext/scripts/main.ts", """
            command("check-summary", () => {
              const s = world.flows_summary();
              op({ op: "emit_text", text: `SUM:${s.burning_voxels}:${s.burning_kw}:${s.smoke_grams}:${s.water_m3}:${s.water_moving_cells}:${s.hearths.length}` });
            });
            command("spill", () => {
              op({ op: "spill_fuel", pos: [2.5, 1.0, 0.1], size: [1, 1, 0.3], seconds: 12 });
            });
            command("breeze", () => {
              op({ op: "set_wind", wind: [6, 2, 0] });
            });
            command("gale", () => {
              op({ op: "set_flows", wind: [4, 0, 0] });
            });
            command("kick", () => {
              op({ op: "push_voxels", pos: [1.5, 1.0, 0.5], radius: 1.5, impulse: [12, 0, 2] });
            });
            """);

        (int valCode, string valOut) = CampaignTests.Run(scratch, "module", "validate", dir, "--modules", repoModules, "--modules", Rules.FixturesRoot);
        Assert.True(valCode == 0, valOut);

        ModuleSet set = ModuleLoader.Load(dir, Rules.TestSearchPaths);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics));
        CampaignRunner runner = StartRunner(set, 7);
        Definition area = runner.State.Area;

        // 1. Authored flows.wind takes precedence over atmosphere.wind.vector.
        Assert.Equal((3.0, -1.0, 0.0), AreaAtmosphereResolver.WindIn(area, runner.State));
        AreaFlows? flowsDef = AreaFlows.Of(area);
        Assert.NotNull(flowsDef);
        Assert.Single(flowsDef!.FireCovers);
        Assert.NotNull(flowsDef.Fire?.SteamSound);

        // 2. Headless world.flows_summary() returns zeroes cleanly.
        List<PlayFact> facts = runner.Execute("check-summary", DeterministicRandom.Shared);
        Assert.Contains(facts.OfType<TextFact>(), t => t.Text == "SUM:0:0:0:0:0:0");

        // 3. With active IAreaFlows, world.flows_summary() and `flows` command report summary & hearths.
        runner.Flows = new StubFlows(area.QualifiedId, new FlowSummary(12, 45.5, 18.25, 3.5, 7, [new FlowHearth(1.5, 1.0, 0.4, 45.5)]));
        facts = runner.Execute("check-summary", DeterministicRandom.Shared);
        Assert.Contains(facts.OfType<TextFact>(), t => t.Text == "SUM:12:45.5:18.25:3.5:7:1");
        facts = runner.Execute("flows", DeterministicRandom.Shared);
        Assert.Contains(facts.OfType<TextFact>(), t => t.Text.Contains("12 burning (45.5 kW, 1 hearths)", StringComparison.Ordinal));

        // 4. spill_fuel, set_wind, set_flows, and push_voxels update state; spill_fuel and set_flows wind persist across save/load.
        runner.Execute("spill", DeterministicRandom.Shared);
        runner.Execute("breeze", DeterministicRandom.Shared);
        Assert.Equal((6.0, 2.0, 0.0), AreaAtmosphereResolver.WindIn(area, runner.State));
        runner.Execute("gale", DeterministicRandom.Shared);
        runner.Execute("kick", DeterministicRandom.Shared);
        Assert.Equal((4.0, 0.0, 0.0), AreaAtmosphereResolver.WindIn(area, runner.State));
        Assert.Single(FlowsDomain.StateOf(runner.State.Domains).For(area).Covers);
        Assert.Single(runner.State.Features.VoxelImpulses);

        string saveJson = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> problems = [];
        CampaignState? loadedState = SaveFile.Read(Encoding.UTF8.GetBytes(saveJson), "save.json", set, problems);
        Assert.Empty(problems);
        Assert.NotNull(loadedState);
        CampaignRunner loaded = new(set.Rules!, loadedState!);
        Definition loadedArea = loaded.State.Area;
        Assert.Equal((4.0, 0.0, 0.0), AreaAtmosphereResolver.WindIn(loadedArea, loaded.State));
        Assert.Single(FlowsDomain.StateOf(loaded.State.Domains).For(loadedArea).Covers);
    }

    [Fact]
    public void EngineVoxelFlows_GlassClearSlots_DoorBurn_WaterBreaks_UnlitFuel_Buoyancy_And_PushWorkEndToEnd()
    {
        using TempModules scratch = new();
        string repoModules = Path.Combine(Rules.RepositoryRoot, "modules");
        string dir = scratch.Module(
            "fire-phys",
            "campaign",
            requires: TempModules.Require("classic", "^0.1.0") + "," + TempModules.Require("test-art", "^0.1.0"));
        File.WriteAllBytes(Path.Combine(dir, "tex.png"), TestFiles.SolidPng(4, 4, 150, 140, 130));
        File.WriteAllBytes(Path.Combine(dir, "hiss.wav"), SilentWav());
        File.WriteAllText(Path.Combine(dir, "wood.cubeobject"), LightCrateCubeObject);
        File.WriteAllText(Path.Combine(dir, "iron.cubeobject"), HeavyCrateCubeObject);
        scratch.Write("fire-phys/module.json", """
            {
              "format": 1, "id": "fire-phys", "kind": "campaign", "version": "0.1.0", "title": "Fire Phys",
              "requires": [{ "id": "classic", "version": "^0.1.0" }, { "id": "test-art", "version": "^0.1.0" }],
              "provenance": "Test.",
              "scripts": { "files": ["scripts/main.ts"] }
            }
            """);
        scratch.Write("fire-phys/all.json", """
            [
              { "type": "asset", "id": "tex", "media": "image", "file": "tex.png" },
              { "type": "asset", "id": "hiss", "media": "audio", "file": "hiss.wav" },
              { "type": "asset", "id": "wood_crate", "media": "cube_object", "file": "wood.cubeobject" },
              { "type": "asset", "id": "iron_crate", "media": "cube_object", "file": "iron.cubeobject" },
              {
                "type": "surface_set", "id": "set",
                "surfaces": {
                  "stone": { "texture": "tex", "density": 2200 },
                  "oak": { "texture": "tex", "density": 400, "stands": 8, "burns": { "like": "timber", "chars": "charred", "seconds": 25 } },
                  "charred": { "texture": "tex", "density": 300, "stands": 4, "burns": { "like": "char" } },
                  "iron": { "texture": "tex", "density": 7800, "conducts": true },
                  "glass": { "texture": "tex", "density": 2500, "stands": 2.5, "alpha": 0.35, "clear": true, "burns": { "like": "glass" } }
                }
              },
              { "type": "character", "id": "hero", "name": "Hero", "race": "classic:human",
                "stats": { "str": 12, "dex": 10, "con": 10, "int": 10, "wis": 10, "cha": 10 },
                "vitals": { "tracks": { "hit_points": { "current": 20, "max": 20 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 20 }] } },
              {
                "type": "area", "id": "room", "name": "Room", "renderer": "voxels",
                "clock": { "mode": "real_time" },
                "continuous": { "bounds": { "min": [0, 0, 0], "max": [4, 3, 3] }, "eye_height": 1.2 },
                "voxels": {
                  "surfaces": "set", "walls": "stone", "floors": "stone", "doors": "oak",
                  "resolution": 8, "wall_thickness": 1, "ceiling": 16, "cell_size": 1, "eye_height": 1.2, "breakable": true,
                  "objects": [
                    { "id": "wood_box", "object": "wood_crate", "pos": [1.5, 0.6, 0.01], "loose": false },
                    { "id": "float_box", "object": "wood_crate", "pos": [2.5, 2.2, 0.01], "loose": false },
                    { "id": "iron_box", "object": "iron_crate", "pos": [1.5, 2.2, 0.01], "loose": false }
                  ]
                },
                "flows": {
                  "wind": [4, -2, 0],
                  "smoke": {},
                  "water": {},
                  "fire": {
                    "covers": [{ "pos": [1.5, 1.5, 0.1], "size": [0.8, 0.8, 0.3], "seconds": 10 }],
                    "steam_sound": { "sound": "hiss", "volume": 0.8, "range": 10 }
                  }
                },
                "map": [
                  "+--+--+--+--+",
                  "|     D     |",
                  "+  +  +  +  +",
                  "|           |",
                  "+  +  +  +  +",
                  "|           |",
                  "+--+--+--+--+"
                ],
                "entries": { "start": { "at": [0, 2], "pos": [0.5, 2.5, 0], "facing": "east" } }
              },
              { "type": "campaign", "id": "run", "name": "Run", "party": { "min": 1, "max": 1 },
                "starting_party": ["hero"], "start": { "area": "room", "entry": "start" } }
            ]
            """);
        scratch.Write("fire-phys/scripts/main.ts", """
            command("kick-wood", () => {
              op({ op: "push_voxels", pos: [1.5, 0.6, 0.2], radius: 0.7, impulse: [25, 0, 6] });
            });
            command("flood", () => {
              op({ op: "pour_water", pos: [2.0, 2.2, 0.6], size: [3.0, 1.5, 1.2], litres: 6000 });
            });
            """);

        (int valCode, string valOut) = CampaignTests.Run(scratch, "module", "validate", dir, "--modules", repoModules, "--modules", Rules.FixturesRoot);
        Assert.True(valCode == 0, valOut);

        List<string> containers = new[]
        {
            Path.Combine(repoModules, "classic"),
            Path.Combine(Rules.FixturesRoot, "test-art"),
            dir,
        }.Select(path => EngineContentTests.Pack(path, scratch)).ToList();

        using EngineTestHost host = EngineTestHost.Create();
        (GameSession session, SceneArt art, VoxelAreaRenderer renderer, CampaignRunner runner, Definition area, IAreaFlows flows) = host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession s = new(library);
            TalesDebugModule debug = new(s, engine, () => { });
            Assert.True(debug.Start("fire-phys", "42").Succeeded);

            CampaignRunner r = s.Runner!;
            Definition a = r.State.Area;
            SceneIds ids = new();
            SceneArt sceneArt = new(engine, library);
            VoxelAreaRenderer rend = new(new SceneServices(engine, ids, sceneArt));
            rend.Show(GameAreaScene.Create(r.Rules, s.Set!, r, a, AreaViewMode.FirstPerson, dark: false, r.Lighting.EvaluateLighting(a)), new SceneFacts([], []));
            rend.Step(0.05f);
            return (s, sceneArt, rend, r, a, Assert.IsAssignableFrom<IAreaFlows>(r.Flows));
        });

        try
        {
            AreaScene SceneFor() =>
                GameAreaScene.Create(runner.Rules, session.Set!, runner, area, AreaViewMode.FirstPerson, dark: false, runner.Lighting.EvaluateLighting(area));

            host.Call(_ =>
            {
                // #12991: Wind vector converted Tales [4, -2, 0] -> Engine (4, 0, -2).
                Assert.Equal(new Vector3(4f, 0f, -2f), renderer.CurrentWindForTests);

                // #12992: Clear glass slot registered and configured for occlusion + PlaceWater ClearSlots, and FireMatters.Glass has Breaks = true.
                Assert.True(renderer.ConfiguredClearSlotCountForTests >= 1, "clear glass slot must be registered");
                Matter? glassMatter = renderer.SlotMatterForTests(new VoxelBlock("glass"));
                Assert.NotNull(glassMatter);
                Assert.True(glassMatter!.Burns.Breaks, "glass surface must use FireMatters.Glass (thermal cracking)");

                // #12993: Authored unlit oil cover does not ignite by itself.
                Assert.Equal(0, flows.Summary().BurningVoxels);

                // R12987-1: Reading Summary() must be pure and never alter Fire(point) heat before the next simulation hearth update.
                WorldPoint shielded = new(area.QualifiedId, 3.5, 2.5, 1.2);
                FireAt beforeSummary = flows.Fire(shielded);
                FlowSummary summaryRead = flows.Summary();
                Assert.Equal(0, summaryRead.BurningVoxels);
                FireAt afterSummary = flows.Fire(shielded);
                Assert.Equal(beforeSummary, afterSummary);

                // #12989: FireChange.Panel chars and then burns through a shut wooden door.
                string doorKey = runner.State.EdgeKey(area, new AreaEdge(1, 0, Facing.East).Canonical);
                ulong panelId = 1;
                ulong presRevBefore = runner.State.Features.PresentationRevision;
                renderer.ApplyFlowDamageForTests(
                    new FireChange[]
                    {
                        new(default, default, default, new VoxelPlaceSolidReference(0, panelId), new Vector3(2f, 0.5f, 0.5f), 1f, FireEvent.Charred, 0, true, false),
                    },
                    ReadOnlyMemory<BlastBreak>.Empty);
                Assert.True(renderer.IsDoorCharredForTests(doorKey), "shut wooden door should record charred surface on FireEvent.Charred");
                Assert.True(runner.State.Features.PresentationRevision > presRevBefore);

                renderer.ApplyFlowDamageForTests(
                    new FireChange[]
                    {
                        new(default, default, default, new VoxelPlaceSolidReference(0, panelId), new Vector3(2f, 0.5f, 0.5f), 1f, FireEvent.Burnt, 0, true, false),
                    },
                    ReadOnlyMemory<BlastBreak>.Empty);
                Assert.Contains(doorKey, runner.State.Features.BrokenDoors);
                Assert.Contains(doorKey, runner.State.OpenedDoors);
                Assert.False(renderer.IsDoorCharredForTests(doorKey));

                // #12990: Water-only area (no flows.blasts) handles BlastBreak from PlaceWater without NRE.
                renderer.ApplyFlowDamageForTests(
                    ReadOnlyMemory<FireChange>.Empty,
                    new BlastBreak[]
                    {
                        new(BlastBreakKind.Voxel, 1, new VoxelAddress(12, 4, 12), 0, new Vector3(1.5f, 0.5f, 1.5f), 0.125f, new Vector3(2f, 0f, 0f)),
                    });

                // #12995: push_voxels wakes and moves a resting wooden cube object.
                var beforeKick = renderer.InspectCubeObjectForTests("wood_box");
                Assert.NotNull(beforeKick);
                Assert.True(beforeKick!.Value.Sleeping, "non-loose cube object starts asleep");
                runner.Execute("kick-wood", DeterministicRandom.Shared);
                renderer.Show(SceneFor(), new SceneFacts([], []));
                for (int i = 0; i < 10; i++)
                {
                    renderer.Step(0.05f);
                }

                var afterKick = renderer.InspectCubeObjectForTests("wood_box");
                Assert.NotNull(afterKick);
                Assert.True(
                    Vector3.Distance(beforeKick.Value.Position, afterKick!.Value.Position) > 0.05f || afterKick.Value.LinearVelocity.Length() > 0.1f,
                    $"expected push_voxels to wake and move wood_box (before={beforeKick.Value.Position}, after={afterKick.Value.Position}, vel={afterKick.Value.LinearVelocity})");
            });

            // #12988: Flooding the room wakes buoyant wood (<1000 kg/m³) and floats it upward while heavy iron (7800 kg/m³) stays submerged.
            (Vector3 floatPos0, Vector3 ironPos0) = host.Call(_ =>
            {
                var fb = renderer.InspectCubeObjectForTests("float_box");
                var ib = renderer.InspectCubeObjectForTests("iron_box");
                Assert.NotNull(fb);
                Assert.NotNull(ib);
                Assert.True(fb!.Value.Sleeping);
                Assert.True(ib!.Value.Sleeping);
                runner.Execute("flood", DeterministicRandom.Shared);
                renderer.Show(SceneFor(), new SceneFacts([], []));
                return (fb.Value.Position, ib.Value.Position);
            });

            bool floodedAndFloated = false;
            for (int i = 0; i < 80 && !floodedAndFloated; i++)
            {
                Thread.Sleep(25);
                floodedAndFloated = host.Call(_ =>
                {
                    renderer.Step(0.05f);
                    return !flows.Pending
                        && flows.Summary().WaterCubicMetres > 0
                        && renderer.InspectCubeObjectForTests("float_box") is { } f
                        && (!f.Sleeping || f.Position.Y > floatPos0.Y + 0.05f);
                });
            }

            host.Call(_ =>
            {
                Assert.True(flows.Summary().WaterCubicMetres > 0, $"water pour should register in FlowSummary (pending={flows.Pending}, m3={flows.Summary().WaterCubicMetres})");
                var floatAfter = renderer.InspectCubeObjectForTests("float_box");
                var ironAfter = renderer.InspectCubeObjectForTests("iron_box");
                Assert.NotNull(floatAfter);
                Assert.NotNull(ironAfter);
                Assert.True(
                    !floatAfter!.Value.Sleeping || floatAfter.Value.Position.Y > floatPos0.Y + 0.05f,
                    $"buoyant wood crate should wake and float in flood (before={floatPos0}, after={floatAfter.Value.Position}, sleeping={floatAfter.Value.Sleeping})");
                Assert.True(ironAfter!.Value.Position.Y <= ironPos0.Y + 0.05f, "heavy iron crate must not float upward");
            });
        }
        finally
        {
            host.Call(_ =>
            {
                renderer.Dispose();
                art.Dispose();
                runner.DisposeSpatial();
            });
        }
    }

    [Fact]
    public void VoxelLeaf_CharredMainOverrideReplacesExplicitMainMaterialWhilePreservingTrim()
    {
        // R12989-1: style explicitly maps materials.main = "oak" and materials.trim = "iron".
        // Applying mainOverride = "charred" must char both slab and main layers while keeping iron trim intact.
        VoxelPiece piece = new(
            "plank_door",
            2,
            2,
            [
                [new VoxelPieceLayer(0, 1, "main")],
                [new VoxelPieceLayer(0, 1, "trim")],
                [new VoxelPieceLayer(0, 1, "main")],
                [new VoxelPieceLayer(0, 1, "trim")],
            ]);
        VoxelStyle style = new()
        {
            Id = "door_style",
            Materials = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [VoxelKit.Main] = "oak",
                ["trim"] = "iron",
            },
        };

        VoxelLeaf uncharred = new(piece, style, "oak", width: 2, height: 2, scale: 1);
        VoxelLeaf charred = new(piece, style, "oak", width: 2, height: 2, scale: 1, mainOverride: "charred");

        Assert.Equal("oak", uncharred.Main.Sides);
        Assert.Equal("charred", charred.Main.Sides);

        Dictionary<VoxelBlock, uint> slots = new()
        {
            [new VoxelBlock("oak")] = 1,
            [new VoxelBlock("charred")] = 2,
            [new VoxelBlock("iron")] = 3,
        };
        uint[] before = uncharred.Slots(b => slots[b]);
        uint[] after = charred.Slots(b => slots[b]);

        Assert.Contains(1u, before);
        Assert.DoesNotContain(2u, before);
        Assert.Contains(3u, before);

        Assert.DoesNotContain(1u, after);
        Assert.Contains(2u, after);
        Assert.Contains(3u, after);
    }

    [Fact]
    public void OilCoverAmountAndPartialBurnout_PreserveUntouchedOilAndScaleDurationCorrectly()
    {
        // R12993-2: OilMatter burns 40 s per unit of amount, so a 10 s spill converts to 0.25 units (not 10.0).
        Assert.Equal(0.25f, VoxelFire.OilCoverAmount(10.0), 3);
        Assert.Equal(1.0f, VoxelFire.OilCoverAmount(40.0), 3);

        // R12993-1: A nearby flare burnout (Fuel slot != Oil) must NOT delete an untouched oil spill,
        // and burning off one voxel at the west end of a trail must preserve the untouched east remainder.
        List<FuelCover> covers = [new FuelCover(new FlowBox(2.0, 1.0, 0.1, 2.0, 0.5, 0.2), 10.0)];
        uint fuelSlot = ushort.MaxValue;
        uint oilSlot = ushort.MaxValue - 1;

        // Adjacent flare burnout (wrong slot) leaves oil trail untouched.
        VoxelFire.ConsumeSpentOilCovers(
            covers,
            [new FireChange(default, default, default, default, new Vector3(1.1f, 0.1f, 1.0f), 0.125f, FireEvent.Bared, fuelSlot, true, false)],
            voxel: 0.125f);
        Assert.Single(covers);
        Assert.Equal(2.0, covers[0].Box.Width, 3);

        // Oil voxel at west edge [1.0, 1.125] burns off -> untouched east portion [1.125, 3.0] remains.
        VoxelFire.ConsumeSpentOilCovers(
            covers,
            [new FireChange(default, default, default, default, new Vector3(1.0625f, 0.1f, 1.0f), 0.125f, FireEvent.Bared, oilSlot, true, false)],
            voxel: 0.125f);
        Assert.NotEmpty(covers);
        Assert.Contains(covers, c => c.Box.X > 1.5 && c.Box.Width > 1.5);
        Assert.DoesNotContain(covers, c => c.Box.X - (c.Box.Width * 0.5) < 1.12 && c.Box.Y - (c.Box.Depth * 0.5) <= 1.0 && c.Box.Y + (c.Box.Depth * 0.5) >= 1.0 && c.Box.X + (c.Box.Width * 0.5) <= 1.13);
    }

    [Fact]
    public void WalkerPush_SkipsBackingAwayWithoutNaNAndPushesForwardOnApproach()
    {
        // R12995-1: Backing straight away from a loose crate must queue no action (never NaN);
        // walking into it must queue a finite forward impulse.
        using TempModules scratch = new();
        string repoModules = Path.Combine(Rules.RepositoryRoot, "modules");
        string dir = scratch.Module(
            "walk-push",
            "campaign",
            requires: TempModules.Require("classic", "^0.1.0") + "," + TempModules.Require("test-art", "^0.1.0"));
        File.WriteAllBytes(Path.Combine(dir, "tex.png"), TestFiles.SolidPng(4, 4, 140, 140, 140));
        File.WriteAllText(Path.Combine(dir, "wood.cubeobject"), LightCrateCubeObject);
        scratch.Write("walk-push/all.json", """
            [
              { "type": "asset", "id": "tex", "media": "image", "file": "tex.png" },
              { "type": "asset", "id": "wood_crate", "media": "cube_object", "file": "wood.cubeobject" },
              { "type": "surface_set", "id": "set", "surfaces": { "stone": { "texture": "tex" }, "oak": { "texture": "tex", "density": 400 } } },
              { "type": "character", "id": "hero", "name": "Hero", "race": "classic:human",
                "stats": { "str": 12, "dex": 10, "con": 10, "int": 10, "wis": 10, "cha": 10 },
                "vitals": { "tracks": { "hit_points": { "current": 20, "max": 20 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 20 }] } },
              {
                "type": "area", "id": "room", "name": "Room", "renderer": "voxels",
                "clock": { "mode": "real_time" },
                "continuous": { "bounds": { "min": [0, 0, 0], "max": [4, 3, 3] }, "push_objects": true },
                "voxels": {
                  "surfaces": "set", "walls": "stone", "floors": "stone", "resolution": 8, "ceiling": 16, "cell_size": 1, "breakable": false,
                  "objects": [{ "id": "loose_box", "object": "wood_crate", "pos": [1.5, 1.5, 0.01], "loose": true }]
                },
                "map": ["+--+--+--+--+", "|           |", "+  +  +  +  +", "|           |", "+  +  +  +  +", "|           |", "+--+--+--+--+"],
                "entries": { "start": { "at": [1, 1], "pos": [1.75, 1.5, 0], "facing": "east" } }
              },
              { "type": "campaign", "id": "run", "name": "Run", "party": { "min": 1, "max": 1 },
                "starting_party": ["hero"], "start": { "area": "room", "entry": "start" } }
            ]
            """);

        List<string> containers = new[]
        {
            Path.Combine(repoModules, "classic"),
            Path.Combine(Rules.FixturesRoot, "test-art"),
            dir,
        }.Select(path => EngineContentTests.Pack(path, scratch)).ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("walk-push", "1").Succeeded);

            CampaignRunner runner = session.Runner!;
            Definition area = runner.State.Area;
            using SceneArt art = new(engine, library);
            using VoxelAreaRenderer renderer = new(new SceneServices(engine, new SceneIds(), art));
            AreaScene scene = GameAreaScene.Create(runner.Rules, session.Set!, runner, area, AreaViewMode.FirstPerson, dark: false, runner.Lighting.EvaluateLighting(area));
            renderer.Show(scene, new SceneFacts([], []));
            renderer.Step(0.05f);

            // Walk straight EAST away from the crate at X=1.5 (feet move 1.75 -> 1.775, crate is directly west at -0.275).
            ContinuousPoseState pose = ContinuousWorldDomain.Find(runner.State.Domains)!;
            pose.X = 1.775;
            renderer.Step(0.05f);
            var afterAway = renderer.InspectCubeObjectForTests("loose_box");
            Assert.NotNull(afterAway);
            Assert.True(float.IsFinite(afterAway!.Value.Position.X) && float.IsFinite(afterAway.Value.LinearVelocity.X), "backing away must never produce NaN");
            Assert.True(afterAway.Value.LinearVelocity.Length() < 0.05f, $"backing away should not shove crate (vel={afterAway.Value.LinearVelocity})");

            // Now walk WEST into the crate (feet move 1.775 -> 1.65).
            pose.X = 1.65;
            renderer.Step(0.05f);
            var afterApproach = renderer.InspectCubeObjectForTests("loose_box");
            Assert.NotNull(afterApproach);
            Assert.True(float.IsFinite(afterApproach!.Value.Position.X) && float.IsFinite(afterApproach.Value.LinearVelocity.X));
            Assert.True(afterApproach.Value.LinearVelocity.X < -0.1f, $"approaching crate westward should push it west (vel={afterApproach.Value.LinearVelocity})");
        });
    }

    [Fact]
    public void SmokeDriftWindIn_SubtractsSceneWindAcrossAtmosphereOnlyCalmOverrideAndFlowsOnly()
    {
        using TempModules scratch = new();
        string repoModules = Path.Combine(Rules.RepositoryRoot, "modules");
        string dir = scratch.Module(
            "drift-wind",
            "campaign",
            requires: TempModules.Require("classic", "^0.1.0") + "," + TempModules.Require("test-art", "^0.1.0"));
        File.WriteAllBytes(Path.Combine(dir, "tex.png"), TestFiles.SolidPng(4, 4, 150, 150, 150));
        scratch.Write("drift-wind/all.json", """
            [
              { "type": "asset", "id": "tex", "media": "image", "file": "tex.png" },
              { "type": "surface_set", "id": "set", "surfaces": { "stone": { "texture": "tex" } } },
              { "type": "character", "id": "hero", "name": "Hero", "race": "classic:human",
                "stats": { "str": 12, "dex": 10, "con": 10, "int": 10, "wis": 10, "cha": 10 },
                "vitals": { "tracks": { "hit_points": { "current": 20, "max": 20 } } },
                "progression": { "levels": [{ "class": "classic:fighter", "gain": 20 }] } },
              {
                "type": "area", "id": "atmo_only", "name": "Atmo Only", "renderer": "voxels",
                "voxels": { "surfaces": "set", "walls": "stone", "floors": "stone", "resolution": 8, "ceiling": 16 },
                "atmosphere": { "wind": { "vector": [4, 0, 0] } },
                "flows": { "smoke": {} },
                "map": ["+--+", "|  |", "+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "area", "id": "flows_only", "name": "Flows Only", "renderer": "voxels",
                "voxels": { "surfaces": "set", "walls": "stone", "floors": "stone", "resolution": 8, "ceiling": 16 },
                "flows": { "wind": [4, -1, 0], "smoke": {} },
                "map": ["+--+", "|  |", "+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              { "type": "campaign", "id": "run", "name": "Run", "party": { "min": 1, "max": 1 },
                "starting_party": ["hero"], "start": { "area": "atmo_only", "entry": "start" } }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(dir, Rules.TestSearchPaths);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics));
        CampaignRunner runner = StartRunner(set, 1);
        Definition atmoOnly = set.Rules!.Find(DefinitionTypes.Area, "drift-wind:atmo_only", out _)!;
        Definition flowsOnly = set.Rules.Find(DefinitionTypes.Area, "drift-wind:flows_only", out _)!;

        // 1. Atmosphere-only: scene wind already supplies (4, 0), so supplemental SmokePresentation drift wind is (0, 0, 0).
        Assert.Equal((4.0, 0.0, 0.0), AreaAtmosphereResolver.WindIn(atmoOnly, runner.State));
        Assert.Equal((0.0, 0.0, 0.0), AreaAtmosphereResolver.SmokeDriftWindIn(atmoOnly, runner.State));

        // 2. Calm override via set_wind [0, 0, 0]: supplemental drift wind cancels scene wind (-4, 0, 0) so net drift is 0.
        FlowsDomain.StateOf(runner.State.Domains).For(atmoOnly).Wind = (0, 0, 0);
        Assert.Equal((0.0, 0.0, 0.0), AreaAtmosphereResolver.WindIn(atmoOnly, runner.State));
        Assert.Equal((-4.0, 0.0, 0.0), AreaAtmosphereResolver.SmokeDriftWindIn(atmoOnly, runner.State));

        // 3. Flows-only: no scene wind, so supplemental drift wind carries the full flows wind (4, -1, 0).
        Assert.Equal((4.0, -1.0, 0.0), AreaAtmosphereResolver.WindIn(flowsOnly, runner.State));
        Assert.Equal((4.0, -1.0, 0.0), AreaAtmosphereResolver.SmokeDriftWindIn(flowsOnly, runner.State));
    }
}
