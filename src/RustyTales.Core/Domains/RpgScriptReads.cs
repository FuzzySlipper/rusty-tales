using System.Globalization;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Conditions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>
/// Built-in read-only script roots (<c>vars.*</c>, <c>area_vars.*</c>,
/// <c>campaign.*</c>) and structured queries registered by
/// <see cref="RpgScriptsDomain"/> so bounded TypeScript can inspect live
/// variables, area contents, item copies and fights deterministically.
/// <see cref="ScriptCharacters"/> reads characters.
/// </summary>
internal static class RpgScriptReads
{
    public static ScriptRecord ItemStateEntry { get; } = new(
        "ItemStateEntry",
        "One per-copy item_state value carried on an equipped item.",
        [
            new("key", ExprType.Text, "The state key (such as loaded, identified, cursed, charges)."),
            new("type", ExprType.Text, "Value type: \"boolean\", \"number\" or \"text\"."),
            new("flag", ExprType.Boolean, "Boolean value (false when type is not boolean)."),
            new("number", ExprType.Number, "Numeric value (0 when type is not number)."),
            new("text", ExprType.Text, "Text representation of the value."),
        ]);

    public static ScriptRecord ItemCopyInfo { get; } = new(
        "ItemCopyInfo",
        "One existing item copy in any holder (pack, equipment, object container, actor inventory, floor, vault, or nested inside a container copy), with its opaque place handle, display location fields, and full per-copy item_state.",
        [
            new("place", ExprType.Text, "Opaque EntityPlace handle naming this copy's current location (pass unchanged to take_item, transfer_item, set_item_state, sell_item; re-read after moving)."),
            new("cell", ExprType.Number, "1-based display cell, vault withdraw number, or container slot position (matching pack/N), or null for equipped items.", Nullable: true),
            new("member", ExprType.Text, "Holding party member's name, or null for shared pack, world containers, floor, actors, and vault.", Nullable: true),
            new("slot", ExprType.Text, "Equipment slot ID for worn items, or null otherwise.", Nullable: true),
            new("slot_position", ExprType.Number, "1-based position within the equipment slot for worn items (distinguishing e.g. two rings in one slot), or null otherwise.", Nullable: true),
            new("id", ExprType.Text, "Item qualified ID (module:id)."),
            new("local_id", ExprType.Text, "Item local ID."),
            new("name", ExprType.Text, "Copy display name (respects identified state)."),
            new("identified", ExprType.Boolean, "Whether this copy is identified."),
            new("cursed", ExprType.Boolean, "Whether this copy is cursed."),
            new("charges", ExprType.Number, "Remaining charges when the item carries charges, or null.", Nullable: true),
            new("count", ExprType.Number, "Stack count of this copy (1 for non-stackable items)."),
            new("level", ExprType.Number, "Per-copy numeric level state, or null when not declared.", Nullable: true),
            new("owner", ExprType.Text, "Owner stamp on this copy (for example \"party\", \"character:camp.hall.smith\"), or null.", Nullable: true),
            new("is_container", ExprType.Boolean, "True when this copy is an item container whose nested copies can be queried with items_in(\"inside:\" + place) or items_in(place)."),
            new("contents_count", ExprType.Number, "Number of nested item copies currently inside this container copy (0 for non-containers)."),
            new("tags", ExprType.Text, "Tags declared on the item.", List: true),
            new("conditions", ExprType.Text, "Active condition qualified IDs on this copy.", List: true),
            new("inscribed_spells", ExprType.Text, "Spell qualified IDs inscribed on this copy.", List: true),
            ScriptField.ScalarMap("state", "Full per-copy item_state map (built-in and declared item_state keys)."),
            ScriptField.RecordOf("states", ItemStateEntry, "Per-copy item_state entries with explicit value types.", list: true),
        ]);

    public static ScriptRecord AreaActorInfo { get; } = new(
        "AreaActorInfo",
        "One active area actor in the requested (or current) area, with its position, behavior state, cadence, faction, and general-purpose tags.",
        [
            new("id", ExprType.Text, "The actor's ID."),
            new("name", ExprType.Text, "Display name."),
            new("x", ExprType.Number, "Cell X coordinate."),
            new("y", ExprType.Number, "Cell Y coordinate."),
            new("movement", ExprType.Text, "Movement mode (stand, wander, patrol, pursue)."),
            new("behavior_state", ExprType.Text, "Current persisted behavior state name (default \"default\")."),
            new("acts_every_turns", ExprType.Number, "Turn cadence (>= 1)."),
            new("turns_until_act", ExprType.Number, "Turns remaining before the actor next acts."),
            new("passable", ExprType.Boolean, "True when the party can walk through this actor."),
            new("faction", ExprType.Text, "Actor faction ID, or null when unset.", Nullable: true),
            new("hostile", ExprType.Boolean, "True when this actor is currently hostile."),
            new("tags", ExprType.Text, "General-purpose persisted tags carried by this actor.", List: true),
        ]);

    public static ScriptRecord BoardGroupInfo { get; } = new(
        "BoardGroupInfo",
        "One deterministic 4-connected component of active board objects in the current area (multi-cell footprints count once).",
        [
            new("key", ExprType.Text, "Matched kind or tag key."),
            new("count", ExprType.Number, "Number of distinct board objects in this group."),
            new("ids", ExprType.Text, "Sorted object IDs in this group.", List: true),
            ScriptField.RecordOf("cells", FormationHooks.Point, "Sorted [x, y] grid cells covered by this group.", list: true),
            new("tags", ExprType.Text, "Sorted tags present on objects in this group.", List: true),
        ]);

    public static ScriptRecord DoorInfo { get; } = new(
        "DoorInfo",
        "One authored map door in an area, with its canonical edge key, open/locked state, key item, and effective voxel leaf/jamb surfaces.",
        [
            new("id", ExprType.Text, "Authored door ID (from area.doors[].id)."),
            new("x", ExprType.Number, "Cell X coordinate."),
            new("y", ExprType.Number, "Cell Y coordinate."),
            new("facing", ExprType.Text, "Cell side facing (north, east, south, west)."),
            new("edge_key", ExprType.Text, "Canonical edge key used by OpenedDoors / LockedDoors / set_door_surface."),
            new("open", ExprType.Boolean, "True when the door is currently open."),
            new("locked", ExprType.Boolean, "True when the door is currently locked."),
            new("key", ExprType.Text, "Qualified key item ID if declared, else null.", Nullable: true),
            new("surface", ExprType.Text, "Effective voxel door leaf surface override, or null for voxels.doors default.", Nullable: true),
            new("jamb_surface", ExprType.Text, "Effective voxel doorway jamb/lintel surface override, or null for wall default.", Nullable: true),
        ]);

    public static ScriptRecord AreaLightInfo { get; } = new(
        "AreaLightInfo",
        "One authored or runtime-spawned point light in an area, with position, color, intensity, range, animation mode, and enabled state.",
        [
            new("id", ExprType.Text, "Light ID."),
            new("x", ExprType.Number, "Tales world X coordinate (east)."),
            new("y", ExprType.Number, "Tales world Y coordinate (south)."),
            new("z", ExprType.Number, "Tales world Z coordinate (up)."),
            new("color", ExprType.Text, "Hex color (#rgb or #rrggbb)."),
            new("intensity", ExprType.Number, "Base light intensity."),
            new("range", ExprType.Number, "Light range in world units."),
            new("mode", ExprType.Text, "Animation mode (steady, flicker, pulse, strobe)."),
            new("speed", ExprType.Number, "Animation speed multiplier."),
            new("min_intensity", ExprType.Number, "Minimum intensity fraction during animation (0..1)."),
            new("on", ExprType.Boolean, "True when the light is currently active."),
            new("dynamic", ExprType.Boolean, "True when spawned dynamically at runtime via set_light."),
        ]);

