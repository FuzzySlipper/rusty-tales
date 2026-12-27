using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;

namespace RustyTales.Core.Definitions;

public static partial class DefinitionTypes
{
    private static readonly ObjectKind FxScalarKeyKind = new(
    [
        new("age", new NumberKind(), true, "Normalized particle age from 0 to 1."),
        new("value", new NumberKind(), true, "Non-negative particle size at this age (metres in world mode, screen units in screen mode)."),
    ]);

    private static readonly ObjectKind FxColorKeyKind = new(
    [
        new("age", new NumberKind(), true, "Normalized particle age from 0 to 1."),
        new("color", new TextKind(), true, "Hex color (#rgb, #rrggbb, or #rrggbbaa) at this age."),
    ]);

    private static readonly ObjectKind FxParticleLayerKind = new(
    [
        new("visual", new EnumKind(["billboard", "cube"]), false, "Particle geometry: \"billboard\" (camera-facing quad, the default) or \"cube\"."),
        new("sprite", new ReferenceKind("asset", "picture"), false, "Optional image or flipbook sheet asset drawn on each billboard particle; omit to use the built-in soft or crisp particle sprite."),
        new("sampling", new EnumKind(Media.SamplingModes), false, "Built-in particle texture sampling when \"sprite\" is omitted: \"nearest\" (crisp pixel square) or \"linear\" (soft glow dot)."),
        new("frame_count", new IntegerKind(), false, "Number of frames in a horizontal flipbook particle sprite (>= 1; defaults to 1 or the sheet's frame count)."),
        new("flipbook_fps", new NumberKind(), false, "Flipbook playback speed in frames per second (>= 0; defaults to 0)."),
        new("mode", new EnumKind(["loop", "burst"]), false, "\"loop\" (continuous emitter, the default) or \"burst\" (one-shot cosmetic burst)."),
        new("rate", new NumberKind(), false, "Continuous emission rate in particles per second (>= 0; defaults to 10 in loop mode, 0 in burst mode)."),
        new("burst", new IntegerKind(), false, "Particles emitted per burst (>= 0; defaults to 12 in burst mode, 0 in loop mode)."),
        new("max_particles", new IntegerKind(), false, "Maximum live particles reserved by this emitter (1..1024; defaults to 32)."),
        new("lifetime", new ListKind(new NumberKind(), 2), false, "[min, max] particle lifetime in seconds (0 < min <= max; defaults to [0.6, 1.2])."),
        new("velocity_min", new ListKind(new NumberKind(), 3), false, "[x, y, z] minimum initial velocity in cells/second (defaults to [-0.15, 0.25, -0.15])."),
        new("velocity_max", new ListKind(new NumberKind(), 3), false, "[x, y, z] maximum initial velocity in cells/second (defaults to [0.15, 0.65, 0.15])."),
        new("acceleration", new ListKind(new NumberKind(), 3), false, "[x, y, z] constant acceleration in cells/second^2 (gravity or buoyancy)."),
        new("offset", new ListKind(new NumberKind(), 3), false, "[x, y, z] spawn offset from the FX anchor in cells (defaults to [0, 0, 0])."),
        new("size_mode", new EnumKind(["world", "screen"]), false, "Whether size_curve measures world metres (\"world\", the default) or screen-space units (\"screen\")."),
        new("blend", new EnumKind(["alpha", "additive"]), false, "How billboard particles blend into the frame: \"alpha\" (default) or \"additive\" (fire/sparks/magic)."),
        new("softness", new NumberKind(), false, "Depth softness fade distance in metres (>= 0; 0 keeps a hard depth edge)."),
        new("backdrop", new BooleanKind(), false, "If true, draws the particles in the backdrop layer."),
        new("lit", new BooleanKind(), false, "Whether scene lights illuminate the particles (defaults to false when blend is \"additive\" so glows stay bright in the dark, and true otherwise)."),
        new("size_curve", new ListKind(FxScalarKeyKind), false, "Size keyframes over normalized particle age (0..1, in non-decreasing age order; defaults to shrinking from 0.08 to 0.01)."),
        new("color_curve", new ListKind(FxColorKeyKind), false, "Color/alpha keyframes over normalized particle age (0..1, in non-decreasing age order; defaults to white fading out)."),
    ]);

