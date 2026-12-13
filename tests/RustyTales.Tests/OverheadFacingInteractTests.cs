using RustyTales.Cli;
using RustyTales.Core.Modules;

namespace RustyTales.Tests;

/// <summary>
/// Overhead cell and trigger interactions targeting the adjacent facing cell when
/// <c>interact &lt;direction&gt;</c> is given and the current cell has no match (#11652).
/// </summary>
public sealed class OverheadFacingInteractTests
{
    [Fact]
    public void OverheadClosedDoorChestAndTriggerInteractFromAdjacentCellAndPassThrough()
    {
        using TempModules scratch = new();
        string campDir = WriteOverheadDoorFixture(scratch);

        using (StringWriter valOut = new())
        {
            Assert.True(TalesCli.Run(["module", "validate", campDir, "--modules", scratch.Root], valOut, scratch.Root) == TalesCli.Ok, valOut.ToString());
        }

        string script = Path.Combine(scratch.Root, "doors.script");
        File.WriteAllLines(script,
        [
            "look",
            "east",
            "interact",
            "interact north",
            "interact west",
            "interact east",
            "east",
            "interact south",
            "west",
            "south",
            "interact east",
            "south",
            "interact east",
            "look",
        ]);

        string transcript = CliTranscript.Run(scratch.Root, ["play", "--campaign", "door-camp", "--modules", ".", "--seed", "1", "--script", "doors.script"]);

        Assert.Contains("Here: Oak Door (east)", transcript, StringComparison.Ordinal);
        Assert.Contains("The oak door swings open.", transcript, StringComparison.Ordinal);
        Assert.Contains("The party moves to [2, 0], facing east.", transcript, StringComparison.Ordinal);
        Assert.Contains("there is nothing to interact with facing south.", transcript, StringComparison.Ordinal);
        Assert.Contains("You lift the chest lid from the west side.", transcript, StringComparison.Ordinal);
        Assert.Contains("The iron lever clicks into place.", transcript, StringComparison.Ordinal);

        Golden.Verify("overhead-facing-interact.txt", transcript);
    }

