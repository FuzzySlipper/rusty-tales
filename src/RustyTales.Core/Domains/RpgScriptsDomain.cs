using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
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
            new("operations", new ListKind(new OperationKind(Roots.Self | Roots.Campaign | Roots.Area, OperationTypes.CampaignSafeNames)), true,
                "Campaign-safe operations run on the creature named (damage and heal need an explicit track)."),
        ],
        """{ "type": "operations", "id": "scald", "operations": [ { "op": "damage", "track": "hp", "amount": "1d4" }, { "op": "apply_condition", "condition": "scalded", "duration_ms": "2000" } ] }""");

    /// <summary><c>{ "op": "run_operations", "operations": "crypt:scald", "creature": "ada.1" }</c>.</summary>
    public static DefinitionType RunOperationsOp { get; } = new(
        "run_operations",
        "Runs an operations definition on a character, wherever it is, by character ID.",
        [
            new("operations", new ReferenceKind("operations"), true, "The operations definition (module:id)."),
            new("creature", new TextKind(), true, "The character ID they run on."),
        ],
        """{ "op": "run_operations", "operations": "crypt:scald", "creature": "ada.1" }""");

    /// <summary><c>{ "op": "run_event", "event": "crypt:collapse" }</c>.</summary>
    public static DefinitionType RunEventOp { get; } = new(
        "run_event",
        "Runs an event and the chain it starts; while the game waits for the player (a menu, a choice) it is queued and runs once nothing waits.",
        [
            new("event", new ReferenceKind("event"), true, "The event (module:id)."),
        ],
        """{ "op": "run_event", "event": "crypt:collapse" }""");

    /// <summary><c>{ "op": "call_event", "event": "camp:sub", "next": "camp:after" }</c>.</summary>
    public static DefinitionType CallEventOp { get; } = new(
        "call_event",
        "Calls an event chain as a subroutine, pushing \"next\" (if given) onto the saved call stack so returning resumes the caller across player waits and saves.",
        [
            new("event", new ReferenceKind("event"), true, "The subroutine event (module:id)."),
            new("next", new ReferenceKind("event"), false, "Optional caller continuation event resumed when the subroutine finishes or returns."),
        ],
        """{ "op": "call_event", "event": "camp:shrine_sub", "next": "camp:after_shrine" }""");

    /// <summary><c>{ "op": "return_event" }</c>.</summary>
    public static DefinitionType ReturnEventOp { get; } = new(
        "return_event",
        "Pops and resumes the top caller continuation on the saved event call stack (queues it if the world is currently held by a wait).",
        [],
        """{ "op": "return_event" }""");

    /// <summary><c>{ "op": "set_picture", "picture": "art:shrine" }</c> or <c>{ "op": "set_picture", "clear": true }</c>.</summary>
    public static DefinitionType SetPictureOp { get; } = new(
        "set_picture",
        "Sets or clears the displayed event picture independent of text and waiting; clearing restores the area/3D or view_2d scene.",
        [
            new("picture", new ReferenceKind("asset", "picture"), false, "Picture asset ID to display (required unless clear is true)."),
            new("clear", new BooleanKind(), false, "If true, clears the displayed event picture and restores the area view (cannot be combined with picture)."),
        ],
        """{ "op": "set_picture", "picture": "art:shrine" }""");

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

    /// <summary><c>{ "op": "apply", "creature": "ada.1", "do": { "op": "give_currency", "currency": "rules:gold", "amount": "250" } }</c>.</summary>
    public static DefinitionType ApplyOp { get; } = new(
        "apply",
        "Runs one inline OperationTypes entry (\"do\") or a list (\"operations\") directly against a character (defaults to the first party member), without pre-authoring an operations definition.",
        [
            new("creature", new TextKind(), false, "Optional character ID (defaults to the first party member)."),
            new("do", new TypeNameKind("InlineOp", "one inline campaign-safe operation"), false, "A single inline operation object."),
            new("operations", new ListKind(new TypeNameKind("InlineOp", "inline campaign-safe operation")), false, "An array of inline operation objects run in order."),
            new("silent", new BooleanKind(), false, "When true, keeps damage, heal, and death facts from these operations out of ordinary player text (they stay in traces and verbose output)."),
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

    /// <summary><c>{ "op": "emit_text", "text": "The lock clicks.", "message_id": "msg_0042", "page_wait": true }</c>.</summary>
    public static DefinitionType EmitTextOp { get; } = new(
        "emit_text",
        "Emits a TextFact carrying optional stable message_id and page_wait metadata for canonical traces and oracle parity.",
        [
            new("text", new TextKind(), true, "The narration line to emit."),
            new("message_id", new TextKind(), false, "Optional stable message identifier preserved in JSON and canonical traces."),
            new("page_wait", new BooleanKind(), false, "Optional page-wait flag preserved in JSON and canonical traces (default false)."),
        ],
        """{ "op": "emit_text", "text": "A hollow voice echoes from below.", "message_id": "msg_0104", "page_wait": true }""");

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

    /// <summary><c>{ "op": "set_voxel_piece", "id": "gate_panel", "piece": "panel_green" }</c>.</summary>
    public static DefinitionType SetVoxelPieceOp { get; } = new(
        "set_voxel_piece",
        "Has a wall piece that an area places by hand (voxels.pieces) show another piece of the area's voxel kit: a lever thrown, a screen gone dark. Its light, if the new piece gives one, keeps the id. Kept in saves.",
        [
            new("id", new TextKind(), true, "The piece's id in the area's voxels.pieces."),
            new("piece", new OrNullKind(new TextKind()), false, "The piece of the kit it shows now, or null for none, which leaves the wall as its style dresses it."),
            new("reset", new BooleanKind(), false, "If true, it shows again what the area wrote."),
            new("area", new ReferenceKind("area"), false, "Optional target area (defaults to current area)."),
        ],
        """{ "op": "set_voxel_piece", "id": "gate_panel", "piece": "panel_green" }""");

    /// <summary><c>{ "op": "spawn_voxel_object", "id": "crate_1", "object": "art:crate", "at": [3, 4], "yaw": 45 }</c>.</summary>
    public static DefinitionType SpawnVoxelObjectOp { get; } = new(
        "spawn_voxel_object",
        "Spawns a breakable small-cube 3D object (.cubeobject asset) into a voxel area at runtime, persisted in saves.",
        [
            new("id", new TextKind(), false, "Optional unique ID within this area (defaults to an auto-generated ID). Reusing an existing dynamic ID replaces it."),
            new("object", new ReferenceKind("asset", "cube_object"), true, "Cube object asset ID (module:id, media: \"cube_object\")."),
            new("at", new ListKind(new IntegerKind(), 2), false, "Map cell [x, y] to stand on its floor (centre of cell plus optional offset). Give either \"at\" or \"pos\"."),
            new("pos", new ListKind(new NumberKind(), 3), false, "Exact 3D world position [x, y, z] in Tales coordinates (east, south, up). Give either \"at\" or \"pos\"."),
            new("offset", new ListKind(new NumberKind(), 3), false, "Optional [east, south, up] offset in world units added to \"at\" or \"pos\" (default [0, 0, 0])."),
            new("yaw", new NumberKind(), false, "Optional clockwise yaw around up in degrees (default 0)."),
            new("scale", new NumberKind(), false, "Optional uniform scale multiplier (> 0; default 1)."),
            new("loose", new BooleanKind(), false, "If true, starts awake/unheld so it drops under gravity (default false)."),
            new("breakable", new BooleanKind(), false, "Whether knocks, shots, blasts, and fire can break this object (default true)."),
            new("materials", new MapKind(new TextKind(), new TextKind()), false, "Optional remap from the .cubeobject's surface names to surfaces in the area's surface_set."),
            new("area", new ReferenceKind("area"), false, "Optional target area (defaults to current area)."),
        ],
        """{ "op": "spawn_voxel_object", "id": "supply_crate", "object": "art:crate", "at": [4, 6], "yaw": 30 }""");

    /// <summary><c>{ "op": "remove_voxel_object", "id": "supply_crate" }</c>.</summary>
    public static DefinitionType RemoveVoxelObjectOp { get; } = new(
        "remove_voxel_object",
        "Removes an authored (area.voxels.objects) or runtime-spawned cube object from a voxel area, persisted in saves.",
        [
            new("id", new TextKind(), true, "The cube object's ID within the area."),
            new("area", new ReferenceKind("area"), false, "Optional target area (defaults to current area)."),
        ],
        """{ "op": "remove_voxel_object", "id": "supply_crate" }""");

    /// <summary><c>{ "op": "set_light", "id": "alarm_1", "on": true, "color": "#ff2222", "mode": "strobe", "speed": 2.5, "min_intensity": 0.1 }</c>.</summary>
    public static DefinitionType SetLightOp { get; } = new(
        "set_light",
        "Updates an authored area/place_mesh light or spawns/mutates/removes a dynamic runtime light (works in voxel, classic, mesh_kit, continuous, and place_mesh areas; persists in saves). A field left out keeps what the light has; the defaults below are a new light's.",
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
            .. LightBeam.Fields(),
            new("pos", new ListKind(new NumberKind(), 3), false, "Optional [x, y, z] world position in Tales coordinates (moves an existing light or places a new dynamic light)."),
            new("at", new ListKind(new NumberKind(), 2), false, "Optional [x, y] grid cell shorthand placing the light at [x + 0.5, y + 0.5, height]."),
            new("height", new NumberKind(), false, "Optional Z height in world units used with \"at\" (default 0.75)."),
            new("remove", new BooleanKind(), false, "If true, removes a dynamic light or clears runtime overrides on an authored light."),
            new("area", new ReferenceKind("area"), false, "Optional target area (defaults to current area)."),
        ],
        """{ "op": "set_light", "id": "reactor_alarm", "on": true, "color": "#ff2222", "mode": "strobe", "speed": 2.5, "min_intensity": 0.1 }""");

    /// <summary><c>{ "op": "advance_levels", "member": "aria.1" }</c>.</summary>
    public static DefinitionType AdvanceLevelsOp { get; } = new(
        "advance_levels",
        "Applies all due experience levels for one party member (by stable ID, name, or 1-based index) or every ready party member in deterministic 1..N order when member is omitted, firing advancement.level_up once per earned level.",
        [
            new("member", new TextKind(), false, "Optional character ID of a party member; omit to advance every ready party member in order."),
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
            new("party", new TextKind(), false, "ID of the party that earns it. Without it, the player's. Only members with progression take a share."),
            new("survivors", new ListKind(new TextKind()), false, "Optional list of surviving party member IDs (names or indices too, for the player's party); when omitted, standing status is derived from each member's tracks (level track > 0)."),
        ],
        """{ "op": "award_xp", "amount": 1200, "source": "combat" }""");

    /// <summary><c>{ "op": "change_class", "member": "aria.1", "class": "rules:mage" }</c>.</summary>
    public static DefinitionType ChangeClassOp { get; } = new(
        "change_class",
        "Changes a party member's class outside a training event: checks advancement.class_change_check, resets level/XP, unequips ineligible gear into pack, and raises advancement.class_changed.",
        [
            new("member", new TextKind(), true, "The party member's character ID."),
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
        """{ "op": "change_class", "member": "aria.1", "class": "rules:mage", "keep_hp": true }""");

    /// <summary><c>{ "op": "grant_feature", "member": "aria.1", "feature": "rules:iron_will" }</c>.</summary>
    public static DefinitionType GrantFeatureOp { get; } = new(
        "grant_feature",
        "Grants a feature definition directly to a party member (adds it to MilestoneFeatures; respects repeatable unless force is true).",
        [
            new("member", new TextKind(), true, "The party member's character ID."),
            new("feature", new ReferenceKind("feature"), true, "Feature definition (module:id)."),
            new("force", new BooleanKind(), false, "If true, grants even when the member already has a non-repeatable copy (default false)."),
        ],
        """{ "op": "grant_feature", "member": "aria.1", "feature": "rules:iron_will" }""");

    /// <summary><c>{ "op": "remove_feature", "member": "aria.1", "feature": "rules:iron_will" }</c>.</summary>
    public static DefinitionType RemoveFeatureOp { get; } = new(
        "remove_feature",
        "Removes a feature granted via MilestoneFeatures from a party member.",
        [
            new("member", new TextKind(), true, "The party member's character ID."),
            new("feature", new ReferenceKind("feature"), true, "Feature definition (module:id)."),
        ],
        """{ "op": "remove_feature", "member": "aria.1", "feature": "rules:iron_will" }""");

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

    public static DefinitionType SwitchSideOp { get; } = new(
        "switch_side",
        "Temporarily or permanently switches a live combatant's active side during an active combat (for example charm, mind control, or revert to original side).",
        [
            new("target", new TextKind(), true, "Target combatant ID in the active combat."),
            new("actor", new TextKind(), false, "Optional source/caster combatant ID (defaults to active actor or target)."),
            new("side", new EnumKind(["actor", "opposite", "original"]), false, "Target side: the caster's current side (\"actor\", default), the opposing side (\"opposite\"), or the combatant's original side (\"original\")."),
            new("rounds", new IntegerKind(), false, "Optional number of the target's turns before reverting (>= 1; omit to last until reverted or combat ends)."),
            new("controller", new EnumKind(["automatic", "manual", "inherit"]), false, "Controller mode while side-switched: \"automatic\" (default), \"manual\", or \"inherit\"."),
        ],
        """{ "op": "switch_side", "target": "goblin-1", "side": "actor", "rounds": 3 }""");

    public static DefinitionType TransformOp { get; } = new(
        "transform",
        "Transforms a live combatant into another character definition (or reverts an active transformation) during an active combat.",
        [
            new("target", new TextKind(), true, "Target combatant ID in the active combat."),
            new("actor", new TextKind(), false, "Optional source/caster combatant ID (defaults to active actor or target)."),
            new("character", new ReferenceKind("character"), false, "Character definition (module:id) to transform into. Required unless revert is true."),
            new("revert", new BooleanKind(), false, "When true, reverts an active transformation back to the combatant's original form (default false)."),
            new("rounds", new IntegerKind(), false, "Optional number of the target's turns before reverting (>= 1; omit to last until combat ends)."),
            new("tracks", new EnumKind(["replace", "keep", "scale"]), false, "How tracks transfer: \"replace\" (default), \"keep\", or \"scale\"."),
            new("keep_conditions", new BooleanKind(), false, "Whether existing conditions stay on the transformed combatant (default true)."),
        ],
        """{ "op": "transform", "target": "goblin-1", "character": "rules:slime", "rounds": 4, "tracks": "replace" }""");

    public static DefinitionType TimeStopOp { get; } = new(
        "time_stop",
        "Freezes other combatants in the active combat for a number of turn cycles (or clears an active time stop).",
        [
            new("actor", new TextKind(), false, "Optional caster combatant ID (defaults to active actor)."),
            new("rounds", new IntegerKind(), false, "Number of turn cycles time remains stopped (>= 1; default 1). Ignored when clear is true."),
            new("affects", new EnumKind(["others", "enemies"]), false, "Who is frozen: everyone except the caster (\"others\", default) or only opposing sides (\"enemies\")."),
            new("clear", new BooleanKind(), false, "When true, ends an active time stop immediately (default false)."),
        ],
        """{ "op": "time_stop", "rounds": 2, "affects": "others" }""");

    public static DefinitionType StartCombatOp { get; } = new(
        "start_combat",
        "Starts a turn-based combat against people already in the campaign (against), a named encounter, or dynamically composed groups (with custom counts, rows, group indices, level overrides, surprise, loot deferral, outcome events, and caller tag). against goes with either of the others.",
        [
            new("against", new ListKind(new TextKind()), false, "IDs of characters and parties to fight. They fight as themselves: afterwards they are where they were, with the wounds they took, and whoever fell lies there with their belongings."),
            new("encounter", new ReferenceKind("encounter"), false, "Optional named encounter (module:id). Omit when supplying groups."),
            new("name", new TextKind(), false, "Optional display name for a dynamically composed encounter."),
            new("combat", new ReferenceKind("combat"), false, "Optional combat definition (module:id); defaults to the ruleset's combat."),
            new("surprise", new EnumKind(["party", "enemies"]), false, "Optional side that starts surprised (\"party\" or \"enemies\"), bypassing the combat definition's surprise roll."),
            new("surprise_rounds", new IntegerKind(), false, "How many rounds the side named by surprise loses (>= 1; default 1). Requires surprise."),
            new("defer_loot", new BooleanKind(), false, "If true, encounter and defeated-character loot_table drops are deferred into pending loot instead of awarded immediately on win."),
            new("on_win", new ReferenceKind("event"), false, "Optional follow-up event to run after a win."),
            new("on_lose", new ReferenceKind("event"), false, "Optional follow-up event to run after a loss."),
            new("on_flee", new ReferenceKind("event"), false, "Optional follow-up event to run after either side flees."),
            new("on_draw", new ReferenceKind("event"), false, "Optional follow-up event to run on an undecided draw."),
            new("on_surrender", new ReferenceKind("event"), false, "Optional follow-up event to run after surrender."),
            new("loot_table", new ReferenceKind("loot-table"), false, "Optional loot-table awarded on win (or deferred with defer_loot: true)."),
            new("party_start", new ListKind(new IntegerKind(), 2), false, "Optional party starting cell [x, y] on a combat field."),
            new("enemies_start", new ListKind(new IntegerKind(), 2), false, "Optional enemies starting cell [x, y] on a combat field."),
            new("flee_on_draw", new BooleanKind(), false, "If true, treat an undecided draw at the round limit as a flee outcome."),
            new("terrain", new ListKind(new TextKind()), false, "Optional inline terrain grid rows when composing groups dynamically."),
            new("layout", new EnumKind(["open", "from_area", "in_place"]), false, "Optional battlefield layout source (\"open\", \"from_area\", or \"in_place\") when composing groups dynamically."),
            new("member", new TextKind(), false, "Optional single party member (1-based slot, \"selected\", or character ID) fighting alone on side 0 (for solo duels)."),
            new("party_members", new ListKind(new TextKind()), false, "Optional subset of party members (1-based slots or character IDs) participating on side 0."),
            new("include_companions", new BooleanKind(), false, "Whether temporary companions join side 0 (defaults to true for full-party fights and false for solo/subset duels)."),
            new("non_lethal", new BooleanKind(), false, "If true, losing does not wipe the party or end the campaign; fallen side-0 participants are restored to 1 HP after combat."),
            new("mirror", new BooleanKind(), false, "If true, spawns temporary mirror duplicates of side-0 participants as side-1 opponents."),
            new("tag", new TextKind(), false, "Optional caller-defined tag passed through to combat.ended."),
            new("groups", new ListKind(new ObjectKind(
            [
                new("character", new ReferenceKind("character"), true, "Character definition (module:id)."),
                new("count", new WholeNumberOrExpressionKind(), true, "How many characters: a whole number, or a number or dice expression as text."),
                new("group", new IntegerKind(), false, "Optional non-negative group index."),
                new("row", new IntegerKind(), false, "Optional formation row (>= 1)."),
                new("level", new IntegerKind(), false, "Optional level override for characters in this group."),
                new("identified", new BooleanKind(), false, "Optional initial identified override."),
            ])), false, "Optional array of dynamic groups to compose into an encounter."),
        ],
        """{ "op": "start_combat", "name": "Ambush", "surprise": "party", "tag": "road_ambush", "groups": [ { "character": "rules:wolf", "count": 3, "level": 4 } ] }""");

    public static DefinitionType SelectMemberOp { get; } = new(
        "select_member",
        "Sets campaign.selected_member to an active party member (by character ID) for downstream events, expressions, and \"member\": \"selected\" operations.",
        [
            new("member", new TextKind(), true, "Target active party member's character ID."),
        ],
        """{ "op": "select_member", "member": "ada.1" }""");

    public static DefinitionType CombatFleeOp { get; } = new(
        "combat_flee",
        "Makes a single combatant or an entire side (0 = party, 1 = enemies) flee cleanly in the active combat.",
        [
            new("creature", new TextKind(), false, "Combatant ID to flee. Omit to rout an entire side using \"side\"."),
            new("side", new IntegerKind(), false, "Side index to rout (0 = party, 1 = enemies). Used when \"creature\" is omitted."),
        ],
        """{ "op": "combat_flee", "side": 1 }""");

    public static DefinitionType CombatSurrenderOp { get; } = new(
        "combat_surrender",
        "Ends the active combat immediately by surrender of the named side (0 = party, 1 = enemies).",
        [
            new("side", new IntegerKind(), true, "Side index surrendering (0 = party, 1 = enemies)."),
        ],
        """{ "op": "combat_surrender", "side": 1 }""");

    public static DefinitionType AdvanceRoamingOp { get; } = new(
        "advance_roaming",
        "Gives every party with a route one or more turns now, on top of those the calendar brings (asking roaming.turn before default route stepping).",
        [
            new("ticks", new IntegerKind(), false, "Number of simulation ticks to advance (default 1)."),
        ],
        """{ "op": "advance_roaming", "ticks": 1 }""");

    public static DefinitionType EngageOp { get; } = new(
        "engage",
        "Has a character, or a party through whoever leads it, start talking to the player's party, wherever they are: it becomes the speaker and its event runs. Refused while the player is busy with something else. To fight them, start_combat with against.",
        [
            new("who", new TextKind(), true, "ID of a character or a party."),
            new("event", new ReferenceKind("event"), false, "The event or scene to run. Without it, the party's talk, else the character's services.talk."),
        ],
        """{ "op": "engage", "who": "tale.merchants", "event": "tale:roadside_offer" }""");

    public string Id => "rpg-scripts";

    public string Description => "The RPG's hook and event points (authored campaign events, combat behavior guards and ranks), operations definitions, and the script operations that act on the game: set_variable, run_operations, run_event and start_action.";

    public void Register(DomainRegistration domain)
    {
        domain.EventPoint(RpgHooks.CampaignEvent);
        domain.HookPoint(RpgHooks.PartyDefeat);
        domain.EventPoint(RpgHooks.PartyDefeated);
        domain.EventPoint(RpgHooks.CharacterDown);
        domain.EventPoint(RpgHooks.CharacterDied);
        domain.EventPoint(RpgHooks.CharacterRecovered);
        domain.EventPoint(RpgHooks.CharacterProvoked);
        domain.EventPoint(RpgHooks.ItemMoved);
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
        domain.HookPoint(RpgHooks.AdvancementStep);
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
        domain.HookPoint(RpgHooks.CombatChooseAction);
        domain.HookPoint(RpgHooks.CombatMorale);
        domain.EventPoint(RpgHooks.CombatActionResolved);
        domain.EventPoint(RpgHooks.CombatEffectTick);
        domain.DefinitionType(Operations);
        domain.ScriptOperation(new ScriptOperation(SetVariable, ApplySetVariable));
        domain.ScriptOperation(new ScriptOperation(RunOperationsOp, (context, json) =>
            Refused(context.RunOperations(Text(json, "operations"), Text(json, "creature")))));
        domain.ScriptOperation(new ScriptOperation(RunEventOp, (context, json) => Refused(context.RunEvent(Text(json, "event")))));
        domain.ScriptOperation(new ScriptOperation(CallEventOp, ApplyCallEvent));
        domain.ScriptOperation(new ScriptOperation(ReturnEventOp, ApplyReturnEvent));
        domain.ScriptOperation(new ScriptOperation(SetPictureOp, ApplySetPicture));
        domain.ScriptOperation(new ScriptOperation(StartActionOp, (context, json) =>
            Refused(context.StartAction(Text(json, "actor"), Text(json, "action"), json.OptionalText("at")))));
        domain.ScriptOperation(new ScriptOperation(DefeatPartyOp, ApplyDefeatParty));
        domain.ScriptOperation(new ScriptOperation(CommandOp, ApplyCommand));
        domain.ScriptOperation(new ScriptOperation(ApplyOp, ApplyInlineOperations));
        domain.ScriptOperation(new ScriptOperation(InlineEventOp, ApplyInlineEvent));
        domain.ScriptOperation(new ScriptOperation(PlaySoundOp, ApplyPlaySound));
        domain.ScriptOperation(new ScriptOperation(SpawnFxOp, ApplySpawnFx));
        domain.ScriptOperation(new ScriptOperation(EmitTextOp, ApplyEmitText));
        domain.ScriptOperation(BoardOperation(OperationTypes.SpawnObject));
        domain.ScriptOperation(BoardOperation(OperationTypes.DestroyObject));
        domain.ScriptOperation(BoardOperation(WithValue(OperationTypes.MoveObject, "steps", new WholeNumberOrExpressionKind(), "Number of cells to move (default 1): a whole number, or a number expression as text.")));
        domain.ScriptOperation(BoardOperation(OperationTypes.SwapObjects));
        domain.ScriptOperation(BoardOperation(OperationTypes.SlideObject));
        domain.ScriptOperation(BoardOperation(OperationTypes.AttachObject));
        domain.ScriptOperation(BoardOperation(OperationTypes.DetachObject));
        domain.ScriptOperation(BoardOperation(WithValue(OperationTypes.SetObjectState, "value", new ScalarKind(), "New value for \"state\", itself rather than an expression (omit to clear).")));
        domain.ScriptOperation(new ScriptOperation(OperationTypes.TweenObject, ApplyTweenObject));
        domain.ScriptOperation(new ScriptOperation(SetDoorSurfaceOp, ApplySetDoorSurface));
        domain.ScriptOperation(new ScriptOperation(SetVoxelPieceOp, ApplySetVoxelPiece));
        domain.ScriptOperation(new ScriptOperation(SpawnVoxelObjectOp, ApplySpawnVoxelObject));
        domain.ScriptOperation(new ScriptOperation(RemoveVoxelObjectOp, ApplyRemoveVoxelObject));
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
        domain.ScriptOperation(new ScriptOperation(SwitchSideOp, ApplyScriptSwitchSide));
        domain.ScriptOperation(new ScriptOperation(TransformOp, ApplyScriptTransform));
        domain.ScriptOperation(new ScriptOperation(TimeStopOp, ApplyScriptTimeStop));
        domain.ScriptOperation(new ScriptOperation(CombatFleeOp, ApplyScriptCombatFlee));
        domain.ScriptOperation(new ScriptOperation(CombatSurrenderOp, ApplyScriptCombatSurrender));
        domain.ScriptOperation(new ScriptOperation(SelectMemberOp, ApplySelectMember));
        domain.ScriptOperation(new ScriptOperation(StartCombatOp, ApplyStartCombat));
        domain.ScriptOperation(new ScriptOperation(AdvanceRoamingOp, ApplyAdvanceRoaming));
        domain.ScriptOperation(new ScriptOperation(EngageOp, ApplyEngage));
        PresentationCues.Register(domain);
        domain.ScriptOperation(BoardOperation(OperationTypes.MoveCharacter));
        domain.ScriptOperation(BoardOperation(OperationTypes.PushParty));
        domain.ScriptOperation(BoardOperation(OperationTypes.SetBehavior));
        domain.ScriptOperation(BoardOperation(OperationTypes.SetService));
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

    private static void ApplyCallEvent(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        string calleeId = Text(json, "event");
        if (campaign.Rules.Find(DefinitionTypes.Event, calleeId, out string? calleeProblem) is not Definition callee)
        {
            throw new ScriptRefusedException(calleeProblem!);
        }

        Definition? returnNext = null;
        if (json.OptionalText("next") is string nextId)
        {
            if (campaign.Rules.Find(DefinitionTypes.Event, nextId, out string? nextProblem) is not Definition foundNext)
            {
                throw new ScriptRefusedException(nextProblem!);
            }

            returnNext = foundNext;
        }

        if (campaign.Runner.IsWorldHeld())
        {
            campaign.Campaign.PendingEvents.Add(new PendingEvent(callee, returnNext, IsCall: true));
        }
        else
        {
            if (returnNext is not null)
            {
                campaign.Campaign.CallStack.Add(returnNext);
            }

            campaign.RunChain(callee);
        }
    }

    private static void ApplyReturnEvent(DomainContext context, JsonElement _)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        List<Definition> stack = campaign.Campaign.CallStack;
        if (stack.Count <= campaign.Runner.Chain.UnwindFloor)
        {
            return;
        }

        int top = stack.Count - 1;
        Definition resumed = stack[top];
        stack.RemoveAt(top);
        if (campaign.Runner.IsWorldHeld())
        {
            campaign.Campaign.PendingEvents.Add(new PendingEvent(resumed));
        }
        else
        {
            campaign.RunChain(resumed);
        }
    }

    private static void ApplySetPicture(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        bool clear = json.OptionalBoolean("clear") == true;
        string? picId = json.OptionalText("picture");
        if (!clear && picId is null)
        {
            throw new ScriptValueException("set_picture needs either \"picture\" or \"clear\": true.");
        }

        if (clear && picId is not null)
        {
            throw new ScriptValueException("set_picture cannot specify both \"picture\" and \"clear\": true.");
        }

        if (clear)
        {
            campaign.Campaign.Picture = null;
            campaign.FactSink.Add(new MediaFact(null, null, null, ClearPicture: true));
            return;
        }

        if (campaign.Rules.Find(DefinitionTypes.Asset, picId!, out string? problem) is not Definition asset)
        {
            throw new ScriptRefusedException(problem!);
        }

        if (Media.Problem("picture", asset) is string mediaProblem)
        {
            throw new ScriptValueException($"set_picture '{asset.QualifiedId}': {mediaProblem}");
        }

        campaign.Campaign.Picture = asset;
        campaign.FactSink.Add(new MediaFact(asset, null, null));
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

        if (json.TryGetProperty("reason", out JsonElement reasonEl) && !string.IsNullOrWhiteSpace(reasonEl.GetString()))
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

    /// <summary>A script's list of operations, as a definition that holds them in <c>operations</c>.</summary>
    internal static Definition InlineOperations(CampaignContext campaign, string list)
    {
        string wrapped = $"{{\"type\":\"operations\",\"id\":\"inline_op\",\"operations\":{list}}}";
        Definition synthetic = campaign.Rules.CompileInlineDefinition("operations", wrapped, out string? error);
        return error is null ? synthetic : throw new ScriptValueException(error);
    }

    private static void ApplyInlineOperations(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        bool hasSingle = json.TryGetProperty("do", out JsonElement singleOp);
        bool hasList = json.TryGetProperty("operations", out JsonElement opList);
        if (!hasSingle && !hasList)
        {
            throw new ScriptValueException("apply needs either \"do\" (one inline op) or \"operations\" (an array of inline ops)");
        }

        Definition synthetic = InlineOperations(campaign, hasList ? opList.GetRawText() : $"[{singleOp.GetRawText()}]");

        bool silentApply = json.TryGetProperty("silent", out JsonElement silentEl) && silentEl.ValueKind == JsonValueKind.True;
        int factsBefore = campaign.FactSink.Count;

        void SilenceNewFacts()
        {
            if (!silentApply)
            {
                return;
            }

            for (int i = factsBefore; i < campaign.FactSink.Count; i++)
            {
                campaign.FactSink[i] = campaign.FactSink[i] switch
                {
                    SceneDamageFact dmg => dmg with { Silent = true },
                    SceneHealFact heal => heal with { Silent = true },
                    SceneDeathFact death => death with { Silent = true },
                    SceneCheckFact check => check with { Silent = true },
                    SceneStatAlteredFact statAltered => statAltered with { Silent = true },
                    SceneConditionFact cond => cond with { Silent = true },
                    ScenePaletteSetFact palette => palette with { Silent = true },
                    SceneLevelAlteredFact levelAltered => levelAltered with { Silent = true },
                    SkillImprovedFact skillImproved => skillImproved with { Silent = true },
                    ItemStateFact itemState => itemState with { Silent = true },
                    ItemIdentifiedFact identified => identified with { Silent = true },
                    ItemUncursedFact uncursed => uncursed with { Silent = true },
                    ItemDecayFact decay => decay with { Silent = true },
                    _ => campaign.FactSink[i],
                };
            }
        }

        string? creature = json.TryGetProperty("creature", out JsonElement cEl) && !string.IsNullOrWhiteSpace(cEl.GetString())
            ? cEl.GetString()
            : campaign.Campaign.Party.FirstOrDefault()?.Id;
        if (creature is null)
        {
            campaign.Runner.Operations.ApplyWithoutParty(
                synthetic,
                "$.operations",
                synthetic.Json.GetProperty("operations"),
                campaign.Dice,
                campaign.FactSink);
            SilenceNewFacts();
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
            SilenceNewFacts();
            return;
        }

        Characters.Character? member = ScriptMembers.Find(campaign.Campaign.Party, creature);
        if (member is not null)
        {
            int memberNum = campaign.Campaign.Party.IndexOf(member) + 1;
            campaign.Runner.Operations.Apply(synthetic, "$.operations", synthetic.Json.GetProperty("operations"), member, memberNum, campaign.Dice, campaign.FactSink, durationDays: null);
            SilenceNewFacts();
            return;
        }

        string? refused = campaign.RunOperations(synthetic, creature);
        SilenceNewFacts();
        Refused(refused);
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
            campaign.Campaign.PendingEvents.Add(new PendingEvent(synthetic));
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
        string bus = json.TryGetProperty("bus", out JsonElement busEl)
            ? busEl.GetString()!.Trim().ToLowerInvariant()
            : "sfx";
        if (bus is not ("sfx" or "ui" or "ambient"))
        {
            throw new ScriptValueException($"play_sound bus must be \"sfx\", \"ui\", or \"ambient\" (got \"{bus}\")");
        }

        double volume = json.OptionalDouble("volume") ?? 1.0;
        double pitch = json.OptionalDouble("pitch") ?? 1.0;
        double range = json.TryGetProperty("range", out JsonElement rangeEl)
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
        double duration = json.OptionalDouble("duration") ?? 1.0;
        double decalDuration = json.TryGetProperty("decal_duration", out JsonElement decEl)
            ? Math.Max(0.0, decEl.GetDouble())
            : 0.0;
        if (duration <= 0)
        {
            throw new ScriptValueException("spawn_fx duration must be > 0");
        }

        (double? x, double? y, double? z) = ReadOptionalPosition(json);
        campaign.Emit(new ScriptFxCueFact(campaign.Campaign.Area.QualifiedId, fxDef.QualifiedId, x, y, z, duration, decalDuration));
    }

    private static void ApplyEmitText(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        string text = Text(json, "text");
        string? messageId = json.OptionalText("message_id");
        bool pageWait = json.TryGetProperty("page_wait", out JsonElement pwEl) && pwEl.ValueKind == JsonValueKind.True;
        campaign.Emit(new TextFact(text, messageId, pageWait));
        if (pageWait)
        {
            campaign.Runner.MarkPageWait();
        }
    }

    private static (double? X, double? Y, double? Z) ReadOptionalPosition(JsonElement json)
    {
        if (json.TryGetProperty("pos", out JsonElement posEl))
        {
            double x = posEl.OptionalDouble("x") ?? throw new ScriptValueException("pos.x must be a number");
            double y = posEl.OptionalDouble("y") ?? throw new ScriptValueException("pos.y must be a number");
            double? z = posEl.OptionalDouble("z");
            return (x, y, z);
        }

        if (json.TryGetProperty("at", out JsonElement atEl))
        {
            return (atEl[0].GetDouble(), atEl[1].GetDouble(), null);
        }

        return (null, null, null);
    }

    private static Definition ResolveScriptArea(CampaignContext campaign, JsonElement json)
    {
        if (json.TryGetProperty("area", out JsonElement areaEl) && !string.IsNullOrWhiteSpace(areaEl.GetString()))
        {
            string id = areaEl.GetString()!;
            return campaign.Rules.Find(DefinitionTypes.Area, id, out _)
                ?? campaign.Rules.OfType(DefinitionTypes.Area).FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase))
                ?? throw new ScriptValueException($"unknown area \"{id}\"");
        }

        return campaign.Campaign.Area;
    }

    /// <summary>Runs one of <see cref="BoardOperations"/>' operations for a script.</summary>
    private static ScriptOperation BoardOperation(DefinitionType shape) =>
        new(shape, (context, json) => Refused(BoardOperations.Apply(shape.Name, SharedOperation.FromScript(context, json))));

    /// <summary>An operation as a script gives it: <paramref name="field"/> takes a value, where data takes an expression.</summary>
    private static DefinitionType WithValue(DefinitionType operation, string field, FieldKind kind, string description) => operation with
    {
        Fields = operation.Fields.Select(given => given.Name == field ? given with { Kind = kind, Description = description } : given).ToList(),
    };

    private static void ApplyTweenObject(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Definition area = ResolveScriptArea(campaign, json);
        string id = Text(json, "id");
        string key = BoardObjects.KeyOf(area.QualifiedId, id);
        FeatureState features = campaign.Campaign.Features;

        bool reset = json.OptionalBoolean("reset") == true;
        double duration = json.TryGetProperty("duration", out JsonElement durEl)
            ? Math.Max(0.0, durEl.GetDouble())
            : 0.3;
        string easing = json.OptionalText("easing") ?? "quad_out";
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
        if (json.TryGetProperty("position", out JsonElement posEl))
        {
            tr.PosX = posEl[0].GetDouble();
            tr.PosY = posEl[1].GetDouble();
            tr.PosZ = posEl[2].GetDouble();
        }

        if (json.TryGetProperty("rotation", out JsonElement rotEl))
        {
            tr.RotPitch = rotEl[0].GetDouble();
            tr.RotYaw = rotEl[1].GetDouble();
            tr.RotRoll = rotEl[2].GetDouble();
        }

        if (json.TryGetProperty("scale", out JsonElement scEl))
        {
            tr.ScaleX = scEl[0].GetDouble();
            tr.ScaleY = scEl[1].GetDouble();
            tr.ScaleZ = scEl[2].GetDouble();
        }

        if (json.TryGetProperty("relative", out JsonElement relEl))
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

        if (json.OptionalBoolean("reset") == true)
        {
            features.DoorSurfaceOverrides.Remove(key);
            return;
        }

        HashSet<string>? validSurfaces = null;
        if (area.Json.TryGetProperty("voxels", out _)
            && VoxelAreaResolver.SurfaceSetOf(campaign.Rules, area) is Definition surfaceSet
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

    private static void ApplySetVoxelPiece(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Definition area = ResolveScriptArea(campaign, json);
        string id = Text(json, "id").Trim();
        bool reset = json.OptionalBoolean("reset") == true;
        if (!reset && !json.TryGetProperty("piece", out _))
        {
            throw new ScriptValueException("set_voxel_piece needs \"piece\" (a piece of the area's kit, or null for none) or \"reset\".");
        }

        string? piece = reset ? null : json.OptionalText("piece");
        if (VoxelKitDomain.ProblemWithPiece(campaign.Rules, area, id, piece) is string problem)
        {
            throw new ScriptValueException($"set_voxel_piece: {problem}");
        }

        Dictionary<string, Dictionary<string, string?>> areas = campaign.Campaign.Features.VoxelPieces;
        if (!areas.TryGetValue(area.QualifiedId, out Dictionary<string, string?>? pieces))
        {
            areas[area.QualifiedId] = pieces = new(StringComparer.Ordinal);
        }

        if (reset)
        {
            pieces.Remove(id);
        }
        else
        {
            pieces[id] = piece;
        }
    }

    private static void ApplySpawnVoxelObject(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Definition area = ResolveScriptArea(campaign, json);
        if (!area.Json.TryGetProperty("voxels", out _))
        {
            throw new ScriptValueException($"spawn_voxel_object: area '{area.QualifiedId}' does not declare \"voxels\".");
        }

        string rawAsset = Text(json, "object").Trim();
        Definition? asset = campaign.Rules.Find(DefinitionTypes.Asset, rawAsset, out _)
            ?? campaign.Rules.OfType(DefinitionTypes.Asset).FirstOrDefault(a => string.Equals(a.Id, rawAsset, StringComparison.Ordinal));
        if (asset is null || Media.MediaOf(asset) != "cube_object")
        {
            throw new ScriptValueException($"spawn_voxel_object: '{rawAsset}' is not a loaded cube_object asset.");
        }

        bool hasAt = json.TryGetProperty("at", out JsonElement atEl) && atEl.ValueKind == JsonValueKind.Array && atEl.GetArrayLength() == 2;
        bool hasPos = json.TryGetProperty("pos", out JsonElement posEl) && posEl.ValueKind == JsonValueKind.Array && posEl.GetArrayLength() == 3;
        if (hasAt == hasPos)
        {
            throw new ScriptValueException("spawn_voxel_object needs either \"at\": [x, y] or \"pos\": [x, y, z], not both.");
        }

        double offX = 0, offY = 0, offZ = 0;
        if (json.TryGetProperty("offset", out JsonElement offEl) && offEl.ValueKind == JsonValueKind.Array && offEl.GetArrayLength() == 3)
        {
            (offX, offY, offZ) = (offEl[0].GetDouble(), offEl[1].GetDouble(), offEl[2].GetDouble());
        }

        (double x, double y, double z) pos;
        if (hasPos)
        {
            pos = (posEl[0].GetDouble() + offX, posEl[1].GetDouble() + offY, posEl[2].GetDouble() + offZ);
        }
        else
        {
            AreaMap map = campaign.Runner.Grid.Map(area);
            AreaVoxels voxels = AreaVoxels.Read(campaign.Rules, area, map.Width, map.Height);
            int cx = atEl[0].GetInt32();
            int cy = atEl[1].GetInt32();
            double px = cx + 0.5 + offX;
            double py = cy + 0.5 + offY;
            double pz = voxels.GroundAt((float)px, (float)py) + offZ;
            pos = (px, py, pz);
        }

        double scale = json.TryGetProperty("scale", out JsonElement scaleEl) && scaleEl.ValueKind == JsonValueKind.Number
            ? scaleEl.GetDouble()
            : 1.0;
        if (scale <= 0)
        {
            throw new ScriptValueException($"spawn_voxel_object: scale must be > 0, not {scale}.");
        }

        Dictionary<string, string>? materials = null;
        if (json.TryGetProperty("materials", out JsonElement matsEl) && matsEl.ValueKind == JsonValueKind.Object)
        {
            Definition? surfaceSet = VoxelAreaResolver.SurfaceSetOf(campaign.Rules, area);
            JsonElement? known = surfaceSet is not null && surfaceSet.Json.TryGetProperty("surfaces", out JsonElement sEl) ? sEl : null;
            materials = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (JsonProperty prop in matsEl.EnumerateObject())
            {
                string target = prop.Value.GetString()!;
                if (known is JsonElement k && !k.TryGetProperty(target, out _))
                {
                    throw new ScriptValueException($"spawn_voxel_object: unknown surface '{target}' in '{surfaceSet!.QualifiedId}'.");
                }

                materials[prop.Name] = target;
            }
        }

        FeatureState features = campaign.Campaign.Features;
        string id = json.OptionalText("id")?.Trim() is string explicitId && explicitId.Length > 0
            ? explicitId
            : $"cubeobj_{++features.NextDynamicObjectSeq}";
        if (!features.DynamicVoxelObjects.TryGetValue(area.QualifiedId, out List<DynamicVoxelObject>? list))
        {
            features.DynamicVoxelObjects[area.QualifiedId] = list = [];
        }

        list.RemoveAll(existing => string.Equals(existing.Id, id, StringComparison.Ordinal));
        features.RemovedVoxelObjects.GetValueOrDefault(area.QualifiedId)?.Remove(id);
        features.SavedVoxelObjects.GetValueOrDefault(area.QualifiedId)?.RemoveAll(s => string.Equals(s.Id, id, StringComparison.Ordinal));
        double yaw = json.TryGetProperty("yaw", out JsonElement yawEl) && yawEl.ValueKind == JsonValueKind.Number
            ? yawEl.GetDouble()
            : 0.0;
        list.Add(new DynamicVoxelObject(
            id,
            asset.QualifiedId,
            pos,
            yaw,
            scale,
            json.OptionalBoolean("loose") == true,
            json.OptionalBoolean("breakable") != false,
            materials));
        features.VoxelObjectRevision++;
    }

    private static void ApplyRemoveVoxelObject(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Definition area = ResolveScriptArea(campaign, json);
        string id = Text(json, "id").Trim();
        FeatureState features = campaign.Campaign.Features;
        features.DynamicVoxelObjects.GetValueOrDefault(area.QualifiedId)?.RemoveAll(o => string.Equals(o.Id, id, StringComparison.Ordinal));
        features.SavedVoxelObjects.GetValueOrDefault(area.QualifiedId)?.RemoveAll(s => string.Equals(s.Id, id, StringComparison.Ordinal));
        if (!features.RemovedVoxelObjects.TryGetValue(area.QualifiedId, out HashSet<string>? removed))
        {
            features.RemovedVoxelObjects[area.QualifiedId] = removed = new HashSet<string>(StringComparer.Ordinal);
        }

        removed.Add(id);
        features.VoxelObjectRevision++;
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

        if (json.OptionalBoolean("remove") == true)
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
        else if (json.TryGetProperty("action", out JsonElement actEl))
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

        if (json.TryGetProperty("color", out JsonElement colorEl))
        {
            string color = colorEl.GetString()!;
            if (!AreaTerrain.TryParseColor(color, out _, out _, out _))
            {
                throw new ScriptValueException($"set_light color '{color}' must be a valid hex color (#rgb or #rrggbb).");
            }

            ov.Color = color;
        }

        if (json.TryGetProperty("intensity", out JsonElement intEl))
        {
            float val = (float)intEl.GetDouble();
            if (val <= 0f || !float.IsFinite(val))
            {
                throw new ScriptValueException("set_light intensity must be > 0.");
            }

            ov.Intensity = val;
        }

        if (json.TryGetProperty("range", out JsonElement rangeEl))
        {
            float val = (float)rangeEl.GetDouble();
            if (val <= 0f || !float.IsFinite(val))
            {
                throw new ScriptValueException("set_light range must be > 0.");
            }

            ov.Range = val;
        }

        if (json.TryGetProperty("mode", out JsonElement modeEl))
        {
            string mode = modeEl.GetString()!.Trim().ToLowerInvariant();
            if (!PlaceMeshDomain.LightModes.Contains(mode, StringComparer.Ordinal))
            {
                throw new ScriptValueException($"set_light mode '{mode}' must be one of: {string.Join(", ", PlaceMeshDomain.LightModes)}.");
            }

            ov.Mode = mode;
        }

        if (json.TryGetProperty("speed", out JsonElement speedEl))
        {
            float val = (float)speedEl.GetDouble();
            if (val <= 0f || !float.IsFinite(val))
            {
                throw new ScriptValueException("set_light speed must be > 0.");
            }

            ov.Speed = val;
        }

        if (json.TryGetProperty("min_intensity", out JsonElement minEl))
        {
            float val = (float)minEl.GetDouble();
            if (val < 0f || val > 1f || !float.IsFinite(val))
            {
                throw new ScriptValueException("set_light min_intensity must be between 0 and 1.");
            }

            ov.MinIntensity = val;
        }

        LightBeam beam = LightBeam.Read(json);
        bool spot = beam.Over(existingSnap?.Beam ?? LightBeam.Plain).IsSpot;
        LightBeam.Check(json, spot, (field, message) => throw new ScriptValueException($"set_light {field}: {message}"));
        ov.Beam = beam.Over(ov.Beam);

        if (json.TryGetProperty("pos", out JsonElement posEl))
        {
            ov.PosX = posEl[0].GetDouble();
            ov.PosY = posEl[1].GetDouble();
            ov.PosZ = posEl[2].GetDouble();
        }
        else if (json.TryGetProperty("at", out JsonElement atEl))
        {
            double height = json.OptionalDouble("height") ?? 0.75;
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

    private static void ApplyAdvanceLevels(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        bool ignoreTraining = json.OptionalBoolean("ignore_training") == true;
        if (json.TryGetProperty("member", out JsonElement mEl) && mEl.ValueKind != JsonValueKind.Null && (mEl.ValueKind != JsonValueKind.String || !string.IsNullOrWhiteSpace(mEl.GetString())))
        {
            int member = ScriptMembers.Require(campaign, json, "advance_levels");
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

        bool each = json.OptionalBoolean("each") == true;
        string source = json.TryGetProperty("source", out JsonElement srcEl) && !string.IsNullOrWhiteSpace(srcEl.GetString())
            ? srcEl.GetString()!
            : "script";
        IReadOnlyList<Character> to = campaign.Campaign.Party;
        bool players = true;
        if (json.OptionalText("party") is string partyId)
        {
            CharacterParty party = campaign.Runner.Parties.Find(partyId) ?? throw new ScriptRefusedException($"award_xp: no party has the ID '{partyId}'.");
            players = campaign.Runner.Parties.IsPlayers(party);
            to = [.. party.Members];
        }

        List<bool> standing;
        if (json.TryGetProperty("survivors", out JsonElement survEl))
        {
            HashSet<string> up = [.. survEl.EnumerateArray().Select(item => item.GetString() ?? "")
                .Select(named => players ? to[ScriptMembers.Require(campaign, named, "award_xp") - 1].Id
                    : to.FirstOrDefault(who => who.Id == named)?.Id ?? throw new ScriptValueException($"award_xp: '{named}' is not in that party"))];
            standing = [.. to.Select(who => up.Contains(who.Id))];
        }
        else
        {
            Definition? levelTrack = campaign.Rules.LevelTrack;
            standing = to.Select(c =>
            {
                if (levelTrack is null)
                {
                    return true;
                }

                return !c.Tracks.TryGetValue(levelTrack.Id, out Rules.TrackValue? tv) || (tv.Current ?? tv.Max ?? 1m) > 0m;
            }).ToList();
        }

        campaign.Runner.Advancement.AwardFromSource(campaign.Campaign.Area, "$", source, amount, each, standing, campaign.Dice, campaign.FactSink, to: to);
    }

    private static void ApplyChangeClass(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        int member = ScriptMembers.Require(campaign, json, "change_class");
        string classId = Text(json, "class");
        bool? keepHp = json.OptionalBoolean("keep_hp");
        bool? keepSpells = json.OptionalBoolean("keep_spells");
        bool resetXp = json.OptionalBoolean("reset_xp") != false;
        bool forceUnequip = json.OptionalBoolean("force_unequip_cursed") == true;
        bool? unequipAllNonCursed = json.OptionalBoolean("unequip_all_non_cursed");
        bool bypass = json.OptionalBoolean("bypass_requirements") == true;
        int? ageYears = json.OptionalInt32("age_years");
        List<string>? features = null;
        if (json.TryGetProperty("features", out JsonElement featsEl) && featsEl.GetArrayLength() > 0)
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
        int member = ScriptMembers.Require(campaign, json, "grant_feature");
        string featureId = Text(json, "feature");
        Definition feature = campaign.Rules.Find(DefinitionTypes.Feature, featureId, out _)
            ?? throw new ScriptValueException($"grant_feature names \"{featureId}\", which isn't a loaded feature");
        bool force = json.OptionalBoolean("force") == true;
        Characters.Character character = campaign.Campaign.Party[member - 1];
        bool repeatable = feature.Json.OptionalBoolean("repeatable") == true;
        if (!force && !repeatable && character.Features.Contains(feature))
        {
            return;
        }

        character.MilestoneFeatures.Add(feature);
    }

    private static void ApplyRemoveFeature(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        int member = ScriptMembers.Require(campaign, json, "remove_feature");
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
        string actor = json.OptionalText("actor") ?? string.Empty;
        int tick = json.GetProperty("tick").GetInt32();
        int? slot = json.OptionalInt32("slot");
        string? order = json.OptionalText("order");
        string? action = json.OptionalText("action");
        List<string>? targets = OptionalStringList(json, "targets");
        string? tag = json.OptionalText("tag");
        int priority = json.OptionalInt32("priority") ?? 0;
        combat.ScheduleSlot(actor, tick, slot, order, action, targets, tag, priority);
    }

    private static void ApplyAdjustSlot(DomainContext context, JsonElement json)
    {
        Combat.CombatRunner combat = RequireActiveCombat(CampaignContext.Of(context), "adjust_slot");
        string? id = json.OptionalText("id");
        string? actor = json.OptionalText("actor");
        string? tag = json.OptionalText("tag");
        int? tick = json.OptionalInt32("tick");
        string? order = json.OptionalText("order");
        string? action = json.OptionalText("action");
        int? priority = json.OptionalInt32("priority");
        bool cancel = json.OptionalBoolean("cancel") == true;
        combat.AdjustScheduledSlot(id, actor, tag, tick, order, action, priority, cancel);
    }

    private static void ApplySetCombatOrder(DomainContext context, JsonElement json)
    {
        Combat.CombatRunner combat = RequireActiveCombat(CampaignContext.Of(context), "set_combat_order");
        string actor = Text(json, "actor");
        string? order = json.OptionalText("order");
        string? stance = json.OptionalText("stance");
        string? action = json.OptionalText("action");
        List<string>? targets = OptionalStringList(json, "targets");
        bool clear = json.OptionalBoolean("clear") == true;
        combat.SetCombatantOrder(actor, order, stance, action, targets, clear);
    }

    private static void ApplyScriptCombatEffect(DomainContext context, JsonElement json)
    {
        Combat.CombatRunner combat = RequireActiveCombat(CampaignContext.Of(context), "apply_combat_effect");
        string kind = Text(json, "kind");
        string tag = Text(json, "tag");
        string? name = json.OptionalText("name");
        string scope = Text(json, "scope");
        int? targetSide = json.OptionalInt32("target_side");
        int? targetGroup = json.OptionalInt32("target_group");
        string? targetActor = json.OptionalText("target_actor");
        if (targetActor is not null && combat.CombatantById(targetActor) is Combat.Combatant resolvedTarget)
        {
            targetSide ??= resolvedTarget.Side;
            targetGroup ??= resolvedTarget.Group;
        }

        string? owner = json.OptionalText("owner");
        decimal power = json.OptionalDecimal("power") ?? 1m;
        int rounds = json.GetProperty("rounds").GetInt32();
        int? tickAt = json.OptionalInt32("tick_at");
        string? tickPhase = json.OptionalText("tick_phase");
        decimal decay = json.OptionalDecimal("decay") ?? 0m;
        string stack = json.OptionalText("stack") ?? "replace";
        combat.ApplyTimedEffectFromScript(kind, tag, name, scope, targetSide, targetGroup, targetActor, owner, power, rounds, tickAt, tickPhase, decay, stack);
    }

    private static void ApplyScriptRemoveCombatEffect(DomainContext context, JsonElement json)
    {
        Combat.CombatRunner combat = RequireActiveCombat(CampaignContext.Of(context), "remove_combat_effect");
        string? id = json.OptionalText("id");
        string? tag = json.OptionalText("tag");
        string? kind = json.OptionalText("kind");
        string? scope = json.OptionalText("scope");
        int? targetSide = json.OptionalInt32("target_side");
        int? targetGroup = json.OptionalInt32("target_group");
        string? targetActor = json.OptionalText("target_actor");
        combat.RemoveTimedEffects(id, tag, kind, scope, targetSide, targetGroup, targetActor);
    }

    private static void ApplyScriptResistSave(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Combat.CombatRunner combat = RequireActiveCombat(campaign, "resist_save");
        string targetId = Text(json, "target");
        string? actorId = json.OptionalText("actor");
        string effect = Text(json, "effect");
        decimal threshold = json.GetProperty("threshold").GetDecimal();
        decimal? fullThreshold = json.OptionalDecimal("full_threshold");
        decimal? explicitRoll = json.OptionalDecimal("roll");
        string direction = json.OptionalText("direction") ?? "under_or_equal";
        int? diceCount = json.OptionalInt32("dice_count");
        int? diceSides = json.OptionalInt32("dice_sides");
        decimal bonus = json.OptionalDecimal("bonus") ?? 0m;
        decimal? amount = json.OptionalDecimal("amount");
        decimal? partialScale = json.OptionalDecimal("partial_scale");
        string? damageType = json.OptionalText("damage_type");
        Definition? track = json.TryGetProperty("track", out JsonElement trEl) && !string.IsNullOrWhiteSpace(trEl.GetString())
            ? campaign.Rules.Find(DefinitionTypes.Track, trEl.GetString()!, out _)
            : null;
        combat.RunScriptResistSave(targetId, actorId, effect, threshold, fullThreshold, explicitRoll, direction, diceCount, diceSides, bonus, amount, partialScale, damageType, track);
    }

    private static void ApplyScriptSwitchSide(DomainContext context, JsonElement json)
    {
        Combat.CombatRunner combat = RequireActiveCombat(CampaignContext.Of(context), "switch_side");
        string targetId = Text(json, "target");
        string? actorId = json.OptionalText("actor");
        string sideMode = json.OptionalText("side") ?? "actor";
        int? rounds = json.OptionalInt32("rounds");
        if (rounds is < 1)
        {
            throw new ScriptValueException("switch_side rounds must be >= 1.");
        }

        string controllerMode = json.OptionalText("controller") ?? "automatic";
        combat.RunScriptSwitchSide(targetId, actorId, sideMode, rounds, controllerMode);
    }

    private static void ApplyScriptTransform(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Combat.CombatRunner combat = RequireActiveCombat(campaign, "transform");
        string targetId = Text(json, "target");
        string? actorId = json.OptionalText("actor");
        bool revert = json.OptionalBoolean("revert") == true;
        Definition? template = null;
        if (!revert)
        {
            string charId = json.OptionalText("character")
                ?? throw new ScriptValueException("transform needs \"character\" (or \"revert\": true).");
            template = campaign.Rules.Find(DefinitionTypes.Character, charId, out string? unknown)
                ?? throw new ScriptValueException($"transform names unknown character \"{charId}\" ({unknown}).");
        }

        int? rounds = json.OptionalInt32("rounds");
        if (rounds is < 1)
        {
            throw new ScriptValueException("transform rounds must be >= 1.");
        }

        string tracksMode = json.OptionalText("tracks") ?? "replace";
        bool keepConditions = json.OptionalBoolean("keep_conditions") ?? true;
        combat.RunScriptTransform(targetId, actorId, template, revert, rounds, tracksMode, keepConditions);
    }

    private static void ApplyScriptTimeStop(DomainContext context, JsonElement json)
    {
        Combat.CombatRunner combat = RequireActiveCombat(CampaignContext.Of(context), "time_stop");
        string? actorId = json.OptionalText("actor");
        bool clear = json.OptionalBoolean("clear") == true;
        int? rounds = json.OptionalInt32("rounds");
        if (!clear && rounds is < 1)
        {
            throw new ScriptValueException("time_stop rounds must be >= 1.");
        }

        string affects = json.OptionalText("affects") ?? "others";
        combat.RunScriptTimeStop(actorId, rounds, affects, clear);
    }

    private static void ApplyScriptCombatFlee(DomainContext context, JsonElement json)
    {
        Combat.CombatRunner combat = RequireActiveCombat(CampaignContext.Of(context), "combat_flee");
        if (json.OptionalText("creature") is string creatureId)
        {
            if (!combat.FleeCreature(creatureId))
            {
                throw new ScriptRefusedException($"combat_flee: '{creatureId}' is not a standing combatant in the active combat.");
            }

            return;
        }

        if (json.OptionalInt32("side") is int side)
        {
            if (!combat.RoutSide(side))
            {
                throw new ScriptRefusedException($"combat_flee: side {side} has no standing combatants.");
            }

            return;
        }

        throw new ScriptValueException("combat_flee requires either \"creature\" or \"side\".");
    }

    private static void ApplyScriptCombatSurrender(DomainContext context, JsonElement json)
    {
        Combat.CombatRunner combat = RequireActiveCombat(CampaignContext.Of(context), "combat_surrender");
        int side = json.OptionalInt32("side")
            ?? throw new ScriptValueException("combat_surrender requires \"side\" (0 = party, 1 = enemies).");
        if (!combat.SurrenderSide(side))
        {
            throw new ScriptRefusedException($"combat_surrender: side {side} cannot surrender right now.");
        }
    }

    private static void ApplySelectMember(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        int member = ScriptMembers.Require(campaign, json, "select_member");
        campaign.Campaign.SelectedMember = member;
    }

    private static void ApplyStartCombat(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Definition? combatDef = json.TryGetProperty("combat", out JsonElement combatEl)
            ? campaign.Rules.Find(DefinitionTypes.Combat, combatEl.GetString()!, out _)
            : campaign.Rules.OfType(DefinitionTypes.Combat).FirstOrDefault();
        if (combatDef is null)
        {
            throw new ScriptRefusedException("start_combat requires a loaded combat definition.");
        }

        if (!Wandering.TryParseDynamicCombatOptions(campaign.Rules, json, "start_combat", out DynamicCombatOptions? options, out string? optionsError))
        {
            throw new ScriptValueException(optionsError!);
        }

        List<Character> opponents = [];
        if (json.TryGetProperty("against", out JsonElement against))
        {
            opponents = campaign.Runner.Fights.Opponents(against.EnumerateArray().Select(id => id.GetString()!), out string? problem)
                ?? throw new ScriptRefusedException($"start_combat: {problem}");
        }

        if (json.TryGetProperty("encounter", out JsonElement encEl) && !string.IsNullOrWhiteSpace(encEl.GetString()))
        {
            Definition encounter = campaign.Rules.Find(DefinitionTypes.Encounter, encEl.GetString()!, out _)
                ?? throw new ScriptValueException($"start_combat names unknown encounter \"{encEl.GetString()}\".");
            Start(encounter);
            return;
        }

        if (json.TryGetProperty("groups", out JsonElement groupsEl) && groupsEl.GetArrayLength() > 0)
        {
            string name = json.TryGetProperty("name", out JsonElement nameEl) && !string.IsNullOrWhiteSpace(nameEl.GetString())
                ? nameEl.GetString()!
                : "Encounter";
            Definition? compiled = campaign.Runner.Wandering.CompileDynamicEncounter(name, groupsEl, out string? error, json);
            if (compiled is null)
            {
                throw new ScriptValueException($"start_combat could not compose encounter: {error}");
            }

            Start(compiled);
            return;
        }

        if (opponents.Count == 0 && options?.Mirror != true)
        {
            throw new ScriptValueException("start_combat needs against, encounter, mirror: true, or a non-empty groups array.");
        }

        Start(null);

        void Start(Definition? encounter)
        {
            if (campaign.Runner.Fights.StartFightWith(null, encounter, opponents, combatDef, campaign.Dice, campaign.FactSink, options) is Definition next)
            {
                campaign.Runner.Chain.Run(next, campaign.Dice, campaign.FactSink);
            }
        }
    }

    private static void ApplyAdvanceRoaming(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        int ticks = json.TryGetProperty("ticks", out JsonElement tEl)
            ? Math.Max(1, tEl.GetInt32())
            : 1;
        campaign.Runner.Actors.AdvanceRoamingParties(ticks, campaign.Dice, campaign.FactSink);
    }

    private static void ApplyEngage(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Definition? evt = json.OptionalText("event") is string id
            ? campaign.Rules.Find(DefinitionTypes.Event, id, out string? unknown) ?? throw new ScriptValueException($"engage: {unknown}")
            : null;
        if (campaign.Runner.Actors.Engage(Text(json, "who"), evt, campaign.Dice, campaign.FactSink) is string problem)
        {
            throw new ScriptRefusedException($"engage: {problem}");
        }
    }
}
