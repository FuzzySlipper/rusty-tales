using RustyTales.Core.Campaigns;
using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Domains;

/// <summary>A temple: its services and prices, and serving a party member while it is open.</summary>
public sealed class Temple(CampaignRunner runner)
{
    private CampaignState State => runner.State;

    private RuleSet Rules => runner.Rules;

    /// <summary>The open temple event, saved in the <see cref="TempleDomain"/> section.</summary>
    private OpenEvent Opened => TempleDomain.StateOf(State.Domains);

    public TempleFact? Snapshot()
    {
        if (Opened.Open is not Definition temple)
        {
            return null;
        }

        List<TempleOffer> services = [];
        int index = 0;
        foreach (JsonElement service in temple.Json.GetProperty("services").EnumerateArray())
        {
            string path = $"$.services[{index}].cost";
            Definition currency = Rules.Reference(temple, $"$.services[{index}].currency");
            services.Add(new TempleOffer(index + 1, service.GetProperty("label").GetString()!, currency, State.Party
                .Select(character => ServicePrice(temple, path, character)).ToList()));
            index++;
        }

        return new TempleFact(temple.Json.GetProperty("text").GetString()!, services);
    }

    internal decimal ServicePrice(Definition owner, string path, Character character)
    {
        return CampaignRunner.Located(owner, path, () =>
        {
            decimal price = EvaluateFor(owner, path, character, null).Number;
            if (price < 0)
            {
                throw new Kernel.Expressions.ExpressionException("A service cost cannot be negative; change its cost expression.", 0);
            }

            return price;
        });
    }

    internal Kernel.Expressions.Value EvaluateFor(Definition owner, string path, Character character, DiceRoller? dice)
    {
        Evaluator evaluator = new(Rules, dice);
        return evaluator.Evaluate(Rules.Expression(owner, path), runner.Operations.Scope(character.ToCreature()));
    }

    internal bool CanPay(Definition owner, string label, Definition currency, decimal price, List<PlayFact> facts)
    {
        bool canPay = CampaignRunner.Located(owner, "$", () => CurrencyLedger.CanPay(State.Party, currency.Id, price, Rules.CurrencyExchange));
        if (State.Party.Count == 0 || !canPay)
        {
            decimal balance = CampaignRunner.Located(owner, "$", () => CurrencyLedger.EquivalentTotal(State.Party, currency.Id, Rules.CurrencyExchange));
            facts.Add(new RefusedFact($"{label} costs {CampaignRunner.Fact(price)} {currency.Name.ToLowerInvariant()}; the party has {CampaignRunner.Fact(balance)}."));
            return false;
        }

        return true;
    }

    internal void Serve(int number, int member, DiceRoller dice, List<PlayFact> facts)
    {
        if (Opened.Open is not Definition temple)
        {
            facts.Add(new RefusedFact("there is no temple open."));
            return;
        }

        JsonElement services = temple.Json.GetProperty("services");
        if (number < 1 || number > services.GetArrayLength() || member < 1 || member > State.Party.Count)
        {
            facts.Add(new RefusedFact("choose a listed service and party member: serve <service> <member>."));
            return;
        }

        Character character = State.Party[member - 1];
        string path = $"$.services[{number - 1}]";
        string label = services[number - 1].GetProperty("label").GetString()!;
        decimal price = ServicePrice(temple, $"{path}.cost", character);
        Definition currency = Rules.Reference(temple, $"{path}.currency");
        if (!CanPay(temple, label, currency, price, facts))
        {
            return;
        }

        int before = dice.Rolls.Count;
        JsonElement operations = services[number - 1].GetProperty("operations");
        List<PlayFact> serviceFacts = [];
        runner.Operations.Apply(temple, $"{path}.operations", operations, character, member, dice, serviceFacts, null, quietBasic: true);

        CurrencyLedger.Pay(State.Party, currency.Id, price, Rules.CurrencyExchange);
        facts.Add(new TextFact($"{character.Name} receives {label} for {CampaignRunner.Fact(price)} {currency.Name.ToLowerInvariant()}.") { Rolls = serviceFacts.Count == 0 ? dice.Rolls.Skip(before).ToList() : [] });
        facts.AddRange(serviceFacts);
        facts.Add(Snapshot()!);
    }

    internal void LeaveTemple(DiceRoller dice, List<PlayFact> facts)
    {
        Definition temple = Opened.Open!;
        Opened.Open = null;
        if (temple.Json.TryGetProperty("leave_text", out JsonElement leave)
            && leave.ValueKind == JsonValueKind.String)
        {
            facts.Add(new TextFact(leave.GetString()!));
        }
        else
        {
            facts.Add(new TextFact("The party leaves the temple."));
        }
        if (runner.Chain.Next(temple, "$.next") is Definition next)
        {
            runner.Chain.Run(next, dice, facts);
        }
    }
}
