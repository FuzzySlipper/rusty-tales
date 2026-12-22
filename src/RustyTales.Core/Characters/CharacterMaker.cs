using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Characters;

/// <summary>Makes new characters from definitions.</summary>
internal static class CharacterMaker
{
    /// <summary>
    /// A new character made from <paramref name="definition"/>, with what that leaves to dice rolled. It has no ID
    /// until it joins a campaign.
    /// </summary>
    /// <param name="level">The level it acts at, instead of the definition's.</param>
    public static Character Make(RuleSet rules, Definition definition, string name, Evaluator evaluator, int? level = null)
    {
        Character character = rules.Prototypes[definition].Copy();
        character.Name = name;
        if (level is > 0)
        {
            character.ActsAs = new ActingLevel(character.ActsAs?.Class, level);
        }

        Finish(rules, character, evaluator);
        return character;
    }

    /// <summary>
    /// Finishes someone who has joined a campaign: the dice follow from its <paramref name="seed"/> and their ID, so
    /// they don't depend on who else was made before.
    /// </summary>
    public static void Finish(RuleSet rules, Character character, ulong seed) =>
        Finish(rules, character, new Evaluator(rules, new DiceRoller(DeterministicRandom.Shared, seed, $"character.made:{character.Id}")));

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
