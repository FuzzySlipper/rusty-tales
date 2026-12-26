using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Generation;

namespace RustyTales.Core.Definitions;

/// <summary>
/// The fixed vocabulary of generator layers (steps) and noise kinds. A
/// generator chooses and combines them; modules can't define new ones. Adding
/// one is a shape here and its implementation in <c>RustyTales.Core.Generation</c>.
/// </summary>
public static class GenerationTypes
{
    /// <summary>Roots for a layer's whole-canvas fields, such as a room count.</summary>
    public const Roots LayerRoots = Roots.Gen;

    /// <summary>Roots for a layer's per-cell fields, such as where it applies.</summary>
    public const Roots CellRoots = Roots.Gen | Roots.Cell;

    private static readonly ExpressionKind LayerNumber = new(ExprType.Number, LayerRoots);
    private static readonly ExpressionKind CellBoolean = new(ExprType.Boolean, CellRoots);
    private static readonly ExpressionKind CellNumber = new(ExprType.Number, CellRoots);

    /// <summary>Fields every layer has besides its step's own.</summary>
    public static IReadOnlyList<Field> LayerFields { get; } =
    [
        new("id", new TextKind(), true, $"Layer ID ({DefinitionIds.FormatDescription}), unique in the generator. It names the layer's random scope, so editing, adding or removing other layers leaves this layer's draws alone."),
        new("when", new ExpressionKind(ExprType.Boolean, LayerRoots), false, "Run the layer only while this holds, for example \"gen.param.depth >= 3\"; otherwise it is skipped."),
        new("note", new TextKind(), false, "What the layer is for, for people and agents reading the generator."),
    ];

    /// <summary>A generator layer: <c>{ "id", "step", ...the step's fields }</c>.</summary>
    /// <summary>
    /// A layer: its <c>step</c> is one of the domain registry's generator
    /// steps, which module reading looks up (the built-in ten are
    /// <see cref="BuiltInSteps"/>); the kind itself lists none.
    /// </summary>
    public static TaggedKind LayerKind { get; } = new("step", "a generator layer", () => [], "gen-steps", LayerFields);

    /// <summary>A noise: <c>{ "kind", ...the kind's fields }</c>, possibly wrapping other noises.</summary>
    public static TaggedKind NoiseKind { get; } = new("kind", "a noise", () => Noises!, "noise");

    private static readonly Field Where = new("where", CellBoolean, false, "The cells the layer works on; without it, every cell. Reads cell and gen.");

    private static readonly Field FeatureFields = new("fields", DefinitionTypes.EmittedCell, false, "Optional area cell fields carried on every feature this layer places (merged over emit.cells for that feature kind).");

    private static readonly Field Scale = new("scale", new NumberKind(), false, "Cells per noise feature: larger is smoother and broader (default 8; more than 0).");

    public static DefinitionType Fill { get; } = new(
        "fill",
        "Sets the terrain of every cell where \"where\" holds. Filling a cell with a solid terrain clears its region.",
        [
            new("terrain", new TextKind(), true, "The terrain to set, one the generator declares."),
            Where,
        ],
        """{ "id": "flood", "step": "fill", "terrain": "water", "where": "cell.is.floor and cell.value.wet > 0.7" }""");

    public static DefinitionType Noise { get; } = new(
        "noise",
        "Writes a numeric channel (0 to 1) from a noise, for later rules to read as cell.value.<channel>.",
        [
            new("channel", new TextKind(), true, $"The channel to write ({DefinitionIds.FormatDescription})."),
            new("noise", NoiseKind, true, "The noise to sample: a basis such as gradient, or a combinator such as fbm wrapping one."),
            Where,
        ],
        """{ "id": "moisture", "step": "noise", "channel": "wet", "noise": { "kind": "fbm", "octaves": 3, "base": { "kind": "gradient", "scale": 6 } } }""");

