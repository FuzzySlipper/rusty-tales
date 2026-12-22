using RustyTales.Sdk;
using RustyTales.Core.Domains;
using System.Text;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Game;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using static RustyTales.Tests.TempModules;

namespace RustyTales.Tests;

public sealed class FieldSpellTests
{
    [Fact]
    public void ClassicPreparedFieldHealSpendsSlotAndPreparedCopyAndSurvivesSaveLoad()
    {
        using TempModules modules = new();
        string classicDir = Path.Combine(RepoRoot, "modules", "classic");
        modules.Write("art/module.json", """
            { "format": 1, "id": "art", "kind": "assets", "version": "0.1.0", "title": "Empty Art", "requires": [], "provenance": "Test" }
            """);
        modules.Write("tale/module.json", """
            { "format": 1, "id": "tale", "kind": "campaign", "version": "0.1.0", "title": "Field Heal Tale",
              "requires": [{ "id": "classic", "version": "^0.1.0" }, { "id": "art", "version": "^0.1.0" }], "provenance": "Test fixture" }
            """);
        modules.Write("tale/campaign.json", """
            { "type": "campaign", "id": "tale", "name": "Field Heal Tale",
              "start": { "area": "hall", "entry": "in" }, "party": { "min": 2, "max": 2 } }
            """);
        modules.Write("tale/hall.json", """
            { "type": "area", "id": "hall", "name": "Hall",
              "map": ["+--+--+", "|     |", "+--+--+"],
              "cells": [{ "at": [1, 0], "event": "camp" }],
              "entries": { "in": { "at": [0, 0], "facing": "east" } } }
            """);
        modules.Write("tale/camp.json", """
            { "type": "event", "id": "camp", "kind": "rest", "text": "You rest and pray.",
              "tracks": ["classic:spells_1"], "prepare": true }
            """);

        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "tale"), [modules.Root, Path.Combine(RepoRoot, "modules")]);
        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;

        List<ModuleDiagnostic> problems = [];
        Character cleric = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest("Sister", "cleric", "human", Attributes: new Dictionary<string, decimal>
            {
                ["str"] = 12, ["dex"] = 10, ["con"] = 12, ["int"] = 10, ["wis"] = 14, ["cha"] = 10,
            }),
            new DiceRoller(DeterministicRandom.Shared, 1, "test.cleric"),
            problems)!;
        Character fighter = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest("Alden", "fighter", "human", Attributes: new Dictionary<string, decimal>
            {
                ["str"] = 15, ["dex"] = 10, ["con"] = 12, ["int"] = 10, ["wis"] = 10, ["cha"] = 10,
            }),
            new DiceRoller(DeterministicRandom.Shared, 2, "test.fighter"),
            problems)!;
        Assert.Empty(problems);

        Assert.True(CharacterRules.SetSpells(rules, cleric, ["classic:cure_light_wounds"], problems));
        fighter.Tracks["hit_points"].Current = 1;
        fighter.Tracks["hit_points"].Max = 10;

        CampaignState state = CampaignRunner.NewState(rules, rules.Find(DefinitionTypes.Campaign, "tale", out _)!, [cleric, fighter], 17);
        cleric = state.Party[0];
        fighter = state.Party[1];
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // Cast cure_light_wounds from member 1 (cleric) on member 2 (fighter).
        List<PlayFact> cast = runner.Execute("cast 1 classic:cure_light_wounds 2", DeterministicRandom.Shared);
        SpellCastFact castFact = Assert.Single(cast.OfType<SpellCastFact>());
        Assert.Equal("Sister", castFact.Who);
        Assert.Equal("Alden", castFact.TargetName);
        Assert.Single(castFact.Spent);
        Assert.Equal(0, cleric.Tracks["spells_1"].Current);
        Assert.Empty(CharacterRules.PreparedLeft(rules, cleric));
        Assert.Single(cast.OfType<SceneHealFact>());
        Assert.True(fighter.Tracks["hit_points"].Current > 1);

        // Second cast is refused because prepared copy and slot are spent.
        List<PlayFact> second = runner.Execute("cast 1 cure_light_wounds 2", DeterministicRandom.Shared);
        Assert.Single(second.OfType<RefusedFact>());

        // Save/load preserves spent slot and prepared state.
        List<ModuleDiagnostic> saveProblems = [];
        CampaignState restored = SaveFile.Read(Encoding.UTF8.GetBytes(SaveFile.ToJson(state, set)), "field-cast.json", set, saveProblems)!;
        Assert.Empty(saveProblems);
        Assert.Equal(0, restored.Party[0].Tracks["spells_1"].Current);
        Assert.Empty(CharacterRules.PreparedLeft(rules, restored.Party[0]));

        // Resting with prepare: true restores both slot and prepared copy.
        CampaignRunner resumed = new(rules, restored);
        resumed.Execute("forward", DeterministicRandom.Shared);
        Assert.Equal(1, restored.Party[0].Tracks["spells_1"].Current);
        Assert.Single(CharacterRules.PreparedLeft(rules, restored.Party[0]));

        restored.Party[1].Tracks["hit_points"].Current = 1;
        List<PlayFact> afterRest = resumed.Execute("cast 1 cure_light_wounds 2", DeterministicRandom.Shared);
        Assert.Single(afterRest.OfType<SpellCastFact>());
    }

    [Fact]
    public void UtilityAndPartyFieldSpellsSupportLocateReturnToStartAndTimedConditions()
    {
        using TempModules modules = new();
        WriteUtilityModules(modules);

        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "tale"), [modules.Root]);
        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;

        List<ModuleDiagnostic> problems = [];
        Character a = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest("A", "sage", null, Attributes: new Dictionary<string, decimal> { ["mind"] = 14 }),
            new DiceRoller(DeterministicRandom.Shared, 1, "u.a"),
            problems)!;
        Character b = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest("B", "sage", null, Attributes: new Dictionary<string, decimal> { ["mind"] = 12 }),
            new DiceRoller(DeterministicRandom.Shared, 2, "u.b"),
            problems)!;
        Assert.True(CharacterRules.SetSpells(rules, a, ["rules:map_sense", "rules:party_ward", "rules:recall"], problems));

        CampaignState state = CampaignRunner.NewState(rules, rules.Find(DefinitionTypes.Campaign, "tale", out _)!, [a, b], 5);
        a = state.Party[0];
        b = state.Party[1];
        state.Area = rules.Find(DefinitionTypes.Area, "tale:maze", out _)!;
        state.X = 1;
        state.Y = 0;
        state.Facing = Facing.West;
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // Locate reports current area & coordinates.
        List<PlayFact> located = runner.Execute("cast 1 map_sense", DeterministicRandom.Shared);
        Assert.Single(located.OfType<SpellCastFact>());
        LookFact look = Assert.Single(located.OfType<LookFact>());
        Assert.Equal("Deep Maze", look.Area);
        Assert.Equal(1, look.X);

        // Party ward applies durable condition with expiry to every active member.
        List<PlayFact> warded = runner.Execute("cast 1 party_ward", DeterministicRandom.Shared);
        Assert.Equal(2, warded.OfType<SceneConditionFact>().Count(fact => fact.Applied));
        Definition wardCondition = rules.Find(DefinitionTypes.Condition, "rules:warded", out _)!;
        Assert.Contains(wardCondition, a.Conditions);
        Assert.Contains(wardCondition, b.Conditions);
        Assert.True(a.ActiveConditions.TryGetExpiryDays(wardCondition, out decimal wardDays));
        Assert.Equal(1, wardDays);

        // FieldSpellsOf reports remaining MP accurately (2 MP left -> recall is castable, party_ward is castable).
        IReadOnlyList<FieldSpellOffer> offers = runner.Spells.FieldSpellsOf(a);
        Assert.Equal(3, offers.Count);
        Assert.All(offers, offer => Assert.True(offer.CanCast));

        // Recall teleports party back to town gate [0, 0] and spends last 2 MP.
        List<PlayFact> recalled = runner.Execute("cast 1 recall", DeterministicRandom.Shared);
        ArrivedFact arrived = Assert.Single(recalled.OfType<ArrivedFact>());
        Assert.Equal("Town", arrived.Area);
        Assert.Equal(0, arrived.X);
        Assert.Equal(0, a.Tracks["mp"].Current);
        Assert.All(runner.Spells.FieldSpellsOf(a), offer => Assert.False(offer.CanCast));

        // Resting 1 day expires the timed ward condition.
        List<PlayFact> rested = runner.Execute("forward", DeterministicRandom.Shared);
        Assert.Equal(1441m / 1440m, state.ElapsedDays); // a minute's step and a day's rest
        Assert.DoesNotContain(wardCondition, a.Conditions);
        Assert.DoesNotContain(wardCondition, b.Conditions);
        Assert.Equal(2, rested.OfType<SceneConditionFact>().Count(fact => !fact.Applied));
    }

    [Fact]
    public void ACampaignRunsWithoutTheSpellsDomain()
    {
        using TempModules modules = new();
        WriteUtilityModules(modules);
        DomainRegistry noSpells = DomainRegistry.Build(
            [.. TalesDomains.BuiltIn.Where(domain => domain is not SpellsDomain)],
            TalesDomains.DefaultWorld);
        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "tale"), [modules.Root], domains: noSpells);
        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;
        List<ModuleDiagnostic> problems = [];
        Character a = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest("A", "sage", null, Attributes: new Dictionary<string, decimal> { ["mind"] = 14 }),
            new DiceRoller(DeterministicRandom.Shared, 1, "u.a"),
            problems)!;
        Character b = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest("B", "sage", null, Attributes: new Dictionary<string, decimal> { ["mind"] = 12 }),
            new DiceRoller(DeterministicRandom.Shared, 2, "u.b"),
            problems)!;
        Assert.True(CharacterRules.SetSpells(rules, a, ["rules:map_sense"], problems));
        CampaignRunner runner = new(rules, CampaignRunner.NewState(rules, rules.Find(DefinitionTypes.Campaign, "tale", out _)!, [a, b], 5));
        runner.Begin(DeterministicRandom.Shared);

        // Nothing takes cast: the party walks, but no field spell is cast.
        Assert.IsType<RefusedFact>(Assert.Single(runner.Execute("cast 1 map_sense", DeterministicRandom.Shared)));
        Assert.IsType<RefusedFact>(Assert.Single(runner.Execute("memorise 1 map_sense", DeterministicRandom.Shared)));
        // The interaction domain's cast … at aims at an object here; the spells domain's own cast is gone.
        Assert.DoesNotContain(noSpells.Commands, command => command.Verb == "memorise" || (command.Verb == "cast" && !command.Syntax.Any(syntax => syntax.Contains(" at "))));
        Assert.DoesNotContain(noSpells.DefinitionTypes, type => type.Name == "spell_reward");
        Assert.Contains(runner.Execute("forward", DeterministicRandom.Shared), fact => fact is MovedFact);

        Assert.Contains(TalesDomains.Default.Commands, command => command.Verb == "cast");

        // A rest that prepares spells needs the domain.
        modules.Write("tale/camp.json", """{ "type": "event", "id": "camp", "kind": "rest", "text": "You camp.", "resting": "rules:day_rest", "periods": 1, "tracks": ["rules:mp"], "prepare": true }""");
        Assert.Contains(ModuleLoader.Load(Path.Combine(modules.Root, "tale"), [modules.Root], domains: noSpells).Diagnostics, problem => problem.Rule == "event.rest" && problem.JsonPath == "$.prepare");
        Assert.Empty(ModuleLoader.Load(Path.Combine(modules.Root, "tale"), [modules.Root]).Diagnostics);
    }

    private static void WriteUtilityModules(TempModules modules)
    {
        modules.Write("rules/module.json", """
            { "format": 1, "id": "rules", "kind": "ruleset", "version": "0.1.0", "title": "Utility Rules", "requires": [], "provenance": "Test" }
            """);
        modules.Write("rules/defs.json", """
            [
              { "type": "attribute", "id": "mind", "name": "Mind", "min": 3, "max": 18, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "track", "id": "mp", "name": "MP", "min": "0", "max": "5" },
              { "type": "derived", "id": "ac", "name": "AC", "value": "10", "show_on_sheet": true },
              { "type": "resting", "id": "day_rest", "unit": "days", "restore": [{ "track": "mp", "amount": "5" }] },
              { "type": "condition", "id": "warded", "name": "Warded", "modifiers": [{ "stat": "ac", "value": "-2" }] },
              { "type": "character-creation", "id": "std", "name": "Std", "attributes": ["mind"], "attribute_roll": "3d6", "assignment": "in-order" },
              { "type": "class", "id": "sage", "name": "Sage", "levels": [{ "xp": 0, "hp": "10" }], "actions": [] },
              {
                "type": "spell", "id": "map_sense", "name": "Map Sense", "lists": { "sage": 1 },
                "range": "Self", "duration": "Instant", "area": "Party", "casting_time": "1 action",
                "cost": { "mp": "1" },
                "field": { "target": "none", "locate": true, "text": "The stone whispers your bearings." },
                "description": "Reveals coordinates and walls."
              },
              {
                "type": "spell", "id": "party_ward", "name": "Party Ward", "lists": { "sage": 1 },
                "range": "Party", "duration": "1 day", "area": "All allies", "casting_time": "1 action",
                "cost": { "mp": "2" },
                "field": {
                  "target": "party",
                  "duration_days": "1",
                  "operations": [{ "op": "apply_condition", "condition": "warded" }]
                },
                "description": "Wards the entire party."
              },
              {
                "type": "spell", "id": "recall", "name": "Recall", "lists": { "sage": 1 },
                "range": "Party", "duration": "Instant", "area": "Party", "casting_time": "1 action",
                "cost": { "mp": "2" },
                "field": { "target": "none", "return_to_start": true, "text": "Silver light pulls you home." },
                "description": "Returns to the campaign start."
              }
            ]
            """);
        modules.Write("art/module.json", """
            { "format": 1, "id": "art", "kind": "assets", "version": "0.1.0", "title": "Empty Art", "requires": [], "provenance": "Test" }
            """);
        modules.Write("tale/module.json", """
            { "format": 1, "id": "tale", "kind": "campaign", "version": "0.1.0", "title": "Utility Tale",
              "requires": [{ "id": "rules", "version": "^0.1.0" }, { "id": "art", "version": "^0.1.0" }], "provenance": "Test" }
            """);
        modules.Write("tale/campaign.json", """
            [
              { "type": "campaign", "id": "tale", "name": "Utility Tale",
                "start": { "area": "town", "entry": "gate" }, "party": { "min": 2, "max": 2 } },
              { "type": "area", "id": "town", "name": "Town",
                "map": ["+--+--+", "|     |", "+--+--+"],
                "cells": [{ "at": [1, 0], "event": "inn" }],
                "entries": { "gate": { "at": [0, 0], "facing": "east" } } },
              { "type": "area", "id": "maze", "name": "Deep Maze",
                "map": ["+--+--+", "|     |", "+--+--+"],
                "entries": { "deep": { "at": [1, 0], "facing": "west" } } },
              { "type": "event", "id": "inn", "kind": "rest", "text": "A night passes.",
                "resting": "rules:day_rest", "periods": 1, "tracks": ["rules:mp"] }
            ]
            """);
    }

    [Fact]
    public void FieldSpellValidationRejectsMalformedFieldBlocks()
    {
        using TempModules modules = new();
        modules.Write("rules/module.json", """
            { "format": 1, "id": "rules", "kind": "ruleset", "version": "0.1.0", "title": "Bad Field Rules", "requires": [], "provenance": "Test" }
            """);
        modules.Write("rules/defs.json", """
            [
              { "type": "attribute", "id": "mind", "name": "Mind", "min": 3, "max": 18, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "condition", "id": "bleed", "name": "Bleed", "modifiers": [], "outside_combat": "end", "each_turn": [{ "op": "damage", "track": "hp", "amount": "1", "to": "self" }] },
              { "type": "character-creation", "id": "std", "name": "Std", "attributes": ["mind"], "attribute_roll": "3d6", "assignment": "in-order" },
              { "type": "class", "id": "sage", "name": "Sage", "levels": [{ "xp": 0, "hp": "10" }], "actions": [] },
              {
                "type": "spell", "id": "empty_field", "name": "Empty", "lists": { "sage": 1 },
                "range": "Self", "duration": "Instant", "area": "Self", "casting_time": "1",
                "field": { "target": "none" }, "description": "Does nothing."
              },
              {
                "type": "spell", "id": "bad_ops", "name": "Bad Ops", "lists": { "sage": 1 },
                "range": "Self", "duration": "Instant", "area": "Self", "casting_time": "1",
                "field": {
                  "target": "none",
                  "duration_days": "1",
                  "operations": [
                    { "op": "apply_condition", "condition": "bleed", "rounds": "2" }
                  ]
                },
                "description": "Invalid field ops."
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "rules"), [modules.Root]);
        Assert.NotEmpty(set.Diagnostics);
        Assert.Contains(set.Diagnostics, d => d.Rule == "spell.field" && d.JsonPath == "$[5].field");
        Assert.Contains(set.Diagnostics, d => d.Rule == "spell.field" && d.JsonPath == "$[6].field.target");
        Assert.Contains(set.Diagnostics, d => d.Rule == "spell.field" && d.JsonPath == "$[6].field.operations[0].rounds");
        Assert.Contains(set.Diagnostics, d => d.Rule == "spell.field" && d.JsonPath == "$[6].field.operations[0].condition");
    }

    [Fact]
    public void AllyFieldSpellHonorsSelfAndTargetRecipientsForDistinctAndSameCaster()
    {
        using TempModules modules = new();
        modules.Write("rules/module.json", """
            { "format": 1, "id": "rules", "kind": "ruleset", "version": "0.1.0", "title": "Self-To Field Rules", "requires": [], "provenance": "Test" }
            """);
        modules.Write("rules/defs.json", """
            [
              { "type": "attribute", "id": "mind", "name": "Mind", "min": 3, "max": 18, "default": 10 },
              { "type": "track", "id": "hp", "name": "HP", "from_levels": true },
              { "type": "condition", "id": "warded", "name": "Warded", "modifiers": [] },
              { "type": "condition", "id": "drained", "name": "Drained", "modifiers": [] },
              { "type": "condition", "id": "focused", "name": "Focused", "modifiers": [] },
              { "type": "character-creation", "id": "std", "name": "Std", "attributes": ["mind"], "attribute_roll": "3d6", "assignment": "in-order" },
              { "type": "class", "id": "sage", "name": "Sage", "levels": [{ "xp": 0, "hp": "20" }], "actions": [] },
              {
                "type": "spell", "id": "blood_mend", "name": "Blood Mend", "lists": { "sage": 1 },
                "range": "Touch", "duration": "1 day", "area": "1 ally", "casting_time": "1 action",
                "description": "Mends an ally at the cost of the caster's vitality.",
                "field": {
                  "target": "ally",
                  "duration_days": "1",
                  "operations": [
                    { "op": "heal", "track": "hp", "amount": "5" },
                    { "op": "damage", "track": "hp", "amount": "2", "to": "self" },
                    { "op": "apply_condition", "condition": "warded" },
                    { "op": "apply_condition", "condition": "drained", "to": "self" },
                    { "op": "remove_condition", "condition": "focused", "to": "self" }
                  ]
                }
              }
            ]
            """);
        modules.Write("art/module.json", """
            { "format": 1, "id": "art", "kind": "assets", "version": "0.1.0", "title": "Empty Art", "requires": [], "provenance": "Test" }
            """);
        modules.Write("tale/module.json", """
            { "format": 1, "id": "tale", "kind": "campaign", "version": "0.1.0", "title": "Blood Mend Tale",
              "requires": [{ "id": "rules", "version": "^0.1.0" }, { "id": "art", "version": "^0.1.0" }], "provenance": "Test" }
            """);
        modules.Write("tale/campaign.json", """
            { "type": "campaign", "id": "tale", "name": "Blood Mend Tale",
              "start": { "area": "hall", "entry": "in" }, "party": { "min": 2, "max": 2 } }
            """);
        modules.Write("tale/hall.json", """
            { "type": "area", "id": "hall", "name": "Hall",
              "map": ["+--+", "|  |", "+--+"],
              "entries": { "in": { "at": [0, 0], "facing": "east" } } }
            """);

        ModuleSet set = ModuleLoader.Load(Path.Combine(modules.Root, "tale"), [modules.Root]);
        Assert.Empty(set.Diagnostics);
        RuleSet rules = set.Rules!;

        List<ModuleDiagnostic> problems = [];
        Character caster = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest("Lyra", "rules:sage", null, Attributes: new Dictionary<string, decimal> { ["mind"] = 12 }),
            new DiceRoller(DeterministicRandom.Shared, 1, "test.caster"),
            problems)!;
        Character ally = CharacterRules.Create(
            rules,
            Character.StampsOf(set),
            new CreationRequest("Bram", "rules:sage", null, Attributes: new Dictionary<string, decimal> { ["mind"] = 10 }),
            new DiceRoller(DeterministicRandom.Shared, 2, "test.ally"),
            problems)!;
        Assert.Empty(problems);

        Definition bloodMend = rules.Find(DefinitionTypes.Spell, "rules:blood_mend", out _)!;
        Definition warded = rules.Find(DefinitionTypes.Condition, "rules:warded", out _)!;
        Definition drained = rules.Find(DefinitionTypes.Condition, "rules:drained", out _)!;
        Definition focused = rules.Find(DefinitionTypes.Condition, "rules:focused", out _)!;

        caster.Spells.Add(bloodMend);
        caster.Tracks["hp"].Current = 12;
        ally.Tracks["hp"].Current = 10;
        caster.ActiveConditions.Apply(focused, RustyTales.Core.Conditions.ConditionExpiry.Days(5));
        ally.ActiveConditions.Apply(focused, RustyTales.Core.Conditions.ConditionExpiry.Days(5));

        CampaignState state = CampaignRunner.NewState(rules, rules.Find(DefinitionTypes.Campaign, "tale", out _)!, [caster, ally], 19);
        caster = state.Party[0];
        ally = state.Party[1];
        CampaignRunner runner = new(rules, state);
        runner.Begin(DeterministicRandom.Shared);

        // Distinct caster (member 1) -> ally (member 2).
        List<PlayFact> distinctCast = runner.Execute("cast 1 blood_mend 2", DeterministicRandom.Shared);
        Assert.Equal(10, caster.Tracks["hp"].Current);
        Assert.Equal(15, ally.Tracks["hp"].Current);
        Assert.DoesNotContain(warded, caster.Conditions);
        Assert.Contains(drained, caster.Conditions);
        Assert.True(caster.ActiveConditions.TryGetExpiryDays(drained, out decimal drainedDays));
        Assert.Equal(1, drainedDays);
        Assert.DoesNotContain(focused, caster.Conditions);
        Assert.False(caster.ActiveConditions.TryGetExpiryDays(focused, out _));

        Assert.Contains(warded, ally.Conditions);
        Assert.True(ally.ActiveConditions.TryGetExpiryDays(warded, out decimal allyWardDays));
        Assert.Equal(1, allyWardDays);
        Assert.DoesNotContain(drained, ally.Conditions);
        Assert.Contains(focused, ally.Conditions);
        Assert.True(ally.ActiveConditions.TryGetExpiryDays(focused, out decimal allyFocusDays));
        Assert.Equal(5, allyFocusDays);

        SceneHealFact healFact = Assert.Single(distinctCast.OfType<SceneHealFact>());
        Assert.Equal(2, healFact.Member);
        Assert.Equal("Bram", healFact.Who);
        Assert.Equal(5, healFact.Amount);

        SceneDamageFact damageFact = Assert.Single(distinctCast.OfType<SceneDamageFact>());
        Assert.Equal(1, damageFact.Member);
        Assert.Equal("Lyra", damageFact.Who);
        Assert.Equal(2, damageFact.Amount);

        Assert.Contains(distinctCast.OfType<SceneConditionFact>(), f => f.Member == 2 && f.Who == "Bram" && f.Condition == "Warded" && f.Applied);
        Assert.Contains(distinctCast.OfType<SceneConditionFact>(), f => f.Member == 1 && f.Who == "Lyra" && f.Condition == "Drained" && f.Applied);
        Assert.Contains(distinctCast.OfType<SceneConditionFact>(), f => f.Member == 1 && f.Who == "Lyra" && f.Condition == "Focused" && !f.Applied);

        // Same character as both caster and recipient (member 1 -> member 1): +5 heal then -2 damage = net +3 HP without overwrite.
        List<PlayFact> selfCast = runner.Execute("cast 1 blood_mend 1", DeterministicRandom.Shared);
        Assert.Equal(13, caster.Tracks["hp"].Current);
        Assert.Contains(warded, caster.Conditions);
        Assert.True(caster.ActiveConditions.TryGetExpiryDays(warded, out decimal selfWardDays));
        Assert.Equal(1, selfWardDays);
        Assert.Contains(drained, caster.Conditions);
        Assert.True(caster.ActiveConditions.TryGetExpiryDays(drained, out decimal selfDrainedDays));
        Assert.Equal(1, selfDrainedDays);
        Assert.Equal(1, Assert.Single(selfCast.OfType<SceneHealFact>()).Member);
        Assert.Equal(1, Assert.Single(selfCast.OfType<SceneDamageFact>()).Member);
    }

    private static string RepoRoot
    {
        get
        {
            DirectoryInfo? dir = new(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "RustyTales.slnx")))
            {
                dir = dir.Parent;
            }

            return dir!.FullName;
        }
    }
}
