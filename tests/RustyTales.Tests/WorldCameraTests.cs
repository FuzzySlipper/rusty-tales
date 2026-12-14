using System.Numerics;
using System.Text;
using System.Text.Json;
using Rusty.Engine;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation.Scene;

namespace RustyTales.Tests;

/// <summary>
/// Focused tests for Den #11745 world-renderer-agnostic isometric/axonometric camera:
/// preset angles (2:1 dimetric 45/30, true isometric 45/35.264, legacy overhead 0/72),
/// Engine CameraQueries TryLookAtPose/Project/Ray round-trip picking over flat and sloped
/// heightfields, follow/pan/zoom/clamp/target, cardinal vs screen input mapping,
/// validation, deterministic `camera` CLI commands + save/load, and `tales schema camera`.
/// </summary>
public sealed class WorldCameraTests
{
    [Fact]
    public void NamedPresetsMatchExpectedAnglesTwoToOneRatioAndEngineLookAtPose()
    {
        AreaLayout layout = AreaLayout.Grid(16, 16);
        Vector3 focus = new(8.5f, 0f, 8.5f);
        const double aspect = 16.0 / 9.0;

        // 1. 2:1 dimetric ("isometric"): yaw 45 deg, pitch 30 deg.
        OrthographicWorldCameraParams dimetricParams = new(
            WorldCameraPresets.IsometricYaw,
            WorldCameraPresets.IsometricPitch,
            ExplicitOrthoSize: 8.0,
            Zoom: 1.0,
            Distance: WorldCameraPresets.IsometricDistance,
            ClampBounds: false,
            PanX: 0,
            PanZ: 0,
            TargetOverride: null,
            IsClassicOverhead: false);
        OrthographicCameraFrame dimetric = WorldCamera.BuildOrthographicFrame(layout, focus, dimetricParams, aspect);
        Assert.Equal(CameraProjectionKind.Orthographic, dimetric.Descriptor.Projection.Kind);
        Assert.Equal(45.0, dimetric.Pose.YawDegrees, 4);
        Assert.Equal(-30.0, dimetric.Pose.PitchDegrees, 4);
        Assert.True(CameraQueries.TryLookAtPose(dimetric.Pose.Position, dimetric.Target, 0, out CameraPose lookAt));
        Assert.Equal(dimetric.Pose.YawDegrees, lookAt.YawDegrees, 2);
        Assert.Equal(dimetric.Pose.PitchDegrees, lookAt.PitchDegrees, 2);

        // Verify 2:1 screen-space diamond ratio for a 1x1 world cell on the horizontal ground plane:
        // pixel X span / pixel Y span = (deltaU * aspect) / deltaV == 2.0 at pitch 30 deg (sin 30 = 0.5).
        Vector2 p0 = WorldCamera.Project(dimetric.Descriptor, aspect, new Vector3(8f, 0f, 8f)).NormalizedPoint;
        Vector2 pX = WorldCamera.Project(dimetric.Descriptor, aspect, new Vector3(9f, 0f, 8f)).NormalizedPoint;
        Vector2 pZ = WorldCamera.Project(dimetric.Descriptor, aspect, new Vector3(8f, 0f, 9f)).NormalizedPoint;
        double dxScreen = Math.Abs(pX.X - p0.X) * aspect;
        double dyScreen = Math.Abs(pX.Y - p0.Y);
        Assert.InRange(dxScreen / dyScreen, 1.99, 2.01);
        double dzXScreen = Math.Abs(pZ.X - p0.X) * aspect;
        double dzYScreen = Math.Abs(pZ.Y - p0.Y);
        Assert.InRange(dzXScreen / dzYScreen, 1.99, 2.01);

        // 2. True isometric: yaw 45 deg, pitch atan(1/sqrt(2)) ≈ 35.2644 deg -> X, Y, Z unit axes project to equal screen lengths.
        OrthographicWorldCameraParams trueIsoParams = dimetricParams with { PitchDegrees = WorldCameraPresets.TrueIsometricPitch };
        OrthographicCameraFrame trueIso = WorldCamera.BuildOrthographicFrame(layout, focus, trueIsoParams, aspect);
        Assert.InRange(WorldCameraPresets.TrueIsometricPitch, 35.264, 35.265);
        Vector2 t0 = WorldCamera.Project(trueIso.Descriptor, aspect, new Vector3(8f, 0f, 8f)).NormalizedPoint;
        Vector2 tX = WorldCamera.Project(trueIso.Descriptor, aspect, new Vector3(9f, 0f, 8f)).NormalizedPoint;
        Vector2 tY = WorldCamera.Project(trueIso.Descriptor, aspect, new Vector3(8f, 1f, 8f)).NormalizedPoint;
        Vector2 tZ = WorldCamera.Project(trueIso.Descriptor, aspect, new Vector3(8f, 0f, 9f)).NormalizedPoint;
        double lenX = double.Hypot((tX.X - t0.X) * aspect, tX.Y - t0.Y);
        double lenY = double.Hypot((tY.X - t0.X) * aspect, tY.Y - t0.Y);
        double lenZ = double.Hypot((tZ.X - t0.X) * aspect, tZ.Y - t0.Y);
        Assert.InRange(lenX / lenY, 0.99, 1.01);
        Assert.InRange(lenZ / lenY, 0.99, 1.01);

        // 3. Classic overhead preset preserves exact legacy 72 deg pitch, 0 deg yaw, distance 18, far 64.
        OrthographicWorldCameraParams overheadParams = new(
            WorldCameraPresets.OverheadYaw,
            WorldCameraPresets.OverheadPitch,
            ExplicitOrthoSize: null,
            Zoom: 1.0,
            Distance: WorldCameraPresets.OverheadDistance,
            ClampBounds: true,
            PanX: 0,
            PanZ: 0,
            TargetOverride: null,
            IsClassicOverhead: true);
        OrthographicCameraFrame overhead = WorldCamera.BuildOrthographicFrame(layout, focus, overheadParams, aspect);
        Assert.Equal(0.0, overhead.Pose.YawDegrees, 4);
        Assert.Equal(-72.0, overhead.Pose.PitchDegrees, 4);
        Assert.Equal(64.0, overhead.Descriptor.Projection.Far, 4);
    }

