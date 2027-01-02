using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;

namespace RustyTales.Core.Definitions;

/// <summary>
/// The fixed vocabulary of operations: the only ways rules data changes
/// combat state. Actions and conditions choose and combine them; modules
/// can't define new ones.
/// </summary>
public static class OperationTypes
{
    /// <summary>Roots for operation expressions; the containing field adds or removes some.</summary>
    public const Roots ActionRoots = Roots.Self | Roots.Target | Roots.Use | Roots.Combat | Roots.Spell | Roots.Item;

    private static readonly Field To = new("to", new EnumKind(["target", "self"]), false, "Who it happens to: the action's target (the default) or the creature acting.");

    private static readonly Field TargetMember = new("member", new TextKind(), false, "Optional single-member target: \"selected\", \"random\", \"first_eligible\", a 1-based party slot, or an explicit character ID.");

    private static readonly Field OnTrack = new("track", new ReferenceKind("track"), false, "The track it acts on; without it, the combat definition's track.");

    private static readonly Field ResourceTrack = new("track", new ReferenceKind("track"), true, "The resource track to spend or alter.");

    private static readonly Field SilentOp = new(
        "silent",
        new BooleanKind(),
        false,
        "When true, keeps the resulting fact out of ordinary player text (it stays in traces and verbose output).");

    public static DefinitionType Damage { get; } = new(
        "damage",
        "Lowers a track (hit points unless it names another), never below the track's minimum.",
        [
            new("amount", new ExpressionKind(ExprType.Number, ActionRoots), true, "How much it goes down; below 0 counts as 0."),
            new("damage_type", new TextKind(), false, $"Optional damage type tag ({DefinitionIds.FormatDescription}, other than \"all\"), such as \"fire\", \"cold\", \"physical\" or \"poison\". When set, the target's matching damage_type modifiers (and \"all\" modifiers) adjust the damage before it lowers the track."),
            OnTrack,
            TargetMember,
            To,
            SilentOp,
        ],
        """{ "op": "damage", "amount": "use.damage + self.str_damage", "damage_type": "physical" }""");

    public static DefinitionType Heal { get; } = new(
        "heal",
        "Raises a track (hit points unless it names another), never above its restore cap (normally its maximum).",
        [
            new("amount", new ExpressionKind(ExprType.Number, ActionRoots), true, "How much it goes up; below 0 counts as 0."),
            OnTrack,
            TargetMember,
            To,
            SilentOp,
        ],
        """{ "op": "heal", "amount": "1d8" }""");

    public static DefinitionType Kill { get; } = new(
        "kill",
        "Kills a creature outright, whatever its tracks say: it is down and past healing until a revive operation. Raises character.died with its ID.",
        [
            TargetMember,
            To,
            SilentOp,
        ],
        """{ "op": "kill" }""");

    public static DefinitionType Revive { get; } = new(
        "revive",
        "Brings a dead creature back, with a track (the combat's unless it names another) raised to at least an amount. It does nothing to one that isn't dead, and doesn't give back what was taken from its body. A creature revived with too little to stand is still down. When the combat's dead rule reads something that lasts, such as a condition, remove that first, or it dies again at once.",
        [
            new("amount", new ExpressionKind(ExprType.Number, ActionRoots), false, "What the track is raised to when it is lower, up to its cap; without it, 1."),
            OnTrack,
            TargetMember,
            To,
            SilentOp,
        ],
        """{ "op": "revive", "amount": "self.level" }""");

    public static DefinitionType SetAttitude { get; } = new(
        "set_attitude",
        "Gives a creature an attitude of its own toward someone, which comes before what its party and faction say. It goes one way, is saved with the creature, and decides whom it goes after and whom its foes-only actions hit. For example, a charm makes its target friendly \"toward\": \"self\".",
        [
            new("toward", new Characters.AttitudeTowardKind(Self: true), true, "Whom it is toward."),
            new("attitude", new EnumKind([.. Characters.Attitudes.Names, Characters.Attitudes.None]), true, "How it feels now; none forgets the attitude of its own, so its party and faction decide again."),
            new("reason", new TextKind(), false, "Why, for scripts and people to read."),
            TargetMember,
            To,
        ],
        """{ "op": "set_attitude", "toward": "party", "attitude": "neutral", "reason": "they paid the toll" }""");

    public static DefinitionType SetTrack { get; } = new(
        "set_track",
        "Sets a track (hit points unless it names another) directly to an expression value, clamped to the track's floor and restore cap.",
        [
            new("value", new ExpressionKind(ExprType.Number, ActionRoots), true, "Target numeric value expression."),
            OnTrack,
            TargetMember,
            To,
            SilentOp,
        ],
        """{ "op": "set_track", "track": "hp", "value": "10" }""");

    public static DefinitionType ApplyCondition { get; } = new(
        "apply_condition",
        "Gives a creature a condition, optionally for a number of rounds. Applying one it already has restarts its duration.",
        [
            new("condition", new ReferenceKind("condition"), true, "The condition."),
            new("values", new MapKind(new TextKind(), new ExpressionKind(ExprType.Number, ActionRoots)), false, "Values for the condition's declared values, worked out now, for example { \"amount\": \"1d6\" }; the rest keep their defaults."),
            new("rounds", new ExpressionKind(ExprType.Number, ActionRoots), false, "Rounds it lasts, counted at the end of each of the holder's turns, so 1 covers its next turn. They are also a timer on the game clock, at the combat's round_seconds each: it ends the condition once the holder takes no more turns, as when the fight is over or it is down, and outside a turn-based fight. Without it, it lasts until removed."),
            new("duration_ms", new ExpressionKind(ExprType.Number, ActionRoots), false, "Game-clock milliseconds it lasts, outside turn-based fights (a tactical hit, an event, an item, a spell): it ends when the campaign clock reaches it, in a real-time or stepped area, and takes the place of the owner's duration_days or duration_steps. A turn-based action uses rounds instead."),
            TargetMember,
            To,
        ],
        """{ "op": "apply_condition", "condition": "blessed", "rounds": "6" }""");

    public static DefinitionType RemoveCondition { get; } = new(
        "remove_condition",
        "Ends a condition.",
        [
            new("condition", new ReferenceKind("condition"), true, "The condition."),
            TargetMember,
            To,
        ],
        """{ "op": "remove_condition", "condition": "asleep" }""");

    public static DefinitionType Check { get; } = new(
        "check",
        "Makes another check, such as a target's active defence, and runs the operations for its outcome. Its operations may read check for this check.",
        [
            new("check", new ReferenceKind("check"), true, "The check to make."),
            new("by", new EnumKind(["target", "self"]), false, "Who rolls it: the action's target (the default) or the creature acting; the other one is the check's target."),
            new("bonus", new ExpressionKind(ExprType.Number, ActionRoots), false, "Added to the roll with the modifiers, for example \"2\" for a charge."),
            new("outcomes", new MapKind(new TextKind(), new ListKind(new OperationKind(ActionRoots | Roots.Check))), true, "Operations for each outcome tier: success, failure or one of the check's tiers. They read this check as check, and when this check is made in another check's outcomes, that one as outer."),
            TargetMember,
        ],
        """{ "op": "check", "check": "parry", "outcomes": { "failure": [ { "op": "damage", "amount": "use.damage" } ] } }""");

    public static DefinitionType If { get; } = new(
        "if",
        "Runs operations when a boolean holds, and others when it doesn't.",
        [
            new("when", new ExpressionKind(ExprType.Boolean, ActionRoots), true, "The test, for example \"target.condition.prone\"."),
            new("then", new ListKind(new OperationKind(ActionRoots)), true, "Operations when it holds."),
            new("else", new ListKind(new OperationKind(ActionRoots)), false, "Operations when it doesn't."),
            TargetMember,
        ],
        """{ "op": "if", "when": "target.condition.prone", "then": [ { "op": "damage", "amount": "use.damage * 2" } ], "else": [ { "op": "damage", "amount": "use.damage" } ] }""");

    public static DefinitionType Move { get; } = new(
        "move",
        "Moves the creature acting on the combat field, cell by cell, toward its target the cheapest way round obstacles (stopping once within reach and in sight) or away from it. Creatures still fighting and impassable terrain block cells. In a fight without a field it does nothing.",
        [
            new("distance", new ExpressionKind(ExprType.Number, ActionRoots), true, "Most movement to spend: 1 a cell, or the terrain's cost to enter. For example \"floor(self.speed / 5)\"."),
            new("toward", new EnumKind(["target", "away"]), false, "Toward the action's target (the default) or away from it."),
            new("within", new ExpressionKind(ExprType.Number, ActionRoots), false, "Moving toward: stop once the target is this close and in sight, for example \"use.range\" to close only to shooting range; without it, 1 (adjacent)."),
            new("escape", new BooleanKind(), false, "Moving away: a creature with nowhere further to go at the field's edge (or in a fight without a field, at once) flees the fight. It is out of it but not felled, so its side gets no experience for it. Without it, false."),
            new("provokes", new BooleanKind(), false, "Whether stepping out of an enemy's reach sets off its leaves_reach reactions (a free blow at a fleeing foe); false for a careful withdrawal such as a fighting retreat. Without it, true."),
            new("beyond", new ExpressionKind(ExprType.Number, ActionRoots), false, "Moving away: stop once at least this far, for example \"3\" to keep out of a charge; without it, use the whole distance."),
        ],
        """{ "op": "move", "distance": "floor(self.speed / 5)" }""");

    public static DefinitionType Flee { get; } = new(
        "flee",
        "Takes the target (or acting creature when to is \"self\" or omitted) out of the fight without felling it. When its side has no one left, the campaign gets the combat event's on_flee chain (or victory when enemy_flee_wins is true).",
        [
            To,
        ],
        """{ "op": "flee", "to": "target" }""");

    public static DefinitionType GrantBudget { get; } = new(
        "grant_budget",
        "Adds to a creature's named budget for its current turn after spending a resource track. This is the data hook for effects such as Action Surge or Quickened.",
        [
            new("budget", new TextKind(), true, "The combat budget ID to add to."),
            new("amount", new ExpressionKind(ExprType.Number, ActionRoots), true, "How much budget to add, rounded down."),
            ResourceTrack,
            new("spend", new ExpressionKind(ExprType.Number, ActionRoots), true, "How much of the resource track to spend."),
            To,
        ],
        """{ "op": "grant_budget", "budget": "action", "amount": "1", "track": "action_surge", "spend": "1", "to": "self" }""");

    public static DefinitionType ReduceDamage { get; } = new(
        "reduce_damage",
        "Reduces the pending damage currently being applied to a creature by an amount, or keeps a fraction of it. A shield track may also take the remaining damage. It is valid only from a reaction triggered by hit.",
        [
            new("amount", new ExpressionKind(ExprType.Number, ActionRoots), false, "A flat amount to subtract from pending damage."),
            new("fraction", new ExpressionKind(ExprType.Number, ActionRoots), false, "The fraction of pending damage that remains, from 0 to 1; for example 0.5 halves it."),
            new("shield_track", new ReferenceKind("track"), false, "A track holding shield hit points; after the reduction, the remaining pending damage is removed from this track too."),
            To,
        ],
        """{ "op": "reduce_damage", "amount": "self.shield_hardness", "shield_track": "shield_points", "to": "self" }""");

