using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;
using Held = RustyTales.Core.Domains.Items.Held;

namespace RustyTales.Core.Domains;

/// <summary>One transient dynamic stock row generated for the current open-shop interaction.</summary>
internal sealed class ShopStockRow
{
    public required string OfferKey { get; init; }

    public required Definition Item { get; init; }

    public required Definition Currency { get; init; }

    public decimal? ExplicitPrice { get; set; }

    public int Count { get; init; } = 1;

    public decimal? Remaining { get; set; }

    public int? Charges { get; init; }

    public bool Identified { get; init; } = true;

    public bool Cursed { get; init; }

    public string? Owner { get; init; }

    public string? DisplayName { get; init; }

    public Dictionary<string, Value> State { get; } = new(StringComparer.Ordinal);

    public ItemCopy BuildCopy(string? defaultOwner)
    {
        ItemCopy copy = ItemCopy.Default(Item, identified: Identified);
        if (Cursed)
        {
            copy = copy.WithCursed(true);
        }
        if (Count != 1)
        {
            copy = copy.WithCount(Count);
        }

        if (Charges is int ch)
        {
            copy = copy.WithCharges(ch);
        }

        string? owner = !string.IsNullOrWhiteSpace(Owner) ? Owner : defaultOwner;
        if (!string.IsNullOrWhiteSpace(owner))
        {
            copy = copy.WithOwner(owner);
        }

        foreach ((string key, Value val) in State)
        {
            copy = copy.With(key, val);
        }

        return copy;
    }
}

/// <summary>
/// Transient per-interaction merchant state (cash, markup, sell rate, greeting, dynamic stock,
/// and arbitrary scalar session data). Exists only while the shop interaction is open and is
/// never persisted back into NPC records or save files.
/// </summary>
internal sealed class ShopSession
{
    public required string ShopId { get; init; }

    public bool HasDynamicStock { get; set; }

    public List<ShopStockRow> DynamicStock { get; } = [];

    public decimal? Cash { get; set; }

    public decimal? Markup { get; set; }

    public decimal? SellRate { get; set; }

    public string? Greeting { get; set; }

    public string SpeakerId { get; set; } = "";

    public string SpeakerName { get; set; } = "";

    public string SpeakerFaction { get; set; } = "";

    public string RoamingPartyId { get; set; } = "";

    public Dictionary<string, Value> Data { get; } = new(StringComparer.Ordinal);
}

internal sealed record ShopTransactionDecision(
    bool Handled = false,
    bool? Allow = null,
    string? Reason = null,
    string? Payer = null,
    string? Recipient = null,
    decimal? UnitPrice = null,
    decimal? TotalPrice = null,
    string? Currency = null,
    bool HasMerchantCash = false,
    decimal? MerchantCash = null,
    bool HasMarkup = false,
    decimal? Markup = null,
    bool HasSellRate = false,
    decimal? SellRate = null,
    bool HasGreeting = false,
    string? Greeting = null,
    IReadOnlyDictionary<string, Value>? DataUpdates = null,
    bool? Succeeded = null,
    bool CloseShop = false,
    string? Message = null);

public sealed partial class Shop
{
    /// <summary>Current transient shop session for the open shop, or null when no shop is open.</summary>
    internal ShopSession? CurrentSession =>
        Opened.Open is Definition open && Opened.Session is ShopSession s && string.Equals(s.ShopId, open.QualifiedId, StringComparison.Ordinal)
            ? s
            : null;

    /// <summary>Clears any transient merchant session state when a shop closes.</summary>
    internal void ClearSession()
    {
        Opened.Session = null;
    }

    /// <summary>Opens <paramref name="shop"/>, binds speaker context only when opened from an active speaker interaction, builds its session via <c>shop.stock</c>, and emits the initial snapshot.</summary>
    internal void OpenShop(Definition shop, DiceRoller? dice, List<PlayFact> facts)
    {
        bool inSpeakerInteraction = runner.Asking.IsInSpeakerInteraction;
        Opened.Open = shop;
        ShopSession session = new() { ShopId = shop.QualifiedId };
        if (inSpeakerInteraction && InteractionDomain.Find(State.Domains) is AskWait ask)
        {
            session.SpeakerId = ask.ActiveSpeakerId ?? "";
            session.SpeakerName = ask.ActiveSpeakerName ?? "";
            session.SpeakerFaction = ask.ActiveSpeakerFaction ?? "";
            session.RoamingPartyId = ask.ActiveRoamingPartyId ?? "";
        }

        Opened.Session = session;
        PopulateDynamicStock(shop, session, dice, facts);
        facts.Add(Snapshot()!);
    }

    /// <summary>Returns the current session for mutating shop commands without ever invoking <c>shop.stock</c>.</summary>
    private ShopSession CurrentOrEmptySession(Definition shop)
    {
        if (CurrentSession is ShopSession existing)
        {
            return existing;
        }

        ShopSession fallback = new() { ShopId = shop.QualifiedId };
        Opened.Session = fallback;
        return fallback;
    }

