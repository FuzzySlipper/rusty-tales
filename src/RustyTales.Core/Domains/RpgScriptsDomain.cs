using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Scripts;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Core.Domains;

/// <summary>
/// The RPG's hook and event points (<see cref="RpgHooks"/>: authored campaign
/// events, combat behavior guards and ranks), which a module's script or a
/// native module domain answers; the <c>operations</c> definitions a native
/// domain or a script runs on a creature; and the script operations that act on
/// the game through the domain context (<c>set_variable</c>,
/// <c>run_operations</c>, <c>run_event</c>, <c>start_action</c>). The campaign
/// runner raises the event and the behavior controller asks the hooks; this
/// domain declares them.
/// </summary>
public sealed class RpgScriptsDomain : ITalesDomain
{
    /// <summary><c>{ "op": "set_variable", "variable": "crypt:gate_open", "value": true }</c>.</summary>
    public static DefinitionType SetVariable { get; } = new(
        "set_variable",
        "Sets a campaign variable, as a set event does, with a variable fact; the value has the variable's value_type.",
        [
            new("variable", new ReferenceKind("variable"), true, "The variable (module:id)."),
            new("value", new ScalarKind(), true, "Its new value: a number, true or false, or text, as the variable's value_type says."),
        ],
        """{ "op": "set_variable", "variable": "crypt:gate_open", "value": true }""");

    /// <summary>A named list of operations a native domain or a script runs on one creature.</summary>
    public static DefinitionType Operations { get; } = new(
        "operations",
        "A named list of ruleset operations a native module domain (DomainContext.RunOperations) or a script (op run_operations) runs on one creature: a party member, or a member of a body in a tactical area. Self is that creature. A creature they leave down falls as a blow would leave it.",
        [
            new("operations", new ListKind(new OperationKind(Roots.Self | Roots.Campaign | Roots.Area, OperationTypes.CampaignSafe.Select(op => op.Name).ToArray())), true,
                "Campaign-safe operations run on the creature named (damage and heal need an explicit track)."),
        ],
        """{ "type": "operations", "id": "scald", "operations": [ { "op": "damage", "track": "hp", "amount": "1d4" }, { "op": "apply_condition", "condition": "scalded", "duration_ms": "2000" } ] }""");

    /// <summary><c>{ "op": "run_operations", "operations": "crypt:scald", "creature": "Ada" }</c>.</summary>
    public static DefinitionType RunOperationsOp { get; } = new(
        "run_operations",
        "Runs an operations definition on a creature: a party member by name, or a member of a body in the tactical area by ID (rats.1).",
        [
            new("operations", new ReferenceKind("operations"), true, "The operations definition (module:id)."),
            new("creature", new TextKind(), true, "Who they run on."),
        ],
        """{ "op": "run_operations", "operations": "crypt:scald", "creature": "Ada" }""");

    /// <summary><c>{ "op": "run_event", "event": "crypt:collapse" }</c>.</summary>
    public static DefinitionType RunEventOp { get; } = new(
        "run_event",
        "Runs an event and the chain it starts; while the game waits for the player (a menu, a choice) it is queued and runs once nothing waits.",
        [
            new("event", new ReferenceKind("event"), true, "The event (module:id)."),
        ],
        """{ "op": "run_event", "event": "crypt:collapse" }""");

    /// <summary><c>{ "op": "start_action", "actor": "Ada", "action": "rules:slash", "at": "rats" }</c>.</summary>
    public static DefinitionType StartActionOp { get; } = new(
        "start_action",
        "Starts a timed action in the tactical area as the act command would: the same readiness, costs, interrupts and hooks.",
        [
            new("actor", new TextKind(), true, "Who acts: a party member by name, or a body's member by ID."),
            new("action", new ReferenceKind("timed_action"), true, "The timed action (module:id)."),
            new("at", new TextKind(), false, "The body to aim at, by ID; without it, the action picks its own target."),
        ],
        """{ "op": "start_action", "actor": "Ada", "action": "rules:slash", "at": "rats" }""");

    /// <summary><c>{ "op": "defeat_party", "reason": "The commander has fallen." }</c>.</summary>
    public static DefinitionType DefeatPartyOp { get; } = new(
        "defeat_party",
        "Triggers the standard party defeat pipeline (party.defeat hook, wipe policy or campaign end, and party.defeated event), even when other members remain standing.",
        [
            new("reason", new TextKind(), false, "Optional narration emitted before party defeat triggers."),
        ],
        """{ "op": "defeat_party", "reason": "The commander has fallen." }""");

    /// <summary><c>{ "op": "command", "line": "cast Serena fire_bolt" }</c>.</summary>
    public static DefinitionType CommandOp { get; } = new(
        "command",
        "Dispatches any registered deterministic domain command (cast, equip, use, craft, buy, sell, travel, rest, hotbar, act, etc.) through CampaignRunner with recursion protection.",
        [
            new("line", new TextKind(), true, "The command line to execute, exactly as typed in tales play or the in-game console."),
        ],
        """{ "op": "command", "line": "cast Serena fire_bolt" }""");

    /// <summary><c>{ "op": "apply", "creature": "Ada", "do": { "op": "give_currency", "currency": "rules:gold", "amount": "250" } }</c>.</summary>
    public static DefinitionType ApplyOp { get; } = new(
        "apply",
        "Runs one inline OperationTypes entry (\"do\") or a list (\"operations\") directly against a party member (defaults to party leader) or tactical creature, without pre-authoring an operations definition.",
        [
            new("creature", new TextKind(), false, "Optional party member name or tactical body member ID (defaults to party leader)."),
            new("do", new TypeNameKind("InlineOp", "one inline campaign-safe operation"), false, "A single inline operation object."),
            new("operations", new ListKind(new TypeNameKind("InlineOp", "inline campaign-safe operation")), false, "An array of inline operation objects run in order."),
        ],
        """{ "op": "apply", "do": { "op": "give_currency", "currency": "rules:gold", "amount": "250" } }""");

    /// <summary><c>{ "op": "event", "event": { "kind": "combat", "encounter": "world:arena_bout" } }</c>.</summary>
    public static DefinitionType InlineEventOp { get; } = new(
        "event",
        "Runs any registered or built-in campaign event kind inline (combat, shop, treasure, blast, observe, transfer_item, teleport, text, etc.), queuing it if the game is currently awaiting input.",
        [
            new("event", new TypeNameKind("InlineEvent", "inline campaign event payload"), true, "An inline event object whose \"kind\" matches any registered or built-in event kind."),
        ],
        """{ "op": "event", "event": { "kind": "combat", "encounter": "world:arena_bout" } }""");

    /// <summary><c>{ "op": "play_sound", "sound": "art:sfx_pot_shatter" }</c>.</summary>
    public static DefinitionType PlaySoundOp { get; } = new(
        "play_sound",
        "Plays a one-shot sound or sound_bank definition (optionally spatialized at a 3D world position or grid cell).",
        [
            new("sound", new TextKind(), true, "Qualified or local ID of a sound or sound_bank definition."),
            new("bus", new EnumKind(["sfx", "ui", "ambient"]), false, "Audio bus (default \"sfx\")."),
            new("volume", new NumberKind(), false, "Optional volume multiplier (> 0; default 1)."),
            new("pitch", new NumberKind(), false, "Optional pitch multiplier (> 0; default 1)."),
            new("pos", new ObjectKind([
                new("x", new NumberKind(), true, "World X coordinate (east)."),
                new("y", new NumberKind(), true, "World Y coordinate (south)."),
                new("z", new NumberKind(), false, "Optional world Z elevation (defaults to ground height)."),
            ]), false, "Optional 3D world position for spatial playback."),
            new("at", new ListKind(new NumberKind(), 2), false, "Optional [x, y] shorthand position for spatial playback."),
            new("range", new NumberKind(), false, "Optional spatial attenuation max range in world units (default 12)."),
        ],
        """{ "op": "play_sound", "sound": "art:sfx_pot_shatter", "pos": { "x": 4.5, "y": 6.5, "z": 0.4 } }""");

    /// <summary><c>{ "op": "spawn_fx", "fx": "art:fx_pot_shatter", "pos": { "x": 4.5, "y": 6.5 } }</c>.</summary>
    public static DefinitionType SpawnFxOp { get; } = new(
        "spawn_fx",
        "Spawns a one-shot fx definition in the current area at a world position, grid cell, or the party's current position.",
        [
            new("fx", new ReferenceKind("fx"), true, "The fx definition (module:id)."),
            new("pos", new ObjectKind([
                new("x", new NumberKind(), true, "World X coordinate (east)."),
                new("y", new NumberKind(), true, "World Y coordinate (south)."),
                new("z", new NumberKind(), false, "Optional world Z elevation (defaults to ground height)."),
            ]), false, "Optional 3D world position (defaults to party position when omitted)."),
            new("at", new ListKind(new NumberKind(), 2), false, "Optional [x, y] grid/world shorthand position."),
            new("duration", new NumberKind(), false, "Optional lifetime in seconds (> 0; default 1.0)."),
            new("decal_duration", new NumberKind(), false, "Optional ground decal lifetime in seconds (>= 0; default 0)."),
        ],
        """{ "op": "spawn_fx", "fx": "art:fx_pot_shatter", "pos": { "x": 4.5, "y": 6.5, "z": 0.3 }, "duration": 0.8 }""");

    /// <summary><c>{ "op": "set_door_surface", "door": "red_bulkhead", "surface": "door_unlocked", "jamb_surface": "trim_green" }</c>.</summary>
    public static DefinitionType SetDoorSurfaceOp { get; } = new(
        "set_door_surface",
        "Overrides (or resets) a voxel map door's leaf surface and/or doorway jamb trim surface at runtime from TypeScript.",
        [
            new("door", new TextKind(), true, "Authored door ID (from area.doors[].id) or canonical edge key."),
            new("surface", new TextKind(), false, "Surface name in the area's voxels.surfaces for the door leaf, or \"\" to reset to authored."),
            new("jamb_surface", new TextKind(), false, "Surface name in the area's voxels.surfaces for the doorway lintel and jamb posts, or \"\" to reset to authored."),
            new("reset", new BooleanKind(), false, "If true, removes all surface overrides for this door."),
            new("area", new ReferenceKind("area"), false, "Optional target area (defaults to current area)."),
        ],
        """{ "op": "set_door_surface", "door": "red_bulkhead", "surface": "door_open_green", "jamb_surface": "trim_green" }""");

    /// <summary><c>{ "op": "set_light", "id": "alarm_1", "on": true, "color": "#ff2222", "mode": "strobe", "speed": 2.5, "min_intensity": 0.1 }</c>.</summary>
    public static DefinitionType SetLightOp { get; } = new(
        "set_light",
        "Updates an authored area/place_mesh point light or spawns/mutates/removes a dynamic runtime point light (works in voxel, classic, mesh_kit, continuous, and place_mesh areas; persists in saves).",
        [
            new("id", new TextKind(), true, "Light ID (existing authored light ID to override, or new ID to spawn a dynamic runtime light)."),
            new("on", new BooleanKind(), false, "Optional explicit enabled flag (true = on, false = off)."),
            new("action", new EnumKind(["on", "off", "toggle"]), false, "Optional toggle action (\"on\", \"off\", or \"toggle\")."),
            new("color", new TextKind(), false, "Optional hex color (#rgb or #rrggbb)."),
            new("intensity", new NumberKind(), false, "Optional light intensity (> 0)."),
            new("range", new NumberKind(), false, "Optional light range in world units (> 0)."),
            new("mode", new EnumKind(PlaceMeshDomain.LightModes), false, "Optional animation mode: \"steady\", \"flicker\", \"pulse\", or \"strobe\"."),
            new("speed", new NumberKind(), false, "Optional animation speed multiplier (> 0)."),
            new("min_intensity", new NumberKind(), false, "Optional minimum intensity fraction during animation (0..1)."),
            new("pos", new ListKind(new NumberKind(), 3), false, "Optional [x, y, z] world position in Tales coordinates (moves an existing light or places a new dynamic light)."),
            new("at", new ListKind(new NumberKind(), 2), false, "Optional [x, y] grid cell shorthand placing the light at [x + 0.5, y + 0.5, height]."),
            new("height", new NumberKind(), false, "Optional Z height in world units used with \"at\" (default 0.75)."),
            new("remove", new BooleanKind(), false, "If true, removes a dynamic light or clears runtime overrides on an authored light."),
            new("area", new ReferenceKind("area"), false, "Optional target area (defaults to current area)."),
        ],
        """{ "op": "set_light", "id": "reactor_alarm", "on": true, "color": "#ff2222", "mode": "strobe", "speed": 2.5, "min_intensity": 0.1 }""");