    public static DefinitionType Identify { get; } = new(
        "identify",
        "Identifies unidentified items carried or equipped by the recipient (and in a shared pack, if any). Valid in non-combat effects, temple services, consumable uses and field spells.",
        [
            TargetMember,
            To,
        ],
        """{ "op": "identify" }""");

    public static DefinitionType Uncurse { get; } = new(
        "uncurse",
        "Removes curses from equipped and carried items on the recipient (and in a shared pack, if any), allowing cursed gear to be unequipped. Valid in non-combat effects, temple services, consumable uses and field spells.",
        [
            TargetMember,
            To,
        ],
        """{ "op": "uncurse" }""");

    public static DefinitionType SetItemState { get; } = new(
        "set_item_state",
        "Sets one state value of an item copy: the implicit copy used/worn in an item's use/each_step/each_turn/commit operations, or an explicit copy addressed by opaque place (EntityPlace key from pack/party/items_in/shop_offers), slot, pack_index, or item in campaign/script operations. A copy whose item doesn't carry the key is left as it is; a copy the use consumed has none to set.",
        [
            new("state", new TextKind(), true, "The key: identified, cursed, charges or a declared item_state (`tales schema item_state`)."),
            new("value", new ExpressionKind(null, Roots.Item), true, "Its new value, of the key's type; may read item.state.<key> for the copy as it stands, for example \"item.state.fuel - 1\"."),
            new("place", new TextKind(), false, "Optional opaque EntityPlace key (returned by pack/party/items_in/shop_offers; re-read after moving) targeting one exact item copy in any holder (pack, worn, object container, actor inventory, floor, or vault)."),
            new("slot", new TextKind(), false, "Optional equipped slot ID or item kind (for example \"weapon\" or \"armor\") to target when not running inside an item's own operations."),
            new("pack_index", new IntegerKind(), false, "Optional 0-based index into the party's shared pack or recipient's pack to target."),
            new("item", new ReferenceKind("item"), false, "Optional item definition ID to locate the first equipped or carried copy of."),
            To,
        ],
        """{ "op": "set_item_state", "slot": "weapon", "state": "wear", "value": "item.state.wear - 1" }""");

    public static DefinitionType Summon { get; } = new(
        "summon",
        "The acting creature calls up characters. In a turn-based fight they join its side, and leave with the fight unless lasts_ms gives them longer. Anywhere else they stand beside it, bound to it: they follow it, take its faction if they have none, and join its fights.",
        [
            new("character", new ReferenceKind("character"), true, "The character definition to summon."),
            new("count", new ExpressionKind(ExprType.Number, ActionRoots), false, "How many to summon (whole number >= 0); without it, 1."),
            new("chance", new ExpressionKind(ExprType.Number, ActionRoots), false, "Optional probability from 0 to 1 that reinforcements answer the call; without it, 1."),
            new("group", new EnumKind(["same", "new"]), false, "Whether summoned characters join the summoner's group (\"same\", the default) or form a new group on the same side (\"new\")."),
            new("row", new IntegerKind(), false, "The line (1 the leading line, at least 1) summoned characters stand on in a fight on boards (see the combat's board_width); without it, the summoner's line for group \"same\", else a new line behind the side's deepest."),
            new("lasts_ms", new ExpressionKind(ExprType.Number, ActionRoots), false, "How long they stay, in milliseconds of game time. They then outlive a fight they were called up in, bound to the summoner. Without it, they stay as long as the fight, or for good outside one."),
            Domains.TemporaryCapability.Items,
        ],
        """{ "op": "summon", "character": "imp", "count": "1d2", "chance": "0.5", "lasts_ms": "60000", "items": "vanish" }""");

    public static DefinitionType IdentifyEnemies { get; } = new(
        "identify_enemies",
        "Reveals the true identities and figures of unidentified enemy groups in combat (for example Latumapic or character lore checks).",
        [
            new("scope", new EnumKind(["target", "group", "all"]), false, "Which enemies to reveal: the target's group (\"group\", the default), only the target (\"target\"), or every enemy in the fight (\"all\")."),
        ],
        """{ "op": "identify_enemies", "scope": "all" }""");

    public static DefinitionType AlterStat { get; } = new(
        "alter_stat",
        "Permanently adjusts an attribute (clamped to its [min, max]), a track maximum (max_<track>), a numeric derived stat bonus, or character age.",
        [
            new("stat", new TextKind(), true, "The stat to alter: an attribute ID, a numeric derived stat ID, \"max_<track>\", or \"age\"."),
            new("amount", new ExpressionKind(ExprType.Number, ActionRoots), true, "Amount added to the stat; negative values lower it."),
            TargetMember,
            To,
            SilentOp,
        ],
        """{ "op": "alter_stat", "stat": "vit", "amount": "-1", "to": "self" }""");

    public static DefinitionType AlterLevel { get; } = new(
        "alter_level",
        "Gives a character levels for good, or takes them (for example undead level drain), with the level track, its choices and its experience to match. A level that needs a choice is taken as the character's progression.plan has it; one of the player's waits for the player to choose. Without levels of its own, the level it acts at changes.",
        [
            new("amount", new ExpressionKind(ExprType.Number, ActionRoots), true, "Whole-number level change: \"1\" gives a level, \"-1\" or \"-1d2\" drains."),
            TargetMember,
            To,
        ],
        """{ "op": "alter_level", "amount": "-1" }""");

    public static DefinitionType AdvanceTime { get; } = new(
        "advance_time",
        "Jumps the unified campaign game clock forward by minutes, hours, and/or days, notifying all clock-observing domains, timers, and buff expiries.",
        [
            new("minutes", new ExpressionKind(ExprType.Number, ActionRoots), false, "Game minutes to advance."),
            new("hours", new ExpressionKind(ExprType.Number, ActionRoots), false, "Game hours to advance."),
            new("days", new ExpressionKind(ExprType.Number, ActionRoots), false, "Game days to advance."),
            new("reason", new TextKind(), false, "Optional reason string (default \"event\")."),
        ],
        """{ "op": "advance_time", "hours": "4", "reason": "rest" }""");

    public static DefinitionType JournalEntry { get; } = new(
        "journal_entry",
        "Appends a timestamped entry to the campaign's persistent dated journal/history log.",
        [
            new("text", new TextKind(), true, "The journal/history entry text."),
            new("category", new TextKind(), false, "Optional category label (default \"history\")."),
            new("title", new TextKind(), false, "Optional short heading."),
        ],
        """{ "op": "journal_entry", "category": "milestone", "title": "Gate Opened", "text": "Unsealed the eastern watchtower." }""");

    public static DefinitionType PlaceField { get; } = new(
        "place_field",
        "Places a persistent hazard or barrier field on one or more cells of the combat grid for a number of rounds. Affects combatants entering, starting a round in, or starting/ending their turn in covered cells, and may block movement or line of sight.",
        [
            new("kind", new TextKind(), true, "Author-defined field kind identifier (for example \"fire\", \"poison\", \"sleep\", \"energy\")."),
            new("name", new TextKind(), false, "Optional display name for combat logs and UI; defaults to kind."),
            new("rounds", new ExpressionKind(ExprType.Number, ActionRoots), true, "How many full subsequent rounds the field persists (whole number >= 1)."),
            new("at", new EnumKind(["target", "self"]), false, "Which combatant's cell anchors the field: \"target\" (the default) or \"self\"."),
            new("radius", new ExpressionKind(ExprType.Number, ActionRoots), false, "Grid radius around the anchor cell (default 0 for the anchor cell only)."),
            new("shape", new EnumKind(["square", "cross", "line"]), false, "Area shape around the anchor cell: \"square\" (Chebyshev, the default), \"cross\" (Manhattan), or \"line\" (perpendicular/straight line of 2*radius+1 cells)."),
            new("cells", new ListKind(new ListKind(new IntegerKind())), false, "Optional explicit relative [dx, dy] offsets from the anchor cell, replacing radius/shape."),
            new("blocks_movement", new BooleanKind(), false, "Whether the field blocks combatants from moving into its cells (default false)."),
            new("blocks_sight", new BooleanKind(), false, "Whether the field blocks line of sight through its cells (default false)."),
            new("affects", new EnumKind(["all", "enemies", "allies"]), false, "Which combatants relative to the caster's side are affected: \"all\" (the default), \"enemies\", or \"allies\"."),
            new("replace", new BooleanKind(), false, "Whether placing this field clears overlapping cells of earlier fields (default true)."),
            new("apply_on_place", new BooleanKind(), false, "Whether on_enter operations also trigger immediately on standing occupants when placed (default false)."),
            new("on_enter", new ListKind(new OperationKind(ActionRoots)), false, "Combat operations run when a matching combatant enters a covered cell (target is the entering combatant)."),
            new("on_round_start", new ListKind(new OperationKind(ActionRoots)), false, "Combat operations run at the start of each round on matching standing combatants in covered cells."),
            new("on_turn_start", new ListKind(new OperationKind(ActionRoots)), false, "Combat operations run at the start of a matching combatant's turn while standing in a covered cell."),
            new("on_turn_end", new ListKind(new OperationKind(ActionRoots)), false, "Combat operations run at the end of a matching combatant's turn while standing in a covered cell."),
            new("color", new TextKind(), false, "Optional CSS hex color hint for tactical overlay rendering (for example \"#ff6622\")."),
            new("fx", new TextKind(), false, "Optional visual FX cue ID."),
        ],
        """{ "op": "place_field", "kind": "fire", "name": "Fire Field", "rounds": "3", "radius": "1", "on_enter": [ { "op": "damage", "amount": "1d6", "damage_type": "fire" } ], "on_round_start": [ { "op": "damage", "amount": "1d6", "damage_type": "fire" } ] }""");

    public static DefinitionType DispelField { get; } = new(
        "dispel_field",
        "Removes persistent combat fields matching optional kind, area, and owner-side filters. Succeeds cleanly as a no-op when no matching field is present.",
        [
            new("kind", new TextKind(), false, "Optional field kind to remove; without it, removes fields of any kind."),
            new("at", new EnumKind(["target", "self"]), false, "Anchor combatant for area dispels: \"target\" (the default) or \"self\"."),
            new("radius", new ExpressionKind(ExprType.Number, ActionRoots), false, "Chebyshev radius around the anchor cell to clear (default 0). Ignored when all is true."),
            new("all", new BooleanKind(), false, "When true, clears matching fields across the entire battlefield (default false)."),
            new("owner_side", new EnumKind(["any", "enemy", "ally"]), false, "Optional filter by the field owner's side relative to the caster: \"any\" (the default), \"enemy\", or \"ally\"."),
        ],
        """{ "op": "dispel_field", "radius": "2" }""");

