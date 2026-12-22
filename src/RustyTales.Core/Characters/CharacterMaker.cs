using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Characters;

/// <summary>Makes new characters from definitions.</summary>
internal static class CharacterMaker
{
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