    /// <summary><c>{ "op": "advance_levels", "member": "aria" }</c>.</summary>
    public static DefinitionType AdvanceLevelsOp { get; } = new(
        "advance_levels",
        "Applies all due experience levels for one party member (by stable ID, name, or 1-based index) or every ready party member in deterministic 1..N order when member is omitted, firing advancement.level_up once per earned level.",
        [
            new("member", new TextKind(), false, "Optional party member stable ID, name, or 1-based index; omit to advance every ready party member in order."),
            new("ignore_training", new BooleanKind(), false, "If true, advances even when the ruleset declares advancement.training (default false)."),
        ],
        """{ "op": "advance_levels" }""");

    /// <summary><c>{ "op": "award_xp", "amount": 1200, "source": "combat", "survivors": ["aria", "borin"] }</c>.</summary>
    public static DefinitionType AwardXpOp { get; } = new(
        "award_xp",
        "Awards experience through the standard progression pipeline (progression.xp_multiplier, keyed xp modifiers, progression.xp_distribute, and advancement.level_up when auto-levelling).",
        [
            new("amount", new NumberKind(), true, "Base experience amount (>= 0)."),
            new("each", new BooleanKind(), false, "If true, requests giving the full amount to each eligible member rather than splitting (default false)."),
            new("source", new TextKind(), false, "Optional award origin label passed to progression hooks (default \"script\")."),
            new("survivors", new ListKind(new TextKind()), false, "Optional list of surviving party member IDs/names/indices; when omitted, standing status is derived from each member's tracks (level track > 0)."),
        ],
        """{ "op": "award_xp", "amount": 1200, "source": "combat" }""");

    /// <summary><c>{ "op": "change_class", "member": "aria", "class": "rules:mage" }</c>.</summary>
    public static DefinitionType ChangeClassOp { get; } = new(
        "change_class",
        "Changes a party member's class outside a training event: checks advancement.class_change_check, resets level/XP, unequips ineligible gear into pack, and raises advancement.class_changed.",
        [
            new("member", new TextKind(), true, "Party member stable ID, name, or 1-based index."),
            new("class", new ReferenceKind("class"), true, "Target class definition (module:id)."),
            new("keep_hp", new BooleanKind(), false, "Whether to retain the current level-track maximum (defaults to advancement.reclass.keep_hp or true)."),
            new("keep_spells", new BooleanKind(), false, "Whether to retain known spells (defaults to advancement.reclass.keep_spells or true)."),
            new("reset_xp", new BooleanKind(), false, "Whether to reset experience to 0 (default true)."),
            new("force_unequip_cursed", new BooleanKind(), false, "If true, unequips forbidden cursed items instead of refusing (default false)."),
            new("unequip_all_non_cursed", new BooleanKind(), false, "If true, unequips all non-cursed equipped items into the pack while leaving cursed items equipped (defaults to advancement.reclass.unequip_all_non_cursed or false)."),
            new("bypass_requirements", new BooleanKind(), false, "If true, skips race/attribute/reclass.when checks while still firing advancement.class_change_check (default false)."),
            new("age_years", new IntegerKind(), false, "Optional explicit age years to add instead of evaluating advancement.reclass.age_years."),
            new("features", new ListKind(new ReferenceKind("feature")), false, "Optional level-1 feature choices required by the target class."),
        ],
        """{ "op": "change_class", "member": "aria", "class": "rules:mage", "keep_hp": true }""");

    /// <summary><c>{ "op": "grant_feature", "member": "aria", "feature": "rules:iron_will" }</c>.</summary>
    public static DefinitionType GrantFeatureOp { get; } = new(
        "grant_feature",
        "Grants a feature definition directly to a party member (adds it to MilestoneFeatures; respects repeatable unless force is true).",
        [
            new("member", new TextKind(), true, "Party member stable ID, name, or 1-based index."),
            new("feature", new ReferenceKind("feature"), true, "Feature definition (module:id)."),
            new("force", new BooleanKind(), false, "If true, grants even when the member already has a non-repeatable copy (default false)."),
        ],
        """{ "op": "grant_feature", "member": "aria", "feature": "rules:iron_will" }""");

    /// <summary><c>{ "op": "remove_feature", "member": "aria", "feature": "rules:iron_will" }</c>.</summary>
    public static DefinitionType RemoveFeatureOp { get; } = new(
        "remove_feature",
        "Removes a feature granted via MilestoneFeatures from a party member.",
        [
            new("member", new TextKind(), true, "Party member stable ID, name, or 1-based index."),
            new("feature", new ReferenceKind("feature"), true, "Feature definition (module:id)."),
        ],
        """{ "op": "remove_feature", "member": "aria", "feature": "rules:iron_will" }""");

    public static DefinitionType ScheduleSlotOp { get; } = new(
        "schedule_slot",
        "Enqueues a scheduled action or event slot on the active combat round's timeline (used in combat.round_start, combat.schedule, combat.tick, and combat.order hooks).",
        [
            new("actor", new TextKind(), false, "Stable combatant ID (omit or empty string for a non-actor timeline marker/countdown/cloud slot)."),
            new("tick", new IntegerKind(), true, "Tick on the round timeline when this slot executes."),
            new("slot", new IntegerKind(), false, "Optional 0-based action slot index for this combatant."),
            new("order", new TextKind(), false, "Optional rule-defined battle order tag (for example \"fight\", \"parry\", \"hide\", \"spell\", \"counter\")."),
            new("action", new TextKind(), false, "Optional scheduled choice/action/spell/item ID to execute when this slot resolves."),
            new("targets", new ListKind(new TextKind()), false, "Optional list of target combatant IDs for this slot."),
            new("tag", new TextKind(), false, "Optional opaque metadata tag readable in combat.tick and combat.order."),
            new("priority", new IntegerKind(), false, "Optional tie-breaker priority for slots sharing the same tick (higher executes first; default 0)."),
        ],
        """{ "op": "schedule_slot", "actor": "hero-1", "tick": 85, "slot": 0, "order": "fight", "action": "rules:slash", "priority": 10 }""");

    public static DefinitionType AdjustSlotOp { get; } = new(
        "adjust_slot",
        "Modifies or cancels one or more pending scheduled slots on the active combat round's timeline (matching by id, actor, and/or tag).",
        [
            new("id", new TextKind(), false, "Optional exact slot ID (from combat_schedule() or combat.tick)."),
            new("actor", new TextKind(), false, "Optional combatant ID filter."),
            new("tag", new TextKind(), false, "Optional slot tag filter."),
            new("tick", new IntegerKind(), false, "Optional new timeline tick."),
            new("order", new TextKind(), false, "Optional new battle order tag."),
            new("action", new TextKind(), false, "Optional new action ID (empty string clears)."),
            new("priority", new IntegerKind(), false, "Optional new tie-breaker priority."),
            new("cancel", new BooleanKind(), false, "When true, cancels matching pending slots so they will not execute (default false)."),
        ],
        """{ "op": "adjust_slot", "actor": "goblin-1", "tick": 25 }""");

    public static DefinitionType SetCombatOrderOp { get; } = new(
        "set_combat_order",
        "Sets, updates, or clears a combatant's persisted rule-defined battle order and stance metadata in the active combat (readable by combat.legal_actions, combat.order, and combat_orders()).",
        [
            new("actor", new TextKind(), true, "Stable combatant ID."),
            new("order", new TextKind(), false, "Optional rule-defined battle order tag (for example \"fight\", \"parry\", \"hide\", \"spell\")."),
            new("stance", new TextKind(), false, "Optional rule-defined stance tag (for example \"parrying\", \"hidden\", \"blinking\")."),
            new("action", new TextKind(), false, "Optional planned action ID."),
            new("targets", new ListKind(new TextKind()), false, "Optional planned target combatant IDs."),
            new("clear", new BooleanKind(), false, "When true, clears the combatant's stored order and stance (default false)."),
        ],
        """{ "op": "set_combat_order", "actor": "hero-1", "order": "parry", "stance": "parrying" }""");

    public static DefinitionType ApplyCombatEffectOp { get; } = new(
        "apply_combat_effect",
        "Applies a first-class timed combat effect (ward, cloud, barrier, aura, countdown) in the active combat. Persists across mid-combat saves, ticks on round_start / tick / round_end, raises combat.effect_tick, and is readable via combat_effects() and target.combat_effect.<tag>.",
        [
            new("kind", new TextKind(), true, "Ruleset-defined effect category (for example \"ward\", \"cloud\", \"barrier\", \"aura\", \"countdown\")."),
            new("tag", new TextKind(), true, "Ruleset-defined effect tag (for example \"magic_screen\", \"poison_cloud\")."),
            new("name", new TextKind(), false, "Optional display name (defaults to tag)."),
            new("scope", new EnumKind(["battlefield", "side", "group", "actor"]), true, "Who the effect covers: \"battlefield\", \"side\", \"group\", or \"actor\"."),
            new("target_side", new IntegerKind(), false, "Target side index (0 = party, 1 = enemies) for side/group scope."),
            new("target_group", new IntegerKind(), false, "Target group index for group scope."),
            new("target_actor", new TextKind(), false, "Target combatant ID for actor scope (also infers target_side/target_group if omitted)."),
            new("owner", new TextKind(), false, "Optional creator/caster combatant ID (defaults to active actor)."),
            new("power", new NumberKind(), false, "Numeric potency/power (default 1)."),
            new("rounds", new IntegerKind(), true, "Duration in rounds (>= 1)."),
            new("tick_at", new IntegerKind(), false, "Optional action_slots tick when this effect ticks each round."),
            new("tick_phase", new EnumKind(["round_start", "round_end", "tick"]), false, "When this effect ticks: \"tick\" (default when tick_at is set), \"round_start\", or \"round_end\"."),
            new("decay", new NumberKind(), false, "Optional power decay applied after each tick (default 0)."),
            new("stack", new EnumKind(["replace", "max", "add", "separate"]), false, "Stacking policy for matching (tag, scope, target): \"replace\" (default), \"max\", \"add\", or \"separate\"."),
        ],
        """{ "op": "apply_combat_effect", "kind": "ward", "tag": "magic_screen", "name": "Magic Screen", "scope": "side", "target_side": 0, "power": 3, "rounds": 4, "tick_at": 50 }""");

    public static DefinitionType RemoveCombatEffectOp { get; } = new(
        "remove_combat_effect",
        "Removes active timed combat effects in the active combat matching optional id, tag, kind, scope, and target filters.",
        [
            new("id", new TextKind(), false, "Optional exact timed effect ID."),
            new("tag", new TextKind(), false, "Optional effect tag filter."),
            new("kind", new TextKind(), false, "Optional effect kind filter."),
            new("scope", new EnumKind(["any", "battlefield", "side", "group", "actor"]), false, "Optional scope filter (default \"any\")."),
            new("target_side", new IntegerKind(), false, "Optional target side index filter."),
            new("target_group", new IntegerKind(), false, "Optional target group index filter."),
            new("target_actor", new TextKind(), false, "Optional target combatant ID filter."),
        ],
        """{ "op": "remove_combat_effect", "kind": "cloud", "target_side": 0 }""");

