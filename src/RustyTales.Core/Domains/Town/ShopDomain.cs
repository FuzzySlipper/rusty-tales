using RustyTales.Kernel.Modules;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Kernel.Scripts;
using RustyTales.Sdk;
using RustyTales.Sdk.Simulations;

namespace RustyTales.Core.Domains;

/// <summary>
/// The shop: an event kind that opens it, buy, sell, identify and uncurse
/// while it is open, the open shop saved in its section, and its fact.
/// </summary>
public sealed class ShopDomain : ITalesDomain
{
    /// <summary>The open shop, saved.</summary>
    public static ShopSection Section { get; } = new();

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
            new("identify_cost", new ExpressionKind(ExprType.Number, Roots.Campaign | Roots.Area | Roots.Item), false, "Optional fixed or expression fee charged to identify an unidentified carried/equipped item (overrides identify_fraction when present; e.g. \"100\" or \"max(50, item.cost * 0.1)\")."),
            new("uncurse_fraction", new NumberKind(), false, "Optional fraction of an item's cost (from 0 to 1) charged to uncurse a cursed carried/equipped item via `uncurse <n>`."),
            new("uncurse_cost", new ExpressionKind(ExprType.Number, Roots.Campaign | Roots.Area | Roots.Item), false, "Optional fixed or expression fee charged to uncurse a cursed carried/equipped item (overrides uncurse_fraction when present)."),
            new("repair_fraction", new NumberKind(), false, "Optional fraction of an item's cost (from 0 to 1) charged to repair a broken/damaged carried or equipped item via `repair <n>`."),
            new("repair_cost", new ExpressionKind(ExprType.Number, Roots.Campaign | Roots.Area | Roots.Item), false, "Optional fixed or expression fee charged to repair a broken/damaged carried or equipped item (overrides repair_fraction when present)."),
            new("service_currency", new ReferenceKind("currency"), false, "Optional currency charged for identify, uncurse, and repair services (defaults to each item's declared currency)."),
            new("repair_state", new TextKind(), false, "Optional per-copy item_state key representing damage/breakage (default \"broken\": true -> false; numeric keys restore to the item's declared start value)."),
            new("restock_days", new NumberKind(), false, "Optional positive number of campaign days between automatic stock and buying-cash refreshes, counted from the start of the game: 7 restocks on days 7, 14 and 21."),
            new("owner", new TextKind(), false, "Optional owner of this shop's stock (for example \"character:camp.hall.smith\" or \"faction:britain\"). Purchased items transfer ownership to \"party\"; stolen items retain this owner."),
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

    /// <summary><c>{ "op": "buy_offer", "offer": "shop:town:armory:0", "quantity": 1 }</c>.</summary>
    public static DefinitionType BuyOfferOp { get; } = new(
        "buy_offer",
        "Purchases one or more copies of a specific open-shop stock offer addressed by its opaque offer handle (authored or dynamic), optionally selecting an individual paying/receiving member.",
        [
            new("offer", new TextKind(), true, "Opaque stock offer handle returned by shop_offers() or the shop slice (for example \"shop:town:armory:0\" or \"shop:town:armory:dyn:0\")."),
            new("quantity", new IntegerKind(), false, "Number of copies to purchase (>= 1; default 1)."),
            new("member", new TextKind(), false, "Optional acting party member, by character ID."),
            new("payer", new TextKind(), false, "Optional payer override: \"party\", \"member\", or a party member's character ID."),
            new("recipient", new TextKind(), false, "Optional pack recipient override when per-member packs are enabled: \"shared\", \"member\", or a party member's character ID."),
        ],
        """{ "op": "buy_offer", "offer": "shop:town:armory:0", "quantity": 1, "member": "ada.1" }""");

    /// <summary><c>{ "op": "sell_item", "place": "stash:party.1:2" }</c>.</summary>
    public static DefinitionType SellItemOp { get; } = new(
        "sell_item",
        "Sells a specific carried item copy addressed by its opaque place string to the currently open shop, optionally crediting an individual member.",
        [
            new("place", new TextKind(), true, "Opaque EntityPlace key returned by pack/party/shop reads (for example \"stash:party.1:2\")."),
            new("member", new TextKind(), false, "Optional acting party member, by character ID."),
            new("payer", new TextKind(), false, "Optional proceeds recipient override: \"party\", \"member\", or a party member's character ID."),
        ],
        """{ "op": "sell_item", "place": "stash:party.1:2", "member": "ada.1" }""");

    /// <summary><c>{ "op": "set_shop_session", "cash": 500, "markup": 1.15 }</c>.</summary>
    public static DefinitionType SetShopSessionOp { get; } = new(
        "set_shop_session",
        "Mutates the transient per-interaction state of the currently open shop (cash, markup, sell_rate, greeting, scalar data map, dynamic stock array, or refresh_stock). Cleared automatically when the shop closes.",
        [
            new("cash", new OrNullKind(new NumberKind()), false, "Transient merchant buying cash for this interaction (or null to clear override)."),
            new("markup", new OrNullKind(new NumberKind()), false, "Transient merchant buy price multiplier for this interaction (or null to clear override)."),
            new("sell_rate", new OrNullKind(new NumberKind()), false, "Transient merchant sell fraction for this interaction (or null to clear override)."),
            new("greeting", new OrNullKind(new TextKind()), false, "Transient greeting text override for this interaction (or null to clear override)."),
            new("data", new JsonObjectKind(), false, "Transient scalar key-value entries merged into the shop session data map (null removes a key)."),
            new("stock", new OrNullKind(new ListKind(new JsonObjectKind())), false, "Optional replacement dynamic stock row array (or null to revert to authored shop.items)."),
            new("refresh_stock", new BooleanKind(), false, "When true, re-invokes shop.stock to rebuild the dynamic stock list."),
        ],
        """{ "op": "set_shop_session", "cash": 500, "markup": 0.9 }""");

