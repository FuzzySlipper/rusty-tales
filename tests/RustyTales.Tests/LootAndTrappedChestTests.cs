using System.Text;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using Xunit;

namespace RustyTales.Tests;

public sealed class LootAndTrappedChestTests
{
    private static CampaignState ReadSave(string json, ModuleSet set)
    {
        List<ModuleDiagnostic> problems = [];
        CampaignState? read = SaveFile.Read(Encoding.UTF8.GetBytes(json), "save.json", set, problems);
        Assert.Empty(problems);
        Assert.NotNull(read);
        return read!;
    }

    private static void WriteFixtureRuleset(TempModules modules)
    {
        modules.Write("art/module.json", """
        {
          "format": 1,
          "id": "art",
          "version": "0.1.0",
          "kind": "assets",
          "title": "Loot Fixture Art",
          "provenance": "Test fixture.",
          "requires": []
        }
        """);
        modules.Write("rules/module.json", """
        {
          "format": 1,
          "id": "rules",
          "version": "0.1.0",
          "kind": "ruleset",
          "title": "Loot & Chest Fixture Rules",
          "provenance": "Test fixture.",
          "requires": []
        }
        """);
        modules.Write("rules/stats.json", """
        [
          { "type": "attribute", "id": "dex", "name": "Dexterity", "min": 3, "max": 18, "default": 10 },
          { "type": "attribute", "id": "wis", "name": "Wisdom", "min": 3, "max": 18, "default": 10 },
          { "type": "currency", "id": "gold", "name": "Gold" },
          { "type": "economy", "id": "standard", "sell_fraction": 0.5 },
          { "type": "track", "id": "hit_points", "name": "Hit points", "from_levels": true, "min": 0 },
          { "type": "track", "id": "divine_2", "name": "Rank 2 divine slots", "max": "2", "min": 0 },
          { "type": "derived", "id": "ac", "name": "Armour class", "value": "10", "show_on_sheet": true },
          {
            "type": "character-creation",
            "id": "standard",
            "name": "Standard",
            "attributes": ["dex", "wis"],
            "attribute_roll": "3d6",
            "default": true
          },
          { "type": "race", "id": "human", "name": "Human" }
        ]
        """);
        modules.Write("rules/combat.json", """
        [
          {
            "type": "condition",
            "id": "poisoned",
            "name": "Poisoned",
            "modifiers": []
          },
          {
            "type": "check",
            "id": "attack",
            "name": "Attack",
            "roll": "1d20",
            "target": "1",
            "succeeds": "at-least"
          },
          {
            "type": "check",
            "id": "always_pass",
            "name": "Sure hand",
            "roll": "1d20 + self.dex",
            "target": "1",
            "succeeds": "at-least"
          },
          {
            "type": "check",
            "id": "always_fail",
            "name": "Tricky clasp",
            "roll": "1d20",
            "target": "99",
            "succeeds": "at-least"
          },
          {
            "type": "check",
            "id": "dex_disarm",
            "name": "Disarm mechanism",
            "roll": "self.dex",
            "target": "15",
            "succeeds": "at-least"
          },
          {
            "type": "check",
            "id": "reveal_trap_check",
            "name": "Reveal trap",
            "roll": "1d100",
            "target": "100",
            "succeeds": "at-most"
          },
          {
            "type": "action",
            "id": "strike",
            "name": "Strike",
            "target": "enemy",
            "cost": { "action": 1 },
            "check": "attack",
            "outcomes": {
              "success": [
                { "op": "damage", "amount": "20" }
              ]
            }
          },
          {
            "type": "action",
            "id": "wait",
            "name": "Wait",
            "target": "self",
            "cost": { "action": 1 },
            "always": []
          },
          {
            "type": "spell",
            "id": "reveal_trap",
            "name": "Reveal Trap",
            "lists": { "cleric": 2 },
            "range": "Touch",
            "duration": "Instant",
            "area": "1 chest",
            "casting_time": "1 action",
            "description": "Reveals any trap on a chest.",
            "cost": { "divine_2": "1" },
            "field": {
              "target": "none",
              "text": "A faint chime reveals the trap."
            }
          },
          {
            "type": "class",
            "id": "fighter",
            "name": "Fighter",
            "levels": [
              { "xp": 0, "hp": "20" }
            ],
            "actions": [{ "action": "strike" }]
          },
          {
            "type": "class",
            "id": "rogue",
            "name": "Rogue",
            "levels": [
              { "xp": 0, "hp": "16" }
            ],
            "actions": [{ "action": "strike" }]
          },
          {
            "type": "class",
            "id": "cleric",
            "name": "Cleric",
            "levels": [
              { "xp": 0, "hp": "18" }
            ],
            "actions": [{ "action": "strike" }]
          },
          {
            "type": "combat",
            "id": "standard",
            "name": "Standard combat",
            "track": "hit_points",
            "defeated": "self.hit_points <= 0",
            "initiative": "10",
            "initiative_by": "creature",
            "initiative_order": "highest-first",
            "initiative_each": "combat",
            "round_seconds": 6,
            "budget": [{ "id": "action", "per_turn": 1 }],
            "round_limit": 20
          },
          {
            "type": "item",
            "id": "potion",
            "name": "Red Potion",
            "unknown_name": "Red Vial",
            "kind": "consumable",
            "cost": 25,
            "currency": "gold",
            "weight": 1
          },
          {
            "type": "item",
            "id": "dagger",
            "name": "Fine Dagger",
            "unknown_name": "Wrapped Blade",
            "kind": "weapon",
            "cost": 40,
            "currency": "gold",
            "weight": 1
          },
          {
            "type": "item",
            "id": "gem",
            "name": "Blue Gem",
            "kind": "treasure",
            "cost": 100,
            "currency": "gold",
            "weight": 1
          },
          {
            "type": "loot-table",
            "id": "gem_subtable",
            "name": "Gem Subtable",
            "currency": "gold",
            "amount": "15",
            "entries": [
              { "item": "gem", "count": "2", "weight": 1 }
            ]
          },
          {
            "type": "loot-table",
            "id": "goblin_pouch",
            "name": "Goblin Pouch",
            "currency": "gold",
            "amount": "10",
            "unidentified": true,
            "rolls": "1",
            "entries": [
              { "item": "potion", "weight": 1 }
            ]
          },
          {
            "type": "monster",
            "id": "goblin",
            "name": "Goblin",
            "xp": 20,
            "loot_table": "goblin_pouch",
            "tracks": { "hit_points": "5" },
            "actions": [{ "action": "wait" }]
          }
        ]
        """);
    }