    public static DefinitionType Cellular { get; } = new(
        "cellular",
        "A cave-style cellular automaton: each cell starts solid or open at random, then passes smooth it, so solid cells clump into rock and open cells into caverns.",
        [
            new("solid", new TextKind(), true, "Terrain for walls (a solid terrain)."),
            new("open", new TextKind(), true, "Terrain for floors (a passable terrain)."),
            new("fill", LayerNumber, false, "Chance (0 to 1) that a cell starts solid (default 0.45)."),
            new("passes", new IntegerKind(), false, "Smoothing passes (default 4)."),
            new("birth", new IntegerKind(), false, "An open cell turns solid when at least this many of its 8 neighbours are solid (default 5)."),
            new("survive", new IntegerKind(), false, "A solid cell stays solid when at least this many of its 8 neighbours are solid (default 4)."),
            new("border", new BooleanKind(), false, "Whether cells beyond the canvas count as solid (default true), which closes caves at the edge."),
            Where,
        ],
        """{ "id": "caves", "step": "cellular", "solid": "rock", "open": "floor", "fill": 0.45, "passes": 4 }""");

    public static DefinitionType Regions { get; } = new(
        "regions",
        "Labels each connected group of passable cells as its own region, optionally filling in small or all-but-the-largest groups.",
        [
            new("terrain", new ListKind(new TextKind()), false, "Terrains that group together; without it, every passable terrain."),
            new("keep", new EnumKind(["all", "largest"]), false, "\"largest\" keeps only the biggest group and fills the rest (default \"all\")."),
            new("min_size", new IntegerKind(), false, "Groups smaller than this many cells are filled."),
            new("fill", new TextKind(), false, "Terrain for filled groups; needed with keep \"largest\" or min_size."),
            new("feature", new TextKind(), false, "A feature placed at the centre cell of each group kept, such as \"cave\"."),
            FeatureFields,
            Where,
        ],
        """{ "id": "tidy", "step": "regions", "keep": "largest", "fill": "rock", "feature": "cave" }""");

    public static DefinitionType Rooms { get; } = new(
        "rooms",
        "Places rectangular rooms that don't overlap, each its own region. Rooms that find no room are left out, so count is a most.",
        [
            new("count", LayerNumber, true, "How many rooms to place, for example \"1d4 + 4\"."),
            new("width", new ListKind(new IntegerKind(), 2), true, "[least, most] room width in cells."),
            new("height", new ListKind(new IntegerKind(), 2), true, "[least, most] room height in cells."),
            new("terrain", new TextKind(), true, "Floor terrain for the rooms (a passable terrain)."),
            new("spacing", new IntegerKind(), false, "Cells left between rooms and from the canvas edge (default 1)."),
            new("tries", new IntegerKind(), false, "Placement tries for each room before it is left out (default 30)."),
            new("feature", new TextKind(), false, "A feature placed at each room's centre, such as \"room\"; gen.count.room then counts them."),
            FeatureFields,
            new("where", CellBoolean, false, "Every cell of a room must satisfy this; without it, rooms go only where the canvas is solid."),
        ],
        """{ "id": "rooms", "step": "rooms", "count": "1d4 + 4", "width": [3, 6], "height": [3, 5], "terrain": "floor", "feature": "room" }""");

    public static DefinitionType Connect { get; } = new(
        "connect",
        "Joins the canvas's regions with corridors: a minimum spanning tree over their centres, plus extra links for loops. Corridors prefer existing passages, and where one enters a region it leaves a door or an opening.",
        [
            new("terrain", new TextKind(), true, "Floor terrain for corridors (a passable terrain)."),
            new("loops", LayerNumber, false, "Chance (0 to 1) that each link beyond the tree is also dug (default 0)."),
            new("doors", LayerNumber, false, "Chance (0 to 1) that a corridor's way into a region is a door rather than an opening (default 0)."),
            new("door_fields", DefinitionTypes.EmittedDoor, false, "Optional area door fields carried on every spanning-tree door edge this layer marks (such as locked, key, pick, force or event)."),
            new("loop_doors", LayerNumber, false, "Optional chance (0 to 1) that a loop corridor's threshold is marked with loop_edge instead of an opening (defaults to doors)."),
            new("loop_edge", new EnumKind(["open", "door", "secret"]), false, "Optional edge kind placed at loop corridor thresholds when loop_doors hits: \"door\" (default), \"open\", or \"secret\" (SS/S)."),
            new("loop_door_fields", DefinitionTypes.EmittedDoor, false, "Optional area door fields for loop door edges when loop_edge is \"door\" (overrides door_fields for loops; setting loop_doors or loop_edge without loop_door_fields leaves loop doors unlocked)."),
            new("min_corridor_length", new IntegerKind(), false, "Optional minimum corridor length (in cells) between two doors along a dug connection; shorter spans place at most one door and leave the other threshold open (default 0)."),
            new("no_double_doors", new BooleanKind(), false, "If true, prevents back-to-back double-door vestibules by enforcing at least max(3, min_corridor_length) cells between doors along a corridor and never placing two doors touching the same cell (default false)."),
            new("width", new CorridorWidthKind(LayerRoots), false, "Corridor width in cells: whole number 1..5 (default 1), [min, max] range drawn per link, or numeric gen expression."),
            new("loop_width", new CorridorWidthKind(LayerRoots), false, "Optional corridor width for loop links (defaults to width; lets main avenues stay 2-3 cells wide while loops stay 1-cell vents)."),
            new("wide_doors", new EnumKind(["door", "open"]), false, "How unlocked doorways behave when a corridor link is wider than 1 cell: \"door\" (default: span door edges across the full opening) or \"open\" (leave wide unlocked openings as open archways; locked doors always span the full opening)."),
            new("dig", LayerNumber, false, "Cost of digging through a solid cell, against 1 for walking a passable one (default 4); higher reuses passages more."),
        ],
        """{ "id": "halls", "step": "connect", "terrain": "floor", "width": [2, 3], "loop_width": 1, "loops": 0.2, "doors": 1 }""");

