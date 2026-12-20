using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Combat;

/// <summary>Turns encounters and parties into combat sides.</summary>
public static class Encounters
{
    private const int MaxPartnerChainDepth = 3;

    /// <summary>Rolls an encounter's monster counts, optional group/row/chance/partner chains, and hit points into combatants, numbering repeats.</summary>
    /// <exception cref="RuleFailure">A count or hit point expression failed or isn't a usable number.</exception>
    public static List<Combatant> Spawn(RuleSet rules, Definition encounter, DiceRoller dice)
    {
        Evaluator evaluator = new(rules, dice);
        List<Combatant> monsters = [];
        int nextGroup = 0;
        int index = 0;
        foreach (JsonElement entry in encounter.Json.GetProperty("monsters").EnumerateArray())
        {
            string path = $"$.monsters[{index}]";
            if (entry.TryGetProperty("chance", out JsonElement chanceEl))
            {
                decimal chance = chanceEl.GetDecimal();
                if (chance < 1m && !dice.Chance(chance))
                {
                    index++;
                    continue;
                }
            }

            Definition monster = rules.Reference(encounter, $"{path}.monster");
            int group = entry.TryGetProperty("group", out JsonElement groupEl) ? groupEl.GetInt32() : nextGroup;
            nextGroup = Math.Max(nextGroup, group + 1);
            int? explicitRow = entry.TryGetProperty("row", out JsonElement rowEl) ? rowEl.GetInt32() : null;
            int? explicitLevel = entry.TryGetProperty("level", out JsonElement levelEl) ? levelEl.GetInt32() : null;
            bool? explicitIdentified = entry.TryGetProperty("identified", out JsonElement idEl) ? idEl.GetBoolean() : null;

            decimal count = Evaluate(rules, encounter, $"{path}.count", () => evaluator.Evaluate(rules.Expression(encounter, $"{path}.count"), null, null).Number);
            if (count < 0 || count != decimal.Truncate(count) || count > int.MaxValue)
            {
                throw new RuleFailure(new ModuleDiagnostic("combat.evaluate", $"The count came to {count}; it must be a whole number from 0 to {int.MaxValue}.", encounter.Module, encounter.File, $"{path}.count"));
            }

            int spawnedCount = (int)count;
            SpawnGroup(rules, monster, spawnedCount, group, explicitRow, explicitLevel, explicitIdentified, evaluator, monsters);

            if (spawnedCount > 0)
            {
                SpawnPartners(rules, monster, ref nextGroup, evaluator, dice, monsters, depth: 0);
            }

            index++;
        }

        return monsters;
    }

    private static void SpawnGroup(
        RuleSet rules,
        Definition monster,
        int count,
        int group,
        int? explicitRow,
        int? explicitLevel,
        bool? explicitIdentified,
        Evaluator evaluator,
        List<Combatant> output)
    {
        string? unknownBase = Combatant.MonsterUnknownName(monster);
        bool identified = explicitIdentified ?? (unknownBase is null);
        for (int i = 1; i <= count; i++)
        {
            string name = count == 1 ? monster.Name : $"{monster.Name} {i}";
            Combatant combatant = Evaluate(rules, monster, "$.tracks", () => Combatant.FromMonster(rules, monster, name, evaluator));
            combatant.Group = group;
            combatant.ExplicitRow = explicitRow;
            if (explicitRow is int row)
            {
                combatant.Row = row;
            }

            if (explicitLevel is int lvl && lvl > 0)
            {
                combatant.Creature.Level = lvl;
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
        Definition sourceMonster,
        ref int nextGroup,
        Evaluator evaluator,
        DiceRoller dice,
        List<Combatant> output,
        int depth)
    {
        if (depth >= MaxPartnerChainDepth || !sourceMonster.Json.TryGetProperty("partner", out JsonElement partner))
        {
            return;
        }

        decimal chance = partner.GetProperty("chance").GetDecimal();
        if (chance <= 0m || (chance < 1m && !dice.Chance(chance)))
        {
            return;
        }

        Definition partnerMonster = rules.Reference(sourceMonster, "$.partner.monster");
        decimal count = Evaluate(rules, sourceMonster, "$.partner.count", () => evaluator.Evaluate(rules.Expression(sourceMonster, "$.partner.count"), null, null).Number);
        if (count < 0 || count != decimal.Truncate(count) || count > int.MaxValue)
        {
            throw new RuleFailure(new ModuleDiagnostic("combat.evaluate", $"The partner count came to {count}; it must be a whole number from 0 to {int.MaxValue}.", sourceMonster.Module, sourceMonster.File, "$.partner.count"));
        }

        int spawnedCount = (int)count;
        if (spawnedCount <= 0)
        {
            return;
        }

        int group = nextGroup++;
        int? explicitRow = partner.TryGetProperty("row", out JsonElement rowEl) ? rowEl.GetInt32() : null;
        SpawnGroup(rules, partnerMonster, spawnedCount, group, explicitRow, explicitLevel: null, explicitIdentified: null, evaluator, output);
        SpawnPartners(rules, partnerMonster, ref nextGroup, evaluator, dice, output, depth + 1);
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
            List<Combatant> members = side.Members.Select(member => member.Renamed(Unique(member.Name, names))).ToList();
            result.Add(new CombatSide(Unique(side.Name, sideNames), members));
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
