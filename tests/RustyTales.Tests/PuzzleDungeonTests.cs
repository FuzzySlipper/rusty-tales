using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Cli;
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

public sealed class PuzzleDungeonTests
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
            zlib.Write(raw.ToArray());
        }

        using MemoryStream png = new();
        png.Write([137, 80, 78, 71, 13, 10, 26, 10]);
        WriteChunk(png, "IHDR",
        [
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

    private static CampaignRunner Start(ModuleSet set, ulong seed = 77UL)
    {
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        return runner;
    }

    private static void WriteFixture(
        string root,
        string? upperMapJson = null,
        string? upperExtras = null,
        string? lowerExtras = null,
        string? h1Pack = null,
        string? extraDefsJson = null,
        string? campaignExtras = null)
    {
        string rulesDir = Path.Combine(root, "puz-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            { "format": 1, "id": "puz-rules", "kind": "ruleset", "version": "1.0.0", "title": "Puzzle Rules", "requires": [], "provenance": "Original test fixture." }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "rules.json"), """
            [
              { "type": "attribute", "id": "might", "name": "Might", "min": 1, "max": 30, "default": 14 },
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "economy", "id": "standard", "sell_fraction": 0.5 },
              { "type": "derived", "id": "defense", "name": "Defense", "value": "10" },
              { "type": "derived", "id": "move_speed", "name": "Speed", "value": "3" },
              { "type": "track", "id": "hp", "name": "Hit Points", "from_levels": true },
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
                "type": "advancement",
                "id": "xp_levels",
                "name": "XP",
                "kind": "experience",
                "experience": "class",
                "experience_to": "survivors",
                "training": { "cost": "0", "currency": "gold", "days": "1" }
              },
              {
                "type": "check",
                "id": "sure_hit",
                "name": "Strike",
                "roll": "1d20",
                "bonus": "100",
                "target": "target.defense",
                "succeeds": "at-least"
              },
              {
                "type": "action",
                "id": "weapon_strike",
                "name": "Weapon Strike",
                "cost": { "action": 1 },
                "target": "enemy",
                "range": "use.range",
                "parameters": ["damage", "range"],
                "check": "sure_hit",
                "outcomes": {
                  "success": [{ "op": "damage", "track": "hp", "amount": "use.damage", "damage_type": "physical" }]
                }
              },
              {
                "type": "action",
                "id": "monster_attack",
                "name": "Monster Attack",
                "cost": { "action": 1 },
                "target": "enemy",
                "range": "1",
                "always": [{ "op": "damage", "track": "hp", "amount": "2", "damage_type": "physical" }]
              },
              {
                "type": "item",
                "id": "rock",
                "name": "Heavy Rock",
                "kind": "gear",
                "cost": 1,
                "currency": "gold",
                "weight": 2
              },
              {
                "type": "item",
                "id": "dagger",
                "name": "Throwing Dagger",
                "kind": "weapon",
                "cost": 5,
                "currency": "gold",
                "weight": 1,
                "parameters": { "damage": "4", "range": "1" }
              },
              {
                "type": "item",
                "id": "silver_key",
                "name": "Silver Key",
                "kind": "gear",
                "cost": 0,
                "currency": "gold",
                "weight": 0.2
              },
              {
                "type": "class",
                "id": "fighter",
                "name": "Fighter",
                "levels": [
                  { "xp": 0, "hp": "30" },
                  { "xp": 500, "hp": "1d10" }
                ],
                "actions": [{ "action": "weapon_strike", "from_item": "weapon" }]
              },
              {
                "type": "monster",
                "id": "slime",
                "name": "Sewer Slime",
                "xp": 10,
                "tracks": { "hp": "10" },
                "stats": { "might": 10, "defense": 10, "move_speed": 2 },
                "actions": [{ "action": "monster_attack", "name": "Pseudopod" }]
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
                "defeated": "self.hp <= 0",
                "presentation": "first_person"
              }
            ]
            """);

        string artDir = Path.Combine(root, "puz-art");
        Directory.CreateDirectory(artDir);
        File.WriteAllBytes(Path.Combine(artDir, "walls.png"), SolidPng(512, 128, 96, 98, 108));
        File.WriteAllBytes(Path.Combine(artDir, "mob.png"), SolidPng(16, 16, 80, 180, 90));
        File.WriteAllText(Path.Combine(artDir, "module.json"), """
            { "format": 1, "id": "puz-art", "kind": "assets", "version": "1.0.0", "title": "Puzzle Art", "requires": [], "provenance": "Original test fixture." }
            """);
        File.WriteAllText(Path.Combine(artDir, "assets.json"), """
            [
              {
                "type": "asset",
                "id": "walls",
                "media": "image",
                "file": "walls.png",
                "regions": {
                  "wall": [0, 0, 128, 128],
                  "door": [128, 0, 128, 128],
                  "floor": [256, 0, 128, 128],
                  "ceiling": [384, 0, 128, 128]
                }
              },
              { "type": "asset", "id": "mob_sprite", "media": "sheet", "file": "mob.png", "frame_size": [16, 16], "faces": "right", "height": 1 }
            ]
            """);

        string campDir = Path.Combine(root, "puz-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "puz-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "Puzzle Probe",
              "requires": [
                { "id": "puz-rules", "version": "^1.0.0" },
                { "id": "puz-art", "version": "^1.0.0" }
              ],
              "provenance": "Original test fixture."
            }
            """);

        string mapRows = upperMapJson ?? """
            [
              "+--+--+--+--+--+",
              "|        D  I  |",
              "+  +  +  +  +  +",
              "|              |",
              "+--+--+--+--+--+"
            ]
            """;
        string upExtra = string.IsNullOrWhiteSpace(upperExtras) ? "" : $"\n    {upperExtras.Trim().TrimEnd(',')},";
        string lowExtra = string.IsNullOrWhiteSpace(lowerExtras) ? "" : $"\n    {lowerExtras.Trim().TrimEnd(',')},";
        string campExtra = string.IsNullOrWhiteSpace(campaignExtras) ? "" : $"\n    {campaignExtras.Trim().TrimEnd(',')},";
        string extraDefs = string.IsNullOrWhiteSpace(extraDefsJson) ? "" : $"\n  {extraDefsJson.Trim().TrimEnd(',')},";
        string packJson = h1Pack ?? """["puz-rules:rock", "puz-rules:dagger"]""";

        File.WriteAllText(Path.Combine(campDir, "campaign.json"), $$"""
            [
              { "type": "variable", "id": "gate_open", "scope": "campaign", "value_type": "boolean", "initial": "false" },
              { "type": "variable", "id": "pit_open", "scope": "area", "value_type": "boolean", "initial": "true" },
              { "type": "variable", "id": "lower_plate_pressed", "scope": "campaign", "value_type": "boolean", "initial": "false" },{{extraDefs}}
              {
                "type": "npc",
                "id": "h1",
                "character": {
                  "name": "Alden",
                  "creation": "puz-rules:standard",
                  "levels": [{ "class": "puz-rules:fighter", "gain": 30 }],
                  "experience": 0,
                  "attributes": { "might": 15 },
                  "tracks": { "hp": { "current": 30, "max": 30 } },
                  "balances": { "gold": 10 },
                  "equipment": [],
                  "pack": {{packJson}},
                  "spells": [],
                  "conditions": []
                }
              },
              {
                "type": "npc",
                "id": "h2",
                "character": {
                  "name": "Bryn",
                  "creation": "puz-rules:standard",
                  "levels": [{ "class": "puz-rules:fighter", "gain": 28 }],
                  "experience": 0,
                  "attributes": { "might": 14 },
                  "tracks": { "hp": { "current": 28, "max": 28 } },
                  "balances": { "gold": 10 },
                  "equipment": [],
                  "pack": [],
                  "spells": [],
                  "conditions": []
                }
              },
              {
                "type": "campaign",
                "id": "probe",
                "name": "Puzzle Probe",{{campExtra}}
                "start": { "area": "upper", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["h1", "h2"]
              },
              {
                "type": "area",
                "id": "upper",
                "name": "Upper Sewer",
                "wall_set": "puz-art:walls",{{upExtra}}
                "map": {{mapRows}},
                "entries": { "start": { "at": [0, 0], "facing": "east" } }
              },
              {
                "type": "area",
                "id": "lower",
                "name": "Sunken Catacombs",
                "wall_set": "puz-art:walls",{{lowExtra}}
                "map": [
                  "+--+--+--+",
                  "|        |",
                  "+--+--+--+"
                ],
                "entries": { "drop_in": { "at": [1, 0], "facing": "east" } }
              }
            ]
            """);
    }

    [Fact]
    public void SchemaDescribesAndValidatesFloorItemsWeightedPlatesKeyholesPitsAndIllusoryWalls()
    {
        using StringWriter areaOut = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "area"], areaOut, Rules.RepositoryRoot));
        string schema = areaOut.ToString();
        Assert.Contains("floor_items", schema, StringComparison.Ordinal);
        Assert.Contains("weight_triggered", schema, StringComparison.Ordinal);
        Assert.Contains("on_release", schema, StringComparison.Ordinal);
        Assert.Contains("requires_item", schema, StringComparison.Ordinal);
        Assert.Contains("consume_item", schema, StringComparison.Ordinal);
        Assert.Contains("pit", schema, StringComparison.Ordinal);
        Assert.Contains("illusory wall", schema, StringComparison.Ordinal);

        using TempModules badConsume = new();
        WriteFixture(badConsume.Root, upperExtras: """
            "triggers": [{ "at": [0, 0], "interact": true, "consume_item": true, "text": "Click." }]
            """);
        ModuleSet badConsumeSet = ModuleLoader.Load(Path.Combine(badConsume.Root, "puz-camp"), [badConsume.Root]);
        Assert.Contains(badConsumeSet.Diagnostics, d => d.Rule == "area.trigger");

        using TempModules badPit = new();
        WriteFixture(badPit.Root, upperExtras: """
            "cells": [{ "at": [1, 0], "pit": { "to_area": "lower", "to_at": [9, 9] } }]
            """);
        ModuleSet badPitSet = ModuleLoader.Load(Path.Combine(badPit.Root, "puz-camp"), [badPit.Root]);
        Assert.Contains(badPitSet.Diagnostics, d => d.Rule == "area.pit");

        using TempModules badFloor = new();
        WriteFixture(badFloor.Root, upperExtras: """
            "floor_items": [{ "at": [0, 0], "item": "puz-rules:rock", "count": 0 }]
            """);
        ModuleSet badFloorSet = ModuleLoader.Load(Path.Combine(badFloor.Root, "puz-camp"), [badFloor.Root]);
        Assert.Contains(badFloorSet.Diagnostics, d => d.Rule == "area.floor_items");
    }

    [Fact]
    public void FloorItemsDropTakeThrowAndSaveLoadWorkDeterministically()
    {
        using TempModules scratch = new();
        WriteFixture(
            scratch.Root,
            upperExtras: """
            "floor_items": [
              { "at": [0, 0], "item": "puz-rules:silver_key", "count": 1 }
            ],
            "actors": [
              { "id": "slime_1", "name": "Sewer Slime", "at": [2, 0], "sprite": "puz-art:mob_sprite", "movement": "still", "monster": "puz-rules:slime", "aggro_range": 4 }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(Path.Combine(scratch.Root, "puz-camp"), [scratch.Root]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics.Select(d => d.ToString())));
        CampaignRunner runner = Start(set);

        // Seeded floor item shows up in look and inspect.
        LookFact look = Assert.Single(runner.Execute("look", DeterministicRandom.Shared).OfType<LookFact>());
        Assert.Contains(look.Sides, s => s.Contains("Silver Key", StringComparison.Ordinal));

        // Pick up Silver Key from the floor.
        Assert.DoesNotContain(runner.Execute("take silver_key", DeterministicRandom.Shared), f => f is RefusedFact);
        Assert.Empty(runner.Puzzles.FloorItemsAt(runner.State.Area, 0, 0));
        Assert.Contains(runner.State.CarriedItems, i => i.Id == "silver_key");

        // Drop Heavy Rock onto [0, 0], verify it persists across save/load.
        Assert.DoesNotContain(runner.Execute("drop 1 rock", DeterministicRandom.Shared), f => f is RefusedFact);
        Assert.Single(runner.Puzzles.FloorItemsAt(runner.State.Area, 0, 0), s => s.Copy.Item.Id == "rock");

        string savedJson = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> loadErrors = [];
        CampaignState reloaded = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "floor-save.json", set, loadErrors)!;
        Assert.Empty(loadErrors);
        CampaignRunner resumed = new(set.Rules!, reloaded);
        Assert.Single(resumed.Puzzles.FloorItemsAt(resumed.State.Area, 0, 0), s => s.Copy.Item.Id == "rock");

        // Throw Throwing Dagger east at Sewer Slime at [2, 0] -> deals 4 dmg (10 -> 6 HP) and lands on [2, 0]!
        Assert.DoesNotContain(resumed.Execute("throw 1 dagger", DeterministicRandom.Shared), f => f is RefusedFact);
        Assert.Equal(6, resumed.VisibleHostiles().Single().LeadHp);
        Assert.Single(resumed.Puzzles.FloorItemsAt(resumed.State.Area, 2, 0), s => s.Copy.Item.Id == "dagger");

        // Inspect [2, 0] mentions both the slime and the dagger on the floor.
        TextFact inspect = Assert.Single(resumed.Execute("inspect 2 0", DeterministicRandom.Shared).OfType<TextFact>());
        Assert.Contains("Throwing Dagger", inspect.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void WeightedPressurePlatesOpenOnWeightHoldWithDroppedOrThrownItemAndReleaseWhenCleared()
    {
        using TempModules scratch = new();
        WriteFixture(
            scratch.Root,
            upperExtras: """
            "doors": [
              { "id": "grate", "at": [2, 0], "facing": "east", "locked": true }
            ],
            "triggers": [
              {
                "id": "plate_1",
                "at": [1, 0],
                "weight_triggered": true,
                "text": "A stone pressure plate sinks! The iron grate rumbles open.",
                "open": "grate",
                "set": { "gate_open": "true" },
                "on_release": {
                  "text": "The pressure plate springs back up and the grate slams shut!",
                  "set": { "gate_open": "false" }
                }
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(Path.Combine(scratch.Root, "puz-camp"), [scratch.Root]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics.Select(d => d.ToString())));
        CampaignRunner runner = Start(set);

        // Initially plate is unpressed and grate is closed.
        Assert.False(runner.Puzzles.ActiveWeightedPlates().Single().Pressed);
        Assert.Equal(Edge.Door, runner.PlayerMap(runner.State.Area).EdgeOf(2, 0, Facing.East));

        // Step east onto [1, 0] -> plate depresses and grate opens!
        IReadOnlyList<PlayFact> stepOn = runner.Execute("east", DeterministicRandom.Shared);
        Assert.Contains(stepOn.OfType<TextFact>(), t => t.Text.Contains("iron grate rumbles open", StringComparison.Ordinal));
        Assert.True(runner.Puzzles.ActiveWeightedPlates().Single().Pressed);
        Assert.Equal(Edge.Open, runner.PlayerMap(runner.State.Area).EdgeOf(2, 0, Facing.East));
        Assert.True(runner.State.Variables["gate_open"].Boolean);

        // Step back west off [1, 0] with nothing dropped -> plate releases and grate closes!
        IReadOnlyList<PlayFact> stepOff = runner.Execute("west", DeterministicRandom.Shared);
        Assert.Contains(stepOff.OfType<TextFact>(), t => t.Text.Contains("grate slams shut", StringComparison.Ordinal));
        Assert.False(runner.Puzzles.ActiveWeightedPlates().Single().Pressed);
        Assert.Equal(Edge.Door, runner.PlayerMap(runner.State.Area).EdgeOf(2, 0, Facing.East));
        Assert.False(runner.State.Variables["gate_open"].Boolean);

        // Step onto [1, 0], drop rock, step off -> rock holds plate down and grate stays open!
        runner.Execute("east", DeterministicRandom.Shared);
        runner.Execute("drop 1 rock", DeterministicRandom.Shared);
        runner.Execute("east", DeterministicRandom.Shared); // Move to [2, 0]
        Assert.True(runner.Puzzles.ActiveWeightedPlates().Single().Pressed);
        Assert.Equal(Edge.Open, runner.PlayerMap(runner.State.Area).EdgeOf(2, 0, Facing.East));

        // Party can now walk east through the open grate to [3, 0]!
        Assert.DoesNotContain(runner.Execute("east", DeterministicRandom.Shared), f => f is RefusedFact);
        Assert.Equal((3, 0), (runner.State.X, runner.State.Y));

        // Save/load preserves depressed plate and open grate.
        string savedJson = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> loadErrors = [];
        CampaignState reloaded = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "plate-save.json", set, loadErrors)!;
        Assert.Empty(loadErrors);
        CampaignRunner resumed = new(set.Rules!, reloaded);
        Assert.True(resumed.Puzzles.ActiveWeightedPlates().Single().Pressed);

        // Return to [1, 0], take the rock back, step west -> plate releases and grate closes!
        resumed.Execute("west", DeterministicRandom.Shared);
        resumed.Execute("west", DeterministicRandom.Shared);
        resumed.Execute("take rock", DeterministicRandom.Shared);
        resumed.Execute("west", DeterministicRandom.Shared);
        Assert.False(resumed.Puzzles.ActiveWeightedPlates().Single().Pressed);
        Assert.Equal(Edge.Door, resumed.PlayerMap(resumed.State.Area).EdgeOf(2, 0, Facing.East));

        // Now throw the rock from [0, 0] facing east -> lands past plate at [2, 0] (stopped by closed grate!), wait: throw onto plate at [1, 0] from [1, 1] facing north!
        resumed.Execute("south", DeterministicRandom.Shared);
        resumed.Execute("east", DeterministicRandom.Shared);
        Assert.Equal((1, 1), (resumed.State.X, resumed.State.Y));
        resumed.Execute("throw 1 rock north", DeterministicRandom.Shared);
        // [1, 1] -> [1, 0] -> north wall blocks further flight, so rock lands right on the plate at [1, 0]!
        Assert.Single(resumed.Puzzles.FloorItemsAt(resumed.State.Area, 1, 0), s => s.Copy.Item.Id == "rock");
        Assert.True(resumed.Puzzles.ActiveWeightedPlates().Single().Pressed);
        Assert.Equal(Edge.Open, resumed.PlayerMap(resumed.State.Area).EdgeOf(2, 0, Facing.East));
    }

    [Fact]
    public void KeyholeWallTriggerRequiresAndConsumesItem()
    {
        using TempModules scratch = new();
        WriteFixture(
            scratch.Root,
            upperExtras: """
            "doors": [
              { "id": "grate", "at": [2, 0], "facing": "east", "locked": true }
            ],
            "floor_items": [
              { "at": [0, 0], "item": "puz-rules:silver_key" }
            ],
            "triggers": [
              {
                "id": "keyhole",
                "at": [0, 0],
                "facing": "north",
                "interact": true,
                "label": "Silver Keyhole",
                "requires_item": "puz-rules:silver_key",
                "consume_item": true,
                "missing_item_text": "A narrow silver keyhole sits empty in the brickwork.",
                "text": "The silver key turns with a resonant click and snaps off inside!",
                "open": "grate"
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(Path.Combine(scratch.Root, "puz-camp"), [scratch.Root]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics.Select(d => d.ToString())));
        CampaignRunner runner = Start(set);

        // Turn north to face keyhole without picking up the key yet -> refused with missing_item_text.
        runner.Execute("left", DeterministicRandom.Shared);
        RefusedFact refused = Assert.Single(runner.Execute("interact", DeterministicRandom.Shared).OfType<RefusedFact>());
        Assert.Contains("narrow silver keyhole sits empty", refused.Reason, StringComparison.Ordinal);
        Assert.Equal(Edge.Door, runner.PlayerMap(runner.State.Area).EdgeOf(2, 0, Facing.East));

        // Pick up the key, interact -> key consumed, grate opens!
        runner.Execute("take silver_key", DeterministicRandom.Shared);
        IReadOnlyList<PlayFact> opened = runner.Execute("interact", DeterministicRandom.Shared);
        Assert.Contains(opened.OfType<TextFact>(), t => t.Text.Contains("resonant click", StringComparison.Ordinal));
        Assert.DoesNotContain(runner.State.CarriedItems, i => i.Id == "silver_key");
        Assert.Equal(Edge.Open, runner.PlayerMap(runner.State.Area).EdgeOf(2, 0, Facing.East));
    }

    [Fact]
    public void VerticalPitsDropPartyAndThrownItemsToLowerAreaWithFallDamageAndIllusoryWallsRevealOnPass()
    {
        using TempModules scratch = new();
        WriteFixture(
            scratch.Root,
            upperMapJson: """
            [
              "+--+--+--+--+",
              "|     I     |",
              "+--+--+--+--+"
            ]
            """,
            upperExtras: """
            "cells": [
              {
                "at": [1, 0],
                "pit": {
                  "to_area": "lower",
                  "to_at": [1, 0],
                  "damage": "4",
                  "when": "area.var.pit_open",
                  "text": "The flagstones vanish beneath your boots!"
                }
              }
            ]
            """,
            lowerExtras: """
            "triggers": [
              {
                "id": "lower_plate",
                "at": [1, 0],
                "weight_triggered": true,
                "text": "A stone clicks in the catacombs below!",
                "set": { "lower_plate_pressed": "true" }
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(Path.Combine(scratch.Root, "puz-camp"), [scratch.Root]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics.Select(d => d.ToString())));
        CampaignRunner runner = Start(set);

        // Throw rock east from [0, 0] into open pit at [1, 0] -> drops into lower [1, 0] and presses lower_plate!
        IReadOnlyList<PlayFact> throwFacts = runner.Execute("throw 1 rock east", DeterministicRandom.Shared);
        Assert.Contains(throwFacts.OfType<TextFact>(), t => t.Text.Contains("plunges down an open pit", StringComparison.Ordinal));
        Assert.True(runner.State.Variables["lower_plate_pressed"].Boolean);
        Definition lowerArea = set.Rules!.Find(DefinitionTypes.Area, "puz-camp:lower", out _)!;
        Assert.Single(runner.Puzzles.FloorItemsAt(lowerArea, 1, 0), s => s.Copy.Item.Id == "rock");

        // Close pit via area var, walk across [1, 0] safely, and test illusory wall between [1, 0] and [2, 0]!
        runner.State.ValuesFor(runner.State.Area)["pit_open"] = Value.Of(false);
        Assert.DoesNotContain(runner.Execute("east", DeterministicRandom.Shared), f => f is RefusedFact);
        Assert.Equal("upper", runner.State.Area.Id);
        Assert.Equal((1, 0), (runner.State.X, runner.State.Y));

        // Undiscovered illusory wall east of [1, 0] looks like a solid wall in look and PlayerMap.
        LookFact beforeIllusion = Assert.Single(runner.Execute("look", DeterministicRandom.Shared).OfType<LookFact>());
        Assert.Contains("east: wall", beforeIllusion.Sides);
        Assert.Equal(Edge.Illusory, runner.PlayerMap(runner.State.Area).EdgeOf(1, 0, Facing.East));

        // Walking straight east passes right through the illusory wall and reveals it permanently!
        IReadOnlyList<PlayFact> walkThrough = runner.Execute("east", DeterministicRandom.Shared);
        Assert.Contains(walkThrough.OfType<TextFact>(), t => t.Text.Contains("illusory wall", StringComparison.Ordinal));
        Assert.Equal((2, 0), (runner.State.X, runner.State.Y));
        Assert.Equal(Edge.Open, runner.PlayerMap(runner.State.Area).EdgeOf(1, 0, Facing.East));

        // Save/load preserves FoundIllusions!
        string savedJson = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> loadErrors = [];
        CampaignState reloaded = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "illusion-save.json", set, loadErrors)!;
        Assert.Empty(loadErrors);
        CampaignRunner resumed = new(set.Rules!, reloaded);
        Assert.Equal(Edge.Open, resumed.PlayerMap(resumed.State.Area).EdgeOf(1, 0, Facing.East));

        // Re-open the pit and step west onto [1, 0] -> party drops to lower [1, 0] and takes 4 fall damage each!
        resumed.State.ValuesFor(resumed.State.Area)["pit_open"] = Value.Of(true);
        IReadOnlyList<PlayFact> dropFacts = resumed.Execute("west", DeterministicRandom.Shared);
        Assert.Contains(dropFacts.OfType<TextFact>(), t => t.Text.Contains("flagstones vanish", StringComparison.Ordinal));
        Assert.Equal("lower", resumed.State.Area.Id);
        Assert.Equal((1, 0), (resumed.State.X, resumed.State.Y));
        Assert.Equal(26, resumed.State.Party[0].Tracks["hp"].Current);
        Assert.Equal(24, resumed.State.Party[1].Tracks["hp"].Current);
    }

    [Fact]
    public void AreaMeshAndSessionProjectionExposeRecessedPitsPlatesAndFloorItems()
    {
        using TempModules scratch = new();
        WriteFixture(
            scratch.Root,
            upperExtras: """
            "floor_items": [
              { "at": [1, 0], "item": "puz-rules:silver_key" }
            ],
            "triggers": [
              { "id": "plate_1", "at": [1, 0], "weight_triggered": true, "set": { "gate_open": "true" } }
            ],
            "cells": [
              { "at": [2, 0], "pit": { "to_area": "lower", "to_at": [1, 0], "damage": "2" } }
            ]
            """);

        string rulesPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "puz-rules"), scratch);
        string artPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "puz-art"), scratch);
        string campPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "puz-camp"), scratch);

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
            using (JsonDocument open = JsonDocument.Parse(JsonSerializer.Serialize(new { action = "open", campaign = bundle, seed = "77" })))
            {
                GameCommands.Run(session, engine, open.RootElement);
            }

            // AreaMesh.Build with pit cell emits recessed PitSlot geometry!
            AreaMap map = session.Runner!.PlayerMap(session.Runner.State.Area);
            UvRect whole = new(0, 0, 1, 1);
            AreaGeometry geo = AreaMesh.Build(
                map,
                new Dictionary<string, UvRect> { ["wall"] = whole, ["door"] = whole, ["floor"] = whole, ["ceiling"] = whole },
                pitCells: new HashSet<(int, int)> { (2, 0) });
            Assert.Contains(geo.Groups, g => g.Slot == AreaMesh.PitSlot && g.Count > 0);

            JsonObject projection = SessionProjection.Build(session);
            JsonArray floorItems = Assert.IsType<JsonArray>(projection["floorItems"]);
            Assert.Contains(floorItems, i => i!["itemId"]!.GetValue<string>() == "silver_key" && i["x"]!.GetValue<int>() == 1);

            JsonArray plates = Assert.IsType<JsonArray>(projection["plates"]);
            Assert.Contains(plates, p => p!["x"]!.GetValue<int>() == 1 && p["pressed"]!.GetValue<bool>());

            JsonArray pits = Assert.IsType<JsonArray>(projection["pits"]);
            Assert.Contains(pits, p => p!["x"]!.GetValue<int>() == 2 && p["toArea"]!.GetValue<string>() == "Sunken Catacombs");
        });
    }

    [Fact]
    public void FirstPersonTilemapAreaBuildsRecessedPitGeometry()
    {
        using TempModules scratch = new();
        WriteFixture(scratch.Root);
        string artDir = Path.Combine(scratch.Root, "puz-art");
        File.WriteAllBytes(Path.Combine(artDir, "tiles.png"), SolidPng(32, 16, 110, 105, 95));
        File.WriteAllText(Path.Combine(artDir, "assets.json"), """
            [
              {
                "type": "asset",
                "id": "walls",
                "media": "image",
                "file": "walls.png",
                "regions": {
                  "wall": [0, 0, 128, 128],
                  "door": [128, 0, 128, 128],
                  "floor": [256, 0, 128, 128],
                  "ceiling": [384, 0, 128, 128]
                }
              },
              { "type": "asset", "id": "mob_sprite", "media": "sheet", "file": "mob.png", "frame_size": [16, 16], "faces": "right", "height": 1 },
              { "type": "asset", "id": "tile_sheet", "media": "sheet", "file": "tiles.png", "frame_size": [16, 16], "faces": "right", "height": 1 }
            ]
            """);

        string campDir = Path.Combine(scratch.Root, "puz-camp");
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              {
                "type": "tileset",
                "id": "dungeon_tiles",
                "name": "Dungeon Tiles",
                "sheet": "puz-art:tile_sheet",
                "tiles": {
                  ".": { "name": "Stone Floor", "tile": 0, "passable": true },
                  "#": { "name": "Stone Wall", "tile": 1, "passable": false, "blocks_sight": true }
                }
              },
              {
                "type": "npc",
                "id": "h1",
                "character": {
                  "name": "Alden",
                  "creation": "puz-rules:standard",
                  "levels": [{ "class": "puz-rules:fighter", "gain": 30 }],
                  "experience": 0,
                  "attributes": { "might": 15 },
                  "tracks": { "hp": { "current": 30, "max": 30 } },
                  "balances": { "gold": 10 },
                  "equipment": [],
                  "pack": [],
                  "spells": [],
                  "conditions": []
                }
              },
              {
                "type": "campaign",
                "id": "probe",
                "name": "Tilemap Pit Probe",
                "start": { "area": "upper", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["h1"]
              },
              {
                "type": "area",
                "id": "upper",
                "name": "Upper Tilemap",
                "view": "first_person",
                "wall_set": "puz-art:walls",
                "tilemap": {
                  "tileset": "dungeon_tiles",
                  "layers": [
                    ["####", "#..#", "####"]
                  ]
                },
                "cells": [
                  { "at": [2, 1], "pit": { "to_area": "lower", "to_at": [1, 0] } }
                ],
                "entries": { "start": { "at": [1, 1], "facing": "east" } }
              },
              {
                "type": "area",
                "id": "lower",
                "name": "Lower Chamber",
                "wall_set": "puz-art:walls",
                "map": [
                  "+--+--+--+",
                  "|        |",
                  "+--+--+--+"
                ],
                "entries": { "drop_in": { "at": [1, 0], "facing": "east" } }
              }
            ]
            """);

        string rulesPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "puz-rules"), scratch);
        string artPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "puz-art"), scratch);
        string campPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "puz-camp"), scratch);

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ =>
            [
                ProductContentBundle.OpenContainer(engine.Content, rulesPak),
                ProductContentBundle.OpenContainer(engine.Content, artPak),
                ProductContentBundle.OpenContainer(engine.Content, campPak),
            ]);
            GameSession session = new(library);
            session.Refresh();
            string bundle = Assert.Single(session.Campaigns).Bundle;
            using (JsonDocument open = JsonDocument.Parse(JsonSerializer.Serialize(new { action = "open", campaign = bundle, seed = "77" })))
            {
                GameCommands.Run(session, engine, open.RootElement);
            }

            Definition upper = session.Runner!.State.Area;
            ResolvedTilemap tilemap = session.Set!.Rules!.AreaTilemaps[upper];
            Definition sheet = tilemap.Tileset.Sheet;
            AreaGeometry tileGeo = AreaMesh.Tilemap(
                tilemap,
                sheet,
                session.Set.Rules.ImageSizes[sheet],
                pitCells: new HashSet<(int, int)> { (2, 1) });

            // Tilemap mesh must emit recessed PitSlot geometry and leave pit interior open.
            Assert.Contains(tileGeo.Groups, g => g.Slot == AreaMesh.PitSlot && g.Count > 0);
            Assert.Contains(tileGeo.Positions, pos => pos.Y < -0.5f && pos.X > 2f && pos.X < 3f && pos.Z > 1f && pos.Z < 2f);

            // SceneView.Show renders the first-person tilemap area with active pit cleanly end-to-end.
            using SceneView scene = new(engine, library);
            scene.Show(session);
        });
    }

    [Fact]
    public void CrossAreaPressurePlatesEvaluateTargetAreaVariablesOnPitThrowAndDeparture()
    {
        using TempModules scratch = new();
        WriteFixture(
            scratch.Root,
            extraDefsJson: """
              { "type": "variable", "id": "enabled", "scope": "area", "value_type": "boolean", "initial": "false" },
              { "type": "variable", "id": "plate_hits", "scope": "area", "value_type": "number", "initial": "0" }
            """,
            upperExtras: """
            "triggers": [
              {
                "id": "upper_plate",
                "at": [0, 0],
                "weight_triggered": true,
                "text": "Upper plate sinks.",
                "on_release": {
                  "text": "Upper plate releases.",
                  "set": { "plate_hits": "area.var.plate_hits + 5" }
                }
              }
            ],
            "cells": [
              {
                "at": [1, 0],
                "pit": {
                  "to_area": "lower",
                  "to_at": [1, 0],
                  "when": "area.var.pit_open"
                }
              }
            ]
            """,
            lowerExtras: """
            "triggers": [
              {
                "id": "lower_plate",
                "at": [1, 0],
                "weight_triggered": true,
                "when": "area.var.enabled",
                "text": "Lower guarded plate sinks!",
                "set": { "plate_hits": "area.var.plate_hits + 1" }
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(Path.Combine(scratch.Root, "puz-camp"), [scratch.Root]);
        Assert.True(set.IsValid, string.Join('\n', set.Diagnostics.Select(d => d.ToString())));
        CampaignRunner runner = Start(set);

        Definition upper = set.Rules!.Find(DefinitionTypes.Area, "puz-camp:upper", out _)!;
        Definition lower = set.Rules.Find(DefinitionTypes.Area, "puz-camp:lower", out _)!;

        // Upper has enabled=false, plate_hits=10; Lower has enabled=true, plate_hits=1.
        runner.State.ValuesFor(upper)["enabled"] = Value.Of(false);
        runner.State.ValuesFor(upper)["plate_hits"] = Value.Of(10);
        runner.State.ValuesFor(lower)["enabled"] = Value.Of(true);
        runner.State.ValuesFor(lower)["plate_hits"] = Value.Of(1);

        // Throwing rock down the pit onto lower[1, 0] must evaluate lower's `area.var.enabled` (true) and `area.var.plate_hits` (1 -> 2)!
        IReadOnlyList<PlayFact> throwFacts = runner.Execute("throw 1 rock east", DeterministicRandom.Shared);
        Assert.Contains(throwFacts.OfType<TextFact>(), t => t.Text.Contains("Lower guarded plate sinks", StringComparison.Ordinal));
        Assert.True(runner.Puzzles.ActiveWeightedPlates(lower).Single().Pressed);
        Assert.Equal(2, runner.State.ValuesFor(lower)["plate_hits"].Number);
        Assert.Equal(10, runner.State.ValuesFor(upper)["plate_hits"].Number);

        // Stepping east into the pit drops the party into lower, releasing upper_plate[0, 0]:
        // upper_plate's on_release must read upper's `area.var.plate_hits` (10 -> 15), NOT lower's (2)!
        IReadOnlyList<PlayFact> dropFacts = runner.Execute("east", DeterministicRandom.Shared);
        Assert.Contains(dropFacts.OfType<TextFact>(), t => t.Text.Contains("Upper plate releases", StringComparison.Ordinal));
        Assert.Equal("lower", runner.State.Area.Id);
        Assert.False(runner.Puzzles.ActiveWeightedPlates(upper).Single().Pressed);
        Assert.Equal(15, runner.State.ValuesFor(upper)["plate_hits"].Number);
        Assert.Equal(2, runner.State.ValuesFor(lower)["plate_hits"].Number);
    }

    [Fact]
    public void ThrownAttacksEnforceDefeatedReadinessPhasedCooldownAndTurnBasedHostileResponse()
    {
        // 1. Turn-based mode: defeated member cannot throw; living member's throw triggers hostile turn response.
        using TempModules turnScratch = new();
        WriteFixture(
            turnScratch.Root,
            upperExtras: """
            "actors": [
              { "id": "slime_1", "name": "Sewer Slime", "at": [1, 0], "sprite": "puz-art:mob_sprite", "movement": "still", "monster": "puz-rules:slime", "aggro_range": 4 }
            ]
            """);
        ModuleSet turnSet = ModuleLoader.Load(Path.Combine(turnScratch.Root, "puz-camp"), [turnScratch.Root]);
        Assert.True(turnSet.IsValid, string.Join('\n', turnSet.Diagnostics.Select(d => d.ToString())));
        CampaignRunner turnRunner = Start(turnSet);

        // Defeated member 1 (0 HP) while member 2 is alive -> throw 1 dagger is refused and item stays in pack!
        turnRunner.State.Party[0].Tracks["hp"].Current = 0;
        RefusedFact defeatedRefusal = Assert.Single(turnRunner.Execute("throw 1 dagger east", DeterministicRandom.Shared).OfType<RefusedFact>());
        Assert.Contains("unable to act", defeatedRefusal.Reason, StringComparison.Ordinal);
        Assert.Equal(10, turnRunner.VisibleHostiles().Single().LeadHp);
        Assert.Contains(turnRunner.State.CarriedItems, i => i.Id == "dagger");

        // Restore member 1 -> throw 1 dagger strikes adjacent slime (10 -> 6 HP) AND slime retaliates for 2 dmg (58 -> 56)!
        turnRunner.State.Party[0].Tracks["hp"].Current = 30;
        Assert.DoesNotContain(turnRunner.Execute("throw 1 dagger east", DeterministicRandom.Shared), f => f is RefusedFact);
        Assert.Equal(6, turnRunner.VisibleHostiles().Single().LeadHp);
        decimal partyHpAfter = (turnRunner.State.Party[0].Tracks["hp"].Current ?? 0) + (turnRunner.State.Party[1].Tracks["hp"].Current ?? 0);
        Assert.Equal(56, partyHpAfter);

        // 2. Phased mode: throwing sets cooldown and recovering member cannot throw again until recovered.
        using TempModules phasedScratch = new();
        WriteFixture(
            phasedScratch.Root,
            campaignExtras: """ "clock": { "mode": "real_time", "tick_ms": 500, "party_cooldown_ticks": 2, "hostile_cooldown_ticks": 4 } """,
            upperExtras: """
            "actors": [
              { "id": "slime_1", "name": "Sewer Slime", "at": [2, 0], "sprite": "puz-art:mob_sprite", "movement": "still", "monster": "puz-rules:slime", "aggro_range": 4 }
            ]
            """);
        ModuleSet phasedSet = ModuleLoader.Load(Path.Combine(phasedScratch.Root, "puz-camp"), [phasedScratch.Root]);
        Assert.True(phasedSet.IsValid, string.Join('\n', phasedSet.Diagnostics.Select(d => d.ToString())));
        CampaignRunner phasedRunner = Start(phasedSet);

        Assert.DoesNotContain(phasedRunner.Execute("throw 1 dagger east", DeterministicRandom.Shared), f => f is RefusedFact);
        Assert.Equal(6, phasedRunner.VisibleHostiles().Single().LeadHp);
        Assert.Equal(2, phasedRunner.State.CooldownOf(phasedRunner.State.Party[0]));

        RefusedFact cdRefusal = Assert.Single(phasedRunner.Execute("throw 1 rock east", DeterministicRandom.Shared).OfType<RefusedFact>());
        Assert.Contains("recovering (2 ticks left)", cdRefusal.Reason, StringComparison.Ordinal);
        Assert.Contains(phasedRunner.State.CarriedItems, i => i.Id == "rock");
    }
}