    public static DefinitionType Shortcut { get; } = new(
        "shortcut",
        "Carves one or more short return or flanking passages from a \"from\" feature's region to a \"to\" feature's region and seals the \"to\"-side threshold with a directional one-way door (passable from -> to, solid in reverse), a secret door (SS/S), or a standard door.",
        [
            new("from", new TextKind(), true, $"Origin feature kind ({DefinitionIds.FormatDescription}), such as \"exit\" or \"stairs_down\": one-way shortcuts are passable leaving this side."),
            new("to", new TextKind(), true, $"Destination feature kind ({DefinitionIds.FormatDescription}), such as \"entry\": one-way shortcuts are solid from this side."),
            new("terrain", new TextKind(), true, "Floor terrain used for any solid cells carved along the shortcut (a passable terrain)."),
            new("edge", new EnumKind(["one_way", "secret", "door"]), false, "Edge placed at the \"to\"-side threshold: \"one_way\" (default: ^^/vv/>/< passable from -> to), \"secret\" (SS/S), or \"door\" (DD/D)."),
            new("count", LayerNumber, false, "Maximum number of shortcuts to carve (default 1)."),
            new("width", new CorridorWidthKind(LayerRoots), false, "Shortcut passage width in cells: whole number 1..5 (default 1), [min, max] range drawn per shortcut, or numeric gen expression."),
            new("wide_doors", new EnumKind(["door", "open"]), false, "How unlocked door thresholds behave when a shortcut is wider than 1 cell: \"door\" (default: span threshold edges across the full opening) or \"open\" (leave wide unlocked doors open; one-way, secret, and locked doors always span the full opening)."),
            new("max_dig", new IntegerKind(), false, "Optional maximum number of solid cells a shortcut may carve; candidates requiring more are skipped."),
            new("dig", LayerNumber, false, "Cost of digging a solid cell when routing the shortcut (default 2)."),
            new("door_fields", DefinitionTypes.EmittedDoor, false, "Optional area door fields when edge is \"door\"."),
        ],
        """{ "id": "return_latch", "step": "shortcut", "from": "exit", "to": "entry", "terrain": "floor", "edge": "one_way" }""");

    public static DefinitionType Stamp { get; } = new(
        "stamp",
        "Places authored fragments where they fit: each placement picks a fragment by weight, then a position where every cell it writes satisfies \"where\".",
        [
            new("fragments", new ListKind(new ObjectKind(
            [
                new("fragment", new ReferenceKind("fragment"), true, "The fragment."),
                new("weight", LayerNumber, false, "Relative chance of picking it (default 1)."),
            ])), true, "The fragments to choose from."),
            new("count", LayerNumber, false, "How many to place (default 1); placements with nowhere to go are left out."),
            new("at", new ListKind(new IntegerKind(), 2), false, "[x, y] of the fragment's top-left cell, instead of searching."),
            new("rotate", new BooleanKind(), false, "Whether a placement may turn the fragment by quarter turns (default false)."),
            new("region", new BooleanKind(), false, "Whether the fragment's passable cells become a new region (default true), so connect joins it up."),
            Where,
        ],
        """{ "id": "shrine", "step": "stamp", "fragments": [{ "fragment": "altar_room" }], "where": "cell.is.rock and cell.border >= 1" }""");

