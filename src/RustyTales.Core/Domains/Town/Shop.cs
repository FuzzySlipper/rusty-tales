using Held = RustyTales.Core.Domains.Items.Held;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Domains;
using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Domains;

/// <summary>A shop: its stock and buying policy, and buying, selling, identifying and uncursing while it is open.</summary>
public sealed partial class Shop(CampaignRunner runner)
{
    private CampaignState State => runner.State;

    private RuleSet Rules => runner.Rules;

    /// <summary>The open shop event, saved in the <see cref="ShopDomain"/> section.</summary>
    private OpenEvent Opened => ShopDomain.StateOf(State.Domains);

    /// <summary>The open shop's current offers, read from its guards and the live inventory.</summary>
    public ShopFact? Snapshot()
    {
        if (Opened.Open is not Definition shop)
        {
            return null;
        }

        ShopSession? session = CurrentSession;
        IReadOnlyDictionary<Definition, decimal> balances = CampaignRunner.Located(shop, "$", () => CurrencyLedger.Snapshot(State.Party, Rules));
        string text = !string.IsNullOrWhiteSpace(session?.Greeting)
            ? session!.Greeting!
            : shop.Json.GetProperty("text").GetString()!;
        decimal? maximum = null;
        Definition? buyingCurrency = null;
        decimal? effectiveCash = session?.Cash;
        if (shop.Json.TryGetProperty("buying", out _))
        {
            (decimal _, Definition currency, Definition? balance, maximum) = BuyingPolicy(shop);
            buyingCurrency = currency;
            if (session?.Cash is decimal sessionCash)
            {
                text += $" Buying cash: {CampaignRunner.Fact(sessionCash)} {currency.Name.ToLowerInvariant()}.";
            }
            else if (balance is Definition merchantBalance)
            {
                decimal cash = BuyingCash(merchantBalance);
                effectiveCash = cash;
                text += $" Buying cash: {CampaignRunner.Fact(cash)} {currency.Name.ToLowerInvariant()}.";
            }

            if (maximum is decimal maxValue)
            {
                text += $" Buys items up to {CampaignRunner.Fact(maxValue)} {currency.Name.ToLowerInvariant()}.";
            }
        }
        else if (session?.Cash is decimal sessionCash)
        {
            Definition? firstCurr = Rules.Currencies.Values.FirstOrDefault();
            string currSuffix = firstCurr is not null ? $" {firstCurr.Name.ToLowerInvariant()}" : "";
            text += $" Buying cash: {CampaignRunner.Fact(sessionCash)}{currSuffix}.";
        }

        bool canIdentify = shop.Json.TryGetProperty("identify_fraction", out _);
        bool canUncurse = shop.Json.TryGetProperty("uncurse_fraction", out _);
        bool canRepair = shop.Json.TryGetProperty("repair_fraction", out _);
        bool canSteal = shop.Json.TryGetProperty("theft", out _);
        return new ShopFact(
            text,
            balances,
            Stock(shop),
            Carried().Select(entry => entry.Offer).ToList(),
            maximum,
            buyingCurrency,
            canIdentify,
            canUncurse,
            canRepair,
            canSteal,
            MerchantCash: effectiveCash,
            Markup: session?.Markup,
            SellRate: session?.SellRate);
    }

    private List<ShopOffer> Stock(Definition shop)
    {
        return StockEntries(shop).Select(entry => entry.Offer).ToList();
    }

    internal static string OfferHandleOf(Definition shop, int authoredIndex) =>
        $"shop:{shop.QualifiedId}:{authoredIndex}";

    internal static bool TryParseOfferHandle(string? handle, out string shopId, out int authoredIndex)
    {
        shopId = "";
        authoredIndex = -1;
        if (string.IsNullOrWhiteSpace(handle))
        {
            return false;
        }

        string trimmed = handle.Trim();
        if (!trimmed.StartsWith("shop:", StringComparison.Ordinal))
        {
            return false;
        }

        string rest = trimmed[5..];
        int lastColon = rest.LastIndexOf(':');
        if (lastColon <= 0 || lastColon == rest.Length - 1)
        {
            return false;
        }

        if (!int.TryParse(rest[(lastColon + 1)..], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int idx)
            || idx < 0)
        {
            return false;
        }

        shopId = rest[..lastColon];
        authoredIndex = idx;
        return true;
    }

    private List<(ShopOffer Offer, int AuthoredIndex, Definition? StockVariable, ShopStockRow? DynamicRow)> StockEntries(Definition shop)
    {
        ShopSession? session = CurrentSession;
        List<(ShopOffer Offer, int AuthoredIndex, Definition? StockVariable, ShopStockRow? DynamicRow)> offered = [];
        if (session is not null && session.HasDynamicStock)
        {
            for (int index = 0; index < session.DynamicStock.Count; index++)
            {
                ShopStockRow row = session.DynamicStock[index];
                ShopOffer offer = BuildDynamicOffer(shop, session, row, offered.Count + 1);
                offered.Add((offer, -1, null, row));
            }

            return offered;
        }

        JsonElement items = shop.Json.GetProperty("items");
        for (int index = 0; index < items.GetArrayLength(); index++)
        {
            if (TryBuildStockEntry(shop, session, index, offered.Count + 1, out ShopOffer? offer, out Definition? stockVariable, out _))
            {
                offered.Add((offer!, index, stockVariable, null));
            }
        }

        return offered;
    }

    private ShopOffer BuildDynamicOffer(Definition shop, ShopSession session, ShopStockRow row, int displayNumber)
    {
        decimal markup = session.Markup ?? 1m;
        decimal baseUnit = checked(ItemCost(row.Item) * row.Count);
        decimal price = row.ExplicitPrice is decimal explicitPrice
            ? explicitPrice
            : ApplyPriceMultiplier(shop, "buy", row.Item, RoundCurrency(checked(baseUnit * markup)), row.Currency);
        Dictionary<string, Value>? stateCopy = row.State.Count > 0
            ? new Dictionary<string, Value>(row.State, StringComparer.Ordinal)
            : null;
        return new ShopOffer(
            displayNumber,
            row.Item,
            price,
            row.Currency,
            Remaining: row.Remaining,
            DisplayName: row.DisplayName,
            Identified: row.Identified,
            Cursed: row.Cursed,
            Charges: row.Charges,
            OfferKey: row.OfferKey,
            Owner: row.Owner,
            State: stateCopy,
            Count: row.Count);
    }

    private static decimal RoundCurrency(decimal value) =>
        value == decimal.Truncate(value)
            ? decimal.Truncate(value)
            : Math.Round(value, 2, MidpointRounding.AwayFromZero);

    private bool TryBuildStockEntry(
        Definition shop,
        ShopSession? session,
        int index,
        int displayNumber,
        out ShopOffer? offer,
        out Definition? stockVariable,
        out Definition item)
    {
        offer = null;
        stockVariable = null;
        JsonElement items = shop.Json.GetProperty("items");
        item = Rules.Reference(shop, $"$.items[{index}].item");
        string stockPath = $"$.items[{index}].stock";
        stockVariable = Rules.References.GetValueOrDefault((shop, stockPath));
        decimal? remaining = StockRemaining(shop, stockPath, stockVariable);
        if (items[index].TryGetProperty("when", out _) && !runner.Evaluate(shop, $"$.items[{index}].when", null).Boolean)
        {
            return false;
        }

        Definition currency = Rules.Reference(item, "$.currency");
        decimal basePrice = session?.Markup is decimal markup
            ? RoundCurrency(checked(ItemCost(item) * markup))
            : ItemCost(item);
        decimal price = ApplyPriceMultiplier(shop, "buy", item, basePrice, currency);
        offer = new ShopOffer(
            displayNumber,
            item,
            price,
            currency,
            Remaining: remaining,
            OfferKey: OfferHandleOf(shop, index));
        return true;
    }