    [Fact]
    public void ProjectionAndPickGroundRoundTripOverFlatAndSlopedTerrain()
    {
        AreaLayout layout = AreaLayout.Grid(20, 20);
        const double aspect = 16.0 / 9.0;

        // Test both 2:1 dimetric (45/30) and rotated true isometric (135/35.264).
        (double Yaw, double Pitch)[] angles =
        [
            (45.0, 30.0),
            (135.0, WorldCameraPresets.TrueIsometricPitch),
            (-45.0, 40.0),
        ];

        // A. Flat ground (tilemap / place_mesh / mesh_kit / edge_walls).
        foreach ((double yaw, double pitch) in angles)
        {
            OrthographicWorldCameraParams p = new(yaw, pitch, 9.0, 1.0, 24.0, false, 0, 0, null, false);
            OrthographicCameraFrame frame = WorldCamera.BuildOrthographicFrame(layout, new Vector3(10.5f, 0f, 10.5f), p, aspect);

            foreach ((int cx, int cy) in new[] { (8, 9), (10, 10), (12, 11) })
            {
                Vector3 center = new(cx + 0.5f, 0f, cy + 0.5f);
                CameraProjectionResult proj = WorldCamera.Project(frame.Descriptor, aspect, center);
                Assert.True(proj.InClip);

                WorldPickResult pick = WorldCamera.PickGround(frame.Descriptor, aspect, proj.NormalizedPoint, null, 1f, 20, 20, 0f);
                Assert.True(pick.Hit);
                Assert.True(pick.InBounds);
                Assert.Equal(cx, pick.CellX);
                Assert.Equal(cy, pick.CellY);
                Assert.InRange(Vector3.Distance(pick.WorldPoint, center), 0f, 0.01f);
            }
        }

        // B. Sloped terrain heightfield ground.
        static float TerrainHeight(float x, float z) => 1.5f + (0.65f * MathF.Sin(x * 0.45f) * MathF.Cos(z * 0.45f));

        OrthographicWorldCameraParams terrainCamParams = new(45.0, 30.0, 9.0, 1.0, 24.0, false, 0, 0, null, false);
        OrthographicCameraFrame terrainFrame = WorldCamera.BuildOrthographicFrame(layout, new Vector3(10.5f, TerrainHeight(10.5f, 10.5f), 10.5f), terrainCamParams, aspect, TerrainHeight);

        foreach ((int cx, int cy) in new[] { (9, 9), (10, 11), (11, 10) })
        {
            float wx = cx + 0.5f;
            float wz = cy + 0.5f;
            Vector3 surface = new(wx, TerrainHeight(wx, wz), wz);
            CameraProjectionResult proj = WorldCamera.Project(terrainFrame.Descriptor, aspect, surface);
            Assert.True(proj.InClip);

            WorldPickResult pick = WorldCamera.PickGround(terrainFrame.Descriptor, aspect, proj.NormalizedPoint, TerrainHeight, 1f, 20, 20, terrainFrame.Target.Y);
            Assert.True(pick.Hit);
            Assert.True(pick.InBounds);
            Assert.Equal(cx, pick.CellX);
            Assert.Equal(cy, pick.CellY);
            Assert.InRange(Vector3.Distance(pick.WorldPoint, surface), 0f, 0.02f);
        }
    }