    /// <summary><c>{ "op": "shop_service", "action": "negotiate", "member": "ada.1", "target": "discount" }</c>.</summary>
    public static DefinitionType ShopServiceOp { get; } = new(
        "shop_service",
        "Runs an open-shop commerce service (buy, sell, give, pool, negotiate, pilfer, or a custom action) through the shop.transaction hook and deterministic settlement pipeline.",
        [
            new("action", new TextKind(), true, "Service action name (buy, sell, give, pool, negotiate, pilfer, or custom action)."),
            new("member", new TextKind(), false, "Optional acting party member, by character ID."),
            new("offer", new TextKind(), false, "Optional opaque stock offer handle for buy/pilfer."),
            new("place", new TextKind(), false, "Optional opaque EntityPlace key for sell/give."),
            new("quantity", new IntegerKind(), false, "Optional quantity (>= 1; default 1)."),
            new("target", new TextKind(), false, "Optional target/currency/argument string for negotiate, pool, or custom services."),
        ],
        """{ "op": "shop_service", "action": "negotiate", "member": "ada.1", "target": "discount" }""");

    public static ScriptRecord ShopStockOfferInfo { get; } = new(
        "ShopStockOfferInfo",
        "One stock offer currently available in the open shop, with its stable opaque offer handle.",
        [
            new("number", ExprType.Number, "1-based display number in the current shop listing."),
            new("offer", ExprType.Text, "Opaque offer handle passed to op({ op: \"buy_offer\", offer }) so the selected offer stays fixed across multi-copy purchases."),
            new("item", ExprType.Text, "Qualified ID of the offered item definition."),
            new("name", ExprType.Text, "Display name of the offered item."),
            new("price", ExprType.Number, "Current unit buy price."),
            new("currency", ExprType.Text, "Qualified ID of the currency."),
            new("remaining", ExprType.Number, "Remaining stock count, or null when unlimited.", Nullable: true),
            new("count", ExprType.Number, "Stack/bundle count stamped onto each purchased copy (>= 1)."),
            new("identified", ExprType.Boolean, "Whether the offered copy is identified."),
            new("cursed", ExprType.Boolean, "Whether the offered copy is cursed."),
            new("charges", ExprType.Number, "Explicit charges on the offered copy, or null.", Nullable: true),
            ScriptField.ScalarMap("state", "Optional per-copy item_state entries stamped onto purchased copies."),
        ]);

    public static ScriptRecord ShopCarriedOfferInfo { get; } = new(
        "ShopCarriedOfferInfo",
        "One carried item copy priced by the open shop, with its opaque EntityPlace handle, display location, and full per-copy item_state.",
        [
            new("number", ExprType.Number, "1-based display number in the current sell listing."),
            new("place", ExprType.Text, "Opaque EntityPlace key of this carried copy (pass to sell_item, take_item, transfer_item, set_item_state)."),
            new("cell", ExprType.Number, "1-based pack/container slot number, or null for worn items.", Nullable: true),
            new("slot", ExprType.Text, "Equipment slot ID for worn items, or null otherwise.", Nullable: true),
            new("slot_position", ExprType.Number, "1-based position within the equipment slot for worn items, or null otherwise.", Nullable: true),
            new("item", ExprType.Text, "Qualified ID of the item definition."),
            new("name", ExprType.Text, "Display name of this copy."),
            new("holder", ExprType.Text, "Member name holding the copy, or null for the shared pack.", Nullable: true),
            new("owner", ExprType.Text, "Owner stamp on this copy, or null.", Nullable: true),
            new("price", ExprType.Number, "Current unit sell price."),
            new("currency", ExprType.Text, "Qualified ID of the currency."),
            new("sellable", ExprType.Boolean, "True when the shop accepts this copy."),
            new("refusal_reason", ExprType.Text, "Why the shop refuses to buy this copy, or null.", Nullable: true),
            new("identified", ExprType.Boolean, "Whether this copy is identified."),
            new("cursed", ExprType.Boolean, "Whether this copy is known to be cursed."),
            new("charges", ExprType.Number, "Remaining charges when identified and charged, or null.", Nullable: true),
            new("count", ExprType.Number, "Stack/bundle count carried on this copy (>= 1)."),
            new("needs_repair", ExprType.Boolean, "True when this copy currently needs repair."),
            new("identify_price", ExprType.Number, "Fee to identify this copy in the open shop, or null when not applicable.", Nullable: true),
            new("uncurse_price", ExprType.Number, "Fee to uncurse this copy in the open shop, or null when not applicable.", Nullable: true),
            new("repair_price", ExprType.Number, "Fee to repair this copy in the open shop, or null when not applicable.", Nullable: true),
            new("service_currency", ExprType.Text, "Qualified ID of the currency used for shop services on this copy, or null.", Nullable: true),
            new("tags", ExprType.Text, "Tags declared on the item.", List: true),
            ScriptField.ScalarMap("state", "Full per-copy item_state map carried by this copy."),
        ]);

    public static ScriptRecord AppraiseInfo { get; } = new(
        "AppraiseInfo",
        "Appraisal quote for one carried/equipped item copy (base cost, currency, and—when a shop is open—sell offer and identify/uncurse/repair service fees).",
        [
            new("place", ExprType.Text, "Opaque EntityPlace handle of the appraised copy."),
            new("item", ExprType.Text, "Qualified ID of the item definition."),
            new("name", ExprType.Text, "Display name of this copy."),
            new("identified", ExprType.Boolean, "Whether this copy is identified."),
            new("cursed", ExprType.Boolean, "Whether this copy is known to be cursed."),
            new("charges", ExprType.Number, "Remaining charges when identified and charged, or null.", Nullable: true),
            new("count", ExprType.Number, "Stack count of this copy (>= 1)."),
            new("cost", ExprType.Number, "Base unit cost of this copy."),
            new("currency", ExprType.Text, "Qualified ID of the item's declared currency."),
            new("sell_price", ExprType.Number, "Open shop sell offer for this copy, or null when no shop is open.", Nullable: true),
            new("sell_currency", ExprType.Text, "Qualified ID of the open shop's buying currency for this copy, or null.", Nullable: true),
            new("sellable", ExprType.Boolean, "True when the open shop accepts this copy for sale."),
            new("refusal_reason", ExprType.Text, "Why the open shop refuses to buy this copy, or null.", Nullable: true),
            new("needs_repair", ExprType.Boolean, "True when this copy needs repair according to the open shop."),
            new("identify_price", ExprType.Number, "Open shop fee to identify this copy, or null.", Nullable: true),
            new("uncurse_price", ExprType.Number, "Open shop fee to uncurse this copy, or null.", Nullable: true),
            new("repair_price", ExprType.Number, "Open shop fee to repair this copy, or null.", Nullable: true),
            new("service_currency", ExprType.Text, "Qualified ID of the currency charged for open shop services, or null.", Nullable: true),
        ]);

