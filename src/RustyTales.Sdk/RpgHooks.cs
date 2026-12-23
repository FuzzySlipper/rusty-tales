using System.Text.Json;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Scripts;

namespace RustyTales.Sdk;

/// <summary>
/// The RPG's hook and event points: the authored campaign events and the
/// combat behavior rules' guards and ranks. The RPG's own rules (the campaign
/// runner, the combat behavior controller) ask and raise them; a module's
/// script or a native module domain answers and handles them.
/// </summary>
public static class RpgHooks
{
    /// <summary>Raised as an authored event begins, before it does what its kind says.</summary>
    public static EventPoint<CampaignEventRaised> CampaignEvent { get; } = new(
        "campaign.event",
        "An authored campaign event begins to run, before it does what its kind says (a combat event's handlers run before the fight starts).",
        [
            new("event", ExprType.Text, "The event (module:id).", "event"),
            new("kind", ExprType.Text, "Its kind: text, menu, combat, set, branch, ..."),
            new("x", ExprType.Number, "The triggering area cell's column, or -1 when the event was not triggered by a cell."),
            new("y", ExprType.Number, "The triggering area cell's row, or -1 when the event was not triggered by a cell."),
        ],
        raised => [("event", ScriptArg.Of(raised.Event)), ("kind", ScriptArg.Of(raised.Kind)), ("x", ScriptArg.Of(raised.X)), ("y", ScriptArg.Of(raised.Y))]);

    /// <summary>Asked before the campaign's wipe policy runs when the whole party falls; answering "area/entry" restores the party there instead, and an object also says what that costs.</summary>
    public static HookPoint<PartyDefeatQuery, PartyDefeatAnswer> PartyDefeat { get; } = new(
        "party.defeat",
        "Asked when the whole party is defeated, before the campaign's wipe policy or game-over runs. Return \"<area>/<entry>\" (for example \"module:hub/bay\") to bring everyone back there with full tracks and no conditions, or null/undefined to follow the campaign's normal wipe policy. Return an object to say what defeat costs: to is the area and entry; tracks how much each track recovers, by track ID (one not listed keeps what it has, {} recovers nothing, left out fills every track); conditions the IDs of those that end ([] ends none, left out ends every one they fell with); pass_ms the game time that goes by before they arrive, during which they are on no map and what they still have ages, ends and hurts as usual. Operations the handler asks for happen first, so all of it is settled when area.entered is raised. If nobody could stand afterwards, the defeat stands.",
        [
            new("area", ExprType.Text, "The area the party fell in (module:id).", "area"),
            new("now_ms", ExprType.Number, "The game time, in milliseconds."),
        ],
        query => [("area", ScriptArg.Of(query.Area)), ("now_ms", ScriptArg.Of(query.NowMs))],
        ExprType.Text,
        answer => new PartyDefeatAnswer(answer?.Text, Whole: true),
        answerMayBeNull: true,
        nullPasses: true,
        answerObject: new ScriptRecordType(
        [
            new("to", ScriptPrimitiveType.String),
            new("tracks", new ScriptMapType(ScriptPrimitiveType.Number, Nullable: true)),
            new("conditions", new ScriptListType(ScriptPrimitiveType.String, Nullable: true)),
            new("pass_ms", new ScriptPrimitiveType(ScriptPrimitive.Number, Nullable: true)),
        ]),
        answerFromObject: PartyDefeatAnswer.Read);

    /// <summary>Raised when the whole party is defeated, in any kind of fight.</summary>
    public static EventPoint<PartyDefeatedRaised> PartyDefeated { get; } = new(
        "party.defeated",
        "The whole party is defeated, in a turn-based or tactical fight: raised once the party was respawned by party.defeat, stranded by the campaign's wipe policy, or once the game has ended.",
        [
            new("area", ExprType.Text, "The area the party fell in (module:id).", "area"),
            new("outcome", ExprType.Text, "respawned (a party.defeat hook restored the party), stranded (the campaign's wipe policy) or ended (the game is over)."),
            new("now_ms", ExprType.Number, "The game time, in milliseconds."),
        ],
        raised => [("area", ScriptArg.Of(raised.Area)), ("outcome", ScriptArg.Of(raised.Outcome)), ("now_ms", ScriptArg.Of(raised.NowMs))]);

    private static readonly IReadOnlyList<ScriptField> FellFields =
    [
        new("character", ExprType.Text, "Its character ID, for character(id)."),
        new("definition", ExprType.Text, "The character definition it was made from (module:id), or empty for one a player made.", "character"),
        new("in_party", ExprType.Boolean, "Whether it is in the player's party."),
        new("now_ms", ExprType.Number, "The game time, in milliseconds."),
    ];

    /// <summary>Raised when a character goes down, whatever happens to the rest of its party.</summary>
    public static EventPoint<CharacterFellRaised> CharacterDown { get; } = new(
        "character.down",
        "A character has gone down (the combat's defeated rule holds for it): anyone, in any kind of fight or outside one, once each time it falls. In a turn-based fight it is raised at the end of the turn it fell in. It may still be healed; character.died says when it can't be.",
        FellFields,
        Fell);

    /// <summary>Raised when a character dies.</summary>
    public static EventPoint<CharacterFellRaised> CharacterDied { get; } = new(
        "character.died",
        "A character has died (the combat's dead rule held for it, or a kill operation ran): it stays down until a revive operation. Raised after character.down when it went down and died at once, and in a turn-based fight at the end of the turn it died in.",
        FellFields,
        Fell);

    private static ScriptRecord CraftAmount { get; } = new(
        "CraftAmount",
        "An amount of an item or a track.",
        [
            new("id", ExprType.Text, "Qualified ID of the item or track."),
            new("amount", ExprType.Number, "How many copies, or how much of the track."),
        ]);

    /// <summary>Raised when a character has made a recipe, or failed to.</summary>
    public static EventPoint<CraftFinishedRaised> CraftFinished { get; } = new(
        "craft.finished",
        "Someone finished working on a recipe, with the craft operation or the player's craft and mix commands: it succeeded, or its check failed. What it used and made has been taken and given.",
        [
            new("character", ExprType.Text, "ID of whoever made it."),
            new("recipe", ExprType.Text, "Qualified recipe ID."),
            new("success", ExprType.Boolean, "Whether it worked."),
            ScriptField.RecordOf("items_spent", CraftAmount, "The items used up.", list: true),
            ScriptField.RecordOf("tracks_spent", CraftAmount, "What it cost them.", list: true),
            ScriptField.RecordOf("items_made", CraftAmount, "The items made.", list: true),
            ScriptField.RecordOf("tracks_restored", CraftAmount, "What it added to their tracks.", list: true),
            new("now_ms", ExprType.Number, "The game time, in milliseconds."),
        ],
        raised =>
        [
            ("character", ScriptArg.Of(raised.Character)),
            ("recipe", ScriptArg.Of(raised.Recipe)),
            ("success", ScriptArg.Of(raised.Succeeded)),
            ("items_spent", Amounts(raised.ItemsSpent)),
            ("tracks_spent", Amounts(raised.TracksSpent)),
            ("items_made", Amounts(raised.ItemsMade)),
            ("tracks_restored", Amounts(raised.TracksRestored)),
            ("now_ms", ScriptArg.Of(raised.NowMs)),
        ]);

    private static ScriptArg Amounts(IReadOnlyList<(string Id, decimal Amount)> amounts) =>
        ScriptArg.Records(amounts.Select(entry => (IReadOnlyList<(string, ScriptArg)>)[("id", ScriptArg.Of(entry.Id)), ("amount", ScriptArg.Of(entry.Amount))]));

    /// <summary>Raised when an item has changed hands.</summary>
    public static EventPoint<ItemMovedRaised> ItemMoved { get; } = new(
        "item.moved",
        "An item copy is with someone or something else than before: a character, what a party carries in common, an object, a place on the ground, or the vault. It is raised once for each copy after the command, clock step or scheduled work that moved it, whatever moved it; one that was moved twice in that time went from the first holder to the last, and a refused move raises nothing. What is inside a container moves with it and is told of too. Putting something on, or into a bag its holder carries, is no move while members have packs of their own. Of a stack, count is how many moved: a stack that is split leaves the rest where it was, and one that joins another takes on that one's place and state. What a new character or party came with, or an object held before anyone looked into it, isn't told of.",
        [
            new("item", ExprType.Text, "Qualified item ID.", "item"),
            new("count", ExprType.Number, "How many moved."),
            ScriptField.ScalarMap("state", "Its item_state now, or as it was when it is gone."),
            new("owner", ExprType.Text, "Its owner stamp, or null.", Nullable: true),
            new("from", ExprType.Text, "Who or what had it, as transfer_item names it: \"character:<id>\", \"party:<id>\" (what a party carries in common, the player's shared pack included), \"object:<area>@<id>\", \"floor:<x>,<y>\", \"pickup:<area>@<id>\" or \"vault\"; null when it is new.", Nullable: true),
            new("from_area", ExprType.Text, "The area that holder was in when it left them, or null for none.", Nullable: true),
            new("to", ExprType.Text, "Who or what has it now, in the same words; null when it is gone.", Nullable: true),
            new("to_area", ExprType.Text, "The area that holder is in now, or null for none.", Nullable: true),
            new("place", ExprType.Text, "Its place now, for item_at and transfer_item, or null when it is gone.", Nullable: true),
            new("by", ExprType.Text, "ID of the character whose doing it was, or null when it was nobody's or isn't known, as for a script's transfer_item.", Nullable: true),
            new("reason", ExprType.Text, "\"dropped\", \"taken\", \"given\", \"stored\", \"stolen\", \"bought\", \"sold\", \"consumed\" (used up), \"destroyed\" or \"made\"."),
            new("now_ms", ExprType.Number, "The game time, in milliseconds."),
        ],
        raised =>
        [
            ("item", ScriptArg.Of(raised.Item)),
            ("count", ScriptArg.Of(raised.Count)),
            ("state", ScriptArg.Map(raised.State)),
            ("owner", TextOrNull(raised.Owner)),
            ("from", TextOrNull(raised.From)),
            ("from_area", TextOrNull(raised.FromArea)),
            ("to", TextOrNull(raised.To)),
            ("to_area", TextOrNull(raised.ToArea)),
            ("place", TextOrNull(raised.Place)),
            ("by", TextOrNull(raised.By)),
            ("reason", ScriptArg.Of(raised.Reason)),
            ("now_ms", ScriptArg.Of(raised.NowMs)),
        ]);

    private static ScriptArg TextOrNull(string? text) => text is null ? ScriptArg.Null : ScriptArg.Of(text);

    /// <summary>Raised when a character is about to leave the campaign for good.</summary>
    public static EventPoint<CharacterRemovedRaised> CharacterRemoved { get; } = new(
        "character.removed",
        "This character is about to leave the campaign for good, while it can still be read and what it has can still be moved: its time was up (\"expired\"), a set_temporary of 0 sent it away (\"dismissed\"), manage_roster deleted it (\"deleted\"), its dead body is gone (\"body_gone\", see the character field keep), or the turn-based fight it was made for is over (\"fight_over\"). Clear what your module keeps under its ID here; character data and behaviors attached to it go by themselves. set_temporary with more time, or with lasts_ms null, keeps one whose time is up.",
        [
            new("character", ExprType.Text, "The character's ID."),
            new("definition", ExprType.Text, "Qualified ID of its definition, or null.", Nullable: true),
            new("reason", ExprType.Text, "\"expired\", \"dismissed\", \"deleted\", \"body_gone\" or \"fight_over\"."),
            new("bound_to", ExprType.Text, "ID of the character it was bound to, or null.", Nullable: true),
            new("now_ms", ExprType.Number, "The game time, in milliseconds."),
        ],
        raised =>
        [
            ("character", ScriptArg.Of(raised.Character)),
            ("definition", raised.Definition is string definition ? ScriptArg.Of(definition) : ScriptArg.Null),
            ("reason", ScriptArg.Of(raised.Reason)),
            ("bound_to", raised.BoundTo is string to ? ScriptArg.Of(to) : ScriptArg.Null),
            ("now_ms", ScriptArg.Of(raised.NowMs)),
        ]);

    /// <summary>Raised when an attack on the map makes a character hostile.</summary>
    public static EventPoint<CharacterProvokedRaised> CharacterProvoked { get; } = new(
        "character.provoked",
        "Someone attacked this character, or an ally near it, on the map, and it is now hostile to them. It has an attitude of its own, \"character:<by>\", which goes when it gives up the chase and is home again; set_attitude changes it at once. Not raised for one who was hostile already or has an attitude of its own to the attacker.",
        [
            new("character", ExprType.Text, "The character's ID."),
            new("by", ExprType.Text, "ID of the character who attacked, or null for a body that has none.", Nullable: true),
            new("by_body", ExprType.Text, "The attacker's tactical body."),
            new("area", ExprType.Text, "Qualified area ID."),
            new("now_ms", ExprType.Number, "The game time, in milliseconds."),
        ],
        raised =>
        [
            ("character", ScriptArg.Of(raised.Character)),
            ("by", raised.By is string by ? ScriptArg.Of(by) : ScriptArg.Null),
            ("by_body", ScriptArg.Of(raised.ByBody)),
            ("area", ScriptArg.Of(raised.Area)),
            ("now_ms", ScriptArg.Of(raised.NowMs)),
        ]);

    private static IReadOnlyList<(string, ScriptArg)> Fell(CharacterFellRaised raised) =>
    [
        ("character", ScriptArg.Of(raised.Character)),
        ("definition", ScriptArg.Of(raised.Definition)),
        ("in_party", ScriptArg.Of(raised.InParty)),
        ("now_ms", ScriptArg.Of(raised.NowMs)),
    ];

    /// <summary>Whether an automatic combatant's behavior rule applies now.</summary>
    public static HookPoint<CombatGuardQuery, CombatGuardAnswer> CombatGuard { get; } = new(
        "combat.guard",
        "Whether an automatic combatant's behavior rule applies now; without an answer, the rule's own when guard decides (true without one).",
        RuleQuery(new ScriptField("guard", ExprType.Boolean, "The rule's own when guard (true without one).")),
        query => RuleQueryForScript(query.Rule, ("guard", Value.Of(query.Own))),
        ExprType.Boolean,
        answer => new CombatGuardAnswer(answer!.Value.Boolean),
        readOnly: true);

    /// <summary>The rank of an automatic combatant's behavior rule among those that apply.</summary>
    public static HookPoint<CombatRankQuery, CombatRankAnswer> CombatRank { get; } = new(
        "combat.rank",
        "The rank of an automatic combatant's applicable behavior rule (the highest-ranked acts); without an answer, the rule's priority, else its score, else 0.",
        RuleQuery(new ScriptField("rank", ExprType.Number, "The rule's own rank: its priority, else its score, else 0.")),
        query => RuleQueryForScript(query.Rule, ("rank", Value.Of(query.Own))),
        ExprType.Number,
        answer => new CombatRankAnswer(answer!.Value.Number),
        readOnly: true);

    /// <summary>Raised whenever the unified game clock jumps discretely (rest, multi-hour wait, travel, training).</summary>
    public static EventPoint<ClockJumpedRaised> ClockJumped { get; } = new(
        "clock.jumped",
        "Raised after a discrete clock jump (rest, multi-hour wait, travel, training, or advance_time) updates game time and expires timers.",
        [
            new("reason", ExprType.Text, "Why time jumped (rest, wait, travel, train, advance_time, ...)."),
            new("delta_game_ms", ExprType.Number, "Game milliseconds this jump asked for and passed. A jump made on the way by a timer raises its own event."),
            new("delta_days", ExprType.Number, "Elapsed fractional campaign days jumped."),
            new("game_ms", ExprType.Number, "New total elapsed game milliseconds."),
            new("date", ExprType.Text, "Formatted calendar date and time after the jump."),
            new("left_game_ms", ExprType.Number, "Game milliseconds it stopped short by, when something asked for the player on the way; 0 when all of it passed."),
        ],
        raised =>
        [
            ("reason", ScriptArg.Of(raised.Reason)),
            ("delta_game_ms", ScriptArg.Of(raised.DeltaGameMs)),
            ("delta_days", ScriptArg.Of(raised.DeltaDays)),
            ("game_ms", ScriptArg.Of(raised.GameMs)),
            ("date", ScriptArg.Of(raised.Date)),
            ("left_game_ms", ScriptArg.Of(raised.LeftGameMs)),
        ]);

    /// <summary>Raised at each calendar periodic boundary (e.g. every 5 game minutes).</summary>
    public static EventPoint<ClockPeriodicRaised> ClockPeriodic { get; } = new(
        "clock.periodic",
        "Raised at every periodic_tick_minutes boundary, at the moment it falls due, in live play and in time jumps: an hour's jump over 5-minute periods raises it 12 times.",
        [
            new("period", ExprType.Number, "Current periodic boundary index (1-based)."),
            new("game_ms", ExprType.Number, "Current total elapsed game milliseconds."),
            new("date", ExprType.Text, "Formatted calendar date and time."),
        ],
        raised =>
        [
            ("period", ScriptArg.Of(raised.PeriodIndex)),
            ("game_ms", ScriptArg.Of(raised.GameMs)),
            ("date", ScriptArg.Of(raised.Date)),
        ]);

    /// <summary>Asked when a party member attempts to steal stock from an open shop.</summary>
    public static HookPoint<ShopTheftQuery, ShopTheftAnswer> ShopTheft { get; } = new(
        "shop.theft",
        "Asked when a party member attempts `steal <n> [member]` in a shop that enables theft. Return true if the theft succeeds, false if caught, or null/undefined to fall back to the shop's declared theft.check.",
        [
            new("shop", ExprType.Text, "The shop event (module:id).", "event"),
            new("member_id", ExprType.Text, "The acting party member's character ID."),
            new("member_name", ExprType.Text, "Its name, to show."),
            new("item", ExprType.Text, "The target item (module:id).", "item"),
            new("cost", ExprType.Number, "The target item's listed cost."),
        ],
        query =>
        [
            ("shop", ScriptArg.Of(query.Shop)),
            ("member_id", ScriptArg.Of(query.MemberId)),
            ("member_name", ScriptArg.Of(query.MemberName)),
            ("item", ScriptArg.Of(query.Item)),
            ("cost", ScriptArg.Of(query.Cost)),
        ],
        ExprType.Boolean,
        answer => new ShopTheftAnswer(answer?.Boolean),
        answerMayBeNull: true,
        nullPasses: true);