    private decimal? StockRemaining(Definition shop, string path, Definition? variable)
    {
        if (variable is null)
        {
            return null;
        }

        Dictionary<string, Value> values = VariableValues(variable);
        if (!values.TryGetValue(variable.Id, out Value value)
            || value.Type != ExprType.Number
            || value.Number < 0
            || decimal.Truncate(value.Number) != value.Number
            )
        {
            throw new RuleFailure(new ModuleDiagnostic(
                "event.shop.stock",
                $"Stock variable '{variable.QualifiedId}' must be a nonnegative whole number.",
                shop.Module,
                shop.File,
                path));
        }

        return value.Number;
    }

    private void DecrementStock(Definition variable, decimal remaining)
    {
        VariableValues(variable)[variable.Id] = Value.Of(remaining - 1);
    }

    private decimal ItemCost(Definition item)
    {
        if (item.Json.GetProperty("cost").TryGetDecimal(out decimal cost))
        {
            return cost;
        }

        throw new RuleFailure(new ModuleDiagnostic(
            "event.shop.item-cost",
            $"Item '{item.QualifiedId}' has a cost outside the decimal currency range.",
            item.Module,
            item.File,
            "$.cost"));
    }

    private decimal ApplyPriceMultiplier(Definition shop, string action, Definition item, decimal basePrice, Definition currency)
    {
        decimal? mult = Rules.Domains.Ask(
            RustyTales.Sdk.RpgHooks.ShopPriceMultiplier,
            new CampaignContext(runner, null, []),
            new RustyTales.Sdk.ShopPriceMultiplierQuery(shop.QualifiedId, action, item.QualifiedId, basePrice, currency.QualifiedId))?.Multiplier;
        decimal hooked = mult is decimal factor ? checked(basePrice * Math.Max(0m, factor)) : basePrice;
        decimal scaled = ModifiersDomain.Apply(State.Domains, ModifiersDomain.Price, hooked, action, item.QualifiedId, shop.QualifiedId);
        if (mult is null && scaled == basePrice)
        {
            return basePrice;
        }

        return scaled == decimal.Truncate(scaled)
            ? decimal.Truncate(scaled)
            : Math.Round(scaled, 2, MidpointRounding.AwayFromZero);
    }

    private List<(ShopOffer Offer, Held Held)> Carried()
    {
        Definition shop = Opened.Open!;
        ShopSession? session = CurrentSession;
        Definition economy = Rules.Economy!;
        Definition priceOwner = economy;
        string pricePath = "$.sell_fraction";
        decimal fraction = economy.Json.GetProperty("sell_fraction").GetDecimal();
        Definition? buyingCurrency = null;
        Definition? buyingBalance = null;
        decimal? maximum = null;
        if (shop.Json.TryGetProperty("buying", out _))
        {
            (fraction, buyingCurrency, buyingBalance, maximum) = BuyingPolicy(shop);
            JsonElement buying = shop.Json.GetProperty("buying");
            if (buying.TryGetProperty("fraction", out _))
            {
                priceOwner = shop;
                pricePath = "$.buying.fraction";
            }
        }

        if (session?.SellRate is decimal sessionSellRate)
        {
            fraction = sessionSellRate;
        }

        string repairKey = RepairStateKey(shop);
        List<(ShopOffer, Held)> carried = [];
        foreach (Held held in runner.Items.Holdings())
        {
            Definition item = held.Item;
            ItemCopy copy = held.Copy;
            decimal basePrice = CampaignRunner.Located(priceOwner, pricePath, () => checked(ItemCost(item) * copy.Count * fraction));
            Definition currency = Rules.Reference(item, "$.currency");
            decimal price = ApplyPriceMultiplier(shop, "sell", item, basePrice, currency);
            int? displayCell = held.Place is { Kind: Conditions.EntityPlaceKind.PackItem } p
                ? (p.ContainerPath.Count == 0 ? p.Index + 1 : p.ContainerPath[^1] + 1)
                : (held.Place is { ContainerPath.Count: > 0 } nested ? nested.ContainerPath[^1] + 1 : null);
            string? displaySlot = held.DisplaySlot;
            int? displaySlotPos = held.DisplaySlotPosition;
            ShopOffer offer = new(
                carried.Count + 1,
                item,
                price,
                currency,
                held.Holder,
                DisplayName: copy.Identified ? null : copy.DisplayName,
                Identified: copy.Identified,
                Cursed: held.IsEquipped ? copy.Cursed : (copy.Identified && copy.Cursed),
                Charges: copy.Identified ? copy.Charges : null,
                NeedsRepair: TryRepairTarget(copy, repairKey, out _),
                Place: held.Place?.Key,
                Cell: displayCell,
                Slot: displaySlot,
                SlotPosition: displaySlotPos,
                Owner: copy.Owner,
                State: new Dictionary<string, Value>(copy.State, StringComparer.Ordinal),
                Count: copy.Count);
            string? refusal = SellRefusal(offer, held, buyingCurrency, buyingBalance, maximum, session?.Cash);
            carried.Add((offer with { Sellable = refusal is null, RefusalReason = refusal }, held));
        }

        return carried;
    }

    internal void Buy(int number, List<PlayFact> facts, int quantity = 1, string? memberToken = null, DiceRoller? dice = null)
    {
        if (Opened.Open is not Definition shop)
        {
            facts.Add(new RefusedFact("there is no shop open."));
            return;
        }

        ShopSession session = CurrentOrEmptySession(shop);
        List<(ShopOffer Offer, int AuthoredIndex, Definition? StockVariable, ShopStockRow? DynamicRow)> stock = StockEntries(shop);
        if (number < 1 || number > stock.Count)
        {
            facts.Add(new RefusedFact($"{number} is not stock offered by this shop; use status to see buy numbers."));
            return;
        }

        Character? actingMember = ResolveMember(memberToken);
        if (!string.IsNullOrWhiteSpace(memberToken) && actingMember is null)
        {
            facts.Add(new RefusedFact($"'{memberToken}' is not a party member."));
            return;
        }

        string requestedPayer = actingMember is not null ? "member" : "party";
        var selected = stock[number - 1];
        if (selected.DynamicRow is ShopStockRow dynRow)
        {
            BuyDynamicOffer(shop, session, dynRow, number, facts, quantity, actingMember, requestedPayer, recipientOverride: null, dice);
            return;
        }

        BuyAuthoredOffer(shop, session, selected.AuthoredIndex, number, facts, quantity, actingMember, requestedPayer, recipientOverride: null, dice);
    }

