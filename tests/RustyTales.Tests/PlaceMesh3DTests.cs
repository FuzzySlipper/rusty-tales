using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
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
using RustyTales.Sdk.Presentation;

namespace RustyTales.Tests;

/// <summary>
/// Built-in 3D <c>place_mesh</c> renderer, Engine collision residency + <c>CharacterMeshInstance</c>
/// sliding doors, switchable face groups, distance-budgeted stationary point lights, 3D trigger
/// volumes with costed <c>travel</c>, outdoor <c>terrain</c> + <c>place_mesh</c> composition,
/// and binary <c>PRMESH02</c> round-trip (#11671).
/// </summary>
public sealed class PlaceMesh3DTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SlidingDoorAndAutoCloseFollowTheSameScheduleAcrossStepsJumpsAndReload(bool reload)
    {
        using TempModules scratch = new();
        string campDir = WriteIndoorDungeonFixture(scratch);
        string areaPath = Path.Combine(scratch.Root, "pm", "dungeon.json");
        JsonNode areaJson = JsonNode.Parse(File.ReadAllText(areaPath))!;
        areaJson["place_mesh"]!["doors"]![0]!["auto_close_ms"] = 200;
        File.WriteAllText(areaPath, areaJson.ToJsonString());
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();

        (bool Open, double Progress, long? AutoClose)[] Run(bool jump)
        {
            using EngineTestHost host = EngineTestHost.Create();
            return host.Call(engine =>
            {
                CampaignRunner runner = new(set.Rules, CampaignRunner.NewState(set.Rules, campaign, CampaignRunner.StartingParty(set.Rules, campaign)!, seed: 19))
                {
                    SpatialBackend = new EngineSpatialBackend(engine.Spatial),
                };
                runner.Begin(DeterministicRandom.Shared);
                Assert.True(PlaceMeshDomain.SetDoor(runner, runner.State.Area, "portcullis", "open", false, []));
                List<(bool, double, long?)> result = [];
                foreach (long target in new long[] { 250, 500, 700, 1200 })
                {
                    long delta = target - runner.State.Clock.PresentMs;
                    if (jump)
                    {
                        runner.JumpTime(delta, "test", new DiceRoller(DeterministicRandom.Shared, 19, "test.door"), []);
                    }
                    else
                    {
                        runner.AdvanceClockTo(target, DeterministicRandom.Shared, []);
                    }

                    PlaceDoorState door = PlaceMeshDomain.StateOf(runner.State.Domains).Area("pm:dungeon").Doors["portcullis"];
                    result.Add((door.TargetOpen, door.Progress, door.AutoCloseAtMs));
                    if (reload && target == 250)
                    {
                        List<ModuleDiagnostic> errors = [];
                        CampaignState state = SaveFile.Read(Encoding.UTF8.GetBytes(SaveFile.ToJson(runner.State, set)), "door.json", set, errors)!;
                        Assert.Empty(errors);
                        runner = new CampaignRunner(set.Rules, state) { SpatialBackend = new EngineSpatialBackend(engine.Spatial) };
                    }
                }

                return result.ToArray();
            });
        }

        (bool Open, double Progress, long? AutoClose)[] steps = Run(false);
        Assert.Equal((true, 0.5, null), steps[0]);
        Assert.Equal((true, 1.0, 700L), steps[1]);
        Assert.False(steps[2].Open);
        Assert.Equal(0.0, steps[3].Progress);
        Assert.Equal(steps, Run(true));
    }

    [Fact]
    public void IndoorMultiRoomPlaceMesh_SlidingDoorSwitchBridgeLightsAndCostedTriggers_SyncRenderingAndCollision()
    {
        using TempModules scratch = new();
        string campDir = WriteIndoorDungeonFixture(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        RuleSet rules = set.Rules!;
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
            CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 19);
            CampaignRunner runner = new(rules, state)
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };

            PackedDirModuleReader reader = new(engine, scratch);
            using SceneArt art = new(engine, reader);
            SceneIds ids = new();
            SceneServices services = new(engine, ids, art);
            using PlaceMeshAreaRenderer renderer = new(services);
            using SceneLights lights = new(engine, ids, art);

            try
            {
                runner.Begin(DeterministicRandom.Shared);
                Definition dungeon = state.Area;
                ContinuousPoseState pose = ContinuousWorldDomain.StateOf(state.Domains);
                Assert.Equal("pm:dungeon", dungeon.QualifiedId);
                Assert.Equal(2.0, pose.X, 3);
                Assert.Equal(5.0, pose.Y, 3);
                Assert.Equal(90.0, pose.Yaw, 3);

                AreaLighting areaLight = runner.Lighting.EvaluateLighting(dungeon);
                AreaSky areaSky = runner.Lighting.EvaluateSky(dungeon);

                // Initial render: room geometry + closed portcullis + hidden magic_bridge switch + solid barrier switch.
                SceneFacts initialFacts = new([], []);
                renderer.Show(GameAreaScene.Create(rules, set, runner, dungeon, AreaViewMode.FirstPerson, false, areaLight), initialFacts);
                Assert.True(renderer.Overlay.DrawnPartCount >= 4);
                Assert.Equal(4, renderer.Overlay.MaterialCount); // stone, grate (cutout), glow (emissive), wood
                // One switch (magic_bridge) starts hidden, so VisiblePartCount < DrawnPartCount.
                Assert.True(renderer.Overlay.VisiblePartCount < renderer.Overlay.DrawnPartCount);

                // 1. Distance-budgeted stationary point lights: 44 lights authored, Engine cap is 40 (39 with carried torch).
                IReadOnlyList<AreaPointLight> activeLights = PlaceMeshDomain.ActiveLights(runner, dungeon);
                Assert.Equal(44, activeLights.Count);
                lights.ShowArea(rules, set, dungeon, dark: false, overhead: false, areaLight, areaSky, activeLights);
                lights.Carry(new Vector3(2f, 1.5f, 5f));
                Assert.True(lights.ActiveStationaryLights.Count <= SceneLights.MaxPointLights);
                Assert.Equal(SceneLights.MaxPointLights - 1, lights.ActiveStationaryLights.Count);
                Assert.Equal("brazier_near", lights.ActiveStationaryLights[0].Id);
                Assert.DoesNotContain(lights.ActiveStationaryLights, l => l.Id == "brazier_far_42");

                // Moving observer near the far end shifts the distance-selected light window.
                lights.Carry(new Vector3(95f, 1.5f, 5f));
                Assert.Contains(lights.ActiveStationaryLights, l => l.Id == "brazier_far_42");

                // Toggling an indoor light off removes it from ActiveLights.
                IReadOnlyList<PlayFact> lightFacts = runner.Execute("light brazier_near off", DeterministicRandom.Shared);
                Assert.Contains(lightFacts, f => f is PlaceLightFact { LightId: "brazier_near", Enabled: false });
                IReadOnlyList<AreaPointLight> afterToggle = PlaceMeshDomain.ActiveLights(runner, dungeon);
                Assert.Equal(43, afterToggle.Count);
                Assert.DoesNotContain(afterToggle, l => l.Id == "brazier_near");

                // 2. Closed sliding door blocks both movement and line of sight between Room A (x=2) and Room B (x=9).
                Assert.False(runner.World.InSight(
                    new WorldPoint(dungeon.QualifiedId, 2.0, 5.0, 1.2),
                    new WorldPoint(dungeon.QualifiedId, 9.0, 5.0, 1.2)));

                runner.Execute("move forward 1200ms", DeterministicRandom.Shared);
                Assert.True(pose.X < 5.6, $"Closed portcullis at x=5.5..6.0 must block party; got X={pose.X:F2}");

                // 3. Open the sliding door smoothly over clock ticks (duration_ms = 500ms); collision & renderer both move.
                IReadOnlyList<PlayFact> doorFacts = runner.Execute("door portcullis open", DeterministicRandom.Shared);
                Assert.Contains(doorFacts, f => f is PlaceDoorFact { DoorId: "portcullis", TargetOpen: true });

                // Advance mid-slide (250ms -> 50% open) and render, then finish slide (350ms -> 100% open).
                runner.Execute("wait 250ms", DeterministicRandom.Shared);
                PlaceDoorState doorState = PlaceMeshDomain.StateOf(state.Domains).Area(dungeon.QualifiedId).Doors["portcullis"];
                Assert.InRange(doorState.Progress, 0.35, 0.65);

                SceneFacts midFacts = new([], []);
                renderer.Show(GameAreaScene.Create(rules, set, runner, dungeon, AreaViewMode.FirstPerson, false, areaLight), midFacts);
                renderer.ReleaseRetired();

                runner.Execute("wait 350ms", DeterministicRandom.Shared);
                Assert.Equal(1.0, doorState.Progress, 4);

                SceneFacts openFacts = new([], []);
                renderer.Show(GameAreaScene.Create(rules, set, runner, dungeon, AreaViewMode.FirstPerson, false, areaLight), openFacts);
                renderer.ReleaseRetired();

                // Now sight is clear and walking through the open doorway into Room B succeeds!
                Assert.True(runner.World.InSight(
                    new WorldPoint(dungeon.QualifiedId, 2.0, 5.0, 1.2),
                    new WorldPoint(dungeon.QualifiedId, 9.0, 5.0, 1.2)));

                runner.Execute("move forward 1400ms", DeterministicRandom.Shared);
                Assert.True(pose.X > 7.5, $"Party should pass through open portcullis into Room B; got X={pose.X:F2}");

                // 4. Floor pressure plate [8.0..9.5, 4.0..6.0, 0..1] triggers place_switch showing & solidifying magic_bridge with glow material.
                int visibleBeforeSwitch = renderer.Overlay.VisiblePartCount;
                Assert.True(pose.X >= 8.0 || runner.Execute("goto 8.8 5.0", DeterministicRandom.Shared).Count >= 0);
                PlaceSwitchState bridgeState = PlaceMeshDomain.StateOf(state.Domains).Area(dungeon.QualifiedId).Switches["magic_bridge"];
                Assert.Equal(false, bridgeState.Hidden);
                Assert.Equal(false, bridgeState.Ethereal);
                Assert.Equal("glow", bridgeState.Material);

                SceneFacts switchFacts = new([], []);
                renderer.Show(GameAreaScene.Create(rules, set, runner, dungeon, AreaViewMode.FirstPerson, false, areaLight), switchFacts);
                renderer.ReleaseRetired();
                Assert.Equal(visibleBeforeSwitch + 1, renderer.Overlay.VisiblePartCount);

                // Solidified bridge deck at x=[10..14], z=0 now supports walking across the chasm!
                Assert.InRange(runner.World.Ground(new WorldPoint(dungeon.QualifiedId, 12.0, 5.0, 2.0)), -0.15, 0.15);

                // Toggling barrier switch from solid -> ethereal unblocks collision via ApplyCollisionResidency.
                Assert.False(runner.World.InSight(
                    new WorldPoint(dungeon.QualifiedId, 12.0, 5.0, 1.2),
                    new WorldPoint(dungeon.QualifiedId, 16.5, 5.0, 1.2)));
                IReadOnlyList<PlayFact> ethFacts = runner.Execute("switch barrier hide ethereal", DeterministicRandom.Shared);
                Assert.Contains(ethFacts, f => f is PlaceSwitchFact { SwitchId: "barrier", Visible: false, Solid: false });
                Assert.True(runner.World.InSight(
                    new WorldPoint(dungeon.QualifiedId, 12.0, 5.0, 1.2),
                    new WorldPoint(dungeon.QualifiedId, 16.5, 5.0, 1.2)));

                // 5. Save/load round-trip preserves open door, switch overrides, and toggled light.
                string savedJson = SaveFile.ToJson(state, set);
                Assert.Contains("\"place_mesh\"", savedJson, StringComparison.Ordinal);
                List<ModuleDiagnostic> loadErrors = [];
                CampaignState? reloaded = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "place_save.json", set, loadErrors);
                Assert.NotNull(reloaded);
                Assert.Empty(loadErrors);
                PlaceMeshAreaState restoredArea = PlaceMeshDomain.StateOf(reloaded!.Domains).Area(dungeon.QualifiedId);
                Assert.True(restoredArea.Doors["portcullis"].TargetOpen);
                Assert.Equal(1.0, restoredArea.Doors["portcullis"].Progress, 4);
                Assert.Equal("glow", restoredArea.Switches["magic_bridge"].Material);
                Assert.Equal(true, restoredArea.Switches["barrier"].Ethereal);
                Assert.False(restoredArea.Lights["brazier_near"]);

                // 6. Costed travel portal trigger [16.5..18.5, 4..6, 0..3]: costs 15 gold + 1.5 days.
                // First, with insufficient gold (10 < 15), travel is refused and insufficient_event runs.
                state.Party[0].Balances["gold"] = 10;
                decimal daysBefore = state.ElapsedDays;
                IReadOnlyList<PlayFact> poorFacts = runner.Execute("goto 17.5 5.0", DeterministicRandom.Shared);
                Assert.Equal("pm:dungeon", state.Area.QualifiedId);
                Assert.Equal(daysBefore, state.ElapsedDays);
                Assert.Contains(poorFacts, f => f is TextFact t && t.Text.Contains("toll", StringComparison.OrdinalIgnoreCase));

                // Step back outside trigger, give enough gold (30 >= 15), and re-enter portal -> transitions with cost!
                runner.Execute("goto 15.0 5.0", DeterministicRandom.Shared);
                state.Party[0].Balances["gold"] = 30;
                IReadOnlyList<PlayFact> travelFacts = runner.Execute("goto 17.5 5.0", DeterministicRandom.Shared);
                Assert.Equal("pm:sanctum", state.Area.QualifiedId);
                Assert.Equal(daysBefore + 1.5m, state.ElapsedDays);
                Assert.Equal(15m, state.Party[0].Balances["gold"]);
                Assert.Contains(travelFacts, f => f is PlaceTravelFact { ToAreaId: "pm:sanctum", DaysCost: 1.5m, CurrencyCost: 15m });

                // 7. Horizontal region-border trigger (north edge of sanctum) returns to dungeon.
                IReadOnlyList<PlayFact> borderFacts = runner.Execute("goto 5.0 0.2", DeterministicRandom.Shared);
                Assert.Equal("pm:dungeon", state.Area.QualifiedId);
                Assert.Contains(borderFacts, f => f is PlaceTravelFact { ToAreaId: "pm:dungeon" });
            }
            finally
            {
                runner.DisposeSpatial();
            }
        });
    }

    [Fact]
    public void OutdoorTerrainHeightfield_ComposedWithPlaceMeshBridgeAndBuilding_RendersWalksAndEntersInterior()
    {
        using TempModules scratch = new();
        string campDir = WriteOutdoorTerrainWithPlaceMeshFixture(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        RuleSet rules = set.Rules!;
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
            CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 23);
            CampaignRunner runner = new(rules, state)
            {
                SpatialBackend = new EngineSpatialBackend(engine.Spatial),
            };

            PackedDirModuleReader reader = new(engine, scratch);
            using SceneArt art = new(engine, reader);
            SceneIds ids = new();
            SceneServices services = new(engine, ids, art);
            using TerrainAreaRenderer terrainRenderer = new(services);

            try
            {
                runner.Begin(DeterministicRandom.Shared);
                Definition valley = state.Area;
                Assert.Equal("out:valley", valley.QualifiedId);
                Assert.Equal(TerrainDomain.Kind, RendererKinds.AreaKindOf(valley));
                Assert.True(PlaceMeshDomain.HasPlaceMesh(valley));

                // Render outdoor terrain heightfield + composed place_mesh bridge & inn building together.
                AreaLighting areaLight = runner.Lighting.EvaluateLighting(valley);
                SceneFacts facts = new([], []);
                AreaLayout layout = terrainRenderer.Show(GameAreaScene.Create(rules, set, runner, valley, AreaViewMode.FirstPerson, false, areaLight), facts);
                Assert.True(layout.SmoothGround);
                Assert.NotNull(terrainRenderer.PlaceMesh);
                Assert.True(terrainRenderer.PlaceMesh!.DrawnPartCount >= 2, "Expected composed place_mesh bridge & inn building parts.");
                Assert.True(facts.Appearances.Count >= 2, "Expected composed place_mesh Appearances emitted alongside heightfield.");

                ContinuousPoseState pose = ContinuousWorldDomain.StateOf(state.Domains);
                double startGround = runner.World.Ground(new WorldPoint(valley.QualifiedId, 2.0, 8.0, 5.0));
                Assert.InRange(startGround, -0.2, 0.25);

                // Walk east across the heightfield, up the ramp onto the raised place_mesh bridge deck (z = 1.0), and across to the inn doorway!
                runner.Execute("goto 9.0 8.0", DeterministicRandom.Shared);
                Assert.True(pose.X > 7.0 && pose.X < 11.0, $"Expected party on bridge X in (7, 11), got X={pose.X:F2}, Z={pose.Z:F2}");
                Assert.True(pose.Z > 0.75, $"Expected party walking atop raised place_mesh bridge deck Z > 0.75, got Z={pose.Z:F2}");
                Assert.True(pose.Grounded);

                // Continue across the bridge down to the inn entrance portal [15.5..17.5, 7.0..9.0, 0..3] -> transitions indoors!
                IReadOnlyList<PlayFact> enterFacts = runner.Execute("goto 16.5 8.0", DeterministicRandom.Shared);
                Assert.Equal("out:inn_interior", state.Area.QualifiedId);
                Assert.Contains(enterFacts, f => f is PlaceTravelFact { ToAreaId: "out:inn_interior", Entry: "door" });
            }
            finally
            {
                runner.DisposeSpatial();
            }
        });
    }

    [Fact]
    public void BinaryPrMesh02_RoundTripsValidatesRendersAndSchemaDescribesPlaceMesh()
    {
        // Build a 2-part PRMESH02 binary mesh: static floor + sliding door (rest_state: open, travel carries to closed).
        Vector3[] positions =
        [
            // Part 0: static floor quad [0..10] x [0..10] at Engine Y=0
            new(0, 0, 0), new(0, 0, 10), new(10, 0, 10), new(10, 0, 0),
            // Part 1: door quad at x=5, z=[3..7], y=[3..6] when open; travel = (0, -3, 0) drops it to y=[0..3] when closed!
            new(5, 3, 3), new(5, 6, 3), new(5, 6, 7), new(5, 3, 7),
        ];
        Vector3[] normals =
        [
            Vector3.UnitY, Vector3.UnitY, Vector3.UnitY, Vector3.UnitY,
            -Vector3.UnitX, -Vector3.UnitX, -Vector3.UnitX, -Vector3.UnitX,
        ];
        Vector2[] uvs =
        [
            new(0, 0), new(0, 2), new(2, 2), new(2, 0),
            new(0, 0), new(0, 1), new(1, 1), new(1, 0),
        ];
        Vector3[] travel =
        [
            Vector3.Zero, Vector3.Zero, Vector3.Zero, Vector3.Zero,
            new(0, -3, 0), new(0, -3, 0), new(0, -3, 0), new(0, -3, 0),
        ];
        uint[] indices =
        [
            0, 1, 2, 0, 2, 3,
            0, 1, 2, 0, 2, 3,
        ];
        PlaceMeshBinaryPart[] parts =
        [
            new(null, null, false, 0, 4, 0, 6, [new PlaceMeshBinaryGroup(0, 0, 6)]),
            new(0, null, false, 4, 4, 6, 6, [new PlaceMeshBinaryGroup(0, 0, 6)]),
        ];

        PlaceMeshBinary original = new(positions, normals, uvs, travel, indices, parts);
        byte[] bytes = original.Write();
        PlaceMeshBinary decoded = PlaceMeshBinary.Read(bytes, "hall.pmesh");
        Assert.Equal(4, decoded.Triangles);
        Assert.Equal(2, decoded.Parts.Count);
        Assert.Equal(0, decoded.Parts[1].Door);

        using TempModules scratch = new();
        Rules.WriteSmallRuleset(scratch);
        scratch.Module("art", "assets");
        string campDir = scratch.Module("binmod", "campaign", requires: $"{TempModules.Require("rules", "*")}, {TempModules.Require("art", "*")}");
        Directory.CreateDirectory(Path.Combine(campDir, "meshes"));
        File.WriteAllBytes(Path.Combine(campDir, "meshes", "hall.pmesh"), bytes);

        scratch.Write("rules/creation.json", """{ "type": "character-creation", "id": "c", "name": "C", "attributes": ["str"], "attribute_roll": "10", "assignment": "in-order" }""");
        scratch.Write("binmod/hero.json", """
            { "type": "character", "id": "hero", "name": "Hero",
              "vitals": { "tracks": { "hit_points": { "current": 10, "max": 10 } } },
              "stats": { "str": 10 },
              "progression": { "creation": "rules:c", "levels": [{ "class": "rules:warrior", "gain": 10 }], "experience": 0 } }
            """);
        scratch.Write("binmod/hall.json", """
            {
              "type": "area", "id": "hall", "name": "Binary Hall",
              "renderer": "place_mesh",
              "continuous": { "bounds": { "min": [0, 0, -2], "max": [10, 10, 8] }, "eye_height": 1.5, "indoor": true },
              "place_mesh": {
                "materials": [{ "id": "stone", "color": "#888888", "double_sided": true }],
                "mesh": "meshes/hall.pmesh",
                "doors": [{ "id": "gate", "part_index": 0, "duration_ms": 0, "starts_open": false }]
              },
              "entries": { "start": { "at": [2, 5], "pos": [2.0, 5.0, 0.0], "facing": "east", "yaw": 90 } }
            }
            """);
        scratch.Write("binmod/campaign.json", """
            { "type": "campaign", "id": "binmod", "name": "Binary Campaign", "start": { "area": "hall", "entry": "start" }, "party": { "min": 1, "max": 4 }, "starting_party": ["hero"] }
            """);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        Definition hall = set.Rules!.OfType(DefinitionTypes.Area).Single();
        Assert.Contains((hall, "$.place_mesh.mesh"), set.Rules.PlaceMeshes.Keys);

        // Verify binary door blocks sight while closed (offsetFactor=1 -> y=[0..3]) and clears when opened (offsetFactor=0 -> y=[3..6]).
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            Definition camp = set.Rules.OfType(DefinitionTypes.Campaign).Single();
            CampaignState st = CampaignRunner.NewState(set.Rules, camp, CampaignRunner.StartingParty(set.Rules, camp)!, seed: 1);
            CampaignRunner runner = new(set.Rules, st) { SpatialBackend = new EngineSpatialBackend(engine.Spatial) };
            try
            {
                runner.Begin(DeterministicRandom.Shared);
                Assert.False(runner.World.InSight(new WorldPoint(hall.QualifiedId, 2.0, 5.0, 1.5), new WorldPoint(hall.QualifiedId, 8.0, 5.0, 1.5)));
                runner.Execute("door gate open instant", DeterministicRandom.Shared);
                Assert.True(runner.World.InSight(new WorldPoint(hall.QualifiedId, 2.0, 5.0, 1.5), new WorldPoint(hall.QualifiedId, 8.0, 5.0, 1.5)));
            }
            finally
            {
                runner.DisposeSpatial();
            }
        });

        // Corrupted binary mesh is caught cleanly during module load.
        File.WriteAllBytes(Path.Combine(campDir, "meshes", "hall.pmesh"), "BADMAGIC"u8.ToArray());
        ModuleSet badSet = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.False(badSet.IsValid);
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "area.place_mesh" && d.JsonPath == "$.place_mesh.mesh");

        // Schema discoverability.
        using StringWriter areaSchema = new();
        Assert.Equal(0, TalesCli.Run(["schema", "area"], areaSchema, scratch.Root));
        Assert.Contains("place_mesh", areaSchema.ToString(), StringComparison.Ordinal);

        using StringWriter rendererSchema = new();
        Assert.Equal(0, TalesCli.Run(["schema", "renderers"], rendererSchema, scratch.Root));
        Assert.Contains("place_mesh", rendererSchema.ToString(), StringComparison.Ordinal);
    }

    internal static string WriteIndoorDungeonFixture(TempModules scratch)
    {
        Rules.WriteSmallRuleset(scratch);
        scratch.Write("rules/creation.json", """{ "type": "character-creation", "id": "c", "name": "C", "attributes": ["str"], "attribute_roll": "10", "assignment": "in-order" }""");
        scratch.Write("rules/gold.json", """{ "type": "currency", "id": "gold", "name": "Gold" }""");

        string art = scratch.Module("art", "assets");
        File.WriteAllBytes(Path.Combine(art, "stone.png"), CreateSolidPng(8, 8, 128, 128, 136, 255));
        File.WriteAllBytes(Path.Combine(art, "grate.png"), CreateSolidPng(8, 8, 90, 90, 95, 255));
        scratch.Write("art/stone.json", """{ "type": "asset", "id": "stone", "media": "image", "file": "stone.png" }""");
        scratch.Write("art/grate.json", """{ "type": "asset", "id": "grate", "media": "image", "file": "grate.png" }""");

        string campDir = scratch.Module("pm", "campaign", requires: $"{TempModules.Require("rules", "*")}, {TempModules.Require("art", "*")}");
        scratch.Write("pm/hero.json", """
            { "type": "character", "id": "hero", "name": "Ada",
              "vitals": { "tracks": { "hit_points": { "current": 12, "max": 12 } } },
              "stats": { "str": 14 },
              "progression": { "creation": "rules:c", "levels": [{ "class": "rules:warrior", "gain": 12 }], "experience": 0 },
              "belongings": { "balances": { "gold": 10 } } }
            """);

        // Build 44 stationary point lights (1 near at x=2.0 + 42 spread along X + 1 far at x=96.0) to prove distance-budgeted selection.
        StringBuilder lightsJson = new();
        lightsJson.Append("""{ "id": "brazier_near", "pos": [2.0, 5.0, 2.2], "color": "#ffbb66", "intensity": 2.5, "range": 10.0 }""");
        for (int i = 1; i <= 42; i++)
        {
            lightsJson.Append($$""", { "id": "brazier_mid_{{i}}", "pos": [{{(4.0 + (i * 2.1)).ToString("F1", System.Globalization.CultureInfo.InvariantCulture)}}, 5.0, 2.2], "color": "#ffcc88", "intensity": 1.8, "range": 8.0 }""");
        }

        lightsJson.Append(""", { "id": "brazier_far_42", "pos": [96.0, 5.0, 2.2], "color": "#88ccff", "intensity": 2.0, "range": 12.0 }""");

        scratch.Write("pm/events.json", """
            [
              { "type": "event", "id": "raise_bridge", "kind": "place_switch", "switch": "magic_bridge", "visible": true, "solid": true, "material": "glow" },
              { "type": "event", "id": "toll_refused", "kind": "text", "text": "The sanctum toll requires 15 gold." }
            ]
            """);

        scratch.Write("pm/dungeon.json", $$"""
            {
              "type": "area",
              "id": "dungeon",
              "name": "Vaulted Dungeon",
              "renderer": "place_mesh",
              "clock": { "mode": "real_time" },
              "continuous": {
                "bounds": { "min": [0, 0, -4], "max": [22, 10, 8] },
                "eye_height": 1.5,
                "indoor": true,
                "walk_speed": 5.0
              },
              "place_mesh": {
                "materials": [
                  { "id": "stone", "texture": "art:stone", "roughness": 0.9, "uv_scale": [0.5, 0.5], "double_sided": true },
                  { "id": "grate", "texture": "art:grate", "alpha_mode": "cutout", "alpha_cutoff": 0.5, "double_sided": true },
                  { "id": "glow", "color": "#44ddff", "emissive": true, "emissive_color": "#44ddff", "emissive_intensity": 1.5 },
                  { "id": "wood", "color": "#8a5a30", "roughness": 0.85 }
                ],
                "parts": [
                  {
                    "id": "rooms_and_walls",
                    "material": "stone",
                    "boxes": [
                      { "min": [0, 0, -0.5], "max": [10, 10, 0.0] },
                      { "min": [14, 0, -0.5], "max": [22, 10, 0.0] },
                      { "min": [5.5, 0, 0], "max": [6.0, 3.5, 4.0] },
                      { "min": [5.5, 6.5, 0], "max": [6.0, 10.0, 4.0] }
                    ]
                  },
                  {
                    "id": "portcullis_mesh",
                    "material": "grate",
                    "door": "portcullis",
                    "boxes": [
                      { "min": [5.5, 3.5, 0.0], "max": [6.0, 6.5, 3.5] }
                    ]
                  },
                  {
                    "id": "magic_bridge_mesh",
                    "material": "wood",
                    "switch": "magic_bridge",
                    "starts_hidden": true,
                    "starts_ethereal": true,
                    "boxes": [
                      { "min": [10.0, 3.0, -0.3], "max": [14.0, 7.0, 0.0] }
                    ]
                  },
                  {
                    "id": "barrier_mesh",
                    "material": "stone",
                    "switch": "barrier",
                    "boxes": [
                      { "min": [14.5, 2.0, 0.0], "max": [15.0, 8.0, 3.5] }
                    ]
                  }
                ],
                "doors": [
                  { "id": "portcullis", "travel": [0, 0, 3.5], "duration_ms": 500, "starts_open": false, "rest_state": "closed" }
                ],
                "switches": [
                  { "id": "magic_bridge", "starts_hidden": true, "starts_ethereal": true },
                  { "id": "barrier", "starts_hidden": false, "starts_ethereal": false }
                ],
                "lights": [ {{lightsJson}} ],
                "triggers": [
                  {
                    "id": "bridge_plate",
                    "kind": "plate",
                    "min": [8.0, 4.0, -0.2],
                    "max": [9.5, 6.0, 0.5],
                    "event": "raise_bridge"
                  },
                  {
                    "id": "sanctum_portal",
                    "kind": "portal",
                    "min": [16.5, 4.0, 0.0],
                    "max": [18.5, 6.0, 3.0],
                    "travel": {
                      "area": "sanctum",
                      "entry": "south_door",
                      "days": "1.5",
                      "currency": "gold",
                      "cost": "15",
                      "text": "You pass through the sanctum archway.",
                      "insufficient_event": "toll_refused"
                    }
                  }
                ]
              },
              "entries": {
                "start": { "at": [2, 5], "pos": [2.0, 5.0, 0.0], "facing": "east", "yaw": 90 }
              }
            }
            """);

        scratch.Write("pm/sanctum.json", """
            {
              "type": "area",
              "id": "sanctum",
              "name": "Inner Sanctum",
              "renderer": "place_mesh",
              "clock": { "mode": "real_time" },
              "continuous": {
                "bounds": { "min": [0, 0, -2], "max": [10, 10, 6] },
                "eye_height": 1.5,
                "indoor": true
              },
              "place_mesh": {
                "materials": [{ "id": "marble", "color": "#ddd8cc" }],
                "parts": [
                  { "id": "floor", "material": "marble", "boxes": [{ "min": [0, 0, -0.5], "max": [10, 10, 0.0] }] }
                ],
                "triggers": [
                  {
                    "id": "north_exit",
                    "kind": "border",
                    "edge": "north",
                    "margin": 0.6,
                    "travel": { "area": "dungeon", "entry": "start" }
                  }
                ]
              },
              "entries": {
                "south_door": { "at": [5, 8], "pos": [5.0, 8.0, 0.0], "facing": "north", "yaw": 0 }
              }
            }
            """);

        scratch.Write("pm/campaign.json", """
            {
              "type": "campaign",
              "id": "pm",
              "name": "Place Mesh Test",
              "clock": { "mode": "real_time", "step_ms": 50 },
              "start": { "area": "dungeon", "entry": "start" },
              "party": { "min": 1, "max": 4 },
              "starting_party": ["hero"]
            }
            """);

        return campDir;
    }

    private static string WriteOutdoorTerrainWithPlaceMeshFixture(TempModules scratch)
    {
        Rules.WriteSmallRuleset(scratch);
        scratch.Write("rules/creation.json", """{ "type": "character-creation", "id": "c", "name": "C", "attributes": ["str"], "attribute_roll": "10", "assignment": "in-order" }""");

        string art = scratch.Module("art", "assets");
        File.WriteAllBytes(Path.Combine(art, "grass.png"), CreateSolidPng(8, 8, 80, 140, 70, 255));
        File.WriteAllBytes(Path.Combine(art, "heights.png"), CreateSolidPng(16, 16, 0, 0, 0, 255));
        File.WriteAllBytes(Path.Combine(art, "wood.png"), CreateSolidPng(8, 8, 130, 90, 50, 255));
        scratch.Write("art/grass.json", """{ "type": "asset", "id": "grass", "media": "image", "file": "grass.png" }""");
        scratch.Write("art/heights.json", """{ "type": "asset", "id": "heights", "media": "image", "file": "heights.png" }""");
        scratch.Write("art/wood.json", """{ "type": "asset", "id": "wood", "media": "image", "file": "wood.png" }""");
        scratch.Write("art/surfaces.json", """
            {
              "type": "surface_set",
              "id": "meadow",
              "surfaces": {
                "grass": { "texture": "grass", "size": [4, 4] }
              }
            }
            """);

        string campDir = scratch.Module("out", "campaign", requires: $"{TempModules.Require("rules", "*")}, {TempModules.Require("art", "*")}");
        scratch.Write("out/hero.json", """
            { "type": "character", "id": "hero", "name": "Ada",
              "vitals": { "tracks": { "hit_points": { "current": 10, "max": 10 } } },
              "stats": { "str": 12 },
              "progression": { "creation": "rules:c", "levels": [{ "class": "rules:warrior", "gain": 10 }], "experience": 0 } }
            """);

        scratch.Write("out/valley.json", """
            {
              "type": "area",
              "id": "valley",
              "name": "River Valley",
              "renderer": "terrain",
              "clock": { "mode": "real_time" },
              "continuous": {
                "bounds": { "min": [0, 0, -4], "max": [24, 16, 12] },
                "eye_height": 1.5,
                "indoor": false,
                "walk_speed": 5.0
              },
              "terrain": {
                "size": [24, 16],
                "cell_size": 1.0,
                "eye_height": 1.5,
                "surfaces": "art:meadow",
                "heights": { "image": "art:heights", "low": 0, "high": 4 },
                "grounds": [{ "id": "grass", "surface": "grass" }]
              },
              "place_mesh": {
                "materials": [
                  { "id": "timber", "texture": "art:wood", "roughness": 0.9 },
                  { "id": "plaster", "color": "#e0d8c8", "roughness": 0.95 }
                ],
                "objects": [
                  {
                    "id": "river_bridge",
                    "pos": [4.0, 6.0, 0.0],
                    "ground_snap": true,
                    "parts": [
                      {
                        "id": "bridge_geom",
                        "material": "timber",
                        "ramps": [
                          { "min": [0.0, 0.0, 0.0], "max": [3.0, 4.0, 1.0], "rise_toward": "east" },
                          { "min": [7.0, 0.0, 0.0], "max": [10.0, 4.0, 1.0], "rise_toward": "west" }
                        ],
                        "boxes": [
                          { "min": [3.0, 0.0, 0.8], "max": [7.0, 4.0, 1.0] }
                        ]
                      }
                    ]
                  },
                  {
                    "id": "wayside_inn",
                    "pos": [16.0, 5.0, 0.0],
                    "ground_snap": true,
                    "parts": [
                      {
                        "id": "inn_walls",
                        "material": "plaster",
                        "boxes": [
                          { "min": [0.0, 0.0, 0.0], "max": [5.0, 1.5, 4.0] },
                          { "min": [0.0, 4.5, 0.0], "max": [5.0, 6.0, 4.0] },
                          { "min": [4.5, 1.5, 0.0], "max": [5.0, 4.5, 4.0] }
                        ]
                      }
                    ]
                  }
                ],
                "triggers": [
                  {
                    "id": "inn_door",
                    "kind": "portal",
                    "min": [15.5, 7.0, 0.0],
                    "max": [17.5, 9.0, 3.0],
                    "travel": { "area": "inn_interior", "entry": "door", "text": "You push open the inn door." }
                  }
                ]
              },
              "entries": {
                "west_bank": { "at": [2, 8], "pos": [2.0, 8.0, 0.0], "facing": "east", "yaw": 90 }
              }
            }
            """);

        scratch.Write("out/inn.json", """
            {
              "type": "area",
              "id": "inn_interior",
              "name": "Wayside Inn Common Room",
              "renderer": "place_mesh",
              "clock": { "mode": "real_time" },
              "continuous": {
                "bounds": { "min": [0, 0, -2], "max": [10, 10, 5] },
                "eye_height": 1.5,
                "indoor": true
              },
              "place_mesh": {
                "materials": [{ "id": "floor", "color": "#7a5230" }],
                "parts": [
                  { "id": "common_room", "material": "floor", "boxes": [{ "min": [0, 0, -0.5], "max": [10, 10, 0.0] }] }
                ]
              },
              "entries": {
                "door": { "at": [5, 5], "pos": [5.0, 5.0, 0.0], "facing": "north", "yaw": 0 }
              }
            }
            """);

        scratch.Write("out/campaign.json", """
            {
              "type": "campaign",
              "id": "out",
              "name": "Outdoor Composition Test",
              "clock": { "mode": "real_time", "step_ms": 50 },
              "start": { "area": "valley", "entry": "west_bank" },
              "party": { "min": 1, "max": 4 },
              "starting_party": ["hero"]
            }
            """);

        return campDir;
    }

    private static byte[] CreateSolidPng(int width, int height, byte r, byte g, byte b, byte a)
    {
        byte[] rgba = new byte[width * height * 4];
        for (int i = 0; i < rgba.Length; i += 4)
        {
            rgba[i] = r;
            rgba[i + 1] = g;
            rgba[i + 2] = b;
            rgba[i + 3] = a;
        }

        return EnvironmentalFx.EncodeRgbaPng(width, height, rgba);
    }

    private sealed class PackedDirModuleReader(IEngineContext engine, TempModules scratch) : IModuleReader
    {
        private readonly Dictionary<string, string> _packed = new(StringComparer.Ordinal);

        public T? ReadModule<T>(string location, Func<ProductContentBundle, T> read)
            where T : class
        {
            if (!_packed.TryGetValue(location, out string? container))
            {
                container = EngineContentTests.Pack(location, scratch);
                _packed[location] = container;
            }

            using ProductContentBundle bundle = ProductContentBundle.OpenContainer(engine.Content, container);
            return read(bundle);
        }
    }
}