    private static readonly ObjectKind FxSpriteLayerKind = new(
    [
        new("asset", new ReferenceKind("asset", "picture"), true, "Image or animated sheet asset drawn as an FX billboard."),
        new("animation", new TextKind(), false, "Named animation on the sheet to play; defaults to the sheet's first animation."),
        new("height", new NumberKind(), false, "Billboard height in world cells (> 0; defaults to 0.75)."),
        new("offset", new ListKind(new NumberKind(), 3), false, "[x, y, z] offset from the FX anchor in cells (defaults to [0, 0, 0]). An area's or prefab's sprite stands on that point; a combat or attachment fx's is centred on it."),
        new("billboard", new EnumKind(["cylindrical", "spherical"]), false, "Billboard orientation: \"cylindrical\" (upright, default) or \"spherical\" (fully camera-facing)."),
        new("blend", new EnumKind(["alpha", "additive"]), false, "Sprite blend mode: \"alpha\" (default) or \"additive\"."),
        new("softness", new NumberKind(), false, "Depth softness fade distance in metres (>= 0)."),
        new("tint", new TextKind(), false, "Optional hex tint color (#rgb, #rrggbb, or #rrggbbaa)."),
        new("emission_color", new TextKind(), false, "Optional hex emission color (#rgb or #rrggbb)."),
        new("emission_intensity", new NumberKind(), false, "Emission strength (>= 0; defaults to 1.0 when emission_color is set; values above bloom threshold trigger Engine bloom)."),
        new("wind_bend", new NumberKind(), false, "How far the sprite's top leans per metre of height under area wind (>= 0)."),
        new("wind_whole_texels", new BooleanKind(), false, "If true, quantizes wind sway to whole texels for crisp pixel art."),
    ]);

    private static readonly ObjectKind FxLightLayerKind = new(
    [
        new("color", new TextKind(), true, "Hex light color (#rgb or #rrggbb)."),
        new("intensity", new NumberKind(), false, "Base light intensity (>= 0; defaults to 1.5)."),
        new("range", new NumberKind(), false, "Light falloff range in cells (> 0; defaults to 4.0)."),
        new("offset", new ListKind(new NumberKind(), 3), false, "[x, y, z] offset from the FX anchor in cells (defaults to [0, 0.7, 0], a torch flame's height; a hit's or a weapon's glow usually wants [0, 0, 0])."),
        new("flicker_speed", new NumberKind(), false, "Flicker oscillation frequency in Hz (>= 0; 0 for a steady light)."),
        new("flicker_amount", new NumberKind(), false, "Fractional flicker amplitude (0..1; 0 for steady)."),
        new("shadows", new BooleanKind(), false, "If true, the light casts shadows while the campaign's rendering asks for shadows (a point light takes 6 shadow layers)."),
    ]);

    private static readonly ObjectKind FxDecalLayerKind = new(
    [
        new("asset", new ReferenceKind("asset", "picture"), true, "Image asset projected onto world geometry as a decal."),
        new("size", new ListKind(new NumberKind(), 3), false, "[width, depth, length] projection box in cells (positive numbers; defaults to [0.9, 0.5, 0.9])."),
        new("offset", new ListKind(new NumberKind(), 3), false, "[x, y, z] offset from the FX anchor in cells."),
        new("color", new TextKind(), false, "Hex color and opacity (#rgb, #rrggbb, or #rrggbbaa; defaults to #ffffff)."),
        new("emission", new TextKind(), false, "Optional hex emissive color (#rgb or #rrggbb) for glowing runes or hot scorch marks."),
        new("emission_intensity", new NumberKind(), false, "Emissive multiplier (>= 0; defaults to 1.0 when emission is set)."),
        new("rotation", new NumberKind(), false, "Yaw rotation in degrees around the vertical axis (defaults to 0)."),
    ]);

