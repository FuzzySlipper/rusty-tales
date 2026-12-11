using RustyTales.Core.Rules;
using RustyTales.Core.Campaigns;
using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Domains;

/// <summary>Rolling loot tables into the party's packs and purses.</summary>
public sealed class Loot(CampaignRunner runner)
{
    private CampaignState State => runner.State;

    private RuleSet Rules => runner.Rules;

    private const int MaxLootTableDepth = 16;

    /// <summary>
    /// Rolls one or more reusable <c>loot-table</c> definitions, splitting
    /// currency and stowing dropped items (respecting <c>unidentified</c>) into
    /// the party's packs, and records the resulting <see cref="TreasureFact"/>s.
    /// </summary>
    internal void RollLootTables(IReadOnlyList<Definition> tables, DiceRoller dice, List<PlayFact> facts)
    {
        if (tables.Count == 0 || State.Party.Count == 0)
        {
            return;
        }

        int before = dice.Rolls.Count;
        Dictionary<Definition, decimal> currencies = [];
        List<ItemCopy> copies = [];
        foreach (Definition table in tables)
        {
            RollLootTableInto(table, dice, currencies, copies, depth: 0);
        }

        foreach ((Definition currency, decimal amount) in currencies)
        {
            if (amount > 0)
            {
                CurrencyLedger.CreditSplit(State.Party, currency.Id, amount);
            }
        }

        foreach (ItemCopy copy in copies)
        {
            runner.Packs.Stow(State, copy);
        }

        List<string> itemNames = copies.Select(copy => copy.DisplayName).ToList();
        List<DiceRoll> rolls = dice.Rolls.Skip(before).ToList();
        List<KeyValuePair<Definition, decimal>> nonZeroCurrencies = currencies.Where(entry => entry.Value > 0).ToList();
        if (nonZeroCurrencies.Count == 0)
        {
            if (itemNames.Count > 0)
            {
                facts.Add(new TreasureFact(null, 0, itemNames) { Rolls = rolls });
            }

            return;
        }

        for (int index = 0; index < nonZeroCurrencies.Count; index++)
        {
            (Definition currency, decimal amount) = nonZeroCurrencies[index];
            facts.Add(new TreasureFact(
                currency,
                amount,
                index == 0 ? itemNames : [])
            {
                Rolls = index == 0 ? rolls : [],
            });
        }
    }

    private void RollLootTableInto(
        Definition table,
        DiceRoller dice,
        Dictionary<Definition, decimal> currencies,
        List<ItemCopy> copies,
        int depth)
    {
        if (depth >= MaxLootTableDepth)
        {
            return;
        }

        JsonElement json = table.Json;
        if (json.TryGetProperty("currency", out _) && json.TryGetProperty("amount", out _))
        {
            Definition currency = Rules.Reference(table, "$.currency");
            decimal amount = CampaignRunner.Located(table, "$.amount", () =>
            {
                decimal value = runner.Evaluate(table, "$.amount", dice).Number;
                if (value < 0)
                {
                    throw new ExpressionException("Loot-table currency amount must be nonnegative.", 0);
                }

                return value;
            });
            if (amount > 0)
            {
                currencies[currency] = currencies.GetValueOrDefault(currency) + amount;
            }
        }

        if (!json.TryGetProperty("entries", out JsonElement entries) || entries.GetArrayLength() == 0)
        {
            return;
        }

        bool tableUnidentified = json.TryGetProperty("unidentified", out JsonElement tableUnidEl) && tableUnidEl.GetBoolean();
        int rollCount = 1;
        if (json.TryGetProperty("rolls", out _))
        {
            decimal rawRolls = CampaignRunner.Located(table, "$.rolls", () => runner.Evaluate(table, "$.rolls", dice).Number);
            rollCount = (int)Math.Max(0, decimal.Floor(rawRolls));
        }

        if (rollCount <= 0)
        {
            return;
        }

        List<(int Index, JsonElement Entry, int Weight)> eligible = [];
        int totalWeight = 0;
        for (int i = 0; i < entries.GetArrayLength(); i++)
        {
            JsonElement entry = entries[i];
            if (entry.TryGetProperty("when", out _) && !runner.Evaluate(table, $"$.entries[{i}].when", dice).Boolean)
            {
                continue;
            }

            int weight = entry.TryGetProperty("weight", out JsonElement w) ? w.GetInt32() : 1;
            if (weight < 1)
            {
                continue;
            }

            eligible.Add((i, entry, weight));
            totalWeight += weight;
        }

        if (totalWeight <= 0)
        {
            return;
        }

        for (int r = 0; r < rollCount; r++)
        {
            int pick = (int)dice.Roll(1, totalWeight);
            int running = 0;
            foreach ((int entryIndex, JsonElement entry, int weight) in eligible)
            {
                running += weight;
                if (pick > running)
                {
                    continue;
                }

                string entryPath = $"$.entries[{entryIndex}]";
                if (entry.TryGetProperty("item", out _))
                {
                    Definition item = Rules.Reference(table, $"{entryPath}.item");
                    int count = 1;
                    if (entry.TryGetProperty("count", out _))
                    {
                        decimal rawCount = CampaignRunner.Located(table, $"{entryPath}.count", () => runner.Evaluate(table, $"{entryPath}.count", dice).Number);
                        count = (int)Math.Max(0, decimal.Floor(rawCount));
                    }

                    bool unidentified = entry.TryGetProperty("unidentified", out JsonElement entryUnid)
                        ? entryUnid.GetBoolean()
                        : tableUnidentified;
                    for (int c = 0; c < count; c++)
                    {
                        copies.Add(ItemCopy.Default(item, identified: !unidentified));
                    }
                }
                else if (entry.TryGetProperty("table", out _))
                {
                    Definition subTable = Rules.Reference(table, $"{entryPath}.table");
                    RollLootTableInto(subTable, dice, currencies, copies, depth + 1);
                }

                break;
            }
        }
    }
}