    [Fact]
    public void FollowZoomClampPanAndTargetOverrideBehaveDeterministically()
    {
        AreaLayout layout = AreaLayout.Grid(20, 20);
        const double aspect = 16.0 / 9.0;

        OrthographicWorldCameraParams baseParams = new(45.0, 30.0, 8.0, 1.0, 24.0, true, 0, 0, null, false);
        OrthographicCameraFrame f1 = WorldCamera.BuildOrthographicFrame(layout, new Vector3(10.5f, 0f, 10.5f), baseParams, aspect);
        OrthographicCameraFrame fZoomIn = WorldCamera.BuildOrthographicFrame(layout, new Vector3(10.5f, 0f, 10.5f), baseParams with { Zoom = 2.0 }, aspect);
        OrthographicCameraFrame fZoomOut = WorldCamera.BuildOrthographicFrame(layout, new Vector3(10.5f, 0f, 10.5f), baseParams with { Zoom = 0.5 }, aspect);

        Assert.Equal(8.0, f1.OrthoHeight, 4);
        Assert.Equal(4.0, fZoomIn.OrthoHeight, 4);
        Assert.Equal(16.0, fZoomOut.OrthoHeight, 4);

        // Clamped corner keeps focus inside [margin, width-margin]; unclamped allows free pan outside.
        OrthographicCameraFrame clamped = WorldCamera.BuildOrthographicFrame(layout, new Vector3(0.5f, 0f, 0.5f), baseParams with { PanX = -5, PanZ = -5, ClampBounds = true }, aspect);
        OrthographicCameraFrame unclamped = WorldCamera.BuildOrthographicFrame(layout, new Vector3(0.5f, 0f, 0.5f), baseParams with { PanX = -5, PanZ = -5, ClampBounds = false }, aspect);
        Assert.True(clamped.Target.X > 0.5f);
        Assert.True(clamped.Target.Z > 0.5f);
        Assert.Equal(-4.5f, unclamped.Target.X, 3);
        Assert.Equal(-4.5f, unclamped.Target.Z, 3);

        // Explicit target override locks camera onto that world point regardless of party focus.
        OrthographicCameraFrame locked = WorldCamera.BuildOrthographicFrame(layout, new Vector3(2f, 0f, 2f), baseParams with { TargetOverride = new Vector3(14f, 1.5f, 12f) }, aspect);
        Assert.Equal(new Vector3(14f, 1.5f, 12f), locked.Target);
    }

