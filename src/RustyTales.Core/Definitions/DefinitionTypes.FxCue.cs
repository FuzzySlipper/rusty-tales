
using RustyTales.Kernel.Definitions;

namespace RustyTales.Core.Definitions;

public static partial class DefinitionTypes
{
    /// <summary>Travel trajectory styles supported by <c>fx_cue.travel.style</c>.</summary>
    public static IReadOnlyList<string> FxTravelStyles { get; } = ["projectile", "arc", "beam"];

    private static readonly ObjectKind FxCastPhaseKind = new(
    [
        new("fx", new ReferenceKind("fx"), false, "FX definition played at the caster origin (or named socket) during cast windup."),
        new("socket", new TextKind(), false, "Optional character socket name (for example \"hand_r\" or \"head\") where the cast FX anchors when the caster has sockets."),
        new("duration", new NumberKind(), false, "Windup beat duration in seconds (>= 0; defaults to 0.18)."),
        new("sound", new ReferenceKind("asset", "sound"), false, "Optional audio asset or sound_bank played when the cast beat begins."),
    ]);

    private static readonly ObjectKind FxTravelPhaseKind = new(
    [
        new("fx", new ReferenceKind("fx"), false, "Optional FX definition (particles, sprite, or light) traveling from caster to target."),
        new("style", new EnumKind(FxTravelStyles), false, "Trajectory style: \"projectile\" (straight flight, default), \"arc\" (parabolic lob), or \"beam\" (instant ray linking caster to target)."),
        new("speed", new NumberKind(), false, "Projectile/arc speed in cells per second (> 0; defaults to 8.0). Ignored when duration is set."),
        new("duration", new NumberKind(), false, "Explicit travel or beam hold duration in seconds (> 0; overrides speed when set; defaults to 0.26 for beams)."),
        new("arc_height", new NumberKind(), false, "Parabolic apex lift in cells (>= 0; defaults to 0 for projectile, 0.65 for arc)."),
        new("color", new TextKind(), false, "Optional hex tint (#rgb, #rrggbb, or #rrggbbaa) for the projectile orb or beam ribbon (defaults to #ffd46a)."),
        new("size", new NumberKind(), false, "Visual radius/thickness in cells (> 0; defaults to 0.16)."),
        new("sound", new ReferenceKind("asset", "sound"), false, "Optional audio asset or sound_bank played when travel begins."),
    ]);

    private static readonly ObjectKind FxImpactPhaseKind = new(
    [
        new("fx", new ReferenceKind("fx"), false, "FX definition (burst particles, slash sprite, light flash, ground decals) played at the target or AoE cells."),
        new("duration", new NumberKind(), false, "Impact beat duration in seconds (>= 0; defaults to 0.28)."),
        new("hit_stop", new NumberKind(), false, "Brief impact hold/lunge pause in seconds (0..0.5; defaults to 0.06)."),
        new("shake", new NumberKind(), false, "Subtle combat camera shake amplitude (0..1; defaults to 0)."),
        new("flash_color", new TextKind(), false, "Optional hex flash light color (#rgb or #rrggbb) pulsed at the impact point or camera."),
        new("decal_duration", new NumberKind(), false, "Seconds ground decals from the impact FX linger (>= 0; defaults to 6.0; 0 persists for the whole fight)."),
        new("sound", new ReferenceKind("asset", "sound"), false, "Optional audio asset or sound_bank played on impact."),
    ]);

    private static readonly ObjectKind FxAuraPhaseKind = new(
    [
        new("fx", new ReferenceKind("fx"), true, "Looping FX definition attached to a combatant while this condition is active."),
        new("socket", new TextKind(), false, "Optional socket name (for example \"head\" or \"hand_r\") to anchor the aura; omit for body centre."),
        new("offset", new ListKind(new NumberKind(), 3), false, "Optional [x, y, z] local offset in cells from the combatant anchor."),
        new("sound", new ReferenceKind("asset", "sound"), false, "Optional one-shot audio asset or sound_bank played when the aura appears."),
    ]);

    /// <summary>The phases of a timed action an fx_cue may give a beat for, in order.</summary>
    public static IReadOnlyList<string> FxActionPhases { get; } = ["windup", "commit", "effect", "recovery"];

    /// <summary>The beats a timed_action fx_cue may give: one for each phase, <c>hit</c> (body strike), and optional <c>world_hit</c> (wall/floor impact).</summary>
    public static IReadOnlyList<string> FxActionBeats { get; } = [.. FxActionPhases, "hit", "world_hit"];