    /// <summary>Raised after a shop theft attempt resolves (whether decided by shop.theft or theft.check).</summary>
    public static EventPoint<ShopTheftResolvedRaised> ShopTheftResolved { get; } = new(
        "shop.theft_resolved",
        "Raised after a shop theft attempt resolves (whether decided by shop.theft or by the shop's declared theft.check). Use this to apply reputation penalties, fines, or guard alerts when caught without replacing the stealing check.",
        [
            new("shop", ExprType.Text, "The shop event (module:id).", "event"),
            new("member_id", ExprType.Text, "The acting party member's character ID."),
            new("member_name", ExprType.Text, "Its name, to show."),
            new("item", ExprType.Text, "The target item (module:id).", "item"),
            new("cost", ExprType.Number, "The target item's listed cost."),
            new("succeeded", ExprType.Boolean, "True if the theft succeeded, false if caught."),
        ],
        raised =>
        [
            ("shop", ScriptArg.Of(raised.Shop)),
            ("member_id", ScriptArg.Of(raised.MemberId)),
            ("member_name", ScriptArg.Of(raised.MemberName)),
            ("item", ScriptArg.Of(raised.Item)),
            ("cost", ScriptArg.Of(raised.Cost)),
            ("succeeded", ScriptArg.Of(raised.Succeeded)),
        ]);

    /// <summary>Asked when computing a shop's buy or sell price for an item; return a nonnegative multiplier or null for 1.0.</summary>
    public static HookPoint<ShopPriceMultiplierQuery, MultiplierAnswer> ShopPriceMultiplier { get; } = new(
        "shop.price_multiplier",
        "Asked when computing a shop's buy or sell price for an item (read-only). Return a nonnegative multiplier (for example 0.85 for a 15% buy discount or 1.2 for a 20% sell bonus), or null/undefined to leave the base price unchanged.",
        [
            new("shop", ExprType.Text, "The shop event (module:id).", "event"),
            new("action", ExprType.Text, "Price direction: \"buy\" (party buying from shop) or \"sell\" (party selling to shop)."),
            new("item", ExprType.Text, "The item being priced (module:id).", "item"),
            new("base_price", ExprType.Number, "The base price before the multiplier."),
            new("currency", ExprType.Text, "The currency (module:id).", "currency"),
        ],
        query =>
        [
            ("shop", ScriptArg.Of(query.Shop)),
            ("action", ScriptArg.Of(query.Action)),
            ("item", ScriptArg.Of(query.Item)),
            ("base_price", ScriptArg.Of(query.BasePrice)),
            ("currency", ScriptArg.Of(query.Currency)),
        ],
        ExprType.Number,
        answer => new MultiplierAnswer(answer?.Number),
        readOnly: true,
        answerMayBeNull: true,
        nullPasses: true);

    /// <summary>Asked when a shop opens (or refreshes) to dynamically generate per-interaction stock, merchant cash, markup, and offer state.</summary>
    public static HookPoint<ShopStockQuery, ShopStockAnswer> ShopStock { get; } = new(
        "shop.stock",
        "Asked when a shop opens (or refreshes via set_shop_session). Return a JSON array of stock rows ([{ item, count?, remaining?, price?, currency?, charges?, identified?, cursed?, owner?, display_name?, state?, offer? }]) or a JSON object ({ stock?, cash?, markup?, sell_rate?, greeting?, data? }) to populate the transient per-interaction shop session, or null/undefined to use the shop's authored items list.",
        [
            new("shop", ExprType.Text, "The shop event (module:id).", "event"),
            new("speaker_id", ExprType.Text, "ID of the character who speaks, or \"\"."),
            new("speaker_name", ExprType.Text, "Active speaker display name, or \"\"."),
            new("speaker_faction", ExprType.Text, "Active speaker faction, or \"\"."),
            new("speaker_party", ExprType.Text, "ID of the party the speaker is in, or \"\"."),
            new("attitude", ExprType.Number, "Active speaker's dialogue attitude (0 when none)."),
            new("area", ExprType.Text, "Current area (module:id).", "area"),
            new("x", ExprType.Number, "Current party grid X coordinate."),
            new("y", ExprType.Number, "Current party grid Y coordinate."),
            new("elapsed_days", ExprType.Number, "Elapsed campaign days."),
            new("hour", ExprType.Number, "Current calendar hour of day."),
            new("is_daylight", ExprType.Boolean, "True during daylight hours."),
            new("year", ExprType.Number, "Current calendar year."),
            new("month", ExprType.Number, "Current calendar month."),
            new("day", ExprType.Number, "Current calendar day of month."),
            new("party_count", ExprType.Number, "Number of active party members."),
            new("party_ids", ExprType.Text, "Stable character IDs of active party members in party order.", List: true),
            new("party_names", ExprType.Text, "Display names of active party members in party order.", List: true),
            new("session_json", ExprType.Text, "Serialized JSON of any existing transient shop session, or \"{}\" on initial open."),
        ],
        query =>
        [
            ("shop", ScriptArg.Of(query.Shop)),
            ("speaker_id", ScriptArg.Of(query.SpeakerId)),
            ("speaker_name", ScriptArg.Of(query.SpeakerName)),
            ("speaker_faction", ScriptArg.Of(query.SpeakerFaction)),
            ("speaker_party", ScriptArg.Of(query.SpeakerPartyId)),
            ("attitude", ScriptArg.Of(query.Attitude)),
            ("area", ScriptArg.Of(query.Area)),
            ("x", ScriptArg.Of(query.X)),
            ("y", ScriptArg.Of(query.Y)),
            ("elapsed_days", ScriptArg.Of(query.ElapsedDays)),
            ("hour", ScriptArg.Of(query.Hour)),
            ("is_daylight", ScriptArg.Of(query.IsDaylight)),
            ("year", ScriptArg.Of(query.Year)),
            ("month", ScriptArg.Of(query.Month)),
            ("day", ScriptArg.Of(query.Day)),
            ("party_count", ScriptArg.Of(query.PartyCount)),
            ("party_ids", ScriptArg.List(query.PartyIds)),
            ("party_names", ScriptArg.List(query.PartyNames)),
            ("session_json", ScriptArg.Of(query.SessionJson)),
        ],
        ExprType.Text,
        answer => new ShopStockAnswer(answer?.Text),
        answerMayBeNull: true,
        nullPasses: true);

    /// <summary>Asked around shop transactions (buy, sell, give, pool, negotiate, pilfer, repair, uncurse, or custom shop_service actions).</summary>
    public static HookPoint<ShopTransactionQuery, ShopTransactionAnswer> ShopTransaction { get; } = new(
        "shop.transaction",
        "Asked around open-shop transactions (buy, sell, give, pool, negotiate, pilfer, repair, uncurse, or custom shop_service actions). Return a JSON object ({ handled?, allow?, reason?, payer?, recipient?, unit_price?, total_price?, currency?, merchant_cash?, markup?, sell_rate?, greeting?, data?, succeeded?, close_shop?, message? }) to customize payer/recipient, pricing, eligibility, transient merchant state, or full custom settlement, or null/undefined for default settlement.",
        [
            new("shop", ExprType.Text, "The shop event (module:id).", "event"),
            new("action", ExprType.Text, "Transaction kind: \"buy\", \"sell\", \"give\", \"pool\", \"negotiate\", \"pilfer\", \"repair\", \"uncurse\", or a custom shop_service action."),
            new("member_id", ExprType.Text, "Acting member's stable character ID, or \"\"."),
            new("member_name", ExprType.Text, "Acting member's display name, or \"\"."),
            new("payer", ExprType.Text, "Requested payer mode: \"member\" or \"party\"."),
            new("item", ExprType.Text, "Qualified ID of the item involved, or \"\"."),
            new("place", ExprType.Text, "Opaque EntityPlace key of the carried item for sell/give, or \"\"."),
            new("offer", ExprType.Text, "Opaque stock offer handle for buy/pilfer, or \"\"."),
            new("quantity", ExprType.Number, "Requested copy count (>= 1)."),
            new("item_count", ExprType.Number, "Stack/bundle count carried on the item copy or dynamic offer (>= 1)."),
            new("base_price", ExprType.Number, "Base item price scaled by item_count before markup/multipliers."),
            new("unit_price", ExprType.Number, "Computed unit price before this hook."),
            new("total_price", ExprType.Number, "Computed total price (unit_price * quantity) before this hook."),
            new("currency", ExprType.Text, "Qualified ID of the currency, or \"\"."),
            new("remaining", ExprType.Number, "Remaining stock count, or -1 when unlimited or not applicable."),
            new("speaker_id", ExprType.Text, "Active speaker ID, or \"\"."),
            new("speaker_faction", ExprType.Text, "Active speaker faction, or \"\"."),
            new("speaker_party", ExprType.Text, "ID of the party the speaker is in, or \"\"."),
            new("attitude", ExprType.Number, "Active speaker's dialogue attitude (0 when none)."),
            new("merchant_cash", ExprType.Number, "Current transient merchant cash or authored buying balance, or -1 when unlimited."),
            new("markup", ExprType.Number, "Current transient merchant buy markup multiplier (default 1)."),
            new("sell_rate", ExprType.Number, "Current effective merchant sell fraction."),
            new("target", ExprType.Text, "Optional target/argument text for negotiate or custom services."),
            new("session_json", ExprType.Text, "Serialized JSON of the transient per-interaction shop session."),
        ],
        query =>
        [
            ("shop", ScriptArg.Of(query.Shop)),
            ("action", ScriptArg.Of(query.Action)),
            ("member_id", ScriptArg.Of(query.MemberId)),
            ("member_name", ScriptArg.Of(query.MemberName)),
            ("payer", ScriptArg.Of(query.Payer)),
            ("item", ScriptArg.Of(query.Item)),
            ("place", ScriptArg.Of(query.Place)),
            ("offer", ScriptArg.Of(query.Offer)),
            ("quantity", ScriptArg.Of(query.Quantity)),
            ("item_count", ScriptArg.Of(query.ItemCount)),
            ("base_price", ScriptArg.Of(query.BasePrice)),
            ("unit_price", ScriptArg.Of(query.UnitPrice)),
            ("total_price", ScriptArg.Of(query.TotalPrice)),
            ("currency", ScriptArg.Of(query.Currency)),
            ("remaining", ScriptArg.Of(query.Remaining)),
            ("speaker_id", ScriptArg.Of(query.SpeakerId)),
            ("speaker_faction", ScriptArg.Of(query.SpeakerFaction)),
            ("speaker_party", ScriptArg.Of(query.SpeakerPartyId)),
            ("attitude", ScriptArg.Of(query.Attitude)),
            ("merchant_cash", ScriptArg.Of(query.MerchantCash)),
            ("markup", ScriptArg.Of(query.Markup)),
            ("sell_rate", ScriptArg.Of(query.SellRate)),
            ("target", ScriptArg.Of(query.Target)),
            ("session_json", ScriptArg.Of(query.SessionJson)),
        ],
        ExprType.Text,
        answer => new ShopTransactionAnswer(answer?.Text),
        answerMayBeNull: true,
        nullPasses: true);

    /// <summary>Asked when currency is awarded from treasure, loot tables, corpses, pickups, or tactical spoils; return a nonnegative multiplier or null for 1.0.</summary>
    public static HookPoint<LootCurrencyMultiplierQuery, MultiplierAnswer> LootCurrencyMultiplier { get; } = new(
        "loot.currency_multiplier",
        "Asked when currency is awarded from treasure, loot tables, corpses, pickups, or tactical spoils (read-only). Return a nonnegative multiplier (for example 1.2 for a +20% banker bonus), or null/undefined to leave the amount unchanged.",
        [
            new("source", ExprType.Text, "Origin of the currency award: \"treasure\", \"loot_table\", \"corpse\", \"pickup\", or \"tactics\"."),
            new("currency", ExprType.Text, "The currency (module:id).", "currency"),
            new("amount", ExprType.Number, "The base currency amount before the multiplier."),
        ],
        query =>
        [
            ("source", ScriptArg.Of(query.Source)),
            ("currency", ScriptArg.Of(query.Currency)),
            ("amount", ScriptArg.Of(query.Amount)),
        ],
        ExprType.Number,
        answer => new MultiplierAnswer(answer?.Number),
        readOnly: true,
        answerMayBeNull: true,
        nullPasses: true);

    /// <summary>Asked when experience is awarded to the party; return a nonnegative multiplier or null for 1.0.</summary>
    public static HookPoint<ProgressionXpMultiplierQuery, MultiplierAnswer> ProgressionXpMultiplier { get; } = new(
        "progression.xp_multiplier",
        "Asked before experience is split and awarded to the party (read-only). Return a nonnegative multiplier (for example 1.15 for a +15% instructor bonus), or null/undefined to leave the XP award unchanged.",
        [
            new("source", ExprType.Text, "Origin of the XP award (for example \"experience\" or \"combat\")."),
            new("amount", ExprType.Number, "The base XP amount before the multiplier."),
            new("each", ExprType.Boolean, "True when each eligible member receives the full amount rather than splitting it."),
        ],
        query =>
        [
            ("source", ScriptArg.Of(query.Source)),
            ("amount", ScriptArg.Of(query.Amount)),
            ("each", ScriptArg.Of(query.Each)),
        ],
        ExprType.Number,
        answer => new MultiplierAnswer(answer?.Number),
        readOnly: true,
        answerMayBeNull: true,
        nullPasses: true);

    /// <summary>Asked when distributing an experience award across party members; return JSON per-member XP shares or null for default experience_to splitting.</summary>
    public static HookPoint<ProgressionXpDistributeQuery, ProgressionXpDistributeAnswer> ProgressionXpDistribute { get; } = new(
        "progression.xp_distribute",
        "Asked before an experience award is split among party members (read-only). Return a JSON array of per-member XP numbers in party order (for example \"[450, 450, 0]\") or a JSON object keyed by character ID (for example \"{\\\"aria.1\\\": 450, \\\"borin.2\\\": 450}\"), or null/undefined to use the ruleset's default experience_to splitting.",
        [
            new("source", ExprType.Text, "Origin of the XP award (for example \"experience\" or \"combat\")."),
            new("amount", ExprType.Number, "Total XP award after xp_multiplier and keyed XP modifiers."),
            new("each", ExprType.Boolean, "True when the award requested giving the full amount to each eligible member."),
            new("party_count", ExprType.Number, "Total number of party members."),
            new("survivor_count", ExprType.Number, "Number of standing/surviving party members."),
            new("non_survivor_count", ExprType.Number, "Number of fallen/non-surviving party members."),
            new("members", ExprType.Text, "Stable character IDs of every party member in deterministic party order.", List: true),
            new("survivors", ExprType.Text, "Stable character IDs of standing/surviving party members in party order.", List: true),
            new("non_survivors", ExprType.Text, "Stable character IDs of fallen/non-surviving party members in party order.", List: true),
        ],
        query =>
        [
            ("source", ScriptArg.Of(query.Source)),
            ("amount", ScriptArg.Of(query.Amount)),
            ("each", ScriptArg.Of(query.Each)),
            ("party_count", ScriptArg.Of(query.PartyCount)),
            ("survivor_count", ScriptArg.Of(query.SurvivorCount)),
            ("non_survivor_count", ScriptArg.Of(query.NonSurvivorCount)),
            ("members", ScriptArg.List(query.Members)),
            ("survivors", ScriptArg.List(query.Survivors)),
            ("non_survivors", ScriptArg.List(query.NonSurvivors)),
        ],
        ExprType.Text,
        answer => new ProgressionXpDistributeAnswer(answer?.Text),
        readOnly: true,
        answerMayBeNull: true,
        nullPasses: true);

    /// <summary>Raised once per earned level immediately before the class level HP expression is evaluated, in deterministic member and level order.</summary>
    public static EventPoint<AdvancementBeforeLevelUpRaised> AdvancementBeforeLevelUp { get; } = new(
        "advancement.before_level_up",
        "Raised once per earned character level immediately before the class level HP expression (or advancement.level_hp) is evaluated, in deterministic member and ascending level order. Handlers have full dice and write access (roll(), op()) so random stat gains or pre-level adjustments run and consume RNG before the HP roll, and updated attributes/modifiers are already live when HP and track maxima are computed.",
        [
            new("character_id", ExprType.Text, "Stable character ID."),
            new("name", ExprType.Text, "Character display name."),
            new("class", ExprType.Text, "Qualified ID (module:id) of the class the level is about to be taken in, or \"\" for classless characters.", "class"),
            new("level", ExprType.Number, "Current total character level before taking this level."),
            new("next_level", ExprType.Number, "Total character level about to be reached (level + 1)."),
            new("class_level", ExprType.Number, "Current level in the class before taking this level (0 for classless characters)."),
            new("next_class_level", ExprType.Number, "Level in the class about to be reached (class_level + 1, or 0 for classless characters)."),
            new("trained", ExprType.Boolean, "True when raised from a paid training event; false for immediate or free advancement."),
        ],
        raised =>
        [
            ("character_id", ScriptArg.Of(raised.CharacterId)),
            ("name", ScriptArg.Of(raised.Name)),
            ("class", ScriptArg.Of(raised.Class)),
            ("level", ScriptArg.Of(raised.Level)),
            ("next_level", ScriptArg.Of(raised.NextLevel)),
            ("class_level", ScriptArg.Of(raised.ClassLevel)),
            ("next_class_level", ScriptArg.Of(raised.NextClassLevel)),
            ("trained", ScriptArg.Of(raised.Trained)),
        ]);

    /// <summary>Asked once per earned level immediately after advancement.before_level_up and before evaluating the class level HP expression.</summary>
    public static HookPoint<AdvancementLevelHpQuery, AdvancementLevelHpAnswer> AdvancementLevelHp { get; } = new(
        "advancement.level_hp",
        "Asked once per earned level after advancement.before_level_up and immediately before the engine evaluates the class's stored level HP roll ($.levels[n].hp / $.hp_formula). Return a numeric string (for example String(kept)) or JSON object ({ kept } or { hp_gain }) to supply the stored per-level HP gain (LevelTaken.Gain) without rolling the class HP expression, or return null/undefined to evaluate the class HP expression normally. Any dynamic class hp_bonus / hp_bonus_formula continues to apply separately via Evaluator.LevelBonus. Example: `{ when: () => true, run: () => JSON.stringify({ kept: roll(8) }) }`.",
        [
            new("character_id", ExprType.Text, "Stable character ID."),
            new("name", ExprType.Text, "Character display name."),
            new("class", ExprType.Text, "Qualified ID (module:id) of the class the level is being taken in, or \"\" for classless characters.", "class"),
            new("level", ExprType.Number, "New total character level being taken."),
            new("class_level", ExprType.Number, "New level in the advanced class (0 for classless characters)."),
            new("trained", ExprType.Boolean, "True when raised from a paid training event; false for immediate or free advancement."),
        ],
        query =>
        [
            ("character_id", ScriptArg.Of(query.CharacterId)),
            ("name", ScriptArg.Of(query.Name)),
            ("class", ScriptArg.Of(query.Class)),
            ("level", ScriptArg.Of(query.Level)),
            ("class_level", ScriptArg.Of(query.ClassLevel)),
            ("trained", ScriptArg.Of(query.Trained)),
        ],
        ExprType.Text,
        answer => new AdvancementLevelHpAnswer(answer?.Text),
        answerMayBeNull: true,
        nullPasses: true);

