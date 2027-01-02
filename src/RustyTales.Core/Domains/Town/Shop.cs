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
    private OpenShop Opened => ShopDomain.StateOf(State.Domains);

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
            else if (CashFor(currency, balance, session) is decimal cash)
            {
                effectiveCash = cash;
                text += $" Buying cash: {CampaignRunner.Fact(cash)} {currency.Name.ToLowerInvariant()}.";
            }

            if (maximum is decimal maxValue)
            {
                text += $" Buys items up to {CampaignRunner.Fact(maxValue)} {currency.Name.ToLowerInvariant()}.";
            }
        }
        else if (Rules.Currencies.Values.FirstOrDefault() is var firstCurr && (session?.Cash ?? (firstCurr is null ? null : CashFor(firstCurr, null, session))) is decimal sessionCash)
        {
            effectiveCash = sessionCash;
            string currSuffix = firstCurr is not null ? $" {firstCurr.Name.ToLowerInvariant()}" : "";
            text += $" Buying cash: {CampaignRunner.Fact(sessionCash)}{currSuffix}.";
        }

        bool canIdentify = shop.Json.TryGetProperty("identify_cost", out _) || shop.Json.TryGetProperty("identify_fraction", out _);
        bool canUncurse = shop.Json.TryGetProperty("uncurse_cost", out _) || shop.Json.TryGetProperty("uncurse_fraction", out _);
        bool canRepair = shop.Json.TryGetProperty("repair_cost", out _) || shop.Json.TryGetProperty("repair_fraction", out _);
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

        foreach (ShopStockRow row in KeptRows(shop, session))
        {
            offered.Add((BuildDynamicOffer(shop, session!, row, offered.Count + 1), -1, null, row));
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

    /// <summary>A row for each different thing worth something in the shop's stock.</summary>
    private IEnumerable<ShopStockRow> KeptRows(Definition shop, ShopSession? session) =>
        Stock(session) is not Goods stock ? [] : stock.Items.Where(copy => ItemCost(copy) > 0).GroupBy(copy => copy).Select(same =>
        {
            ItemCopy copy = same.Key;
            ShopStockRow row = new()
            {
                OfferKey = $"shop:{shop.QualifiedId}:{Goods.HandleOf(copy)}",
                Item = copy.Item,
                Currency = Rules.Reference(copy.Item, "$.currency"),
                Count = copy.Count,
                Remaining = same.Count(),
                Charges = copy.Identified ? copy.Charges : null,
                Identified = copy.Identified,
                Cursed = copy.Identified && copy.Cursed,
                Owner = copy.Owner,
                DisplayName = copy.DisplayName,
                Kept = copy,
            };
            foreach ((string key, Value value) in copy.State)
            {
                row.State[key] = value;
            }

            return row;
        });

    private ShopOffer BuildDynamicOffer(Definition shop, ShopSession session, ShopStockRow row, int displayNumber)
    {
        decimal markup = session.Markup ?? 1m;
        decimal unitCost = row.Kept is ItemCopy kept ? ItemCost(kept) : ItemCost(row.Item);
        decimal baseUnit = checked(unitCost * row.Count);
        decimal price = row.ExplicitPrice is decimal explicitPrice
            ? explicitPrice
            : ApplyPriceMultiplier(shop, "buy", row.Item, RoundCurrency(checked(baseUnit * markup)), row.Currency, row.Count);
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

    private decimal ItemCost(ItemCopy copy) => copy.CustomCost ?? ItemCost(copy.Item);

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

    private decimal ApplyPriceMultiplier(Definition shop, string action, Definition item, decimal basePrice, Definition currency, int itemCount = 1)
    {
        decimal? mult = Rules.Domains.Ask(
            RustyTales.Sdk.RpgHooks.ShopPriceMultiplier,
            new CampaignContext(runner, null, []),
            new RustyTales.Sdk.ShopPriceMultiplierQuery(shop.QualifiedId, action, item.QualifiedId, basePrice, currency.QualifiedId, Math.Max(1, itemCount)))?.Multiplier;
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
            decimal unitCost = ItemCost(copy);
            decimal basePrice = CampaignRunner.Located(priceOwner, pricePath, () => checked(unitCost * copy.Count * fraction));
            Definition currency = Rules.Reference(item, "$.currency");
            decimal price = ApplyPriceMultiplier(shop, "sell", item, basePrice, currency, copy.Count);
            int? displayCell = held.Place is { Kind: Conditions.EntityPlaceKind.PackItem } p
                ? (p.ContainerPath.Count == 0 ? p.Index + 1 : p.ContainerPath[^1] + 1)
                : (held.Place is { ContainerPath.Count: > 0 } nested ? nested.ContainerPath[^1] + 1 : null);
            string? displaySlot = held.DisplaySlot;
            int? displaySlotPos = held.DisplaySlotPosition;
            bool needsRepair = TryRepairTarget(copy, repairKey, out _);
            Definition? serviceCurrency = null;
            decimal? identifyPrice = null;
            if (!copy.Identified && TryComputeServicePrice(shop, copy, "identify_cost", "identify_fraction", "identify", out decimal idFee, out Definition idCurr))
            {
                identifyPrice = idFee;
                serviceCurrency ??= idCurr;
            }

            decimal? uncursePrice = null;
            if (copy.Cursed && TryComputeServicePrice(shop, copy, "uncurse_cost", "uncurse_fraction", "uncurse", out decimal ucFee, out Definition ucCurr))
            {
                uncursePrice = ucFee;
                serviceCurrency ??= ucCurr;
            }

            decimal? repairPrice = null;
            if (needsRepair && TryComputeServicePrice(shop, copy, "repair_cost", "repair_fraction", "repair", out decimal rpFee, out Definition rpCurr))
            {
                repairPrice = rpFee;
                serviceCurrency ??= rpCurr;
            }

            ShopOffer offer = new(
                carried.Count + 1,
                item,
                price,
                currency,
                held.Holder,
                DisplayName: string.Equals(copy.DisplayName, item.Name, StringComparison.Ordinal) ? null : copy.DisplayName,
                Identified: copy.Identified,
                Cursed: held.IsEquipped ? copy.Cursed : (copy.Identified && copy.Cursed),
                Charges: copy.Identified ? copy.Charges : null,
                NeedsRepair: needsRepair,
                Place: held.Place?.Key,
                Cell: displayCell,
                Slot: displaySlot,
                SlotPosition: displaySlotPos,
                Owner: copy.Owner,
                State: new Dictionary<string, Value>(copy.State, StringComparer.Ordinal),
                Count: copy.Count,
                IdentifyPrice: identifyPrice,
                UncursePrice: uncursePrice,
                RepairPrice: repairPrice,
                ServiceCurrency: serviceCurrency);
            string? refusal = SellEligibilityRefusal(held, item, currency, buyingCurrency, maximum) ?? RoomRefusal(held.Copy, session) ?? SellCashRefusal(item, currency, price, buyingBalance, session);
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

        Character? actingMember = MemberNamedByPlayer(memberToken);
        if (!string.IsNullOrWhiteSpace(memberToken) && actingMember is null)
        {
            facts.Add(new RefusedFact($"'{memberToken}' is not a party member."));
            return;
        }

        string requestedPayer = actingMember is not null ? "member" : "party";
        var selected = stock[number - 1];
        BuyLine(shop, session, new StockLine(number, selected.AuthoredIndex, selected.DynamicRow), facts, quantity, actingMember, requestedPayer, recipientOverride: null, dice);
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
        if (!TryScriptMember(memberToken, facts, out Character? actingMember)
            || !KnowsPayee(payerOverride, "payer", facts)
            || !KnowsPayee(recipientOverride, "recipient", facts))
        {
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

            BuyLine(shop, session, new StockLine(dynIdx + 1, -1, session.DynamicStock[dynIdx]), facts, quantity, actingMember, requestedPayer, recipientOverride, dice);
            return;
        }

        int kept = StockEntries(shop).FindIndex(entry => entry.DynamicRow is not null && entry.Offer.OfferKey == offerHandle);
        if (kept >= 0)
        {
            BuyLine(shop, session, new StockLine(kept + 1, -1, StockEntries(shop)[kept].DynamicRow), facts, quantity, actingMember, requestedPayer, recipientOverride, dice);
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

        BuyLine(shop, session, new StockLine(authoredIndex + 1, authoredIndex, null), facts, quantity, actingMember, requestedPayer, recipientOverride, dice);
    }

    /// <summary>One line of a shop's stock: an item its event lists, or a row its shop.stock hook made.</summary>
    private readonly record struct StockLine(int Number, int AuthoredIndex, ShopStockRow? Row);

    /// <summary>What <paramref name="line"/> offers now, or null with the reason it offers nothing in <paramref name="facts"/>.</summary>
    private ShopOffer? OfferOf(Definition shop, ShopSession session, StockLine line, out Definition? stockVariable, List<PlayFact> facts)
    {
        ShopOffer? offer;
        Definition item;
        decimal? remaining;
        if (line.Row is ShopStockRow row)
        {
            stockVariable = null;
            item = row.Item;
            remaining = row.Remaining;
            offer = BuildDynamicOffer(shop, session, row, line.Number);
        }
        else
        {
            TryBuildStockEntry(shop, session, line.AuthoredIndex, line.Number, out offer, out stockVariable, out item);
            remaining = StockRemaining(shop, $"$.items[{line.AuthoredIndex}].stock", stockVariable);
        }

        if (remaining is 0)
        {
            facts.Add(new RefusedFact($"{item.Name} is sold out."));
            return null;
        }

        if (offer is null)
        {
            facts.Add(new RefusedFact($"{item.Name} is no longer offered by this shop."));
        }

        return offer;
    }

    /// <summary>A copy of what <paramref name="offer"/> sells, belonging to <paramref name="owner"/> unless its row names one.</summary>
    private static ItemCopy CopyOf(ShopOffer offer, ShopStockRow? row, string? owner)
    {
        if (row is not null)
        {
            return row.BuildCopy(owner);
        }

        ItemCopy copy = ItemCopy.Default(offer.Item);
        return string.IsNullOrWhiteSpace(owner) ? copy : copy.WithOwner(owner);
    }

    /// <summary>Takes <paramref name="count"/> from the line's stock; a line that doesn't count its stock keeps it.</summary>
    private void TakeStock(ShopOffer offer, ShopStockRow? row, Definition? stockVariable, int count)
    {
        if (offer.Remaining is not decimal remaining)
        {
            return;
        }

        if (row is not null)
        {
            row.Remaining = Math.Max(0m, remaining - count);
            for (int taken = 0; row.Kept is not null && taken < count; taken++)
            {
                Stock(CurrentSession)!.Take(row.Kept);
            }
        }
        else if (stockVariable is not null)
        {
            VariableValues(stockVariable)[stockVariable.Id] = Value.Of(remaining - count);
        }
    }

    /// <summary>
    /// Buys <paramref name="quantity"/> of one line. Each is its own sale at the price of the
    /// moment, so a purse or pack that runs out keeps what it got; an answer from
    /// shop.transaction that prices or records the whole order makes it one sale, all or nothing.
    /// </summary>
    private void BuyLine(
        Definition shop,
        ShopSession session,
        StockLine line,
        List<PlayFact> facts,
        int quantity,
        Character? actingMember,
        string requestedPayer,
        string? recipientOverride,
        DiceRoller? dice)
    {
        if (OfferOf(shop, session, line, out _, facts) is not ShopOffer first)
        {
            return;
        }

        decimal buyBaseUnit = line.Row?.Kept is ItemCopy keptCopy ? ItemCost(keptCopy) : ItemCost(first.Item);
        decimal buyCandidateWeight = (line.Row?.Kept ?? ItemCopy.Default(first.Item).WithCount(Math.Max(1, first.Count))).TotalWeight;
        if (!AskTransaction(
                shop, session, "buy", actingMember, requestedPayer,
                first.Item, "", first.OfferKey ?? "", quantity, first.Count,
                checked(buyBaseUnit * first.Count), first.Price, checked(first.Price * quantity),
                first.Currency, first.Remaining, "", "the merchant refuses the purchase.", dice, facts,
                out ShopTransactionDecision? decision,
                itemWeight: buyCandidateWeight))
        {
            return;
        }

        string effectivePayerSpec = decision?.Payer ?? requestedPayer;
        IReadOnlyList<Character> payers = ResolvePayerPool(effectivePayerSpec, actingMember, out string payerLabel);
        bool individualPayer = !string.Equals(effectivePayerSpec, "party", StringComparison.OrdinalIgnoreCase);
        Character? recipient = ResolveRecipient(decision?.Recipient ?? recipientOverride, actingMember ?? (payers.Count == 1 ? payers[0] : null), individualPayer);
        Definition? agreedCurrency = string.IsNullOrWhiteSpace(decision?.Currency) ? null : ResolveCurrency(decision.Currency!);
        string? owner = shop.Json.TryGetProperty("owner", out _) || line.Row?.Kept?.Owner is not null ? "party" : null;

        int perSale = SellsAsOneOrder(decision) ? quantity : 1;
        int bought = 0;
        while (bought < quantity && OfferOf(shop, session, line, out Definition? stockVariable, facts) is ShopOffer offer)
        {
            string itemName = offer.Item.Name;
            Definition currency = agreedCurrency ?? offer.Currency;
            decimal unitPrice = decision?.UnitPrice ?? offer.Price;
            decimal price = decision?.TotalPrice ?? checked(unitPrice * perSale);
            if (offer.Remaining is decimal available && available < perSale)
            {
                facts.Add(new RefusedFact($"only {CampaignRunner.Fact(available)} {itemName} left in stock."));
                break;
            }

            if (!runner.Packs.HasRoomForCount(State, offer.Item, perSale, recipient))
            {
                facts.Add(new RefusedFact($"there is no room for {(perSale == 1 ? "" : $"{perSale} ")}{itemName}: {runner.Equipment.RoomGuidance()}"));
                break;
            }

            ItemCopy weightProbe = CopyOf(offer, line.Row, owner);
            if (runner.Packs.WeightRefusalForCount(runner, weightProbe, perSale, recipient) is string overweight)
            {
                facts.Add(new RefusedFact(overweight));
                break;
            }

            if (!CanPayersAfford(shop, payers, payerLabel, itemName, currency, price, facts))
            {
                break;
            }

            CurrencyLedger.Pay(payers, currency.Id, price, Rules.CurrencyExchange);
            Till(session)?.Pay(currency.Id, price);
            for (int copy = 0; copy < perSale; copy++)
            {
                ItemCopy sold = CopyOf(offer, line.Row, owner);
                runner.Packs.Stow(runner, sold, recipient);
                runner.ItemMoves.Note(sold, "bought", recipient);
                decimal shown = decision?.TotalPrice is null ? unitPrice : copy == 0 ? price : 0m;
                facts.Add(new TradeFact(true, offer.DisplayName ?? itemName, currency, shown));
            }

            TakeStock(offer, line.Row, stockVariable, perSale);
            bought += perSale;
        }

        if (bought > 0)
        {
            Finish(session, decision, null, facts);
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

        Character? actingMember = MemberNamedByPlayer(memberToken);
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

        if (!TryScriptMember(memberToken, facts, out Character? actingMember) || !KnowsPayee(payerOverride, "payer", facts))
        {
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
        if (held.IsEquipped && held.Copy.Cursed)
        {
            facts.Add(new RefusedFact($"{held.Copy.DisplayName} is cursed and cannot be removed."));
            return;
        }

        ShopSession session = CurrentOrEmptySession(shop);
        Character? seller = actingMember ?? HolderOf(held);
        string requestedPayer = !string.IsNullOrWhiteSpace(payerOverride) ? payerOverride! : "party";

        decimal baseItemPrice = checked(ItemCost(held.Copy) * held.Copy.Count);
        if (!AskTransaction(
            shop, session, "sell", seller, requestedPayer,
            held.Item, held.Place?.Key ?? "", "", 1, held.Copy.Count,
            baseItemPrice, offer.Price, offer.Price,
            offer.Currency, null, "", "this shop refuses to buy that item.", dice, facts,
            out ShopTransactionDecision? decision,
            itemWeight: held.Copy.TotalWeight))
        {
            return;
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

        if (RoomRefusal(held.Copy, session) is string roomRefusal)
        {
            facts.Add(new RefusedFact(roomRefusal));
            return;
        }

        if (SellCashRefusal(offer.Item, finalCurrency, finalPrice, buyingBalance, session) is string cashRefusal)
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
        else if (Till(session) is Goods till)
        {
            CampaignRunner.Located(shop, "$", () =>
            {
                CreditSeller();
                till.Pay(finalCurrency.Id, -finalPrice);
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
        Stock(session)?.Put(held.Copy, runner);
        runner.ItemMoves.Note(held.Copy, "sold", seller);
        facts.Add(new TradeFact(false, offer.DisplayName ?? offer.Item.Name, finalCurrency, finalPrice));
        Finish(session, decision, null, facts);
    }

    private bool TryComputeServicePrice(
        Definition shop,
        ItemCopy copy,
        string costField,
        string fractionField,
        string actionName,
        out decimal price,
        out Definition currency)
    {
        price = 0m;
        currency = shop.Json.TryGetProperty("service_currency", out _)
            ? Rules.Reference(shop, "$.service_currency")
            : Rules.Reference(copy.Item, "$.currency");

        decimal basePrice;
        if (shop.Json.TryGetProperty(costField, out _))
        {
            Evaluator evaluator = new(Rules, null);
            Scope scope = runner.Operations.Scope(State.Party.FirstOrDefault()?.ToCreature()) with { Item = copy };
            basePrice = CampaignRunner.Located(shop, $"$.{costField}", () =>
            {
                decimal value = evaluator.Evaluate(Rules.Expression(shop, $"$.{costField}"), scope).Number;
                return Math.Max(0m, value);
            });
        }
        else if (shop.Json.TryGetProperty(fractionField, out JsonElement fractionValue))
        {
            basePrice = CampaignRunner.Located(shop, $"$.{fractionField}", () => checked(ItemCost(copy) * fractionValue.GetDecimal()));
        }
        else
        {
            return false;
        }

        price = ApplyPriceMultiplier(shop, actionName, copy.Item, basePrice, currency, copy.Count);
        return true;
    }

    internal void Appraise(int? number, List<PlayFact> facts)
    {
        if (Opened.Open is null)
        {
            facts.Add(new RefusedFact("there is no shop open."));
            return;
        }

        List<(ShopOffer Offer, Held Held)> carried = Carried();
        if (number is int idx)
        {
            if (idx < 1 || idx > carried.Count)
            {
                facts.Add(new RefusedFact($"{idx} is not a carried item; use status to see carried item numbers."));
                return;
            }

            facts.Add(new AppraiseFact([carried[idx - 1].Offer]));
            return;
        }

        facts.Add(new AppraiseFact(carried.Select(c => c.Offer).ToList()));
    }

    internal AppraiseItemResult? AppraisePlace(string placeKey)
    {
        if (string.IsNullOrWhiteSpace(placeKey))
        {
            return null;
        }

        if (Opened.Open is not null)
        {
            foreach ((ShopOffer offer, Held held) in Carried())
            {
                if (string.Equals(held.Place?.Key, placeKey.Trim(), StringComparison.Ordinal))
                {
                    return new AppraiseItemResult(
                        held.Place!.Key,
                        held.Item,
                        held.Copy.DisplayName,
                        held.Copy.Identified,
                        held.IsEquipped ? held.Copy.Cursed : (held.Copy.Identified && held.Copy.Cursed),
                        held.Copy.Identified ? held.Copy.Charges : null,
                        held.Copy.Count,
                        ItemCost(held.Copy),
                        Rules.Reference(held.Item, "$.currency"),
                        offer.Price,
                        offer.Currency,
                        offer.Sellable,
                        offer.RefusalReason,
                        offer.NeedsRepair,
                        offer.IdentifyPrice,
                        offer.UncursePrice,
                        offer.RepairPrice,
                        offer.ServiceCurrency);
                }
            }
        }

        if (Conditions.EntityPlace.TryParse(placeKey.Trim(), out Conditions.EntityPlace? parsed)
            && Conditions.ItemPlaceResolver.TryResolve(runner, parsed!) is Conditions.ResolvedItemPlace resolved)
        {
            ItemCopy copy = resolved.Copy;
            Definition currency = Rules.Reference(copy.Item, "$.currency");
            return new AppraiseItemResult(
                parsed!.Key,
                copy.Item,
                copy.DisplayName,
                copy.Identified,
                copy.Identified && copy.Cursed,
                copy.Identified ? copy.Charges : null,
                copy.Count,
                ItemCost(copy),
                currency,
                SellPrice: null,
                SellCurrency: null,
                Sellable: false,
                RefusalReason: "no shop is open.",
                NeedsRepair: false,
                IdentifyPrice: null,
                UncursePrice: null,
                RepairPrice: null,
                ServiceCurrency: null);
        }

        return null;
    }

    internal void ShopIdentifyPlace(string placeKey, DiceRoller dice, List<PlayFact> facts)
    {
        if (Opened.Open is null)
        {
            facts.Add(new RefusedFact("there is no shop open."));
            return;
        }

        List<(ShopOffer Offer, Held Held)> carried = Carried();
        int idx = carried.FindIndex(entry => string.Equals(entry.Held.Place?.Key, placeKey.Trim(), StringComparison.Ordinal));
        if (idx < 0)
        {
            facts.Add(new RefusedFact($"'{placeKey}' is not a carried item."));
            return;
        }

        ShopIdentify(idx + 1, dice, facts);
    }

    internal void ShopUncursePlace(string placeKey, DiceRoller? dice, List<PlayFact> facts)
    {
        if (Opened.Open is null)
        {
            facts.Add(new RefusedFact("there is no shop open."));
            return;
        }

        List<(ShopOffer Offer, Held Held)> carried = Carried();
        int idx = carried.FindIndex(entry => string.Equals(entry.Held.Place?.Key, placeKey.Trim(), StringComparison.Ordinal));
        if (idx < 0)
        {
            facts.Add(new RefusedFact($"'{placeKey}' is not a carried item."));
            return;
        }

        ShopUncurse(idx + 1, facts, dice);
    }

    internal void ShopRepairPlace(string placeKey, DiceRoller? dice, List<PlayFact> facts)
    {
        if (Opened.Open is null)
        {
            facts.Add(new RefusedFact("there is no shop open."));
            return;
        }

        List<(ShopOffer Offer, Held Held)> carried = Carried();
        int idx = carried.FindIndex(entry => string.Equals(entry.Held.Place?.Key, placeKey.Trim(), StringComparison.Ordinal));
        if (idx < 0)
        {
            facts.Add(new RefusedFact($"'{placeKey}' is not a carried item."));
            return;
        }

        ShopRepair(idx + 1, facts, dice);
    }

    internal void ShopIdentify(int number, DiceRoller dice, List<PlayFact> facts)
    {
        if (Opened.Open is not Definition shop)
        {
            facts.Add(new RefusedFact("there is no shop open."));
            return;
        }

        if (!shop.Json.TryGetProperty("identify_cost", out _) && !shop.Json.TryGetProperty("identify_fraction", out _))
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
        decimal baseItemPrice = ItemCost(held.Copy);
        TryComputeServicePrice(shop, held.Copy, "identify_cost", "identify_fraction", "identify", out decimal price, out Definition currency);
        bool hookClaimed = Rules.Domains.TryAsk(
            Sdk.RpgHooks.ItemIdentify,
            runner.Context(dice, facts),
            new Sdk.ItemIdentifyQuery(
                "shop",
                State.Party[0].Name,
                State.Party[0].Id,
                held.Copy.Item.QualifiedId,
                held.Place?.Key ?? string.Empty,
                held.Copy.Identified,
                held.Copy.Cursed,
                held.Copy.Charges ?? -1,
                held.Copy.Count,
                held.Copy.Level ?? 0,
                price,
                held.Copy.State),
            out Sdk.ItemIdentifyAnswer? hookAnswer);
        if (hookAnswer is null ? hookClaimed : hookAnswer.Handled == true)
        {
            // Identified by the hook, or the hook failed: either way the shop neither charges nor identifies.
            facts.Add(Snapshot()!);
            return;
        }

        ShopSession session = CurrentOrEmptySession(shop);
        Character? holder = HolderOf(held);
        if (!AskTransaction(
            shop, session, "identify", holder, "party",
            held.Item, held.Place?.Key ?? "", "", 1, held.Copy.Count,
            baseItemPrice, price, price, currency, null, "",
            "this shop refuses to identify that item.", dice, facts,
            out ShopTransactionDecision? decision))
        {
            return;
        }

        decimal finalPrice = decision?.TotalPrice ?? decision?.UnitPrice ?? price;
        Definition finalCurrency = !string.IsNullOrWhiteSpace(decision?.Currency) && ResolveCurrency(decision.Currency!) is Definition curOverride
            ? curOverride
            : currency;
        string effectivePayer = decision?.Payer ?? "party";
        IReadOnlyList<Character> payPool = ResolvePayerPool(effectivePayer, holder, out _);
        if (finalPrice > 0m)
        {
            if (effectivePayer == "party")
            {
                if (!runner.Temple.CanPay(shop, $"Identifying {held.Copy.DisplayName}", finalCurrency, finalPrice, facts))
                {
                    return;
                }
            }
            else if (!CurrencyLedger.CanPay(payPool, finalCurrency.Id, finalPrice, Rules.CurrencyExchange))
            {
                facts.Add(new RefusedFact($"Identifying {held.Copy.DisplayName} costs {CampaignRunner.Fact(finalPrice)} {finalCurrency.Name.ToLowerInvariant()}, which {holder?.Name ?? "the party"} cannot pay."));
                return;
            }

            CurrencyLedger.Pay(payPool, finalCurrency.Id, finalPrice, Rules.CurrencyExchange);
            Till(CurrentSession)?.Pay(finalCurrency.Id, finalPrice);
        }

        if (held.Copy.Identified)
        {
            facts.Add(new TextFact($"{held.Copy.DisplayName} is already identified."));
        }
        else
        {
            ItemCopy revealed = held.Copy.WithIdentified(true);
            held.Replace(revealed);
            facts.Add(new ItemIdentifiedFact("The shop", held.Item, held.Copy.EffectiveUnknownName, revealed.DisplayName));
        }
        if (decision is not null)
        {
            Finish(session, decision, null, facts);
        }
        else
        {
            facts.Add(Snapshot()!);
        }
    }

    internal void ShopUncurse(int number, List<PlayFact> facts, DiceRoller? dice = null)
    {
        if (Opened.Open is not Definition shop)
        {
            facts.Add(new RefusedFact("there is no shop open."));
            return;
        }

        if (!shop.Json.TryGetProperty("uncurse_cost", out _) && !shop.Json.TryGetProperty("uncurse_fraction", out _))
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

        decimal baseItemPrice = ItemCost(held.Copy);
        TryComputeServicePrice(shop, held.Copy, "uncurse_cost", "uncurse_fraction", "uncurse", out decimal price, out Definition currency);
        ShopSession session = CurrentOrEmptySession(shop);
        Character? holder = HolderOf(held);
        if (!AskTransaction(
            shop, session, "uncurse", holder, "party",
            held.Item, held.Place?.Key ?? "", "", 1, held.Copy.Count,
            baseItemPrice, price, price, currency, null, "",
            "this shop refuses to uncurse that item.", dice, facts,
            out ShopTransactionDecision? decision))
        {
            return;
        }

        decimal finalPrice = decision?.TotalPrice ?? decision?.UnitPrice ?? price;
        Definition finalCurrency = !string.IsNullOrWhiteSpace(decision?.Currency) && ResolveCurrency(decision.Currency!) is Definition curOverride
            ? curOverride
            : currency;
        string effectivePayer = decision?.Payer ?? "party";
        IReadOnlyList<Character> payPool = ResolvePayerPool(effectivePayer, holder, out _);
        if (finalPrice > 0m)
        {
            if (effectivePayer == "party")
            {
                if (!runner.Temple.CanPay(shop, $"Uncursing {held.Copy.DisplayName}", finalCurrency, finalPrice, facts))
                {
                    return;
                }
            }
            else if (!CurrencyLedger.CanPay(payPool, finalCurrency.Id, finalPrice, Rules.CurrencyExchange))
            {
                facts.Add(new RefusedFact($"Uncursing {held.Copy.DisplayName} costs {CampaignRunner.Fact(finalPrice)} {finalCurrency.Name.ToLowerInvariant()}, which {holder?.Name ?? "the party"} cannot pay."));
                return;
            }

            CurrencyLedger.Pay(payPool, finalCurrency.Id, finalPrice, Rules.CurrencyExchange);
            Till(CurrentSession)?.Pay(finalCurrency.Id, finalPrice);
        }

        held.Replace(held.Copy.WithCursed(false));
        facts.Add(new ItemUncursedFact(held.Holder ?? "The party", held.Item, held.Copy.DisplayName));
        if (decision is not null)
        {
            Finish(session, decision, null, facts);
        }
        else
        {
            facts.Add(Snapshot()!);
        }
    }

    internal void ShopRepair(int number, List<PlayFact> facts, DiceRoller? dice = null)
    {
        if (Opened.Open is not Definition shop)
        {
            facts.Add(new RefusedFact("there is no shop open."));
            return;
        }

        if (!shop.Json.TryGetProperty("repair_cost", out _) && !shop.Json.TryGetProperty("repair_fraction", out _))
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

        decimal baseItemPrice = ItemCost(held.Copy);
        TryComputeServicePrice(shop, held.Copy, "repair_cost", "repair_fraction", "repair", out decimal price, out Definition currency);
        ShopSession session = CurrentOrEmptySession(shop);
        Character? holder = HolderOf(held);
        if (!AskTransaction(
            shop, session, "repair", holder, "party",
            held.Item, held.Place?.Key ?? "", "", 1, held.Copy.Count,
            baseItemPrice, price, price, currency, null, repairKey,
            "this shop refuses to repair that item.", dice, facts,
            out ShopTransactionDecision? decision))
        {
            return;
        }

        decimal finalPrice = decision?.TotalPrice ?? decision?.UnitPrice ?? price;
        Definition finalCurrency = !string.IsNullOrWhiteSpace(decision?.Currency) && ResolveCurrency(decision.Currency!) is Definition curOverride
            ? curOverride
            : currency;
        string effectivePayer = decision?.Payer ?? "party";
        IReadOnlyList<Character> payPool = ResolvePayerPool(effectivePayer, holder, out _);
        if (finalPrice > 0m)
        {
            if (effectivePayer == "party")
            {
                if (!runner.Temple.CanPay(shop, $"Repairing {held.Copy.DisplayName}", finalCurrency, finalPrice, facts))
                {
                    return;
                }
            }
            else if (!CurrencyLedger.CanPay(payPool, finalCurrency.Id, finalPrice, Rules.CurrencyExchange))
            {
                facts.Add(new RefusedFact($"Repairing {held.Copy.DisplayName} costs {CampaignRunner.Fact(finalPrice)} {finalCurrency.Name.ToLowerInvariant()}, which {holder?.Name ?? "the party"} cannot pay."));
                return;
            }

            CurrencyLedger.Pay(payPool, finalCurrency.Id, finalPrice, Rules.CurrencyExchange);
            Till(CurrentSession)?.Pay(finalCurrency.Id, finalPrice);
        }

        held.Replace(held.Copy.With(repairKey, repairedValue));
        facts.Add(new ItemRepairedFact(held.Holder ?? "The party", held.Item, finalPrice, finalCurrency));
        if (decision is not null)
        {
            Finish(session, decision, null, facts);
        }
        else
        {
            facts.Add(Snapshot()!);
        }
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

        ItemCopy stealProbe = dynamicRow?.Kept ?? ItemCopy.Default(offer.Item).WithCount(Math.Max(1, offer.Count));
        if (runner.Packs.WeightRefusalForCount(runner, stealProbe, 1, recipient: null) is string stealOverweight)
        {
            facts.Add(new RefusedFact(stealOverweight));
            return;
        }

        decimal stealUnitCost = dynamicRow?.Kept is ItemCopy keptSteal ? ItemCost(keptSteal) : ItemCost(offer.Item);
        decimal baseUnitPrice = checked(stealUnitCost * offer.Count);
        if (!AskTransaction(
            shop, session, "pilfer", actor, "member",
            offer.Item, "", offer.OfferKey ?? "", 1, offer.Count,
            baseUnitPrice, offer.Price, offer.Price,
            offer.Currency, offer.Remaining, "", $"{actor.Name} cannot attempt to steal from this shop.", dice, facts,
            out ShopTransactionDecision? txDecision,
            itemWeight: stealProbe.TotalWeight))
        {
            return;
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

        if (recipient is not null && runner.Packs.WeightRefusalForCount(runner, stealProbe, 1, recipient) is string recipientOverweight)
        {
            facts.Add(new RefusedFact(recipientOverweight));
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
                new RustyTales.Sdk.ShopTheftQuery(shop.QualifiedId, actor.Id, actor.Name, offer.Item.QualifiedId, offer.Price),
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
            ItemCopy stolen = CopyOf(offer, dynamicRow, shopOwner);
            runner.Packs.Stow(runner, stolen, recipient);
            runner.ItemMoves.Note(stolen, "stolen", actor);
            TakeStock(offer, dynamicRow, stockVariable, 1);

            string summary = !string.IsNullOrWhiteSpace(txDecision?.Message)
                ? txDecision!.Message!
                : $"{actor.Name} steals {offer.DisplayName ?? offer.Item.Name} without being noticed.";
            facts.Add(new ShopTheftFact(true, actor.Name, offer.Item, summary)
            {
                Rolls = dice.Rolls.Skip(before).ToList(),
            });
            context.Raise(
                RustyTales.Sdk.RpgHooks.ShopTheftResolved,
                new RustyTales.Sdk.ShopTheftResolvedRaised(shop.QualifiedId, actor.Id, actor.Name, offer.Item.QualifiedId, offer.Price, true));
            if (txDecision?.CloseShop == true)
            {
                Close();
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
            new RustyTales.Sdk.ShopTheftResolvedRaised(shop.QualifiedId, actor.Id, actor.Name, offer.Item.QualifiedId, offer.Price, false));
        bool closeOnCaught = txDecision?.CloseShop == true
            || (hasAuthoredTheft && (!theft.TryGetProperty("close_on_caught", out JsonElement closeEl) || closeEl.GetBoolean()));
        if (closeOnCaught)
        {
            Close();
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

    private static bool SellsAsOneOrder(ShopTransactionDecision? decision) =>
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

    /// <summary>What the shop has to pay with in <paramref name="currency"/>: what a script gave it, its till or its variable; null when nobody counts.</summary>
    private decimal? CashFor(Definition currency, Definition? balance, ShopSession? session) =>
        session?.Cash ?? Till(session)?.Balances.GetValueOrDefault(currency.Id) ?? (balance is null ? null : BuyingCash(balance));

    private string? RoomRefusal(ItemCopy copy, ShopSession? session) =>
        Stock(session) is Goods stock && !stock.HasRoomFor(copy) ? $"there is no room for {copy.DisplayName} in {stock.Name}." : null;

    private string? SellEligibilityRefusal(Held held, Definition item, Definition currency, Definition? buyingCurrency, decimal? maximum)
    {
        if (held.IsEquipped && held.Copy.Cursed)
        {
            return $"{held.Copy.DisplayName} is cursed and cannot be removed.";
        }

        decimal unitCost = ItemCost(held.Copy);
        if (unitCost <= 0)
        {
            return $"{held.Copy.DisplayName} cannot be sold.";
        }

        if (buyingCurrency is null)
        {
            return null;
        }

        if (currency.Id != buyingCurrency.Id)
        {
            return $"this shop buys only {buyingCurrency.Name.ToLowerInvariant()}; {held.Copy.DisplayName} is priced in {currency.Name.ToLowerInvariant()}.";
        }

        if (maximum is decimal maxValue && unitCost > maxValue)
        {
            return $"this shop buys items costing at most {CampaignRunner.Fact(maxValue)} {buyingCurrency.Name.ToLowerInvariant()}; {held.Copy.DisplayName} costs {CampaignRunner.Fact(unitCost)}.";
        }

        return null;
    }

    private string? SellCashRefusal(Definition item, Definition currency, decimal price, Definition? balance, ShopSession? session) =>
        CashFor(currency, balance, session) is decimal cash && cash < price
            ? $"this shop has {CampaignRunner.Fact(cash)} {currency.Name.ToLowerInvariant()} left; it cannot buy {item.Name} for {CampaignRunner.Fact(price)}."
            : null;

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

        Close();
        facts.Add(new TextFact("The party leaves the shop."));
        if (runner.Chain.Next(shop, "$.next") is Definition next)
        {
            runner.Chain.Run(next, dice, facts);
        }
    }
}