    private static readonly ObjectKind FxActionPhaseKind = new(
    [
        new("fx", new ReferenceKind("fx"), false, "FX definition played as the phase starts, at the actor (or its named socket). It stops when the action is cut short."),
        new("socket", new TextKind(), false, "Optional socket name (for example \"hand_r\" or \"muzzle\") the FX starts at when the actor's figure has it; else a point on its body."),
        new("forward", new NumberKind(), false, "How far ahead of the actor, in cells, the FX plays, along its facing (default 0; a first-person party's FX play ahead of the camera)."),
        new("lunge", new NumberKind(), false, "How far the actor's figure punches forward along its facing as the phase starts, in cells (0..1; default 0): a tween over the figure that settles by the phase's end."),
        new("sound", new ReferenceKind("asset", "sound"), false, "Optional audio asset or sound_bank played as the phase starts, on the world-clock sfx bus."),
        new("decal_duration", new NumberKind(), false, "Seconds ground decals from the FX linger (>= 0; defaults to 6.0; 0 persists while the area shows)."),
        new("hit_stop_ms", new NumberKind(), false, "On timed_action hit: optional brief viewmodel/hit-frame freeze duration in milliseconds (0..250; default 0)."),
        new("shake", new NumberKind(), false, "On timed_action hit: optional brief real-time camera shake amplitude (0..1; default 0)."),
        new("camera_kick", new NumberKind(), false, "On timed_action hit: optional directional camera recoil kick impulse (-1..1; default 0)."),
        new("hit_marker", new BooleanKind(), false, "On timed_action hit: whether confirming a player hit flashes a reticle hit-confirm tick (defaults to true for party hits)."),
        new("hit_flash_ms", new NumberKind(), false, "On timed_action hit: brief additive white emissive flash duration in milliseconds on a struck 3D billboard sprite (0..500; default 85; 0 disables)."),
        new("hit_recoil", new NumberKind(), false, "On timed_action hit: brief knockback recoil and squash/stretch impulse on a struck 3D billboard sprite (0..1; default 0.35; 0 disables)."),
    ]);

    private static readonly ObjectKind FxShotKind = new(
    [
        new("mesh", new TextKind(), true, "Relative path to a binary glTF (.glb) model inside this module to draw the timed_action's projectile in flight, with its own materials."),
        new("scale", new NumberKind(), false, "Uniform scale multiplier for the projectile mesh (> 0; defaults to 1)."),
        new("spin_deg_per_sec", new NumberKind(), false, "Optional tumble/spin rate in degrees per second around the projectile's pitch axis in flight (default 0: faces along the flight path)."),
    ]);

    public static DefinitionType FxCue { get; } = new(
        "fx_cue",
        "Binds declarative FX recipes (and optional phase sounds) to ruleset combat subjects — an action, spell, item, damage_type, condition, a real-time timed_action, or global defaults — mirroring how \"figure\" and \"sound_cue\" keep presentation out of rulesets. Lives in assets, extension or campaign modules (never rulesets). Give exactly one of action, spell, item, damage_type, condition, timed_action, or defaults: true. "
            + "A timed_action cue gives beats for its phases (windup, commit, effect, recovery), played as each phase starts and stopped when the action is cut short, and a hit beat played where its blow or shot strikes a body; the others give cast, travel, impact, heal and aura.",
        [
            new("name", new TextKind(), false, "Optional display name shown in authoring tools."),
            new("action", new ReferenceKind("action"), false, "Ruleset action this cue binds combat FX for."),
            new("spell", new ReferenceKind("spell"), false, "Ruleset spell this cue binds combat FX for."),
            new("item", new ReferenceKind("item"), false, "Ruleset item this cue binds combat FX for."),
            new("damage_type", new TextKind(), false, "Damage type tag (for example \"fire\" or \"slashing\") this cue binds combat FX for."),
            new("condition", new ReferenceKind("condition"), false, "Ruleset condition this cue binds a persistent aura or application FX for."),
            new("timed_action", new ReferenceKind("timed_action"), false, "Real-time timed action (tactics) this cue binds phase FX for: give windup, commit, effect or recovery beats."),
            new("defaults", new BooleanKind(), false, "Set true to declare module-set fallback combat FX cues (cast, travel, impact, heal)."),
            new("cast", FxCastPhaseKind, false, "Cast/windup beat played at the caster origin or socket."),
            new("travel", FxTravelPhaseKind, false, "Projectile, arc, or beam beat traveling from caster to target."),
            new("impact", FxImpactPhaseKind, false, "Impact burst, slash, decal, flash, hit-stop, and camera shake played at targets."),
            new("heal", FxImpactPhaseKind, false, "Healing burst/glow played on healed targets (used by defaults or healing spells/items)."),
            new("aura", FxAuraPhaseKind, false, "Looping condition aura attached to combatants while the bound condition is active."),
            new("windup", FxActionPhaseKind, false, "With timed_action: played as the action's windup starts (a glow gathering, a weapon drawn back)."),
            new("commit", FxActionPhaseKind, false, "With timed_action: played as its commit starts (a muzzle flash, the swing)."),
            new("effect", FxActionPhaseKind, false, "With timed_action: played as its effect starts (sparks at the impact, a burst)."),
            new("recovery", FxActionPhaseKind, false, "With timed_action: played as its recovery starts (smoke, a settle)."),
            new("hit", FxActionPhaseKind, false, "With timed_action: played where its blow or shot strikes a body (sparks at the impact), at the struck body; no lunge."),
            new("world_hit", FxActionPhaseKind, false, "With timed_action: optional beat played when a blow or shot strikes world geometry (wall/floor ricochet sparks/scorch); falls back to \"hit\" when omitted; no lunge."),
            new("shot", FxShotKind, false, "With timed_action: optional custom 3D model (.glb), scale, and optional flight spin for this action's projectile in flight (defaults to the standard bolt when omitted)."),
        ],
        """
        {
          "type": "fx_cue",
          "id": "fireball_cue",
          "spell": "wizardry-rules:fire_bolt",
          "cast": { "fx": "wizardry-art:fire_cast", "socket": "hand_r", "duration": 0.16 },
          "travel": { "fx": "wizardry-art:fire_bolt_trail", "style": "projectile", "speed": 9.5, "color": "#ff7a22", "size": 0.18 },
          "impact": { "fx": "wizardry-art:fire_burst", "duration": 0.34, "hit_stop": 0.08, "shake": 0.35, "flash_color": "#ff8822", "decal_duration": 8.0 }
        }
        """);
}