    /// <summary>Raised once per earned level during advancement, immediately after that level is applied, in deterministic member and level order.</summary>
    public static EventPoint<AdvancementLevelUpRaised> AdvancementLevelUp { get; } = new(
        "advancement.level_up",
        "Raised once per earned character level immediately after that level is applied (in deterministic member order and ascending level order). Handlers may roll dice and mutate stats, tracks, skills, features, modifiers, maps, and bitsets before any subsequent due level runs.",
        [
            new("character_id", ExprType.Text, "Stable character ID."),
            new("name", ExprType.Text, "Character display name."),
            new("class", ExprType.Text, "Qualified ID (module:id) of the class the level was taken in, or \"\" for classless characters.", "class"),
            new("level", ExprType.Number, "New total character level."),
            new("class_level", ExprType.Number, "New level in the advanced class (0 for classless characters)."),
            new("hp_gain", ExprType.Number, "Level-track gain applied for this level."),
            new("trained", ExprType.Boolean, "True when raised from a paid training event; false for immediate or free advancement."),
        ],
        raised =>
        [
            ("character_id", ScriptArg.Of(raised.CharacterId)),
            ("name", ScriptArg.Of(raised.Name)),
            ("class", ScriptArg.Of(raised.Class)),
            ("level", ScriptArg.Of(raised.Level)),
            ("class_level", ScriptArg.Of(raised.ClassLevel)),
            ("hp_gain", ScriptArg.Of(raised.HpGain)),
            ("trained", ScriptArg.Of(raised.Trained)),
        ]);

    /// <summary>Asked after a character gains a level to drive interactive or pre-supplied advancement choices (such as spell school/spell picks).</summary>
    public static HookPoint<AdvancementStepQuery, AdvancementStepAnswer> AdvancementStep { get; } = new(
        "advancement.step",
        "Asked after a character gains a level (and again after each player/agent choice) so a ruleset can present validated interactive choices (for example spell school and spell picks) without pausing an event handler. Return a JSON object { step, prompt, options: [{ id, label, description? }], allow_cancel? } to prompt the player/agent (auto-consuming matching --choice <step>=<id> in headless runs), { error } to reject an invalid selection and re-prompt, or { done: true, message? } / null / undefined when finished. Handlers have full dice and write access (roll(), op()).",
        [
            new("character_id", ExprType.Text, "Advancing character's stable ID."),
            new("character_name", ExprType.Text, "Advancing character's display name."),
            new("class_id", ExprType.Text, "Class in which the level was gained (module:id), or empty for classless rulesets.", "class"),
            new("level", ExprType.Number, "New total character level."),
            new("class_level", ExprType.Number, "New level in the gained class (0 for classless rulesets)."),
            new("trained", ExprType.Boolean, "True when the level was gained via paid training."),
            new("step", ExprType.Text, "Current step ID being answered (empty on initial entry for this level)."),
            new("selected", ExprType.Text, "Option ID just chosen for step (empty on initial entry)."),
            new("choices_json", ExprType.Text, "JSON object mapping previously accepted step IDs to their chosen option IDs for this level."),
        ],
        query =>
        [
            ("character_id", ScriptArg.Of(query.CharacterId)),
            ("character_name", ScriptArg.Of(query.CharacterName)),
            ("class_id", ScriptArg.Of(query.ClassId)),
            ("level", ScriptArg.Of(query.Level)),
            ("class_level", ScriptArg.Of(query.ClassLevel)),
            ("trained", ScriptArg.Of(query.Trained)),
            ("step", ScriptArg.Of(query.Step)),
            ("selected", ScriptArg.Of(query.Selected)),
            ("choices_json", ScriptArg.Of(query.ChoicesJson)),
        ],
        ExprType.Text,
        answer => new AdvancementStepAnswer(answer?.Text),
        answerMayBeNull: true,
        nullPasses: true);

    /// <summary>Asked before a character changes class (reclass, out-of-training change_class or a promotion); return a non-empty refusal message to block, or null/"" to allow.</summary>
    public static HookPoint<AdvancementClassChangeCheckQuery, AdvancementClassChangeCheckAnswer> AdvancementClassChangeCheck { get; } = new(
        "advancement.class_change_check",
        "Asked before a character changes class via change_class, reclass or a promotion (read-only). Return a non-empty refusal message to block the class change, or null/undefined/\"\" to allow it.",
        [
            new("character_id", ExprType.Text, "Stable character ID."),
            new("name", ExprType.Text, "Character display name."),
            new("from_class", ExprType.Text, "Qualified ID (module:id) of the character's current class.", "class"),
            new("to_class", ExprType.Text, "Qualified ID (module:id) of the target class.", "class"),
            new("level", ExprType.Number, "Character's current level before changing class."),
            new("experience", ExprType.Number, "Character's current experience before changing class."),
            new("promotion", ExprType.Boolean, "True for a promotion, which keeps level and experience."),
        ],
        query =>
        [
            ("character_id", ScriptArg.Of(query.CharacterId)),
            ("name", ScriptArg.Of(query.Name)),
            ("from_class", ScriptArg.Of(query.FromClass)),
            ("to_class", ScriptArg.Of(query.ToClass)),
            ("level", ScriptArg.Of(query.Level)),
            ("experience", ScriptArg.Of(query.Experience)),
            ("promotion", ScriptArg.Of(query.Promotion)),
        ],
        ExprType.Text,
        answer => new AdvancementClassChangeCheckAnswer(answer?.Text),
        readOnly: true,
        answerMayBeNull: true,
        nullPasses: true);

    /// <summary>Raised immediately after a character changes class via change_class, reclass or a promotion.</summary>
    public static EventPoint<AdvancementClassChangedRaised> AdvancementClassChanged { get; } = new(
        "advancement.class_changed",
        "Raised immediately after a character changes class: by change_class or reclass (which reset level/XP) or by a promotion (which keeps them). Ineligible gear is stowed after the handlers run. Use this to cap/raise attributes by race/class rules, record pre-change level, and update or defer derived fields until the next advancement.level_up.",
        [
            new("character_id", ExprType.Text, "Stable character ID."),
            new("name", ExprType.Text, "Character display name."),
            new("from_class", ExprType.Text, "Qualified ID (module:id) of the previous class.", "class"),
            new("to_class", ExprType.Text, "Qualified ID (module:id) of the new class.", "class"),
            new("previous_level", ExprType.Number, "Character level before changing class."),
            new("previous_experience", ExprType.Number, "Character experience before changing class."),
            new("unequipped", ExprType.Text, "Qualified item IDs unequipped into pack during the class change (ineligible gear, or all non-cursed gear when unequip_all_non_cursed is enabled).", "item", List: true),
            new("promotion", ExprType.Boolean, "True for a promotion, which keeps level and experience."),
        ],
        raised =>
        [
            ("character_id", ScriptArg.Of(raised.CharacterId)),
            ("name", ScriptArg.Of(raised.Name)),
            ("from_class", ScriptArg.Of(raised.FromClass)),
            ("to_class", ScriptArg.Of(raised.ToClass)),
            ("previous_level", ScriptArg.Of(raised.PreviousLevel)),
            ("previous_experience", ScriptArg.Of(raised.PreviousExperience)),
            ("unequipped", ScriptArg.List(raised.Unequipped)),
            ("promotion", ScriptArg.Of(raised.Promotion)),
        ]);

    /// <summary>Raised after a rest event finishes or is interrupted by a wandering encounter or camp ambush.</summary>
    public static EventPoint<RestCompletedRaised> RestCompleted { get; } = new(
        "rest.completed",
        "Raised after a rest event completes recovery (interrupted = false) or is cut short (interrupted = true, with the reason). A rest cut short gives only the periods that passed whole.",
        [
            new("area", ExprType.Text, "The area where the party rested (module:id).", "area"),
            new("hours", ExprType.Number, "Total game hours elapsed during the rest attempt (0 for immediate rest), counting part of a period."),
            new("interrupted", ExprType.Boolean, "True if something cut the rest short."),
            new("reason", ExprType.Text, "What cut it short: \"wandering\", \"ambush\", \"rest.tick\", \"held\" when a menu, service or fight opened, or the reason an interrupt operation gave. Empty when nothing did."),
        ],
        raised =>
        [
            ("area", ScriptArg.Of(raised.Area)),
            ("hours", ScriptArg.Of(raised.Hours)),
            ("interrupted", ScriptArg.Of(raised.Interrupted)),
            ("reason", ScriptArg.Of(raised.Reason)),
        ]);

    /// <summary>Raised once after every successful exploration action that consumes a turn.</summary>
    public static EventPoint<TurnAfterRaised> TurnAfter { get; } = new(
        "turn.after",
        "Raised once after every successful world-mutating exploration action (move, pass, use, interact, cast, talk, pickup, drop, throw, or mutating script command). Refused commands and read-only queries (look, status, inspect) never raise it.",
        [
            new("turn", ExprType.Number, "The new persisted exploration action-turn counter (campaign.turns)."),
            new("action", ExprType.Text, "Action category (move, pass, use, cast, interact, talk, pickup, drop, throw, equip, act, command)."),
            new("verb", ExprType.Text, "The top-level command verb that ran."),
            new("cost", ExprType.Number, "Turn cost consumed by this action (usually 1)."),
            new("area", ExprType.Text, "Current area qualified ID (module:id).", "area"),
            new("steps", ExprType.Number, "Current movement step counter (campaign.steps)."),
        ],
        raised =>
        [
            ("turn", ScriptArg.Of(raised.Turn)),
            ("action", ScriptArg.Of(raised.Action)),
            ("verb", ScriptArg.Of(raised.Verb)),
            ("cost", ScriptArg.Of(raised.Cost)),
            ("area", ScriptArg.Of(raised.Area)),
            ("steps", ScriptArg.Of(raised.Steps)),
        ]);

    /// <summary>Raised when it is the turn of someone standing by themselves in the party's area.</summary>
    public static EventPoint<CharacterTurnRaised> CharacterTurn { get; } = new(
        "character.turn",
        "Raised for each character standing by themselves in the party's area when their turn comes as the party explores (every acts_every_turns turns). Use it with behavior.movement \"script\", or alongside the other movements, to decide what they do with move_character, push_party, set_behavior and other operations.",
        [
            new("character", ExprType.Text, "The character's ID.", "character"),
            new("name", ExprType.Text, "The character's display name."),
            new("area", ExprType.Text, "Current area qualified ID (module:id).", "area"),
            new("x", ExprType.Number, "Its current X coordinate."),
            new("y", ExprType.Number, "Its current Y coordinate."),
            new("state", ExprType.Text, "Its current behavior state."),
            new("movement", ExprType.Text, "How it moves now (still, wander, patrol, chase, script)."),
            new("turn", ExprType.Number, "Current persisted exploration action-turn counter (campaign.turns)."),
            new("party_x", ExprType.Number, "Party's current X coordinate."),
            new("party_y", ExprType.Number, "Party's current Y coordinate."),
            new("distance", ExprType.Number, "Manhattan distance to the party."),
        ],
        raised =>
        [
            ("character", ScriptArg.Of(raised.Character)),
            ("name", ScriptArg.Of(raised.Name)),
            ("area", ScriptArg.Of(raised.Area)),
            ("x", ScriptArg.Of(raised.X)),
            ("y", ScriptArg.Of(raised.Y)),
            ("state", ScriptArg.Of(raised.State)),
            ("movement", ScriptArg.Of(raised.Movement)),
            ("turn", ScriptArg.Of(raised.Turn)),
            ("party_x", ScriptArg.Of(raised.PartyX)),
            ("party_y", ScriptArg.Of(raised.PartyY)),
            ("distance", ScriptArg.Of(raised.Distance)),
        ]);

    /// <summary>Asked when a player executes a verb on a reachable area object, before declarative verb rules run.</summary>
    public static HookPoint<AreaObjectVerbQuery, AreaObjectVerbAnswer> AreaObjectVerb { get; } = new(
        "area.object_verb",
        "Asked when a player runs a verb (open, use, search, pull, unlock, etc.) on a reachable area object. Return true if the script handled the verb (skipping declarative verb rules/refusal), or false/null/undefined to fall through.",
        [
            new("area", ExprType.Text, "Current area qualified ID (module:id).", "area"),
            new("object", ExprType.Text, "The area object's ID."),
            new("name", ExprType.Text, "The area object's display name."),
            new("kind", ExprType.Text, "The object's declared kind (empty string when unset)."),
            new("tags", ExprType.Text, "Tags declared on the object.", List: true),
            ScriptField.RecordOf("at", FormationHooks.Point, "Object's current grid cell [x, y]."),
            new("verb", ExprType.Text, "Canonical lowercase verb (open, use, search, look, pull, ...)."),
            new("item", ExprType.Text, "Optional item token or ID when the command named an item (use <item> on <obj>), or null.", Nullable: true),
            new("spell", ExprType.Text, "Optional spell token when the command named a spell (cast <spell> at <obj>), or null.", Nullable: true),
            ScriptField.ScalarMap("state", "Persisted key-value state entries on this object."),
        ],
        query =>
        [
            ("area", ScriptArg.Of(query.Area)),
            ("object", ScriptArg.Of(query.Object)),
            ("name", ScriptArg.Of(query.Name)),
            ("kind", ScriptArg.Of(query.Kind)),
            ("tags", ScriptArg.List(query.Tags)),
            ("at", FormationHooks.Arg(new BoardPoint(query.X, query.Y))),
            ("verb", ScriptArg.Of(query.Verb)),
            ("item", query.Item is not null ? ScriptArg.Of(query.Item) : ScriptArg.Null),
            ("spell", query.Spell is not null ? ScriptArg.Of(query.Spell) : ScriptArg.Null),
            ("state", ScriptArg.Map(query.State.Select(kv => new KeyValuePair<string, Value>(kv.Key, Value.Of(kv.Value))))),
        ],
        ExprType.Boolean,
        answer => new AreaObjectVerbAnswer(answer?.Boolean),
        answerMayBeNull: true,
        nullPasses: true,
        falsePasses: true);

    /// <summary>Raised when a turn-based combat finishes (win, lose, flee, or draw).</summary>
    public static EventPoint<CombatEndedRaised> CombatEnded { get; } = new(
        "combat.ended",
        "Raised after a turn-based combat resolves (win, lose, flee, or draw), after spoils/XP are tallied and before on_win/on_flee/on_lose follow-up events run.",
        [
            new("area", ExprType.Text, "The area where combat occurred (module:id).", "area"),
            new("encounter", ExprType.Text, "The encounter definition (module:id).", "encounter"),
            new("outcome", ExprType.Text, "Outcome: \"win\", \"lose\", \"flee\", or \"draw\"."),
            new("rounds", ExprType.Number, "Number of combat rounds elapsed."),
            new("enemies", ExprType.Text, "Character definition IDs (module:id) present on the enemy side.", "character", List: true),
            new("defeated_enemies", ExprType.Text, "Character definition IDs (module:id) of the enemies defeated during combat.", "character", List: true),
        ],
        raised =>
        [
            ("area", ScriptArg.Of(raised.Area)),
            ("encounter", ScriptArg.Of(raised.Encounter)),
            ("outcome", ScriptArg.Of(raised.Outcome)),
            ("rounds", ScriptArg.Of(raised.Rounds)),
            ("enemies", ScriptArg.List(raised.Templates)),
            ("defeated_enemies", ScriptArg.List(raised.Defeated)),
        ]);

    /// <summary>Asked when a party member casts a field spell (after verifying knowledge and paying costs).</summary>
    public static HookPoint<SpellFieldCastQuery, SpellFieldCastAnswer> SpellFieldCast { get; } = new(
        "spell.field_cast",
        "Asked when a character casts a field-castable spell via `cast`, after costs are paid. Return true to handle the spell effect in TypeScript (skipping default field.text/field.operations), or false/null/undefined to run the spell's authored field block.",
        [
            new("caster", ExprType.Text, "Name of the party member casting the spell."),
            new("caster_id", ExprType.Text, "Character ID of the caster."),
            new("spell", ExprType.Text, "Spell definition qualified ID (module:id).", "spell"),
            new("target", ExprType.Text, "Resolved target label (ally's name, direction, or empty string)."),
            new("target_id", ExprType.Text, "Character ID of the party member it targets, or \"\"."),
            new("arg", ExprType.Text, "Raw trailing argument passed to `cast` (empty string when omitted)."),
            new("area", ExprType.Text, "Current area qualified ID (module:id).", "area"),
            new("x", ExprType.Number, "Party grid X coordinate."),
            new("y", ExprType.Number, "Party grid Y coordinate."),
            new("facing", ExprType.Text, "Party facing (north, east, south, west)."),
        ],
        query =>
        [
            ("caster", ScriptArg.Of(query.Caster)),
            ("caster_id", ScriptArg.Of(query.CasterId)),
            ("spell", ScriptArg.Of(query.Spell)),
            ("target", ScriptArg.Of(query.Target)),
            ("target_id", ScriptArg.Of(query.TargetId)),
            ("arg", ScriptArg.Of(query.Arg)),
            ("area", ScriptArg.Of(query.Area)),
            ("x", ScriptArg.Of(query.X)),
            ("y", ScriptArg.Of(query.Y)),
            ("facing", ScriptArg.Of(query.Facing)),
        ],
        ExprType.Boolean,
        answer => new SpellFieldCastAnswer(answer?.Boolean),
        answerMayBeNull: true,
        nullPasses: true,
        falsePasses: true);

