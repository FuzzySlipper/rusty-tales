using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
using RustyTales.Core.Authoring;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

public sealed class OverheadTerrainAndTransportTests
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

    private static string WriteFixtureRuleset(string root)
    {
        string dir = Path.Combine(root, "voyage-rules");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "module.json"), """
            {
              "format": 1,
              "id": "voyage-rules",
              "kind": "ruleset",
              "version": "0.1.0",
              "title": "Voyage Fixture Ruleset",
              "requires": [],
              "provenance": "Original test fixture."
            }
            """);
        File.WriteAllText(Path.Combine(dir, "rules.json"), """
            [
              { "type": "attribute", "id": "grit", "name": "Grit", "default": 10, "min": 1, "max": 20 },
              { "type": "track", "id": "vigor", "name": "Vigor", "from_levels": true },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "economy", "id": "standard", "sell_fraction": 0.5 },
              { "type": "slot", "id": "feet", "name": "Feet", "kinds": ["boots"] },
              { "type": "race", "id": "wayfarer", "name": "Wayfarer" },
              {
                "type": "class",
                "id": "scout",
                "name": "Scout",
                "levels": [{ "xp": 0, "hp": "20" }]
              },
              {
                "type": "condition",
                "id": "mire_blight",
                "name": "Mire Blight",
                "modifiers": [],
                "each_step": [
                  { "op": "damage", "track": "vigor", "amount": "1", "to": "self" }
                ]
              },
              {
                "type": "item",
                "id": "marsh_boots",
                "name": "Marsh Boots",
                "kind": "boots",
                "cost": 10,
                "currency": "coin",
                "weight": 1,
                "tags": ["marsh_boots"]
              },
              {
                "type": "item",
                "id": "pass_token",
                "name": "Pass Token",
                "kind": "token",
                "cost": 0,
                "currency": "coin",
                "weight": 0,
                "tags": ["pass_token"]
              },
              {
                "type": "character-creation",
                "id": "standard",
                "name": "Standard",
                "attributes": ["grit"],
                "attribute_roll": "3d6",
                "assignment": "in-order"
              },
              {
                "type": "combat",
                "id": "skirmish",
                "name": "Skirmish",
                "track": "vigor",
                "initiative": "self.grit",
                "initiative_by": "creature",
                "initiative_order": "highest-first",
                "initiative_each": "combat",
                "round_seconds": 6,
                "round_limit": 10,
                "budget": [{ "id": "action", "per_turn": 1 }],
                "defeated": "self.vigor <= 0"
              },
              {
                "type": "npc",
                "id": "captain",
                "character": {
                  "name": "Captain Orin",
                  "race": "voyage-rules:wayfarer",
                  "creation": "voyage-rules:standard",
                  "levels": [{ "class": "voyage-rules:scout", "gain": 20 }],
                  "experience": 0,
                  "attributes": { "grit": 10 },
                  "tracks": { "vigor": { "current": 20, "max": 20 } },
                  "balances": {},
                  "equipment": [],
                  "conditions": []
                }
              },
              {
                "type": "npc",
                "id": "navigator",
                "character": {
                  "name": "Navigator Sera",
                  "race": "voyage-rules:wayfarer",
                  "creation": "voyage-rules:standard",
                  "levels": [{ "class": "voyage-rules:scout", "gain": 20 }],
                  "experience": 0,
                  "attributes": { "grit": 10 },
                  "tracks": { "vigor": { "current": 20, "max": 20 } },
                  "balances": {},
                  "equipment": ["voyage-rules:marsh_boots"],
                  "conditions": []
                }
              }
            ]
            """);
        return dir;
    }

    private static string WriteFixtureAssets(string root)
    {
        string dir = Path.Combine(root, "voyage-art");
        Directory.CreateDirectory(Path.Combine(dir, "art"));
        File.WriteAllBytes(Path.Combine(dir, "art", "tiles.png"), SolidPng(64, 16, 0x33, 0x77, 0x44));
        File.WriteAllBytes(Path.Combine(dir, "art", "sprites.png"), SolidPng(16, 16, 0xCC, 0xAA, 0x33));
        File.WriteAllText(Path.Combine(dir, "module.json"), """
            {
              "format": 1,
              "id": "voyage-art",
              "kind": "assets",
              "version": "0.1.0",
              "title": "Voyage Fixture Art",
              "requires": [],
              "provenance": "Original test fixture."
            }
            """);
        File.WriteAllText(Path.Combine(dir, "assets.json"), """
            [
              {
                "type": "asset",
                "id": "tile_sheet",
                "media": "sheet",
                "file": "art/tiles.png",
                "frame_size": [16, 16]
              },
              {
                "type": "asset",
                "id": "hero_sprite",
                "media": "sheet",
                "file": "art/sprites.png",
                "frame_size": [16, 16],
                "faces": "right",
                "height": 0.9
              },
              {
                "type": "asset",
                "id": "boat_sprite",
                "media": "sheet",
                "file": "art/sprites.png",
                "frame_size": [16, 16],
                "faces": "right",
                "height": 0.9
              },
              {
                "type": "asset",
                "id": "air_sprite",
                "media": "sheet",
                "file": "art/sprites.png",
                "frame_size": [16, 16],
                "faces": "right",
                "height": 0.9
              },
              {
                "type": "asset",
                "id": "town_cloak_sprite",
                "media": "sheet",
                "file": "art/sprites.png",
                "frame_size": [16, 16],
                "faces": "right",
                "height": 0.9
              }
            ]
            """);
        return dir;
    }

    private static string WriteFixtureCampaign(string root, string? extraTilesJson = null)
    {
        WriteFixtureRuleset(root);
        WriteFixtureAssets(root);
        string dir = Path.Combine(root, "voyage-camp");
        Directory.CreateDirectory(dir);

        File.WriteAllText(Path.Combine(dir, "module.json"), """
            {
              "format": 1,
              "id": "voyage-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Voyage Test Campaign",
              "requires": [
                { "id": "voyage-rules", "version": "^0.1.0" },
                { "id": "voyage-art", "version": "^0.1.0" }
              ],
              "provenance": "Original test fixture."
            }
            """);

        string tilesExtra = string.IsNullOrWhiteSpace(extraTilesJson) ? "" : ",\n" + extraTilesJson;

        File.WriteAllText(Path.Combine(dir, "world.json"), $$"""
            [
              {
                "type": "figure",
                "id": "scout_fig",
                "class": "voyage-rules:scout",
                "sprite": "voyage-art:hero_sprite"
              },
              { "type": "variable", "id": "mode", "value_type": "text", "initial": "'foot'" },
              { "type": "variable", "id": "portal_visits", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "found_relic", "value_type": "boolean", "initial": "false" },
              {
                "type": "event",
                "id": "board_boat",
                "kind": "set",
                "variable": "mode",
                "value": "'boat'",
                "next": "board_boat_text"
              },
              {
                "type": "event",
                "id": "board_boat_text",
                "kind": "text",
                "text": "You board the skiff."
              },
              {
                "type": "event",
                "id": "leave_boat",
                "kind": "set",
                "variable": "mode",
                "value": "'foot'"
              },
              {
                "type": "event",
                "id": "fly_balloon",
                "kind": "set",
                "variable": "mode",
                "value": "'air'"
              },
              {
                "type": "event",
                "id": "grant_pass",
                "kind": "give",
                "item": "voyage-rules:pass_token"
              },
              {
                "type": "event",
                "id": "swamp_relic",
                "kind": "set",
                "variable": "found_relic",
                "value": "true",
                "next": "swamp_relic_text"
              },
              {
                "type": "event",
                "id": "swamp_relic_text",
                "kind": "text",
                "text": "You recover the sunken relic from the mire!"
              },
              {
                "type": "event",
                "id": "portal_step",
                "kind": "set",
                "variable": "portal_visits",
                "value": "campaign.var.portal_visits + 1",
                "next": "portal_text"
              },
              {
                "type": "event",
                "id": "portal_text",
                "kind": "text",
                "text": "The moongate hums around you."
              },
              {
                "type": "event",
                "id": "enter_enclave",
                "kind": "teleport",
                "area": "enclave",
                "entry": "gate"
              },
              {
                "type": "tileset",
                "id": "overworld_ts",
                "name": "Overworld Tiles",
                "sheet": "voyage-art:tile_sheet",
                "tiles": {
                  "g": {
                    "name": "Grass",
                    "tile": 0,
                    "passable": true,
                    "passable_when": "campaign.var.mode != 'boat'"
                  },
                  "d": {
                    "name": "Dock",
                    "tile": 0,
                    "passable": true
                  },
                  "~": {
                    "name": "Deep Water",
                    "tile": 1,
                    "passable": false,
                    "passable_when": "campaign.var.mode == 'boat' or campaign.var.mode == 'air'"
                  },
                  "^": {
                    "name": "Peaks",
                    "tile": 2,
                    "passable": false,
                    "passable_when": "campaign.var.mode == 'air'"
                  },
                  "B": {
                    "name": "Ward Barrier",
                    "tile": 2,
                    "passable": false,
                    "passable_when": "carried(item.tag.pass_token) > 0"
                  },
                  "#": {
                    "name": "Solid Wall",
                    "tile": 3,
                    "passable": false
                  },
                  "s": {
                    "name": "Swamp",
                    "tile": 1,
                    "passable": true,
                    "on_step": {
                      "when": "campaign.var.mode != 'air'",
                      "text": "Foul marsh vapors rise around your boots.",
                      "duration_steps": "3",
                      "operations": [
                        {
                          "op": "if",
                          "when": "equipped(item.tag.marsh_boots) == 0",
                          "then": [
                            { "op": "apply_condition", "condition": "voyage-rules:mire_blight", "to": "self" }
                          ]
                        }
                      ]
                    }
                  },
                  "L": {
                    "name": "Magma",
                    "tile": 2,
                    "passable": true,
                    "on_step": {
                      "when": "campaign.var.mode != 'air'",
                      "text": "Searing heat scorches the lead scout!",
                      "member": "leader",
                      "operations": [
                        { "op": "damage", "track": "voyage-rules:vigor", "amount": "3", "damage_type": "heat", "to": "self" }
                      ]
                    }
                  },
                  "R": {
                    "name": "Cinder",
                    "tile": 2,
                    "passable": true,
                    "on_step": {
                      "member": "random",
                      "operations": [
                        { "op": "damage", "track": "voyage-rules:vigor", "amount": "2", "damage_type": "heat", "to": "self" }
                      ]
                    }
                  },
                  "P": {
                    "name": "Gate",
                    "tile": 0,
                    "passable": true,
                    "on_step": {
                      "event": "portal_step"
                    }
                  }{{tilesExtra}}
                }
              },
              {
                "type": "area",
                "id": "overworld",
                "name": "Sea of Glass",
                "view": "overhead",
                "wrap": true,
                "tilemap": {
                  "tileset": "overworld_ts",
                  "layers": [
                    [
                      "~dgsLP",
                      "~^B#R~",
                      "~gggg~"
                    ]
                  ]
                },
                "cells": [
                  { "at": [1, 0], "event": "board_boat" },
                  { "at": [3, 0], "event": "swamp_relic", "once": true },
                  { "at": [2, 2], "event": "grant_pass", "once": true },
                  { "at": [3, 2], "event": "fly_balloon" },
                  { "at": [4, 2], "event": "enter_enclave" }
                ],
                "entries": {
                  "shore": { "at": [2, 0], "facing": "east" },
                  "sea_launch": { "at": [0, 0], "facing": "west" }
                }
              },
              {
                "type": "area",
                "id": "enclave",
                "name": "Masked Enclave",
                "view": "overhead",
                "tilemap": {
                  "tileset": "overworld_ts",
                  "layers": [
                    [
                      "dd",
                      "dd"
                    ]
                  ]
                },
                "party_sprites": [
                  { "sprite": "voyage-art:town_cloak_sprite" }
                ],
                "entries": {
                  "gate": { "at": [0, 0], "facing": "south" }
                }
              },
              {
                "type": "campaign",
                "id": "voyage",
                "name": "Glass Voyage",
                "start": { "area": "overworld", "entry": "shore" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["voyage-rules:captain", "voyage-rules:navigator"],
                "party_sprites": [
                  { "when": "campaign.var.mode == 'boat'", "sprite": "voyage-art:boat_sprite" },
                  { "when": "campaign.var.mode == 'air'", "sprite": "voyage-art:air_sprite" }
                ]
              }
            ]
            """);

        return dir;
    }

    [Fact]
    public void ConditionalPassabilityTransportWrapAndLookWorkDynamically()
    {
        using TempModules scratch = new();
        string campDir = WriteFixtureCampaign(scratch.Root);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics.Select(d => d.Message)));

        // ModuleGraph treats conditionally passable tiles and on_step events as reachable.
        ModuleGraph graph = ModuleGraphBuilder.Build(set);
        GraphEvent portalEvt = Assert.Single(graph.Events, e => e.LocalId == "portal_step");
        Assert.True(portalEvt.Reachable);
        GraphTileset tsGraph = Assert.Single(graph.Tilesets!);
        GraphTileGlyph waterGlyph = Assert.Single(tsGraph.Tiles, t => t.Glyph == "~");
        Assert.Equal("campaign.var.mode == 'boat' or campaign.var.mode == 'air'", waterGlyph.PassableWhen);
        GraphTileGlyph swampGlyph = Assert.Single(tsGraph.Tiles, t => t.Glyph == "s");
        Assert.True(swampGlyph.HasOnStep);

        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        List<Character> party = CampaignRunner.StartingParty(rules, campaign)!;
        CampaignState state = CampaignRunner.NewState(rules, campaign, party, seed: 42);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // Start at [2, 0] (Grass, mode == 'foot'). No transport override yet.
        Assert.Null(runner.Grid.ActivePartySprite());

        // South to [2, 1] is Ward Barrier ('B'): blocked without pass_token.
        List<PlayFact> blockedBarrier = runner.Execute("south", DeterministicRandom.Shared);
        Assert.Contains(blockedBarrier.OfType<RefusedFact>(), f => f.Reason.Contains("Ward Barrier", StringComparison.Ordinal));
        Assert.Equal((2, 0), (state.X, state.Y));

        // West to [1, 0] (Dock): triggers board_boat -> mode becomes 'boat' and party sprite switches.
        List<PlayFact> boarded = runner.Execute("west", DeterministicRandom.Shared);
        Assert.Contains(boarded.OfType<TextFact>(), f => f.Text.Contains("board the skiff", StringComparison.Ordinal));
        Assert.Equal("voyage-art:boat_sprite", runner.Grid.ActivePartySprite()?.QualifiedId);

        // In boat mode, East back onto Grass [2, 0] is blocked!
        List<PlayFact> blockedGrass = runner.Execute("east", DeterministicRandom.Shared);
        Assert.Contains(blockedGrass.OfType<RefusedFact>(), f => f.Reason.Contains("Grass", StringComparison.Ordinal));
        Assert.Equal((1, 0), (state.X, state.Y));

        // Look dynamically reports west (Water) open and east (Grass) wall!
        LookFact boatLook = runner.Execute("look", DeterministicRandom.Shared).OfType<LookFact>().Single();
        Assert.Contains(boatLook.Sides, s => s == "west: open");
        Assert.Contains(boatLook.Sides, s => s == "east: wall");

        // West to [0, 0] (Deep Water) succeeds in boat mode.
        runner.Execute("west", DeterministicRandom.Shared);
        Assert.Equal((0, 0), (state.X, state.Y));

        // Toroidal wrap west across conditional ocean from [0, 1] ('~') -> [5, 1] ('~')!
        runner.Execute("south", DeterministicRandom.Shared);
        Assert.Equal((0, 1), (state.X, state.Y));
        runner.Execute("west", DeterministicRandom.Shared);
        Assert.Equal((5, 1), (state.X, state.Y));

        // Save and reload while floating on a conditionally passable water tile succeeds cleanly.
        string savedAtSea = SaveFile.ToJson(state, set);
        List<ModuleDiagnostic> saveProblems = [];
        CampaignState? reloadedAtSea = SaveFile.Read(Encoding.UTF8.GetBytes(savedAtSea), "at-sea.json", set, saveProblems);
        Assert.NotNull(reloadedAtSea);
        Assert.Empty(saveProblems);
        Assert.Equal((5, 1), (reloadedAtSea!.X, reloadedAtSea.Y));
        Assert.Equal("voyage-art:boat_sprite", new CampaignRunner(rules, reloadedAtSea).Grid.ActivePartySprite()?.QualifiedId);

        // Solid wall '#' at [3, 1] stays blocked even in air mode; peaks '^' at [1, 1] open only in air mode.
        state.Variables["mode"] = Value.Of("air");
        Assert.Equal("voyage-art:air_sprite", runner.Grid.ActivePartySprite()?.QualifiedId);

        // Move back to [0, 1] (east wraps 5 -> 0), then east onto Peaks [1, 1] succeeds in air mode!
        runner.Execute("east", DeterministicRandom.Shared);
        Assert.Equal((0, 1), (state.X, state.Y));
        runner.Execute("east", DeterministicRandom.Shared);
        Assert.Equal((1, 1), (state.X, state.Y));

        // Carried item unlocks Ward Barrier at [2, 1]: first still blocked, then after giving token it opens.
        List<PlayFact> stillBlocked = runner.Execute("east", DeterministicRandom.Shared);
        Assert.Contains(stillBlocked.OfType<RefusedFact>(), f => f.Reason.Contains("Ward Barrier", StringComparison.Ordinal));

        Definition token = rules.Find(DefinitionTypes.Item, "voyage-rules:pass_token", out _)!;
        state.Inventory.Add(token);
        runner.Execute("east", DeterministicRandom.Shared);
        Assert.Equal((2, 1), (state.X, state.Y));

        // Solid wall '#' at [3, 1] still refuses with standard wall message.
        List<PlayFact> hitWall = runner.Execute("east", DeterministicRandom.Shared);
        Assert.Contains(hitWall.OfType<RefusedFact>(), f => f.Reason.Contains("wall blocks the way east", StringComparison.Ordinal));
        Assert.Equal((2, 1), (state.X, state.Y));
    }

    [Fact]
    public void TileOnStepRunsInlineOperationsWithGuardsAndTileEvents()
    {
        using TempModules scratch = new();
        string campDir = WriteFixtureCampaign(scratch.Root);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics.Select(d => d.Message)));

        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        List<Character> party = CampaignRunner.StartingParty(rules, campaign)!;
        CampaignState state = CampaignRunner.NewState(rules, campaign, party, seed: 7);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        Character captain = state.Party[0];
        Character navigator = state.Party[1]; // Wears marsh_boots

        // Step East from [2, 0] onto Swamp [3, 0] on foot:
        // - on_step text emitted
        // - captain (no marsh_boots) receives mire_blight with 3-step duration
        // - navigator (wearing marsh_boots) is spared!
        // - cell event swamp_relic on [3, 0] ALSO runs because inline operations don't block cell events.
        List<PlayFact> swampFacts = runner.Execute("east", DeterministicRandom.Shared);
        Assert.Contains(swampFacts.OfType<TextFact>(), f => f.Text.Contains("Foul marsh vapors", StringComparison.Ordinal));
        Assert.Contains(swampFacts.OfType<TextFact>(), f => f.Text.Contains("sunken relic", StringComparison.Ordinal));
        Assert.True(state.Variables["found_relic"].Boolean);
        Assert.Contains(captain.Conditions, c => c.Id == "mire_blight");
        Assert.DoesNotContain(navigator.Conditions, c => c.Id == "mire_blight");
        Assert.Contains(captain.ActiveConditions.Entries, e => e.Condition.QualifiedId == "voyage-rules:mire_blight" && e.Expiry.Kind == RustyTales.Core.Conditions.ConditionExpiryKind.Steps);

        decimal captainBeforeMagma = Track(captain, "vigor");
        decimal navBeforeMagma = Track(navigator, "vigor");

        // Step East onto Magma [4, 0] (member: "leader", damage 3):
        // Captain takes 1 from mire_blight each_step + 3 from magma = 4 total; navigator takes 0.
        List<PlayFact> magmaFacts = runner.Execute("east", DeterministicRandom.Shared);
        Assert.Contains(magmaFacts.OfType<TextFact>(), f => f.Text.Contains("Searing heat", StringComparison.Ordinal));
        Assert.Equal(captainBeforeMagma - 4m, Track(captain, "vigor"));
        Assert.Equal(navBeforeMagma, Track(navigator, "vigor"));

        // Step East onto Gate [5, 0] (on_step.event: portal_step):
        List<PlayFact> portalFacts = runner.Execute("east", DeterministicRandom.Shared);
        Assert.Contains(portalFacts.OfType<TextFact>(), f => f.Text.Contains("moongate hums", StringComparison.Ordinal));
        Assert.Equal(1m, state.Variables["portal_visits"].Number);

        // Step South onto Cinder [4, 1] (member: "random", damage 2):
        // Clear mire_blight first so we measure only Cinder damage cleanly.
        captain.ActiveConditions.Clear();
        state.X = 4;
        state.Y = 0;
        decimal totalBeforeCinder = Track(captain, "vigor") + Track(navigator, "vigor");
        runner.Execute("south", DeterministicRandom.Shared);
        decimal totalAfterCinder = Track(captain, "vigor") + Track(navigator, "vigor");
        Assert.Equal(totalBeforeCinder - 2m, totalAfterCinder);

        // In air mode, stepping onto Magma [4, 0] is skipped by on_step.when ("mode != 'air'")!
        state.Variables["mode"] = Value.Of("air");
        decimal captainBeforeFly = Track(captain, "vigor");
        List<PlayFact> flyFacts = runner.Execute("north", DeterministicRandom.Shared);
        Assert.DoesNotContain(flyFacts.OfType<TextFact>(), f => f.Text.Contains("Searing heat", StringComparison.Ordinal));
        Assert.Equal(captainBeforeFly, Track(captain, "vigor"));
    }

    [Fact]
    public void AreaPartySpritesOverrideCampaignAndProjectToUi()
    {
        using TempModules scratch = new();
        string campDir = WriteFixtureCampaign(scratch.Root);
        string rulesPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "voyage-rules"), scratch);
        string artPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "voyage-art"), scratch);
        string campPak = EngineContentTests.Pack(campDir, scratch);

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
            using (JsonDocument open = JsonDocument.Parse(JsonSerializer.Serialize(new { action = "open", campaign = bundle, seed = "11" })))
            {
                GameCommands.Run(session, engine, open.RootElement);
            }

            Assert.Equal(Screen.Play, session.Screen);

            // Foot in overworld: no override -> null in projection.
            JsonObject pos0 = SessionProjection.Build(session, (_, asset) => $"/img/{asset.QualifiedId}")["position"]!.AsObject();
            Assert.Null(pos0["partySpriteId"]);
            Assert.Null(pos0["partySprite"]);

            // Move west onto dock -> boards boat -> campaign.party_sprites selects boat_sprite.
            using (JsonDocument west = JsonDocument.Parse("""{ "action": "play", "command": "west" }"""))
            {
                GameCommands.Run(session, engine, west.RootElement);
            }

            JsonObject pos1 = SessionProjection.Build(session, (_, asset) => $"/img/{asset.QualifiedId}")["position"]!.AsObject();
            Assert.Equal("voyage-art:boat_sprite", pos1["partySpriteId"]!.GetValue<string>());
            Assert.NotNull(pos1["partySprite"]);

            // Teleport into enclave where area.party_sprites overrides campaign.party_sprites.
            session.Runner!.State.Variables["mode"] = Value.Of("air");
            session.Runner.State.X = 3;
            session.Runner.State.Y = 2;
            using (JsonDocument east = JsonDocument.Parse("""{ "action": "play", "command": "east" }"""))
            {
                GameCommands.Run(session, engine, east.RootElement);
            }

            Assert.Equal("enclave", session.Runner.State.Area.Id);
            JsonObject pos2 = SessionProjection.Build(session, (_, asset) => $"/img/{asset.QualifiedId}")["position"]!.AsObject();
            Assert.Equal("voyage-art:town_cloak_sprite", pos2["partySpriteId"]!.GetValue<string>());
        });
    }

    [Fact]
    public void TilesetValidationRejectsMalformedOnStepAndImpassableEntries()
    {
        using TempModules scratch = new();
        string badTiles = """
              "1": { "name": "EmptyStep", "tile": 0, "on_step": { "text": "nothing" } },
              "2": {
                "name": "BothStep",
                "tile": 0,
                "on_step": {
                  "event": "portal_step",
                  "operations": [{ "op": "damage", "track": "voyage-rules:vigor", "amount": "1", "to": "self" }]
                }
              },
              "3": {
                "name": "EventWithMember",
                "tile": 0,
                "on_step": { "event": "portal_step", "member": "leader", "duration_steps": "2" }
              },
              "4": {
                "name": "MissingTrack",
                "tile": 0,
                "on_step": {
                  "operations": [{ "op": "damage", "amount": "1", "to": "self" }]
                }
              },
              "5": {
                "name": "CombatRounds",
                "tile": 0,
                "on_step": {
                  "operations": [{ "op": "apply_condition", "condition": "voyage-rules:mire_blight", "rounds": "2", "to": "self" }]
                }
              },
              "6": {
                "name": "UnusedDuration",
                "tile": 0,
                "on_step": {
                  "duration_steps": "5",
                  "operations": [{ "op": "damage", "track": "voyage-rules:vigor", "amount": "1", "to": "self" }]
                }
              },
              "7": {
                "name": "BadPassableWhen",
                "tile": 0,
                "passable_when": "1 + 2"
              }
            """;
        string campDir = WriteFixtureCampaign(scratch.Root, badTiles);

        // Also put an entry on solid wall '#' [3, 1] to verify static impassable entries are still rejected,
        // while sea_launch on conditional water [0, 0] is accepted.
        string worldPath = Path.Combine(campDir, "world.json");
        string worldText = File.ReadAllText(worldPath).Replace(
            """
            "sea_launch": { "at": [0, 0], "facing": "west" }
            """,
            """
            "sea_launch": { "at": [0, 0], "facing": "west" },
            "in_wall": { "at": [3, 1], "facing": "north" }
            """);
        File.WriteAllText(worldPath, worldText);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.False(set.IsValid);

        Assert.Contains(set.Diagnostics, d => d.Rule == "tileset.on-step" && d.JsonPath?.Contains(".tiles.1.on_step", StringComparison.Ordinal) == true);
        Assert.Contains(set.Diagnostics, d => d.Rule == "tileset.on-step" && d.JsonPath?.Contains(".tiles.2.on_step", StringComparison.Ordinal) == true);
        Assert.Contains(set.Diagnostics, d => d.Rule == "tileset.on-step" && d.JsonPath?.Contains(".tiles.3.on_step.member", StringComparison.Ordinal) == true);
        Assert.Contains(set.Diagnostics, d => d.Rule == "tileset.on-step" && d.JsonPath?.Contains(".tiles.3.on_step.duration_steps", StringComparison.Ordinal) == true);
        Assert.Contains(set.Diagnostics, d => d.Rule == "tileset.on-step" && d.JsonPath?.Contains(".tiles.4.on_step.operations[0].track", StringComparison.Ordinal) == true);
        Assert.Contains(set.Diagnostics, d => d.Rule == "tileset.on-step" && d.JsonPath?.Contains(".tiles.5.on_step.operations[0].rounds", StringComparison.Ordinal) == true);
        Assert.Contains(set.Diagnostics, d => d.Rule == "tileset.on-step" && d.JsonPath?.Contains(".tiles.6.on_step.duration_steps", StringComparison.Ordinal) == true);
        Assert.Contains(set.Diagnostics, d => d.JsonPath?.Contains(".tiles.7.passable_when", StringComparison.Ordinal) == true);
        Assert.Contains(set.Diagnostics, d => d.Rule == "area.entry" && d.JsonPath?.Contains(".entries.in_wall.at", StringComparison.Ordinal) == true);
        Assert.DoesNotContain(set.Diagnostics, d => d.Rule == "area.entry" && d.JsonPath?.Contains(".entries.sea_launch.at", StringComparison.Ordinal) == true);
    }

    [Fact]
    public void ClassicRulesetOverheadCampaignSupportsShipSwampLavaAndSchemaDocs()
    {
        // Prove the capability on the first-party licensed classic ruleset + placeholder-art too.
        using TempModules scratch = new();
        string campDir = Path.Combine(scratch.Root, "classic-sea");
        Directory.CreateDirectory(Path.Combine(campDir, "art"));
        File.WriteAllBytes(Path.Combine(campDir, "art", "tiles.png"), SolidPng(64, 16, 0x22, 0x55, 0x88));

        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "classic-sea",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Classic Sea Crossing",
              "requires": [
                { "id": "classic", "version": "^0.1.0" },
                { "id": "placeholder-art", "version": "^0.1.0" }
              ],
              "provenance": "Test campaign over licensed classic ruleset."
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "world.json"), """
            [
              {
                "type": "asset",
                "id": "sea_tiles",
                "media": "sheet",
                "file": "art/tiles.png",
                "frame_size": [16, 16]
              },
              { "type": "variable", "id": "transport", "value_type": "text", "initial": "'foot'" },
              {
                "type": "npc",
                "id": "paladin",
                "character": {
                  "name": "Dupre",
                  "race": "classic:human",
                  "creation": "classic:standard",
                  "levels": [
                    { "class": "classic:fighter", "gain": 10 },
                    { "class": "classic:fighter", "gain": 9 },
                    { "class": "classic:fighter", "gain": 9 }
                  ],
                  "experience": 4000,
                  "attributes": { "str": 16, "dex": 12, "con": 14, "int": 10, "wis": 12, "cha": 14 },
                  "tracks": {
                    "hit_points": { "current": 28, "max": 28 },
                    "spells_1": { "current": 0, "max": 0 },
                    "spells_2": { "current": 0, "max": 0 },
                    "spells_3": { "current": 0, "max": 0 },
                    "spells_4": { "current": 0, "max": 0 },
                    "spells_5": { "current": 0, "max": 0 }
                  },
                  "balances": {},
                  "equipment": [],
                  "conditions": []
                }
              },
              {
                "type": "event",
                "id": "board_ship",
                "kind": "set",
                "variable": "transport",
                "value": "'ship'"
              },
              {
                "type": "tileset",
                "id": "brit_ts",
                "name": "Coastal Tiles",
                "sheet": "sea_tiles",
                "tiles": {
                  "g": { "name": "Grass", "tile": 0 },
                  "~": {
                    "name": "Ocean",
                    "tile": 1,
                    "passable": false,
                    "passable_when": "campaign.var.transport == 'ship'"
                  },
                  "s": {
                    "name": "Swamp",
                    "tile": 2,
                    "on_step": {
                      "when": "campaign.var.transport == 'foot'",
                      "operations": [
                        { "op": "apply_condition", "condition": "classic:cursed", "to": "self" }
                      ]
                    }
                  },
                  "L": {
                    "name": "Lava",
                    "tile": 3,
                    "on_step": {
                      "operations": [
                        { "op": "damage", "track": "classic:hit_points", "amount": "4", "damage_type": "fire", "to": "self" }
                      ]
                    }
                  }
                }
              },
              {
                "type": "area",
                "id": "coast",
                "name": "High Seas",
                "view": "overhead",
                "tilemap": {
                  "tileset": "brit_ts",
                  "layers": [
                    [
                      "gsLg~"
                    ]
                  ]
                },
                "cells": [
                  { "at": [3, 0], "event": "board_ship" }
                ],
                "entries": {
                  "start": { "at": [0, 0], "facing": "east" }
                }
              },
              {
                "type": "campaign",
                "id": "sea_quest",
                "name": "Sea Quest",
                "start": { "area": "coast", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["paladin"],
                "party_sprites": [
                  { "when": "campaign.var.transport == 'ship'", "sprite": "placeholder-art:fighter" }
                ]
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(campDir, [Path.Combine(Rules.RepositoryRoot, "modules")]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics.Select(d => d.Message)));

        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 19);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        Character hero = state.Party[0];
        decimal startHp = Track(hero, "hit_points");

        // Step East onto Swamp [1, 0]: classic:cursed applied.
        runner.Execute("east", DeterministicRandom.Shared);
        Assert.Contains(hero.Conditions, c => c.QualifiedId == "classic:cursed");

        // Step East onto Lava [2, 0]: takes 4 fire damage.
        decimal beforeLava = Track(hero, "hit_points");
        runner.Execute("east", DeterministicRandom.Shared);
        Assert.Equal(beforeLava - 4m, Track(hero, "hit_points"));
        Assert.True(Track(hero, "hit_points") < startHp);

        // Step East onto Dock [3, 0]: boards ship, sprite switches, ocean [4, 0] opens.
        runner.Execute("east", DeterministicRandom.Shared);
        Assert.Equal("placeholder-art:fighter", runner.Grid.ActivePartySprite()?.QualifiedId);
        runner.Execute("east", DeterministicRandom.Shared);
        Assert.Equal((4, 0), (state.X, state.Y));

        // Verify CLI `tales schema` exposes all new fields.
        using StringWriter tilesetSchema = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "tileset"], tilesetSchema, scratch.Root));
        Assert.Contains("passable_when", tilesetSchema.ToString(), StringComparison.Ordinal);
        Assert.Contains("on_step", tilesetSchema.ToString(), StringComparison.Ordinal);

        using StringWriter areaSchema = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "area"], areaSchema, scratch.Root));
        Assert.Contains("party_sprites", areaSchema.ToString(), StringComparison.Ordinal);

        using StringWriter campaignSchema = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "campaign"], campaignSchema, scratch.Root));
        Assert.Contains("party_sprites", campaignSchema.ToString(), StringComparison.Ordinal);
    }

    private static decimal Track(Character character, string id) => character.Tracks[id].Current ?? character.Tracks[id].Max!.Value;
}
