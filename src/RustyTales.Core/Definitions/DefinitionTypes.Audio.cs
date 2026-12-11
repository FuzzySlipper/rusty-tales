using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;

namespace RustyTales.Core.Definitions;

public static partial class DefinitionTypes
{
    /// <summary>Audio bus names accepted by sound banks and playback cues.</summary>
    public static IReadOnlyList<string> AudioBuses { get; } = ["sfx", "ambient", "ui", "music"];

    /// <summary>Spatial distance rolloff modes mapped to Engine <c>AudioRolloff</c>.</summary>
    public static IReadOnlyList<string> AudioRolloffs { get; } = ["linear", "linear_db"];

    /// <summary>Spatial acoustics modes mapped to Engine <c>AudioAcoustics</c>.</summary>
    public static IReadOnlyList<string> AudioAcousticsModes { get; } = ["world", "dry"];

    /// <summary>UI cue names a skin may bind in its <c>sounds</c> object.</summary>
    public static IReadOnlyList<string> SkinSoundCues { get; } = ["click", "menu_open", "menu_close", "buy", "sell", "page_turn", "refuse"];

    /// <summary>Gameplay/combat cue slots a <c>sound_cue</c> definition may bind.</summary>
    public static IReadOnlyList<string> SoundCueSlots { get; } =
        ["play", "swing", "cast", "impact", "hit", "miss", "crit", "heal", "defeat", "victory", "flee", "apply", "end", "equip", "unequip", "use", "footstep", "door"];

    public static DefinitionType SoundBank { get; } = new(
        "sound_bank",
        "A reusable randomized pool of audio clips with bounded pitch and volume variation, optional bus override, and optional cooldown. Lives in assets, extension or campaign modules (never rulesets) and may be referenced anywhere a \"sound\" slot is accepted.",
        [
            new("name", new TextKind(), false, "Display name shown in authoring tools and Workbench."),
            new("clips", new ListKind(new ReferenceKind("asset", "sound")), true, "One or more audio asset IDs (repeat an ID to weight it; must reference concrete audio assets, not other sound banks)."),
            new("volume", new ListKind(new NumberKind(), 2), false, "[min, max] gain multiplier (0 < min <= max <= 2; defaults to [1, 1])."),
            new("pitch", new ListKind(new NumberKind(), 2), false, "[min, max] playback pitch multiplier (0.25 <= min <= max <= 4; defaults to [1, 1])."),
            new("bus", new EnumKind(AudioBuses), false, "Optional default audio bus (\"sfx\", \"ambient\", \"ui\" or \"music\")."),
            new("cooldown_ms", new IntegerKind(), false, "Optional minimum milliseconds between consecutive triggers of this bank (>= 0; defaults to 0)."),
        ],
        """
        {
          "type": "sound_bank",
          "id": "sword_swing",
          "name": "Sword Swing",
          "clips": ["my-art:swing_1", "my-art:swing_2"],
          "volume": [0.9, 1.0],
          "pitch": [0.92, 1.08],
          "cooldown_ms": 60
        }
        """);

    public static DefinitionType SoundCue { get; } = new(
        "sound_cue",
        "Binds audio assets or sound banks to ruleset gameplay subjects (an action, spell, item, damage_type, condition, or global defaults), mirroring how \"figure\" binds visual art. Rulesets carry no audio, so sound cues live in campaign, extension or assets modules. Give exactly one of action, spell, item, damage_type, condition, or defaults: true.",
        [
            new("action", new ReferenceKind("action"), false, "Ruleset action this cue binds audio for (play/swing, hit, miss, crit)."),
            new("spell", new ReferenceKind("spell"), false, "Ruleset spell this cue binds audio for (cast, impact/hit, miss)."),
            new("item", new ReferenceKind("item"), false, "Ruleset item this cue binds audio for (swing, hit, miss, crit, equip, unequip, use)."),
            new("damage_type", new TextKind(), false, "Damage type tag (for example \"fire\" or \"slashing\") this cue binds audio for (impact/hit, crit)."),
            new("condition", new ReferenceKind("condition"), false, "Ruleset condition this cue binds audio for (apply, end)."),
            new("defaults", new BooleanKind(), false, "Set true to declare module-set fallback cues (hit, miss, crit, heal, defeat, victory, flee, swing, cast, equip, use, footstep, door)."),
            new("play", new ReferenceKind("asset", "sound"), false, "Generic trigger sound for an action."),
            new("swing", new ReferenceKind("asset", "sound"), false, "Weapon or attack swing sound."),
            new("cast", new ReferenceKind("asset", "sound"), false, "Spell cast sound."),
            new("impact", new ReferenceKind("asset", "sound"), false, "Spell or elemental damage impact sound."),
            new("hit", new ReferenceKind("asset", "sound"), false, "Successful hit or damage sound."),
            new("miss", new ReferenceKind("asset", "sound"), false, "Missed attack or failed check sound."),
            new("crit", new ReferenceKind("asset", "sound"), false, "Critical hit sound."),
            new("heal", new ReferenceKind("asset", "sound"), false, "Healing sound."),
            new("defeat", new ReferenceKind("asset", "sound"), false, "Combatant defeat sound."),
            new("victory", new ReferenceKind("asset", "sound"), false, "Combat victory fanfare."),
            new("flee", new ReferenceKind("asset", "sound"), false, "Combat flee / escape sound."),
            new("apply", new ReferenceKind("asset", "sound"), false, "Condition applied sound."),
            new("end", new ReferenceKind("asset", "sound"), false, "Condition expired / removed sound."),
            new("equip", new ReferenceKind("asset", "sound"), false, "Item equipped sound."),
            new("unequip", new ReferenceKind("asset", "sound"), false, "Item unequipped sound."),
            new("use", new ReferenceKind("asset", "sound"), false, "Consumable / item use sound."),
            new("footstep", new ReferenceKind("asset", "sound"), false, "Exploration step sound."),
            new("door", new ReferenceKind("asset", "sound"), false, "Door opening sound."),
        ],
        """
        {
          "type": "sound_cue",
          "id": "combat_defaults",
          "defaults": true,
          "swing": "placeholder-art:weapon_swing",
          "hit": "placeholder-art:weapon_hit",
          "miss": "placeholder-art:miss",
          "crit": "placeholder-art:crit",
          "defeat": "placeholder-art:defeat"
        }
        """);

