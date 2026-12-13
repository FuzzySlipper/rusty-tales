using System.Text;
using RustyTales.Cli;
using RustyTales.Core.Authoring;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>
/// Per-cell <c>area.cells[].passable_when</c> overrides so multiple doors can share one
/// tileset glyph with independent open/closed state, LOS, saves, and graph reachability (#11661).
/// </summary>
public sealed class PerCellPassableWhenTests
{
    [Fact]
    public void SharedDoorGlyph_EvaluatesPerCellPassableWhenIndependently_AndPersistsAcrossSave()
    {
        using TempModules scratch = new();
        string campDir = WriteSharedDoorFixture(scratch);
        ModuleSet set = LoadValid(campDir, scratch.Root);
        CampaignRunner runner = Start(set);

        // Initially at [1, 1] facing east toward Door A [2, 1]: Door A blocks movement and LOS into [3, 1].
        Assert.False(runner.Lighting.IsCellVisible(3, 1));
        IReadOnlyList<PlayFact> blockedA = runner.Execute("east", DeterministicRandom.Shared);
        Assert.Contains(blockedA.OfType<RefusedFact>(), f => f.Reason == "the Oak Door blocks the way east.");
        Assert.Equal((1, 1), (runner.State.X, runner.State.Y));

        // Interact east opens Door A only; Door A clears LOS into [3, 1] and becomes passable.
        IReadOnlyList<PlayFact> openA = runner.Execute("interact east", DeterministicRandom.Shared);
        Assert.Contains(openA.OfType<TextFact>(), f => f.Text == "Door A swings open.");
        Assert.True(runner.Lighting.IsCellVisible(3, 1));

        // Walk east through Door A -> [2, 1] -> [3, 1] (Room A indoor event) and open chest at [4, 1].
        IReadOnlyList<PlayFact> stepDoorA = runner.Execute("east", DeterministicRandom.Shared);
        Assert.DoesNotContain(stepDoorA, f => f is RefusedFact);
        Assert.Equal((2, 1), (runner.State.X, runner.State.Y));

        IReadOnlyList<PlayFact> stepRoomA = runner.Execute("east", DeterministicRandom.Shared);
        Assert.Contains(stepRoomA.OfType<TextFact>(), f => f.Text == "You step inside Room A.");
        Assert.Equal((3, 1), (runner.State.X, runner.State.Y));

        IReadOnlyList<PlayFact> openChestA = runner.Execute("interact east", DeterministicRandom.Shared);
        Assert.Contains(openChestA.OfType<TextFact>(), f => f.Text == "You open the oak chest inside Room A.");

        // Return to corridor and walk south to [1, 3] facing east toward Door B [2, 3].
        runner.Execute("west", DeterministicRandom.Shared); // [2, 1]
        runner.Execute("west", DeterministicRandom.Shared); // [1, 1]
        runner.Execute("south", DeterministicRandom.Shared); // [1, 2]
        runner.Execute("south", DeterministicRandom.Shared); // [1, 3]

        // Door B shares the same 'D' glyph as Door A, yet stays closed and blocks both LOS and movement!
        Assert.False(runner.Lighting.IsCellVisible(3, 3));
        IReadOnlyList<PlayFact> blockedB = runner.Execute("east", DeterministicRandom.Shared);
        Assert.Contains(blockedB.OfType<RefusedFact>(), f => f.Reason == "the Oak Door blocks the way east.");
        Assert.Equal((1, 3), (runner.State.X, runner.State.Y));

        // Save and restore with Door A open and Door B still closed.
        string saved = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> saveProblems = [];
        CampaignState restoredState = SaveFile.Read(Encoding.UTF8.GetBytes(saved), "shared-doors.json", set, saveProblems)!;
        Assert.Empty(saveProblems);
        CampaignRunner restored = new(set.Rules!, restoredState);

        // After restore: Door B still refuses movement; Door A is still open and passable.
        IReadOnlyList<PlayFact> stillBlockedB = restored.Execute("east", DeterministicRandom.Shared);
        Assert.Contains(stillBlockedB.OfType<RefusedFact>(), f => f.Reason == "the Oak Door blocks the way east.");
        AreaMap restoredMap = restored.Grid.Map(restored.State.Area);
        Assert.Equal(Edge.Door, restoredMap.EdgeOf(1, 1, Facing.East));
        Assert.Equal(Edge.Wall, restoredMap.EdgeOf(1, 3, Facing.East));

        // Interacting east at [1, 3] opens Door B and lets the party walk into Room B.
        IReadOnlyList<PlayFact> openB = restored.Execute("interact east", DeterministicRandom.Shared);
        Assert.Contains(openB.OfType<TextFact>(), f => f.Text == "Door B swings open.");
        Assert.True(restored.Lighting.IsCellVisible(3, 3));

        IReadOnlyList<PlayFact> stepDoorB = restored.Execute("east", DeterministicRandom.Shared);
        Assert.DoesNotContain(stepDoorB, f => f is RefusedFact);
        Assert.Equal((2, 3), (restored.State.X, restored.State.Y));

        IReadOnlyList<PlayFact> stepRoomB = restored.Execute("east", DeterministicRandom.Shared);
        Assert.Contains(stepRoomB.OfType<TextFact>(), f => f.Text == "You step inside Room B.");
        Assert.Equal((3, 3), (restored.State.X, restored.State.Y));
    }