    public static DefinitionType Scatter { get; } = new(
        "scatter",
        "Gives every cell where \"where\" holds its own chance of a terrain or a feature, decided cell by cell, so changing one area of the canvas leaves the others alone.",
        [
            new("chance", CellNumber, true, "Chance (0 to 1) for each cell; it may read the cell, for example \"cell.value.wet * 0.3\"."),
            new("terrain", new TextKind(), false, "Terrain to set where the chance hits."),
            new("feature", new TextKind(), false, "Feature to place where the chance hits."),
            FeatureFields,
            Where,
        ],
        """{ "id": "flowers", "step": "scatter", "chance": 0.08, "terrain": "flowers", "where": "cell.is.grass" }""");

    public static DefinitionType Place { get; } = new(
        "place",
        "Places a number of features at cells chosen by weight, or at the best-weighted cells. It never places on a solid cell or one already holding a feature.",
        [
            new("feature", new TextKind(), true, $"The feature ({DefinitionIds.FormatDescription}), such as \"entry\" or \"exit\"."),
            new("count", LayerNumber, false, "How many to place (default 1)."),
            new("weight", CellNumber, false, "How likely each candidate cell is, for example \"cell.distance.entry\" or \"cell.sightline\" (default 1); cells weighing 0 or less are never picked."),
            new("pick", new EnumKind(["weighted", "best"]), false, "\"weighted\" draws by weight (the default); \"best\" takes the heaviest cell, breaking ties at random."),
            new("spacing", new IntegerKind(), false, "Least distance in cells from any other feature of this kind."),
            new("terrain", new TextKind(), false, "Terrain to set where a feature is placed."),
            FeatureFields,
            new("where", CellBoolean, false, "Narrows the candidates, passable cells holding no feature (for example \"cell.los.entry == 0\"); without it, every one of them."),
        ],
        """{ "id": "exit", "step": "place", "feature": "exit", "pick": "best", "weight": "cell.distance.entry" }""");

    public static DefinitionType Wfc { get; } = new(
        "wfc",
        "Wave function collapse (the simple tiled model): fills the cells where \"where\" holds with tiles, which are terrains, so that every two cells side by side are a pair the rules allow. The cell with the fewest tiles left is decided first (ties drawn at random), its tile drawn by weight, and the choice narrows the cells around it. Cells it doesn't fill, locked ones included, keep their terrain, and those holding one of its tiles narrow their neighbours too. When the rules leave a cell no tile it starts again with fresh draws; when every try fails, so does the attempt.",
        [
            new("example", new ListKind(new TextKind()), false, "Rows of terrain glyphs to learn from: every two glyphs side by side, or one above the other, are a pair the layer may place the same way round. A space is no tile and teaches nothing. Rows are as wide as each other."),
            new("neighbours", new MapKind(new TextKind(), new ListKind(new TextKind())), false, "Terrains that may sit next to each other either way round and in any direction, such as { \"water\": [\"water\", \"reeds\"] }; a terrain next to itself is listed too. Adds to what example teaches."),
            new("weights", new MapKind(new TextKind(), CellNumber), false, "How likely each tile is when a cell is decided, read per cell before the layer starts, such as { \"water\": \"if cell.value.wet > 0.6 then 8 else 0\" }. Without an entry, a tile weighs the number of times example shows it (1 if it doesn't). A tile weighing 0 or less is never placed on that cell."),
            new("tries", new IntegerKind(), false, "Fresh starts after a contradiction before the attempt fails (default 10)."),
            Where,
        ],
        """{ "id": "shore", "step": "wfc", "example": ["~~ff gg", "~ffggTT", "ffgggTT"], "weights": { "water": "if cell.value.wet > 0.6 then 6 else 0" } }""");