    /// <summary>Asked when a party member casts a spell in any out-of-combat context (field, character, treasure, or custom) after costs and success/backfire rolls.</summary>
    public static HookPoint<SpellCastContextQuery, SpellCastContextAnswer> SpellCastContext { get; } = new(
        "spell.cast_context",
        "Asked when a character casts a spell in any out-of-combat context (\"field\", \"character\", \"treasure\", or custom), after power bounds, costs (tracks/pools/reagents), and power.success/backfire rolls resolve. Return true to handle the effect in TypeScript, or false/null/undefined to fall through to spell.field_cast (for context \"field\") and authored field operations.",
        [
            new("context", ExprType.Text, "Cast context name (\"field\", \"character\", \"treasure\", or custom)."),
            new("caster", ExprType.Text, "Display name of the casting party member."),
            new("caster_id", ExprType.Text, "Stable character ID of the casting party member."),
            new("spell", ExprType.Text, "Spell definition qualified ID (module:id).", "spell"),
            new("power", ExprType.Number, "Effective chosen cast power level (>= 1)."),
            new("max_power", ExprType.Number, "Maximum allowed cast power level for this cast (>= 1)."),
            new("succeeded", ExprType.Boolean, "True if cast succeeded (or spell declares no power.success check); false if it fizzled/backfired."),
            new("backfired", ExprType.Boolean, "True if the cast failed and triggered power.backfire."),
            new("target", ExprType.Text, "Resolved target label (ally's name, direction, or empty string)."),
            new("target_id", ExprType.Text, "Character ID of the party member it targets, or \"\"."),
            new("arg", ExprType.Text, "Raw trailing target/argument token (empty string when omitted)."),
            new("area", ExprType.Text, "Current area qualified ID (module:id).", "area"),
            new("x", ExprType.Number, "Party grid X coordinate."),
            new("y", ExprType.Number, "Party grid Y coordinate."),
            new("facing", ExprType.Text, "Party facing (north, east, south, west)."),
        ],
        query =>
        [
            ("context", ScriptArg.Of(query.Context)),
            ("caster", ScriptArg.Of(query.Caster)),
            ("caster_id", ScriptArg.Of(query.CasterId)),
            ("spell", ScriptArg.Of(query.Spell)),
            ("power", ScriptArg.Of(query.Power)),
            ("max_power", ScriptArg.Of(query.MaxPower)),
            ("succeeded", ScriptArg.Of(query.Succeeded)),
            ("backfired", ScriptArg.Of(query.Backfired)),
            ("target", ScriptArg.Of(query.Target)),
            ("target_id", ScriptArg.Of(query.TargetId)),
            ("arg", ScriptArg.Of(query.Arg)),
            ("area", ScriptArg.Of(query.Area)),
            ("x", ScriptArg.Of(query.X)),
            ("y", ScriptArg.Of(query.Y)),
            ("facing", ScriptArg.Of(query.Facing)),
        ],
        ExprType.Boolean,
        answer => new SpellCastContextAnswer(answer?.Boolean),
        answerMayBeNull: true,
        nullPasses: true,
        falsePasses: true);

    /// <summary>Asked when a combatant casts a spell during turn-based combat, after costs and success/backfire rolls.</summary>
    public static HookPoint<SpellCombatCastQuery, SpellCombatCastAnswer> SpellCombatCast { get; } = new(
        "spell.combat_cast",
        "Asked when a combatant casts a spell in turn-based combat after costs and power.success/backfire rolls resolve. Return true to handle the combat spell effect in TypeScript (skipping the authored effect action), or false/null/undefined to run the authored effect action.",
        [
            new("caster", ExprType.Text, "Display name of the casting combatant."),
            new("caster_id", ExprType.Text, "Stable combatant or character ID of the caster."),
            new("spell", ExprType.Text, "Spell definition qualified ID (module:id).", "spell"),
            new("power", ExprType.Number, "Effective chosen cast power level (>= 1)."),
            new("max_power", ExprType.Number, "Maximum allowed cast power level for this cast (>= 1)."),
            new("succeeded", ExprType.Boolean, "True if cast succeeded (or spell declares no power.success check); false if it fizzled/backfired."),
            new("backfired", ExprType.Boolean, "True if the cast failed and triggered power.backfire."),
            new("targets", ExprType.Text, "Target combatant IDs selected for this spell cast.", List: true),
            new("round", ExprType.Number, "Current combat round."),
        ],
        query =>
        [
            ("caster", ScriptArg.Of(query.Caster)),
            ("caster_id", ScriptArg.Of(query.CasterId)),
            ("spell", ScriptArg.Of(query.Spell)),
            ("power", ScriptArg.Of(query.Power)),
            ("max_power", ScriptArg.Of(query.MaxPower)),
            ("succeeded", ScriptArg.Of(query.Succeeded)),
            ("backfired", ScriptArg.Of(query.Backfired)),
            ("targets", ScriptArg.List(query.Targets)),
            ("round", ScriptArg.Of(query.Round)),
        ],
        ExprType.Boolean,
        answer => new SpellCombatCastAnswer(answer?.Boolean),
        answerMayBeNull: true,
        nullPasses: true,
        falsePasses: true);

    /// <summary>Raised after any field/context spell cast finishes resolving.</summary>
    public static EventPoint<SpellCastRaised> SpellCast { get; } = new(
        "spell.cast",
        "Raised after a party member finishes casting an out-of-combat spell (whether resolved by spell.cast_context, spell.field_cast, authored field operations, or fizzle/backfire).",
        [
            new("caster", ExprType.Text, "Name of the party member who cast the spell."),
            new("caster_id", ExprType.Text, "Character ID of the caster."),
            new("spell", ExprType.Text, "Spell definition qualified ID (module:id).", "spell"),
            new("target", ExprType.Text, "Resolved target label (ally's name, direction, or empty string)."),
            new("target_id", ExprType.Text, "Character ID of the party member it targets, or \"\"."),
            new("arg", ExprType.Text, "Raw trailing argument passed to `cast` (empty string when omitted)."),
            new("area", ExprType.Text, "Current area qualified ID (module:id).", "area"),
            new("x", ExprType.Number, "Party grid X coordinate."),
            new("y", ExprType.Number, "Party grid Y coordinate."),
            new("facing", ExprType.Text, "Party facing (north, east, south, west)."),
            new("handled_by_script", ExprType.Boolean, "True when a spell.cast_context or spell.field_cast hook handled the effect."),
            new("context", ExprType.Text, "Cast context name (\"field\", \"character\", \"treasure\", or custom)."),
            new("power", ExprType.Number, "Effective chosen cast power level (>= 1)."),
            new("succeeded", ExprType.Boolean, "True when the cast succeeded; false when power.success failed."),
            new("backfired", ExprType.Boolean, "True when power.backfire triggered."),
        ],
        raised =>
        [
            ("caster", ScriptArg.Of(raised.Caster)),
            ("caster_id", ScriptArg.Of(raised.CasterId)),
            ("spell", ScriptArg.Of(raised.Spell)),
            ("target", ScriptArg.Of(raised.Target)),
            ("target_id", ScriptArg.Of(raised.TargetId)),
            ("arg", ScriptArg.Of(raised.Arg)),
            ("area", ScriptArg.Of(raised.Area)),
            ("x", ScriptArg.Of(raised.X)),
            ("y", ScriptArg.Of(raised.Y)),
            ("facing", ScriptArg.Of(raised.Facing)),
            ("handled_by_script", ScriptArg.Of(raised.HandledByScript)),
            ("context", ScriptArg.Of(raised.Context)),
            ("power", ScriptArg.Of(raised.Power)),
            ("succeeded", ScriptArg.Of(raised.Succeeded)),
            ("backfired", ScriptArg.Of(raised.Backfired)),
        ]);

    /// <summary>Raised after a board object finishes sliding via <c>slide_object</c>.</summary>
    public static EventPoint<BoardObjectSlidRaised> BoardObjectSlid { get; } = new(
        "board.object_slid",
        "Raised after a grid board object slides via slide_object (whether it moved 0 or more cells), exposing the start cell, resting cell, distance, what stopped it, and the blocking object or actor ID.",
        [
            new("area", ExprType.Text, "Area qualified ID (module:id) where the object slid.", "area"),
            new("object", ExprType.Text, "The board object's ID."),
            new("kind", ExprType.Text, "The board object's kind."),
            new("direction", ExprType.Text, "Cardinal direction slid (north, east, south, west)."),
            ScriptField.RecordOf("from", FormationHooks.Point, "Starting grid cell { x, y } before sliding."),
            ScriptField.RecordOf("to", FormationHooks.Point, "Resting grid cell { x, y } after sliding."),
            new("distance", ExprType.Number, "Number of grid cells moved (0 when immediately blocked)."),
            new("stopped_by", ExprType.Text, "What stopped the slide: \"wall\", \"edge\", \"terrain\", \"object\", \"character\", \"party\", or \"distance\"."),
            new("blocker", ExprType.Text, "ID of the blocking board object or actor, or \"\" when stopped by a wall, edge, terrain, party, or max distance."),
        ],
        raised =>
        [
            ("area", ScriptArg.Of(raised.Area)),
            ("object", ScriptArg.Of(raised.Object)),
            ("kind", ScriptArg.Of(raised.Kind)),
            ("direction", ScriptArg.Of(raised.Direction)),
            ("from", FormationHooks.Arg(new BoardPoint(raised.FromX, raised.FromY))),
            ("to", FormationHooks.Arg(new BoardPoint(raised.ToX, raised.ToY))),
            ("distance", ScriptArg.Of(raised.Distance)),
            ("stopped_by", ScriptArg.Of(raised.StoppedBy)),
            ("blocker", ScriptArg.Of(raised.Blocker ?? "")),
        ]);

    /// <summary>Intercepts a non-debug overhead/isometric board cell click (<c>click x y</c> or viewport pick). Return <c>true</c> to mark handled, or <c>null</c>/<c>false</c> for default inspect/step/select behavior.</summary>
    public static HookPoint<BoardCellClickedQuery, BoardCellClickedAnswer> BoardCellClicked { get; } = new(
        "board.cell_clicked",
        "Optional hook invoked when a player clicks a grid cell in an overhead/isometric viewport (or runs `click x y`). Return true if the script handled the click; return null or false to run default occupant inspect / adjacent step / silent select behavior.",
        [
            new("area", ExprType.Text, "Area qualified ID (module:id).", "area"),
            new("x", ExprType.Number, "Clicked logical cell X coordinate."),
            new("y", ExprType.Number, "Clicked logical cell Y coordinate."),
            new("party_x", ExprType.Number, "Current party cell X coordinate."),
            new("party_y", ExprType.Number, "Current party cell Y coordinate."),
            new("distance", ExprType.Number, "Manhattan distance from the party cell to the clicked cell."),
            new("object_id", ExprType.Text, "ID of the board object occupying the clicked cell, or empty string."),
            new("actor_id", ExprType.Text, "ID of whoever stands by themselves in the clicked cell (a character, or a party that travels together), or empty string."),
            new("passable", ExprType.Boolean, "True when the clicked cell is orthogonally adjacent and passable for stepping."),
        ],
        query =>
        [
            ("area", ScriptArg.Of(query.Area)),
            ("x", ScriptArg.Of(query.X)),
            ("y", ScriptArg.Of(query.Y)),
            ("party_x", ScriptArg.Of(query.PartyX)),
            ("party_y", ScriptArg.Of(query.PartyY)),
            ("distance", ScriptArg.Of(query.Distance)),
            ("object_id", ScriptArg.Of(query.ObjectId)),
            ("actor_id", ScriptArg.Of(query.ActorId)),
            ("passable", ScriptArg.Of(query.Passable)),
        ],
        ExprType.Boolean,
        answer => new BoardCellClickedAnswer(answer?.Boolean),
        answerMayBeNull: true,
        nullPasses: true,
        falsePasses: true);

    /// <summary>Raised whenever the party enters an area (initial start, exits/doors, teleports, pits, travel, or wipe/respawn).</summary>
    public static EventPoint<AreaEnteredRaised> AreaEntered { get; } = new(
        "area.entered",
        "Raised when the party enters an area on campaign start or area transition (exits, teleports, pits, travel, respawn, or wipe).",
        [
            new("area", ExprType.Text, "Entered area qualified ID (module:id).", "area"),
            new("from_area", ExprType.Text, "Previous area qualified ID (module:id), or \"\" on initial campaign start."),
            new("entry", ExprType.Text, "Named entry point used to enter the area, or \"\" when entered by edge or coordinates."),
            new("x", ExprType.Number, "Party arrival grid X coordinate."),
            new("y", ExprType.Number, "Party arrival grid Y coordinate."),
        ],
        raised =>
        [
            ("area", ScriptArg.Of(raised.Area)),
            ("from_area", ScriptArg.Of(raised.FromArea)),
            ("entry", ScriptArg.Of(raised.Entry)),
            ("x", ScriptArg.Of(raised.X)),
            ("y", ScriptArg.Of(raised.Y)),
        ]);

    /// <summary>Raised whenever a player matches a keyword topic in a scene or topic-table dialogue.</summary>
    public static EventPoint<DialogueTopicAskedRaised> DialogueTopicAsked { get; } = new(
        "dialogue.topic_asked",
        "Raised after a player asks a matched keyword topic during a scene or ask conversation (including topic-table entries), after attitude_delta and once-tracking are recorded and before any topic next event runs.",
        [
            new("speaker", ExprType.Text, "Resolved speaker ID (the ID of the character who speaks, an authored speaker_id, or a speaker name; empty when unnamed)."),
            new("topic", ExprType.Text, "Matched topic primary keyword (normalized lowercase)."),
            new("query", ExprType.Text, "Raw keyword query entered by the player."),
            new("table", ExprType.Text, "Qualified ID (module:id) of the topic-table that supplied the topic, or \"\" for a scene/event-local topic."),
            new("area", ExprType.Text, "Current area qualified ID (module:id).", "area"),
            new("attitude", ExprType.Number, "Speaker's persisted attitude after any attitude_delta on the topic."),
            new("first_time", ExprType.Boolean, "True the first time this speaker was asked this topic."),
        ],
        raised =>
        [
            ("speaker", ScriptArg.Of(raised.Speaker)),
            ("topic", ScriptArg.Of(raised.Topic)),
            ("query", ScriptArg.Of(raised.Query)),
            ("table", ScriptArg.Of(raised.Table)),
            ("area", ScriptArg.Of(raised.Area)),
            ("attitude", ScriptArg.Of(raised.Attitude)),
            ("first_time", ScriptArg.Of(raised.FirstTime)),
        ]);

    /// <summary>Asked when a player submits typed input in an open ask conversation (before static topic matching).</summary>
    public static HookPoint<DialogueInputQuery, DialogueInputAnswer> DialogueInput { get; } = new(
        "dialogue.input",
        "Asked when a player submits typed input during an open ask/scene conversation (via `ask <text>`, `tell <text>`, or bare typed text when `scripted` / `allow_free_text` is enabled), before static keyword topic matching. Return a JSON object ({ handled?, text?, lines?, speaker?, prompt?, topics?, unlocks?, attitude_delta?, session?, persistent?, clear_session?, exit?, next? }) to handle the turn with full conversation and speaker state access, or null/undefined (or { handled: false }) to fall through to authored topic matching.",
        [
            new("event_id", ExprType.Text, "The open ask event (module:id).", "event"),
            new("speaker_id", ExprType.Text, "Resolved speaker ID (the ID of the character who speaks, an authored speaker_id, or a speaker name; \"\" when unnamed)."),
            new("speaker_name", ExprType.Text, "Active speaker display name, or \"\"."),
            new("speaker_faction", ExprType.Text, "Active speaker faction, or \"\"."),
            new("speaker_party", ExprType.Text, "ID of the party the speaker is in, or \"\"."),
            new("attitude", ExprType.Number, "Current speaker's persisted dialogue attitude (0 when none)."),
            new("raw_input", ExprType.Text, "Exact player-entered text."),
            new("normalized_input", ExprType.Text, "Trimmed, punctuation-stripped lowercase text."),
            new("verb", ExprType.Text, "Dialogue command verb used by the player: \"ask\", \"tell\", or \"\" for bare typed text."),
            new("turn", ExprType.Number, "1-based turn number in the active conversation session."),
            new("session_json", ExprType.Text, "Serialized JSON of the active conversation session ({ turn, speaker, prompt, topics, data })."),
            new("persistent_json", ExprType.Text, "Serialized JSON of the speaker's persisted memory ({ attitude, meetings, asked_topics, once_topics, data })."),
        ],
        query =>
        [
            ("event_id", ScriptArg.Of(query.EventId)),
            ("speaker_id", ScriptArg.Of(query.SpeakerId)),
            ("speaker_name", ScriptArg.Of(query.SpeakerName)),
            ("speaker_faction", ScriptArg.Of(query.SpeakerFaction)),
            ("speaker_party", ScriptArg.Of(query.SpeakerPartyId)),
            ("attitude", ScriptArg.Of(query.Attitude)),
            ("raw_input", ScriptArg.Of(query.RawInput)),
            ("normalized_input", ScriptArg.Of(query.NormalizedInput)),
            ("verb", ScriptArg.Of(query.Verb)),
            ("turn", ScriptArg.Of(query.Turn)),
            ("session_json", ScriptArg.Of(query.SessionJson)),
            ("persistent_json", ScriptArg.Of(query.PersistentJson)),
        ],
        ExprType.Text,
        answer => new DialogueInputAnswer(answer?.Text),
        answerMayBeNull: true,
        nullPasses: true);

