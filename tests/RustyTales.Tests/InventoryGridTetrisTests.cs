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

    /// <summary>However an item comes into a pack, it lies over nothing else there, or stays where it was.</summary>
    [Fact]
    public void WhateverComesIntoAPackLiesOverNothingElse()
    {
        using TempModules scratch = new();
        ModuleSet set = ModuleLoader.Load(WriteTetrisFixture(scratch, shared: false), [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed: 21));
        runner.Begin(DeterministicRandom.Shared);
        Definition Item(string id) => rules.OfType(DefinitionTypes.Item).Single(item => item.Id == id);
        IReadOnlyList<PlayFact> Do(string command) => runner.Execute(command, DeterministicRandom.Shared);
        (Character hero, Character friend) = (runner.State.Party[0], runner.State.Party[1]);

        // The hero starts with a shield, a ring and a shield again, listed one after another.
        Apart(hero.Pack, 3);

        // Given by an event: a 2x3 armour beside a shield in the first two columns.
        friend.Pack.Clear();
        friend.Pack.Put(0, Item("kite_shield"));
        Assert.DoesNotContain(Do("give-armor"), fact => fact is RefusedFact);
        Assert.Equal("plate_armor", friend.Pack[2]?.Id);
        Apart(friend.Pack, 2);

        // Dropped, and picked up again where the first empty cell is under the shield.
        Assert.DoesNotContain(Do("drop 2 plate_armor"), fact => fact is RefusedFact);
        Assert.DoesNotContain(Do("take 2 plate_armor"), fact => fact is RefusedFact);
        Assert.Equal("plate_armor", friend.Pack[2]?.Id);

        // Handed over by dragging it onto someone.
        hero.Pack.Clear();
        hero.Pack.Put(0, Item("kite_shield"));
        Assert.DoesNotContain(Do("ui-drop item rules:plate_armor portrait 1 2 -"), fact => fact is RefusedFact);
        Assert.Equal("plate_armor", hero.Pack[2]?.Id);
        Assert.Equal(1, friend.Pack.Count);

        // With single cells free but no room for it, it stays where it is, handed over or lying on the floor.
        friend.Pack.Clear();
        for (int cell = 0; cell < 60; cell += 2)
        {
            friend.Pack.Put(cell, Item("gold_ring"));
        }

        Assert.Contains(Do("ui-drop item rules:plate_armor portrait 2 1 -"), fact => fact is RefusedFact);
        Assert.Equal((2, 30), (hero.Pack.Count, friend.Pack.Count));
        Do("drop 1 plate_armor");
        Assert.Contains(Do("take 2 plate_armor"), fact => fact is RefusedFact);
        Assert.Single(runner.State.Features.FloorItems);
        Assert.Equal(30, friend.Pack.Count);
    }

    /// <summary>Every item there is, each in cells of its own within the ten columns.</summary>
    private static void Apart(Pack pack, int count)
    {
        Assert.Equal(count, pack.Count);
        List<(int X, int Y)> covered = [];
        for (int cell = 0; cell < pack.CopyCells.Count; cell++)
        {
            if (pack[cell] is Definition item)
            {
                (int w, int h) = PackRules.ItemSize(item);
                Assert.True((cell % 10) + w <= 10, $"{item.Id} at {cell} sticks out");
                covered.AddRange(from x in Enumerable.Range(cell % 10, w) from y in Enumerable.Range(cell / 10, h) select (x, y));
            }
        }

        Assert.Equal(covered.Count, covered.Distinct().Count());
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
    public void SessionProjection_NonSharedPacks_ProjectsActiveMemberOccupiedAndCells()
    {
        using TempModules scratch = new();
        WriteTetrisFixture(scratch, shared: false);
        scratch.Write("tetris-camp/scripts/give.ts", """command("give-armor", () => { op({ op: "apply", creature: "tetris-camp.friend", do: { op: "give_item", item: "rules:plate_armor" } }); });""");
        using (StringWriter valOut = new())
        {
            Assert.Equal(RustyTales.Cli.TalesCli.Ok, RustyTales.Cli.TalesCli.Run(["module", "validate", Path.Combine(scratch.Root, "tetris-camp")], valOut, scratch.Root));
        }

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
            using (JsonDocument open = JsonDocument.Parse(JsonSerializer.Serialize(new { action = "open", campaign = bundle, seed = "23" })))
            {
                GameCommands.Run(session, engine, open.RootElement);
            }

            Definition armor = session.Rules!.OfType(DefinitionTypes.Item).Single(i => i.Id == "plate_armor");
            Assert.Equal(0, session.Runner!.State.Inventory.OccupiedCellCount());

            // Hero starts with kite_shield (2x2) + gold_ring (1x1) + kite_shield (2x2) = 9 occupied cells!
            JsonObject initialProj = SessionProjection.Build(session);
            JsonObject initialPacks = Assert.IsType<JsonObject>(initialProj["packs"]);
            Assert.False((bool)initialPacks["shared"]!);
            Assert.Equal(9, (int)initialPacks["occupied"]!);
            JsonArray initialCells = Assert.IsType<JsonArray>(initialPacks["cells"]);
            Assert.Equal(3, initialCells.OfType<JsonObject>().Count());

            // Adding plate_armor (2x3) to Hero's personal pack updates packs.occupied to 15 and packs.cells to 4 items!
            Character hero = session.Runner.State.Party[0];
            Assert.True(hero.Pack.AddRect(ItemCopy.Default(armor), session.Runner.Packs.Columns, session.Runner.Packs.Spaces) >= 0);

            JsonObject updatedProj = SessionProjection.Build(session);
            JsonObject updatedPacks = Assert.IsType<JsonObject>(updatedProj["packs"]);
            Assert.Equal(15, (int)updatedPacks["occupied"]!);
            JsonArray updatedCells = Assert.IsType<JsonArray>(updatedPacks["cells"]);
            Assert.Equal(4, updatedCells.OfType<JsonObject>().Count());
            Assert.Contains(updatedCells.OfType<JsonObject>(), c => (string)c["id"]! == "rules:plate_armor");

            // Switching open inventory member to Friend (0-based index 1) projects Friend's pack (9 occupied cells, no plate_armor)!
            session.ShowInventory(1);

            JsonObject friendProj = SessionProjection.Build(session);
            JsonObject friendPacks = Assert.IsType<JsonObject>(friendProj["packs"]);
            Assert.Equal(9, (int)friendPacks["occupied"]!);
            Assert.Equal(1, (int)friendPacks["open"]!);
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

    private static string WriteTetrisFixture(TempModules scratch, bool invalidSize = false, bool shared = true)
    {
        Rules.WriteSmallRuleset(scratch);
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
        scratch.Write("tetris-camp/module.json", $$"""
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
              "provenance": "Test fixture."{{(shared ? "" : """, "scripts": { "files": ["scripts/give.ts"] }""")}}
            }
            """);
        scratch.Write("tetris-camp/scripts/out/give.js", """command("give-armor", () => op({ op: "apply", creature: "tetris-camp.friend", do: { op: "give_item", item: "rules:plate_armor" } }));""");
        scratch.Write("tetris-camp/world.json", $$"""
            [
              {
                "type": "character",
                "id": "hero",
                "name": "Hero",
                "vitals": { "tracks": { "hit_points": { "current": 10, "max": 10 } } },
                "stats": { "str": 12 },
                "progression": { "levels": [{ "class": "rules:warrior", "gain": 10 }], "experience": 0 },
                "belongings": { "balances": { "gold": 50 }{{(shared ? "" : """, "pack": ["rules:kite_shield", "rules:gold_ring", "rules:kite_shield"]""")}} }
              },
              { "type": "character", "id": "friend", "extends": "tetris-camp:hero", "name": "Friend" },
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
                "starting_party": ["hero"{{(shared ? "" : ", \"friend\"")}}],
                "inventory": {
                  "shared": {{(shared ? "true" : "false")}},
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