    public static DefinitionType ResistSaveOp { get; } = new(
        "resist_save",
        "Runs the shared combat resistance/save resolver from a combat hook (combat.order, combat.tick, combat.effect_tick, etc.) against a live combatant, supporting full, partial (reduced dice_count/amount), and full-resist outcomes with standard shield absorption and hit reactions.",
        [
            new("target", new TextKind(), true, "Target combatant ID in the active combat."),
            new("actor", new TextKind(), false, "Optional source/caster combatant ID (defaults to active actor or target)."),
            new("effect", new TextKind(), true, "Ruleset-defined effect or resistance key (for example \"fire\", \"poison\", \"mental\")."),
            new("threshold", new NumberKind(), true, "Resistance/save threshold."),
            new("full_threshold", new NumberKind(), false, "Optional stronger threshold for full negation (outcome \"resist\" with 0 magnitude)."),
            new("roll", new NumberKind(), false, "Optional explicit save roll (defaults to rolling 1d100 on the combat dice stream)."),
            new("direction", new EnumKind(["under_or_equal", "over_or_equal"]), false, "Whether rolling <= threshold resists (\"under_or_equal\", default) or >= threshold resists (\"over_or_equal\")."),
            new("dice_count", new IntegerKind(), false, "Optional number of dice rolled for magnitude (scaled by partial_scale on partial save)."),
            new("dice_sides", new IntegerKind(), false, "Die size when dice_count is set (for example 6 for d6)."),
            new("bonus", new NumberKind(), false, "Optional flat bonus added to magnitude (default 0)."),
            new("amount", new NumberKind(), false, "Optional direct numeric magnitude (alternative to dice_count/dice_sides)."),
            new("partial_scale", new NumberKind(), false, "Multiplier applied to dice_count or amount on partial save (default 0.5)."),
            new("damage_type", new TextKind(), false, "Optional damage type tag for automatic damage application."),
            new("track", new ReferenceKind("track"), false, "Optional track to damage (defaults to the combat's track)."),
        ],
        """{ "op": "resist_save", "target": "goblin-1", "effect": "poison", "threshold": 40, "full_threshold": 20, "dice_count": 4, "dice_sides": 6, "partial_scale": 0.5, "damage_type": "poison" }""");

    public static DefinitionType StartCombatOp { get; } = new(
        "start_combat",
        "Starts a turn-based combat from a named encounter OR dynamically composed monster groups (with custom counts, rows, group indices, and level overrides).",
        [
            new("encounter", new ReferenceKind("encounter"), false, "Optional named encounter (module:id). Omit when supplying groups."),
            new("name", new TextKind(), false, "Optional display name for a dynamically composed encounter."),
            new("combat", new ReferenceKind("combat"), false, "Optional combat definition (module:id); defaults to the ruleset's combat."),
            new("groups", new ListKind(new ObjectKind(
            [
                new("monster", new ReferenceKind("monster"), true, "Monster definition (module:id)."),
                new("count", new ScalarKind(), true, "Whole number or dice expression string for monster count."),
                new("group", new IntegerKind(), false, "Optional non-negative group index."),
                new("row", new IntegerKind(), false, "Optional formation row (>= 1)."),
                new("level", new IntegerKind(), false, "Optional level override for monsters in this group."),
                new("identified", new BooleanKind(), false, "Optional initial identified override."),
            ])), false, "Optional array of dynamic monster groups to compose into an encounter."),
        ],
        """{ "op": "start_combat", "name": "Ambush", "groups": [ { "monster": "rules:wolf", "count": 3, "level": 4 } ] }""");

    public static DefinitionType AdvanceRoamingOp { get; } = new(
        "advance_roaming",
        "Advances all active roaming parties by one or more world simulation ticks (asking roaming.turn before default route stepping).",
        [
            new("ticks", new IntegerKind(), false, "Number of simulation ticks to advance (default 1)."),
        ],
        """{ "op": "advance_roaming", "ticks": 1 }""");

    public static DefinitionType UpdateRoamingOp { get; } = new(
        "update_roaming",
        "Mutates a persistent roaming party's location, area/cell, target_location, activity, lifecycle state, hostility, health, carried items, currency, event log, and arbitrary key-value data.",
        [
            new("party", new TextKind(), true, "Roaming party ID declared in campaign.roaming_parties."),
            new("area", new ReferenceKind("area"), false, "Optional destination area (module:id)."),
            new("at", new ListKind(new IntegerKind(), 2), false, "Optional destination [x, y] cell."),
            new("location", new TextKind(), false, "Optional abstract graph location node ID (empty string clears)."),
            new("target_location", new TextKind(), false, "Optional abstract destination node ID (empty string clears)."),
            new("activity", new TextKind(), false, "Optional rule-defined activity tag."),
            new("state", new EnumKind(["roaming", "waiting", "departed", "defeated", "joined"]), false, "Optional lifecycle state."),
            new("hostile", new BooleanKind(), false, "Optional hostility flag."),
            new("passable", new BooleanKind(), false, "Optional passability flag."),
            new("faction", new TextKind(), false, "Optional faction ID (empty string clears)."),
            new("health", new NumberKind(), false, "Optional numeric health/strength metric."),
            new("route_index", new IntegerKind(), false, "Optional 0-based route stop index."),
            new("wait_remaining", new IntegerKind(), false, "Optional ticks remaining before next default route advance."),
            new("add_item", new TextKind(), false, "Optional item ID to add to the roaming party's carried items."),
            new("remove_item", new TextKind(), false, "Optional item ID to remove from the roaming party's carried items."),
            new("currency_amount", new NumberKind(), false, "Optional new carried currency amount."),
            new("data", new MapKind(new TextKind(), new ScalarKind()), false, "Optional key-value scalar updates merged into the roaming party's persisted data map."),
            new("append_log", new TextKind(), false, "Optional log entry appended to the roaming party's persisted event log."),
            new("max_log", new IntegerKind(), false, "Optional maximum log length (drops oldest entries when exceeded, for example 5)."),
        ],
        """{ "op": "update_roaming", "party": "rival_1", "location": "crossroads", "activity": "seeking", "append_log": "Arrived at crossroads", "max_log": 5 }""");

    public static DefinitionType EngageRoamingOp { get; } = new(
        "engage_roaming",
        "Hands off a roaming party interaction into a meeting/dialogue event, trade/shop event, or roaming combat (preserving roaming combat spoils and defeated status).",
        [
            new("party", new TextKind(), true, "Roaming party ID."),
            new("mode", new EnumKind(["meet", "trade", "fight"]), false, "Interaction mode: \"meet\" (default), \"trade\", or \"fight\"."),
            new("event", new ReferenceKind("event"), false, "Optional event/scene to run for meet or trade (defaults to the roaming party's declared event/scene)."),
            new("encounter", new ReferenceKind("encounter"), false, "Optional encounter override for mode \"fight\"."),
        ],
        """{ "op": "engage_roaming", "party": "rival_1", "mode": "fight" }""");

    public string Id => "rpg-scripts";

    public string Description => "The RPG's hook and event points (authored campaign events, combat behavior guards and ranks), operations definitions, and the script operations that act on the game: set_variable, run_operations, run_event and start_action.";

    public void Register(DomainRegistration domain)
    {
        domain.EventPoint(RpgHooks.CampaignEvent);
        domain.HookPoint(RpgHooks.PartyDefeat);
        domain.EventPoint(RpgHooks.PartyDefeated);
        domain.HookPoint(RpgHooks.CombatGuard);
        domain.HookPoint(RpgHooks.CombatRank);
        domain.HookPoint(RpgHooks.ShopTheft);
        domain.EventPoint(RpgHooks.ShopTheftResolved);
        domain.HookPoint(RpgHooks.ShopPriceMultiplier);
        domain.HookPoint(RpgHooks.ShopStock);
        domain.HookPoint(RpgHooks.ShopTransaction);
        domain.HookPoint(RpgHooks.LootCurrencyMultiplier);
        domain.HookPoint(RpgHooks.ProgressionXpMultiplier);
        domain.HookPoint(RpgHooks.ProgressionXpDistribute);
        domain.EventPoint(RpgHooks.AdvancementBeforeLevelUp);
        domain.HookPoint(RpgHooks.AdvancementLevelHp);
        domain.EventPoint(RpgHooks.AdvancementLevelUp);
        domain.HookPoint(RpgHooks.AdvancementClassChangeCheck);
        domain.EventPoint(RpgHooks.AdvancementClassChanged);
        domain.EventPoint(RpgHooks.RestCompleted);
        domain.EventPoint(RpgHooks.TurnAfter);
        domain.EventPoint(RpgHooks.ExplorationPass);
        domain.HookPoint(RpgHooks.WanderingSelectEncounter);
        domain.HookPoint(RpgHooks.AreaObjectVerb);
        domain.EventPoint(RpgHooks.CombatEnded);
        domain.HookPoint(RpgHooks.SpellFieldCast);
        domain.HookPoint(RpgHooks.SpellCastContext);
        domain.HookPoint(RpgHooks.SpellCombatCast);
        domain.EventPoint(RpgHooks.SpellCast);
        domain.EventPoint(RpgHooks.BoardObjectSlid);
        domain.HookPoint(RpgHooks.BoardCellClicked);
        domain.EventPoint(RpgHooks.AreaEntered);
        domain.EventPoint(RpgHooks.DialogueTopicAsked);
        domain.HookPoint(RpgHooks.DialogueInput);
        domain.HookPoint(RpgHooks.ActionTableOpcode);
        domain.HookPoint(RpgHooks.CreationStep);
        domain.HookPoint(RpgHooks.CreationFinalize);
        domain.HookPoint(RpgHooks.CharacterImportLegacy);
        domain.EventPoint(RpgHooks.VoxelSupportLost);
        domain.HookPoint(RpgHooks.RecipesList);
        domain.HookPoint(RpgHooks.ItemUse);
        domain.HookPoint(RpgHooks.ItemIdentify);
        domain.HookPoint(RpgHooks.ItemRecharge);
        domain.EventPoint(RpgHooks.CombatRoundStart);
        domain.HookPoint(RpgHooks.CombatSchedule);
        domain.EventPoint(RpgHooks.CombatTick);
        domain.HookPoint(RpgHooks.CombatLegalActions);
        domain.HookPoint(RpgHooks.CombatOrder);
        domain.EventPoint(RpgHooks.CombatEffectTick);
        domain.DefinitionType(Operations);
        domain.ScriptOperation(new ScriptOperation(SetVariable, ApplySetVariable));
        domain.ScriptOperation(new ScriptOperation(RunOperationsOp, (context, json) =>
            Refused(context.RunOperations(Text(json, "operations"), Text(json, "creature")))));
        domain.ScriptOperation(new ScriptOperation(RunEventOp, (context, json) => Refused(context.RunEvent(Text(json, "event")))));
        domain.ScriptOperation(new ScriptOperation(StartActionOp, (context, json) =>
            Refused(context.StartAction(Text(json, "actor"), Text(json, "action"), json.TryGetProperty("at", out JsonElement at) && at.ValueKind == JsonValueKind.String ? at.GetString() : null))));
        domain.ScriptOperation(new ScriptOperation(DefeatPartyOp, ApplyDefeatParty));
        domain.ScriptOperation(new ScriptOperation(CommandOp, ApplyCommand));
        domain.ScriptOperation(new ScriptOperation(ApplyOp, ApplyInlineOperations));
        domain.ScriptOperation(new ScriptOperation(InlineEventOp, ApplyInlineEvent));
        domain.ScriptOperation(new ScriptOperation(PlaySoundOp, ApplyPlaySound));
        domain.ScriptOperation(new ScriptOperation(SpawnFxOp, ApplySpawnFx));
        domain.ScriptOperation(new ScriptOperation(OperationTypes.SpawnObject, ApplySpawnObject));
        domain.ScriptOperation(new ScriptOperation(OperationTypes.DestroyObject, ApplyDestroyObject));
        domain.ScriptOperation(new ScriptOperation(OperationTypes.MoveObject, ApplyMoveObject));
        domain.ScriptOperation(new ScriptOperation(OperationTypes.SlideObject, ApplySlideObject));
        domain.ScriptOperation(new ScriptOperation(OperationTypes.AttachObject, ApplyAttachObject));
        domain.ScriptOperation(new ScriptOperation(OperationTypes.DetachObject, ApplyDetachObject));
        domain.ScriptOperation(new ScriptOperation(OperationTypes.SetObjectState, ApplyBoardSetObjectState));
        domain.ScriptOperation(new ScriptOperation(OperationTypes.TweenObject, ApplyTweenObject));
        domain.ScriptOperation(new ScriptOperation(SetDoorSurfaceOp, ApplySetDoorSurface));
        domain.ScriptOperation(new ScriptOperation(SetLightOp, ApplySetLight));
        domain.ScriptOperation(new ScriptOperation(AdvanceLevelsOp, ApplyAdvanceLevels));
        domain.ScriptOperation(new ScriptOperation(AwardXpOp, ApplyAwardXp));
        domain.ScriptOperation(new ScriptOperation(ChangeClassOp, ApplyChangeClass));
        domain.ScriptOperation(new ScriptOperation(GrantFeatureOp, ApplyGrantFeature));
        domain.ScriptOperation(new ScriptOperation(RemoveFeatureOp, ApplyRemoveFeature));
        domain.ScriptOperation(new ScriptOperation(ScheduleSlotOp, ApplyScheduleSlot));
        domain.ScriptOperation(new ScriptOperation(AdjustSlotOp, ApplyAdjustSlot));
        domain.ScriptOperation(new ScriptOperation(SetCombatOrderOp, ApplySetCombatOrder));
        domain.ScriptOperation(new ScriptOperation(ApplyCombatEffectOp, ApplyScriptCombatEffect));
        domain.ScriptOperation(new ScriptOperation(RemoveCombatEffectOp, ApplyScriptRemoveCombatEffect));
        domain.ScriptOperation(new ScriptOperation(ResistSaveOp, ApplyScriptResistSave));
        domain.ScriptOperation(new ScriptOperation(StartCombatOp, ApplyStartCombat));
        domain.ScriptOperation(new ScriptOperation(AdvanceRoamingOp, ApplyAdvanceRoaming));
        domain.ScriptOperation(new ScriptOperation(UpdateRoamingOp, ApplyUpdateRoaming));
        domain.ScriptOperation(new ScriptOperation(EngageRoamingOp, ApplyEngageRoaming));
        PresentationCues.Register(domain);
        domain.ScriptOperation(new ScriptOperation(OperationTypes.MoveActor, ApplyMoveActor));
        domain.ScriptOperation(new ScriptOperation(OperationTypes.PushParty, ApplyPushParty));
        domain.ScriptOperation(new ScriptOperation(OperationTypes.SetActorState, ApplySetActorState));
        foreach (DefinitionType inlineOp in OperationTypes.CampaignSafe)
        {
            domain.InlineOperation(inlineOp);
        }

        foreach (DefinitionType builtInEvent in EventTypes.All)
        {
            domain.InlineEvent(builtInEvent);
        }

        RpgScriptReads.Register(domain);
        WorldScriptQueries.Register(domain);
    }

