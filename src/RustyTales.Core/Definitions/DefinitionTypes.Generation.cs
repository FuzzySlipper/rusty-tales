using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;

namespace RustyTales.Core.Definitions;

public static partial class DefinitionTypes
{
    /// <summary>An area cell's fields without <c>at</c>, all optional; shared by <c>emit.cells</c> and layer feature <c>fields</c>.</summary>
    internal static ObjectKind EmittedCell { get; }

    /// <summary>An area door's fields without <c>at</c> or <c>facing</c>, all optional; shared by <c>emit.doors</c> and connect <c>door_fields</c>.</summary>
    internal static ObjectKind EmittedDoor { get; }

    /// <summary>A layered procedural generator whose output is an ordinary area.</summary>
    public static DefinitionType Generator { get; }

    /// <summary>An authored room or dungeon-block piece placed by <c>stamp</c> or <c>assemble_blocks</c>.</summary>
    public static DefinitionType Fragment { get; }

    private static DefinitionType FragmentType() => new(
        "fragment",
        "An authored room or dungeon-block piece placed by stamp or assemble_blocks layers: glyph rows, terrain legend, optional features, typed perimeter doorway ports, structural role, and block-local channels/metadata that rotate cleanly with the fragment. Lives in campaign or extension modules.",
        [
            new("name", new TextKind(), false, "Display name, for people and tools."),
            new("role", new EnumKind(["start", "interior", "normal", "hazard", "wet", "objective", "quest", "exit", "boss", "border", "cap"]), false, "Optional structural role used by assemble_blocks (e.g. \"start\", \"interior\", \"hazard\", \"objective\", \"exit\", \"boss\", \"border\", or \"cap\")."),
            new("rows", new ListKind(new TextKind()), true, "Rows of glyphs, north to south, all the same width. A space keeps whatever the canvas has there."),
            new("legend", new MapKind(new TextKind(), new TextKind()), true, "Each glyph (one character) to the terrain it sets, by the generator's terrain names."),
            new("features", new MapKind(new TextKind(), new TextKind()), false, "Glyphs that also place a feature, to the feature's name, such as { \"A\": \"altar\" }."),
            new("ports", new ListKind(new ObjectKind(
            [
                new("edge", new EnumKind(["north", "south", "east", "west"]), true, "Perimeter side of the fragment where the doorway socket opens."),
                new("offset", new IntegerKind(), true, "0-based cell offset along that edge (left-to-right for north/south, top-to-bottom for east/west)."),
                new("width", new IntegerKind(), false, "Opening width in cells (default 1; >= 1)."),
                new("kind", new TextKind(), false, "Optional port compatibility tag (default \"default\", e.g. \"avenue\", \"vent\", \"portal\"); \"*\" matches any kind."),
                new("door", new EnumKind(["auto", "open", "door", "locked", "secret"]), false, "Optional edge style when connected: \"auto\" (default: use layer doors chance), \"open\", \"door\", \"locked\", or \"secret\"."),
                new("door_fields", EmittedDoor, false, "Optional area door fields applied when this port forms a doorway."),
            ])), false, "Optional typed perimeter doorway sockets snapped together by assemble_blocks."),
            new("tags", new ListKind(new TextKind()), false, "Optional block tags (valid IDs) written to numeric channels tag_<name> = 1 on passable cells for downstream populate/place filtering."),
            new("safe_zone", new BooleanKind(), false, "If true, writes numeric channel safe_zone = 1 on passable cells of this block so enemy populate layers can exclude it."),
            new("ambient_zone", new TextKind(), false, "Optional ambient/audio zone ID written to numeric channel ambient_<zone> = 1 on passable cells."),
            new("channels", new MapKind(new TextKind(), new MapKind(new TextKind(), new NumberKind())), false, "Optional block-local numeric channels by glyph (e.g. { \"floor\": { \".\": 0, \"^\": 2 }, \"water_level\": { \"~\": 1 } }), rotated automatically with the fragment."),
            new("cell_fields", new MapKind(new TextKind(), EmittedCell), false, "Optional emitted area cell fields keyed by glyph, carried on features placed at those glyphs and rotated with the fragment."),
        ],
        """
        {
          "type": "fragment",
          "id": "altar_room",
          "role": "objective",
          "rows": ["#####", "#...#", "#.A.#", "#...#", "##.##"],
          "legend": { "#": "rock", ".": "floor", "A": "floor" },
          "features": { "A": "altar" },
          "ports": [{ "edge": "south", "offset": 2, "width": 1, "kind": "avenue" }]
        }
        """);

