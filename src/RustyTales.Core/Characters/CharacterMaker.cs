using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Characters;

/// <summary>Direct specification for constructing a canonical character without an engine creation wizard.</summary>
public sealed record CharacterBuildSpec(
    string Name,
    string? Template = null,
    string? Race = null,
    IReadOnlyList<string>? Classes = null,
    IReadOnlyDictionary<string, decimal>? Attributes = null,
    IReadOnlyList<string>? Features = null,
    IReadOnlyDictionary<string, string>? Traits = null,
    IReadOnlyList<string>? Tags = null,
    int? Age = null);

/// <summary>Makes new characters from definitions or direct build specifications.</summary>
public static class CharacterMaker
{
    /// <summary>
    /// Builds a canonical <see cref="Character"/> from a <see cref="CharacterBuildSpec"/> (either starting from a
    /// <c>character</c> template or directly from race/classes/attributes/features), validating references, class
    /// level-1 grants, and tracks so the result passes <see cref="CharacterFile"/> cleanly.
    /// </summary>
    public static Character? Build(
        RuleSet rules,
        IReadOnlyList<ModuleStamp> modules,
        CharacterBuildSpec spec,
        DiceRoller dice,
        List<ModuleDiagnostic> problems)
    {
        if (string.IsNullOrWhiteSpace(spec.Name))
        {
            problems.Add(new ModuleDiagnostic("character.name", "Character name must not be blank."));
            return null;
        }

        Evaluator evaluator = new(rules, dice);
        Character character;
        if (!string.IsNullOrWhiteSpace(spec.Template))
        {
            if (rules.Find(DefinitionTypes.Character, spec.Template, out string? missing) is not Definition template)
            {
                problems.Add(new ModuleDiagnostic("character.template", missing!));
                return null;
            }

            character = Make(rules, template, spec.Name.Trim(), evaluator);
            character.Modules = modules;
        }
        else
        {
            character = new Character { Name = spec.Name.Trim(), Modules = modules, Race = null };
        }

        if (!string.IsNullOrWhiteSpace(spec.Race))
        {
            if (rules.Find(DefinitionTypes.Race, spec.Race, out string? raceErr) is not Definition raceDef)
            {
                problems.Add(new ModuleDiagnostic("character.race", raceErr!));
                return null;
            }

            character.Race = raceDef;
        }

        foreach (Definition attribute in rules.OfType(DefinitionTypes.Attribute))
        {
            if (!character.Attributes.ContainsKey(attribute.Id))
            {
                decimal initial = attribute.Json.TryGetProperty("default", out JsonElement defEl)
                    ? defEl.GetDecimal()
                    : attribute.Json.GetProperty("min").GetDecimal();
                character.Attributes[attribute.Id] = initial;
            }
        }

        if (spec.Attributes is not null)
        {
            foreach ((string statId, decimal value) in spec.Attributes)
            {
                if (!rules.Stats.TryGetValue(statId, out Stat? stat) || !stat.IsAttribute)
                {
                    problems.Add(new ModuleDiagnostic("character.attributes", $"'{statId}' is not an attribute in this module set."));
                    continue;
                }

                decimal min = stat.Definition.Json.GetProperty("min").GetDecimal();
                decimal max = stat.Definition.Json.GetProperty("max").GetDecimal();
                if (value < min || value > max)
                {
                    problems.Add(new ModuleDiagnostic("character.attributes", $"Attribute '{statId}' must be between {min} and {max}, but was {value}."));
                    continue;
                }

                character.Attributes[statId] = value;
            }
        }

        if (spec.Traits is not null)
        {
            foreach ((string key, string val) in spec.Traits)
            {
                if (!string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(val))
                {
                    character.Traits[key.Trim()] = val.Trim();
                }
            }
        }

        if (spec.Tags is not null)
        {
            foreach (string tag in spec.Tags)
            {
                if (!string.IsNullOrWhiteSpace(tag))
                {
                    character.Tags.Add(tag.Trim());
                }
            }
        }

        if (spec.Age is int age)
        {
            if (age < 0)
            {
                problems.Add(new ModuleDiagnostic("character.age", "Character age must be nonnegative."));
            }
            else
            {
                character.Age = age;
            }
        }

        List<Definition> classes = [];
        if (spec.Classes is { Count: > 0 })
        {
            foreach (string classId in spec.Classes)
            {
                if (rules.Find(DefinitionTypes.Class, classId, out string? clsErr) is not Definition clsDef)
                {
                    problems.Add(new ModuleDiagnostic("character.class", clsErr!));
                    continue;
                }

                classes.Add(clsDef);
            }
        }

        List<Definition> featureChoices = [];
        if (spec.Features is { Count: > 0 })
        {
            foreach (string featId in spec.Features)
            {
                if (rules.Find(DefinitionTypes.Feature, featId, out string? featErr) is not Definition featDef)
                {
                    problems.Add(new ModuleDiagnostic("character.feature", featErr!));
                    continue;
                }

                featureChoices.Add(featDef);
            }
        }

        if (problems.Count > 0)
        {
            return null;
        }

        try
        {
            if (classes.Count > 0)
            {
                if (!ApplyStartingLevels(rules, character, classes, evaluator))
                {
                    return null;
                }

                List<Grant> grants = CharacterRules.LevelGrants(rules, character, evaluator);
                if (grants.Count > 0 && !CharacterRules.Choose(rules, character, grants, featureChoices, evaluator, problems))
                {
                    return null;
                }
            }

            foreach (Definition extra in featureChoices)
            {
                if (CharacterRules.Problem(rules, character, extra, evaluator) is ModuleDiagnostic problem)
                {
                    problems.Add(problem);
                    return null;
                }

                character.MilestoneFeatures.Add(extra);
            }

            foreach (Definition currency in rules.Currencies.Values)
            {
                character.Balances.TryAdd(currency.Id, 0);
            }

            foreach (Definition cls in classes)
            {
                if (cls.Json.TryGetProperty("starting_skills", out JsonElement startSkills) && startSkills.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement sk in startSkills.EnumerateArray())
                    {
                        if (sk.ValueKind == JsonValueKind.String && sk.GetString() is string skillId && !string.IsNullOrWhiteSpace(skillId))
                        {
                            character.RankedSkills.TryAdd(skillId, new RankedSkill(1, 1));
                        }
                    }
                }

                if (cls.Json.TryGetProperty("starting", out JsonElement starting) && starting.ValueKind == JsonValueKind.Object)
                {
                    Creature creature = character.ToCreature();
                    foreach (JsonProperty entry in starting.EnumerateObject())
                    {
                        Definition currency = rules.Reference(cls, $"$.starting.{entry.Name}");
                        decimal amount = CharacterRules.EvaluateValue(rules, evaluator, cls, $"$.starting.{entry.Name}", creature).Number;
                        character.Balances[currency.Id] = Math.Max(character.Balances.GetValueOrDefault(currency.Id), Math.Max(0, amount));
                    }
                }
            }

            CharacterRules.StartTracks(rules, character, evaluator);
            CharacterRules.InitializeStartingPoolsAndMaps(rules, character, evaluator);
        }
        catch (RuleFailure failure)
        {
            problems.Add(failure.Diagnostic);
            return null;
        }