    public static ScriptRecord AreaObjectInfo { get; } = new(
        "AreaObjectInfo",
        "One active static or runtime-spawned object in the current area, with its position, reachability, tags, and persisted state.",
        [
            new("id", ExprType.Text, "The object's ID."),
            new("name", ExprType.Text, "Display name."),
            new("kind", ExprType.Text, "Declared object kind (empty string when unset)."),
            ScriptField.RecordOf("at", FormationHooks.Point, "Current grid cell [x, y]."),
            new("width", ExprType.Number, "Footprint width in cells."),
            new("height", ExprType.Number, "Footprint height in cells."),
            new("blocking", ExprType.Boolean, "True when this object blocks movement."),
            new("movable", ExprType.Boolean, "True when this object can be moved/pushed."),
            new("distance", ExprType.Number, "Manhattan distance from the party's current cell."),
            new("adjacent", ExprType.Boolean, "True when on the party's cell or orthogonally adjacent (distance <= 1)."),
            new("tags", ExprType.Text, "Tags present on this object.", List: true),
            ScriptField.ScalarMap("state", "Persisted key-value state entries on this object."),
        ]);

    public static ScriptRecord CombatClockInfo { get; } = new(
        "CombatClockInfo",
        "Current combat timeline clock state (round, tick, schedule mode, active actor, active slot).",
        [
            new("active", ExprType.Boolean, "True when a turn-based combat is currently active."),
            new("schedule_mode", ExprType.Text, "Schedule mode: \"initiative\", \"action_slots\", or \"none\" outside combat."),
            new("round", ExprType.Number, "Current 1-based combat round (0 outside combat)."),
            new("tick", ExprType.Number, "Current timeline tick (0 in initiative mode or outside combat)."),
            new("ticks_per_round", ExprType.Number, "Configured ticks per round (0 in initiative mode or outside combat)."),
            new("direction", ExprType.Text, "Timeline progression direction: \"descending\" or \"ascending\"."),
            new("active_actor", ExprType.Text, "Stable ID of the currently acting combatant, or null.", Nullable: true),
            new("active_slot_id", ExprType.Text, "Active scheduled slot ID, or null.", Nullable: true),
            new("active_slot_index", ExprType.Number, "Active 0-based slot index (-1 when none)."),
        ]);

    public static ScriptRecord CombatScheduleSlotInfo { get; } = new(
        "CombatScheduleSlotInfo",
        "One scheduled action or event slot on the current combat round's timeline.",
        [
            new("id", ExprType.Text, "Stable slot ID."),
            new("actor", ExprType.Text, "Stable combatant ID (empty string for non-actor event slots)."),
            new("tick", ExprType.Number, "Timeline tick when this slot executes."),
            new("slot", ExprType.Number, "0-based action slot index."),
            new("order", ExprType.Text, "Rule-defined battle order tag."),
            new("action", ExprType.Text, "Scheduled action ID, or null.", Nullable: true),
            new("targets", ExprType.Text, "Pre-selected target combatant IDs.", List: true),
            new("tag", ExprType.Text, "Optional opaque slot tag, or null.", Nullable: true),
            new("priority", ExprType.Number, "Same-tick tie-breaker priority (higher executes first)."),
            new("executed", ExprType.Boolean, "True once this slot has executed or been canceled."),
        ]);

    public static ScriptRecord CombatOrderInfo { get; } = new(
        "CombatOrderInfo",
        "One combatant's live formation, order, and stance metadata in the active combat.",
        [
            new("actor", ExprType.Text, "Stable combatant ID."),
            new("name", ExprType.Text, "Combatant display name."),
            new("side", ExprType.Number, "Side index (0 = party, 1 = enemies)."),
            new("group", ExprType.Number, "Group index."),
            new("row", ExprType.Number, "Formation row (1 = front)."),
            new("depth", ExprType.Number, "Standing allies directly ahead."),
            new("defeated", ExprType.Boolean, "True when defeated."),
            new("order", ExprType.Text, "Current rule-defined battle order tag."),
            new("stance", ExprType.Text, "Current rule-defined stance tag."),
            new("action", ExprType.Text, "Planned action ID, or null.", Nullable: true),
            new("targets", ExprType.Text, "Planned target combatant IDs.", List: true),
            new("x", ExprType.Number, "Grid X position (-1 when not on a tactical grid)."),
            new("y", ExprType.Number, "Grid Y position (-1 when not on a tactical grid)."),
            ScriptField.ScalarMap("tracks", "Live combat track current values by track ID."),
            ScriptField.ScalarMap("pools", "Live named resource pool current values by pool ID."),
            ScriptField.ScalarMap("budget", "Live remaining turn action budget by budget ID."),
            new("conditions", ExprType.Text, "Qualified IDs of currently active conditions on this combatant.", List: true),
            ScriptField.ScalarMap("item_charges", "Remaining charges of carried combat items keyed by item qualified ID."),
        ]);

    public static ScriptRecord CombatTimedEffectInfo { get; } = new(
        "CombatTimedEffectInfo",
        "One active first-class timed combat effect (ward, cloud, barrier, aura, countdown).",
        [
            new("id", ExprType.Text, "Stable timed effect instance ID."),
            new("kind", ExprType.Text, "Effect category (ward, cloud, barrier, aura, countdown, ...)."),
            new("tag", ExprType.Text, "Ruleset-defined effect tag."),
            new("name", ExprType.Text, "Display name."),
            new("scope", ExprType.Text, "Effect scope: \"battlefield\", \"side\", \"group\", or \"actor\"."),
            new("target_side", ExprType.Number, "Target side index (-1 for battlefield)."),
            new("target_group", ExprType.Number, "Target group index (-1 when not group-scoped)."),
            new("target_actor", ExprType.Text, "Target combatant ID, or null.", Nullable: true),
            new("owner", ExprType.Text, "Creator/caster combatant ID."),
            new("power", ExprType.Number, "Current numeric power/potency."),
            new("remaining_rounds", ExprType.Number, "Remaining rounds before expiration."),
            new("tick_at", ExprType.Number, "Scheduled tick number, or null.", Nullable: true),
            new("tick_phase", ExprType.Text, "Tick phase: \"round_start\", \"tick\", or \"round_end\"."),
            new("decay", ExprType.Number, "Power decay per tick/round."),
        ]);

    public static ScriptRecord RoamingPartyInfo { get; } = new(
        "RoamingPartyInfo",
        "Persisted live state of one campaign roaming party (world-graph location, area/cell, activity, health, items, log, and custom key-value data).",
        [
            new("id", ExprType.Text, "Unique roaming party ID."),
            new("name", ExprType.Text, "Display name."),
            new("area", ExprType.Text, "Current area (module:id)."),
            new("x", ExprType.Number, "Current X coordinate."),
            new("y", ExprType.Number, "Current Y coordinate."),
            new("location", ExprType.Text, "Abstract world-graph location node ID, or null.", Nullable: true),
            new("target_location", ExprType.Text, "Abstract destination node ID, or null.", Nullable: true),
            new("activity", ExprType.Text, "Rule-defined activity tag."),
            new("status", ExprType.Text, "Lifecycle status (roaming, waiting, departed, defeated, joined)."),
            new("hostile", ExprType.Boolean, "True when hostile."),
            new("passable", ExprType.Boolean, "True when passable."),
            new("faction", ExprType.Text, "Faction ID, or null.", Nullable: true),
            new("health", ExprType.Number, "Persisted health/strength metric."),
            new("route_index", ExprType.Number, "Current 0-based route stop index."),
            new("wait_remaining", ExprType.Number, "Ticks remaining before default route advance."),
            new("next_stop", ExprType.Number, "0-based route stop it goes to then, or the first after it whose when holds. send to actors:roaming changes it."),
            new("items", ExprType.Text, "Carried item qualified IDs.", List: true),
            new("currency", ExprType.Text, "Carried currency qualified ID, or null.", Nullable: true),
            new("currency_amount", ExprType.Number, "Carried currency amount."),
            new("log", ExprType.Text, "Persisted event log entries.", List: true),
            ScriptField.ScalarMap("data", "Arbitrary persisted key-value simulation state."),
        ]);