    internal void BuyOffer(
        string offerHandle,
        List<PlayFact> facts,
        int quantity = 1,
        string? memberToken = null,
        string? payerOverride = null,
        string? recipientOverride = null,
        DiceRoller? dice = null)
    {
        if (Opened.Open is not Definition shop)
        {
            facts.Add(new RefusedFact("there is no shop open."));
            return;
        }

        ShopSession session = CurrentOrEmptySession(shop);
        Character? actingMember = ResolveMember(memberToken);
        if (!string.IsNullOrWhiteSpace(memberToken) && actingMember is null)
        {
            facts.Add(new RefusedFact($"'{memberToken}' is not a party member."));
            return;
        }

        string requestedPayer = !string.IsNullOrWhiteSpace(payerOverride)
            ? payerOverride!
            : (actingMember is not null ? "member" : "party");

        if (session.HasDynamicStock)
        {
            int dynIdx = session.DynamicStock.FindIndex(r => string.Equals(r.OfferKey, offerHandle, StringComparison.Ordinal));
            if (dynIdx < 0)
            {
                facts.Add(new RefusedFact($"'{offerHandle}' is not an offer of the open shop."));
                return;
            }

            BuyDynamicOffer(shop, session, session.DynamicStock[dynIdx], dynIdx + 1, facts, quantity, actingMember, requestedPayer, recipientOverride, dice);
            return;
        }

        if (!TryParseOfferHandle(offerHandle, out string shopId, out int authoredIndex)
            || !string.Equals(shop.QualifiedId, shopId, StringComparison.Ordinal))
        {
            facts.Add(new RefusedFact($"'{offerHandle}' is not an offer of the open shop."));
            return;
        }

        JsonElement items = shop.Json.GetProperty("items");
        if (authoredIndex < 0 || authoredIndex >= items.GetArrayLength())
        {
            facts.Add(new RefusedFact($"'{offerHandle}' is not an offer of the open shop."));
            return;
        }

        BuyAuthoredOffer(shop, session, authoredIndex, authoredIndex + 1, facts, quantity, actingMember, requestedPayer, recipientOverride, dice);
    }

    private void BuyDynamicOffer(
        Definition shop,
        ShopSession session,
        ShopStockRow row,
        int displayNumber,
        List<PlayFact> facts,
        int quantity,
        Character? actingMember,
        string requestedPayer,
        string? recipientOverride,
        DiceRoller? dice)
    {
        if (row.Remaining is 0m)
        {
            facts.Add(new RefusedFact($"{row.Item.Name} is sold out."));
            return;
        }

        ShopOffer initialOffer = BuildDynamicOffer(shop, session, row, displayNumber);
        decimal baseUnitPrice = checked(ItemCost(row.Item) * row.Count);
        bool hooked = TryAskTransactionHook(
            shop, session, "buy", actingMember, requestedPayer,
            row.Item, "", row.OfferKey, quantity, row.Count,
            baseUnitPrice, initialOffer.Price, checked(initialOffer.Price * quantity),
            initialOffer.Currency, row.Remaining, "", dice, facts,
            out ShopTransactionDecision? decision, out bool aborted);
        if (aborted)
        {
            return;
        }

        if (hooked && decision is not null)
        {
            if (decision.Handled)
            {
                ApplyDecisionSessionUpdates(session, decision);
                if (!string.IsNullOrWhiteSpace(decision.Message))
                {
                    facts.Add(new TextFact(decision.Message!));
                }

                if (decision.CloseShop)
                {
                    Opened.Open = null;
                    ClearSession();
                }
                else if (Opened.Open is not null)
                {
                    facts.Add(Snapshot()!);
                }

                return;
            }

            if (decision.Allow == false)
            {
                ApplyDecisionSessionUpdates(session, decision);
                facts.Add(new RefusedFact(string.IsNullOrWhiteSpace(decision.Reason) ? "the merchant refuses the purchase." : decision.Reason!));
                if (decision.CloseShop)
                {
                    Opened.Open = null;
                    ClearSession();
                }

                return;
            }
        }

        string effectivePayerSpec = decision?.Payer ?? requestedPayer;
        IReadOnlyList<Character> payers = ResolvePayerPool(effectivePayerSpec, actingMember, out string payerLabel);
        bool individualPayer = !string.Equals(effectivePayerSpec, "party", StringComparison.OrdinalIgnoreCase);
        Character? recipient = ResolveRecipient(decision?.Recipient ?? recipientOverride, actingMember ?? (payers.Count == 1 ? payers[0] : null), individualPayer);

        Definition currency = !string.IsNullOrWhiteSpace(decision?.Currency) && ResolveCurrency(decision.Currency!) is Definition curOverride
            ? curOverride
            : initialOffer.Currency;

        int bought = 0;
        if (RequiresFullOrderFulfillment(decision))
        {
            decimal unitPrice = decision!.UnitPrice ?? initialOffer.Price;
            decimal orderTotal = decision.TotalPrice ?? checked(unitPrice * quantity);
            if (row.Remaining is decimal avail && avail < quantity)
            {
                facts.Add(new RefusedFact(avail == 0m
                    ? $"{row.Item.Name} is sold out."
                    : $"only {CampaignRunner.Fact(avail)} {row.Item.Name} left in stock."));
                return;
            }

            if (!runner.Packs.HasRoomForCount(State, row.Item, quantity, recipient))
            {
                facts.Add(new RefusedFact($"there is no room for {quantity} {row.Item.Name}: {runner.Equipment.RoomGuidance()}"));
                return;
            }

            if (!CanPayersAfford(shop, payers, payerLabel, row.Item.Name, currency, orderTotal, facts))
            {
                return;
            }

            CurrencyLedger.Pay(payers, currency.Id, orderTotal, Rules.CurrencyExchange);
            string? defaultOwner = shop.Json.TryGetProperty("owner", out _) ? "party" : null;
            for (int i = 0; i < quantity; i++)
            {
                ItemCopy purchased = row.BuildCopy(defaultOwner);
                runner.Packs.Stow(State, purchased, recipient);
                if (row.Remaining is decimal rem)
                {
                    row.Remaining = Math.Max(0m, rem - 1m);
                }

                bought++;
                decimal factPrice = decision.TotalPrice is decimal tp
                    ? (i == 0 ? tp : 0m)
                    : unitPrice;
                facts.Add(new TradeFact(true, row.DisplayName ?? row.Item.Name, currency, factPrice));
            }
        }
        else
        {
            for (int i = 0; i < quantity; i++)
            {
                ShopOffer currentOffer = BuildDynamicOffer(shop, session, row, displayNumber);
                decimal unitPrice = decision?.UnitPrice ?? currentOffer.Price;

                if (row.Remaining is 0m)
                {
                    facts.Add(new RefusedFact($"{row.Item.Name} is sold out."));
                    break;
                }

                if (!runner.Packs.HasRoomFor(State, row.Item, recipient))
                {
                    facts.Add(new RefusedFact($"there is no room for {row.Item.Name}: {runner.Equipment.RoomGuidance()}"));
                    break;
                }

                if (!CanPayersAfford(shop, payers, payerLabel, row.Item.Name, currency, unitPrice, facts))
                {
                    break;
                }

                CurrencyLedger.Pay(payers, currency.Id, unitPrice, Rules.CurrencyExchange);
                string? defaultOwner = shop.Json.TryGetProperty("owner", out _) ? "party" : null;
                ItemCopy purchased = row.BuildCopy(defaultOwner);
                runner.Packs.Stow(State, purchased, recipient);
                if (row.Remaining is decimal rem)
                {
                    row.Remaining = Math.Max(0m, rem - 1m);
                }

                bought++;
                facts.Add(new TradeFact(true, row.DisplayName ?? row.Item.Name, currency, unitPrice));
            }
        }

        if (bought > 0)
        {
            if (decision is not null)
            {
                ApplyDecisionSessionUpdates(session, decision);
            }

            if (!string.IsNullOrWhiteSpace(decision?.Message))
            {
                facts.Add(new TextFact(decision!.Message!));
            }

            if (decision?.CloseShop == true)
            {
                Opened.Open = null;
                ClearSession();
            }
            else if (Opened.Open is not null)
            {
                facts.Add(Snapshot()!);
            }
        }
    }

