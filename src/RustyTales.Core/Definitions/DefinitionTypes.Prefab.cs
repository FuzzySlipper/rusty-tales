using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;

namespace RustyTales.Core.Definitions;

public static partial class DefinitionTypes
{
    /// <summary>Placement anchors supported by <c>prefab.anchor</c>.</summary>
    public static IReadOnlyList<string> PrefabAnchors { get; } = ["floor", "wall", "ceiling"];

    private static readonly ObjectKind PrefabLightKind = new(
    [
        new("color", new TextKind(), true, "Hex light color (#rgb or #rrggbb)."),
        new("intensity", new NumberKind(), false, "Base light intensity (>= 0; defaults to 1.5)."),
        new("range", new NumberKind(), false, "Light falloff range in cells (> 0; defaults to 4.0)."),
        new("offset", new ListKind(new NumberKind(), 3), false, "[x, y, z] offset from the prefab anchor in cells (defaults to [0, 0.7, 0])."),
        new("flicker_speed", new NumberKind(), false, "Flicker oscillation frequency in Hz (>= 0; 0 for steady)."),
        new("flicker_amount", new NumberKind(), false, "Fractional flicker amplitude (0..1; 0 for steady)."),
        new("shadows", new BooleanKind(), false, "If true, the light casts shadows while the campaign's rendering asks for shadows (a point light takes 6 shadow layers)."),
    ]);

