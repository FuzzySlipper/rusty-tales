using RustyTales.Kernel.Expressions;

namespace RustyTales.Core.Definitions;

/// <summary>
/// The fixed vocabulary of campaign event kinds. An event definition's
/// <c>kind</c> picks one; its other fields are that kind's. Events chain by
/// naming the next event; any choice can be guarded by an expression.
/// </summary>
public static class EventTypes
{
    private static readonly ExpressionKind Guard = new(ExprType.Boolean, Roots.Campaign | Roots.Area);
    private static readonly Field Next = new("next", new ReferenceKind("event"), false, "The event that follows; without it, the chain ends and the party can move again.");
    private static readonly Field Picture = new("picture", new ReferenceKind("asset", "picture"), false, "A picture shown with the event, any visual media; it stays until the party moves or another event shows one.");
    private static readonly Field Sound = new("sound", new ReferenceKind("asset", "sound"), false, "Audio played once as the event begins.");
    private static readonly Field Music = new("music", new ReferenceKind("asset", "music"), false, "Audio that loops from this event on, until another event's music replaces it.");
    private static readonly Field Views = new("views", new ListKind(new ObjectKind(
    [
        new("mode", new TextKind(), true, "The opaque mode selected by a member's persisted perception result."),
        new("text", new TextKind(), true, "What a member in this mode sees or hears."),
        new("picture", new ReferenceKind("asset", "picture"), false, "The logical picture shown for this mode."),
    ])), false, "Presentation alternatives selected by the existing view <member> command; modes must be distinct.");

    public static DefinitionType Text { get; } = new(
        "text",
        "Shows text.",
        [new("text", new TextKind(), true, "What the party sees or hears when no member-specific view is selected."), Next, Picture, Sound, Music, Views],
        """{ "type": "event", "id": "gate", "kind": "text", "text": "A rusted gate bars the way.", "picture": "crypt-art:gate", "sound": "crypt-art:creak", "next": "gate_choice", "views": [ { "mode": "truth", "text": "The gate is real." }, { "mode": "glamour", "text": "The gate is an archway." } ] }""");

