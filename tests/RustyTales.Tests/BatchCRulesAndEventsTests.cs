using System.Text;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Expressions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Tests;

/// <summary>
/// Batch C tests covering:
/// - #12101: training event optional per-member eligible expression + class_level(id)
/// - #12102: party_sum(expr) party-wide aggregate expression (Gold Box PARTYSTRENGTH)
/// - #12134: currency weight in carried_weight/currency_weight + balance()/party_balance()
/// - #12133: input_number and input_text event kinds with variable binding, validation, cancel &amp; save/resume
/// - #12158: single-member reward targeting (Studio #10), selected-member learn_spell (Studio #11),
///           and runtime grid mutations swap_objects + set_wall (Studio #5)
/// </summary>
public sealed class BatchCRulesAndEventsTests
{
    private static CampaignRunner StartCampaign(ModuleSet set, List<Character> party, ulong seed = 7)
    {
        Definition campaign = set.Rules!.OfType(DefinitionTypes.Campaign).First();
        CampaignState state = CampaignRunner.NewState(set.Rules!, campaign, party, seed);
        return new CampaignRunner(set.Rules!, state);
    }

    private static CampaignState RoundTripSave(CampaignState state, ModuleSet set)
    {
        string json = SaveFile.ToJson(state, set);
        List<ModuleDiagnostic> problems = [];
        CampaignState? loaded = SaveFile.Read(new ReadOnlyMemory<byte>(Encoding.UTF8.GetBytes(json)), "save.json", set, problems);
        Assert.Empty(problems);
        Assert.NotNull(loaded);
        return loaded!;
    }

    private static Character MakeHero(
        ModuleSet set,
        string name,
        string classId,
        int level = 1,
        string? secondClassId = null,
        int secondLevel = 0,
        decimal gold = 0,
        decimal xp = 0,
        int str = 14)
    {
        RuleSet rules = set.Rules!;
        Definition race = rules.OfType(DefinitionTypes.Race).First();
        Definition cls = rules.Find(DefinitionTypes.Class, classId, out _)!;
        Character character = new()
        {
            Name = name,
            Modules = Character.StampsOf(set),
            Race = race,
            Experience = xp,
        };
        character.Attributes["str"] = str;
        for (int i = 0; i < level; i++)
        {
            character.Levels.Add(new LevelTaken(cls, 6, []));
        }

        if (secondClassId is not null && secondLevel > 0)
        {
            Definition cls2 = rules.Find(DefinitionTypes.Class, secondClassId, out _)!;
            for (int i = 0; i < secondLevel; i++)
            {
                character.Levels.Add(new LevelTaken(cls2, 4, []));
            }
        }

        if (rules.Tracks.ContainsKey("hp"))
        {
            decimal maxHp = level * 6 + secondLevel * 4;
            character.Tracks["hp"] = new TrackValue { Current = maxHp, Max = maxHp };
        }

        if (gold > 0)
        {
            character.Balances["gold"] = gold;
        }

        return character;
    }

