using RustyTales.Core.Domains.Tactics;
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
    internal void RollLootTables(IReadOnlyList<Definition> tables, DiceRoller dice, List<PlayFact> facts, IReadOnlyList<Character>? felled = null)
    {
        if ((tables.Count == 0 && felled?.Any(FallenBody.Carries) != true) || State.Party.Count == 0)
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

        // Where no body is left to search, what the felled had in their packs and purses comes with the loot.
        foreach (Character member in felled ?? [])
        {
            copies.AddRange(member.Pack.Copies);
            member.Pack.Clear();
            foreach ((string coin, decimal amount) in member.Balances.Where(balance => balance.Value > 0))
            {
                if (Rules.Currencies.GetValueOrDefault(coin) is Definition currency)
                {
                    currencies[currency] = currencies.GetValueOrDefault(currency) + amount;
                }
            }

            member.Balances.Clear();
        }

        List<KeyValuePair<Definition, decimal>> nonZeroCurrencies = [];
        foreach ((Definition currency, decimal rawAmount) in currencies)
        {
            decimal amount = ScaleCurrency("loot_table", currency, rawAmount, dice, facts);
            if (amount > 0)
            {
                CurrencyLedger.CreditSplit(State.Party, currency.Id, amount);
                nonZeroCurrencies.Add(new KeyValuePair<Definition, decimal>(currency, amount));
            }
        }

        foreach (ItemCopy copy in copies)
        {
            runner.Packs.Stow(State, copy);
        }

        List<string> itemNames = copies.Select(copy => copy.DisplayName).ToList();
        List<DiceRoll> rolls = dice.Rolls.Skip(before).ToList();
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

    /// <summary>Rolls <paramref name="character"/>'s loot table into its own pack and purse, to be found on its body.</summary>
    internal void RollOnto(Character character, DiceRoller dice)
    {
        if (character.Template is not Definition made || CharacterDefinitions.LootTables(Rules, [made]).FirstOrDefault() is not Definition table)
        {
            return;
        }

        Dictionary<Definition, decimal> currencies = [];
        List<ItemCopy> copies = [];
        RollLootTableInto(table, dice, currencies, copies, depth: 0);
        foreach (ItemCopy copy in copies)
        {
            character.Pack.AddRect(copy, runner.Packs.Columns, runner.Packs.Spaces);
        }

        foreach ((Definition coin, decimal amount) in currencies.Where(rolled => rolled.Value > 0))
        {
            character.Balances[coin.Id] = character.Balances.GetValueOrDefault(coin.Id) + amount;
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

    /// <summary>The treasure event: currency shared among the characters, items stowed, a loot table rolled, a fight's owed loot claimed.</summary>
    internal Definition? Treasure(Definition evt, DiceRoller dice, List<PlayFact> facts)
    {
        int before = dice.Rolls.Count;
        Definition? currency = evt.Json.TryGetProperty("currency", out _)
            ? Rules.Reference(evt, "$.currency")
            : null;
        decimal amount = evt.Json.TryGetProperty("amount", out _)
            ? CampaignRunner.Located(evt, "$.amount", () =>
            {
                decimal value = runner.Evaluate(evt, "$.amount", dice).Number;
                if (value < 0)
                {
                    throw new ExpressionException("Treasure amount must be nonnegative; change amount.", 0);
                }

                return value;
            })
            : 0;
        List<Definition> items = [];
        if (evt.Json.TryGetProperty("items", out JsonElement found))
        {
            for (int i = 0; i < found.GetArrayLength(); i++)
            {
                items.Add(Rules.Reference(evt, $"$.items[{i}]"));
            }
        }

        // One owner for money: the characters. Shares split evenly; the remainder goes to the first.
        if (currency is not null && amount > 0)
        {
            amount = ScaleCurrency("treasure", currency, amount, dice, facts);
            if (amount > 0)
            {
                CurrencyLedger.CreditSplit(State.Party, currency.Id, amount);
            }
        }

        bool unidentified = evt.Json.TryGetProperty("unidentified", out JsonElement unidentifiedFlag) && unidentifiedFlag.GetBoolean();
        List<ItemCopy> copies = items.Select(item => ItemCopy.Default(item, identified: !unidentified)).ToList();
        foreach (ItemCopy copy in copies)
        {
            runner.Packs.Stow(State, copy);
        }

        bool hasLootTable = evt.Json.TryGetProperty("loot_table", out _);
        bool fromCombat = evt.Json.TryGetProperty("from_combat", out JsonElement fromCombatEl) && fromCombatEl.GetBoolean();
        if (currency is not null || copies.Count > 0 || (!hasLootTable && !fromCombat))
        {
            facts.Add(new TreasureFact(currency, amount, copies.Select(copy => copy.DisplayName).ToList()) { Rolls = dice.Rolls.Skip(before).ToList() });
        }

        if (hasLootTable)
        {
            RollLootTables([Rules.Reference(evt, "$.loot_table")], dice, facts);
        }

        if (fromCombat && State.PendingLootTables.Count > 0)
        {
            List<Definition> deferred = [.. State.PendingLootTables];
            State.PendingLootTables.Clear();
            RollLootTables(deferred, dice, facts);
        }

        return runner.Chain.Next(evt, "$.next");
    }

    internal decimal ScaleCurrency(string source, Definition currency, decimal amount, DiceRoller? dice, List<PlayFact> facts)
    {
        if (amount <= 0)
        {
            return amount;
        }

        decimal? mult = Rules.Domains.Ask(
            RustyTales.Sdk.RpgHooks.LootCurrencyMultiplier,
            new CampaignContext(runner, dice, facts),
            new RustyTales.Sdk.LootCurrencyMultiplierQuery(source, currency.QualifiedId, amount))?.Multiplier;
        decimal hooked = mult is decimal factor ? checked(amount * Math.Max(0m, factor)) : amount;
        decimal scaled = ModifiersDomain.Apply(State.Domains, ModifiersDomain.Loot, hooked, currency.QualifiedId, source);
        if (mult is null && scaled == amount)
        {
            return amount;
        }

        return amount == decimal.Truncate(amount)
            ? decimal.Floor(scaled)
            : Math.Round(scaled, 2, MidpointRounding.AwayFromZero);
    }
}
