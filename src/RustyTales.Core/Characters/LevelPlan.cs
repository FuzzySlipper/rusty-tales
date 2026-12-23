using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Characters;

/// <summary>
/// Levels no player chooses for: those of a character who isn't the player's, taken with the choices its
/// definition's <c>progression.plan</c> makes, and those an operation gives.
/// </summary>
internal static class LevelPlan
{
    /// <summary>The definition field with the choices for levels to come.</summary>
    internal static Field Field { get; } = new(
        "plan",
        new ListKind(new ObjectKind(
        [
            new("level", new IntegerKind(), true, "The character level these choices are for."),
            new("class", new ReferenceKind("class"), false, "The class the level is taken in; without it, the class of the level before."),
            new("features", new ListKind(new ReferenceKind("feature")), false, "The features it takes with the level, for each choice the level gives."),
            new("boosts", new ListKind(new StatKind(true)), false, "The attributes it raises with the level, where the advancement's level_boosts give any."),
        ])),
        false,
        "The choices it makes for levels it has yet to take while no player controls it, for example [ { \"level\": 3, \"features\": [\"toughness\"] } ]. It takes those levels as soon as it earns them, without training. Someone who goes about by themselves or in another party needs a plan for every level that gives a choice.");

    /// <summary>The choices for one level, or null when the plan has none for it.</summary>
    private sealed record Planned(Definition? Class, IReadOnlyList<string> Features, IReadOnlyList<string> Boosts);

    private static Planned? For(RuleSet rules, Character character, int level)
    {
        if (character.Template is not Definition definition || !definition.TryGet("progression.plan", out JsonElement plan))
        {
            return null;
        }

        for (int index = 0; index < plan.GetArrayLength(); index++)
        {
            if (plan[index].GetProperty("level").GetInt32() != level)
            {
                continue;
            }

            string path = $"$.progression.plan[{index}]";
            int features = plan[index].TryGetProperty("features", out JsonElement chosen) ? chosen.GetArrayLength() : 0;
            return new Planned(
                rules.TryReference(definition, $"{path}.class"),
                [.. Enumerable.Range(0, features).Select(item => rules.Reference(definition, $"{path}.features[{item}]").QualifiedId)],
                plan[index].TryGetProperty("boosts", out JsonElement boosts) ? [.. boosts.EnumerateArray().Select(boost => boost.GetString()!)] : []);
        }

        return null;
    }

    /// <summary>
    /// Takes the levels <paramref name="character"/> has the experience for as its plan has them, at most
    /// <paramref name="most"/> of them. One that needs a choice the plan doesn't make waits, with the reason in
    /// <paramref name="problems"/>.
    /// </summary>
    public static List<LevelGain> Take(RuleSet rules, Character character, DiceRoller dice, List<ModuleDiagnostic> problems, CharacterRules.LevelHooks? hooks = null, int most = int.MaxValue)
    {
        List<LevelGain> taken = [];
        while (taken.Count < most)
        {
            Planned? planned = For(rules, character, character.Level + 1);
            if (!CharacterRules.ReadyToLevel(rules, character, planned?.Class))
            {
                break;
            }

            List<LevelGain>? gains = CharacterRules.AddExperience(
                rules,
                character,
                0,
                dice,
                problems,
                planned?.Class?.QualifiedId,
                planned?.Features,
                planned?.Boosts,
                trained: true,
                oneLevel: true,
                hooks: hooks);
            if (gains is not { Count: > 0 })
            {
                break;
            }

            taken.AddRange(gains);
        }

        return taken;
    }

    /// <summary>
    /// Gives <paramref name="character"/> <paramref name="count"/> levels and the experience they stand for: as its plan
    /// has them, or for one of the player's (<paramref name="chooses"/>) those that need no choice, the next waiting for it.
    /// A character without levels of its own acts at a higher one instead. Returns how many it got.
    /// </summary>
    public static int Give(RuleSet rules, Character character, int count, bool chooses, DiceRoller dice, List<ModuleDiagnostic> problems, CharacterRules.LevelHooks? hooks = null)
    {
        if (character.Levels.Count == 0 && character.ActsAs is { Level: int acting })
        {
            CharacterMutations.RaiseActingLevel(rules, character, count, acting);
            return count;
        }

        int taken = 0;
        while (taken < count)
        {
            Definition? plannedClass = chooses ? null : For(rules, character, character.Level + 1)?.Class;
            if (!ReachNext(rules, character, plannedClass))
            {
                break;
            }

            if (chooses && rules.ExperienceByCharacter)
            {
                // The player picks the class of every level.
                break;
            }

            List<LevelGain>? gains = chooses
                ? CharacterRules.AddExperience(rules, character, 0, dice, [], trained: true, oneLevel: true, hooks: hooks)
                : Take(rules, character, dice, problems, hooks, most: 1);
            if (gains is not { Count: > 0 })
            {
                break;
            }

            taken += gains.Count;
        }

        return taken;
    }