    private static readonly ObjectKind FxShaderKind = new(
    [
        new("file", new TextKind(), true, "Module-relative path to a WGSL shader (.wgsl) outside source/."),
        new("params", new MapKind(new TextKind(), new NumberKind()), false, "Optional named scalar shader uniform parameters."),
    ]);

    public static DefinitionType Fx { get; } = new(
        "fx",
        "A declarative, reusable visual effect recipe (particles, glowing/wind-swaying billboard sprites, flickering dynamic lights, projected decals, optional custom WGSL shader and sound cue) mapped directly to Engine primitives. Lives in assets, extension or campaign modules (never rulesets) and is referenced by logical ID from areas, cells, props, prefabs, or combat cues.",
        [
            new("name", new TextKind(), false, "Display name."),
            new("duration", new NumberKind(), false, "Nominal duration in seconds (> 0) for one-shot FX."),
            new("particles", new ListKind(FxParticleLayerKind), false, "Engine PresentationParticleDescriptor emitters (looping or burst)."),
            new("sprites", new ListKind(FxSpriteLayerKind), false, "Animated or glowing billboard sprites with additive/softness/emission/wind controls."),
            new("lights", new ListKind(FxLightLayerKind), false, "Dynamic point lights with optional flicker."),
            new("decals", new ListKind(FxDecalLayerKind), false, "Projected world decals (floor sigils, scorch marks, splatters). Each decal samples its own image texture, so multiple distinct decal images can coexist in the same view."),
            new("shader", FxShaderKind, false, "Optional custom WGSL shader resource and uniform defaults."),
            new("sound", new ReferenceKind("asset", "sound"), false, "Optional one-shot sound asset associated with this effect."),
        ],
        """
        {
          "type": "fx",
          "id": "torch_embers",
          "name": "Torch Embers",
          "particles": [
            {
              "mode": "loop",
              "blend": "additive",
              "sampling": "linear",
              "rate": 10,
              "max_particles": 24,
              "lifetime": [0.5, 1.3],
              "offset": [0, 0.55, 0],
              "velocity_min": [-0.14, 0.25, -0.14],
              "velocity_max": [0.14, 0.65, 0.14],
              "acceleration": [0, 0.12, 0],
              "softness": 0.15,
              "size_curve": [ { "age": 0, "value": 0.07 }, { "age": 1, "value": 0.01 } ],
              "color_curve": [ { "age": 0, "color": "#ffaa44ee" }, { "age": 0.6, "color": "#d94a1bcc" }, { "age": 1, "color": "#44110600" } ]
            }
          ],
          "lights": [
            { "color": "#ff9e42", "intensity": 1.6, "range": 4.2, "offset": [0, 0.65, 0], "flicker_speed": 6.5, "flicker_amount": 0.18 }
          ]
        }
        """);

    internal static ObjectKind AreaAtmosphereFieldKind => FxFields.AreaAtmosphere;

    internal static ListKind CellFxFieldKind => FxFields.CellFx;