    internal static ObjectKind AreaAmbientFieldKind => AudioFields.AreaAmbient;

    internal static ListKind CellSoundsFieldKind => AudioFields.CellSounds;

    internal static ObjectKind PropSoundFieldKind => AudioFields.PropSound;

    internal static ObjectKind SkinSoundsFieldKind => AudioFields.SkinSounds;

    private static class AudioFields
    {
        public static readonly ObjectKind AreaAmbient = new(
        [
            new("sound", new ReferenceKind("asset", "sound"), true, "Looping audio asset or sound_bank played on the Ambient bus while the party explores this area."),
            new("volume", new NumberKind(), false, "Relative gain multiplier (0..2; defaults to 0.65)."),
            new("pitch", new NumberKind(), false, "Playback pitch multiplier (0.25..4; defaults to 1.0)."),
        ]);

        public static readonly ObjectKind PropSound = new(
        [
            new("sound", new ReferenceKind("asset", "sound"), true, "Looping spatial audio asset or sound_bank emitted from this prop while visible."),
            new("volume", new NumberKind(), false, "Relative gain multiplier (0..2; defaults to 0.85)."),
            new("pitch", new NumberKind(), false, "Playback pitch multiplier (0.25..4; defaults to 1.0)."),
            new("range", new NumberKind(), false, "Maximum audible range in world cells (> 0; defaults to 8.0)."),
            new("rolloff", new EnumKind(AudioRolloffs), false, "Distance attenuation curve: \"linear\" (default) or \"linear_db\"."),
            new("acoustics", new EnumKind(AudioAcousticsModes), false, "Spatial acoustics mode: \"world\" (default) or \"dry\"."),
            new("offset", new ListKind(new NumberKind(), 3), false, "Optional [x, y, z] world offset from the prop's cell floor centre."),
        ]);

        public static readonly ListKind CellSounds = new(new ObjectKind(
        [
            new("sound", new ReferenceKind("asset", "sound"), true, "Looping spatial audio asset or sound_bank anchored in this cell."),
            new("volume", new NumberKind(), false, "Relative gain multiplier (0..2; defaults to 0.85)."),
            new("pitch", new NumberKind(), false, "Playback pitch multiplier (0.25..4; defaults to 1.0)."),
            new("range", new NumberKind(), false, "Maximum audible range in world cells (> 0; defaults to 8.0)."),
            new("rolloff", new EnumKind(AudioRolloffs), false, "Distance attenuation curve: \"linear\" (default) or \"linear_db\"."),
            new("acoustics", new EnumKind(AudioAcousticsModes), false, "Spatial acoustics mode: \"world\" (default) or \"dry\"."),
            new("offset", new ListKind(new NumberKind(), 3), false, "Optional [x, y, z] world offset from the cell floor centre."),
            new("when", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), false, "Optional guard expression; the spatial emitter plays only while true."),
        ]));

        public static readonly ObjectKind SkinSounds = new(
        [
            new("click", new ReferenceKind("asset", "sound"), false, "Button click UI sound."),
            new("menu_open", new ReferenceKind("asset", "sound"), false, "Menu, sheet, or inventory open UI sound."),
            new("menu_close", new ReferenceKind("asset", "sound"), false, "Menu, sheet, or inventory close UI sound."),
            new("buy", new ReferenceKind("asset", "sound"), false, "Shop purchase UI sound."),
            new("sell", new ReferenceKind("asset", "sound"), false, "Shop sale UI sound."),
            new("page_turn", new ReferenceKind("asset", "sound"), false, "Codex, journal, or sheet tab turn UI sound."),
            new("refuse", new ReferenceKind("asset", "sound"), false, "Refusal / invalid action buzz UI sound."),
        ]);
    }
}
