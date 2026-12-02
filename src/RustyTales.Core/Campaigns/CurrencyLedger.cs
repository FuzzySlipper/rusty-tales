using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;

namespace RustyTales.Core.Campaigns;

/// <summary>
/// The one campaign owner for pooled currency payments and credits. By default
/// currency IDs never convert; when the ruleset's <c>economy.exchange</c> table
/// declares base-unit rates, payments can convert and make exact change across
/// convertible denominations.
/// </summary>
internal static class CurrencyLedger
{
    public static IReadOnlyDictionary<Definition, decimal> Snapshot(IEnumerable<Character> party, RuleSet rules)
    {
        return rules.Currencies.Values.ToDictionary(currency => currency, currency => Total(party, currency.Id));
    }

    public static decimal Total(IEnumerable<Character> party, string currency)
    {
        return party.Sum(character => character.Balances.GetValueOrDefault(currency));
    }

    /// <summary>
    /// Total wealth available for paying in <paramref name="currency"/>, expressed
    /// in units of <paramref name="currency"/>. When <paramref name="exchange"/>
    /// includes <paramref name="currency"/>, includes convertible denominations.
    /// </summary>
    public static decimal EquivalentTotal(
        IEnumerable<Character> party,
        string currency,
        IReadOnlyDictionary<string, decimal>? exchange)
    {
        if (exchange is null || exchange.Count == 0 || !exchange.TryGetValue(currency, out decimal targetRate) || targetRate <= 0)
        {
            return Total(party, currency);
        }

        decimal totalBase = 0;
        foreach (Character character in party)
        {
            foreach ((string coinId, decimal rate) in exchange)
            {
                decimal bal = character.Balances.GetValueOrDefault(coinId);
                if (bal > 0)
                {
                    totalBase = checked(totalBase + bal * rate);
                }
            }
        }

        return totalBase / targetRate;
    }

    public static bool CanPay(IEnumerable<Character> party, string currency, decimal amount)
    {
        return amount >= 0 && Total(party, currency) >= amount;
    }

    public static bool CanPay(
        IEnumerable<Character> party,
        string currency,
        decimal amount,
        IReadOnlyDictionary<string, decimal>? exchange)
    {
        if (amount < 0)
        {
            return false;
        }

        if (amount == 0)
        {
            return true;
        }

        List<Character> list = party as List<Character> ?? party.ToList();
        if (Total(list, currency) >= amount)
        {
            return true;
        }

        if (exchange is null || exchange.Count == 0 || !exchange.TryGetValue(currency, out decimal targetRate) || targetRate <= 0)
        {
            return false;
        }

        decimal neededBase = checked(amount * targetRate);
        decimal totalBase = 0;
        foreach (Character character in list)
        {
            foreach ((string coinId, decimal rate) in exchange)
            {
                decimal bal = character.Balances.GetValueOrDefault(coinId);
                if (bal > 0)
                {
                    totalBase = checked(totalBase + bal * rate);
                }
            }
        }

        return totalBase >= neededBase;
    }

    public static void Pay(IReadOnlyList<Character> party, string currency, decimal amount)
    {
        Pay(party, currency, amount, null);
    }

