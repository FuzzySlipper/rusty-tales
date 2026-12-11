using System.Globalization;
using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>
/// The shop: an event kind that opens it, buy, sell, identify and uncurse
/// while it is open, the open shop saved in its section, and its fact.
/// </summary>
public sealed class ShopDomain : ITalesDomain
{
    /// <summary>The open shop, saved.</summary>
    public static OpenEventSection Section { get; } = new("shop", "shop");

    /// <summary>The shop event kind.</summary>
    public static DefinitionType Kind { get; } = new(
        "shop",
        "Offers guarded stock at item cost and buys carried items at the ruleset economy's sell_fraction, or at an optional authored buying rate, cash balance and maximum item value. A stock reference uses a numeric campaign or area variable and decrements after each successful purchase. Waits for buy <n>, sell <n> or leave; omitted stock is unlimited.",
        [
            new("text", new TextKind(), true, "The shopkeeper's greeting."),
            new("items", new ListKind(new ObjectKind(
            [
                new("item", new ReferenceKind("item"), true, "An item for sale, at its cost."),
                new("when", EventTypes.Guard, false, "Offered only when this campaign condition holds."),
                new("stock", new ReferenceKind("variable"), false, "A numeric campaign or area variable holding the remaining whole copies; each successful purchase lowers it by one. Omit for unlimited stock."),
            ])), true, "Stock in order; buy takes the number shown. An empty list is a shop that only buys."),
            new("buying", new ObjectKind(
            [
                new("fraction", new NumberKind(), false, "The fraction of an item's cost the shop pays, from 0 to 1; omit to use the ruleset economy's sell_fraction."),
                new("currency", new ReferenceKind("currency"), true, "The only currency this shop buys."),
                new("balance", new ReferenceKind("variable"), false, "A numeric campaign or area variable holding the shop's remaining cash; omit for unlimited buying cash."),
                new("max_value", new NumberKind(), false, "The highest item cost this shop buys, in the item's declared buying currency; omit for no item-value limit."),
            ]), false, "Optional buying policy. Currency is required when present; fraction defaults to the ruleset economy's sell_fraction, balance defaults to unlimited buying cash, and max_value omits the item-value limit when absent."),
            new("identify_fraction", new NumberKind(), false, "Optional fraction of an item's cost (from 0 to 1) charged to identify an unidentified carried/equipped item via `identify <n>`."),
            new("uncurse_fraction", new NumberKind(), false, "Optional fraction of an item's cost (from 0 to 1) charged to uncurse a cursed carried/equipped item via `uncurse <n>`."),
            EventTypes.Next,
            EventTypes.Picture,
            EventTypes.Sound,
            EventTypes.Music,
        ],
        """{ "type": "event", "id": "outfitter", "kind": "shop", "text": "Supplies for the road.", "items": [ { "item": "classic:dagger", "stock": "preparations" }, { "item": "classic:long_sword", "when": "campaign.var.gate_open" } ], "buying": { "fraction": 0.9, "currency": "classic:gold", "balance": "merchant_cash", "max_value": 50 }, "next": "farewell" }""");

    public string Id => "shop";

    public string Description => "Shops: the shop event kind, buy, sell, identify and uncurse while one is open, and the open shop in saves.";

    /// <summary>The open shop of a running campaign.</summary>
    public static OpenEvent StateOf(DomainState state) => state.Get(Section);

    public void Register(DomainRegistration domain)
    {
        domain.Kind(new DefinitionKind("event", Kind, Open));
        domain.StateSection(Section);
        domain.Command(new BuyCommand());
        domain.Command(new SellCommand());
        domain.Command(new IdentifyCommand());
        domain.Command(new UncurseCommand());
        domain.Gate(new CommandGate(
            "shop",
            "Shop",
            ["buy", "sell", "identify", "uncurse"],
            Refusal,
            state => StateOf(state).Open,
            state => StateOf(state).Open = null,
            Leave,
            context => Show(CampaignContext.Of(context))));
        domain.Fact("shop", "What an open shop sells, at what price and how many are left, and what it would pay for the party's items.");
    }