    private static string Text(JsonElement json, string field) =>
        json.TryGetProperty(field, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()!
            : throw new ScriptValueException($"the operation needs {field}, as text");

    private static void Refused(string? why)
    {
        if (why is not null)
        {
            throw new ScriptRefusedException(why);
        }
    }

    private static void ApplySetVariable(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        string id = Text(json, "variable");
        Definition variable = campaign.Rules.Find(DefinitionTypes.Variable, id, out _)
            ?? throw new ScriptValueException($"set_variable names \"{id}\", which isn't a loaded variable");
        ExprTypes.TryParse(variable.Json.GetProperty("value_type").GetString()!, out ExprType expected);
        if (!json.TryGetProperty("value", out JsonElement given))
        {
            throw new ScriptValueException("set_variable needs value");
        }

        Value value = (expected, given.ValueKind) switch
        {
            (ExprType.Number, JsonValueKind.Number) when given.TryGetDecimal(out decimal number) => Value.Of(number),
            (ExprType.Boolean, JsonValueKind.True or JsonValueKind.False) => Value.Of(given.GetBoolean()),
            (ExprType.Text, JsonValueKind.String) => Value.Of(given.GetString()!),
            _ => throw new ScriptValueException($"set_variable gives {id} {given.GetRawText()}, but it is {ExprTypes.Name(expected)}"),
        };
        campaign.Runner.SetVariable(variable, value, campaign.FactSink);
    }

    private static void ApplyDefeatParty(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        if (campaign.Campaign.Ended)
        {
            return;
        }

        if (json.TryGetProperty("reason", out JsonElement reasonEl) && reasonEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(reasonEl.GetString()))
        {
            campaign.Emit(new TextFact(reasonEl.GetString()!));
        }

        campaign.DefeatParty();
    }

    private static void ApplyCommand(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        string line = Text(json, "line");
        if (string.IsNullOrWhiteSpace(line))
        {
            throw new ScriptValueException("command needs a non-empty line");
        }

        campaign.Runner.ExecuteNestedCommand(line.Trim(), campaign.Dice, campaign.FactSink);
    }

    private static void ApplyInlineOperations(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        bool hasSingle = json.TryGetProperty("do", out JsonElement singleOp) && singleOp.ValueKind == JsonValueKind.Object;
        bool hasList = json.TryGetProperty("operations", out JsonElement opList) && opList.ValueKind == JsonValueKind.Array;
        if (!hasSingle && !hasList)
        {
            throw new ScriptValueException("apply needs either \"do\" (one inline op) or \"operations\" (an array of inline ops)");
        }

        string opsArrayJson = hasList ? opList.GetRawText() : $"[{singleOp.GetRawText()}]";
        string wrapped = $"{{\"type\":\"operations\",\"id\":\"inline_op\",\"operations\":{opsArrayJson}}}";
        Definition synthetic = campaign.Rules.CompileInlineDefinition("operations", wrapped, out string? error);
        if (error is not null)
        {
            throw new ScriptValueException(error);
        }

        string? creature = json.TryGetProperty("creature", out JsonElement cEl) && cEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(cEl.GetString())
            ? cEl.GetString()
            : campaign.Campaign.Party.FirstOrDefault()?.Name;
        if (creature is null)
        {
            campaign.Runner.Operations.ApplyToCreature(
                synthetic,
                "$.operations",
                synthetic.Json.GetProperty("operations"),
                new Rules.Creature("campaign"),
                campaign.Dice,
                campaign.FactSink);
            return;
        }

        if (campaign.Runner.Fights.ActiveCombatRunner is Combat.CombatRunner liveCombat
            && liveCombat.CombatantById(creature) is Combat.Combatant liveTarget)
        {
            liveCombat.ApplyScriptOperationsToCombatant(
                liveTarget,
                synthetic,
                "$.operations",
                synthetic.Json.GetProperty("operations"));
            return;
        }

        Characters.Character? member = CampaignRunner.TryResolveMemberToken(campaign.Campaign.Party, creature, out int resolvedMemberNum)
            && resolvedMemberNum >= 1
            && resolvedMemberNum <= campaign.Campaign.Party.Count
                ? campaign.Campaign.Party[resolvedMemberNum - 1]
                : campaign.Campaign.Party.FirstOrDefault(m => string.Equals(m.Name, creature, StringComparison.OrdinalIgnoreCase));
        if (member is not null)
        {
            int memberNum = campaign.Campaign.Party.IndexOf(member) + 1;
            campaign.Runner.Operations.Apply(synthetic, "$.operations", synthetic.Json.GetProperty("operations"), member, memberNum, campaign.Dice, campaign.FactSink, durationDays: null);
            return;
        }

        Refused(campaign.RunOperations(synthetic, creature));
    }

    private static void ApplyInlineEvent(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        if (!json.TryGetProperty("event", out JsonElement evtEl) || evtEl.ValueKind != JsonValueKind.Object)
        {
            throw new ScriptValueException("event needs an \"event\" object with a \"kind\" field");
        }

        if (!evtEl.TryGetProperty("kind", out JsonElement kindEl) || kindEl.ValueKind != JsonValueKind.String)
        {
            throw new ScriptValueException("event.event needs a string \"kind\" field");
        }

        using MemoryStream ms = new();
        using (Utf8JsonWriter writer = new(ms))
        {
            writer.WriteStartObject();
            writer.WriteString("type", "event");
            writer.WriteString("id", "inline_evt");
            foreach (JsonProperty prop in evtEl.EnumerateObject())
            {
                if (prop.Name is "type" or "id")
                {
                    continue;
                }

                prop.WriteTo(writer);
            }

            writer.WriteEndObject();
        }

        string wrapped = System.Text.Encoding.UTF8.GetString(ms.ToArray());
        Definition synthetic = campaign.Rules.CompileInlineDefinition("event", wrapped, out string? error);
        if (error is not null)
        {
            throw new ScriptValueException(error);
        }

        if (campaign.Runner.IsAwaitingInput())
        {
            campaign.Campaign.PendingEvents.Add(synthetic);
        }
        else
        {
            campaign.Runner.Chain.Run(synthetic, campaign.Dice, campaign.FactSink);
        }
    }

    private static void ApplyPlaySound(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        string rawId = Text(json, "sound").Trim();
        Definition soundDef = campaign.Rules.Find(DefinitionTypes.SoundBank, rawId, out _)
            ?? campaign.Rules.Find(DefinitionTypes.Asset, rawId, out _)
            ?? throw new ScriptValueException($"play_sound names \"{rawId}\", which isn't a loaded sound asset or sound_bank definition");
        string bus = json.TryGetProperty("bus", out JsonElement busEl) && busEl.ValueKind == JsonValueKind.String
            ? busEl.GetString()!.Trim().ToLowerInvariant()
            : "sfx";
        if (bus is not ("sfx" or "ui" or "ambient"))
        {
            throw new ScriptValueException($"play_sound bus must be \"sfx\", \"ui\", or \"ambient\" (got \"{bus}\")");
        }

        double volume = json.TryGetProperty("volume", out JsonElement volEl) && volEl.ValueKind == JsonValueKind.Number
            ? volEl.GetDouble()
            : 1.0;
        double pitch = json.TryGetProperty("pitch", out JsonElement pitchEl) && pitchEl.ValueKind == JsonValueKind.Number
            ? pitchEl.GetDouble()
            : 1.0;
        double range = json.TryGetProperty("range", out JsonElement rangeEl) && rangeEl.ValueKind == JsonValueKind.Number
            ? Math.Max(0.5, rangeEl.GetDouble())
            : 12.0;
        if (volume <= 0)
        {
            throw new ScriptValueException("play_sound volume must be > 0");
        }

        if (pitch <= 0)
        {
            throw new ScriptValueException("play_sound pitch must be > 0");
        }

        (double? x, double? y, double? z) = ReadOptionalPosition(json);
        campaign.Emit(new ScriptSoundCueFact(soundDef.QualifiedId, bus, volume, pitch, x, y, z, range));
    }

    private static void ApplySpawnFx(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        string rawId = Text(json, "fx").Trim();
        Definition fxDef = campaign.Rules.Find(DefinitionTypes.Fx, rawId, out _)
            ?? throw new ScriptValueException($"spawn_fx names \"{rawId}\", which isn't a loaded fx definition");
        double duration = json.TryGetProperty("duration", out JsonElement durEl) && durEl.ValueKind == JsonValueKind.Number
            ? durEl.GetDouble()
            : 1.0;
        double decalDuration = json.TryGetProperty("decal_duration", out JsonElement decEl) && decEl.ValueKind == JsonValueKind.Number
            ? Math.Max(0.0, decEl.GetDouble())
            : 0.0;
        if (duration <= 0)
        {
            throw new ScriptValueException("spawn_fx duration must be > 0");
        }

        (double? x, double? y, double? z) = ReadOptionalPosition(json);
        campaign.Emit(new ScriptFxCueFact(campaign.Campaign.Area.QualifiedId, fxDef.QualifiedId, x, y, z, duration, decalDuration));
    }

    private static (double? X, double? Y, double? Z) ReadOptionalPosition(JsonElement json)
    {
        if (json.TryGetProperty("pos", out JsonElement posEl) && posEl.ValueKind == JsonValueKind.Object)
        {
            double x = posEl.TryGetProperty("x", out JsonElement xEl) && xEl.ValueKind == JsonValueKind.Number
                ? xEl.GetDouble()
                : throw new ScriptValueException("pos.x must be a number");
            double y = posEl.TryGetProperty("y", out JsonElement yEl) && yEl.ValueKind == JsonValueKind.Number
                ? yEl.GetDouble()
                : throw new ScriptValueException("pos.y must be a number");
            double? z = posEl.TryGetProperty("z", out JsonElement zEl) && zEl.ValueKind == JsonValueKind.Number
                ? zEl.GetDouble()
                : null;
            return (x, y, z);
        }

        if (json.TryGetProperty("at", out JsonElement atEl) && atEl.ValueKind == JsonValueKind.Array && atEl.GetArrayLength() == 2)
        {
            return (atEl[0].GetDouble(), atEl[1].GetDouble(), null);
        }

        return (null, null, null);
    }

    private static Definition ResolveScriptArea(CampaignContext campaign, JsonElement json)
    {
        if (json.TryGetProperty("area", out JsonElement areaEl) && areaEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(areaEl.GetString()))
        {
            string id = areaEl.GetString()!;
            return campaign.Rules.Find(DefinitionTypes.Area, id, out _)
                ?? campaign.Rules.OfType(DefinitionTypes.Area).FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase))
                ?? throw new ScriptValueException($"unknown area \"{id}\"");
        }

