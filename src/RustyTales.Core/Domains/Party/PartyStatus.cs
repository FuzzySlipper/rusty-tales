using RustyTales.Core.Campaigns;
using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Grids;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Clock;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>The party's tags, checks and skill practice, its status, and the fallback when it is wiped out (<see cref="PartyDomain"/>), over a running campaign.</summary>
public sealed class PartyStatus(CampaignRunner runner)
{
    private CampaignState State => runner.State;

    private RuleSet Rules => runner.Rules;

    /// <summary>Whether any active party member carries a condition or equipped item with <paramref name="tag"/>.</summary>
    public bool HasPartyTag(string tag)
    {
        foreach (Character member in State.Party)
        {
            if (member.Conditions.Any(condition => HasDefinitionTag(condition, tag))
                || member.Equipment.Any(item => HasDefinitionTag(item, tag)))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool HasDefinitionTag(Definition definition, string tag)
    {
        if (!definition.Json.TryGetProperty("tags", out JsonElement tags) || tags.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (JsonElement item in tags.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && string.Equals(item.GetString(), tag, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    internal bool NeedsEmptyPartyWipeFallback() =>
        PartyDomain.IsIn(Rules.Domains)
        && State.Party.Count == 0
        && !State.Ended
        && State.PendingMenu is null
        && runner.OpenGate() is null
        && State.PendingCheck is null
        && State.PendingCombat is null;

    internal void EnsureEmptyPartyWipeFallback(Definition area, DiceRoller dice, List<PlayFact> facts)
    {
        if (NeedsEmptyPartyWipeFallback() && FindWipeFallbackTavern(area) is Definition fallbackTavern)
        {
            runner.Chain.Run(fallbackTavern, dice, facts);
        }
    }

    internal Definition? FindWipeFallbackTavern(Definition hubArea)
    {
        if (hubArea.Json.TryGetProperty("cells", out JsonElement cells))
        {
            for (int index = 0; index < cells.GetArrayLength(); index++)
            {
                if (!cells[index].TryGetProperty("event", out _))
                {
                    continue;
                }

                Definition candidate = Rules.Reference(hubArea, $"$.cells[{index}].event");
                if (candidate.Json.GetProperty("kind").GetString() == "tavern")
                {
                    return candidate;
                }
            }
        }

        return Rules.OfType(DefinitionTypes.Event)
            .FirstOrDefault(evt => evt.Json.GetProperty("kind").GetString() == "tavern");
    }

    internal bool CharacterCheck(Definition check, Character character, Evaluator evaluator, DiceRoller dice, List<PlayFact> facts)
    {
        CheckResult result = CampaignRunner.Located(check, "$", () => evaluator.Check(check, character.ToCreature(), null));
        if (check.Json.TryGetProperty("skill", out JsonElement skill))
        {
            RecordSkillPractice(character, skill.GetString()!, result.Success, dice, facts);
        }

        return result.Success;
    }

    internal void RecordSkillPractice(Character character, string skill, bool succeeded, DiceRoller dice, List<PlayFact> facts)
    {
        int before = dice.Rolls.Count;
        SkillImprovement? result = CharacterRules.PracticeSkill(Rules, character, skill, succeeded, dice, []);
        if (result is { Improved: true, Amount: > 0 })
        {
            int memberIndex = State.Party.IndexOf(character) + 1;
            string skillName = Rules.Stats.TryGetValue(skill, out Stat? stat) ? stat.Definition.Name : skill;
            decimal total = new Evaluator(Rules, null).Stat(character.ToCreature(), skill).Number;
            facts.Add(new SkillImprovedFact(memberIndex, character.Name, skillName, result.Amount, total)
            {
                Rolls = dice.Rolls.Skip(before).ToList(),
            });
        }
    }

    internal void RecordSpellSkillPractice(Character caster, Definition spell, DiceRoller dice, List<PlayFact> facts)
    {
        if (spell.Json.TryGetProperty("skill", out JsonElement skillEl))
        {
            RecordSkillPractice(caster, skillEl.GetString()!, succeeded: true, dice, facts);
        }
    }

    internal StatusFact Status()
    {
        Evaluator evaluator = new(Rules, null);
        List<string> lines = [];
        foreach (Character character in State.Party)
        {
            Creature creature = character.ToCreature();
            string tracks = string.Join(", ", Rules.Tracks.Values
                .Select(track => (Track: track, Max: evaluator.TrackMax(creature, track)))
                .Where(entry => entry.Max != 0)
                .Select(entry => $"{entry.Track.Name.ToLowerInvariant()} {CampaignRunner.Fact(creature.Track(entry.Track.Id).Current ?? 0)}/{CampaignRunner.Fact(entry.Max)}"));
            string ready = (CharacterRules.ReadyToLevel(Rules, character) ? ", level ready" : "")
                + (character.UsesFormerClasses ? ", calling on former classes" : character.ForfeitsExperience ? ", forfeiting experience" : "");
            lines.Add($"{character.Name} ({tracks}, {CampaignRunner.Fact(character.Experience)} xp{ready})");
        }

        foreach (Definition currency in Rules.Currencies.Values)
        {
            lines.Add($"{currency.Name.ToLowerInvariant()} {string.Join(" + ", State.Party.Select(character => CampaignRunner.Fact(character.Balances.GetValueOrDefault(currency.Id))))}");
        }
        if (State.Inventory.Count > 0)
        {
            lines.Add($"carrying {string.Join(", ", State.Inventory.Copies.Select(FormatCopy))}");
        }

        foreach (Character character in State.Party.Where(character => character.Pack.Count > 0))
        {
            lines.Add($"{character.Name} carrying {string.Join(", ", character.Pack.Copies.Select(FormatCopy))}");
        }

        return new StatusFact(lines);
    }

    private static string FormatCopy(ItemCopy copy)
    {
        if (!copy.Identified)
        {
            return copy.DisplayName;
        }

        return copy.Charges is int charges
            ? $"{copy.DisplayName} ({charges} chg)"
            : copy.DisplayName;
    }
}
