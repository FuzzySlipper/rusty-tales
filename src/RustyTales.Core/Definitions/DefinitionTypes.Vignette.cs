using RustyTales.Kernel.Definitions;

namespace RustyTales.Core.Definitions;

public static partial class DefinitionTypes
{
    public static IReadOnlyList<string> VignetteEasings { get; } = ["linear", "ease_in_out", "ease_out"];

    public static IReadOnlyList<string> VignetteBlends { get; } = ["alpha", "additive"];

    public static IReadOnlyList<string> VignetteFits { get; } = ["cover", "contain", "stretch"];

    public static IReadOnlyList<string> VignetteTransitions { get; } = ["fade", "cut"];

    private static readonly ObjectKind VignetteLayerKind = new(
    [
        new("asset", new ReferenceKind("asset", "picture"), true, "Layer visual asset (image or sheet PNG; must not be a video or nested vignette)."),
        new("depth", new NumberKind(), false, "Parallax breathing depth weight (0 = fixed background, 1 = foreground; default 0)."),
        new("pan_from", new ListKind(new NumberKind(), 2), false, "Starting normalized viewport offset [x, y] (for example [-0.04, 0.0]; default [0, 0])."),
        new("pan_to", new ListKind(new NumberKind(), 2), false, "Ending normalized viewport offset [x, y] (for example [0.04, 0.0]; default pan_from)."),
        new("zoom_from", new NumberKind(), false, "Starting scale factor (> 0; default 1.0). Values > 1.0 leave headroom for pan without revealing edges."),
        new("zoom_to", new NumberKind(), false, "Ending scale factor (> 0; default zoom_from)."),
        new("opacity_from", new NumberKind(), false, "Starting layer opacity in [0, 1] (default 1.0)."),
        new("opacity_to", new NumberKind(), false, "Ending layer opacity in [0, 1] (default opacity_from)."),
        new("delay", new NumberKind(), false, "Delay in seconds (>= 0; default 0) before this layer begins panning/fading."),
        new("easing", new EnumKind(VignetteEasings), false, "Motion curve: \"ease_in_out\" (default), \"ease_out\", or \"linear\"."),
        new("blend", new EnumKind(VignetteBlends), false, "Layer blend mode: \"alpha\" (default) or \"additive\" (for glows, torch haze, light shafts)."),
        new("fit", new EnumKind(VignetteFits), false, "Viewport fitting: \"cover\" (default), \"contain\", or \"stretch\"."),
    ]);

    private static readonly ObjectKind VignetteBeatKind = new(
    [
        new("picture", new ReferenceKind("asset", "picture"), false, "Optional single background image or sheet PNG for this beat (shorthand for a single static layer when \"layers\" is omitted)."),
        new("layers", new ListKind(VignetteLayerKind), false, "Optional ordered back-to-front list of 1–8 PNG image or sheet layers for this beat. Provide either \"layers\" or \"picture\"."),
        new("duration", new NumberKind(), false, "Duration in seconds (> 0; defaults to the vignette's duration) before advancing to the next beat."),
        new("fade_in", new NumberKind(), false, "Optional beat fade-in seconds (>= 0; defaults to the vignette's fade_in)."),
        new("fade_out", new NumberKind(), false, "Optional beat fade-out seconds (>= 0; defaults to the vignette's fade_out)."),
        new("transition", new EnumKind(VignetteTransitions), false, "Transition entering this beat: \"fade\" (default) or \"cut\"."),
        new("text", new TextKind(), false, "Optional caption or narration line displayed during this beat."),
        new("speaker", new TextKind(), false, "Optional speaker label for this beat's caption."),
        new("sound", new ReferenceKind("asset", "sound"), false, "Optional one-shot sound effect played when this beat begins."),
        new("voice", new ReferenceKind("asset", "sound"), false, "Optional voice-over audio cue played when this beat begins."),
        new("music", new ReferenceKind("asset", "music"), false, "Optional music track started when this beat begins."),
        new("fx", new ListKind(new ReferenceKind("fx")), false, "Optional ambient FX definitions overlaid during this beat."),
        new("skippable", new BooleanKind(), false, "Whether this beat may be skipped (defaults to the vignette's skippable)."),
    ]);

