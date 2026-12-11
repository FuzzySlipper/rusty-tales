using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Authoring;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Game.Presentation;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation;
using Xunit;

namespace RustyTales.Tests;

public sealed class OutdoorSectorsAndRestBuffsTests
{
    private static byte[] SolidPng(int width, int height, byte r, byte g, byte b)
    {
        using MemoryStream raw = new();
        for (int y = 0; y < height; y++)
        {
            raw.WriteByte(0);
            for (int x = 0; x < width; x++)
            {
                raw.Write([r, g, b, 255]);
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

    private static void WriteChunk(Stream dst, string type, byte[] data)
    {
        byte[] typeBytes = Encoding.ASCII.GetBytes(type);
        dst.Write([(byte)(data.Length >> 24), (byte)(data.Length >> 16), (byte)(data.Length >> 8), (byte)data.Length]);
        dst.Write(typeBytes);
        dst.Write(data);
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in typeBytes.Concat(data))
        {
            crc ^= b;
            for (int i = 0; i < 8; i++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }

        crc ^= 0xFFFFFFFFu;
        dst.Write([(byte)(crc >> 24), (byte)(crc >> 16), (byte)(crc >> 8), (byte)crc]);
    }

    private static CampaignRunner Start(ModuleSet set, ulong seed = 42UL)
    {
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        return runner;
    }

    private static void WriteOutdoorFixture(string root)
    {
        string rulesDir = Path.Combine(root, "sky-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "sky-rules", "kind": "ruleset", "version": "1.0.0", "title": "Sky Fixture Rules", "requires": [], "provenance": "Original test fixture." }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "rules.json"), """
            [
              { "type": "attribute", "id": "might", "name": "Might", "min": 1, "max": 40, "default": 12 },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "economy", "id": "standard", "sell_fraction": 0.5 },
              { "type": "derived", "id": "defense", "name": "Defense", "value": "10" },
              { "type": "derived", "id": "move_speed", "name": "Speed", "value": "3" },
              { "type": "track", "id": "hp", "name": "Hit Points", "from_levels": true },
              {
                "type": "condition",
                "id": "well_might",
                "name": "Well of Might",
                "clear_on_rest": true,
                "modifiers": [{ "stat": "might", "value": "10" }]
              },
              {
                "type": "condition",
                "id": "blessed",
                "name": "Blessed",
                "modifiers": [{ "stat": "defense", "value": "2" }]
              },
              {
                "type": "character-creation",
                "id": "standard",
                "name": "Standard",
                "default": true,
                "attributes": ["might"],
                "attribute_roll": "3d6",
                "assignment": "in-order"
              },
              {
                "type": "class",
                "id": "knight",
                "name": "Knight",
                "levels": [{ "xp": 0, "hp": "24" }]
              },
              {
                "type": "action",
                "id": "claw",
                "name": "Claw",
                "cost": { "action": 1 },
                "target": "enemy",
                "range": "1",
                "always": [{ "op": "damage", "track": "hp", "amount": "2", "damage_type": "physical" }]
              },
              {
                "type": "monster",
                "id": "wolf",
                "name": "Meadow Wolf",
                "xp": 10,
                "tracks": { "hp": "8" },
                "stats": { "might": 10, "defense": 10, "move_speed": 3 },
                "actions": [{ "action": "claw" }]
              },
              {
                "type": "combat",
                "id": "skirmish",
                "name": "Skirmish",
                "initiative": "1d10",
                "initiative_by": "creature",
                "initiative_order": "highest-first",
                "initiative_each": "combat",
                "round_seconds": 6,
                "budget": [{ "id": "action", "per_turn": 1 }],
                "track": "hp",
                "defeated": "self.hp <= 0"
              }
            ]
            """);

        string artDir = Path.Combine(root, "sky-art");
        Directory.CreateDirectory(artDir);
        File.WriteAllText(Path.Combine(artDir, "module.json"), """
            { "format": 1, "id": "sky-art", "kind": "assets", "version": "1.0.0", "title": "Sky Fixture Art", "requires": [], "provenance": "Original test fixture." }
            """);
        File.WriteAllBytes(Path.Combine(artDir, "tiles.png"), SolidPng(64, 16, 70, 150, 75));
        File.WriteAllBytes(Path.Combine(artDir, "sign.png"), SolidPng(16, 16, 170, 120, 60));
        File.WriteAllText(Path.Combine(artDir, "assets.json"), """
            [
              { "type": "asset", "id": "outdoor_sheet", "media": "sheet", "file": "tiles.png", "frame_size": [16, 16] },
              { "type": "asset", "id": "sign_sprite", "media": "sheet", "file": "sign.png", "frame_size": [16, 16], "faces": "right", "height": 0.8 }
            ]
            """);

        string campDir = Path.Combine(root, "sky-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "sky-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "Sky Sector Trial",
              "provenance": "Original test fixture.",
              "requires": [
                { "id": "sky-rules", "version": "^1.0.0" },
                { "id": "sky-art", "version": "^1.0.0" }
              ]
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              { "type": "variable", "id": "time_of_day", "value_type": "text", "initial": "'day'" },
              { "type": "variable", "id": "pass_open", "value_type": "boolean", "initial": "false" },
              { "type": "variable", "id": "sign_read", "value_type": "boolean", "initial": "false" },
              { "type": "variable", "id": "arch_entered", "value_type": "boolean", "initial": "false" },
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Roland",
                  "creation": "sky-rules:standard",
                  "levels": [{ "class": "sky-rules:knight", "gain": 24 }],
                  "experience": 0,
                  "attributes": { "might": 12 },
                  "tracks": { "hp": { "current": 24, "max": 24 } },
                  "balances": { "coin": 50 },
                  "equipment": [],
                  "pack": [],
                  "spells": [],
                  "conditions": []
                }
              },
              {
                "type": "tileset",
                "id": "meadow_tiles",
                "name": "Meadow Tiles",
                "sheet": "sky-art:outdoor_sheet",
                "tiles": {
                  ".": { "name": "Grass", "passable": true, "tile": 0 },
                  ",": { "name": "Road", "passable": true, "tile": 1 },
                  "~": { "name": "River", "passable": false, "blocks_sight": false, "tile": 2 },
                  "#": { "name": "Cliff", "passable": false, "blocks_sight": true, "tile": 3 }
                }
              },
              {
                "type": "encounter",
                "id": "wolf_ambush",
                "name": "Camp Wolves",
                "monsters": [{ "monster": "sky-rules:wolf", "count": 1 }]
              },
              {
                "type": "event",
                "id": "sign_event",
                "kind": "set",
                "variable": "sign_read",
                "value": "true",
                "next": "sign_text"
              },
              {
                "type": "event",
                "id": "sign_text",
                "kind": "text",
                "text": "North: Ridge Sector. Drink at the Well of Might before venturing forth!"
              },
              {
                "type": "event",
                "id": "arch_event",
                "kind": "set",
                "variable": "arch_entered",
                "value": "true"
              },
              {
                "type": "event",
                "id": "well_buff",
                "kind": "effect",
                "operations": [
                  { "op": "apply_condition", "condition": "sky-rules:well_might" },
                  { "op": "apply_condition", "condition": "sky-rules:blessed" }
                ]
              },
              {
                "type": "event",
                "id": "safe_rest",
                "kind": "rest",
                "text": "The party camps peacefully beneath the stars.",
                "tracks": ["sky-rules:hp"]
              },
              {
                "type": "event",
                "id": "ambush_rest",
                "kind": "rest",
                "text": "You settle in to rest, but wolves howl nearby!",
                "tracks": ["sky-rules:hp"],
                "ambush": {
                  "chance": 1.0,
                  "encounter": "wolf_ambush",
                  "text": "Wolves spring from the brush!"
                }
              },
              {
                "type": "area",
                "id": "south_meadow",
                "name": "South Meadow",
                "view": "first_person",
                "sky": {
                  "color": "#5ca4e8",
                  "horizon": "#c8e4ff",
                  "when": [
                    { "when": "campaign.var.time_of_day == 'dusk'", "color": "#503060", "horizon": "#e08848" },
                    { "when": "campaign.var.time_of_day == 'night'", "color": "#0c1430", "horizon": "#1d2c58" }
                  ]
                },
                "tilemap": {
                  "tileset": "meadow_tiles",
                  "layers": [
                    [
                      ".,.,",
                      ".,~#",
                      ".,..",
                      "...."
                    ]
                  ]
                },
                "exits": {
                  "north": { "area": "north_ridge", "preserve": true },
                  "west": {
                    "area": "west_shrine",
                    "entry": "east_gate",
                    "when": "campaign.var.pass_open",
                    "blocked_text": "The western pass is sealed by snow."
                  }
                },
                "cells": [
                  {
                    "at": [1, 2],
                    "prop": { "sprite": "sky-art:sign_sprite" },
                    "facing": "north",
                    "interact": true,
                    "label": "Read Signpost",
                    "once": true,
                    "event": "sign_event"
                  }
                ],
                "triggers": [
                  {
                    "id": "east_lever",
                    "at": [1, 2],
                    "facing": "east",
                    "interact": true,
                    "label": "Pull Lever",
                    "once": false,
                    "toggle_cells": [[3, 1]],
                    "text": "Stone rumbles as the cliff gate shifts!"
                  },
                  {
                    "id": "north_arch",
                    "at": [1, 1],
                    "facing": "north",
                    "once": true,
                    "event": "arch_event"
                  }
                ],
                "entries": {
                  "start": { "at": [1, 2], "facing": "south" }
                }
              },
              {
                "type": "area",
                "id": "north_ridge",
                "name": "North Ridge",
                "view": "first_person",
                "sky": { "color": "#4890d8" },
                "tilemap": {
                  "tileset": "meadow_tiles",
                  "layers": [
                    [
                      "....",
                      "....",
                      "....",
                      "#.,."
                    ]
                  ]
                },
                "exits": {
                  "south": { "area": "south_meadow", "preserve": true }
                },
                "entries": {
                  "ridge_top": { "at": [1, 0], "facing": "south" }
                }
              },
              {
                "type": "area",
                "id": "west_shrine",
                "name": "West Shrine",
                "view": "first_person",
                "sky": { "color": "#5ca4e8" },
                "tilemap": {
                  "tileset": "meadow_tiles",
                  "layers": [
                    [
                      "...",
                      "..."
                    ]
                  ]
                },
                "exits": {
                  "east": { "area": "south_meadow", "preserve": true }
                },
                "entries": {
                  "east_gate": { "at": [2, 1], "facing": "west" }
                }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Sky Sector Trial",
                "start": { "area": "south_meadow", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"],
                "actions": [
                  { "id": "drink", "label": "Drink Well", "event": "well_buff" },
                  { "id": "camp", "label": "Camp", "event": "safe_rest" },
                  { "id": "ambush_camp", "label": "Risky Camp", "event": "ambush_rest" }
                ]
              }
            ]
            """);
    }

    private static ModuleSet LoadValid(string root)
    {
        ModuleSet set = ModuleLoader.Load(Path.Combine(root, "sky-camp"), [root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));
        return set;
    }

    [Fact]
    public void FirstPersonOutdoorSkyTilemapWallsHorizonAndProjection()
    {
        using TempModules scratch = new();
        WriteOutdoorFixture(scratch.Root);
        ModuleSet set = LoadValid(scratch.Root);
        CampaignRunner runner = Start(set);

        // 1. EvaluateSky returns day, dusk, and night zenith + horizon colors dynamically.
        AreaSky daySky = runner.EvaluateSky();
        Assert.True(daySky.HasSky);
        Assert.Equal("#5ca4e8", daySky.Color);
        Assert.Equal("#c8e4ff", daySky.Horizon);

        runner.State.Variables["time_of_day"] = Value.Of("dusk");
        AreaSky duskSky = runner.EvaluateSky();
        Assert.Equal("#503060", duskSky.Color);
        Assert.Equal("#e08848", duskSky.Horizon);

        runner.State.Variables["time_of_day"] = Value.Of("night");
        AreaSky nightSky = runner.EvaluateSky();
        Assert.Equal("#0c1430", nightSky.Color);
        Assert.Equal("#1d2c58", nightSky.Horizon);

        // 2. AreaMesh.TilemapWalls extrudes ONLY blocks_sight impassable cliff '#' at [3,1] (not river '~' at [2,1]!),
        //    and respects openedCells!
        Definition area = runner.State.Area;
        ResolvedTilemap tilemap = set.Rules!.AreaTilemaps[area];
        Definition sheet = tilemap.Tileset.Sheet;
        AreaGeometry wallsClosed = AreaMesh.TilemapWalls(tilemap, sheet, set.Rules.ImageSizes[sheet]);
        // Single opaque cell [3,1] has 4 exposed sides (N, S, W, E out of bounds is non-opaque) + 1 top cap = 5 quads = 30 indices!
        Assert.Equal(30, wallsClosed.Indices.Length);

        HashSet<(int, int)> opened = [(3, 1)];
        AreaGeometry wallsOpened = AreaMesh.TilemapWalls(tilemap, sheet, set.Rules.ImageSizes[sheet], openedCells: opened);
        Assert.Empty(wallsOpened.Indices);

        // 3. AreaMesh.Build with includeCeiling: false omits ceiling quads; HorizonBand builds 4 quads (24 indices).
        AreaMap sampleMap = AreaMap.Parse(["+--+", "|  |", "+--+"], [])!;
        Dictionary<string, UvRect> frames = new() { ["wall"] = new(0, 0, 1, 1), ["door"] = new(0, 0, 1, 1) };
        AreaGeometry withCeiling = AreaMesh.Build(sampleMap, frames, includeFloor: true, includeCeiling: true);
        AreaGeometry openTop = AreaMesh.Build(sampleMap, frames, includeFloor: true, includeCeiling: false);
        Assert.Equal(withCeiling.Indices.Length - 6, openTop.Indices.Length);
        Assert.Equal(24, AreaMesh.HorizonBand(4, 4).Indices.Length);

        // 4. SessionProjection exposes sky and directional interactions live.
        string rulesPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "sky-rules"), scratch);
        string artPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "sky-art"), scratch);
        string campPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "sky-camp"), scratch);
        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            GameSession session = new(new ModuleLibrary(_ =>
            [
                ProductContentBundle.OpenContainer(engine.Content, rulesPak),
                ProductContentBundle.OpenContainer(engine.Content, artPak),
                ProductContentBundle.OpenContainer(engine.Content, campPak),
            ]));
            session.Refresh();
            string bundle = Assert.Single(session.Campaigns).Bundle;
            using (JsonDocument open = JsonDocument.Parse(JsonSerializer.Serialize(new { action = "open", campaign = bundle, seed = "42" })))
            {
                GameCommands.Run(session, engine, open.RootElement);
            }

            JsonObject projSouth = SessionProjection.Build(session);
            Assert.Equal("#5ca4e8", projSouth["sky"]!["color"]!.GetValue<string>());
            Assert.Equal("#c8e4ff", projSouth["sky"]!["horizon"]!.GetValue<string>());
            Assert.Empty(Assert.IsType<JsonArray>(projSouth["interactions"]));

            // Turn around (south -> north) -> Read Signpost appears in interactions!
            session.Runner!.Execute("around", DeterministicRandom.Shared);
            JsonObject projNorth = SessionProjection.Build(session);
            JsonArray northInteractions = Assert.IsType<JsonArray>(projNorth["interactions"]);
            Assert.Single(northInteractions);
            Assert.Equal("Read Signpost", northInteractions[0]!["label"]!.GetValue<string>());
            Assert.Equal("north", northInteractions[0]!["direction"]!.GetValue<string>());
        });
    }

    [Fact]
    public void DirectionalTriggersAndFaceInteractionsRespondOnlyFromAuthoredSide()
    {
        using TempModules scratch = new();
        WriteOutdoorFixture(scratch.Root);
        ModuleSet set = LoadValid(scratch.Root);
        CampaignRunner runner = Start(set);

        // Start at [1, 2] facing south: neither north signpost nor east lever auto-fired or is available!
        Assert.False(runner.State.Variables["sign_read"].Boolean);
        Assert.Empty(runner.AvailableInteractions());
        IReadOnlyList<PlayFact> wrongFace = runner.Execute("read", DeterministicRandom.Shared);
        Assert.Contains(wrongFace, f => f is RefusedFact);

        // Turn north (`around`): Read Signpost appears in AvailableInteractions & Look, and `search` falls back to reading it!
        runner.Execute("around", DeterministicRandom.Shared);
        AvailableInteraction sign = Assert.Single(runner.AvailableInteractions());
        Assert.Equal("Read Signpost", sign.Label);
        string lookText = string.Join(" ", Assert.Single(runner.Execute("look", DeterministicRandom.Shared).OfType<LookFact>()).Sides);
        Assert.Contains("Read Signpost", lookText, StringComparison.Ordinal);

        IReadOnlyList<PlayFact> readFacts = runner.Execute("search", DeterministicRandom.Shared);
        Assert.True(runner.State.Variables["sign_read"].Boolean);
        Assert.Contains(readFacts, f => f is TextFact t && t.Text.Contains("Well of Might", StringComparison.Ordinal));
        // once: true -> Read Signpost no longer offered, and survives save/load!
        Assert.Empty(runner.AvailableInteractions());
        string saveJson = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> saveProblems = [];
        CampaignState restoredState = SaveFile.Read(Encoding.UTF8.GetBytes(saveJson), "sign.json", set, saveProblems)!;
        Assert.Empty(saveProblems);
        CampaignRunner restored = new(set.Rules!, restoredState);
        Assert.Empty(restored.AvailableInteractions());

        // Turn east (`right`): Pull Lever (interactive trigger, once: false) toggles cliff [3, 1] open & closed!
        restored.Execute("right", DeterministicRandom.Shared);
        Assert.Equal("Pull Lever", Assert.Single(restored.AvailableInteractions()).Label);
        restored.Execute("press", DeterministicRandom.Shared);
        Assert.Contains(restored.State.CellKey(restored.State.Area, 3, 1), restored.State.OpenedCells);
        restored.Execute("press", DeterministicRandom.Shared);
        Assert.DoesNotContain(restored.State.CellKey(restored.State.Area, 3, 1), restored.State.OpenedCells);

        // Directional step trigger at [1, 1] (`facing: "north"`):
        // Step north from [1, 2] into [1, 1] facing north -> triggers `arch_entered = true`!
        Assert.False(restored.State.Variables["arch_entered"].Boolean);
        restored.Execute("north", DeterministicRandom.Shared);
        Assert.True(restored.State.Variables["arch_entered"].Boolean);

        // Verify stepping onto [1, 1] facing SOUTH does NOT fire the north-only trigger!
        CampaignRunner runnerSouth = Start(set);
        runnerSouth.State.X = 1;
        runnerSouth.State.Y = 0;
        runnerSouth.State.Facing = Facing.South;
        runnerSouth.Execute("south", DeterministicRandom.Shared);
        Assert.Equal((1, 1), (runnerSouth.State.X, runnerSouth.State.Y));
        Assert.False(runnerSouth.State.Variables["arch_entered"].Boolean);
    }

    [Fact]
    public void SeamlessSectorBorderExitsPreserveCoordinateHonorGuardsAndValidateGraph()
    {
        using TempModules scratch = new();
        WriteOutdoorFixture(scratch.Root);
        ModuleSet set = LoadValid(scratch.Root);

        // 1. ModuleGraph marks north_ridge and west_shrine reachable via exits with 0 issues!
        ModuleGraph graph = ModuleGraphBuilder.Build(set);
        Assert.Empty(graph.Issues);

        CampaignRunner runner = Start(set);

        // 2. Walk north from [1, 2] -> [1, 1] -> [1, 0] -> cross north border into north_ridge at [1, 3] facing north!
        runner.Execute("north", DeterministicRandom.Shared);
        runner.Execute("north", DeterministicRandom.Shared);
        Assert.Equal(("south_meadow", 1, 0), (runner.State.Area.Id, runner.State.X, runner.State.Y));

        IReadOnlyList<PlayFact> crossNorth = runner.Execute("north", DeterministicRandom.Shared);
        Assert.Contains(crossNorth, f => f is ArrivedFact a && a.Area == "North Ridge" && a.X == 1 && a.Y == 3 && a.Facing == Facing.North);
        Assert.Equal(("north_ridge", 1, 3, Facing.North), (runner.State.Area.Id, runner.State.X, runner.State.Y, runner.State.Facing));

        // 3. Cross south back from [1, 3] in north_ridge -> lands at [1, 0] in south_meadow!
        IReadOnlyList<PlayFact> crossSouth = runner.Execute("south", DeterministicRandom.Shared);
        Assert.Contains(crossSouth, f => f is ArrivedFact a && a.Area == "South Meadow" && a.X == 1 && a.Y == 0 && a.Facing == Facing.South);
        Assert.Equal(("south_meadow", 1, 0), (runner.State.Area.Id, runner.State.X, runner.State.Y));

        // 4. Attempting to cross north from [0, 0] where [0, 3] in north_ridge is a Cliff '#' is refused cleanly!
        runner.Execute("west", DeterministicRandom.Shared);
        Assert.Equal((0, 0), (runner.State.X, runner.State.Y));
        IReadOnlyList<PlayFact> cliffBlocked = runner.Execute("north", DeterministicRandom.Shared);
        Assert.Contains(cliffBlocked, f => f is RefusedFact r && r.Reason.Contains("Cliff", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(("south_meadow", 0, 0), (runner.State.Area.Id, runner.State.X, runner.State.Y));

        // 5. Guarded west exit refuses with blocked_text while pass_open is false, then crosses to west_shrine:east_gate once true!
        IReadOnlyList<PlayFact> sealedPass = runner.Execute("west", DeterministicRandom.Shared);
        Assert.Contains(sealedPass, f => f is RefusedFact r && r.Reason.Contains("sealed by snow", StringComparison.Ordinal));
        runner.State.Variables["pass_open"] = Value.Of(true);
        IReadOnlyList<PlayFact> openPass = runner.Execute("west", DeterministicRandom.Shared);
        Assert.Contains(openPass, f => f is ArrivedFact a && a.Area == "West Shrine" && a.X == 2 && a.Y == 1 && a.Facing == Facing.West);
    }

    [Fact]
    public void ClearOnRestRemovesTemporaryStatBuffsOnCompletedRestOnlyAndSchemaDocumentsFields()
    {
        using TempModules scratch = new();
        WriteOutdoorFixture(scratch.Root);
        ModuleSet set = LoadValid(scratch.Root);
        CampaignRunner runner = Start(set);

        Definition wellMight = set.Rules!.Find(DefinitionTypes.Condition, "sky-rules:well_might", out _)!;
        Definition blessed = set.Rules.Find(DefinitionTypes.Condition, "sky-rules:blessed", out _)!;
        Evaluator evaluator = new(set.Rules, null);

        // 1. Drink from Well of Might -> Might jumps 12 -> 22, both well_might (clear_on_rest: true) and blessed applied!
        runner.Execute("act drink", DeterministicRandom.Shared);
        Assert.Contains(wellMight, runner.State.Party[0].Conditions);
        Assert.Contains(blessed, runner.State.Party[0].Conditions);
        Assert.Equal(22m, evaluator.Stat(runner.State.Party[0].ToCreature(), "might").Number);

        // 2. Interrupted rest (ambush!) runs combat and does NOT clear well_might!
        IReadOnlyList<PlayFact> ambushFacts = runner.Execute("act ambush_camp", DeterministicRandom.Shared);
        Assert.Contains(ambushFacts, f => f is TextFact t && t.Text.Contains("Wolves spring", StringComparison.Ordinal));
        Assert.Contains(wellMight, runner.State.Party[0].Conditions);
        Assert.Equal(22m, evaluator.Stat(runner.State.Party[0].ToCreature(), "might").Number);

        // 3. Completed safe rest clears well_might (Might returns to 12) while leaving blessed intact!
        CampaignRunner fresh = Start(set);
        fresh.Execute("act drink", DeterministicRandom.Shared);
        Assert.Equal(22m, evaluator.Stat(fresh.State.Party[0].ToCreature(), "might").Number);
        IReadOnlyList<PlayFact> restFacts = fresh.Execute("act camp", DeterministicRandom.Shared);
        Assert.Contains(restFacts, f => f is SceneConditionFact c && !c.Applied && c.Condition == "Well of Might");
        Assert.DoesNotContain(wellMight, fresh.State.Party[0].Conditions);
        Assert.Contains(blessed, fresh.State.Party[0].Conditions);
        Assert.Equal(12m, evaluator.Stat(fresh.State.Party[0].ToCreature(), "might").Number);

        // 4. Schema docs and validation checks for sky, exits, interact, and clear_on_rest.
        using StringWriter areaSchema = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "area"], areaSchema, scratch.Root));
        string areaText = areaSchema.ToString();
        Assert.Contains("sky", areaText, StringComparison.Ordinal);
        Assert.Contains("exits", areaText, StringComparison.Ordinal);
        Assert.Contains("interact", areaText, StringComparison.Ordinal);

        using StringWriter condSchema = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "condition"], condSchema, scratch.Root));
        Assert.Contains("clear_on_rest", condSchema.ToString(), StringComparison.Ordinal);

        // Validation catches bad sky color (RuleSetBuilder), unknown exit entry (RuleSetBuilder), and conflicting exit entry + preserve (DefinitionReader).
        string campFile = Path.Combine(scratch.Root, "sky-camp", "campaign.json");
        string originalCamp = File.ReadAllText(campFile);

        File.WriteAllText(campFile, originalCamp.Replace("\"#5ca4e8\"", "\"not-a-color\""));
        ModuleSet badSkySet = ModuleLoader.Load(Path.Combine(scratch.Root, "sky-camp"), [scratch.Root]);
        Assert.False(badSkySet.IsValid);
        Assert.Contains(badSkySet.Diagnostics, d => d.Rule == "area.sky");

        File.WriteAllText(campFile, originalCamp.Replace("\"entry\": \"east_gate\",", "\"entry\": \"missing_gate\","));
        ModuleSet badEntrySet = ModuleLoader.Load(Path.Combine(scratch.Root, "sky-camp"), [scratch.Root]);
        Assert.False(badEntrySet.IsValid);
        Assert.Contains(badEntrySet.Diagnostics, d => d.Rule == "area.entry");

        File.WriteAllText(campFile, originalCamp.Replace("\"entry\": \"east_gate\",", "\"entry\": \"east_gate\", \"preserve\": true,"));
        ModuleSet badExitSet = ModuleLoader.Load(Path.Combine(scratch.Root, "sky-camp"), [scratch.Root]);
        Assert.False(badExitSet.IsValid);
        Assert.Contains(badExitSet.Diagnostics, d => d.Rule == "area.exit");
    }

    [Fact]
    public void TilemapWallsRespectConditionalTilePassabilityAndInvalidateAreaCacheKey()
    {
        using TempModules scratch = new();
        WriteOutdoorFixture(scratch.Root);

        // Add a dedicated module with two conditional opaque barriers (and no open_cells override):
        // 'G' has static passable:false + passable_when:gate_open;
        // 'W' has the inverse static passable:true + passable_when:ward_dispelled.
        string modDir = Path.Combine(scratch.Root, "cond-wall-camp");
        Directory.CreateDirectory(modDir);
        File.WriteAllText(Path.Combine(modDir, "module.json"), """
            {
              "format": 1,
              "id": "cond-wall-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "Conditional Wall Test",
              "provenance": "Original test fixture.",
              "requires": [
                { "id": "sky-rules", "version": "^1.0.0" },
                { "id": "sky-art", "version": "^1.0.0" }
              ]
            }
            """);
        File.WriteAllText(Path.Combine(modDir, "campaign.json"), """
            [
              { "type": "variable", "id": "gate_open", "value_type": "boolean", "initial": "false" },
              { "type": "variable", "id": "ward_dispelled", "value_type": "boolean", "initial": "false" },
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Ari",
                  "creation": "sky-rules:standard",
                  "levels": [{ "class": "sky-rules:knight", "gain": 24 }],
                  "experience": 0,
                  "attributes": { "might": 12 },
                  "tracks": { "hp": { "current": 24, "max": 24 } },
                  "balances": { "coin": 50 },
                  "equipment": [],
                  "pack": [],
                  "spells": [],
                  "conditions": []
                }
              },
              {
                "type": "tileset",
                "id": "barrier_tiles",
                "name": "Barrier Tiles",
                "sheet": "sky-art:outdoor_sheet",
                "tiles": {
                  ".": { "name": "Grass", "tile": 0, "passable": true },
                  "G": {
                    "name": "Iron Gate",
                    "tile": 1,
                    "passable": false,
                    "blocks_sight": true,
                    "passable_when": "campaign.var.gate_open == true"
                  },
                  "W": {
                    "name": "Force Ward",
                    "tile": 1,
                    "passable": true,
                    "blocks_sight": true,
                    "passable_when": "campaign.var.ward_dispelled == true"
                  }
                }
              },
              {
                "type": "area",
                "id": "gateyard",
                "name": "Gateyard",
                "view": "first_person",
                "sky": { "color": "#5ca4e8", "horizon": "#d6ecff" },
                "tilemap": {
                  "tileset": "barrier_tiles",
                  "layers": [
                    [
                      ".G...",
                      "..W..",
                      "....."
                    ]
                  ]
                },
                "entries": {
                  "start": { "at": [1, 1], "facing": "north" }
                }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Conditional Wall Test",
                "start": { "area": "gateyard", "entry": "start" },
                "party": { "min": 1, "max": 6 },
                "starting_party": ["hero"]
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(modDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics.Select(d => d.ToString())));
        CampaignRunner runner = Start(set);
        RuleSet rules = set.Rules!;
        Definition area = runner.State.Area;
        ResolvedTilemap tilemap = rules.AreaTilemaps[area];
        Definition sheet = tilemap.Tileset.Sheet;
        (int Width, int Height) sheetSize = rules.ImageSizes[sheet];

        // Before either guard flips: both G (1,0) and W (2,1) are impassable opaque blocks -> 2 extruded 1x1 pillars (10 quads = 60 indices).
        IReadOnlyDictionary<char, bool>? passBefore = runner.ResolveDynamicTilePassability(area);
        Assert.NotNull(passBefore);
        Assert.False(passBefore!['G']);
        Assert.False(passBefore['W']);
        AreaGeometry wallsBefore = AreaMesh.TilemapWalls(tilemap, sheet, sheetSize, passabilityOverrides: passBefore);
        Assert.Equal(60, wallsBefore.Indices.Length);
        string keyBefore = SceneView.AreaMeshCacheKey(set, runner, area, runner.ResolveDynamicTileFrames(area), passBefore);

        Assert.Contains(runner.Execute("north", DeterministicRandom.Shared), f => f is RefusedFact);
        Assert.Contains(runner.Execute("east", DeterministicRandom.Shared), f => f is RefusedFact);

        // Flip gate_open only (no open_cells override): G stops extruding, W still extrudes (5 quads = 30 indices), cache key invalidates.
        runner.State.Variables["gate_open"] = Value.Of(true);
        IReadOnlyDictionary<char, bool>? passMid = runner.ResolveDynamicTilePassability(area);
        Assert.NotNull(passMid);
        Assert.True(passMid!['G']);
        Assert.False(passMid['W']);
        AreaGeometry wallsMid = AreaMesh.TilemapWalls(tilemap, sheet, sheetSize, passabilityOverrides: passMid);
        Assert.Equal(30, wallsMid.Indices.Length);
        string keyMid = SceneView.AreaMeshCacheKey(set, runner, area, runner.ResolveDynamicTileFrames(area), passMid);
        Assert.NotEqual(keyBefore, keyMid);

        // Flip ward_dispelled as well: both G and W are now passable -> zero walls extruded, cache key invalidates again.
        runner.State.Variables["ward_dispelled"] = Value.Of(true);
        IReadOnlyDictionary<char, bool>? passAfter = runner.ResolveDynamicTilePassability(area);
        Assert.NotNull(passAfter);
        Assert.True(passAfter!['G']);
        Assert.True(passAfter['W']);
        AreaGeometry wallsAfter = AreaMesh.TilemapWalls(tilemap, sheet, sheetSize, passabilityOverrides: passAfter);
        Assert.Empty(wallsAfter.Indices);
        string keyAfter = SceneView.AreaMeshCacheKey(set, runner, area, runner.ResolveDynamicTileFrames(area), passAfter);
        Assert.NotEqual(keyMid, keyAfter);
        Assert.NotEqual(keyBefore, keyAfter);

        // Both cells are now passable in movement without any open_cells override.
        Assert.Contains(runner.Execute("north", DeterministicRandom.Shared), f => f is MovedFact m && m.X == 1 && m.Y == 0);
        Assert.Contains(runner.Execute("south", DeterministicRandom.Shared), f => f is MovedFact m && m.X == 1 && m.Y == 1);
        Assert.Contains(runner.Execute("east", DeterministicRandom.Shared), f => f is MovedFact m && m.X == 2 && m.Y == 1);
    }

    [Fact]
    public void SectorCrossingRunsDestinationActorsAndWanderingWithOrdinaryMoveGuards()
    {
        using TempModules scratch = new();
        WriteOutdoorFixture(scratch.Root);

        string modDir = Path.Combine(scratch.Root, "cross-step-camp");
        Directory.CreateDirectory(modDir);
        File.WriteAllText(Path.Combine(modDir, "module.json"), """
            {
              "format": 1,
              "id": "cross-step-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "Sector Crossing Step Semantics",
              "provenance": "Original test fixture.",
              "requires": [
                { "id": "sky-rules", "version": "^1.0.0" },
                { "id": "sky-art", "version": "^1.0.0" }
              ]
            }
            """);
        File.WriteAllText(Path.Combine(modDir, "campaign.json"), """
            [
              { "type": "variable", "id": "guard_acted", "value_type": "boolean", "initial": "false" },
              { "type": "variable", "id": "wandering_fired", "value_type": "boolean", "initial": "false" },
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Ari",
                  "creation": "sky-rules:standard",
                  "levels": [{ "class": "sky-rules:knight", "gain": 24 }],
                  "experience": 0,
                  "attributes": { "might": 12 },
                  "tracks": { "hp": { "current": 24, "max": 24 } },
                  "balances": { "coin": 50 },
                  "equipment": [],
                  "pack": [],
                  "spells": [],
                  "conditions": []
                }
              },
              {
                "type": "tileset",
                "id": "step_tiles",
                "name": "Step Tiles",
                "sheet": "sky-art:outdoor_sheet",
                "tiles": {
                  ".": { "name": "Grass", "tile": 0, "passable": true }
                }
              },
              {
                "type": "event",
                "id": "guard_contact_text",
                "kind": "text",
                "text": "The border scout intercepts you!"
              },
              {
                "type": "event",
                "id": "guard_contact",
                "kind": "set",
                "variable": "guard_acted",
                "value": "true",
                "next": "guard_contact_text"
              },
              {
                "type": "encounter",
                "id": "wild_wolves",
                "name": "Wild Wolves",
                "monsters": [{ "monster": "sky-rules:wolf", "count": 1 }]
              },
              {
                "type": "event",
                "id": "wild_ambush",
                "kind": "combat",
                "encounter": "wild_wolves",
                "combat": "sky-rules:skirmish"
              },
              {
                "type": "event",
                "id": "landing_menu",
                "kind": "menu",
                "text": "Halt at the border post.",
                "options": [{ "label": "Continue" }]
              },
              {
                "type": "area",
                "id": "west_field",
                "name": "West Field",
                "view": "first_person",
                "sky": { "color": "#5ca4e8" },
                "tilemap": {
                  "tileset": "step_tiles",
                  "layers": [["...", "...", "..."]]
                },
                "exits": {
                  "east": { "area": "guard_sector", "preserve": true },
                  "north": { "area": "wild_sector", "preserve": true },
                  "south": { "area": "checkpoint_sector", "preserve": true }
                },
                "entries": { "start": { "at": [2, 1], "facing": "east" } }
              },
              {
                "type": "area",
                "id": "guard_sector",
                "name": "Guard Sector",
                "view": "first_person",
                "sky": { "color": "#5ca4e8" },
                "tilemap": {
                  "tileset": "step_tiles",
                  "layers": [["...", "...", "..."]]
                },
                "exits": {
                  "west": { "area": "west_field", "preserve": true }
                },
                "actors": [
                  {
                    "id": "border_scout",
                    "name": "Border Scout",
                    "sprite": "sky-art:sign_sprite",
                    "at": [2, 1],
                    "movement": "chase",
                    "on_contact": true,
                    "event": "guard_contact"
                  }
                ],
                "entries": { "from_west": { "at": [0, 1], "facing": "east" } }
              },
              {
                "type": "area",
                "id": "wild_sector",
                "name": "Wild Sector",
                "view": "first_person",
                "sky": { "color": "#5ca4e8" },
                "tilemap": {
                  "tileset": "step_tiles",
                  "layers": [["...", "...", "..."]]
                },
                "exits": {
                  "south": { "area": "west_field", "preserve": true }
                },
                "wandering": {
                  "every": 1,
                  "chance": 1.0,
                  "event": "wild_ambush"
                },
                "entries": { "from_south": { "at": [1, 2], "facing": "north" } }
              },
              {
                "type": "area",
                "id": "checkpoint_sector",
                "name": "Checkpoint Sector",
                "view": "first_person",
                "sky": { "color": "#5ca4e8" },
                "tilemap": {
                  "tileset": "step_tiles",
                  "layers": [["...", "...", "..."]]
                },
                "exits": {
                  "north": { "area": "west_field", "preserve": true }
                },
                "cells": [
                  { "at": [1, 0], "event": "landing_menu" }
                ],
                "actors": [
                  {
                    "id": "checkpoint_guard",
                    "name": "Checkpoint Guard",
                    "sprite": "sky-art:sign_sprite",
                    "at": [2, 0],
                    "movement": "chase",
                    "on_contact": true,
                    "event": "guard_contact"
                  }
                ],
                "wandering": {
                  "every": 1,
                  "chance": 1.0,
                  "event": "wild_ambush"
                },
                "entries": { "from_north": { "at": [1, 0], "facing": "south" } }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Sector Crossing Step Semantics",
                "start": { "area": "west_field", "entry": "start" },
                "party": { "min": 1, "max": 6 },
                "starting_party": ["hero"]
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(modDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics.Select(d => d.ToString())));

        // 1. Crossing east into guard_sector advances the chasing actor from (2,1) -> (1,1) and fires its on_contact event!
        CampaignRunner actorRun = Start(set);
        IReadOnlyList<PlayFact> eastFacts = actorRun.Execute("east", DeterministicRandom.Shared);
        Assert.Contains(eastFacts, f => f is ArrivedFact a && a.Area == "Guard Sector" && a.X == 0 && a.Y == 1);
        Assert.Contains(eastFacts, f => f is TextFact t && t.Text.Contains("border scout intercepts you", StringComparison.Ordinal));
        Assert.True(actorRun.State.Variables["guard_acted"].Boolean);
        ActiveActor scout = Assert.Single(actorRun.ActorsInArea());
        Assert.Equal((1, 1), (scout.X, scout.Y));

        // 2. Crossing north into wild_sector rolls the destination's wandering encounter on the crossing step!
        CampaignRunner wanderRun = Start(set);
        wanderRun.Execute("north", DeterministicRandom.Shared); // (2, 0) inside west_field
        IReadOnlyList<PlayFact> northFacts = wanderRun.Execute("north", DeterministicRandom.Shared); // crosses into wild_sector (2, 2)
        Assert.Contains(northFacts, f => f is ArrivedFact a && a.Area == "Wild Sector" && a.X == 2 && a.Y == 2);
        Assert.Contains(northFacts, f => f is FightFact c && c.Encounter == "Wild Wolves");
        Assert.Equal(1L, wanderRun.State.CombatSequence);

        // 3. Crossing south onto a cell with a menu event preserves the pending-input guard: neither actor nor wandering runs.
        CampaignRunner guardRun = Start(set);
        guardRun.Execute("west", DeterministicRandom.Shared);  // (1, 1)
        guardRun.Execute("south", DeterministicRandom.Shared); // (1, 2)
        IReadOnlyList<PlayFact> southFacts = guardRun.Execute("south", DeterministicRandom.Shared); // crosses into checkpoint_sector (1, 0)
        Assert.Contains(southFacts, f => f is ArrivedFact a && a.Area == "Checkpoint Sector" && a.X == 1 && a.Y == 0);
        Assert.NotNull(guardRun.State.PendingMenu);
        Assert.Null(guardRun.State.PendingCombat);
        Assert.DoesNotContain(southFacts, f => f is FightFact);
        Assert.Equal(0L, guardRun.State.CombatSequence);
        Assert.False(guardRun.State.Variables["guard_acted"].Boolean);
        ActiveActor checkpointGuard = Assert.Single(guardRun.ActorsInArea());
        Assert.Equal((2, 0), (checkpointGuard.X, checkpointGuard.Y));
    }

    [Fact]
    public void PartyCountExpressionEnablesConditionGatedWaterCrossingAndExpiresAfterStepDuration()
    {
        using TempModules scratch = new();
        WriteOutdoorFixture(scratch.Root);

        string modDir = Path.Combine(scratch.Root, "party-count-camp");
        Directory.CreateDirectory(modDir);
        File.WriteAllText(Path.Combine(modDir, "module.json"), """
            {
              "format": 1,
              "id": "party-count-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "Party Count River Crossing",
              "provenance": "Original test fixture.",
              "requires": [
                { "id": "sky-rules", "version": "^1.0.0" },
                { "id": "sky-art", "version": "^1.0.0" }
              ]
            }
            """);
        File.WriteAllText(Path.Combine(modDir, "campaign.json"), """
            [
              {
                "type": "spell",
                "id": "river_walk",
                "name": "River Walk",
                "lists": { "sky-rules:knight": 1 },
                "range": "Party",
                "duration": "2 steps",
                "area": "Party",
                "casting_time": "Field",
                "field": {
                  "target": "party",
                  "duration_steps": 2,
                  "operations": [
                    { "op": "apply_condition", "condition": "sky-rules:blessed" }
                  ],
                  "text": "The party walks across the stream."
                },
                "description": "Lets the party cross shallow water for 2 steps."
              },
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Ari",
                  "creation": "sky-rules:standard",
                  "levels": [{ "class": "sky-rules:knight", "gain": 24 }],
                  "experience": 0,
                  "attributes": { "might": 12 },
                  "tracks": { "hp": { "current": 24, "max": 24 } },
                  "balances": { "coin": 50 },
                  "equipment": [],
                  "pack": [],
                  "spells": ["river_walk"],
                  "conditions": []
                }
              },
              {
                "type": "tileset",
                "id": "stream_tiles",
                "name": "Stream Tiles",
                "sheet": "sky-art:outdoor_sheet",
                "tiles": {
                  ".": { "name": "Grass", "tile": 0, "passable": true },
                  "~": {
                    "name": "Stream",
                    "tile": 2,
                    "passable": false,
                    "blocks_sight": false,
                    "passable_when": "party_count(self.condition.blessed) > 0"
                  }
                }
              },
              {
                "type": "area",
                "id": "stream_bank",
                "name": "Stream Bank",
                "view": "first_person",
                "sky": { "color": "#5ca4e8" },
                "tilemap": {
                  "tileset": "stream_tiles",
                  "layers": [[".~.", ".~.", "..."]]
                },
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Party Count River Crossing",
                "start": { "area": "stream_bank", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"]
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(modDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics.Select(d => d.ToString())));
        CampaignRunner runner = Start(set);

        // Before casting river_walk: Stream blocks passage east.
        Assert.Contains(runner.Execute("east", DeterministicRandom.Shared), f => f is RefusedFact);
        Assert.Equal((0, 0), (runner.State.X, runner.State.Y));

        // Cast river_walk (duration_steps: 2): party crosses stream to (1,0) and onto far bank (2,0) where condition expires!
        Assert.DoesNotContain(runner.Execute("cast 1 river_walk", DeterministicRandom.Shared), f => f is RefusedFact);
        Assert.Contains(runner.Execute("east", DeterministicRandom.Shared), f => f is MovedFact m && m.X == 1 && m.Y == 0);
        Assert.Contains(runner.Execute("east", DeterministicRandom.Shared), f => f is MovedFact m && m.X == 2 && m.Y == 0);

        // After 2 steps, blessed expired -> attempting to step back west into Stream is refused again!
        Assert.Contains(runner.Execute("west", DeterministicRandom.Shared), f => f is RefusedFact);
        Assert.Equal((2, 0), (runner.State.X, runner.State.Y));
    }
}