    public static void Register(DomainRegistration domain)
    {
        domain.ScriptRoot(new ScriptRoot(
            "vars",
            "Campaign variables by local ID (or module:id): read(\"vars.<id>\").",
            ["<id>"],
            ReadCampaignVariable));

        domain.ScriptRoot(new ScriptRoot(
            "area_vars",
            "Current area variables by local ID (or module:id): read(\"area_vars.<id>\").",
            ["<id>"],
            ReadAreaVariable));

        domain.ScriptRoot(new ScriptRoot(
            "campaign",
            "Live campaign context: current area ID, steps, turns, days, game clock ms, pause state, clock mode, and party cell/facing.",
            ["area", "steps", "turns", "days", "now_ms", "game_ms", "paused", "clock_mode", "x", "y", "facing", "transport"],
            ReadCampaign));

        domain.ScriptQuery(new ScriptQuery(
            "expr",
            "Evaluates any campaign/character expression (including all registered expression functions such as carried, balance, skill_level, character_present, owner_of, witnesses, fault_count, in_sight, has_condition, has_group, group_count, largest_group, behavior_state). Pass an optional member (character ID) for self.* stats.",
            [("expression", ExprType.Text), ("member", ExprType.Text)],
            new ScriptField("value", ExprType.Text, "Resulting number, boolean, or string value.", Scalar: true),
            (context, args) => QueryExpr(CampaignContext.Of(context), args),
            OptionalCount: 1));

        domain.ScriptQuery(new ScriptQuery(
            "board_groups",
            "Returns deterministic 4-connected groups of active board objects in the current area. Pass optional filter (kind or tag; empty groups by same kind) and optional min_size (default 1).",
            [("filter", ExprType.Text), ("min_size", ExprType.Number)],
            ScriptField.RecordOf("groups", BoardGroupInfo, "Connected board object groups sorted by size descending then position.", list: true),
            (context, args) => QueryBoardGroups(CampaignContext.Of(context), args),
            OptionalCount: 2));

        domain.ScriptQuery(new ScriptQuery(
            "area_objects",
            "Returns active static and runtime-spawned objects in the current area (position, blocking, tags, persisted state, distance, adjacent). Pass optional filter matching object id, kind, or tag.",
            [("filter", ExprType.Text)],
            ScriptField.RecordOf("objects", AreaObjectInfo, "Matching active area objects, sorted by ID.", list: true),
            (context, args) => QueryAreaObjects(CampaignContext.Of(context), args),
            OptionalCount: 1));

        domain.ScriptQuery(new ScriptQuery(
            "area_actors",
            "Returns active area actors in the current (or named) area with their position, behavior_state, cadence, faction, and persisted tags.",
            [("area", ExprType.Text)],
            ScriptField.RecordOf("actors", AreaActorInfo, "Active area actors in the area.", list: true),
            (context, args) => QueryAreaActors(CampaignContext.Of(context), args),
            OptionalCount: 1));

        domain.ScriptQuery(new ScriptQuery(
            "doors",
            "Returns authored map doors in the current (or named) area with their open/locked state, key item, and effective voxel leaf/jamb surfaces.",
            [("area", ExprType.Text)],
            ScriptField.RecordOf("doors", DoorInfo, "Authored map doors in the area.", list: true),
            (context, args) => QueryDoors(CampaignContext.Of(context), args),
            OptionalCount: 1));

        domain.ScriptQuery(new ScriptQuery(
            "lights",
            "Returns authored and runtime-spawned point lights in the current (or named) area with position, color, intensity, range, animation mode, and on/off state.",
            [("area", ExprType.Text)],
            ScriptField.RecordOf("lights", AreaLightInfo, "Point lights in the area.", list: true),
            (context, args) => QueryLights(CampaignContext.Of(context), args),
            OptionalCount: 1));

        domain.ScriptFunction(new ScriptFunction(
            "expr_text",
            "Wraps a plain string as a valid Tales expression string literal (using single quotes, double quotes, or '+' concatenation) for expression-typed op/event fields like teleport.instance, give_item.state[*], and set_item_state.value.",
            [ExprType.Text],
            ExprType.Text,
            args => Value.Of(QuoteExpressionText(args[0].Text))));

        domain.ScriptQuery(new ScriptQuery(
            "items_in",
            "Returns every existing item copy in a holder with its opaque place handle (re-read after moving), 1-based display cell/member/slot/slot_position, and full per-copy item_state. holder: \"pack\" (shared or active party packs), \"shared\", \"member:<character id>\", \"equipment:<character id>\", \"object:<id>\" or \"object:<area>@<id>\", \"character:<id>\" (what it wears and carries), \"floor:<x>,<y>\", \"vault\", or \"inside:<container_place>\" (or a container item copy's opaque place handle directly) for nested bag/container contents. area defaults to the current area.",
            [("holder", ExprType.Text), ("area", ExprType.Text)],
            ScriptField.RecordOf("items", ItemCopyInfo, "Existing item copies in the requested holder.", list: true),
            (context, args) => QueryItemsIn(CampaignContext.Of(context), args),
            OptionalCount: 1));

        domain.ScriptQuery(new ScriptQuery(
            "item_at",
            "Inspects one existing item copy by its opaque place handle (returned by items_in, shop_offers, slice(\"pack\") or a character's belongings), or returns null if nothing is currently at that place.",
            [("place", ExprType.Text)],
            ScriptField.RecordOf("item", ItemCopyInfo, "The item copy at that place, or null.", nullable: true),
            (context, args) => QueryItemAt(CampaignContext.Of(context), args)));

        domain.ScriptQuery(new ScriptQuery(
            "combat_clock",
            "Returns the active combat's schedule clock state (round, tick, ticks_per_round, direction, schedule_mode, active_actor, active_slot_id, active_slot_index).",
            [],
            ScriptField.RecordOf("clock", CombatClockInfo, "Current combat clock snapshot."),
            (context, _) => QueryCombatClock(CampaignContext.Of(context))));

        domain.ScriptQuery(new ScriptQuery(
            "combat_schedule",
            "Returns all scheduled action and event slots in the active combat's current round.",
            [],
            ScriptField.RecordOf("slots", CombatScheduleSlotInfo, "Scheduled timeline slots in the current round.", list: true),
            (context, _) => QueryCombatSchedule(CampaignContext.Of(context))));

        domain.ScriptQuery(new ScriptQuery(
            "combat_orders",
            "Returns all combatants' live formation, battle orders, and stances in the active combat.",
            [],
            ScriptField.RecordOf("orders", CombatOrderInfo, "Per-combatant battle orders and stances.", list: true),
            (context, _) => QueryCombatOrders(CampaignContext.Of(context))));

        domain.ScriptQuery(new ScriptQuery(
            "combat_effects",
            "Returns active timed combat effects (wards, clouds, barriers, auras, countdowns), optionally filtered by tag and/or kind.",
            [("tag", ExprType.Text), ("kind", ExprType.Text)],
            ScriptField.RecordOf("effects", CombatTimedEffectInfo, "Active timed combat effects.", list: true),
            (context, args) => QueryCombatEffects(CampaignContext.Of(context), args),
            OptionalCount: 2));

        domain.ScriptQuery(new ScriptQuery(
            "roaming_parties",
            "Returns the live persisted snapshot of every campaign roaming party (world-graph location, area/cell, activity, health, carried items, log, and custom data).",
            [],
            ScriptField.RecordOf("parties", RoamingPartyInfo, "All campaign roaming parties.", list: true),
            (context, _) => QueryRoamingParties(CampaignContext.Of(context))));

        const string itemCopyType = "{ place: string; cell: number | null; member: string | null; slot: string | null; slot_position: number | null; id: string; local_id: string; name: string; identified: boolean; cursed: boolean; charges: number | null; count: number; level: number | null; owner: string | null; is_container: boolean; contents_count: number; tags: string[]; conditions: string[]; inscribed_spells: string[]; state: Record<string, boolean | number | string> }";
        string packType = "{ shared: boolean; spaces: number; items: " + itemCopyType + "[]; by_member: Record<string, " + itemCopyType + "[]> }";
        const string balancesType = "{ totals: Record<string, number>; by_member: Record<string, Record<string, number>> }";

        domain.ProjectionSlice(new ProjectionSlice("pack", context => ProjectPack(CampaignContext.Of(context)), packType));
        domain.ProjectionSlice(new ProjectionSlice("balances", context => ProjectBalances(CampaignContext.Of(context)), balancesType));
    }