    public static DefinitionType Populate { get; } = new(
        "populate",
        "Places features from a weighted typed pool onto passable unoccupied cells under cost/difficulty budgets, required minimums, per-region caps, distinct-type caps, adjacency rules, and multi-cell footprints. Pair with emit.objects, emit.actors, emit.cells, or emit.tactics.bodies.",
        [
            new("pool", new ListKind(new ObjectKind(
            [
                new("feature", new TextKind(), true, $"Feature kind placed on the canvas ({DefinitionIds.FormatDescription})."),
                new("weight", LayerNumber, false, "Relative selection weight (reads gen.param.*, default 1; <= 0 disables entry)."),
                new("cost", LayerNumber, false, "Budget cost spent per placement (default 0)."),
                new("min", LayerNumber, false, "Guaranteed minimum placements before weighted fills (default 0)."),
                new("max", LayerNumber, false, "Maximum placements of this feature in this layer."),
                new("max_per_region", new IntegerKind(), false, "Maximum placements of this feature in any single region/room."),
                new("spacing", new IntegerKind(), false, "Minimum Chebyshev distance in cells from any other feature of the same kind."),
                new("avoid_adjacent", new BooleanKind(), false, "If true, avoids placing orthogonally adjacent to another feature of the same kind (default false)."),
                new("footprint", new ListKind(new IntegerKind(), 2), false, "Optional [width, height] footprint in cells (default [1, 1]); all cells must be passable, unoccupied, and satisfy where."),
                new("where", CellBoolean, false, "Per-entry cell filter (reads cell and gen, for example \"cell.reachable.entry == 1 and cell.distance.entry >= 2\")."),
                new("cell_weight", CellNumber, false, "Optional per-cell placement weight (default 1); cells <= 0 are skipped."),
                FeatureFields,
            ])), true, "Weighted pool entries to place."),
            new("budget", LayerNumber, false, "Optional total cost budget for this layer (for example \"10 + gen.param.year * 2\")."),
            new("min_budget", LayerNumber, false, "Optional minimum cost that must be spent; failing to meet it fails the attempt so attempts retry."),
            new("count", LayerNumber, false, "Optional maximum total placements in this layer."),
            new("max_per_region", new IntegerKind(), false, "Optional maximum total placements from this layer in any single region/room."),
            new("max_types", new IntegerKind(), false, "Optional maximum number of distinct pool feature kinds placed across the canvas."),
            new("max_types_per_region", new IntegerKind(), false, "Optional maximum number of distinct pool feature kinds placed within any single region/room."),
            new("avoid_adjacent", new BooleanKind(), false, "If true, no two placements from this layer may be orthogonally adjacent (default false)."),
            new("strict", new BooleanKind(), false, "If true (default), failing to place any pool entry's min count within budget/space fails the attempt so attempts retry."),
            Where,
        ],
        """{ "id": "pieces", "step": "populate", "budget": "10 + gen.param.year * 2", "max_types_per_region": 3, "pool": [{ "feature": "crystal", "min": "3", "cost": "1", "where": "cell.reachable.entry == 1" }, { "feature": "boulder", "weight": "2", "cost": "2" }] }""");

    public static DefinitionType RoomGrid { get; } = new(
        "room_grid",
        "Carves a connected cols × rows grid of equal-sized rooms separated by 1-cell walls and linked by doorway thresholds (spanning tree plus optional loops and locked branch doors), assigning each room its own region and placing room, start, and exit features.",
        [
            new("cols", LayerNumber, true, "Number of room columns (>= 1)."),
            new("rows", LayerNumber, true, "Number of room rows (>= 1)."),
            new("room_width", new IntegerKind(), true, "Interior width of each room in cells (>= 2)."),
            new("room_height", new IntegerKind(), true, "Interior height of each room in cells (>= 2)."),
            new("terrain", new TextKind(), true, "Passable floor terrain carved inside rooms and doorway passages."),
            new("wall", new TextKind(), false, "Optional solid wall terrain filling the room frame (defaults to terrain 0)."),
            new("count", LayerNumber, false, "Number of connected rooms to carve from the cols × rows grid (defaults to cols * rows)."),
            new("start", new EnumKind(["center", "corner", "random"]), false, "Start room placement in the grid: \"center\" (default), \"corner\", or \"random\"."),
            new("loops", LayerNumber, false, "Chance (0 to 1) of opening extra non-tree doorways between adjacent unlocked rooms (default 0)."),
            new("door_width", new IntegerKind(), false, "Width of doorway openings in cells (default 1)."),
            new("doors", new BooleanKind(), false, "Whether room thresholds are marked as Door edges (default true; false leaves them Open)."),
            new("door_fields", DefinitionTypes.EmittedDoor, false, "Optional default area door fields on unlocked room doorways."),
            new("locked_doors", LayerNumber, false, "Number of farthest branch doorways sealed with locked_door_fields (default 0; never bypassed by loops)."),
            new("locked_door_fields", DefinitionTypes.EmittedDoor, false, "Optional area door fields applied to locked branch doorways (for example { \"locked\": true, \"open_when\": \"has_group('crystal', 3)\" })."),
            new("room_feature", new TextKind(), false, "Feature placed in each carved room (default \"room\")."),
            new("start_feature", new TextKind(), false, "Feature placed in the start room (default \"entry\")."),
            new("exit_feature", new TextKind(), false, "Feature placed in the farthest room from start (default \"exit\")."),
        ],
        """{ "id": "grid", "step": "room_grid", "cols": "2", "rows": "2", "room_width": 5, "room_height": 4, "terrain": "floor", "locked_doors": "1", "locked_door_fields": { "locked": true, "open_when": "has_group('crystal', 3)" } }""");

