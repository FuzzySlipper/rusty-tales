using RustyTales.Kernel.Modules;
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
            new("repair_fraction", new NumberKind(), false, "Optional fraction of an item's cost (from 0 to 1) charged to repair a broken/damaged carried or equipped item via `repair <n>`."),
            new("repair_state", new TextKind(), false, "Optional per-copy item_state key representing damage/breakage (default \"broken\": true -> false; numeric keys restore to the item's declared start value)."),
            new("restock_days", new NumberKind(), false, "Optional positive number of campaign days between automatic stock and buying-cash refreshes on discrete clock jumps."),
            new("owner", new TextKind(), false, "Optional owner of this shop's stock (for example \"actor:smith\" or \"faction:britain\"). Purchased items transfer ownership to \"party\"; stolen items retain this owner."),
            new("theft", new ObjectKind(
            [
                new("when", new ExpressionKind(ExprType.Boolean, Roots.Self | Roots.Campaign | Roots.Area), false, "Optional guard controlling whether the acting member may attempt theft."),
                new("check", new ReferenceKind("check"), false, "Optional ruleset check rolled to decide whether theft succeeds when no shop.theft script hook answers."),
                new("on_caught", new ReferenceKind("event"), false, "Optional event triggered when caught stealing (for example guard arrest, fine, or reputation loss)."),
                new("close_on_caught", new BooleanKind(), false, "Whether catching the thief closes the shop (default true)."),
            ]), false, "Optional theft configuration enabling `steal <n> [member]` and the shop.theft script hook."),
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
        domain.SetCheck("event.shop", Check);
        domain.Command(new BuyCommand());
        domain.Command(new SellCommand());
        domain.Command(new IdentifyCommand());
        domain.Command(new UncurseCommand());
        domain.Command(new RepairCommand());
        domain.Command(new StealCommand());
        domain.Gate(new CommandGate(
            "shop",
            "Shop",
            ["buy", "sell", "identify", "uncurse", "repair", "steal"],
            Refusal,
            state => StateOf(state).Open,
            state => StateOf(state).Open = null,
            Leave,
            context => Show(CampaignContext.Of(context))));
        domain.Fact("shop", "What an open shop sells, at what price and how many are left, and what it would pay for the party's items.");
        domain.Fact("item_repaired", "An open shop repaired a damaged or broken carried/equipped item.");
        domain.Fact("shop_theft", "A party member attempted to steal stock from an open shop.");
        domain.ClockJump(new ClockJumpHandler("shop.restock", RestockShops));
    }

    private static void RestockShops(DomainContext context, ClockJump jump)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        RuleSet rules = campaign.Rules;
        CampaignState state = campaign.Campaign;
        OpenEvent shopState = StateOf(state.Domains);
        Evaluator evaluator = new(rules, null);

        foreach (Definition shop in rules.OfType(DefinitionTypes.Event).Where(evt => evt.Json.GetProperty("kind").GetString() == Kind.Name))
        {
            if (!shop.Json.TryGetProperty("restock_days", out JsonElement rdEl)
                || !rdEl.TryGetDecimal(out decimal restockDays)
                || restockDays <= 0m)
            {
                continue;
            }

            decimal lastRestock = shopState.LastRestockDays.GetValueOrDefault(shop.QualifiedId, 0m);
            if (state.ElapsedDays - lastRestock < restockDays)
            {
                continue;
            }

            shopState.LastRestockDays[shop.QualifiedId] = state.ElapsedDays;

            // Reset finite stock variables and optional merchant buying balance back to their declared initial values.
            void ResetVariable(Definition? variable)
            {
                if (variable is null)
                {
                    return;
                }

                Value initial = evaluator.Evaluate(rules.Expression(variable, "$.initial"), campaign.Runner.Operations.Scope(null));
                campaign.Runner.SetVariable(variable, initial, campaign.FactSink);
            }

            JsonElement items = shop.Json.GetProperty("items");
            for (int i = 0; i < items.GetArrayLength(); i++)
            {
                if (rules.References.TryGetValue((shop, $"$.items[{i}].stock"), out Definition? stockVar))
                {
                    ResetVariable(stockVar);
                }
            }

            if (rules.References.TryGetValue((shop, "$.buying.balance"), out Definition? balanceVar))
            {
                ResetVariable(balanceVar);
            }
        }
    }

    private static void Check(IDefinitionLookup definitions, Action<ModuleDiagnostic> report)
    {
        RuleSet rules = CampaignContext.RulesOf(definitions);
        void Error(Definition definition, string rule, string path, string message)
        {
            (string module, string file, string jsonPath) = definition.DiagnosticLocation(path);
            report(new ModuleDiagnostic(rule, message, module, file, jsonPath));
        }

        foreach (Definition definition in rules.OfType(DefinitionTypes.Event).Where(evt => evt.Json.GetProperty("kind").GetString() == Kind.Name))
        {
            if (rules.Economy is null)
            {
                Error(definition, "event.shop", "$", "A shop needs an economy definition in its ruleset, for example { \"type\": \"economy\", \"id\": \"standard\", \"sell_fraction\": 0.5 }.");
            }

            if (definition.Json.TryGetProperty("buying", out JsonElement buying)
                && buying.TryGetProperty("fraction", out JsonElement fractionValue)
                && (!fractionValue.TryGetDecimal(out decimal fraction) || fraction is < 0 or > 1))
            {
                Error(definition, "event.shop.buying-fraction", "$.buying.fraction", "A shop buying fraction must be from 0 to 1, for example 0.9 for ninety percent of the item's cost.");
            }

            if (definition.Json.TryGetProperty("buying", out buying)
                && buying.TryGetProperty("max_value", out JsonElement maximum)
                && (!maximum.TryGetDecimal(out decimal maxValue) || maxValue < 0))
            {
                Error(definition, "event.shop.buying-max-value", "$.buying.max_value", "A shop maximum item value must be a nonnegative decimal number that fits the currency range.");
            }

            if (definition.Json.TryGetProperty("repair_fraction", out JsonElement repairFraction)
                && (!repairFraction.TryGetDecimal(out decimal rf) || rf is < 0 or > 1))
            {
                Error(definition, "event.shop.repair-fraction", "$.repair_fraction", "A shop repair_fraction must be from 0 to 1.");
            }

            if (rules.References.TryGetValue((definition, "$.buying.balance"), out Definition? balance)
                && balance.Json.GetProperty("value_type").GetString() != "number")
            {
                Error(definition, "event.shop.buying-balance", "$.buying.balance", "A shop buying balance must reference a numeric campaign or area variable.");
            }

            JsonElement items = definition.Json.GetProperty("items");
            Evaluator initialEvaluator = new(rules, null);
            for (int index = 0; index < items.GetArrayLength(); index++)
            {
                string stockPath = $"$.items[{index}].stock";
                if (!rules.References.TryGetValue((definition, stockPath), out Definition? stock))
                {
                    continue;
                }

                if (stock.Json.GetProperty("value_type").GetString() != "number")
                {
                    Error(definition, "event.shop.stock-type", stockPath, "A shop stock reference must name a numeric campaign or area variable.");
                    continue;
                }

                string initial = stock.Json.GetProperty("initial").GetString()!;
                if (rules.TryExpression(stock, "$.initial", out CompiledExpression? initialExpression)
                    && initialExpression!.Type == ExprType.Number)
                {
                    try
                    {
                        decimal initialValue = initialEvaluator.Evaluate(initialExpression, new Scope(null, null)).Number;
                        if (initialValue < 0 || decimal.Truncate(initialValue) != initialValue)
                        {
                            Error(definition, "event.shop.stock-integral", stockPath, "A shop stock variable must start at a nonnegative whole number.");
                        }
                    }
                    catch (ExpressionException exception)
                    {
                        Error(definition, "event.shop.stock-integral", stockPath,
                            $"A shop stock variable must evaluate to a nonnegative whole number: {exception.Message}");
                    }
                }
                else if (double.TryParse(initial, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double oversized)
                    && (double.IsInfinity(oversized) || oversized > (double)decimal.MaxValue || oversized < (double)decimal.MinValue))
                {
                    Error(definition, "event.shop.stock-integral", stockPath, "A shop stock variable must fit the decimal range and start at a nonnegative whole number.");
                }
            }
        }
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

        if (shop.Json.TryGetProperty("repair_fraction", out _))
        {
            actions.Add("repair <n>");
        }

        if (shop.Json.TryGetProperty("theft", out _))
        {
            actions.Add("steal <n> [member]");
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

    private sealed class RepairCommand : Command<int>
    {
        public override string Verb => "repair";

        public override IReadOnlyList<string> Syntax => ["repair <n>"];

        public override string Description => "Pays the open shop to repair the party's damaged or broken item n.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out int payload)
        {
            payload = 0;
            return words.Count == 2 && int.TryParse(words[1], out payload);
        }

        public override void Run(DomainContext context, int payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Shop.ShopRepair(payload, campaign.FactSink);
        }
    }

    private sealed class StealCommand : Command<(int Number, int Member)>
    {
        public override string Verb => "steal";

        public override IReadOnlyList<string> Syntax => ["steal <n>", "steal <n> <member>"];

        public override string Description => "Attempts to steal stock entry n from the open shop.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (int Number, int Member) payload)
        {
            payload = default;
            if (words.Count == 2 && int.TryParse(words[1], out int number))
            {
                payload = (number, 1);
                return true;
            }

            if (words.Count == 3
                && int.TryParse(words[1], out int itemNumber)
                && CampaignRunner.TryResolveMemberToken(CampaignContext.Of(context).Campaign.Party, words[2], out int member))
            {
                payload = (itemNumber, member);
                return true;
            }

            return false;
        }

        public override void Run(DomainContext context, (int Number, int Member) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Shop.Steal(payload.Number, payload.Member, campaign.Dice, campaign.FactSink);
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
    int? Charges = null,
    bool NeedsRepair = false);

public sealed record ShopFact(
    string Text,
    IReadOnlyDictionary<Definition, decimal> Balances,
    IReadOnlyList<ShopOffer> Stock,
    IReadOnlyList<ShopOffer> Carried,
    decimal? MaxBuyValue = null,
    Definition? BuyingCurrency = null,
    bool CanIdentify = false,
    bool CanUncurse = false,
    bool CanRepair = false,
    bool CanSteal = false) : PlayFact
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

        if (CanRepair)
        {
            commands.Add("repair <n>");
        }

        if (CanSteal)
        {
            commands.Add("steal <n> [member]");
        }

        commands.Add("leave");
        return $"{Text} Balances: {balances}. Buy: {Offers(Stock)}. Sell: {Offers(Carried)}. Commands: {string.Join(", ", commands)}.";
    }
}

/// <summary>An open shop repaired a damaged or broken item copy.</summary>
public sealed record ItemRepairedFact(string Who, Definition Item, decimal Price, Definition Currency) : PlayFact
{
    public override string Kind => "item_repaired";

    public override (string Key, object Value)? Details => ("itemRepaired", new
    {
        who = Who,
        item = Item.QualifiedId,
        itemName = Item.Name,
        price = Price,
        currency = Currency.Id,
    });

    public override string Describe() => $"{Who}'s {Item.Name} is repaired for {N(Price)} {Currency.Name.ToLowerInvariant()}.";
}

/// <summary>A party member attempted to steal stock from an open shop.</summary>
public sealed record ShopTheftFact(bool Succeeded, string Who, Definition Item, string Summary) : PlayFact
{
    public override string Kind => "shop_theft";

    public override (string Key, object Value)? Details => ("shopTheft", new
    {
        succeeded = Succeeded,
        who = Who,
        item = Item.QualifiedId,
        itemName = Item.Name,
        summary = Summary,
    });

    public override string Describe() => Summary;
}