    private static readonly ObjectKind PrefabStateKind = new(
    [
        new("id", new TextKind(), true, $"Unique local state ID within this prefab ({DefinitionIds.FormatDescription}), for example \"lit\", \"unlit\", \"open\", \"closed\", \"armed\", \"sprung\"."),
        new("when", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), false, "Optional boolean guard expression evaluated in order; the first matching state becomes active. Reads campaign.var, area.var, campaign.steps, campaign.days or carried(...)."),
        new("sprite", new ReferenceKind("asset", "figure"), false, "Optional figure sheet asset drawn in this state (mutually exclusive with mesh and cube_object)."),
        new("mesh", new TextKind(), false, "Optional module-relative path to a static binary glTF (.glb) mesh outside source/ drawn in this state (mutually exclusive with sprite and cube_object)."),
        new("cube_object", new ReferenceKind("asset", "cube_object"), false, "Optional small-cube 3D voxel object (.cubeobject asset) drawn in this state (mutually exclusive with sprite and mesh). Inherits terrain.cell_size / voxels.cell_size scaling, terrain Z-snapping, and sector cell streaming."),
        new("surfaces", new ReferenceKind("surface_set"), false, "With cube_object: optional surface_set supplying materials in this state (overrides the prefab's base surfaces and area default)."),
        new("cube_materials", new MapKind(new TextKind(), new TextKind()), false, "With cube_object: optional remap from the .cubeobject's surface names to surface names in the active surface_set (merged over base cube_materials)."),
        new("animation", new TextKind(), false, "Named animation on the sprite sheet to play in this state (defaults to \"idle\")."),
        new("tint", new TextKind(), false, "Optional hex tint color (#rgb, #rrggbb, or #rrggbbaa) applied to the sprite or mesh in this state."),
        new("fx", new ListKind(new ReferenceKind("fx")), false, "Optional list of looping fx definitions active in this state (pass [] to suppress base fx)."),
        new("light", PrefabLightKind, false, "Optional dynamic point light active in this state (overrides base light)."),
        new("sound", PropSoundFieldKind, false, "Optional looping spatial 3D audio emitter active in this state (overrides base sound)."),
        new("label", new TextKind(), false, "Optional player-facing interaction label in this state (for example \"Light Brazier\" vs \"Warm Hands\")."),
        new("hidden", new BooleanKind(), false, "If true, hides the prefab's visual, FX, light, and audio while this state is active."),
    ]);

    internal static ObjectKind CellPrefabFieldKind => PrefabFields.CellPrefab;

    private static class PrefabFields
    {
        public static readonly ObjectKind CellPrefab = new(
        [
            new("prefab", new ReferenceKind("prefab"), true, "Logical ID of the reusable prefab definition placed in this cell."),
            new("state", new TextKind(), false, "Optional fixed state ID on the prefab, overriding guard evaluation."),
            new("var", new TextKind(), false, "Optional campaign or area variable ID bound to this instance: a string value selects a matching state ID; a truthy boolean/number selects the first non-default state; falsy selects default_state."),
            new("when", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), false, "Show this prefab instance only while this holds."),
            new("hidden", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), false, "Hide this prefab instance while this holds."),
            new("facing", new EnumKind(["north", "east", "south", "west"]), false, "Optional cardinal orientation override for meshes and directional prefabs."),
            new("offset", new ListKind(new NumberKind(), 3), false, "Optional per-instance [x, y, z] offset in cells added to the prefab's default offset."),
            new("scale", new NumberKind(), false, "Optional per-instance scale multiplier (> 0; defaults to 1.0)."),
        ]);
    }

    public static DefinitionType Prefab { get; } = new(
        "prefab",
        "A reusable, composite stateful world prop bundling a base visual (figure sprite sheet, static .glb mesh, or small-cube .cubeobject voxel object), optional named states selected by variable/expression guards, per-state looping FX emitters, dynamic flickering lights, spatial 3D ambient audio loops, and optional default interaction event/hint. Lives in assets, extension or campaign modules (never rulesets) and is placed on area cells via cell.prefab.",
        [
            new("name", new TextKind(), false, "Display name shown in Workbench and inspection tools."),
            new("anchor", new EnumKind(PrefabAnchors), false, "Default placement anchor: \"floor\" (default), \"wall\", or \"ceiling\"."),
            new("offset", new ListKind(new NumberKind(), 3), false, "Default [x, y, z] offset from the cell centre in cells."),
            new("scale", new NumberKind(), false, "Default uniform scale multiplier (> 0; defaults to 1.0)."),
            new("surface_y", new NumberKind(), false, "Optional tabletop or counter surface height in metres above cell ground (for example 0.78 for a counter or 0.85 for an anvil); floor items placed on this cell rest on top of it."),
            new("surface_slots", new ListKind(new ListKind(new NumberKind(), 2)), false, "Optional list of [dx, dz] cell-centre offsets (in cells) where tabletop items are arranged on this surface."),
            new("sprite", new ReferenceKind("asset", "figure"), false, "Default figure sheet asset (mutually exclusive with mesh and cube_object)."),
            new("mesh", new TextKind(), false, "Default module-relative static binary glTF (.glb) mesh outside source/ (mutually exclusive with sprite and cube_object)."),
            new("cube_object", new ReferenceKind("asset", "cube_object"), false, "Default small-cube 3D voxel object (.cubeobject asset, mutually exclusive with sprite and mesh). Inherits terrain.cell_size / voxels.cell_size scaling, terrain Z-snapping, and sector cell streaming."),
            new("surfaces", new ReferenceKind("surface_set"), false, "With cube_object: optional surface_set supplying materials for the cube object (defaults to the area's terrain.surfaces or voxels.surfaces)."),
            new("cube_materials", new MapKind(new TextKind(), new TextKind()), false, "With cube_object: optional remap from the .cubeobject's surface names to surface names in the active surface_set."),
            new("materials", new MapKind(new TextKind(), Domains.MeshKitDomain.MaterialSpecFieldKind), false, "Optional named PBR surface overrides keyed by glTF material name (or \"*\" for every primitive), letting static .glb props share module surface textures without duplicating embedded PNGs."),
            new("animation", new TextKind(), false, "Default sprite animation name (defaults to \"idle\")."),
            new("fx", new ListKind(new ReferenceKind("fx")), false, "Default looping FX definitions attached to this prefab."),
            new("light", PrefabLightKind, false, "Default dynamic point light attached to this prefab."),
            new("sound", PropSoundFieldKind, false, "Default looping spatial 3D audio emitter attached to this prefab."),
            new("event", new ReferenceKind("event"), false, "Optional default event run when interacting with or stepping onto a cell holding this prefab."),
            new("interact", new BooleanKind(), false, "If true, the prefab's default event runs on explicit interaction (`interact`/`examine`/`pull`) rather than step-on."),
            new("label", new TextKind(), false, "Optional default player-facing interaction label (for example \"Light Brazier\" or \"Open Chest\")."),
            new("default_state", new TextKind(), false, "Fallback state ID used when no guarded state matches (defaults to the first unguarded state)."),
            new("states", new ListKind(PrefabStateKind), false, "Named states evaluated in order; first matching \"when\" guard becomes active."),
        ],
        """
        {
          "type": "prefab",
          "id": "catacomb_brazier",
          "name": "Catacomb Brazier",
          "anchor": "floor",
          "default_state": "unlit",
          "interact": true,
          "states": [
            {
              "id": "lit",
              "when": "campaign.var.brazier_lit",
              "sprite": "wizardry-art:brazier_lit",
              "fx": ["wizardry-art:catacomb_embers"],
              "light": { "color": "#ff9e42", "intensity": 1.8, "range": 4.5, "offset": [0, 0.72, 0], "flicker_speed": 6.0, "flicker_amount": 0.18 },
              "label": "Warm Hands at Brazier"
            },
            {
              "id": "unlit",
              "sprite": "wizardry-art:brazier_unlit",
              "fx": [],
              "label": "Light Brazier"
            }
          ]
        }
        """);
}