    /// <summary>Asked for each executed entry in a data-driven <c>action_table</c> definition.</summary>
    public static HookPoint<ActionTableOpcodeQuery, ActionTableOpcodeAnswer> ActionTableOpcode { get; } = new(
        "action_table.opcode",
        "Asked when executing an entry in an `action_table` (from an `action_table` event or the `run_action_table` script operation), after any `when` guard and `chance` random gate succeed. Return a JSON object ({ handled?, text?, lines?, state?, next_index?, next_label?, call_table?, call_subtable?, call_index?, call_label?, return?, stop?, event? }) to execute opcode semantics and drive jumps, nested calls/returns, runtime-only state, or follow-up events, or null/undefined to fall through to the entry's static next/call/return/stop fields.",
        [
            new("table", ExprType.Text, "Current action_table definition (module:id).", "action_table"),
            new("subtable", ExprType.Text, "Current named sub-table inside `tables`, or \"\" for the root `entries` list."),
            new("index", ExprType.Number, "0-based index of the current entry."),
            new("label", ExprType.Text, "Optional `id` label of the current entry, or \"\"."),
            new("opcode", ExprType.Text, "Entry opcode as text (for numeric opcodes, its invariant decimal string)."),
            new("opcode_number", ExprType.Number, "Entry opcode as an integer when numeric, or -1 otherwise."),
            new("args_json", ExprType.Text, "JSON array string of the entry's `args`."),
            new("depth", ExprType.Number, "Current nested call stack depth (0 at top-level)."),
            new("step", ExprType.Number, "1-based step count executed in this run."),
            new("speaker_id", ExprType.Text, "Speaker context ID for this execution, or \"\"."),
            new("state_json", ExprType.Text, "JSON object string of runtime-only execution state shared across frames in this run."),
        ],
        query =>
        [
            ("table", ScriptArg.Of(query.Table)),
            ("subtable", ScriptArg.Of(query.Subtable)),
            ("index", ScriptArg.Of(query.Index)),
            ("label", ScriptArg.Of(query.Label)),
            ("opcode", ScriptArg.Of(query.Opcode)),
            ("opcode_number", ScriptArg.Of(query.OpcodeNumber)),
            ("args_json", ScriptArg.Of(query.ArgsJson)),
            ("depth", ScriptArg.Of(query.Depth)),
            ("step", ScriptArg.Of(query.Step)),
            ("speaker_id", ScriptArg.Of(query.SpeakerId)),
            ("state_json", ScriptArg.Of(query.StateJson)),
        ],
        ExprType.Text,
        answer => new ActionTableOpcodeAnswer(answer?.Text),
        answerMayBeNull: true,
        nullPasses: true);

    /// <summary>Asked at each stage of character creation to adjust budgets, stat/skill math, auto-spend, validation, per-creation context, or UI choice metadata.</summary>
    public static HookPoint<CreationStepQuery, CreationStepAnswer> CreationStep { get; } = new(
        "creation.step",
        "Asked at each stage of character creation (`traits`, `attributes`, `bonus`, `class`, `skills`, `kits`). `JSON.parse(q.draft_json)` exposes `traits`, `attributes`, `bonus_budget`, `bonus_cap`, `bonus_allocations`, `pool_budgets`, `pool_allocations`, `spell_picks`, `equipment_picks`, `equipment`, `pack`, `equipment_items`, `pack_items`, `spells`, `portrait`, accumulated `stage_choices`, per-creation `context`, `maps`, and `bitsets`. Return a JSON object ({ error?, attributes?, traits?, bonus_budget?, bonus_cap?, auto_spend?, pool_budgets?, stat_bonuses?, ranked_skills?, choices?, context?, maps?, bitsets?, equipment?, pack?, spells?, portrait? }) where `context` (`Record<string, unknown>`) shallow-merges across stages (`null` deletes a key) into `draft_json.context` and `character_json.context`, `maps` is `Record<string, Record<string, number>>`, `bitsets` is `Record<string, number[]>`, and `equipment`/`pack`/`spells`/`portrait` grants are applied at stage `\"kits\"` (with `equipment`/`pack` entries accepting item IDs or `{ item, level?, charges?, count?, identified?, cursed?, state? }` objects for state keys enabled by the item definition); or return null/undefined for default creation rules. Examples: `{ when: q => q.stage === \"class\", run: () => JSON.stringify({ context: { age_days: roll(1000) - 1 + 6570 } }) }`; `{ when: q => q.stage === \"kits\", run: () => JSON.stringify({ pack: [{ item: \"elixir\", level: 5 }] }) }`.",
        [
            new("stage", ExprType.Text, "Creation stage: \"traits\", \"attributes\", \"bonus\", \"class\", \"skills\", or \"kits\"."),
            new("creation", ExprType.Text, "The character-creation definition (module:id).", "character-creation"),
            new("name", ExprType.Text, "Character name."),
            new("race", ExprType.Text, "Selected race (module:id), or \"\"."),
            new("class_id", ExprType.Text, "Selected primary class (module:id), or \"\"."),
            new("draft_json", ExprType.Text, "JSON serialization of the live character creation draft (traits, attributes, bonus budget/cap/allocations, skill pools, spell picks, kits, accumulated `stage_choices`, per-creation `context`, `maps`, and `bitsets`)."),
        ],
        query =>
        [
            ("stage", ScriptArg.Of(query.Stage)),
            ("creation", ScriptArg.Of(query.Creation)),
            ("name", ScriptArg.Of(query.Name)),
            ("race", ScriptArg.Of(query.Race)),
            ("class_id", ScriptArg.Of(query.ClassId)),
            ("draft_json", ScriptArg.Of(query.DraftJson)),
        ],
        ExprType.Text,
        answer => new CreationStepAnswer(answer?.Text),
        answerMayBeNull: true,
        nullPasses: true);

    /// <summary>Asked right before character creation completes to finalize stats, kits, spells, traits, tags, balances, portraits, pools, tracks, maps, or bitsets.</summary>
    public static HookPoint<CreationFinalizeQuery, CreationFinalizeAnswer> CreationFinalize { get; } = new(
        "creation.finalize",
        "Asked at the end of character creation after stats, skills, tracks, pools, balances, and starting kits have been computed. `JSON.parse(q.character_json)` includes `traits`, `attributes`, `stat_bonuses`, `ranked_skills`, `tracks` (`Record<string, { current, max, base_max }>` where `max` is the effective play maximum including modifiers and `base_max` is the stored pre-modifier maximum), `pools` (`Record<string, { current, max }>`), `balances`, `tags`, `spells`, `equipment`, `pack`, `equipment_items`, `pack_items`, `portrait`, accumulated `stage_choices`, per-creation `context` from earlier `creation.step` hooks, `maps`, and `bitsets`. Return a JSON object ({ error?, attributes?, stat_bonuses?, traits?, tags?, balances?, spells?, equipment?, pack?, portrait?, pools?, tracks?, maps?, bitsets? }) where `equipment`/`pack` entries accept item IDs or `{ item, level?, charges?, count?, identified?, cursed?, state? }` objects, `pools` maps pool ID to `number | { current?, max?, clamp? }`, `tracks` maps declared track ID to `number | { current?, max?, base_max? }` (`max` sets the effective play maximum accounting for modifiers; `base_max` sets the stored base directly; tracks/pools are applied before validating `spells`), `maps` is `Record<string, Record<string, number>>`, and `bitsets` is `Record<string, number[]>`; or return null/undefined to leave the character as built. Example: `(q) => { const c = JSON.parse(q.character_json); return JSON.stringify({ maps: { raw: { age_days: c.context.age_days } }, pools: { fire: { current: 5, max: 5 } } }); }`.",
        [
            new("creation", ExprType.Text, "The character-creation definition (module:id).", "character-creation"),
            new("name", ExprType.Text, "Character name."),
            new("race", ExprType.Text, "Selected race (module:id), or \"\"."),
            new("class_id", ExprType.Text, "Selected primary class (module:id), or \"\"."),
            new("character_json", ExprType.Text, "Serialized JSON summary of the completed character, including `tracks`, `pools`, per-creation `context`, `stage_choices`, `maps`, and `bitsets`."),
        ],
        query =>
        [
            ("creation", ScriptArg.Of(query.Creation)),
            ("name", ScriptArg.Of(query.Name)),
            ("race", ScriptArg.Of(query.Race)),
            ("class_id", ScriptArg.Of(query.ClassId)),
            ("character_json", ScriptArg.Of(query.CharacterJson)),
        ],
        ExprType.Text,
        answer => new CreationFinalizeAnswer(answer?.Text),
        answerMayBeNull: true,
        nullPasses: true);

    /// <summary>Asked when importing a legacy binary or custom-format character file into a target ruleset/campaign.</summary>
    public static HookPoint<CharacterImportLegacyQuery, CharacterImportLegacyAnswer> CharacterImportLegacy { get; } = new(
        "character.import",
        "Asked by `CharacterImport.ImportLegacy`, `tales character import <file> --format <id>` / `tales character roster import <file> --format <id>` (both default `--seed` to 1 under scope `tales.character` when omitted), and `manage_roster` (`import_legacy`, using campaign dice unless `seed` decimal text is supplied) to decode a legacy binary or external character record into canonical Tales character JSON. Return a JSON object (either a canonical CharacterFile object or `{ character, story_flags?, maps?, bitsets?, log?, error? }`), or null/undefined if this handler does not recognize the format.",
        [
            new("format", ExprType.Text, "Requested legacy format identifier (for example \"w6-432\" or \"auto\")."),
            new("source", ExprType.Text, "Source file path or label."),
            new("byte_length", ExprType.Number, "Exact byte length of the raw input record."),
            new("data_base64", ExprType.Text, "Base64-encoded raw bytes of the legacy character record."),
            new("ruleset", ExprType.Text, "Target ruleset module ID."),
            new("campaign", ExprType.Text, "Target campaign qualified ID (module:id), or \"\"."),
        ],
        query =>
        [
            ("format", ScriptArg.Of(query.Format)),
            ("source", ScriptArg.Of(query.Source)),
            ("byte_length", ScriptArg.Of(query.ByteLength)),
            ("data_base64", ScriptArg.Of(query.DataBase64)),
            ("ruleset", ScriptArg.Of(query.Ruleset)),
            ("campaign", ScriptArg.Of(query.Campaign)),
        ],
        ExprType.Text,
        answer => new CharacterImportLegacyAnswer(answer?.Text),
        answerMayBeNull: true,
        nullPasses: true);

    /// <summary>Raised whenever runtime wall removal or cell opening removes the supporting wall behind a wall-mounted interactable, light, or tactical body.</summary>
    public static EventPoint<VoxelSupportLostRaised> VoxelSupportLost { get; } = new(
        "voxel.support_lost",
        "Raised when set_walls or cell opening removes the solid wall backing a wall-mounted interactable, light, or tactical body (declared with mount: \"wall\" or wall_mount), letting a module script drop, extinguish, break, or relocate it.",
        [
            new("id", ExprType.Text, "ID of the wall-mounted interactable, light, or tactical body."),
            new("kind", ExprType.Text, "Mounted entity kind: \"interactable\", \"light\", or \"body\"."),
            new("area", ExprType.Text, "Qualified area ID (module:id) where the wall was removed.", "area"),
            new("x", ExprType.Number, "World X position of the mounted entity."),
            new("y", ExprType.Number, "World Y position of the mounted entity."),
            new("z", ExprType.Number, "World Z elevation of the mounted entity."),
            new("wall_x", ExprType.Number, "Grid X coordinate of the supporting wall cell."),
            new("wall_y", ExprType.Number, "Grid Y coordinate of the supporting wall cell."),
            new("face", ExprType.Text, "Wall face on the entity's cell that lost support: \"north\", \"east\", \"south\", or \"west\"."),
        ],
        raised =>
        [
            ("id", ScriptArg.Of(raised.Id)),
            ("kind", ScriptArg.Of(raised.Kind)),
            ("area", ScriptArg.Of(raised.Area)),
            ("x", ScriptArg.Of((decimal)raised.X)),
            ("y", ScriptArg.Of((decimal)raised.Y)),
            ("z", ScriptArg.Of((decimal)raised.Z)),
            ("wall_x", ScriptArg.Of(raised.WallX)),
            ("wall_y", ScriptArg.Of(raised.WallY)),
            ("face", ScriptArg.Of(raised.Face)),
        ]);

    /// <summary>Optional fallback hook invoked by <c>recipes</c> when a campaign has no static crafting recipes available.</summary>
    public static HookPoint<RecipesListQuery, RecipesListAnswer> RecipesList { get; } = new(
        "crafting.recipes",
        "Optional hook invoked by `recipes` when no static ruleset crafting recipes are available, allowing board-puzzle or custom campaigns to supply their own recipe list text (or call say() and return a string).",
        [
            new("area", ExprType.Text, "Current area qualified ID (module:id).", "area"),
        ],
        query =>
        [
            ("area", ScriptArg.Of(query.Area)),
        ],
        ExprType.Text,
        answer => new RecipesListAnswer(answer?.Text),
        answerMayBeNull: true);

    /// <summary>Asked when an item copy is used in any context (field, combat, menu, or custom).</summary>
    public static HookPoint<ItemUseQuery, ItemUseAnswer> ItemUse { get; } = new(
        "item.use",
        "Asked when a character uses a carried or equipped item copy in any context (\"field\", \"combat\", \"menu\", \"character\", or custom). Return true to handle the item use in TypeScript (skipping default device_spell / use / combat_use), or false/null/undefined to fall through.",
        [
            new("context", ExprType.Text, "Use context name (\"field\", \"combat\", \"menu\", \"character\", or custom)."),
            new("actor", ExprType.Text, "Display name of the character using the item."),
            new("actor_id", ExprType.Text, "Stable character or combatant ID of the user."),
            new("target", ExprType.Text, "Character ID of the party member it targets, in a fight or out of one. For another target, its combatant ID in a fight, or the target as it was typed; \"\" with no target."),
            new("item", ExprType.Text, "Qualified item definition ID (module:id).", "item"),
            new("place", ExprType.Text, "Canonical item copy place handle (or combat item key)."),
            new("charges", ExprType.Number, "Remaining charges on this copy (-1 when untracked)."),
            new("count", ExprType.Number, "Stack count on this copy (1 when not stackable)."),
            new("level", ExprType.Number, "Per-copy item level (0 when not declared)."),
            new("identified", ExprType.Boolean, "True when this copy is identified."),
            new("cursed", ExprType.Boolean, "True when this copy is cursed."),
            new("power", ExprType.Number, "Requested power level (0 when unspecified)."),
            ScriptField.ScalarMap("state", "All per-copy state values on this item copy."),
        ],
        query =>
        [
            ("context", ScriptArg.Of(query.Context)),
            ("actor", ScriptArg.Of(query.Actor)),
            ("actor_id", ScriptArg.Of(query.ActorId)),
            ("target", ScriptArg.Of(query.Target)),
            ("item", ScriptArg.Of(query.Item)),
            ("place", ScriptArg.Of(query.Place)),
            ("charges", ScriptArg.Of(query.Charges)),
            ("count", ScriptArg.Of(query.Count)),
            ("level", ScriptArg.Of(query.Level)),
            ("identified", ScriptArg.Of(query.Identified)),
            ("cursed", ScriptArg.Of(query.Cursed)),
            ("power", ScriptArg.Of(query.Power)),
            ("state", ScriptArg.Map(query.State)),
        ],
        ExprType.Boolean,
        answer => new ItemUseAnswer(answer?.Boolean),
        answerMayBeNull: true,
        nullPasses: true,
        falsePasses: true);

    /// <summary>Asked when an item copy is identified via command, shop, or script op.</summary>
    public static HookPoint<ItemIdentifyQuery, ItemIdentifyAnswer> ItemIdentify { get; } = new(
        "item.identify",
        "Asked when identifying an item copy in any context (\"field\", \"shop\", \"spell\", \"script\", or custom). Return true if the script handled the attempt (succeeded, failed, or triggered side effects), or false/null/undefined to run the default identify flow.",
        [
            new("context", ExprType.Text, "Identify context (\"field\", \"shop\", \"spell\", \"script\", or custom)."),
            new("actor", ExprType.Text, "Display name of the acting party member (or \"\" when none)."),
            new("actor_id", ExprType.Text, "Stable character ID of the acting party member (or \"\" when none)."),
            new("item", ExprType.Text, "Qualified item definition ID (module:id).", "item"),
            new("place", ExprType.Text, "Canonical item copy place handle."),
            new("identified", ExprType.Boolean, "Whether the copy is currently identified."),
            new("cursed", ExprType.Boolean, "Whether the copy is cursed."),
            new("charges", ExprType.Number, "Remaining charges (-1 when untracked)."),
            new("count", ExprType.Number, "Stack count."),
            new("level", ExprType.Number, "Per-copy item level (0 when not declared)."),
            new("cost", ExprType.Number, "Listed service cost (0 for non-shop identify)."),
            ScriptField.ScalarMap("state", "All per-copy state values on this item copy."),
        ],
        query =>
        [
            ("context", ScriptArg.Of(query.Context)),
            ("actor", ScriptArg.Of(query.Actor)),
            ("actor_id", ScriptArg.Of(query.ActorId)),
            ("item", ScriptArg.Of(query.Item)),
            ("place", ScriptArg.Of(query.Place)),
            ("identified", ScriptArg.Of(query.Identified)),
            ("cursed", ScriptArg.Of(query.Cursed)),
            ("charges", ScriptArg.Of(query.Charges)),
            ("count", ScriptArg.Of(query.Count)),
            ("level", ScriptArg.Of(query.Level)),
            ("cost", ScriptArg.Of(query.Cost)),
            ("state", ScriptArg.Map(query.State)),
        ],
        ExprType.Boolean,
        answer => new ItemIdentifyAnswer(answer?.Boolean),
        answerMayBeNull: true,
        nullPasses: true,
        falsePasses: true);

    /// <summary>Asked when recharging an item copy via command or script op.</summary>
    public static HookPoint<ItemRechargeQuery, ItemRechargeAnswer> ItemRecharge { get; } = new(
        "item.recharge",
        "Asked when recharging a charged item copy in any context (\"field\", \"shop\", \"spell\", \"script\", or custom). Return true if the script handled the recharge attempt (including failure or destroying the item), or false/null/undefined to run the default recharge.",
        [
            new("context", ExprType.Text, "Recharge context (\"field\", \"shop\", \"spell\", \"script\", or custom)."),
            new("actor", ExprType.Text, "Display name of the acting party member."),
            new("actor_id", ExprType.Text, "Stable character ID of the acting party member."),
            new("item", ExprType.Text, "Qualified item definition ID (module:id).", "item"),
            new("place", ExprType.Text, "Canonical item copy place handle."),
            new("charges", ExprType.Number, "Current charges (-1 when untracked)."),
            new("max_charges", ExprType.Number, "Maximum charges from max_charges or initial charges (-1 when untracked)."),
            new("level", ExprType.Number, "Per-copy item level (0 when not declared)."),
            new("add", ExprType.Number, "Requested charges to add (0 when unspecified / fill to max)."),
            ScriptField.ScalarMap("state", "All per-copy state values on this item copy."),
        ],
        query =>
        [
            ("context", ScriptArg.Of(query.Context)),
            ("actor", ScriptArg.Of(query.Actor)),
            ("actor_id", ScriptArg.Of(query.ActorId)),
            ("item", ScriptArg.Of(query.Item)),
            ("place", ScriptArg.Of(query.Place)),
            ("charges", ScriptArg.Of(query.Charges)),
            ("max_charges", ScriptArg.Of(query.MaxCharges)),
            ("level", ScriptArg.Of(query.Level)),
            ("add", ScriptArg.Of(query.Add)),
            ("state", ScriptArg.Map(query.State)),
        ],
        ExprType.Boolean,
        answer => new ItemRechargeAnswer(answer?.Boolean),
        answerMayBeNull: true,
        nullPasses: true,
        falsePasses: true);