        return campaign.Campaign.Area;
    }

    private static Facing ParseScriptDirection(string raw, Facing partyFacing) => raw.Trim().ToLowerInvariant() switch
    {
        "north" => Facing.North,
        "east" => Facing.East,
        "south" => Facing.South,
        "west" => Facing.West,
        "back" => Facings.Turn(partyFacing, 2),
        "left" => Facings.Turn(partyFacing, -1),
        "right" => Facings.Turn(partyFacing, 1),
        _ => partyFacing,
    };

    private static void ApplySpawnObject(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Definition area = ResolveScriptArea(campaign, json);
        string kind = Text(json, "kind");
        if (!json.TryGetProperty("at", out JsonElement atEl) || atEl.ValueKind != JsonValueKind.Array || atEl.GetArrayLength() != 2)
        {
            throw new ScriptValueException("spawn_object needs at: [x, y]");
        }

        int x = atEl[0].GetInt32();
        int y = atEl[1].GetInt32();
        int w = 1, h = 1;
        if (json.TryGetProperty("footprint", out JsonElement fpEl) && fpEl.ValueKind == JsonValueKind.Array && fpEl.GetArrayLength() == 2)
        {
            w = fpEl[0].GetInt32();
            h = fpEl[1].GetInt32();
        }

        string? id = json.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null;
        string? name = json.TryGetProperty("name", out JsonElement nameEl) && nameEl.ValueKind == JsonValueKind.String ? nameEl.GetString() : null;
        bool? blocking = json.TryGetProperty("blocking", out JsonElement blkEl) && blkEl.ValueKind is JsonValueKind.True or JsonValueKind.False ? blkEl.GetBoolean() : null;
        bool? movable = json.TryGetProperty("movable", out JsonElement movEl) && movEl.ValueKind is JsonValueKind.True or JsonValueKind.False ? movEl.GetBoolean() : null;
        string? sprite = json.TryGetProperty("sprite", out JsonElement sprEl) && sprEl.ValueKind == JsonValueKind.String ? sprEl.GetString() : null;
        bool force = json.TryGetProperty("force", out JsonElement forceEl) && forceEl.ValueKind == JsonValueKind.True;
        List<string>? tags = json.TryGetProperty("tags", out JsonElement tagsEl) && tagsEl.ValueKind == JsonValueKind.Array
            ? tagsEl.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.String).Select(t => t.GetString()!).ToList()
            : null;
        Dictionary<string, string>? state = null;
        if (json.TryGetProperty("state", out JsonElement stEl) && stEl.ValueKind == JsonValueKind.Object)
        {
            state = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (JsonProperty kv in stEl.EnumerateObject())
            {
                state[kv.Name] = kv.Value.ValueKind == JsonValueKind.String ? kv.Value.GetString()! : kv.Value.GetRawText();
            }
        }

        Refused(BoardObjects.SpawnBehaviors(campaign.Runner.Rules, context.OperatingModule, json, id ?? kind, out List<BehaviorAttachment>? behaviors));
        Refused(campaign.Runner.Board.Spawn(area, id, kind, name, x, y, w, h, blocking, movable, sprite, tags, state, force, campaign.FactSink, out _, behaviors));
    }

    private static void ApplyDestroyObject(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Definition area = ResolveScriptArea(campaign, json);
        Refused(campaign.Runner.Board.Destroy(area, Text(json, "id"), campaign.FactSink));
    }

    private static void ApplyMoveObject(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Definition area = ResolveScriptArea(campaign, json);
        string id = json.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String
            ? idEl.GetString()!
            : Text(json, "object");
        int? tx = null, ty = null;
        if (json.TryGetProperty("at", out JsonElement atEl) && atEl.ValueKind == JsonValueKind.Array && atEl.GetArrayLength() == 2)
        {
            tx = atEl[0].GetInt32();
            ty = atEl[1].GetInt32();
        }

        Facing? dir = json.TryGetProperty("direction", out JsonElement dirEl) && dirEl.ValueKind == JsonValueKind.String
            ? ParseScriptDirection(dirEl.GetString()!, campaign.Campaign.Facing)
            : null;
        int steps = json.TryGetProperty("steps", out JsonElement stEl)
            ? stEl.ValueKind == JsonValueKind.Number
                ? stEl.GetInt32()
                : stEl.ValueKind == JsonValueKind.String && int.TryParse(stEl.GetString(), out int parsedSteps)
                    ? parsedSteps
                    : 1
            : 1;
        bool checkCollision = !json.TryGetProperty("check_collision", out JsonElement ccEl) || ccEl.ValueKind != JsonValueKind.False;
        Refused(campaign.Runner.Board.Move(area, id, tx, ty, dir, steps, checkCollision, campaign.FactSink));
    }

    private static void ApplySlideObject(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Definition area = ResolveScriptArea(campaign, json);
        string id = Text(json, "id");
        Facing dir = ParseScriptDirection(Text(json, "direction"), campaign.Campaign.Facing);
        int maxDistance = json.TryGetProperty("max_distance", out JsonElement mdEl) && mdEl.ValueKind == JsonValueKind.Number ? mdEl.GetInt32() : 0;
        campaign.Runner.Board.Slide(area, id, dir, maxDistance, campaign.FactSink, out string? error, campaign.Dice);
        Refused(error);
    }

    private static void ApplyAttachObject(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        string id = Text(json, "id");
        int? dx = json.TryGetProperty("dx", out JsonElement dxEl) && dxEl.ValueKind == JsonValueKind.Number ? dxEl.GetInt32() : null;
        int? dy = json.TryGetProperty("dy", out JsonElement dyEl) && dyEl.ValueKind == JsonValueKind.Number ? dyEl.GetInt32() : null;
        Refused(campaign.Runner.Board.Attach(campaign.Campaign.Area, id, dx, dy, campaign.FactSink));
    }

    private static void ApplyDetachObject(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        string? id = json.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null;
        campaign.Runner.Board.Detach(campaign.Campaign.Area, id, campaign.FactSink);
    }

    private static void ApplyBoardSetObjectState(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Definition area = ResolveScriptArea(campaign, json);
        string id = json.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String
            ? idEl.GetString()!
            : Text(json, "object");
        string? key = json.TryGetProperty("state", out JsonElement stEl) && stEl.ValueKind == JsonValueKind.String ? stEl.GetString() : null;
        string? val = null;
        if (key is not null && json.TryGetProperty("value", out JsonElement valEl) && valEl.ValueKind != JsonValueKind.Null)
        {
            val = valEl.ValueKind == JsonValueKind.String ? valEl.GetString()! : valEl.GetRawText();
        }

        string? sprite = json.TryGetProperty("sprite", out JsonElement sprEl) && sprEl.ValueKind == JsonValueKind.String ? sprEl.GetString() : null;
        string? kind = json.TryGetProperty("kind", out JsonElement kindEl) && kindEl.ValueKind == JsonValueKind.String ? kindEl.GetString() : null;
        string? name = json.TryGetProperty("name", out JsonElement nameEl) && nameEl.ValueKind == JsonValueKind.String ? nameEl.GetString() : null;
        bool? blocking = json.TryGetProperty("blocking", out JsonElement blkEl) && blkEl.ValueKind is JsonValueKind.True or JsonValueKind.False ? blkEl.GetBoolean() : null;
        bool? movable = json.TryGetProperty("movable", out JsonElement movEl) && movEl.ValueKind is JsonValueKind.True or JsonValueKind.False ? movEl.GetBoolean() : null;
        string? addTag = json.TryGetProperty("add_tag", out JsonElement atEl) && atEl.ValueKind == JsonValueKind.String ? atEl.GetString() : null;
        string? remTag = json.TryGetProperty("remove_tag", out JsonElement rtEl) && rtEl.ValueKind == JsonValueKind.String ? rtEl.GetString() : null;
        Refused(campaign.Runner.Board.SetState(area, id, key, val, sprite, blocking, addTag, remTag, kind, name, movable));
    }

    private static void ApplyTweenObject(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Definition area = ResolveScriptArea(campaign, json);
        string id = Text(json, "id");
        string key = BoardObjects.KeyOf(area.QualifiedId, id);
        FeatureState features = campaign.Campaign.Features;

        bool reset = json.TryGetProperty("reset", out JsonElement resetEl) && resetEl.ValueKind == JsonValueKind.True;
        double duration = json.TryGetProperty("duration", out JsonElement durEl) && durEl.ValueKind == JsonValueKind.Number
            ? Math.Max(0.0, durEl.GetDouble())
            : 0.3;
        string easing = json.TryGetProperty("easing", out JsonElement easeEl) && easeEl.ValueKind == JsonValueKind.String
            ? easeEl.GetString()!
            : "quad_out";
        if (reset)
        {
            features.ObjectTransforms[key] = new WorldTransformOverride
            {
                Relative = true,
                Duration = duration,
                Easing = easing,
                Sequence = ++features.NextTransformSeq,
            };
            return;
        }

        WorldTransformOverride tr = features.ObjectTransforms.TryGetValue(key, out WorldTransformOverride? existing)
            ? existing
            : new WorldTransformOverride();
        if (json.TryGetProperty("position", out JsonElement posEl) && posEl.ValueKind == JsonValueKind.Array && posEl.GetArrayLength() == 3)
        {
            tr.PosX = posEl[0].GetDouble();
            tr.PosY = posEl[1].GetDouble();
            tr.PosZ = posEl[2].GetDouble();
        }

        if (json.TryGetProperty("rotation", out JsonElement rotEl) && rotEl.ValueKind == JsonValueKind.Array && rotEl.GetArrayLength() == 3)
        {
            tr.RotPitch = rotEl[0].GetDouble();
            tr.RotYaw = rotEl[1].GetDouble();
            tr.RotRoll = rotEl[2].GetDouble();
        }

        if (json.TryGetProperty("scale", out JsonElement scEl) && scEl.ValueKind == JsonValueKind.Array && scEl.GetArrayLength() == 3)
        {
            tr.ScaleX = scEl[0].GetDouble();
            tr.ScaleY = scEl[1].GetDouble();
            tr.ScaleZ = scEl[2].GetDouble();
        }

        if (json.TryGetProperty("relative", out JsonElement relEl) && relEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            tr.Relative = relEl.GetBoolean();
        }

        tr.Duration = duration;
        tr.Easing = easing;
        tr.Sequence = ++features.NextTransformSeq;
        features.ObjectTransforms[key] = tr;
    }

    private static void ApplySetDoorSurface(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Definition area = ResolveScriptArea(campaign, json);
        string door = Text(json, "door").Trim();
        if (door.Length == 0)
        {
            throw new ScriptValueException("set_door_surface needs a non-empty door ID or edge key.");
        }

        string key = door.Contains('@', StringComparison.Ordinal) ? door : BoardObjects.KeyOf(area.QualifiedId, door);
        FeatureState features = campaign.Campaign.Features;

        if (json.TryGetProperty("reset", out JsonElement resetEl) && resetEl.ValueKind == JsonValueKind.True)
        {
            features.DoorSurfaceOverrides.Remove(key);
            return;
        }

        HashSet<string>? validSurfaces = null;
        if (area.Json.TryGetProperty("voxels", out _)
            && campaign.Rules.TryReference(area, "$.voxels.surfaces") is Definition surfaceSet
            && surfaceSet.Json.TryGetProperty("surfaces", out JsonElement surfacesEl)
            && surfacesEl.ValueKind == JsonValueKind.Object)
        {
            validSurfaces = surfacesEl.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        }

        void ValidateSurface(string field, string? value)
        {
            if (string.IsNullOrEmpty(value) || validSurfaces is null)
            {
                return;
            }

            if (!validSurfaces.Contains(value))
            {
                throw new ScriptValueException($"set_door_surface {field} '{value}' is not a surface in {area.QualifiedId}'s voxels.surfaces ({string.Join(", ", validSurfaces.Order(StringComparer.Ordinal))}).");
            }
        }

        DoorSurfaceOverride entry = features.DoorSurfaceOverrides.TryGetValue(key, out DoorSurfaceOverride? existing)
            ? existing
            : new DoorSurfaceOverride();
        bool touched = false;
        if (json.TryGetProperty("surface", out JsonElement surfEl))
        {
            if (surfEl.ValueKind == JsonValueKind.Null)
            {
                entry.Surface = "";
                touched = true;
            }
            else if (surfEl.ValueKind == JsonValueKind.String)
            {
                string val = surfEl.GetString()!;
                ValidateSurface("surface", val);
                entry.Surface = val;
                touched = true;
            }
            else
            {
                throw new ScriptValueException("set_door_surface surface must be a string or null.");
            }
        }

        if (json.TryGetProperty("jamb_surface", out JsonElement jambEl))
        {
            if (jambEl.ValueKind == JsonValueKind.Null)
            {
                entry.JambSurface = "";
                touched = true;
            }
            else if (jambEl.ValueKind == JsonValueKind.String)
            {
                string val = jambEl.GetString()!;
                ValidateSurface("jamb_surface", val);
                entry.JambSurface = val;
                touched = true;
            }
            else
            {
                throw new ScriptValueException("set_door_surface jamb_surface must be a string or null.");
            }
        }

        if (!touched)
        {
            throw new ScriptValueException("set_door_surface needs at least one of surface, jamb_surface, or reset.");
        }

        if (string.IsNullOrEmpty(entry.Surface) && string.IsNullOrEmpty(entry.JambSurface))
        {
            features.DoorSurfaceOverrides.Remove(key);
        }
        else
        {
            features.DoorSurfaceOverrides[key] = entry;
        }
    }

    private static void ApplySetLight(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Definition area = ResolveScriptArea(campaign, json);
        string id = Text(json, "id").Trim();
        if (id.Length == 0)
        {
            throw new ScriptValueException("set_light needs a non-empty id.");
        }

        string key = BoardObjects.KeyOf(area.QualifiedId, id);
        FeatureState features = campaign.Campaign.Features;

        if (json.TryGetProperty("remove", out JsonElement removeEl) && removeEl.ValueKind == JsonValueKind.True)
        {
            features.LightOverrides.Remove(key);
            PlaceMeshDomain.Find(campaign.Campaign.Domains)?.FindArea(area.QualifiedId)?.Lights.Remove(id);
            return;
        }

        List<AreaLightSnapshot> currentLights = PlaceMeshDomain.InspectLights(campaign.Runner, area);
        AreaLightSnapshot? existingSnap = currentLights.FirstOrDefault(l => string.Equals(l.Id, id, StringComparison.Ordinal));
        bool isAuthored = existingSnap is not null && !existingSnap.Dynamic;

        DynamicLightOverride ov = features.LightOverrides.TryGetValue(key, out DynamicLightOverride? prev)
            ? prev
            : new DynamicLightOverride { Dynamic = !isAuthored };

        if (json.TryGetProperty("on", out JsonElement onEl))
        {
            if (onEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                throw new ScriptValueException("set_light on must be a boolean.");
            }

            ov.Enabled = onEl.GetBoolean();
        }
        else if (json.TryGetProperty("action", out JsonElement actEl) && actEl.ValueKind == JsonValueKind.String)
        {
            string act = actEl.GetString()!.Trim().ToLowerInvariant();
            bool cur = ov.Enabled ?? existingSnap?.On ?? true;
            ov.Enabled = act switch
            {
                "on" => true,
                "off" => false,
                "toggle" => !cur,
                _ => throw new ScriptValueException($"set_light action '{act}' must be on, off, or toggle."),
            };
        }

        if (json.TryGetProperty("color", out JsonElement colorEl) && colorEl.ValueKind == JsonValueKind.String)
        {
            string color = colorEl.GetString()!;
            if (!AreaTerrain.TryParseColor(color, out _, out _, out _))
            {
                throw new ScriptValueException($"set_light color '{color}' must be a valid hex color (#rgb or #rrggbb).");
            }

            ov.Color = color;
        }

        if (json.TryGetProperty("intensity", out JsonElement intEl) && intEl.ValueKind == JsonValueKind.Number)
        {
            float val = (float)intEl.GetDouble();
            if (val <= 0f || !float.IsFinite(val))
            {
                throw new ScriptValueException("set_light intensity must be > 0.");
            }

            ov.Intensity = val;
        }

        if (json.TryGetProperty("range", out JsonElement rangeEl) && rangeEl.ValueKind == JsonValueKind.Number)
        {
            float val = (float)rangeEl.GetDouble();
            if (val <= 0f || !float.IsFinite(val))
            {
                throw new ScriptValueException("set_light range must be > 0.");
            }

            ov.Range = val;
        }

        if (json.TryGetProperty("mode", out JsonElement modeEl) && modeEl.ValueKind == JsonValueKind.String)
        {
            string mode = modeEl.GetString()!.Trim().ToLowerInvariant();
            if (!PlaceMeshDomain.LightModes.Contains(mode, StringComparer.Ordinal))
            {
                throw new ScriptValueException($"set_light mode '{mode}' must be one of: {string.Join(", ", PlaceMeshDomain.LightModes)}.");
            }

            ov.Mode = mode;
        }

        if (json.TryGetProperty("speed", out JsonElement speedEl) && speedEl.ValueKind == JsonValueKind.Number)
        {
            float val = (float)speedEl.GetDouble();
            if (val <= 0f || !float.IsFinite(val))
            {
                throw new ScriptValueException("set_light speed must be > 0.");
            }

            ov.Speed = val;
        }

        if (json.TryGetProperty("min_intensity", out JsonElement minEl) && minEl.ValueKind == JsonValueKind.Number)
        {
            float val = (float)minEl.GetDouble();
            if (val < 0f || val > 1f || !float.IsFinite(val))
            {
                throw new ScriptValueException("set_light min_intensity must be between 0 and 1.");
            }

            ov.MinIntensity = val;
        }

        if (json.TryGetProperty("pos", out JsonElement posEl) && posEl.ValueKind == JsonValueKind.Array && posEl.GetArrayLength() == 3)
        {
            ov.PosX = posEl[0].GetDouble();
            ov.PosY = posEl[1].GetDouble();
            ov.PosZ = posEl[2].GetDouble();
        }
        else if (json.TryGetProperty("at", out JsonElement atEl) && atEl.ValueKind == JsonValueKind.Array && atEl.GetArrayLength() == 2)
        {
            double height = json.TryGetProperty("height", out JsonElement hEl) && hEl.ValueKind == JsonValueKind.Number
                ? hEl.GetDouble()
                : 0.75;
            ov.PosX = atEl[0].GetDouble() + 0.5;
            ov.PosY = atEl[1].GetDouble() + 0.5;
            ov.PosZ = height;
        }

        if (ov.Dynamic && (ov.PosX is null || ov.PosY is null || ov.PosZ is null))
        {
            throw new ScriptValueException($"set_light '{id}' is not an authored light in {area.QualifiedId}; provide \"pos\": [x, y, z] or \"at\": [x, y] to spawn a dynamic runtime light.");
        }

        features.LightOverrides[key] = ov;
    }

    private static void ApplyMoveActor(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Definition area = ResolveScriptArea(campaign, json);
        string actorId = Text(json, "actor");
        (int X, int Y)? explicitAt = json.TryGetProperty("at", out JsonElement atEl)
            && atEl.ValueKind == JsonValueKind.Array
            && atEl.GetArrayLength() == 2
                ? (atEl[0].GetInt32(), atEl[1].GetInt32())
                : null;
        string? direction = json.TryGetProperty("direction", out JsonElement dirEl) && dirEl.ValueKind == JsonValueKind.String
            ? dirEl.GetString()
            : null;
        int steps = json.TryGetProperty("steps", out JsonElement stEl)
            ? stEl.ValueKind == JsonValueKind.Number
                ? stEl.GetInt32()
                : stEl.ValueKind == JsonValueKind.String && int.TryParse(stEl.GetString(), out int parsedSteps)
                    ? parsedSteps
                    : 1
            : 1;
        bool checkCollision = !json.TryGetProperty("check_collision", out JsonElement ccEl) || ccEl.ValueKind != JsonValueKind.False;
        Refused(campaign.Runner.Actors.MoveActor(area, actorId, explicitAt, direction, steps, checkCollision, campaign.Dice, campaign.FactSink));
    }

    private static void ApplyPushParty(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Facing dir = ParseScriptDirection(Text(json, "direction"), campaign.Campaign.Facing);
        int distance = json.TryGetProperty("distance", out JsonElement dEl) && dEl.ValueKind == JsonValueKind.Number
            ? dEl.GetInt32()
            : 1;
        string? failedText = json.TryGetProperty("failed_text", out JsonElement ftEl) && ftEl.ValueKind == JsonValueKind.String
            ? ftEl.GetString()
            : null;
        Refused(campaign.Runner.Actors.PushParty(dir, distance, failedText, campaign.Dice, campaign.FactSink));
    }

    private static void ApplySetActorState(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Definition area = ResolveScriptArea(campaign, json);
        string actorId = Text(json, "actor");
        string? behaviorState = json.TryGetProperty("state", out JsonElement stEl) && stEl.ValueKind == JsonValueKind.String
            ? stEl.GetString()
            : null;
        string? spriteId = json.TryGetProperty("sprite", out JsonElement sprEl) && sprEl.ValueKind == JsonValueKind.String
            ? sprEl.GetString()
            : null;
        int? actsEvery = json.TryGetProperty("acts_every_turns", out JsonElement aetEl) && aetEl.ValueKind == JsonValueKind.Number
            ? aetEl.GetInt32()
            : null;
        string? addTag = json.TryGetProperty("add_tag", out JsonElement addTagEl) && addTagEl.ValueKind == JsonValueKind.String
            ? addTagEl.GetString()
            : null;
        string? removeTag = json.TryGetProperty("remove_tag", out JsonElement remTagEl) && remTagEl.ValueKind == JsonValueKind.String
            ? remTagEl.GetString()
            : null;
        Refused(campaign.Runner.Actors.SetActorBehaviorState(area, actorId, behaviorState, spriteId, actsEvery, campaign.FactSink, addTag, removeTag));
    }

    private static int ResolveRequiredMember(CampaignContext campaign, JsonElement json, string opName)
    {
        string token = json.TryGetProperty("member", out JsonElement mEl)
            ? mEl.ValueKind switch
            {
                JsonValueKind.String => mEl.GetString() ?? "",
                JsonValueKind.Number => mEl.GetRawText(),
                _ => throw new ScriptValueException($"{opName} needs member as a character ID, name, or 1-based index"),
            }
            : throw new ScriptValueException($"{opName} needs member");
        if (!CampaignRunner.TryResolveMemberToken(campaign.Campaign.Party, token, out int member)
            || member < 1
            || member > campaign.Campaign.Party.Count)
        {
            throw new ScriptValueException($"{opName} could not resolve party member \"{token}\"");
        }

        return member;
    }

    private static void ApplyAdvanceLevels(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        bool ignoreTraining = json.TryGetProperty("ignore_training", out JsonElement itEl) && itEl.ValueKind == JsonValueKind.True;
        if (json.TryGetProperty("member", out JsonElement mEl) && mEl.ValueKind != JsonValueKind.Null && (mEl.ValueKind != JsonValueKind.String || !string.IsNullOrWhiteSpace(mEl.GetString())))
        {
            int member = ResolveRequiredMember(campaign, json, "advance_levels");
            List<PlayFact> local = [];
            if (!campaign.Runner.Advancement.Level(member, [], campaign.Dice, local, trained: false, ignoreTraining: ignoreTraining))
            {
                // Preserve facts for any levels that already committed before a later level stopped on a choice (R12002-14).
                if (local.Any(fact => fact is LevelFact))
                {
                    campaign.FactSink.AddRange(local.Where(fact => fact is not RefusedFact));
                }

                string? reason = local.OfType<RefusedFact>().FirstOrDefault()?.Reason;
                if (reason is not null && !reason.Contains("doesn't have the experience", StringComparison.Ordinal))
                {
                    throw new ScriptRefusedException(reason);
                }

                return;
            }

            campaign.FactSink.AddRange(local);
            return;
        }

        campaign.Runner.Advancement.AdvanceAll(campaign.Dice, campaign.FactSink, ignoreTraining);
    }

    private static void ApplyAwardXp(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        if (!json.TryGetProperty("amount", out JsonElement amountEl) || amountEl.ValueKind != JsonValueKind.Number || !amountEl.TryGetDecimal(out decimal amount) || amount < 0m)
        {
            throw new ScriptValueException("award_xp needs a nonnegative numeric amount");
        }

        bool each = json.TryGetProperty("each", out JsonElement eachEl) && eachEl.ValueKind == JsonValueKind.True;
        string source = json.TryGetProperty("source", out JsonElement srcEl) && srcEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(srcEl.GetString())
            ? srcEl.GetString()!
            : "script";
        List<bool> standing;
        if (json.TryGetProperty("survivors", out JsonElement survEl) && survEl.ValueKind == JsonValueKind.Array)
        {
            HashSet<int> aliveIndices = [];
            foreach (JsonElement item in survEl.EnumerateArray())
            {
                string token = item.ValueKind == JsonValueKind.String ? item.GetString() ?? "" : item.GetRawText();
                if (CampaignRunner.TryResolveMemberToken(campaign.Campaign.Party, token, out int m) && m >= 1 && m <= campaign.Campaign.Party.Count)
                {
                    aliveIndices.Add(m - 1);
                }
            }

            standing = Enumerable.Range(0, campaign.Campaign.Party.Count).Select(aliveIndices.Contains).ToList();
        }
        else
        {
            Definition? levelTrack = campaign.Rules.LevelTrack;
            standing = campaign.Campaign.Party.Select(c =>
            {
                if (levelTrack is null)
                {
                    return true;
                }

                return !c.Tracks.TryGetValue(levelTrack.Id, out Rules.TrackValue? tv) || (tv.Current ?? tv.Max ?? 1m) > 0m;
            }).ToList();
        }

        campaign.Runner.Advancement.AwardFromSource(campaign.Campaign.Area, "$", source, amount, each, standing, campaign.Dice, campaign.FactSink);
    }

    private static void ApplyChangeClass(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        int member = ResolveRequiredMember(campaign, json, "change_class");
        string classId = Text(json, "class");
        bool? keepHp = json.TryGetProperty("keep_hp", out JsonElement kh) && kh.ValueKind is JsonValueKind.True or JsonValueKind.False ? kh.GetBoolean() : null;
        bool? keepSpells = json.TryGetProperty("keep_spells", out JsonElement ks) && ks.ValueKind is JsonValueKind.True or JsonValueKind.False ? ks.GetBoolean() : null;
        bool resetXp = !json.TryGetProperty("reset_xp", out JsonElement rx) || rx.ValueKind != JsonValueKind.False;
        bool forceUnequip = json.TryGetProperty("force_unequip_cursed", out JsonElement fu) && fu.ValueKind == JsonValueKind.True;
        bool? unequipAllNonCursed = json.TryGetProperty("unequip_all_non_cursed", out JsonElement uanc) && uanc.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? uanc.GetBoolean()
            : null;
        bool bypass = json.TryGetProperty("bypass_requirements", out JsonElement br) && br.ValueKind == JsonValueKind.True;
        int? ageYears = json.TryGetProperty("age_years", out JsonElement ay) && ay.ValueKind == JsonValueKind.Number ? ay.GetInt32() : null;
        List<string>? features = null;
        if (json.TryGetProperty("features", out JsonElement featsEl) && featsEl.ValueKind == JsonValueKind.Array && featsEl.GetArrayLength() > 0)
        {
            features = [];
            foreach (JsonElement item in featsEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                {
                    features.Add(item.GetString()!);
                }
            }
        }

        Characters.ChangeClassOptions options = new(
            RequireConfig: false,
            BypassRequirements: bypass,
            KeepHp: keepHp,
            KeepSpells: keepSpells,
            ResetExperience: resetXp,
            ForceUnequipCursed: forceUnequip,
            AgeYears: ageYears,
            Features: features,
            UnequipAllNonCursed: unequipAllNonCursed);
        List<PlayFact> local = [];
        if (!campaign.Runner.Advancement.ChangeClass(member, classId, options, campaign.Dice, local))
        {
            throw new ScriptRefusedException(local.OfType<RefusedFact>().FirstOrDefault()?.Reason ?? $"Could not change class to \"{classId}\".");
        }

        campaign.FactSink.AddRange(local);
    }

    private static void ApplyGrantFeature(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        int member = ResolveRequiredMember(campaign, json, "grant_feature");
        string featureId = Text(json, "feature");
        Definition feature = campaign.Rules.Find(DefinitionTypes.Feature, featureId, out _)
            ?? throw new ScriptValueException($"grant_feature names \"{featureId}\", which isn't a loaded feature");
        bool force = json.TryGetProperty("force", out JsonElement forceEl) && forceEl.ValueKind == JsonValueKind.True;
        Characters.Character character = campaign.Campaign.Party[member - 1];
        bool repeatable = feature.Json.TryGetProperty("repeatable", out JsonElement repEl) && repEl.ValueKind == JsonValueKind.True;
        if (!force && !repeatable && character.Features.Contains(feature))
        {
            return;
        }

        character.MilestoneFeatures.Add(feature);
    }

    private static void ApplyRemoveFeature(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        int member = ResolveRequiredMember(campaign, json, "remove_feature");
        string featureId = Text(json, "feature");
        Definition feature = campaign.Rules.Find(DefinitionTypes.Feature, featureId, out _)
            ?? throw new ScriptValueException($"remove_feature names \"{featureId}\", which isn't a loaded feature");
        Characters.Character character = campaign.Campaign.Party[member - 1];
        character.MilestoneFeatures.Remove(feature);
    }

    private static Combat.CombatRunner RequireActiveCombat(CampaignContext campaign, string opName)
    {
        return campaign.Runner.Fights.ActiveCombatRunner
            ?? throw new ScriptRefusedException($"{opName} requires an active combat.");
    }

    private static List<string>? OptionalStringList(JsonElement json, string property)
    {
        if (!json.TryGetProperty(property, out JsonElement el) || el.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        List<string> items = [];
        foreach (JsonElement entry in el.EnumerateArray())
        {
            if (entry.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(entry.GetString()))
            {
                items.Add(entry.GetString()!);
            }
        }

        return items;
    }

    private static void ApplyScheduleSlot(DomainContext context, JsonElement json)
    {
        Combat.CombatRunner combat = RequireActiveCombat(CampaignContext.Of(context), "schedule_slot");
        string actor = json.TryGetProperty("actor", out JsonElement aEl) && aEl.ValueKind == JsonValueKind.String ? aEl.GetString()! : string.Empty;
        int tick = json.GetProperty("tick").GetInt32();
        int? slot = json.TryGetProperty("slot", out JsonElement sEl) && sEl.ValueKind == JsonValueKind.Number ? sEl.GetInt32() : null;
        string? order = json.TryGetProperty("order", out JsonElement oEl) && oEl.ValueKind == JsonValueKind.String ? oEl.GetString() : null;
        string? action = json.TryGetProperty("action", out JsonElement actEl) && actEl.ValueKind == JsonValueKind.String ? actEl.GetString() : null;
        List<string>? targets = OptionalStringList(json, "targets");
        string? tag = json.TryGetProperty("tag", out JsonElement tEl) && tEl.ValueKind == JsonValueKind.String ? tEl.GetString() : null;
        int priority = json.TryGetProperty("priority", out JsonElement pEl) && pEl.ValueKind == JsonValueKind.Number ? pEl.GetInt32() : 0;
        combat.ScheduleSlot(actor, tick, slot, order, action, targets, tag, priority);
    }

    private static void ApplyAdjustSlot(DomainContext context, JsonElement json)
    {
        Combat.CombatRunner combat = RequireActiveCombat(CampaignContext.Of(context), "adjust_slot");
        string? id = json.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null;
        string? actor = json.TryGetProperty("actor", out JsonElement aEl) && aEl.ValueKind == JsonValueKind.String ? aEl.GetString() : null;
        string? tag = json.TryGetProperty("tag", out JsonElement tEl) && tEl.ValueKind == JsonValueKind.String ? tEl.GetString() : null;
        int? tick = json.TryGetProperty("tick", out JsonElement tickEl) && tickEl.ValueKind == JsonValueKind.Number ? tickEl.GetInt32() : null;
        string? order = json.TryGetProperty("order", out JsonElement oEl) && oEl.ValueKind == JsonValueKind.String ? oEl.GetString() : null;
        string? action = json.TryGetProperty("action", out JsonElement actEl) && actEl.ValueKind == JsonValueKind.String ? actEl.GetString() : null;
        int? priority = json.TryGetProperty("priority", out JsonElement pEl) && pEl.ValueKind == JsonValueKind.Number ? pEl.GetInt32() : null;
        bool cancel = json.TryGetProperty("cancel", out JsonElement cEl) && cEl.ValueKind == JsonValueKind.True;
        combat.AdjustScheduledSlot(id, actor, tag, tick, order, action, priority, cancel);
    }

    private static void ApplySetCombatOrder(DomainContext context, JsonElement json)
    {
        Combat.CombatRunner combat = RequireActiveCombat(CampaignContext.Of(context), "set_combat_order");
        string actor = Text(json, "actor");
        string? order = json.TryGetProperty("order", out JsonElement oEl) && oEl.ValueKind == JsonValueKind.String ? oEl.GetString() : null;
        string? stance = json.TryGetProperty("stance", out JsonElement sEl) && sEl.ValueKind == JsonValueKind.String ? sEl.GetString() : null;
        string? action = json.TryGetProperty("action", out JsonElement aEl) && aEl.ValueKind == JsonValueKind.String ? aEl.GetString() : null;
        List<string>? targets = OptionalStringList(json, "targets");
        bool clear = json.TryGetProperty("clear", out JsonElement cEl) && cEl.ValueKind == JsonValueKind.True;
        combat.SetCombatantOrder(actor, order, stance, action, targets, clear);
    }

    private static void ApplyScriptCombatEffect(DomainContext context, JsonElement json)
    {
        Combat.CombatRunner combat = RequireActiveCombat(CampaignContext.Of(context), "apply_combat_effect");
        string kind = Text(json, "kind");
        string tag = Text(json, "tag");
        string? name = json.TryGetProperty("name", out JsonElement nEl) && nEl.ValueKind == JsonValueKind.String ? nEl.GetString() : null;
        string scope = Text(json, "scope");
        int? targetSide = json.TryGetProperty("target_side", out JsonElement tsEl) && tsEl.ValueKind == JsonValueKind.Number ? tsEl.GetInt32() : null;
        int? targetGroup = json.TryGetProperty("target_group", out JsonElement tgEl) && tgEl.ValueKind == JsonValueKind.Number ? tgEl.GetInt32() : null;
        string? targetActor = json.TryGetProperty("target_actor", out JsonElement taEl) && taEl.ValueKind == JsonValueKind.String ? taEl.GetString() : null;
        if (targetActor is not null && combat.CombatantById(targetActor) is Combat.Combatant resolvedTarget)
        {
            targetSide ??= resolvedTarget.Side;
            targetGroup ??= resolvedTarget.Group;
        }

        string? owner = json.TryGetProperty("owner", out JsonElement owEl) && owEl.ValueKind == JsonValueKind.String ? owEl.GetString() : null;
        decimal power = json.TryGetProperty("power", out JsonElement pwEl) && pwEl.ValueKind == JsonValueKind.Number ? pwEl.GetDecimal() : 1m;
        int rounds = json.GetProperty("rounds").GetInt32();
        int? tickAt = json.TryGetProperty("tick_at", out JsonElement tickEl) && tickEl.ValueKind == JsonValueKind.Number ? tickEl.GetInt32() : null;
        string? tickPhase = json.TryGetProperty("tick_phase", out JsonElement tpEl) && tpEl.ValueKind == JsonValueKind.String ? tpEl.GetString() : null;
        decimal decay = json.TryGetProperty("decay", out JsonElement dEl) && dEl.ValueKind == JsonValueKind.Number ? dEl.GetDecimal() : 0m;
        string stack = json.TryGetProperty("stack", out JsonElement stEl) && stEl.ValueKind == JsonValueKind.String ? stEl.GetString()! : "replace";
        combat.ApplyTimedEffectFromScript(kind, tag, name, scope, targetSide, targetGroup, targetActor, owner, power, rounds, tickAt, tickPhase, decay, stack);
    }

    private static void ApplyScriptRemoveCombatEffect(DomainContext context, JsonElement json)
    {
        Combat.CombatRunner combat = RequireActiveCombat(CampaignContext.Of(context), "remove_combat_effect");
        string? id = json.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null;
        string? tag = json.TryGetProperty("tag", out JsonElement tEl) && tEl.ValueKind == JsonValueKind.String ? tEl.GetString() : null;
        string? kind = json.TryGetProperty("kind", out JsonElement kEl) && kEl.ValueKind == JsonValueKind.String ? kEl.GetString() : null;
        string? scope = json.TryGetProperty("scope", out JsonElement sEl) && sEl.ValueKind == JsonValueKind.String ? sEl.GetString() : null;
        int? targetSide = json.TryGetProperty("target_side", out JsonElement tsEl) && tsEl.ValueKind == JsonValueKind.Number ? tsEl.GetInt32() : null;
        int? targetGroup = json.TryGetProperty("target_group", out JsonElement tgEl) && tgEl.ValueKind == JsonValueKind.Number ? tgEl.GetInt32() : null;
        string? targetActor = json.TryGetProperty("target_actor", out JsonElement taEl) && taEl.ValueKind == JsonValueKind.String ? taEl.GetString() : null;
        combat.RemoveTimedEffects(id, tag, kind, scope, targetSide, targetGroup, targetActor);
    }

    private static void ApplyScriptResistSave(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Combat.CombatRunner combat = RequireActiveCombat(campaign, "resist_save");
        string targetId = Text(json, "target");
        string? actorId = json.TryGetProperty("actor", out JsonElement aEl) && aEl.ValueKind == JsonValueKind.String ? aEl.GetString() : null;
        string effect = Text(json, "effect");
        decimal threshold = json.GetProperty("threshold").GetDecimal();
        decimal? fullThreshold = json.TryGetProperty("full_threshold", out JsonElement ftEl) && ftEl.ValueKind == JsonValueKind.Number ? ftEl.GetDecimal() : null;
        decimal? explicitRoll = json.TryGetProperty("roll", out JsonElement rEl) && rEl.ValueKind == JsonValueKind.Number ? rEl.GetDecimal() : null;
        string direction = json.TryGetProperty("direction", out JsonElement dEl) && dEl.ValueKind == JsonValueKind.String ? dEl.GetString()! : "under_or_equal";
        int? diceCount = json.TryGetProperty("dice_count", out JsonElement dcEl) && dcEl.ValueKind == JsonValueKind.Number ? dcEl.GetInt32() : null;
        int? diceSides = json.TryGetProperty("dice_sides", out JsonElement dsEl) && dsEl.ValueKind == JsonValueKind.Number ? dsEl.GetInt32() : null;
        decimal bonus = json.TryGetProperty("bonus", out JsonElement bEl) && bEl.ValueKind == JsonValueKind.Number ? bEl.GetDecimal() : 0m;
        decimal? amount = json.TryGetProperty("amount", out JsonElement amtEl) && amtEl.ValueKind == JsonValueKind.Number ? amtEl.GetDecimal() : null;
        decimal? partialScale = json.TryGetProperty("partial_scale", out JsonElement psEl) && psEl.ValueKind == JsonValueKind.Number ? psEl.GetDecimal() : null;
        string? damageType = json.TryGetProperty("damage_type", out JsonElement dtEl) && dtEl.ValueKind == JsonValueKind.String ? dtEl.GetString() : null;
        Definition? track = json.TryGetProperty("track", out JsonElement trEl) && trEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(trEl.GetString())
            ? campaign.Rules.Find(DefinitionTypes.Track, trEl.GetString()!, out _)
            : null;
        combat.RunScriptResistSave(targetId, actorId, effect, threshold, fullThreshold, explicitRoll, direction, diceCount, diceSides, bonus, amount, partialScale, damageType, track);
    }

    private static void ApplyStartCombat(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Definition? combatDef = json.TryGetProperty("combat", out JsonElement combatEl) && combatEl.ValueKind == JsonValueKind.String
            ? campaign.Rules.Find(DefinitionTypes.Combat, combatEl.GetString()!, out _)
            : campaign.Rules.OfType(DefinitionTypes.Combat).FirstOrDefault();
        if (combatDef is null)
        {
            throw new ScriptRefusedException("start_combat requires a loaded combat definition.");
        }

        if (json.TryGetProperty("encounter", out JsonElement encEl) && encEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(encEl.GetString()))
        {
            Definition encounter = campaign.Rules.Find(DefinitionTypes.Encounter, encEl.GetString()!, out _)
                ?? throw new ScriptValueException($"start_combat names unknown encounter \"{encEl.GetString()}\".");
            if (campaign.Runner.Fights.StartFight(null, encounter, combatDef, campaign.Dice, campaign.FactSink) is Definition next)
            {
                campaign.Runner.Chain.Run(next, campaign.Dice, campaign.FactSink);
            }

            return;
        }

        if (json.TryGetProperty("groups", out JsonElement groupsEl) && groupsEl.ValueKind == JsonValueKind.Array && groupsEl.GetArrayLength() > 0)
        {
            string name = json.TryGetProperty("name", out JsonElement nameEl) && nameEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(nameEl.GetString())
                ? nameEl.GetString()!
                : "Encounter";
            Definition? compiled = campaign.Runner.Wandering.CompileDynamicEncounter(name, groupsEl, out string? error);
            if (compiled is null)
            {
                throw new ScriptValueException($"start_combat could not compose encounter: {error}");
            }

            if (campaign.Runner.Fights.StartFight(null, compiled, combatDef, campaign.Dice, campaign.FactSink) is Definition next)
            {
                campaign.Runner.Chain.Run(next, campaign.Dice, campaign.FactSink);
            }

            return;
        }

        throw new ScriptValueException("start_combat requires either \"encounter\" or a non-empty \"groups\" array.");
    }

    private static void ApplyAdvanceRoaming(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        int ticks = json.TryGetProperty("ticks", out JsonElement tEl) && tEl.ValueKind == JsonValueKind.Number
            ? Math.Max(1, tEl.GetInt32())
            : 1;
        campaign.Runner.Actors.AdvanceRoamingParties(ticks, campaign.Dice, campaign.FactSink);
    }

    private static void ApplyUpdateRoaming(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        string party = Text(json, "party");
        Definition? area = json.TryGetProperty("area", out JsonElement aEl) && aEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(aEl.GetString())
            ? campaign.Rules.Find(DefinitionTypes.Area, aEl.GetString()!, out _)
                ?? throw new ScriptValueException($"update_roaming names unknown area \"{aEl.GetString()}\".")
            : null;
        (int X, int Y)? cell = json.TryGetProperty("at", out JsonElement atEl) && atEl.ValueKind == JsonValueKind.Array && atEl.GetArrayLength() == 2
            ? (atEl[0].GetInt32(), atEl[1].GetInt32())
            : null;
        string? location = json.TryGetProperty("location", out JsonElement locEl) && locEl.ValueKind == JsonValueKind.String ? locEl.GetString() : null;
        string? targetLocation = json.TryGetProperty("target_location", out JsonElement tlocEl) && tlocEl.ValueKind == JsonValueKind.String ? tlocEl.GetString() : null;
        string? activity = json.TryGetProperty("activity", out JsonElement actEl) && actEl.ValueKind == JsonValueKind.String ? actEl.GetString() : null;
        string? status = json.TryGetProperty("state", out JsonElement stEl) && stEl.ValueKind == JsonValueKind.String ? stEl.GetString() : null;
        bool? hostile = json.TryGetProperty("hostile", out JsonElement hEl) && hEl.ValueKind is JsonValueKind.True or JsonValueKind.False ? hEl.GetBoolean() : null;
        bool? passable = json.TryGetProperty("passable", out JsonElement pEl) && pEl.ValueKind is JsonValueKind.True or JsonValueKind.False ? pEl.GetBoolean() : null;
        string? faction = json.TryGetProperty("faction", out JsonElement fEl) && fEl.ValueKind == JsonValueKind.String ? fEl.GetString() : null;
        decimal? health = json.TryGetProperty("health", out JsonElement hlthEl) && hlthEl.ValueKind == JsonValueKind.Number ? hlthEl.GetDecimal() : null;
        int? routeIndex = json.TryGetProperty("route_index", out JsonElement riEl) && riEl.ValueKind == JsonValueKind.Number ? riEl.GetInt32() : null;
        int? waitRemaining = json.TryGetProperty("wait_remaining", out JsonElement wrEl) && wrEl.ValueKind == JsonValueKind.Number ? wrEl.GetInt32() : null;
        string? addItem = json.TryGetProperty("add_item", out JsonElement aiEl) && aiEl.ValueKind == JsonValueKind.String ? aiEl.GetString() : null;
        string? removeItem = json.TryGetProperty("remove_item", out JsonElement remEl) && remEl.ValueKind == JsonValueKind.String ? remEl.GetString() : null;
        decimal? currencyAmount = json.TryGetProperty("currency_amount", out JsonElement caEl) && caEl.ValueKind == JsonValueKind.Number ? caEl.GetDecimal() : null;
        string? appendLog = json.TryGetProperty("append_log", out JsonElement alEl) && alEl.ValueKind == JsonValueKind.String ? alEl.GetString() : null;
        int? maxLog = json.TryGetProperty("max_log", out JsonElement mlEl) && mlEl.ValueKind == JsonValueKind.Number ? mlEl.GetInt32() : null;

        Dictionary<string, Value>? dataUpdates = null;
        if (json.TryGetProperty("data", out JsonElement dataEl) && dataEl.ValueKind == JsonValueKind.Object)
        {
            dataUpdates = new Dictionary<string, Value>(StringComparer.Ordinal);
            foreach (JsonProperty entry in dataEl.EnumerateObject())
            {
                dataUpdates[entry.Name] = entry.Value.ValueKind switch
                {
                    JsonValueKind.True => Value.Of(true),
                    JsonValueKind.False => Value.Of(false),
                    JsonValueKind.Number when entry.Value.TryGetDecimal(out decimal num) => Value.Of(num),
                    JsonValueKind.String => Value.Of(entry.Value.GetString()!),
                    _ => Value.Of(entry.Value.GetRawText()),
                };
            }
        }

        campaign.Runner.Actors.UpdateRoamingParty(
            party, area, cell, location, targetLocation, activity, status, hostile, passable, faction,
            health, routeIndex, waitRemaining, addItem, removeItem, currencyAmount, dataUpdates,
            appendLog, maxLog, campaign.FactSink);
    }

    private static void ApplyEngageRoaming(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        string party = Text(json, "party");
        string mode = json.TryGetProperty("mode", out JsonElement mEl) && mEl.ValueKind == JsonValueKind.String ? mEl.GetString()! : "meet";
        Definition? evt = json.TryGetProperty("event", out JsonElement eEl) && eEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(eEl.GetString())
            ? campaign.Rules.Find(DefinitionTypes.Event, eEl.GetString()!, out _)
            : null;
        Definition? enc = json.TryGetProperty("encounter", out JsonElement encEl) && encEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(encEl.GetString())
            ? campaign.Rules.Find(DefinitionTypes.Encounter, encEl.GetString()!, out _)
            : null;
        campaign.Runner.Actors.EngageRoamingParty(party, mode, evt, enc, campaign.Dice, campaign.FactSink);
    }
}
