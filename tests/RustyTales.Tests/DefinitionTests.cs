using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Modules;
using static RustyTales.Tests.TempModules;

namespace RustyTales.Tests;

public sealed class DefinitionTests
{
    public static TheoryData<string> TypeNames => [.. DefinitionTypes.All.Concat(TalesDomains.Default.DefinitionTypes).Select(type => type.Name)];

    [Theory]
    [MemberData(nameof(TypeNames))]
    public void SchemaExamplesAreValidDefinitions(string typeName)
    {
        DefinitionType type = DefinitionReader.FindType(typeName, TalesDomains.Default)!;
        using JsonDocument example = JsonDocument.Parse(type.Example);
        List<ModuleDiagnostic> diagnostics = [];

        Definition? definition = DefinitionReader.Read(example.RootElement, "example", "example.json", diagnostics, TalesDomains.Default);

        Assert.Empty(diagnostics);
        Assert.Equal(typeName, definition!.Type.Name);
    }

    [Fact]
    public void FieldProblemsNameTheFieldAndWhatItTakes()
    {
        using TempModules modules = new();
        string root = Rules.WriteSmallRuleset(modules);
        modules.Write("rules/bad.json", """
            { "type": "class", "id": "Bad-Id", "name": 3, "colour": "red" }
            """);

        ModuleSet set = ModuleLoader.Load(root, []);

        Assert.Equal(
            [
                ("definition.unknown-field", "$.colour"),
                ("definition.field-type", "$.name"),
                ("definition.field-required", "$"),
                ("definition.id", "$.id"),
            ],
            set.Diagnostics.Select(diagnostic => (diagnostic.Rule, diagnostic.JsonPath!)));
        Assert.Contains("Missing required field \"levels\"", Message(set, "definition.field-required"), StringComparison.Ordinal);
        Assert.Null(set.Rules);
    }