    public static void Pay(
        IReadOnlyList<Character> party,
        string currency,
        decimal amount,
        IReadOnlyDictionary<string, decimal>? exchange)
    {
        if (!CanPay(party, currency, amount, exchange))
        {
            throw new InvalidOperationException($"The party cannot pay {amount} {currency}.");
        }

        if (amount == 0)
        {
            return;
        }

        // Fast path: direct balance in the requested currency covers the full price.
        if (Total(party, currency) >= amount)
        {
            decimal left = amount;
            foreach (Character character in party)
            {
                decimal balance = character.Balances.GetValueOrDefault(currency);
                decimal paid = Math.Min(balance, left);
                character.Balances[currency] = checked(balance - paid);
                left -= paid;
            }

            return;
        }

        decimal targetRate = exchange![currency];
        decimal remainingBase = checked(amount * targetRate);

        // 1. Spend all available requested currency first.
        foreach (Character character in party)
        {
            decimal balance = character.Balances.GetValueOrDefault(currency);
            if (balance <= 0)
            {
                continue;
            }

            decimal maxTake = Math.Min(balance, remainingBase / targetRate);
            character.Balances[currency] = checked(balance - maxTake);
            remainingBase -= maxTake * targetRate;
        }

        List<KeyValuePair<string, decimal>> ascending = exchange
            .Where(pair => pair.Key != currency)
            .OrderBy(pair => pair.Value)
            .ThenBy(pair => pair.Key, StringComparer.Ordinal)
            .ToList();

        // 2. Spend whole units of smaller/fitting convertible denominations without overshooting.
        foreach ((string coinId, decimal rate) in ascending)
        {
            if (remainingBase <= 0)
            {
                break;
            }

            foreach (Character character in party)
            {
                if (remainingBase < rate)
                {
                    break;
                }

                decimal balance = character.Balances.GetValueOrDefault(coinId);
                if (balance <= 0)
                {
                    continue;
                }

                decimal wholeAvailable = decimal.Floor(balance);
                decimal wholeFit = decimal.Floor(remainingBase / rate);
                decimal take = Math.Min(wholeAvailable, wholeFit);
                if (take > 0)
                {
                    character.Balances[coinId] = checked(balance - take);
                    remainingBase -= take * rate;
                }
            }
        }

        // 3. If still short, spend from remaining balances (breaking the smallest higher denomination
        //    needed) and return exact change in descending denominations.
        Character changeRecipient = party[0];
        decimal changeBase = 0;
        if (remainingBase > 0)
        {
            foreach ((string coinId, decimal rate) in ascending)
            {
                if (remainingBase <= 0)
                {
                    break;
                }

                foreach (Character character in party)
                {
                    if (remainingBase <= 0)
                    {
                        break;
                    }

                    decimal balance = character.Balances.GetValueOrDefault(coinId);
                    if (balance <= 0)
                    {
                        continue;
                    }

                    decimal neededCoins = decimal.Ceiling(remainingBase / rate);
                    decimal take = Math.Min(balance, neededCoins);
                    character.Balances[coinId] = checked(balance - take);
                    decimal valueBase = take * rate;
                    changeRecipient = character;
                    if (valueBase >= remainingBase)
                    {
                        changeBase = valueBase - remainingBase;
                        remainingBase = 0;
                    }
                    else
                    {
                        remainingBase -= valueBase;
                    }
                }
            }
        }

        // 4. Credit exact change back in largest-to-smallest denominations.
        if (changeBase > 0)
        {
            List<KeyValuePair<string, decimal>> descending = exchange
                .OrderByDescending(pair => pair.Value)
                .ThenBy(pair => pair.Key, StringComparer.Ordinal)
                .ToList();
            foreach ((string coinId, decimal rate) in descending)
            {
                if (changeBase < rate)
                {
                    continue;
                }

                decimal coins = decimal.Floor(changeBase / rate);
                if (coins > 0)
                {
                    changeRecipient.Balances[coinId] = checked(changeRecipient.Balances.GetValueOrDefault(coinId) + coins);
                    changeBase -= coins * rate;
                }
            }

            if (changeBase > 0)
            {
                KeyValuePair<string, decimal> smallest = descending[^1];
                decimal fractional = changeBase / smallest.Value;
                changeRecipient.Balances[smallest.Key] = checked(changeRecipient.Balances.GetValueOrDefault(smallest.Key) + fractional);
            }
        }
    }

    public static void CreditSplit(IReadOnlyList<Character> party, string currency, decimal amount)
    {
        if (amount == 0 || party.Count == 0)
        {
            return;
        }

        if (amount < 0)
        {
            throw new InvalidOperationException($"A currency credit cannot be negative: {amount} {currency}.");
        }

        decimal share = decimal.Floor(amount / party.Count);
        decimal[] balances = party.Select(character => character.Balances.GetValueOrDefault(currency)).ToArray();
        decimal[] updated = new decimal[party.Count];
        for (int index = 0; index < party.Count; index++)
        {
            decimal credit = share + (index == 0 ? amount - share * party.Count : 0);
            updated[index] = checked(balances[index] + credit);
        }

        for (int index = 0; index < party.Count; index++)
        {
            party[index].Balances[currency] = updated[index];
        }
    }
}