    private static ObjectKind EmittedCellKind()
    {
        ObjectKind areaCell = (ObjectKind)((ListKind)Area.Fields.Single(field => field.Name == "cells").Kind).Item;
        return new(areaCell.Fields
            .Where(field => field.Name != "at")
            .Select(field => field with { Required = false })
            .ToList());
    }

    private static ObjectKind EmittedDoorKind()
    {
        ObjectKind areaDoor = (ObjectKind)((ListKind)Area.Fields.Single(field => field.Name == "doors").Kind).Item;
        return new(areaDoor.Fields
            .Where(field => field.Name is not ("at" or "facing"))
            .Select(field => field with { Required = false })
            .ToList());
    }

    private static DefinitionType GeneratorType()
    {
        ObjectKind emittedArea = new(Area.Fields
            .Where(field => field.Name is not ("map" or "tilemap" or "cells" or "entries" or "view"))
            .Select(field => field with { Required = false })
            .ToList());
        ObjectKind tacticsBody = (ObjectKind)((ListKind)TacticsTypes.Tactics.Fields.Single(field => field.Name == "bodies").Kind).Item;
        ObjectKind emittedTacticsBody = new(
        [
            .. tacticsBody.Fields
                .Where(field => field.Name is not ("at" or "party" or "route"))
                .Select(field => field.Name == "id" ? field with { Required = false } : field),
            new("patrol", new IntegerKind(), false, "Optional out-and-back patrol loop length (at least 2 cells) walked along open edges from the feature cell."),
            new("mount", new EnumKind(["floor", "wall"]), false, "Placement mode: \"floor\" (default, cell center on floor) or \"wall\" (snaps flush to an adjacent solid voxel wall face and records wall_mount)."),
            new("mount_height", new NumberKind(), false, "With mount: \"wall\": vertical elevation above the cell's floor in world units (default 0.65)."),
            new("mount_offset", new NumberKind(), false, "With mount: \"wall\": inset off the wall face into the room in cells (default 0.06)."),
            new("wall_face", new EnumKind(["auto", "north", "south", "east", "west"]), false, "With mount: \"wall\": wall side of the cell to snap to (default \"auto\", picking the first adjacent solid wall)."),
        ]);
        ObjectKind emittedTacticsParty = new(
        [
            new("id", new TextKind(), false, "The party body's ID in the emitted tactics (default \"party\")."),
            new("body", new ReferenceKind("body"), true, "How the party body moves."),
            new("name", new TextKind(), false, "Its name in facts, instead of the body's."),
            new("control", new EnumKind(["player", "none"]), false, "Whether step, turn and dodge may name it (default player)."),
        ]);
        ObjectKind emittedMeshKitCell = new(
        [
            new("floor", new TextKind(), false, "Kit piece ID replacing this cell's floor."),
            new("ceiling", new TextKind(), false, "Kit piece ID replacing this cell's ceiling."),
            new("overlay", new TextKind(), false, "Optional kit piece ID placed on this cell."),
            new("yaw", new MeshKitYawKind(), false, "Clockwise yaw in degrees around +Y (0 = north, 90 = east, 180 = south, 270 = west), or \"auto\" to face the cell's first open side."),
            new("elevation", new NumberKind(), false, "Optional floor elevation offset for this cell, in cells."),
        ]);
        ObjectKind emittedTactics = new(
        [
            new("party", emittedTacticsParty, false, "The party body placed in the generated tactical area."),
            new("bodies", new MapKind(new TextKind(), emittedTacticsBody), false, "Feature names to the tactics body placed at every feature of that kind on the canvas."),
            new("nav_points", new MapKind(new TextKind(), new TextKind()), false, "Named navigation point set IDs to generator feature kinds (e.g. { \"cover\": \"cover_spot\" }), emitting world-space [x, y, z] points into tactics.nav_points for crowd nearest-point routing."),
        ]);
        ObjectKind areaObject = (ObjectKind)((ListKind)Area.Fields.Single(field => field.Name == "objects").Kind).Item;
        ObjectKind emittedObject = new(areaObject.Fields
            .Where(field => field.Name != "at")
            .Select(field => field.Name == "id" ? field with { Required = false } : field)
            .ToList());
        ObjectKind areaInteractable = (ObjectKind)WorldInteractionDomain.AreaInteractablesFieldKind.Item;
        ObjectKind emittedInteractable = new(
        [
            .. areaInteractable.Fields
                .Where(field => field.Name is not "pos")
                .Select(field => field.Name == "id" ? field with { Required = false } : field),
            new("z_offset", new NumberKind(), false, "Optional vertical elevation offset in world units above the cell's floor when mount is \"floor\" (default 0.0, snapping grounded props/pickups flush to floor_z)."),
            new("sprite_height", new NumberKind(), false, "Optional alias for visual billboard height in world units when height is omitted."),
            new("mount", new EnumKind(["floor", "wall"]), false, "Placement mode: \"floor\" (default, cell center at floor_z + z_offset) or \"wall\" (snaps flush to an adjacent solid voxel wall face at floor_z + mount_height and records wall_mount)."),
            new("mount_height", new NumberKind(), false, "With mount: \"wall\": vertical elevation above the cell's floor in world units (default 0.65)."),
            new("mount_offset", new NumberKind(), false, "With mount: \"wall\": inset off the wall face into the room in cells (default 0.06)."),
            new("wall_face", new EnumKind(["auto", "north", "south", "east", "west"]), false, "With mount: \"wall\": wall side of the cell to snap to (default \"auto\", picking the first adjacent solid wall)."),
        ]);
        ObjectKind emittedLight = new(
        [
            new("id", new TextKind(), false, "Optional base ID for emitted stationary lights (auto-numbered when more than one is placed)."),
            new("color", new TextKind(), false, "Light hex color (#rgb or #rrggbb; default #ffddaa)."),
            new("intensity", new NumberKind(), false, "Light intensity (> 0; default 2.0)."),
            new("range", new NumberKind(), false, "Light range in world units (> 0; default 10.0)."),
            new("height", new NumberKind(), false, "Height in world units above the cell's floor (default 0.75)."),
            new("starts_on", new BooleanKind(), false, "Whether this light starts enabled (default true)."),
            new("when", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), false, "Optional boolean expression gating when this light is active."),
            new("mode", new EnumKind(["steady", "flicker", "pulse", "strobe"]), false, "Optional client-side animation mode: \"steady\" (default), \"flicker\" (torch/faulty lamp), \"pulse\" (slow sine breathing), or \"strobe\" (periodic blink)."),
            new("speed", new NumberKind(), false, "Optional animation speed multiplier (> 0; default 1.0)."),
            new("min_intensity", new NumberKind(), false, "Optional minimum intensity fraction during animation (0..1; default 0.35)."),
            .. LightBeam.Fields(),
            new("mount", new EnumKind(["floor", "wall", "ceiling"]), false, "Placement mode: \"floor\" (default, cell center at floor_z + height), \"wall\" (snaps flush to an adjacent solid voxel wall face and records wall_mount) or \"ceiling\" (cell center, hanging drop under the cell's own ceiling; for renderer \"voxels\" or \"edge_walls\")."),
            new("drop", new NumberKind(), false, "With mount: \"ceiling\": how far under the ceiling the light hangs, in world units (default 0.1)."),
            new("mount_height", new NumberKind(), false, "With mount: \"wall\": vertical elevation above the cell's floor in world units (defaults to height, else 0.75)."),
            new("mount_offset", new NumberKind(), false, "With mount: \"wall\": inset off the wall face into the room in cells (default 0.06)."),
            new("wall_face", new EnumKind(["auto", "north", "south", "east", "west"]), false, "With mount: \"wall\": wall side of the cell to snap to (default \"auto\", picking the first adjacent solid wall)."),
        ]);
        ObjectKind emittedVoxels = new(
        [
            new("floor_channel", new TextKind(), false, "Optional numeric canvas channel whose values map to voxel floor heights."),
            new("ceiling_channel", new TextKind(), false, "Optional numeric canvas channel whose values map to voxel ceiling heights."),
            new("floor_scale", new NumberKind(), false, "Multiplier turning floor_channel values into voxel units (default 1)."),
            new("ceiling_scale", new NumberKind(), false, "Multiplier turning ceiling_channel values into voxel units (default 1)."),
            new("floor_offset", new IntegerKind(), false, "Base voxel offset added to floor_channel * floor_scale (default 0)."),
            new("ceiling_offset", new IntegerKind(), false, "Base voxel offset added to ceiling_channel * ceiling_scale (defaults to area.voxels.ceiling or resolution)."),
            new("terrain_profiles", new MapKind(new TextKind(), new TextKind()), false, "Terrain names to single-character profile keys declared in emit.area.voxels.profiles (or \".\")."),
            new("feature_props", new MapKind(new TextKind(), new TextKind()), false, "Feature names to the emit.area.voxels.prop_shapes entry that stands at every feature of that kind."),
            new("feature_mounts", new MapKind(new TextKind(), new EnumKind(["floor", "wall", "ceiling"])), false, "How the props of feature_props stand: \"floor\" (the default) in the middle of the cell, turned across its first open side; \"wall\" turned so that the prop's north side is at a wall beside the cell, before rock if there is one (without a wall, as on the floor); \"ceiling\" hanging from the cell's ceiling."),
            new("feature_pieces", new MapKind(new TextKind(), new ObjectKind(
            [
                new("piece", new TextKind(), true, "The piece of emit.area.voxels.kit."),
                new("height", new IntegerKind(), false, "Its lowest row, in the kit's voxels above the floor. Defaults to 0."),
            ])), false, "Feature names to the piece of the area's voxel kit that goes on a wall beside every feature of that kind, before rock if there is one. Each is an entry of area.voxels.pieces, its id the feature's name, numbered when there are more. A feature without a wall beside it gets none."),
            new("feature_breaks", new MapKind(new TextKind(), new ReferenceKind("event")), false, "Feature names to the event that runs when their prop or piece breaks (its on_break)."),
            new("feature_profiles", new MapKind(new TextKind(), new TextKind()), false, "Feature kinds to single-character profile keys declared in emit.area.voxels.profiles (or \".\")."),
            new("solid_profile", new TextKind(), false, "Optional single-character profile key for solid terrains (default: auto-synthesized { \"shape\": \"solid\" } profile)."),
            new("tag_themes", new MapKind(new TextKind(), new TextKind()), false, "Optional room tag names (matching canvas channel tag_<name> > 0, as written by fragment.tags) mapped to kit theme names in emit.area.voxels.kit/kits."),
            new("auto_tag_themes", new BooleanKind(), false, "If true, automatically matches every theme declared on emit.area.voxels.kit/kits against canvas channels tag_<theme_id> > 0 (and tag_<tag> > 0 for each theme's tags)."),
            new("terrain_themes", new MapKind(new TextKind(), new TextKind()), false, "Optional terrain names mapped to kit theme names in emit.area.voxels.kit/kits."),
            new("terrain_roles", new MapKind(new TextKind(), new TextKind()), false, "Optional terrain names mapped to theme role names (such as \"hall\", \"atrium\", \"passage\", \"duct\", \"pillar\")."),
            new("feature_roles", new MapKind(new TextKind(), new TextKind()), false, "Optional feature kinds mapped to theme role names."),
        ]);

