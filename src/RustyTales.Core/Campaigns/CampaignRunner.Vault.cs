using System.Globalization;
using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Campaigns;

public sealed partial class CampaignRunner
{
    public VaultFact? Vault()
    {
        if (_state.PendingVault is not Definition vault)
        {
            return null;
        }

        List<(int Number, string Name, bool Identified, bool Cursed)> stored = [];
        int slot = 1;
        foreach (ItemCopy copy in _state.VaultPack.Copies)
        {
            stored.Add((slot++, copy.DisplayName, copy.Identified, copy.Cursed));
        }

        List<(int Member, string Who, int Place, string Name, bool Identified, bool Cursed)> carried = [];
        if (Packs.Shared)
        {
            for (int cell = 0; cell < _state.Inventory.CopyCells.Count; cell++)
            {
                if (_state.Inventory.CopyCells[cell] is ItemCopy copy)
                {
                    carried.Add((0, "Party", cell + 1, copy.DisplayName, copy.Identified, copy.Cursed));
                }
            }
        }
        else
        {
            for (int memberIndex = 0; memberIndex < _state.Party.Count; memberIndex++)
            {
                Character character = _state.Party[memberIndex];
                for (int cell = 0; cell < character.Pack.CopyCells.Count; cell++)
                {
                    if (character.Pack.CopyCells[cell] is ItemCopy copy)
                    {
                        carried.Add((memberIndex + 1, character.Name, cell + 1, copy.DisplayName, copy.Identified, copy.Cursed));
                    }
                }
            }
        }

        List<Definition> currencies = VaultCurrencies(vault);
        Dictionary<Definition, decimal> vaultBalances = currencies.ToDictionary(
            currency => currency,
            currency => _state.VaultBalances.GetValueOrDefault(currency.Id));
        Dictionary<Definition, decimal> partyBalances = currencies.ToDictionary(
            currency => currency,
            currency => CurrencyLedger.Total(_state.Party, currency.Id));

        return new VaultFact(vault.Json.GetProperty("text").GetString()!, stored, carried, vaultBalances, partyBalances);
    }

    private void VaultDeposit(int? memberIndex, int place, List<PlayFact> facts)
    {
        if (_state.PendingVault is null)
        {
            facts.Add(new RefusedFact("deposit can only be used while inside a vault."));
            return;
        }

        ItemCopy? copy;
        string? who;
        if (Packs.Shared)
        {
            int cell = place - 1;
            copy = cell >= 0 && cell < _state.Inventory.CopyCells.Count ? _state.Inventory.CopyAt(cell) : null;
            if (copy is null)
            {
                facts.Add(new RefusedFact($"there is no item at inventory slot {place}."));
                return;
            }

            _state.Inventory.RemoveAt(cell);
            who = null;
        }
        else
        {
            int member = memberIndex ?? 1;
            if (member < 1 || member > _state.Party.Count)
            {
                facts.Add(new RefusedFact($"choose an active party member from 1 to {_state.Party.Count}: deposit <member> <place>."));
                return;
            }

            Character character = _state.Party[member - 1];
            int cell = place - 1;
            copy = cell >= 0 && cell < character.Pack.CopyCells.Count ? character.Pack.CopyAt(cell) : null;
            if (copy is null)
            {
                facts.Add(new RefusedFact($"{character.Name} has no carried item at pack slot {place}."));
                return;
            }

            character.Pack.RemoveAt(cell);
            who = character.Name;
        }

        _state.VaultPack.Add(copy);
        facts.Add(new VaultTransferFact("deposit", copy.DisplayName, who));
        facts.Add(Vault()!);
    }

    private void VaultWithdraw(int vaultSlot, int? memberIndex, List<PlayFact> facts)
    {
        if (_state.PendingVault is null)
        {
            facts.Add(new RefusedFact("withdraw can only be used while inside a vault."));
            return;
        }

        List<(int Cell, ItemCopy Copy)> entries = [];
        for (int cell = 0; cell < _state.VaultPack.CopyCells.Count; cell++)
        {
            if (_state.VaultPack.CopyCells[cell] is ItemCopy itemCopy)
            {
                entries.Add((cell, itemCopy));
            }
        }

        if (vaultSlot < 1 || vaultSlot > entries.Count)
        {
            facts.Add(new RefusedFact(entries.Count == 0
                ? "the vault has no stored items."
                : $"choose a stored item from 1 to {entries.Count}: withdraw <slot> [member]."));
            return;
        }

        (int targetCell, ItemCopy copy) = entries[vaultSlot - 1];
        string? who = null;
        if (Packs.Shared)
        {
            _state.VaultPack.RemoveAt(targetCell);
            Packs.Stow(_state, copy);
        }
        else
        {
            int member = memberIndex ?? 1;
            if (member < 1 || member > _state.Party.Count)
            {
                facts.Add(new RefusedFact($"choose an active party member from 1 to {_state.Party.Count}: withdraw <slot> [member]."));
                return;
            }

            Character recipient = _state.Party[member - 1];
            int free = recipient.Pack.FreeCell(Packs.Spaces);
            if (free < 0)
            {
                facts.Add(new RefusedFact($"{recipient.Name}'s pack is full; choose another member or make room first."));
                return;
            }

            _state.VaultPack.RemoveAt(targetCell);
            recipient.Pack.Put(free, copy);
            who = recipient.Name;
        }

        facts.Add(new VaultTransferFact("withdraw", copy.DisplayName, who));
        facts.Add(Vault()!);
    }

