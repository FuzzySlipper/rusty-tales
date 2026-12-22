using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;

namespace RustyTales.Core.Characters;

/// <summary>Makes new characters from definitions.</summary>
internal static class CharacterMaker
{
    /// <summary>
    /// A new character made from <paramref name="definition"/>: its track maxima rolled, every track at its
    /// start, and its casts a day unspent. It has no ID until it joins a campaign.
    /// </summary>
    /// <param name="level">The level it acts at, instead of the definition's.</param>
    public static Character Make(RuleSet rules, Definition definition, string name, Evaluator evaluator, int? level = null)
    {
        Character character = new()
        {
            Name = name,
            Modules = Character.StampsOf(rules),
            Race = null,
            Template = definition,
            ActsAs = ActsAs(rules, definition, level),
        };
        Creature creature = character.ToLiveCreature(name);
        if (definition.Json.TryGetProperty("tracks", out JsonElement tracks))
        {
            foreach (JsonProperty entry in tracks.EnumerateObject())
            {
                string path = $"$.tracks.{entry.Name}";
                creature.Track(rules.Reference(definition, path).Id).Max = evaluator.Evaluate(rules.Expression(definition, path), creature, null).Number;
            }
        }

        foreach (Definition track in rules.Tracks.Values)
        {
            evaluator.StartTrack(creature, track);
        }

        if (definition.Json.TryGetProperty("spells", out JsonElement spells))
        {
            for (int index = 0; index < spells.GetArrayLength(); index++)
            {
                if (spells[index].TryGetProperty("per_day", out JsonElement perDay))
                {
                    character.Durable.CastsLeft[rules.Reference(definition, $"$.spells[{index}].spell")] = perDay.GetInt32();
                }
            }
        }

        return character;
    }

    private static ActingLevel? ActsAs(RuleSet rules, Definition definition, int? level)
    {
        Definition? actingClass = definition.Json.TryGetProperty("class", out _) ? rules.Reference(definition, "$.class") : null;
        int? acting = level is > 0 ? level : definition.Json.TryGetProperty("level", out JsonElement given) ? given.GetInt32() : null;
        return actingClass is null && acting is null ? null : new ActingLevel(actingClass, acting);
    }
}
