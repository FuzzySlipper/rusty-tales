using RustyTales.Core.Characters;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>Builds canonical characters for tests via <see cref="CharacterMaker.Build"/> without any creation wizard.</summary>
internal static class TestHeroes
{
    public static Character? TryBuild(
        RuleSet rules,
        IReadOnlyList<ModuleStamp> modules,
        string name,
        string? @class = null,
        string? race = null,
        IReadOnlyDictionary<string, decimal>? attributes = null,
        IReadOnlyList<string>? features = null,
        IReadOnlyList<string>? classes = null,
        IReadOnlyDictionary<string, string>? traits = null,
        IReadOnlyList<string>? tags = null,
        int? age = null,
        DiceRoller? dice = null,
        List<ModuleDiagnostic>? problems = null)
    {
        IReadOnlyList<string>? resolvedClasses = classes ?? (@class is not null ? [@class] : null);
        CharacterBuildSpec spec = new(
            name,
            Race: race,
            Classes: resolvedClasses,
            Attributes: attributes,
            Features: features,
            Traits: traits,
            Tags: tags,
            Age: age);
        return CharacterMaker.Build(
            rules,
            modules,
            spec,
            dice ?? new DiceRoller(DeterministicRandom.Shared, 1, "test.hero"),
            problems ?? []);
    }

    public static Character Build(
        RuleSet rules,
        IReadOnlyList<ModuleStamp> modules,
        string name,
        string? @class = null,
        string? race = null,
        IReadOnlyDictionary<string, decimal>? attributes = null,
        IReadOnlyList<string>? features = null,
        IReadOnlyList<string>? classes = null,
        IReadOnlyDictionary<string, string>? traits = null,
        IReadOnlyList<string>? tags = null,
        int? age = null,
        DiceRoller? dice = null)
    {
        List<ModuleDiagnostic> problems = [];
        Character? hero = TryBuild(rules, modules, name, @class, race, attributes, features, classes, traits, tags, age, dice, problems);
        Assert.Empty(problems);
        Assert.NotNull(hero);
        return hero!;
    }
}