    public static DefinitionType Vignette { get; } = new(
        "vignette",
        "A layered narrative motion plate or multi-beat cutscene sequence: either 1–8 (typically 2–5) PNG/sheet layers ordered back-to-front with smooth parallax pan, zoom, and opacity keyframes, or ordered \"beats\" with per-beat layers/pictures, captions, voice/sound/music cues, transitions, and skippable stepping. Accepted anywhere a picture slot is used (event picture, cell backdrop, intro, boss reveal, ending); static contexts and headless play resolve its fallback still cleanly.",
        [
            new("name", new TextKind(), false, "Optional display name for Workbench and inspection."),
            new("duration", new NumberKind(), false, "Duration in seconds (> 0; default 6.0) of the primary camera pan/zoom sweep (or default beat duration when \"beats\" is used)."),
            new("loop", new BooleanKind(), false, "If true (default for single-plate vignettes; false by default for multi-beat vignettes), smoothly cycles after the sweep/sequence; if false, holds at the final pose."),
            new("fade_in", new NumberKind(), false, "Global fade-in seconds (>= 0; default 0.45)."),
            new("fade_out", new NumberKind(), false, "Optional fade-out seconds (>= 0; default 0.0) when loop is false."),
            new("skippable", new BooleanKind(), false, "Whether the player may advance/skip this cutscene sequence (default true)."),
            new("fallback", new ReferenceKind("asset", "picture"), false, "Optional still image or sheet used in static contexts (thumbnails, combat backdrops); defaults to layers[0].asset or beats[0]'s first visual."),
            new("fx", new ListKind(new ReferenceKind("fx")), false, "Optional ambient FX definitions overlaid in front of the vignette (such as rising embers, falling snow, or floating dust)."),
            new("sound", new ReferenceKind("asset", "sound"), false, "Optional audio asset or sound_bank played when the vignette begins."),
            new("music", new ReferenceKind("asset", "music"), false, "Optional music track started when the vignette plays."),
            new("layers", new ListKind(VignetteLayerKind), false, "Ordered back-to-front list of 1–8 PNG image or sheet layers. Give either \"layers\" or \"beats\"."),
            new("beats", new ListKind(VignetteBeatKind), false, "Optional ordered multi-beat cutscene sequence (each beat carries its own picture/layers, duration, transition, caption/speaker, sound/voice/music, and fx). Give either \"layers\" or \"beats\"."),
        ],
        """
        {
          "type": "vignette",
          "id": "catacomb_intro_vignette",
          "name": "Catacombs of Ash — Descent",
          "duration": 8.0,
          "loop": true,
          "fade_in": 0.6,
          "fx": ["catacomb_embers"],
          "layers": [
            { "asset": "vignette_catacomb_bg", "depth": 0.1, "zoom_from": 1.06, "zoom_to": 1.12, "pan_from": [-0.015, 0.0], "pan_to": [0.015, 0.0] },
            { "asset": "vignette_catacomb_mist", "depth": 0.4, "zoom_from": 1.08, "zoom_to": 1.14, "pan_from": [0.04, 0.0], "pan_to": [-0.04, 0.0], "opacity_from": 0.55, "opacity_to": 0.85 },
            { "asset": "vignette_catacomb_knight", "depth": 0.8, "zoom_from": 1.04, "zoom_to": 1.15, "pan_from": [-0.02, 0.01], "pan_to": [0.02, -0.01] },
            { "asset": "vignette_catacomb_glow", "depth": 1.0, "blend": "additive", "opacity_from": 0.35, "opacity_to": 0.85 }
          ]
        }
        """);
}