    [Fact]
    public void ModuleGraph_FollowsSharedDoorGlyphViaCellPassableWhen_AndReportsInteriorsReachable()
    {
        using TempModules scratch = new();
        string campDir = WriteSharedDoorFixture(scratch);
        ModuleSet set = LoadValid(campDir, scratch.Root);
        RuleSet rules = set.Rules!;
        Definition area = rules.OfType(DefinitionTypes.Area).Single();

        // Synthesized AreaMap treats both shared-glyph doors as Edge.Door so BFS enters both rooms.
        AreaMap map = AutoTiler.MapOf(rules, area);
        Assert.Equal(Edge.Door, map.EdgeOf(1, 1, Facing.East));
        Assert.Equal(Edge.Door, map.EdgeOf(2, 1, Facing.East));
        Assert.Equal(Edge.Door, map.EdgeOf(1, 3, Facing.East));
        Assert.Equal(Edge.Door, map.EdgeOf(2, 3, Facing.East));

        ModuleGraph graph = ModuleGraphBuilder.Build(set);
        GraphArea graphArea = graph.Areas.Single();

        // Both doors and both rooms behind them are reachable.
        Assert.Equal("open", graphArea.Cells.Single(c => c.X == 2 && c.Y == 1).Reachability);
        Assert.Equal("open", graphArea.Cells.Single(c => c.X == 3 && c.Y == 1).Reachability);
        Assert.Equal("open", graphArea.Cells.Single(c => c.X == 2 && c.Y == 3).Reachability);
        Assert.Equal("open", graphArea.Cells.Single(c => c.X == 3 && c.Y == 3).Reachability);

        // No unreachable_cell_event warnings for Door A, Door B, Room A, Room B, or the impassable Room A chest.
        List<GraphIssue> unreachableCellIssues = graph.Issues
            .Where(i => i.Code == "unreachable_cell_event")
            .ToList();
        Assert.DoesNotContain(unreachableCellIssues, i => i.EventId == "shared-door-camp:open_door_a");
        Assert.DoesNotContain(unreachableCellIssues, i => i.EventId == "shared-door-camp:open_door_b");
        Assert.DoesNotContain(unreachableCellIssues, i => i.EventId == "shared-door-camp:room_a_evt");
        Assert.DoesNotContain(unreachableCellIssues, i => i.EventId == "shared-door-camp:room_b_evt");
        Assert.DoesNotContain(unreachableCellIssues, i => i.EventId == "shared-door-camp:chest_a_evt");

        // All five reachable events (including the adjacent-interact chest) are marked reachable in the graph.
        Assert.True(graph.Events.Single(e => e.Id == "shared-door-camp:room_a_evt").Reachable);
        Assert.True(graph.Events.Single(e => e.Id == "shared-door-camp:room_b_evt").Reachable);
        Assert.True(graph.Events.Single(e => e.Id == "shared-door-camp:chest_a_evt").Reachable);

        // The genuinely walled-off vault event is still caught as unreachable!
        Assert.Contains(unreachableCellIssues, i => i.EventId == "shared-door-camp:sealed_vault_evt");
    }

