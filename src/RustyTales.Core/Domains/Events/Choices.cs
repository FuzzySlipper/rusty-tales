using RustyTales.Core.Campaigns;
using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Domains;

/// <summary>An event chain's choices: a menu's offered options, and choose answering a menu or a member-chosen check or payment.</summary>
public sealed class Choices(CampaignRunner runner)
{
    private CampaignState State => runner.State;

    private RuleSet Rules => runner.Rules;

    /// <summary>Opens a menu event: its offered options, and the chain waits for choose.</summary>
    internal void Open(Definition menu, List<PlayFact> facts)
    {
        List<(int Number, string Label, int Index)> offered = Offered(menu);
        facts.Add(new MenuFact(menu.Json.GetProperty("text").GetString()!, offered.Select(option => (option.Number, option.Label)).ToList()));
        State.PendingMenu = menu;
    }

    internal void Choose(int number, DiceRoller dice, List<PlayFact> facts)
    {
        if (State.PendingCheck is Definition pendingCheck)
        {
            if (number < 1 || number > State.Party.Count)
            {
                facts.Add(new RefusedFact($"{number} is not an active party member: choose 1 to {State.Party.Count}."));
                return;
            }

            State.PendingCheck = null;
            facts.Add(new ChoseFact(number, State.Party[number - 1].Name));
            if (runner.SceneEvents.ResolveSceneCheck(pendingCheck, number, dice, facts) is Definition checkNext)
            {
                runner.Chain.Run(checkNext, dice, facts);
            }

            return;
        }

        if (State.PendingPay is Definition pendingPay)
        {
            if (number < 1 || number > State.Party.Count)
            {
                facts.Add(new RefusedFact($"{number} is not an active party member: choose 1 to {State.Party.Count}."));
                return;
            }

            State.PendingPay = null;
            facts.Add(new ChoseFact(number, State.Party[number - 1].Name));
            if (runner.Payments.ResolvePay(pendingPay, number, dice, facts) is Definition payNext)
            {
                runner.Chain.Run(payNext, dice, facts);
            }

            return;
        }

        if (State.PendingMenu is not Definition menu)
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

        State.PendingMenu = null;
        facts.Add(new ChoseFact(number, label));
        JsonElement option = menu.Json.GetProperty("options")[index];
        if (option.TryGetProperty("next", out _))
        {
            runner.Chain.Run(Rules.Reference(menu, $"$.options[{index}].next"), dice, facts);
        }
    }

    /// <summary>The waiting menu's options, numbered as <c>choose</c> takes them; empty when no menu waits.</summary>
    public IReadOnlyList<(int Number, string Label)> Options()
    {
        if (State.PendingCheck is Definition pendingCheck)
        {
            return runner.SceneEvents.CheckMemberOptions(pendingCheck);
        }

        if (State.PendingPay is Definition pendingPay)
        {
            return runner.Payments.PayMemberOptions(pendingPay);
        }

        return State.PendingMenu is Definition menu
            ? Offered(menu).Select(option => (option.Number, option.Label)).ToList()
            : [];
    }

    internal List<(int Number, string Label, int Index)> Offered(Definition menu)
    {
        List<(int, string, int)> offered = [];
        int index = 0;
        foreach (JsonElement option in menu.Json.GetProperty("options").EnumerateArray())
        {
            if (!option.TryGetProperty("when", out _) || runner.Evaluate(menu, $"$.options[{index}].when", null).Boolean)
            {
                offered.Add((offered.Count + 1, option.GetProperty("label").GetString()!, index));
            }

            index++;
        }

        return offered;
    }
}