    private void BuyAuthoredOffer(
        Definition shop,
        ShopSession session,
        int authoredIndex,
        int displayNumber,
        List<PlayFact> facts,
        int quantity,
        Character? actingMember,
        string requestedPayer,
        string? recipientOverride,
        DiceRoller? dice)
    {
        if (!TryBuildStockEntry(shop, session, authoredIndex, displayNumber, out ShopOffer? previewOffer, out Definition? previewStockVar, out Definition previewItem))
        {
            decimal? remainingNow = StockRemaining(shop, $"$.items[{authoredIndex}].stock", previewStockVar);
            facts.Add(new RefusedFact(remainingNow is 0
                ? $"{previewItem.Name} is sold out."
                : $"{previewItem.Name} is no longer offered by this shop."));
            return;
        }

        if (previewOffer!.Remaining is 0)
        {
            facts.Add(new RefusedFact($"{previewOffer.Item.Name} is sold out."));
            return;
        }

        decimal baseUnitPrice = ItemCost(previewItem);
        bool hooked = TryAskTransactionHook(
            shop, session, "buy", actingMember, requestedPayer,
            previewItem, "", previewOffer!.OfferKey ?? OfferHandleOf(shop, authoredIndex), quantity, 1,
            baseUnitPrice, previewOffer.Price, checked(previewOffer.Price * quantity),
            previewOffer.Currency, previewOffer.Remaining, "", dice, facts,
            out ShopTransactionDecision? decision, out bool aborted);
        if (aborted)
        {
            return;
        }

        if (hooked && decision is not null)
        {
            if (decision.Handled)
            {
                ApplyDecisionSessionUpdates(session, decision);
                if (!string.IsNullOrWhiteSpace(decision.Message))
                {
                    facts.Add(new TextFact(decision.Message!));
                }

                if (decision.CloseShop)
                {
                    Opened.Open = null;
                    ClearSession();
                }
                else if (Opened.Open is not null)
                {
                    facts.Add(Snapshot()!);
                }

                return;
            }

            if (decision.Allow == false)
            {
                ApplyDecisionSessionUpdates(session, decision);
                facts.Add(new RefusedFact(string.IsNullOrWhiteSpace(decision.Reason) ? "the merchant refuses the purchase." : decision.Reason!));
                if (decision.CloseShop)
                {
                    Opened.Open = null;
                    ClearSession();
                }

                return;
            }
        }

        string effectivePayerSpec = decision?.Payer ?? requestedPayer;
        IReadOnlyList<Character> payers = ResolvePayerPool(effectivePayerSpec, actingMember, out string payerLabel);
        bool individualPayer = !string.Equals(effectivePayerSpec, "party", StringComparison.OrdinalIgnoreCase);
        Character? recipient = ResolveRecipient(decision?.Recipient ?? recipientOverride, actingMember ?? (payers.Count == 1 ? payers[0] : null), individualPayer);

        int bought = 0;
        if (RequiresFullOrderFulfillment(decision))
        {
            if (!TryBuildStockEntry(shop, session, authoredIndex, displayNumber, out ShopOffer? builtOffer, out Definition? stockVariable, out Definition item))
            {
                decimal? remainingNow = StockRemaining(shop, $"$.items[{authoredIndex}].stock", stockVariable);
                facts.Add(new RefusedFact(remainingNow is 0
                    ? $"{item.Name} is sold out."
                    : $"{item.Name} is no longer offered by this shop."));
                return;
            }

            ShopOffer offer = builtOffer!;
            Definition currency = !string.IsNullOrWhiteSpace(decision!.Currency) && ResolveCurrency(decision.Currency!) is Definition curOverride
                ? curOverride
                : offer.Currency;
            decimal unitPrice = decision.UnitPrice ?? offer.Price;
            decimal orderTotal = decision.TotalPrice ?? checked(unitPrice * quantity);

            if (offer.Remaining is decimal avail && avail < quantity)
            {
                facts.Add(new RefusedFact(avail == 0m
                    ? $"{offer.Item.Name} is sold out."
                    : $"only {CampaignRunner.Fact(avail)} {offer.Item.Name} left in stock."));
                return;
            }

            if (!runner.Packs.HasRoomForCount(State, offer.Item, quantity, recipient))
            {
                facts.Add(new RefusedFact($"there is no room for {quantity} {offer.Item.Name}: {runner.Equipment.RoomGuidance()}"));
                return;
            }

            if (!CanPayersAfford(shop, payers, payerLabel, offer.Item.Name, currency, orderTotal, facts))
            {
                return;
            }

            CurrencyLedger.Pay(payers, currency.Id, orderTotal, Rules.CurrencyExchange);
            for (int i = 0; i < quantity; i++)
            {
                ItemCopy purchased = shop.Json.TryGetProperty("owner", out _)
                    ? ItemCopy.Default(offer.Item).WithOwner("party")
                    : ItemCopy.Default(offer.Item);
                runner.Packs.Stow(State, purchased, recipient);
                bought++;
                decimal factPrice = decision.TotalPrice is decimal tp
                    ? (i == 0 ? tp : 0m)
                    : unitPrice;
                facts.Add(new TradeFact(true, offer.Item.Name, currency, factPrice));
            }

            if (stockVariable is Definition variable && offer.Remaining is decimal startRemaining)
            {
                VariableValues(variable)[variable.Id] = Value.Of(startRemaining - quantity);
            }
        }
        else
        {
            for (int i = 0; i < quantity; i++)
            {
                if (!TryBuildStockEntry(shop, session, authoredIndex, displayNumber, out ShopOffer? builtOffer, out Definition? stockVariable, out Definition item))
                {
                    decimal? remainingNow = StockRemaining(shop, $"$.items[{authoredIndex}].stock", stockVariable);
                    facts.Add(new RefusedFact(remainingNow is 0
                        ? $"{item.Name} is sold out."
                        : $"{item.Name} is no longer offered by this shop."));
                    break;
                }

                ShopOffer offer = builtOffer!;
                Definition currency = !string.IsNullOrWhiteSpace(decision?.Currency) && ResolveCurrency(decision.Currency!) is Definition curOverride
                    ? curOverride
                    : offer.Currency;
                decimal unitPrice = decision?.UnitPrice ?? offer.Price;

                if (offer.Remaining is 0)
                {
                    facts.Add(new RefusedFact($"{offer.Item.Name} is sold out."));
                    break;
                }

                if (!runner.Packs.HasRoomFor(State, offer.Item, recipient))
                {
                    facts.Add(new RefusedFact($"there is no room for {offer.Item.Name}: {runner.Equipment.RoomGuidance()}"));
                    break;
                }

                if (!CanPayersAfford(shop, payers, payerLabel, offer.Item.Name, currency, unitPrice, facts))
                {
                    break;
                }

                CurrencyLedger.Pay(payers, currency.Id, unitPrice, Rules.CurrencyExchange);
                ItemCopy purchased = shop.Json.TryGetProperty("owner", out _)
                    ? ItemCopy.Default(offer.Item).WithOwner("party")
                    : ItemCopy.Default(offer.Item);
                runner.Packs.Stow(State, purchased, recipient);
                if (stockVariable is Definition variable && offer.Remaining is decimal remaining)
                {
                    DecrementStock(variable, remaining);
                }

                bought++;
                facts.Add(new TradeFact(true, offer.Item.Name, currency, unitPrice));
            }
        }

        if (bought > 0)
        {
            if (decision is not null)
            {
                ApplyDecisionSessionUpdates(session, decision);
            }

            if (!string.IsNullOrWhiteSpace(decision?.Message))
            {
                facts.Add(new TextFact(decision!.Message!));
            }

            if (decision?.CloseShop == true)
            {
                Opened.Open = null;
                ClearSession();
            }
            else if (Opened.Open is not null)
            {
                facts.Add(Snapshot()!);
            }
        }
    }

