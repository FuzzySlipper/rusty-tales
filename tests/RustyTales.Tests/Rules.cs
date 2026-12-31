using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;

namespace RustyTales.Tests;

/// <summary>Loads rule sets for tests: the first-party classic ruleset, or a small one written for a test.</summary>
internal static class Rules
{
    public static string RepositoryRoot { get; } = FindRoot();

    /// <summary>Product content root (<c>src/RustyTales.Game/Content</c>) holding framework shaders (<c>*.wgsl</c>).</summary>
    public static string GameContentRoot => Path.Combine(RepositoryRoot, "src", "RustyTales.Game", "Content");

    /// <summary>First-party reference rulesets directory (<c>modules/</c>).</summary>
    public static string ModulesRoot => Path.Combine(RepositoryRoot, "modules");

    /// <summary>Compact synthetic test fixture modules (<c>tests/RustyTales.Tests/Fixtures/</c>).</summary>
    public static string FixturesRoot => Path.Combine(RepositoryRoot, "tests", "RustyTales.Tests", "Fixtures");

    /// <summary>Search roots covering compact test fixtures and first-party reference rulesets.</summary>
    public static string[] TestSearchPaths => [FixturesRoot, ModulesRoot];

    /// <summary>Sibling <c>tales-shorts</c> repository root (used only by optional sibling-repo proofs).</summary>
    public static string TalesShortsRoot => Path.GetFullPath(Path.Combine(RepositoryRoot, "..", "tales-shorts"));

    /// <summary>Sibling <c>tales-shorts</c> showcase modules directory (used only by optional sibling-repo proofs).</summary>
    public static string TalesShortsModulesRoot => Path.Combine(TalesShortsRoot, "modules");

    /// <summary>Resolves a test module by ID from compact test fixtures first, else <c>modules/</c>.</summary>
    public static string TestModulePath(string id)
    {
        string fixture = Path.Combine(FixturesRoot, id);
        return Directory.Exists(fixture) ? fixture : Path.Combine(ModulesRoot, id);
    }

    public static string ClassicPath => Path.Combine(ModulesRoot, "classic");

    public static RuleSet Classic()
    {
        return LoadValid(ClassicPath);
    }

    /// <summary>A creature of <paramref name="definition"/>, with the tags its characters are made with.</summary>
    public static Creature CreatureOf(RuleSet rules, Definition definition, string label)
    {
        Creature creature = new(label) { Template = definition };
        creature.Tags.UnionWith(rules.TagsOf(definition));
        return creature;
    }

    /// <summary>A ruleset module "rules" with str (default 10), a strength table and a few derived values.</summary>
    public static string WriteSmallRuleset(TempModules modules)
    {
        string root = modules.Module("rules", "ruleset");
        modules.Write("rules/gold.json", """{ "type": "currency", "id": "gold", "name": "Gold" }""");
        modules.Write("rules/hit_points.json", """{ "type": "track", "id": "hit_points", "name": "Hit points", "from_levels": true }""");
        modules.Write("rules/str.json", """{ "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 18, "default": 10 }""");
        modules.Write("rules/bonus.json", """
            { "type": "table", "id": "bonus", "keys": [ { "name": "score", "type": "number" } ], "value": "number",
              "rows": [ [3, -3], ["4-8", -1], ["9-12", 0], ["13+", 2] ] }
            """);
        modules.Write("rules/class_bonus.json", """
            { "type": "table", "id": "class_bonus", "keys": [ { "name": "class", "type": "text" }, { "name": "level", "type": "number" } ], "value": "number",
              "rows": [ ["warrior", "1-3", 1], ["warrior", "4+", 2] ] }
            """);
        modules.Write("rules/hit.json", """{ "type": "derived", "id": "hit", "name": "Hit bonus", "value": "table(bonus, self.str)" }""");
        modules.Write("rules/strong.json", """{ "type": "derived", "id": "strong", "name": "Strong", "value": "self.str >= 13" }""");
        modules.Write("rules/warrior.json", """{ "type": "class", "id": "warrior", "name": "Warrior", "levels": [ { "xp": 0, "hp": "1d10" } ], "starting": { "gold": "5" } }""");
        modules.Write("rules/ready.json", """{ "type": "condition", "id": "ready", "name": "Ready", "modifiers": [ { "stat": "hit", "value": "1" } ] }""");
        return root;
    }

    public static RuleSet LoadValid(string path)
    {
        ModuleSet set = ModuleLoader.Load(path, []);
        Assert.Empty(set.Diagnostics);
        return set.Rules!;
    }

    private static string FindRoot()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "RustyTales.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("Can't find the repository root from the test output directory.");
    }
}
