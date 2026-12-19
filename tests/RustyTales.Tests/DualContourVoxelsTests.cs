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
              { "type": "npc", "id": "scout", "character": { "name": "Scout", "creation": "dc-bad-rules:std", "levels": [{ "class": "dc-bad-rules:hero", "gain": 10 }], "experience": 0, "attributes": { "str": 10 }, "tracks": { "hp": { "current": 10, "max": 10 } }, "balances": {}, "equipment": [], "pack": [], "conditions": [] } },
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
              { "type": "npc", "id": "delver", "character": { "name": "Delver", "creation": "dc-rules:std", "levels": [{ "class": "dc-rules:hero", "gain": 10 }], "experience": 0, "attributes": { "str": 10 }, "tracks": { "hp": { "current": 10, "max": 10 } }, "balances": {}, "equipment": [], "pack": [], "conditions": [] } },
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
            Assert.Equal(5, reloaded!.Features.VoxelDensityBrushes[state.Area.QualifiedId].Count);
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

    private static string WriteModuleFiles(TempModules scratch, string id, string manifest, params (string Path, string Content)[] files)
    {
        string dir = Path.Combine(scratch.Root, id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "module.json"), manifest);
        foreach ((string rel, string content) in files)
        {
            string full = Path.Combine(dir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }

        return dir;
    }

    private static byte[] SolidPng(int width, int height, byte r, byte g, byte b)
    {
        byte[] raw = new byte[height * (1 + (width * 4))];
        for (int y = 0; y < height; y++)
        {
            int row = y * (1 + (width * 4));
            raw[row] = 0;
            for (int x = 0; x < width; x++)
            {
                int px = row + 1 + (x * 4);
                raw[px] = r;
                raw[px + 1] = g;
                raw[px + 2] = b;
                raw[px + 3] = 255;
            }
        }

        using MemoryStream ms = new();
        ms.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        WriteChunk(ms, "IHDR", [
            (byte)(width >> 24), (byte)(width >> 16), (byte)(width >> 8), (byte)width,
            (byte)(height >> 24), (byte)(height >> 16), (byte)(height >> 8), (byte)height,
            8, 6, 0, 0, 0,
        ]);
        using MemoryStream z = new();
        using (System.IO.Compression.ZLibStream zlib = new(z, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
        {
            zlib.Write(raw);
        }

        WriteChunk(ms, "IDAT", z.ToArray());
        WriteChunk(ms, "IEND", []);
        return ms.ToArray();
    }

    private static void WriteChunk(Stream output, string type, byte[] data)
    {
        Span<byte> len = [(byte)(data.Length >> 24), (byte)(data.Length >> 16), (byte)(data.Length >> 8), (byte)data.Length];
        output.Write(len);
        byte[] typeBytes = Encoding.ASCII.GetBytes(type);
        output.Write(typeBytes);
        output.Write(data);
        uint crc = Crc32(typeBytes, data);
        output.Write([(byte)(crc >> 24), (byte)(crc >> 16), (byte)(crc >> 8), (byte)crc]);
    }

    private static uint Crc32(byte[] a, byte[] b)
    {
        uint crc = 0xffffffff;
        foreach (byte v in a.Concat(b))
        {
            crc ^= v;
            for (int i = 0; i < 8; i++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xedb88320u : crc >> 1;
            }
        }

        return ~crc;
    }
}