    /// <summary>Raises the character's experience to what its next level needs. False when there is none.</summary>
    private static bool ReachNext(RuleSet rules, Character character, Definition? forClass = null)
    {
        if (CharacterRules.ReadyToLevel(rules, character, forClass))
        {
            return true;
        }

        if (rules.ExperienceSplit)
        {
            List<(Definition Class, decimal Needs)> open =
            [
                .. character.ClassProgress(rules).Where(progress => progress.Next is not null).Select(progress => (progress.Class, progress.Next!.Value - progress.Experience)),
            ];
            if (open.Count == 0)
            {
                return false;
            }

            (Definition nearest, decimal needs) = open.MinBy(entry => entry.Needs);
            character.ClassExperience[nearest] = character.ClassExperience.GetValueOrDefault(nearest) + needs;
            character.Experience += needs;
            return true;
        }

        if (character.NextLevelExperience(rules, forClass) is not decimal next)
        {
            return false;
        }

        character.Experience = Math.Max(character.Experience, next);
        return true;
    }

    /// <summary>
    /// Checks that whoever goes about by themselves, belongs to a party, an encounter or a body, or is called up, has a
    /// plan for every level that gives a choice, by taking the levels one after another. The player's own characters
    /// are the player's to choose for.
    /// </summary>
    public static void Check(RuleSet rules, IEnumerable<Definition> definitions, List<ModuleDiagnostic> problems)
    {
        if (rules.AdvancementKind != "experience")
        {
            return;
        }

        HashSet<Definition> members =
        [
            .. rules.References
                .Where(reference => reference.Value.Type == DefinitionTypes.Character && IsMadeThere(reference.Key.Definition, reference.Key.Path))
                .Select(reference => reference.Value),
        ];
        foreach (Definition definition in definitions.Where(definition => definition.Type == DefinitionTypes.Character))
        {
            if (!definition.TryGet("progression", out _))
            {
                continue;
            }

            bool planned = definition.TryGet("progression.plan", out _);
            bool alone = members.Contains(definition) || definition.TryGet("position", out _) || definition.TryGet("behavior", out _);
            if ((planned || alone) && rules.Prototypes.ContainsKey(definition))
            {
                CheckLevels(rules, definition, problems);
            }
        }
    }

    /// <summary>
    /// Whether the character a definition names at <paramref name="path"/> comes into play there without being the
    /// player's: as a member of a party, an encounter or a body, as another's follow-on partner, or summoned or
    /// spawned by an operation.
    /// </summary>
    private static bool IsMadeThere(Definition owner, string path)
    {
        const string Field = ".character";
        if (!path.EndsWith(Field, StringComparison.Ordinal))
        {
            return false;
        }

        string holder = path[..^Field.Length];
        string list = holder.EndsWith(']') ? holder[..holder.LastIndexOf('[')] : holder;
        return list.EndsWith(".members", StringComparison.Ordinal)
            || list.EndsWith(".partner", StringComparison.Ordinal)
            || RuleSetBuilder.JsonAt(owner.Json, holder).OptionalText("op") is "summon" or "spawn_body";
    }

    private static void CheckLevels(RuleSet rules, Definition definition, List<ModuleDiagnostic> problems)
    {
        DiceRoller dice = new(DeterministicRandom.Shared, 1, $"character.plan:{definition.QualifiedId}");
        Character character = CharacterMaker.Make(rules, definition, definition.Name, new Evaluator(rules, dice));
        while (character.Level < LastLevel(rules, definition, character))
        {
            List<ModuleDiagnostic> open = [];
            if (Give(rules, character, 1, chooses: false, dice, open) > 0)
            {
                continue;
            }

            if (open.Count > 0)
            {
                problems.Add(new ModuleDiagnostic(
                    "character.plan",
                    $"Nobody chooses for {definition.Name} at level {character.Level + 1}, so the definition must. {string.Join(" ", open.Select(problem => problem.Message))} Give progression.plan an entry for that level: {{ \"level\": {character.Level + 1}, \"features\": [ ... ] }}.",
                    definition.Module,
                    definition.File,
                    "$.progression.plan"));
            }

            return;
        }
    }

    /// <summary>The last level worth checking: where its classes end, or past their tables where they go on by a formula, what the plan reaches.</summary>
    private static int LastLevel(RuleSet rules, Definition definition, Character character)
    {
        int planned = definition.TryGet("progression.plan", out JsonElement plan) && plan.GetArrayLength() > 0
            ? plan.EnumerateArray().Max(entry => entry.GetProperty("level").GetInt32())
            : 0;
        int tables = character.ClassLevels().Keys.Sum(each => CharacterRules.ClassMaxLevel(rules, each, character) ?? each.Json.GetProperty("levels").GetArrayLength());
        return Math.Max(planned, tables);
    }
}