    private void VaultDepositCoin(decimal amount, string? currencyArg, List<PlayFact> facts)
    {
        if (_state.PendingVault is not Definition vault)
        {
            facts.Add(new RefusedFact("deposit-coin can only be used while inside a vault."));
            return;
        }

        if (amount <= 0)
        {
            facts.Add(new RefusedFact("deposit amount must be positive."));
            return;
        }

        if (ResolveVaultCurrency(vault, currencyArg, facts) is not Definition currency)
        {
            return;
        }

        if (!CurrencyLedger.CanPay(_state.Party, currency.Id, amount, _rules.CurrencyExchange))
        {
            decimal available = CurrencyLedger.EquivalentTotal(_state.Party, currency.Id, _rules.CurrencyExchange);
            facts.Add(new RefusedFact($"the party only has {Fact(available)} {currency.Name.ToLowerInvariant()} available to deposit."));
            return;
        }

        CurrencyLedger.Pay(_state.Party, currency.Id, amount, _rules.CurrencyExchange);
        _state.VaultBalances[currency.Id] = checked(_state.VaultBalances.GetValueOrDefault(currency.Id) + amount);
        facts.Add(new VaultTransferFact("deposit", $"{Fact(amount)} {currency.Name.ToLowerInvariant()}"));
        facts.Add(Vault()!);
    }

    private void VaultWithdrawCoin(decimal amount, string? currencyArg, List<PlayFact> facts)
    {
        if (_state.PendingVault is not Definition vault)
        {
            facts.Add(new RefusedFact("withdraw-coin can only be used while inside a vault."));
            return;
        }

        if (amount <= 0)
        {
            facts.Add(new RefusedFact("withdrawal amount must be positive."));
            return;
        }

        if (ResolveVaultCurrency(vault, currencyArg, facts) is not Definition currency)
        {
            return;
        }

        decimal stored = _state.VaultBalances.GetValueOrDefault(currency.Id);
        if (stored < amount)
        {
            facts.Add(new RefusedFact($"the vault only holds {Fact(stored)} {currency.Name.ToLowerInvariant()}."));
            return;
        }

        _state.VaultBalances[currency.Id] = checked(stored - amount);
        CurrencyLedger.CreditSplit(_state.Party, currency.Id, amount);
        facts.Add(new VaultTransferFact("withdraw", $"{Fact(amount)} {currency.Name.ToLowerInvariant()}"));
        facts.Add(Vault()!);
    }

    private void LeaveVault(DiceRoller dice, List<PlayFact> facts)
    {
        Definition vault = _state.PendingVault!;
        _state.PendingVault = null;
        facts.Add(new TextFact("The party leaves the vault."));
        if (Next(vault, "$.next") is Definition next)
        {
            RunChain(next, dice, facts);
        }
    }

    private List<Definition> VaultCurrencies(Definition vault)
    {
        if (vault.Json.TryGetProperty("currencies", out JsonElement list) && list.GetArrayLength() > 0)
        {
            List<Definition> selected = [];
            for (int i = 0; i < list.GetArrayLength(); i++)
            {
                selected.Add(_rules.Reference(vault, $"$.currencies[{i}]"));
            }

            return selected;
        }

        return _rules.Currencies.Values.ToList();
    }

    private Definition? ResolveVaultCurrency(Definition vault, string? currencyArg, List<PlayFact> facts)
    {
        List<Definition> accepted = VaultCurrencies(vault);
        if (accepted.Count == 0)
        {
            facts.Add(new RefusedFact("this ruleset declares no currencies."));
            return null;
        }

        if (string.IsNullOrWhiteSpace(currencyArg))
        {
            if (accepted.Count == 1)
            {
                return accepted[0];
            }

            string names = string.Join(", ", accepted.Select(c => c.Id));
            facts.Add(new RefusedFact($"specify which currency ({names})."));
            return null;
        }

        Definition? match = accepted.FirstOrDefault(c =>
            string.Equals(c.Id, currencyArg, StringComparison.OrdinalIgnoreCase)
            || string.Equals(c.QualifiedId, currencyArg, StringComparison.OrdinalIgnoreCase)
            || string.Equals(c.Name, currencyArg, StringComparison.OrdinalIgnoreCase));
        if (match is null)
        {
            string names = string.Join(", ", accepted.Select(c => c.Id));
            facts.Add(new RefusedFact($"'{currencyArg}' is not an accepted vault currency ({names})."));
        }

        return match;
    }

