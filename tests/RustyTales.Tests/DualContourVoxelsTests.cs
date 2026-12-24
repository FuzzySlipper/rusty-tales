using System.Text;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Modules;
using RustyTales.Game;
using RustyTales.Game.Presentation;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation;
using RustyTales.Presentation.Scene;
using RustyTales.Sdk.Presentation;
using Xunit;

namespace RustyTales.Tests;

public sealed class DualContourVoxelsTests
{
    [Fact]
    public void ValidationRejectsInvalidSurfaceCharacterAndBrushParams()
    {
        using TempModules scratch = new();
        string artDir = WriteModuleFiles(
            scratch,
            "dc-bad-art",
            """{ "format": 1, "id": "dc-bad-art", "kind": "assets", "version": "0.1.0", "title": "DC Bad Art", "requires": [], "provenance": "Test fixture." }""",
            ("art.json", """
            [
              { "type": "asset", "id": "stone_tex", "media": "image", "file": "img/stone.png" },
              {
                "type": "surface_set",
                "id": "bad_set",
                "surfaces": {
                  "rock": {
                    "texture": "stone_tex",
                    "surface_mode": "dual_contouring",
                    "placement": "smooth",
                    "crease_angle": 220,
                    "vertex_roughness": 0.9
                  }
                }
              }
            ]
            """));
        Directory.CreateDirectory(Path.Combine(artDir, "img"));
        File.WriteAllBytes(Path.Combine(artDir, "img", "stone.png"), SolidPng(4, 4, 120, 120, 120));

        string rulesDir = WriteModuleFiles(
            scratch,
            "dc-bad-rules",
            """{ "format": 1, "id": "dc-bad-rules", "kind": "ruleset", "version": "0.1.0", "title": "DC Bad Rules", "requires": [], "provenance": "Test fixture." }""",
            ("rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Str", "min": 1, "max": 20, "default": 10 },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Std", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "hero", "name": "Hero", "actions": [], "levels": [{ "xp": 0, "hp": "10" }] }
            ]
            """));

        string campDir = WriteModuleFiles(
            scratch,
            "dc-bad-camp",
            """{ "format": 1, "id": "dc-bad-camp", "kind": "campaign", "version": "0.1.0", "title": "DC Bad Camp", "requires": [{ "id": "dc-bad-rules", "version": "^0.1.0" }, { "id": "dc-bad-art", "version": "^0.1.0" }], "provenance": "Test fixture." }""",
            ("campaign.json", """
            [
              { "type": "character", "id": "scout", "name": "Scout", "vitals": { "tracks": { "hp": { "current": 10, "max": 10 } } }, "stats": { "str": 10 }, "progression": { "creation": "dc-bad-rules:std", "levels": [{ "class": "dc-bad-rules:hero", "gain": 10 }], "experience": 0 } },
              {
                "type": "campaign",
                "id": "main",
                "name": "DC Bad",
                "party": { "min": 1, "max": 1 },
                "start": { "area": "cave", "entry": "start" },
                "starting_party": ["scout"]
              },
              {
                "type": "area",
                "id": "cave",
                "name": "Cave",
                "renderer": "voxels",
                "map": [
                  "+--+--+",
                  "|     |",
                  "+--+--+"
                ],
                "voxels": {
                  "surfaces": "dc-bad-art:bad_set",
                  "walls": "rock",
                  "floors": "rock",
                  "surface_mode": "dual_contouring",
                  "vertex_occlusion": 1.5,
                  "brushes": [
                    { "shape": "sphere", "op": "add", "center": [1.0, 0.5, 0.5], "radius": 0 },
                    { "shape": "box", "op": "subtract", "min": [2.0, 0.2, 0.2], "max": [1.0, 0.8, 0.8], "strength": 2.0 }
                  ]
                },
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              }
            ]
            """));

        ModuleSet badArtResult = ModuleLoader.Load(artDir, [scratch.Root]);
        Assert.False(badArtResult.IsValid);
        Assert.Contains(badArtResult.Diagnostics, d => d.JsonPath?.Contains("crease_angle", StringComparison.Ordinal) == true);
        Assert.Contains(badArtResult.Diagnostics, d => d.JsonPath?.Contains("vertex_roughness", StringComparison.Ordinal) == true);

        // Fix surface_set so ReadChecks pass and SetChecks run on area.voxels.
        File.WriteAllText(Path.Combine(artDir, "art.json"), """
        [
          { "type": "asset", "id": "stone_tex", "media": "image", "file": "img/stone.png" },
          {
            "type": "surface_set",
            "id": "bad_set",
            "surfaces": {
              "rock": {
                "texture": "stone_tex",
                "surface_mode": "dual_contouring",
                "placement": "smooth",
                "crease_angle": 90,
                "vertex_roughness": 0.2
              }
            }
          }
        ]
        """);

        ModuleSet result = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.False(result.IsValid);
        Assert.Contains(result.Diagnostics, d => d.JsonPath?.Contains("vertex_occlusion", StringComparison.Ordinal) == true);
        Assert.Contains(result.Diagnostics, d => d.JsonPath?.Contains("brushes[0].surface", StringComparison.Ordinal) == true);
        Assert.Contains(result.Diagnostics, d => d.JsonPath?.Contains("brushes[0].radius", StringComparison.Ordinal) == true);
        Assert.Contains(result.Diagnostics, d => d.JsonPath?.Contains("brushes[1].strength", StringComparison.Ordinal) == true);
        Assert.Contains(result.Diagnostics, d => d.JsonPath?.Contains("brushes[1]", StringComparison.Ordinal) == true && d.Message.Contains("min", StringComparison.Ordinal));
    }

    [Fact]
    public void DualContouringMixedSurfacesStaticBrushesAndIncrementalSculptingWorkOnEngineTestHost()
    {
        using TempModules scratch = new();
        string artDir = WriteModuleFiles(
            scratch,
            "dc-art",
            """{ "format": 1, "id": "dc-art", "kind": "assets", "version": "0.1.0", "title": "DC Art", "requires": [], "provenance": "Test fixture." }""",
            ("art.json", """
            [
              { "type": "asset", "id": "brick_tex", "media": "image", "file": "img/brick.png" },
              { "type": "asset", "id": "rock_tex", "media": "image", "file": "img/rock.png" },
              { "type": "asset", "id": "moss_tex", "media": "image", "file": "img/moss.png" },
              {
                "type": "surface_set",
                "id": "cavern",
                "surfaces": {
                  "brick": {
                    "texture": "brick_tex",
                    "size": [1, 1],
                    "surface_mode": "greedy_cubes"
                  },
                  "rock": {
                    "texture": "rock_tex",
                    "size": [1.5, 1.5],
                    "projection": "triplanar",
                    "triplanar_sharpness": 4,
                    "surface_mode": "dual_contouring",
                    "placement": "smooth",
                    "crease_angle": 45,
                    "vertex_roughness": 0.2
                  },
                  "moss": {
                    "texture": "moss_tex",
                    "size": [1, 1],
                    "projection": "triplanar",
                    "surface_mode": "dual_contouring",
                    "placement": "sharp",
                    "crease_angle": 120,
                    "vertex_roughness": 0.1
                  }
                }
              }
            ]
            """));
        Directory.CreateDirectory(Path.Combine(artDir, "img"));
        File.WriteAllBytes(Path.Combine(artDir, "img", "brick.png"), SolidPng(4, 4, 150, 110, 90));
        File.WriteAllBytes(Path.Combine(artDir, "img", "rock.png"), SolidPng(4, 4, 110, 115, 120));
        File.WriteAllBytes(Path.Combine(artDir, "img", "moss.png"), SolidPng(4, 4, 70, 140, 70));

        string rulesDir = WriteModuleFiles(
            scratch,
            "dc-rules",
            """{ "format": 1, "id": "dc-rules", "kind": "ruleset", "version": "0.1.0", "title": "DC Rules", "requires": [], "provenance": "Test fixture." }""",
            ("rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Str", "min": 1, "max": 20, "default": 10 },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Std", "attributes": ["str"], "method": "roll", "attribute_roll": "10" },
              { "type": "class", "id": "hero", "name": "Hero", "actions": [], "levels": [{ "xp": 0, "hp": "10" }] }
            ]
            """));

        string campDir = WriteModuleFiles(
            scratch,
            "dc-camp",
            """
            {
              "format": 1,
              "id": "dc-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "DC Cavern",
              "requires": [{ "id": "dc-rules", "version": "^0.1.0" }, { "id": "dc-art", "version": "^0.1.0" }],
              "provenance": "Test fixture.",
              "scripts": {
                "files": ["scripts/sculpt.ts"]
              }
            }
            """,
            ("campaign.json", """
            [
              { "type": "character", "id": "delver", "name": "Delver", "vitals": { "tracks": { "hp": { "current": 10, "max": 10 } } }, "stats": { "str": 10 }, "progression": { "creation": "dc-rules:std", "levels": [{ "class": "dc-rules:hero", "gain": 10 }], "experience": 0 } },
              {
                "type": "campaign",
                "id": "main",
                "name": "DC Cavern",
                "party": { "min": 1, "max": 1 },
                "start": { "area": "cavern", "entry": "start" },
                "starting_party": ["delver"]
              },
              {
                "type": "area",
                "id": "cavern",
                "name": "Cavern",
                "renderer": "voxels",
                "map": [
                  "+--+--+--+",
                  "|        |",
                  "+--+  +--+",
                  "|  |     |",
                  "+--+--+--+"
                ],
                "voxels": {
                  "surfaces": "dc-art:cavern",
                  "walls": "rock",
                  "floors": "brick",
                  "ceilings": "rock",
                  "resolution": 4,
                  "wall_thickness": 1,
                  "surface_mode": "dual_contouring",
                  "vertex_occlusion": 0.65,
                  "brushes": [
                    { "shape": "sphere", "op": "add", "center": [1.5, 0.5, 0.5], "radius": 0.35, "surface": "rock", "strength": 1.0 }
                  ]
                },
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              }
            ]
            """),
            ("scripts/sculpt.ts", """
            command("sculpt-demo", function () {
              op({ op: "sculpt_voxels", shape: "sphere", operation: "add", pos: { x: 2.5, y: 0.5, z: 0.5 }, radius: 0.35, surface: "moss", strength: 1.0 });
              op({ op: "sculpt_voxels", shape: "box", operation: "subtract", min: [0.8, 1.2, 0.0], max: [1.3, 1.8, 0.8], preserve_floor: true });
              op({ op: "sculpt_voxels", shape: "sphere", operation: "smooth", pos: { x: 1.5, y: 0.5, z: 0.5 }, radius: 0.4, strength: 0.5 });
              op({ op: "carve_voxels", pos: { x: 1.0, y: 1.5, z: 0.5 }, radius_voxels: 1.5, smooth: true, preserve_floor: true, scorch_surface: "moss" });
            });
            command("shot-2", function () {
              op({ op: "carve_voxels", pos: { x: 1.0, y: 1.25, z: 0.75 }, radius_voxels: 1.5, smooth: true, preserve_floor: true, scorch_surface: "moss" });
            });
            command("shot-3", function () {
              op({ op: "carve_voxels", pos: { x: 1.0, y: 1.75, z: 0.75 }, radius_voxels: 1.5, smooth: true, preserve_floor: true, scorch_surface: "moss" });
            });
            command("sculpt-reset", function () {
              op({ op: "sculpt_voxels", reset: true });
            });
            """),
            ("scripts/out/sculpt.js", """
            command("sculpt-demo", function () {
              op({ op: "sculpt_voxels", shape: "sphere", operation: "add", pos: { x: 2.5, y: 0.5, z: 0.5 }, radius: 0.35, surface: "moss", strength: 1.0 });
              op({ op: "sculpt_voxels", shape: "box", operation: "subtract", min: [0.8, 1.2, 0.0], max: [1.3, 1.8, 0.8], preserve_floor: true });
              op({ op: "sculpt_voxels", shape: "sphere", operation: "smooth", pos: { x: 1.5, y: 0.5, z: 0.5 }, radius: 0.4, strength: 0.5 });
              op({ op: "carve_voxels", pos: { x: 1.0, y: 1.5, z: 0.5 }, radius_voxels: 1.5, smooth: true, preserve_floor: true, scorch_surface: "moss" });
            });
            command("shot-2", function () {
              op({ op: "carve_voxels", pos: { x: 1.0, y: 1.25, z: 0.75 }, radius_voxels: 1.5, smooth: true, preserve_floor: true, scorch_surface: "moss" });
            });
            command("shot-3", function () {
              op({ op: "carve_voxels", pos: { x: 1.0, y: 1.75, z: 0.75 }, radius_voxels: 1.5, smooth: true, preserve_floor: true, scorch_surface: "moss" });
            });
            command("sculpt-reset", function () {
              op({ op: "sculpt_voxels", reset: true });
            });
            """));

        List<string> containers = new[] { rulesDir, artDir, campDir }
            .Select(path => EngineContentTests.Pack(path, scratch))
            .ToList();
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            TalesDebugModule debug = new(session, engine, () => { });
            Assert.True(debug.Start("dc-camp", "42").Succeeded);

            CampaignRunner runner = session.Runner!;
            CampaignState state = runner.State;

            SceneIds ids = new();
            SceneArt art = new(engine, library);
            using VoxelAreaRenderer renderer = new(new SceneServices(engine, ids, art));
            AreaScene areaScene = GameAreaScene.Create(runner.Rules, session.Set!, runner, state.Area, AreaViewMode.FirstPerson, dark: false, runner.Lighting.EvaluateLighting(state.Area));
            SceneFacts sceneFacts = new([], []);

            // Initial build applies mixed greedy_cubes + dual_contouring surfaces, vertex_occlusion, and static brush.
            renderer.Show(areaScene, sceneFacts);
            Assert.Equal(1, renderer.StaticVoxelBuildCount);
            Assert.Equal(0, renderer.IncrementalDensityEditCount);

            // Static sphere brush added solid rock inside cell (1.5, 0.5, 0.5) -> voxel (6, 2, 2) has negative density!
            VoxelDensitySample? staticMound = renderer.ReadDensityAt(6, 2, 2);
            Assert.NotNull(staticMound);
            Assert.True(staticMound!.Value.Density < 0f, $"Expected negative density inside static add sphere, got {staticMound.Value.Density}.");

            // Runtime moss mound at (2.5, 0.5, 0.5) -> voxel (10, 2, 2) is empty before sculpt_demo.
            VoxelDensitySample? beforeMoss = renderer.ReadDensityAt(10, 2, 2);
            Assert.True(beforeMoss is null || beforeMoss.Value.Density >= 0f);

            // Run TS command that invokes sculpt_voxels (add, subtract, smooth) + smooth carve_voxels with scorch_surface.
            runner.Execute("sculpt-demo", DeterministicRandom.Shared);
            Assert.True(state.Features.VoxelDensityRevision > 0);
            Assert.True(state.Features.VoxelDensityBrushes.TryGetValue(state.Area.QualifiedId, out List<VoxelDensityBrush>? brushes));
            Assert.Equal(5, brushes!.Count); // add + box subtract + smooth + smooth carve subtract + scorch paint
            Assert.Equal("box", brushes[1].Shape);
            Assert.True(brushes[1].MinZ > 0.0, "preserve_floor should clamp box MinZ above floor.");

            // Second Show applies all 5 runtime brushes INCREMENTALLY with ZERO static rebuild!
            renderer.Show(areaScene, sceneFacts);
            Assert.Equal(1, renderer.StaticVoxelBuildCount);
            Assert.Equal(1, renderer.IncrementalDensityEditCount);
            Assert.Equal(5, renderer.AppliedDensityBrushCount);

            // The first moss in the area changes no surface's shape, so the Engine does not mesh the area again (#12317).
            Assert.Equal(1, renderer.MaterialSurfaceConfigureCount);
            // Its material is bound since the area was built, so the first carve only refreshes the chunks it touched.
            Assert.Equal(1, renderer.PresentationRefreshCount);

            // R12284-1: Second AND third distinct holes on the same wall reusing the already-bound "moss" scorch
            // material must each call RefreshScene(_scene) and advance presented SourceRevision/MeshRevision!
            int refreshesBefore = renderer.PresentationRefreshCount;
            runner.Execute("shot-2", DeterministicRandom.Shared);
            renderer.Show(areaScene, sceneFacts);
            Assert.Equal(1, renderer.StaticVoxelBuildCount);
            Assert.Equal(2, renderer.IncrementalDensityEditCount);
            Assert.Equal(7, renderer.AppliedDensityBrushCount);
            Assert.Equal(refreshesBefore + 1, renderer.PresentationRefreshCount);
            Assert.NotNull(renderer.LastPresentationReadout);
            VoxelScenePresentationReadout shot2Readout = renderer.LastPresentationReadout!.Value;
            Assert.True(shot2Readout.Present);
            Assert.True(shot2Readout.PublishedMeshCount > 0);

            runner.Execute("shot-3", DeterministicRandom.Shared);
            renderer.Show(areaScene, sceneFacts);
            Assert.Equal(1, renderer.StaticVoxelBuildCount);
            Assert.Equal(3, renderer.IncrementalDensityEditCount);
            Assert.Equal(9, renderer.AppliedDensityBrushCount);
            Assert.Equal(refreshesBefore + 2, renderer.PresentationRefreshCount);
            VoxelScenePresentationReadout shot3Readout = renderer.LastPresentationReadout!.Value;
            Assert.True(shot3Readout.Present);
            Assert.True(shot3Readout.PublishedMeshCount > 0);
            Assert.True(shot3Readout.SourceRevision > shot2Readout.SourceRevision, $"Expected SourceRevision to advance on shot 3 ({shot3Readout.SourceRevision} > {shot2Readout.SourceRevision}).");
            Assert.True(shot3Readout.MeshRevision > shot2Readout.MeshRevision, $"Expected MeshRevision to advance on shot 3 ({shot3Readout.MeshRevision} > {shot2Readout.MeshRevision}).");

            // Runtime add sphere turned voxel (10, 2, 2) solid (negative signed density)!
            VoxelDensitySample? afterMoss = renderer.ReadDensityAt(10, 2, 2);
            Assert.NotNull(afterMoss);
            Assert.True(afterMoss!.Value.Density < 0f, $"Expected negative density inside runtime moss add sphere, got {afterMoss.Value.Density}.");

            // Save/load preserves all density brushes cleanly with zero diagnostics.
            byte[] saved = Encoding.UTF8.GetBytes(SaveFile.ToJson(state, session.Set!));
            List<ModuleDiagnostic> problems = [];
            CampaignState? reloaded = SaveFile.Read(saved, "save.json", session.Set!, problems);
            Assert.Empty(problems);
            Assert.NotNull(reloaded);
            Assert.Equal(9, reloaded!.Features.VoxelDensityBrushes[state.Area.QualifiedId].Count);
            Assert.Equal("moss", reloaded.Features.VoxelDensityBrushes[state.Area.QualifiedId][0].Surface);
            Assert.Equal(0.5, reloaded.Features.VoxelDensityBrushes[state.Area.QualifiedId][2].Strength, 3);

            // Reset clears runtime brushes and cleanly rebuilds the session so the moss mound disappears.
            runner.Execute("sculpt-reset", DeterministicRandom.Shared);
            renderer.Show(areaScene, sceneFacts);
            Assert.Equal(2, renderer.StaticVoxelBuildCount);
            Assert.Equal(0, renderer.AppliedDensityBrushCount);

            VoxelDensitySample? afterReset = renderer.ReadDensityAt(10, 2, 2);
            Assert.True(afterReset is null || afterReset.Value.Density >= 0f, $"Expected reset to restore empty space at (10,2,2), got {afterReset?.Density}.");
        });
    }
}