    public static DefinitionType ResistSave { get; } = new(
        "resist_save",
        "Generic combat resistance/save test keyed by an effect/status tag. Compares a roll against threshold (and optional full_threshold), supports full, partial (reduced dice_count or scaled amount), and full-resist (no effect) outcomes, and runs matching branch operations or automatic scaled damage.",
        [
            new("effect", new TextKind(), true, "Ruleset-defined effect or resistance key (for example \"fire\", \"mental\", \"poison\", \"sleep\", \"death\")."),
            new("threshold", new ExpressionKind(ExprType.Number, ActionRoots), true, "Resistance/save threshold expression (for example \"target.resist_fire + target.combat_effect.fire_ward * 10\")."),
            new("full_threshold", new ExpressionKind(ExprType.Number, ActionRoots), false, "Optional stronger threshold for full negation (outcome \"resist\" with 0 magnitude). When omitted, passing threshold yields \"partial\" when partial_scale or on_partial is configured, else \"resist\"."),
            new("roll", new ExpressionKind(ExprType.Number, ActionRoots), false, "Save roll expression compared against threshold (default \"1d100\")."),
            new("direction", new EnumKind(["under_or_equal", "over_or_equal"]), false, "Whether rolling <= threshold resists (\"under_or_equal\", default, e.g. percentile saves) or >= threshold resists (\"over_or_equal\", e.g. d20 saves)."),
            new("dice_count", new ExpressionKind(ExprType.Number, ActionRoots), false, "Optional number of dice rolled for magnitude (for example \"spell.power\"); on partial save, dice count is scaled by partial_scale before rolling."),
            new("dice_sides", new ExpressionKind(ExprType.Number, ActionRoots), false, "Die size when dice_count is set (for example \"6\" for d6)."),
            new("bonus", new ExpressionKind(ExprType.Number, ActionRoots), false, "Optional flat bonus added to rolled magnitude (scaled on partial save when using dice_count/amount; default 0)."),
            new("amount", new ExpressionKind(ExprType.Number, ActionRoots), false, "Optional direct numeric magnitude expression (alternative to dice_count/dice_sides)."),
            new("partial_scale", new ExpressionKind(ExprType.Number, ActionRoots), false, "Multiplier applied to dice_count or amount on a partial save (default 0.5; rounded down, at least 1 when full magnitude/dice > 0 and scale > 0)."),
            new("damage_type", new TextKind(), false, "Optional damage type tag when applying automatic damage from dice_count/amount."),
            OnTrack,
            new("on_full", new ListKind(new OperationKind(ActionRoots | Roots.Check)), false, "Operations run when the target fails to resist (full effect). check.outcome is \"full\", check.total is the save roll, check.target is threshold, check.margin is the resulting magnitude."),
            new("on_partial", new ListKind(new OperationKind(ActionRoots | Roots.Check)), false, "Operations run on partial resistance (reduced dice/amount). check.outcome is \"partial\", check.margin is the reduced magnitude."),
            new("on_resist", new ListKind(new OperationKind(ActionRoots | Roots.Check)), false, "Operations run on full resistance (negated). check.outcome is \"resist\", check.margin is 0."),
            To,
        ],
        """{ "op": "resist_save", "effect": "fire", "threshold": "target.resist_fire", "full_threshold": "target.resist_fire / 2", "dice_count": "spell.power * 2", "dice_sides": "6", "partial_scale": "0.5", "damage_type": "fire" }""");

    public static DefinitionType ApplyCombatEffect { get; } = new(
        "apply_combat_effect",
        "Applies a first-class timed combat effect (ward, cloud, barrier, aura, or countdown) scoped to the battlefield, a side, a combat group, or a single combatant. Persists across mid-combat saves, ticks on the combat schedule (round start, scheduled tick, or round end), runs optional on_tick operations and raises combat.effect_tick, and is readable via target.combat_effect.<tag> and combat_effects().",
        [
            new("kind", new TextKind(), true, "Ruleset-defined effect category (for example \"ward\", \"cloud\", \"barrier\", \"aura\", \"countdown\")."),
            new("tag", new TextKind(), true, "Ruleset-defined effect identifier tag (for example \"magic_screen\", \"poison_cloud\", \"fire_shield\")."),
            new("name", new TextKind(), false, "Optional display name for combat logs and queries (defaults to tag)."),
            new("scope", new EnumKind(["battlefield", "side", "group", "actor"]), true, "Who this timed effect covers: \"battlefield\", \"side\" (target's side), \"group\" (target's side + group), or \"actor\" (target combatant)."),
            new("power", new ExpressionKind(ExprType.Number, ActionRoots), false, "Numeric potency/strength expression (default \"spell.power\" or 1)."),
            new("rounds", new ExpressionKind(ExprType.Number, ActionRoots), true, "Duration in rounds (>= 1)."),
            new("tick_at", new ExpressionKind(ExprType.Number, ActionRoots), false, "Optional tick number on the action_slots timeline when this effect ticks each round."),
            new("tick_phase", new EnumKind(["round_start", "round_end", "tick"]), false, "When this effect ticks each round: \"tick\" (default when tick_at is set), \"round_start\", or \"round_end\" (default when tick_at is omitted)."),
            new("decay", new ExpressionKind(ExprType.Number, ActionRoots), false, "Optional power reduction applied after each tick/round (default 0; effect expires early if decay > 0 reduces power to <= 0)."),
            new("stack", new EnumKind(["replace", "max", "add", "separate"]), false, "How applying the same (tag, scope, target) combines with an existing effect: \"replace\" (default), \"max\" (keep highest power/rounds), \"add\" (add power and refresh rounds), or \"separate\" (coexist as distinct instance)."),
            new("on_tick", new ListKind(new OperationKind(ActionRoots)), false, "Optional combat operations run on every living combatant inside this effect's scope whenever it ticks (self is the effect's creator, target is each affected combatant)."),
            To,
        ],
        """{ "op": "apply_combat_effect", "kind": "cloud", "tag": "poison_cloud", "name": "Poison Cloud", "scope": "group", "power": "spell.power", "rounds": "3", "tick_at": "50", "on_tick": [ { "op": "resist_save", "effect": "poison", "threshold": "target.resist_poison", "dice_count": "1", "dice_sides": "6", "damage_type": "poison" } ] }""");

    public static DefinitionType RemoveCombatEffect { get; } = new(
        "remove_combat_effect",
        "Removes active timed combat effects matching optional tag, kind, and scope/target filters (useful for dispels, ward breaks, and clearing clouds).",
        [
            new("tag", new TextKind(), false, "Optional effect tag filter."),
            new("kind", new TextKind(), false, "Optional effect kind filter."),
            new("scope", new EnumKind(["any", "battlefield", "side", "group", "actor"]), false, "Optional scope filter (default \"any\")."),
            To,
        ],
        """{ "op": "remove_combat_effect", "kind": "ward", "scope": "side" }""");

    public static DefinitionType SwitchSide { get; } = new(
        "switch_side",
        "Temporarily or permanently switches a combatant's active side in combat (for example mind control / charm), updating targeting and AI behavior while preserving original side membership for rewards and party sync.",
        [
            new("side", new EnumKind(["actor", "opposite", "original"]), false, "Target side: the caster's current side (\"actor\", the default), the opposing side (\"opposite\"), or the combatant's original side (\"original\")."),
            new("rounds", new ExpressionKind(ExprType.Number, ActionRoots), false, "Number of the target's turns the switch lasts before reverting; without it, persists until reverted or combat ends."),
            new("controller", new EnumKind(["automatic", "manual", "inherit"]), false, "Controller mode while side-switched: \"automatic\" (the default), \"manual\", or \"inherit\" (keep current)."),
            To,
        ],
        """{ "op": "switch_side", "side": "actor", "rounds": "3" }""");

    public static DefinitionType Transform { get; } = new(
        "transform",
        "Transforms a combatant into another character definition (replacing actions, reactions, and stats according to the chosen track mode), optionally reverting after a number of rounds or when revert is true.",
        [
            new("character", new ReferenceKind("character"), false, "The character definition to transform into. Required unless revert is true."),
            new("revert", new BooleanKind(), false, "When true, reverts an active transformation back to the combatant's original form (default false)."),
            new("rounds", new ExpressionKind(ExprType.Number, ActionRoots), false, "Number of the target's turns the transformation lasts before reverting; without it, persists for the rest of combat."),
            new("tracks", new EnumKind(["replace", "keep", "scale"]), false, "How tracks (such as hit points) transfer: \"replace\" adopts the new form's tracks (default), \"keep\" keeps current values, \"scale\" preserves the current/max ratio."),
            new("keep_conditions", new BooleanKind(), false, "Whether existing conditions remain on the transformed combatant (default true)."),
            To,
        ],
        """{ "op": "transform", "character": "slime", "rounds": "4", "tracks": "replace" }""");

    public static DefinitionType TimeStop { get; } = new(
        "time_stop",
        "Freezes other combatants in combat for a number of rounds so their turns and turn-based condition ticks are skipped without corrupting turn order.",
        [
            new("rounds", new ExpressionKind(ExprType.Number, ActionRoots), false, "Number of turn cycles time remains stopped (whole number >= 1). Required unless clear is true."),
            new("affects", new EnumKind(["others", "enemies"]), false, "Who is frozen: everyone except the caster (\"others\", the default) or only opposing sides (\"enemies\")."),
            new("clear", new BooleanKind(), false, "When true, ends an active time stop immediately (default false)."),
        ],
        """{ "op": "time_stop", "rounds": "2", "affects": "others" }""");

    public static DefinitionType SetLighting { get; } = new(
        "set_lighting",
        "Applies or clears a global lighting override (for example magical darkness, eclipse, or bright illumination) in combat or exploration, with duration and save/load support.",
        [
            new("name", new TextKind(), false, "Optional label for combat/exploration logs and UI (for example \"Eclipse\")."),
            new("ambient", new ExpressionKind(ExprType.Number, ActionRoots), false, "Ambient light level from 0 to 1."),
            new("tint", new TextKind(), false, "Optional CSS hex color tint (for example \"#1a1030\")."),
            new("darkness", new BooleanKind(), false, "When true, forces darkness (requiring light or infravision to see)."),
            new("light_radius", new ExpressionKind(ExprType.Number, ActionRoots), false, "Optional visibility radius override in grid cells."),
            new("sun", new ExpressionKind(ExprType.Number, ActionRoots), false, "Optional sun intensity override (for example 0 during an eclipse)."),
            new("rounds", new ExpressionKind(ExprType.Number, ActionRoots), false, "Duration in combat rounds (combat only); omit to last until cleared or combat ends."),
            new("duration_steps", new ExpressionKind(ExprType.Number, ActionRoots), false, "Duration in exploration steps (non-combat)."),
            new("duration_ms", new ExpressionKind(ExprType.Number, ActionRoots), false, "Duration in game-clock milliseconds (non-combat)."),
            new("clear", new BooleanKind(), false, "When true, removes any active global lighting override and restores normal lighting (default false)."),
        ],
        """{ "op": "set_lighting", "name": "Eclipse", "ambient": "0.05", "tint": "#1a1030", "darkness": true, "sun": "0", "rounds": "4" }""");

    public static DefinitionType SetLock { get; } = new(
        "set_lock",
        "Locks or unlocks a targeted door, container, or map object (persisted in saves).",
        [
            new("locked", new BooleanKind(), true, "True to lock the target, false to unlock it."),
        ],
        """{ "op": "set_lock", "locked": false }""");

    public static DefinitionType DetectTrap { get; } = new(
        "detect_trap",
        "Reveals armed traps on a targeted door/object or across nearby doors and objects within a radius.",
        [
            new("radius", new ExpressionKind(ExprType.Number, ActionRoots), false, "Search radius in grid cells when scanning around the party (default 2)."),
        ],
        """{ "op": "detect_trap", "radius": "3" }""");