    [Fact]
    public void DirectionalInputMappingHandlesCardinalAndScreenYawRotation()
    {
        WorldCameraSpec cardinalIso = new("isometric", "orthographic", 45, 30, null, 1, 24, true, "cardinal", 0, 0, null, null, true);
        Assert.Equal("north", WorldCameraConfig.MapDirectionalIntent("party.forward", cardinalIso));
        Assert.Equal("east", WorldCameraConfig.MapDirectionalIntent("party.right", cardinalIso));
        Assert.Equal("south", WorldCameraConfig.MapDirectionalIntent("party.back", cardinalIso));
        Assert.Equal("west", WorldCameraConfig.MapDirectionalIntent("party.left", cardinalIso));

        // Screen mapping rotates cleanly by 90-degree quadrants around yaw while keeping exact +45 deg deterministic.
        WorldCameraSpec screen45 = cardinalIso with { InputMapping = "screen", Yaw = 45 };
        Assert.Equal("north", WorldCameraConfig.MapDirectionalIntent("party.forward", screen45));
        Assert.Equal("east", WorldCameraConfig.MapDirectionalIntent("party.right", screen45));

        WorldCameraSpec screen90 = screen45 with { Yaw = 90 };
        Assert.Equal("east", WorldCameraConfig.MapDirectionalIntent("party.forward", screen90));
        Assert.Equal("south", WorldCameraConfig.MapDirectionalIntent("party.right", screen90));
        Assert.Equal("west", WorldCameraConfig.MapDirectionalIntent("party.back", screen90));
        Assert.Equal("north", WorldCameraConfig.MapDirectionalIntent("party.left", screen90));

        WorldCameraSpec screen180 = screen45 with { Yaw = 180 };
        Assert.Equal("south", WorldCameraConfig.MapDirectionalIntent("party.forward", screen180));
        Assert.Equal("west", WorldCameraConfig.MapDirectionalIntent("party.right", screen180));

        WorldCameraSpec screen270 = screen45 with { Yaw = -90 };
        Assert.Equal("west", WorldCameraConfig.MapDirectionalIntent("party.forward", screen270));
        Assert.Equal("north", WorldCameraConfig.MapDirectionalIntent("party.right", screen270));
    }