    /// <summary>The number the expression <paramref name="text"/> gives, as <c>expr(text)</c> reads it.</summary>
    internal static Value EvaluateNumber(CampaignContext campaign, string text)
    {
        Value value = EvaluateText(campaign, text, null);
        return value.Type == ExprType.Number
            ? value
            : throw new Kernel.Scripts.ScriptValueException($"\"{text}\" must give a number, but it is {ExprTypes.Name(value.Type)}.");
    }

    private static ScriptArg QueryExpr(CampaignContext campaign, IReadOnlyList<Value> args) =>
        EvaluateText(campaign, args[0].Text, args.Count > 1 && !string.IsNullOrWhiteSpace(args[1].Text) ? args[1].Text : null);

    private static Value EvaluateText(CampaignContext campaign, string text, string? memberId)
    {
        Creature? self = null;
        if (memberId is not null)
        {
            Character member = campaign.Campaign.Characters.AllCharacters.Find(memberId)
                ?? throw new Kernel.Scripts.ScriptValueException($"expr(\"{text}\", \"{memberId}\"): no character has the ID '{memberId}'.");
            self = member.ToCreature();
        }
        else if (campaign.Campaign.Party.Count > 0)
        {
            self = campaign.Campaign.Party[0].ToCreature();
        }

        CompiledExpression? compiled = campaign.Rules.CompileInlineExpression(
            text,
            Roots.Self | Roots.Campaign | Roots.Area,
            expected: null,
            out string? compileErr);
        if (compiled is null)
        {
            throw new Kernel.Scripts.ScriptValueException($"expr(\"{text}\"): {compileErr}");
        }

        Evaluator evaluator = new(campaign.Rules, campaign.DiceOrNull);
        try
        {
            return evaluator.Evaluate(compiled, campaign.Runner.Operations.Scope(self));
        }
        catch (Exception ex) when (ex is ExpressionException or KeyNotFoundException or InvalidOperationException)
        {
            throw new Kernel.Scripts.ScriptValueException($"expr(\"{text}\") failed: {ex.Message}");
        }
    }

    private static ScriptArg QueryBoardGroups(CampaignContext campaign, IReadOnlyList<Value> args)
    {
        string? filter = args.Count >= 1 && !string.IsNullOrWhiteSpace(args[0].Text) ? args[0].Text : null;
        int minSize = args.Count >= 2 ? Math.Max(1, (int)decimal.Truncate(args[1].Number)) : 1;
        List<BoardGroup> groups = campaign.Runner.Board.ConnectedGroups(campaign.Campaign.Area, filter, minSize);
        List<IReadOnlyList<(string Name, ScriptArg Value)>> records = [];
        foreach (BoardGroup group in groups)
        {
            List<IReadOnlyList<(string Name, ScriptArg Value)>> cells = group.Cells
                .Select(c => (IReadOnlyList<(string Name, ScriptArg Value)>)[("x", ScriptArg.Of((decimal)c.X)), ("y", ScriptArg.Of((decimal)c.Y))])
                .ToList();
            records.Add(
            [
                ("key", ScriptArg.Of(group.Key)),
                ("count", ScriptArg.Of((decimal)group.Count)),
                ("ids", ScriptArg.List(group.Ids)),
                ("cells", ScriptArg.Records(cells)),
                ("tags", ScriptArg.List(group.Tags)),
            ]);
        }

        return ScriptArg.Records(records);
    }