    /// <summary>Raised at the start of each combat round, before turns or action-slot ticks begin.</summary>
    public static EventPoint<CombatRoundStartRaised> CombatRoundStart { get; } = new(
        "combat.round_start",
        "Raised at the start of every combat round, before initiative turns or action-slot ticks execute. Handlers may roll dice, inspect combat_clock()/combat_orders()/combat_effects(), update stances/orders, enqueue or adjust action slots, and apply/remove timed combat effects.",
        [
            new("round", ExprType.Number, "The 1-based combat round number."),
            new("combat", ExprType.Text, "The combat definition (module:id).", "combat"),
            new("schedule_mode", ExprType.Text, "The combat schedule mode: \"initiative\" or \"action_slots\"."),
            new("ticks_per_round", ExprType.Number, "Ticks per round (0 in initiative mode)."),
            new("actors", ExprType.Text, "Stable IDs of all living (non-defeated, non-escaped) combatants in deterministic order.", List: true),
            new("active_effects", ExprType.Number, "Number of currently active timed combat effects."),
        ],
        raised =>
        [
            ("round", ScriptArg.Of(raised.Round)),
            ("combat", ScriptArg.Of(raised.Combat)),
            ("schedule_mode", ScriptArg.Of(raised.ScheduleMode)),
            ("ticks_per_round", ScriptArg.Of(raised.TicksPerRound)),
            ("actors", ScriptArg.List(raised.Actors)),
            ("active_effects", ScriptArg.Of(raised.ActiveEffects)),
        ]);

    /// <summary>Asked at the start of each round in action_slots combat mode to build or adjust the round's tick schedule.</summary>
    public static HookPoint<CombatScheduleQuery, CombatScheduleAnswer> CombatSchedule { get; } = new(
        "combat.schedule",
        "Asked at the start of each round when combat.schedule.mode is \"action_slots\" (after combat.round_start). Handlers may call op({ op: \"schedule_slot\", ... }) / op({ op: \"set_combat_order\", ... }) and return \"scheduled\", OR return a JSON array of slot objects [{ actor, tick, slot?, order?, action?, targets?, tag?, priority? }]. Return null/undefined without scheduling slots to fall back to default initiative-mapped slots.",
        [
            new("round", ExprType.Number, "The 1-based combat round number."),
            new("combat", ExprType.Text, "The combat definition (module:id).", "combat"),
            new("ticks_per_round", ExprType.Number, "Configured ticks per round."),
            new("direction", ExprType.Text, "Timeline progression direction: \"descending\" or \"ascending\"."),
            new("max_slots", ExprType.Number, "Configured maximum default action slots per combatant per round."),
            new("actors", ExprType.Text, "Stable IDs of all living (non-defeated, non-escaped) combatants in deterministic order.", List: true),
        ],
        query =>
        [
            ("round", ScriptArg.Of(query.Round)),
            ("combat", ScriptArg.Of(query.Combat)),
            ("ticks_per_round", ScriptArg.Of(query.TicksPerRound)),
            ("direction", ScriptArg.Of(query.Direction)),
            ("max_slots", ScriptArg.Of(query.MaxSlots)),
            ("actors", ScriptArg.List(query.Actors)),
        ],
        ExprType.Text,
        answer => new CombatScheduleAnswer(answer?.Text),
        answerMayBeNull: true,
        nullPasses: true);

    /// <summary>Raised when an action_slots combat timeline advances to a new active tick, before the slots at that tick execute.</summary>
    public static EventPoint<CombatTickRaised> CombatTick { get; } = new(
        "combat.tick",
        "Raised as an action_slots combat advances to each active tick (in descending or ascending timeline order), before scheduled actor slots at that tick execute. Handlers may roll dice, handle countdown/blink events, schedule counterattacks, delay/cancel later slots, or trigger timed effects.",
        [
            new("round", ExprType.Number, "The 1-based combat round number."),
            new("tick", ExprType.Number, "The current tick on the round timeline."),
            new("direction", ExprType.Text, "Timeline direction: \"descending\" or \"ascending\"."),
            new("combat", ExprType.Text, "The combat definition (module:id).", "combat"),
            new("ready_actors", ExprType.Text, "Stable IDs of combatants with pending slots at this tick.", List: true),
            new("slot_ids", ExprType.Text, "IDs of pending scheduled slots at this tick.", List: true),
            new("tags", ExprType.Text, "Non-empty metadata tags carried by pending slots at this tick.", List: true),
        ],
        raised =>
        [
            ("round", ScriptArg.Of(raised.Round)),
            ("tick", ScriptArg.Of(raised.Tick)),
            ("direction", ScriptArg.Of(raised.Direction)),
            ("combat", ScriptArg.Of(raised.Combat)),
            ("ready_actors", ScriptArg.List(raised.ReadyActors)),
            ("slot_ids", ScriptArg.List(raised.SlotIds)),
            ("tags", ScriptArg.List(raised.Tags)),
        ]);

    /// <summary>Read-only hook asked when computing legal actions for a combatant in combat.</summary>
    public static HookPoint<CombatLegalActionsQuery, CombatLegalActionsAnswer> CombatLegalActions { get; } = new(
        "combat.legal_actions",
        "Read-only hook asked when evaluating legal actions for a combatant (manual decisions, automatic turns, and action submission). Return a JSON array of permitted choice/action/spell/item IDs, or a JSON object { \"allow\"?: [...], \"deny\"?: [...] }, or null/undefined to keep the default legal actions.",
        [
            new("round", ExprType.Number, "The 1-based combat round number."),
            new("tick", ExprType.Number, "Current timeline tick (0 in initiative mode)."),
            new("slot_index", ExprType.Number, "Current 0-based action slot index (-1 in initiative mode)."),
            new("actor_id", ExprType.Text, "Stable combatant ID."),
            new("actor_name", ExprType.Text, "Combatant display name."),
            new("side", ExprType.Number, "Combatant side index (0 = party, 1 = enemies)."),
            new("group", ExprType.Number, "Combatant group index."),
            new("row", ExprType.Number, "Combatant formation row (1 = front)."),
            new("depth", ExprType.Number, "Number of standing allies directly ahead of this combatant."),
            new("order", ExprType.Text, "Current rule-defined battle order tag for this combatant (empty if unset)."),
            new("stance", ExprType.Text, "Current rule-defined stance tag for this combatant (empty if unset)."),
            new("conditions", ExprType.Text, "Qualified IDs of active conditions on this combatant.", List: true),
            new("equipment", ExprType.Text, "Qualified IDs of equipped items on this combatant.", List: true),
            new("action_ids", ExprType.Text, "Candidate choice/action/use IDs currently legal before filtering.", List: true),
            new("action_names", ExprType.Text, "Candidate action display names parallel to action_ids.", List: true),
            new("candidates_json", ExprType.Text, "JSON array of per-use candidate metadata [{ id, action_id, name, range, item_id, item_charges, spell_id, is_move, targets: [{ id, distance, row }] }] for target-, range-, and resource-dependent rules."),
        ],
        query =>
        [
            ("round", ScriptArg.Of(query.Round)),
            ("tick", ScriptArg.Of(query.Tick)),
            ("slot_index", ScriptArg.Of(query.SlotIndex)),
            ("actor_id", ScriptArg.Of(query.ActorId)),
            ("actor_name", ScriptArg.Of(query.ActorName)),
            ("side", ScriptArg.Of(query.Side)),
            ("group", ScriptArg.Of(query.Group)),
            ("row", ScriptArg.Of(query.Row)),
            ("depth", ScriptArg.Of(query.Depth)),
            ("order", ScriptArg.Of(query.Order)),
            ("stance", ScriptArg.Of(query.Stance)),
            ("conditions", ScriptArg.List(query.Conditions)),
            ("equipment", ScriptArg.List(query.Equipment)),
            ("action_ids", ScriptArg.List(query.ActionIds)),
            ("action_names", ScriptArg.List(query.ActionNames)),
            ("candidates_json", ScriptArg.Of(query.CandidatesJson)),
        ],
        ExprType.Text,
        answer => new CombatLegalActionsAnswer(answer?.Text),
        readOnly: true,
        answerMayBeNull: true,
        nullPasses: true);

    /// <summary>Asked when resolving a scheduled combat slot or committed battle order/action.</summary>
    public static HookPoint<CombatOrderQuery, CombatOrderAnswer> CombatOrder { get; } = new(
        "combat.order",
        "Asked when a combatant's scheduled slot begins (phase: \"execute\") or when an action is committed (phase: \"commit\"). Return true if the script fully handled the order/slot (for example activating a PARRY stance, scheduling a counterattack slot, or resolving custom effects via apply/schedule_slot/set_combat_order); return false/null to continue with default turn or action resolution.",
        [
            new("phase", ExprType.Text, "Lifecycle phase: \"execute\" (start of a scheduled slot/turn) or \"commit\" (right before an action executes)."),
            new("round", ExprType.Number, "The 1-based combat round number."),
            new("tick", ExprType.Number, "Current timeline tick (0 in initiative mode)."),
            new("slot_id", ExprType.Text, "Current scheduled slot ID (empty in initiative mode)."),
            new("slot_index", ExprType.Number, "Current 0-based slot index (-1 in initiative mode)."),
            new("actor_id", ExprType.Text, "Stable combatant ID."),
            new("actor_name", ExprType.Text, "Combatant display name."),
            new("side", ExprType.Number, "Combatant side index (0 = party, 1 = enemies)."),
            new("group", ExprType.Number, "Combatant group index."),
            new("row", ExprType.Number, "Combatant formation row (1 = front)."),
            new("order", ExprType.Text, "Rule-defined battle order tag for this slot or combatant."),
            new("stance", ExprType.Text, "Rule-defined stance tag for this combatant."),
            new("action_id", ExprType.Text, "Scheduled or chosen action ID (empty if none)."),
            new("action_name", ExprType.Text, "Chosen action display name (empty if none)."),
            new("targets", ExprType.Text, "Stable IDs of scheduled or chosen target combatants.", List: true),
            new("tag", ExprType.Text, "Optional metadata tag carried by the scheduled slot."),
        ],
        query =>
        [
            ("phase", ScriptArg.Of(query.Phase)),
            ("round", ScriptArg.Of(query.Round)),
            ("tick", ScriptArg.Of(query.Tick)),
            ("slot_id", ScriptArg.Of(query.SlotId)),
            ("slot_index", ScriptArg.Of(query.SlotIndex)),
            ("actor_id", ScriptArg.Of(query.ActorId)),
            ("actor_name", ScriptArg.Of(query.ActorName)),
            ("side", ScriptArg.Of(query.Side)),
            ("group", ScriptArg.Of(query.Group)),
            ("row", ScriptArg.Of(query.Row)),
            ("order", ScriptArg.Of(query.Order)),
            ("stance", ScriptArg.Of(query.Stance)),
            ("action_id", ScriptArg.Of(query.ActionId)),
            ("action_name", ScriptArg.Of(query.ActionName)),
            ("targets", ScriptArg.List(query.Targets)),
            ("tag", ScriptArg.Of(query.Tag)),
        ],
        ExprType.Boolean,
        answer => new CombatOrderAnswer(answer?.Boolean),
        answerMayBeNull: true,
        nullPasses: true,
        falsePasses: true);

    /// <summary>Raised after a combat action finishes resolving (hit, miss, spell cast, fizzle, or item use).</summary>
    public static EventPoint<CombatActionResolvedRaised> CombatActionResolved { get; } = new(
        "combat.action_resolved",
        "Raised once after a combat action commits and finishes resolving (including hits, misses, multi-swings, spells, fizzles/backfires, and item-special uses) without replacing default resolution. Handlers have full dice and write access (roll(), op()) to apply practice-by-doing / use-based skill growth, stamina costs, or post-action effects.",
        [
            new("round", ExprType.Number, "The 1-based combat round number."),
            new("tick", ExprType.Number, "Current timeline tick (0 in initiative mode)."),
            new("slot_id", ExprType.Text, "Current scheduled slot ID (empty in initiative mode)."),
            new("slot_index", ExprType.Number, "Current 0-based slot index (-1 in initiative mode)."),
            new("actor_id", ExprType.Text, "Stable combatant ID of who acted."),
            new("actor_name", ExprType.Text, "Display name of who acted."),
            new("side", ExprType.Number, "Combatant side index (0 = party, 1 = enemies)."),
            new("action_id", ExprType.Text, "Qualified action definition ID (module:id)."),
            new("action_name", ExprType.Text, "Action display name."),
            new("item_id", ExprType.Text, "Qualified item definition ID used by this action (weapon, consumable, or device; empty if none)."),
            new("spell_id", ExprType.Text, "Qualified spell definition ID cast by this action (including device_spell; empty if none)."),
            new("is_item_use", ExprType.Boolean, "True when this action was an item-special / combat_use / device_spell item activation rather than a weapon or spell action."),
            new("is_reaction", ExprType.Boolean, "True when this action ran as a combat reaction."),
            new("targets", ExprType.Text, "Stable IDs of the action's targets.", List: true),
            new("succeeded", ExprType.Boolean, "True when the action succeeded (at least one primary check succeeded, a spell/item-use succeeded, or no check failed)."),
            new("hit", ExprType.Boolean, "True when at least one primary check succeeded or damage was dealt."),
            new("outcome", ExprType.Text, "Resolved outcome tier or status (for example \"success\", \"critical\", \"failure\", \"fumble\", \"fizzle\", \"backfire\", \"handled\", or \"resolved\")."),
            new("damage_dealt", ExprType.Number, "Total damage dealt to targets during this action (including absorbed shield damage)."),
            new("hits", ExprType.Number, "Number of blows/swings/targets whose primary check succeeded."),
            new("misses", ExprType.Number, "Number of blows/swings/targets whose primary check failed."),
            new("defeated_targets", ExprType.Text, "Stable IDs of targets defeated during this action.", List: true),
            new("order", ExprType.Text, "Current rule-defined battle order tag for the actor (empty if unset)."),
            new("stance", ExprType.Text, "Current rule-defined battle stance tag for the actor (empty if unset)."),
        ],
        raised =>
        [
            ("round", ScriptArg.Of(raised.Round)),
            ("tick", ScriptArg.Of(raised.Tick)),
            ("slot_id", ScriptArg.Of(raised.SlotId)),
            ("slot_index", ScriptArg.Of(raised.SlotIndex)),
            ("actor_id", ScriptArg.Of(raised.ActorId)),
            ("actor_name", ScriptArg.Of(raised.ActorName)),
            ("side", ScriptArg.Of(raised.Side)),
            ("action_id", ScriptArg.Of(raised.ActionId)),
            ("action_name", ScriptArg.Of(raised.ActionName)),
            ("item_id", ScriptArg.Of(raised.ItemId)),
            ("spell_id", ScriptArg.Of(raised.SpellId)),
            ("is_item_use", ScriptArg.Of(raised.IsItemUse)),
            ("is_reaction", ScriptArg.Of(raised.IsReaction)),
            ("targets", ScriptArg.List(raised.Targets)),
            ("succeeded", ScriptArg.Of(raised.Succeeded)),
            ("hit", ScriptArg.Of(raised.Hit)),
            ("outcome", ScriptArg.Of(raised.Outcome)),
            ("damage_dealt", ScriptArg.Of(raised.DamageDealt)),
            ("hits", ScriptArg.Of(raised.Hits)),
            ("misses", ScriptArg.Of(raised.Misses)),
            ("defeated_targets", ScriptArg.List(raised.DefeatedTargets)),
            ("order", ScriptArg.Of(raised.Order)),
            ("stance", ScriptArg.Of(raised.Stance)),
        ]);

    /// <summary>Raised whenever a timed combat effect (ward, cloud, barrier, aura, countdown) ticks on the combat schedule.</summary>
    public static EventPoint<CombatEffectTickRaised> CombatEffectTick { get; } = new(
        "combat.effect_tick",
        "Raised each time a timed combat effect (ward, cloud, barrier, aura, countdown) ticks on round start, scheduled tick, or round end, after any inline on_tick operations run and before remaining_rounds decrements.",
        [
            new("id", ExprType.Text, "Stable timed effect instance ID."),
            new("kind", ExprType.Text, "Effect kind (for example \"ward\", \"cloud\", \"barrier\", \"aura\", \"countdown\")."),
            new("tag", ExprType.Text, "Ruleset-defined effect tag (for example \"fire_shield\", \"poison_cloud\")."),
            new("name", ExprType.Text, "Display name of the timed effect."),
            new("scope", ExprType.Text, "Effect scope: \"battlefield\", \"side\", \"group\", or \"actor\"."),
            new("target_side", ExprType.Number, "Target side index (0 = party, 1 = enemies, -1 for battlefield)."),
            new("target_group", ExprType.Number, "Target group index (-1 when not group-scoped)."),
            new("target_actor", ExprType.Text, "Target combatant ID (empty when not actor-scoped)."),
            new("owner", ExprType.Text, "Creator/caster combatant ID."),
            new("power", ExprType.Number, "Current numeric potency/power of the effect."),
            new("remaining_rounds", ExprType.Number, "Remaining rounds before expiration (before this tick's decrement)."),
            new("round", ExprType.Number, "Current 1-based combat round."),
            new("tick", ExprType.Number, "Current timeline tick (0 in initiative mode or round boundary)."),
            new("affected_actors", ExprType.Text, "Stable IDs of all living combatants currently inside this effect's scope.", List: true),
        ],
        raised =>
        [
            ("id", ScriptArg.Of(raised.Id)),
            ("kind", ScriptArg.Of(raised.Kind)),
            ("tag", ScriptArg.Of(raised.Tag)),
            ("name", ScriptArg.Of(raised.Name)),
            ("scope", ScriptArg.Of(raised.Scope)),
            ("target_side", ScriptArg.Of(raised.TargetSide)),
            ("target_group", ScriptArg.Of(raised.TargetGroup)),
            ("target_actor", ScriptArg.Of(raised.TargetActor)),
            ("owner", ScriptArg.Of(raised.Owner)),
            ("power", ScriptArg.Of(raised.Power)),
            ("remaining_rounds", ScriptArg.Of(raised.RemainingRounds)),
            ("round", ScriptArg.Of(raised.Round)),
            ("tick", ScriptArg.Of(raised.Tick)),
            ("affected_actors", ScriptArg.List(raised.AffectedActors)),
        ]);

