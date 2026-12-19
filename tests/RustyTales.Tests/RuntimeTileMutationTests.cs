using System.IO.Compression;
using System.Text;
using RustyTales.Core.Authoring;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Grids;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// Focused end-to-end regressions for runtime tilemap cell mutation:
/// - Room triggers mutating cells to passable/impassable/hazard tiles (`set_tiles`, `set_tile`),
///   updating passability, sight blocking, `on_step` effects, `terrainMap`, `inspect`, combat projection,
///   `ModuleGraph` reachability, and save/load persistence.
/// - Directional field removal (`Dispel Field`) and field placement (`Energy Field`) via `direction`
///   and `tile_at` / `tile_name_at` / `tile_at_dir` / `tile_name_at_dir` expressions.
/// </summary>
public sealed class RuntimeTileMutationTests
{
    internal static byte[] SolidPng(int width, int height, byte r, byte g, byte b)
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

    private static (CampaignRunner Runner, RuleSet Rules, ModuleSet Set) BuildFixture(TempModules scratch)
    {
        scratch.Module("tm-rules", "ruleset");
        scratch.Write("tm-rules/ruleset.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 1, "max": 30, "default": 14 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["str"], "method": "roll", "attribute_roll": "14" },
              { "type": "class", "id": "avatar", "name": "Avatar", "actions": [{ "action": "hit" }], "levels": [{ "xp": 0, "hp": "40" }] },
              {
                "type": "action",
                "id": "hit",
                "name": "Hit",
                "cost": { "action": 1 },
                "target": "enemy",
                "always": [{ "op": "damage", "track": "hp", "amount": "10" }]
              },
              {
                "type": "combat",
                "id": "std_combat",
                "name": "Standard Combat",
                "track": "hp",
                "round_seconds": 6,
                "budget": [{ "id": "action", "per_turn": 1 }],
                "initiative": "self.str",
                "initiative_by": "creature",
                "initiative_order": "highest-first",
                "initiative_each": "combat",
                "defeated": "self.hp <= 0"
              }
            ]
            """);

        string artDir = scratch.Module("tm-art", "assets");
        File.WriteAllBytes(Path.Combine(artDir, "tiles.png"), SolidPng(128, 32, 90, 110, 120));
        scratch.Write("tm-art/assets.json", """
            [
              { "type": "asset", "id": "dungeon_sheet", "media": "sheet", "file": "tiles.png", "frame_size": [32, 32], "faces": "right", "height": 1.0 }
            ]
            """);

        string campDir = scratch.Module("tm-camp", "campaign");
        scratch.Write("tm-camp/module.json", """
            {
              "format": 1,
              "id": "tm-camp",
              "title": "Runtime Tile Mutation Fixture",
              "kind": "campaign",
              "version": "0.1.0",
              "provenance": "Original test fixture.",
              "requires": [
                { "id": "tm-rules", "version": "^0.1.0" },
                { "id": "tm-art", "version": "^0.1.0" }
              ]
            }
            """);
        scratch.Write("tm-camp/campaign.json", """
            [
              {
                "type": "tileset",
                "id": "dungeon_tiles",
                "name": "Dungeon Tiles",
                "sheet": "tm-art:dungeon_sheet",
                "tiles": {
                  ".": { "name": "Stone Floor", "tile": 0, "passable": true },
                  "#": { "name": "Stone Wall", "tile": 1, "passable": false, "blocks_sight": true },
                  "L": {
                    "name": "Lava",
                    "tile": 2,
                    "passable": true,
                    "on_step": {
                      "text": "The molten lava sears your boots!",
                      "member": "leader",
                      "operations": [{ "op": "damage", "track": "tm-rules:hp", "amount": "5" }]
                    }
                  },
                  "E": { "name": "Energy Field", "tile": 3, "passable": false, "blocks_sight": false }
                }
              },
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Stranger",
                  "creation": "tm-rules:std",
                  "levels": [{ "class": "tm-rules:avatar", "gain": 40 }],
                  "experience": 0,
                  "attributes": { "str": 14 },
                  "tracks": { "hp": { "current": 40, "max": 40 } },
                  "balances": {},
                  "equipment": [],
                  "pack": [],
                  "conditions": []
                }
              },
              {
                "type": "event",
                "id": "secret_altar",
                "kind": "text",
                "text": "You reach the hidden altar behind the vanished wall!"
              },
              {
                "type": "event",
                "id": "dispel_north",
                "kind": "branch",
                "branches": [
                  { "when": "tile_at_dir('north') == 'E'", "next": "do_dispel_north" }
                ],
                "otherwise": "no_field_north"
              },
              {
                "type": "event",
                "id": "do_dispel_north",
                "kind": "effect",
                "member": 1,
                "operations": [
                  { "op": "set_tile", "direction": "north", "tile": "." }
                ],
                "next": "dispel_north_text"
              },
              {
                "type": "event",
                "id": "dispel_north_text",
                "kind": "text",
                "text": "The energy field to the north dissipates."
              },
              {
                "type": "event",
                "id": "no_field_north",
                "kind": "text",
                "text": "There is no energy field to the north."
              },
              {
                "type": "event",
                "id": "place_field_east",
                "kind": "effect",
                "member": 1,
                "operations": [
                  { "op": "set_tile", "direction": "east", "tile": "Energy Field" }
                ]
              },
              {
                "type": "event",
                "id": "seed_north_field",
                "kind": "set_tiles",
                "tiles": [
                  { "at": [3, 2], "tile": "E" },
                  { "at": [3, 1], "tile": "." }
                ]
              },
              {
                "type": "event",
                "id": "clear_east_tile",
                "kind": "effect",
                "member": 1,
                "operations": [
                  { "op": "set_tile", "direction": "east", "clear": true }
                ]
              },
              {
                "type": "event",
                "id": "check_tile_expr",
                "kind": "branch",
                "branches": [
                  { "when": "tile_at(3, 1) == '.' and tile_name_at(3, 1) == 'Stone Floor' and tile_name_at_dir('south') == 'Energy Field'", "next": "expr_ok" }
                ],
                "otherwise": "expr_fail"
              },
              {
                "type": "event",
                "id": "expr_ok",
                "kind": "text",
                "text": "Tile expressions matched."
              },
              {
                "type": "event",
                "id": "expr_fail",
                "kind": "text",
                "text": "Tile expressions did not match."
              },
              {
                "type": "area",
                "id": "room",
                "name": "Dungeon Room",
                "view": "overhead",
                "tilemap": {
                  "tileset": "dungeon_tiles",
                  "layers": [
                    [
                      "######",
                      "#..#.#",
                      "#.E..#",
                      "#....#",
                      "#..E.#",
                      "######"
                    ]
                  ]
                },
                "entries": {
                  "start": { "at": [1, 1], "facing": "east" },
                  "fields": { "at": [3, 3], "facing": "north" }
                },
                "cells": [
                  { "at": [4, 1], "event": "secret_altar" }
                ],
                "triggers": [
                  {
                    "id": "open_secret_and_spawn_lava",
                    "at": [2, 1],
                    "text": "A hidden wall vanishes and lava wells up nearby!",
                    "set_tiles": [
                      { "at": [3, 1], "tile": "." },
                      { "at": [1, 2], "tile": "L" }
                    ]
                  },
                  {
                    "id": "seal_corridor",
                    "at": [4, 2],
                    "text": "Stone blocks slam shut behind you!",
                    "set_tiles": [
                      { "at": [4, 3], "tile": "#" }
                    ]
                  }
                ]
              },
              {
                "type": "campaign",
                "id": "tm_fixture",
                "name": "Tile Mutation Fixture",
                "start": { "area": "room", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"]
              }
            ]
            """);

        ModuleSet loaded = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(loaded.IsValid, string.Join(Environment.NewLine, loaded.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));
        RuleSet rules = loaded.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 7));
        runner.Begin(DeterministicRandom.Shared);
        return (runner, rules, loaded);
    }

    [Fact]
    public void RoomTriggers_MutateTilemapCells_PassabilitySightOnStepGraphAndSaveReload()
    {
        using TempModules scratch = new();
        (CampaignRunner runner, RuleSet rules, ModuleSet set) = BuildFixture(scratch);
        Definition room = runner.State.Area;

        // ModuleGraph recognizes that trigger `open_secret_and_spawn_lava` opens [3, 1] -> zero unreachable warnings for secret_altar at [4, 1]!
        ModuleGraph graph = ModuleGraphBuilder.Build(set);
        Assert.DoesNotContain(graph.Issues, issue => issue.Code == "unreachable_cell_event");

        // Before trigger: [3, 1] is impassable Stone Wall blocking sight to [4, 1].
        AreaMapVisibility visBefore = runner.Lighting.EvaluateMapVisibility(room);
        Assert.False(visBefore.IsVisible(4, 1));

        // Step east onto [2, 1] -> triggers set_tiles: [3, 1] becomes '.', [1, 2] becomes 'L'.
        List<PlayFact> triggerFacts = runner.Execute("east", DeterministicRandom.Shared);
        Assert.Contains(triggerFacts.OfType<TextFact>(), t => t.Text.Contains("hidden wall vanishes", StringComparison.Ordinal));

        // [3, 1] is now passable Stone Floor and no longer blocks sight to [4, 1]; terrainMap shows '.' at [3, 1] and 'L' at [1, 2].
        AreaMapVisibility visAfter = runner.Lighting.EvaluateMapVisibility(room);
        Assert.True(visAfter.IsVisible(4, 1));
        TextFact inspectOpened = Assert.Single(runner.Execute("inspect 3 1", DeterministicRandom.Shared).OfType<TextFact>());
        Assert.Contains("Stone Floor", inspectOpened.Text, StringComparison.Ordinal);
        PlayerTerrainMap terrainAfter = runner.Lighting.RenderPlayerTerrainMap()!;
        Assert.Equal('.', terrainAfter.Rows[1][3]);
        Assert.Equal('L', terrainAfter.Rows[2][1]);

        // Walk east through [3, 1] into [4, 1] to trigger secret_altar!
        runner.Execute("east", DeterministicRandom.Shared);
        Assert.Equal((3, 1), (runner.State.X, runner.State.Y));
        List<PlayFact> altarFacts = runner.Execute("east", DeterministicRandom.Shared);
        Assert.Equal((4, 1), (runner.State.X, runner.State.Y));
        Assert.Contains(altarFacts.OfType<TextFact>(), t => t.Text.Contains("hidden altar", StringComparison.Ordinal));

        // Step south onto [4, 2] -> seals [4, 3] into impassable Stone Wall '#' (blocking movement AND sight to [4, 4]).
        runner.Execute("south", DeterministicRandom.Shared);
        Assert.Equal((4, 2), (runner.State.X, runner.State.Y));
        Assert.False(runner.Lighting.EvaluateMapVisibility(room).IsVisible(4, 4));
        RefusedFact blockedSouth = Assert.Single(runner.Execute("south", DeterministicRandom.Shared).OfType<RefusedFact>());
        Assert.Contains("blocks the way", blockedSouth.Reason, StringComparison.Ordinal);

        // Save and reload preserves all mutated tiles (passability, sight, terrainMap, combat slice, and on_step!).
        string saved = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> problems = [];
        CampaignState restoredState = SaveFile.Read(Encoding.UTF8.GetBytes(saved), "tile-mut.save.json", set, problems)!;
        Assert.Empty(problems);
        CampaignRunner restored = new(rules, restoredState);

        Assert.Contains(restored.Execute("south", DeterministicRandom.Shared).OfType<RefusedFact>(), r => r.Reason.Contains("blocks the way", StringComparison.Ordinal));
        Assert.Equal('.', restored.Lighting.RenderPlayerTerrainMap()!.Rows[1][3]);
        Assert.Equal('#', restored.Lighting.RenderPlayerTerrainMap()!.Rows[3][4]);
        Assert.Equal('L', restored.Lighting.RenderPlayerTerrainMap()!.Rows[2][1]);

        // Combat projection sees mutated tiles too!
        ProjectedBattlefield battlefield = AreaCombatProjector.Project(
            rules, room, restored.Grid.Map(room), 2, 2, Facing.North, 6, 6, restored.State.TileOverridesIn(room));
        Assert.NotNull(battlefield.Tilemap);
        Assert.Equal('.', battlefield.Tilemap!.Layers[0].At(3, 1).Glyph);
        Assert.Equal('#', battlefield.Tilemap.Layers[0].At(4, 3).Glyph);
        Assert.Equal('L', battlefield.Tilemap.Layers[0].At(1, 2).Glyph);

        // Walking onto mutated lava at [1, 2] fires its `on_step` damage!
        restored.State.X = 1;
        restored.State.Y = 1;
        decimal hpBefore = restored.State.Party[0].Tracks["hp"].Current!.Value;
        List<PlayFact> lavaStep = restored.Execute("south", DeterministicRandom.Shared);
        Assert.Contains(lavaStep.OfType<TextFact>(), t => t.Text.Contains("molten lava", StringComparison.Ordinal));
        Assert.Equal(hpBefore - 5m, restored.State.Party[0].Tracks["hp"].Current!.Value);
    }

    [Fact]
    public void DirectionalDispelAndPlaceField_MutatePerCellAndPersistAcrossSaves()
    {
        using TempModules scratch = new();
        (CampaignRunner runner, RuleSet rules, ModuleSet set) = BuildFixture(scratch);

        // Place party at [3, 3] and run set_tiles event to place a second Energy Field north at [3, 2] (south already has 'E' at [3, 4]).
        runner.State.X = 3;
        runner.State.Y = 3;
        runner.State.Facing = Facing.North;
        Definition seedField = rules.Find(DefinitionTypes.Event, "tm-camp:seed_north_field", out _)!;
        List<PlayFact> seeded = runner.RunEvent(seedField, DeterministicRandom.Shared);
        Assert.Contains(seeded.OfType<TilesChangedFact>(), f => f.CellsChanged == 2);

        // Both north and south are blocked by Energy Field; east is open.
        Assert.Contains(runner.Execute("north", DeterministicRandom.Shared).OfType<RefusedFact>(), r => r.Reason.Contains("blocks the way", StringComparison.Ordinal));
        Assert.Contains(runner.Execute("south", DeterministicRandom.Shared).OfType<RefusedFact>(), r => r.Reason.Contains("blocks the way", StringComparison.Ordinal));
        Assert.Contains(runner.Execute("inspect 3 2", DeterministicRandom.Shared).OfType<TextFact>(), t => t.Text.Contains("Energy Field", StringComparison.Ordinal));

        // Dispel north clears ONLY [3, 2], leaving [3, 4] intact!
        Definition dispelNorth = rules.Find(DefinitionTypes.Event, "tm-camp:dispel_north", out _)!;
        List<PlayFact> dispelled = runner.RunEvent(dispelNorth, DeterministicRandom.Shared);
        Assert.Contains(dispelled.OfType<TextFact>(), t => t.Text.Contains("dissipates", StringComparison.Ordinal));

        // Running dispel_north a second time sees tile_at_dir('north') != 'E'.
        List<PlayFact> dispelAgain = runner.RunEvent(dispelNorth, DeterministicRandom.Shared);
        Assert.Contains(dispelAgain.OfType<TextFact>(), t => t.Text.Contains("no energy field", StringComparison.Ordinal));

        // Place Energy Field east at [4, 3].
        Definition placeEast = rules.Find(DefinitionTypes.Event, "tm-camp:place_field_east", out _)!;
        runner.RunEvent(placeEast, DeterministicRandom.Shared);

        // Verify tile_at / tile_name_at / tile_name_at_dir expressions read the live mutated cells cleanly.
        Definition exprCheck = rules.Find(DefinitionTypes.Event, "tm-camp:check_tile_expr", out _)!;
        List<PlayFact> exprOut = runner.RunEvent(exprCheck, DeterministicRandom.Shared);
        Assert.Contains(exprOut.OfType<TextFact>(), t => t.Text.Contains("Tile expressions matched.", StringComparison.Ordinal));

        // Save/load round-trip preserves north dispelled ('.'), south intact ('E'), and east placed ('E')!
        string saved = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> problems = [];
        CampaignState restoredState = SaveFile.Read(Encoding.UTF8.GetBytes(saved), "fields.save.json", set, problems)!;
        Assert.Empty(problems);
        CampaignRunner restored = new(rules, restoredState);

        // South and east are blocked by Energy Field; north is open!
        Assert.Contains(restored.Execute("south", DeterministicRandom.Shared).OfType<RefusedFact>(), r => r.Reason.Contains("blocks the way", StringComparison.Ordinal));
        Assert.Contains(restored.Execute("east", DeterministicRandom.Shared).OfType<RefusedFact>(), r => r.Reason.Contains("blocks the way", StringComparison.Ordinal));
        Assert.Contains(restored.Execute("inspect 4 3", DeterministicRandom.Shared).OfType<TextFact>(), t => t.Text.Contains("Energy Field", StringComparison.Ordinal));
        restored.Execute("north", DeterministicRandom.Shared);
        Assert.Equal((3, 2), (restored.State.X, restored.State.Y));

        // Returning to [3, 3] and running clear: true restores [4, 3] back to authored Stone Floor!
        restored.Execute("south", DeterministicRandom.Shared);
        Definition clearEast = rules.Find(DefinitionTypes.Event, "tm-camp:clear_east_tile", out _)!;
        restored.RunEvent(clearEast, DeterministicRandom.Shared);
        restored.Execute("east", DeterministicRandom.Shared);
        Assert.Equal((4, 3), (restored.State.X, restored.State.Y));
    }
}