    private static void WriteCoreRuleset(TempModules scratch, string id = "batchc-rules")
    {
        scratch.Module("batchc-art", "assets");
        scratch.Write("batchc-art/assets.json", "[]");
        scratch.Module(id, "ruleset");
        scratch.Write($"{id}/rules.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 25, "default": 10 },
              { "type": "track", "id": "hp", "name": "Hit Points", "from_levels": true },
              { "type": "currency", "id": "gold", "name": "Gold", "weight": 0.1 },
              { "type": "currency", "id": "silver", "name": "Silver", "weight": 0.05 },
              { "type": "derived", "id": "coin_load", "name": "Coin Load", "value": "self.currency_weight", "show_on_sheet": true },
              { "type": "derived", "id": "total_load", "name": "Total Load", "value": "self.carried_weight", "show_on_sheet": true },
              { "type": "derived", "id": "gold_owned", "name": "Gold Owned", "value": "balance('gold')", "show_on_sheet": true },
              { "type": "derived", "id": "allowance_left", "name": "Allowance Left", "value": "self.str * 10 - self.carried_weight", "show_on_sheet": true },
              { "type": "race", "id": "human", "name": "Human" },
              {
                "type": "class", "id": "fighter", "name": "Fighter",
                "levels": [
                  { "xp": 0, "hp": "6" },
                  { "xp": 1000, "hp": "6" },
                  { "xp": 2000, "hp": "6" }
                ]
              },
              {
                "type": "class", "id": "cleric", "name": "Cleric",
                "spell_slots": [[2], [3], [4]],
                "levels": [
                  { "xp": 0, "hp": "4" },
                  { "xp": 1000, "hp": "4" },
                  { "xp": 2000, "hp": "4" }
                ]
              },
              {
                "type": "class", "id": "mage", "name": "Mage",
                "spell_slots": [[2], [3], [4]],
                "levels": [
                  { "xp": 0, "hp": "4" },
                  { "xp": 1000, "hp": "4" },
                  { "xp": 2000, "hp": "4" }
                ]
              },
              {
                "type": "class", "id": "thief", "name": "Thief",
                "levels": [
                  { "xp": 0, "hp": "4" },
                  { "xp": 1000, "hp": "4" },
                  { "xp": 2000, "hp": "4" }
                ]
              },
              {
                "type": "advancement", "id": "adv", "name": "Advancement",
                "kind": "experience",
                "experience": "class",
                "training": { "cost": "100", "currency": "gold", "days": "1" }
              },
              { "type": "item", "id": "sword", "name": "Short Sword", "kind": "weapon", "cost": 10, "currency": "gold", "weight": 5 },
              { "type": "item", "id": "torch", "name": "Torch", "kind": "gear", "cost": 1, "currency": "gold", "weight": 3 },
              {
                "type": "spell", "id": "spark", "name": "Spark",
                "range": "self", "duration": "instant", "area": "one", "casting_time": "1 action", "description": "A healing spark.",
                "lists": { "mage": 1 },
                "field": { "target": "self", "operations": [{ "op": "heal", "track": "hp", "amount": "1" }] }
              },
              {
                "type": "spell", "id": "firestorm", "name": "Firestorm",
                "range": "self", "duration": "instant", "area": "one", "casting_time": "1 action", "description": "High-level flame.",
                "lists": { "mage": 3 },
                "min_level": 3,
                "field": { "target": "self", "operations": [{ "op": "heal", "track": "hp", "amount": "2" }] }
              },
              {
                "type": "combat", "id": "fight", "name": "Fight",
                "track": "hp",
                "round_seconds": 6,
                "initiative_mode": "elective",
                "budget": [{ "id": "action", "per_turn": 1 }],
                "defeated": "self.hp <= 0",
                "dead": "self.hp <= -10"
              }
            ]
            """);
    }

    [Fact]
    public void TrainingEligible_FiltersMembersWithClassLevel_AndRefusesNonMatching()
    {
        using TempModules scratch = new();
        WriteCoreRuleset(scratch);
        string campDir = scratch.Module("train-camp", "campaign", requires: """{ "id": "batchc-rules", "version": "^0.1.0" }, { "id": "batchc-art", "version": "^0.1.0" }""");
        scratch.Write("train-camp/campaign.json", """
            [
              {
                "type": "event", "id": "cleric_hall", "kind": "training",
                "text": "Cleric & Fighter Hall.",
                "eligible": "class_level('cleric') > 0 or class_level('fighter') > 0"
              },
              {
                "type": "event", "id": "cleric_only_hall", "kind": "training",
                "text": "Cleric Sanctuary.",
                "eligible": "class_level('batchc-rules:cleric') > 0"
              },
              {
                "type": "event", "id": "wrong_module_hall", "kind": "training",
                "text": "Foreign Cleric Hall.",
                "eligible": "class_level('other:cleric') > 0"
              },
              {
                "type": "event", "id": "open_hall", "kind": "training",
                "text": "Open Hall."
              },
              {
                "type": "character", "id": "vex", "name": "Vex",
                "race": "batchc-rules:human",
                "stats": { "str": 14 },
                "vitals": { "tracks": { "hp": { "current": 6, "max": 6 } } },
                "progression": { "levels": [{ "class": "batchc-rules:thief", "gain": 6 }], "experience": 1500 },
                "belongings": { "balances": { "gold": 500 } }
              },
              {
                "type": "character", "id": "bram", "name": "Bram",
                "race": "batchc-rules:human",
                "stats": { "str": 14 },
                "vitals": { "tracks": { "hp": { "current": 10, "max": 10 } } },
                "progression": {
                  "levels": [
                    { "class": "batchc-rules:fighter", "gain": 6 },
                    { "class": "batchc-rules:cleric", "gain": 4 }
                  ],
                  "experience": 2500
                },
                "belongings": { "balances": { "gold": 500 } }
              },
              {
                "type": "area", "id": "hall", "name": "Hall",
                "map": ["+--+--+--+", "|        |", "+--+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } },
                "cells": [
                  { "at": [1, 0], "event": "cleric_only_hall" },
                  { "at": [2, 0], "event": "open_hall" }
                ]
              },
              {
                "type": "campaign", "id": "tale", "name": "Tale",
                "party": { "min": 1, "max": 4 },
                "starting_party": ["vex", "bram"],
                "start": { "area": "hall", "entry": "start" }
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        Character thief = MakeHero(set, "Vex", "thief", level: 1, gold: 500, xp: 1500);
        Character clericFighter = MakeHero(set, "Bram", "fighter", level: 1, secondClassId: "cleric", secondLevel: 1, gold: 500, xp: 2500);
        CampaignRunner runner = StartCampaign(set, [thief, clericFighter]);

        // R12101-2: qualified class_level must match module qualifier, not only local ID.
        Definition wrongModuleHall = set.Rules!.Find(DefinitionTypes.Event, "wrong_module_hall", out _)!;
        TrainingDomain.StateOf(runner.State.Domains).Open = wrongModuleHall;
        TextFact wrongSnap = runner.Trainer.Snapshot()!;
        Assert.Contains("[1] Vex:", wrongSnap.Text);
        Assert.Contains("[2] Bram:", wrongSnap.Text);
        Assert.Equal(2, wrongSnap.Text.Split("(ineligible)").Length - 1);
        Assert.Contains(runner.Execute("train 2 --class cleric", DeterministicRandom.Shared), f => f is RefusedFact);

        // Matching qualified secondary class admits Bram while refusing Vex.
        Definition clericOnlyHall = set.Rules!.Find(DefinitionTypes.Event, "cleric_only_hall", out _)!;
        TrainingDomain.StateOf(runner.State.Domains).Open = clericOnlyHall;
        TextFact snap = runner.Trainer.Snapshot()!;
        Assert.Contains("[1] Vex:", snap.Text);
        Assert.Contains("(ineligible)", snap.Text);
        Assert.Contains("[2] Bram:", snap.Text);
        Assert.Contains("(ready)", snap.Text);

        // Non-matching member refused without spending gold or time
        List<PlayFact> refused = runner.Execute("train 1", DeterministicRandom.Shared);
        RefusedFact refusal = Assert.Single(refused.OfType<RefusedFact>());
        Assert.Contains("not eligible", refusal.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, runner.State.Party[0].Level);
        Assert.Equal(1000, runner.State.Party.Sum(c => c.Balances["gold"]));
        Assert.Equal(0, runner.State.ElapsedDays);

        // Matching multi-class member trains cleanly
        List<PlayFact> trained = runner.Execute("train 2 --class cleric", DeterministicRandom.Shared);
        Assert.DoesNotContain(trained, f => f is RefusedFact);
        Assert.Equal(3, runner.State.Party[1].Level);
        Assert.Equal(900, runner.State.Party.Sum(c => c.Balances["gold"]));
        Assert.Equal(1, runner.State.ElapsedDays);

        // Trainer without eligible still allows the thief
        Definition openHall = set.Rules!.Find(DefinitionTypes.Event, "open_hall", out _)!;
        TrainingDomain.StateOf(runner.State.Domains).Open = openHall;
        TextFact openSnap = runner.Trainer.Snapshot()!;
        Assert.DoesNotContain("(ineligible)", openSnap.Text);
        List<PlayFact> thiefTrained = runner.Execute("train 1", DeterministicRandom.Shared);
        Assert.DoesNotContain(thiefTrained, f => f is RefusedFact);
        Assert.Equal(2, runner.State.Party[0].Level);

        // R12101-1: golden tales play transcript stepping into the secondary-class-restricted hall and open hall.
        scratch.Write("train.script", """
            east
            train 1
            train 2 --class cleric
            leave
            east
            train 1
            leave
            """);
        Golden.Verify("training-eligible.txt", CliTranscript.Run(scratch.Root,
            ["play", "--campaign", campDir, "--seed", "7", "--script", "train.script"]));
    }

    [Fact]
    public void PartySum_ComputesGoldBoxPartyStrength_WithMulticlassAndDeadMembers_AndBranchesThreshold()
    {
        using TempModules scratch = new();
        scratch.Module("strength-art", "assets");
        string rulesDir = scratch.Module("strength-rules", "ruleset");
        scratch.Write("strength-rules/rules.json", """
            [
              { "type": "currency", "id": "gold", "name": "Gold" },
              { "type": "attribute", "id": "thac0", "name": "THAC0", "min": 1, "max": 25 },
              { "type": "attribute", "id": "ac", "name": "AC", "min": -10, "max": 10 },
              { "type": "track", "id": "hp", "name": "Hit Points", "min": -10, "max": "10", "from_levels": true },
              { "type": "race", "id": "human", "name": "Human" },
              { "type": "class", "id": "fighter", "name": "Fighter", "levels": [{ "xp": 0, "hp": "10" }, { "xp": 1000, "hp": "10" }] },
              { "type": "class", "id": "cleric", "name": "Cleric", "levels": [{ "xp": 0, "hp": "6" }, { "xp": 1000, "hp": "6" }, { "xp": 2000, "hp": "6" }] },
              { "type": "class", "id": "mage", "name": "Mage", "levels": [{ "xp": 0, "hp": "4" }, { "xp": 1000, "hp": "4" }, { "xp": 2000, "hp": "4" }] },
              { "type": "combat", "id": "fight", "name": "Fight", "track": "hp", "round_seconds": 6, "initiative_mode": "elective", "budget": [{ "id": "action", "per_turn": 1 }], "defeated": "self.hp <= 0", "dead": "self.hp <= -10" }
            ]
            """);

        // Full Gold Box PARTYSTRENGTH expression: biased THAC0 (*5), max HP, biased AC (*5), cleric (*4), mage (*8), skipping dead members.
        const string strengthExpr = "floor(party_sum(if self.dead then 0 else (20 - self.thac0) * 5 + self.max_hp + (10 - self.ac) * 5 + class_level('cleric') * 4 + class_level('mage') * 8) / 10)";

        string partialCampDir = scratch.Module("strength-partial", "campaign", requires: """{ "id": "strength-rules", "version": "^0.1.0" }, { "id": "strength-art", "version": "^0.1.0" }""");
        scratch.Write("strength-partial/campaign.json", $$"""
            [
              { "type": "variable", "id": "tier", "value_type": "text", "initial": "'none'" },
              { "type": "variable", "id": "score", "value_type": "number", "initial": "0" },
              {
                "type": "character", "id": "aric", "name": "Aric",
                "race": "strength-rules:human",
                "stats": { "thac0": 18, "ac": 6 },
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "progression": {
                  "levels": [
                    { "class": "strength-rules:fighter", "gain": 6 },
                    { "class": "strength-rules:fighter", "gain": 5 },
                    { "class": "strength-rules:cleric", "gain": 3 },
                    { "class": "strength-rules:cleric", "gain": 3 },
                    { "class": "strength-rules:cleric", "gain": 3 }
                  ]
                }
              },
              {
                "type": "character", "id": "bram", "name": "Bram",
                "race": "strength-rules:human",
                "stats": { "thac0": 19, "ac": 8 },
                "vitals": { "tracks": { "hp": { "current": 10, "max": 10 } } },
                "progression": { "levels": [{ "class": "strength-rules:fighter", "gain": 10 }] }
              },
              {
                "type": "event", "id": "record_and_check", "kind": "set",
                "variable": "score", "value": "{{strengthExpr}}",
                "next": "check_strength"
              },
              {
                "type": "event", "id": "check_strength", "kind": "branch",
                "branches": [
                  { "when": "{{strengthExpr}} >= 8", "next": "strong_party" }
                ],
                "otherwise": "weak_party"
              },
              { "type": "event", "id": "strong_party", "kind": "text", "text": "COMMISSION:STRONG", "next": "set_strong" },
              { "type": "event", "id": "set_strong", "kind": "set", "variable": "tier", "value": "'strong'" },
              { "type": "event", "id": "weak_party", "kind": "text", "text": "COMMISSION:WEAK", "next": "set_weak" },
              { "type": "event", "id": "set_weak", "kind": "set", "variable": "tier", "value": "'weak'" },
              {
                "type": "event", "id": "slay_bram", "kind": "effect",
                "member": 2,
                "operations": [{ "op": "kill" }]
              },
              {
                "type": "area", "id": "plaza", "name": "Plaza",
                "map": ["+--+--+--+", "|        |", "+--+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } },
                "cells": [
                  { "at": [1, 0], "event": "record_and_check", "once": false },
                  { "at": [2, 0], "event": "slay_bram", "once": true }
                ]
              },
              {
                "type": "campaign", "id": "tale", "name": "Partial Strength Tale",
                "party": { "min": 1, "max": 4 },
                "starting_party": ["aric", "bram"],
                "start": { "area": "plaza", "entry": "start" }
              }
            ]
            """);

        // Full 4-member roster campaign verifying all 4 slots (Aric 62 + Bram 25 + Lyra 51 + Dara 42 = 180 -> 18).
        string fullCampDir = scratch.Module("strength-full", "campaign", requires: """{ "id": "strength-rules", "version": "^0.1.0" }, { "id": "strength-art", "version": "^0.1.0" }""");
        scratch.Write("strength-full/campaign.json", $$"""
            [
              { "type": "variable", "id": "score", "value_type": "number", "initial": "0" },
              {
                "type": "character", "id": "aric", "name": "Aric",
                "race": "strength-rules:human",
                "stats": { "thac0": 18, "ac": 6 },
                "vitals": { "tracks": { "hp": { "current": 20, "max": 20 } } },
                "progression": {
                  "levels": [
                    { "class": "strength-rules:fighter", "gain": 6 },
                    { "class": "strength-rules:fighter", "gain": 5 },
                    { "class": "strength-rules:cleric", "gain": 3 },
                    { "class": "strength-rules:cleric", "gain": 3 },
                    { "class": "strength-rules:cleric", "gain": 3 }
                  ]
                }
              },
              {
                "type": "character", "id": "bram", "name": "Bram",
                "race": "strength-rules:human",
                "stats": { "thac0": 19, "ac": 8 },
                "vitals": { "tracks": { "hp": { "current": 10, "max": 10 } } },
                "progression": { "levels": [{ "class": "strength-rules:fighter", "gain": 10 }] }
              },
              {
                "type": "character", "id": "lyra", "name": "Lyra",
                "race": "strength-rules:human",
                "stats": { "thac0": 19, "ac": 8 },
                "vitals": { "tracks": { "hp": { "current": 12, "max": 12 } } },
                "progression": {
                  "levels": [
                    { "class": "strength-rules:mage", "gain": 4 },
                    { "class": "strength-rules:mage", "gain": 4 },
                    { "class": "strength-rules:mage", "gain": 4 }
                  ]
                }
              },
              {
                "type": "character", "id": "dara", "name": "Dara",
                "race": "strength-rules:human",
                "stats": { "thac0": 19, "ac": 7 },
                "vitals": { "tracks": { "hp": { "current": 14, "max": 14 } } },
                "progression": {
                  "levels": [
                    { "class": "strength-rules:cleric", "gain": 7 },
                    { "class": "strength-rules:cleric", "gain": 7 }
                  ]
                }
              },
              {
                "type": "event", "id": "record_and_check", "kind": "set",
                "variable": "score", "value": "{{strengthExpr}}",
                "next": "check_full"
              },
              {
                "type": "event", "id": "check_full", "kind": "branch",
                "branches": [
                  { "when": "{{strengthExpr}} == 18", "next": "grand_party" }
                ],
                "otherwise": "not_grand"
              },
              { "type": "event", "id": "grand_party", "kind": "text", "text": "COMMISSION:GRAND_18" },
              { "type": "event", "id": "not_grand", "kind": "text", "text": "COMMISSION:OTHER" },
              {
                "type": "area", "id": "plaza", "name": "Plaza",
                "map": ["+--+--+", "|     |", "+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } },
                "cells": [{ "at": [1, 0], "event": "record_and_check", "once": false }]
              },
              {
                "type": "campaign", "id": "tale", "name": "Full Strength Tale",
                "party": { "min": 1, "max": 4 },
                "starting_party": ["aric", "bram", "lyra", "dara"],
                "start": { "area": "plaza", "entry": "start" }
              }
            ]
            """);

        // Verify exact score math on partial roster (Aric 62 + Bram 25 = 87 -> floor(87/10) = 8; without Aric's secondary cleric +12 it would be 7 < 8!)
        ModuleSet partialSet = ModuleLoader.Load(partialCampDir, [scratch.Root]);
        Assert.True(partialSet.IsValid, string.Join(Environment.NewLine, partialSet.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));
        Definition partialCamp = partialSet.Rules!.OfType(DefinitionTypes.Campaign).Single();
        CampaignRunner partialRunner = new(partialSet.Rules!, CampaignRunner.NewState(partialSet.Rules!, partialCamp, CampaignRunner.StartingParty(partialSet.Rules!, partialCamp)!, seed: 7));
        partialRunner.Execute("east", DeterministicRandom.Shared);
        Assert.Equal(8m, partialRunner.State.Variables["score"].Number);
        Assert.Equal("strong", partialRunner.State.Variables["tier"].Text);

        // Authored kill event drops Bram (25), leaving Aric (62 -> floor(62/10) = 6 < 8 => weak)
        partialRunner.Execute("east", DeterministicRandom.Shared);
        partialRunner.Execute("west", DeterministicRandom.Shared);
        Assert.Equal(6m, partialRunner.State.Variables["score"].Number);
        Assert.Equal("weak", partialRunner.State.Variables["tier"].Text);

        // R12102-1: Deterministic seeded `tales play` runs exercising both threshold outcomes (and full 4-member roster = 18).
        scratch.Write("both-sides.script", "east\neast\nwest\n");
        string partialTranscript = CliTranscript.Run(scratch.Root,
            ["play", "--campaign", partialCampDir, "--seed", "7", "--script", "both-sides.script"]);
        int strongIdx = partialTranscript.IndexOf("COMMISSION:STRONG", StringComparison.Ordinal);
        int weakIdx = partialTranscript.IndexOf("COMMISSION:WEAK", StringComparison.Ordinal);
        Assert.True(strongIdx >= 0 && weakIdx > strongIdx, partialTranscript);

        scratch.Write("full.script", "east\n");
        string fullTranscript = CliTranscript.Run(scratch.Root,
            ["play", "--campaign", fullCampDir, "--seed", "7", "--script", "full.script"]);
        Assert.Contains("COMMISSION:GRAND_18", fullTranscript, StringComparison.Ordinal);
    }

    [Fact]
    public void CurrencyWeight_IncludedInCarriedWeight_AndBalancesReadableInExpressions_WithSaveRoundTrip()
    {
        using TempModules scratch = new();
        WriteCoreRuleset(scratch);
        string campDir = scratch.Module("coin-camp", "campaign", requires: """{ "id": "batchc-rules", "version": "^0.1.0" }, { "id": "batchc-art", "version": "^0.1.0" }""");
        scratch.Write("coin-camp/campaign.json", """
            [
              { "type": "variable", "id": "rich", "value_type": "boolean", "initial": "false" },
              { "type": "variable", "id": "after_give_gold", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "after_give_coin_wt", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "after_give_carried_wt", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "after_take_gold", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "after_take_coin_wt", "value_type": "number", "initial": "0" },
              {
                "type": "event", "id": "check_wealth", "kind": "branch",
                "branches": [
                  { "when": "party_balance('gold') >= 150", "next": "mark_rich" }
                ]
              },
              { "type": "event", "id": "mark_rich", "kind": "set", "variable": "rich", "value": "true" },
              {
                "type": "event", "id": "same_list_coins", "kind": "effect",
                "member": 1,
                "operations": [
                  { "op": "give_currency", "currency": "batchc-rules:gold", "amount": "100", "to": "self" },
                  { "op": "set_variable", "variable": "after_give_gold", "value": "balance('gold')" },
                  { "op": "set_variable", "variable": "after_give_coin_wt", "value": "self.currency_weight" },
                  { "op": "set_variable", "variable": "after_give_carried_wt", "value": "self.carried_weight" },
                  { "op": "take_currency", "currency": "batchc-rules:gold", "amount": "40" },
                  { "op": "set_variable", "variable": "after_take_gold", "value": "balance('gold')" },
                  { "op": "set_variable", "variable": "after_take_coin_wt", "value": "self.currency_weight" }
                ]
              },
              {
                "type": "area", "id": "vault", "name": "Vault",
                "map": ["+--+--+--+", "|        |", "+--+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } },
                "cells": [
                  { "at": [1, 0], "event": "check_wealth" },
                  { "at": [2, 0], "event": "same_list_coins" }
                ]
              },
              {
                "type": "campaign", "id": "tale", "name": "Tale",
                "party": { "min": 1, "max": 6 },
                "start": { "area": "vault", "entry": "start" }
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        Character hero1 = MakeHero(set, "Tarn", "fighter", level: 1, gold: 100, str: 10);
        hero1.Balances["silver"] = 40; // 40 * 0.05 = 2.0 weight; 100 * 0.1 = 10.0 weight => currency_weight = 12.0
        hero1.Equipment.Add(set.Rules!.Find(DefinitionTypes.Item, "sword", out _)!); // weight 5
        hero1.Pack.Add(ItemCopy.Default(set.Rules!.Find(DefinitionTypes.Item, "torch", out _)!)); // weight 3

        Character hero2 = MakeHero(set, "Nia", "cleric", level: 1, gold: 60);

        // Verify CharacterSheet derived stats read currency_weight, carried_weight, and balance('gold')
        List<SheetStat> stats = CharacterSheet.Stats(set.Rules!, hero1);
        Assert.Equal(12m, stats.Single(s => s.Id == "coin_load").Value!.Value.Number);
        Assert.Equal(20m, stats.Single(s => s.Id == "total_load").Value!.Value.Number);
        Assert.Equal(100m, stats.Single(s => s.Id == "gold_owned").Value!.Value.Number);
        Assert.Equal(80m, stats.Single(s => s.Id == "allowance_left").Value!.Value.Number);

        // Verify party_balance('gold') in campaign expression (100 + 60 = 160 >= 150)
        CampaignRunner runner = StartCampaign(set, [hero1, hero2]);
        runner.Execute("east", DeterministicRandom.Shared);
        Assert.True(runner.State.Variables["rich"].Boolean);

        // Save and reload round-trip preserves balances and computed carried_weight (5 equipped sword + 12 coins = 17; shared-inventory ruleset moves pack items to State.Inventory)
        CampaignState reloaded = RoundTripSave(runner.State, set);
        Character reloadedHero1 = reloaded.Party[0];
        Assert.Equal(100m, reloadedHero1.Balances["gold"]);
        Assert.Equal(40m, reloadedHero1.Balances["silver"]);
        List<SheetStat> reloadedStats = CharacterSheet.Stats(set.Rules!, reloadedHero1);
        Assert.Equal(12m, reloadedStats.Single(s => s.Id == "coin_load").Value!.Value.Number);
        Assert.Equal(17m, reloadedStats.Single(s => s.Id == "total_load").Value!.Value.Number);

        // R12134-1: same-list currency ops refresh self/target balances and carried_weight immediately before the effect returns.
        Character freshHero = MakeHero(set, "Orrin", "fighter", level: 1, gold: 0, str: 10);
        freshHero.Equipment.Add(set.Rules!.Find(DefinitionTypes.Item, "sword", out _)!); // weight 5
        CampaignRunner freshRunner = StartCampaign(set, [freshHero]);
        freshRunner.Execute("east", DeterministicRandom.Shared);
        freshRunner.Execute("east", DeterministicRandom.Shared);
        Assert.Equal(100m, freshRunner.State.Variables["after_give_gold"].Number);
        Assert.Equal(10m, freshRunner.State.Variables["after_give_coin_wt"].Number);
        Assert.Equal(15m, freshRunner.State.Variables["after_give_carried_wt"].Number);
        Assert.Equal(60m, freshRunner.State.Variables["after_take_gold"].Number);
        Assert.Equal(6m, freshRunner.State.Variables["after_take_coin_wt"].Number);
    }

    [Fact]
    public void InputNumberAndInputText_ValidateBindPersistAndChain_WithCancelAndSaveResume()
    {
        using TempModules scratch = new();
        WriteCoreRuleset(scratch);
        string campDir = scratch.Module("input-camp", "campaign", requires: """{ "id": "batchc-rules", "version": "^0.1.0" }, { "id": "batchc-art", "version": "^0.1.0" }""");
        scratch.Write("input-camp/campaign.json", """
            [
              { "type": "variable", "id": "wager", "value_type": "number", "initial": "0" },
              { "type": "variable", "id": "inscription", "value_type": "text", "initial": "''" },
              { "type": "variable", "id": "outcome", "value_type": "text", "initial": "'none'" },
              {
                "type": "event", "id": "ask_wager", "kind": "input_number",
                "text": "How many?", "bind": "wager", "min": 0, "max": 99, "default": 12,
                "next": "branch_wager", "on_cancel": "cancelled_evt"
              },
              {
                "type": "event", "id": "branch_wager", "kind": "branch",
                "branches": [
                  { "when": "campaign.var.wager >= 50", "next": "high_wager" }
                ],
                "otherwise": "low_wager"
              },
              { "type": "event", "id": "high_wager", "kind": "set", "variable": "outcome", "value": "'high'" },
              { "type": "event", "id": "low_wager", "kind": "set", "variable": "outcome", "value": "'low'" },
              {
                "type": "character", "id": "ada", "name": "Ada",
                "race": "batchc-rules:human",
                "stats": { "str": 14 },
                "vitals": { "tracks": { "hp": { "current": 6, "max": 6 } } },
                "progression": { "levels": [{ "class": "batchc-rules:fighter", "gain": 6 }] }
              },
              {
                "type": "event", "id": "ask_name", "kind": "input_text",
                "text": "Inscribe a name:", "bind": "inscription", "max_length": 10,
                "next": "branch_name", "on_cancel": "cancelled_evt"
              },
              {
                "type": "event", "id": "branch_name", "kind": "branch",
                "branches": [
                  { "when": "campaign.var.inscription == 'Gate #2'", "next": "named_gate2" }
                ],
                "otherwise": "named_evt"
              },
              { "type": "event", "id": "named_gate2", "kind": "text", "text": "INSCRIPTION:GATE2", "next": "named_evt" },
              { "type": "event", "id": "named_evt", "kind": "set", "variable": "outcome", "value": "'named'" },
              { "type": "event", "id": "cancelled_evt", "kind": "set", "variable": "outcome", "value": "'cancelled'" },
              {
                "type": "area", "id": "room", "name": "Room",
                "map": ["+--+--+--+--+", "|           |", "+--+--+--+--+"],
                "entries": { "start": { "at": [0, 0], "facing": "east" } },
                "cells": [
                  { "at": [1, 0], "event": "ask_wager", "once": false },
                  { "at": [2, 0], "event": "ask_name", "once": false }
                ]
              },
              {
                "type": "campaign", "id": "tale", "name": "Tale",
                "party": { "min": 1, "max": 6 },
                "starting_party": ["ada"],
                "start": { "area": "room", "entry": "start" }
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        CampaignRunner runner = StartCampaign(set, [MakeHero(set, "Ada", "fighter")]);

        // Step to input_number
        List<PlayFact> openNum = runner.Execute("east", DeterministicRandom.Shared);
        PromptFact numPrompt = Assert.Single(openNum.OfType<PromptFact>());
        Assert.Equal("number", numPrompt.InputMode);
        Assert.Equal(0, numPrompt.Min);
        Assert.Equal(99, numPrompt.Max);
        Assert.Equal("12", numPrompt.DefaultValue);
        Assert.True(runner.IsAwaitingInput());

        // Save/resume while waiting on input_number
        CampaignState loaded = RoundTripSave(runner.State, set);
        Assert.Equal("input-camp:ask_wager", loaded.PendingPrompt?.QualifiedId);
        runner = new CampaignRunner(set.Rules!, loaded);

        // Invalid inputs are refused without dropping the wait
        Assert.Single(runner.Execute("answer notanumber", DeterministicRandom.Shared).OfType<RefusedFact>());
        Assert.Single(runner.Execute("answer 150", DeterministicRandom.Shared).OfType<RefusedFact>());
        Assert.Single(runner.Execute("answer -1", DeterministicRandom.Shared).OfType<RefusedFact>());
        Assert.True(runner.IsAwaitingInput());

        // Valid integer binds variable and chains to branch
        List<PlayFact> accepted = runner.Execute("answer 75", DeterministicRandom.Shared);
        Assert.Single(accepted.OfType<AnsweredFact>(), a => a.Matched && a.Answer == "75");
        Assert.False(runner.IsAwaitingInput());
        Assert.Equal(75m, runner.State.Variables["wager"].Number);
        Assert.Equal("high", runner.State.Variables["outcome"].Text);

        // Step to input_text
        List<PlayFact> openText = runner.Execute("east", DeterministicRandom.Shared);
        PromptFact textPrompt = Assert.Single(openText.OfType<PromptFact>());
        Assert.Equal("text", textPrompt.InputMode);
        Assert.Equal(10, textPrompt.MaxLength);

        // Too-long text refused while keeping prompt open
        Assert.Single(runner.Execute("answer 12345678901", DeterministicRandom.Shared).OfType<RefusedFact>());
        Assert.True(runner.IsAwaitingInput());

        // Valid text binds variable and chains to next
        List<PlayFact> textAccepted = runner.Execute("answer Starblade", DeterministicRandom.Shared);
        Assert.Single(textAccepted.OfType<AnsweredFact>(), a => a.Matched && a.Answer == "Starblade");
        Assert.Equal("Starblade", runner.State.Variables["inscription"].Text);
        Assert.Equal("named", runner.State.Variables["outcome"].Text);

        // Step back to ask_wager and cancel
        runner.Execute("west", DeterministicRandom.Shared);
        Assert.True(runner.IsAwaitingInput());
        List<PlayFact> cancelled = runner.Execute("cancel", DeterministicRandom.Shared);
        Assert.Single(cancelled.OfType<AnsweredFact>(), a => a.Cancelled);
        Assert.False(runner.IsAwaitingInput());
        Assert.Equal("cancelled", runner.State.Variables["outcome"].Text);

        // R12133-3: Escaped quoted text preserves literal quotes and repeated spaces verbatim through SplitWords and max_length validation.
        runner.Execute("east", DeterministicRandom.Shared);
        Assert.Single(runner.Execute("answer \"A \\\"B\\\"  1234\"", DeterministicRandom.Shared).OfType<RefusedFact>());
        Assert.True(runner.IsAwaitingInput());
        List<PlayFact> quotedAccepted = runner.Execute("answer \"A \\\"B\\\"  C\"", DeterministicRandom.Shared);
        Assert.Single(quotedAccepted.OfType<AnsweredFact>(), a => a.Matched && a.Answer == "A \"B\"  C");
        Assert.Equal("A \"B\"  C", runner.State.Variables["inscription"].Text);

        // R12133-1: Headless `tales play --script` preserves literal `#` inside quoted answers while stripping trailing comments,
        // and bare `answer` accepts the authored default on input_number.
        scratch.Write("input.script", """
            east # step to ask_wager
            answer # accept default 12
            east # step to ask_name
            answer "Gate #2" # trailing comment after quoted #
            """);
        string scriptOut = CliTranscript.Run(scratch.Root,
            ["play", "--campaign", campDir, "--seed", "7", "--script", "input.script"]);
        Assert.Contains("INSCRIPTION:GATE2", scriptOut, StringComparison.Ordinal);
        Assert.Contains("12", scriptOut, StringComparison.Ordinal);
    }

    [Fact]
    public void SingleMemberRewards_SelectedLearnSpell_AndRuntimeGridMutations_SwapObjectsAndSetWall()
    {
        using TempModules scratch = new();
        WriteCoreRuleset(scratch);
        string campDir = scratch.Module("xeen-camp", "campaign", requires: """{ "id": "batchc-rules", "version": "^0.1.0" }, { "id": "batchc-art", "version": "^0.1.0" }""");
        scratch.Write("xeen-camp/campaign.json", """
            [
              {
                "type": "event", "id": "grant_selected", "kind": "effect", "member": 1,
                "operations": [
                  { "op": "give_xp", "amount": "250", "member": "selected" },
                  { "op": "give_currency", "currency": "batchc-rules:gold", "amount": "75", "member": "selected" },
                  { "op": "give_item", "item": "batchc-rules:torch", "member": "selected" },
                  { "op": "alter_stat", "stat": "str", "amount": "2", "member": "selected" },
                  { "op": "learn_spell", "spell": "batchc-rules:spark", "member": "selected" }
                ]
              },
              {
                "type": "event", "id": "grant_bypass_and_random", "kind": "effect", "member": 1,
                "operations": [
                  { "op": "learn_spell", "spell": "batchc-rules:spark", "member": "selected", "bypass_checks": true },
                  { "op": "give_currency", "currency": "batchc-rules:gold", "amount": "10", "member": "random" },
                  { "op": "set_stat", "stat": "str", "value": "18", "member": "first_eligible" }
                ]
              },
              {
                "type": "event", "id": "mutate_grid", "kind": "effect", "member": 1,
                "operations": [
                  { "op": "swap_objects", "first": "statue_a", "second": "statue_b" },
                  { "op": "set_wall", "at": [0, 0], "facing": "east", "edge": "open" }
                ]
              },
              {
                "type": "event", "id": "shrine_menu", "kind": "menu",
                "text": "Shrine actions:",
                "options": [
                  { "label": "Grant selected", "next": "grant_selected" },
                  { "label": "Grant bypass & random", "next": "grant_bypass_and_random" },
                  { "label": "Mutate grid", "next": "mutate_grid" }
                ]
              },
              {
                "type": "area", "id": "shrine", "name": "Shrine",
                "map": [
                  "+--+--+--+--+",
                  "|  |        |",
                  "+--+--+--+--+"
                ],
                "entries": { "start": { "at": [0, 0], "facing": "east" } },
                "objects": [
                  { "id": "statue_a", "name": "Statue A", "kind": "statue", "at": [2, 0], "blocking": true },
                  { "id": "statue_b", "name": "Statue B", "kind": "statue", "at": [3, 0], "blocking": true }
                ]
              },
              {
                "type": "campaign", "id": "tale", "name": "Tale",
                "party": { "min": 1, "max": 6 },
                "start": { "area": "shrine", "entry": "start" }
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root]);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        Character fighter = MakeHero(set, "Kael", "fighter", level: 1, str: 12);
        Character mage = MakeHero(set, "Mira", "mage", level: 1, str: 10);
        CampaignRunner runner = StartCampaign(set, [fighter, mage], seed: 42);
        Definition shrineMenu = set.Rules!.Find(DefinitionTypes.Event, "shrine_menu", out _)!;

        // Select Mira (mage) and trigger grant_selected via menu choice 1
        runner.State.SelectedMember = 2;
        runner.State.PendingMenu = shrineMenu;
        List<PlayFact> facts = runner.Execute("choose 1", DeterministicRandom.Shared);

        Assert.Equal(0m, runner.State.Party[0].Experience);
        Assert.Equal(250m, runner.State.Party[1].Experience);
        Assert.Equal(0m, runner.State.Party[0].Balances.GetValueOrDefault("gold"));
        Assert.Equal(75m, runner.State.Party[1].Balances.GetValueOrDefault("gold"));
        Assert.Equal(12m, runner.State.Party[0].Attributes["str"]);
        Assert.Equal(12m, runner.State.Party[1].Attributes["str"]);
        Assert.Contains(runner.State.Party[1].Spells, s => s.Id == "spark");
        Assert.Contains(facts.OfType<TextFact>(), t => t.Text.Contains("Mira receives 75 Gold", StringComparison.Ordinal));
        Assert.Contains(facts.OfType<TextFact>(), t => t.Text.Contains("Mira learns Spark", StringComparison.Ordinal));

        // Now select Kael (fighter): learn_spell without bypass refuses clearly
        runner.State.SelectedMember = 1;
        runner.State.PendingMenu = shrineMenu;
        List<PlayFact> fighterFacts = runner.Execute("choose 1", DeterministicRandom.Shared);
        Assert.Contains(fighterFacts.OfType<RefusedFact>(), r => r.Reason.Contains("Kael cannot learn Spark", StringComparison.Ordinal));
        Assert.DoesNotContain(runner.State.Party[0].Spells, s => s.Id == "spark");

        // With bypass_checks: true, Kael learns Spark; first_eligible sets Kael's str to 18; random gives 10 gold deterministically
        runner.State.PendingMenu = shrineMenu;
        runner.Execute("choose 2", DeterministicRandom.Shared);
        Assert.Contains(runner.State.Party[0].Spells, s => s.Id == "spark");
        Assert.True(runner.State.Party[0].RetainedSpells);
        Assert.Equal(18m, runner.State.Party[0].Attributes["str"]);
        Assert.Equal(160m, runner.State.Party.Sum(c => c.Balances.GetValueOrDefault("gold"))); // 75 + 75 + 10

        // Studio #5: initially [0,0] east is a wall (blocked), statue_a is at [2,0], statue_b is at [3,0]
        Assert.Single(runner.Execute("east", DeterministicRandom.Shared).OfType<RefusedFact>());
        Definition shrine = set.Rules!.Find(DefinitionTypes.Area, "shrine", out _)!;
        Assert.Equal((2, 0), (runner.Board.Find(shrine, "statue_a")!.X, runner.Board.Find(shrine, "statue_a")!.Y));
        Assert.Equal((3, 0), (runner.Board.Find(shrine, "statue_b")!.X, runner.Board.Find(shrine, "statue_b")!.Y));

        // Run mutate_grid: swaps statue_a & statue_b, opens wall [0,0] east
        runner.State.PendingMenu = shrineMenu;
        List<PlayFact> gridFacts = runner.Execute("choose 3", DeterministicRandom.Shared);
        Assert.Equal((3, 0), (runner.Board.Find(shrine, "statue_a")!.X, runner.Board.Find(shrine, "statue_a")!.Y));
        Assert.Equal((2, 0), (runner.Board.Find(shrine, "statue_b")!.X, runner.Board.Find(shrine, "statue_b")!.Y));
        Assert.Contains(gridFacts.OfType<WallsChangedFact>(), w => w.EdgesChanged == 1);

        // Save/reload persists both swapped object positions and rewritten wall edge (allowing east step!)
        CampaignState reloadedState = RoundTripSave(runner.State, set);
        CampaignRunner reloaded = new(set.Rules!, reloadedState);
        Assert.Equal((3, 0), (reloaded.Board.Find(shrine, "statue_a")!.X, reloaded.Board.Find(shrine, "statue_a")!.Y));
        Assert.Equal((2, 0), (reloaded.Board.Find(shrine, "statue_b")!.X, reloaded.Board.Find(shrine, "statue_b")!.Y));
        List<PlayFact> stepEast = reloaded.Execute("east", DeterministicRandom.Shared);
        Assert.DoesNotContain(stepEast, f => f is RefusedFact);
        Assert.Equal(1, reloaded.State.X);
    }

    [Fact]
    public void SingleMemberRewards_ReviewRegressions_LearnLevelGate_UnresolvedMember_OverlapAndAttachedSwap_IllusorySetWall()
    {
        using TempModules scratch = new();
        WriteCoreRuleset(scratch);
        string campDir = scratch.Module("xeen-reg", "campaign", requires: """{ "id": "batchc-rules", "version": "^0.1.0" }, { "id": "batchc-art", "version": "^0.1.0" }""");
        scratch.Write("xeen-reg/module.json", """
            {
              "format": 1,
              "id": "xeen-reg",
              "kind": "campaign",
              "version": "0.1.0",
              "title": "Xeen Regressions",
              "provenance": "Test fixture.",
              "requires": [
                { "id": "batchc-rules", "version": "^0.1.0" },
                { "id": "batchc-art", "version": "^0.1.0" }
              ],
              "scripts": { "files": ["scripts/reg.ts"] }
            }
            """);
        scratch.Write("xeen-reg/scripts/reg.ts", """
            command("teach-script", (words) => {
              const member = words[1] ?? "selected";
              const bypass = words[2] === "bypass";
              op({ op: "learn_spell", member, spell: "batchc-rules:firestorm", bypass_checks: bypass });
            });
            command("swap-pair", (words) => {
              op({ op: "swap_objects", first: words[1] ?? "", second: words[2] ?? "" });
            });
            command("attach-obj", (words) => {
              op({ op: "attach_object", id: words[1] ?? "" });
            });
            """);
        scratch.Write("xeen-reg/campaign.json", """
            [
              {
                "type": "event", "id": "bad_member_rewards", "kind": "effect", "member": 1,
                "operations": [
                  { "op": "give_currency", "currency": "batchc-rules:gold", "amount": "10", "member": "3" },
                  { "op": "give_item", "item": "batchc-rules:torch", "member": "nobody" },
                  { "op": "alter_stat", "stat": "str", "amount": "3", "member": "3" },
                  { "op": "set_stat", "stat": "str", "value": "18", "member": "nobody" }
                ]
              },
              {
                "type": "event", "id": "teach_selected", "kind": "effect", "member": 1,
                "operations": [{ "op": "learn_spell", "spell": "batchc-rules:firestorm", "member": "selected" }]
              },
              {
                "type": "event", "id": "teach_first_eligible", "kind": "effect", "member": 1,
                "operations": [{ "op": "learn_spell", "spell": "batchc-rules:firestorm", "member": "first_eligible" }]
              },
              {
                "type": "event", "id": "teach_bypass", "kind": "effect", "member": 1,
                "operations": [{ "op": "learn_spell", "spell": "batchc-rules:firestorm", "member": "selected", "bypass_checks": true }]
              },
              {
                "type": "event", "id": "make_illusory", "kind": "effect", "member": 1,
                "operations": [{ "op": "set_wall", "at": [1, 2], "facing": "east", "edge": "illusory" }]
              },
              {
                "type": "event", "id": "menu", "kind": "menu",
                "text": "Test menu:",
                "options": [
                  { "label": "Bad rewards", "next": "bad_member_rewards" },
                  { "label": "Teach selected", "next": "teach_selected" },
                  { "label": "Teach first eligible", "next": "teach_first_eligible" },
                  { "label": "Teach bypass", "next": "teach_bypass" },
                  { "label": "Illusory wall", "next": "make_illusory" }
                ]
              },
              {
                "type": "area", "id": "lab", "name": "Lab",
                "map": [
                  "+--+--+--+--+",
                  "|           |",
                  "+  +  +  +  +",
                  "|           |",
                  "+  +  +  +  +",
                  "|     |     |",
                  "+--+--+--+--+"
                ],
                "entries": { "start": { "at": [1, 2], "facing": "east" } },
                "objects": [
                  { "id": "small_blk", "name": "Small", "kind": "block", "at": [1, 0], "blocking": true },
                  { "id": "wide_blk", "name": "Wide", "kind": "block", "at": [2, 0], "footprint": [2, 1], "blocking": true },
                  { "id": "west_crate", "name": "West", "kind": "crate", "at": [0, 2], "blocking": false },
                  { "id": "east_crate", "name": "East", "kind": "crate", "at": [2, 2], "blocking": false }
                ]
              },
              {
                "type": "campaign", "id": "tale", "name": "Tale",
                "party": { "min": 1, "max": 4 },
                "start": { "area": "lab", "entry": "start" }
              }
            ]
            """);

        using (StringWriter sw = new())
        {
            Assert.True(RustyTales.Cli.TalesCli.Run(["module", "validate", campDir, "--json"], sw, scratch.Root, TalesDomains.Default) == RustyTales.Cli.TalesCli.Ok, sw.ToString());
        }

        ModuleSet set = ModuleLoader.Load(campDir, [scratch.Root], domains: TalesDomains.Default);
        Assert.True(set.IsValid, string.Join(Environment.NewLine, set.Diagnostics.Select(d => $"{d.Rule} {d.JsonPath}: {d.Message}")));

        Character apprentice = MakeHero(set, "Pip", "mage", level: 1, str: 10);
        Character archmage = MakeHero(set, "Zara", "mage", level: 3, str: 12);
        CampaignRunner runner = StartCampaign(set, [apprentice, archmage], seed: 9);
        Definition menu = set.Rules!.Find(DefinitionTypes.Event, "menu", out _)!;
        Definition lab = set.Rules!.Find(DefinitionTypes.Area, "lab", out _)!;

        // R12158-4: Unresolved explicit member refuses all 4 reward ops without touching either party member.
        runner.State.PendingMenu = menu;
        List<PlayFact> badFacts = runner.Execute("choose 1", DeterministicRandom.Shared);
        Assert.Equal(4, badFacts.OfType<RefusedFact>().Count());
        Assert.Equal(0m, runner.State.Party.Sum(c => c.Balances.GetValueOrDefault("gold")));
        Assert.Empty(runner.State.Inventory.Copies);
        Assert.All(runner.State.Party, c => Assert.Empty(c.Pack.Copies));
        Assert.Equal(10m, runner.State.Party[0].Attributes["str"]);
        Assert.Equal(12m, runner.State.Party[1].Attributes["str"]);

        // R12158-1: Both data and script learn_spell enforce min_level 3, skip under-level candidates for first_eligible, and allow bypass_checks.
        runner.State.SelectedMember = 1;
        runner.State.PendingMenu = menu;
        List<PlayFact> dataUnder = runner.Execute("choose 2", DeterministicRandom.Shared);
        Assert.Contains(dataUnder.OfType<RefusedFact>(), r => r.Reason.Contains("level 3", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(runner.State.Party[0].Spells, s => s.Id == "firestorm");

        List<PlayFact> scriptUnder = runner.Execute("teach-script selected", DeterministicRandom.Shared);
        Assert.Contains(scriptUnder, f => f.Describe().Contains("level 3", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(runner.State.Party[0].Spells, s => s.Id == "firestorm");

        // first_eligible skips level-1 Pip and teaches level-3 Zara (both data and script).
        runner.State.PendingMenu = menu;
        runner.Execute("choose 3", DeterministicRandom.Shared);
        Assert.DoesNotContain(runner.State.Party[0].Spells, s => s.Id == "firestorm");
        Assert.Contains(runner.State.Party[1].Spells, s => s.Id == "firestorm");

        runner.State.Party[1].Spells.Clear();
        List<PlayFact> scriptFirst = runner.Execute("teach-script first_eligible", DeterministicRandom.Shared);
        Assert.DoesNotContain(scriptFirst, f => f is RefusedFact or ScriptRefusedFact or ScriptFailedFact);
        Assert.DoesNotContain(runner.State.Party[0].Spells, s => s.Id == "firestorm");
        Assert.Contains(runner.State.Party[1].Spells, s => s.Id == "firestorm");

        // bypass_checks allows level-1 Pip to learn firestorm (data and script).
        runner.State.PendingMenu = menu;
        runner.Execute("choose 4", DeterministicRandom.Shared);
        Assert.Contains(runner.State.Party[0].Spells, s => s.Id == "firestorm");

        runner.State.Party[0].Spells.Clear();
        List<PlayFact> scriptBypass = runner.Execute("teach-script selected bypass", DeterministicRandom.Shared);
        Assert.DoesNotContain(scriptBypass, f => f is RefusedFact or ScriptRefusedFact or ScriptFailedFact);
        Assert.Contains(runner.State.Party[0].Spells, s => s.Id == "firestorm");

        // R12158-2: Collision-checked swap between 1-cell blocker [1,0] and 2-cell blocker [2..3,0] refuses because swapped footprints overlap at [2,0].
        List<PlayFact> overlapSwap = runner.Execute("swap-pair small_blk wide_blk", DeterministicRandom.Shared);
        Assert.Contains(overlapSwap, f => f is RefusedFact or ScriptRefusedFact);
        Assert.Equal((1, 0), (runner.Board.Find(lab, "small_blk")!.X, runner.Board.Find(lab, "small_blk")!.Y));
        Assert.Equal((2, 0), (runner.Board.Find(lab, "wide_blk")!.X, runner.Board.Find(lab, "wide_blk")!.Y));

        // R12158-3: Swapping an attached object updates its party-relative offset so the next step keeps it on the new side.
        Assert.DoesNotContain(runner.Execute("attach-obj east_crate", DeterministicRandom.Shared), f => f is RefusedFact or ScriptRefusedFact or ScriptFailedFact);
        Assert.DoesNotContain(runner.Execute("swap-pair east_crate west_crate", DeterministicRandom.Shared), f => f is RefusedFact or ScriptRefusedFact or ScriptFailedFact);
        Assert.Equal((0, 2), (runner.Board.Find(lab, "east_crate")!.X, runner.Board.Find(lab, "east_crate")!.Y));
        Assert.DoesNotContain(runner.Execute("north", DeterministicRandom.Shared), f => f is RefusedFact);
        Assert.Equal((1, 1), (runner.State.X, runner.State.Y));
        Assert.Equal((0, 1), (runner.Board.Find(lab, "east_crate")!.X, runner.Board.Find(lab, "east_crate")!.Y));

        // R12158-5: Inline set_wall with canonical "illusory" edge updates the edge and survives save/reload.
        runner.State.PendingMenu = menu;
        List<PlayFact> illusoryFacts = runner.Execute("choose 5", DeterministicRandom.Shared);
        Assert.Contains(illusoryFacts.OfType<WallsChangedFact>(), w => w.EdgesChanged == 1);
        Assert.Equal(Edge.Illusory, runner.Grid.PlayerMap(lab).EdgeOf(1, 2, Facing.East));
        CampaignState reloadedState = RoundTripSave(runner.State, set);
        CampaignRunner reloaded = new(set.Rules!, reloadedState);
        Assert.Equal(Edge.Illusory, reloaded.Grid.PlayerMap(lab).EdgeOf(1, 2, Facing.East));
    }

    [Fact]
    public void Schema_DocumentsNewEventKindsExpressionsCurrencyWeightAndOperations()
    {
        Assert.NotNull(ExpressionFunctions.Find("class_level"));
        Assert.NotNull(ExpressionFunctions.Find("party_sum"));
        Assert.NotNull(ExpressionFunctions.Find("balance"));
        Assert.NotNull(ExpressionFunctions.Find("party_balance"));
        Assert.Contains(TrainingDomain.Kind.Fields, f => f.Name == "eligible");
        Assert.Contains(DefinitionTypes.Currency.Fields, f => f.Name == "weight");
        Assert.Equal("input_number", ChoicesDomain.InputNumber.Name);
        Assert.Equal("input_text", ChoicesDomain.InputText.Name);
        Assert.NotNull(OperationTypes.Find("give_xp"));
        Assert.NotNull(OperationTypes.Find("learn_spell"));
        Assert.NotNull(OperationTypes.Find("swap_objects"));
        Assert.NotNull(OperationTypes.Find("set_wall"));
    }
}