    [Fact]
    public void ReferencesMustExist()
    {
        using TempModules modules = new();
        string root = Rules.WriteSmallRuleset(modules);
        modules.Write("rules/elf.json", """{ "type": "race", "id": "elf", "name": "Elf", "classes": ["wizard"], "ability_limits": { "dex": [7, 19] } }""");

        ModuleSet set = ModuleLoader.Load(root, []);

        Assert.Equal(["reference.stat", "reference.not-found"], set.Diagnostics.Select(diagnostic => diagnostic.Rule));
        Assert.Contains("Attributes: str", set.Diagnostics[0].Message, StringComparison.Ordinal);
        Assert.Contains("class IDs in 'rules': warrior", set.Diagnostics[1].Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ReferencesNeedTheModuleInRequires()
    {
        using TempModules modules = new();
        modules.Module("art", "assets");
        modules.Write("art/shades.json", """{ "type": "table", "id": "shades", "keys": [ { "name": "n", "type": "number" } ], "value": "number", "rows": [ [1, 1] ] }""");
        modules.Module("rules", "ruleset", requires: Require("art", "*"));
        string extension = modules.Module("house", "extension", requires: Require("rules", "*"));
        modules.Write("house/shade.json", """{ "type": "derived", "id": "shade", "name": "Shade", "value": "table(art:shades, 1)" }""");
        modules.Write("house/elf.json", """{ "type": "race", "id": "elf", "name": "Elf", "classes": ["art:warrior"] }""");

        ModuleSet set = ModuleLoader.Load(extension, []);

        Assert.Equal(["reference.module", "expression.type"], set.Diagnostics.Select(diagnostic => diagnostic.Rule));
        Assert.All(set.Diagnostics, diagnostic => Assert.Contains("which 'house' does not require", diagnostic.Message, StringComparison.Ordinal));
    }

    [Fact]
    public void CrossModuleReferencesResolve()
    {
        using TempModules modules = new();
        Rules.WriteSmallRuleset(modules);
        string extension = modules.Module("house", "extension", requires: Require("rules", "*"));
        modules.Write("house/elf.json", """{ "type": "race", "id": "elf", "name": "Elf", "classes": ["rules:warrior"], "modifiers": [ { "stat": "hit", "value": "table(rules:bonus, self.str)" } ] }""");

        ModuleSet set = ModuleLoader.Load(extension, []);

        Assert.Empty(set.Diagnostics);
        Definition elf = set.Rules!.Find(DefinitionTypes.Race, "house:elf", out _)!;
        Assert.Equal("rules:warrior", set.Rules.Reference(elf, "$.classes[0]").QualifiedId);
    }

    [Fact]
    public void DerivedValuesMustNotLoop()
    {
        using TempModules modules = new();
        string root = Rules.WriteSmallRuleset(modules);
        modules.Write("rules/a.json", """{ "type": "derived", "id": "a", "name": "A", "value": "self.b + 1" }""");
        modules.Write("rules/b.json", """{ "type": "derived", "id": "b", "name": "B", "value": "self.a" }""");

        ModuleSet set = ModuleLoader.Load(root, []);

        Assert.Contains(set.Diagnostics, diagnostic => diagnostic.Message.Contains("'a' depends on itself", StringComparison.Ordinal));
    }

    [Fact]
    public void ExpressionsAreCheckedAgainstTheirField()
    {
        using TempModules modules = new();
        string root = Rules.WriteSmallRuleset(modules);
        modules.Write("rules/hit_check.json", """{ "type": "check", "id": "hit_check", "name": "Hit", "roll": "self.class", "target": "1d20 +", "succeeds": "at-least" }""");
        modules.Write("rules/flag.json", """{ "type": "condition", "id": "flag", "name": "Flag", "modifiers": [ { "stat": "strong", "value": "1" } ] }""");

        ModuleSet set = ModuleLoader.Load(root, []);

        Assert.Equal(
            [("expression.syntax", "$.target"), ("expression.type", "$.modifiers[0].stat"), ("expression.type", "$.roll")],
            set.Diagnostics.Select(diagnostic => (diagnostic.Rule, diagnostic.JsonPath!)).Order());
        Assert.Contains("needs a number, but the expression gives a text", Message(set, "expression.type"), StringComparison.Ordinal);
    }

    [Fact]
    public void StatsAndTableRowsMustBeUnique()
    {
        using TempModules modules = new();
        Rules.WriteSmallRuleset(modules);
        string extension = modules.Module("house", "extension", requires: Require("rules", "*"));
        modules.Write("house/str.json", """{ "type": "derived", "id": "str", "name": "Str", "value": "1" }""");
        modules.Write("house/level.json", """{ "type": "attribute", "id": "level", "name": "Level", "min": 1, "max": 9 }""");
        modules.Write("house/odd.json", """{ "type": "table", "id": "odd", "keys": [ { "name": "n", "type": "number" } ], "value": "number", "rows": [ ["1-5", 1], ["5+", 2] ] }""");

        ModuleSet set = ModuleLoader.Load(extension, []);

        Assert.Equal(["stat.reserved", "stat.duplicate", "table.overlap"], set.Diagnostics.Select(diagnostic => diagnostic.Rule));
    }

    [Fact]
    public void StatsCantReadThemselvesThroughModifiersOrMonsterStats()
    {
        using TempModules modules = new();
        string root = Rules.WriteSmallRuleset(modules);
        modules.Write("rules/grow.json", """{ "type": "condition", "id": "grow", "name": "Grow", "modifiers": [ { "stat": "str", "value": "floor(self.str / 2)" } ] }""");
        modules.Write("rules/brute.json", """
            { "type": "character", "id": "brute", "name": "Brute",
              "vitals": { "tracks": { "hit_points": "1d8" } },
              "stats": { "str": "self.str + 1", "strong": "1" },
              "combat": { "acts_as": { "class": "warrior", "level": 1 }, "xp": 5 } }
            """);

        ModuleSet set = ModuleLoader.Load(root, []);

        Assert.Equal(
            [("modifier.loop", "$.modifiers[0].value"), ("modifier.loop", "$.stats.str"), ("expression.type", "$.stats.strong")],
            set.Diagnostics.Select(diagnostic => (diagnostic.Rule, diagnostic.JsonPath!)));
    }

    [Fact]
    public void TableNumbersMustFitInADecimal()
    {
        using TempModules modules = new();
        string root = Rules.WriteSmallRuleset(modules);
        modules.Write("rules/huge.json", """{ "type": "table", "id": "huge", "keys": [ { "name": "n", "type": "number" } ], "value": "number", "rows": [ [1, 1e400] ] }""");
        modules.Write("rules/big.json", """{ "type": "derived", "id": "big", "name": "Big", "value": "99999999999999999999999999999999 + 1" }""");

        ModuleSet set = ModuleLoader.Load(root, []);

        Assert.Equal(["definition.table-row"], set.Diagnostics.Select(diagnostic => diagnostic.Rule));
        modules.Write("rules/huge.json", """{ "type": "table", "id": "huge", "keys": [ { "name": "n", "type": "number" } ], "value": "number", "rows": [ [1, 1] ] }""");
        ModuleSet again = ModuleLoader.Load(root, []);
        Assert.Contains("too large to be a number", Assert.Single(again.Diagnostics).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AdvancementDecidesWhereLevelExperienceIsGiven()
    {
        using TempModules modules = new();
        string root = Rules.WriteSmallRuleset(modules);
        modules.Write("rules/advancement.json", """
            { "type": "advancement", "id": "levels", "name": "Levels", "experience": "character", "levels": [0, 500, 400] }
            """);
        modules.Write("rules/second.json", """{ "type": "advancement", "id": "second", "name": "Second", "experience": "class" }""");
        modules.Write("rules/rogue.json", """
            { "type": "class", "id": "rogue", "name": "Rogue", "levels": [ { "hp": "1d6" } ],
              "modifiers": [ { "stat": "hit", "value": "class.level" } ] }
            """);
        modules.Write("rules/sneaky.json", """{ "type": "condition", "id": "sneaky", "name": "Sneaky", "modifiers": [ { "stat": "hit", "value": "class.level" } ] }""");

        ModuleSet set = ModuleLoader.Load(root, []);
        Assert.Equal(("definition.field-value", "$.levels[2]"), Assert.Single(set.Diagnostics.Select(diagnostic => (diagnostic.Rule, diagnostic.JsonPath!))));

        // A set has one advancement; the small ruleset's warrior gives xp, which experience by character
        // doesn't take; class.level is read only in a class's modifiers.
        modules.Write("rules/advancement.json", """{ "type": "advancement", "id": "levels", "name": "Levels", "experience": "character", "levels": [0, 500] }""");
        set = ModuleLoader.Load(root, []);
        Assert.Equal(
            [
                ("advancement.duplicate", "$.id"),
                ("class.xp", "$.levels[0].xp"),
                ("expression.type", "$.modifiers[0].value"),
            ],
            set.Diagnostics.Select(diagnostic => (diagnostic.Rule, diagnostic.JsonPath!)).Order());
        Assert.Contains("isn't available here", Message(set, "expression.type"), StringComparison.Ordinal);
    }

    [Fact]
    public void GrantsNeedAFeatureOfTheirKind()
    {
        using TempModules modules = new();
        string root = Rules.WriteSmallRuleset(modules);
        modules.Write("rules/brave.json", """{ "type": "feature", "id": "brave", "name": "Brave", "kind": "feat" }""");
        modules.Write("rules/rogue.json", """
            { "type": "class", "id": "rogue", "name": "Rogue", "levels": [ { "xp": 0, "hp": "1d6", "grants": [ { "kind": "talent" }, { "kind": "feat", "count": 0 } ] } ] }
            """);

        ModuleSet set = ModuleLoader.Load(root, []);

        Assert.Equal(
            [("grant.count", "$.levels[0].grants[1].count"), ("grant.kind", "$.levels[0].grants[0].kind")],
            set.Diagnostics.Select(diagnostic => (diagnostic.Rule, diagnostic.JsonPath!)).Order());
        Assert.Contains("Feature kinds: feat.", Message(set, "grant.kind"), StringComparison.Ordinal);
    }

    [Fact]
    public void AgainstReadsTheTargetOfACheckModifierOnly()
    {
        using TempModules modules = new();
        string root = Rules.WriteSmallRuleset(modules);
        modules.Write("rules/attack.json", """{ "type": "check", "id": "attack", "name": "Attack", "roll": "1d20", "target": "10", "succeeds": "at-least" }""");
        modules.Write("rules/bold.json", """
            { "type": "condition", "id": "bold", "name": "Bold", "modifiers": [
              { "check": "attack", "value": "2", "against": "target.condition.ready" },
              { "stat": "hit", "value": "1", "against": "true" } ] }
            """);

        ModuleSet set = ModuleLoader.Load(root, []);

        Assert.Equal(("definition.field-value", "$.modifiers[1].against"), Assert.Single(set.Diagnostics.Select(diagnostic => (diagnostic.Rule, diagnostic.JsonPath!))));
    }

    [Fact]
    public void ConditionValuesAreDeclaredAndGivenByName()
    {
        using TempModules modules = new();
        string root = Rules.WriteSmallRuleset(modules);
        modules.Write("rules/burning.json", """
            { "type": "condition", "id": "burning", "name": "Burning", "values": { "amount": 2 }, "modifiers": [ { "stat": "hit", "value": "-condition.heat" } ],
              "outside_combat": "end", "end_of_turn": [ { "op": "damage", "amount": "condition.amount", "to": "self" } ] }
            """);
        modules.Write("rules/ember.json", """
            { "type": "action", "id": "ember", "name": "Ember", "cost": { "action": 1 }, "target": "enemy",
              "always": [ { "op": "apply_condition", "condition": "burning", "values": { "amount": "1d4", "heat": "1" } } ] }
            """);
        modules.Write("rules/combat.json", """
            { "type": "combat", "id": "standard", "name": "Standard", "initiative": "1d6", "initiative_by": "side", "initiative_order": "highest-first", "initiative_each": "round",
              "round_seconds": 6, "budget": [ { "id": "action", "per_turn": "1 + self.hit" } ], "track": "hit_points", "defeated": "self.hit_points <= 0", "dead": "never" }
            """);

        ModuleSet set = ModuleLoader.Load(root, []);

        Assert.Equal(
            [("condition.value", "$.always[0].values.heat"), ("expression.type", "$.modifiers[0].value")],
            set.Diagnostics.Select(diagnostic => (diagnostic.Rule, diagnostic.JsonPath!)).Order());
        Assert.Contains("Its values: amount", Message(set, "expression.type"), StringComparison.Ordinal);
    }

    [Fact]
    public void MultiDefinitionFilesLoadResolveAndEvaluate()
    {
        using TempModules modules = new();
        string root = Rules.WriteSmallRuleset(modules);
        modules.Write("rules/empty.json", "[]");
        modules.Write("rules/bundle.json", """
            [
              { "type": "currency", "id": "silver", "name": "Silver" },
              { "type": "item", "id": "dagger", "name": "Dagger", "kind": "weapon", "cost": 2, "currency": "silver", "weight": 1,
                "modifiers": [ { "stat": "hit", "value": "1" } ] },
              { "type": "race", "id": "elf", "name": "Elf", "classes": ["warrior"],
                "modifiers": [ { "stat": "hit", "value": "table(bonus, self.str)" } ] },
              { "type": "character", "id": "goblin", "name": "Goblin",
                "vitals": { "tracks": { "hit_points": "1d6" } },
                "stats": { "hit": "self.str + 1" },
                "combat": { "acts_as": { "class": "warrior", "level": 1 }, "xp": 10 } }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(root, []);

        Assert.Empty(set.Diagnostics);
        Definition dagger = set.Rules!.Find(DefinitionTypes.Item, "rules:dagger", out _)!;
        Definition elf = set.Rules.Find(DefinitionTypes.Race, "rules:elf", out _)!;
        Definition goblin = set.Rules.Find(DefinitionTypes.Character, "rules:goblin", out _)!;
        Assert.Equal("$[1]", dagger.RootPath);
        Assert.Equal("rules:silver", set.Rules.Reference(dagger, "$.currency").QualifiedId);
        Assert.Equal("rules:warrior", set.Rules.Reference(elf, "$.classes[0]").QualifiedId);
        Assert.Equal("rules:warrior", set.Rules.Reference(goblin, "$.combat.acts_as.class").QualifiedId);
        Assert.True(set.Rules.TryExpression(goblin, "$.stats.hit", out _));
        Assert.True(set.Rules.TryExpression(dagger, "$.modifiers[0].value", out _));
        Assert.True(set.Rules.TryExpression(elf, "$.modifiers[0].value", out _));
    }

    [Fact]
    public void MultiDefinitionFileDiagnosticsReportArrayIndices()
    {
        using TempModules modules = new();
        string root = Rules.WriteSmallRuleset(modules);
        modules.Write("rules/bad_entries.json", """
            [
              42,
              { "type": "nonsense", "id": "x" },
              { "type": "class", "id": "Bad-Id", "name": 3, "colour": "red" }
            ]
            """);

        ModuleSet readerSet = ModuleLoader.Load(root, []);

        Assert.Equal(
            [
                ("definition.type-missing", "$[0].type"),
                ("definition.type-unknown", "$[1].type"),
                ("definition.unknown-field", "$[2].colour"),
                ("definition.field-type", "$[2].name"),
                ("definition.field-required", "$[2]"),
                ("definition.id", "$[2].id"),
            ],
            readerSet.Diagnostics.Select(diagnostic => (diagnostic.Rule, diagnostic.JsonPath!)));

        modules.Write("rules/bad_entries.json", """
            [
              { "type": "currency", "id": "silver", "name": "Silver" },
              { "type": "race", "id": "elf", "name": "Elf", "classes": ["wizard"] },
              { "type": "condition", "id": "flag", "name": "Flag", "modifiers": [ { "stat": "strong", "value": "1" } ] },
              { "type": "currency", "id": "silver", "name": "Duplicate Silver" }
            ]
            """);

        ModuleSet builderSet = ModuleLoader.Load(root, []);

        Assert.Equal(
            [
                ("definition.duplicate", "$[3].id"),
                ("expression.type", "$[2].modifiers[0].stat"),
                ("reference.not-found", "$[1].classes[0]"),
            ],
            builderSet.Diagnostics.Select(diagnostic => (diagnostic.Rule, diagnostic.JsonPath!)).Order());
    }

    [Fact]
    public void MultiDefinitionCharacterDiagnosticsReportArrayIndices()
    {
        using TempModules modules = new();
        string root = Rules.WriteSmallRuleset(modules);
        modules.Write("rules/characters.json", """
            [
              { "type": "currency", "id": "silver", "name": "Silver" },
              {
                "type": "character",
                "id": "broken_guide",
                "name": "Guide",
                "race": "rules:missing_race",
                "vitals": { "tracks": { "hit_points": { "current": 4, "max": 4 } } },
                "stats": { "str": 10 },
                "progression": { "creation": "rules:standard", "levels": [ { "class": "rules:warrior", "gain": 4 } ], "experience": 0 },
                "belongings": { "balances": { "gold": 0 } }
              }
            ]
            """);

        ModuleSet set = ModuleLoader.Load(root, []);

        Assert.Contains(set.Diagnostics, diagnostic =>
            diagnostic.JsonPath is not null
            && diagnostic.JsonPath.StartsWith("$[1].race", StringComparison.Ordinal));
    }

    private static string Message(ModuleSet set, string rule) => set.Diagnostics.First(diagnostic => diagnostic.Rule == rule).Message;
}