    private static ScriptArg QueryAreaObjects(CampaignContext campaign, IReadOnlyList<Value> args)
    {
        string? filter = args.Count >= 1 && !string.IsNullOrWhiteSpace(args[0].Text) ? args[0].Text.Trim() : null;
        int px = campaign.Campaign.X;
        int py = campaign.Campaign.Y;
        List<BoardObject> objects = campaign.Runner.Board.AllInArea(campaign.Campaign.Area);
        List<IReadOnlyList<(string Name, ScriptArg Value)>> records = [];
        foreach (BoardObject obj in objects.OrderBy(o => o.Id, StringComparer.Ordinal))
        {
            if (filter is not null
                && !string.Equals(obj.Id, filter, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(obj.Kind, filter, StringComparison.OrdinalIgnoreCase)
                && !obj.Tags.Any(t => string.Equals(t, filter, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            int dist = Math.Abs(obj.X - px) + Math.Abs(obj.Y - py);
            records.Add(
            [
                ("id", ScriptArg.Of(obj.Id)),
                ("name", ScriptArg.Of(obj.Name)),
                ("kind", ScriptArg.Of(obj.Kind)),
                ("at", FormationHooks.Arg(new BoardPoint(obj.X, obj.Y))),
                ("width", ScriptArg.Of(obj.Width)),
                ("height", ScriptArg.Of(obj.Height)),
                ("blocking", ScriptArg.Of(obj.Blocking)),
                ("movable", ScriptArg.Of(obj.Movable)),
                ("distance", ScriptArg.Of(dist)),
                ("adjacent", ScriptArg.Of(dist <= 1)),
                ("tags", ScriptArg.List(obj.Tags)),
                ("state", ScriptArg.Map(obj.State.Select(kv => new KeyValuePair<string, Value>(kv.Key, Value.Of(kv.Value))))),
            ]);
        }

        return ScriptArg.Records(records);
    }

    private static Definition ResolveQueryArea(CampaignContext campaign, IReadOnlyList<Value> args)
    {
        if (args.Count >= 1 && !string.IsNullOrWhiteSpace(args[0].Text))
        {
            string id = args[0].Text.Trim();
            return campaign.Rules.Find(DefinitionTypes.Area, id, out _)
                ?? throw new Kernel.Scripts.ScriptValueException($"area \"{id}\" is not a loaded area.");
        }

        return campaign.Campaign.Area;
    }

    private static ScriptArg QueryAreaActors(CampaignContext campaign, IReadOnlyList<Value> args)
    {
        Definition area = ResolveQueryArea(campaign, args);
        List<IReadOnlyList<(string Name, ScriptArg Value)>> records = [];
        foreach (ActiveActor actor in campaign.Runner.Actors.InArea(area))
        {
            records.Add(
            [
                ("id", ScriptArg.Of(actor.Id)),
                ("name", ScriptArg.Of(actor.Name)),
                ("x", ScriptArg.Of((decimal)actor.X)),
                ("y", ScriptArg.Of((decimal)actor.Y)),
                ("movement", ScriptArg.Of(actor.Movement)),
                ("behavior_state", ScriptArg.Of(actor.BehaviorState)),
                ("acts_every_turns", ScriptArg.Of((decimal)actor.ActsEveryTurns)),
                ("turns_until_act", ScriptArg.Of((decimal)actor.TurnsUntilAct)),
                ("passable", ScriptArg.Of(actor.Passable)),
                ("faction", actor.Faction is not null ? ScriptArg.Of(actor.Faction) : ScriptArg.Null),
                ("hostile", ScriptArg.Of(actor.IsHostile)),
                ("tags", ScriptArg.List(actor.Tags ?? [])),
            ]);
        }

        return ScriptArg.Records(records);
    }

    private static ScriptArg QueryDoors(CampaignContext campaign, IReadOnlyList<Value> args)
    {
        Definition area = ResolveQueryArea(campaign, args);
        CampaignState state = campaign.Campaign;
        List<IReadOnlyList<(string Name, ScriptArg Value)>> records = [];
        if (!area.Json.TryGetProperty("doors", out System.Text.Json.JsonElement doorsEl)
            || doorsEl.ValueKind != System.Text.Json.JsonValueKind.Array)
        {
            return ScriptArg.Records(records);
        }

        Dictionary<string, DoorSurfaceOverride> overrides = state.Features.DoorSurfaceOverrides;
        int idx = 0;
        foreach (System.Text.Json.JsonElement d in doorsEl.EnumerateArray())
        {
            string id = d.GetProperty("id").GetString()!;
            System.Text.Json.JsonElement at = d.GetProperty("at");
            int x = at[0].GetInt32();
            int y = at[1].GetInt32();
            string facingName = d.GetProperty("facing").GetString()!;
            Facings.TryParse(facingName, out Facing facing);
            AreaEdge canonical = new AreaEdge(x, y, facing).Canonical;
            string edgeKey = state.EdgeKey(area, canonical);
            bool open = state.OpenedDoors.Contains(edgeKey);
            bool authoredLocked = !d.TryGetProperty("locked", out System.Text.Json.JsonElement lockedEl) || lockedEl.GetBoolean();
            bool locked = state.Features.LockedDoors.Contains(edgeKey) || (authoredLocked && !state.Features.UnlockedDoors.Contains(edgeKey) && !open);
            string? keyId = d.TryGetProperty("key", out _)
                && campaign.Rules.TryReference(area, $"$.doors[{idx}].key") is Definition keyDef
                    ? keyDef.QualifiedId
                    : null;
            string? surface = d.TryGetProperty("surface", out System.Text.Json.JsonElement surfEl) && surfEl.ValueKind == System.Text.Json.JsonValueKind.String
                ? surfEl.GetString()
                : null;
            string? jambSurface = d.TryGetProperty("jamb_surface", out System.Text.Json.JsonElement jambEl) && jambEl.ValueKind == System.Text.Json.JsonValueKind.String
                ? jambEl.GetString()
                : null;

            if (overrides.TryGetValue(BoardObjects.KeyOf(area.QualifiedId, id), out DoorSurfaceOverride? ov)
                || overrides.TryGetValue(edgeKey, out ov))
            {
                if (ov.Surface is not null)
                {
                    surface = ov.Surface.Length == 0 ? null : ov.Surface;
                }

                if (ov.JambSurface is not null)
                {
                    jambSurface = ov.JambSurface.Length == 0 ? null : ov.JambSurface;
                }
            }

            records.Add(
            [
                ("id", ScriptArg.Of(id)),
                ("x", ScriptArg.Of((decimal)x)),
                ("y", ScriptArg.Of((decimal)y)),
                ("facing", ScriptArg.Of(facingName)),
                ("edge_key", ScriptArg.Of(edgeKey)),
                ("open", ScriptArg.Of(open)),
                ("locked", ScriptArg.Of(locked)),
                ("key", keyId is not null ? ScriptArg.Of(keyId) : ScriptArg.Null),
                ("surface", surface is not null ? ScriptArg.Of(surface) : ScriptArg.Null),
                ("jamb_surface", jambSurface is not null ? ScriptArg.Of(jambSurface) : ScriptArg.Null),
            ]);
            idx++;
        }

        return ScriptArg.Records(records);
    }

    private static ScriptArg QueryLights(CampaignContext campaign, IReadOnlyList<Value> args)
    {
        Definition area = ResolveQueryArea(campaign, args);
        List<AreaLightSnapshot> lights = PlaceMeshDomain.InspectLights(campaign.Runner, area);
        List<IReadOnlyList<(string Name, ScriptArg Value)>> records = [];
        foreach (AreaLightSnapshot l in lights)
        {
            records.Add(
            [
                ("id", ScriptArg.Of(l.Id)),
                ("x", ScriptArg.Of((decimal)l.X)),
                ("y", ScriptArg.Of((decimal)l.Y)),
                ("z", ScriptArg.Of((decimal)l.Z)),
                ("color", ScriptArg.Of(l.Color)),
                ("intensity", ScriptArg.Of((decimal)l.Intensity)),
                ("range", ScriptArg.Of((decimal)l.Range)),
                ("mode", ScriptArg.Of(l.Mode)),
                ("speed", ScriptArg.Of((decimal)l.Speed)),
                ("min_intensity", ScriptArg.Of((decimal)l.MinIntensity)),
                ("on", ScriptArg.Of(l.On)),
                ("dynamic", ScriptArg.Of(l.Dynamic)),
            ]);
        }

        return ScriptArg.Records(records);
    }

    private static JsonNode ProjectPack(CampaignContext campaign)
    {
        JsonArray shared = new(ItemPlaceResolver.EnumeratePack(campaign.Campaign.Inventory, campaign.Campaign.Characters.Id, null, shared: true)
            .Select(e => (JsonNode)ProjectItemCopy(campaign.Rules, e.Copy, e.Place.Key, e.DisplayCell, e.DisplayMember, e.DisplaySlot, e.DisplaySlotPosition)).ToArray());
        JsonObject byMember = [];
        for (int index = 0; index < campaign.Campaign.Party.Count; index++)
        {
            Character m = campaign.Campaign.Party[index];
            byMember[m.Id] = new JsonArray(ItemPlaceResolver.EnumeratePack(m.Pack, m.Id, m.Name)
                .Select(e => (JsonNode)ProjectItemCopy(campaign.Rules, e.Copy, e.Place.Key, e.DisplayCell, e.DisplayMember, e.DisplaySlot, e.DisplaySlotPosition)).ToArray());
        }

        return new JsonObject
        {
            ["shared"] = campaign.Runner.Packs.Shared,
            ["spaces"] = campaign.Runner.Packs.Spaces,
            ["items"] = shared,
            ["by_member"] = byMember,
        };
    }

    private static JsonObject ProjectItemCopy(
        RuleSet rules,
        ItemCopy copy,
        string place,
        int? displayCell,
        string? displayMember,
        string? displaySlot,
        int? displaySlotPosition = null)
    {
        JsonArray tags = rules.Tags.TryGetValue(copy.Item, out HashSet<string>? tagSet)
            ? new JsonArray(tagSet.Order(StringComparer.Ordinal).Select(t => (JsonNode)t).ToArray())
            : [];
        JsonArray conditions = new(copy.Conditions.Select(c => (JsonNode)c.Condition.QualifiedId).ToArray());
        JsonArray inscribed = copy.InscribedSpells is null
            ? []
            : new JsonArray(copy.InscribedSpells.Select(s => (JsonNode)s).ToArray());
        JsonObject stateObj = [];
        foreach ((string key, Value val) in copy.State)
        {
            stateObj[key] = val.Type switch
            {
                ExprType.Boolean => JsonValue.Create(val.Boolean),
                ExprType.Number => JsonValue.Create(val.Number),
                _ => JsonValue.Create(val.Text),
            };
        }

        return new JsonObject
        {
            ["place"] = place,
            ["cell"] = displayCell,
            ["member"] = displayMember,
            ["slot"] = displaySlot,
            ["slot_position"] = displaySlotPosition,
            ["id"] = copy.Item.QualifiedId,
            ["local_id"] = copy.Item.Id,
            ["name"] = copy.DisplayName,
            ["identified"] = copy.Identified,
            ["cursed"] = copy.Cursed,
            ["charges"] = copy.Charges,
            ["count"] = copy.Count,
            ["level"] = copy.Level,
            ["owner"] = copy.Owner,
            ["is_container"] = copy.IsContainer,
            ["contents_count"] = copy.Contents.Count(c => c is not null),
            ["tags"] = tags,
            ["conditions"] = conditions,
            ["inscribed_spells"] = inscribed,
            ["state"] = stateObj,
        };
    }

    private static ScriptArg QueryItemAt(CampaignContext campaign, IReadOnlyList<Value> args)
    {
        string placeKey = args[0].Text;
        ResolvedItemPlace? resolved = ItemPlaceResolver.TryResolve(campaign.Runner, placeKey);
        if (resolved is null)
        {
            return ScriptArg.Null;
        }

        return ScriptArg.Record(BuildItemCopyRecord(
            campaign.Rules,
            resolved.Copy,
            resolved.Place.Key,
            resolved.DisplayCell,
            resolved.DisplayMember,
            resolved.DisplaySlot,
            resolved.DisplaySlotPosition).ToArray());
    }

    private static ScriptArg QueryItemsIn(CampaignContext campaign, IReadOnlyList<Value> args)
    {
        string holder = args[0].Text.Trim();
        Definition area = campaign.Campaign.Area;
        if (args.Count > 1 && !string.IsNullOrWhiteSpace(args[1].Text))
        {
            string areaArg = args[1].Text.Trim();
            area = campaign.Rules.Find(DefinitionTypes.Area, areaArg, out _)
                ?? campaign.Rules.OfType(DefinitionTypes.Area).FirstOrDefault(a => string.Equals(a.Id, areaArg, StringComparison.OrdinalIgnoreCase))
                ?? throw new Kernel.Scripts.ScriptValueException($"items_in(\"{holder}\", \"{areaArg}\"): unknown area '{areaArg}'.");
        }

        IEnumerable<EnumeratedItemCopy> copies;
        if (string.Equals(holder, "pack", StringComparison.OrdinalIgnoreCase))
        {
            if (campaign.Runner.Packs.Shared)
            {
                copies = ItemPlaceResolver.EnumeratePack(campaign.Campaign.Inventory, campaign.Campaign.Characters.Id, null, shared: true);
            }
            else
            {
                List<EnumeratedItemCopy> all = [.. ItemPlaceResolver.EnumeratePack(campaign.Campaign.Inventory, campaign.Campaign.Characters.Id, null, shared: true)];
                for (int i = 0; i < campaign.Campaign.Party.Count; i++)
                {
                    Character m = campaign.Campaign.Party[i];
                    all.AddRange(ItemPlaceResolver.EnumeratePack(m.Pack, m.Id, m.Name));
                }

                copies = all;
            }
        }
        else if (string.Equals(holder, "shared", StringComparison.OrdinalIgnoreCase))
        {
            copies = ItemPlaceResolver.EnumeratePack(campaign.Campaign.Inventory, campaign.Campaign.Characters.Id, null, shared: true);
        }
        else if (string.Equals(holder, "vault", StringComparison.OrdinalIgnoreCase))
        {
            copies = ItemPlaceResolver.EnumerateVault(campaign.Runner);
        }
        else if (holder.StartsWith("member:", StringComparison.OrdinalIgnoreCase))
        {
            if (campaign.Campaign.Characters.AllCharacters.Find(holder[7..].Trim()) is not Character m)
            {
                return ScriptArg.Records([]);
            }

            copies = ItemPlaceResolver.EnumeratePack(m.Pack, m.Id, m.Name);
        }
        else if (holder.StartsWith("equipment:", StringComparison.OrdinalIgnoreCase))
        {
            if (campaign.Campaign.Characters.AllCharacters.Find(holder[10..].Trim()) is not Character m)
            {
                return ScriptArg.Records([]);
            }

            copies = ItemPlaceResolver.EnumerateEquipment(campaign.Rules, m);
        }
        else if (holder.StartsWith("object:", StringComparison.OrdinalIgnoreCase))
        {
            // An object in another area is named with it, as a service's stock is.
            string named = holder[7..].Trim();
            int at = named.LastIndexOf('@');
            Definition? within = at < 0 ? area : campaign.Rules.Find(DefinitionTypes.Area, named[..at], out _);
            copies = within is null ? [] : ItemPlaceResolver.EnumerateObject(campaign.Runner, within, named[(at + 1)..]);
        }
        else if (holder.StartsWith("character:", StringComparison.OrdinalIgnoreCase))
        {
            copies = campaign.Campaign.Characters.AllCharacters.Find(holder["character:".Length..].Trim()) is Character carrier
                ? ItemPlaceResolver.EnumerateCarried(campaign.Rules, carrier)
                : [];
        }
        else if (holder.StartsWith("inside:", StringComparison.OrdinalIgnoreCase))
        {
            copies = ItemPlaceResolver.EnumerateNested(campaign.Runner, holder[7..].Trim());
        }
        else if (EntityPlace.TryParse(holder, out _))
        {
            copies = ItemPlaceResolver.EnumerateNested(campaign.Runner, holder);
        }
        else if (holder.StartsWith("floor:", StringComparison.OrdinalIgnoreCase))
        {
            string[] parts = holder[6..].Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length != 2
                || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int fx)
                || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int fy))
            {
                throw new Kernel.Scripts.ScriptValueException($"items_in(\"{holder}\"): floor coordinates must be 'floor:<x>,<y>'.");
            }

            copies = ItemPlaceResolver.EnumerateFloor(campaign.Runner, area, fx, fy);
        }
        else
        {
            throw new Kernel.Scripts.ScriptValueException($"items_in(\"{holder}\"): unknown holder. Expected pack, shared, vault, member:<character id>, equipment:<character id>, object:<id>, character:<id>, floor:<x>,<y>, or inside:<container_place>.");
        }

        return ItemCopies(campaign, copies);
    }

    /// <summary>A list of <see cref="ItemCopyInfo"/>.</summary>
    internal static ScriptArg ItemCopies(CampaignContext campaign, IEnumerable<EnumeratedItemCopy> copies) => ScriptArg.Records(copies
        .Select(e => BuildItemCopyRecord(campaign.Rules, e.Copy, e.Place.Key, e.DisplayCell, e.DisplayMember, e.DisplaySlot, e.DisplaySlotPosition)));

    private static IReadOnlyList<(string Name, ScriptArg Value)> BuildItemCopyRecord(
        RuleSet rules,
        ItemCopy copy,
        string place,
        int? displayCell,
        string? displayMember,
        string? displaySlot,
        int? displaySlotPosition = null)
    {
        IReadOnlyList<string> tags = rules.Tags.TryGetValue(copy.Item, out HashSet<string>? tagSet)
            ? tagSet.Order(StringComparer.Ordinal).ToList()
            : [];
        IReadOnlyList<string> conditions = copy.Conditions.Select(c => c.Condition.QualifiedId).ToList();
        IReadOnlyList<string> inscribed = copy.InscribedSpells ?? [];
        List<IReadOnlyList<(string Name, ScriptArg Value)>> states = copy.State
            .Select(entry => (IReadOnlyList<(string Name, ScriptArg Value)>)
            [
                ("key", ScriptArg.Of(entry.Key)),
                ("type", ScriptArg.Of(ExprTypes.Name(entry.Value.Type))),
                ("flag", ScriptArg.Of(entry.Value.Type == ExprType.Boolean && entry.Value.Boolean)),
                ("number", ScriptArg.Of(entry.Value.Type == ExprType.Number ? entry.Value.Number : 0m)),
                ("text", ScriptArg.Of(entry.Value.Type == ExprType.Text ? entry.Value.Text : entry.Value.ToString())),
            ])
            .ToList();

        return
        [
            ("place", ScriptArg.Of(place)),
            ("cell", displayCell is int c ? ScriptArg.Of(c) : ScriptArg.Null),
            ("member", displayMember is not null ? ScriptArg.Of(displayMember) : ScriptArg.Null),
            ("slot", displaySlot is not null ? ScriptArg.Of(displaySlot) : ScriptArg.Null),
            ("slot_position", displaySlotPosition is int sp ? ScriptArg.Of(sp) : ScriptArg.Null),
            ("id", ScriptArg.Of(copy.Item.QualifiedId)),
            ("local_id", ScriptArg.Of(copy.Item.Id)),
            ("name", ScriptArg.Of(copy.DisplayName)),
            ("identified", ScriptArg.Of(copy.Identified)),
            ("cursed", ScriptArg.Of(copy.Cursed)),
            ("charges", copy.Charges is int ch ? ScriptArg.Of(ch) : ScriptArg.Null),
            ("count", ScriptArg.Of(copy.Count)),
            ("level", copy.Level is int lvl ? ScriptArg.Of(lvl) : ScriptArg.Null),
            ("owner", copy.Owner is not null ? ScriptArg.Of(copy.Owner) : ScriptArg.Null),
            ("is_container", ScriptArg.Of(copy.IsContainer)),
            ("contents_count", ScriptArg.Of(copy.Contents.Count(c => c is not null))),
            ("tags", ScriptArg.List(tags)),
            ("conditions", ScriptArg.List(conditions)),
            ("inscribed_spells", ScriptArg.List(inscribed)),
            ("state", ScriptArg.Map(copy.State)),
            ("states", ScriptArg.Records(states)),
        ];
    }

    private static JsonNode ProjectBalances(CampaignContext campaign)
    {
        JsonObject totals = [];
        foreach ((Definition currency, decimal total) in CurrencyLedger.Snapshot(campaign.Campaign.Party, campaign.Rules))
        {
            totals[currency.Id] = total;
        }

        JsonObject byMember = [];
        foreach (Character m in campaign.Campaign.Party)
        {
            JsonObject memberBals = [];
            foreach (KeyValuePair<string, decimal> b in m.Balances.OrderBy(e => e.Key, StringComparer.Ordinal))
            {
                memberBals[b.Key] = b.Value;
            }

            byMember[m.Id] = memberBals;
        }

        return new JsonObject
        {
            ["totals"] = totals,
            ["by_member"] = byMember,
        };
    }

    private static Value? ReadCampaignVariable(DomainContext context, string member)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Definition? variable = FindVariable(campaign.Rules.Variables, member);
        if (variable is null)
        {
            return null;
        }

        if (campaign.Campaign.Variables.TryGetValue(variable.Id, out Value value))
        {
            return value;
        }

        return InitialVariableValue(campaign, variable);
    }