    public static DefinitionType Perception { get; } = new(
        "perception",
        "Resolves one module-authored check for every active party member and persists its opaque success or failure mode for the named expedition scope. An authored reset starts a fresh resolution even when the scope is unchanged.",
        [
            new("scope", new TextKind(), true, "The expedition scope. Entering a different scope clears older member results."),
            new("check", new ReferenceKind("check"), true, "The authored check each member makes with the member as self."),
            new("modifier", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Campaign | Roots.Area), false, "An optional extra modifier evaluated separately for each member."),
            new("reset", new BooleanKind(), false, "If true, clears active and absent member results before this entry resolves, even when scope is unchanged."),
            new("success_mode", new TextKind(), true, "Opaque mode stored when the member's check succeeds."),
            new("failure_mode", new TextKind(), true, "Opaque mode stored when the member's check fails."),
            Next,
        ],
        """{ "type": "event", "id": "brugh_entry", "kind": "perception", "scope": "brugh-entry", "check": "int_save", "modifier": "-2", "reset": true, "success_mode": "truth", "failure_mode": "glamour", "next": "mirror_room" }""");

    public static DefinitionType Check { get; } = new(
        "check",
        "Resolves an authored check for one active party member (fixed 1-based number, \"choose\" to prompt the player to pick a member, or \"selected\" to reuse the last chosen member) and follows the authored success or failure event.",
        [
            new("check", new ReferenceKind("check"), true, "The check the selected party member makes."),
            new("member", new MemberSelectorKind(AllowChoose: true, AllowSelected: true), true, "The 1-based active party member who rolls, \"choose\" to pause and prompt the player to select a member, or \"selected\" to use the last chosen member."),
            new("prompt", new TextKind(), false, "Optional prompt shown when member is \"choose\", for example \"Who attempts to disarm the trap?\"."),
            new("spell", new ReferenceKind("spell"), false, "Optional spell that the chosen member must know and pay the cost of (for example Calfo trap divination or Knock); if the member cannot cast it, the check fails without rolling."),
            new("modifier", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Campaign | Roots.Area), false, "An optional extra modifier evaluated with the selected member as self."),
            new("on_success", new ReferenceKind("event"), false, "The event after a successful check."),
            new("on_failure", new ReferenceKind("event"), false, "The event after a failed check."),
        ],
        """{ "type": "event", "id": "safe_landing", "kind": "check", "check": "rules:reflex_save", "member": "choose", "prompt": "Who checks the trap?", "on_success": "continue", "on_failure": "fall" }""");

    public static DefinitionType Effect { get; } = new(
        "effect",
        "Applies noncombat track, condition, structural stat/level and branching operations to one active party member, the last \"selected\" member, or every active member, then follows the authored event.",
        [
            new("member", new MemberSelectorKind(AllowChoose: false, AllowSelected: true), false, "The 1-based active party member, \"selected\" for the member chosen by the latest check, or omit to apply the operations to every active member."),
            new("operations", new ListKind(new OperationKind(Roots.Self | Roots.Campaign | Roots.Area, ["damage", "heal", "apply_condition", "remove_condition", "identify", "uncurse", "alter_stat", "alter_level", "check", "if"])), true, "Non-combat track, condition, identify, uncurse, alter_stat, alter_level, check and if operations. Give damage and heal an explicit track; campaign effects use non-timed conditions with their authored defaults."),
            Next,
        ],
        """{ "type": "event", "id": "fall", "kind": "effect", "member": "selected", "operations": [{ "op": "damage", "track": "rules:hit_points", "amount": "1d6" }, { "op": "apply_condition", "condition": "rules:shaken" }], "next": "after_fall" }""");

    public static DefinitionType Menu { get; } = new(
        "menu",
        "Asks the party to choose; play waits for a choose command.",
        [
            new("text", new TextKind(), true, "The question."),
            new("options", new ListKind(new ObjectKind(
            [
                new("label", new TextKind(), true, "What the option says."),
                new("when", Guard, false, "Offered only when this is true."),
                new("next", new ReferenceKind("event"), false, "The event if chosen; without it, the chain ends."),
            ])), true, "The options, in order; choose takes the number shown."),
            Picture,
            Sound,
            Music,
        ],
        """{ "type": "event", "id": "gate_choice", "kind": "menu", "text": "Force the gate?", "options": [ { "label": "Force it", "next": "forced" }, { "label": "Leave it" } ] }""");

    public static DefinitionType Ask { get; } = new(
        "ask",
        "Opens a keyword/topic conversation; play waits for `ask <keyword>` or `bye` / `leave`.",
        [
            new("text", new TextKind(), true, "Prompt shown when the conversation opens."),
            new("speaker", new TextKind(), false, "Optional speaker name shown on the dialogue panel."),
            new("suggested", new ListKind(new TextKind()), false, "Starter topic chips offered immediately (for example [\"name\", \"job\", \"health\"])."),
            new("topics", new ListKind(new ObjectKind(
            [
                new("keywords", new ListKind(new TextKind()), true, "Primary keyword (first) and optional aliases matched case-insensitively."),
                new("when", Guard, false, "Matched only while this holds."),
                new("text", new TextKind(), false, "Reply text; bracketed words or mentioned topic keywords automatically unlock as clickable topic chips."),
                new("unlocks", new ListKind(new TextKind()), false, "Optional explicit topic keywords unlocked as clickable chips when this topic is asked."),
                new("next", new ReferenceKind("event"), false, "Optional event to run when this topic is asked."),
                new("exit", new BooleanKind(), false, "If true, leaves the conversation after running this topic instead of staying at the ask prompt."),
            ])), true, "Keyword topics the player may ask about."),
            new("default_text", new TextKind(), false, "Fallback reply when an unknown keyword is asked."),
            new("default_next", new ReferenceKind("event"), false, "Optional fallback event when an unknown keyword is asked."),
            new("bye_text", new TextKind(), false, "Optional farewell line emitted on `bye` or `leave`."),
            new("bye_next", new ReferenceKind("event"), false, "Optional event that follows `bye` or `leave`."),
            Picture,
            Sound,
            Music,
        ],
        """{ "type": "event", "id": "ask_bard", "kind": "ask", "speaker": "Iolo", "text": "What wouldst thou ask?", "suggested": ["name", "job"], "topics": [{ "keywords": ["name"], "text": "Iolo: I am Iolo, keeper of the [mantra]." }, { "keywords": ["mantra"], "text": "Iolo: The mantra is MU." }], "bye_text": "Iolo: Farewell!" }""");

    public static DefinitionType Combat { get; } = new(
        "combat",
        "Fights an encounter with the ruleset's combat loop. The party keeps the damage it takes.",
        [
            new("encounter", new ReferenceKind("encounter"), true, "The monsters."),
            new("combat", new ReferenceKind("combat"), false, "The combat definition; needed only when the module set has more than one."),
            new("party_start", new ListKind(new IntegerKind(), 2), false, "On a combat field, the party's starting cell [x, y]; members deploy outward from it. Without it, the combat definition chooses the party's edge."),
            new("monsters_start", new ListKind(new IntegerKind(), 2), false, "On a combat field, the monsters' starting cell [x, y]; members deploy outward from it. Without it, the combat definition chooses the monsters' edge."),
            new("surprise", new EnumKind(["party", "monsters"]), false, "The side that starts surprised, instead of rolling the combat definition's surprise; one round unless surprise_rounds says otherwise."),
            new("surprise_rounds", new IntegerKind(), false, "How many rounds the side named by surprise loses; at least 1."),
            new("on_win", new ReferenceKind("event"), false, "The event after a win."),
            new("on_lose", new ReferenceKind("event"), false, "The event after a loss; without it, the adventure ends."),
            new("on_draw", new ReferenceKind("event"), false, "The event when neither side wins within the combat's round limit; without it, the chain ends and play goes on."),
            new("on_flee", new ReferenceKind("event"), false, "The event after either side flees, whether by a flee action, a flee rule or (when flee_on_draw is true) the round limit."),
            new("flee_on_draw", new BooleanKind(), false, "Treat an undecided fight at its round limit as a flee outcome and use on_flee."),
            new("defer_loot", new BooleanKind(), false, "If true, encounter and defeated-monster loot_table drops are deferred instead of awarded immediately on win, so a downstream treasure event with from_combat: true (such as a trapped chest) claims them."),
            Picture,
            Sound,
            Music,
        ],
        """{ "type": "event", "id": "guards", "kind": "combat", "encounter": "classic:crypt_guard", "music": "crypt-art:battle", "on_win": "loot" }""");

    public static DefinitionType Set { get; } = new(
        "set",
        "Sets a campaign variable.",
        [
            new("variable", new ReferenceKind("variable"), true, "The variable."),
            new("value", new ExpressionKind(null, Roots.Campaign | Roots.Area), true, "Its new value, of the variable's type; may read campaign.var or area.var."),
            Next,
        ],
        """{ "type": "event", "id": "forced", "kind": "set", "variable": "gate_open", "value": "true", "next": "through" }""");

    public static DefinitionType Open { get; } = new(
        "open",
        "Unlocks and opens a named door in the current area.",
        [
            new("door", new TextKind(), true, "The area door ID to open."),
            Next,
            Picture,
            Sound,
            Music,
        ],
        """{ "type": "event", "id": "open_gate", "kind": "open", "door": "gate", "next": "through" }""");

    public static DefinitionType MoveActor { get; } = new(
        "move_actor",
        "Moves or parks a named actor in the current area (or another named area) to the party's current cell or explicit [x, y] coordinates, persisted across turns and saves.",
        [
            new("actor", new TextKind(), true, "The actor ID declared in the target area's actors list."),
            new("area", new ReferenceKind("area"), false, "Optional target area; omit to move an actor in the current area."),
            new("at", new ListKind(new IntegerKind(), 2), false, "Optional destination [x, y] cell; omit to park the actor at the party's current cell (requires the target area to be the current area)."),
            Next,
            Picture,
            Sound,
            Music,
        ],
        """{ "type": "event", "id": "park_ship", "kind": "move_actor", "actor": "ship", "next": "on_shore" }""");

    public static DefinitionType Branch { get; } = new(
        "branch",
        "Goes to the first event whose condition holds.",
        [
            new("branches", new ListKind(new ObjectKind(
            [
                new("when", Guard, true, "The condition."),
                new("next", new ReferenceKind("event"), true, "The event when it holds."),
            ])), true, "Conditions in order."),
            new("otherwise", new ReferenceKind("event"), false, "The event when none holds; without it, the chain ends."),
        ],
        """{ "type": "event", "id": "check_gate", "kind": "branch", "branches": [ { "when": "campaign.var.gate_open", "next": "through" } ], "otherwise": "gate" }""");

    public static DefinitionType Teleport { get; } = new(
        "teleport",
        "Moves the party to an entry point, in this area or another, or in an area a generator makes for this campaign. Arriving doesn't run the destination cell's event; only moving into a cell does.",
        [
            new("area", new ReferenceKind("area"), false, "The area. Give this or generator."),
            new("generator", new ReferenceKind("generator"), false, "A generator (`tales schema generator`) whose area for this campaign's seed and instance the party goes to. The first visit makes the area; later visits to the same instance return to it, and saves keep it."),
            new("instance", new ExpressionKind(null, Roots.Campaign | Roots.Area), false, "With generator: which of its areas, a whole number or text of lowercase letters, digits and underscores, such as \"campaign.var.depth\" (default \"main\"). The area's ID is the generator's emitted ID, an underscore and this key."),
            new("params", new MapKind(new TextKind(), new ExpressionKind(ExprType.Number, Roots.Campaign | Roots.Area)), false, "With generator: values for its params, evaluated when the instance is first made, such as { \"depth\": \"campaign.var.depth\" }."),
            new("entry", new TextKind(), true, "The entry point's name in that area (for a generator, a name in its emit.entries)."),
            Next,
        ],
        """{ "type": "event", "id": "stairs", "kind": "teleport", "area": "depths", "entry": "stairs_down" }""");

    public static DefinitionType Treasure { get; } = new(
        "treasure",
        "Gives the party currency and items, either explicitly named, rolled from a reusable loot_table, or claimed from deferred post-combat monster/encounter loot tables.",
        [
            new("currency", new ReferenceKind("currency"), false, "The currency found. Required with amount; omit both for item-only or loot_table treasure."),
            new("amount", new ExpressionKind(ExprType.Number, Roots.Campaign | Roots.Area), false, "Currency found, for example \"3d6 * 10\"; shared evenly among the characters, the remainder to the first."),
            new("items", new ListKind(new ReferenceKind("item")), false, "Items found."),
            new("unidentified", new BooleanKind(), false, "If true, found items that declare unknown_name are stowed unidentified."),
            new("loot_table", new ReferenceKind("loot-table"), false, "Optional reusable weighted loot table to roll currency and items from."),
            new("from_combat", new BooleanKind(), false, "If true, rolls and clears any monster/encounter loot tables deferred by a preceding combat event with defer_loot: true."),
            Next,
        ],
        """{ "type": "event", "id": "loot", "kind": "treasure", "currency": "classic:gold", "amount": "2d6 * 10", "items": ["classic:dagger"], "loot_table": "crypt_chest" }""");

    public static DefinitionType Experience { get; } = new(
        "experience",
        "Awards experience to the party, as for a quest done or a puzzle solved. Characters gain the levels it reaches that need no choice; the others wait for a level command.",
        [
            new("amount", new ExpressionKind(ExprType.Number, Roots.Campaign | Roots.Area), true, "Experience awarded, for example \"500\"; split as fights' awards are (see the advancement's experience_to) unless each is true."),
            new("each", new BooleanKind(), false, "If true, every character gets the whole amount. Without it, the amount is shared."),
            new("text", new TextKind(), false, "What the party sees first."),
            Next,
        ],
        """{ "type": "event", "id": "quest_done", "kind": "experience", "amount": "500", "text": "The abbot thanks you.", "next": "abbey" }""");

    public static DefinitionType Give { get; } = new(
        "give",
        "Gives copies of an item to the party's carried inventory.",
        [
            new("item", new ReferenceKind("item"), true, "The item."),
            new("count", new IntegerKind(), false, "How many copies, a positive whole number; defaults to 1."),
            new("unidentified", new BooleanKind(), false, "If true, given copies of an item with unknown_name start unidentified."),
            Next,
        ],
        """{ "type": "event", "id": "supplies", "kind": "give", "item": "classic:dagger", "count": 2, "next": "gate" }""");

    public static DefinitionType Take { get; } = new(
        "take",
        "Takes copies of an item, from carried inventory first, then party members' equipment. If there aren't enough, takes nothing and follows on_refused.",
        [
            new("item", new ReferenceKind("item"), true, "The item."),
            new("count", new IntegerKind(), false, "How many copies, a positive whole number; defaults to 1."),
            Next,
            new("on_refused", new ReferenceKind("event"), false, "The event when the party lacks the full count; without it, the chain ends."),
        ],
        """{ "type": "event", "id": "pay_toll", "kind": "take", "item": "classic:dagger", "next": "through", "on_refused": "gate" }""");

    public static DefinitionType Milestone { get; } = new(
        "milestone",
        "Applies a ruleset milestone to one party member or every member. Choices are data, so Fate swaps, raises and new stunts use the same campaign hook.",
        [
            new("text", new TextKind(), true, "What the party sees first."),
            new("member", new IntegerKind(), false, "Party member number; omit to apply the milestone to every member."),
            new("raises", new MapKind(new StatKind(false), new IntegerKind()), false, "Skills to raise; the configured milestone amount is used."),
            new("swaps", new ListKind(new ObjectKind([
                new("from", new StatKind(false), true, "Skill to give up."),
                new("to", new StatKind(false), true, "Skill to receive the rating."),
            ])), false, "Pairs of skills whose ratings are exchanged."),
            new("features", new ListKind(new ReferenceKind("feature")), false, "New features, such as Fate stunts."),
            Next,
            Picture,
            Sound,
            Music,
        ],
        """{ "type": "event", "id": "milestone", "kind": "milestone", "text": "The journey changes you.", "member": 1, "raises": { "craft": 1 }, "features": ["rules:stunt"], "next": "road" }""");

    public static DefinitionType Improve { get; } = new(
        "improve",
        "Runs the ruleset's marked-skill improvement checks for one party member or every member.",
        [
            new("text", new TextKind(), true, "What the party sees first."),
            new("member", new IntegerKind(), false, "Party member number; omit to improve every member."),
            Next,
            Picture,
            Sound,
            Music,
        ],
        """{ "type": "event", "id": "study", "kind": "improve", "text": "You reflect on what you learned.", "next": "road" }""");

    public static DefinitionType SpellReward { get; } = new(
        "spell_reward",
        "Awards one unknown spell to each named party member, or every member when member is omitted. The ruleset chooses the highest-level spell that member can cast; the final draw is uniform among that level's unknown spells.",
        [
            new("text", new TextKind(), false, "What the party sees before the individual reward facts."),
            new("member", new IntegerKind(), false, "Party member number; omit to award every active party member."),
            Next,
            Picture,
            Sound,
            Music,
        ],
        """{ "type": "event", "id": "scroll_reward", "kind": "spell_reward", "text": "The recovered scroll reveals a new lesson.", "member": 1, "next": "road" }""");

    public static DefinitionType Shop { get; } = new(
        "shop",
        "Offers guarded stock at item cost and buys carried items at the ruleset economy's sell_fraction, or at an optional authored buying rate, cash balance and maximum item value. A stock reference uses a numeric campaign or area variable and decrements after each successful purchase. Waits for buy <n>, sell <n> or leave; omitted stock is unlimited.",
        [
            new("text", new TextKind(), true, "The shopkeeper's greeting."),
            new("items", new ListKind(new ObjectKind(
            [
                new("item", new ReferenceKind("item"), true, "An item for sale, at its cost."),
                new("when", Guard, false, "Offered only when this campaign condition holds."),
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
            Next,
            Picture,
            Sound,
            Music,
        ],
        """{ "type": "event", "id": "outfitter", "kind": "shop", "text": "Supplies for the road.", "items": [ { "item": "classic:dagger", "stock": "preparations" }, { "item": "classic:long_sword", "when": "campaign.var.gate_open" } ], "buying": { "fraction": 0.9, "currency": "classic:gold", "balance": "merchant_cash", "max_value": 50 }, "next": "farewell" }""");

    public static DefinitionType Temple { get; } = new(
        "temple",
        "Offers priced services on a chosen party member. Waits for serve <service> <member> or leave.",
        [
            new("text", new TextKind(), true, "The greeting."),
            new("services", new ListKind(new ObjectKind(
            [
                new("label", new TextKind(), true, "The service name."),
                new("cost", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Campaign | Roots.Area), true, "Amount charged in the named currency; may read the chosen character as self and campaign variables. Must evaluate to a nonnegative number."),
                new("currency", new ReferenceKind("currency"), true, "Currency charged for this service."),
                new("operations", new ListKind(new OperationKind(Roots.Self | Roots.Campaign | Roots.Area, ["heal", "apply_condition", "remove_condition", "identify", "uncurse", "alter_stat", "alter_level", "check", "if"])), true, "Operations on the chosen character (including check/if branches and alter_stat/alter_level); heal requires a track and to/by, if given, must be self."),
            ])), true, "Services in order, numbered from 1."),
            Next, Picture, Sound, Music,
        ],
        """{ "type": "event", "id": "temple", "kind": "temple", "text": "Welcome.", "services": [{ "label": "Healing", "cost": "10", "currency": "classic:gold", "operations": [{ "op": "heal", "track": "classic:hit_points", "amount": "1d8" }] }] }""");

    public static DefinitionType Training { get; } = new(
        "training",
        "Offers the ruleset advancement's paid training and optional class-change (reclass) services. Waits for train <member>, reclass <member> <class>, or leave.",
        [new("text", new TextKind(), true, "The trainer's greeting."), Next, Picture, Sound, Music],
        """{ "type": "event", "id": "trainer", "kind": "training", "text": "Train here.", "next": "farewell" }""");

    public static DefinitionType Tavern { get; } = new(
        "tavern",
        "Manages the campaign's active party and town roster: add/remove/swap adventurers between the party and reserve roster, and pool or divvy party currency. Waits for add, remove, swap, pool, divvy or leave.",
        [
            new("text", new TextKind(), true, "The tavern keeper's greeting."),
            new("currency", new ReferenceKind("currency"), false, "Optional currency targeted by pool and divvy; omit to pool/divvy all declared currencies."),
            Next, Picture, Sound, Music,
        ],
        """{ "type": "event", "id": "gilgamesh", "kind": "tavern", "text": "Welcome to the tavern. Form your party.", "currency": "classic:gold" }""");

    public static DefinitionType Vault { get; } = new(
        "vault",
        "Town storage vault or bank where the party can deposit and withdraw carried items and currency. Waits for deposit, withdraw, deposit-coin, withdraw-coin or leave.",
        [
            new("text", new TextKind(), true, "The vault keeper's greeting."),
            new("currencies", new ListKind(new ReferenceKind("currency")), false, "Optional currencies accepted by this vault; omit to accept all declared currencies."),
            Next, Picture, Sound, Music,
        ],
        """{ "type": "event", "id": "town_vault", "kind": "vault", "text": "Your strongbox awaits." }""");

    public static DefinitionType Pay { get; } = new(
        "pay",
        "Requests a currency payment and/or item hand-in from the party or a chosen active member (FRUA Who Pays). Follows on_success (or next) when paid, or on_failure when unaffordable.",
        [
            new("text", new TextKind(), false, "Optional narration shown before the payment."),
            new("member", new MemberSelectorKind(AllowChoose: true, AllowSelected: true, AllowParty: true), false, "Who pays: \"party\" (default; pooled across the active party), a 1-based party slot, \"choose\" (prompts the player to pick one member with choose <n>), or \"selected\" (reuses the last chosen/checked member)."),
            new("prompt", new TextKind(), false, "Prompt shown when member is \"choose\"."),
            new("currency", new ReferenceKind("currency"), false, "Currency requested; required with amount."),
            new("amount", new ExpressionKind(ExprType.Number, Roots.Campaign | Roots.Area), false, "Amount of currency requested; required with currency."),
            new("item", new ReferenceKind("item"), false, "Optional item requested."),
            new("count", new ExpressionKind(ExprType.Number, Roots.Campaign | Roots.Area), false, "How many copies of item are requested (defaults to 1 when item is given)."),
            new("on_success", new ReferenceKind("event"), false, "Event run when the payment succeeds (falls back to next)."),
            new("on_failure", new ReferenceKind("event"), false, "Event run when the chosen member or party cannot pay."),
            Next, Picture, Sound, Music,
        ],
        """{ "type": "event", "id": "bridge_toll", "kind": "pay", "member": "choose", "prompt": "Who pays the 10 gold bridge toll?", "currency": "classic:gold", "amount": "10", "on_success": "cross_bridge", "on_failure": "turned_away" }""");

    public static DefinitionType Join { get; } = new(
        "join",
        "Adds a predefined NPC to the party, within the campaign maximum. An absent NPC rejoins with its existing state; one already present is refused.",
        [new("npc", new ReferenceKind("npc"), true, "The NPC."), Next, new("on_refused", new ReferenceKind("event"), false, "Fallback when the party is full or the NPC already present; without it the chain ends.")],
        """{ "type": "event", "id": "recruit", "kind": "join", "npc": "guide", "next": "gate", "on_refused": "gate" }""");

    public static DefinitionType Dismiss { get; } = new(
        "dismiss",
        "Moves an NPC out of the party, preserving it for later rejoining and saves. The party cannot fall below its campaign minimum.",
        [new("npc", new ReferenceKind("npc"), true, "The NPC to remove; player characters are unaffected."), Next, new("on_refused", new ReferenceKind("event"), false, "Fallback when absent or at the minimum; without it the chain ends.")],
        """{ "type": "event", "id": "dismiss_guide", "kind": "dismiss", "npc": "guide", "next": "gate" }""");

    public static DefinitionType End { get; } = new(
        "end",
        "Ends the adventure.",
        [new("text", new TextKind(), true, "The closing text.")],
        """{ "type": "event", "id": "victory", "kind": "end", "text": "The crypt is quiet at last." }""");

    public static DefinitionType Rest { get; } = new(
        "rest",
        "The party rests: immediate restoration, or timed periods under a resting policy. Named tracks and prepared spells restore only after all periods complete.",
        [
            new("text", new TextKind(), true, "What the party sees."),
            new("tracks", new ListKind(new ReferenceKind("track")), true, "The tracks restored."),
            new("resting", new ReferenceKind("resting"), false, "A ruleset policy for timed recovery. Without it, named tracks restore immediately as before."),
            new("periods", new IntegerKind(), false, "With resting, how many whole periods to attempt; required and positive."),
            new("wandering", new ObjectKind(
            [
                new("when", Guard, true, "Checked once per attempted period; may roll dice. If true, that period grants no recovery, rest stops and the event runs."),
                new("event", new ReferenceKind("event"), true, "The combat event for the wandering encounter, including its outcome chains."),
            ]), false, "A wandering encounter check during timed rest. The attempted period still advances time."),
            new("ambush", new ObjectKind(
            [
                new("chance", new NumberKind(), true, "Probability (0 to 1) of a camp ambush interrupting rest (checked once on immediate rest, or once per period during timed rest)."),
                new("encounter", new ReferenceKind("encounter"), true, "The ambushing encounter."),
                new("combat", new ReferenceKind("combat"), false, "Combat ruleset to use; omit when the ruleset declares a single combat."),
                new("text", new TextKind(), false, "Optional narration printed when the ambush interrupts rest."),
                new("on_win", new ReferenceKind("event"), false, "Optional event chained after winning the ambush."),
                new("on_lose", new ReferenceKind("event"), false, "Optional event chained after losing the ambush."),
                new("on_flee", new ReferenceKind("event"), false, "Optional event chained after fleeing the ambush."),
            ]), false, "Optional camp ambush encounter (works on both immediate and timed rest). When triggered, rest stops without recovery and combat begins."),
            new("prepare", new BooleanKind(), false, "If true, characters also prepare their memorised spells again (for classes with prepares_spells). Without it, prepared spells already cast stay spent."),
            Next,
        ],
        """{ "type": "event", "id": "camp", "kind": "rest", "text": "You rest and pray.", "tracks": ["classic:spells_1"], "resting": "classic:natural", "periods": 1 }""");

    public static IReadOnlyList<DefinitionType> All { get; } = [Text, Perception, Check, Effect, Menu, Ask, Combat, Set, Open, MoveActor, Branch, Teleport, Treasure, Rest, Experience, Give, Take, Pay, Milestone, Improve, SpellReward, Shop, Temple, Training, Tavern, Vault, Join, Dismiss, End];

    public static DefinitionType? Find(string name) => All.FirstOrDefault(kind => kind.Name == name);
}