    /// <summary>Raised once at the end of every top-level exploration command pass, including blocked moves, look, failed searches, no-op/unknown commands, and submenu returns.</summary>
    public static EventPoint<ExplorationPassRaised> ExplorationPass { get; } = new(
        "exploration.pass",
        "Raised once after every top-level exploration command-loop pass (including blocked moves, look, failed searches, no-op/unknown commands, and submenu returns), distinct from turn.after (which fires only on successful turn-consuming actions). Handlers may advance per-pass game time, tick rotating per-member status/stamina timers, or trigger custom world checks.",
        [
            new("pass", ExprType.Number, "Monotonic 1-based exploration pass counter."),
            new("command", ExprType.Text, "Raw trimmed command text submitted on this pass."),
            new("verb", ExprType.Text, "Normalized first command word (empty for blank input)."),
            new("action", ExprType.Text, "Classified action kind (move, look, interact, pass, wait, command, ...)."),
            new("consumed_turn", ExprType.Boolean, "True when this pass consumed an exploration turn (and fired turn.after); false for look, blocked moves, refusals, no-ops, and non-turn commands."),
            new("refused", ExprType.Boolean, "True when this pass produced a refusal (for example a blocked move, failed search, or unknown command)."),
            new("area", ExprType.Text, "Current area (module:id).", "area"),
            new("x", ExprType.Number, "Current party X coordinate."),
            new("y", ExprType.Number, "Current party Y coordinate."),
            new("turn", ExprType.Number, "Current persisted exploration turn counter."),
            new("steps", ExprType.Number, "Current persisted exploration step counter."),
        ],
        raised =>
        [
            ("pass", ScriptArg.Of(raised.Pass)),
            ("command", ScriptArg.Of(raised.Command)),
            ("verb", ScriptArg.Of(raised.Verb)),
            ("action", ScriptArg.Of(raised.Action)),
            ("consumed_turn", ScriptArg.Of(raised.ConsumedTurn)),
            ("refused", ScriptArg.Of(raised.Refused)),
            ("area", ScriptArg.Of(raised.Area)),
            ("x", ScriptArg.Of(raised.X)),
            ("y", ScriptArg.Of(raised.Y)),
            ("turn", ScriptArg.Of(raised.Turn)),
            ("steps", ScriptArg.Of(raised.Steps)),
        ]);

    /// <summary>Asked on every period/tick of a timed rest after advancing that tick's time and before wandering/ambush/recovery.</summary>
    public static HookPoint<RestTickQuery, RestTickAnswer> RestTick { get; } = new(
        "rest.tick",
        "Asked on each tick/period of a timed rest (after advancing that tick's time, before wandering/ambush/recovery). Handlers may roll dice, run roaming-party simulation turns (advance_roaming), apply partial recovery/aging, or start dynamic encounters. Return null/\"continue\" to keep resting, \"interrupt\" to abort rest without final restoration, \"complete\" to finish rest early with final restoration, or an event qualified ID (module:id) to interrupt and chain into that event.",
        [
            new("event", ExprType.Text, "The rest event (module:id).", "event"),
            new("policy", ExprType.Text, "The resting policy (module:id).", "resting"),
            new("area", ExprType.Text, "Current area (module:id).", "area"),
            new("x", ExprType.Number, "Current party X coordinate."),
            new("y", ExprType.Number, "Current party Y coordinate."),
            new("period", ExprType.Number, "1-based index of this rest tick/period."),
            new("periods", ExprType.Number, "Total configured rest ticks/periods."),
            new("unit", ExprType.Text, "Resting policy unit: \"rounds\", \"minutes\", \"hours\", or \"days\"."),
            new("elapsed_hours", ExprType.Number, "Cumulative hours elapsed in this rest so far."),
            new("is_check_tick", ExprType.Boolean, "True when period is a multiple of check_every (the configured periodic check cadence)."),
        ],
        query =>
        [
            ("event", ScriptArg.Of(query.Event)),
            ("policy", ScriptArg.Of(query.Policy)),
            ("area", ScriptArg.Of(query.Area)),
            ("x", ScriptArg.Of(query.X)),
            ("y", ScriptArg.Of(query.Y)),
            ("period", ScriptArg.Of(query.Period)),
            ("periods", ScriptArg.Of(query.Periods)),
            ("unit", ScriptArg.Of(query.Unit)),
            ("elapsed_hours", ScriptArg.Of(query.ElapsedHours)),
            ("is_check_tick", ScriptArg.Of(query.IsCheckTick)),
        ],
        ExprType.Text,
        answer => new RestTickAnswer(answer?.Text),
        answerMayBeNull: true,
        nullPasses: true);

    /// <summary>Asked when an area wandering encounter check triggers to select an encounter ID or compose dynamic groups.</summary>
    public static HookPoint<WanderingSelectQuery, WanderingSelectAnswer> WanderingSelectEncounter { get; } = new(
        "wandering.select_encounter",
        "Asked when an area's wandering encounter check triggers (before static event/encounters selection). Return null/undefined to fall back to the area's static wandering table, \"none\" to suppress an encounter, an encounter qualified ID (module:id), or a JSON object { name?, combat?, event?, encounter?, groups?: [{ character, count, row?, group? }] } to dynamically compose multi-group encounters with custom scaling and companions.",
        [
            new("area", ExprType.Text, "Current area (module:id).", "area"),
            new("zone", ExprType.Text, "Current cell zone or continuous surface ID (empty when none)."),
            new("x", ExprType.Number, "Current party X coordinate."),
            new("y", ExprType.Number, "Current party Y coordinate."),
            new("steps", ExprType.Number, "Total exploration steps."),
            new("turns", ExprType.Number, "Total exploration turns."),
            new("hour", ExprType.Number, "Current calendar hour of day."),
            new("is_day", ExprType.Boolean, "True during daylight hours."),
            new("elapsed_days", ExprType.Number, "Total elapsed campaign days."),
            new("party_count", ExprType.Number, "Number of active party members."),
            new("party_avg_level", ExprType.Number, "Average level of active party members."),
            new("party_max_level", ExprType.Number, "Maximum level among active party members."),
        ],
        query =>
        [
            ("area", ScriptArg.Of(query.Area)),
            ("zone", ScriptArg.Of(query.Zone)),
            ("x", ScriptArg.Of(query.X)),
            ("y", ScriptArg.Of(query.Y)),
            ("steps", ScriptArg.Of(query.Steps)),
            ("turns", ScriptArg.Of(query.Turns)),
            ("hour", ScriptArg.Of(query.Hour)),
            ("is_day", ScriptArg.Of(query.IsDay)),
            ("elapsed_days", ScriptArg.Of(query.ElapsedDays)),
            ("party_count", ScriptArg.Of(query.PartyCount)),
            ("party_avg_level", ScriptArg.Of(query.PartyAvgLevel)),
            ("party_max_level", ScriptArg.Of(query.PartyMaxLevel)),
        ],
        ExprType.Text,
        answer => new WanderingSelectAnswer(answer?.Text),
        answerMayBeNull: true,
        nullPasses: true);

    /// <summary>Asked at each turn of each party that has a route, before it follows it.</summary>
    public static HookPoint<RoamingTurnQuery, RoamingTurnAnswer> RoamingTurn { get; } = new(
        "roaming.turn",
        "Asked at each turn of each party that has a route (before default fixed-route stepping): every hour of calendar time, or the campaign's roaming_turn_minutes, and on advance_roaming. A handler may move it on the map (set_position) or in the module's own world (set_party with location), trade its goods (transfer_item, give_currency), or have it meet the player (engage, start_combat with against). Return true if this hook handled the party's turn (skipping default route movement); return false/null to run the default route schedule.",
        [
            new("party", ExprType.Text, "The party's ID."),
            new("name", ExprType.Text, "Its name."),
            new("members", ExprType.Text, "IDs of its members, in order.", List: true),
            new("leader", ExprType.Text, "ID of the member who leads it now."),
            new("area", ExprType.Text, "Its area (module:id), or \"\" when it is on no map.", "area"),
            new("x", ExprType.Number, "Its X coordinate."),
            new("y", ExprType.Number, "Its Y coordinate."),
            new("location", ExprType.Text, "Where it is in the module's own idea of the world, or \"\"."),
            new("target_location", ExprType.Text, "Where it is going in the module's own idea of the world, or \"\"."),
            new("on_route", ExprType.Boolean, "Whether it follows its route."),
            new("route_index", ExprType.Number, "The route stop it is at, from 0."),
            new("wait_remaining", ExprType.Number, "Turns until it leaves that stop."),
            new("next_stop", ExprType.Number, "The stop it goes to then, or the first after it whose when holds."),
            new("player_area", ExprType.Text, "Player party's current area (module:id).", "area"),
            new("player_x", ExprType.Number, "Player party's X coordinate."),
            new("player_y", ExprType.Number, "Player party's Y coordinate."),
            new("same_area", ExprType.Boolean, "Whether it is in the player's current area."),
        ],
        query =>
        [
            ("party", ScriptArg.Of(query.Party)),
            ("name", ScriptArg.Of(query.Name)),
            ("members", ScriptArg.List(query.Members)),
            ("leader", ScriptArg.Of(query.Leader)),
            ("area", ScriptArg.Of(query.Area)),
            ("x", ScriptArg.Of(query.X)),
            ("y", ScriptArg.Of(query.Y)),
            ("location", ScriptArg.Of(query.Location)),
            ("target_location", ScriptArg.Of(query.TargetLocation)),
            ("on_route", ScriptArg.Of(query.OnRoute)),
            ("route_index", ScriptArg.Of(query.RouteIndex)),
            ("wait_remaining", ScriptArg.Of(query.WaitRemaining)),
            ("next_stop", ScriptArg.Of(query.NextStop)),
            ("player_area", ScriptArg.Of(query.PlayerArea)),
            ("player_x", ScriptArg.Of(query.PlayerX)),
            ("player_y", ScriptArg.Of(query.PlayerY)),
            ("same_area", ScriptArg.Of(query.SameArea)),
        ],
        ExprType.Boolean,
        answer => new RoamingTurnAnswer(answer?.Boolean),
        answerMayBeNull: true,
        nullPasses: true,
        falsePasses: true);

    private static IReadOnlyList<ScriptField> RuleQuery(ScriptField own) =>
    [
        new("behavior", ExprType.Text, "The combat behavior (module:id).", "combat-behavior"),
        new("rule", ExprType.Number, "The rule's index in the behavior's rules, from 0."),
        new("actor", ExprType.Text, "The acting combatant's name."),
        new("target", ExprType.Text, "The name of the combatant the rule's step would target (empty without one)."),
        new("round", ExprType.Number, "The combat round."),
        own,
    ];

    private static IReadOnlyList<(string Name, ScriptArg Value)> RuleQueryForScript(CombatRuleQuery query, (string Name, ScriptArg Value) own) =>
    [
        ("behavior", ScriptArg.Of(query.Behavior)),
        ("rule", ScriptArg.Of(query.Rule)),
        ("actor", ScriptArg.Of(query.Actor)),
        ("target", ScriptArg.Of(query.Target)),
        ("round", ScriptArg.Of(query.Round)),
        own,
    ];
}

/// <summary>An authored campaign event (module:id) of <paramref name="Kind"/> begins; <paramref name="X"/> and <paramref name="Y"/> are the triggering area cell, or -1 when it was not triggered by a cell.</summary>
public sealed record CampaignEventRaised(string Event, string Kind, int X = -1, int Y = -1);

/// <summary>The whole party fell in <paramref name="Area"/> (module:id) at <paramref name="NowMs"/>.</summary>
public sealed record PartyDefeatQuery(string Area, long NowMs);

/// <summary><paramref name="Character"/> finished working on <paramref name="Recipe"/>: what it used up and what came of it, by qualified ID.</summary>
public sealed record CraftFinishedRaised(
    string Character,
    string Recipe,
    bool Succeeded,
    IReadOnlyList<(string Id, decimal Amount)> ItemsSpent,
    IReadOnlyList<(string Id, decimal Amount)> TracksSpent,
    IReadOnlyList<(string Id, decimal Amount)> ItemsMade,
    IReadOnlyList<(string Id, decimal Amount)> TracksRestored,
    long NowMs);

/// <summary><paramref name="Count"/> of <paramref name="Item"/> went from one holder to another: null for one that is new or gone.</summary>
public sealed record ItemMovedRaised(
    string Item,
    int Count,
    IReadOnlyDictionary<string, Value> State,
    string? Owner,
    string? From,
    string? FromArea,
    string? To,
    string? ToArea,
    string? Place,
    string? By,
    string Reason,
    long NowMs);

/// <summary><paramref name="Character"/>, made from <paramref name="Definition"/> and bound to <paramref name="BoundTo"/>, leaves the campaign at <paramref name="NowMs"/>.</summary>
public sealed record CharacterRemovedRaised(string Character, string? Definition, string Reason, string? BoundTo, long NowMs);

/// <summary>Where a defeated party wakes, and what is left of its hurts; nothing when it doesn't wake.</summary>
/// <param name="Restore">"<c>area/entry</c>", or null to follow the campaign's wipe policy.</param>
/// <param name="Tracks">How much each track recovers, by ID; null fills them all.</param>
/// <param name="Conditions">IDs of the conditions that end; null ends all they fell with.</param>
/// <param name="PassMs">Game time that goes by before they arrive.</param>
/// <param name="Whole">Whether every condition ends, those the handler gave them too: what naming only a place means.</param>
public sealed record PartyDefeatAnswer(string? Restore, IReadOnlyDictionary<string, decimal>? Tracks = null, IReadOnlyList<string>? Conditions = null, long PassMs = 0, bool Whole = false)
{
    internal static PartyDefeatAnswer Read(JsonElement answer) => new(
        answer.GetProperty("to").GetString(),
        answer.TryGetProperty("tracks", out JsonElement tracks) && tracks.ValueKind == JsonValueKind.Object
            ? tracks.EnumerateObject().ToDictionary(track => track.Name, track => track.Value.GetDecimal(), StringComparer.Ordinal)
            : null,
        answer.TryGetProperty("conditions", out JsonElement conditions) && conditions.ValueKind == JsonValueKind.Array
            ? [.. conditions.EnumerateArray().Select(condition => condition.GetString()!)]
            : null,
        answer.TryGetProperty("pass_ms", out JsonElement pass) && pass.ValueKind == JsonValueKind.Number ? checked((long)pass.GetDecimal()) : 0);
}

/// <summary>An attack in <paramref name="Area"/> by <paramref name="By"/> (null for a body with no character) made <paramref name="Character"/> hostile to it at <paramref name="NowMs"/>.</summary>
public sealed record CharacterProvokedRaised(string Character, string? By, string ByBody, string Area, long NowMs);

/// <summary>The character with ID <paramref name="Character"/> went down or died at <paramref name="NowMs"/>.</summary>
public sealed record CharacterFellRaised(string Character, string Definition, bool InParty, long NowMs);

/// <summary>The whole party fell in <paramref name="Area"/> (module:id) at <paramref name="NowMs"/>; <paramref name="Outcome"/> is respawned, stranded or ended.</summary>
public sealed record PartyDefeatedRaised(string Area, string Outcome, long NowMs);

/// <summary>
/// Rule <paramref name="Rule"/> (from 0) of <paramref name="Behavior"/>, for
/// <paramref name="Actor"/> against <paramref name="Target"/> (empty without one)
/// in <paramref name="Round"/>.
/// </summary>
public sealed record CombatRuleQuery(string Behavior, int Rule, string Actor, string Target, int Round);

/// <summary>Whether <paramref name="Rule"/> applies; <paramref name="Own"/> is its own when guard (true without one).</summary>
public sealed record CombatGuardQuery(CombatRuleQuery Rule, bool Own);

/// <summary>The rank of applicable <paramref name="Rule"/>; <paramref name="Own"/> is its priority, else its score, else 0.</summary>
public sealed record CombatRankQuery(CombatRuleQuery Rule, decimal Own);

public sealed record CombatGuardAnswer(bool Applies);

public sealed record CombatRankAnswer(decimal Rank);

/// <summary>Raised after a discrete clock jump.</summary>
public sealed record ClockJumpedRaised(string Reason, long DeltaGameMs, decimal DeltaDays, long GameMs, string Date, long LeftGameMs);

/// <summary>Raised when one or more calendar periodic boundaries are crossed.</summary>
public sealed record ClockPeriodicRaised(long PeriodIndex, long GameMs, string Date);

/// <summary>A party member attempts to steal an item from an open shop.</summary>
public sealed record ShopTheftQuery(string Shop, string MemberId, string MemberName, string Item, decimal Cost);

/// <summary>Whether the theft succeeded (true), was caught (false), or fell back to the shop's check (null).</summary>
public sealed record ShopTheftAnswer(bool? Succeeded);

/// <summary>Raised after a shop theft attempt resolves.</summary>
public sealed record ShopTheftResolvedRaised(string Shop, string MemberId, string MemberName, string Item, decimal Cost, bool Succeeded);

/// <summary>Asked when computing a shop's buy or sell price for an item.</summary>
public sealed record ShopPriceMultiplierQuery(string Shop, string Action, string Item, decimal BasePrice, string Currency);

/// <summary>Asked when a shop opens or refreshes to generate dynamic per-interaction stock and merchant session state.</summary>
public sealed record ShopStockQuery(
    string Shop,
    string SpeakerId,
    string SpeakerName,
    string SpeakerFaction,
    string SpeakerPartyId,
    int Attitude,
    string Area,
    int X,
    int Y,
    decimal ElapsedDays,
    int Hour,
    bool IsDaylight,
    int Year,
    int Month,
    int Day,
    int PartyCount,
    IReadOnlyList<string> PartyIds,
    IReadOnlyList<string> PartyNames,
    string SessionJson);

/// <summary>Optional JSON stock list or session payload returned by <see cref="RpgHooks.ShopStock"/>.</summary>
public sealed record ShopStockAnswer(string? StockJson);