    public static DefinitionType MarkPath { get; } = new(
        "mark_path",
        "Finds the shortest walkable path between a \"from\" feature and a \"to\" feature and marks every cell along it in a numeric canvas channel (default \"main_path\" = 1) and/or with a feature tag, so later place/scatter steps can filter with cell.value.main_path == 0.",
        [
            new("from", new TextKind(), true, $"Origin feature kind ({DefinitionIds.FormatDescription}), such as \"entry\"."),
            new("to", new TextKind(), true, $"Destination feature kind ({DefinitionIds.FormatDescription}), such as \"exit\"."),
            new("channel", new TextKind(), false, "Numeric canvas channel written on path cells (default \"main_path\"). Queryable as cell.value.<channel>."),
            new("feature", new TextKind(), false, "Optional feature kind also added on each marked path cell."),
            new("value", LayerNumber, false, "Numeric value written into channel on marked path cells (default 1)."),
            new("radius", new IntegerKind(), false, "Optional Manhattan dilation radius in passable cells around the path to also mark (default 0)."),
            new("through_doors", new BooleanKind(), false, "Whether pathfinding may cross door/secret edges (default true)."),
            new("avoid_locked_doors", new BooleanKind(), false, "Whether pathfinding avoids locked door edges (default false)."),
        ],
        """{ "id": "critical_path", "step": "mark_path", "from": "entry", "to": "exit", "channel": "main_path" }""");

