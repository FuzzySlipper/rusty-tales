using System.IO.Compression;
using RustyTales.Core.Authoring;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// Tile-first directional / one-way passability (<c>cells[].one_way</c> and <c>cells[].passable_from</c>, #11681):
/// movement, facing-cell door interaction, synthesized <see cref="AreaMap"/> <see cref="Edge"/> one-way kinds,
/// and <see cref="ModuleGraph"/> reachability all agree.
/// </summary>
public sealed class TilemapOneWayDoorTests
{
    private static byte[] TinyTilesetPng()
    {
        int width = 32;
        int height = 16;
        using MemoryStream raw = new();
        for (int y = 0; y < height; y++)
        {
            raw.WriteByte(0);
            for (int x = 0; x < width; x++)
            {
                raw.Write([128, 128, 128, 255]);
            }
        }

        using MemoryStream compressed = new();
        using (ZLibStream zlib = new(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            raw.Position = 0;
            raw.CopyTo(zlib);
        }

        using MemoryStream png = new();
        png.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        WriteChunk(png, "IHDR", [
            (byte)(width >> 24), (byte)(width >> 16), (byte)(width >> 8), (byte)width,
            (byte)(height >> 24), (byte)(height >> 16), (byte)(height >> 8), (byte)height,
            8, 6, 0, 0, 0,
        ]);
        WriteChunk(png, "IDAT", compressed.ToArray());
        WriteChunk(png, "IEND", []);
        return png.ToArray();
    }

    private static void WriteChunk(Stream output, string type, byte[] data)
    {
        byte[] typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
        output.Write([(byte)(data.Length >> 24), (byte)(data.Length >> 16), (byte)(data.Length >> 8), (byte)data.Length]);
        output.Write(typeBytes);
        output.Write(data);
        uint crc = 0xFFFF_FFFFu;
        foreach (byte b in typeBytes.Concat(data))
        {
            crc ^= b;
            for (int i = 0; i < 8; i++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB8_8320u : crc >> 1;
            }
        }

        crc ^= 0xFFFF_FFFFu;
        output.Write([(byte)(crc >> 24), (byte)(crc >> 16), (byte)(crc >> 8), (byte)crc]);
    }

    [Fact]
    public void TilemapOneWayDoor_AllowsForwardInteractAndMove_RefusesReverse_AndAgreesWithModuleGraph()
    {
        using TempModules modules = new();
        string artDir = modules.Module("u6-art", "assets");
        File.WriteAllBytes(Path.Combine(artDir, "tiles.png"), TinyTilesetPng());
        modules.Write("u6-art/assets.json", """
            [
              { "type": "asset", "id": "tiles_img", "media": "sheet", "file": "tiles.png", "frame_size": [16, 16], "frame_count": 2, "faces": "right", "height": 1.0 }
            ]
            """);

        modules.Module("u6-rules", "ruleset");
        modules.Write("u6-rules/rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 30 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["str"], "method": "array", "array": [14] },
              { "type": "class", "id": "fighter", "name": "Fighter", "levels": [ { "xp": 0, "hp": "20" } ] }
            ]
            """);

        string campDir = modules.Module("u6-camp", "campaign", requires: $"{TempModules.Require("u6-rules", "*")}, {TempModules.Require("u6-art", "*")}");
        modules.Write("u6-camp/campaign.json", """
            [
              { "type": "variable", "id": "gate_open", "scope": "campaign", "value_type": "boolean", "initial": "false" },
              {
                "type": "tileset",
                "id": "dungeon_tiles",
                "name": "Dungeon",
                "sheet": "u6-art:tiles_img",
                "tiles": {
                  "#": { "name": "Wall", "tile": 0, "passable": false, "blocks_sight": true },
                  ".": { "name": "Floor", "tile": 1, "passable": true },
                  "D": { "name": "One-Way Door", "tile": 1, "passable": true, "door": true }
                }
              },
              {
                "type": "campaign",
                "id": "keep",
                "name": "Keep",
                "start": { "area": "hall", "entry": "west_side" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["avatar"]
              },
              {
                "type": "npc",
                "id": "avatar",
                "character": {
                  "name": "Avatar",
                  "creation": "u6-rules:std",
                  "levels": [ { "class": "u6-rules:fighter", "gain": 20 } ],
                  "experience": 0,
                  "attributes": { "str": 14 },
                  "tracks": { "hp": { "current": 20, "max": 20 } },
                  "balances": {},
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              {
                "type": "event",
                "id": "open_gate",
                "kind": "set",
                "variable": "gate_open",
                "value": "true"
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Castle Hall",
                "tilemap": {
                  "tileset": "dungeon_tiles",
                  "layers": [
                    [
                      "#####",
                      "#.D.#",
                      "###D#",
                      "###.#",
                      "#####"
                    ]
                  ]
                },
                "entries": {
                  "west_side": { "at": [1, 1], "facing": "east" },
                  "east_side": { "at": [3, 1], "facing": "west" }
                },
                "cells": [
                  {
                    "at": [2, 1],
                    "one_way": "east",
                    "passable_when": "campaign.var.gate_open",
                    "interact": true,
                    "label": "Open one-way door",
                    "event": "open_gate"
                  },
                  {
                    "at": [3, 2],
                    "passable_from": ["north"]
                  }
                ]
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(campDir, [modules.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition area = rules.Find(DefinitionTypes.Area, "u6-camp:hall", out _)!;

        // 1. Synthesized AreaMap emits Edge.OneWayEast on (1,1)->(2,1) and (2,1)->(3,1), and Edge.OneWaySouth on (3,1)->(3,2)->(3,3)!
        ResolvedTilemap tilemap = rules.AreaTilemaps[area];
        AreaMap staticMap = tilemap.SynthesizeAreaMap(allowConditional: true);
        Assert.Equal(Edge.OneWayEast, staticMap.EdgeOf(1, 1, Facing.East));
        Assert.Equal(Edge.OneWayEast, staticMap.EdgeOf(2, 1, Facing.West));
        Assert.Equal(Edge.OneWayEast, staticMap.EdgeOf(2, 1, Facing.East));
        Assert.Equal(Edge.OneWayEast, staticMap.EdgeOf(3, 1, Facing.West));
        Assert.Equal(Edge.OneWaySouth, staticMap.EdgeOf(3, 1, Facing.South));
        Assert.Equal(Edge.OneWaySouth, staticMap.EdgeOf(3, 2, Facing.North));
        Assert.Equal(Edge.OneWaySouth, staticMap.EdgeOf(3, 2, Facing.South));
        Assert.Equal(Edge.OneWaySouth, staticMap.EdgeOf(3, 3, Facing.North));

        // 2. ModuleGraph reachability agrees with one-way movement: (1,1), (2,1), (3,1), (3,2), (3,3) are ALL reachable!
        ModuleGraph graph = ModuleGraphBuilder.Build(set);
        GraphArea hallGraph = Assert.Single(graph.Areas);
        Assert.Equal("one_way_east", hallGraph.VerticalEdges[1][2]);
        Assert.Equal("one_way_east", hallGraph.VerticalEdges[1][3]);
        Assert.Equal("open", hallGraph.Cells.Single(c => c.X == 3 && c.Y == 1).Reachability);
        Assert.Equal("open", hallGraph.Cells.Single(c => c.X == 3 && c.Y == 3).Reachability);

        // 3. Starting on the REVERSE (east) side (3,1) facing west toward closed door (2,1):
        //    cannot interact to open it and cannot step through it!
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState reverseState = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 5);
        CampaignRunner reverseRunner = new(rules, reverseState);
        reverseRunner.Begin(DeterministicRandom.Shared);
        reverseState.X = 3;
        reverseState.Y = 1;
        reverseState.Facing = Facing.West;

        Assert.Empty(reverseRunner.Interactions.AvailableInteractions());
        List<PlayFact> reverseInteract = reverseRunner.Execute("interact west", DeterministicRandom.Shared);
        Assert.Contains(reverseInteract, f => f is RefusedFact r && r.Reason.Contains("one-way", StringComparison.OrdinalIgnoreCase));
        Assert.False(reverseState.Variables["gate_open"].Boolean);

        // 4. Starting on the ALLOWED (west) side (1,1) facing east toward closed door (2,1):
        //    AvailableInteractions exposes the door; interact east opens it; moving east passes (1,1)->(2,1)->(3,1)!
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 5);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        Assert.Single(runner.Interactions.AvailableInteractions());
        runner.Execute("interact east", DeterministicRandom.Shared);
        Assert.True(state.Variables["gate_open"].Boolean);

        runner.Execute("east", DeterministicRandom.Shared);
        Assert.Equal((2, 1), (state.X, state.Y));

        // Even while standing on (2,1), stepping back west is refused!
        List<PlayFact> backWest = runner.Execute("west", DeterministicRandom.Shared);
        Assert.Contains(backWest, f => f is RefusedFact r && r.Reason.Contains("one-way", StringComparison.OrdinalIgnoreCase));
        Assert.Equal((2, 1), (state.X, state.Y));

        // Continuing east to (3,1) succeeds!
        runner.Execute("east", DeterministicRandom.Shared);
        Assert.Equal((3, 1), (state.X, state.Y));

        // Reverse west from (3,1) -> (2,1) is refused even while open!
        List<PlayFact> reverseWest = runner.Execute("west", DeterministicRandom.Shared);
        Assert.Contains(reverseWest, f => f is RefusedFact r && r.Reason.Contains("one-way", StringComparison.OrdinalIgnoreCase));
        Assert.Equal((3, 1), (state.X, state.Y));

        // 5. passable_from: ["north"] on (3,2) lets party step south (3,1)->(3,2)->(3,3) and refuses north (3,3)->(3,2)!
        runner.Execute("south", DeterministicRandom.Shared);
        Assert.Equal((3, 2), (state.X, state.Y));
        runner.Execute("south", DeterministicRandom.Shared);
        Assert.Equal((3, 3), (state.X, state.Y));
        List<PlayFact> reverseNorth = runner.Execute("north", DeterministicRandom.Shared);
        Assert.Contains(reverseNorth, f => f is RefusedFact r && r.Reason.Contains("one-way", StringComparison.OrdinalIgnoreCase));
        Assert.Equal((3, 3), (state.X, state.Y));
    }

    [Fact]
    public void TilemapOneWayDoor_RejectsConflictingOneWayAndPassableFrom()
    {
        using TempModules modules = new();
        string artDir = modules.Module("u6-art", "assets");
        File.WriteAllBytes(Path.Combine(artDir, "tiles.png"), TinyTilesetPng());
        modules.Write("u6-art/assets.json", """
            [
              { "type": "asset", "id": "tiles_img", "media": "sheet", "file": "tiles.png", "frame_size": [16, 16], "frame_count": 2, "faces": "right", "height": 1.0 }
            ]
            """);
        modules.Module("u6-rules", "ruleset");
        modules.Write("u6-rules/rules.json", """
            [
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": 0 },
              { "type": "class", "id": "fighter", "name": "Fighter", "levels": [ { "xp": 0, "hp": "20" } ] }
            ]
            """);
        string campDir = modules.Module("bad-camp", "campaign", requires: $"{TempModules.Require("u6-rules", "*")}, {TempModules.Require("u6-art", "*")}");
        modules.Write("bad-camp/campaign.json", """
            [
              {
                "type": "tileset",
                "id": "ts",
                "name": "TS",
                "sheet": "u6-art:tiles_img",
                "tiles": { ".": { "name": "Floor", "tile": 1, "passable": true } }
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Hall",
                "tilemap": { "tileset": "ts", "layers": [ [ "..." ] ] },
                "entries": { "in": { "at": [0, 0], "facing": "east" } },
                "cells": [
                  { "at": [1, 0], "one_way": "east", "passable_from": ["west"] }
                ]
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(campDir, [modules.Root]);
        Assert.False(set.IsValid);
        Assert.Contains(set.Diagnostics, d => d.Rule == "area.cell.directional");
    }
}