/// <summary>Asked around an open-shop transaction or merchant service.</summary>
public sealed record ShopTransactionQuery(
    string Shop,
    string Action,
    string MemberId,
    string MemberName,
    string Payer,
    string Item,
    string Place,
    string Offer,
    int Quantity,
    int ItemCount,
    decimal BasePrice,
    decimal UnitPrice,
    decimal TotalPrice,
    string Currency,
    decimal Remaining,
    string SpeakerId,
    string SpeakerFaction,
    string SpeakerPartyId,
    int Attitude,
    decimal MerchantCash,
    decimal Markup,
    decimal SellRate,
    string Target,
    string SessionJson);

/// <summary>Optional JSON settlement decision returned by <see cref="RpgHooks.ShopTransaction"/>.</summary>
public sealed record ShopTransactionAnswer(string? DecisionJson);

/// <summary>Asked when scaling currency awarded from loot.</summary>
public sealed record LootCurrencyMultiplierQuery(string Source, string Currency, decimal Amount);

/// <summary>Asked when scaling experience awarded to the party.</summary>
public sealed record ProgressionXpMultiplierQuery(string Source, decimal Amount, bool Each);

/// <summary>Optional nonnegative multiplier returned by an economy or progression hook (null keeps 1.0).</summary>
public sealed record MultiplierAnswer(decimal? Multiplier);

/// <summary>Asked when distributing an experience award across party members.</summary>
public sealed record ProgressionXpDistributeQuery(
    string Source,
    decimal Amount,
    bool Each,
    int PartyCount,
    int SurvivorCount,
    int NonSurvivorCount,
    IReadOnlyList<string> Members,
    IReadOnlyList<string> Survivors,
    IReadOnlyList<string> NonSurvivors);

/// <summary>Optional JSON-encoded per-member XP shares returned by <see cref="RpgHooks.ProgressionXpDistribute"/> (null falls back to experience_to).</summary>
public sealed record ProgressionXpDistributeAnswer(string? SharesJson);

/// <summary>Raised once per earned level immediately before the class level HP expression is evaluated.</summary>
public sealed record AdvancementBeforeLevelUpRaised(
    string CharacterId,
    string Name,
    string Class,
    int Level,
    int NextLevel,
    int ClassLevel,
    int NextClassLevel,
    bool Trained);

/// <summary>Asked once per earned level immediately before the class level HP expression is evaluated.</summary>
public sealed record AdvancementLevelHpQuery(
    string CharacterId,
    string Name,
    string Class,
    int Level,
    int ClassLevel,
    bool Trained);

/// <summary>Optional numeric string or JSON object ({ kept } or { hp_gain }) returned by <see cref="RpgHooks.AdvancementLevelHp"/> (null falls back to the class HP expression).</summary>
public sealed record AdvancementLevelHpAnswer(string? Payload);

/// <summary>Raised once per earned level immediately after that level is applied.</summary>
public sealed record AdvancementLevelUpRaised(
    string CharacterId,
    string Name,
    string Class,
    int Level,
    int ClassLevel,
    decimal HpGain,
    bool Trained);

/// <summary>Asked before a character changes class via change_class or reclass.</summary>
public sealed record AdvancementClassChangeCheckQuery(
    string CharacterId,
    string Name,
    string FromClass,
    string ToClass,
    int Level,
    decimal Experience,
    bool Promotion);

/// <summary>Optional refusal message from <see cref="RpgHooks.AdvancementClassChangeCheck"/> (null or empty allows).</summary>
public sealed record AdvancementClassChangeCheckAnswer(string? Refusal);

/// <summary>Raised immediately after a character changes class via change_class, reclass or a promotion.</summary>
public sealed record AdvancementClassChangedRaised(
    string CharacterId,
    string Name,
    string FromClass,
    string ToClass,
    int PreviousLevel,
    decimal PreviousExperience,
    IReadOnlyList<string> Unequipped,
    bool Promotion);

/// <summary>Raised when a rest event completes or is interrupted.</summary>
public sealed record RestCompletedRaised(string Area, decimal Hours, bool Interrupted, string Reason);

/// <summary>Raised once after every successful exploration action that consumes a turn.</summary>
public sealed record TurnAfterRaised(long Turn, string Action, string Verb, int Cost, string Area, long Steps);

/// <summary>Raised when it is the turn of someone standing by themselves in the party's area.</summary>
public sealed record CharacterTurnRaised(
    string Character,
    string Name,
    string Area,
    int X,
    int Y,
    string State,
    string Movement,
    long Turn,
    int PartyX,
    int PartyY,
    int Distance);

/// <summary>Asked when a player invokes a verb on a reachable area object.</summary>
public sealed record AreaObjectVerbQuery(
    string Area,
    string Object,
    string Name,
    string Kind,
    IReadOnlyList<string> Tags,
    int X,
    int Y,
    string Verb,
    string? Item,
    string? Spell,
    IReadOnlyDictionary<string, string> State);

/// <summary>True when a script handled the object verb; false/null falls through to declarative verb rules.</summary>
public sealed record AreaObjectVerbAnswer(bool? Handled);

/// <summary>Raised when a turn-based combat finishes.</summary>
public sealed record CombatEndedRaised(
    string Area,
    string Encounter,
    string Outcome,
    int Rounds,
    IReadOnlyList<string> Templates,
    IReadOnlyList<string> Defeated);

/// <summary>Asked when a party member casts a field spell.</summary>
public sealed record SpellFieldCastQuery(
    string Caster,
    string CasterId,
    string Spell,
    string Target,
    string TargetId,
    string Arg,
    string Area,
    int X,
    int Y,
    string Facing);

/// <summary>True when a script handled the field spell effect; false/null falls through to authored field ops.</summary>
public sealed record SpellFieldCastAnswer(bool? Handled);

/// <summary>Asked when a party member casts a spell in any out-of-combat context.</summary>
public sealed record SpellCastContextQuery(
    string Context,
    string Caster,
    string CasterId,
    string Spell,
    int Power,
    int MaxPower,
    bool Succeeded,
    bool Backfired,
    string Target,
    string TargetId,
    string Arg,
    string Area,
    int X,
    int Y,
    string Facing);

/// <summary>True when a script handled the context spell cast; false/null falls through.</summary>
public sealed record SpellCastContextAnswer(bool? Handled);

/// <summary>Asked when a combatant casts a spell in turn-based combat.</summary>
public sealed record SpellCombatCastQuery(
    string Caster,
    string CasterId,
    string Spell,
    int Power,
    int MaxPower,
    bool Succeeded,
    bool Backfired,
    IReadOnlyList<string> Targets,
    int Round);

/// <summary>True when a script handled the combat spell cast; false/null runs the authored effect action.</summary>
public sealed record SpellCombatCastAnswer(bool? Handled);

/// <summary>Raised after any field/context spell cast finishes resolving.</summary>
public sealed record SpellCastRaised(
    string Caster,
    string CasterId,
    string Spell,
    string Target,
    string TargetId,
    string Arg,
    string Area,
    int X,
    int Y,
    string Facing,
    bool HandledByScript,
    string Context = "field",
    int Power = 1,
    bool Succeeded = true,
    bool Backfired = false);

/// <summary>Raised after a grid board object slides via <c>slide_object</c>.</summary>
public sealed record BoardObjectSlidRaised(
    string Area,
    string Object,
    string Kind,
    string Direction,
    int FromX,
    int FromY,
    int ToX,
    int ToY,
    int Distance,
    string StoppedBy,
    string? Blocker);

/// <summary>Arguments to <see cref="RpgHooks.BoardCellClicked"/>.</summary>
public sealed record BoardCellClickedQuery(
    string Area,
    int X,
    int Y,
    int PartyX,
    int PartyY,
    int Distance,
    string ObjectId,
    string ActorId,
    bool Passable);

/// <summary>Answer from <see cref="RpgHooks.BoardCellClicked"/> (<c>true</c> means the script handled the click).</summary>
public sealed record BoardCellClickedAnswer(bool? Handled);

/// <summary>Raised when the party enters an area on campaign start or area transition.</summary>
public sealed record AreaEnteredRaised(
    string Area,
    string FromArea,
    string Entry,
    int X,
    int Y);

/// <summary>Raised when a player asks a matched keyword topic in a scene or topic-table conversation.</summary>
public sealed record DialogueTopicAskedRaised(
    string Speaker,
    string Topic,
    string Query,
    string Table,
    string Area,
    int Attitude,
    bool FirstTime);

/// <summary>Raised when runtime wall destruction or cell opening removes the supporting wall behind a wall-mounted entity.</summary>
public sealed record VoxelSupportLostRaised(
    string Id,
    string Kind,
    string Area,
    double X,
    double Y,
    double Z,
    int WallX,
    int WallY,
    string Face);

/// <summary>Query passed to <see cref="RpgHooks.RecipesList"/> when <c>recipes</c> finds no static crafting recipes.</summary>
public sealed record RecipesListQuery(string Area);

/// <summary>Answer from <see cref="RpgHooks.RecipesList"/> (<c>null</c> falls back to default empty text).</summary>
public sealed record RecipesListAnswer(string? Text);

/// <summary>Asked when a character uses an item copy in any context.</summary>
public sealed record ItemUseQuery(
    string Context,
    string Actor,
    string ActorId,
    string Target,
    string Item,
    string Place,
    int Charges,
    int Count,
    int Level,
    bool Identified,
    bool Cursed,
    int Power,
    IReadOnlyDictionary<string, Value> State);

/// <summary>True when a script handled the item use; false/null falls through.</summary>
public sealed record ItemUseAnswer(bool? Handled);

/// <summary>Asked when identifying an item copy.</summary>
public sealed record ItemIdentifyQuery(
    string Context,
    string Actor,
    string ActorId,
    string Item,
    string Place,
    bool Identified,
    bool Cursed,
    int Charges,
    int Count,
    int Level,
    decimal Cost,
    IReadOnlyDictionary<string, Value> State);

/// <summary>True when a script handled the identify attempt; false/null falls through.</summary>
public sealed record ItemIdentifyAnswer(bool? Handled);

/// <summary>Asked when recharging an item copy.</summary>
public sealed record ItemRechargeQuery(
    string Context,
    string Actor,
    string ActorId,
    string Item,
    string Place,
    int Charges,
    int MaxCharges,
    int Level,
    int Add,
    IReadOnlyDictionary<string, Value> State);

/// <summary>True when a script handled the recharge attempt; false/null falls through.</summary>
public sealed record ItemRechargeAnswer(bool? Handled);

/// <summary>Raised at the start of every combat round.</summary>
public sealed record CombatRoundStartRaised(
    int Round,
    string Combat,
    string ScheduleMode,
    int TicksPerRound,
    IReadOnlyList<string> Actors,
    int ActiveEffects);

/// <summary>Asked at round start in action_slots combat mode to populate or adjust the round's tick schedule.</summary>
public sealed record CombatScheduleQuery(
    int Round,
    string Combat,
    int TicksPerRound,
    string Direction,
    int MaxSlots,
    IReadOnlyList<string> Actors);

/// <summary>Optional JSON schedule payload or sentinel returned by <see cref="RpgHooks.CombatSchedule"/>.</summary>
public sealed record CombatScheduleAnswer(string? ScheduleJson);

/// <summary>Raised when an action_slots combat timeline advances to a new active tick.</summary>
public sealed record CombatTickRaised(
    int Round,
    int Tick,
    string Direction,
    string Combat,
    IReadOnlyList<string> ReadyActors,
    IReadOnlyList<string> SlotIds,
    IReadOnlyList<string> Tags);

/// <summary>Read-only query asked to filter legal actions for a combatant.</summary>
public sealed record CombatLegalActionsQuery(
    int Round,
    int Tick,
    int SlotIndex,
    string ActorId,
    string ActorName,
    int Side,
    int Group,
    int Row,
    int Depth,
    string Order,
    string Stance,
    IReadOnlyList<string> Conditions,
    IReadOnlyList<string> Equipment,
    IReadOnlyList<string> ActionIds,
    IReadOnlyList<string> ActionNames,
    string CandidatesJson = "[]");

/// <summary>Optional JSON allow/deny filter returned by <see cref="RpgHooks.CombatLegalActions"/>.</summary>
public sealed record CombatLegalActionsAnswer(string? FilterJson);

/// <summary>Asked when resolving a scheduled slot or committed battle order/action.</summary>
public sealed record CombatOrderQuery(
    string Phase,
    int Round,
    int Tick,
    string SlotId,
    int SlotIndex,
    string ActorId,
    string ActorName,
    int Side,
    int Group,
    int Row,
    string Order,
    string Stance,
    string ActionId,
    string ActionName,
    IReadOnlyList<string> Targets,
    string Tag);

/// <summary>True when a script handled the combat order/slot; false/null falls through.</summary>
public sealed record CombatOrderAnswer(bool? Handled);

/// <summary>Raised whenever a timed combat effect ticks on the combat schedule.</summary>
public sealed record CombatEffectTickRaised(
    string Id,
    string Kind,
    string Tag,
    string Name,
    string Scope,
    int TargetSide,
    int TargetGroup,
    string TargetActor,
    string Owner,
    decimal Power,
    int RemainingRounds,
    int Round,
    int Tick,
    IReadOnlyList<string> AffectedActors);

/// <summary>Raised after every top-level exploration command-loop pass.</summary>
public sealed record ExplorationPassRaised(
    long Pass,
    string Command,
    string Verb,
    string Action,
    bool ConsumedTurn,
    bool Refused,
    string Area,
    int X,
    int Y,
    long Turn,
    long Steps);

/// <summary>Asked on each tick/period of a timed rest.</summary>
public sealed record RestTickQuery(
    string Event,
    string Policy,
    string Area,
    int X,
    int Y,
    int Period,
    int Periods,
    string Unit,
    decimal ElapsedHours,
    bool IsCheckTick);

/// <summary>Optional directive returned by <see cref="RpgHooks.RestTick"/>: null/"continue", "interrupt", "complete", or an event ID.</summary>
public sealed record RestTickAnswer(string? Action);

/// <summary>Asked when an area wandering encounter check triggers.</summary>
public sealed record WanderingSelectQuery(
    string Area,
    string Zone,
    int X,
    int Y,
    long Steps,
    long Turns,
    int Hour,
    bool IsDay,
    decimal ElapsedDays,
    int PartyCount,
    decimal PartyAvgLevel,
    int PartyMaxLevel);

/// <summary>Optional encounter ID, "none", or JSON group composition returned by <see cref="RpgHooks.WanderingSelectEncounter"/>.</summary>
public sealed record WanderingSelectAnswer(string? Selection);

/// <summary>Asked at each turn of a party that has a route.</summary>
public sealed record RoamingTurnQuery(
    string Party,
    string Name,
    IReadOnlyList<string> Members,
    string Leader,
    string Area,
    int X,
    int Y,
    string Location,
    string TargetLocation,
    bool OnRoute,
    int RouteIndex,
    int WaitRemaining,
    int NextStop,
    string PlayerArea,
    int PlayerX,
    int PlayerY,
    bool SameArea);

/// <summary>True when a script handled this party's turn; false or null has it follow its route.</summary>
public sealed record RoamingTurnAnswer(bool? Handled);

/// <summary>Asked when a player submits typed input in an open ask/scene conversation.</summary>
public sealed record DialogueInputQuery(
    string EventId,
    string SpeakerId,
    string SpeakerName,
    string SpeakerFaction,
    string SpeakerPartyId,
    int Attitude,
    string RawInput,
    string NormalizedInput,
    int Turn,
    string SessionJson,
    string PersistentJson,
    string Verb = "");

/// <summary>Optional JSON response returned by <see cref="RpgHooks.DialogueInput"/>.</summary>
public sealed record DialogueInputAnswer(string? ResponseJson);

/// <summary>Asked for each executed record in a data-driven <c>action_table</c>.</summary>
public sealed record ActionTableOpcodeQuery(
    string Table,
    string Subtable,
    int Index,
    string Label,
    string Opcode,
    int OpcodeNumber,
    string ArgsJson,
    int Depth,
    int Step,
    string SpeakerId,
    string StateJson);

/// <summary>Optional JSON control/effect directive returned by <see cref="RpgHooks.ActionTableOpcode"/>.</summary>
public sealed record ActionTableOpcodeAnswer(string? ResponseJson);

/// <summary>Asked at each stage of character creation.</summary>
public sealed record CreationStepQuery(
    string Stage,
    string Creation,
    string Name,
    string Race,
    string ClassId,
    string DraftJson);

/// <summary>Optional JSON overrides/validation returned by <see cref="RpgHooks.CreationStep"/>.</summary>
public sealed record CreationStepAnswer(string? ResponseJson);

/// <summary>Asked at the end of character creation before returning the finalized character.</summary>
public sealed record CreationFinalizeQuery(
    string Creation,
    string Name,
    string Race,
    string ClassId,
    string CharacterJson);

/// <summary>Optional JSON finalization patch returned by <see cref="RpgHooks.CreationFinalize"/>.</summary>
public sealed record CreationFinalizeAnswer(string? ResponseJson);

/// <summary>Asked when importing a legacy binary or external character record.</summary>
public sealed record CharacterImportLegacyQuery(
    string Format,
    string Source,
    int ByteLength,
    string DataBase64,
    string Ruleset,
    string Campaign);

/// <summary>Optional canonical character JSON returned by <see cref="RpgHooks.CharacterImportLegacy"/>.</summary>
public sealed record CharacterImportLegacyAnswer(string? ResponseJson);

/// <summary>Asked after a character gains a level to drive interactive or pre-supplied advancement choices.</summary>
public sealed record AdvancementStepQuery(
    string CharacterId,
    string CharacterName,
    string ClassId,
    int Level,
    int ClassLevel,
    bool Trained,
    string Step,
    string Selected,
    string ChoicesJson);

/// <summary>Optional JSON step prompt, validation error, or completion directive returned by <see cref="RpgHooks.AdvancementStep"/>.</summary>
public sealed record AdvancementStepAnswer(string? ResponseJson);

/// <summary>Raised after a combat action commits and finishes resolving.</summary>
public sealed record CombatActionResolvedRaised(
    int Round,
    int Tick,
    string SlotId,
    int SlotIndex,
    string ActorId,
    string ActorName,
    int Side,
    string ActionId,
    string ActionName,
    string ItemId,
    string SpellId,
    bool IsItemUse,
    bool IsReaction,
    IReadOnlyList<string> Targets,
    bool Succeeded,
    bool Hit,
    string Outcome,
    decimal DamageDealt,
    int Hits,
    int Misses,
    IReadOnlyList<string> DefeatedTargets,
    string Order,
    string Stance);