    public static DefinitionType AssembleBlocks { get; } = new(
        "assemble_blocks",
        "Assembles modular authored fragments by snapping compatible perimeter ports (mode \"snap\", for variable-size SnapMap/Warframe room kitbashing) or tiling uniform dungeon blocks on a coarse grid with automatic border/cap sealing (mode \"grid\", for RDB-style dungeon blocks). Writes block_depth, safe_zone, tags, ambient_zone, and block-local channels cleanly across 90-degree rotations.",
        [
            new("mode", new EnumKind(["snap", "grid"]), false, "Assembly mode: \"snap\" (default: grow a port-snapped graph of variable-size rooms from start) or \"grid\" (tile fixed-footprint blocks onto a cols × rows coarse grid with border/cap sealing)."),
            new("fragments", new ListKind(new ObjectKind(
            [
                new("fragment", new ReferenceKind("fragment"), true, "The fragment definition."),
                new("weight", LayerNumber, false, "Relative selection weight (default 1)."),
                new("role", new EnumKind(["start", "interior", "normal", "hazard", "wet", "objective", "quest", "exit", "boss", "border", "cap"]), false, "Optional role override for this generator (defaults to the fragment's own role or \"interior\")."),
                new("min", LayerNumber, false, "Minimum required placements of this fragment (default 0)."),
                new("max", LayerNumber, false, "Optional maximum placements of this fragment."),
                new("min_depth", new IntegerKind(), false, "Minimum graph depth from the start block before this fragment is eligible (default 0)."),
                new("max_depth", new IntegerKind(), false, "Optional maximum graph depth from the start block."),
            ])), true, "Pool of fragments (interior rooms, objectives/exits, caps/borders) used to assemble the level."),
            new("start", new ReferenceKind("fragment"), false, "Optional explicit start fragment (otherwise drawn from pool entries with role \"start\", or the first entry)."),
            new("count", LayerNumber, false, "In mode \"snap\": target number of non-cap blocks to assemble (default 6)."),
            new("cols", LayerNumber, false, "In mode \"grid\": number of interior coarse block columns (default 3)."),
            new("rows", LayerNumber, false, "In mode \"grid\": number of interior coarse block rows (default 3)."),
            new("block_size", new ListKind(new IntegerKind(), 2), false, "In mode \"grid\": [width, height] of each uniform block in cells (defaults to start fragment's dimensions)."),
            new("origin", new ListKind(new IntegerKind(), 2), false, "Optional [x, y] canvas top-left origin for start placement (mode \"snap\") or block grid (mode \"grid\"); defaults to centered."),
            new("margin", new IntegerKind(), false, "Minimum solid canvas border margin in cells (default 1)."),
            new("rotate", new BooleanKind(), false, "Whether blocks may rotate in 90-degree increments to align compatible ports (default true)."),
            new("connect_loops", new BooleanKind(), false, "Whether adjacent placed blocks whose ports align flush are automatically connected as loops (default true)."),
            new("wall", new TextKind(), false, "Solid wall terrain used to seal unclosed ports when no cap/border fragment fits (defaults to terrain 0)."),
            new("floor", new TextKind(), false, "Optional passable floor terrain carved into connected port threshold cells if the fragment's perimeter cell is solid."),
            new("doors", LayerNumber, false, "Chance (0 to 1) that an \"auto\" connected port uses a Door edge rather than Open (default 0.5)."),
            new("door_fields", DefinitionTypes.EmittedDoor, false, "Optional default area door fields on unlocked connected ports."),
            new("locked_doors", LayerNumber, false, "Number of deepest progression branch ports sealed with locked_door_fields across the full port width (default 0)."),
            new("locked_door_fields", DefinitionTypes.EmittedDoor, false, "Optional area door fields for locked progression chokepoint ports."),
            new("block_feature", new TextKind(), false, "Optional feature kind placed at the center passable cell of each non-cap block (e.g. \"room\")."),
            new("mark_safe_start", new BooleanKind(), false, "If true, writes safe_zone = 1 on passable cells of the start block (default false)."),
            new("strict", new BooleanKind(), false, "If true (default), failing to place start or any entry's min count fails the attempt so generator attempts retry."),
        ],
        """{ "id": "bunker", "step": "assemble_blocks", "mode": "snap", "count": "7", "rotate": true, "doors": 0.5, "fragments": [{ "fragment": "entry_bay", "role": "start" }, { "fragment": "hall_block", "weight": 3 }, { "fragment": "reactor_core", "role": "exit", "min": 1, "max": 1, "min_depth": 2 }] }""");

    public static DefinitionType PlaceProps { get; } = new(
        "place_props",
        "Scatters reusable props from one or more tagged prop_set catalogs across passable cells, matching each prop's tags against room tag_<name> channels (and optional layer tags / universal fallback) while respecting anchor (floor, wall, corner, alcove, ceiling), footprint, clearance, spacing, door thresholds, and density budgets.",
        [
            new("prop_sets", new ListKind(new ReferenceKind("prop_set")), true, "Ordered list of prop_set definitions to draw props from (later sets override earlier entries by prop ID)."),
            new("tags", new ListKind(new TextKind()), false, "Optional explicit tags active across this layer (combined with room tag_<name> channels when auto_tags is true, or used alone when auto_tags is false)."),
            new("auto_tags", new BooleanKind(), false, "If true (default), reads active room tags at each cell from canvas channels tag_<name> > 0 (as written by fragment.tags) and emit.voxels.terrain_themes."),
            new("include_universal", new BooleanKind(), false, "Whether props tagged \"universal\" match any room even when the room has specific tags (default true)."),
            new("terrain", new TextKind(), false, "Optional passable terrain restriction (defaults to any passable cell)."),
            new("count", LayerNumber, false, "Optional target total prop count across eligible cells."),
            new("density", LayerNumber, false, "Optional target share of eligible passable cells (0 to 1, default 0.10 when neither count nor density is given)."),
            new("max_per_region", LayerNumber, false, "Optional maximum number of props placed inside any single region/room."),
            new("spacing", new IntegerKind(), false, "Optional layer-wide minimum spacing in cells between placed props (>= 0; combined with each prop's own spacing)."),
            new("avoid_features", new ListKind(new TextKind()), false, "Feature kinds whose cells are excluded (defaults to [\"entry\", \"exit\"])."),
            new("avoid_doors", new BooleanKind(), false, "If true (default), avoids placing non-ceiling props on cells directly touching a Door or Secret edge."),
            new("avoid_channels", new ListKind(new TextKind()), false, "Optional numeric canvas channel names to avoid wherever channel > 0 (for example [\"main_path\"])."),
            Where,
        ],
        """{ "id": "furnish", "step": "place_props", "prop_sets": ["dungeon_props"], "density": 0.08, "max_per_region": 4, "avoid_channels": ["main_path"] }""");