    [Fact]
    public void CurrentCellInteractionTakesPrecedenceOverAdjacentCellAndFirstPersonWallBlocksReach()
    {
        using TempModules scratch = new();
        scratch.Module("fp-rules", "ruleset");
        scratch.Write("fp-rules/defs.json", """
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
        scratch.Module("fp-art", "assets");
        string campDir = scratch.Manifest("fp-camp", $$"""
        {
          "format": 1,
          "id": "fp-camp",
          "kind": "campaign",
          "version": "0.1.0",
          "title": "Precedence Camp",
          "requires": [{{TempModules.Require("fp-rules", "*")}}, {{TempModules.Require("fp-art", "*")}}],
          "provenance": "Test fixture."
        }
        """);
        scratch.Write("fp-camp/defs.json", """
        [
          {
            "type": "npc",
            "id": "ari",
            "character": {
              "name": "Ari",
              "creation": "fp-rules:c",
              "levels": [{ "class": "fp-rules:scout", "gain": 10 }],
              "experience": 0,
              "attributes": { "str": 10 },
              "tracks": { "hp": { "current": 10, "max": 10 } },
              "balances": {},
              "equipment": [],
              "conditions": []
            }
          },
          { "type": "event", "id": "here_evt", "kind": "text", "text": "Current cell plaque." },
          { "type": "event", "id": "other_evt", "kind": "text", "text": "Behind wall switch." },
          {
            "type": "area",
            "id": "hall",
            "name": "Split Hall",
            "map": [
              "+--+--+",
              "|  |  |",
              "+--+--+"
            ],
            "cells": [
              { "at": [0, 0], "interact": true, "facing": "east", "event": "here_evt", "label": "Plaque", "once": true },
              { "at": [1, 0], "interact": true, "event": "other_evt", "label": "Switch" }
            ],
            "entries": { "in": { "at": [0, 0], "facing": "east" } }
          },
          {
            "type": "campaign",
            "id": "main",
            "name": "Precedence Camp",
            "start": { "area": "hall", "entry": "in" },
            "party": { "min": 1, "max": 1 },
            "starting_party": ["ari"]
          }
        ]
        """);

        string script = Path.Combine(scratch.Root, "prec.script");
        // First interact east hits current cell plaque (once: true); second interact east must NOT reach through solid wall to [1,0].
        File.WriteAllLines(script, ["interact east", "interact east"]);
        string output = CliTranscript.Run(scratch.Root, ["play", "--campaign", campDir, "--modules", scratch.Root, "--seed", "1", "--script", script]);

        Assert.Contains("Current cell plaque.", output, StringComparison.Ordinal);
        Assert.DoesNotContain("Behind wall switch.", output, StringComparison.Ordinal);
        Assert.Contains("there is nothing to interact with facing east.", output, StringComparison.Ordinal);
    }

    private static string WriteOverheadDoorFixture(TempModules scratch)
    {
        scratch.Module("door-rules", "ruleset");
        scratch.Write("door-rules/defs.json", """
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

        string artDir = scratch.Module("door-art", "assets");
        File.Copy(AssetTests.Image("rgba-32x96.png"), Path.Combine(artDir, "tiles.png"), overwrite: true);
        scratch.Write("door-art/assets.json", """
        [
          {
            "type": "asset",
            "id": "sheet",
            "media": "sheet",
            "file": "tiles.png",
            "frame_size": [8, 8],
            "faces": "right",
            "height": 1
          }
        ]
        """);

        string campDir = scratch.Manifest("door-camp", $$"""
        {
          "format": 1,
          "id": "door-camp",
          "kind": "campaign",
          "version": "0.1.0",
          "title": "Overhead Door Camp",
          "requires": [{{TempModules.Require("door-rules", "*")}}, {{TempModules.Require("door-art", "*")}}],
          "provenance": "Test fixture."
        }
        """);
        scratch.Write("door-camp/defs.json", """
        [
          { "type": "variable", "id": "door_open", "value_type": "boolean", "initial": "false" },
          { "type": "variable", "id": "chest_opened", "value_type": "boolean", "initial": "false" },
          {
            "type": "npc",
            "id": "ari",
            "character": {
              "name": "Ari",
              "creation": "door-rules:c",
              "levels": [{ "class": "door-rules:scout", "gain": 10 }],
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
            "id": "manor_tiles",
            "name": "Manor Tiles",
            "sheet": "door-art:sheet",
            "tiles": {
              ".": { "name": "Flagstone", "tile": 0, "passable": true },
              "#": { "name": "Stone Wall", "tile": 1, "passable": false, "blocks_sight": true },
              "D": {
                "name": "Oak Door",
                "tile": 2,
                "passable": false,
                "blocks_sight": true,
                "passable_when": "campaign.var.door_open == true"
              },
              "C": { "name": "Locked Chest", "tile": 3, "passable": false },
              "T": { "name": "Wall Lever", "tile": 3, "passable": false }
            }
          },
          { "type": "event", "id": "open_door", "kind": "set", "variable": "door_open", "value": "true", "next": "open_door_text" },
          { "type": "event", "id": "open_door_text", "kind": "text", "text": "The oak door swings open." },
          { "type": "event", "id": "open_chest", "kind": "set", "variable": "chest_opened", "value": "true", "next": "open_chest_text" },
          { "type": "event", "id": "open_chest_text", "kind": "text", "text": "You lift the chest lid from the west side." },
          { "type": "event", "id": "pull_lever", "kind": "text", "text": "The iron lever clicks into place." },
          {
            "type": "area",
            "id": "manor",
            "name": "Manor Wing",
            "view": "overhead",
            "tilemap": {
              "tileset": "manor_tiles",
              "layers": [
                [
                  "#.D.#",
                  "#.C.#",
                  "#.T.#"
                ]
              ]
            },
            "cells": [
              {
                "at": [2, 0],
                "interact": true,
                "event": "open_door",
                "label": "Oak Door",
                "when": "not campaign.var.door_open"
              },
              {
                "at": [2, 1],
                "interact": true,
                "facing": "east",
                "event": "open_chest",
                "label": "Chest",
                "once": true
              }
            ],
            "triggers": [
              {
                "at": [2, 2],
                "interact": true,
                "label": "Iron Lever",
                "event": "pull_lever",
                "once": true
              }
            ],
            "entries": { "start": { "at": [1, 0], "facing": "east" } }
          },
          {
            "type": "campaign",
            "id": "main",
            "name": "Overhead Door Camp",
            "start": { "area": "manor", "entry": "start" },
            "party": { "min": 1, "max": 1 },
            "starting_party": ["ari"]
          }
        ]
        """);

        return campDir;
    }
}