        return new DefinitionType(
            "generator",
            "A procedural generator: an ordered stack of layers over a canvas of terrain, regions, numeric channels and features, emitted as an ordinary area. Layers are steps from a fixed vocabulary (`tales schema gen-steps`) with rules as expressions reading gen and cell. Draws are keyed by seed, instance, attempt and layer id, so a seed always gives the same area. Lives in campaign or extension modules; run it with `tales gen`.",
            [
                new("name", new TextKind(), false, "Display name; also the emitted area's name unless emit.area gives one."),
                new("size", new ListKind(new IntegerKind(), 2), true, "[width, height] of the canvas in cells."),
                new("terrain", new MapKind(new TextKind(), new ObjectKind(
                [
                    new("glyph", new TextKind(), true, "One character standing for this terrain in fragments, `tales gen run` output and, unless emit.tiles says otherwise, the overhead tilemap."),
                    new("solid", new BooleanKind(), false, "Whether the terrain is solid (rock, wall) rather than passable floor (default false)."),
                ])), true, $"The terrains, by name ({DefinitionIds.FormatDescription}). The canvas starts as the first one."),
                new("params", new MapKind(new TextKind(), new NumberKind()), false, "Named numbers with their defaults, read as gen.param.<name>; a bake or instance may give others, such as { \"depth\": 1 }."),
                new("layers", new ListKind(GenerationTypes.LayerKind), true, "The layers, run in order. Each is { \"id\", \"step\", ...that step's fields }."),
                new("require", new ListKind(new ObjectKind(
                [
                    new("connected", new ListKind(new TextKind()), false, "Feature names that must all be reachable from each other over passable cells, such as [\"entry\", \"exit\"]."),
                    new("avoid_locked_doors", new BooleanKind(), false, "With connected: whether locked door edges (doors declaring locked/key/pick/force/event unless locked is false) block reachability (default false)."),
                    new("through_locked_door", new BooleanKind(), false, "With connected: requires all named features to be reachable normally AND at least one locked door to separate the first feature from the rest."),
                    new("through_doors", new BooleanKind(), false, "With connected: whether door edges may be crossed at all (default true; set false to require a path without crossing any door)."),
                    new("separated_by_locked_door", new ListKind(new TextKind()), false, "Feature names (2 or more, such as [\"entry\", \"exit\"]) that must be reachable from the first normally, while every path from the first to the others must cross at least one locked door."),
                    new("key_group", new TextKind(), false, "Feature name forming a required key group; verifies at least \"count\" placements are reachable from \"from\" without crossing any locked door (and optionally spread across \"spread_regions\" distinct regions, while \"to\" sits behind a lock)."),
                    new("count", new IntegerKind(), false, "With key_group: minimum number of pre-lock reachable placements required (default 1)."),
                    new("from", new TextKind(), false, "With key_group: origin feature kind (default \"entry\")."),
                    new("to", new TextKind(), false, "With key_group: optional target feature kind (such as \"exit\") checked for reachability behind a locked door."),
                    new("behind_lock", new BooleanKind(), false, "With key_group and to: whether \"to\" must sit behind at least one locked door from \"from\" (default true)."),
                    new("spread_regions", new IntegerKind(), false, "With key_group: minimum number of distinct regions/rooms the pre-lock reachable key placements must span."),
                    new("holds", new ExpressionKind(ExprType.Boolean, Roots.Gen), false, "A condition on the finished canvas, such as \"gen.count.room >= 4\" or \"gen.locked_doors >= 1\"."),
                    new("message", new TextKind(), false, "What failing this check means, shown when attempts run out."),
                ])), false, "Checks on the finished canvas; a failed one starts the next attempt. Each gives connected, separated_by_locked_door, key_group, or holds."),
                new("attempts", new IntegerKind(), false, "How many attempts a seed gets before generation fails (default 1). Each attempt draws afresh, and the same seed always succeeds on the same attempt."),
                new("emit", new ObjectKind(
                [
                    new("view", new EnumKind(["first_person", "overhead"]), true, "\"first_person\" writes an edge-wall map: walls between solid and passable cells and between regions, with doors and openings where layers left them. \"overhead\" writes a tilemap of tileset glyphs."),
                    new("id", new TextKind(), false, "ID of the emitted area (default: the generator's ID)."),
                    new("area", emittedArea, false, "Other fields of the emitted area, as an area takes them: name, wall_set, lighting, wandering and so on."),
                    new("tileset", new ReferenceKind("tileset"), false, "Overhead: the tileset the tilemap uses."),
                    new("tiles", new MapKind(new TextKind(), new TextKind()), false, "Overhead: each terrain to the tileset glyph drawn for it; without an entry, the terrain's own glyph."),
                    new("ground", new TextKind(), false, "Overhead: a tileset glyph for a ground layer under every cell (such as grass); terrain glyphs then go on an overlay layer above it, left empty where they are the ground glyph. Without it, the tilemap has one layer of terrain glyphs."),
                    new("door", new TextKind(), false, "Overhead: the tileset glyph drawn where a layer left a door."),
                    new("zoom", new NumberKind(), false, "Overhead: the tilemap's zoom."),
                    new("entries", new MapKind(new TextKind(), new TextKind()), false, "Area entry names to the feature each stands on, such as { \"stairs_down\": \"entry\" }; it faces its first open side."),
                    new("cells", new MapKind(new TextKind(), EmittedCell), false, "Feature names to the area cell fields every cell holding one gets, such as { \"altar\": { \"event\": \"altar\" } }."),
                    new("objects", new MapKind(new TextKind(), emittedObject), false, "Feature names to the area.objects entry emitted at every feature of that kind (IDs auto-numbered deterministically when more than one is placed)."),
                    new(Modules.AreaCharacters.FieldName, new MapKind(new TextKind(), new JsonObjectKind()), false, "Feature names to the area.characters entry emitted at every feature of that kind, standing on it (IDs auto-numbered deterministically when more than one is placed)."),
                    new("mesh_kit_cells", new MapKind(new TextKind(), emittedMeshKitCell), false, "With emit.area.mesh_kit: feature names to area.mesh_kit.cells overrides ({ floor?, ceiling?, overlay?, yaw?, elevation? }), merged cleanly with any explicit area.mesh_kit.cells."),
                    new("voxels", emittedVoxels, false, "With emit.area.renderer = \"voxels\": maps terrain, features, and numeric floor/ceiling channels into area.voxels.profiles and area.voxels.cells."),
                    new("interactables", new MapKind(new TextKind(), emittedInteractable), false, "Feature names to area.interactables entries emitted at each feature's 3D world position (ground-snapped at [x + 0.5, y + 0.5, floor_z + z_offset] by default, or wall-snapped with mount: \"wall\")."),
                    new("lights", new MapKind(new TextKind(), emittedLight), false, "Feature names to area.lights entries emitted at each feature's 3D world position ([x + 0.5, y + 0.5, floor_z + height], or snapped to a wall or the ceiling with mount), such as { \"lamp\": { \"kind\": \"spot\", \"mount\": \"ceiling\", \"angle\": 150, \"intensity\": 10, \"range\": 7, \"shadows\": true } }."),
                    new(Domains.Flows.FlowsDomain.FieldName, Domains.Flows.FlowsDomain.EmittedKind, false, "With emit.area.renderer = \"voxels\": what smokes, runs with water or stands full of it at every feature of a kind, added to emit.area.flows."),
                    new("doors", EmittedDoor, false, "Default area door fields applied to every door edge the generator marks (such as locked, key, open_when, pick, force or event); edge-level door_fields override these."),
                    new("tactics", emittedTactics, false, "Emits a companion tactics definition for the generated area, placing its party body and tactical bodies at named features."),
                ]), true, "How the finished canvas becomes an area."),
            ],
            """
            {
              "type": "generator",
              "id": "crypt_level",
              "size": [24, 18],
              "terrain": { "rock": { "glyph": "#", "solid": true }, "floor": { "glyph": "." } },
              "params": { "depth": 1 },
              "attempts": 10,
              "layers": [
                { "id": "rooms", "step": "rooms", "count": "1d3 + 4", "width": [3, 6], "height": [3, 5], "terrain": "floor", "feature": "room" },
                { "id": "halls", "step": "connect", "terrain": "floor", "loops": 0.15, "doors": 1 },
                { "id": "entry", "step": "place", "feature": "entry" },
                { "id": "exit", "step": "place", "feature": "exit", "pick": "best", "weight": "cell.distance.entry" }
              ],
              "require": [{ "connected": ["entry", "exit"] }, { "holds": "gen.count.room >= 4", "message": "too few rooms" }],
              "emit": {
                "view": "first_person",
                "area": { "name": "Crypt level", "wall_set": "placeholder-art:stone_wall" },
                "entries": { "stairs_down": "entry" },
                "cells": { "exit": { "event": "descend" } }
              }
            }
            """);
    }
}