    public static DefinitionType SetTrap { get; } = new(
        "set_trap",
        "Arms a trap on a targeted door or map object that triggers when opened or disturbed.",
        [
            new("damage", new ExpressionKind(ExprType.Number, ActionRoots), false, "Optional damage expression dealt when the trap springs (default \"1d6\")."),
            new("track", new ReferenceKind("track"), false, "Optional track lowered by trap damage (defaults to the first hit-point/primary track)."),
            new("text", new TextKind(), false, "Optional narration emitted when the trap springs."),
            new("disarm_dc", new IntegerKind(), false, "Optional disarm difficulty hint."),
        ],
        """{ "op": "set_trap", "damage": "2d4", "text": "A magical snare snaps shut!" }""");

    public static DefinitionType DisarmTrap { get; } = new(
        "disarm_trap",
        "Disarms an armed trap on a targeted door or map object, optionally gated by a skill check.",
        [
            new("check", new ReferenceKind("check"), false, "Optional check required to disarm; without it, disarms automatically (for example magic Untrap)."),
        ],
        """{ "op": "disarm_trap" }""");

    public static DefinitionType SetObjectState { get; } = new(
        "set_object_state",
        "Sets or clears a named state, owner, blocking flag, sprite, or tag on a targeted or named map/board object (for example \"lit\": true for Ignite, \"owner\": \"'party'\", or \"sprite\"/\"add_tag\" on board pieces).",
        [
            new("object", new TextKind(), false, "Optional map/board object ID in the current area when not using a spell world target."),
            new("id", new TextKind(), false, "Alias for \"object\": target board object ID."),
            new("area", new TextKind(), false, "Optional area ID (defaults to current area)."),
            new("state", new TextKind(), false, "Optional state key to set (for example \"lit\", \"burning\", \"locked\", \"owner\", or a custom key)."),
            new("value", new ExpressionKind(null, ActionRoots), false, "New boolean, numeric, or string value for \"state\" (omit to clear)."),
            new("sprite", new TextKind(), false, "Optional new asset qualified ID overriding the object's rendered sprite."),
            new("kind", new TextKind(), false, "Optional new board object kind (mutates the object's kind in place without losing its ID or state)."),
            new("name", new TextKind(), false, "Optional new display name for this board object."),
            new("blocking", new BooleanKind(), false, "Optional blocking override for this board object."),
            new("movable", new BooleanKind(), false, "Optional movable override for this board object."),
            new("add_tag", new TextKind(), false, "Optional tag to add to this board object."),
            new("remove_tag", new TextKind(), false, "Optional tag to remove from this board object."),
        ],
        """{ "op": "set_object_state", "object": "crate_1", "state": "lit", "value": "true" }""");

    public static DefinitionType MoveObject { get; } = new(
        "move_object",
        "Moves a movable map or board object to explicit [x, y] coordinates or by direction and steps, respecting walls, bounds, and occupancy.",
        [
            new("object", new TextKind(), false, "Optional target object ID (when not using a spell world target)."),
            new("id", new TextKind(), false, "Alias for \"object\": target board object ID."),
            new("area", new TextKind(), false, "Optional area ID (defaults to current area)."),
            new("at", new ListKind(new IntegerKind(), 2), false, "Optional explicit destination [x, y]."),
            new("direction", new EnumKind(["toward", "away", "north", "south", "east", "west", "facing", "back", "left", "right"]), false, "Direction to move the object: \"toward\" caster (the default for telekinesis), \"away\", or a cardinal/relative direction."),
            new("steps", new ExpressionKind(ExprType.Number, ActionRoots), false, "Number of cells to move (default 1)."),
            new("check_collision", new BooleanKind(), false, "Whether to enforce walls, bounds, actors, and blocking object collision (default true)."),
        ],
        """{ "op": "move_object", "id": "crate_1", "direction": "east", "steps": "1" }""");

    public static DefinitionType SpawnObject { get; } = new(
        "spawn_object",
        "Creates a runtime grid board object at [x, y] with optional multi-cell footprint, blocking occupancy, sprite, tags, and custom state; persisted across saves.",
        [
            new("id", new TextKind(), false, "Optional stable object ID (auto-generated deterministically as obj_<n> when omitted)."),
            new("kind", new TextKind(), true, "Logical piece/object archetype ID (for example \"sapling\", \"crate\", or \"boulder\")."),
            new("name", new TextKind(), false, "Optional display name (defaults to kind)."),
            new("at", new ListKind(new IntegerKind(), 2), true, "Top-left anchor cell [x, y] in the area."),
            new("footprint", new ListKind(new IntegerKind(), 2), false, "Optional [width, height] cell footprint (default [1, 1])."),
            new("blocking", new BooleanKind(), false, "Whether the spawned object blocks party and actor movement (defaults to area.board.objects_block)."),
            new("movable", new BooleanKind(), false, "Whether the object can be moved or attached (default true)."),
            new("sprite", new TextKind(), false, "Optional asset qualified ID (module:id) rendered on the overhead grid."),
            new("tags", new ListKind(new TextKind()), false, "Optional list of tags for board queries, recipes, and scripts."),
            new("state", new MapKind(new TextKind(), new TextKind()), false, "Optional initial string key/value state."),
            new("force", new BooleanKind(), false, "If true, skips occupancy collision check on spawn (still checks map bounds)."),
            new("area", new TextKind(), false, "Optional target area ID (defaults to current area)."),
            new("behaviors", BehaviorAttachmentKinds.List, false, "Optional module behaviors attached to the new object, exactly as on an area object: [{ \"id\": \"<module>:<behavior>\", \"config\": { ... } }]; configs are checked against the behaviors' declarations."),
        ],
        """{ "op": "spawn_object", "kind": "sapling", "at": [3, 4], "blocking": true, "tags": ["plant"] }""");

    public static DefinitionType SetModifier { get; } = new(
        "set_modifier",
        "Sets a runtime modifier keyed by its source tag, saved with the game: scope \"stat\" adds value to a party member's stat (target: the stat ID) and \"check\" to a check's modifiers (target: the check ID), for one member or the whole party; \"price\", \"xp\" and \"loot\" scale shop prices, experience awards and currency awards campaign-wide, after their formula hooks (shop.price_multiplier, progression.xp_multiplier, loot.currency_multiplier). Setting the same source, scope, target/on (and member) again replaces the value.",
        [
            new("source", new TextKind(), true, "The source tag that owns the modifier (for example \"blessing\" or \"banker_guild\"); clear_modifier removes everything a source set."),
            new("scope", new EnumKind(["stat", "check", "price", "xp", "loot"]), true, "What it modifies."),
            new("target", new TextKind(), false, "stat or check scope: the stat ID or the check's qualified ID it modifies (required)."),
            new("member", new TextKind(), false, "stat or check scope: the party member's character ID; omit for every current member."),
            new("on", new TextKind(), false, "price, xp or loot scope: narrows it to one key; omit for all. price: \"buy\", \"sell\", an item or a shop event ID; xp: the award's source (\"experience\", \"combat\", ...); loot: a currency ID or the award's source (\"treasure\", \"loot_table\", \"corpse\", \"pickup\", \"tactics\")."),
            new("mode", new EnumKind(["multiply", "add"]), false, "price, xp or loot scope: \"multiply\" (default) scales the amount by value; \"add\" adds value after every multiplier. stat and check modifiers always add."),
            new("value", new NumberKind(), true, "The amount added, or the factor (nonnegative) a multiply modifier scales by."),
        ],
        """{ "op": "set_modifier", "source": "banker_guild", "scope": "loot", "value": 1.5 }""");

    public static DefinitionType ClearModifier { get; } = new(
        "clear_modifier",
        "Removes every runtime modifier a source tag set (optionally only one scope), from the campaign and from every party member.",
        [
            new("source", new TextKind(), true, "The source tag whose modifiers are removed."),
            new("scope", new EnumKind(["stat", "check", "price", "xp", "loot"]), false, "Only remove this scope's modifiers."),
        ],
        """{ "op": "clear_modifier", "source": "banker_guild" }""");

    public static DefinitionType DestroyObject { get; } = new(
        "destroy_object",
        "Removes an active static or runtime-spawned board object from the area (and detaches it if carried by the party).",
        [
            new("id", new TextKind(), true, "Object ID to remove."),
            new("area", new TextKind(), false, "Optional target area ID (defaults to current area)."),
        ],
        """{ "op": "destroy_object", "id": "obj_1" }""");

    public static DefinitionType SlideObject { get; } = new(
        "slide_object",
        "Detaches (if carried) and slides a board object along a cardinal direction until stopped by a wall, closed door, room edge, actor, party, another blocking object, or max_distance.",
        [
            new("id", new TextKind(), true, "Object ID to slide."),
            new("direction", new EnumKind(["north", "east", "south", "west", "facing", "back", "left", "right"]), true, "Slide direction."),
            new("max_distance", new IntegerKind(), false, "Optional maximum cells to travel (defaults to map extent)."),
            new("area", new TextKind(), false, "Optional target area ID (defaults to current area)."),
        ],
        """{ "op": "slide_object", "id": "crate_1", "direction": "north", "max_distance": 10 }""");

    public static DefinitionType AttachObject { get; } = new(
        "attach_object",
        "Attaches a movable board object to the party at a fixed relative offset [dx, dy] (defaults to its current offset from the party), moving atomically with the party and persisting across saves.",
        [
            new("id", new TextKind(), true, "Object ID to attach."),
            new("dx", new IntegerKind(), false, "Optional fixed X offset from party cell (defaults to object.x - party.x)."),
            new("dy", new IntegerKind(), false, "Optional fixed Y offset from party cell (defaults to object.y - party.y)."),
        ],
        """{ "op": "attach_object", "id": "crate_1" }""");

    public static DefinitionType DetachObject { get; } = new(
        "detach_object",
        "Detaches one party-attached board object by id, or all currently attached board objects when id is omitted.",
        [
            new("id", new TextKind(), false, "Optional object ID to detach (omitting detaches all carried objects)."),
        ],
        """{ "op": "detach_object" }""");

    public static DefinitionType SetObjectVisibility { get; } = new(
        "set_object_visibility",
        "Removes, hides, or reveals a targeted map object (for example Vanish or Reappear).",
        [
            new("action", new EnumKind(["remove", "hide", "reveal"]), true, "Visibility change: \"remove\" (vanish permanently), \"hide\" (conceal), or \"reveal\" (reappear)."),
        ],
        """{ "op": "set_object_visibility", "action": "hide" }""");