    internal (string SpeakerId, string SpeakerName, string SpeakerFaction, string RoamingPartyId, int Attitude) ActiveSpeakerContext()
    {
        ShopSession? session = CurrentSession;
        string speakerId = session?.SpeakerId ?? "";
        string speakerName = session?.SpeakerName ?? "";
        string speakerFaction = session?.SpeakerFaction ?? "";
        string roamingPartyId = session?.RoamingPartyId ?? "";
        int attitude = !string.IsNullOrWhiteSpace(speakerId) ? runner.Asking.SpeakerAttitude(speakerId) : 0;
        return (speakerId, speakerName, speakerFaction, roamingPartyId, attitude);
    }

    private void PopulateDynamicStock(Definition shop, ShopSession session, DiceRoller? dice, List<PlayFact> facts)
    {
        (string speakerId, string speakerName, string speakerFaction, string roamingPartyId, int attitude) = ActiveSpeakerContext();
        CalendarDate cal = runner.CurrentDate;
        List<string> partyIds = State.Party.Select(member => member.EffectiveId).ToList();
        List<string> partyNames = State.Party.Select(member => member.Name).ToList();

        ShopStockQuery query = new(
            shop.QualifiedId,
            speakerId,
            speakerName,
            speakerFaction,
            roamingPartyId,
            attitude,
            State.Area.QualifiedId,
            State.X,
            State.Y,
            cal.ElapsedDays,
            cal.Hour,
            cal.IsDaylight,
            cal.Year,
            cal.Month,
            cal.Day,
            State.Party.Count,
            partyIds,
            partyNames,
            SerializeSessionJson(session));

        CampaignContext context = new(runner, dice, facts);
        ShopStockAnswer? answer = Rules.Domains.Ask(RpgHooks.ShopStock, context, query);
        if (string.IsNullOrWhiteSpace(answer?.StockJson))
        {
            return;
        }

        ApplyShopStockPayload(shop, session, answer.StockJson!, facts);
    }