    [Fact]
    public void CellPassableWhen_OverridesTileLevelPassableWhen_AndRejectsNonBooleanExpression()
    {
        using TempModules scratch = new();
        WriteBaseRulesAndArt(scratch);
        string campDir = scratch.Manifest("override-camp", $$"""
        {
          "format": 1,
          "id": "override-camp",
          "kind": "campaign",
          "version": "0.1.0",
          "title": "Override Camp",
          "requires": [{{TempModules.Require("door-rules", "*")}}, {{TempModules.Require("door-art", "*")}}],
          "provenance": "Test fixture."
        }
        """);
        scratch.Write("override-camp/defs.json", """
        [
          { "type": "variable", "id": "global_gate", "value_type": "boolean", "initial": "false" },
          { "type": "variable", "id": "cell_override", "value_type": "boolean", "initial": "true" },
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
            "id": "gate_tiles",
            "name": "Gate Tiles",
            "sheet": "door-art:sheet",
            "tiles": {
              ".": { "name": "Floor", "tile": 0, "passable": true },
              "#": { "name": "Wall", "tile": 1, "passable": false },
              "G": { "name": "Iron Gate", "tile": 2, "passable": false, "door": true, "passable_when": "campaign.var.global_gate" }
            }
          },
          {
            "type": "area",
            "id": "hall",
            "name": "Gate Hall",
            "view": "overhead",
            "tilemap": {
              "tileset": "gate_tiles",
              "layers": [
                [
                  "#####",
                  "#.G.#",
                  "#.G.#",
                  "#####"
                ]
              ]
            },
            "cells": [
              { "at": [2, 1], "passable_when": "campaign.var.cell_override" }
            ],
            "entries": { "start": { "at": [1, 1], "facing": "east" } }
          },
          {
            "type": "campaign",
            "id": "main",
            "name": "Override Camp",
            "start": { "area": "hall", "entry": "start" },
            "party": { "min": 1, "max": 1 },
            "starting_party": ["ari"]
          }
        ]
        """);

        ModuleSet set = LoadValid(campDir, scratch.Root);
        CampaignRunner runner = Start(set);
        Definition area = runner.State.Area;

        // global_gate == false, cell_override == true -> [2,1] is passable (cell wins), [2,2] is blocked (tile-level).
        AreaMap mapBefore = runner.Grid.Map(area);
        Assert.Equal(Edge.Door, mapBefore.EdgeOf(1, 1, Facing.East));
        Assert.Equal(Edge.Wall, mapBefore.EdgeOf(1, 2, Facing.East));

        // Flip both: global_gate == true, cell_override == false -> [2,1] is blocked (cell wins), [2,2] is passable (tile-level).
        runner.State.Variables["global_gate"] = RustyTales.Kernel.Expressions.Value.Of(true);
        runner.State.Variables["cell_override"] = RustyTales.Kernel.Expressions.Value.Of(false);
        AreaMap mapAfter = runner.Grid.Map(area);
        Assert.Equal(Edge.Wall, mapAfter.EdgeOf(1, 1, Facing.East));
        Assert.Equal(Edge.Door, mapAfter.EdgeOf(1, 2, Facing.East));

        // Non-boolean cell.passable_when fails validation with an error at $.cells[0].passable_when.
        string badDir = scratch.Manifest("bad-passable-camp", $$"""
        {
          "format": 1,
          "id": "bad-passable-camp",
          "kind": "campaign",
          "version": "0.1.0",
          "title": "Bad Passable Camp",
          "requires": [{{TempModules.Require("door-rules", "*")}}, {{TempModules.Require("door-art", "*")}}],
          "provenance": "Test fixture."
        }
        """);
        scratch.Write("bad-passable-camp/defs.json", """
        [
          {
            "type": "tileset",
            "id": "gate_tiles",
            "name": "Gate Tiles",
            "sheet": "door-art:sheet",
            "tiles": {
              ".": { "name": "Floor", "tile": 0, "passable": true },
              "D": { "name": "Door", "tile": 2, "passable": false, "door": true }
            }
          },
          {
            "type": "area",
            "id": "hall",
            "name": "Hall",
            "view": "overhead",
            "tilemap": {
              "tileset": "gate_tiles",
              "layers": [["..D.."]]
            },
            "cells": [
              { "at": [2, 0], "passable_when": "1 + 2" }
            ],
            "entries": { "start": { "at": [0, 0], "facing": "east" } }
          }
        ]
        """);

        ModuleSet badSet = ModuleLoader.Load(badDir, [scratch.Root]);
        Assert.False(badSet.IsValid);
        Assert.Contains(badSet.Diagnostics, d => d.Rule == "expression.type" && d.JsonPath is not null && d.JsonPath.EndsWith(".cells[0].passable_when", StringComparison.Ordinal));

        // `tales schema area` documents passable_when on cells.
        using StringWriter schemaOut = new();
        Assert.Equal(TalesCli.Ok, TalesCli.Run(["schema", "area"], schemaOut, scratch.Root));
        Assert.Contains("passable_when", schemaOut.ToString(), StringComparison.Ordinal);
    }