    [Fact]
    public void WorldAgnosticCameraConfigValidationCliCommandsSaveLoadAndSchemaWork()
    {
        using TempModules modules = new();
        Rules.WriteSmallRuleset(modules);
        modules.Module("art", "assets");
        modules.Write("rules/creation.json", """
            { "type": "character-creation", "id": "c", "name": "C", "attributes": ["str"], "attribute_roll": "10", "assignment": "in-order" }
            """);

        string campaign = modules.Module("iso-demo", "campaign", requires: $"{TempModules.Require("rules", "*")}, {TempModules.Require("art", "*")}");
        modules.Write("iso-demo/campaign.json", """
            {
              "type": "campaign",
              "id": "iso_demo",
              "name": "Iso Demo",
              "start": { "area": "room", "entry": "in" },
              "party": { "min": 1, "max": 4 },
              "starting_party": ["hero"],
              "camera": { "preset": "isometric", "zoom": 1.0 }
            }
            """);
        modules.Write("iso-demo/hero.json", """
            {
              "type": "npc",
              "id": "hero",
              "character": {
                "name": "Hero",
                "creation": "rules:c",
                "levels": [{ "class": "rules:warrior", "gain": 12 }],
                "experience": 0,
                "attributes": { "str": 10 },
                "tracks": { "hit_points": { "current": 12, "max": 12 } },
                "balances": {},
                "equipment": [],
                "pack": [],
                "conditions": []
              }
            }
            """);
        // Edge-wall area inheriting campaign isometric camera (no tilemap needed!).
        modules.Write("iso-demo/room.json", """
            {
              "type": "area",
              "id": "room",
              "name": "Stone Hall",
              "map": [
                "+--+--+--+",
                "|        |",
                "+  +  +  +",
                "|        |",
                "+--+--+--+"
              ],
              "entries": { "in": { "at": [1, 1], "facing": "north" } }
            }
            """);
        // Place-mesh area explicitly opting into true_isometric.
        modules.Write("iso-demo/courtyard.json", """
            {
              "type": "area",
              "id": "courtyard",
              "name": "Card Courtyard",
              "renderer": "place_mesh",
              "camera": { "preset": "true_isometric", "ortho_size": 7.5, "input_mapping": "screen" },
              "map": [
                "+--+--+--+",
                "|        |",
                "+--+--+--+"
              ],
              "place_mesh": {
                "materials": [{ "id": "stone", "color": "#888078" }],
                "parts": [
                  {
                    "id": "floor",
                    "material": "stone",
                    "quads": [
                      { "corners": [[0, 0, 0], [3, 0, 0], [3, 0, 1], [0, 0, 1]] }
                    ]
                  }
                ]
              },
              "entries": { "in": { "at": [1, 0], "facing": "east" } }
            }
            """);

        ModuleSet set = ModuleLoader.Load(campaign, []);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campDef = rules.OfType(DefinitionTypes.Campaign).Single();
        Definition roomDef = rules.Find(DefinitionTypes.Area, "iso-demo:room", out _)!;
        Definition courtDef = rules.Find(DefinitionTypes.Area, "iso-demo:courtyard", out _)!;

        // Both edge_walls and place_mesh areas resolve to orthographic isometric cameras without tilemaps.
        WorldCameraSpec roomCam = WorldCameraConfig.Resolve(roomDef, campDef, null, hasTilemap: false);
        Assert.True(roomCam.IsOrthographic);
        Assert.True(roomCam.IsIsometric);
        Assert.Equal(45.0, roomCam.Yaw, 4);
        Assert.Equal(30.0, roomCam.Pitch, 4);

        WorldCameraSpec courtCam = WorldCameraConfig.Resolve(courtDef, campDef, null, hasTilemap: false);
        Assert.Equal("true_isometric", courtCam.Preset);
        Assert.InRange(courtCam.Pitch, 35.264, 35.265);
        Assert.Equal(7.5, courtCam.OrthoSize);
        Assert.Equal("screen", courtCam.InputMapping);

        // Exercise deterministic `camera` commands + save/load round-trip.
        CampaignState state = CampaignRunner.NewState(rules, campDef, CampaignRunner.StartingParty(rules, campDef)!, 7);
        CampaignRunner runner = new(rules, state);
        ITalesRandom random = DeterministicRandom.Shared;
        runner.Begin(random);

        List<PlayFact> statusFacts = runner.Execute("camera status", random);
        Assert.Contains(statusFacts.OfType<WorldCameraFact>(), f => f.Preset == "isometric" && f.Projection == "orthographic");

        runner.Execute("camera preset true_isometric", random);
        runner.Execute("camera zoom 1.5", random);
        runner.Execute("camera pan east 2", random);
        runner.Execute("camera cell 2 1", random);
        runner.Execute("camera input screen", random);

        WorldCameraSpec updated = WorldCameraDomain.ResolveFor(runner);
        Assert.Equal("true_isometric", updated.Preset);
        Assert.Equal(1.5, updated.Zoom, 4);
        Assert.Equal(2.0, updated.PanX, 4);
        Assert.Equal((2, 1), updated.SelectedCell);
        Assert.Equal("screen", updated.InputMapping);

        // Save and reload preserves camera overrides deterministically.
        string saved = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> problems = [];
        CampaignState? reloadedState = SaveFile.Read(Encoding.UTF8.GetBytes(saved), "cam.save.json", set, problems);
        Assert.NotNull(reloadedState);
        Assert.Empty(problems);
        CampaignRunner reloaded = new(rules, reloadedState!);
        WorldCameraSpec loadedCam = WorldCameraDomain.ResolveFor(reloaded);
        Assert.Equal("true_isometric", loadedCam.Preset);
        Assert.Equal(1.5, loadedCam.Zoom, 4);
        Assert.Equal(2.0, loadedCam.PanX, 4);
        Assert.Equal((2, 1), loadedCam.SelectedCell);
        Assert.Equal("screen", loadedCam.InputMapping);

        reloaded.Execute("camera follow", random);
        Assert.Equal(0.0, WorldCameraDomain.ResolveFor(reloaded).PanX, 4);

        reloaded.Execute("camera reset", random);
        Assert.Equal("isometric", WorldCameraDomain.ResolveFor(reloaded).Preset);
        Assert.Null(WorldCameraDomain.ResolveFor(reloaded).SelectedCell);

        // Verify `tales schema camera` (text + json).
        using StringWriter textOut = new();
        Assert.Equal(0, TalesCli.Run(["schema", "camera"], textOut, modules.Root));
        Assert.Contains("true_isometric", textOut.ToString(), StringComparison.Ordinal);
        Assert.Contains("camera preset", textOut.ToString(), StringComparison.Ordinal);

        using StringWriter jsonOut = new();
        Assert.Equal(0, TalesCli.Run(["schema", "camera", "--json"], jsonOut, modules.Root));
        using JsonDocument doc = JsonDocument.Parse(jsonOut.ToString());
        Assert.Equal("camera", doc.RootElement.GetProperty("name").GetString());
        Assert.Contains(doc.RootElement.GetProperty("presets").EnumerateArray(), p => p.GetProperty("name").GetString() == "isometric");

        // Verify validation catches out-of-range pitch/zoom/ortho_size.
        modules.Write("iso-demo/bad_cam.json", """
            {
              "type": "area",
              "id": "bad_cam",
              "name": "Bad Cam",
              "camera": { "preset": "isometric", "pitch": 95, "zoom": 0.1, "ortho_size": -2 },
              "map": ["+--+", "|  |", "+--+"],
              "entries": { "in": { "at": [0, 0], "facing": "north" } }
            }
            """);
        ModuleSet bad = ModuleLoader.Load(campaign, []);
        Assert.False(bad.IsValid);
        Assert.Contains(bad.Diagnostics, d => d.Rule == "camera.pitch");
        Assert.Contains(bad.Diagnostics, d => d.Rule == "camera.zoom");
        Assert.Contains(bad.Diagnostics, d => d.Rule == "camera.ortho-size");
    }

