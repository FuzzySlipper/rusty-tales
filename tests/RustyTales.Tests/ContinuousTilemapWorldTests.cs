using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core.Authoring;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation;
using RustyTales.Presentation.Scene;

namespace RustyTales.Tests;

/// <summary>
/// Full-scale continuous tile-first worlds (up to 1024×1024+ across multiple layers) without
/// sector exits: movement, per-cell doors, bounded A* actors/schedules, LOS/fog, windowed
/// minimaps, chunked viewport rendering, fast ModuleGraph reachability, and save/load (#11663).
/// </summary>
public sealed class ContinuousTilemapWorldTests
{
    [Fact]
    public void ContinuousWorld_1024x1024_TwoLayers_WalksAcrossOld256Seam_WithDoorsActorsGraphAndSaveLoad()
    {
        using TempModules scratch = new();
        string campDir = Write1024WorldFixture(scratch);

        Stopwatch sw = Stopwatch.StartNew();
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        long loadMs = sw.ElapsedMilliseconds;
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));

        RuleSet rules = set.Rules!;
        Definition worldArea = rules.OfType(DefinitionTypes.Area).Single();
        ResolvedTilemap tilemap = rules.AreaTilemaps[worldArea];
        Assert.Equal(1024, tilemap.Width);
        Assert.Equal(1024, tilemap.Height);
        Assert.Equal(2, tilemap.Layers.Count);

        // 1. ModuleGraph must complete quickly on 1M cells, emit compact output, and report accurate reachability.
        sw.Restart();
        ModuleGraph graph = ModuleGraphBuilder.Build(set);
        long graphMs = sw.ElapsedMilliseconds;
        Assert.True(graphMs < 15_000, $"ModuleGraph on 1024x1024 took too long: {graphMs}ms (load {loadMs}ms)");

        GraphArea graphArea = graph.Areas.Single();
        Assert.Equal(1024, graphArea.Width);
        Assert.Equal(1024, graphArea.Height);
        Assert.Empty(graphArea.HorizontalEdges);
        Assert.Empty(graphArea.VerticalEdges);
        Assert.NotNull(graphArea.Tilemap);
        Assert.Empty(graphArea.Tilemap!.Layers);
        // Compact output only includes authored cells, not 1,048,576 empty records.
        Assert.True(graphArea.Cells.Count < 32, $"Expected compact authored cells list, got {graphArea.Cells.Count}");

        List<GraphIssue> unreachableCellIssues = graph.Issues
            .Where(i => i.Code == "unreachable_cell_event")
            .ToList();
        Assert.DoesNotContain(unreachableCellIssues, i => i.EventId == "world-1024:open_west_gate");
        Assert.DoesNotContain(unreachableCellIssues, i => i.EventId == "world-1024:open_east_gate");
        Assert.DoesNotContain(unreachableCellIssues, i => i.EventId == "world-1024:east_town_arrival");
        Assert.DoesNotContain(unreachableCellIssues, i => i.EventId == "world-1024:east_chest_evt");
        Assert.DoesNotContain(unreachableCellIssues, i => i.EventId == "world-1024:far_shrine_evt");
        Assert.True(graph.Events.Single(e => e.Id == "world-1024:far_shrine_evt").Reachable);
        Assert.True(graph.Events.Single(e => e.Id == "world-1024:east_chest_evt").Reachable);
        // The walled-off vault at [900, 900] is still caught as unreachable!
        Assert.Contains(unreachableCellIssues, i => i.EventId == "world-1024:sealed_vault_evt");

        // 2. Start in West Town at [251, 250] facing east toward West Gate [252, 250].
        CampaignRunner runner = Start(set);
        Assert.Equal((251, 250), (runner.State.X, runner.State.Y));
        Assert.Equal(worldArea.QualifiedId, runner.State.Area.QualifiedId);

        // West Gate blocks movement and LOS until opened.
        Assert.False(runner.Lighting.IsCellVisible(253, 250));
        IReadOnlyList<PlayFact> blockedWest = runner.Execute("east", DeterministicRandom.Shared);
        Assert.Contains(blockedWest.OfType<RefusedFact>(), f => f.Reason == "the Town Gate blocks the way east.");

        // Open West Gate via adjacent facing interact and walk continuously across the old x=256 seam to [259, 250]!
        IReadOnlyList<PlayFact> openWest = runner.Execute("interact east", DeterministicRandom.Shared);
        Assert.Contains(openWest.OfType<TextFact>(), f => f.Text == "West Gate swings open.");
        Assert.True(runner.Lighting.IsCellVisible(253, 250));

        sw.Restart();
        for (int i = 0; i < 8; i++)
        {
            IReadOnlyList<PlayFact> stepFacts = runner.Execute("east", DeterministicRandom.Shared);
            Assert.DoesNotContain(stepFacts, f => f is RefusedFact);
        }

        long walkMs = sw.ElapsedMilliseconds;
        Assert.True(walkMs < 5_000, $"8 steps across 1024x1024 world with actors & LOS took too long: {walkMs}ms");

        // Continuous coordinate space: same area, no exits transition, now at [259, 250] facing East Gate [260, 250].
        Assert.Equal(worldArea.QualifiedId, runner.State.Area.QualifiedId);
        Assert.Equal((259, 250), (runner.State.X, runner.State.Y));

        // 3. Courier actor patrolling across x=256 moved smoothly across the old sector seam!
        ActiveActor courier = runner.Actors.InArea(worldArea).Single(a => a.Id == "courier");
        Assert.True(courier.X >= 256, $"Expected patrolling courier to cross x=256 seam, got [{courier.X}, {courier.Y}]");

        // 4. East Gate shares the 'D' glyph with West Gate, yet stays closed until interacted with.
        IReadOnlyList<PlayFact> blockedEast = runner.Execute("east", DeterministicRandom.Shared);
        Assert.Contains(blockedEast.OfType<RefusedFact>(), f => f.Reason == "the Town Gate blocks the way east.");

        IReadOnlyList<PlayFact> openEast = runner.Execute("interact east", DeterministicRandom.Shared);
        Assert.Contains(openEast.OfType<TextFact>(), f => f.Text == "East Gate swings open.");

        runner.Execute("east", DeterministicRandom.Shared); // [260, 250]
        IReadOnlyList<PlayFact> enteredEastTown = runner.Execute("east", DeterministicRandom.Shared); // [261, 250]
        Assert.Contains(enteredEastTown.OfType<TextFact>(), f => f.Text == "Welcome to East Town.");
        Assert.Equal((261, 250), (runner.State.X, runner.State.Y));

        IReadOnlyList<PlayFact> chestFacts = runner.Execute("interact east", DeterministicRandom.Shared); // [262, 250]
        Assert.Contains(chestFacts.OfType<TextFact>(), f => f.Text == "You open the East Town supply chest.");

        // 5. Windowed minimap & terrain map stay compact (49x49) centered on the party at [261, 250].
        PlayerTerrainMap terrainMap = runner.Lighting.RenderPlayerTerrainMap()!;
        Assert.Equal(49, terrainMap.Width);
        Assert.Equal(49, terrainMap.Height);
        Assert.Equal(1024, terrainMap.FullWidth);
        Assert.Equal(1024, terrainMap.FullHeight);
        Assert.Equal(261 - 24, terrainMap.OriginX);
        Assert.Equal(250 - 24, terrainMap.OriginY);
        Assert.Equal('@', terrainMap.Rows[250 - terrainMap.OriginY][261 - terrainMap.OriginX]);

        string asciiMap = runner.Lighting.RenderPlayerMap();
        string[] asciiLines = asciiMap.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal((49 * 2) + 1, asciiLines.Length);
        Assert.Contains(">>", asciiMap, StringComparison.Ordinal);

        // 6. Save & load restores position, explored cells across both sides of x=256, doors, and courier position.
        ActiveActor courierBeforeSave = runner.Actors.InArea(worldArea).Single(a => a.Id == "courier");
        Assert.True(courierBeforeSave.X >= 256, $"Expected courier across x=256 before save, got [{courierBeforeSave.X}, {courierBeforeSave.Y}]");
        (int courierX, int courierY) = (courierBeforeSave.X, courierBeforeSave.Y);
        string savedJson = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> saveProblems = [];
        CampaignState restoredState = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "world-1024.json", set, saveProblems)!;
        Assert.Empty(saveProblems);
        Assert.Equal((261, 250), (restoredState.X, restoredState.Y));
        Assert.Equal(worldArea.QualifiedId, restoredState.Area.QualifiedId);
        Assert.Contains((251, 250), restoredState.ExploredCellsIn(worldArea));
        Assert.Contains((256, 250), restoredState.ExploredCellsIn(worldArea));
        Assert.Contains((261, 250), restoredState.ExploredCellsIn(worldArea));

        CampaignRunner restored = new(rules, restoredState);
        Assert.True(restored.State.Variables["west_gate_open"].Boolean);
        Assert.True(restored.State.Variables["east_gate_open"].Boolean);
        ActiveActor restoredCourier = restored.Actors.InArea(worldArea).Single(a => a.Id == "courier");
        Assert.Equal((courierX, courierY), (restoredCourier.X, restoredCourier.Y));

        // 7. Chunk region geometry stays small and bounded (32x32 chunk, not 1024x1024).
        Definition sheet = tilemap.Tileset.Sheet;
        AreaGeometry chunkGeo = AreaMesh.TilemapRegion(tilemap, sheet, rules.ImageSizes[sheet], 256, 224, 288, 256);
        Assert.True(chunkGeo.Positions.Length > 0);
        Assert.True(chunkGeo.Positions.Length <= 32 * 32 * 2 * 4, $"Chunk mesh too large: {chunkGeo.Positions.Length} verts");
    }

    [Fact]
    public void TilemapAreaRenderer_ChunkStreamsLargeWorld_AndEvictsDistantChunksInEngineTestHost()
    {
        using TempModules scratch = new();
        string campDir = WriteMediumStreamedWorldFixture(scratch, width: 256, height: 256);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));

        RuleSet rules = set.Rules!;
        CampaignRunner runner = Start(set);
        Definition area = runner.State.Area;

        using EngineTestHost host = EngineTestHost.Create(new EngineTestHostOptions());
        host.Call(engine =>
        {
            using SceneArt art = new(engine, new NullModuleReader());
            SceneIds ids = new();
            SceneServices services = new(engine, ids, art);
            services.Eye.Position = new System.Numerics.Vector3(10.5f, 0f, 10.5f);
            using TilemapAreaRenderer renderer = new(services);

            AreaLighting lighting1 = runner.Lighting.EvaluateLighting(area);
            List<AppearanceFact> facts1 = [];
            AreaLayout layout1 = renderer.Show(
                GameAreaScene.Create(rules, set, runner, area, AreaViewMode.Overhead, dark: false, lighting1),
                new SceneFacts(facts1, []));

            Assert.Equal(256, layout1.Width);
            Assert.Equal(256, layout1.Height);
            // A 256x256 map has 8x8=64 chunks; viewport streaming around [10,10] must emit far fewer than 64 appearances (+1 fog)!
            Assert.InRange(facts1.Count, 2, 20);
            HashSet<ulong> nearIds = facts1.Select(f => f.ObjectId).ToHashSet();

            // Move the party across the world to [220, 220] and re-show: distant chunks evict and far chunks stream in.
            runner.State.X = 220;
            runner.State.Y = 220;
            services.Eye.Position = new System.Numerics.Vector3(220.5f, 0f, 220.5f);
            AreaLighting lighting2 = runner.Lighting.EvaluateLighting(area);
            List<AppearanceFact> facts2 = [];
            renderer.Show(
                GameAreaScene.Create(rules, set, runner, area, AreaViewMode.Overhead, dark: false, lighting2),
                new SceneFacts(facts2, []));

            Assert.InRange(facts2.Count, 2, 25);
            HashSet<ulong> farIds = facts2.Select(f => f.ObjectId).ToHashSet();
            // Only the shared fog object ID can overlap; all tile chunk objects near [220, 220] are distinct from [10, 10].
            nearIds.IntersectWith(farIds);
            Assert.True(nearIds.Count <= 1, $"Expected old tile chunks to be replaced when moving to [220,220], shared IDs: {nearIds.Count}");
            renderer.ReleaseRetired();
        });
    }

    [Fact]
    public void ContinuousWorld_SecondModuleShape_300x300WrappedContinent_WorksWithoutU6Assumptions()
    {
        using TempModules scratch = new();
        WriteBaseRulesAndArt(scratch, "sail-rules", "sail-art");
        string campDir = scratch.Manifest("ocean-world", $$"""
        {
          "format": 1,
          "id": "ocean-world",
          "kind": "campaign",
          "version": "0.1.0",
          "title": "Wrapped Ocean World",
          "requires": [{{TempModules.Require("sail-rules", "*")}}, {{TempModules.Require("sail-art", "*")}}],
          "provenance": "Original test fixture."
        }
        """);

        // 300x300 toroidal ocean/island world with custom move_cost terrain and zero U6 conventions.
        const int size = 300;
        string[] rows = new string[size];
        char[] openRow = new char[size];
        Array.Fill(openRow, '~');
        openRow[0] = '.';
        openRow[1] = 'f';
        openRow[size - 1] = '.';
        string seamRow = new(openRow);
        string seaRow = new('~', size);
        for (int y = 0; y < size; y++)
        {
            rows[y] = y == 150 ? seamRow : seaRow;
        }

        string layerJson = JsonSerializer.Serialize(rows);
        scratch.Write("ocean-world/defs.json", $$"""
        [
          {
            "type": "npc",
            "id": "navigator",
            "character": {
              "name": "Nora",
              "creation": "sail-rules:c",
              "levels": [{ "class": "sail-rules:scout", "gain": 10 }],
              "experience": 0,
              "attributes": { "str": 10 },
              "tracks": { "hp": { "current": 10, "max": 10 } },
              "balances": {},
              "equipment": [],
              "conditions": []
            }
          },
          {
            "type": "tileset",
            "id": "atlas_tiles",
            "name": "Atlas Tiles",
            "sheet": "sail-art:sheet",
            "tiles": {
              "~": { "name": "Open Sea", "tile": 0, "passable": true },
              ".": { "name": "Coastal Plain", "tile": 1, "passable": true },
              "f": { "name": "Dense Forest", "tile": 2, "passable": true, "cost": 2 }
            }
          },
          { "type": "event", "id": "west_beacon", "kind": "text", "text": "You sight the western sea beacon." },
          {
            "type": "area",
            "id": "sea",
            "name": "Endless Sea",
            "view": "overhead",
            "wrap": true,
            "fog_of_war": "explored",
            "tilemap": {
              "tileset": "atlas_tiles",
              "layers": [ {{layerJson}} ]
            },
            "cells": [
              { "at": [299, 150], "event": "west_beacon", "once": true }
            ],
            "entries": { "harbor": { "at": [0, 150], "facing": "west" } }
          },
          {
            "type": "campaign",
            "id": "voyage",
            "name": "Endless Sea Voyage",
            "start": { "area": "sea", "entry": "harbor" },
            "party": { "min": 1, "max": 1 },
            "starting_party": ["navigator"]
          }
        ]
        """);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));

        ModuleGraph graph = ModuleGraphBuilder.Build(set);
        Assert.True(graph.Events.Single(e => e.Id == "ocean-world:west_beacon").Reachable);
        Assert.DoesNotContain(graph.Issues, i => i.Code == "unreachable_cell_event");

        CampaignRunner runner = Start(set);
        Assert.Equal((0, 150), (runner.State.X, runner.State.Y));

        // Stepping west from x=0 wraps seamlessly to x=299 without any area transition!
        IReadOnlyList<PlayFact> wrapped = runner.Execute("west", DeterministicRandom.Shared);
        Assert.Equal((299, 150), (runner.State.X, runner.State.Y));
        Assert.Contains(wrapped.OfType<TextFact>(), f => f.Text == "You sight the western sea beacon.");

        // Stepping east twice crosses x=0 into Dense Forest [1, 150] (MoveCost == 2).
        runner.Execute("east", DeterministicRandom.Shared); // [0, 150]
        long stepsBefore = runner.State.ElapsedSteps;
        runner.Execute("east", DeterministicRandom.Shared); // [1, 150]
        Assert.Equal((1, 150), (runner.State.X, runner.State.Y));
        Assert.Equal(stepsBefore + 1, runner.State.ElapsedSteps);
        Assert.Equal(2, set.Rules!.AreaTilemaps[runner.State.Area].TraitsAt(new RustyTales.Kernel.Grids.GridCell(1, 150)).MoveCost);
    }

    private sealed class NullModuleReader : IModuleReader
    {
        public T? ReadModule<T>(string location, Func<ProductContentBundle, T> read)
            where T : class => null;
    }

    private static CampaignRunner Start(ModuleSet set)
    {
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 42);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        return runner;
    }

    private static void WriteBaseRulesAndArt(TempModules scratch, string rulesId, string artId)
    {
        scratch.Module(rulesId, "ruleset");
        scratch.Write($"{rulesId}/defs.json", """
        [
          { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 18, "default": 10 },
          { "type": "currency", "id": "gold", "name": "Gold" },
          { "type": "economy", "id": "standard", "sell_fraction": 0.5 },
          { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
          { "type": "class", "id": "scout", "name": "Scout", "levels": [{ "xp": 0, "hp": "10" }] },
          { "type": "character-creation", "id": "c", "name": "C", "attributes": ["str"], "attribute_roll": "10", "assignment": "in-order" },
          { "type": "combat", "id": "skirmish", "name": "Skirmish", "round_seconds": 6, "track": "hp", "budget": [{ "id": "action", "per_turn": 1 }], "initiative": "1d6", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat", "defeated": "self.hp <= 0" }
        ]
        """);

        string artDir = scratch.Module(artId, "assets");
        File.Copy(AssetTests.Image("rgba-32x96.png"), Path.Combine(artDir, "tiles.png"), overwrite: true);
        scratch.Write($"{artId}/assets.json", """
        [
          {
            "type": "asset",
            "id": "sheet",
            "media": "sheet",
            "file": "tiles.png",
            "frame_size": [8, 8],
            "faces": "right",
            "height": 1
          },
          {
            "type": "asset",
            "id": "npc_fig",
            "media": "sheet",
            "file": "tiles.png",
            "frame_size": [8, 8],
            "faces": "right",
            "height": 1
          }
        ]
        """);
    }

    private static string Write1024WorldFixture(TempModules scratch)
    {
        WriteBaseRulesAndArt(scratch, "w1024-rules", "w1024-art");
        string campDir = scratch.Manifest("world-1024", $$"""
        {
          "format": 1,
          "id": "world-1024",
          "kind": "campaign",
          "version": "0.1.0",
          "title": "Continuous 1024x1024 World",
          "requires": [{{TempModules.Require("w1024-rules", "*")}}, {{TempModules.Require("w1024-art", "*")}}],
          "provenance": "Original test fixture."
        }
        """);

        const int size = 1024;
        string plainGround = new('.', size);
        string emptyOverlay = new(' ', size);
        string[] groundRows = new string[size];
        string[] overlayRows = new string[size];
        Array.Fill(groundRows, plainGround);
        Array.Fill(overlayRows, emptyOverlay);

        // Carve West Town enclosure around [250..252, 249..251] with gate at [252, 250]
        // and East Town enclosure around [260..263, 249..251] with gate at [260, 250] and chest at [262, 250],
        // plus a sealed vault at [900, 900] walled on all sides.
        void Put(string[] layer, int x, int y, char ch)
        {
            char[] buf = layer[y].ToCharArray();
            buf[x] = ch;
            layer[y] = new string(buf);
        }

        // West Town walls (door at [252, 250], open floor at [251, 250])
        for (int x = 250; x <= 252; x++)
        {
            Put(groundRows, x, 249, '#');
            Put(groundRows, x, 251, '#');
        }

        Put(groundRows, 250, 250, '#');
        Put(overlayRows, 252, 250, 'D');

        // East Town walls (door at [260, 250], indoor floor at [261, 250], impassable chest at [262, 250])
        for (int x = 260; x <= 263; x++)
        {
            Put(groundRows, x, 249, '#');
            Put(groundRows, x, 251, '#');
        }

        Put(groundRows, 263, 250, '#');
        Put(overlayRows, 260, 250, 'D');
        Put(overlayRows, 262, 250, 'C');

        // Sealed unreachable vault around [900, 900]
        for (int y = 899; y <= 901; y++)
        {
            for (int x = 899; x <= 901; x++)
            {
                if (x != 900 || y != 900)
                {
                    Put(groundRows, x, y, '#');
                }
            }
        }

        string groundJson = JsonSerializer.Serialize(groundRows);
        string overlayJson = JsonSerializer.Serialize(overlayRows);

        scratch.Write("world-1024/defs.json", $$"""
        [
          { "type": "variable", "id": "west_gate_open", "value_type": "boolean", "initial": "false" },
          { "type": "variable", "id": "east_gate_open", "value_type": "boolean", "initial": "false" },
          {
            "type": "npc",
            "id": "ari",
            "character": {
              "name": "Ari",
              "creation": "w1024-rules:c",
              "levels": [{ "class": "w1024-rules:scout", "gain": 10 }],
              "experience": 0,
              "attributes": { "str": 10 },
              "tracks": { "hp": { "current": 10, "max": 10 } },
              "balances": {},
              "equipment": [],
              "conditions": []
            }
          },
          {
            "type": "tileset",
            "id": "surface_tiles",
            "name": "Surface Tiles",
            "sheet": "w1024-art:sheet",
            "tiles": {
              ".": { "name": "Grass", "tile": 0, "passable": true },
              "#": { "name": "Stone Wall", "tile": 1, "passable": false, "blocks_sight": true },
              "D": { "name": "Town Gate", "tile": 2, "passable": false, "door": true, "blocks_sight": true },
              "C": { "name": "Supply Chest", "tile": 3, "passable": false }
            }
          },
          { "type": "event", "id": "open_west_gate", "kind": "set", "variable": "west_gate_open", "value": "true", "next": "open_west_gate_text" },
          { "type": "event", "id": "open_west_gate_text", "kind": "text", "text": "West Gate swings open." },
          { "type": "event", "id": "open_east_gate", "kind": "set", "variable": "east_gate_open", "value": "true", "next": "open_east_gate_text" },
          { "type": "event", "id": "open_east_gate_text", "kind": "text", "text": "East Gate swings open." },
          { "type": "event", "id": "east_town_arrival", "kind": "text", "text": "Welcome to East Town." },
          { "type": "event", "id": "east_chest_evt", "kind": "text", "text": "You open the East Town supply chest." },
          { "type": "event", "id": "far_shrine_evt", "kind": "text", "text": "You reach the distant shrine." },
          { "type": "event", "id": "sealed_vault_evt", "kind": "text", "text": "Unreachable sealed vault." },
          { "type": "event", "id": "courier_talk", "kind": "text", "text": "The road between towns is clear!" },
          {
            "type": "area",
            "id": "surface",
            "name": "Continuous Surface",
            "view": "overhead",
            "fog_of_war": "explored",
            "lighting": { "los": true, "light_radius": 8 },
            "tilemap": {
              "tileset": "surface_tiles",
              "layers": [ {{groundJson}}, {{overlayJson}} ]
            },
            "cells": [
              {
                "at": [252, 250],
                "interact": true,
                "passable_when": "campaign.var.west_gate_open",
                "event": "open_west_gate",
                "label": "West Gate",
                "when": "not campaign.var.west_gate_open"
              },
              {
                "at": [260, 250],
                "interact": true,
                "passable_when": "campaign.var.east_gate_open",
                "event": "open_east_gate",
                "label": "East Gate",
                "when": "not campaign.var.east_gate_open"
              },
              { "at": [261, 250], "event": "east_town_arrival", "once": true },
              { "at": [262, 250], "interact": true, "facing": "east", "event": "east_chest_evt", "label": "Supply Chest", "once": true },
              { "at": [800, 800], "event": "far_shrine_evt", "once": true },
              { "at": [900, 900], "event": "sealed_vault_evt", "once": true }
            ],
            "actors": [
              {
                "id": "courier",
                "name": "Road Courier",
                "at": [254, 252],
                "sprite": "w1024-art:npc_fig",
                "movement": "patrol",
                "waypoints": [[254, 252], [264, 252]],
                "event": "courier_talk"
              }
            ],
            "entries": { "start": { "at": [251, 250], "facing": "east" } }
          },
          {
            "type": "campaign",
            "id": "main",
            "name": "Continuous World Campaign",
            "start": { "area": "surface", "entry": "start" },
            "party": { "min": 1, "max": 1 },
            "starting_party": ["ari"]
          }
        ]
        """);

        return campDir;
    }

    private static string WriteMediumStreamedWorldFixture(TempModules scratch, int width, int height)
    {
        WriteBaseRulesAndArt(scratch, "stream-rules", "stream-art");
        string campDir = scratch.Manifest("stream-camp", $$"""
        {
          "format": 1,
          "id": "stream-camp",
          "kind": "campaign",
          "version": "0.1.0",
          "title": "Streamed Tilemap Fixture",
          "requires": [{{TempModules.Require("stream-rules", "*")}}, {{TempModules.Require("stream-art", "*")}}],
          "provenance": "Original test fixture."
        }
        """);

        string[] rows = new string[height];
        Array.Fill(rows, new string('.', width));
        string layerJson = JsonSerializer.Serialize(rows);

        scratch.Write("stream-camp/defs.json", $$"""
        [
          {
            "type": "npc",
            "id": "ari",
            "character": {
              "name": "Ari",
              "creation": "stream-rules:c",
              "levels": [{ "class": "stream-rules:scout", "gain": 10 }],
              "experience": 0,
              "attributes": { "str": 10 },
              "tracks": { "hp": { "current": 10, "max": 10 } },
              "balances": {},
              "equipment": [],
              "conditions": []
            }
          },
          {
            "type": "tileset",
            "id": "plain_tiles",
            "name": "Plain Tiles",
            "sheet": "stream-art:sheet",
            "tiles": {
              ".": { "name": "Grass", "tile": 0, "passable": true }
            }
          },
          {
            "type": "area",
            "id": "plain",
            "name": "Vast Plain",
            "view": "overhead",
            "lighting": { "los": true, "light_radius": 6 },
            "tilemap": {
              "tileset": "plain_tiles",
              "zoom": 10,
              "layers": [ {{layerJson}} ]
            },
            "entries": { "start": { "at": [10, 10], "facing": "east" } }
          },
          {
            "type": "campaign",
            "id": "main",
            "name": "Streamed Tilemap Fixture",
            "start": { "area": "plain", "entry": "start" },
            "party": { "min": 1, "max": 1 },
            "starting_party": ["ari"]
          }
        ]
        """);

        return campDir;
    }
}