        return problems.Count == 0 ? character : null;
    }

    /// <summary>
    /// Applies level-1 starting classes via <see cref="CharacterRules.TakeLevels"/>, preserving each
    /// class definition's evaluated HP gain directly (rulesets such as <c>classic</c> already divide
    /// by <c>self.classes</c> in their level HP expression) and initializing split class XP and the
    /// level track maximum.
    /// </summary>
    internal static bool ApplyStartingLevels(
        RuleSet rules,
        Character character,
        List<Definition> classes,
        Evaluator evaluator)
    {
        character.Levels.Clear();
        character.ActsAs = null;
        List<(decimal Kept, decimal Bonus)>? taken = CharacterRules.TakeLevels(rules, character, classes, evaluator);
        if (taken is null)
        {
            return false;
        }

        decimal totalGain = 0;
        for (int i = 0; i < classes.Count; i++)
        {
            totalGain += taken[i].Kept;
            if (rules.ExperienceSplit)
            {
                character.ClassExperience[classes[i]] = 0;
            }
        }

        if (rules.LevelTrack is Definition levelTrack)
        {
            character.Tracks[levelTrack.Id] = new TrackValue { Max = totalGain, Current = null };
        }

        return true;
    }

    /// <summary>
    /// A new character made from <paramref name="definition"/>, for a fight outside any campaign: what the definition
    /// leaves to dice is rolled with <paramref name="evaluator"/>'s. In a campaign, <see cref="Start"/> it, give it its
    /// ID, then <see cref="Finish(RuleSet, Character, CampaignState)"/> it.
    /// </summary>
    /// <param name="level">The level it acts at, instead of the definition's.</param>
    public static Character Make(RuleSet rules, Definition definition, string name, Evaluator evaluator, int? level = null)
    {
        Character character = Start(rules, definition, name, level);
        Finish(rules, character, evaluator);
        return character;
    }

    /// <summary>A new character made from <paramref name="definition"/>, before anything is rolled for it.</summary>
    /// <param name="level">The level it acts at, instead of the definition's.</param>
    public static Character Start(RuleSet rules, Definition definition, string name, int? level = null)
    {
        Character character = rules.Prototypes[definition].Copy();
        character.Name = name;
        if (level is > 0)
        {
            character.ActsAs = new ActingLevel(character.ActsAs?.Class, level);
        }

        return character;
    }

    /// <summary>
    /// Finishes someone who has joined <paramref name="campaign"/>: the dice follow from its seed and their ID, so they
    /// don't depend on who else was made before, and any time they have to stay starts now.
    /// </summary>
    public static void Finish(RuleSet rules, Character character, CampaignState campaign)
    {
        Finish(rules, character, new Evaluator(rules, new DiceRoller(DeterministicRandom.Shared, campaign.Seed, $"character.made:{character.Id}")));
        TemporaryCharacters.Begin(character, campaign.Time.GameMs);
    }

    /// <summary>
    /// Works out what <paramref name="character"/>'s definition gives as expressions and it doesn't have yet: its
    /// attributes in the order written, its track maxima, every track's start, and its casts a day.
    /// </summary>
    public static void Finish(RuleSet rules, Character character, Evaluator evaluator)
    {
        if (character.Template is not Definition definition)
        {
            return;
        }

        Creature creature = character.ToLiveCreature(character.Name);
        if (definition.TryGet("stats", out JsonElement stats))
        {
            foreach (JsonProperty stat in stats.EnumerateObject())
            {
                if (rules.Stats[stat.Name].IsAttribute && !character.Attributes.ContainsKey(stat.Name))
                {
                    decimal score = evaluator.Evaluate(rules.Expression(definition, $"$.stats.{stat.Name}"), creature, null).Number;
                    character.Attributes[stat.Name] = score;
                    creature.Values[stat.Name] = score;
                }
            }
        }

        if (definition.TryGet("vitals", out _))
        {
            StartTracks(rules, definition, creature, evaluator);
        }

        foreach (Sdk.ICharacterCapability capability in rules.Domains.CharacterCapabilities)
        {
            if (!character.Capabilities.Has(capability.Id) && definition.TryGet(capability.Id, out JsonElement block))
            {
                capability.CreateInto(definition, block, rules, evaluator.Dice!, character.Capabilities);
            }
        }

        if (definition.TryGet("combat.spells", out JsonElement spells))
        {
            for (int index = 0; index < spells.GetArrayLength(); index++)
            {
                if (spells[index].TryGetProperty("per_day", out JsonElement perDay))
                {
                    character.Durable.CastsLeft.TryAdd(rules.Reference(definition, $"$.combat.spells[{index}].spell"), perDay.GetInt32());
                }
            }
        }
    }

    private static void StartTracks(RuleSet rules, Definition definition, Creature creature, Evaluator evaluator)
    {
        if (definition.TryGet("vitals.tracks", out JsonElement tracks))
        {
            foreach (JsonProperty entry in tracks.EnumerateObject())
            {
                string path = $"$.vitals.tracks.{entry.Name}";
                if (rules.TryExpression(definition, path, out CompiledExpression? maximum))
                {
                    creature.Track(rules.Reference(definition, path).Id).Max ??= evaluator.Evaluate(maximum!, creature, null).Number;
                }
            }
        }

        foreach (Definition track in rules.Tracks.Values)
        {
            evaluator.StartTrack(creature, track);
        }
    }
}