    private static IDefinition? Open(DomainContext context, IDefinition evt)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        StateOf(context.State).Open = (Definition)evt;
        context.Emit(campaign.Runner.Shop.Snapshot()!);
        return null;
    }

    private static string Refusal(DomainContext context)
    {
        Definition shop = StateOf(context.State).Open!;
        List<string> actions = ["buy <n>", "sell <n>"];
        if (shop.Json.TryGetProperty("identify_fraction", out _))
        {
            actions.Add("identify <n>");
        }

        if (shop.Json.TryGetProperty("uncurse_fraction", out _))
        {
            actions.Add("uncurse <n>");
        }

        string options = actions.Count == 2
            ? $"{actions[0]} or {actions[1]}"
            : $"{string.Join(", ", actions[..^1])} or {actions[^1]}";
        return $"leave the shop first, or trade with {options}.";
    }

    private static void Leave(DomainContext context)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        campaign.Runner.Shop.LeaveShop(campaign.Dice, campaign.FactSink);
        campaign.EnsureEmptyPartyWipeFallback();
    }

    private static void Show(CampaignContext context)
    {
        if (context.Runner.Shop.Snapshot() is ShopFact shop)
        {
            context.Emit(shop);
        }
    }

    private sealed class BuyCommand : Command<(int Number, int Quantity)>
    {
        public override string Verb => "buy";

        public override IReadOnlyList<string> Syntax => ["buy <n>", "buy <n> <quantity>"];

        public override string Description => "Buys the open shop's stock entry n, or that many copies of it.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (int Number, int Quantity) payload)
        {
            payload = default;
            if (words.Count == 2 && int.TryParse(words[1], out int number))
            {
                payload = (number, 1);
                return true;
            }

            if (words.Count == 3 && int.TryParse(words[1], out int batch) && int.TryParse(words[2], out int quantity) && quantity >= 1)
            {
                payload = (batch, quantity);
                return true;
            }

            return false;
        }

        public override void Run(DomainContext context, (int Number, int Quantity) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Shop.Buy(payload.Number, campaign.FactSink, payload.Quantity);
        }
    }

    private sealed class SellCommand : Command<int>
    {
        public override string Verb => "sell";

        public override IReadOnlyList<string> Syntax => ["sell <n>"];

        public override string Description => "Sells the party's carried item n to the open shop.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out int payload)
        {
            payload = 0;
            return words.Count == 2 && int.TryParse(words[1], out payload);
        }

        public override void Run(DomainContext context, int payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Shop.Sell(payload, campaign.FactSink);
        }
    }

    /// <summary>A paid identify in an open shop; outside one, <c>identify</c> is a member's own.</summary>
    private sealed class IdentifyCommand : Command<int>
    {
        public override string Verb => "identify";

        public override IReadOnlyList<string> Syntax => ["identify <n>"];

        public override string Description => "Pays the open shop to identify the party's item n.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out int payload)
        {
            payload = 0;
            return StateOf(context.State).Open is not null && words.Count == 2 && int.TryParse(words[1], out payload);
        }

        public override void Run(DomainContext context, int payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Shop.ShopIdentify(payload, campaign.FactSink);
        }
    }

    private sealed class UncurseCommand : Command<int>
    {
        public override string Verb => "uncurse";

        public override IReadOnlyList<string> Syntax => ["uncurse <n>"];

        public override string Description => "Pays the open shop to uncurse the party's item n.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out int payload)
        {
            payload = 0;
            return words.Count == 2 && int.TryParse(words[1], out payload);
        }

        public override void Run(DomainContext context, int payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Shop.ShopUncurse(payload, campaign.FactSink);
        }
    }
}

public sealed record ShopOffer(
    int Number,
    Definition Item,
    decimal Price,
    Definition Currency,
    string? Holder = null,
    decimal? Remaining = null,
    bool Sellable = true,
    string? RefusalReason = null,
    string? DisplayName = null,
    bool Identified = true,
    bool Cursed = false,
    int? Charges = null);

public sealed record ShopFact(
    string Text,
    IReadOnlyDictionary<Definition, decimal> Balances,
    IReadOnlyList<ShopOffer> Stock,
    IReadOnlyList<ShopOffer> Carried,
    decimal? MaxBuyValue = null,
    Definition? BuyingCurrency = null,
    bool CanIdentify = false,
    bool CanUncurse = false) : PlayFact
{
    public override string Kind => "shop";

    public override string Describe()
    {
        string Offers(IReadOnlyList<ShopOffer> offers) => offers.Count == 0 ? "none" : string.Join("  ", offers.Select(offer =>
            $"[{offer.Number}] {offer.DisplayName ?? offer.Item.Name}{(offer.Holder is null ? "" : $" ({offer.Holder})")}{(offer.Remaining is decimal remaining ? $" ({N(remaining)} left)" : "")} {N(offer.Price)} {offer.Currency.Name.ToLowerInvariant()}{(offer.Sellable || offer.RefusalReason is null ? "" : $" (cannot sell: {offer.RefusalReason})")}"));
        string balances = Balances.Count == 0 ? "none" : string.Join(", ", Balances.Select(entry => $"{N(entry.Value)} {entry.Key.Name.ToLowerInvariant()}"));
        List<string> commands = ["buy <n>", "sell <n>"];
        if (CanIdentify)
        {
            commands.Add("identify <n>");
        }

        if (CanUncurse)
        {
            commands.Add("uncurse <n>");
        }

        commands.Add("leave");
        return $"{Text} Balances: {balances}. Buy: {Offers(Stock)}. Sell: {Offers(Carried)}. Commands: {string.Join(", ", commands)}.";
    }
}