    internal void Sell(int number, List<PlayFact> facts, string? memberToken = null, DiceRoller? dice = null)
    {
        if (Opened.Open is not Definition shop)
        {
            facts.Add(new RefusedFact("there is no shop open."));
            return;
        }

        List<(ShopOffer Offer, Held Held)> carried = Carried();
        if (number < 1 || number > carried.Count || State.Party.Count == 0)
        {
            facts.Add(new RefusedFact($"{number} is not a carried item; use status to see sell numbers."));
            return;
        }

        Character? actingMember = ResolveMember(memberToken);
        if (!string.IsNullOrWhiteSpace(memberToken) && actingMember is null)
        {
            facts.Add(new RefusedFact($"'{memberToken}' is not a party member."));
            return;
        }

        (ShopOffer offer, Held held) = carried[number - 1];
        SellResolved(shop, offer, held, facts, actingMember, payerOverride: actingMember is not null ? "member" : null, dice);
    }

    internal void SellPlace(string placeKey, List<PlayFact> facts, string? memberToken = null, string? payerOverride = null, DiceRoller? dice = null)
    {
        if (Opened.Open is not Definition shop)
        {
            facts.Add(new RefusedFact("there is no shop open."));
            return;
        }

        if (State.Party.Count == 0)
        {
            facts.Add(new RefusedFact("there is no carried item to sell."));
            return;
        }

        Character? actingMember = ResolveMember(memberToken);
        if (!string.IsNullOrWhiteSpace(memberToken) && actingMember is null)
        {
            facts.Add(new RefusedFact($"'{memberToken}' is not a party member."));
            return;
        }

        List<(ShopOffer Offer, Held Held)> carried = Carried();
        int idx = carried.FindIndex(entry => string.Equals(entry.Held.Place?.Key, placeKey, StringComparison.Ordinal));
        if (idx < 0)
        {
            facts.Add(new RefusedFact($"'{placeKey}' is not a carried item that can be sold here."));
            return;
        }

        (ShopOffer offer, Held held) = carried[idx];
        SellResolved(shop, offer, held, facts, actingMember, payerOverride ?? (actingMember is not null ? "member" : null), dice);
    }

    private void SellResolved(
        Definition shop,
        ShopOffer offer,
        Held held,
        List<PlayFact> facts,
        Character? actingMember,
        string? payerOverride,
        DiceRoller? dice)
    {
        ShopSession session = CurrentOrEmptySession(shop);
        Character? seller = actingMember ?? (!string.IsNullOrWhiteSpace(held.Holder) ? ResolveMember(held.Holder) : null);
        string requestedPayer = !string.IsNullOrWhiteSpace(payerOverride) ? payerOverride! : "party";

        decimal baseItemPrice = checked(ItemCost(held.Item) * held.Copy.Count);
        bool hooked = TryAskTransactionHook(
            shop, session, "sell", seller, requestedPayer,
            held.Item, held.Place?.Key ?? "", "", 1, held.Copy.Count,
            baseItemPrice, offer.Price, offer.Price,
            offer.Currency, null, "", dice, facts,
            out ShopTransactionDecision? decision, out bool aborted);
        if (aborted)
        {
            return;
        }

        if (hooked && decision is not null)
        {
            if (decision.Handled)
            {
                ApplyDecisionSessionUpdates(session, decision);
                if (!string.IsNullOrWhiteSpace(decision.Message))
                {
                    facts.Add(new TextFact(decision.Message!));
                }

                if (decision.CloseShop)
                {
                    Opened.Open = null;
                    ClearSession();
                }
                else if (Opened.Open is not null)
                {
                    facts.Add(Snapshot()!);
                }

                return;
            }

            if (decision.Allow == false)
            {
                ApplyDecisionSessionUpdates(session, decision);
                facts.Add(new RefusedFact(string.IsNullOrWhiteSpace(decision.Reason) ? "this shop refuses to buy that item." : decision.Reason!));
                if (decision.CloseShop)
                {
                    Opened.Open = null;
                    ClearSession();
                }

                return;
            }
        }

        decimal finalPrice = decision?.TotalPrice ?? decision?.UnitPrice ?? offer.Price;
        Definition finalCurrency = !string.IsNullOrWhiteSpace(decision?.Currency) && ResolveCurrency(decision.Currency!) is Definition curOverride
            ? curOverride
            : offer.Currency;

        Definition? buyingCurrency = null;
        Definition? buyingBalance = null;
        decimal? maximum = null;
        if (shop.Json.TryGetProperty("buying", out _))
        {
            (decimal _, buyingCurrency, buyingBalance, maximum) = BuyingPolicy(shop);
        }

        if (SellEligibilityRefusal(held, offer.Item, finalCurrency, buyingCurrency, maximum) is string eligibilityRefusal)
        {
            facts.Add(new RefusedFact(eligibilityRefusal));
            return;
        }

        if (SellCashRefusal(offer.Item, finalCurrency, finalPrice, buyingCurrency, buyingBalance, session.Cash) is string cashRefusal)
        {
            facts.Add(new RefusedFact(cashRefusal));
            return;
        }

        string effectiveRecipientSpec = decision?.Payer ?? decision?.Recipient ?? requestedPayer;
        IReadOnlyList<Character> creditTargets = ResolvePayerPool(effectiveRecipientSpec, seller, out _);

        void CreditSeller()
        {
            if (creditTargets.Count == 1)
            {
                CurrencyLedger.CreditSplit(creditTargets, finalCurrency.Id, finalPrice);
            }
            else
            {
                CurrencyLedger.CreditSplit(State.Party, finalCurrency.Id, finalPrice);
            }
        }

        if (session.Cash is decimal sCash)
        {
            CampaignRunner.Located(shop, "$", () =>
            {
                CreditSeller();
                session.Cash = checked(sCash - finalPrice);
                return true;
            });
        }
        else if (shop.Json.TryGetProperty("buying", out _))
        {
            if (buyingBalance is Definition merchantBalance)
            {
                decimal cash = BuyingCash(merchantBalance);
                // Credit the named currency before changing the merchant balance or removing the item, so an overflow can't lose it.
                string buyingPath = shop.Json.GetProperty("buying").TryGetProperty("fraction", out _)
                    ? "$.buying.fraction"
                    : "$.buying";
                CampaignRunner.Located(shop, buyingPath, () =>
                {
                    CreditSeller();
                    SetBuyingCash(merchantBalance, checked(cash - finalPrice));
                    return true;
                });
            }
            else
            {
                // Credit the named currency before removing the item, so an overflow can't lose it.
                CampaignRunner.Located(shop, "$.buying", () =>
                {
                    CreditSeller();
                    return true;
                });
            }
        }
        else
        {
            // Credit the named currency before removing the item, so an overflow can't lose it.
            CampaignRunner.Located(Rules.Economy!, "$.sell_fraction", () =>
            {
                CreditSeller();
                return true;
            });
        }

        held.Take();
        if (decision is not null)
        {
            ApplyDecisionSessionUpdates(session, decision);
        }

        facts.Add(new TradeFact(false, offer.DisplayName ?? offer.Item.Name, finalCurrency, finalPrice));
        if (!string.IsNullOrWhiteSpace(decision?.Message))
        {
            facts.Add(new TextFact(decision!.Message!));
        }

        if (decision?.CloseShop == true)
        {
            Opened.Open = null;
            ClearSession();
        }
        else if (Opened.Open is not null)
        {
            facts.Add(Snapshot()!);
        }
    }