    private Definition? RunPay(Definition evt, DiceRoller dice, List<PlayFact> facts)
    {
        JsonElement json = evt.Json;
        if (json.TryGetProperty("text", out JsonElement textEl) && !string.IsNullOrWhiteSpace(textEl.GetString()))
        {
            facts.Add(new TextFact(textEl.GetString()!));
        }

        if (!json.TryGetProperty("member", out JsonElement memberEl)
            || (memberEl.ValueKind == JsonValueKind.String && memberEl.GetString() == "party"))
        {
            return ResolvePay(evt, memberIndex: null, dice, facts);
        }

        if (memberEl.ValueKind == JsonValueKind.String)
        {
            string mode = memberEl.GetString()!;
            if (mode == "choose")
            {
                if (_state.Party.Count == 0)
                {
                    facts.Add(new RefusedFact("the active party is empty; nobody can pay."));
                    return null;
                }

                _state.PendingPay = evt;
                string prompt = json.TryGetProperty("prompt", out JsonElement promptEl) && !string.IsNullOrWhiteSpace(promptEl.GetString())
                    ? promptEl.GetString()!
                    : "Who pays?";
                facts.Add(new MenuFact(prompt, PayMemberOptions(evt)));
                return null;
            }

            // "selected": reuse last chosen/checked member.
            int selected = Math.Clamp(_state.SelectedMember ?? 1, 1, Math.Max(1, _state.Party.Count));
            return ResolvePay(evt, selected, dice, facts);
        }

        return ResolvePay(evt, memberEl.GetInt32(), dice, facts);
    }

    private List<(int Number, string Label)> PayMemberOptions(Definition payEvt)
    {
        (Definition? currency, decimal amount, Definition? item, int count) = PreviewPayTerms(payEvt);
        List<(int Number, string Label)> options = [];
        for (int index = 0; index < _state.Party.Count; index++)
        {
            Character c = _state.Party[index];
            string cls = string.IsNullOrWhiteSpace(c.ClassText) ? $"Level {c.Level}" : c.ClassText;
            bool coinOk = currency is null || amount <= 0 || CurrencyLedger.CanPay([c], currency.Id, amount, _rules.CurrencyExchange);
            bool itemOk = item is null || count <= 0 || CountCarriedForMember(c, item) >= count;
            string status = coinOk && itemOk ? "can pay" : "cannot pay";
            options.Add((index + 1, $"{c.Name} ({cls}) ({status})"));
        }

        return options;
    }

    private Definition? ResolvePay(Definition evt, int? memberIndex, DiceRoller dice, List<PlayFact> facts)
    {
        IReadOnlyList<Character> payers;
        string who;
        if (memberIndex is int member)
        {
            if (member < 1 || member > _state.Party.Count)
            {
                facts.Add(new RefusedFact($"{member} is not an active party member; members are 1 to {_state.Party.Count}."));
                return null;
            }

            _state.SelectedMember = member;
            Character chosen = _state.Party[member - 1];
            payers = [chosen];
            who = chosen.Name;
        }
        else
        {
            payers = _state.Party;
            who = "The party";
        }

        JsonElement json = evt.Json;
        Definition? currency = json.TryGetProperty("currency", out _) ? _rules.Reference(evt, "$.currency") : null;
        decimal amount = currency is not null
            ? Located(evt, "$.amount", () => Math.Max(0, Evaluate(evt, "$.amount", dice).Number))
            : 0;
        Definition? item = json.TryGetProperty("item", out _) ? _rules.Reference(evt, "$.item") : null;
        int count = 0;
        if (item is not null)
        {
            count = json.TryGetProperty("count", out _)
                ? (int)Math.Max(0, decimal.Floor(Located(evt, "$.count", () => Evaluate(evt, "$.count", dice).Number)))
                : 1;
        }

        string summary = FormatPaySummary(currency, amount, item, count);
        bool coinOk = currency is null || amount <= 0 || CurrencyLedger.CanPay(payers, currency.Id, amount, _rules.CurrencyExchange);
        bool itemOk = item is null || count <= 0 || (memberIndex is not null
            ? CountCarriedForMember(payers[0], item) >= count
            : CountCarriedParty(item) >= count);

        if (!coinOk || !itemOk)
        {
            facts.Add(new PayFact(who, Paid: false, summary));
            return Next(evt, "$.on_failure");
        }

        if (currency is not null && amount > 0)
        {
            CurrencyLedger.Pay(payers, currency.Id, amount, _rules.CurrencyExchange);
        }

        if (item is not null && count > 0)
        {
            if (memberIndex is not null)
            {
                RemoveCarriedForMember(payers[0], item, count);
            }
            else
            {
                RemoveCarriedParty(item, count);
            }
        }

        facts.Add(new PayFact(who, Paid: true, summary));
        return evt.Json.TryGetProperty("on_success", out _)
            ? Next(evt, "$.on_success")
            : Next(evt, "$.next");
    }