    private static Value? ReadAreaVariable(DomainContext context, string member)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Definition? variable = FindVariable(campaign.Rules.AreaVariables, member);
        if (variable is null)
        {
            return null;
        }

        Dictionary<string, Value> areaValues = campaign.Campaign.ValuesFor(campaign.Campaign.Area);
        if (areaValues.TryGetValue(variable.Id, out Value value))
        {
            return value;
        }

        return InitialVariableValue(campaign, variable);
    }

    private static Definition? FindVariable(IReadOnlyDictionary<string, Definition> map, string member)
    {
        if (map.TryGetValue(member, out Definition? byLocal))
        {
            return byLocal;
        }

        int colon = member.IndexOf(':', StringComparison.Ordinal);
        if (colon > 0 && map.TryGetValue(member[(colon + 1)..], out Definition? byQualified) && byQualified.QualifiedId == member)
        {
            return byQualified;
        }

        return null;
    }

    private static Value? InitialVariableValue(CampaignContext campaign, Definition variable)
    {
        if (!variable.Json.TryGetProperty("initial", out _))
        {
            return null;
        }

        return new Evaluator(campaign.Rules, null).Evaluate(
            campaign.Rules.Expression(variable, "$.initial"),
            campaign.Runner.Operations.Scope(null));
    }

    private static Value? ReadCampaign(DomainContext context, string member)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        CampaignState state = campaign.Campaign;
        CalendarDate now = campaign.Runner.CurrentDate;
        return member switch
        {
            "area" => Value.Of(state.Area.QualifiedId),
            "steps" => Value.Of((decimal)state.ElapsedSteps),
            "turns" => Value.Of((decimal)state.ElapsedTurns),
            "days" => Value.Of(state.ElapsedDays),
            "now_ms" => Value.Of((decimal)context.NowMs),
            "game_ms" => Value.Of((decimal)state.Time.GameMs),
            "hour" => Value.Of(now.HourOfDay),
            "minute" => Value.Of((decimal)now.Minute),
            "day" => Value.Of((decimal)now.Day),
            "month" => Value.Of((decimal)now.Month),
            "year" => Value.Of((decimal)now.Year),
            "is_day" => Value.Of(now.IsDaylight),
            "date" => Value.Of(now.Formatted),
            "paused" => Value.Of(campaign.Runner.Paused),
            "clock_mode" => Value.Of(campaign.Runner.EvaluateClock(state.Area).Mode),
            "x" => Value.Of((decimal)state.X),
            "y" => Value.Of((decimal)state.Y),
            "facing" => Value.Of(Facings.Name(state.Facing)),
            "transport" => Value.Of(state.Transport?.QualifiedId ?? ""),
            _ => null,
        };
    }

    internal static TacticalBody? FindPartyBody(CampaignContext campaign)
    {
        string areaId = campaign.Campaign.Area.QualifiedId;
        if (campaign.State.Find(TacticsDomain.Section) is not TacticsState tactics
            || !tactics.Areas.TryGetValue(areaId, out SortedDictionary<string, TacticalBody>? bodies)
            || TacticsArea.Find(campaign.Definitions, areaId) is not TacticsArea areaTactics
            || areaTactics.Party is not BodyPlacement partyPlacement)
        {
            return null;
        }

        return bodies.GetValueOrDefault(partyPlacement.Id);
    }

    internal static bool IsMemberDown(CampaignContext campaign, Character member) => DefeatedRule.Holds(campaign.Rules, member);

    internal static string QuoteExpressionText(string text)
    {
        if (!text.Contains('\''))
        {
            return "'" + text + "'";
        }

        if (!text.Contains('"'))
        {
            return "\"" + text + "\"";
        }

        // Split on single quotes and join with double-quoted "'" literals.
        string[] parts = text.Split('\'');
        List<string> pieces = [];
        for (int i = 0; i < parts.Length; i++)
        {
            if (parts[i].Length > 0)
            {
                pieces.Add("'" + parts[i] + "'");
            }

            if (i + 1 < parts.Length)
            {
                pieces.Add("\"'\"");
            }
        }

        return pieces.Count == 0 ? "''" : string.Join(" + ", pieces);
    }

    private static ScriptArg QueryCombatClock(CampaignContext campaign)
    {
        CombatRunner? combat = campaign.Runner.Fights.ActiveCombatRunner;
        if (combat is null)
        {
            return ScriptArg.Record(
            [
                ("active", ScriptArg.Of(false)),
                ("schedule_mode", ScriptArg.Of("none")),
                ("round", ScriptArg.Of(0)),
                ("tick", ScriptArg.Of(0)),
                ("ticks_per_round", ScriptArg.Of(0)),
                ("direction", ScriptArg.Of("descending")),
                ("active_actor", ScriptArg.Null),
                ("active_slot_id", ScriptArg.Null),
                ("active_slot_index", ScriptArg.Of(-1)),
            ]);
        }

        CombatClockObservation clock = combat.ObserveClock();
        return ScriptArg.Record(
        [
            ("active", ScriptArg.Of(true)),
            ("schedule_mode", ScriptArg.Of(clock.ScheduleMode)),
            ("round", ScriptArg.Of(clock.Round)),
            ("tick", ScriptArg.Of(clock.Tick)),
            ("ticks_per_round", ScriptArg.Of(clock.TicksPerRound)),
            ("direction", ScriptArg.Of(clock.Direction)),
            ("active_actor", combat.ActiveActor is not null ? ScriptArg.Of(combat.ActiveActor.Id) : ScriptArg.Null),
            ("active_slot_id", clock.ActiveSlotId is not null ? ScriptArg.Of(clock.ActiveSlotId) : ScriptArg.Null),
            ("active_slot_index", ScriptArg.Of(clock.ActiveSlotIndex)),
        ]);
    }

    private static ScriptArg QueryCombatSchedule(CampaignContext campaign)
    {
        CombatRunner? combat = campaign.Runner.Fights.ActiveCombatRunner;
        if (combat is null)
        {
            return ScriptArg.Records([]);
        }

        List<IReadOnlyList<(string Name, ScriptArg Value)>> records = [];
        foreach (CombatScheduleSlotState slot in combat.ObserveScheduledSlots())
        {
            records.Add(
            [
                ("id", ScriptArg.Of(slot.Id)),
                ("actor", ScriptArg.Of(slot.ActorId)),
                ("tick", ScriptArg.Of(slot.Tick)),
                ("slot", ScriptArg.Of(slot.SlotIndex)),
                ("order", ScriptArg.Of(slot.Order)),
                ("action", slot.ActionId is not null ? ScriptArg.Of(slot.ActionId) : ScriptArg.Null),
                ("targets", ScriptArg.List(slot.TargetIds ?? [])),
                ("tag", slot.Tag is not null ? ScriptArg.Of(slot.Tag) : ScriptArg.Null),
                ("priority", ScriptArg.Of(slot.Priority)),
                ("executed", ScriptArg.Of(slot.Executed)),
            ]);
        }

        return ScriptArg.Records(records);
    }

    private static ScriptArg QueryCombatOrders(CampaignContext campaign)
    {
        CombatRunner? combat = campaign.Runner.Fights.ActiveCombatRunner;
        if (combat is null)
        {
            return ScriptArg.Records([]);
        }

        Dictionary<string, CombatOrderState> orderMap = combat.ObserveCombatantOrders()
            .ToDictionary(o => o.ActorId, StringComparer.Ordinal);
        List<IReadOnlyList<(string Name, ScriptArg Value)>> records = [];
        foreach (CombatSide side in combat.Sides)
        {
            foreach (Combatant member in side.Members)
            {
                orderMap.TryGetValue(member.Id, out CombatOrderState? order);
                Dictionary<string, Value> trackMap = new(StringComparer.Ordinal);
                foreach ((string trackId, TrackValue tv) in member.Creature.Tracks)
                {
                    if (tv.Current is decimal cur)
                    {
                        trackMap[trackId] = Value.Of(cur);
                    }
                }

                Dictionary<string, Value> poolMap = new(StringComparer.Ordinal);
                foreach ((string poolId, ResourcePoolValue pv) in member.Creature.Pools)
                {
                    poolMap[poolId] = Value.Of(pv.Current);
                }

                Dictionary<string, Value> budgetMap = new(StringComparer.Ordinal);
                foreach ((string budgetId, int rem) in member.Budget)
                {
                    budgetMap[budgetId] = Value.Of(rem);
                }

                Dictionary<string, Value> itemChargesMap = new(StringComparer.Ordinal);
                foreach (CombatItem itemCopy in member.Items)
                {
                    int ch = itemCopy.Copy.Charges ?? itemCopy.Copy.Count;
                    if (!itemChargesMap.TryGetValue(itemCopy.Item.QualifiedId, out Value existing) || ch > existing.Number)
                    {
                        itemChargesMap[itemCopy.Item.QualifiedId] = Value.Of(ch);
                    }
                }

                records.Add(
                [
                    ("actor", ScriptArg.Of(member.Id)),
                    ("name", ScriptArg.Of(member.DisplayName)),
                    ("side", ScriptArg.Of(member.Side)),
                    ("group", ScriptArg.Of(member.Group)),
                    ("row", ScriptArg.Of(member.Row)),
                    ("depth", ScriptArg.Of(member.Depth)),
                    ("defeated", ScriptArg.Of(member.Defeated)),
                    ("order", ScriptArg.Of(order?.Order ?? string.Empty)),
                    ("stance", ScriptArg.Of(order?.Stance ?? string.Empty)),
                    ("action", order?.ActionId is not null ? ScriptArg.Of(order.ActionId) : ScriptArg.Null),
                    ("targets", ScriptArg.List(order?.TargetIds ?? [])),
                    ("x", ScriptArg.Of(member.Creature.Position is Cell pos ? pos.X : -1)),
                    ("y", ScriptArg.Of(member.Creature.Position is Cell posY ? posY.Y : -1)),
                    ("tracks", ScriptArg.Map(trackMap)),
                    ("pools", ScriptArg.Map(poolMap)),
                    ("budget", ScriptArg.Map(budgetMap)),
                    ("conditions", ScriptArg.List(member.Creature.Conditions.Select(c => c.QualifiedId).ToList())),
                    ("item_charges", ScriptArg.Map(itemChargesMap)),
                ]);
            }
        }

        return ScriptArg.Records(records);
    }

    private static ScriptArg QueryCombatEffects(CampaignContext campaign, IReadOnlyList<Value> args)
    {
        CombatRunner? combat = campaign.Runner.Fights.ActiveCombatRunner;
        if (combat is null)
        {
            return ScriptArg.Records([]);
        }

        string? tagFilter = args.Count >= 1 && !string.IsNullOrWhiteSpace(args[0].Text) ? args[0].Text.Trim() : null;
        string? kindFilter = args.Count >= 2 && !string.IsNullOrWhiteSpace(args[1].Text) ? args[1].Text.Trim() : null;
        List<IReadOnlyList<(string Name, ScriptArg Value)>> records = [];
        foreach (CombatTimedEffectState eff in combat.ObserveTimedEffects())
        {
            if (tagFilter is not null && !string.Equals(eff.Tag, tagFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (kindFilter is not null && !string.Equals(eff.Kind, kindFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            records.Add(
            [
                ("id", ScriptArg.Of(eff.Id)),
                ("kind", ScriptArg.Of(eff.Kind)),
                ("tag", ScriptArg.Of(eff.Tag)),
                ("name", ScriptArg.Of(eff.Name)),
                ("scope", ScriptArg.Of(eff.Scope)),
                ("target_side", ScriptArg.Of(eff.TargetSide ?? -1)),
                ("target_group", ScriptArg.Of(eff.TargetGroup ?? -1)),
                ("target_actor", eff.TargetActorId is not null ? ScriptArg.Of(eff.TargetActorId) : ScriptArg.Null),
                ("owner", ScriptArg.Of(eff.OwnerId)),
                ("power", ScriptArg.Of(eff.Power)),
                ("remaining_rounds", ScriptArg.Of(eff.RemainingRounds)),
                ("tick_at", eff.TickAt is int ta ? ScriptArg.Of(ta) : ScriptArg.Null),
                ("tick_phase", ScriptArg.Of(eff.TickPhase)),
                ("decay", ScriptArg.Of(eff.DecayPerRound)),
            ]);
        }

        return ScriptArg.Records(records);
    }

    private static ScriptArg QueryRoamingParties(CampaignContext campaign)
    {
        List<IReadOnlyList<(string Name, ScriptArg Value)>> records = [];
        foreach ((string id, string name, RoamingPartyState rp) in campaign.Runner.Actors.AllRoamingParties())
        {
            RoamingPlan plan = campaign.Runner.Actors.PlanOf(id);
            records.Add(
            [
                ("id", ScriptArg.Of(id)),
                ("name", ScriptArg.Of(name)),
                ("area", ScriptArg.Of(rp.AreaId)),
                ("x", ScriptArg.Of(rp.X)),
                ("y", ScriptArg.Of(rp.Y)),
                ("location", rp.Location is not null ? ScriptArg.Of(rp.Location) : ScriptArg.Null),
                ("target_location", rp.TargetLocation is not null ? ScriptArg.Of(rp.TargetLocation) : ScriptArg.Null),
                ("activity", ScriptArg.Of(rp.Activity)),
                ("status", ScriptArg.Of(rp.Status)),
                ("hostile", ScriptArg.Of(rp.Hostile)),
                ("passable", ScriptArg.Of(rp.Passable)),
                ("faction", rp.Faction is not null ? ScriptArg.Of(rp.Faction) : ScriptArg.Null),
                ("health", ScriptArg.Of(rp.Health)),
                ("route_index", ScriptArg.Of(plan.Stop)),
                ("wait_remaining", ScriptArg.Of(plan.Wait)),
                ("next_stop", ScriptArg.Of(plan.NextStop)),
                ("items", ScriptArg.List(rp.CarriedItems)),
                ("currency", rp.CurrencyId is not null ? ScriptArg.Of(rp.CurrencyId) : ScriptArg.Null),
                ("currency_amount", ScriptArg.Of(rp.CurrencyAmount)),
                ("log", ScriptArg.List(rp.Log)),
                ("data", ScriptArg.Map(rp.Data)),
            ]);
        }

        return ScriptArg.Records(records);
    }
}