    internal void ShopIdentify(int number, DiceRoller dice, List<PlayFact> facts)
    {
        if (Opened.Open is not Definition shop)
        {
            facts.Add(new RefusedFact("there is no shop open."));
            return;
        }

        if (!shop.Json.TryGetProperty("identify_fraction", out JsonElement fractionValue))
        {
            facts.Add(new RefusedFact("this shop does not identify items."));
            return;
        }

        List<(ShopOffer Offer, Held Held)> carried = Carried();
        if (number < 1 || number > carried.Count || State.Party.Count == 0)
        {
            facts.Add(new RefusedFact($"{number} is not a carried item; use status to see carried item numbers."));
            return;
        }

        Held held = carried[number - 1].Held;
        if (held.Copy.Identified)
        {
            facts.Add(new RefusedFact($"{held.Copy.DisplayName} is already identified."));
            return;
        }

        decimal price = CampaignRunner.Located(shop, "$.identify_fraction", () => checked(ItemCost(held.Item) * fractionValue.GetDecimal()));
        Sdk.ItemIdentifyAnswer? hookAnswer = Rules.Domains.Ask(
            Sdk.RpgHooks.ItemIdentify,
            runner.Context(dice, facts),
            new Sdk.ItemIdentifyQuery(
                "shop",
                State.Party[0].Name,
                State.Party[0].EffectiveId,
                held.Copy.Item.QualifiedId,
                held.Place?.Key ?? string.Empty,
                held.Copy.Identified,
                held.Copy.Cursed,
                held.Copy.Charges ?? -1,
                held.Copy.Count,
                held.Copy.Level ?? 0,
                price,
                held.Copy.State));
        if (hookAnswer?.Handled == true)
        {
            facts.Add(Snapshot()!);
            return;
        }

        Definition currency = Rules.Reference(held.Item, "$.currency");
        if (!runner.Temple.CanPay(shop, $"Identifying {held.Copy.DisplayName}", currency, price, facts))
        {
            return;
        }

        CurrencyLedger.Pay(State.Party, currency.Id, price, Rules.CurrencyExchange);
        held.Replace(held.Copy.WithIdentified(true));
        facts.Add(new ItemIdentifiedFact("The shop", held.Item, ItemProperties.UnknownName(held.Item)));
        facts.Add(Snapshot()!);
    }

    internal void ShopUncurse(int number, List<PlayFact> facts)
    {
        if (Opened.Open is not Definition shop)
        {
            facts.Add(new RefusedFact("there is no shop open."));
            return;
        }

        if (!shop.Json.TryGetProperty("uncurse_fraction", out JsonElement fractionValue))
        {
            facts.Add(new RefusedFact("this shop does not uncurse items."));
            return;
        }

        List<(ShopOffer Offer, Held Held)> carried = Carried();
        if (number < 1 || number > carried.Count || State.Party.Count == 0)
        {
            facts.Add(new RefusedFact($"{number} is not a carried item; use status to see carried item numbers."));
            return;
        }

        Held held = carried[number - 1].Held;
        if (!held.Copy.Cursed)
        {
            facts.Add(new RefusedFact($"{held.Copy.DisplayName} is not cursed."));
            return;
        }

        decimal price = CampaignRunner.Located(shop, "$.uncurse_fraction", () => checked(ItemCost(held.Item) * fractionValue.GetDecimal()));
        Definition currency = Rules.Reference(held.Item, "$.currency");
        if (!runner.Temple.CanPay(shop, $"Uncursing {held.Copy.DisplayName}", currency, price, facts))
        {
            return;
        }

        CurrencyLedger.Pay(State.Party, currency.Id, price, Rules.CurrencyExchange);
        held.Replace(held.Copy.WithCursed(false));
        facts.Add(new ItemUncursedFact(held.Holder ?? "The party", held.Item));
        facts.Add(Snapshot()!);
    }

    internal void ShopRepair(int number, List<PlayFact> facts)
    {
        if (Opened.Open is not Definition shop)
        {
            facts.Add(new RefusedFact("there is no shop open."));
            return;
        }

        if (!shop.Json.TryGetProperty("repair_fraction", out JsonElement fractionValue))
        {
            facts.Add(new RefusedFact("this shop does not repair items."));
            return;
        }

        List<(ShopOffer Offer, Held Held)> carried = Carried();
        if (number < 1 || number > carried.Count || State.Party.Count == 0)
        {
            facts.Add(new RefusedFact($"{number} is not a carried item; use status to see carried item numbers."));
            return;
        }

        Held held = carried[number - 1].Held;
        string repairKey = RepairStateKey(shop);
        if (!TryRepairTarget(held.Copy, repairKey, out Value repairedValue))
        {
            facts.Add(new RefusedFact($"{held.Copy.DisplayName} does not need repair."));
            return;
        }

        decimal price = CampaignRunner.Located(shop, "$.repair_fraction", () => checked(ItemCost(held.Item) * fractionValue.GetDecimal()));
        Definition currency = Rules.Reference(held.Item, "$.currency");
        if (!runner.Temple.CanPay(shop, $"Repairing {held.Copy.DisplayName}", currency, price, facts))
        {
            return;
        }

        CurrencyLedger.Pay(State.Party, currency.Id, price, Rules.CurrencyExchange);
        held.Replace(held.Copy.With(repairKey, repairedValue));
        facts.Add(new ItemRepairedFact(held.Holder ?? "The party", held.Item, price, currency));
        facts.Add(Snapshot()!);
    }

    internal void Steal(int number, int member, DiceRoller dice, List<PlayFact> facts)
    {
        if (Opened.Open is not Definition shop)
        {
            facts.Add(new RefusedFact("there is no shop open."));
            return;
        }

        ShopSession session = CurrentOrEmptySession(shop);
        List<(ShopOffer Offer, int AuthoredIndex, Definition? StockVariable, ShopStockRow? DynamicRow)> stock = StockEntries(shop);
        if (number < 1 || number > stock.Count)
        {
            facts.Add(new RefusedFact($"{number} is not stock offered by this shop; use status to see stock numbers."));
            return;
        }

        var selected = stock[number - 1];
        StealResolved(shop, session, selected.Offer, selected.StockVariable, selected.DynamicRow, member, dice, facts);
    }