    public static DefinitionType TweenObject { get; } = new(
        "tween_object",
        "Animates the 3D transform (position, rotation, scale) of any world object, cell prefab, or voxel map door over a duration using Engine ITweenService. Target by object ID, prefab ID, cell coordinate (\"cell:x,y\"), door ID, or canonical edge key.",
        [
            new("id", new TextKind(), true, "Target entity ID (area object ID, spawned object ID, prefab ID, \"cell:x,y\", or map door ID / edge key)."),
            new("area", new TextKind(), false, "Optional target area ID (defaults to current area)."),
            new("position", new ListKind(new NumberKind(), 3), false, "Target [x, y, z] position (relative offset by default, or world position when relative: false; Tales axes: X east, Y south, Z up)."),
            new("rotation", new ListKind(new NumberKind(), 3), false, "Target [pitch, yaw, roll] rotation in degrees."),
            new("scale", new ListKind(new NumberKind(), 3), false, "Target [sx, sy, sz] scale multiplier."),
            new("relative", new BooleanKind(), false, "If true (default), applies position/rotation/scale relative to the entity's authored rest transform; false sets absolute world transform."),
            new("duration", new NumberKind(), false, "Animation duration in seconds (>= 0; default 0.3, 0 snaps immediately)."),
            new("easing", new EnumKind(["linear", "quad_in", "quad_out", "quad_in_out", "cubic_in", "cubic_out", "cubic_in_out"]), false, "Tween easing curve (default \"quad_out\")."),
            new("reset", new BooleanKind(), false, "If true, animates back to the entity's authored rest transform and clears the override."),
        ],
        """{ "op": "tween_object", "id": "gate_door", "rotation": [0, 90, 0], "duration": 0.35, "easing": "quad_out" }""");

    public static DefinitionType TransferItem { get; } = new(
        "transfer_item",
        "Two-way item transfer between party pack, member packs (\"pack:<member>\"), map container objects (\"object:<id>\"), another character's pack (\"character:<id>\", or a targeted spell's creature), what a party carries in common (\"party:<id>\"), floor cells (\"floor:<x>,<y>\"), and the town vault (\"vault\"), preserving per-copy state and enforcing ownership/container rules. Pass opaque \"place\" to move one exact copy from any holder.",
        [
            new("place", new TextKind(), false, "Optional opaque EntityPlace key (returned by pack/party/items_in/shop_offers; re-read after moving) naming the exact item copy to move. Overrides \"from\" and \"item\"."),
            new("from", new TextKind(), false, "Source container: \"pack\", \"object:<id>\" (\"object:<area>@<id>\" in another area), \"character:<id>\", \"party:<id>\", \"floor:<x>,<y>\", \"floor:here\", \"floor:self\", \"floor:target\", \"vault\", or \"target\" (default when targeted by a spell and \"place\" is omitted)."),
            new("to", new TextKind(), false, "Destination container: \"pack\" (default), \"pack:<member>\", \"object:<id>\", \"character:<id>\", \"party:<id>\", \"floor:<x>,<y>\", \"floor:here\", \"floor:self\", \"floor:target\", \"vault\", or \"target\"."),
            new("item", new ReferenceKind("item"), false, "Optional specific item ID to transfer; without it (and without \"place\"), takes the first available item."),
            new("count", new ExpressionKind(ExprType.Number, ActionRoots), false, "Optional number of copies to transfer (default 1; ignored when \"place\" targets a single copy)."),
            new("policy", new EnumKind(["default", "allow", "refuse", "ignore_owner"]), false, "Ownership check policy when taking from an owned source: \"default\" (source object's theft_policy), \"allow\", \"refuse\", or \"ignore_owner\"."),
            new("set_owner", new TextKind(), false, "Optional owner value stamped onto each transferred copy (for example \"party\" or \"none\")."),
            new("check", new ReferenceKind("check"), false, "Optional check required to succeed."),
        ],
        """{ "op": "transfer_item", "from": "object:shop_chest", "to": "pack", "item": "rules:dagger", "count": "1" }""");

    public static DefinitionType CopyItem { get; } = new(
        "copy_item",
        "Clones a targeted carried item (preserving its state) and stows the new copy in the party's pack.",
        [
            new("count", new ExpressionKind(ExprType.Number, ActionRoots), false, "Number of copies to create (default 1)."),
        ],
        """{ "op": "copy_item", "count": "1" }""");

    public static DefinitionType EnchantItem { get; } = new(
        "enchant_item",
        "Enchants or updates a targeted carried or equipped item by updating a state key, adding charges, setting per-copy generated attributes (name, unknown_name, cost, weight, props, spells), or transforming it into another item definition.",
        [
            new("state", new TextKind(), false, "Optional item state key to set (for example \"charges\" or a declared item_state)."),
            new("value", new ExpressionKind(null, ActionRoots | Roots.Item), false, "Value to assign when state is specified."),
            new("charges_delta", new ExpressionKind(ExprType.Number, ActionRoots | Roots.Item), false, "Optional whole-number delta added to the item's charges."),
            new("to_item", new ReferenceKind("item"), false, "Optional replacement item definition to upgrade the carried copy into."),
            new("name", new OrNullKind(new TextKind()), false, "Optional per-copy identified display name override (pass null to clear and restore the item definition's default name)."),
            new("unknown_name", new OrNullKind(new TextKind()), false, "Optional per-copy unidentified display name override (pass null to clear; setting a name also enables per-copy identified state)."),
            new("cost", new OrNullKind(new NumberKind()), false, "Optional per-copy unit cost override (>= 0; pass null to restore the item definition's cost)."),
            new("weight", new OrNullKind(new NumberKind()), false, "Optional per-copy unit weight override (>= 0; pass null to restore the item definition's weight)."),
            new("props", new MapKind(new TextKind(), new OrNullKind(new ScalarKind())), false, "Optional per-copy scalar properties shallow-merged onto the copy (number, boolean, or string; pass null for a key to remove it)."),
            new("spells", new OrNullKind(new ListKind(new ReferenceKind("spell"))), false, "Optional per-copy inscribed spell IDs replacing the copy's spell list (pass null to clear)."),
            new("place", new TextKind(), false, "Optional opaque EntityPlace key (returned by pack/party/items_in/shop_offers) targeting one exact item copy in any holder."),
            new("slot", new TextKind(), false, "Optional equipped slot ID or item kind (for example \"weapon\" or \"armor\") to target."),
            new("pack_index", new IntegerKind(), false, "Optional 0-based index into the party's shared pack or recipient's pack to target."),
            new("item", new ReferenceKind("item"), false, "Optional item definition ID to locate the first equipped or carried copy of."),
            new("silent", new BooleanKind(), false, "When true, suppresses the player-facing \"is enchanted\" text fact (default false)."),
            To,
        ],
        """{ "op": "enchant_item", "slot": "weapon", "charges_delta": "3" }""");

    public static DefinitionType GrantVision { get; } = new(
        "grant_vision",
        "Grants or clears a temporary exploration visibility mode for the party: infravision/darkvision in darkness, x-ray line-of-sight through walls, temporary reveal_hidden, or a steerable remote_view (Wizard Eye) without moving the party.",
        [
            new("kind", new EnumKind(["infravision", "xray", "reveal_hidden", "remote_view"]), true, "Visibility mode to grant or clear."),
            new("radius", new ExpressionKind(ExprType.Number, ActionRoots), false, "Optional visibility radius in grid cells."),
            new("duration_steps", new ExpressionKind(ExprType.Number, ActionRoots), false, "Duration in exploration steps before expiring."),
            new("duration_ms", new ExpressionKind(ExprType.Number, ActionRoots), false, "Duration in game-clock milliseconds before expiring."),
            new("moves", new ExpressionKind(ExprType.Number, ActionRoots), false, "For remote_view: maximum eye movements before expiring."),
            new("range", new ExpressionKind(ExprType.Number, ActionRoots), false, "For remote_view: maximum grid distance the eye may roam from the party."),
            new("area", new ReferenceKind("area"), false, "For remote_view: optional target area ID to scry (defaults to current area)."),
            new("x", new ExpressionKind(ExprType.Number, ActionRoots), false, "For remote_view: optional starting X coordinate."),
            new("y", new ExpressionKind(ExprType.Number, ActionRoots), false, "For remote_view: optional starting Y coordinate."),
            new("clear", new BooleanKind(), false, "When true, ends the active vision mode immediately (default false)."),
        ],
        """{ "op": "grant_vision", "kind": "infravision", "radius": "6", "duration_steps": "20" }""");

    public static DefinitionType RevealArea { get; } = new(
        "reveal_area",
        "Reveals cells (automap), hidden objects, secret doors, illusory walls, and optionally traps around the party or across the entire current area (for example Peer or Reveal).",
        [
            new("radius", new ExpressionKind(ExprType.Number, ActionRoots), false, "Radius in grid cells around the party (0 or omitted reveals the entire area)."),
            new("reveal_cells", new BooleanKind(), false, "Whether to mark covered cells as explored on the automap (default true)."),
            new("reveal_secrets", new BooleanKind(), false, "Whether to reveal secret doors, illusory walls, and hidden area objects (default true)."),
            new("reveal_traps", new BooleanKind(), false, "Whether to also detect armed traps within the area (default false)."),
        ],
        """{ "op": "reveal_area", "radius": "0", "reveal_cells": true, "reveal_secrets": true }""");

    public static DefinitionType GiveItem { get; } = new(
        "give_item",
        "Creates one or more copies of an item and stows them into the party's shared pack, a recipient's pack, or directly into any item holder (object container, floor cell, character pack, party stash, or vault), with optional per-copy initial item_state and generated copy attribute overrides (name, unknown_name, cost, weight, props, spells).",
        [
            new("item", new ReferenceKind("item"), true, "The item definition to grant."),
            new("count", new ExpressionKind(ExprType.Number, ActionRoots), false, "Number of copies to grant (whole number >= 1; default 1)."),
            new("name", new TextKind(), false, "Optional per-copy identified display name override (for example \"Long Sword +2\" or \"Star Ruby\")."),
            new("unknown_name", new TextKind(), false, "Optional per-copy unidentified display name override (for example \"Magic Sword\" or \"Red Gem\"); also enables per-copy identified state."),
            new("cost", new NumberKind(), false, "Optional per-copy unit cost override (>= 0), used by item.cost, shops, and UI."),
            new("weight", new NumberKind(), false, "Optional per-copy unit weight override (>= 0), used by item.weight, encumbrance, and UI."),
            new("props", new MapKind(new TextKind(), new ScalarKind()), false, "Optional arbitrary per-copy scalar properties (number, boolean, or string), readable as item.prop.<key> / item.prop_text.<key> / item.prop_flag.<key> in expressions and copy.props in scripts."),
            new("spells", new ListKind(new ReferenceKind("spell")), false, "Optional per-copy inscribed spell IDs stored on each created copy."),
            new("identified", new BooleanKind(), false, "Optional shorthand for setting each created copy's built-in identified state (works when the item or copy declares unknown_name)."),
            new("cursed", new BooleanKind(), false, "Optional shorthand for setting each created copy's built-in cursed state (when the item carries cursed)."),
            new("charges", new IntegerKind(), false, "Optional shorthand for setting each created copy's built-in charges state (when the item carries charges)."),
            new("level", new IntegerKind(), false, "Optional shorthand for setting each created copy's built-in level state (when the item carries level)."),
            new("owner", new TextKind(), false, "Optional owner stamp for each created copy (for example \"party\")."),
            new("state", new MapKind(new TextKind(), new ExpressionKind(null, ActionRoots)), false, "Optional per-copy item_state overrides evaluated when creating each copy (identified, cursed, charges, or declared item_state IDs)."),
            new("to", new TextKind(), false, "Optional recipient or destination holder: \"target\" (default), \"self\", \"pack\", \"pack:<member>\", \"object:<id>\", \"object:<area>@<id>\", \"character:<id>\", \"party:<id>\", \"floor:<x>,<y>\", \"floor:here\", \"floor:self\", \"floor:target\", or \"vault\"."),
            TargetMember,
            new("place", new TextKind(), false, "Alias for destination holder: \"own\", \"character:<id>\", \"party:<id>\", \"object:<id>\", \"object:<area>@<id>\", \"floor:<x>,<y>\", \"floor:here\", \"floor:self\", \"floor:target\", or \"vault\"."),
            new("silent", new BooleanKind(), false, "When true, suppresses the player-facing \"Received ...\" text fact (default false; non-party destinations already emit no received line)."),
        ],
        """{ "op": "give_item", "item": "rules:short_sword", "count": "1", "name": "Fine Short Sword", "cost": 80, "props": { "plus": 1 } }""");

