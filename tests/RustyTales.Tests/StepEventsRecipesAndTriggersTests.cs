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
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Expressions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;

namespace RustyTales.Tests;

public sealed class StepEventsRecipesAndTriggersTests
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
        string rulesDir = Path.Combine(root, "alchemy-rules");
        Directory.CreateDirectory(rulesDir);
        File.WriteAllText(Path.Combine(rulesDir, "module.json"), """
            {
              "format": 1,
              "id": "alchemy-rules",
              "kind": "ruleset",
              "version": "0.1.0",
              "title": "Alchemy & Puzzle Fixture Rules",
              "requires": [],
              "provenance": "Original test fixture."
            }
            """);
        File.WriteAllText(Path.Combine(rulesDir, "rules.json"), """
            [
              { "type": "attribute", "id": "wit", "name": "Wit", "min": 1, "max": 20, "default": 10 },
              { "type": "track", "id": "life", "name": "Life", "from_levels": true },
              { "type": "track", "id": "mana", "name": "Mana", "max": "10" },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "economy", "id": "standard", "sell_fraction": 0.5 },
              { "type": "item", "id": "ash", "name": "Sulfurous Ash", "kind": "trinket", "cost": 2, "currency": "coin", "weight": 0.1 },
              { "type": "item", "id": "pearl", "name": "Black Pearl", "kind": "trinket", "cost": 3, "currency": "coin", "weight": 0.1 },
              { "type": "item", "id": "fireball_vial", "name": "Fireball Vial", "kind": "trinket", "cost": 15, "currency": "coin", "weight": 0.2, "charges": 1, "combat_use": { "action": { "action": "strike" } } },
              { "type": "item", "id": "tonic", "name": "Alchemist Tonic", "kind": "trinket", "cost": 10, "currency": "coin", "weight": 0.2 },
              { "type": "check", "id": "easy_mix", "name": "Easy Alchemy", "roll": "1d20", "bonus": "self.wit", "target": "5", "succeeds": "at-least" },
              { "type": "check", "id": "impossible_mix", "name": "Impossible Alchemy", "roll": "1d20", "bonus": "self.wit", "target": "99", "succeeds": "at-least" },
              { "type": "class", "id": "alchemist", "name": "Alchemist", "levels": [{ "xp": 0, "hp": "16" }] },
              { "type": "character-creation", "id": "standard", "name": "Standard", "attributes": ["wit"], "attribute_roll": "3d6", "assignment": "in-order" },
              {
                "type": "action",
                "id": "strike",
                "name": "Strike",
                "cost": { "action": 1 },
                "target": "enemy",
                "range": "1",
                "always": [
                  { "op": "damage", "track": "life", "amount": "4" }
                ]
              },
              {
                "type": "action",
                "id": "step_move",
                "name": "Move",
                "cost": { "move": 1 },
                "target": "enemy",
                "always": [
                  { "op": "move", "distance": "3" }
                ]
              },
              {
                "type": "combat",
                "id": "skirmish",
                "name": "Skirmish",
                "track": "life",
                "initiative": "self.wit",
                "initiative_by": "creature",
                "initiative_order": "highest-first",
                "initiative_each": "combat",
                "round_seconds": 6,
                "round_limit": 20,
                "budget": [{ "id": "action", "per_turn": 1 }, { "id": "move", "per_turn": 1 }],
                "defeated": "self.life <= 0",
                "actions": [{ "action": "step_move" }, { "action": "strike" }],
                "field": {
                  "width": 5,
                  "height": 3,
                  "metric": "manhattan",
                  "terrain": {
                    "#": { "name": "Stone Wall", "passable": false, "blocks_sight": true }
                  }
                }
              },
              {
                "type": "monster",
                "id": "golem",
                "name": "Room Golem",
                "xp": 25,
                "tracks": { "life": 4 },
                "stats": { "wit": 8 },
                "actions": [{ "action": "strike" }]
              },
              {
                "type": "recipe",
                "id": "mix_fireball",
                "name": "Mix Fireball",
                "description": "Blend ash and pearl into a charged fireball vial.",
                "inputs": [
                  { "item": "ash", "count": 2 },
                  { "item": "pearl", "count": 1 }
                ],
                "outputs": [
                  { "item": "fireball_vial", "count": 1, "charges": 3 }
                ],
                "text": "The reagents flare into a glowing fireball vial."
              },
              {
                "type": "recipe",
                "id": "mend_self",
                "name": "Channel Mend",
                "description": "Spend mana to mend wounds.",
                "inputs": [
                  { "track": "mana", "amount": "4" }
                ],
                "outputs": [
                  { "track": "life", "amount": "6" }
                ],
                "text": "Warm energy restores your vigor."
              },
              {
                "type": "recipe",
                "id": "checked_easy",
                "name": "Careful Blend",
                "check": "easy_mix",
                "inputs": [
                  { "item": "ash", "count": 1 }
                ],
                "outputs": [
                  { "item": "tonic", "count": 1 }
                ]
              },
              {
                "type": "recipe",
                "id": "checked_fail_burn",
                "name": "Volatile Brew",
                "check": "impossible_mix",
                "refund_on_failure": false,
                "inputs": [
                  { "item": "ash", "count": 1 }
                ],
                "outputs": [
                  { "item": "tonic", "count": 1 }
                ],
                "failure_text": "The volatile brew fizzes into useless smoke."
              },
              {
                "type": "recipe",
                "id": "checked_fail_refund",
                "name": "Safe Distillation",
                "check": "impossible_mix",
                "refund_on_failure": true,
                "inputs": [
                  { "item": "pearl", "count": 1 }
                ],
                "outputs": [
                  { "item": "tonic", "count": 1 }
                ],
                "failure_text": "The mixture refuses to bind, leaving the pearl intact."
              }
            ]
            """);
        return rulesDir;
    }

    private static string WriteOverheadArtModule(string root)
    {
        string artDir = Path.Combine(root, "puzzle-art");
        Directory.CreateDirectory(artDir);
        File.WriteAllBytes(Path.Combine(artDir, "tiles.png"), SolidPng(32, 16, 80, 120, 80));
        File.WriteAllText(Path.Combine(artDir, "module.json"), """
            {
              "format": 1,
              "id": "puzzle-art",
              "kind": "assets",
              "version": "0.1.0",
              "title": "Puzzle Art",
              "requires": [],
              "provenance": "Original test fixture."
            }
            """);
        File.WriteAllText(Path.Combine(artDir, "assets.json"), """
            [
              {
                "type": "asset",
                "id": "sheet",
                "media": "sheet",
                "file": "tiles.png",
                "frame_size": [16, 16]
              },
              {
                "type": "tileset",
                "id": "room_tiles",
                "name": "Room Tiles",
                "sheet": "sheet",
                "tiles": {
                  ".": { "name": "Floor", "tile": 0, "passable": true },
                  "D": { "name": "Door", "tile": 0, "passable": true, "door": true },
                  "#": { "name": "Wall", "tile": 1, "passable": false, "blocks_sight": true }
                }
              }
            ]
            """);
        return artDir;
    }

    private static string WriteCampaignFixture(string root)
    {
        WriteFixtureRuleset(root);
        WriteOverheadArtModule(root);
        string campDir = Path.Combine(root, "puzzle-camp");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "puzzle-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Alchemy & Puzzle Chamber",
              "requires": [
                { "id": "alchemy-rules", "version": ">=0.1.0" },
                { "id": "puzzle-art", "version": ">=0.1.0" }
              ],
              "provenance": "Original test fixture."
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              { "type": "variable", "id": "food", "value_type": "number", "initial": "2" },
              { "type": "variable", "id": "starved_ticks", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "torch", "value_type": "number", "initial": "2" },
              { "type": "variable", "id": "learned_secret", "value_type": "boolean", "initial": "false" },
              { "type": "variable", "id": "puzzle_solved", "value_type": "boolean", "initial": "false" },
              { "type": "variable", "id": "chime_count", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "room_cleared", "value_type": "boolean", "initial": "false" },
              { "type": "variable", "id": "vault_opened", "value_type": "boolean", "initial": "false" },
              { "type": "variable", "id": "enable_wandering", "value_type": "boolean", "initial": "false" },
              {
                "type": "recipe",
                "id": "secret_tonic",
                "name": "Secret Tonic",
                "when": "campaign.var.learned_secret == true",
                "inputs": [
                  { "item": "alchemy-rules:ash", "count": 1 }
                ],
                "outputs": [
                  { "item": "alchemy-rules:tonic", "count": 1 }
                ]
              },
              {
                "type": "npc",
                "id": "aurelia",
                "character": {
                  "name": "Aurelia",
                  "creation": "alchemy-rules:standard",
                  "levels": [{ "class": "alchemy-rules:alchemist", "gain": 16 }],
                  "experience": 0,
                  "attributes": { "wit": 12 },
                  "tracks": {
                    "life": { "current": 16, "max": 16 },
                    "mana": { "current": 10, "max": 10 }
                  },
                  "balances": {},
                  "equipment": [],
                  "pack": [
                    "alchemy-rules:ash",
                    "alchemy-rules:ash",
                    "alchemy-rules:ash",
                    "alchemy-rules:ash",
                    "alchemy-rules:pearl",
                    "alchemy-rules:pearl"
                  ],
                  "conditions": []
                }
              },
              {
                "type": "encounter",
                "id": "wandering_golem",
                "name": "Wandering Golem",
                "monsters": [{ "monster": "alchemy-rules:golem", "count": 1 }]
              },
              {
                "type": "encounter",
                "id": "puzzle_room_fight",
                "name": "Puzzle Chamber Golem",
                "monsters": [{ "monster": "alchemy-rules:golem", "count": 1 }],
                "terrain": [
                  "..#..",
                  "..#..",
                  "..#.."
                ],
                "triggers": [
                  {
                    "id": "slab_plate",
                    "at": [1, 1],
                    "side": "party",
                    "once": true,
                    "text": "The stone slab grinds away!",
                    "open": [[2, 1]],
                    "set": { "room_cleared": "true" },
                    "event": "vault_unlocked"
                  }
                ]
              },
              {
                "type": "event",
                "id": "food_tick",
                "kind": "branch",
                "branches": [
                  { "when": "campaign.var.food > 0", "next": "eat_ration" }
                ],
                "otherwise": "starve_tick"
              },
              {
                "type": "event",
                "id": "eat_ration",
                "kind": "set",
                "variable": "food",
                "value": "campaign.var.food - 1"
              },
              {
                "type": "event",
                "id": "starve_tick",
                "kind": "set",
                "variable": "starved_ticks",
                "value": "campaign.var.starved_ticks + 1"
              },
              {
                "type": "event",
                "id": "torch_tick",
                "kind": "set",
                "variable": "torch",
                "value": "campaign.var.torch - 1"
              },
              {
                "type": "event",
                "id": "switch_chime",
                "kind": "set",
                "variable": "chime_count",
                "value": "campaign.var.chime_count + 1"
              },
              {
                "type": "event",
                "id": "vault_unlocked",
                "kind": "set",
                "variable": "vault_opened",
                "value": "true"
              },
              {
                "type": "event",
                "id": "trigger_puzzle_fight",
                "kind": "combat",
                "combat": "alchemy-rules:skirmish",
                "encounter": "puzzle_room_fight",
                "party_start": [0, 1],
                "monsters_start": [4, 1]
              },
              {
                "type": "event",
                "id": "wandering_fight_event",
                "kind": "combat",
                "combat": "alchemy-rules:skirmish",
                "encounter": "wandering_golem"
              },
              {
                "type": "area",
                "id": "chamber",
                "name": "Puzzle Chamber",
                "view": "overhead",
                "tilemap": {
                  "tileset": "puzzle-art:room_tiles",
                  "layers": [
                    [
                      "######",
                      "#..#.#",
                      "#.D..#",
                      "######"
                    ]
                  ]
                },
                "entries": {
                  "start": { "at": [1, 1], "facing": "east" }
                },
                "doors": [
                  { "id": "iron_gate", "at": [1, 2], "facing": "east", "locked": true, "key": "alchemy-rules:tonic" }
                ],
                "cells": [
                  { "at": [4, 1], "event": "trigger_puzzle_fight", "once": true }
                ],
                "wandering": {
                  "every": 4,
                  "chance": 1.0,
                  "when": "campaign.var.enable_wandering == true",
                  "event": "wandering_fight_event"
                },
                "step_events": [
                  { "every": 2, "when": "campaign.var.torch > 0", "event": "torch_tick" }
                ],
                "triggers": [
                  {
                    "id": "floor_plate",
                    "at": [2, 1],
                    "once": true,
                    "text": "A hidden grinding echoes as stone slides aside!",
                    "open": "iron_gate",
                    "open_cells": [[3, 1]],
                    "set": { "puzzle_solved": "true" },
                    "event": "switch_chime"
                  }
                ]
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Alchemy & Puzzle Chamber",
                "start": { "area": "chamber", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "step_events": [
                  { "every": 4, "event": "food_tick" }
                ],
                "inventory": { "shared": false },
                "starting_party": ["aurelia"]
              }
            ]
            """);
        return campDir;
    }

    private static (ModuleSet Set, CampaignRunner Runner) StartCampaign(string root, ulong seed = 42)
    {
        string campDir = WriteCampaignFixture(root);
        ModuleSet set = ModuleLoader.Load(campDir, [root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => d.Message)));
        RuleSet rules = set.Rules!;
        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, CampaignRunner.StartingParty(rules, campaign)!, seed);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        return (set, runner);
    }

    [Fact]
    public void PeriodicStepEvents_FireOnCadence_RespectWhen_AndDoNotSuppressWandering()
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = StartCampaign(scratch.Root);

        // Move back and forth across open cells (1,1) -> (1,2) -> (1,1) ... avoiding (2,1) trigger.
        string[] moves = ["south", "north", "south", "north", "south", "north", "south", "north", "south", "north", "south", "north"];
        for (int i = 0; i < 4; i++)
        {
            runner.Execute(moves[i], DeterministicRandom.Shared);
        }

        // After 4 steps: torch decremented at steps 2 & 4 (2 -> 0); food decremented at step 4 (2 -> 1).
        Assert.Equal(4, runner.State.ElapsedSteps);
        Assert.Equal(0m, runner.State.Variables["torch"].Number);
        Assert.Equal(1m, runner.State.Variables["food"].Number);
        Assert.Equal(0m, runner.State.Variables["starved_ticks"].Number);

        // Steps 5..8: torch stays at 0 (guarded by when: torch > 0); food decrements at step 8 (1 -> 0).
        for (int i = 4; i < 8; i++)
        {
            runner.Execute(moves[i], DeterministicRandom.Shared);
        }

        Assert.Equal(8, runner.State.ElapsedSteps);
        Assert.Equal(0m, runner.State.Variables["torch"].Number);
        Assert.Equal(0m, runner.State.Variables["food"].Number);
        Assert.Equal(0m, runner.State.Variables["starved_ticks"].Number);

        // Enable wandering on multiples of 4 and take steps 9..12:
        // At step 12, food_tick runs starve_tick AND wandering STILL triggers!
        runner.State.Variables["enable_wandering"] = Value.Of(true);
        IReadOnlyList<PlayFact> step12Facts = [];
        for (int i = 8; i < 12; i++)
        {
            step12Facts = runner.Execute(moves[i], DeterministicRandom.Shared);
        }

        Assert.Equal(12, runner.State.ElapsedSteps);
        Assert.Equal(1m, runner.State.Variables["starved_ticks"].Number);
        Assert.True(runner.State.PendingCombat is not null || step12Facts.OfType<FightFact>().Any(),
            "Non-blocking periodic step_events must not suppress wandering encounters.");
    }

    [Fact]
    public void RecipeCrafting_MultiIngredient_TrackIo_Checks_AtomicRefusal_AndProjection()
    {
        using TempModules scratch = new();
        (_, CampaignRunner runner) = StartCampaign(scratch.Root);
        Character crafter = runner.State.Party[0];

        // List recipes: secret_tonic is hidden while learned_secret == false.
        IReadOnlyList<PlayFact> listFacts = runner.Execute("recipes", DeterministicRandom.Shared);
        string listText = string.Join("\n", listFacts.Select(f => f.Describe()));
        Assert.Contains("Mix Fireball", listText);
        Assert.Contains("Channel Mend", listText);
        Assert.DoesNotContain("Secret Tonic", listText);

        // Multi-ingredient crafting via 'mix' alias grants fireball_vial with 3 charges.
        IReadOnlyList<PlayFact> mixFacts = runner.Execute("mix mix_fireball", DeterministicRandom.Shared);
        CraftFact craftFact = Assert.Single(mixFacts.OfType<CraftFact>());
        Assert.True(craftFact.Succeeded);
        Assert.Contains("Fireball Vial", craftFact.Summary);
        Assert.Contains(mixFacts.OfType<TextFact>(), t => t.Text.Contains("glowing fireball vial"));

        ItemCopy vial = Assert.Single(crafter.Pack.Copies, c => c.Item.Id == "fireball_vial");
        Assert.Equal(3, vial.Charges);
        Assert.Equal(2, crafter.Pack.Copies.Count(c => c.Item.Id == "ash"));
        Assert.Equal(1, crafter.Pack.Copies.Count(c => c.Item.Id == "pearl"));

        // Track-input -> track-output recipe (mana -> life, clamped to max).
        crafter.Tracks["life"].Current = 12m;
        IReadOnlyList<PlayFact> mendFacts = runner.Execute("craft 1 mend_self", DeterministicRandom.Shared);
        Assert.True(Assert.Single(mendFacts.OfType<CraftFact>()).Succeeded);
        Assert.Equal(6m, crafter.Tracks["mana"].Current);
        Assert.Equal(16m, crafter.Tracks["life"].Current);

        // Check-gated recipe: easy_mix passes and grants tonic.
        IReadOnlyList<PlayFact> easyFacts = runner.Execute("craft checked_easy", DeterministicRandom.Shared);
        Assert.True(Assert.Single(easyFacts.OfType<CraftFact>()).Succeeded);
        Assert.Equal(1, crafter.Pack.Copies.Count(c => c.Item.Id == "tonic"));
        Assert.Equal(1, crafter.Pack.Copies.Count(c => c.Item.Id == "ash"));

        // Atomic refusal: mix_fireball needs 2 ash + 1 pearl; we only have 1 ash + 1 pearl.
        // Neither ash nor pearl may be consumed.
        IReadOnlyList<PlayFact> missingFacts = runner.Execute("mix mix_fireball", DeterministicRandom.Shared);
        Assert.Single(missingFacts.OfType<RefusedFact>());
        Assert.Equal(1, crafter.Pack.Copies.Count(c => c.Item.Id == "ash"));
        Assert.Equal(1, crafter.Pack.Copies.Count(c => c.Item.Id == "pearl"));

        // Failing check with refund_on_failure: false consumes 1 ash and grants nothing.
        IReadOnlyList<PlayFact> burnFacts = runner.Execute("craft checked_fail_burn", DeterministicRandom.Shared);
        CraftFact burnFact = Assert.Single(burnFacts.OfType<CraftFact>());
        Assert.False(burnFact.Succeeded);
        Assert.Contains(burnFacts.OfType<TextFact>(), t => t.Text.Contains("useless smoke"));
        Assert.Equal(0, crafter.Pack.Copies.Count(c => c.Item.Id == "ash"));
        Assert.Equal(1, crafter.Pack.Copies.Count(c => c.Item.Id == "tonic"));

        // Failing check with refund_on_failure: true keeps the pearl intact.
        IReadOnlyList<PlayFact> refundFacts = runner.Execute("craft checked_fail_refund", DeterministicRandom.Shared);
        CraftFact refundFact = Assert.Single(refundFacts.OfType<CraftFact>());
        Assert.False(refundFact.Succeeded);
        Assert.Contains(refundFacts.OfType<TextFact>(), t => t.Text.Contains("pearl intact"));
        Assert.Equal(1, crafter.Pack.Copies.Count(c => c.Item.Id == "pearl"));

        // Unlock guarded recipe via variable mutation.
        runner.State.Variables["learned_secret"] = Value.Of(true);
        Assert.Contains(runner.AvailableRecipes(), r => r.Id == "secret_tonic" && r.Available && !r.CanCraft);

        // Verify GameSession + SessionProjection projects recipes accurately and updates live after crafting.
        string rulesPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "alchemy-rules"), scratch);
        string artPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "puzzle-art"), scratch);
        string campPak = EngineContentTests.Pack(Path.Combine(scratch.Root, "puzzle-camp"), scratch);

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

            JsonObject projection = SessionProjection.Build(session);
            JsonArray projectedRecipes = Assert.IsType<JsonArray>(projection["recipes"]);
            JsonObject? fireballProj = projectedRecipes
                .OfType<JsonObject>()
                .FirstOrDefault(r => r["id"]?.GetValue<string>() == "mix_fireball");
            Assert.NotNull(fireballProj);
            Assert.True(fireballProj!["available"]!.GetValue<bool>());
            Assert.True(fireballProj["canCraft"]!.GetValue<bool>());
            Assert.False(fireballProj["hasCheck"]!.GetValue<bool>());

            using (JsonDocument craft1 = JsonDocument.Parse("""{ "action": "play", "command": "mix mix_fireball" }"""))
            {
                GameCommands.Run(session, engine, craft1.RootElement);
            }

            using (JsonDocument craft2 = JsonDocument.Parse("""{ "action": "play", "command": "mix mix_fireball" }"""))
            {
                GameCommands.Run(session, engine, craft2.RootElement);
            }

            JsonObject afterProjection = SessionProjection.Build(session);
            JsonObject afterFireball = afterProjection["recipes"]!.AsArray()
                .OfType<JsonObject>()
                .Single(r => r["id"]?.GetValue<string>() == "mix_fireball");
            Assert.False(afterFireball["canCraft"]!.GetValue<bool>());
        });
    }

    [Fact]
    public void AreaFloorTriggers_OpenDoorAndWall_SetVar_RunEvent_OnceGuard_SaveRoundTrip_AndModuleGraph()
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = StartCampaign(scratch.Root);
        Definition area = runner.State.Area;

        Assert.Empty(runner.State.OpenedDoors);

        // Step east from (1,1) to (2,1): floor trigger fires!
        IReadOnlyList<PlayFact> triggerFacts = runner.Execute("east", DeterministicRandom.Shared);
        Assert.Equal((2, 1), (runner.State.X, runner.State.Y));
        Assert.Contains(triggerFacts.OfType<TextFact>(), t => t.Text.Contains("stone slides aside"));
        Assert.Single(runner.State.OpenedDoors);
        Assert.True(runner.State.Variables["puzzle_solved"].Boolean);
        Assert.Equal(1m, runner.State.Variables["chime_count"].Number);

        // Step west then east back onto (2,1): once: true prevents re-firing.
        runner.Execute("west", DeterministicRandom.Shared);
        runner.Execute("east", DeterministicRandom.Shared);
        Assert.Equal(1m, runner.State.Variables["chime_count"].Number);

        // Save and reload BEFORE walking through the newly opened wall cell (3,1)!
        string savedJson = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> saveProblems = [];
        CampaignState restoredState = SaveFile.Read(Encoding.UTF8.GetBytes(savedJson), "triggers.json", set, saveProblems)!;
        Assert.Empty(saveProblems);
        CampaignRunner restored = new(set.Rules!, restoredState);

        // Walk east through (3,1) — previously a '#' wall — now passable even after SaveFile round-trip!
        restored.Execute("east", DeterministicRandom.Shared);
        Assert.Equal((3, 1), (restored.State.X, restored.State.Y));

        // Verify ModuleGraph marks campaign step_events, area step_events, area triggers, AND encounter triggers reachable.
        ModuleGraph graph = ModuleGraphBuilder.Build(set);
        Assert.Contains(graph.Events, e => e.LocalId == "food_tick" && e.Reachable);
        Assert.Contains(graph.Events, e => e.LocalId == "torch_tick" && e.Reachable);
        Assert.Contains(graph.Events, e => e.LocalId == "switch_chime" && e.Reachable);
        Assert.Contains(graph.Events, e => e.LocalId == "vault_unlocked" && e.Reachable);
        Assert.DoesNotContain(graph.Issues, issue => issue.Code == "graph.event.unreachable");
    }

    [Fact]
    public void EncounterFloorTriggers_OpenBattlefieldWall_PersistMidFight_AndApplyVariablesAndEventOnWin()
    {
        using TempModules scratch = new();
        (ModuleSet set, CampaignRunner runner) = StartCampaign(scratch.Root);
        runner.DefaultCombatControl = CombatControlMode.Manual;

        // Walk to (2,1) to open wall (3,1), then walk through (3,1) to (4,1) to enter puzzle_room_fight.
        runner.Execute("east", DeterministicRandom.Shared);
        runner.Execute("east", DeterministicRandom.Shared);
        runner.Execute("east", DeterministicRandom.Shared);
        Assert.NotNull(runner.State.PendingCombat);

        CombatObservation obs0 = runner.ObserveCombat(DeterministicRandom.Shared)!;
        CombatField field0 = CombatField.ForPending(set.Rules!, runner.State.PendingCombat!)!;
        Assert.False(field0.Passable(new Cell(2, 1)));

        // Step explicitly onto the pressure plate at (1,1).
        CombatDecision decision = obs0.PendingDecision!;
        string actorId = decision.ActorId;
        CombatActionChoice moveChoice = decision.Actions.Single(a => a.ActionId.EndsWith(":step_move", StringComparison.Ordinal));

        CampaignCombatCommandResult moveRes = runner.SubmitCombat(
            new CombatCommand.UseAction(actorId, moveChoice.Id, [], [new Cell(1, 1)]),
            DeterministicRandom.Shared);
        Assert.True(moveRes.Accepted, moveRes.Reason);
        Assert.Contains(new Cell(2, 1), moveRes.Observation.OpenedCells);
        Assert.True(CombatField.ForPending(set.Rules!, runner.State.PendingCombat!)!.Passable(new Cell(2, 1)));
        Assert.Contains(moveRes.Observation.Facts, f => f.Kind == "field_trigger" && f.Describe().Contains("stone slab grinds away"));

        // Save and reload mid-combat: opened wall cell (2,1) and fired trigger state persist!
        string midFightSave = SaveFile.ToJson(runner.State, set);
        List<ModuleDiagnostic> saveProblems = [];
        CampaignState restoredState = SaveFile.Read(Encoding.UTF8.GetBytes(midFightSave), "midfight.json", set, saveProblems)!;
        Assert.Empty(saveProblems);
        CampaignRunner restored = new(set.Rules!, restoredState);

        CombatObservation restoredObs = restored.ObserveCombat(DeterministicRandom.Shared)!;
        Assert.Contains(new Cell(2, 1), restoredObs.OpenedCells);
        Assert.True(CombatField.ForPending(set.Rules!, restored.State.PendingCombat!)!.Passable(new Cell(2, 1)));

        // Hand control to Automatic so the party walks through the opened gap (2,1) and defeats the golem!
        CampaignCombatCommandResult finishRes = restored.SetCombatController(actorId, CombatControlMode.Automatic, DeterministicRandom.Shared);
        Assert.True(finishRes.Accepted, finishRes.Reason);
        Assert.Null(restored.State.PendingCombat);
        Assert.Contains(finishRes.Facts.OfType<FightFact>(), f => f.Outcome == FightOutcome.Won);

        // Post-combat: encounter trigger's variable assignment and event both took effect!
        Assert.True(restored.State.Variables["room_cleared"].Boolean);
        Assert.True(restored.State.Variables["vault_opened"].Boolean);
    }

    [Fact]
    public void ValidationDiagnostics_RejectMalformedStepEventsRecipesAndTriggers()
    {
        using TempModules scratch = new();
        WriteFixtureRuleset(scratch.Root);
        WriteOverheadArtModule(scratch.Root);
        string badCamp = Path.Combine(scratch.Root, "bad-camp");
        Directory.CreateDirectory(badCamp);
        File.WriteAllText(Path.Combine(badCamp, "module.json"), """
            {
              "format": 1,
              "id": "bad-camp",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Bad Camp",
              "requires": [
                { "id": "alchemy-rules", "version": ">=0.1.0" },
                { "id": "puzzle-art", "version": ">=0.1.0" }
              ],
              "provenance": "Original test fixture."
            }
            """);
        File.WriteAllText(Path.Combine(badCamp, "campaign.json"), """
            [
              { "type": "variable", "id": "flag", "value_type": "boolean", "initial": "false" },
              { "type": "event", "id": "noop", "kind": "text", "text": "Hi." },
              {
                "type": "recipe",
                "id": "bad_recipe",
                "name": "Bad Recipe",
                "inputs": [
                  { "item": "alchemy-rules:ash", "track": "alchemy-rules:mana", "count": 0, "amount": "2" }
                ],
                "outputs": [
                  { "track": "alchemy-rules:life" }
                ]
              },
              {
                "type": "encounter",
                "id": "bad_enc",
                "name": "Bad Encounter",
                "monsters": [{ "monster": "alchemy-rules:golem", "count": 1 }],
                "triggers": [
                  { "at": [1, 1] },
                  { "at": [1, 1], "set": { "flag": "42" } }
                ]
              },
              {
                "type": "area",
                "id": "bad_area",
                "name": "Bad Area",
                "view": "overhead",
                "tilemap": {
                  "tileset": "puzzle-art:room_tiles",
                  "layers": [["...", "...", "..."]]
                },
                "entries": { "start": { "at": [1, 1], "facing": "north" } },
                "step_events": [{ "every": 0, "event": "noop" }],
                "triggers": [
                  { "at": [1, 1] },
                  { "at": [1, 1], "open": "missing_door", "open_cells": [[9, 9]] }
                ]
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Bad",
                "start": { "area": "bad_area", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "step_events": [{ "every": 0, "event": "noop" }]
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(badCamp, [scratch.Root]);
        Assert.False(set.IsValid);
        string allRules = string.Join(", ", set.Diagnostics.Select(d => $"{d.Rule}@{d.JsonPath}"));
        Assert.Contains("recipe.entry", allRules);
        Assert.Contains("area.step-event", allRules);
        Assert.Contains("campaign.step-event", allRules);
        Assert.Contains("area.trigger", allRules);
        Assert.Contains("area.cell", allRules);
        Assert.Contains("encounter.trigger", allRules);

        // Also check RuleSetBuilder semantic validation (unknown trigger door & wrong set variable type).
        string badTypes = Path.Combine(scratch.Root, "bad-types");
        Directory.CreateDirectory(badTypes);
        File.WriteAllText(Path.Combine(badTypes, "module.json"), """
            {
              "format": 1,
              "id": "bad-types",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Bad Types",
              "requires": [
                { "id": "alchemy-rules", "version": ">=0.1.0" },
                { "id": "puzzle-art", "version": ">=0.1.0" }
              ],
              "provenance": "Original test fixture."
            }
            """);
        File.WriteAllText(Path.Combine(badTypes, "campaign.json"), """
            [
              { "type": "variable", "id": "flag", "value_type": "boolean", "initial": "false" },
              {
                "type": "encounter",
                "id": "bad_enc_type",
                "name": "Bad Encounter Type",
                "monsters": [{ "monster": "alchemy-rules:golem", "count": 1 }],
                "triggers": [
                  { "at": [1, 1], "set": { "flag": "42" } }
                ]
              },
              {
                "type": "area",
                "id": "bad_area_door",
                "name": "Bad Area Door",
                "view": "overhead",
                "tilemap": {
                  "tileset": "puzzle-art:room_tiles",
                  "layers": [["...", "...", "..."]]
                },
                "entries": { "start": { "at": [1, 1], "facing": "north" } },
                "triggers": [
                  { "at": [1, 1], "open": "missing_door" }
                ]
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Bad Types",
                "start": { "area": "bad_area_door", "entry": "start" },
                "party": { "min": 1, "max": 4 }
              }
            ]
            """);
        ModuleSet badTypeSet = ModuleLoader.Load(badTypes, [scratch.Root]);
        Assert.False(badTypeSet.IsValid);
        string typeRules = string.Join(", ", badTypeSet.Diagnostics.Select(d => $"{d.Rule}@{d.JsonPath}"));
        Assert.Contains("area.trigger", typeRules);
        Assert.Contains("expression.type", typeRules);
    }

    [Fact]
    public void ClassicRuleset_SupportsStepEventsRecipesAndTriggers_AndCliSchemaDescribesThem()
    {
        using TempModules scratch = new();
        string campDir = Path.Combine(scratch.Root, "classic-alchemy");
        Directory.CreateDirectory(campDir);
        File.WriteAllText(Path.Combine(campDir, "module.json"), """
            {
              "format": 1,
              "id": "classic-alchemy",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Classic Alchemy & Triggers",
              "requires": [
                { "id": "classic", "version": ">=0.1.0" },
                { "id": "placeholder-art", "version": ">=0.1.0" }
              ],
              "provenance": "Original test fixture over first-party classic ruleset."
            }
            """);
        File.WriteAllText(Path.Combine(campDir, "campaign.json"), """
            [
              { "type": "variable", "id": "rations", "value_type": "number", "initial": "5" },
              { "type": "variable", "id": "gate_switched", "value_type": "boolean", "initial": "false" },
              {
                "type": "recipe",
                "id": "forge_sword",
                "name": "Reforge Long Sword",
                "inputs": [{ "item": "classic:dagger", "count": 2 }],
                "outputs": [{ "item": "classic:long_sword", "count": 1 }]
              },
              {
                "type": "event",
                "id": "consume_ration",
                "kind": "set",
                "variable": "rations",
                "value": "campaign.var.rations - 1"
              },
              {
                "type": "area",
                "id": "hall",
                "name": "Stone Hall",
                "map": [
                  "+--+--+--+",
                  "|        |",
                  "+--+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } },
                "triggers": [
                  { "at": [1, 0], "set": { "gate_switched": "true" }, "text": "A floor stone clicks." }
                ]
              },
              {
                "type": "campaign",
                "id": "main",
                "name": "Classic Alchemy",
                "start": { "area": "hall", "entry": "start" },
                "party": { "min": 1, "max": 4 },
                "step_events": [{ "every": 2, "event": "consume_ration" }]
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(campDir, [Path.Combine(Rules.RepositoryRoot, "modules")]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => d.Message)));
        RuleSet rules = set.Rules!;
        List<ModuleDiagnostic> problems = [];
        Character hero = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest("Bram", "classic:fighter", "classic:human", Attributes: new Dictionary<string, decimal>
            {
                ["str"] = 14, ["dex"] = 12, ["con"] = 12, ["int"] = 10, ["wis"] = 10, ["cha"] = 10,
            }),
            new DiceRoller(DeterministicRandom.Shared, 1, "classic.alchemy"),
            problems)!;
        Assert.Empty(problems);
        Definition daggerItem = rules.Find(DefinitionTypes.Item, "classic:dagger", out _)!;
        hero.Pack.Add(daggerItem);
        hero.Pack.Add(daggerItem);

        Definition campaign = rules.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(rules, campaign, [hero], seed: 505);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // Craft long_sword from 2 daggers on classic ruleset (lands in shared party inventory by default).
        IReadOnlyList<PlayFact> craftFacts = runner.Execute("mix forge_sword", DeterministicRandom.Shared);
        Assert.True(Assert.Single(craftFacts.OfType<CraftFact>()).Succeeded);
        Assert.Contains(runner.State.Inventory.Copies, c => c.Item.Id == "long_sword");

        // Step onto (2,1) (step 1) -> area floor trigger sets gate_switched; step to (3,1) (step 2) -> periodic step_event deducts ration.
        runner.Execute("forward", DeterministicRandom.Shared);
        Assert.True(runner.State.Variables["gate_switched"].Boolean);
        Assert.Equal(5m, runner.State.Variables["rations"].Number);
        runner.Execute("forward", DeterministicRandom.Shared);
        Assert.Equal(4m, runner.State.Variables["rations"].Number);

        // Verify CLI 'tales schema' describes recipe, step_events, and triggers.
        foreach (string topic in new[] { "recipe", "area", "campaign", "encounter" })
        {
            using StringWriter stdout = new();
            int exitCode = TalesCli.Run(["schema", topic, "--json"], stdout, scratch.Root);
            Assert.Equal(TalesCli.Ok, exitCode);
            string output = stdout.ToString();
            if (topic == "recipe")
            {
                Assert.Contains("\"inputs\"", output);
                Assert.Contains("\"outputs\"", output);
            }
            else if (topic is "area" or "campaign")
            {
                Assert.Contains("\"step_events\"", output);
            }

            if (topic is "area" or "encounter")
            {
                Assert.Contains("\"triggers\"", output);
            }
        }
    }
}
