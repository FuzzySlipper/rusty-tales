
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

    public static DefinitionType FxCue { get; } = new(
        "fx_cue",
        "Binds declarative FX recipes (and optional phase sounds) to ruleset combat subjects — an action, spell, item, damage_type, condition, or global defaults — mirroring how \"figure\" and \"sound_cue\" keep presentation out of rulesets. Lives in assets, extension or campaign modules (never rulesets). Give exactly one of action, spell, item, damage_type, condition, or defaults: true.",
        [
            new("name", new TextKind(), false, "Optional display name shown in authoring tools."),
            new("action", new ReferenceKind("action"), false, "Ruleset action this cue binds combat FX for."),
            new("spell", new ReferenceKind("spell"), false, "Ruleset spell this cue binds combat FX for."),
            new("item", new ReferenceKind("item"), false, "Ruleset item this cue binds combat FX for."),
            new("damage_type", new TextKind(), false, "Damage type tag (for example \"fire\" or \"slashing\") this cue binds combat FX for."),
            new("condition", new ReferenceKind("condition"), false, "Ruleset condition this cue binds a persistent aura or application FX for."),
            new("defaults", new BooleanKind(), false, "Set true to declare module-set fallback combat FX cues (cast, travel, impact, heal)."),
            new("cast", FxCastPhaseKind, false, "Cast/windup beat played at the caster origin or socket."),
            new("travel", FxTravelPhaseKind, false, "Projectile, arc, or beam beat traveling from caster to target."),
            new("impact", FxImpactPhaseKind, false, "Impact burst, slash, decal, flash, hit-stop, and camera shake played at targets."),
            new("heal", FxImpactPhaseKind, false, "Healing burst/glow played on healed targets (used by defaults or healing spells/items)."),
            new("aura", FxAuraPhaseKind, false, "Looping condition aura attached to combatants while the bound condition is active."),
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