    public static DefinitionType TakeItem { get; } = new(
        "take_item",
        "Removes one exact item copy addressed by opaque \"place\" (from any holder: pack, worn, object container, actor inventory, floor, or vault), or removes one or more unequipped copies of \"item\" from the recipient's pack, shared party inventory, or allies' packs.",
        [
            new("place", new TextKind(), false, "Optional opaque EntityPlace key (returned by pack/party/items_in/shop_offers; re-read after moving) targeting one exact item copy to remove."),
            new("item", new ReferenceKind("item"), false, "Item definition to consume (required unless \"place\" is given; if both are given, verifies the copy at \"place\" has this item ID)."),
            new("count", new ExpressionKind(ExprType.Number, ActionRoots), false, "Number of copies to remove when targeting by \"item\" (whole number >= 1; default 1)."),
            TargetMember,
            To,
            new("silent", new BooleanKind(), false, "When true, suppresses the player-facing \"Consumed ...\" text fact (default false)."),
        ],
        """{ "op": "take_item", "item": "rules:pure_might", "count": "1" }""");

    public static DefinitionType GiveCurrency { get; } = new(
        "give_currency",
        "Credits currency to the party (split evenly with remainder to the first member), or to a single targeted member.",
        [
            new("currency", new ReferenceKind("currency"), true, "The currency definition to grant."),
            new("amount", new ExpressionKind(ExprType.Number, ActionRoots), true, "Amount to grant (>= 0)."),
            TargetMember,
            To,
            new("place", new TextKind(), false, "Give it to someone outside the party or put it in an object instead: \"character:<id>\", \"party:<id>\" for what a party holds in common, or \"object:<area>@<id>\"."),
        ],
        """{ "op": "give_currency", "currency": "rules:gold", "amount": "250" }""");

    public static DefinitionType GiveXp { get; } = new(
        "give_xp",
        "Awards experience to the active party (shared unless each is true), or to one explicit member (selected, random, first_eligible, slot, or character ID).",
        [
            new("amount", new ExpressionKind(ExprType.Number, ActionRoots), true, "Experience amount to award (>= 0)."),
            new("each", new BooleanKind(), false, "When awarding to the whole party, if true every member gets the full amount instead of splitting it."),
            TargetMember,
            To,
        ],
        """{ "op": "give_xp", "amount": "500", "member": "selected" }""");

    public static DefinitionType LearnSpell { get; } = new(
        "learn_spell",
        "Teaches a spell to a targeted party member (selected, random, first_eligible, slot, explicit character ID, or operation recipient), checking class/level requirements unless bypass_checks is true.",
        [
            new("spell", new ReferenceKind("spell"), true, "Spell definition (module:id) to teach."),
            TargetMember,
            new("bypass_checks", new BooleanKind(), false, "If true, bypasses class list/track checks so any member can learn the spell (default false)."),
            To,
        ],
        """{ "op": "learn_spell", "spell": "rules:fireball", "member": "selected" }""");

    public static DefinitionType SwapObjects { get; } = new(
        "swap_objects",
        "Atomically exchanges the grid positions of two active board objects in an area, updating collision and rendering and persisting across saves.",
        [
            new("first", new TextKind(), true, "ID of the first active board object."),
            new("second", new TextKind(), true, "ID of the second active board object."),
            new("area", new ReferenceKind("area"), false, "Target area (defaults to the current area)."),
            new("check_collision", new BooleanKind(), false, "If true (default), verifies each object fits in the other's cell (ignoring each other)."),
        ],
        """{ "op": "swap_objects", "first": "statue_a", "second": "statue_b" }""");

    public static DefinitionType SetWall { get; } = new(
        "set_wall",
        "Rewrites a single map edge (by named edge/door ID or [x, y] + facing) at runtime, immediately updating collision, sight, automap, and rendering and persisting across saves.",
        [
            new("area", new ReferenceKind("area"), false, "Target area (defaults to the current area)."),
            new("id", new TextKind(), false, "Named edge or door ID in the area (alternative to at + facing)."),
            new("at", new ListKind(new IntegerKind(), 2), false, "Cell [x, y] of the edge to rewrite (required with facing when id is omitted)."),
            new("facing", new EnumKind(["north", "east", "south", "west"]), false, "Edge direction from [x, y] (required with at when id is omitted)."),
            new("edge", new EnumKind(Campaigns.EdgeNames.Names), false, "New edge state (\"open\", \"wall\", \"door\", \"secret\", \"illusory\", \"one_way_north\", \"one_way_south\", \"one_way_east\", \"one_way_west\"; required unless toggle is true)."),
            new("toggle", new BooleanKind(), false, "If true, toggles the edge between open and closed_edge (default wall)."),
            new("closed_edge", new EnumKind(Campaigns.EdgeNames.Names), false, "Closed edge kind used when toggle is true (default wall)."),
        ],
        """{ "op": "set_wall", "at": [2, 3], "facing": "east", "edge": "open" }""");

    public static DefinitionType TakeCurrency { get; } = new(
        "take_currency",
        "Deducts currency from the party's pooled balances (using economy exchange rates when declared), or from a specific character/target's own purse when \"member\", \"to\", or \"place\" is set.",
        [
            new("currency", new ReferenceKind("currency"), true, "The currency definition to spend."),
            new("amount", new ExpressionKind(ExprType.Number, ActionRoots), true, "Amount to deduct (>= 0)."),
            new("place", new TextKind(), false, "Take it from someone outside the party or from an object instead: \"character:<id>\", \"party:<id>\" for what a party holds in common, or \"object:<area>@<id>\"."),
            TargetMember,
            To,
            new("clamp", new BooleanKind(), false, "If true, deducts at most the target's available balance instead of refusing when funds are short (default false)."),
            new("convert", new BooleanKind(), false, "If false, deducts strictly from the named currency without converting other denominations via economy exchange rates (default true)."),
            SilentOp,
        ],
        """{ "op": "take_currency", "currency": "rules:gold", "amount": "50" }""");

    public static DefinitionType SetVariable { get; } = new(
        "set_variable",
        "Sets a campaign or area variable (of its declared value_type) from an operation list, field spell, item use, or inline script operation.",
        [
            new("variable", new ReferenceKind("variable"), true, "The campaign or area variable definition to update."),
            new("value", new ExpressionKind(null, ActionRoots), true, "Expression evaluating to the variable's new value (number, boolean, or string)."),
        ],
        """{ "op": "set_variable", "variable": "camp:wind_dir", "value": "'north'" }""");

    public static DefinitionType MapSet { get; } = new(
        "map_set",
        "Sets a signed numeric entry in a persistent scoped keyed map. " + Domains.KeyedState.ScopeDocumentation,
        [
            new("scope", new TextKind(), false, Domains.KeyedState.ScopeDocumentation),
            new("map", new TextKind(), true, "Logical map name."),
            new("key", new ExpressionKind(null, ActionRoots), true, "Expression evaluating to a text or numeric key."),
            new("value", new ExpressionKind(ExprType.Number, ActionRoots), true, "Signed numeric value expression."),
        ],
        """{ "op": "map_set", "scope": "faction:umpani", "map": "attitude", "key": "'t_rang'", "value": "-25" }""");

    public static DefinitionType MapAdd { get; } = new(
        "map_add",
        "Adds a signed numeric delta to an entry in a persistent scoped keyed map (defaulting unset keys to 0). " + Domains.KeyedState.ScopeDocumentation,
        [
            new("scope", new TextKind(), false, Domains.KeyedState.ScopeDocumentation),
            new("map", new TextKind(), true, "Logical map name."),
            new("key", new ExpressionKind(null, ActionRoots), true, "Expression evaluating to a text or numeric key."),
            new("amount", new ExpressionKind(ExprType.Number, ActionRoots), true, "Signed numeric delta expression."),
        ],
        """{ "op": "map_add", "scope": "character", "map": "affinity", "key": "12", "amount": "5" }""");

    public static DefinitionType MapRemove { get; } = new(
        "map_remove",
        "Removes a key from a persistent scoped keyed map. " + Domains.KeyedState.ScopeDocumentation,
        [
            new("scope", new TextKind(), false, Domains.KeyedState.ScopeDocumentation),
            new("map", new TextKind(), true, "Logical map name."),
            new("key", new ExpressionKind(null, ActionRoots), true, "Expression evaluating to a text or numeric key."),
        ],
        """{ "op": "map_remove", "scope": "campaign", "map": "quest_maps", "key": "3" }""");

    public static DefinitionType BitSet { get; } = new(
        "bit_set",
        "Sets (or clears when value evaluates to false) a non-negative bit index in a persistent scoped bitset. " + Domains.KeyedState.ScopeDocumentation,
        [
            new("scope", new TextKind(), false, Domains.KeyedState.ScopeDocumentation),
            new("bitset", new TextKind(), true, "Logical bitset name."),
            new("index", new ExpressionKind(ExprType.Number, ActionRoots), true, "Non-negative integer bit index expression."),
            new("value", new ExpressionKind(ExprType.Boolean, ActionRoots), false, "Optional boolean expression (default true; false clears the bit)."),
        ],
        """{ "op": "bit_set", "scope": "area", "bitset": "level_flags", "index": "14", "value": "true" }""");

    public static DefinitionType BitToggle { get; } = new(
        "bit_toggle",
        "Toggles a non-negative bit index in a persistent scoped bitset. " + Domains.KeyedState.ScopeDocumentation,
        [
            new("scope", new TextKind(), false, Domains.KeyedState.ScopeDocumentation),
            new("bitset", new TextKind(), true, "Logical bitset name."),
            new("index", new ExpressionKind(ExprType.Number, ActionRoots), true, "Non-negative integer bit index expression."),
        ],
        """{ "op": "bit_toggle", "scope": "character", "bitset": "action_bits", "index": "3" }""");

    public static DefinitionType SetTransport { get; } = new(
        "set_transport",
        "Boards a declared transport definition (respecting area.indoor) or dismounts to foot when transport is omitted (requiring walkable ground under the party).",
        [
            new("transport", new ReferenceKind("transport"), false, "The transport definition to board; omit to dismount onto walkable land."),
        ],
        """{ "op": "set_transport", "transport": "world:horse" }""");

    public static DefinitionType SetSpeakerAttitude { get; } = new(
        "set_speaker_attitude",
        "Adjusts or sets a speaker's persisted dialogue attitude (defaults to the active conversation speaker when speaker is omitted).",
        [
            new("speaker", new TextKind(), false, "ID of the character spoken to; without it, the active speaker."),
            new("delta", new IntegerKind(), false, "Optional integer adjustment added to the speaker's attitude."),
            new("value", new IntegerKind(), false, "Optional explicit integer attitude value."),
        ],
        """{ "op": "set_speaker_attitude", "speaker": "road.rodan", "delta": 2 }""");