    /// <summary>The built-in steps' shapes, in the order the generation domain registers them.</summary>
    public static IReadOnlyList<DefinitionType> BuiltInSteps { get; } = [Fill, Noise, Cellular, Regions, Rooms, Connect, Shortcut, Stamp, Scatter, Place, Wfc, Populate, RoomGrid, MarkPath, AssembleBlocks, PlaceProps];

    public static DefinitionType ValueNoise { get; } = new(
        "value",
        "Value noise: a random value at each lattice point, smoothly blended between them. Soft and blobby.",
        [Scale],
        """{ "kind": "value", "scale": 8 }""");

    public static DefinitionType GradientNoise { get; } = new(
        "gradient",
        "Gradient (Perlin-style) noise: random slopes at lattice points, blended. Less blocky than value noise.",
        [Scale],
        """{ "kind": "gradient", "scale": 12 }""");

    public static DefinitionType CellularNoise { get; } = new(
        "cellular",
        "Cellular (Worley) noise: one jittered point per lattice cell. \"distance\" gives the distance to the nearest point (cracks, cobbles); \"cell\" gives a value per nearest point (Voronoi patches, such as biomes).",
        [
            Scale,
            new("metric", new EnumKind(["euclidean", "manhattan", "chebyshev"]), false, "How distance is measured (default \"euclidean\")."),
            new("output", new EnumKind(["distance", "cell"]), false, "What it gives (default \"distance\")."),
            new("jitter", new NumberKind(), false, "How far points wander from their lattice cell's centre, 0 to 1 (default 1)."),
        ],
        """{ "kind": "cellular", "scale": 10, "output": "cell" }""");

    public static DefinitionType WhiteNoise { get; } = new(
        "white",
        "White noise: an unrelated random value per block of scale × scale cells (per cell at scale 1).",
        [new("scale", new NumberKind(), false, "Cells per block (default 1).")],
        """{ "kind": "white" }""");

    public static DefinitionType FbmNoise { get; } = new(
        "fbm",
        "Fractal noise: octaves of a base noise added together, each finer (lacunarity) and fainter (gain). Ridged folds each octave into sharp crests; billow into soft puffs.",
        [
            new("base", NoiseKind, true, "The noise each octave samples."),
            new("octaves", new IntegerKind(), false, "How many octaves (default 4)."),
            new("lacunarity", new NumberKind(), false, "How much finer each octave is (default 2)."),
            new("gain", new NumberKind(), false, "How much fainter each octave is (default 0.5)."),
            new("mode", new EnumKind(["standard", "ridged", "billow"]), false, "How octaves combine (default \"standard\")."),
        ],
        """{ "kind": "fbm", "octaves": 4, "gain": 0.5, "base": { "kind": "gradient", "scale": 16 } }""");

    public static DefinitionType WarpNoise { get; } = new(
        "warp",
        "Domain warp: samples a base noise at positions pushed around by another noise, for swirled, organic shapes.",
        [
            new("base", NoiseKind, true, "The noise that is sampled."),
            new("by", NoiseKind, true, "The noise that pushes the sample position."),
            new("amount", new NumberKind(), false, "How far, in cells, positions can be pushed (default 4)."),
        ],
        """{ "kind": "warp", "amount": 6, "base": { "kind": "gradient", "scale": 12 }, "by": { "kind": "value", "scale": 8 } }""");

    public static IReadOnlyList<DefinitionType> Noises { get; } = [ValueNoise, GradientNoise, CellularNoise, WhiteNoise, FbmNoise, WarpNoise];
}
