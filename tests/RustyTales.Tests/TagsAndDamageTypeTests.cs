using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using static RustyTales.Tests.TempModules;

namespace RustyTales.Tests;

public sealed class TagsAndDamageTypeTests
{
    [Fact]
    public void ElementalResistancesImmunitiesVulnerabilitiesAndFlatDrWorkInCombatAndTraps()
    {
        using TempModules modules = new();
        modules.Write("rules/module.json", """
            { "format": 1, "id": "rules", "kind": "ruleset", "version": "0.1.0", "title": "Elemental Rules", "requires": [], "provenance": "Test fixture" }
            """);
        modules.Write("rules/defs.json", """
            [
              { "type": "attribute", "id": "might", "name": "Might", "min": 3, "max": 18, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": "0" },
              { "type": "currency", "id": "coin", "name": "Coin" },
              { "type": "race", "id": "folk", "name": "Folk" },
              { "type": "condition", "id": "stone_form", "name": "Stone Form",
                "modifiers": [ { "damage_type": "all", "multiplier": "0.5" } ] },
              { "type": "item", "id": "fire_cloak", "name": "Fire Cloak", "kind": "cloak", "cost": 50, "currency": "coin", "weight": 2,
                "tags": ["fire_ward"],
                "modifiers": [ { "damage_type": "fire", "multiplier": "0.5" } ] },
              { "type": "item", "id": "wyrm_talisman", "name": "Wyrm Talisman", "kind": "amulet", "cost": 100, "currency": "coin", "weight": 1,
                "modifiers": [ { "damage_type": "fire", "multiplier": "0.5", "against": "target.tag.dragon" } ] },
              { "type": "action", "id": "flame_bolt", "name": "Flame Bolt", "cost": { "act": 1 }, "target": "enemy", "parameters": ["damage"],
                "always": [ { "op": "damage", "amount": "use.damage", "damage_type": "fire" } ] },
              { "type": "action", "id": "frost_shard", "name": "Frost Shard", "cost": { "act": 1 }, "target": "enemy", "parameters": ["damage"],
                "always": [ { "op": "damage", "amount": "use.damage", "damage_type": "cold" } ] },
              { "type": "action", "id": "club_bash", "name": "Club Bash", "cost": { "act": 1 }, "target": "enemy", "parameters": ["damage"],
                "always": [ { "op": "damage", "amount": "use.damage", "damage_type": "physical" } ] },
              { "type": "action", "id": "raw_hit", "name": "Raw Hit", "cost": { "act": 1 }, "target": "enemy", "parameters": ["damage"],
                "always": [ { "op": "damage", "amount": "use.damage" } ] },
              { "type": "class", "id": "mage", "name": "Mage",
                "levels": [{ "xp": 0, "hp": "20" }],
                "actions": [ { "action": "flame_bolt", "damage": "10" } ] },
              { "type": "class", "id": "frost_mage", "name": "Frost Mage",
                "levels": [{ "xp": 0, "hp": "20" }],
                "actions": [ { "action": "frost_shard", "damage": "5" } ] },
              { "type": "character", "id": "fire_elemental", "name": "Fire Elemental",
                "tags": ["elemental", "dragon"],
                "modifiers": [
                  { "damage_type": "fire", "multiplier": "0" },
                  { "damage_type": "cold", "multiplier": "2" }
                ],
                "vitals": { "tracks": { "hp": "20" } },
                "combat": { "actions": [ { "action": "flame_bolt", "damage": "8" } ], "xp": 50 } },
              { "type": "character", "id": "iron_golem", "name": "Iron Golem",
                "tags": ["construct"],
                "modifiers": [
                  { "damage_type": "physical", "value": "-2" }
                ],
                "vitals": { "tracks": { "hp": "20" } },
                "combat": { "actions": [ { "action": "raw_hit", "damage": "4" } ], "xp": 60 } },
              { "type": "combat", "id": "skirmish", "name": "Skirmish",
                "initiative": "1", "initiative_by": "side", "initiative_order": "highest-first", "initiative_each": "combat",
                "round_seconds": 6, "round_limit": 1,
                "budget": [{ "id": "act", "per_turn": 1 }],
                "track": "hp", "defeated": "self.hp <= 0", "dead": "never" },
              { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["might"], "attribute_roll": "10" }
            ]
            """);
        modules.Write("art/module.json", """
            { "format": 1, "id": "art", "kind": "assets", "version": "0.1.0", "title": "Art", "requires": [], "provenance": "Test" }
            """);
        modules.Write("tale/module.json", """
            { "format": 1, "id": "tale", "kind": "campaign", "version": "0.1.0", "title": "Trap Tale",
              "requires": [{ "id": "rules", "version": "^0.1.0" }, { "id": "art", "version": "^0.1.0" }], "provenance": "Test" }
            """);
        modules.Write("tale/campaign.json", """
            [
              { "type": "campaign", "id": "tale", "name": "Trap Tale", "start": { "area": "hall", "entry": "in" }, "party": { "min": 1, "max": 2 } },
              { "type": "area", "id": "hall", "name": "Hall",
                "map": ["+--+--+", "|     |", "+--+--+"],
                "cells": [{ "at": [1, 0], "event": "fire_trap" }],
                "entries": { "in": { "at": [0, 0], "facing": "east" } } },
              { "type": "event", "id": "fire_trap", "kind": "effect",
                "operations": [{ "op": "damage", "track": "rules:hp", "amount": "9", "damage_type": "fire" }] }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "tale"), [modules.Root]);
        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;
        Definition combat = rules.Find(DefinitionTypes.Combat, "rules:skirmish", out _)!;
        Definition fireElemental = rules.Find(DefinitionTypes.Character, "rules:fire_elemental", out _)!;
        Definition ironGolem = rules.Find(DefinitionTypes.Character, "rules:iron_golem", out _)!;
        Definition stoneForm = rules.Find(DefinitionTypes.Condition, "rules:stone_form", out _)!;
        Definition fireCloak = rules.Find(DefinitionTypes.Item, "rules:fire_cloak", out _)!;
        Definition wyrmTalisman = rules.Find(DefinitionTypes.Item, "rules:wyrm_talisman", out _)!;

        // 1. Direct Evaluator.AdjustDamage checks (DR + universal resistance + conditional against).
        Evaluator eval = new(rules, null);
        Creature golem = Rules.CreatureOf(rules, ironGolem, "golem");
        golem.ActiveConditions.Apply(stoneForm);
        // 11 physical: -2 flat DR -> 9, * 0.5 stone_form -> floor(4.5) = 4.
        Assert.Equal(4m, eval.AdjustDamage(golem, null, "physical", 11m));

        Creature dragonAttacker = Rules.CreatureOf(rules, fireElemental, "dragon"); // has tag "dragon"
        Creature plainAttacker = Rules.CreatureOf(rules, ironGolem, "golem");

        Creature wardedHero = new("hero");
        wardedHero.Equipment.Add(wyrmTalisman);
        Assert.Equal(4m, eval.AdjustDamage(wardedHero, dragonAttacker, "fire", 8m));
        Assert.Equal(8m, eval.AdjustDamage(wardedHero, plainAttacker, "fire", 8m));

        // 2. Combat: fire immunity (0 damage) + cold vulnerability (2x damage) + DamageFact.DamageType.
        List<ModuleDiagnostic> problems = [];
        Character pyromancer = CharacterRules.Create(
            rules, Character.StampsOf(set),
            new CreationRequest("Pyro", "mage", "folk", Attributes: new Dictionary<string, decimal> { ["might"] = 10 }),
            new DiceRoller(DeterministicRandom.Shared, 1, "pyro"), problems)!;
        Character cryomancer = CharacterRules.Create(
            rules, Character.StampsOf(set),
            new CreationRequest("Cryo", "frost_mage", "folk", Attributes: new Dictionary<string, decimal> { ["might"] = 10 }),
            new DiceRoller(DeterministicRandom.Shared, 2, "cryo"), problems)!;
        Assert.Empty(problems);

        DiceRoller dice1 = new(DeterministicRandom.Shared, 4, "fight1");
        CombatResult fireResult = CombatRunner.Run(
            rules, combat,
            [
                new CombatSide("Party", [Combatant.FromCharacter(rules, pyromancer)]),
                new CombatSide("Foes", [Combatant.FromDefinition(rules, fireElemental, "Fire Elemental", new Evaluator(rules, dice1))]),
            ],
            dice1, 1);
        DamageFact fireHit = fireResult.Facts.OfType<DamageFact>().First(f => f.Who == "Fire Elemental");
        Assert.Equal(0m, fireHit.Amount);
        Assert.Equal("fire", fireHit.DamageType);
        Assert.Contains("(fire, 20 left)", fireHit.Describe());

        DiceRoller dice2 = new(DeterministicRandom.Shared, 6, "fight2");
        CombatResult coldResult = CombatRunner.Run(
            rules, combat,
            [
                new CombatSide("Party", [Combatant.FromCharacter(rules, cryomancer)]),
                new CombatSide("Foes", [Combatant.FromDefinition(rules, fireElemental, "Fire Elemental", new Evaluator(rules, dice2))]),
            ],
            dice2, 1);
        DamageFact coldHit = coldResult.Facts.OfType<DamageFact>().First(f => f.Who == "Fire Elemental");
        Assert.Equal(10m, coldHit.Amount); // 5 * 2 vulnerability
        Assert.Equal("cold", coldHit.DamageType);

        // Untyped damage preserves existing Describe() without type label. The first fight cost Pyro 8.
        DiceRoller dice3 = new(DeterministicRandom.Shared, 8, "fight3");
        CombatResult untypedResult = CombatRunner.Run(
            rules, combat,
            [
                new CombatSide("Party", [Combatant.FromCharacter(rules, pyromancer)]),
                new CombatSide("Foes", [Combatant.FromDefinition(rules, ironGolem, "Iron Golem", new Evaluator(rules, dice3))]),
            ],
            dice3, 1);
        DamageFact rawHit = untypedResult.Facts.OfType<DamageFact>().First(f => f.Who == "Pyro");
        Assert.Null(rawHit.DamageType);
        Assert.Equal("Pyro loses 4 hp (8 left).", rawHit.Describe());

        // 3. Non-combat trap applies fire resistance from equipped Fire Cloak: floor(9 * 0.5) = 4.
        pyromancer.Equipment.Add(fireCloak);
        pyromancer.Tracks["hp"].Current = 20;
        CampaignState state = CampaignRunner.NewState(rules, rules.Find(DefinitionTypes.Campaign, "tale", out _)!, [pyromancer], 9);
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);
        List<PlayFact> step = runner.Execute("forward", DeterministicRandom.Shared);
        SceneDamageFact trapDamage = Assert.Single(step.OfType<SceneDamageFact>());
        Assert.Equal(4m, trapDamage.Amount);
        Assert.Equal("fire", trapDamage.DamageType);
        Assert.Contains("(fire, 16 left)", trapDamage.Describe());
    }

    [Fact]
    public void TagsDriveSlayerWeaponsAlignmentGatedGearAndEquippedItemChecks()
    {
        using TempModules modules = new();
        modules.Write("rules/module.json", """
            { "format": 1, "id": "rules", "kind": "ruleset", "version": "0.1.0", "title": "Wizardry-Keyed Tags", "requires": [], "provenance": "Test fixture" }
            """);
        modules.Write("rules/defs.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 18, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": "0" },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "race", "id": "elf", "name": "Elf", "tags": ["fey"] },
              { "type": "feature", "id": "align_good", "name": "Good", "kind": "alignment", "tags": ["good"] },
              { "type": "feature", "id": "align_evil", "name": "Evil", "kind": "alignment", "tags": ["evil"] },
              { "type": "item", "id": "dragon_slayer", "name": "Dragon Slayer", "kind": "weapon", "cost": 500, "currency": "gp", "weight": 4,
                "tags": ["slayer", "ward_fire"],
                "parameters": { "damage": "if target.tag.dragon then 10 else 4" } },
              { "type": "item", "id": "helm_evil", "name": "Helm of Malice", "kind": "helm", "cost": 300, "currency": "gp", "weight": 3,
                "tags": ["evil"] },
              { "type": "action", "id": "strike", "name": "Strike", "cost": { "act": 1 }, "target": "enemy", "parameters": ["damage"],
                "always": [ { "op": "damage", "amount": "use.damage", "damage_type": "physical" } ] },
              { "type": "class", "id": "knight", "name": "Knight",
                "tags": ["martial"],
                "levels": [{ "xp": 0, "hp": "20" }],
                "equipment": "not item.tag.evil or self.tag.evil",
                "actions": [ { "action": "strike", "from_item": "weapon" } ] },
              { "type": "character", "id": "red_wyrm", "name": "Red Wyrm", "tags": ["dragon"],
                "vitals": { "tracks": { "hp": "30" } },
                "combat": { "actions": [ { "action": "strike", "damage": "1" } ], "xp": 100 } },
              { "type": "character", "id": "goblin", "name": "Goblin", "tags": ["humanoid"],
                "vitals": { "tracks": { "hp": "30" } },
                "combat": { "actions": [ { "action": "strike", "damage": "1" } ], "xp": 10 } },
              { "type": "combat", "id": "duel", "name": "Duel",
                "initiative": "1", "initiative_by": "side", "initiative_order": "highest-first", "initiative_each": "combat",
                "round_seconds": 6, "round_limit": 1,
                "budget": [{ "id": "act", "per_turn": 1 }],
                "track": "hp", "defeated": "self.hp <= 0", "dead": "never" },
              { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["str"], "attribute_roll": "10",
                "features": [{ "kind": "alignment" }] }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "rules"), [modules.Root]);
        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;
        Definition dragonSlayer = rules.Find(DefinitionTypes.Item, "rules:dragon_slayer", out _)!;
        Definition helmEvil = rules.Find(DefinitionTypes.Item, "rules:helm_evil", out _)!;
        Definition redWyrm = rules.Find(DefinitionTypes.Character, "rules:red_wyrm", out _)!;
        Definition goblin = rules.Find(DefinitionTypes.Character, "rules:goblin", out _)!;
        Definition combat = rules.Find(DefinitionTypes.Combat, "rules:duel", out _)!;

        List<ModuleDiagnostic> problems = [];
        Character goodKnight = CharacterRules.Create(
            rules, Character.StampsOf(set),
            new CreationRequest("Roland", "knight", "elf", Attributes: new Dictionary<string, decimal> { ["str"] = 14 }, Features: ["align_good"]),
            new DiceRoller(DeterministicRandom.Shared, 1, "good"), problems)!;
        Character evilKnight = CharacterRules.Create(
            rules, Character.StampsOf(set),
            new CreationRequest("Mordred", "knight", "elf", Attributes: new Dictionary<string, decimal> { ["str"] = 14 }, Features: ["align_evil"]),
            new DiceRoller(DeterministicRandom.Shared, 2, "evil"), problems)!;
        Assert.Empty(problems);

        // Alignment-gated equipment via item.tag.evil + self.tag.evil.
        Assert.NotNull(CharacterRules.EquipmentProblem(rules, goodKnight, helmEvil));
        Assert.Null(CharacterRules.EquipmentProblem(rules, evilKnight, helmEvil));
        Assert.Null(CharacterRules.EquipmentProblem(rules, goodKnight, dragonSlayer));

        goodKnight.Equipment.Add(dragonSlayer);

        // Creature tag union across race ("fey"), class ("martial"), feature ("good"), and equipped item ("ward_fire").
        Creature hero = goodKnight.ToCreature();
        Evaluator eval = new(rules, null);
        Assert.True(eval.Evaluate(rules.Compile("self.tag.fey and self.tag.martial and self.tag.good and self.tag.ward_fire", "rules", Roots.Self), hero, null).Boolean);
        Assert.False(eval.Evaluate(rules.Compile("self.tag.evil", "rules", Roots.Self), hero, null).Boolean);
        Assert.Equal(1m, eval.Evaluate(rules.Compile("equipped(item.tag.ward_fire)", "rules", Roots.Self), hero, null).Number);

        // Slayer weapon deals 10 against dragon-tagged monster and 4 against goblin.
        DiceRoller dice1 = new(DeterministicRandom.Shared, 4, "f1");
        CombatResult vsDragon = CombatRunner.Run(
            rules, combat,
            [
                new CombatSide("Party", [Combatant.FromCharacter(rules, goodKnight)]),
                new CombatSide("Foes", [Combatant.FromDefinition(rules, redWyrm, "Red Wyrm", new Evaluator(rules, dice1))]),
            ],
            dice1, 1);
        Assert.Equal(10m, vsDragon.Facts.OfType<DamageFact>().First(f => f.Who == "Red Wyrm").Amount);

        DiceRoller dice2 = new(DeterministicRandom.Shared, 6, "f2");
        CombatResult vsGoblin = CombatRunner.Run(
            rules, combat,
            [
                new CombatSide("Party", [Combatant.FromCharacter(rules, goodKnight)]),
                new CombatSide("Foes", [Combatant.FromDefinition(rules, goblin, "Goblin", new Evaluator(rules, dice2))]),
            ],
            dice2, 1);
        Assert.Equal(4m, vsGoblin.Facts.OfType<DamageFact>().First(f => f.Who == "Goblin").Amount);
    }

    [Fact]
    public void HitReactionSaveLoadPreservesDamageTypeAndAdjustedAmount()
    {
        using TempModules modules = new();
        modules.Write("rules/module.json", """
            { "format": 1, "id": "rules", "kind": "ruleset", "version": "0.1.0", "title": "Interrupt Damage Type", "requires": [], "provenance": "Test fixture" }
            """);
        modules.Write("rules/defs.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 18, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true, "min": "0" },
              { "type": "action", "id": "flame_wave", "name": "Flame Wave", "cost": { "act": 1 }, "target": "enemy", "parameters": ["damage"],
                "always": [ { "op": "damage", "amount": "use.damage", "damage_type": "fire" } ] },
              { "type": "action", "id": "brace", "name": "Brace", "cost": {}, "target": "self",
                "always": [ { "op": "reduce_damage", "amount": "2", "to": "self" } ] },
              { "type": "reaction", "id": "ward_reaction", "name": "Ward Reaction", "trigger": "hit",
                "cost": { "reaction": 1 }, "use": { "action": "brace" } },
              { "type": "class", "id": "defender", "name": "Defender",
                "levels": [{ "xp": 0, "hp": "20" }],
                "modifiers": [ { "damage_type": "fire", "multiplier": "0.5" } ],
                "reactions": ["ward_reaction"],
                "actions": [] },
              { "type": "character", "id": "imp", "name": "Imp",
                "vitals": { "tracks": { "hp": "10" } },
                "combat": { "actions": [ { "action": "flame_wave", "damage": "10" } ], "xp": 10 } },
              { "type": "combat", "id": "arena", "name": "Arena",
                "initiative": "if self.hp == 10 then 20 else 1", "initiative_by": "creature", "initiative_order": "highest-first", "initiative_each": "combat",
                "round_seconds": 6, "round_limit": 1,
                "budget": [{ "id": "act", "per_turn": 1 }, { "id": "reaction", "per_turn": 1 }],
                "track": "hp", "defeated": "self.hp <= 0", "dead": "never" },
              { "type": "character-creation", "id": "std", "name": "Standard", "attributes": ["str"], "attribute_roll": "10" }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "rules"), [modules.Root]);
        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;
        Definition combat = rules.Find(DefinitionTypes.Combat, "rules:arena", out _)!;
        Definition imp = rules.Find(DefinitionTypes.Character, "rules:imp", out _)!;

        List<ModuleDiagnostic> problems = [];
        Character hero = CharacterRules.Create(
            rules, Character.StampsOf(set),
            new CreationRequest("Hero", "defender", null, Attributes: new Dictionary<string, decimal> { ["str"] = 10 }),
            new DiceRoller(DeterministicRandom.Shared, 1, "hero"), problems)!;
        Assert.Empty(problems);

        DiceRoller dice = new(DeterministicRandom.Shared, 77, "interrupt.test");
        Combatant heroCombatant = Combatant.FromCharacter(rules, hero);
        Combatant impCombatant = Combatant.FromDefinition(rules, imp, "Imp", new Evaluator(rules, dice));

        CombatRunner live = CombatRunner.Create(
            rules, combat,
            [new CombatSide("Party", [heroCombatant]), new CombatSide("Foes", [impCombatant])],
            dice);
        Assert.True(live.SetController(heroCombatant.Id, CombatControlMode.Manual));
        CombatObservation waiting = live.Start(1);
        Assert.Equal(CombatPhase.AwaitingInterrupt, waiting.Phase);
        Assert.Equal(CombatDecisionKind.Interrupt, waiting.PendingDecision!.Kind);
        // 10 fire damage halved to 5 by fire resistance before the hit reaction.
        Assert.Equal(5m, waiting.PendingDecision.Interrupt!.PendingDamage);
        Assert.Equal("fire", waiting.PendingDecision.Interrupt.DamageType);

        // Serialize and restore continuation across JSON round-trip.
        string savedJson = CombatContinuationState.ToJson(live.Capture());
        CombatContinuationState restoredState = CombatContinuationState.FromJson(savedJson);

        DiceRoller resumedDice = new(DeterministicRandom.Shared, 77, "interrupt.test");
        CombatRunner resumed = CombatRunner.Restore(
            rules, combat,
            [
                new CombatSide("Party", [Combatant.FromCharacter(rules, hero)]),
                new CombatSide("Foes", [Combatant.FromDefinition(rules, imp, "Imp", new Evaluator(rules, resumedDice))]),
            ],
            resumedDice,
            restoredState);

        string reactionOption = waiting.PendingDecision.Options!.Single().Id;
        CombatCommandResult after = resumed.Submit(new CombatCommand.Decide(waiting.PendingDecision.Id, reactionOption));
        Assert.True(after.Accepted, after.Reason);
        DamageFact damage = Assert.Single(after.Observation.Facts.OfType<DamageFact>());
        Assert.Equal(3m, damage.Amount); // 5 halved - 2 brace = 3
        Assert.Equal("fire", damage.DamageType);
        Assert.Contains("(fire, 17 left)", damage.Describe());
    }

    [Fact]
    public void ValidationRejectsInvalidTagsDamageTypesAndModifierCombinations()
    {
        using TempModules modules = new();
        modules.Write("bad/module.json", """
            { "format": 1, "id": "bad", "kind": "ruleset", "version": "0.1.0", "title": "Bad Tags", "requires": [], "provenance": "Test" }
            """);
        modules.Write("bad/defs.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 18 },
              { "type": "track", "id": "hp", "name": "HP", "max": "10" },
              { "type": "currency", "id": "gp", "name": "Gold" },
              { "type": "item", "id": "bad_tag_item", "name": "Bad Tag", "kind": "gear", "cost": 1, "currency": "gp", "weight": 1,
                "tags": ["Undead!"] },
              { "type": "item", "id": "bad_mod_item", "name": "Bad Mod", "kind": "gear", "cost": 1, "currency": "gp", "weight": 1,
                "modifiers": [
                  { "stat": "str", "value": "1", "multiplier": "2" },
                  { "damage_type": "fire" }
                ] },
              { "type": "action", "id": "bad_dmg", "name": "Bad Damage", "cost": { "act": 1 }, "target": "enemy",
                "always": [ { "op": "damage", "amount": "5", "damage_type": "all" } ] }
            ]
            """);
        modules.Write("bad-expr/module.json", """
            { "format": 1, "id": "bad-expr", "kind": "ruleset", "version": "0.1.0", "title": "Bad Tag Expr", "requires": [], "provenance": "Test" }
            """);
        modules.Write("bad-expr/defs.json", """
            [
              { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 18 },
              { "type": "derived", "id": "bad_self_tag", "name": "Bad Self Tag", "value": "self.tag" },
              { "type": "derived", "id": "bad_item_tag", "name": "Bad Item Tag", "value": "equipped(item.tag)" }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "bad"), [modules.Root]);
        Assert.False(set.IsValid);
        Assert.Contains(set.Diagnostics, d => d.Rule == "definition.tag" && (d.JsonPath?.Contains("tags[0]") ?? false));
        Assert.Contains(set.Diagnostics, d => d.Rule == "definition.field-value" && (d.JsonPath?.Contains("multiplier") ?? false));
        Assert.Contains(set.Diagnostics, d => d.Rule == "definition.field-required" && d.Message.Contains("damage_type or outgoing_damage modifier"));
        Assert.Contains(set.Diagnostics, d => d.Rule == "definition.field-value" && (d.JsonPath?.Contains("damage_type") ?? false) && d.Message.Contains("reserved"));

        ModuleSet exprSet = ModuleLoader.Load(Path.Combine(modules.Root, "bad-expr"), [modules.Root]);
        Assert.False(exprSet.IsValid);
        Assert.Contains(exprSet.Diagnostics, d => d.Rule == "expression.type" && d.Message.Contains("self.tag.<tag>"));
        Assert.Contains(exprSet.Diagnostics, d => d.Rule == "expression.type" && d.Message.Contains("item.tag.<tag>"));
    }
}