    public static DefinitionType UnlockTopic { get; } = new(
        "unlock_topic",
        "Adds a keyword topic to the party's campaign-wide known dialogue topics (survives area transitions and saves).",
        [
            new("topic", new TextKind(), true, "Topic keyword to unlock (for example \"astral dominae\")."),
        ],
        """{ "op": "unlock_topic", "topic": "astral dominae" }""");

    public static DefinitionType SetTile { get; } = new(
        "set_tile",
        "Mutates one tilemap cell at runtime (by explicit [x, y] or party-relative direction), updating passability, sight blocking, on_step effects, terrainMap, combat projection, and rendering, and persisting across saves.",
        [
            new("at", new ListKind(new IntegerKind(), 2), false, "Explicit target cell [x, y]. Mutually exclusive with direction."),
            new("direction", new EnumKind(["north", "east", "south", "west", "facing", "back", "left", "right", "here", "target"]), false, "Optional direction relative to the party's current cell (\"target\" uses the cast spell's direction argument when available, else facing)."),
            new("distance", new IntegerKind(), false, "Optional step distance along direction (whole number >= 0; defaults to 1, or 0 for \"here\")."),
            new("area", new ReferenceKind("area"), false, "Optional target area (defaults to the current area)."),
            new("tile", new TextKind(), false, "Target tileset glyph (1-character string), tile name (case-insensitive), or \"target\" (uses the spell's secondary argument, falling back to default_tile). Required unless clear is true."),
            new("default_tile", new TextKind(), false, "Optional fallback tile glyph/name used when tile is \"target\" and no secondary argument was supplied."),
            new("clear", new BooleanKind(), false, "If true, clears any runtime tile override on this cell and restores its original authored tile."),
        ],
        """{ "op": "set_tile", "direction": "north", "tile": "." }""");