    internal void StealOffer(string offerHandle, int member, DiceRoller dice, List<PlayFact> facts)
    {
        if (Opened.Open is not Definition shop)
        {
            facts.Add(new RefusedFact("there is no shop open."));
            return;
        }

        ShopSession session = CurrentOrEmptySession(shop);
        List<(ShopOffer Offer, int AuthoredIndex, Definition? StockVariable, ShopStockRow? DynamicRow)> stock = StockEntries(shop);
        int idx = stock.FindIndex(entry => string.Equals(entry.Offer.OfferKey, offerHandle, StringComparison.Ordinal));
        if (idx < 0)
        {
            facts.Add(new RefusedFact($"'{offerHandle}' is not stock offered by this shop."));
            return;
        }

        var selected = stock[idx];
        StealResolved(shop, session, selected.Offer, selected.StockVariable, selected.DynamicRow, member, dice, facts);
    }

    private void StealResolved(
        Definition shop,
        ShopSession session,
        ShopOffer offer,
        Definition? stockVariable,
        ShopStockRow? dynamicRow,
        int member,
        DiceRoller dice,
        List<PlayFact> facts)
    {
        if (member < 1 || member > State.Party.Count)
        {
            facts.Add(new RefusedFact($"choose a party member from 1 to {State.Party.Count}: steal <n> [member]."));
            return;
        }

        Character actor = State.Party[member - 1];
        bool hasAuthoredTheft = shop.Json.TryGetProperty("theft", out JsonElement theft);

        // Check stock and party-wide pack room before invoking any pilfer transaction hook,
        // so two-phase pilfer hooks never roll or mutate state on a sold-out row or full party.
        if (offer.Remaining is 0)
        {
            facts.Add(new RefusedFact($"{offer.Item.Name} is out of stock."));
            return;
        }

        if (!runner.Packs.HasRoomFor(State, offer.Item, recipient: null))
        {
            facts.Add(new RefusedFact($"there is no room for {offer.Item.Name}: {runner.Equipment.RoomGuidance()}"));
            return;
        }

        decimal baseUnitPrice = checked(ItemCost(offer.Item) * offer.Count);
        bool txHooked = TryAskTransactionHook(
            shop, session, "pilfer", actor, "member",
            offer.Item, "", offer.OfferKey ?? "", 1, offer.Count,
            baseUnitPrice, offer.Price, offer.Price,
            offer.Currency, offer.Remaining, "", dice, facts,
            out ShopTransactionDecision? txDecision, out bool txAborted);
        if (txAborted)
        {
            return;
        }

        if (txHooked && txDecision is not null)
        {
            if (txDecision.Handled)
            {
                ApplyDecisionSessionUpdates(session, txDecision);
                if (!string.IsNullOrWhiteSpace(txDecision.Message))
                {
                    facts.Add(new TextFact(txDecision.Message!));
                }

                if (txDecision.CloseShop)
                {
                    Opened.Open = null;
                    ClearSession();
                }
                else if (Opened.Open is not null)
                {
                    facts.Add(Snapshot()!);
                }

                return;
            }

            if (txDecision.Allow == false)
            {
                ApplyDecisionSessionUpdates(session, txDecision);
                facts.Add(new RefusedFact(string.IsNullOrWhiteSpace(txDecision.Reason) ? $"{actor.Name} cannot attempt to steal from this shop." : txDecision.Reason!));
                if (txDecision.CloseShop)
                {
                    Opened.Open = null;
                    ClearSession();
                }

                return;
            }
        }

        if (!hasAuthoredTheft && txDecision?.Succeeded is null)
        {
            facts.Add(new RefusedFact("this shop cannot be stolen from."));
            return;
        }

        // Preserve party-wide pack placement for the default authored path (no explicit recipient);
        // enforce strict recipient capacity only when a ruleset explicitly selects a destination.
        Character? recipient = ResolveRecipient(txDecision?.Recipient, actor, individualPayer: false);
        if (recipient is not null && !runner.Packs.HasRoomFor(State, offer.Item, recipient))
        {
            facts.Add(new RefusedFact($"there is no room for {offer.Item.Name}: {runner.Equipment.RoomGuidance()}"));
            return;
        }

        if (hasAuthoredTheft && theft.TryGetProperty("when", out _))
        {
            Evaluator guardEval = new(Rules, dice);
            Scope guardScope = runner.Operations.Scope(actor.ToCreature());
            bool allowed = CampaignRunner.Located(shop, "$.theft.when", () => guardEval.Evaluate(Rules.Expression(shop, "$.theft.when"), guardScope).Boolean);
            if (!allowed)
            {
                facts.Add(new RefusedFact($"{actor.Name} cannot attempt to steal from this shop."));
                return;
            }
        }

        CampaignContext context = new(runner, dice, facts);
        bool succeeded;
        int before = dice.Rolls.Count;
        if (txDecision?.Succeeded is bool txDecided)
        {
            succeeded = txDecided;
            before = dice.Rolls.Count;
        }
        else
        {
            bool claimed = Rules.Domains.TryAsk(
                RustyTales.Sdk.RpgHooks.ShopTheft,
                context,
                new RustyTales.Sdk.ShopTheftQuery(shop.QualifiedId, actor.Name, offer.Item.QualifiedId, offer.Price),
                out RustyTales.Sdk.ShopTheftAnswer? hookAnswer);

            before = dice.Rolls.Count;
            if (claimed)
            {
                if (hookAnswer?.Succeeded is not bool decided)
                {
                    // An accepted two-phase shop.theft hook failed (ScriptFailedFact already emitted);
                    // abort without falling back to the shop's declared theft.check on a mutated dice stream.
                    return;
                }

                succeeded = decided;
            }
            else if (hasAuthoredTheft && Rules.References.TryGetValue((shop, "$.theft.check"), out Definition? check))
            {
                Evaluator evaluator = new(Rules, dice);
                CheckResult result = CampaignRunner.Located(shop, "$.theft.check", () => evaluator.Check(check, actor.ToCreature(), null));
                succeeded = result.Success;
            }
            else
            {
                succeeded = false;
            }
        }

        if (txDecision is not null)
        {
            ApplyDecisionSessionUpdates(session, txDecision);
        }

        if (succeeded)
        {
            string? shopOwner = shop.Json.TryGetProperty("owner", out JsonElement ownerEl) && ownerEl.ValueKind == JsonValueKind.String
                ? ownerEl.GetString()
                : null;
            ItemCopy stolen = dynamicRow is not null
                ? dynamicRow.BuildCopy(shopOwner)
                : (string.IsNullOrWhiteSpace(shopOwner)
                    ? ItemCopy.Default(offer.Item)
                    : ItemCopy.Default(offer.Item).WithOwner(shopOwner));
            runner.Packs.Stow(State, stolen, recipient);
            if (dynamicRow is not null && dynamicRow.Remaining is decimal dynRem)
            {
                dynamicRow.Remaining = Math.Max(0m, dynRem - 1m);
            }
            else if (stockVariable is Definition variable && offer.Remaining is decimal remaining)
            {
                DecrementStock(variable, remaining);
            }

            string summary = !string.IsNullOrWhiteSpace(txDecision?.Message)
                ? txDecision!.Message!
                : $"{actor.Name} steals {offer.DisplayName ?? offer.Item.Name} without being noticed.";
            facts.Add(new ShopTheftFact(true, actor.Name, offer.Item, summary)
            {
                Rolls = dice.Rolls.Skip(before).ToList(),
            });
            context.Raise(
                RustyTales.Sdk.RpgHooks.ShopTheftResolved,
                new RustyTales.Sdk.ShopTheftResolvedRaised(shop.QualifiedId, actor.Name, offer.Item.QualifiedId, offer.Price, true));
            if (txDecision?.CloseShop == true)
            {
                Opened.Open = null;
                ClearSession();
            }
            else if (Opened.Open is not null)
            {
                facts.Add(Snapshot()!);
            }

            return;
        }

        string caughtSummary = !string.IsNullOrWhiteSpace(txDecision?.Message)
            ? txDecision!.Message!
            : $"{actor.Name} is caught trying to steal {offer.DisplayName ?? offer.Item.Name}!";
        facts.Add(new ShopTheftFact(false, actor.Name, offer.Item, caughtSummary)
        {
            Rolls = dice.Rolls.Skip(before).ToList(),
        });
        context.Raise(
            RustyTales.Sdk.RpgHooks.ShopTheftResolved,
            new RustyTales.Sdk.ShopTheftResolvedRaised(shop.QualifiedId, actor.Name, offer.Item.QualifiedId, offer.Price, false));
        bool closeOnCaught = txDecision?.CloseShop == true
            || (hasAuthoredTheft && (!theft.TryGetProperty("close_on_caught", out JsonElement closeEl) || closeEl.GetBoolean()));
        if (closeOnCaught)
        {
            Opened.Open = null;
            ClearSession();
        }

        if (hasAuthoredTheft && Rules.References.TryGetValue((shop, "$.theft.on_caught"), out Definition? caughtEvent))
        {
            runner.Chain.Run(caughtEvent, dice, facts);
        }
        else if (!closeOnCaught && Opened.Open is not null)
        {
            facts.Add(Snapshot()!);
        }
    }