    private void ApplyShopStockPayload(Definition shop, ShopSession session, string rawJson, List<PlayFact> facts)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(rawJson);
            JsonElement root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                ReplaceDynamicStock(shop, session, root);
                return;
            }

            if (root.ValueKind != JsonValueKind.Object)
            {
                facts.Add(new RefusedFact("shop.stock returned an invalid JSON payload; expected an array or object."));
                return;
            }

            if (root.TryGetProperty("stock", out JsonElement stockEl))
            {
                if (stockEl.ValueKind == JsonValueKind.Array)
                {
                    ReplaceDynamicStock(shop, session, stockEl);
                }
                else if (stockEl.ValueKind == JsonValueKind.Null)
                {
                    session.HasDynamicStock = false;
                    session.DynamicStock.Clear();
                }
            }

            ApplySessionPatch(session, root);
        }
        catch (JsonException ex)
        {
            facts.Add(new RefusedFact($"shop.stock returned invalid JSON: {ex.Message}"));
        }
    }

    private void ReplaceDynamicStock(Definition shop, ShopSession session, JsonElement stockArray)
    {
        session.DynamicStock.Clear();
        session.HasDynamicStock = true;
        int index = 0;
        foreach (JsonElement entry in stockArray.EnumerateArray())
        {
            if (TryParseDynamicRow(shop, entry, index, out ShopStockRow? row))
            {
                session.DynamicStock.Add(row!);
                index++;
            }
        }
    }

    private bool TryParseDynamicRow(Definition shop, JsonElement entry, int index, out ShopStockRow? row)
    {
        row = null;
        if (entry.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (!entry.TryGetProperty("item", out JsonElement itemEl) || itemEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(itemEl.GetString()))
        {
            return false;
        }

        Definition? item = ResolveItem(itemEl.GetString()!);
        if (item is null)
        {
            return false;
        }

        Definition? currency = null;
        if (entry.TryGetProperty("currency", out JsonElement currEl) && currEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(currEl.GetString()))
        {
            currency = ResolveCurrency(currEl.GetString()!);
        }

        currency ??= Rules.Reference(item, "$.currency");

        int count = 1;
        if (entry.TryGetProperty("count", out JsonElement countEl) && countEl.ValueKind == JsonValueKind.Number && countEl.TryGetInt32(out int parsedCount) && parsedCount >= 1)
        {
            count = parsedCount;
        }

        decimal? remaining = null;
        if (entry.TryGetProperty("remaining", out JsonElement remEl) && remEl.ValueKind == JsonValueKind.Number && remEl.TryGetDecimal(out decimal parsedRem) && parsedRem >= 0m)
        {
            remaining = decimal.Truncate(parsedRem);
        }

        decimal? explicitPrice = null;
        if (entry.TryGetProperty("price", out JsonElement priceEl) && priceEl.ValueKind == JsonValueKind.Number && priceEl.TryGetDecimal(out decimal parsedPrice) && parsedPrice >= 0m)
        {
            explicitPrice = parsedPrice;
        }

        int? charges = null;
        if (entry.TryGetProperty("charges", out JsonElement chEl) && chEl.ValueKind == JsonValueKind.Number && chEl.TryGetInt32(out int parsedCharges) && parsedCharges >= 0)
        {
            charges = parsedCharges;
        }

        bool identified = !entry.TryGetProperty("identified", out JsonElement idEl) || idEl.ValueKind != JsonValueKind.False;
        bool cursed = entry.TryGetProperty("cursed", out JsonElement cursedEl) && cursedEl.ValueKind == JsonValueKind.True;
        string? owner = entry.TryGetProperty("owner", out JsonElement ownerEl) && ownerEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(ownerEl.GetString())
            ? ownerEl.GetString()!.Trim()
            : null;
        string? displayName = entry.TryGetProperty("display_name", out JsonElement nameEl) && nameEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(nameEl.GetString())
            ? nameEl.GetString()!.Trim()
            : null;
        string offerKey = entry.TryGetProperty("offer", out JsonElement offerEl) && offerEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(offerEl.GetString())
            ? offerEl.GetString()!.Trim()
            : $"shop:{shop.QualifiedId}:dyn:{index}";

        row = new ShopStockRow
        {
            OfferKey = offerKey,
            Item = item,
            Currency = currency,
            ExplicitPrice = explicitPrice,
            Count = count,
            Remaining = remaining,
            Charges = charges,
            Identified = identified,
            Cursed = cursed,
            Owner = owner,
            DisplayName = displayName,
        };

        if (entry.TryGetProperty("state", out JsonElement stateEl) && stateEl.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty prop in stateEl.EnumerateObject())
            {
                if (TryReadScalarValue(prop.Value, out Value val))
                {
                    row.State[prop.Name] = val;
                }
            }
        }

        return true;
    }

    private void ApplySessionPatch(ShopSession session, JsonElement obj)
    {
        if (obj.TryGetProperty("cash", out JsonElement cashEl))
        {
            if (cashEl.ValueKind == JsonValueKind.Null)
            {
                session.Cash = null;
            }
            else if (cashEl.ValueKind == JsonValueKind.Number && cashEl.TryGetDecimal(out decimal cash) && cash >= 0m)
            {
                session.Cash = cash;
            }
        }

        if (obj.TryGetProperty("merchant_cash", out JsonElement mCashEl))
        {
            if (mCashEl.ValueKind == JsonValueKind.Null)
            {
                session.Cash = null;
            }
            else if (mCashEl.ValueKind == JsonValueKind.Number && mCashEl.TryGetDecimal(out decimal mCash) && mCash >= 0m)
            {
                session.Cash = mCash;
            }
        }

        if (obj.TryGetProperty("markup", out JsonElement markupEl))
        {
            if (markupEl.ValueKind == JsonValueKind.Null)
            {
                session.Markup = null;
            }
            else if (markupEl.ValueKind == JsonValueKind.Number && markupEl.TryGetDecimal(out decimal markup) && markup >= 0m)
            {
                session.Markup = markup;
            }
        }

        if (obj.TryGetProperty("sell_rate", out JsonElement sellEl))
        {
            if (sellEl.ValueKind == JsonValueKind.Null)
            {
                session.SellRate = null;
            }
            else if (sellEl.ValueKind == JsonValueKind.Number && sellEl.TryGetDecimal(out decimal sellRate) && sellRate >= 0m)
            {
                session.SellRate = sellRate;
            }
        }

        if (obj.TryGetProperty("greeting", out JsonElement greetEl))
        {
            if (greetEl.ValueKind == JsonValueKind.Null)
            {
                session.Greeting = null;
            }
            else if (greetEl.ValueKind == JsonValueKind.String)
            {
                session.Greeting = greetEl.GetString();
            }
        }

        if (obj.TryGetProperty("data", out JsonElement dataEl) && dataEl.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty prop in dataEl.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.Null)
                {
                    session.Data.Remove(prop.Name);
                }
                else if (TryReadScalarValue(prop.Value, out Value val))
                {
                    session.Data[prop.Name] = val;
                }
            }
        }
    }

    internal void UpdateSession(JsonElement json, DiceRoller? dice, List<PlayFact> facts)
    {
        if (Opened.Open is not Definition shop)
        {
            facts.Add(new RefusedFact("there is no shop open."));
            return;
        }

        ShopSession session = CurrentOrEmptySession(shop);
        ApplySessionPatch(session, json);
        if (json.TryGetProperty("stock", out JsonElement stockEl))
        {
            if (stockEl.ValueKind == JsonValueKind.Array)
            {
                ReplaceDynamicStock(shop, session, stockEl);
            }
            else if (stockEl.ValueKind == JsonValueKind.Null)
            {
                session.HasDynamicStock = false;
                session.DynamicStock.Clear();
            }
        }

        if (json.TryGetProperty("refresh_stock", out JsonElement refreshEl) && refreshEl.ValueKind == JsonValueKind.True)
        {
            PopulateDynamicStock(shop, session, dice, facts);
        }
    }

    internal static string SerializeSessionJson(ShopSession? session)
    {
        if (session is null)
        {
            return "{}";
        }

        JsonObject dataObj = [];
        foreach ((string k, Value v) in session.Data.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            dataObj[k] = ToJsonNode(v);
        }

        JsonObject root = new()
        {
            ["shop"] = session.ShopId,
            ["dynamic_stock"] = session.HasDynamicStock,
            ["cash"] = session.Cash,
            ["markup"] = session.Markup,
            ["sell_rate"] = session.SellRate,
            ["greeting"] = session.Greeting,
            ["data"] = dataObj,
        };
        return root.ToJsonString();
    }

    private static JsonNode ToJsonNode(Value v) => v.Type switch
    {
        ExprType.Boolean => JsonValue.Create(v.Boolean),
        ExprType.Number => JsonValue.Create(v.Number),
        _ => JsonValue.Create(v.Text),
    };

    private static bool TryReadScalarValue(JsonElement el, out Value value)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.True:
                value = Value.Of(true);
                return true;
            case JsonValueKind.False:
                value = Value.Of(false);
                return true;
            case JsonValueKind.Number when el.TryGetDecimal(out decimal num):
                value = Value.Of(num);
                return true;
            case JsonValueKind.String:
                value = Value.Of(el.GetString() ?? "");
                return true;
            default:
                value = default;
                return false;
        }
    }

    private Definition? ResolveItem(string token) =>
        Rules.Find(DefinitionTypes.Item, token, out _)
        ?? Rules.OfType(DefinitionTypes.Item).FirstOrDefault(d => string.Equals(d.Id, token, StringComparison.OrdinalIgnoreCase));

    private Definition? ResolveCurrency(string token) =>
        Rules.Find(DefinitionTypes.Currency, token, out _)
        ?? (Rules.Currencies.TryGetValue(token, out Definition? byId) ? byId : null);

    internal Character? ResolveMember(string? token, int fallbackIndex = 0)
    {
        if (State.Party.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(token))
        {
            string trimmed = token.Trim();
            if (CampaignRunner.TryResolveMemberToken(State.Party, trimmed, out int resolvedNum)
                && resolvedNum >= 1 && resolvedNum <= State.Party.Count)
            {
                return State.Party[resolvedNum - 1];
            }

            Character? byId = State.Party.FirstOrDefault(m =>
                string.Equals(m.EffectiveId, trimmed, StringComparison.OrdinalIgnoreCase)
                || string.Equals(m.Name, trimmed, StringComparison.OrdinalIgnoreCase));
            if (byId is not null)
            {
                return byId;
            }
        }

        return fallbackIndex >= 1 && fallbackIndex <= State.Party.Count ? State.Party[fallbackIndex - 1] : null;
    }

    private decimal EffectiveMerchantCash(Definition shop, ShopSession? session)
    {
        if (session?.Cash is decimal sCash)
        {
            return sCash;
        }

        if (shop.Json.TryGetProperty("buying", out _))
        {
            Definition? balance = BuyingPolicy(shop).Balance;
            if (balance is not null)
            {
                return BuyingCash(balance);
            }
        }

        return -1m;
    }

    private decimal EffectiveSellRate(Definition shop, ShopSession? session)
    {
        if (session?.SellRate is decimal sRate)
        {
            return sRate;
        }

        if (shop.Json.TryGetProperty("buying", out _))
        {
            return BuyingPolicy(shop).Fraction;
        }

        return Rules.Economy!.Json.GetProperty("sell_fraction").GetDecimal();
    }

    private bool TryAskTransactionHook(
        Definition shop,
        ShopSession session,
        string action,
        Character? actingMember,
        string requestedPayer,
        Definition? item,
        string place,
        string offer,
        int quantity,
        int itemCount,
        decimal basePrice,
        decimal unitPrice,
        decimal totalPrice,
        Definition? currency,
        decimal? remaining,
        string target,
        DiceRoller? dice,
        List<PlayFact> facts,
        out ShopTransactionDecision? decision,
        out bool abortedByFailure)
    {
        decision = null;
        abortedByFailure = false;
        int memberIdx = actingMember is null ? 0 : State.Party.IndexOf(actingMember) + 1;
        (string speakerId, _, string speakerFaction, string roamingPartyId, int attitude) = ActiveSpeakerContext();

        ShopTransactionQuery query = new(
            shop.QualifiedId,
            action,
            memberIdx,
            actingMember?.EffectiveId ?? "",
            actingMember?.Name ?? "",
            requestedPayer,
            item?.QualifiedId ?? "",
            place,
            offer,
            quantity,
            itemCount,
            basePrice,
            unitPrice,
            totalPrice,
            currency?.QualifiedId ?? "",
            remaining ?? -1m,
            speakerId,
            speakerFaction,
            roamingPartyId,
            attitude,
            EffectiveMerchantCash(shop, session),
            session.Markup ?? 1m,
            EffectiveSellRate(shop, session),
            target,
            SerializeSessionJson(session));

        CampaignContext context = new(runner, dice, facts);
        bool claimed = Rules.Domains.TryAsk(RpgHooks.ShopTransaction, context, query, out ShopTransactionAnswer? answer);
        if (!claimed)
        {
            return false;
        }

        if (answer is null)
        {
            abortedByFailure = true;
            return false;
        }

        if (string.IsNullOrWhiteSpace(answer.DecisionJson))
        {
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(answer.DecisionJson);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                facts.Add(new RefusedFact("shop.transaction returned an invalid JSON payload; expected an object."));
                abortedByFailure = true;
                return false;
            }

            Dictionary<string, Value>? dataUpdates = null;
            if (root.TryGetProperty("data", out JsonElement dataEl) && dataEl.ValueKind == JsonValueKind.Object)
            {
                dataUpdates = new Dictionary<string, Value>(StringComparer.Ordinal);
                foreach (JsonProperty prop in dataEl.EnumerateObject())
                {
                    if (TryReadScalarValue(prop.Value, out Value val))
                    {
                        dataUpdates[prop.Name] = val;
                    }
                }
            }

            bool hasCash = root.TryGetProperty("merchant_cash", out JsonElement cashEl);
            decimal? cashVal = hasCash && cashEl.ValueKind == JsonValueKind.Number && cashEl.TryGetDecimal(out decimal c) && c >= 0m ? c : null;

            bool hasMarkup = root.TryGetProperty("markup", out JsonElement markupEl);
            decimal? markupVal = hasMarkup && markupEl.ValueKind == JsonValueKind.Number && markupEl.TryGetDecimal(out decimal m) && m >= 0m ? m : null;

            bool hasSellRate = root.TryGetProperty("sell_rate", out JsonElement sellEl);
            decimal? sellVal = hasSellRate && sellEl.ValueKind == JsonValueKind.Number && sellEl.TryGetDecimal(out decimal sr) && sr >= 0m ? sr : null;

            bool hasGreeting = root.TryGetProperty("greeting", out JsonElement greetEl);
            string? greetingVal = hasGreeting && greetEl.ValueKind == JsonValueKind.String ? greetEl.GetString() : null;

            decision = new ShopTransactionDecision(
                Handled: root.TryGetProperty("handled", out JsonElement hEl) && hEl.ValueKind == JsonValueKind.True,
                Allow: root.TryGetProperty("allow", out JsonElement aEl) && (aEl.ValueKind == JsonValueKind.True || aEl.ValueKind == JsonValueKind.False) ? aEl.GetBoolean() : null,
                Reason: root.TryGetProperty("reason", out JsonElement rEl) && rEl.ValueKind == JsonValueKind.String ? rEl.GetString() : null,
                Payer: ReadFlexibleToken(root, "payer"),
                Recipient: ReadFlexibleToken(root, "recipient"),
                UnitPrice: root.TryGetProperty("unit_price", out JsonElement upEl) && upEl.ValueKind == JsonValueKind.Number && upEl.TryGetDecimal(out decimal up) && up >= 0m ? up : null,
                TotalPrice: root.TryGetProperty("total_price", out JsonElement tpEl) && tpEl.ValueKind == JsonValueKind.Number && tpEl.TryGetDecimal(out decimal tp) && tp >= 0m ? tp : null,
                Currency: root.TryGetProperty("currency", out JsonElement curEl) && curEl.ValueKind == JsonValueKind.String ? curEl.GetString() : null,
                HasMerchantCash: hasCash,
                MerchantCash: cashVal,
                HasMarkup: hasMarkup,
                Markup: markupVal,
                HasSellRate: hasSellRate,
                SellRate: sellVal,
                HasGreeting: hasGreeting,
                Greeting: greetingVal,
                DataUpdates: dataUpdates,
                Succeeded: root.TryGetProperty("succeeded", out JsonElement sucEl) && (sucEl.ValueKind == JsonValueKind.True || sucEl.ValueKind == JsonValueKind.False) ? sucEl.GetBoolean() : null,
                CloseShop: root.TryGetProperty("close_shop", out JsonElement closeEl) && closeEl.ValueKind == JsonValueKind.True,
                Message: root.TryGetProperty("message", out JsonElement msgEl) && msgEl.ValueKind == JsonValueKind.String ? msgEl.GetString() : null);

            return true;
        }
        catch (JsonException ex)
        {
            facts.Add(new RefusedFact($"shop.transaction returned invalid JSON: {ex.Message}"));
            abortedByFailure = true;
            return false;
        }
    }

    private static string? ReadFlexibleToken(JsonElement obj, string prop)
    {
        if (!obj.TryGetProperty(prop, out JsonElement el))
        {
            return null;
        }

        if (el.ValueKind == JsonValueKind.String)
        {
            return el.GetString();
        }

        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int num))
        {
            return num.ToString(CultureInfo.InvariantCulture);
        }

        return null;
    }

    private static void ApplyDecisionSessionUpdates(ShopSession session, ShopTransactionDecision decision)
    {
        if (decision.HasMerchantCash)
        {
            session.Cash = decision.MerchantCash;
        }

        if (decision.HasMarkup)
        {
            session.Markup = decision.Markup;
        }

        if (decision.HasSellRate)
        {
            session.SellRate = decision.SellRate;
        }

        if (decision.HasGreeting)
        {
            session.Greeting = decision.Greeting;
        }

        if (decision.DataUpdates is not null)
        {
            foreach ((string k, Value v) in decision.DataUpdates)
            {
                session.Data[k] = v;
            }
        }
    }

    private IReadOnlyList<Character> ResolvePayerPool(string? payerSpec, Character? actingMember, out string payerLabel)
    {
        if (string.IsNullOrWhiteSpace(payerSpec) || string.Equals(payerSpec, "party", StringComparison.OrdinalIgnoreCase))
        {
            payerLabel = "the party";
            return State.Party;
        }

        if (string.Equals(payerSpec, "member", StringComparison.OrdinalIgnoreCase))
        {
            Character? chosen = actingMember ?? State.Party.FirstOrDefault();
            if (chosen is not null)
            {
                payerLabel = chosen.Name;
                return [chosen];
            }

            payerLabel = "the party";
            return State.Party;
        }

        Character? explicitMember = ResolveMember(payerSpec);
        if (explicitMember is not null)
        {
            payerLabel = explicitMember.Name;
            return [explicitMember];
        }

        payerLabel = "the party";
        return State.Party;
    }

    private Character? ResolveRecipient(string? recipientSpec, Character? actingMember, bool individualPayer)
    {
        if (string.IsNullOrWhiteSpace(recipientSpec))
        {
            return individualPayer ? actingMember : null;
        }

        if (string.Equals(recipientSpec, "shared", StringComparison.OrdinalIgnoreCase)
            || string.Equals(recipientSpec, "party", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (string.Equals(recipientSpec, "member", StringComparison.OrdinalIgnoreCase))
        {
            return actingMember ?? State.Party.FirstOrDefault();
        }

        return ResolveMember(recipientSpec) ?? actingMember;
    }

    private bool CanPayersAfford(Definition shop, IReadOnlyList<Character> payers, string payerLabel, string itemLabel, Definition currency, decimal price, List<PlayFact> facts)
    {
        bool canPay = CampaignRunner.Located(shop, "$", () => CurrencyLedger.CanPay(payers, currency.Id, price, Rules.CurrencyExchange));
        if (payers.Count == 0 || !canPay)
        {
            decimal balance = CampaignRunner.Located(shop, "$", () => CurrencyLedger.EquivalentTotal(payers, currency.Id, Rules.CurrencyExchange));
            facts.Add(new RefusedFact($"{itemLabel} costs {CampaignRunner.Fact(price)} {currency.Name.ToLowerInvariant()}; {payerLabel} has {CampaignRunner.Fact(balance)}."));
            return false;
        }

        return true;
    }

    internal void GiveToMerchant(int number, int member, DiceRoller dice, List<PlayFact> facts)
    {
        if (Opened.Open is not Definition shop)
        {
            facts.Add(new RefusedFact("there is no shop open."));
            return;
        }

        List<(ShopOffer Offer, Held Held)> carried = Carried();
        if (number < 1 || number > carried.Count || State.Party.Count == 0)
        {
            facts.Add(new RefusedFact($"{number} is not a carried item; use status to see carried item numbers."));
            return;
        }

        (ShopOffer offer, Held held) = carried[number - 1];
        GiveResolved(shop, offer, held, ResolveMember(null, member), dice, facts);
    }

    internal void GivePlaceToMerchant(string placeKey, string? memberToken, DiceRoller dice, List<PlayFact> facts)
    {
        if (Opened.Open is not Definition shop)
        {
            facts.Add(new RefusedFact("there is no shop open."));
            return;
        }

        List<(ShopOffer Offer, Held Held)> carried = Carried();
        int idx = carried.FindIndex(entry => string.Equals(entry.Held.Place?.Key, placeKey, StringComparison.Ordinal));
        if (idx < 0)
        {
            facts.Add(new RefusedFact($"'{placeKey}' is not a carried item."));
            return;
        }

        (ShopOffer offer, Held held) = carried[idx];
        GiveResolved(shop, offer, held, ResolveMember(memberToken), dice, facts);
    }

    private void GiveResolved(Definition shop, ShopOffer offer, Held held, Character? actingMember, DiceRoller dice, List<PlayFact> facts)
    {
        ShopSession session = CurrentOrEmptySession(shop);
        Character? giver = actingMember
            ?? (!string.IsNullOrWhiteSpace(held.Holder) ? ResolveMember(held.Holder) : State.Party.FirstOrDefault());

        decimal basePrice = checked(ItemCost(held.Item) * held.Copy.Count);
        bool hooked = TryAskTransactionHook(
            shop, session, "give", giver, giver is not null ? "member" : "party",
            held.Item, held.Place?.Key ?? "", "", 1, held.Copy.Count,
            basePrice, 0m, 0m, offer.Currency, null, "", dice, facts,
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
                facts.Add(new RefusedFact(string.IsNullOrWhiteSpace(decision.Reason) ? "the merchant refuses the gift." : decision.Reason!));
                if (decision.CloseShop)
                {
                    Opened.Open = null;
                    ClearSession();
                }

                return;
            }
        }

        if (held.IsEquipped && held.Copy.Cursed)
        {
            facts.Add(new RefusedFact($"{held.Copy.DisplayName} is cursed and cannot be removed."));
            return;
        }

        held.Take();
        if (decision is not null)
        {
            ApplyDecisionSessionUpdates(session, decision);
        }

        facts.Add(new TextFact(!string.IsNullOrWhiteSpace(decision?.Message)
            ? decision!.Message!
            : $"{giver?.Name ?? "The party"} gives {offer.DisplayName ?? offer.Item.Name} to the merchant."));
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

    internal void PoolGold(string? currencyToken, int memberIndex, DiceRoller dice, List<PlayFact> facts)
    {
        if (Opened.Open is not Definition shop)
        {
            facts.Add(new RefusedFact("there is no shop open."));
            return;
        }

        if (State.Party.Count == 0)
        {
            facts.Add(new RefusedFact("there is no active party to pool currency."));
            return;
        }

        Character targetMember = ResolveMember(null, memberIndex) ?? State.Party[0];
        Definition? chosenCurrency = !string.IsNullOrWhiteSpace(currencyToken) ? ResolveCurrency(currencyToken!) : null;
        if (!string.IsNullOrWhiteSpace(currencyToken) && chosenCurrency is null)
        {
            facts.Add(new RefusedFact($"'{currencyToken}' is not a known currency."));
            return;
        }

        List<Definition> currencies = chosenCurrency is not null
            ? [chosenCurrency]
            : Rules.Currencies.Values.OrderBy(c => c.Id, StringComparer.Ordinal).ToList();
        decimal totalBefore = currencies.Sum(c => CurrencyLedger.Total(State.Party, c.Id));

        ShopSession session = CurrentOrEmptySession(shop);
        bool hooked = TryAskTransactionHook(
            shop, session, "pool", targetMember, "member",
            null, "", "", 1, 1,
            totalBefore, totalBefore, totalBefore, chosenCurrency ?? currencies.FirstOrDefault(), null,
            chosenCurrency?.QualifiedId ?? "", dice, facts,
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
                facts.Add(new RefusedFact(string.IsNullOrWhiteSpace(decision.Reason) ? "cannot pool currency right now." : decision.Reason!));
                if (decision.CloseShop)
                {
                    Opened.Open = null;
                    ClearSession();
                }

                return;
            }

            if (!string.IsNullOrWhiteSpace(decision.Recipient) && ResolveMember(decision.Recipient) is Character overrideTarget)
            {
                targetMember = overrideTarget;
            }
            else if (!string.IsNullOrWhiteSpace(decision.Payer) && ResolveMember(decision.Payer) is Character overridePayer)
            {
                targetMember = overridePayer;
            }

            if (!string.IsNullOrWhiteSpace(decision.Currency) && ResolveCurrency(decision.Currency) is Definition overrideCurr)
            {
                currencies = [overrideCurr];
            }
        }

        List<string> summary = [];
        foreach (Definition curr in currencies)
        {
            decimal moved = 0m;
            foreach (Character donor in State.Party)
            {
                if (ReferenceEquals(donor, targetMember))
                {
                    continue;
                }

                decimal bal = donor.Balances.GetValueOrDefault(curr.Id);
                if (bal > 0m)
                {
                    donor.Balances[curr.Id] = 0m;
                    moved = checked(moved + bal);
                }
            }

            if (moved > 0m)
            {
                targetMember.Balances[curr.Id] = checked(targetMember.Balances.GetValueOrDefault(curr.Id) + moved);
                summary.Add($"{CampaignRunner.Fact(targetMember.Balances[curr.Id])} {curr.Name.ToLowerInvariant()}");
            }
        }

        if (decision is not null)
        {
            ApplyDecisionSessionUpdates(session, decision);
        }

        if (!string.IsNullOrWhiteSpace(decision?.Message))
        {
            facts.Add(new TextFact(decision!.Message!));
        }
        else if (summary.Count > 0)
        {
            facts.Add(new TextFact($"The party pools currency onto {targetMember.Name} ({string.Join(", ", summary)})."));
        }
        else
        {
            facts.Add(new TextFact($"{targetMember.Name} already holds all pooled party currency."));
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

    internal void Negotiate(string target, int memberIndex, DiceRoller dice, List<PlayFact> facts)
    {
        if (Opened.Open is not Definition shop)
        {
            facts.Add(new RefusedFact("there is no shop open."));
            return;
        }

        ShopSession session = CurrentOrEmptySession(shop);
        Character? actor = ResolveMember(null, memberIndex) ?? State.Party.FirstOrDefault();
        bool hooked = TryAskTransactionHook(
            shop, session, "negotiate", actor, actor is not null ? "member" : "party",
            null, "", "", 1, 1,
            0m, 0m, 0m, null, null, target, dice, facts,
            out ShopTransactionDecision? decision, out bool aborted);
        if (aborted)
        {
            return;
        }

        if (!hooked || decision is null)
        {
            facts.Add(new RefusedFact("this merchant is not open to haggling."));
            return;
        }

        ApplyDecisionSessionUpdates(session, decision);
        if (decision.Allow == false)
        {
            facts.Add(new RefusedFact(string.IsNullOrWhiteSpace(decision.Reason) ? "the merchant refuses your offer." : decision.Reason!));
            if (decision.CloseShop)
            {
                Opened.Open = null;
                ClearSession();
            }

            return;
        }

        if (!string.IsNullOrWhiteSpace(decision.Message))
        {
            facts.Add(new TextFact(decision.Message!));
        }
        else
        {
            facts.Add(new TextFact($"{actor?.Name ?? "The party"} negotiates with the merchant."));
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
    }

    internal void RunService(
        string action,
        string? memberToken,
        string? offerHandle,
        string? placeKey,
        int quantity,
        string? target,
        DiceRoller dice,
        List<PlayFact> facts)
    {
        if (Opened.Open is not Definition shop)
        {
            facts.Add(new RefusedFact("there is no shop open."));
            return;
        }

        string act = action.Trim().ToLowerInvariant();
        if (act == "buy" && !string.IsNullOrWhiteSpace(offerHandle))
        {
            BuyOffer(offerHandle!, facts, quantity, memberToken, payerOverride: null, recipientOverride: null, dice: dice);
            return;
        }

        if (act == "sell" && !string.IsNullOrWhiteSpace(placeKey))
        {
            SellPlace(placeKey!, facts, memberToken, payerOverride: null, dice: dice);
            return;
        }

        if (act == "give" && !string.IsNullOrWhiteSpace(placeKey))
        {
            GivePlaceToMerchant(placeKey!, memberToken, dice, facts);
            return;
        }

        if (act == "pool")
        {
            Character? resolved = ResolveMember(memberToken);
            int idx = resolved is not null ? State.Party.IndexOf(resolved) + 1 : 1;
            PoolGold(target, idx, dice, facts);
            return;
        }

        if (act == "negotiate")
        {
            Character? resolved = ResolveMember(memberToken);
            int idx = resolved is not null ? State.Party.IndexOf(resolved) + 1 : 1;
            Negotiate(target ?? "", idx, dice, facts);
            return;
        }

        if (act is "pilfer" or "steal" && !string.IsNullOrWhiteSpace(offerHandle))
        {
            Character? resolved = ResolveMember(memberToken);
            int idx = resolved is not null ? State.Party.IndexOf(resolved) + 1 : 1;
            StealOffer(offerHandle!, idx, dice, facts);
            return;
        }

        ShopSession session = CurrentOrEmptySession(shop);
        Character? actor = ResolveMember(memberToken) ?? State.Party.FirstOrDefault();
        bool hooked = TryAskTransactionHook(
            shop, session, act, actor, actor is not null ? "member" : "party",
            null, placeKey ?? "", offerHandle ?? "", Math.Max(1, quantity), 1,
            0m, 0m, 0m, null, null, target ?? "", dice, facts,
            out ShopTransactionDecision? decision, out bool aborted);
        if (aborted)
        {
            return;
        }

        if (!hooked || decision is null)
        {
            facts.Add(new RefusedFact($"this shop does not offer '{action}'."));
            return;
        }

        ApplyDecisionSessionUpdates(session, decision);
        if (decision.Allow == false)
        {
            facts.Add(new RefusedFact(string.IsNullOrWhiteSpace(decision.Reason) ? "the merchant refuses." : decision.Reason!));
            if (decision.CloseShop)
            {
                Opened.Open = null;
                ClearSession();
            }

            return;
        }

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
    }
}