    private static ModuleSet LoadCampaign(TempModules modules, string campaignEventsJson, string? extraCampaignDefsJson = null)
    {
        WriteFixtureRuleset(modules);
        modules.Write("camp/module.json", """
        {
          "format": 1,
          "id": "camp",
          "version": "0.1.0",
          "kind": "campaign",
          "title": "Loot & Chest Campaign",
          "provenance": "Test fixture.",
          "requires": [{ "id": "rules", "version": "^0.1.0" }, { "id": "art", "version": "^0.1.0" }]
        }
        """);
        modules.Write("camp/npcs.json", """
        [
          {
            "type": "npc",
            "id": "bram",
            "character": {
              "name": "Bram",
              "race": "rules:human",
              "creation": "rules:standard",
              "levels": [{ "class": "rules:fighter", "gain": 20 }],
              "experience": 0,
              "attributes": { "dex": 10, "wis": 10 },
              "tracks": { "hit_points": { "current": 20, "max": 20 }, "divine_2": { "current": 0 } },
              "balances": { "gold": 0 },
              "equipment": [],
              "conditions": []
            }
          },
          {
            "type": "npc",
            "id": "pip",
            "character": {
              "name": "Pip",
              "race": "rules:human",
              "creation": "rules:standard",
              "levels": [{ "class": "rules:rogue", "gain": 16 }],
              "experience": 0,
              "attributes": { "dex": 16, "wis": 10 },
              "tracks": { "hit_points": { "current": 16, "max": 16 }, "divine_2": { "current": 0 } },
              "balances": { "gold": 0 },
              "equipment": [],
              "conditions": []
            }
          },
          {
            "type": "npc",
            "id": "mira",
            "character": {
              "name": "Mira",
              "race": "rules:human",
              "creation": "rules:standard",
              "levels": [{ "class": "rules:cleric", "gain": 18 }],
              "experience": 0,
              "attributes": { "dex": 10, "wis": 16 },
              "tracks": { "hit_points": { "current": 18, "max": 18 }, "divine_2": { "current": 2 } },
              "balances": { "gold": 0 },
              "spells": ["rules:reveal_trap"],
              "equipment": [],
              "conditions": []
            }
          }
        ]
        """);
        modules.Write("camp/campaign.json", """
        [
          {
            "type": "campaign",
            "id": "main",
            "name": "Main",
            "start": { "area": "hall", "entry": "start" },
            "party": { "min": 1, "max": 6 },
            "starting_party": ["bram", "pip", "mira"]
          },
          { "type": "variable", "id": "bonus_unlocked", "scope": "campaign", "value_type": "boolean", "initial": false },
          { "type": "variable", "id": "chest_trapped", "scope": "campaign", "value_type": "boolean", "initial": true },
          { "type": "variable", "id": "chest_known", "scope": "campaign", "value_type": "boolean", "initial": false },
          {
            "type": "area",
            "id": "hall",
            "name": "Hall",
            "map": [
              "+--+--+--+",
              "|        |",
              "+--+--+--+"
            ],
            "entries": {
              "start": { "at": [0, 0], "facing": "north" }
            },
            "cells": [
              { "at": [2, 0], "antimagic": true }
            ]
          }
        ]
        """);
        modules.Write("camp/events.json", campaignEventsJson);
        if (extraCampaignDefsJson is not null)
        {
            modules.Write("camp/extra.json", extraCampaignDefsJson);
        }

        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "camp"), [modules.Root]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => d.ToString())));
        return set;
    }

    [Fact]
    public void MemberSelectedCheckPersistsAcrossSaveAndTargetsSelectedMemberOnEffect()
    {
        using TempModules modules = new();
        ModuleSet set = LoadCampaign(modules, """
        [
          {
            "type": "event",
            "id": "pick_disarm",
            "kind": "check",
            "member": "choose",
            "prompt": "Who reaches for the clasp?",
            "check": "rules:always_fail",
            "on_success": "safe_msg",
            "on_failure": "poison_needle"
          },
          {
            "type": "event",
            "id": "poison_needle",
            "kind": "effect",
            "member": "selected",
            "operations": [
              { "op": "damage", "track": "rules:hit_points", "amount": "4" },
              { "op": "apply_condition", "condition": "rules:poisoned" }
            ],
            "next": "followup_check"
          },
          {
            "type": "event",
            "id": "followup_check",
            "kind": "check",
            "member": "selected",
            "check": "rules:dex_disarm",
            "on_success": "safe_msg",
            "on_failure": "fail_msg"
          },
          { "type": "event", "id": "safe_msg", "kind": "text", "text": "Recovered cleanly." },
          { "type": "event", "id": "fail_msg", "kind": "text", "text": "Fumbled again." }
        ]
        """);

        Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(set.Rules, campaign, CampaignRunner.StartingParty(set.Rules, campaign)!, seed: 42);
        CampaignRunner runner = new(set.Rules, state);

        // Running the member-selected check pauses and prompts for a member.
        IReadOnlyList<PlayFact> promptFacts = runner.RunEvent(set.Rules.Find(DefinitionTypes.Event, "camp:pick_disarm", out _)!, DeterministicRandom.Shared);
        Assert.NotNull(state.PendingCheck);
        Assert.Equal("camp:pick_disarm", state.PendingCheck!.QualifiedId);
        MenuFact menu = Assert.Single(promptFacts.OfType<MenuFact>());
        Assert.Equal("Who reaches for the clasp?", menu.Text);
        Assert.Equal(3, menu.Options.Count);
        Assert.Contains("Pip", menu.Options[1].Label);

        // Movement is blocked while waiting for a member selection.
        IReadOnlyList<PlayFact> blockedMove = runner.Execute("east", DeterministicRandom.Shared);
        Assert.Contains(blockedMove, f => f is RefusedFact);

        // Save mid-prompt, reload, and resolve with `choose 2` (Pip, Dex 16).
        string savedJson = SaveFile.ToJson(state, set);
        CampaignState reloaded = ReadSave(savedJson, set);
        Assert.Equal("camp:pick_disarm", reloaded.PendingCheck?.QualifiedId);

        CampaignRunner resumed = new(set.Rules, reloaded);
        IReadOnlyList<PlayFact> chosenFacts = resumed.Execute("choose 2", DeterministicRandom.Shared);

        Assert.Null(reloaded.PendingCheck);
        Assert.Equal(2, reloaded.SelectedMember);

        // Only Pip (member 2) took 4 HP damage and became Poisoned; Bram and Mira are untouched.
        Assert.Equal(20m, reloaded.Party[0].Tracks["hit_points"].Current);
        Assert.DoesNotContain(reloaded.Party[0].Conditions, c => c.Id == "poisoned");
        Assert.Equal(12m, reloaded.Party[1].Tracks["hit_points"].Current);
        Assert.Contains(reloaded.Party[1].Conditions, c => c.Id == "poisoned");
        Assert.Equal(18m, reloaded.Party[2].Tracks["hit_points"].Current);
        Assert.DoesNotContain(reloaded.Party[2].Conditions, c => c.Id == "poisoned");

        // Follow-up check with member: "selected" rolled for Pip (Dex 16 >= 15) and reached safe_msg.
        List<SceneCheckFact> checkFacts = chosenFacts.OfType<SceneCheckFact>().ToList();
        Assert.Equal(2, checkFacts.Count);
        Assert.Equal("Pip", checkFacts[0].Who);
        Assert.False(checkFacts[0].Result.Success);
        Assert.Equal("Pip", checkFacts[1].Who);
        Assert.True(checkFacts[1].Result.Success);
        Assert.Contains(chosenFacts.OfType<TextFact>(), t => t.Text == "Recovered cleanly.");

        // SelectedMember round-trips through SaveFile too.
        CampaignState savedAfter = ReadSave(SaveFile.ToJson(reloaded, set), set);
        Assert.Equal(2, savedAfter.SelectedMember);
    }

    [Fact]
    public void SpellGatedCheckRequiresKnownSpellAndSpendsSlotsAndRespectsAntiMagic()
    {
        using TempModules modules = new();
        ModuleSet set = LoadCampaign(modules, """
        [
          {
            "type": "event",
            "id": "cast_calfo",
            "kind": "check",
            "member": "choose",
            "prompt": "Who casts Reveal Trap?",
            "spell": "rules:reveal_trap",
            "check": "rules:reveal_trap_check",
            "on_success": "revealed",
            "on_failure": "failed"
          },
          { "type": "event", "id": "revealed", "kind": "text", "text": "Trap revealed!" },
          { "type": "event", "id": "failed", "kind": "text", "text": "Spell fizzled." }
        ]
        """);

        Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(set.Rules, campaign, CampaignRunner.StartingParty(set.Rules, campaign)!, seed: 7);
        CampaignRunner runner = new(set.Rules, state);
        Definition evt = set.Rules.Find(DefinitionTypes.Event, "camp:cast_calfo", out _)!;

        // Prompt labels show readiness per member.
        IReadOnlyList<PlayFact> prompt = runner.RunEvent(evt, DeterministicRandom.Shared);
        MenuFact menu = Assert.Single(prompt.OfType<MenuFact>());
        Assert.Contains("does not know Reveal Trap", menu.Options[0].Label);
        Assert.Contains("ready: Reveal Trap", menu.Options[2].Label);

        // Picking Bram (Fighter, does not know spell) takes on_failure without rolling or spending Mira's slots.
        IReadOnlyList<PlayFact> fighterTry = runner.Execute("choose 1", DeterministicRandom.Shared);
        Assert.Empty(fighterTry.OfType<SpellCastFact>());
        Assert.Empty(fighterTry.OfType<SceneCheckFact>());
        Assert.Contains(fighterTry.OfType<TextFact>(), t => t.Text.Contains("does not know Reveal Trap"));
        Assert.Contains(fighterTry.OfType<TextFact>(), t => t.Text == "Spell fizzled.");
        Assert.Equal(2m, state.Party[2].Tracks["divine_2"].Current);

        // Picking Mira (Cleric, knows Reveal Trap, 2 slots) spends 1 slot, emits SpellCastFact + SceneCheckFact, and succeeds.
        runner.RunEvent(evt, DeterministicRandom.Shared);
        IReadOnlyList<PlayFact> clericTry = runner.Execute("choose 3", DeterministicRandom.Shared);
        Assert.Single(clericTry.OfType<SpellCastFact>());
        Assert.Single(clericTry.OfType<SceneCheckFact>());
        Assert.Contains(clericTry.OfType<TextFact>(), t => t.Text == "Trap revealed!");
        Assert.Equal(1m, state.Party[2].Tracks["divine_2"].Current);

        // Inside an anti-magic cell (x=2, y=0), even Mira cannot cast and keeps her remaining slot.
        state.X = 2;
        state.Y = 0;
        runner.RunEvent(evt, DeterministicRandom.Shared);
        IReadOnlyList<PlayFact> antiMagicTry = runner.Execute("choose 3", DeterministicRandom.Shared);
        Assert.Empty(antiMagicTry.OfType<SpellCastFact>());
        Assert.Contains(antiMagicTry.OfType<TextFact>(), t => t.Text.Contains("anti-magic"));
        Assert.Contains(antiMagicTry.OfType<TextFact>(), t => t.Text == "Spell fizzled.");
        Assert.Equal(1m, state.Party[2].Tracks["divine_2"].Current);
    }

    [Fact]
    public void WeightedLootTableRollsCurrencyUnidentifiedItemsGuardsNestedTablesAndNothing()
    {
        using TempModules modules = new();
        ModuleSet set = LoadCampaign(modules, """
        [
          {
            "type": "event",
            "id": "open_hoard",
            "kind": "treasure",
            "loot_table": "camp:mixed_table"
          }
        ]
        """,
        extraCampaignDefsJson: """
        [
          {
            "type": "loot-table",
            "id": "mixed_table",
            "name": "Mixed Table",
            "currency": "rules:gold",
            "amount": "30",
            "rolls": "2",
            "entries": [
              { "item": "rules:dagger", "unidentified": true, "weight": 1, "when": "not campaign.var.bonus_unlocked" },
              { "table": "rules:gem_subtable", "weight": 1, "when": "campaign.var.bonus_unlocked" },
              { "nothing": true, "weight": 1, "when": "false" }
            ]
          }
        ]
        """);

        Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(set.Rules, campaign, CampaignRunner.StartingParty(set.Rules, campaign)!, seed: 11);
        CampaignRunner runner = new(set.Rules, state);
        Definition evt = set.Rules.Find(DefinitionTypes.Event, "camp:open_hoard", out _)!;

        // First roll with bonus_unlocked == false: 30 gold split 3 ways (10 each) + 2 unidentified daggers.
        IReadOnlyList<PlayFact> facts1 = runner.RunEvent(evt, DeterministicRandom.Shared);
        TreasureFact treasure1 = Assert.Single(facts1.OfType<TreasureFact>());
        Assert.Equal(30m, treasure1.Amount);
        Assert.Equal(["Wrapped Blade", "Wrapped Blade"], treasure1.Items);
        Assert.Equal(10m, state.Party[0].Balances["gold"]);
        Assert.Equal(2, state.Party.SelectMany(m => m.Pack.Copies).Concat(state.Inventory.Copies).Count(c => c.Item.Id == "dagger" && !c.Identified));

        // Flip bonus_unlocked = true: rolls nested rules:gem_subtable twice -> +30 + 2*15 = +60 gold and 4 identified Blue Gems!
        state.Variables["bonus_unlocked"] = Value.Of(true);
        IReadOnlyList<PlayFact> facts2 = runner.RunEvent(evt, DeterministicRandom.Shared);
        TreasureFact treasure2 = Assert.Single(facts2.OfType<TreasureFact>());
        Assert.Equal(60m, treasure2.Amount);
        Assert.Equal(4, treasure2.Items.Count(name => name == "Blue Gem"));
        Assert.Equal(30m, state.Party[0].Balances["gold"]);
    }

    [Fact]
    public void CombatLootAutoDropsOrDefersIntoPendingLootClaimedByTrappedChest()
    {
        using TempModules modules = new();
        ModuleSet set = LoadCampaign(modules, """
        [
          {
            "type": "event",
            "id": "auto_fight",
            "kind": "combat",
            "encounter": "camp:goblin_ambush"
          },
          {
            "type": "event",
            "id": "chest_fight",
            "kind": "combat",
            "encounter": "camp:goblin_ambush",
            "defer_loot": true,
            "on_win": "trapped_chest"
          },
          {
            "type": "event",
            "id": "spring_poison_needle",
            "kind": "effect",
            "member": "selected",
            "operations": [
              { "op": "damage", "track": "rules:hit_points", "amount": "5" },
              { "op": "apply_condition", "condition": "rules:poisoned" }
            ],
            "next": "claim_chest_loot"
          },
          {
            "type": "event",
            "id": "claim_chest_loot",
            "kind": "treasure",
            "from_combat": true
          },
          {
            "type": "scene",
            "id": "trapped_chest",
            "start": "menu",
            "nodes": {
              "menu": {
                "say": "A battered iron chest sits among the defeated goblins.",
                "choices": [
                  { "label": "Inspect", "goto": "inspect" },
                  { "label": "Cast Reveal Trap", "goto": "calfo" },
                  { "label": "Disarm", "goto": "disarm" },
                  { "label": "Open", "goto": "open" },
                  { "label": "Leave", "goto": "leave" }
                ]
              },
              "inspect": {
                "check": {
                  "member": "choose",
                  "prompt": "Who inspects the chest?",
                  "check": "rules:dex_disarm",
                  "on_success": "inspect_ok",
                  "on_failure": "inspect_miss"
                }
              },
              "inspect_ok": {
                "say": "It is a Poison Needle!",
                "set": { "chest_known": "true" },
                "goto": "menu"
              },
              "inspect_miss": {
                "say": "Hard to tell what mechanism hides inside.",
                "goto": "menu"
              },
              "calfo": {
                "check": {
                  "member": "choose",
                  "prompt": "Who casts Reveal Trap?",
                  "spell": "rules:reveal_trap",
                  "check": "rules:reveal_trap_check",
                  "on_success": "inspect_ok",
                  "on_failure": "menu"
                }
              },
              "disarm": {
                "check": {
                  "member": "choose",
                  "prompt": "Who disarms the trap?",
                  "check": "rules:dex_disarm",
                  "on_success": "disarmed",
                  "on_failure": "spring_trap"
                }
              },
              "disarmed": {
                "say": "Click. The needle is harmless.",
                "set": { "chest_trapped": "false" },
                "goto": "menu"
              },
              "spring_trap": {
                "say": "Snap! A poisoned needle pricks the thief!",
                "set": { "chest_trapped": "false" },
                "event": "camp:spring_poison_needle"
              },
              "open": {
                "branch": [
                  { "when": "campaign.var.chest_trapped", "goto": "spring_trap" }
                ],
                "goto": "claim_loot"
              },
              "claim_loot": {
                "say": "You lift the lid and gather the spoils.",
                "treasure": { "from_combat": true }
              },
              "leave": {
                "say": "You leave the chest untouched."
              }
            }
          }
        ]
        """,
        extraCampaignDefsJson: """
        [
          {
            "type": "loot-table",
            "id": "encounter_chest",
            "name": "Encounter Chest",
            "currency": "rules:gold",
            "amount": "20",
            "entries": [
              { "item": "rules:gem", "weight": 1 }
            ]
          },
          {
            "type": "encounter",
            "id": "goblin_ambush",
            "name": "Goblin Ambush",
            "loot_table": "camp:encounter_chest",
            "monsters": [
              { "monster": "rules:goblin", "count": "2" }
            ]
          }
        ]
        """);

        Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();

        // 1. Non-deferred combat automatically rolls encounter_chest (20g + 1 gem) + 2x goblin_pouch (20g + 2 unid potions).
        CampaignState autoState = CampaignRunner.NewState(set.Rules, campaign, CampaignRunner.StartingParty(set.Rules, campaign)!, seed: 5);
        CampaignRunner autoRunner = new(set.Rules, autoState);
        IReadOnlyList<PlayFact> autoFacts = autoRunner.RunEvent(set.Rules.Find(DefinitionTypes.Event, "camp:auto_fight", out _)!, DeterministicRandom.Shared);
        TreasureFact autoTreasure = Assert.Single(autoFacts.OfType<TreasureFact>());
        Assert.Equal(40m, autoTreasure.Amount);
        Assert.Equal(3, autoTreasure.Items.Count);
        Assert.Empty(autoState.PendingLootTables);

        // 2. Deferred combat queues encounter + defeated monster loot tables into PendingLootTables and chains to trapped_chest.
        CampaignState chestState = CampaignRunner.NewState(set.Rules, campaign, CampaignRunner.StartingParty(set.Rules, campaign)!, seed: 5);
        CampaignRunner chestRunner = new(set.Rules, chestState);
        IReadOnlyList<PlayFact> fightFacts = chestRunner.RunEvent(set.Rules.Find(DefinitionTypes.Event, "camp:chest_fight", out _)!, DeterministicRandom.Shared);
        Assert.Empty(fightFacts.OfType<TreasureFact>());
        Assert.Equal(3, chestState.PendingLootTables.Count); // encounter_chest + 2x goblin_pouch
        Assert.NotNull(chestState.PendingMenu);

        // PendingLootTables survives SaveFile round-trip!
        CampaignState reloaded = ReadSave(SaveFile.ToJson(chestState, set), set);
        Assert.Equal(3, reloaded.PendingLootTables.Count);
        CampaignRunner resumed = new(set.Rules, reloaded);

        // Choose 2 (Cast Reveal Trap) -> pick 3 (Mira) -> sets chest_known = true, spends 1 divine_2 slot.
        resumed.Execute("choose 2", DeterministicRandom.Shared);
        Assert.NotNull(reloaded.PendingCheck);
        IReadOnlyList<PlayFact> calfoFacts = resumed.Execute("choose 3", DeterministicRandom.Shared);
        Assert.Single(calfoFacts.OfType<SpellCastFact>());
        Assert.True(reloaded.Variables["chest_known"].Boolean);
        Assert.Equal(1m, reloaded.Party[2].Tracks["divine_2"].Current);

        // Choose 3 (Disarm) -> pick 2 (Pip, Dex 16 >= 15) -> disarmed cleanly!
        resumed.Execute("choose 3", DeterministicRandom.Shared);
        resumed.Execute("choose 2", DeterministicRandom.Shared);
        Assert.False(reloaded.Variables["chest_trapped"].Boolean);
        Assert.Equal(16m, reloaded.Party[1].Tracks["hit_points"].Current); // no trap triggered

        // Choose 4 (Open) -> claims all 3 deferred loot tables (40g + 1 gem + 2 unid Red Vials) and clears PendingLootTables.
        IReadOnlyList<PlayFact> openFacts = resumed.Execute("choose 4", DeterministicRandom.Shared);
        TreasureFact claimed = Assert.Single(openFacts.OfType<TreasureFact>());
        Assert.Equal(40m, claimed.Amount);
        Assert.Contains("Blue Gem", claimed.Items);
        Assert.Equal(2, claimed.Items.Count(name => name == "Red Vial"));
        Assert.Empty(reloaded.PendingLootTables);
    }

    [Fact]
    public void SecondRulesetClassicSupportsLootTablesAndMemberSelectedChecks()
    {
        string modulesRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "modules"));
        using TempModules temp = new();
        temp.Write("art/module.json", """
        {
          "format": 1,
          "id": "art",
          "version": "0.1.0",
          "kind": "assets",
          "title": "Test Art",
          "provenance": "Test fixture.",
          "requires": []
        }
        """);
        temp.Write("classic-chest/module.json", """
        {
          "format": 1,
          "id": "classic-chest",
          "version": "0.1.0",
          "kind": "campaign",
          "title": "Classic Chest Test",
          "provenance": "Test fixture.",
          "requires": [{ "id": "classic", "version": "^0.1.0" }, { "id": "art", "version": "^0.1.0" }]
        }
        """);
        temp.Write("classic-chest/npcs.json", """
        [
          {
            "type": "npc",
            "id": "alden",
            "character": {
              "name": "Alden",
              "race": "classic:human",
              "creation": "classic:standard",
              "levels": [{ "class": "classic:fighter", "gain": 8 }],
              "experience": 0,
              "attributes": { "str": 15, "dex": 10, "con": 14, "int": 10, "wis": 10, "cha": 10 },
              "tracks": { "hit_points": { "current": 8, "max": 8 }, "spells_1": { "current": 0 }, "spells_2": { "current": 0 }, "spells_3": { "current": 0 }, "spells_4": { "current": 0 }, "spells_5": { "current": 0 } },
              "balances": { "gold": 0 },
              "equipment": [],
              "conditions": []
            }
          },
          {
            "type": "npc",
            "id": "lyra",
            "character": {
              "name": "Lyra",
              "race": "classic:elf",
              "creation": "classic:standard",
              "levels": [{ "class": "classic:thief", "gain": 4 }],
              "experience": 0,
              "attributes": { "str": 10, "dex": 17, "con": 12, "int": 12, "wis": 10, "cha": 10 },
              "tracks": { "hit_points": { "current": 4, "max": 4 }, "spells_1": { "current": 0 }, "spells_2": { "current": 0 }, "spells_3": { "current": 0 }, "spells_4": { "current": 0 }, "spells_5": { "current": 0 } },
              "balances": { "gold": 0 },
              "equipment": [],
              "conditions": []
            }
          }
        ]
        """);
        temp.Write("classic-chest/campaign.json", """
        [
          {
            "type": "campaign",
            "id": "main",
            "name": "Classic Chest",
            "start": { "area": "vault", "entry": "start" },
            "party": { "min": 1, "max": 6 },
            "starting_party": ["alden", "lyra"]
          },
          {
            "type": "area",
            "id": "vault",
            "name": "Vault",
            "map": [
              "+--+",
              "|  |",
              "+--+"
            ],
            "entries": {
              "start": { "at": [0, 0], "facing": "north" }
            }
          },
          {
            "type": "loot-table",
            "id": "vault_chest",
            "name": "Vault Chest",
            "currency": "classic:gold",
            "amount": "50",
            "entries": [
              { "item": "classic:dagger", "weight": 1 }
            ]
          },
          {
            "type": "event",
            "id": "open_vault_chest",
            "kind": "check",
            "member": "choose",
            "prompt": "Who checks the vault chest?",
            "check": "classic:save_death",
            "on_success": "vault_spoils",
            "on_failure": "vault_spoils"
          },
          {
            "type": "event",
            "id": "vault_spoils",
            "kind": "treasure",
            "loot_table": "classic-chest:vault_chest"
          }
        ]
        """);

        ModuleSet set = ModuleLoader.Load(Path.Combine(temp.Root, "classic-chest"), [temp.Root, modulesRoot]);
        Assert.True(set.IsValid, string.Join("\n", set.Diagnostics.Select(d => d.ToString())));

        Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(set.Rules, campaign, CampaignRunner.StartingParty(set.Rules, campaign)!, seed: 3);
        CampaignRunner runner = new(set.Rules, state);
        runner.RunEvent(set.Rules.Find(DefinitionTypes.Event, "classic-chest:open_vault_chest", out _)!, DeterministicRandom.Shared);
        IReadOnlyList<PlayFact> facts = runner.Execute("choose 2", DeterministicRandom.Shared);
        Assert.Single(facts.OfType<SceneCheckFact>());
        TreasureFact loot = Assert.Single(facts.OfType<TreasureFact>());
        Assert.Equal(50m, loot.Amount);
        Assert.Equal(["Dagger"], loot.Items);
    }

    [Fact]
    public void ValidationRejectsCyclicAndMalformedLootTablesAndBadMemberSelectors()
    {
        using TempModules modules = new();
        WriteFixtureRuleset(modules);
        modules.Write("bad-loot/module.json", """
        {
          "format": 1,
          "id": "bad-loot",
          "version": "0.1.0",
          "kind": "campaign",
          "title": "Bad Loot Campaign",
          "provenance": "Test fixture.",
          "requires": [{ "id": "rules", "version": "^0.1.0" }, { "id": "art", "version": "^0.1.0" }]
        }
        """);
        modules.Write("bad-loot/bad.json", """
        [
          { "type": "campaign", "id": "main", "name": "Bad Loot", "start": { "area": "vault", "entry": "start" }, "party": { "min": 1, "max": 6 } },
          { "type": "area", "id": "vault", "name": "Vault", "map": ["+--+", "|  |", "+--+"], "entries": { "start": { "at": [0, 0], "facing": "north" } } },
          {
            "type": "loot-table",
            "id": "loop_a",
            "name": "Loop A",
            "entries": [{ "table": "bad-loot:loop_b", "weight": 1 }]
          },
          {
            "type": "loot-table",
            "id": "loop_b",
            "name": "Loop B",
            "entries": [{ "table": "bad-loot:loop_a", "weight": 1 }]
          },
          {
            "type": "loot-table",
            "id": "malformed",
            "name": "Malformed",
            "currency": "rules:gold",
            "entries": [
              { "item": "rules:potion", "table": "rules:gem_subtable", "weight": 0 }
            ]
          }
        ]
        """);

        ModuleSet badLoot = ModuleLoader.Load(Path.Combine(modules.Root, "bad-loot"), [modules.Root]);
        Assert.False(badLoot.IsValid);
        Assert.Contains(badLoot.Diagnostics, d => d.Rule == "loot-table.cycle");
        Assert.Contains(badLoot.Diagnostics, d => d.Rule == "loot-table.currency");
        Assert.Contains(badLoot.Diagnostics, d => d.Rule == "loot-table.entry");
        Assert.Contains(badLoot.Diagnostics, d => d.Rule == "loot-table.weight");

        modules.Write("bad-member/module.json", """
        {
          "format": 1,
          "id": "bad-member",
          "version": "0.1.0",
          "kind": "campaign",
          "title": "Bad Member Campaign",
          "provenance": "Test fixture.",
          "requires": [{ "id": "rules", "version": "^0.1.0" }, { "id": "art", "version": "^0.1.0" }]
        }
        """);
        modules.Write("bad-member/bad.json", """
        [
          {
            "type": "event",
            "id": "bad_check",
            "kind": "check",
            "member": "nobody",
            "check": "rules:always_pass"
          },
          {
            "type": "event",
            "id": "bad_effect",
            "kind": "effect",
            "member": "choose",
            "operations": [
              { "op": "damage", "track": "rules:hit_points", "amount": "1" }
            ]
          }
        ]
        """);

        ModuleSet badMember = ModuleLoader.Load(Path.Combine(modules.Root, "bad-member"), [modules.Root]);
        Assert.False(badMember.IsValid);
        Assert.Contains(badMember.Diagnostics, d => d.JsonPath?.EndsWith(".member") == true && d.Message.Contains("choose"));
        Assert.Contains(badMember.Diagnostics, d => d.JsonPath?.EndsWith(".member") == true && d.Message.Contains("selected"));
    }

    [Fact]
    public void DeferredChestLootSurvivesInterveningAlarmCombatAndSaveResume()
    {
        using TempModules modules = new();
        ModuleSet set = LoadCampaign(
            modules,
            """
            [
              {
                "type": "event",
                "id": "fight_a",
                "kind": "combat",
                "encounter": "camp:enc_a",
                "defer_loot": true,
                "on_win": "chest_menu"
              },
              {
                "type": "event",
                "id": "chest_menu",
                "kind": "menu",
                "text": "A trapped chest sits behind the fallen guard.",
                "options": [
                  { "label": "Force open (triggers alarm!)", "next": "alarm_fight" },
                  { "label": "Leave it" }
                ]
              },
              {
                "type": "event",
                "id": "alarm_fight",
                "kind": "combat",
                "encounter": "camp:enc_alarm",
                "on_win": "claim_chest"
              },
              {
                "type": "event",
                "id": "claim_chest",
                "kind": "treasure",
                "from_combat": true
              }
            ]
            """,
            """
            [
              {
                "type": "monster",
                "id": "alarm_rat",
                "name": "Alarm Rat",
                "xp": 10,
                "tracks": { "rules:hit_points": "4" },
                "actions": [{ "action": "rules:wait" }]
              },
              {
                "type": "encounter",
                "id": "enc_a",
                "name": "Vault Guard",
                "loot_table": "rules:gem_subtable",
                "monsters": [{ "monster": "camp:alarm_rat", "count": "1" }]
              },
              {
                "type": "encounter",
                "id": "enc_alarm",
                "name": "Alarm Patrol",
                "monsters": [{ "monster": "camp:alarm_rat", "count": "1" }]
              }
            ]
            """);

        Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).Single();
        CampaignState state = CampaignRunner.NewState(set.Rules, campaign, CampaignRunner.StartingParty(set.Rules, campaign)!, seed: 12);
        CampaignRunner runner = new(set.Rules, state);

        // 1. Win Combat A (defer_loot: true) -> queues enc_a's loot_table without awarding yet, pauses at chest_menu.
        runner.RunEvent(set.Rules.Find(DefinitionTypes.Event, "camp:fight_a", out _)!, DeterministicRandom.Shared);
        Assert.NotNull(state.PendingMenu);
        Assert.Single(state.PendingLootTables);
        Assert.Equal("rules:gem_subtable", state.PendingLootTables[0].QualifiedId);
        Assert.Equal(0m, state.Party.Sum(c => c.Balances["gold"]));

        // 2. Save and reload while the chest rewards are pending.
        CampaignState reloaded = ReadSave(SaveFile.ToJson(state, set), set);
        Assert.Single(reloaded.PendingLootTables);
        Assert.Equal("rules:gem_subtable", reloaded.PendingLootTables[0].QualifiedId);

        // 3. Trigger alarm trap -> wins intervening Combat B (no defer_loot, no loot_table) -> B.on_win claims A's chest!
        CampaignRunner resumed = new(set.Rules, reloaded);
        IReadOnlyList<PlayFact> alarmFacts = resumed.Execute("choose 1", DeterministicRandom.Shared);
        Assert.Contains(alarmFacts.OfType<FightFact>(), f => f.Encounter == "Alarm Patrol" && f.Outcome == FightOutcome.Won);
        Assert.Empty(reloaded.PendingLootTables);
        Assert.Equal(15m, reloaded.Party.Sum(c => c.Balances["gold"]));
        Assert.Equal(2, reloaded.Inventory.Copies.Count(c => c.Item.Id == "gem"));

        // 4. Running claim_chest again claims nothing (A's rewards were claimed exactly once).
        resumed.RunEvent(set.Rules.Find(DefinitionTypes.Event, "camp:claim_chest", out _)!, DeterministicRandom.Shared);
        Assert.Equal(15m, reloaded.Party.Sum(c => c.Balances["gold"]));
        Assert.Equal(2, reloaded.Inventory.Copies.Count(c => c.Item.Id == "gem"));

        // 5. Walking away from an unopened chest intentionally abandons its pending loot.
        resumed.RunEvent(set.Rules.Find(DefinitionTypes.Event, "camp:fight_a", out _)!, DeterministicRandom.Shared);
        Assert.Single(reloaded.PendingLootTables);
        resumed.Execute("choose 2", DeterministicRandom.Shared); // Leave it
        resumed.Execute("right", DeterministicRandom.Shared);
        resumed.Execute("forward", DeterministicRandom.Shared); // Move to next cell
        Assert.Empty(reloaded.PendingLootTables);
    }
}
