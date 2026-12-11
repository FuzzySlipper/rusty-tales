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
