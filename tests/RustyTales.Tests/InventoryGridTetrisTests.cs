using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

public sealed class InventoryGridTetrisTests
{
    [Fact]
    public void MultiSlotItems_AutoPackMoveSwapAndRejectEdgeOverflow()
    {
        using TempModules scratch = new();
        string campDir = WriteTetrisFixture(scratch);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        PackRules packRules = PackRules.Of(campaign);
        Assert.Equal(10, packRules.Columns);
        Assert.Equal(60, packRules.Spaces);
        Assert.False(packRules.ShowCoords);
        Assert.True(packRules.FillPanel);

        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 21);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        Definition armor = rules.OfType(DefinitionTypes.Item).Single(i => i.Id == "plate_armor");
        Definition shield = rules.OfType(DefinitionTypes.Item).Single(i => i.Id == "kite_shield");
        Definition ring = rules.OfType(DefinitionTypes.Item).Single(i => i.Id == "gold_ring");

        Assert.Equal((2, 3), PackRules.ItemSize(armor));
        Assert.Equal((2, 2), PackRules.ItemSize(shield));
        Assert.Equal((1, 1), PackRules.ItemSize(ring));

        // Auto-pack: armor (2x3) at A1 (0), shield (2x2) at C1 (2), ring (1x1) at E1 (4).
        packRules.Stow(state, armor);
        packRules.Stow(state, shield);
        packRules.Stow(state, ring);

        Assert.Equal(armor, state.Inventory[0]);
        Assert.Equal(shield, state.Inventory[2]);
        Assert.Equal(ring, state.Inventory[4]);
        Assert.Equal(2 * 3 + 2 * 2 + 1, state.Inventory.OccupiedCellCount());

        // Moving 2x3 armor to J1 (last column) refuses cleanly because it extends past column J.
        var overflowFacts = runner.Execute("move pack/A1 pack/J1", DeterministicRandom.Shared);
        Assert.Contains(overflowFacts, f => f is RefusedFact && f.Describe().Contains("extends past column J"));

        // Referencing a covered non-anchor cell (B2) resolves the armor anchor at A1 and moves it to G1 (col 6).
        var moveFacts = runner.Execute("move pack/B2 pack/G1", DeterministicRandom.Shared);
        Assert.DoesNotContain(moveFacts, f => f is RefusedFact);
        Assert.Null(state.Inventory[0]);
        Assert.Equal(armor, state.Inventory[6]);

        // Moving 2x3 armor onto a region overlapping BOTH shield (C1..D2) and ring (E1) refuses cleanly.
        var multiOverlap = runner.Execute("move pack/G1 pack/D1", DeterministicRandom.Shared);
        Assert.Contains(multiOverlap, f => f is RefusedFact && f.Describe().Contains("overlaps more than one item"));