    private static bool RequiresFullOrderFulfillment(ShopTransactionDecision? decision) =>
        decision is not null
        && (decision.TotalPrice is not null
            || decision.HasMerchantCash
            || decision.HasMarkup
            || decision.HasSellRate
            || decision.HasGreeting
            || decision.DataUpdates is not null);

    private static string RepairStateKey(Definition shop) =>
        shop.Json.TryGetProperty("repair_state", out JsonElement keyEl) && !string.IsNullOrWhiteSpace(keyEl.GetString())
            ? keyEl.GetString()!
            : "broken";

    private static bool TryRepairTarget(ItemCopy copy, string repairKey, out Value repairedValue)
    {
        repairedValue = default;
        if (!copy.State.TryGetValue(repairKey, out Value current))
        {
            return false;
        }

        if (current.Type == ExprType.Boolean)
        {
            if (!current.Boolean)
            {
                return false;
            }

            repairedValue = Value.Of(false);
            return true;
        }

        if (current.Type == ExprType.Number
            && ItemStates.StartOf(copy.Item).TryGetValue(repairKey, out Value start)
            && start.Type == ExprType.Number
            && current.Number < start.Number)
        {
            repairedValue = start;
            return true;
        }

        return false;
    }

    private string? SellRefusal(ShopOffer offer, Held held, Definition? buyingCurrency, Definition? balance, decimal? maximum, decimal? sessionCash = null) =>
        SellEligibilityRefusal(held, offer.Item, offer.Currency, buyingCurrency, maximum)
        ?? SellCashRefusal(offer.Item, offer.Currency, offer.Price, buyingCurrency, balance, sessionCash);

    private string? SellEligibilityRefusal(Held held, Definition item, Definition currency, Definition? buyingCurrency, decimal? maximum)
    {
        if (held.IsEquipped && held.Copy.Cursed)
        {
            return $"{held.Copy.DisplayName} is cursed and cannot be removed.";
        }

        if (ItemCost(held.Item) <= 0)
        {
            return $"{held.Copy.DisplayName} cannot be sold.";
        }

        if (buyingCurrency is null)
        {
            return null;
        }

        if (currency.Id != buyingCurrency.Id)
        {
            return $"this shop buys only {buyingCurrency.Name.ToLowerInvariant()}; {item.Name} is priced in {currency.Name.ToLowerInvariant()}.";
        }

        if (maximum is decimal maxValue && ItemCost(item) > maxValue)
        {
            return $"this shop buys items costing at most {CampaignRunner.Fact(maxValue)} {buyingCurrency.Name.ToLowerInvariant()}; {item.Name} costs {CampaignRunner.Fact(ItemCost(item))}.";
        }

        return null;
    }

    private string? SellCashRefusal(Definition item, Definition currency, decimal price, Definition? buyingCurrency, Definition? balance, decimal? sessionCash)
    {
        if (sessionCash is decimal sCash && sCash < price)
        {
            return $"this shop has {CampaignRunner.Fact(sCash)} {currency.Name.ToLowerInvariant()} left; it cannot buy {item.Name} for {CampaignRunner.Fact(price)}.";
        }

        if (sessionCash is null && buyingCurrency is not null && balance is Definition merchantBalance)
        {
            decimal cash = BuyingCash(merchantBalance);
            if (cash < price)
            {
                return $"this shop has {CampaignRunner.Fact(cash)} {buyingCurrency.Name.ToLowerInvariant()} left; it cannot buy {item.Name} for {CampaignRunner.Fact(price)}.";
            }
        }

        return null;
    }

    private (decimal Fraction, Definition Currency, Definition? Balance, decimal? MaximumValue) BuyingPolicy(Definition shop)
    {
        JsonElement buying = shop.Json.GetProperty("buying");
        decimal fraction = Rules.Economy!.Json.GetProperty("sell_fraction").GetDecimal();
        if (buying.TryGetProperty("fraction", out JsonElement fractionValue))
        {
            if (!fractionValue.TryGetDecimal(out fraction))
            {
                throw new RuleFailure(new ModuleDiagnostic(
                    "event.shop.buying-fraction",
                    "A shop buying fraction must fit the decimal currency range.",
                    shop.Module,
                    shop.File,
                    "$.buying.fraction"));
            }
        }

        decimal? maximum = null;
        if (buying.TryGetProperty("max_value", out JsonElement maximumValue))
        {
            if (!maximumValue.TryGetDecimal(out decimal max))
            {
                throw new RuleFailure(new ModuleDiagnostic(
                    "event.shop.buying-max-value",
                    "A shop maximum item value must fit the decimal currency range.",
                    shop.Module,
                    shop.File,
                    "$.buying.max_value"));
            }

            maximum = max;
        }

        Definition? balance = Rules.References.GetValueOrDefault((shop, "$.buying.balance"));
        return (
            fraction,
            Rules.Reference(shop, "$.buying.currency"),
            balance,
            maximum);
    }

    private decimal BuyingCash(Definition balance)
    {
        return VariableValues(balance)[balance.Id].Number;
    }

    private void SetBuyingCash(Definition balance, decimal value)
    {
        VariableValues(balance)[balance.Id] = Value.Of(value);
    }

    private Dictionary<string, Value> VariableValues(Definition variable)
    {
        return variable.Json.TryGetProperty("scope", out JsonElement scope)
            && scope.GetString() == "area"
            ? State.ValuesFor(State.Area)
            : State.Variables;
    }

    internal void LeaveShop(DiceRoller dice, List<PlayFact> facts)
    {
        if (Opened.Open is not Definition shop)
        {
            facts.Add(new RefusedFact("there is no shop open."));
            return;
        }

        Opened.Open = null;
        ClearSession();
        facts.Add(new TextFact("The party leaves the shop."));
        if (runner.Chain.Next(shop, "$.next") is Definition next)
        {
            runner.Chain.Run(next, dice, facts);
        }
    }
}