    [Fact]
    public void ProjectCellQuad_stays_inside_cell_across_stepped_floor_cliffs()
    {
        AreaLayout layout = AreaLayout.Grid(6, 6);
        OrthographicWorldCameraParams iso = new(
            YawDegrees: 45.0,
            PitchDegrees: 30.0,
            ExplicitOrthoSize: 6.0,
            Zoom: 1.0,
            Distance: 24.0,
            ClampBounds: false,
            PanX: 0.0,
            PanZ: 0.0,
            TargetOverride: null,
            IsClassicOverhead: false);
        OrthographicCameraFrame frame = WorldCamera.BuildOrthographicFrame(layout, new Vector3(3.5f, 0.5f, 1.5f), iso, aspect: 16.0 / 9.0);

        // Cell (3, 1) is a raised platform (y=0.5), while neighboring cells drop to y=0.0.
        float SteppedGround(float x, float z) => (int)MathF.Floor(x) == 3 && (int)MathF.Floor(z) == 1 ? 0.5f : 0f;

        Vector2[] quad = WorldCamera.ProjectCellQuad(frame.Descriptor, frame.Aspect, 3, 1, 1f, SteppedGround);
        // Opposite corners must stay symmetric (parallel 2:1 diamond, not pulled down by adjacent cliff).
        Vector2 edge01 = quad[1] - quad[0];
        Vector2 edge32 = quad[2] - quad[3];
        Assert.InRange(Vector2.Distance(edge01, edge32), 0f, 1e-4f);
        Vector2 edge03 = quad[3] - quad[0];
        Vector2 edge12 = quad[2] - quad[1];
        Assert.InRange(Vector2.Distance(edge03, edge12), 0f, 1e-4f);
    }
}