    private static class FxFields
    {
        public static readonly ObjectKind AreaAtmosphere = new(
        [
            new("fog", new ObjectKind(
            [
                new("mode", new EnumKind(["off", "linear", "exponential", "exponential_squared"]), true, "Distance fog falloff mode."),
                new("color", new TextKind(), false, "Hex fog color (#rgb or #rrggbb; defaults to #14141c), or \"horizon\" to match the area's live sky.horizon (falling back to sky.color)."),
                new("start", new NumberKind(), false, "Linear fog start distance in cells (>= 0; defaults to 2.0)."),
                new("end", new NumberKind(), false, "Linear fog end distance in cells (> start; defaults to 10.0)."),
                new("density", new NumberKind(), false, "Exponential fog density (>= 0; defaults to 0.12)."),
            ]), false, "Distance fog applied while the party is in this area (Engine FogRequest)."),
            new("bloom", new ObjectKind(
            [
                new("threshold", new NumberKind(), false, "Luminance threshold above which bright/emissive surfaces bloom (>= 0; defaults to 1.05)."),
                new("intensity", new NumberKind(), false, "Bloom strength (>= 0; 0 disables bloom)."),
            ]), false, "Post-process bloom budget for this area (Engine BloomRequest)."),
            new("wind", new ObjectKind(
            [
                new("direction", new ListKind(new NumberKind(), 2), false, "[x, z] wind direction vector (defaults to [1, 0])."),
                new("strength", new NumberKind(), false, "Base wind strength (>= 0; defaults to 0)."),
                new("speed", new NumberKind(), false, "Optional wind speed in m/s for voxel place weather (defaults to strength)."),
                new("vector", new ListKind(new NumberKind(), 3), false, "Optional explicit 3D wind vector [east, south, up] in m/s for voxel place weather and smoke drift."),
                new("gust", new NumberKind(), false, "Wind gust variation (>= 0; defaults to 0)."),
            ]), false, "Global area wind driving sprites with wind_bend (Engine WindRequest) and voxel flows/smoke drift."),
            new("precipitation", new ObjectKind(
            [
                new("drops", new IntegerKind(), true, "Number of simultaneous falling drops/flakes (>= 0; 0 disables precipitation)."),
                new("shape", new EnumKind(["streak", "flake"]), false, "\"streak\" (rain) or \"flake\" (snow, ash, spores; default)."),
                new("velocity", new ListKind(new NumberKind(), 3), false, "[x, y, z] fall velocity in cells/second (defaults to [0, -1.2, 0])."),
                new("size", new NumberKind(), false, "Drop/flake world size in metres (> 0; defaults to 0.03)."),
                new("streak_seconds", new NumberKind(), false, "Streak trail duration in seconds (>= 0; defaults to 0)."),
                new("color", new TextKind(), false, "Hex color with optional alpha (#rgb, #rrggbb, or #rrggbbaa; defaults to #dce6ff88)."),
                new("additive", new BooleanKind(), false, "If true, blends drops additively (glowing embers or magic motes)."),
                new("radius", new NumberKind(), false, "Horizontal radius around the camera in cells (> 0; defaults to 6.0)."),
                new("height", new NumberKind(), false, "Vertical spawn column height in cells (> 0; defaults to 4.0)."),
                new("pixel_size", new NumberKind(), false, "Optional screen pixel snapping size (>= 0; > 0 snaps drops for crisp pixel art)."),
                new("rain", new NumberKind(), false, "The rain that falls with them under the open sky of a voxel area with flows, in millimetres an hour (>= 0; default 0, only the look): 2 a drizzle, 10 heavy rain, 50 a cloudburst. It wets what does not burn yet, and gathers as water where something holds it. A crate well alight goes out within 25 seconds at 100 and within 15 at 300, and hardly at 50; what burns under a roof burns on."),
            ]), false, "Area-wide weather particles (rain, snow, ash, dungeon dust, glowing spores) via Engine PrecipitationRequest."),
            new("fx", new ListKind(new ReferenceKind("fx")), false, "Looping environmental FX anchored around the party while exploring this area."),
            new("ambient", AreaAmbientFieldKind, false, "Optional looping area ambient soundscape played on the Ambient bus while exploring this area."),
        ]);

        public static readonly ListKind CellFx = new(new ObjectKind(
        [
            new("fx", new ReferenceKind("fx"), true, "Logical ID of the fx definition to place in this cell."),
            new("offset", new ListKind(new NumberKind(), 3), false, "Optional [x, y, z] offset from cell floor centre in cells."),
            new("when", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), false, "Optional guard expression; the FX plays only while true."),
        ]));
    }
}