    private static ModuleSet LoadValid(string campDir, string root)
    {
        ModuleSet set = ModuleLoader.Load(campDir, [root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        return set;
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

    private static void WriteBaseRulesAndArt(TempModules scratch)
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
    }

    private static string WriteSharedDoorFixture(TempModules scratch)
    {
        WriteBaseRulesAndArt(scratch);
        string campDir = scratch.Manifest("shared-door-camp", $$"""
        {
          "format": 1,
          "id": "shared-door-camp",
          "kind": "campaign",
          "version": "0.1.0",
          "title": "Shared Door Camp",
          "requires": [{{TempModules.Require("door-rules", "*")}}, {{TempModules.Require("door-art", "*")}}],
          "provenance": "Test fixture."
        }
        """);
        scratch.Write("shared-door-camp/defs.json", """
        [
          { "type": "variable", "id": "door_a", "value_type": "boolean", "initial": "false" },
          { "type": "variable", "id": "door_b", "value_type": "boolean", "initial": "false" },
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
            "id": "keep_tiles",
            "name": "Keep Tiles",
            "sheet": "door-art:sheet",
            "tiles": {
              ".": { "name": "Flagstone", "tile": 0, "passable": true },
              "#": { "name": "Stone Wall", "tile": 1, "passable": false, "blocks_sight": true },
              "D": { "name": "Oak Door", "tile": 2, "passable": false, "door": true, "blocks_sight": true },
              "C": { "name": "Oak Chest", "tile": 3, "passable": false }
            }
          },
          { "type": "event", "id": "open_door_a", "kind": "set", "variable": "door_a", "value": "true", "next": "open_door_a_text" },
          { "type": "event", "id": "open_door_a_text", "kind": "text", "text": "Door A swings open." },
          { "type": "event", "id": "open_door_b", "kind": "set", "variable": "door_b", "value": "true", "next": "open_door_b_text" },
          { "type": "event", "id": "open_door_b_text", "kind": "text", "text": "Door B swings open." },
          { "type": "event", "id": "room_a_evt", "kind": "text", "text": "You step inside Room A." },
          { "type": "event", "id": "room_b_evt", "kind": "text", "text": "You step inside Room B." },
          { "type": "event", "id": "chest_a_evt", "kind": "text", "text": "You open the oak chest inside Room A." },
          { "type": "event", "id": "sealed_vault_evt", "kind": "text", "text": "Unreachable vault." },
          {
            "type": "area",
            "id": "keep",
            "name": "Twin-Door Keep",
            "view": "overhead",
            "lighting": { "los": true },
            "tilemap": {
              "tileset": "keep_tiles",
              "layers": [
                [
                  "########",
                  "#.D.C#.#",
                  "#.##.#.#",
                  "#.D..###",
                  "########"
                ]
              ]
            },
            "cells": [
              {
                "at": [2, 1],
                "interact": true,
                "passable_when": "campaign.var.door_a",
                "event": "open_door_a",
                "label": "Oak Door A",
                "when": "not campaign.var.door_a"
              },
              {
                "at": [3, 1],
                "event": "room_a_evt",
                "once": true
              },
              {
                "at": [4, 1],
                "interact": true,
                "facing": "east",
                "event": "chest_a_evt",
                "label": "Oak Chest",
                "once": true
              },
              {
                "at": [2, 3],
                "interact": true,
                "passable_when": "campaign.var.door_b",
                "event": "open_door_b",
                "label": "Oak Door B",
                "when": "not campaign.var.door_b"
              },
              {
                "at": [3, 3],
                "event": "room_b_evt",
                "once": true
              },
              {
                "at": [6, 1],
                "event": "sealed_vault_evt",
                "once": true
              }
            ],
            "entries": { "start": { "at": [1, 1], "facing": "east" } }
          },
          {
            "type": "campaign",
            "id": "main",
            "name": "Shared Door Camp",
            "start": { "area": "keep", "entry": "start" },
            "party": { "min": 1, "max": 1 },
            "starting_party": ["ari"]
          }
        ]
        """);

        return campDir;
    }
}
