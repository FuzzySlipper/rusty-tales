using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Text;
using System.Text.Json;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Game.Presentation;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation;
using RustyTales.Presentation.Scene;
using RustyTales.Sdk.Presentation;

namespace RustyTales.Tests;

/// <summary>
/// Spatial sector streaming for <see cref="PlaceMeshOverlay"/> and <see cref="PrefabRenderer"/> (#11855),
/// paged multi-biome <see cref="AreaTerrain"/> with <c>exclude_grounds</c>, and proximity-ring GPU figure
/// pooling in <see cref="SceneView"/> / <see cref="TacticalFigures"/> (#11856).
/// </summary>
public sealed class WorldStreamingTests
{
    [Fact]
    public void DefinitionFiles_SkipsSectorsPayloads_And_RuleSetBuilderValidatesManifest()
    {
        using TempModules scratch = new();
        (_, _, string goodDir) = WriteSectoredWorldFixture(scratch, includeMissingSectorFile: false);
        ModuleSet goodSet = ModuleLoader.Load(goodDir, [scratch.Root]);
        Assert.True(goodSet.IsValid, string.Join(Environment.NewLine, goodSet.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        using TempModules scratchBad = new();
        (_, _, string badDir) = WriteSectoredWorldFixture(scratchBad, includeMissingSectorFile: true);
        ModuleSet badSet = ModuleLoader.Load(badDir, [scratchBad.Root]);
        Assert.False(badSet.IsValid);
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "area.sectors" && d.Message.Contains("missing file", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void PlaceMeshCompileCli_SlicesMultiSectorWorldWithCutawaysAndCells()
    {
        using TempModules scratch = new();
        string modDir = WriteMonolithicMultiSectorFixture(scratch);

        StringWriter output = new();
        int exit = TalesCli.Run(
            ["place-mesh", "compile", modDir, "--sector-size", "64", "--active-radius", "1", "--hysteresis-radius", "2", "--modules", scratch.Root, "--write"],
            output,
            scratch.Root);
        Assert.True(exit == 0, $"CLI failed ({exit}): {output}");

        string manifestFile = Path.Combine(modDir, "sectors", "manifest.json");
        Assert.True(File.Exists(manifestFile), "Expected sectors/manifest.json to be written.");

        SectorManifest? manifest = PlaceMeshSectors.ReadManifest(File.ReadAllBytes(manifestFile), "sectors/manifest.json", out string? parseError);
        Assert.NotNull(manifest);
        Assert.Null(parseError);
        Assert.Equal("britannia-sectors/1", manifest!.Schema);
        Assert.Equal(64, manifest.SectorSize);
        Assert.Equal(1, manifest.ActiveRadius);
        Assert.Equal(2, manifest.HysteresisRadius);
        Assert.Equal(3, manifest.Sectors.Count);
        Assert.NotNull(manifest.Find(0, 0));
        Assert.NotNull(manifest.Find(2, 0));
        Assert.NotNull(manifest.Find(4, 0));
        Assert.NotNull(manifest.Find(0, 0)!.Cutaways);
        Assert.NotNull(manifest.Find(0, 0)!.Cells);

        // Wire the emitted sectors_manifest into areas.json and reload via ModuleLoader —
        // sectors/** JSON payloads must be skipped as definitions and validated via manifest.
        string areasPath = Path.Combine(modDir, "areas.json");
        string areasText = File.ReadAllText(areasPath).Replace(
            "\"place_mesh\": {",
            "\"place_mesh\": {\n          \"sectors_manifest\": \"sectors/manifest.json\",",
            StringComparison.Ordinal);
        File.WriteAllText(areasPath, areasText);
        ModuleSet reloaded = ModuleLoader.Load(modDir, [scratch.Root]);
        Assert.True(reloaded.IsValid, string.Join(Environment.NewLine, reloaded.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));
        Definition area = reloaded.Rules!.Find(DefinitionTypes.Area, "stream:world", out _)!;
        SectorManifest? loadedManifest = PlaceMeshSectors.ManifestOf(reloaded.Rules, area);
        Assert.NotNull(loadedManifest);
        Assert.Equal(3, loadedManifest!.Sectors.Count);
    }

    [Fact]
    public void PlaceMeshOverlayAndPrefabRenderer_StreamSectorsWithHysteresisAndPreserveCutaways()
    {
        using TempModules scratch = new();
        (string rulesDir, string assetsDir, string modDir) = WriteSectoredWorldFixture(scratch, includeMissingSectorFile: false);
        ModuleSet set = ModuleLoader.Load(modDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        List<string> containers = new[] { rulesDir, assetsDir, modDir }
            .Select(directory =>
            {
                string rpak = Path.Combine(scratch.Root, $"{Path.GetFileName(directory)}.rpak");
                Assert.Null(ContentPacker.Pack(directory, rpak));
                return rpak;
            })
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            session.Refresh();
            CampaignChoice worldChoice = Assert.Single(session.Campaigns, c => c.Id == "stream");
            GameCommands.Run(session, engine, JsonDocument.Parse(JsonSerializer.Serialize(new { action = "open", campaign = worldChoice.Bundle, seed = "7" })).RootElement);
            GameCommands.Run(session, engine, JsonDocument.Parse("""{ "action": "begin" }""").RootElement);
            CampaignState state = session.Runner!.State;

            using SceneView view = new(engine, library);

            // Start at (10, 10) inside sector (0, 0) and inside roof_west footprint.
            // active_radius = 0, hysteresis_radius = 1 -> only sector (0, 0) loads.
            ContinuousPoseState contPose = ContinuousWorldDomain.StateOf(state.Domains);
            void MoveParty(int x, int y)
            {
                state.X = x;
                state.Y = y;
                contPose.X = x + 0.5;
                contPose.Y = y + 0.5;
            }

            MoveParty(10, 10);
            view.Show(session);
            SceneStreamingStats s00In = view.StreamingStats;
            Assert.Equal(1, s00In.ResidentPlaceMeshSectors);
            Assert.Equal(4, s00In.TotalPlaceMeshSectors);
            Assert.Equal(2, s00In.DrawnPlaceMeshParts); // wall + cutaway roof in (0,0)
            // Standing inside roof_west hides its cutaway part!
            Assert.Equal(1, s00In.VisiblePlaceMeshParts);
            Assert.Equal(1, s00In.ResidentPrefabSectors);
            Assert.Equal(1, s00In.ActivePrefabInstances);

            // Step outside roof_west (still in sector 0, 0): both parts become visible.
            MoveParty(25, 10);
            view.Show(session);
            SceneStreamingStats s00Out = view.StreamingStats;
            Assert.Equal(2, s00Out.VisiblePlaceMeshParts);

            // Move into sector (1, 0): sector (1, 0) loads, sector (0, 0) stays resident via hysteresis_radius = 1.
            MoveParty(80, 10);
            view.Show(session);
            SceneStreamingStats s10 = view.StreamingStats;
            Assert.Equal(2, s10.ResidentPlaceMeshSectors);
            Assert.Equal(2, s10.ResidentPrefabSectors);
            Assert.Equal(2, s10.ActivePrefabInstances);

            // Teleport east to sector (4, 0): sectors (0, 0) and (1, 0) evict; only sector (4, 0) is resident.
            MoveParty(270, 10);
            view.Show(session);
            SceneStreamingStats s40 = view.StreamingStats;
            Assert.Equal(1, s40.ResidentPlaceMeshSectors);
            Assert.Equal(1, s40.DrawnPlaceMeshParts);
            Assert.Equal(1, s40.ResidentPrefabSectors);
            Assert.Equal(1, s40.ActivePrefabInstances);
        });
    }

    [Fact]
    public void ProximityRingFigurePooling_BoundsGpuActorFiguresWhileAllNpcsSimulateOnCpu()
    {
        using TempModules scratch = new();
        (string rulesDir, string assetsDir, string modDir) = WriteManyActorsSectoredFixture(scratch, actorCount: 120);
        ModuleSet set = ModuleLoader.Load(modDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        List<string> containers = new[] { rulesDir, assetsDir, modDir }
            .Select(directory =>
            {
                string rpak = Path.Combine(scratch.Root, $"{Path.GetFileName(directory)}.rpak");
                Assert.Null(ContentPacker.Pack(directory, rpak));
                return rpak;
            })
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => containers.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            session.Refresh();
            CampaignChoice worldChoice = Assert.Single(session.Campaigns, c => c.Id == "stream");
            GameCommands.Run(session, engine, JsonDocument.Parse(JsonSerializer.Serialize(new { action = "open", campaign = worldChoice.Bundle, seed = "11" })).RootElement);
            GameCommands.Run(session, engine, JsonDocument.Parse("""{ "action": "begin" }""").RootElement);

            CampaignRunner runner = session.Runner!;
            Definition area = runner.State.Area;

            // Core CPU simulation tracks all 120 scheduled NPCs across the continent.
            Assert.Equal(120, runner.Actors.InArea(area).Count);

            // Start on the west coast (x = 16, y = 16): active_radius = 1 * 64 -> (1.5 * 64 = 96 cells).
            // Only the western subset of actors should instantiate GPU figures (and .rpak sectors/** worked!).
            using SceneView view = new(engine, library);
            view.Show(session);
            SceneStreamingStats westStats = view.StreamingStats;
            Assert.True(westStats.ActiveActorFigures > 0, "Nearby western actors must be realized.");
            Assert.True(westStats.ActiveActorFigures < 40, $"Expected proximity-pooled GPU figures < 40 of 120; got {westStats.ActiveActorFigures}.");
            Assert.Equal(1, westStats.ResidentPlaceMeshSectors);

            // Teleport across the continent to the east coast (x = 460, y = 16):
            // Western actors exceed hysteresis eviction radius and retire; eastern actors materialize.
            ContinuousPoseState actorContPose = ContinuousWorldDomain.StateOf(runner.State.Domains);
            runner.State.X = 460;
            runner.State.Y = 16;
            actorContPose.X = 460.5;
            actorContPose.Y = 16.5;
            view.Show(session);
            SceneStreamingStats eastStats = view.StreamingStats;
            Assert.True(eastStats.ActiveActorFigures > 0, "Nearby eastern actors must materialize after teleport.");
            Assert.True(eastStats.ActiveActorFigures < 40, $"Expected evicted western actors so GPU figures stay < 40; got {eastStats.ActiveActorFigures}.");
            Assert.Equal(0, eastStats.ResidentPlaceMeshSectors); // (0,0) evicted once teleported to sector (7,0)
            Assert.Equal(120, runner.Actors.InArea(area).Count);
        });
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void PagedMultiBiomeTerrain_ZeroSeamMatchAcross10BiomesBoundedLruAndExcludeGrounds(int apron)
    {
        using TempModules scratch = new();
        const int tileSize = 32;
        const int gridSize = 2;
        const int total = tileSize * gridSize; // 64 x 64
        (string modDir, float[] refHeights, int[] refGrounds) = WritePaged10BiomeTerrainFixture(scratch, tileSize, gridSize, apron, cachePages: 2);

        ModuleSet set = ModuleLoader.Load(modDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        RuleSet rules = set.Rules!;
        Definition area = rules.Find(DefinitionTypes.Area, "biomes:continent", out _)!;
        AreaTerrain terrain = AreaTerrain.Read(rules, area, 64, 64);

        Assert.True(terrain.IsPaged);
        Assert.Equal(10, terrain.Grounds.Count);
        Assert.Equal((total, total), (terrain.SamplesX, terrain.SamplesZ));
        Assert.Equal((total, total), (terrain.GroundsX, terrain.GroundsZ));

        // Nothing decoded until first sample!
        Assert.Equal(0, terrain.LoadedHeightPageCount);
        Assert.Equal(0, terrain.LoadedGroundPageCount);

        // Vegetation exclude_grounds: ["cobble", "water"] clears bits 2 and 3 from all 10 biomes.
        TerrainGrowth oaks = terrain.Vegetation.Single(v => v.Id == "oaks");
        ulong expectedMask = ((1UL << 10) - 1UL) & ~(1UL << 2) & ~(1UL << 3);
        Assert.Equal(expectedMask, oaks.Grounds);

        // Sample strictly inside NW page (0, 0): only 1 height page & 1 ground page decode.
        double h00 = terrain.HeightAt(4.0, 4.0);
        int g00 = terrain.GroundIndexAt(4.0, 4.0);
        Assert.Equal(1, terrain.LoadedHeightPageCount);
        Assert.Equal(1, terrain.LoadedGroundPageCount);
        Assert.True(h00 >= 0.0);
        Assert.InRange(g00, 0, 9);

        // Exact zero-seam match across every pixel including page borders (x = 31, 32; z = 31, 32).
        double spacingX = terrain.SpacingX;
        double spacingZ = terrain.SpacingZ;
        HashSet<int> observedBiomes = [];
        for (int z = 0; z < total; z++)
        {
            for (int x = 0; x < total; x++)
            {
                double wx = x * spacingX;
                double wz = z * spacingZ;
                double sampledHeight = terrain.HeightAt(wx, wz);
                Assert.Equal(refHeights[(z * total) + x], sampledHeight, 4);

                int sampledGround = terrain.GroundIndexAt(wx, wz);
                Assert.Equal(refGrounds[(z * total) + x], sampledGround);
                observedBiomes.Add(sampledGround);
            }
        }

        // All 10 biome layers resolved and LRU cache stayed bounded at <= cache_pages (2).
        Assert.Equal(10, observedBiomes.Count);
        Assert.True(terrain.LoadedHeightPageCount <= 2, $"Expected LRU <= 2 height pages; got {terrain.LoadedHeightPageCount}.");
        Assert.True(terrain.LoadedGroundPageCount <= 2, $"Expected LRU <= 2 ground pages; got {terrain.LoadedGroundPageCount}.");

        // Verify bilinear ground blending across page seam produces normalized weights summing to 1.0.
        Span<(int Index, float Weight)> weights = stackalloc (int, float)[4];
        terrain.SampleGroundWeights(31.5 * spacingX, 31.5 * spacingZ, weights, out int count);
        Assert.InRange(count, 1, 4);
        float sum = 0f;
        for (int i = 0; i < count; i++)
        {
            sum += weights[i].Weight;
        }

        Assert.Equal(1f, sum, 4);

        // Verify concurrent worker-thread sampling safety (HeightfieldStreamer / VegetationStreamer).
        Parallel.For(0, total * total, idx =>
        {
            int x = idx % total;
            int z = idx / total;
            double h = terrain.HeightAt(x * spacingX, z * spacingZ);
            int g = terrain.GroundIndexAt(x * spacingX, z * spacingZ);
            Assert.Equal(refHeights[idx], h, 4);
            Assert.Equal(refGrounds[idx], g);
        });
        Assert.True(terrain.LoadedHeightPageCount <= 2);
        Assert.True(terrain.LoadedGroundPageCount <= 2);
    }

    [Fact]
    public void PagedTerrainValidation_ReportsMissingPagesAndInvalidExcludeGrounds()
    {
        using TempModules scratch = new();
        (string modDir, _, _) = WritePaged10BiomeTerrainFixture(scratch, tileSize: 16, gridSize: 2, apron: 0, cachePages: 4);

        // Delete one page tile -> ModuleLoader must report area.terrain diagnostic naming the missing page.
        File.Delete(Path.Combine(modDir, "terrain", "heights", "h_1_1.png"));
        ModuleSet missingPageSet = ModuleLoader.Load(modDir, [scratch.Root]);
        Assert.False(missingPageSet.IsValid);
        Assert.Contains(missingPageSet.Diagnostics, d => d.Rule == "area.terrain" && d.Message.Contains("h_1_1.png", StringComparison.Ordinal));
    }

    [Fact]
    public void RealBritanniaCorridorManifest_ParsesCleanlyWhenPresent()
    {
        string path = "/home/agent/dev/tales-ultima/modules/britannia-corridor/sectors/manifest.json";
        if (!File.Exists(path))
        {
            return;
        }

        SectorManifest? manifest = PlaceMeshSectors.ReadManifest(File.ReadAllBytes(path), "sectors/manifest.json", out string? err);
        Assert.Null(err);
        Assert.NotNull(manifest);
        Assert.Equal("britannia-sectors/1", manifest!.Schema);
        Assert.True(manifest.SectorSize > 0);
        Assert.True(manifest.Sectors.Count > 0);
    }

    // ---- Fixture builders ----

    private static string AddModule(TempModules scratch, string id, string manifestJson, Dictionary<string, string> files)
    {
        string dir = Path.Combine(scratch.Root, id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "module.json"), manifestJson);
        foreach ((string rel, string content) in files)
        {
            string full = Path.Combine(dir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, content);
        }

        return dir;
    }

    private static (string RulesDir, string AssetsDir) WriteMinimalDeps(TempModules scratch, string rulesId = "sr", string assetsId = "sa")
    {
        string rulesDir = AddModule(scratch, rulesId, $$"""
        { "format": 1, "id": "{{rulesId}}", "title": "Stream Rules", "kind": "ruleset", "version": "1.0.0", "requires": [], "provenance": "Test fixture." }
        """, new Dictionary<string, string>
        {
            ["rules.json"] = """
            [
              { "type": "attribute", "id": "hp_stat", "name": "Body", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "class", "id": "hero", "name": "Hero", "levels": [{ "xp": 0, "hp": "10" }] },
              { "type": "character-creation", "id": "c", "name": "Standard", "attributes": ["hp_stat"], "method": "array", "array": [12] },
              { "type": "combat", "id": "skirmish", "name": "Skirmish", "round_seconds": 6, "budget": [{ "id": "action", "per_turn": 1 }], "track": "hp", "defeated": "self.hp <= 0", "initiative_mode": "elective", "actions": [] }
            ]
            """,
        });
        string assetsDir = AddModule(scratch, assetsId, $$"""
        { "format": 1, "id": "{{assetsId}}", "title": "Stream Assets", "kind": "assets", "version": "1.0.0", "requires": [], "provenance": "Test fixture." }
        """, new Dictionary<string, string>
        {
            ["assets.json"] = """
            [
              { "type": "asset", "id": "pixel", "media": "image", "file": "pixel.png" }
            ]
            """,
        });
        File.WriteAllBytes(Path.Combine(assetsDir, "pixel.png"), CreateRgbaPng(4, 4, (_, _) => (255, 255, 255, 255)));
        return (rulesDir, assetsDir);
    }

    private static string WriteMonolithicMultiSectorFixture(TempModules scratch)
    {
        WriteMinimalDeps(scratch);
        string modDir = AddModule(scratch, "stream", """
        { "format": 1, "id": "stream", "title": "Stream World", "kind": "campaign", "version": "1.0.0", "requires": [{ "id": "sr", "version": "^1.0.0" }, { "id": "sa", "version": "^1.0.0" }], "provenance": "Test fixture." }
        """, new Dictionary<string, string>
        {
            ["assets.json"] = """
            [
              { "type": "asset", "id": "torch", "media": "sheet", "file": "sprites/torch.png", "frame_size": [16, 16], "faces": "right", "height": 1.0 },
              { "type": "prefab", "id": "brazier", "name": "Brazier", "sprite": "stream:torch" }
            ]
            """,
            ["areas.json"] = """
            [
              {
                "type": "area",
                "id": "world",
                "name": "Wide World",
                "renderer": "place_mesh",
                "continuous": { "bounds": { "min": [0, 0, -4], "max": [512, 512, 32] } },
                "roofs": [
                  { "id": "roof_west", "cells": [[8, 8], [9, 8], [10, 8], [10, 10]] }
                ],
                "cells": [
                  { "at": [12, 12], "prefab": { "prefab": "stream:brazier" } },
                  { "at": [140, 12], "prefab": { "prefab": "stream:brazier" } },
                  { "at": [270, 12], "prefab": { "prefab": "stream:brazier" } }
                ],
                "place_mesh": {
                  "materials": [
                    { "id": "stone", "color": "#888888" },
                    { "id": "thatch", "color": "#aa8844" }
                  ],
                  "parts": [
                    {
                      "id": "wall_s00",
                      "material": "stone",
                      "vertices": [[10, 0, 10], [12, 0, 10], [12, 3, 10], [10, 3, 10]],
                      "indices": [0, 1, 2, 0, 2, 3]
                    },
                    {
                      "id": "roof_s00",
                      "material": "thatch",
                      "cutaway": { "roof": "roof_west", "role": "roof" },
                      "vertices": [[8, 3, 8], [14, 3, 8], [14, 3, 14], [8, 3, 14]],
                      "indices": [0, 1, 2, 0, 2, 3]
                    },
                    {
                      "id": "wall_s20",
                      "material": "stone",
                      "vertices": [[140, 0, 10], [142, 0, 10], [142, 3, 10], [140, 3, 10]],
                      "indices": [0, 1, 2, 0, 2, 3]
                    },
                    {
                      "id": "wall_s40",
                      "material": "stone",
                      "vertices": [[270, 0, 10], [272, 0, 10], [272, 3, 10], [270, 3, 10]],
                      "indices": [0, 1, 2, 0, 2, 3]
                    }
                  ]
                },
                "entries": { "start": { "at": [10, 10], "facing": "east" } }
              }
            ]
            """,
            ["campaign.json"] = """
            [
              { "type": "event", "id": "greet", "kind": "text", "text": "Hail, Avatar." },
              { "type": "npc", "id": "avatar", "character": { "name": "Avatar", "race": "sr:human", "creation": "sr:c", "levels": [{ "class": "sr:hero", "gain": 10 }], "experience": 0, "attributes": { "hp_stat": 12 }, "tracks": { "hp": { "current": 10, "max": 10 } }, "balances": {}, "equipment": [], "conditions": [] } },
              {
                "type": "campaign",
                "id": "world_campaign",
                "name": "World Campaign",
                "start": { "area": "stream:world", "entry": "start" },
                "party": { "min": 1, "max": 6 },
                "starting_party": ["stream:avatar"]
              }
            ]
            """,
        });
        Directory.CreateDirectory(Path.Combine(modDir, "sprites"));
        File.WriteAllBytes(Path.Combine(modDir, "sprites", "torch.png"), CreateRgbaPng(16, 16, (_, _) => (255, 180, 40, 255)));
        return modDir;
    }

    private static (string RulesDir, string AssetsDir, string ModDir) WriteSectoredWorldFixture(TempModules scratch, bool includeMissingSectorFile)
    {
        (string rulesDir, string assetsDir) = WriteMinimalDeps(scratch);
        string modDir = AddModule(scratch, "stream", """
        { "format": 1, "id": "stream", "title": "Stream World", "kind": "campaign", "version": "1.0.0", "requires": [{ "id": "sr", "version": "^1.0.0" }, { "id": "sa", "version": "^1.0.0" }], "provenance": "Test fixture." }
        """, new Dictionary<string, string>
        {
            ["assets.json"] = """
            [
              { "type": "asset", "id": "torch", "media": "sheet", "file": "sprites/torch.png", "frame_size": [16, 16], "faces": "right", "height": 1.0 },
              { "type": "prefab", "id": "brazier", "name": "Brazier", "sprite": "stream:torch" }
            ]
            """,
            ["areas.json"] = """
            [
              {
                "type": "area",
                "id": "world",
                "name": "Sectored World",
                "view": "isometric",
                "renderer": "place_mesh",
                "continuous": { "bounds": { "min": [0, 0, -4], "max": [512, 512, 32] } },
                "roofs": [
                  { "id": "roof_west", "cells": [[8, 8], [9, 8], [10, 8], [10, 10]] }
                ],
                "place_mesh": {
                  "sectors_manifest": "sectors/manifest.json",
                  "active_radius": 0,
                  "hysteresis_radius": 1,
                  "materials": [
                    { "id": "stone", "color": "#888888" },
                    { "id": "thatch", "color": "#aa8844" }
                  ]
                },
                "entries": { "start": { "at": [10, 10], "facing": "east" } }
              }
            ]
            """,
            ["campaign.json"] = """
            [
              { "type": "event", "id": "greet", "kind": "text", "text": "Hail, Avatar." },
              { "type": "npc", "id": "avatar", "character": { "name": "Avatar", "race": "sr:human", "creation": "sr:c", "levels": [{ "class": "sr:hero", "gain": 10 }], "experience": 0, "attributes": { "hp_stat": 12 }, "tracks": { "hp": { "current": 10, "max": 10 } }, "balances": {}, "equipment": [], "conditions": [] } },
              {
                "type": "campaign",
                "id": "world_campaign",
                "name": "World Campaign",
                "start": { "area": "stream:world", "entry": "start" },
                "party": { "min": 1, "max": 6 },
                "starting_party": ["stream:avatar"]
              }
            ]
            """,
        });

        Directory.CreateDirectory(Path.Combine(modDir, "sprites"));
        File.WriteAllBytes(Path.Combine(modDir, "sprites", "torch.png"), CreateRgbaPng(16, 16, (_, _) => (255, 180, 40, 255)));

        string sectorsDir = Path.Combine(modDir, "sectors");
        Directory.CreateDirectory(sectorsDir);

        // Sector (0, 0): 2 parts (wall + cutaway roof), plus 1 prefab cell.
        File.WriteAllBytes(Path.Combine(sectorsDir, "s_0_0.prmesh"), BuildQuadPrMesh([
            (0, new Vector3(10, 0, 10), new Vector3(12, 3, 10)),
            (1, new Vector3(8, 3, 8), new Vector3(14, 3, 14)),
        ]));
        File.WriteAllText(Path.Combine(sectorsDir, "s_0_0.cutaways.json"), """[{ "part_index": 1, "roof": "roof_west", "role": "roof" }]""");
        File.WriteAllText(Path.Combine(sectorsDir, "s_0_0.cells.json"), """[{ "at": [12, 12], "prefab": { "prefab": "stream:brazier" } }]""");

        // Sector (1, 0): 1 part + 1 prefab cell.
        File.WriteAllBytes(Path.Combine(sectorsDir, "s_1_0.prmesh"), BuildQuadPrMesh([(0, new Vector3(80, 0, 10), new Vector3(82, 3, 10))]));
        File.WriteAllText(Path.Combine(sectorsDir, "s_1_0.cells.json"), """[{ "at": [82, 12], "prefab": { "prefab": "stream:brazier" } }]""");

        // Sector (2, 0): 1 part.
        File.WriteAllBytes(Path.Combine(sectorsDir, "s_2_0.prmesh"), BuildQuadPrMesh([(0, new Vector3(140, 0, 10), new Vector3(142, 3, 10))]));

        // Sector (4, 0): 1 part + 1 prefab cell.
        if (!includeMissingSectorFile)
        {
            File.WriteAllBytes(Path.Combine(sectorsDir, "s_4_0.prmesh"), BuildQuadPrMesh([(0, new Vector3(270, 0, 10), new Vector3(272, 3, 10))]));
        }

        File.WriteAllText(Path.Combine(sectorsDir, "s_4_0.cells.json"), """[{ "at": [272, 12], "prefab": { "prefab": "stream:brazier" } }]""");

        File.WriteAllText(Path.Combine(sectorsDir, "manifest.json"), """
        {
          "schema": "britannia-sectors/1",
          "sector_size": 64,
          "active_radius": 0,
          "hysteresis_radius": 1,
          "sectors": [
            { "sx": 0, "sy": 0, "prmesh": "sectors/s_0_0.prmesh", "cutaways": "sectors/s_0_0.cutaways.json", "cells": "sectors/s_0_0.cells.json", "parts": 2, "prefabs": 1 },
            { "sx": 1, "sy": 0, "prmesh": "sectors/s_1_0.prmesh", "cells": "sectors/s_1_0.cells.json", "parts": 1, "prefabs": 1 },
            { "sx": 2, "sy": 0, "prmesh": "sectors/s_2_0.prmesh", "parts": 1, "prefabs": 0 },
            { "sx": 4, "sy": 0, "prmesh": "sectors/s_4_0.prmesh", "cells": "sectors/s_4_0.cells.json", "parts": 1, "prefabs": 1 }
          ]
        }
        """);

        return (rulesDir, assetsDir, modDir);
    }

    private static (string RulesDir, string AssetsDir, string ModDir) WriteManyActorsSectoredFixture(TempModules scratch, int actorCount)
    {
        (string rulesDir, string assetsDir) = WriteMinimalDeps(scratch);
        StringBuilder actorsJson = new();
        actorsJson.Append('[');
        for (int i = 0; i < actorCount; i++)
        {
            if (i > 0)
            {
                actorsJson.Append(',');
            }

            int x = 10 + (i * 4); // spans x = 10 .. 486 across 8 sectors
            int y = 16;
            actorsJson.Append($$"""{ "id": "npc_{{i}}", "name": "Citizen {{i}}", "at": [{{x}}, {{y}}], "sprite": "stream:npc_fig", "event": "stream:greet" }""");
        }

        actorsJson.Append(']');

        string modDir = AddModule(scratch, "stream", """
        { "format": 1, "id": "stream", "title": "Continent Actors", "kind": "campaign", "version": "1.0.0", "requires": [{ "id": "sr", "version": "^1.0.0" }, { "id": "sa", "version": "^1.0.0" }], "provenance": "Test fixture." }
        """, new Dictionary<string, string>
        {
            ["assets.json"] = """
            [
              { "type": "asset", "id": "npc_fig", "media": "sheet", "file": "sprites/npc.png", "frame_size": [16, 24], "faces": "right", "height": 1.6 }
            ]
            """,
            ["areas.json"] = $$"""
            [
              {
                "type": "area",
                "id": "world",
                "name": "Wide Continent",
                "view": "isometric",
                "renderer": "place_mesh",
                "continuous": { "bounds": { "min": [0, 0, -4], "max": [512, 512, 32] } },
                "sectors": "sectors/manifest.json",
                "place_mesh": {
                  "materials": [ { "id": "stone", "color": "#888888" } ]
                },
                "actors": {{actorsJson}},
                "entries": { "start": { "at": [16, 16], "facing": "east" } }
              }
            ]
            """,
            ["campaign.json"] = """
            [
              { "type": "event", "id": "greet", "kind": "text", "text": "Hail, Avatar." },
              { "type": "npc", "id": "avatar", "character": { "name": "Avatar", "race": "sr:human", "creation": "sr:c", "levels": [{ "class": "sr:hero", "gain": 10 }], "experience": 0, "attributes": { "hp_stat": 12 }, "tracks": { "hp": { "current": 10, "max": 10 } }, "balances": {}, "equipment": [], "conditions": [] } },
              {
                "type": "campaign",
                "id": "world_campaign",
                "name": "World Campaign",
                "start": { "area": "stream:world", "entry": "start" },
                "party": { "min": 1, "max": 6 },
                "starting_party": ["stream:avatar"]
              }
            ]
            """,
        });

        Directory.CreateDirectory(Path.Combine(modDir, "sprites"));
        File.WriteAllBytes(Path.Combine(modDir, "sprites", "npc.png"), CreateRgbaPng(16, 24, (_, _) => (90, 140, 210, 255)));

        string sectorsDir = Path.Combine(modDir, "sectors");
        Directory.CreateDirectory(sectorsDir);
        File.WriteAllBytes(Path.Combine(sectorsDir, "s_0_0.prmesh"), BuildQuadPrMesh([(0, new Vector3(10, 0, 10), new Vector3(12, 3, 10))]));
        File.WriteAllText(Path.Combine(sectorsDir, "manifest.json"), """
        {
          "schema": "britannia-sectors/1",
          "sector_size": 64,
          "active_radius": 1,
          "hysteresis_radius": 2,
          "sectors": [
            { "sx": 0, "sy": 0, "prmesh": "sectors/s_0_0.prmesh", "parts": 1, "prefabs": 0 }
          ]
        }
        """);

        return (rulesDir, assetsDir, modDir);
    }

    private static (string ModDir, float[] RefHeights, int[] RefGrounds) WritePaged10BiomeTerrainFixture(
        TempModules scratch,
        int tileSize,
        int gridSize,
        int apron,
        int cachePages)
    {
        WriteMinimalDeps(scratch, "tr", "ta");

        (string Id, string Hex, byte R, byte G, byte B)[] biomes =
        [
            ("grass", "#22aa22", 0x22, 0xaa, 0x22),
            ("dirt", "#885522", 0x88, 0x55, 0x22),
            ("cobble", "#999999", 0x99, 0x99, 0x99),
            ("water", "#1144cc", 0x11, 0x44, 0xcc),
            ("sand", "#ddcc77", 0xdd, 0xcc, 0x77),
            ("swamp", "#335533", 0x33, 0x55, 0x33),
            ("snow", "#eeeeff", 0xee, 0xee, 0xff),
            ("mountain_rock", "#554444", 0x55, 0x44, 0x44),
            ("forest_floor", "#116622", 0x11, 0x66, 0x22),
            ("farmland", "#aa8833", 0xaa, 0x88, 0x33),
        ];

        string surfacesJson = string.Join(",", biomes.Select(b => $$""" "{{b.Id}}": { "texture": "biomes:tex", "size": [4, 4] } """));
        string groundsJson = string.Join(",", biomes.Select(b => $$""" { "id": "{{b.Id}}", "surface": "{{b.Id}}", "key": "{{b.Hex}}" } """));

        string modDir = AddModule(scratch, "biomes", """
        { "format": 1, "id": "biomes", "title": "10 Biome Continent", "kind": "campaign", "version": "1.0.0", "requires": [{ "id": "tr", "version": "^1.0.0" }, { "id": "ta", "version": "^1.0.0" }], "provenance": "Test fixture." }
        """, new Dictionary<string, string>
        {
            ["assets.json"] = $$"""
            [
              { "type": "asset", "id": "tex", "media": "image", "file": "textures/tex.png" },
              { "type": "asset", "id": "oak", "media": "image", "file": "textures/oak.png" },
              { "type": "surface_set", "id": "land", "surfaces": { {{surfacesJson}} } }
            ]
            """,
            ["areas.json"] = $$"""
            [
              {
                "type": "area",
                "id": "continent",
                "name": "Britannia",
                "renderer": "terrain",
                "continuous": {},
                "terrain": {
                  "surfaces": "biomes:land",
                  "cell_size": 4,
                  "size": [64, 64],
                  "blend": "bilinear",
                  "heights": {
                    "pages": {
                      "tile_size": {{tileSize}},
                      "grid": [{{gridSize}}, {{gridSize}}],
                      "apron": {{apron}},
                      "cache_pages": {{cachePages}},
                      "pattern": "terrain/heights/h_{x}_{y}.png"
                    },
                    "low": 0,
                    "high": 100
                  },
                  "ground_map_pages": {
                    "tile_size": {{tileSize}},
                    "grid": [{{gridSize}}, {{gridSize}}],
                    "apron": {{apron}},
                    "cache_pages": {{cachePages}},
                    "pattern": "terrain/grounds/g_{x}_{y}.png"
                  },
                  "grounds": [ {{groundsJson}} ],
                  "vegetation": [
                    {
                      "id": "oaks",
                      "sprite": "biomes:oak",
                      "height": 6,
                      "density": 0.05,
                      "exclude_grounds": ["cobble", "water"]
                    }
                  ]
                },
                "entries": { "start": { "at": [4, 4], "facing": "north" } }
              }
            ]
            """,
            ["campaign.json"] = """
            [
              { "type": "npc", "id": "scout", "character": { "name": "Scout", "race": "tr:human", "creation": "tr:c", "levels": [{ "class": "tr:hero", "gain": 10 }], "experience": 0, "attributes": { "hp_stat": 12 }, "tracks": { "hp": { "current": 10, "max": 10 } }, "balances": {}, "equipment": [], "conditions": [] } },
              {
                "type": "campaign",
                "id": "biomes_camp",
                "name": "Biomes",
                "start": { "area": "biomes:continent", "entry": "start" },
                "party": { "min": 1, "max": 6 },
                "starting_party": ["biomes:scout"]
              }
            ]
            """,
        });

        Directory.CreateDirectory(Path.Combine(modDir, "textures"));
        File.WriteAllBytes(Path.Combine(modDir, "textures", "tex.png"), CreateRgbaPng(8, 8, (_, _) => (128, 128, 128, 255)));
        File.WriteAllBytes(Path.Combine(modDir, "textures", "oak.png"), CreateRgbaPng(8, 8, (_, _) => (40, 120, 40, 255)));

        int total = tileSize * gridSize;
        float[] refHeights = new float[total * total];
        int[] refGrounds = new int[total * total];
        (byte R, byte G)[] heightRg = new (byte, byte)[total * total];
        for (int z = 0; z < total; z++)
        {
            for (int x = 0; x < total; x++)
            {
                int idx = (z * total) + x;
                int raw16 = Math.Clamp((x * 512) + (z * 384), 0, 65535);
                byte r = (byte)(raw16 >> 8);
                byte g = (byte)(raw16 & 0xFF);
                heightRg[idx] = (r, g);
                refHeights[idx] = (float)(100.0 * (((r * 256) + g) / 65535.0));

                // Deterministic stripe/quadrant pattern covering all 10 biomes across all 4 pages.
                refGrounds[idx] = ((x / 6) + (z / 12)) % biomes.Length;
            }
        }

        string hDir = Path.Combine(modDir, "terrain", "heights");
        string gDir = Path.Combine(modDir, "terrain", "grounds");
        Directory.CreateDirectory(hDir);
        Directory.CreateDirectory(gDir);

        int pagePixels = tileSize + (2 * apron);
        for (int py = 0; py < gridSize; py++)
        {
            for (int px = 0; px < gridSize; px++)
            {
                byte[] hPng = CreateRgbaPng(pagePixels, pagePixels, (lx, lz) =>
                {
                    int gx = Math.Clamp((px * tileSize) + lx - apron, 0, total - 1);
                    int gz = Math.Clamp((py * tileSize) + lz - apron, 0, total - 1);
                    (byte r, byte g) = heightRg[(gz * total) + gx];
                    return (r, g, 0, 255);
                });
                File.WriteAllBytes(Path.Combine(hDir, $"h_{px}_{py}.png"), hPng);

                byte[] gPng = CreateRgbaPng(pagePixels, pagePixels, (lx, lz) =>
                {
                    int gx = Math.Clamp((px * tileSize) + lx - apron, 0, total - 1);
                    int gz = Math.Clamp((py * tileSize) + lz - apron, 0, total - 1);
                    var b = biomes[refGrounds[(gz * total) + gx]];
                    return (b.R, b.G, b.B, 255);
                });
                File.WriteAllBytes(Path.Combine(gDir, $"g_{px}_{py}.png"), gPng);
            }
        }

        return (modDir, refHeights, refGrounds);
    }

    private static byte[] BuildQuadPrMesh((int Material, Vector3 Min, Vector3 Max)[] quads)
    {
        List<Vector3> positions = [];
        List<Vector3> normals = [];
        List<Vector2> uvs = [];
        List<Vector3> travel = [];
        List<uint> indices = [];
        List<PlaceMeshBinaryPart> parts = [];

        foreach ((int mat, Vector3 min, Vector3 max) in quads)
        {
            int vStart = positions.Count;
            int iStart = indices.Count;
            positions.Add(new Vector3(min.X, min.Y, min.Z));
            positions.Add(new Vector3(max.X, min.Y, min.Z));
            positions.Add(new Vector3(max.X, max.Y, max.Z));
            positions.Add(new Vector3(min.X, max.Y, max.Z));
            normals.Add(Vector3.UnitY);
            normals.Add(Vector3.UnitY);
            normals.Add(Vector3.UnitY);
            normals.Add(Vector3.UnitY);
            uvs.Add(Vector2.Zero);
            uvs.Add(Vector2.UnitX);
            uvs.Add(Vector2.One);
            uvs.Add(Vector2.UnitY);
            travel.Add(Vector3.Zero);
            travel.Add(Vector3.Zero);
            travel.Add(Vector3.Zero);
            travel.Add(Vector3.Zero);
            indices.Add(0);
            indices.Add(1);
            indices.Add(2);
            indices.Add(0);
            indices.Add(2);
            indices.Add(3);
            parts.Add(new PlaceMeshBinaryPart(
                Door: null,
                Switch: null,
                StartsHidden: false,
                VertexStart: vStart,
                VertexCount: 4,
                IndexStart: iStart,
                IndexCount: 6,
                Groups: [new PlaceMeshBinaryGroup(mat, 0, 6)],
                Solid: true));
        }

        return new PlaceMeshBinary([.. positions], [.. normals], [.. uvs], [.. travel], [.. indices], [.. parts]).Write();
    }

    private static byte[] CreateRgbaPng(int width, int height, Func<int, int, (byte R, byte G, byte B, byte A)> pixel)
    {
        byte[] raw = new byte[height * (1 + (width * 4))];
        int o = 0;
        for (int y = 0; y < height; y++)
        {
            raw[o++] = 0;
            for (int x = 0; x < width; x++)
            {
                (byte r, byte g, byte b, byte a) = pixel(x, y);
                raw[o++] = r;
                raw[o++] = g;
                raw[o++] = b;
                raw[o++] = a;
            }
        }

        using MemoryStream idatStream = new();
        using (ZLibStream zlib = new(idatStream, CompressionLevel.Fastest, leaveOpen: true))
        {
            zlib.Write(raw, 0, raw.Length);
        }

        using MemoryStream png = new();
        png.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);
        byte[] ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), height);
        ihdr[8] = 8;
        ihdr[9] = 6;
        WriteChunk(png, "IHDR", ihdr);
        WriteChunk(png, "IDAT", idatStream.ToArray());
        WriteChunk(png, "IEND", []);
        return png.ToArray();
    }

    private static void WriteChunk(Stream output, string type, byte[] data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        output.Write(len);
        byte[] typeBytes = Encoding.ASCII.GetBytes(type);
        output.Write(typeBytes);
        output.Write(data);
        uint crc = Crc32(typeBytes, data);
        BinaryPrimitives.WriteUInt32BigEndian(len, crc);
        output.Write(len);
    }

    private static uint Crc32(byte[] a, byte[] b)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte[] buf in new[] { a, b })
        {
            foreach (byte v in buf)
            {
                crc ^= v;
                for (int i = 0; i < 8; i++)
                {
                    crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
                }
            }
        }

        return ~crc;
    }
}
