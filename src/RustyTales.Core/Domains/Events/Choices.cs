using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Campaigns;

public sealed partial class CampaignRunner
{
    private void Choose(int number, DiceRoller dice, List<PlayFact> facts)
    {
        if (_state.PendingCheck is Definition pendingCheck)
        {
            if (number < 1 || number > _state.Party.Count)
            {
                facts.Add(new RefusedFact($"{number} is not an active party member: choose 1 to {_state.Party.Count}."));
                return;
            }

            _state.PendingCheck = null;
            facts.Add(new ChoseFact(number, _state.Party[number - 1].Name));
            if (ResolveSceneCheck(pendingCheck, number, dice, facts) is Definition checkNext)
            {
                RunChain(checkNext, dice, facts);
            }

            return;
        }

        if (_state.PendingPay is Definition pendingPay)
        {
            if (number < 1 || number > _state.Party.Count)
            {
                facts.Add(new RefusedFact($"{number} is not an active party member: choose 1 to {_state.Party.Count}."));
                return;
            }

            _state.PendingPay = null;
            facts.Add(new ChoseFact(number, _state.Party[number - 1].Name));
            if (ResolvePay(pendingPay, number, dice, facts) is Definition payNext)
            {
                RunChain(payNext, dice, facts);
            }

            return;
        }

        if (_state.PendingMenu is not Definition menu)
        {
            facts.Add(new RefusedFact("there is nothing to choose."));
            return;
        }

        List<(int Number, string Label, int Index)> offered = Offered(menu);
        (int Number, string Label, int Index)? picked = offered.FirstOrDefault(option => option.Number == number);
        if (picked is not (int, string label, int index) || picked.Value.Number == 0)
        {
            facts.Add(new RefusedFact($"{number} is not one of the options: {string.Join(", ", offered.Select(option => option.Number))}."));
            return;
        }

        _state.PendingMenu = null;
        facts.Add(new ChoseFact(number, label));
        JsonElement option = menu.Json.GetProperty("options")[index];
        if (option.TryGetProperty("next", out _))
        {
            RunChain(_rules.Reference(menu, $"$.options[{index}].next"), dice, facts);
        }
    }

    /// <summary>The waiting menu's options, numbered as <c>choose</c> takes them; empty when no menu waits.</summary>
    public IReadOnlyList<(int Number, string Label)> MenuOptions()
    {
        if (_state.PendingCheck is Definition pendingCheck)
        {
            return CheckMemberOptions(pendingCheck);
        }

        if (_state.PendingPay is Definition pendingPay)
        {
            return PayMemberOptions(pendingPay);
        }

        return _state.PendingMenu is Definition menu
            ? Offered(menu).Select(option => (option.Number, option.Label)).ToList()
            : [];
    }

    private List<(int Number, string Label, int Index)> Offered(Definition menu)
    {
        List<(int, string, int)> offered = [];
        int index = 0;
        foreach (JsonElement option in menu.Json.GetProperty("options").EnumerateArray())
        {
            if (!option.TryGetProperty("when", out _) || Evaluate(menu, $"$.options[{index}].when", null).Boolean)
            {
                offered.Add((offered.Count + 1, option.GetProperty("label").GetString()!, index));
            }

            index++;
        }

        return offered;
    }
}