    public static ScriptRecord ShopSessionInfo { get; } = new(
        "ShopSessionInfo",
        "Transient per-interaction merchant state for the currently open shop (cleared when the shop closes; never persisted to character records).",
        [
            new("shop", ExprType.Text, "Qualified ID of the open shop event."),
            new("greeting", ExprType.Text, "Transient greeting override, or null.", Nullable: true),
            new("cash", ExprType.Number, "Transient merchant cash override, or null.", Nullable: true),
            new("markup", ExprType.Number, "Transient buy markup override, or null.", Nullable: true),
            new("sell_rate", ExprType.Number, "Transient sell fraction override, or null.", Nullable: true),
            new("dynamic_stock", ExprType.Boolean, "True when this interaction's stock list was populated dynamically by shop.stock or set_shop_session."),
            new("speaker_id", ExprType.Text, "Active speaker ID, or \"\"."),
            new("speaker_name", ExprType.Text, "Active speaker name, or \"\"."),
            new("speaker_faction", ExprType.Text, "Active speaker faction, or \"\"."),
            new("speaker_party", ExprType.Text, "ID of the party the speaker is in, or \"\"."),
            new("attitude", ExprType.Number, "Active speaker's dialogue attitude."),
            ScriptField.ScalarMap("data", "Transient per-interaction scalar data map."),
        ]);

    public static ScriptRecord ShopOffersInfo { get; } = new(
        "ShopOffersInfo",
        "Current open shop stock offers (with offer handles) and carried items (with EntityPlace handles).",
        [
            new("shop", ExprType.Text, "Qualified ID of the open shop event."),
            ScriptField.RecordOf("stock", ShopStockOfferInfo, "Currently offered shop stock.", list: true),
            ScriptField.RecordOf("carried", ShopCarriedOfferInfo, "Carried item copies priced for sale.", list: true),
        ]);

    /// <summary>One group for each shop with <c>restock_days</c>, which wakes when the shop restocks.</summary>
    private static Simulation Restock { get; } = new("shop:restock", ScriptRecordType.Empty, null, WakeRestock, StartRestocking);

    public string Id => "shop";

    public string Description => "Shops: the shop event kind, buy, sell, identify and uncurse while one is open, and the open shop in saves.";

    /// <summary>The open shop of a running campaign.</summary>
    public static OpenShop StateOf(DomainState state) => state.Get(Section);

    public void Register(DomainRegistration domain)
    {
        domain.Kind(new DefinitionKind("event", Kind, Open));
        domain.StateSection(Section);
        domain.SetCheck("event.shop", Check);
        domain.Command(new BuyCommand());
        domain.Command(new SellCommand());
        domain.Command(new NegotiateCommand());
        domain.Command(new IdentifyCommand());
        domain.Command(new UncurseCommand());
        domain.Command(new RepairCommand());
        domain.Command(new AppraiseCommand());
        domain.Command(new StealCommand("steal"));
        domain.Command(new StealCommand("pilfer"));
        domain.Gate(new CommandGate(
            "shop",
            "Shop",
            ["buy", "sell", "give", "pool", "negotiate", "identify", "uncurse", "repair", "appraise", "steal", "pilfer"],
            Refusal,
            state => StateOf(state).Open,
            state =>
            {
                OpenShop openState = StateOf(state);
                openState.Open = null;
                openState.Session = null;
            },
            Leave,
            context => Show(CampaignContext.Of(context))));
        domain.Fact("shop", "What an open shop sells, at what price and how many are left, and what it would pay for the party's items.");
        domain.Fact("item_repaired", "An open shop repaired a damaged or broken carried/equipped item.");
        domain.Fact("shop_theft", "A party member attempted to steal stock from an open shop.");
        domain.Fact("appraise", "Appraisal quotes for one or all carried items in an open shop.");
        domain.ProjectionSlice(new ProjectionSlice(
            "shop",
            context => ProjectShop(CampaignContext.Of(context)),
            ScriptType: "{ readonly text: string; readonly balances: Readonly<Record<string, number>>; readonly stock: readonly ({ readonly number: number; readonly id: string; readonly name: string; readonly kind: string; readonly weight: number; readonly tags: readonly string[]; readonly effects: readonly string[]; readonly description: string | null; readonly price: number; readonly currency: string; readonly holder: string | null; readonly remaining: number | null; readonly sellable: boolean; readonly refusalReason: string | null; readonly identified: boolean; readonly cursed: boolean; readonly charges: number | null; readonly count: number; readonly needsRepair: boolean; readonly identifyPrice: number | null; readonly uncursePrice: number | null; readonly repairPrice: number | null; readonly serviceCurrency: string | null; readonly offer: string | null; readonly place: string | null; readonly cell: number | null; readonly slot: string | null; readonly slot_position: number | null; readonly owner: string | null; readonly state: Readonly<Record<string, string | number | boolean>> | null; })[]; readonly carried: readonly ({ readonly number: number; readonly id: string; readonly name: string; readonly kind: string; readonly weight: number; readonly tags: readonly string[]; readonly effects: readonly string[]; readonly description: string | null; readonly price: number; readonly currency: string; readonly holder: string | null; readonly remaining: number | null; readonly sellable: boolean; readonly refusalReason: string | null; readonly identified: boolean; readonly cursed: boolean; readonly charges: number | null; readonly count: number; readonly needsRepair: boolean; readonly identifyPrice: number | null; readonly uncursePrice: number | null; readonly repairPrice: number | null; readonly serviceCurrency: string | null; readonly offer: string | null; readonly place: string | null; readonly cell: number | null; readonly slot: string | null; readonly slot_position: number | null; readonly owner: string | null; readonly state: Readonly<Record<string, string | number | boolean>> | null; })[]; readonly buyingCurrency: string | null; readonly buyingMaxValue: number | null; readonly merchantCash: number | null; readonly markup: number | null; readonly sellRate: number | null; readonly canIdentify: boolean; readonly canUncurse: boolean; readonly canRepair: boolean; readonly canSteal: boolean; } | null"));
        domain.Simulation(Restock);
        domain.ScriptOperation(new ScriptOperation(BuyOfferOp, ApplyBuyOffer));
        domain.ScriptOperation(new ScriptOperation(SellItemOp, ApplySellItem));
        domain.ScriptOperation(new ScriptOperation(SetShopSessionOp, ApplySetShopSession));
        domain.ScriptOperation(new ScriptOperation(ShopServiceOp, ApplyShopService));
        domain.ScriptQuery(new ScriptQuery(
            "shop_offers",
            "Returns the currently open shop's stock offers (each with a stable opaque offer handle for buy_offer) and carried items (each with an opaque place handle for sell_item/take_item/transfer_item), or null when no shop is open.",
            [],
            ScriptField.RecordOf("offers", ShopOffersInfo, "Open shop offers and carried items, or null.", nullable: true),
            (context, _) => QueryShopOffers(CampaignContext.Of(context))));
        domain.ScriptQuery(new ScriptQuery(
            "shop_session",
            "Returns the transient per-interaction merchant session state for the currently open shop (cash, markup, sell_rate, greeting, speaker identity, and scalar data), or null when no shop is open.",
            [],
            ScriptField.RecordOf("session", ShopSessionInfo, "Transient merchant session state, or null.", nullable: true),
            (context, _) => QueryShopSession(CampaignContext.Of(context))));
        domain.ScriptQuery(new ScriptQuery(
            "appraise_item",
            "Appraises one item copy addressed by its opaque EntityPlace handle, returning base cost/currency and (when a shop is open) sell price and identify/uncurse/repair service fees, or null if not found.",
            [("place", ExprType.Text)],
            ScriptField.RecordOf("appraisal", AppraiseInfo, "Item appraisal quote, or null if place is empty.", nullable: true),
            (context, args) => QueryAppraiseItem(CampaignContext.Of(context), args[0].Text)));
    }

