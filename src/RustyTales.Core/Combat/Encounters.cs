using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Combat;

/// <summary>Turns encounters and parties into combat sides.</summary>
public static class Encounters
{
    private const int MaxPartnerChainDepth = 3;

    /// <summary>Rolls an encounter's member counts, optional group/row/chance/partner chains, and hit points into combatants, numbering repeats.</summary>
    /// <param name="make">Makes a character from a definition, with a name and the level it acts at; without it they are rolled with <paramref name="dice"/>.</param>
    /// <exception cref="RuleFailure">A count or hit point expression failed or isn't a usable number.</exception>
    public static List<Combatant> Spawn(RuleSet rules, Definition encounter, DiceRoller dice, Func<Definition, string, int?, Character>? make = null, Scope? campaignScope = null)
    {
        Evaluator evaluator = new(rules, dice);
        Scope evalScope = campaignScope ?? new Scope(null, null);
        make ??= (template, name, level) => CharacterMaker.Make(rules, template, name, evaluator, level);
        List<Combatant> members = [];
        int nextGroup = 0;
        int index = 0;
        foreach (JsonElement entry in encounter.Json.GetProperty("members").EnumerateArray())
        {
            string path = $"$.members[{index}]";
            if (entry.TryGetProperty("when", out _)
                && !Evaluate(rules, encounter, $"{path}.when", () => evaluator.Evaluate(rules.Expression(encounter, $"{path}.when"), evalScope).Boolean))
            {
                index++;
                continue;
            }

            if (entry.TryGetProperty("chance", out JsonElement chanceEl))
            {
                decimal chance = chanceEl.GetDecimal();
                if (chance < 1m && !dice.Chance(chance))
                {
                    index++;
                    continue;
                }
            }

            Definition template = rules.Reference(encounter, $"{path}.character");
            int group = entry.TryGetProperty("group", out JsonElement groupEl) ? groupEl.GetInt32() : nextGroup;
            nextGroup = Math.Max(nextGroup, group + 1);
            int? explicitRow = entry.TryGetProperty("row", out JsonElement rowEl) ? rowEl.GetInt32() : null;
            int? explicitLevel = entry.TryGetProperty("level", out JsonElement levelEl) ? levelEl.GetInt32() : null;
            bool? explicitIdentified = entry.TryGetProperty("identified", out JsonElement idEl) ? idEl.GetBoolean() : null;

            decimal count = Evaluate(rules, encounter, $"{path}.count", () => evaluator.Evaluate(rules.Expression(encounter, $"{path}.count"), evalScope).Number);
            if (count < 0 || count != decimal.Truncate(count) || count > int.MaxValue)
            {
                throw new RuleFailure(new ModuleDiagnostic("combat.evaluate", $"The count came to {count}; it must be a whole number from 0 to {int.MaxValue}.", encounter.Module, encounter.File, $"{path}.count"));
            }

            int spawnedCount = (int)count;
            SpawnGroup(rules, template, spawnedCount, group, explicitRow, explicitLevel, explicitIdentified, make, members);

            if (spawnedCount > 0)
            {
                SpawnPartners(rules, template, ref nextGroup, evaluator, dice, make, members, depth: 0);
            }

            index++;
        }

        return members;
    }

    private static void SpawnGroup(
        RuleSet rules,
        Definition template,
        int count,
        int group,
        int? explicitRow,
        int? explicitLevel,
        bool? explicitIdentified,
        Func<Definition, string, int?, Character> make,
        List<Combatant> output)
    {
        string? unknownBase = Combatant.UnknownNameOf(template);
        bool identified = explicitIdentified ?? (unknownBase is null);
        for (int i = 1; i <= count; i++)
        {
            string name = count == 1 ? template.Name : $"{template.Name} {i}";
            Combatant combatant = Evaluate(rules, template, "$.vitals", () => Combatant.FromCharacter(rules, make(template, name, explicitLevel)));
            combatant.Group = group;
            combatant.ExplicitRow = explicitRow;
            if (explicitRow is int row)
            {
                combatant.Row = row;
            }

            combatant.Identified = identified;
            if (unknownBase is not null)
            {
                combatant.UnknownName = count == 1 ? unknownBase : $"{unknownBase} {i}";
            }

            output.Add(combatant);
        }
    }

    private static void SpawnPartners(
        RuleSet rules,
        Definition sourceTemplate,
        ref int nextGroup,
        Evaluator evaluator,
        DiceRoller dice,
        Func<Definition, string, int?, Character> make,
        List<Combatant> output,
        int depth)
    {
        if (depth >= MaxPartnerChainDepth || !sourceTemplate.TryGet("combat.partner", out JsonElement partner))
        {
            return;
        }

        decimal chance = partner.GetProperty("chance").GetDecimal();
        if (chance <= 0m || (chance < 1m && !dice.Chance(chance)))
        {
            return;
        }

        Definition partnerTemplate = rules.Reference(sourceTemplate, "$.combat.partner.character");
        decimal count = Evaluate(rules, sourceTemplate, "$.combat.partner.count", () => evaluator.Evaluate(rules.Expression(sourceTemplate, "$.combat.partner.count"), null, null).Number);
        if (count < 0 || count != decimal.Truncate(count) || count > int.MaxValue)
        {
            throw new RuleFailure(new ModuleDiagnostic("combat.evaluate", $"The partner count came to {count}; it must be a whole number from 0 to {int.MaxValue}.", sourceTemplate.Module, sourceTemplate.File, "$.combat.partner.count"));
        }

        int spawnedCount = (int)count;
        if (spawnedCount <= 0)
        {
            return;
        }

        int group = nextGroup++;
        int? explicitRow = partner.TryGetProperty("row", out JsonElement rowEl) ? rowEl.GetInt32() : null;
        SpawnGroup(rules, partnerTemplate, spawnedCount, group, explicitRow, explicitLevel: null, explicitIdentified: null, make, output);
        SpawnPartners(rules, partnerTemplate, ref nextGroup, evaluator, dice, make, output, depth + 1);
    }

    /// <summary>
    /// Makes side names and combatant names unique across a fight, adding a
    /// number to repeats, so transcripts and summaries can tell them apart.
    /// </summary>
    public static List<CombatSide> Distinct(IReadOnlyList<CombatSide> sides)
    {
        HashSet<string> sideNames = [];
        HashSet<string> names = [];
        List<CombatSide> result = [];
        foreach (CombatSide side in sides)
        {
            foreach (Combatant member in side.Members)
            {
                member.Rename(Unique(member.Name, names));
            }

            result.Add(new CombatSide(Unique(side.Name, sideNames), side.Members));
        }

        return result;
    }

    private static string Unique(string name, HashSet<string> taken)
    {
        string candidate = name;
        for (int n = 2; !taken.Add(candidate); n++)
        {
            candidate = $"{name} ({n})";
        }

        return candidate;
    }

    private static T Evaluate<T>(RuleSet rules, Definition owner, string path, Func<T> work)
    {
        try
        {
            return work();
        }
        catch (Exception exception) when (exception is Kernel.Expressions.ExpressionException or OverflowException)
        {
            string message = exception is OverflowException ? "A result is too large to be a number." : exception.Message;
            throw new RuleFailure(new ModuleDiagnostic("combat.evaluate", message, owner.Module, owner.File, path));
        }
    }
}