    public static DefinitionType MoveParty { get; } = new(
        "move_party",
        "Moves/blinks the party in a direction by distance cells, optionally requiring a passable destination and stepping back from distance toward 1 until a walkable cell is found.",
        [
            new("direction", new EnumKind(["north", "east", "south", "west", "facing", "back", "left", "right", "target"]), false, "Direction to move (defaults to \"facing\"; \"target\" uses a field spell's direction argument when present, else facing)."),
            new("distance", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Campaign | Roots.Area), false, "Number of cells to jump (defaults to \"1\")."),
            new("require_passable", new BooleanKind(), false, "If true (the default), refuses impassable or out-of-bounds cells."),
            new("step_back", new BooleanKind(), false, "If true (the default) and the full distance is blocked, tries distance - 1 down to 1 until a passable cell is found."),
            new("failed_text", new TextKind(), false, "Optional text printed when no valid destination cell is found."),
        ],
        """{ "op": "move_party", "direction": "target", "distance": "3", "require_passable": true, "step_back": true }""");

    public static DefinitionType TeleportParty { get; } = new(
        "teleport_party",
        "Teleports the party to a named area/entry, coordinates in the current area, or a declarative area link (\"parent\", \"up\", \"down\", or \"start\"). Supports dynamic string expressions for area_expr and entry_expr (and \"target\" to use a field spell's argument).",
        [
            new("destination", new EnumKind(["parent", "up", "down", "start"]), false, "Optional shorthand destination: \"parent\" (area.parent), \"up\" (area.level_up), \"down\" (area.level_down), or \"start\" (campaign.start)."),
            new("area", new TextKind(), false, "Optional target area ID (module:id or local id; defaults to current area when omitted)."),
            new("area_expr", new ExpressionKind(ExprType.Text, Roots.Self | Roots.Campaign | Roots.Area), false, "Optional string expression evaluating to a target area ID."),
            new("entry", new TextKind(), false, "Optional entry point name in the target area (or \"target\" to read the field spell's argument)."),
            new("entry_expr", new ExpressionKind(ExprType.Text, Roots.Self | Roots.Campaign | Roots.Area), false, "Optional string expression evaluating to an entry point name (for example \"'moongate_' + campaign.var.phase\")."),
            new("at", new ListKind(new IntegerKind(), 2), false, "Optional explicit [x, y] cell coordinates (alternative to entry)."),
            new("facing", new EnumKind(["north", "east", "south", "west"]), false, "Optional facing after teleporting."),
            new("failed_text", new TextKind(), false, "Optional text printed if the destination link or entry does not exist."),
        ],
        """{ "op": "teleport_party", "destination": "parent", "failed_text": "There is nowhere to exit to from here." }""");

    public static DefinitionType MoveCharacter { get; } = new(
        "move_character",
        "Moves someone standing on a map by themselves to a cell of the area they are in, or some steps in a direction. Walls, tiles, the party, other people and blocking objects stop them while check_collision is true. set_position puts anyone anywhere instead.",
        [
            new("character", new TextKind(), true, "The character's ID."),
            new("at", new ListKind(new IntegerKind(), 2), false, "The cell to go to, as [x, y]."),
            new("direction", new EnumKind(["north", "east", "south", "west", "toward_party", "away_from_party"]), false, "The direction to step in when there is no at."),
            new("steps", new IntegerKind(), false, "How many cells to step (default 1)."),
            new("check_collision", new BooleanKind(), false, "Whether anything in the way stops them (default true)."),
        ],
        """{ "op": "move_character", "character": "wild.forest.wolf", "direction": "toward_party", "steps": 1 }""");

    public static DefinitionType PushParty { get; } = new(
        "push_party",
        "Pushes the party across grid cells in a cardinal or relative direction, respecting walls, closed doors, map bounds, people in the way, blocking board objects, and carried board object attachments.",
        [
            new("direction", new EnumKind(["north", "east", "south", "west", "facing", "back", "left", "right"]), true, "Direction to push the party."),
            new("distance", new IntegerKind(), false, "Maximum cells to push the party (default 1)."),
            new("failed_text", new TextKind(), false, "Optional narration emitted if the party cannot be pushed even 1 cell."),
        ],
        """{ "op": "push_party", "direction": "south", "distance": 1 }""");

    public static DefinitionType SetBehavior { get; } = new(
        "set_behavior",
        "Changes what a character is doing (for example \"larva\" to \"adult\"), the figure it is drawn with, whether others can walk through it, or how often it acts. Its behavior's state_sprites give the figure for each state.",
        [
            new("character", new TextKind(), true, "The character's ID."),
            new("state", new TextKind(), false, "The name of what it does now, which behavior_state(id) reads."),
            new("sprite", new TextKind(), false, "The asset (module:id) it is drawn with whatever its state, or \"\" to go back to what its definition says."),
            new("passable", new BooleanKind(), false, "Whether others can walk through the cell it stands in from now on, and still talk to it."),
            new("acts_every_turns", new IntegerKind(), false, "It acts once every this many turns from now on (at least 1)."),
            new("follow", new TextKind(), false, "ID of a character it follows from now on, whatever its movement and schedule say, or \"\" to follow nobody. It walks after them, and is there beside them when they come to another area."),
        ],
        """{ "op": "set_behavior", "character": "wild.cave.cocoon", "state": "adult" }""");

    public static DefinitionType SetService { get; } = new(
        "set_service",
        "Turns one of a character's services on or off, or changes where a shop keeps its goods and money. Its definition's services say what it can offer; nobody else's change.",
        [
            new("character", new TextKind(), true, "The character's ID."),
            new("service", new TextKind(), true, "\"talk\", or the ID of one of its services.offers."),
            new("on", new BooleanKind(), false, "Whether it offers the service from now on."),
            new("stock", new TextKind(), false, "Where the shop's goods are kept from now on. " + Domains.Goods.Forms),
            new("till", new TextKind(), false, "Where the shop's money is kept from now on, in the same forms."),
        ],
        """{ "op": "set_service", "character": "camp.forge.apprentice", "service": "trade", "on": true, "stock": "object:forge@counter" }""");

    public static DefinitionType SetCharacterTag { get; } = new(
        "set_character_tag",
        "Adds or removes a tag on a character. Expressions read it with self.tag.<tag>, party_count(self.tag.<tag>) and character_has_tag(id, tag), scripts with character(id).tags.",
        [
            new("character", new TextKind(), false, "The ID of the character it is for, wherever that one is, instead of to."),
            new("add_tag", new TextKind(), false, "Optional tag to add to the recipient character."),
            new("remove_tag", new TextKind(), false, "Optional tag to remove from the recipient character."),
            To,
        ],
        """{ "op": "set_character_tag", "add_tag": "keyholder" }""");

    public static DefinitionType ClearConditions { get; } = new(
        "clear_conditions",
        "Removes active conditions from the recipient (optionally keeping conditions matching keep_tags or restricting removal to only_tags).",
        [
            new("keep_tags", new ListKind(new TextKind()), false, "Optional condition tags to preserve."),
            new("only_tags", new ListKind(new TextKind()), false, "Optional condition tags restricting removal to conditions carrying at least one listed tag."),
            TargetMember,
            To,
        ],
        """{ "op": "clear_conditions", "keep_tags": ["permanent"] }""");

    public static DefinitionType SetStat { get; } = new(
        "set_stat",
        "Sets a character attribute (clamped to [min, max]), track maximum (max_<track>), numeric derived stat bonus, or age directly to an expression value.",
        [
            new("stat", new TextKind(), true, "Attribute ID, \"max_<track>\", numeric derived stat ID (sets its permanent bonus), or \"age\"."),
            new("value", new ExpressionKind(ExprType.Number, ActionRoots), true, "Target numeric value expression."),
            TargetMember,
            To,
            SilentOp,
        ],
        """{ "op": "set_stat", "stat": "attack", "value": "4" }""");

    public static DefinitionType SetPalette { get; } = new(
        "set_palette",
        "Paints the recipient's model figure: sets the colours its look paints its figure's palette zones (the glTF materials named for each zone; see figure \"palette\" in `tales schema asset`), so recoloured squads and dyed gear show at once. The attachments it holds take the same colours unless they \"keep_colors\". The colours are saved with the character.",
        [
            new("palette", new MapKind(new TextKind(), new TextKind()), true, "Colours by zone, \"#rrggbb\" each; an empty string clears a zone back to the figure's own colour. Zones not named keep their colour."),
            new("clear", new BooleanKind(), false, "Drop every colour the character paints before painting these (default false), so only the figure's own palette and these remain."),
            To,
        ],
        """{ "op": "set_palette", "palette": { "primary": "#5f6e44", "secondary": "#384034", "glow": "#ffaa22" } }""");

    public static DefinitionType ClearInventory { get; } = new(
        "clear_inventory",
        "Clears carried pack items and/or equipped items, optionally keeping items matching keep_tags or keep_items (useful for roguelike/arena run resets).",
        [
            new("scope", new EnumKind(["pack", "equipment", "all"]), false, "What to clear: \"pack\", \"equipment\", or \"all\" (default \"all\")."),
            new("keep_tags", new ListKind(new TextKind()), false, "Optional item tags to preserve (for example [\"soulbound\", \"key\"])."),
            new("keep_items", new ListKind(new ReferenceKind("item")), false, "Optional item definitions (module:id) to preserve."),
            TargetMember,
            To,
        ],
        """{ "op": "clear_inventory", "scope": "all", "keep_tags": ["soulbound"] }""");

    public static DefinitionType RemoveRandomItems { get; } = new(
        "remove_random_items",
        "Rolls deterministically per carried/equipped item copy on the target character and removes each copy whose roll meets its chance expression (supports reading item.* per copy).",
        [
            new("chance", new ExpressionKind(ExprType.Number, ActionRoots | Roots.Item), true, "Per-copy removal threshold evaluated with item bound to each candidate copy (for example \"max(0, 50 - item.weight)\"). With default roll \"1d100\", a copy is removed when rolled <= chance (and chance > 0)."),
            new("roll", new ExpressionKind(ExprType.Number, ActionRoots | Roots.Item), false, "Optional deterministic roll expression evaluated per candidate copy (default \"1d100\")."),
            new("scope", new EnumKind(["pack", "equipment", "all"]), false, "Which holdings on the target character to inspect: \"pack\" (default), \"equipment\", or \"all\"."),
            new("when", new ExpressionKind(ExprType.Boolean, ActionRoots | Roots.Item), false, "Optional per-copy filter expression; only matching copies are eligible."),
            new("keep_tags", new ListKind(new TextKind()), false, "Optional item tags never removed."),
            new("keep_items", new ListKind(new ReferenceKind("item")), false, "Optional item definitions (module:id) never removed."),
            new("max_count", new ExpressionKind(ExprType.Number, ActionRoots), false, "Optional maximum number of copies to remove from this character."),
            new("include_shared_pack", new BooleanKind(), false, "If true, also inspects the shared party inventory when shared inventory is active (default false; inspects only the target character's own pack/equipment)."),
            TargetMember,
            To,
            SilentOp,
        ],
        """{ "op": "remove_random_items", "to": "self", "chance": "max(5, 40 - item.weight)", "scope": "pack" }""");

    public static DefinitionType SetPicture { get; } = new(
        "set_picture",
        "Sets or clears the displayed event picture independent of text and waiting; clearing restores the area/3D or view_2d scene.",
        [
            new("picture", new ReferenceKind("asset", "picture"), false, "Picture asset to display (required unless clear is true)."),
            new("clear", new BooleanKind(), false, "If true, clears the displayed event picture and restores the area view (cannot be combined with picture)."),
        ],
        """{ "op": "set_picture", "picture": "art:shrine" }""");

    public static DefinitionType SetAreaPresentation { get; } = new(
        "set_area_presentation",
        "Replaces or restores an area's runtime presentation (wall_set, wall_style, wall_slots, view_2d sheet/fallback, or presentation map_area) without moving the party. Persisted across saves.",
        [
            new("area", new ReferenceKind("area"), false, "Target area (defaults to the current area)."),
            new("wall_set", new ReferenceKind("asset", "wall_set"), false, "Replacement wall_set asset ID."),
            new("wall_style", new EnumKind(["slab", "sprite_quads"]), false, "Replacement wall rendering style (\"slab\" or \"sprite_quads\")."),
            new("wall_slots", new MapKind(new TextKind(), new TextKind()), false, "Optional wall-set slot overrides (slot name -> asset/region ID)."),
            new("view_2d_sheet", new ReferenceKind("asset", "tileset"), false, "Replacement view_2d sheet asset ID."),
            new("view_2d_fallback", new ReferenceKind("asset", "picture"), false, "Replacement view_2d fallback picture asset ID."),
            new("view_2d_fallback_frame", new IntegerKind(), false, "Replacement view_2d fallback frame index (>= 0)."),
            new("map_area", new ReferenceKind("area"), false, "Replacement area definition ID supplying the swapped presentation map / view_2d block without changing party area or position."),
            new("clear", new ListKind(new EnumKind(["wall_set", "wall_style", "wall_slots", "view_2d_sheet", "view_2d_fallback", "view_2d_fallback_frame", "map_area"])), false, "Presentation override fields to clear back to the area's authored values."),
            new("reset", new BooleanKind(), false, "If true, removes the entire runtime presentation override and restores the area's authored presentation."),
        ],
        """{ "op": "set_area_presentation", "view_2d_sheet": "art:dungeon_b", "wall_set": "art:walls_b" }""");

    public static DefinitionType InscribeSpell { get; } = new(
        "inscribe_spell",
        "Inscribes a spell into a carried physical spellbook item (spellbook: true) in the recipient's pack, equipment, or shared party inventory so the spell travels with the book and persists across saves.",
        [
            new("spell", new ReferenceKind("spell"), true, "The spell definition to inscribe into the spellbook."),
            new("item", new ReferenceKind("item"), false, "Optional specific spellbook item ID; when omitted, inscribes into the first carried spellbook item."),
            TargetMember,
            To,
        ],
        """{ "op": "inscribe_spell", "item": "rules:spellbook", "spell": "rules:fireball" }""");

    /// <summary>Every operation, once, with where it may run. The lists below are read from this one.</summary>
    private static readonly IReadOnlyList<(DefinitionType Type, OperationScope Scope)> Scoped =
    [
        (Damage, OperationScope.Creature),
        (Heal, OperationScope.Creature),
        (Kill, OperationScope.Creature),
        (Revive, OperationScope.Creature),
        (SetAttitude, OperationScope.Creature),
        (SetTrack, OperationScope.Creature),
        (ApplyCondition, OperationScope.Creature),
        (RemoveCondition, OperationScope.Creature),
        (ClearConditions, OperationScope.Creature),
        (Identify, OperationScope.Creature),
        (Uncurse, OperationScope.Creature),
        (SetItemState, OperationScope.Creature),
        (Summon, OperationScope.World),
        (IdentifyEnemies, OperationScope.TurnFight),
        (AlterStat, OperationScope.Creature),
        (SetStat, OperationScope.Creature),
        (AlterLevel, OperationScope.Creature),
        (AdvanceTime, OperationScope.World),
        (JournalEntry, OperationScope.World),
        (Check, OperationScope.Creature),
        (If, OperationScope.Creature),
        (Move, OperationScope.TurnFight),
        (Flee, OperationScope.TurnFight),
        (GrantBudget, OperationScope.TurnFight),
        (ReduceDamage, OperationScope.TurnFight),
        (PlaceField, OperationScope.TurnFight),
        (DispelField, OperationScope.TurnFight),
        (ResistSave, OperationScope.TurnFight),
        (ApplyCombatEffect, OperationScope.TurnFight),
        (RemoveCombatEffect, OperationScope.TurnFight),
        (SwitchSide, OperationScope.TurnFight),
        (Transform, OperationScope.TurnFight),
        (TimeStop, OperationScope.TurnFight),
        (SetLighting, OperationScope.World),
        (SetLock, OperationScope.World),
        (DetectTrap, OperationScope.World),
        (SetTrap, OperationScope.World),
        (DisarmTrap, OperationScope.World),
        (SetObjectState, OperationScope.World),
        (MoveObject, OperationScope.World),
        (SwapObjects, OperationScope.World),
        (SpawnObject, OperationScope.World),
        (DestroyObject, OperationScope.World),
        (SlideObject, OperationScope.World),
        (AttachObject, OperationScope.World),
        (DetachObject, OperationScope.World),
        (SetModifier, OperationScope.World),
        (ClearModifier, OperationScope.World),
        (SetObjectVisibility, OperationScope.World),
        (TransferItem, OperationScope.World),
        (CopyItem, OperationScope.World),
        (EnchantItem, OperationScope.World),
        (GrantVision, OperationScope.World),
        (RevealArea, OperationScope.World),
        (GiveItem, OperationScope.Creature),
        (TakeItem, OperationScope.Creature),
        (ClearInventory, OperationScope.Creature),
        (RemoveRandomItems, OperationScope.Creature),
        (GiveCurrency, OperationScope.Creature),
        (TakeCurrency, OperationScope.Creature),
        (GiveXp, OperationScope.Creature),
        (LearnSpell, OperationScope.Creature),
        (SetPicture, OperationScope.World),
        (SetAreaPresentation, OperationScope.World),
        (Domains.SurfaceSounds.StrikeOp, OperationScope.World),
        (SetVariable, OperationScope.World),
        (MapSet, OperationScope.World),
        (MapAdd, OperationScope.World),
        (MapRemove, OperationScope.World),
        (BitSet, OperationScope.World),
        (BitToggle, OperationScope.World),
        (SetTransport, OperationScope.World),
        (SetSpeakerAttitude, OperationScope.World),
        (UnlockTopic, OperationScope.World),
        (SetTile, OperationScope.World),
        (SetWall, OperationScope.World),
        (MoveParty, OperationScope.World),
        (TeleportParty, OperationScope.World),
        (MoveCharacter, OperationScope.World),
        (PushParty, OperationScope.World),
        (SetBehavior, OperationScope.World),
        (SetService, OperationScope.World),
        (SetCharacterTag, OperationScope.Creature),
        (InscribeSpell, OperationScope.Creature),
        (SetPalette, OperationScope.World),
    ];

    public static IReadOnlyList<DefinitionType> All { get; } = Scoped.Select(operation => operation.Type).ToList();

    /// <summary>The operations that run outside a turn-based fight, which <c>tales.d.ts</c> gives a script as its <c>InlineOp</c> union.</summary>
    public static IReadOnlyList<DefinitionType> CampaignSafe { get; } =
        Scoped.Where(operation => operation.Scope != OperationScope.TurnFight).Select(operation => operation.Type).ToList();

    /// <summary>
    /// The <see cref="CampaignSafe"/> operations that act on the world, the campaign or the whole party and not on one
    /// creature, so a spell that targets none may run them.
    /// </summary>
    public static IReadOnlyList<DefinitionType> WorldScoped { get; } =
        Scoped.Where(operation => operation.Scope == OperationScope.World).Select(operation => operation.Type).ToList();

    /// <summary>The names of <see cref="CampaignSafe"/>, for a field that takes any of them.</summary>
    public static IReadOnlyList<string> CampaignSafeNames { get; } = CampaignSafe.Select(operation => operation.Name).ToList();

    /// <summary><see cref="CampaignSafeNames"/> where no item copy is at hand, so <c>set_item_state</c> has none to change.</summary>
    public static IReadOnlyList<string> WithoutItemNames { get; } = CampaignSafeNames.Where(name => name != SetItemState.Name).ToList();

    /// <summary>The names of the operations only a turn-based fight runs.</summary>
    public static IReadOnlySet<string> TurnFightNames { get; } = All.Select(operation => operation.Name).Except(CampaignSafeNames).ToHashSet(StringComparer.Ordinal);

    public static DefinitionType? Find(string name) => All.FirstOrDefault(operation => operation.Name == name);
}

/// <summary>Where an operation may run and what it acts on (<see cref="OperationTypes"/>).</summary>
internal enum OperationScope
{
    /// <summary>Only a turn-based fight runs it.</summary>
    TurnFight,

    /// <summary>It runs anywhere and acts on a creature, or holds operations that may.</summary>
    Creature,

    /// <summary>It runs anywhere and acts on the world, the campaign or the whole party.</summary>
    World,
}