    private static JsonNode? ProjectShop(CampaignContext campaign)
    {
        if (campaign.Runner.Shop.Snapshot() is not ShopFact shop)
        {
            return null;
        }

        JsonObject balances = [];
        foreach ((Definition currency, decimal amount) in shop.Balances)
        {
            balances[currency.QualifiedId] = amount;
        }

        return new JsonObject
        {
            ["text"] = shop.Text,
            ["balances"] = balances,
            ["stock"] = ProjectShopOffers(campaign.Rules, shop.Stock),
            ["carried"] = ProjectShopOffers(campaign.Rules, shop.Carried),
            ["buyingCurrency"] = shop.BuyingCurrency?.QualifiedId,
            ["buyingMaxValue"] = shop.MaxBuyValue,
            ["merchantCash"] = shop.MerchantCash,
            ["markup"] = shop.Markup,
            ["sellRate"] = shop.SellRate,
            ["canIdentify"] = shop.CanIdentify,
            ["canUncurse"] = shop.CanUncurse,
            ["canRepair"] = shop.CanRepair,
            ["canSteal"] = shop.CanSteal,
        };
    }

    private static JsonArray ProjectShopOffers(RuleSet rules, IReadOnlyList<ShopOffer> offers)
    {
        return new JsonArray(offers.Select(offer =>
        {
            JsonObject? stateObj = null;
            if (offer.State is not null)
            {
                stateObj = [];
                foreach ((string key, Value val) in offer.State)
                {
                    stateObj[key] = val.Type switch
                    {
                        ExprType.Boolean => JsonValue.Create(val.Boolean),
                        ExprType.Number => JsonValue.Create(val.Number),
                        _ => JsonValue.Create(val.Text),
                    };
                }
            }

            Definition item = offer.Item;
            string kind = item.Json.TryGetProperty("kind", out JsonElement kindEl) && kindEl.ValueKind == JsonValueKind.String
                ? kindEl.GetString()!
                : "";
            decimal weight = item.Json.TryGetProperty("weight", out JsonElement weightEl) && weightEl.TryGetDecimal(out decimal w)
                ? w
                : 0m;
            JsonArray tags = rules.Tags.TryGetValue(item, out HashSet<string>? tagSet)
                ? new JsonArray(tagSet.Order(StringComparer.Ordinal).Select(t => (JsonNode)t).ToArray())
                : [];
            List<string> effects = [];
            if (offer.Identified)
            {
                if (item.Json.TryGetProperty("modifiers", out JsonElement modifiers) && modifiers.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement modifier in modifiers.EnumerateArray())
                    {
                        string target = modifier.TryGetProperty("stat", out JsonElement stat) ? stat.GetString()!
                            : modifier.TryGetProperty("check", out JsonElement check) ? check.GetString()!
                            : modifier.TryGetProperty("track", out JsonElement track) ? track.GetString()!
                            : modifier.TryGetProperty("damage_type", out JsonElement damageType) ? $"{damageType.GetString()} damage"
                            : "modifier";
                        List<string> parts = [];
                        if (modifier.TryGetProperty("value", out JsonElement valueEl))
                        {
                            parts.Add(valueEl.GetString()!);
                        }

                        if (modifier.TryGetProperty("multiplier", out JsonElement multiplierEl))
                        {
                            parts.Add($"×{multiplierEl.GetString()}");
                        }

                        if (parts.Count > 0)
                        {
                            effects.Add($"{target} {string.Join(" ", parts)}");
                        }
                    }
                }

                if (item.Json.TryGetProperty("parameters", out JsonElement parameters) && parameters.ValueKind == JsonValueKind.Object)
                {
                    effects.AddRange(parameters.EnumerateObject().Select(parameter => $"{parameter.Name} {parameter.Value.GetString()}"));
                }
            }

            string? description = offer.Identified
                && item.Json.TryGetProperty("description", out JsonElement descEl)
                && descEl.ValueKind == JsonValueKind.String
                ? descEl.GetString()
                : null;

            return (JsonNode)new JsonObject
            {
                ["number"] = offer.Number,
                ["id"] = item.QualifiedId,
                ["name"] = offer.DisplayName ?? item.Name,
                ["kind"] = kind,
                ["weight"] = weight,
                ["tags"] = tags,
                ["effects"] = new JsonArray(effects.Select(e => (JsonNode)e).ToArray()),
                ["description"] = description,
                ["price"] = offer.Price,
                ["currency"] = offer.Currency.QualifiedId,
                ["holder"] = offer.Holder,
                ["remaining"] = offer.Remaining,
                ["sellable"] = offer.Sellable,
                ["refusalReason"] = offer.RefusalReason,
                ["identified"] = offer.Identified,
                ["cursed"] = offer.Cursed,
                ["charges"] = offer.Charges,
                ["count"] = offer.Count,
                ["needsRepair"] = offer.NeedsRepair,
                ["identifyPrice"] = offer.IdentifyPrice,
                ["uncursePrice"] = offer.UncursePrice,
                ["repairPrice"] = offer.RepairPrice,
                ["serviceCurrency"] = offer.ServiceCurrency?.QualifiedId,
                ["offer"] = offer.OfferKey,
                ["place"] = offer.Place,
                ["cell"] = offer.Cell,
                ["slot"] = offer.Slot,
                ["slot_position"] = offer.SlotPosition,
                ["owner"] = offer.Owner,
                ["state"] = stateObj,
            };
        }).ToArray());
    }

    private static void ApplyBuyOffer(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        if (!json.TryGetProperty("offer", out JsonElement offerEl) || offerEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(offerEl.GetString()))
        {
            throw new Kernel.Scripts.ScriptValueException("buy_offer requires a non-empty string 'offer' handle.");
        }

        int quantity = 1;
        if (json.TryGetProperty("quantity", out JsonElement qtyEl) && qtyEl.ValueKind != JsonValueKind.Null)
        {
            if (qtyEl.ValueKind != JsonValueKind.Number || !qtyEl.TryGetInt32(out quantity) || quantity < 1)
            {
                throw new Kernel.Scripts.ScriptValueException("buy_offer 'quantity' must be a whole number >= 1.");
            }
        }

        string? member = ReadOptionalText(json, "member");
        string? payer = ReadOptionalText(json, "payer");
        string? recipient = ReadOptionalText(json, "recipient");
        campaign.Runner.Shop.BuyOffer(offerEl.GetString()!, campaign.FactSink, quantity, member, payer, recipient, campaign.DiceOrNull);
    }

    private static void ApplySellItem(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        if (!json.TryGetProperty("place", out JsonElement placeEl) || placeEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(placeEl.GetString()))
        {
            throw new Kernel.Scripts.ScriptValueException("sell_item requires a non-empty string 'place' handle.");
        }

        string? member = ReadOptionalText(json, "member");
        string? payer = ReadOptionalText(json, "payer");
        campaign.Runner.Shop.SellPlace(placeEl.GetString()!, campaign.FactSink, member, payer, campaign.DiceOrNull);
    }

    private static void ApplySetShopSession(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        campaign.Runner.Shop.UpdateSession(json, campaign.DiceOrNull, campaign.FactSink);
    }

    private static void ApplyShopService(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        if (!json.TryGetProperty("action", out JsonElement actEl) || actEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(actEl.GetString()))
        {
            throw new Kernel.Scripts.ScriptValueException("shop_service requires a non-empty string 'action'.");
        }

        int quantity = 1;
        if (json.TryGetProperty("quantity", out JsonElement qtyEl) && qtyEl.ValueKind != JsonValueKind.Null)
        {
            if (qtyEl.ValueKind != JsonValueKind.Number || !qtyEl.TryGetInt32(out quantity) || quantity < 1)
            {
                throw new Kernel.Scripts.ScriptValueException("shop_service 'quantity' must be a whole number >= 1.");
            }
        }

        campaign.Runner.Shop.RunService(
            actEl.GetString()!,
            ReadOptionalText(json, "member"),
            ReadOptionalText(json, "offer"),
            ReadOptionalText(json, "place"),
            quantity,
            ReadOptionalText(json, "target"),
            campaign.Dice,
            campaign.FactSink);
    }

    private static string? ReadOptionalText(JsonElement json, string prop)
    {
        if (!json.TryGetProperty(prop, out JsonElement el) || el.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (el.ValueKind == JsonValueKind.String)
        {
            return string.IsNullOrWhiteSpace(el.GetString()) ? null : el.GetString()!.Trim();
        }

        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int num))
        {
            return num.ToString(CultureInfo.InvariantCulture);
        }

        return null;
    }

    private static ScriptArg QueryShopSession(CampaignContext campaign)
    {
        if (StateOf(campaign.State).Open is not Definition openShop)
        {
            return ScriptArg.Null;
        }

        ShopSession? session = campaign.Runner.Shop.CurrentSession;
        (string speakerId, string speakerName, string speakerFaction, string partyId, int attitude) = campaign.Runner.Shop.ActiveSpeakerContext();
        return ScriptArg.Record(
            ("shop", ScriptArg.Of(openShop.QualifiedId)),
            ("greeting", session?.Greeting is string g ? ScriptArg.Of(g) : ScriptArg.Null),
            ("cash", session?.Cash is decimal c ? ScriptArg.Of(c) : ScriptArg.Null),
            ("markup", session?.Markup is decimal m ? ScriptArg.Of(m) : ScriptArg.Null),
            ("sell_rate", session?.SellRate is decimal sr ? ScriptArg.Of(sr) : ScriptArg.Null),
            ("dynamic_stock", ScriptArg.Of(session?.HasDynamicStock == true)),
            ("speaker_id", ScriptArg.Of(speakerId)),
            ("speaker_name", ScriptArg.Of(speakerName)),
            ("speaker_faction", ScriptArg.Of(speakerFaction)),
            ("speaker_party", ScriptArg.Of(partyId)),
            ("attitude", ScriptArg.Of(attitude)),
            ("data", ScriptArg.Map(session?.Data ?? new Dictionary<string, Value>(StringComparer.Ordinal))));
    }

    private static ScriptArg QueryShopOffers(CampaignContext campaign)
    {
        if (StateOf(campaign.State).Open is not Definition openShop || campaign.Runner.Shop.Snapshot() is not ShopFact snap)
        {
            return ScriptArg.Null;
        }

        List<IReadOnlyList<(string Name, ScriptArg Value)>> stock = snap.Stock
            .Select(o => (IReadOnlyList<(string Name, ScriptArg Value)>)
            [
                ("number", ScriptArg.Of(o.Number)),
                ("offer", ScriptArg.Of(o.OfferKey ?? "")),
                ("item", ScriptArg.Of(o.Item.QualifiedId)),
                ("name", ScriptArg.Of(o.DisplayName ?? o.Item.Name)),
                ("price", ScriptArg.Of(o.Price)),
                ("currency", ScriptArg.Of(o.Currency.QualifiedId)),
                ("remaining", o.Remaining is decimal rem ? ScriptArg.Of(rem) : ScriptArg.Null),
                ("count", ScriptArg.Of(o.Count)),
                ("identified", ScriptArg.Of(o.Identified)),
                ("cursed", ScriptArg.Of(o.Cursed)),
                ("charges", o.Charges is int ch ? ScriptArg.Of(ch) : ScriptArg.Null),
                ("state", ScriptArg.Map(o.State ?? new Dictionary<string, Value>(StringComparer.Ordinal))),
            ])
            .ToList();

        List<IReadOnlyList<(string Name, ScriptArg Value)>> carried = snap.Carried
            .Select(o =>
            {
                IReadOnlyList<string> tags = campaign.Rules.Tags.TryGetValue(o.Item, out HashSet<string>? tagSet)
                    ? tagSet.Order(StringComparer.Ordinal).ToList()
                    : [];
                return (IReadOnlyList<(string Name, ScriptArg Value)>)
                [
                    ("number", ScriptArg.Of(o.Number)),
                    ("place", ScriptArg.Of(o.Place ?? "")),
                    ("cell", o.Cell is int c ? ScriptArg.Of(c) : ScriptArg.Null),
                    ("slot", o.Slot is not null ? ScriptArg.Of(o.Slot) : ScriptArg.Null),
                    ("slot_position", o.SlotPosition is int sp ? ScriptArg.Of(sp) : ScriptArg.Null),
                    ("item", ScriptArg.Of(o.Item.QualifiedId)),
                    ("name", ScriptArg.Of(o.DisplayName ?? o.Item.Name)),
                    ("holder", o.Holder is not null ? ScriptArg.Of(o.Holder) : ScriptArg.Null),
                    ("owner", o.Owner is not null ? ScriptArg.Of(o.Owner) : ScriptArg.Null),
                    ("price", ScriptArg.Of(o.Price)),
                    ("currency", ScriptArg.Of(o.Currency.QualifiedId)),
                    ("sellable", ScriptArg.Of(o.Sellable)),
                    ("refusal_reason", o.RefusalReason is not null ? ScriptArg.Of(o.RefusalReason) : ScriptArg.Null),
                    ("identified", ScriptArg.Of(o.Identified)),
                    ("cursed", ScriptArg.Of(o.Cursed)),
                    ("charges", o.Charges is int ch ? ScriptArg.Of(ch) : ScriptArg.Null),
                    ("count", ScriptArg.Of(o.Count)),
                    ("needs_repair", ScriptArg.Of(o.NeedsRepair)),
                    ("identify_price", o.IdentifyPrice is decimal idp ? ScriptArg.Of(idp) : ScriptArg.Null),
                    ("uncurse_price", o.UncursePrice is decimal ucp ? ScriptArg.Of(ucp) : ScriptArg.Null),
                    ("repair_price", o.RepairPrice is decimal rpp ? ScriptArg.Of(rpp) : ScriptArg.Null),
                    ("service_currency", o.ServiceCurrency is not null ? ScriptArg.Of(o.ServiceCurrency.QualifiedId) : ScriptArg.Null),
                    ("tags", ScriptArg.List(tags)),
                    ("state", ScriptArg.Map(o.State ?? new Dictionary<string, Value>(StringComparer.Ordinal))),
                ];
            })
            .ToList();

        return ScriptArg.Record(
            ("shop", ScriptArg.Of(openShop.QualifiedId)),
            ("stock", ScriptArg.Records(stock)),
            ("carried", ScriptArg.Records(carried)));
    }

    private static ScriptArg QueryAppraiseItem(CampaignContext campaign, string place)
    {
        if (campaign.Runner.Shop.AppraisePlace(place) is not AppraiseItemResult quote)
        {
            return ScriptArg.Null;
        }

        return ScriptArg.Record(
            ("place", ScriptArg.Of(quote.Place)),
            ("item", ScriptArg.Of(quote.Item.QualifiedId)),
            ("name", ScriptArg.Of(quote.DisplayName)),
            ("identified", ScriptArg.Of(quote.Identified)),
            ("cursed", ScriptArg.Of(quote.Cursed)),
            ("charges", quote.Charges is int ch ? ScriptArg.Of(ch) : ScriptArg.Null),
            ("count", ScriptArg.Of(quote.Count)),
            ("cost", ScriptArg.Of(quote.UnitCost)),
            ("currency", ScriptArg.Of(quote.Currency.QualifiedId)),
            ("sell_price", quote.SellPrice is decimal sp ? ScriptArg.Of(sp) : ScriptArg.Null),
            ("sell_currency", quote.SellCurrency is not null ? ScriptArg.Of(quote.SellCurrency.QualifiedId) : ScriptArg.Null),
            ("sellable", ScriptArg.Of(quote.Sellable)),
            ("refusal_reason", quote.RefusalReason is not null ? ScriptArg.Of(quote.RefusalReason) : ScriptArg.Null),
            ("needs_repair", ScriptArg.Of(quote.NeedsRepair)),
            ("identify_price", quote.IdentifyPrice is decimal idp ? ScriptArg.Of(idp) : ScriptArg.Null),
            ("uncurse_price", quote.UncursePrice is decimal ucp ? ScriptArg.Of(ucp) : ScriptArg.Null),
            ("repair_price", quote.RepairPrice is decimal rpp ? ScriptArg.Of(rpp) : ScriptArg.Null),
            ("service_currency", quote.ServiceCurrency is not null ? ScriptArg.Of(quote.ServiceCurrency.QualifiedId) : ScriptArg.Null));
    }

    /// <summary>Starts a restocking group for each shop with <c>restock_days</c> that has none yet.</summary>
    private static void StartRestocking(DomainContext context)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        foreach (Definition shop in campaign.Rules.OfType(DefinitionTypes.Event))
        {
            if (RestockMs(campaign, shop) is long every)
            {
                Groups.Start(context, Restock, shop.QualifiedId, ScriptRecordType.EmptyValue, Groups.NextMark(context.CalendarMs, every));
            }
        }
    }

    /// <summary>How often <paramref name="evt"/> restocks, or null when it isn't a shop that does.</summary>
    private static long? RestockMs(CampaignContext campaign, Definition evt) =>
        evt.Json.GetProperty("kind").GetString() == Kind.Name
        && evt.Json.TryGetProperty("restock_days", out JsonElement days)
        && days.GetDecimal() is > 0m and decimal every
            ? Math.Max(1L, campaign.Runner.Calendar.DaysToGameMs(every))
            : null;

    /// <summary>Puts a shop's finite stock and buying cash back to what they were declared with.</summary>
    private static GroupResult WakeRestock(GroupWake wake)
    {
        CampaignContext campaign = CampaignContext.Of(wake.Context);
        RuleSet rules = campaign.Rules;
        if (rules.Find(DefinitionTypes.Event, wake.Id, out _) is not Definition shop || RestockMs(campaign, shop) is not long every)
        {
            // The module was changed since the game was saved, and this shop no longer restocks.
            wake.Then(() => Groups.Stop(wake.Context, Restock.Id, wake.Id));
            return new GroupResult(wake.State);
        }

        List<string> paths = Enumerable.Range(0, shop.Json.GetProperty("items").GetArrayLength()).Select(index => $"$.items[{index}].stock").ToList();
        paths.Add("$.buying.balance");
        Evaluator evaluator = new(rules, null);
        foreach (string path in paths)
        {
            if (rules.References.TryGetValue((shop, path), out Definition? variable))
            {
                Value initial;
                try
                {
                    initial = evaluator.Evaluate(rules.Expression(variable, "$.initial"), campaign.Runner.Operations.Scope(null));
                }
                catch (RuleFailure failure)
                {
                    throw new GroupFailedException(failure.Message);
                }

                wake.Then(() => Refill(campaign, variable, initial));
            }
        }

        return new GroupResult(wake.State, Groups.NextMark(wake.NowMs, every));
    }

    /// <summary>Sets a stock or cash variable, in every area that has its own value when each area keeps one.</summary>
    private static void Refill(CampaignContext campaign, Definition variable, Value initial)
    {
        if (!campaign.Rules.AreaVariables.ContainsValue(variable))
        {
            campaign.Runner.SetVariable(variable, initial, campaign.FactSink);
            return;
        }

        foreach (Dictionary<string, Value> values in campaign.Campaign.AreaVariables.Values)
        {
            values[variable.Id] = initial;
        }

        campaign.Emit(new VariableFact(variable.Id, initial));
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

                JsonElement initialEl = stock.Json.GetProperty("initial");
                if (initialEl.ValueKind != JsonValueKind.String)
                {
                    if (initialEl.ValueKind == JsonValueKind.Number)
                    {
                        if (!initialEl.TryGetDecimal(out decimal numericInitial) || numericInitial < 0 || decimal.Truncate(numericInitial) != numericInitial)
                        {
                            Error(definition, "event.shop.stock-integral", stockPath, "A shop stock variable must start at a nonnegative whole number.");
                        }
                    }
                    else
                    {
                        Error(definition, "event.shop.stock-integral", stockPath, $"Shop stock variable '{stock.QualifiedId}' must have a numeric expression string as its initial value.");
                    }

                    continue;
                }

                string initial = initialEl.GetString()!;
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
        campaign.Runner.Shop.OpenShop((Definition)evt, context.DiceOrNull, campaign.FactSink);
        return null;
    }

    private static string Refusal(DomainContext context)
    {
        Definition shop = StateOf(context.State).Open!;
        List<string> actions = ["buy <n>", "sell <n>", "appraise [n]"];
        if (shop.Json.TryGetProperty("identify_cost", out _) || shop.Json.TryGetProperty("identify_fraction", out _))
        {
            actions.Add("identify <n>");
        }

        if (shop.Json.TryGetProperty("uncurse_cost", out _) || shop.Json.TryGetProperty("uncurse_fraction", out _))
        {
            actions.Add("uncurse <n>");
        }

        if (shop.Json.TryGetProperty("repair_cost", out _) || shop.Json.TryGetProperty("repair_fraction", out _))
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

    private sealed class BuyCommand : Command<(int Number, int Quantity, string? Member)>
    {
        public override string Verb => "buy";

        public override IReadOnlyList<string> Syntax => ["buy <n>", "buy <n> <quantity>", "buy <n> <member>", "buy <n> <quantity> <member>"];

        public override string Description => "Buys the open shop's stock entry n, optionally specifying quantity and an individual buying member.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (int Number, int Quantity, string? Member) payload)
        {
            payload = default;
            if (words.Count == 2 && int.TryParse(words[1], out int number))
            {
                payload = (number, 1, null);
                return true;
            }

            if (words.Count == 3 && int.TryParse(words[1], out int batch))
            {
                if (int.TryParse(words[2], out int quantity) && quantity >= 1)
                {
                    payload = (batch, quantity, null);
                    return true;
                }

                if (CampaignRunner.TryResolveMemberToken(CampaignContext.Of(context).Campaign.Party, words[2], out _))
                {
                    payload = (batch, 1, words[2]);
                    return true;
                }

                return false;
            }

            if (words.Count == 4
                && int.TryParse(words[1], out int idx)
                && int.TryParse(words[2], out int qty) && qty >= 1)
            {
                payload = (idx, qty, words[3]);
                return true;
            }

            return false;
        }

        public override void Run(DomainContext context, (int Number, int Quantity, string? Member) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Shop.Buy(payload.Number, campaign.FactSink, payload.Quantity, payload.Member, context.DiceOrNull);
        }
    }

    private sealed class SellCommand : Command<(int Number, string? Member)>
    {
        public override string Verb => "sell";

        public override IReadOnlyList<string> Syntax => ["sell <n>", "sell <n> <member>"];

        public override string Description => "Sells the party's carried item n to the open shop, optionally crediting a specific member.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (int Number, string? Member) payload)
        {
            payload = default;
            if (words.Count == 2 && int.TryParse(words[1], out int number))
            {
                payload = (number, null);
                return true;
            }

            if (words.Count == 3 && int.TryParse(words[1], out int itemNum))
            {
                payload = (itemNum, words[2]);
                return true;
            }

            return false;
        }

        public override void Run(DomainContext context, (int Number, string? Member) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Shop.Sell(payload.Number, campaign.FactSink, payload.Member, context.DiceOrNull);
        }
    }

    private sealed class NegotiateCommand : Command<(string Target, int Member)>
    {
        public override string Verb => "negotiate";

        public override IReadOnlyList<string> Syntax => ["negotiate", "negotiate <target>", "negotiate <target> <member>"];

        public override string Description => "Negotiates prices or terms with the open shop's merchant.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (string Target, int Member) payload)
        {
            payload = default;
            if (StateOf(context.State).Open is null)
            {
                return false;
            }

            if (words.Count == 1)
            {
                payload = ("", 1);
                return true;
            }

            CampaignContext campaign = CampaignContext.Of(context);
            if (words.Count == 2)
            {
                if (CampaignRunner.TryResolveMemberToken(campaign.Campaign.Party, words[1], out int member))
                {
                    payload = ("", member);
                    return true;
                }

                payload = (words[1], 1);
                return true;
            }

            if (words.Count >= 3 && CampaignRunner.TryResolveMemberToken(campaign.Campaign.Party, words[^1], out int lastMember))
            {
                payload = (string.Join(" ", words.Skip(1).Take(words.Count - 2)), lastMember);
                return true;
            }

            payload = (string.Join(" ", words.Skip(1)), 1);
            return true;
        }

        public override void Run(DomainContext context, (string Target, int Member) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Shop.Negotiate(payload.Target, payload.Member, context.Dice, campaign.FactSink);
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
            campaign.Runner.Shop.ShopIdentify(payload, context.Dice, campaign.FactSink);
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
            campaign.Runner.Shop.ShopUncurse(payload, campaign.FactSink, context.DiceOrNull);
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
            campaign.Runner.Shop.ShopRepair(payload, campaign.FactSink, context.DiceOrNull);
        }
    }

    private sealed class AppraiseCommand : Command<int?>
    {
        public override string Verb => "appraise";

        public override IReadOnlyList<string> Syntax => ["appraise", "appraise <n>"];

        public override string Description => "Quotes buyback and service fees (identify, uncurse, repair) for carried item n, or all carried items, in the open shop.";

        public override bool CostsTime(IReadOnlyList<string> words) => false;

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out int? payload)
        {
            payload = null;
            if (StateOf(context.State).Open is null)
            {
                return false;
            }

            if (words.Count == 1)
            {
                return true;
            }

            if (words.Count == 2 && int.TryParse(words[1], out int number))
            {
                payload = number;
                return true;
            }

            return false;
        }

        public override void Run(DomainContext context, int? payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Shop.Appraise(payload, campaign.FactSink);
        }
    }

    private sealed class StealCommand(string verb) : Command<(int Number, int Member)>
    {
        public override string Verb => verb;

        public override IReadOnlyList<string> Syntax => [$"{verb} <n>", $"{verb} <n> <member>"];

        public override string Description => "Attempts to steal or pilfer stock entry n from the open shop.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (int Number, int Member) payload)
        {
            payload = default;
            if (verb == "pilfer" && StateOf(context.State).Open is null)
            {
                return false;
            }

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
    bool NeedsRepair = false,
    string? OfferKey = null,
    string? Place = null,
    int? Cell = null,
    string? Slot = null,
    int? SlotPosition = null,
    string? Owner = null,
    IReadOnlyDictionary<string, Value>? State = null,
    int Count = 1,
    decimal? IdentifyPrice = null,
    decimal? UncursePrice = null,
    decimal? RepairPrice = null,
    Definition? ServiceCurrency = null);

public sealed record AppraiseItemResult(
    string Place,
    Definition Item,
    string DisplayName,
    bool Identified,
    bool Cursed,
    int? Charges,
    int Count,
    decimal UnitCost,
    Definition Currency,
    decimal? SellPrice,
    Definition? SellCurrency,
    bool Sellable,
    string? RefusalReason,
    bool NeedsRepair,
    decimal? IdentifyPrice,
    decimal? UncursePrice,
    decimal? RepairPrice,
    Definition? ServiceCurrency);

public sealed record AppraiseFact(IReadOnlyList<ShopOffer> Quotes) : PlayFact
{
    public override string Kind => "appraise";

    public override string Describe()
    {
        if (Quotes.Count == 0)
        {
            return "Nothing carried to appraise.";
        }

        List<string> lines = [];
        foreach (ShopOffer o in Quotes)
        {
            List<string> parts = [];
            parts.Add(o.Sellable
                ? $"sell {N(o.Price)} {o.Currency.Name.ToLowerInvariant()}"
                : $"cannot sell ({o.RefusalReason ?? "refused"})");
            string svcCurr = (o.ServiceCurrency ?? o.Currency).Name.ToLowerInvariant();
            if (o.IdentifyPrice is decimal idp)
            {
                parts.Add($"identify {N(idp)} {svcCurr}");
            }

            if (o.UncursePrice is decimal ucp)
            {
                parts.Add($"uncurse {N(ucp)} {svcCurr}");
            }

            if (o.RepairPrice is decimal rpp)
            {
                parts.Add($"repair {N(rpp)} {svcCurr}");
            }

            lines.Add($"[{o.Number}] {o.DisplayName ?? o.Item.Name}: {string.Join(", ", parts)}");
        }

        return $"Appraisal: {string.Join("  ", lines)}";
    }
}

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
    bool CanSteal = false,
    decimal? MerchantCash = null,
    decimal? Markup = null,
    decimal? SellRate = null) : PlayFact
{
    public override string Kind => "shop";

    public override string Describe()
    {
        string Offers(IReadOnlyList<ShopOffer> offers) => offers.Count == 0 ? "none" : string.Join("  ", offers.Select(offer =>
            $"[{offer.Number}] {offer.DisplayName ?? offer.Item.Name}{(offer.Count > 1 ? $" x{offer.Count}" : "")}{(offer.Holder is null ? "" : $" ({offer.Holder})")}{(offer.Remaining is decimal remaining ? $" ({N(remaining)} left)" : "")} {N(offer.Price)} {offer.Currency.Name.ToLowerInvariant()}{(offer.Sellable || offer.RefusalReason is null ? "" : $" (cannot sell: {offer.RefusalReason})")}"));
        string balances = Balances.Count == 0 ? "none" : string.Join(", ", Balances.Select(entry => $"{N(entry.Value)} {entry.Key.Name.ToLowerInvariant()}"));
        List<string> commands = ["buy <n>", "sell <n>", "appraise [n]"];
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