    private (Definition? Currency, decimal Amount, Definition? Item, int Count) PreviewPayTerms(Definition evt)
    {
        JsonElement json = evt.Json;
        Definition? currency = json.TryGetProperty("currency", out _) ? _rules.Reference(evt, "$.currency") : null;
        decimal amount = 0;
        if (currency is not null && !RuleSetBuilder.ContainsDice(_rules.Expression(evt, "$.amount").Root))
        {
            amount = Math.Max(0, Evaluate(evt, "$.amount", null).Number);
        }

        Definition? item = json.TryGetProperty("item", out _) ? _rules.Reference(evt, "$.item") : null;
        int count = 0;
        if (item is not null)
        {
            count = json.TryGetProperty("count", out _) && !RuleSetBuilder.ContainsDice(_rules.Expression(evt, "$.count").Root)
                ? (int)Math.Max(0, decimal.Floor(Evaluate(evt, "$.count", null).Number))
                : 1;
        }

        return (currency, amount, item, count);
    }

    private int CountCarriedForMember(Character member, Definition item)
    {
        int total = member.Pack.Copies.Count(c => c.Item == item)
            + member.Equipment.Copies.Count(c => c.Item == item && !c.Cursed);
        if (Packs.Shared)
        {
            total += _state.Inventory.Copies.Count(c => c.Item == item);
        }

        return total;
    }

    private int CountCarriedParty(Definition item)
    {
        int total = _state.Inventory.Copies.Count(c => c.Item == item);
        foreach (Character member in _state.Party)
        {
            total += member.Pack.Copies.Count(c => c.Item == item)
                + member.Equipment.Copies.Count(c => c.Item == item && !c.Cursed);
        }

        return total;
    }

    private void RemoveCarriedForMember(Character member, Definition item, int count)
    {
        int left = count;
        for (int i = 0; i < member.Pack.CopyCells.Count && left > 0; i++)
        {
            if (member.Pack.CopyCells[i]?.Item == item)
            {
                member.Pack.RemoveAt(i);
                left--;
            }
        }

        for (int i = member.Equipment.Copies.Count - 1; i >= 0 && left > 0; i--)
        {
            if (member.Equipment.Copies[i].Item == item && !member.Equipment.Copies[i].Cursed)
            {
                member.Equipment.RemoveAt(i);
                left--;
            }
        }

        if (Packs.Shared && left > 0)
        {
            for (int i = 0; i < _state.Inventory.CopyCells.Count && left > 0; i++)
            {
                if (_state.Inventory.CopyCells[i]?.Item == item)
                {
                    _state.Inventory.RemoveAt(i);
                    left--;
                }
            }
        }
    }

    private void RemoveCarriedParty(Definition item, int count)
    {
        int left = count;
        for (int i = 0; i < _state.Inventory.CopyCells.Count && left > 0; i++)
        {
            if (_state.Inventory.CopyCells[i]?.Item == item)
            {
                _state.Inventory.RemoveAt(i);
                left--;
            }
        }

        foreach (Character member in _state.Party)
        {
            if (left <= 0)
            {
                break;
            }

            for (int i = 0; i < member.Pack.CopyCells.Count && left > 0; i++)
            {
                if (member.Pack.CopyCells[i]?.Item == item)
                {
                    member.Pack.RemoveAt(i);
                    left--;
                }
            }

            for (int i = member.Equipment.Copies.Count - 1; i >= 0 && left > 0; i--)
            {
                if (member.Equipment.Copies[i].Item == item && !member.Equipment.Copies[i].Cursed)
                {
                    member.Equipment.RemoveAt(i);
                    left--;
                }
            }
        }
    }

    private static string FormatPaySummary(Definition? currency, decimal amount, Definition? item, int count)
    {
        List<string> parts = [];
        if (currency is not null && amount > 0)
        {
            parts.Add($"{amount.ToString("0.####", CultureInfo.InvariantCulture)} {currency.Name.ToLowerInvariant()}");
        }

        if (item is not null && count > 0)
        {
            parts.Add(count == 1 ? item.Name : $"{count} × {item.Name}");
        }

        return parts.Count == 0 ? "nothing" : string.Join(" and ", parts);
    }
}