        // Clean 1-for-1 swap between shield (2x2 at C1) and armor (2x3 at G1) -> both fit at each other's origins!
        var swapFacts = runner.Execute("move pack/C1 pack/G1", DeterministicRandom.Shared);
        Assert.DoesNotContain(swapFacts, f => f is RefusedFact);
        Assert.Equal(shield, state.Inventory[6]);
        Assert.Equal(armor, state.Inventory[2]);
    }

    [Fact]
    public void SessionProjection_ExposesPackGridOptionsAndItemFootprints()
    {
        using TempModules scratch = new();
        WriteTetrisFixture(scratch);
        List<string> packs = new[] { "rules", "tetris-art", "tetris-camp" }
            .Select(dir => EngineContentTests.Pack(Path.Combine(scratch.Root, dir), scratch))
            .ToList();

        using EngineTestHost host = EngineTestHost.Create();
        host.Call(engine =>
        {
            ModuleLibrary library = new(_ => packs.Select(path => ProductContentBundle.OpenContainer(engine.Content, path)).ToList());
            GameSession session = new(library);
            session.Refresh();
            string bundle = Assert.Single(session.Campaigns).Bundle;
            using (JsonDocument open = JsonDocument.Parse(JsonSerializer.Serialize(new { action = "open", campaign = bundle, seed = "22" })))
            {
                GameCommands.Run(session, engine, open.RootElement);
            }

            Definition armor = session.Rules!.OfType(DefinitionTypes.Item).Single(i => i.Id == "plate_armor");
            session.Runner!.Packs.Stow(session.Runner.State, armor);

            JsonObject proj = SessionProjection.Build(session);
            JsonObject packsObj = Assert.IsType<JsonObject>(proj["packs"]);
            Assert.Equal(10, (int)packsObj["columns"]!);
            Assert.False((bool)packsObj["showCoords"]!);
            Assert.True((bool)packsObj["fillPanel"]!);
            Assert.Equal(6, (int)packsObj["occupied"]!);

            JsonArray cells = Assert.IsType<JsonArray>(packsObj["cells"]);
            JsonObject firstItem = Assert.IsType<JsonObject>(cells[0]);
            Assert.Equal(2, (int)firstItem["width"]!);
            Assert.Equal(3, (int)firstItem["height"]!);
        });
    }

    [Fact]
    public void ItemSize_InvalidDimensionsFailValidation()
    {
        using TempModules scratch = new();
        string campDir = WriteTetrisFixture(scratch, invalidSize: true);
        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.False(set.IsValid);
        Assert.Contains(set.Diagnostics, d => d.Rule == "item.size");
    }

    private static string WriteTetrisFixture(TempModules scratch, bool invalidSize = false)
    {
        Rules.WriteSmallRuleset(scratch);
        scratch.Write("rules/creation.json", """{ "type": "character-creation", "id": "c", "name": "C", "attributes": ["str"], "attribute_roll": "10", "assignment": "in-order" }""");
        scratch.Write("rules/tetris_items.json", $$"""
            [
              {
                "type": "item",
                "id": "plate_armor",
                "name": "Plate Armor",
                "kind": "armour",
                "cost": 100,
                "currency": "gold",
                "weight": 20,
                "size": {{(invalidSize ? "[0, 3]" : "[2, 3]")}}
              },
              {
                "type": "item",
                "id": "kite_shield",
                "name": "Kite Shield",
                "kind": "armour",
                "cost": 40,
                "currency": "gold",
                "weight": 8,
                "size": [2, 2]
              },
              {
                "type": "item",
                "id": "gold_ring",
                "name": "Gold Ring",
                "kind": "trinket",
                "cost": 25,
                "currency": "gold",
                "weight": 0.1
              }
            ]
            """);

        scratch.Module("tetris-art", "assets");
        string camp = scratch.Module("tetris-camp", "campaign");
        scratch.Write("tetris-camp/module.json", """
            {
              "format": 1,
              "id": "tetris-camp",
              "kind": "campaign",
              "version": "1.0.0",
              "title": "Tetris Pack Test",
              "requires": [
                { "id": "rules", "version": ">=0.1.0" },
                { "id": "tetris-art", "version": ">=0.1.0" }
              ],
              "provenance": "Test fixture."
            }
            """);
        scratch.Write("tetris-camp/world.json", """
            [
              {
                "type": "npc",
                "id": "hero",
                "character": {
                  "name": "Hero",
                  "creation": "rules:c",
                  "levels": [{ "class": "rules:warrior", "gain": 10 }],
                  "experience": 0,
                  "attributes": { "str": 12 },
                  "tracks": { "hit_points": { "current": 10, "max": 10 } },
                  "balances": { "gold": 50 },
                  "equipment": [],
                  "conditions": []
                }
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Hall",
                "map": ["+--+", "|  |", "+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "north" } }
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Tetris Pack Test",
                "start": { "area": "tetris-camp:hall", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "starting_party": ["hero"],
                "inventory": {
                  "shared": true,
                  "spaces": 60,
                  "columns": 10,
                  "show_coords": false,
                  "fill_panel": true
                }
              }
            ]
            """);
        return camp;
    }
}
