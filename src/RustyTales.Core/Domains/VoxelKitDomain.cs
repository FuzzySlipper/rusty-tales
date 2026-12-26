using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>
/// Voxel kits: the <c>voxel_kit</c> definitions whose pieces and styles dress a voxel area's walls, floors and
/// ceilings in relief, and the checks that an area can wear the styles it names.
/// </summary>
public sealed class VoxelKitDomain : ITalesDomain
{
    /// <summary>A kit's pieces are drawn at this many voxels to a cell unless it says otherwise.</summary>
    private const int DefaultResolution = 16;

    private static readonly ObjectKind LayerKind = new(
    [
        new("from", new IntegerKind(), true, "Where the layer begins, in the kit's voxels from the face: 0 is the first voxel in the open, -1 the first inside the wall."),
        new("to", new IntegerKind(), true, "Where it ends, above \"from\": { \"from\": 0, \"to\": 2 } stands two voxels out of the wall, { \"from\": -3, \"to\": 0 } lies three deep in it."),
        new("surface", new TextKind(), false, "What it is made of: one of the style's materials, \"main\" for the wall's own surface, or a surface of the kit's set. Without it the layer is cut away."),
    ]);

    /// <summary>What the light of a piece or a prop has besides where it shines from.</summary>
    private static IReadOnlyList<Field> Shining(string aim, string spent) =>
    [
        new("color", new TextKind(), false, "Light colour as #rgb or #rrggbb. Defaults to #ffbb77."),
        new("intensity", new NumberKind(), false, "Light intensity (>= 0; defaults to 1.5)."),
        new("range", new NumberKind(), false, "How far the light reaches, in cells (> 0; defaults to 3.5)."),
        new("when", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), false, "Optional campaign/area guard expression; the light shines only while true."),
        new("mode", new EnumKind(PlaceMeshDomain.LightModes), false, "\"steady\" (the default), \"flicker\", \"pulse\" or \"strobe\"."),
        new("speed", new NumberKind(), false, "How fast the mode runs (> 0; default 1)."),
        new("min_intensity", new NumberKind(), false, "The least share of its intensity it falls to in its mode (0..1; default 0.35)."),
        .. LightBeam.Fields(aim),
        new("spent", new MapKind(new TextKind(), new TextKind()), false, spent),
    ];

    private static readonly ObjectKind LightKind = new(
    [
        new("at", new ListKind(new IntegerKind(), 2), false, "[column, row] of the piece, from 0 at the top left, that it shines from; of those that repeat, their middle. Defaults to the middle of the piece. Once what stands there is shot away, the light is out."),
        new("out", new NumberKind(), false, "How far out of the face it shines from, in the kit's voxels. Defaults to right in front of what stands there."),
        .. Shining(
            "[right, up, out] as seen from the piece's front, [0, 0, 1] (straight out of its face)",
            "What materials of the piece turn into, wherever they still stand, once the light is shot out: { \"tube\": \"soot\" } leaves a broken lamp dark. Those not named stay as they were."),
    ]);

    /// <summary>The light of a prop's shape.</summary>
    internal static readonly ObjectKind PropLightKind = new(
    [
        new("at", new ListKind(new NumberKind(), 3), true, "[east, south, up] it shines from, in cells' widths from the middle of the prop's cell at its floor, as the shape's boxes have them; it turns with the prop. For a prop that hangs from the ceiling, up counts down from there. A light inside the prop lights only what its own voxels leave open."),
        .. Shining(
            "[east, south, up] of the shape, turned with the prop, [0, 0, -1] (straight down)",
            "What surfaces of the shape turn into, wherever they still stand, once the light is out: { \"screen\": \"dark_glass\" }. They are the lamp's own glass: with more than half of it shot away, the light is out too."),
    ]);

    private static readonly ObjectKind PieceKind = new(
    [
        new("rows", new ListKind(new TextKind()), true, "The piece seen from the front, its top row first, one character to a voxel. A space leaves the wall as it is. On a floor or a ceiling the top row lies to the north."),
        new("legend", new MapKind(new TextKind(), new ListKind(LayerKind)), true, "What each character of the rows is made of, through its depth: layers laid in order."),
        new("repeat", new ObjectKind(
        [
            new("columns", new ListKind(new IntegerKind(), 2), false, "[first, last] column, from 0 at the left, of those that repeat to fill a wider place."),
            new("rows", new ListKind(new IntegerKind(), 2), false, "[first, last] row, from 0 at the top, of those that repeat to fill a higher place."),
        ]), false, "Which part of the piece repeats, so that one drawing fits places of other sizes. Without it the piece is as large as it is drawn."),
        new("size", new ListKind(new IntegerKind(), 2), false, "[width, height] in voxels that a repeating piece grows to where it is set in by itself. Defaults to the whole of its place."),
        new("light", LightKind, false, "The light it gives wherever it is laid, so that a style that sets a lamp every so often lights the room with them. set_light reaches it by its name in lights()."),
    ]);

    private static readonly ObjectKind TilesKind = new(
    [
        new("rows", new ListKind(new TextKind()), true, "A pattern of characters, one to a cell, north at the top. It repeats over each room, its middle on the middle of the room. A space leaves the cell bare."),
        new("tiles", new MapKind(new TextKind(), new ListKind(new ObjectKind(
        [
            new("piece", new TextKind(), true, "A piece one cell wide and high: 0 and above is the open side of the floor or ceiling."),
            new("weight", new NumberKind(), false, "How often it is chosen among the others. Defaults to 1."),
        ]))), true, "The pieces each character of the pattern may be."),
    ]);

    private static readonly ObjectKind StyleKind = new(
    [
        new("materials", new MapKind(new TextKind(), new TextKind()), false, "Names the pieces use to the surfaces they stand for here, over the kit's own \"materials\". \"main\" is the wall's own surface unless it is named."),
        new("bands", new ListKind(new ObjectKind(
        [
            new("id", new TextKind(), true, "The band's name, for \"over\" and \"under\"."),
            new("piece", new TextKind(), true, "The piece that runs along the wall, over and over."),
            new("at", new IntegerKind(), false, "The band's lowest row: voxels above the floor from 0, or under the ceiling below 0. Defaults to 0."),
        ])), false, "Pieces that run along whole walls and round their corners: a kerb, a rail, a cornice. One that has no room on a low wall is left out there."),
        new("bay", new NumberKind(), false, "About how many cells of wall lie between two ribs. Defaults to walls in one part."),
        new("rib", new TextKind(), false, "The piece that stands between two bays from floor to ceiling; its rows repeat."),
        new("post", new TextKind(), false, "The piece that stands on either wall where two meet, drawn for the wall's left end; its rows repeat."),
        new("edge", new TextKind(), false, "The piece that covers a corner standing into the room, drawn for the wall's left end; its rows repeat."),
        new("panels", new ListKind(new ObjectKind(
        [
            new("piece", new TextKind(), true, "The piece; its columns and rows repeat to fill the panel."),
            new("weight", new NumberKind(), false, "How often it is chosen among the others that fit. Defaults to 1."),
            new("over", new TextKind(), false, "Only right over this band."),
            new("under", new TextKind(), false, "Only right under this band."),
        ])), false, "Pieces that cover the wall between the bands and ribs, side by side."),
        new("panel_width", new IntegerKind(), false, "About how many voxels wide a panel is. Defaults to the first panel piece's width."),
        new("inserts", new ListKind(new ObjectKind(
        [
            new("piece", new TextKind(), true, "The piece set into the wall."),
            new("every", new NumberKind(), true, "One for every so many cells of wall, spread evenly along it. A wall shorter than that has one now and then."),
            new("over", new TextKind(), false, "Only right over this band."),
            new("under", new TextKind(), false, "Only right under this band."),
            new("stand", new EnumKind(VoxelKit.StandNames), false, "Where in the height between the bands it goes: \"middle\" (the default), \"bottom\" or \"top\"."),
        ])), false, "Pieces set among the panels now and then, each in a bay of its own: vents, pipes, alcoves, torches. Where one doesn't fit, or something is mounted on the wall, the panels stay."),
        new("doorway", new ObjectKind(
        [
            new("frame", new TextKind(), false, "The piece about the opening, its last row the lowest above the floor. The opening is its repeating columns up to its highest repeating row, and stays blank."),
            new("lip", new TextKind(), false, "The piece that runs along the wall's lower edge over an opening without a frame, as where a high room opens into a low one."),
            new("leaf", new TextKind(), false, "The door itself, hinged on its left: 0 and above stands out of it, on both its sides. \"main\" is the door's own surface. Without it doors are flat."),
        ]), false, "What goes about doors and passages."),
        new("floor", TilesKind, false, "The pattern on the floor."),
        new("ceiling", TilesKind, false, "The pattern on the ceiling, seen from above."),
    ]);

    private static readonly ObjectKind ThemeKind = new(
    [
        new("name", new TextKind(), false, "Optional display name for this room theme."),
        new("tags", new ListKind(new TextKind()), false, "Optional room/prop matching tags (valid IDs). The theme's own key is always included implicitly."),
        new("surfaces", new ObjectKind(
        [
            new("walls", new TextKind(), false, "Default wall surface name for cells wearing this theme."),
            new("floors", new TextKind(), false, "Default floor surface name for cells wearing this theme."),
            new("ceilings", new TextKind(), false, "Default ceiling surface name for cells wearing this theme."),
            new("doors", new TextKind(), false, "Default door surface name for cells wearing this theme."),
        ]), false, "Optional default surface names from the kit's surface set for cells wearing this theme."),
        new("roles", new MapKind(new TextKind(), new TextKind()), true, "Standard or custom role names (such as hall, atrium, passage, duct, pillar, doorway, floor, ceiling) mapped to style names of this kit."),
    ]);

    private static readonly ObjectKind TilesetPieceChoiceKind = new(
    [
        new("piece", new TextKind(), true, "Piece name in the referenced voxel_kit."),
        new("weight", new NumberKind(), false, "Relative weight (> 0; defaults to 1)."),
    ]);

    public static DefinitionType KitType { get; } = new(
        "voxel_kit",
        "Relief for voxel areas: pieces drawn in voxels, styles whose rules lay them over an area's walls, floors and ceilings, and optional named room themes mapping architectural roles to styles. "
        + "A piece is a small picture in depth: each character of its rows stands for layers cut into the wall or set out of it. "
        + "A style says which pieces a wall wears: bands along it, ribs between bays, panels everywhere, and inserts \"every\" so many cells. "
        + "Kits compose with \"extends\" (a single kit or an ordered list of kits of the same resolution), or directly on an area with \"voxels.kits\". "
        + "An area names the kit in \"voxels.kit\" / \"voxels.kits\" and a style or theme in \"voxels.style\" / \"voxels.theme\" or in its profiles, so a hand-made area and a generated one are dressed by the same rules. "
        + "Bodies meet the wall as it is without its relief; shots meet what is seen.",
        [
            new("name", new TextKind(), true, "Display name."),
            new("surfaces", new ReferenceKind("surface_set"), true, "The surface set its materials are chosen from. An area that wears the kit uses the same set, or one with surfaces of the same names."),
            new("resolution", new IntegerKind(), false, "Voxels across a cell that the pieces are drawn at. An area's own resolution (times its detail) is this or a whole multiple of it. Defaults to 16."),
            new("materials", new MapKind(new TextKind(), new TextKind()), false, "Names the pieces use to surfaces, for every style that doesn't name its own."),
            new("pieces", new MapKind(new TextKind(), PieceKind), true, "The pieces by name."),
            new("styles", new MapKind(new TextKind(), StyleKind), true, "The styles by name."),
            new("themes", new MapKind(new TextKind(), ThemeKind), false, "Optional named room themes mapping standard architectural roles (hall, atrium, passage, duct, pillar, doorway, floor, ceiling) to styles of this kit."),
        ],
        """
        {
          "type": "voxel_kit",
          "id": "crypt_relief",
          "name": "Crypt relief",
          "surfaces": "crypt_stone",
          "resolution": 8,
          "materials": { "beam": "oak" },
          "pieces": {
            "plinth": { "rows": ["#"], "legend": { "#": [{ "from": 0, "to": 1 }] } },
            "timber": { "rows": ["BB"], "legend": { "B": [{ "from": 0, "to": 1, "surface": "beam" }] }, "repeat": { "rows": [0, 0] } },
            "ashlar": {
              "rows": ["    -", "    -", "-----"],
              "legend": { "-": [{ "from": -1, "to": 0 }] },
              "repeat": { "columns": [0, 3], "rows": [0, 1] }
            },
            "niche": {
              "rows": ["FFFFF", "FoooF", "FoooF", "FFFFF"],
              "legend": { "F": [{ "from": 0, "to": 1, "surface": "beam" }], "o": [{ "from": -3, "to": 0 }] },
              "repeat": { "rows": [1, 1] },
              "size": [5, 5]
            }
          },
          "styles": {
            "crypt": {
              "bands": [{ "id": "plinth", "piece": "plinth", "at": 0 }],
              "bay": 2,
              "rib": "timber",
              "panels": [{ "piece": "ashlar" }],
              "inserts": [{ "piece": "niche", "every": 4, "over": "plinth" }]
            }
          },
          "themes": {
            "crypt": { "name": "Crypt", "tags": ["undead"], "roles": { "hall": "crypt", "passage": "crypt" } }
          }
        }
        """)
    {
        Blocks = ["materials", "pieces", "styles", "themes"],
    };

    public static DefinitionType TilesetType { get; } = new(
        "voxel_tileset",
        "Compact 3D voxel tileset preset for grid-built dungeon maps (Wizardry / blobber alternative to 2D sprite walls). "
        + "Names a surface_set (or inherits it from a voxel_kit), default wall/floor/ceiling/door surfaces and heights, and optional kit pieces "
        + "(wall panels, floor/ceiling tiles, doorway frame/leaf/lip, corner/edge/pillar, base/top bands, periodic ceiling lamp). "
        + "Compiles directly into a VoxelStyle so areas with \"voxels.tileset\" (or per-glyph \"voxels.tilesets\") auto-populate a complete, lit 3D voxel dungeon with minimal JSON.",
        [
            new("name", new TextKind(), true, "Display name."),
            new("kit", new ReferenceKind("voxel_kit"), false, "Optional voxel_kit providing piece drawings for wall, floor, ceiling, door, corner, edge, pillar, base, top, and lamp. Also supplies the default surface_set and resolution."),
            new("surface_set", new ReferenceKind("surface_set"), false, "Optional surface_set for this tileset's surfaces and 3 cm reliefs. Required when \"kit\" is omitted; defaults to the kit's \"surfaces\"."),
            new("tags", new ListKind(new TextKind()), false, "Optional room/prop matching tags for this tileset (its own ID is always included implicitly)."),
            new("resolution", new IntegerKind(), false, "Default voxels across one cell (>= 1; defaults to kit.resolution or 16)."),
            new("cell_size", new NumberKind(), false, "Default metres across one cell (> 0; defaults to 3)."),
            new("height", new NumberKind(), false, "Default ceiling height in metres (> 0; defaults to cell_size)."),
            new("wall_thickness", new IntegerKind(), false, "Default edge-wall thickness in voxels (>= 0; defaults to max(1, resolution / 8))."),
            new("door_height", new NumberKind(), false, "Default door opening height in metres (> 0 and <= height; defaults to three quarters of height)."),
            new("door_motion", new EnumKind(["swing", "slide", "lift", "none"]), false, "Default door opening animation: \"swing\" (default), \"slide\", \"lift\", or \"none\"."),
            new("surfaces", new ObjectKind(
            [
                new("wall", new TextKind(), false, "Default wall surface name in surface_set."),
                new("floor", new TextKind(), false, "Default floor surface name in surface_set."),
                new("ceiling", new TextKind(), false, "Default ceiling surface name in surface_set."),
                new("door", new TextKind(), false, "Default door surface name in surface_set."),
                new("jamb", new TextKind(), false, "Optional default doorway jamb/lintel surface name in surface_set."),
                new("inside", new TextKind(), false, "Optional interior surface name shown when breakable walls crack open."),
            ]), false, "Default surface names from surface_set for walls, floors, ceilings, doors, jambs, and interior fill."),
            new("wall", new TextOrListKind(TilesetPieceChoiceKind), false, "Wall panel piece name or weighted list [{ piece, weight? }] from \"kit\" (compiles to style.panels)."),
            new("floor", new TextOrListKind(TilesetPieceChoiceKind), false, "Cell-sized floor tile piece name or weighted list [{ piece, weight? }] from \"kit\"."),
            new("ceiling", new TextOrListKind(TilesetPieceChoiceKind), false, "Cell-sized ceiling tile piece name or weighted list [{ piece, weight? }] from \"kit\"."),
            new("door", new ObjectKind(
            [
                new("frame", new TextKind(), false, "Doorway frame piece name in \"kit\"."),
                new("leaf", new TextKind(), false, "Door leaf piece name in \"kit\"."),
                new("lip", new TextKind(), false, "Doorway lintel lip piece name in \"kit\"."),
                new("motion", new EnumKind(["swing", "slide", "lift", "none"]), false, "Optional door animation override (\"swing\", \"slide\", \"lift\", or \"none\")."),
                new("surface", new TextKind(), false, "Optional door leaf surface override from surface_set."),
                new("jamb_surface", new TextKind(), false, "Optional doorway jamb/lintel surface override from surface_set."),
            ]), false, "Doorway pieces and door surface/motion overrides."),
            new("corner", new TextKind(), false, "Inner-corner vertical post piece name in \"kit\" (compiles to style.post)."),
            new("edge", new TextKind(), false, "Outer-corner quoin/trim piece name in \"kit\" (compiles to style.edge)."),
            new("pillar", new TextKind(), false, "Bay rib/pillar piece name in \"kit\" (compiles to style.rib)."),
            new("bay", new NumberKind(), false, "Approximate cells between pillars/ribs (>= 0; defaults to 0)."),
            new("base", new TextKind(), false, "Floor-level plinth/kerb band piece name in \"kit\"."),
            new("top", new TextKind(), false, "Ceiling-level cornice band piece name in \"kit\"."),
            new("lamp", new ObjectKind(
            [
                new("piece", new TextKind(), true, "Cell-sized ceiling lamp piece name in \"kit\"."),
                new("every", new IntegerKind(), false, "Tile spacing in cells between ceiling lamps (>= 1; defaults to 3)."),
            ]), false, "Periodic ceiling lamp tile placed automatically across each room."),
        ],
        """
        {
          "type": "voxel_tileset",
          "id": "crypt",
          "name": "Crypt",
          "kit": "crypt_relief",
          "tags": ["crypt"],
          "height": 2.5,
          "surfaces": { "wall": "stone", "floor": "flags", "ceiling": "stone", "door": "oak" },
          "wall": "ashlar",
          "base": "plinth",
          "pillar": "timber",
          "bay": 2
        }
        """)
    {
        Blocks = ["surfaces", "door"],
    };

    public string Id => "voxel_kit";

    public string Description => "Voxel kits and voxel tilesets: pieces drawn in voxels, styles, named room themes, and grid-built tileset presets.";

    public void Register(DomainRegistration domain)
    {
        domain.DefinitionType(KitType);
        domain.DefinitionType(TilesetType);
        domain.ReadCheck("voxel_kit", null, "voxel_kit.kit", CheckKit);
        domain.SetCheck("voxel_kit.surfaces", CheckSurfaces);
        domain.ReadCheck("voxel_tileset", null, "voxel_tileset.tileset", CheckTilesetRead);
        domain.SetCheck("voxel_tileset.refs", CheckTilesets);
    }

    /// <summary>Checks what a kit says by itself: its drawings, and the names its styles use.</summary>
    private static void CheckKit(IDefinition definition, Action<string, string> report)
    {
        JsonElement json = ((Definition)definition).Json;
        int resolution = Integer(json, "resolution", DefaultResolution);
        if (resolution < 1)
        {
            report("$.resolution", "resolution is how many voxels a cell is across, at least 1.");
            return;
        }

        Dictionary<string, VoxelPiece> pieces = new(StringComparer.Ordinal);
        foreach (JsonProperty piece in json.GetProperty("pieces").EnumerateObject())
        {
            if (CheckPiece(piece.Value, $"$.pieces.{piece.Name}", report))
            {
                pieces[piece.Name] = VoxelKit.ReadPiece(piece.Name, piece.Value);
            }
        }

        HashSet<string> named = json.GetProperty("pieces").EnumerateObject().Select(piece => piece.Name).ToHashSet(StringComparer.Ordinal);
        HashSet<string> styleNames = new(StringComparer.Ordinal);
        foreach (JsonProperty style in json.GetProperty("styles").EnumerateObject())
        {
            styleNames.Add(style.Name);
            CheckStyle(style.Value, $"$.styles.{style.Name}", resolution, named, pieces, report);
        }

        if (json.TryGetProperty("themes", out JsonElement themes))
        {
            foreach (JsonProperty theme in themes.EnumerateObject())
            {
                string themePath = $"$.themes.{theme.Name}";
                if (!DefinitionIds.IsValid(theme.Name))
                {
                    report(themePath, $"'{theme.Name}' is not a valid theme ID. Use {DefinitionIds.FormatDescription}.");
                }

                if (theme.Value.TryGetProperty("tags", out JsonElement tagsEl))
                {
                    int idx = 0;
                    foreach (JsonElement tagEl in tagsEl.EnumerateArray())
                    {
                        string tag = tagEl.GetString()!;
                        if (!DefinitionIds.IsValid(tag))
                        {
                            report($"{themePath}.tags[{idx}]", $"'{tag}' is not a valid tag ID. Use {DefinitionIds.FormatDescription}.");
                        }

                        idx++;
                    }
                }

                JsonElement roles = theme.Value.GetProperty("roles");
                if (!roles.EnumerateObject().Any())
                {
                    report($"{themePath}.roles", "A theme maps at least one role (such as \"hall\") to a style of this kit.");
                }

                foreach (JsonProperty role in roles.EnumerateObject())
                {
                    string styleName = role.Value.GetString()!;
                    if (!styleNames.Contains(styleName))
                    {
                        report($"{themePath}.roles.{role.Name}", $"'{styleName}' is not a style of this kit, which has {Listed(styleNames)}.");
                    }
                }
            }
        }
    }

    private static void CheckTilesetRead(IDefinition definition, Action<string, string> report)
    {
        JsonElement json = ((Definition)definition).Json;
        if (!json.TryGetProperty("kit", out _) && !json.TryGetProperty("surface_set", out _))
        {
            report("$", "A voxel_tileset requires \"kit\", \"surface_set\", or both.");
        }

        if (json.TryGetProperty("resolution", out JsonElement resEl) && resEl.GetInt32() < 1)
        {
            report("$.resolution", "resolution is how many voxels a cell is across, at least 1.");
        }

        double cellSize = json.TryGetProperty("cell_size", out JsonElement csEl) ? csEl.GetDouble() : 3.0;
        if (cellSize <= 0)
        {
            report("$.cell_size", "cell_size is how many metres a cell is across, above 0.");
        }

        double height = json.TryGetProperty("height", out JsonElement hEl) ? hEl.GetDouble() : cellSize;
        if (height <= 0)
        {
            report("$.height", "height is ceiling height in metres, above 0.");
        }

        if (json.TryGetProperty("wall_thickness", out JsonElement wtEl) && wtEl.GetInt32() < 0)
        {
            report("$.wall_thickness", "wall_thickness is in voxels, 0 or more.");
        }

        if (json.TryGetProperty("door_height", out JsonElement dhEl))
        {
            double dh = dhEl.GetDouble();
            if (dh <= 0 || (height > 0 && dh > height))
            {
                report("$.door_height", $"door_height is metres above the floor, above 0 and at most height ({height:0.##} m).");
            }
        }

        if (json.TryGetProperty("bay", out JsonElement bayEl) && bayEl.GetDouble() < 0)
        {
            report("$.bay", "bay is in cells, 0 or more.");
        }

        if (json.TryGetProperty("lamp", out JsonElement lampEl) && lampEl.TryGetProperty("every", out JsonElement everyEl) && everyEl.GetInt32() < 1)
        {
            report("$.lamp.every", "lamp.every is in cells, at least 1.");
        }

        if (json.TryGetProperty("tags", out JsonElement tagsEl))
        {
            int idx = 0;
            foreach (JsonElement tagEl in tagsEl.EnumerateArray())
            {
                if (!DefinitionIds.IsValid(tagEl.GetString()!))
                {
                    report($"$.tags[{idx}]", $"'{tagEl.GetString()}' is not a valid tag ID. Use {DefinitionIds.FormatDescription}.");
                }

                idx++;
            }
        }

        foreach (string listField in new[] { "wall", "floor", "ceiling" })
        {
            if (json.TryGetProperty(listField, out JsonElement val) && val.ValueKind == JsonValueKind.Array)
            {
                if (val.GetArrayLength() == 0)
                {
                    report($"$.{listField}", $"Give at least one piece in \"{listField}\", or omit it.");
                }

                int idx = 0;
                foreach (JsonElement item in val.EnumerateArray())
                {
                    if (item.TryGetProperty("weight", out JsonElement w) && w.GetDouble() <= 0)
                    {
                        report($"$.{listField}[{idx}].weight", "A weight is above 0.");
                    }

                    idx++;
                }
            }
        }
    }

    private static void CheckTilesets(IDefinitionLookup definitions, Action<ModuleDiagnostic> report)
    {
        foreach (Definition tileset in definitions.OfType(TilesetType.Name).Cast<Definition>())
        {
            JsonElement json = tileset.Json;
            void Problem(string path, string message)
            {
                (string module, string file, string jsonPath) = tileset.DiagnosticLocation(path);
                report(new ModuleDiagnostic("voxel_tileset.refs", message, module, file, jsonPath));
            }

            Definition? surfaceSet = VoxelAreaResolver.TilesetSurfaceSetOf(definitions, tileset);
            if (surfaceSet is null)
            {
                continue;
            }

            HashSet<string> surfaces = SurfacesOf(surfaceSet);
            void CheckSurface(JsonElement from, string field, string path)
            {
                if (from.TryGetProperty(field, out JsonElement val) && !surfaces.Contains(val.GetString()!))
                {
                    Problem($"{path}.{field}", $"'{val.GetString()}' is not a surface of {surfaceSet.QualifiedId}, which has {Listed(surfaces)}.");
                }
            }

            if (json.TryGetProperty("surfaces", out JsonElement surfEl))
            {
                foreach (string field in new[] { "wall", "floor", "ceiling", "door", "jamb", "inside" })
                {
                    CheckSurface(surfEl, field, "$.surfaces");
                }
            }

            if (json.TryGetProperty("door", out JsonElement doorSurfEl))
            {
                CheckSurface(doorSurfEl, "surface", "$.door");
                CheckSurface(doorSurfEl, "jamb_surface", "$.door");
            }

            Definition? kitDef = definitions.TryReferenceValue(tileset, "$.kit") as Definition;
            if (kitDef is null)
            {
                if (VoxelTileset.HasAnyKitPieceField(json))
                {
                    Problem("$", "Piece fields (wall, floor, ceiling, door.frame/leaf/lip, corner, edge, pillar, base, top, lamp) require \"kit\" naming a voxel_kit.");
                }

                continue;
            }

            VoxelKit kit = VoxelKit.Read(kitDef);
            if (json.TryGetProperty("resolution", out JsonElement resEl) && resEl.GetInt32() % kit.Resolution != 0)
            {
                Problem("$.resolution", $"The pieces of {kitDef.QualifiedId} are drawn at {kit.Resolution} voxels to a cell; tileset resolution {resEl.GetInt32()} must be {kit.Resolution} or a whole multiple of it.");
            }

            VoxelPiece? CheckPieceRef(string name, string path)
            {
                if (!kit.Pieces.TryGetValue(name, out VoxelPiece? found))
                {
                    Problem(path, $"'{name}' is not a piece of {kitDef.QualifiedId}, which has {Listed(kit.Pieces.Keys)}.");
                    return null;
                }

                return found;
            }

            void CheckChoiceField(string field, bool isPanel, bool isTile)
            {
                if (!json.TryGetProperty(field, out JsonElement val))
                {
                    return;
                }

                IEnumerable<(string Name, string Path)> items = val.ValueKind == JsonValueKind.String
                    ? [(val.GetString()!, $"$.{field}")]
                    : val.EnumerateArray().Select((item, i) => (item.GetProperty("piece").GetString()!, $"$.{field}[{i}].piece"));
                foreach ((string name, string path) in items)
                {
                    if (CheckPieceRef(name, path) is not VoxelPiece piece)
                    {
                        continue;
                    }

                    if (isPanel && (piece.Columns.Count == 0 || piece.Rows.Count == 0))
                    {
                        Problem(path, $"A wall panel fills walls of any size, so '{piece.Id}' needs \"repeat\" with both columns and rows.");
                    }

                    if (isTile && (piece.Width != kit.Resolution || piece.Height != kit.Resolution))
                    {
                        Problem(path, $"A {field} tile covers one cell, {kit.Resolution} by {kit.Resolution} voxels, and '{piece.Id}' is {piece.Width} by {piece.Height}.");
                    }
                }
            }

            CheckChoiceField("wall", isPanel: true, isTile: false);
            CheckChoiceField("floor", isPanel: false, isTile: true);
            CheckChoiceField("ceiling", isPanel: false, isTile: true);

            foreach (string uprightField in new[] { "corner", "edge", "pillar" })
            {
                if (json.TryGetProperty(uprightField, out JsonElement upEl) && CheckPieceRef(upEl.GetString()!, $"$.{uprightField}") is { Rows.Count: 0 } upright)
                {
                    Problem($"$.{uprightField}", $"A {uprightField} stands from floor to ceiling, and '{upright.Id}' is {upright.Height} voxels high. Give it \"repeat\": {{ \"rows\": [first, last] }}.");
                }
            }

            foreach (string bandField in new[] { "base", "top" })
            {
                if (json.TryGetProperty(bandField, out JsonElement bandEl))
                {
                    CheckPieceRef(bandEl.GetString()!, $"$.{bandField}");
                }
            }

            if (json.TryGetProperty("door", out JsonElement doorEl))
            {
                if (doorEl.TryGetProperty("frame", out JsonElement frameEl) && CheckPieceRef(frameEl.GetString()!, "$.door.frame") is VoxelPiece frame)
                {
                    CheckFrame(frame, "$.door.frame", Problem);
                }

                if (doorEl.TryGetProperty("lip", out JsonElement lipEl))
                {
                    CheckPieceRef(lipEl.GetString()!, "$.door.lip");
                }

                if (doorEl.TryGetProperty("leaf", out JsonElement leafEl))
                {
                    CheckPieceRef(leafEl.GetString()!, "$.door.leaf");
                }
            }

            if (json.TryGetProperty("lamp", out JsonElement lampEl) && CheckPieceRef(lampEl.GetProperty("piece").GetString()!, "$.lamp.piece") is VoxelPiece lampPiece)
            {
                if (lampPiece.Width != kit.Resolution || lampPiece.Height != kit.Resolution)
                {
                    Problem("$.lamp.piece", $"A ceiling lamp tile covers one cell, {kit.Resolution} by {kit.Resolution} voxels, and '{lampPiece.Id}' is {lampPiece.Width} by {lampPiece.Height}.");
                }
            }
        }
    }

    private static bool CheckPiece(JsonElement piece, string path, Action<string, string> report)
    {
        bool sound = true;
        void Problem(string at, string message)
        {
            sound = false;
            report($"{path}{at}", message);
        }

        string[] rows = [.. piece.GetProperty("rows").EnumerateArray().Select(row => row.GetString()!)];
        if (rows.Length == 0 || rows[0].Length == 0)
        {
            Problem(".rows", "A piece has at least one row of at least one character.");
            return false;
        }

        HashSet<char> legend = [];
        foreach (JsonProperty mark in piece.GetProperty("legend").EnumerateObject())
        {
            if (mark.Name.Length != 1 || mark.Name == " ")
            {
                Problem($".legend['{mark.Name}']", "The legend is keyed by the one character it explains. A space needs no entry: it leaves the wall as it is.");
                continue;
            }

            legend.Add(mark.Name[0]);
            int index = 0;
            foreach (JsonElement layer in mark.Value.EnumerateArray())
            {
                if (layer.GetProperty("from").GetInt32() >= layer.GetProperty("to").GetInt32())
                {
                    Problem($".legend['{mark.Name}'][{index}]", $"A layer runs from \"from\" up to \"to\", and {layer.GetProperty("from").GetInt32()} isn't below {layer.GetProperty("to").GetInt32()}.");
                }

                index++;
            }
        }

        for (int i = 0; i < rows.Length; i++)
        {
            if (rows[i].Length != rows[0].Length)
            {
                Problem($".rows[{i}]", $"Every row of a piece is as long as its first, {rows[0].Length}; this one is {rows[i].Length}.");
            }

            foreach (char mark in rows[i].Where(mark => mark != ' ' && !legend.Contains(mark)).Distinct())
            {
                Problem($".rows[{i}]", $"'{mark}' is not in the piece's legend.");
            }
        }

        bool repeats = piece.TryGetProperty("repeat", out JsonElement repeat);
        foreach ((string side, int drawn) in new[] { ("columns", rows[0].Length), ("rows", rows.Length) })
        {
            if (!repeats || !repeat.TryGetProperty(side, out JsonElement range))
            {
                continue;
            }

            (int first, int last) = (range[0].GetInt32(), range[1].GetInt32());
            if (first < 0 || last < first || last >= drawn)
            {
                Problem($".repeat.{side}", $"[first, last] of the {side} that repeat, from 0 to {drawn - 1}, not [{first}, {last}].");
            }
        }

        if (piece.TryGetProperty("size", out JsonElement size))
        {
            foreach ((string side, int index, int drawn) in new[] { ("columns", 0, rows[0].Length), ("rows", 1, rows.Length) })
            {
                bool grows = repeats && repeat.TryGetProperty(side, out _);
                if (!grows && size[index].GetInt32() != drawn)
                {
                    Problem($".size[{index}]", $"Only repeating {side} can be more or fewer than are drawn, {drawn}. Give \"repeat.{side}\".");
                }
            }
        }

        if (piece.TryGetProperty("light", out JsonElement light))
        {
            MeshKitDomain.CheckPieceLight(light, $"{path}.light", report);
            if (light.TryGetProperty("at", out JsonElement at) && !(at[0].GetInt32() is int column && column >= 0 && column < rows[0].Length && at[1].GetInt32() is int row && row >= 0 && row < rows.Length))
            {
                Problem(".light.at", $"[{at[0].GetInt32()}, {at[1].GetInt32()}] lies outside the piece, whose columns run from 0 to {rows[0].Length - 1} and rows from 0 to {rows.Length - 1}.");
            }

            if (light.TryGetProperty("spent", out JsonElement spent))
            {
                HashSet<string> made = new(StringComparer.Ordinal);
                foreach (JsonElement layer in piece.GetProperty("legend").EnumerateObject().SelectMany(mark => mark.Value.EnumerateArray()))
                {
                    if (layer.TryGetProperty("surface", out JsonElement surface))
                    {
                        made.Add(surface.GetString()!);
                    }
                }

                foreach (JsonProperty entry in spent.EnumerateObject().Where(entry => !made.Contains(entry.Name)))
                {
                    Problem($".light.spent.{entry.Name}", $"Nothing of the piece is made of '{entry.Name}'. It has {Listed(made)}.");
                }
            }
        }

        return sound;
    }

    private static void CheckStyle(JsonElement style, string path, int resolution, HashSet<string> named, Dictionary<string, VoxelPiece> pieces, Action<string, string> report)
    {
        // The piece a field names, when it is there and sound.
        VoxelPiece? Piece(JsonElement from, string field, string at)
        {
            if (!from.TryGetProperty(field, out JsonElement value))
            {
                return null;
            }

            string name = value.GetString()!;
            if (!named.Contains(name))
            {
                report($"{at}.{field}", $"'{name}' is not a piece of this kit, which has {Listed(named)}.");
            }

            return pieces.GetValueOrDefault(name);
        }

        HashSet<string> bands = new(StringComparer.Ordinal);
        foreach ((JsonElement band, string at) in Each(style, "bands", path))
        {
            Piece(band, "piece", at);
            if (!bands.Add(band.GetProperty("id").GetString()!))
            {
                report($"{at}.id", $"Another band of this style is called '{band.GetProperty("id").GetString()}'.");
            }
        }

        void Beside(JsonElement rule, string at)
        {
            foreach (string field in new[] { "over", "under" })
            {
                if (rule.TryGetProperty(field, out JsonElement band) && !bands.Contains(band.GetString()!))
                {
                    report($"{at}.{field}", $"'{band.GetString()}' is not a band of this style{(bands.Count == 0 ? ", which has none" : $", which has {Listed(bands)}")}.");
                }
            }
        }

        foreach (string field in new[] { "rib", "post", "edge" })
        {
            if (Piece(style, field, path) is { Rows.Count: 0 } upright)
            {
                report($"{path}.{field}", $"A {field} stands from floor to ceiling, and '{upright.Id}' is {upright.Height} voxels high. Give it \"repeat\": {{ \"rows\": [first, last] }}.");
            }
        }

        foreach ((JsonElement panel, string at) in Each(style, "panels", path))
        {
            if (Piece(panel, "piece", at) is VoxelPiece piece && (piece.Columns.Count == 0 || piece.Rows.Count == 0))
            {
                report($"{at}.piece", $"A panel fills the wall between bands and ribs, so '{piece.Id}' needs \"repeat\" with both columns and rows.");
            }

            Weight(panel, at);
            Beside(panel, at);
        }

        void Weight(JsonElement choice, string at)
        {
            if (choice.TryGetProperty("weight", out JsonElement weight) && weight.GetDouble() <= 0)
            {
                report($"{at}.weight", "A weight is above 0.");
            }
        }

        if (Integer(style, "panel_width", 1) < 1)
        {
            report($"{path}.panel_width", "panel_width is in voxels, at least 1.");
        }

        double bay = style.TryGetProperty("bay", out JsonElement bayJson) ? bayJson.GetDouble() : 0;
        if (bay < 0)
        {
            report($"{path}.bay", "bay is in cells, above 0.");
        }

        int widest = bay > 0 ? (int)(bay * resolution * 1.5) - (Piece(style, "rib", path)?.Width ?? 0) : int.MaxValue;
        foreach ((JsonElement insert, string at) in Each(style, "inserts", path))
        {
            if (insert.GetProperty("every").GetDouble() <= 0)
            {
                report($"{at}.every", "\"every\" is one for so many cells of wall, above 0.");
            }

            if (Piece(insert, "piece", at) is VoxelPiece piece && piece.Width - piece.Columns.Count > widest)
            {
                report($"{at}.piece", $"'{piece.Id}' is {piece.Width - piece.Columns.Count} voxels wide, and a bay of {bay:0.##} cells is never wider than {widest}. Make the bay longer or the piece narrower.");
            }

            Beside(insert, at);
        }

        if (style.TryGetProperty("doorway", out JsonElement doorway))
        {
            if (Piece(doorway, "frame", $"{path}.doorway") is VoxelPiece frame)
            {
                CheckFrame(frame, $"{path}.doorway.frame", report);
            }

            Piece(doorway, "lip", $"{path}.doorway");
            Piece(doorway, "leaf", $"{path}.doorway");
        }

        foreach (string field in new[] { "floor", "ceiling" })
        {
            if (!style.TryGetProperty(field, out JsonElement tiles))
            {
                continue;
            }

            HashSet<char> marks = [];
            foreach (JsonProperty tile in tiles.GetProperty("tiles").EnumerateObject())
            {
                string at = $"{path}.{field}.tiles['{tile.Name}']";
                if (tile.Name.Length != 1 || tile.Name == " " || tile.Value.GetArrayLength() == 0)
                {
                    report(at, "Each tile is keyed by one character of the pattern and lists at least one piece.");
                    continue;
                }

                marks.Add(tile.Name[0]);
                int index = 0;
                foreach (JsonElement choice in tile.Value.EnumerateArray())
                {
                    if (Piece(choice, "piece", $"{at}[{index}]") is VoxelPiece piece && (piece.Width != resolution || piece.Height != resolution))
                    {
                        report($"{at}[{index}].piece", $"A tile covers one cell, {resolution} by {resolution} voxels, and '{piece.Id}' is {piece.Width} by {piece.Height}.");
                    }

                    Weight(choice, $"{at}[{index}]");
                    index++;
                }
            }

            int row = 0;
            foreach (string pattern in tiles.GetProperty("rows").EnumerateArray().Select(line => line.GetString()!))
            {
                if (pattern.Length == 0)
                {
                    report($"{path}.{field}.rows[{row}]", "A row of the pattern has at least one character.");
                }

                foreach (char mark in pattern.Where(mark => mark != ' ' && !marks.Contains(mark)).Distinct())
                {
                    report($"{path}.{field}.rows[{row}]", $"'{mark}' is not one of the pattern's tiles.");
                }

                row++;
            }

            if (row == 0)
            {
                report($"{path}.{field}.rows", "A pattern has at least one row.");
            }
        }
    }

    /// <summary>A frame leaves its opening free, so that no door is narrower or lower than without it.</summary>
    private static void CheckFrame(VoxelPiece frame, string path, Action<string, string> report)
    {
        if (frame.Columns.Count == 0 || frame.Rows.Count == 0)
        {
            report(path, $"A frame grows with the opening it goes about. Give '{frame.Id}' \"repeat\" with both columns and rows.");
            return;
        }

        for (int row = 0; row < frame.Rows.First + frame.Rows.Count; row++)
        {
            for (int column = frame.Columns.First; column < frame.Columns.First + frame.Columns.Count; column++)
            {
                if (frame.Drawn(column, row).Length > 0)
                {
                    report(path, $"The repeating columns of '{frame.Id}' are the opening itself, from its last row up to the highest that repeats, so they stay blank there.");
                    return;
                }
            }
        }
    }

    /// <summary>Checks that what a kit's pieces are made of is a surface of its set in every style.</summary>
    private static void CheckSurfaces(IDefinitionLookup definitions, Action<ModuleDiagnostic> report)
    {
        foreach (Definition kit in definitions.OfType(KitType.Name).Cast<Definition>())
        {
            Definition set = (Definition)definitions.Reference(kit, "$.surfaces");
            HashSet<string> surfaces = SurfacesOf(set);
            HashSet<string> roles = new(StringComparer.Ordinal) { VoxelKit.Main };
            void Problem(string path, string message)
            {
                (string module, string file, string jsonPath) = kit.DiagnosticLocation(path);
                report(new ModuleDiagnostic("voxel_kit.surfaces", message, module, file, jsonPath));
            }

            void Named(JsonElement from, string path)
            {
                if (!from.TryGetProperty("materials", out JsonElement materials))
                {
                    return;
                }

                foreach (JsonProperty role in materials.EnumerateObject())
                {
                    roles.Add(role.Name);
                    if (!surfaces.Contains(role.Value.GetString()!))
                    {
                        Problem($"{path}.materials.{role.Name}", $"'{role.Value.GetString()}' is not a surface of {set.QualifiedId}, which has {Listed(surfaces)}.");
                    }
                }
            }

            Named(kit.Json, "$");
            foreach (JsonProperty style in kit.Json.GetProperty("styles").EnumerateObject())
            {
                Named(style.Value, $"$.styles.{style.Name}");
            }

            if (kit.Json.TryGetProperty("themes", out JsonElement themesEl))
            {
                foreach (JsonProperty theme in themesEl.EnumerateObject())
                {
                    if (!theme.Value.TryGetProperty("surfaces", out JsonElement themeSurf))
                    {
                        continue;
                    }

                    foreach (string field in new[] { "walls", "floors", "ceilings", "doors" })
                    {
                        if (themeSurf.TryGetProperty(field, out JsonElement sVal) && !surfaces.Contains(sVal.GetString()!))
                        {
                            Problem($"$.themes.{theme.Name}.surfaces.{field}", $"'{sVal.GetString()}' is not a surface of {set.QualifiedId}, which has {Listed(surfaces)}.");
                        }
                    }
                }
            }

            foreach (JsonProperty piece in kit.Json.GetProperty("pieces").EnumerateObject())
            {
                foreach (JsonProperty mark in piece.Value.GetProperty("legend").EnumerateObject())
                {
                    int index = 0;
                    foreach (JsonElement layer in mark.Value.EnumerateArray())
                    {
                        if (layer.TryGetProperty("surface", out JsonElement surface) && !roles.Contains(surface.GetString()!) && !surfaces.Contains(surface.GetString()!))
                        {
                            Problem($"$.pieces.{piece.Name}.legend['{mark.Name}'][{index}].surface", $"'{surface.GetString()}' is neither one of the kit's materials ({Listed(roles)}) nor a surface of {set.QualifiedId}.");
                        }

                        index++;
                    }
                }
            }
        }
    }

    /// <summary>
    /// Checks that an area whose <c>voxels</c> block is otherwise sound can wear the kit(s), themes, or tileset(s) it names:
    /// the styles/themes exist, its voxels are fine enough and its walls thick enough, and nothing stands in the way of who walks there.
    /// </summary>
    public static void CheckArea(IDefinitionLookup definitions, Definition area, JsonElement voxels, AreaMap map, Definition surfaceSet, Action<string, string> problem)
    {
        bool sound = true;
        void Problem(string path, string message)
        {
            sound = false;
            problem(path, message);
        }

        if (voxels.TryGetProperty("kit", out _) && voxels.TryGetProperty("kits", out _))
        {
            Problem("$.voxels.kits", "Give either \"kit\" or \"kits\", not both.");
            return;
        }

        if (voxels.TryGetProperty("kits", out JsonElement kitsArr) && kitsArr.GetArrayLength() == 0)
        {
            Problem("$.voxels.kits", "List at least one voxel_kit in \"kits\", or omit it.");
            return;
        }

        // Verify all tileset surfaces exist in the area's surface_set.
        HashSet<string> areaSurfaces = SurfacesOf(surfaceSet);
        foreach ((string tsPath, Definition tsDef) in VoxelAreaResolver.TilesetsOf(definitions, area))
        {
            VoxelTileset ts = VoxelTileset.Read(definitions, tsDef);
            foreach ((string role, string? surf) in new[] { ("wall", ts.WallSurface), ("floor", ts.FloorSurface), ("ceiling", ts.CeilingSurface), ("door", ts.DoorSurface), ("jamb", ts.JambSurface), ("inside", ts.InsideSurface) })
            {
                if (surf is not null && !areaSurfaces.Contains(surf))
                {
                    Problem(tsPath, $"Tileset {tsDef.QualifiedId} uses surface '{surf}' for {role}, which is not in {surfaceSet.QualifiedId} ({Listed(areaSurfaces)}).");
                }
            }
        }

        List<(string Path, Definition Kit)> kitDefs = VoxelAreaResolver.KitDefinitionsOf(definitions, area);
        if (kitDefs.Count > 1)
        {
            int expectedRes = VoxelKit.Read(kitDefs[0].Kit).Resolution;
            for (int i = 1; i < kitDefs.Count; i++)
            {
                int actualRes = VoxelKit.Read(kitDefs[i].Kit).Resolution;
                if (actualRes != expectedRes)
                {
                    Problem(kitDefs[i].Path, $"Voxel kit {kitDefs[i].Kit.QualifiedId} has resolution {actualRes}, which does not match {kitDefs[0].Kit.QualifiedId} (resolution {expectedRes}). Kits composed in one area must share one resolution.");
                }
            }
        }

        List<(string Path, string Style)> worn = [];
        if (voxels.TryGetProperty("style", out JsonElement areaStyle))
        {
            worn.Add(("$.voxels.style", areaStyle.GetString()!));
        }

        if (voxels.TryGetProperty("profiles", out JsonElement profiles))
        {
            foreach (JsonProperty profile in profiles.EnumerateObject())
            {
                if (profile.Value.TryGetProperty("style", out JsonElement style))
                {
                    worn.Add(($"$.voxels.profiles['{profile.Name}'].style", style.GetString()!));
                }
            }
        }

        List<(string Path, string? Theme, string? Role, bool IsSolid)> themed = [];
        string? areaTheme = voxels.TryGetProperty("theme", out JsonElement areaThemeEl) ? areaThemeEl.GetString() : null;
        string? areaRole = voxels.TryGetProperty("role", out JsonElement areaRoleEl) ? areaRoleEl.GetString() : null;
        if (areaTheme is not null || areaRole is not null)
        {
            themed.Add((areaTheme is not null ? "$.voxels.theme" : "$.voxels.role", areaTheme, areaRole, false));
        }

        if (voxels.TryGetProperty("profiles", out JsonElement profThemes))
        {
            foreach (JsonProperty profile in profThemes.EnumerateObject())
            {
                string? pTheme = profile.Value.TryGetProperty("theme", out JsonElement ptEl) ? ptEl.GetString() : null;
                string? pRole = profile.Value.TryGetProperty("role", out JsonElement prEl) ? prEl.GetString() : null;
                if (pTheme is not null || pRole is not null)
                {
                    bool solid = profile.Value.TryGetProperty("shape", out JsonElement shEl) && shEl.GetString() == "solid";
                    themed.Add(($"$.voxels.profiles['{profile.Name}'].{(pTheme is not null ? "theme" : "role")}", pTheme ?? areaTheme, pRole ?? (pTheme is not null ? null : areaRole), solid));
                }
            }
        }

        VoxelKit? kit = sound ? VoxelAreaResolver.EffectiveKitOf(definitions, area) : null;
        if (kit is null)
        {
            foreach ((string path, string _) in worn)
            {
                Problem(path, "A style belongs to a voxel kit. Name the kit in \"voxels.kit\" or \"voxels.kits\".");
            }

            foreach ((string path, string? _, string? _, bool _) in themed)
            {
                Problem(path, "A theme belongs to a voxel kit. Name the kit in \"voxels.kit\" or \"voxels.kits\".");
            }

            if (voxels.TryGetProperty("pieces", out _))
            {
                Problem("$.voxels.pieces", "These are pieces of a voxel kit. Name the kit in \"voxels.kit\" or \"voxels.kits\".");
            }

            return;
        }

        string kitLabel = kitDefs.Count == 1 ? kitDefs[0].Kit.QualifiedId : string.Join(", ", kitDefs.Select(k => k.Kit.QualifiedId));
        foreach ((string path, string style) in worn.Where(entry => !kit.Styles.ContainsKey(entry.Style)))
        {
            Problem(path, $"'{style}' is not a style of {kitLabel}, which has {Listed(kit.Styles.Keys)}.");
        }

        foreach ((string path, string? themeName, string? roleName, bool isSolid) in themed)
        {
            if (themeName is null)
            {
                Problem(path, "\"role\" requires \"theme\" on this profile or on \"voxels\".");
                continue;
            }

            if (!kit.Themes.TryGetValue(themeName, out VoxelTheme? theme))
            {
                Problem(path, $"'{themeName}' is not a theme of {kitLabel}{(kit.Themes.Count == 0 ? ", which defines no themes" : $", which has {Listed(kit.Themes.Keys)}")}.");
                continue;
            }

            foreach ((string field, string? surf) in new[] { ("walls", theme.Surfaces.Walls), ("floors", theme.Surfaces.Floors), ("ceilings", theme.Surfaces.Ceilings), ("doors", theme.Surfaces.Doors) })
            {
                if (surf is not null && !areaSurfaces.Contains(surf))
                {
                    Problem(path, $"Theme '{themeName}' uses surface '{surf}' for {field}, which is not in {surfaceSet.QualifiedId} ({Listed(areaSurfaces)}).");
                }
            }

            if (roleName is not null && !theme.Roles.ContainsKey(roleName))
            {
                Problem(path, $"Role '{roleName}' is not defined on theme '{themeName}', which has {Listed(theme.Roles.Keys)}.");
                continue;
            }

            if (theme.StyleForRole(roleName, isSolid) is string resolvedStyle)
            {
                worn.Add((path, resolvedStyle));
            }
        }

        foreach ((string tsPath, Definition tsDef) in VoxelAreaResolver.TilesetsOf(definitions, area))
        {
            VoxelTileset ts = VoxelTileset.Read(definitions, tsDef);
            if (ts.HasKitStyle && kit.Styles.ContainsKey(ts.StyleId))
            {
                worn.Add((tsPath, ts.StyleId));
            }
        }

        VoxelTileset? defaultTs = definitions.TryReferenceValue(area, "$.voxels.tileset") is Definition dts ? VoxelTileset.Read(definitions, dts) : null;
        int resolution = Integer(voxels, "resolution", defaultTs?.Resolution ?? 8) * Math.Max(1, Integer(voxels, "detail", 1));
        if (resolution % kit.Resolution != 0)
        {
            string resPath = kitDefs.Count > 0 ? kitDefs[0].Path : "$.voxels.tileset";
            Problem(resPath, $"The pieces of {kitLabel} are drawn at {kit.Resolution} voxels to a cell, and this area has {resolution} (resolution times detail). It needs {kit.Resolution} or a whole multiple of it.");
        }

        CheckPlaced(voxels, map, kit, kitLabel, Problem);
        if (!sound)
        {
            return;
        }

        AreaVoxels read = AreaVoxels.Read(definitions, area, map.Width, map.Height);
        bool sky = area.Json.TryGetProperty("sky", out _);
        VoxelDressing dressing = VoxelDressing.Of(read, map, kit, sky, area.QualifiedId);
        CheckHeadroom(area, read, dressing, style => worn.FirstOrDefault(entry => entry.Style == style).Path ?? "$.voxels", Problem);
        foreach (((JsonElement _, string path), VoxelPlacedPiece placed) in Each(voxels, "pieces", "$.voxels").Zip(read.Pieces))
        {
            VoxelPiece piece = kit.Pieces[placed.Piece];
            if (dressing.NoRoomFor(placed, piece) is (string field, string why))
            {
                Problem($"{path}.{field}", why);
                continue;
            }

            foreach (string against in Against(area, read, dressing, surfaceSet, [piece], StyleAt(dressing, placed, kit)))
            {
                Problem($"{path}.piece", against);
            }
        }

        HashSet<string> told = [];
        foreach ((string stylePath, string styleName) in worn.DistinctBy(entry => entry.Style))
        {
            VoxelStyle style = kit.Styles[styleName];
            foreach (string against in Against(area, read, dressing, surfaceSet, PiecesOf(style), style))
            {
                Problem(stylePath, against);
            }

            (int doorWidth, int doorHeight) = ((resolution - (2 * read.WallThickness)) / dressing.Scale, read.DoorHeight / dressing.Scale);
            if (style.DoorLeaf is VoxelPiece leaf && !leaf.Fits(doorWidth, doorHeight))
            {
                Problem(stylePath, $"The door '{leaf.Id}' of the style '{style.Id}' is {leaf.Width} by {leaf.Height} voxels, and doors here are {doorWidth} by {doorHeight}. Give it \"repeat\" with columns and rows, so that it grows with them, or draw it as large.");
            }

            if (style.DoorLeaf is VoxelPiece moved && (moved.Proud + 1) * dressing.Scale > read.WallThickness && read.DoorMotion is "slide" or "lift")
            {
                Problem(stylePath, $"The door '{moved.Id}' of the style '{style.Id}' stands {moved.Proud} voxels out of its middle on either side, and door_motion \"{read.DoorMotion}\" takes it into a wall only {read.WallThickness / dressing.Scale} thick on either side. Make it flatter by {moved.Proud + 1 - (read.WallThickness / dressing.Scale)}, or \"wall_thickness\" larger.");
            }

            foreach (VoxelPiece piece in TilesOf(style.Floor))
            {
                // Feet stand on the floor as it is without relief.
                int high = Math.Max(1, kit.Resolution / 8);
                if (piece.Proud > high && told.Add($"{style.Id} floor {piece.Id}"))
                {
                    Problem(stylePath, $"The floor piece '{piece.Id}' of the style '{style.Id}' stands {piece.Proud} voxels up, and feet go through what is higher than {high}. Make it flatter, or stand it there as a prop.");
                }
            }
        }
    }

    /// <summary>
    /// What speaks against pieces of one style on an area's walls: a surface the area doesn't have, a cut deeper than its
    /// walls, and relief where the eyes of whoever walks along it are.
    /// </summary>
    private static IEnumerable<string> Against(Definition area, AreaVoxels voxels, VoxelDressing dressing, Definition surfaceSet, IEnumerable<VoxelPiece> pieces, VoxelStyle style)
    {
        // From the wall as it is without relief, a body's middle keeps its radius away; the eye is there.
        double radius = area.Json.TryGetProperty("continuous", out JsonElement continuous)
            ? continuous.TryGetProperty("body_radius", out JsonElement wide) ? wide.GetDouble() : 0.4
            : 0.5 - (voxels.WallThickness / (double)voxels.Resolution);
        int clear = Math.Max(1, (int)(radius * voxels.Resolution / dressing.Scale) - 1);
        int thickest = (voxels.WallThickness + (voxels.Resolution / 2) - 1) / dressing.Scale;
        string of = style.Id.Length == 0 ? "" : $" of the style '{style.Id}'";
        HashSet<string> told = SurfacesOf(surfaceSet);
        foreach (VoxelPiece piece in pieces)
        {
            foreach (string surface in SurfacesOf(piece, style).Where(name => name != VoxelKit.Main && told.Add(name)))
            {
                yield return $"The piece '{piece.Id}'{of} is made of '{surface}', which is no surface of this area's {surfaceSet.QualifiedId}.";
            }

            if (piece.Cut > thickest)
            {
                yield return $"The piece '{piece.Id}'{of} is cut {piece.Cut} voxels into the wall, and no wall here holds more than {thickest}. Make it shallower, or \"wall_thickness\" larger.";
            }

            if (piece.Proud > clear)
            {
                yield return $"The piece '{piece.Id}'{of} stands {piece.Proud} voxels out of the wall, and whoever walks along it here sees from {clear + 1} away. Make it flatter, or stand it there as a prop.";
            }
        }
    }

    /// <summary>The style of the wall that an area's own piece is on.</summary>
    private static VoxelStyle StyleAt(VoxelDressing dressing, VoxelPlacedPiece placed, VoxelKit kit) =>
        dressing.WallAt(placed.X, placed.Y, placed.Side)?.Wall.Style ?? kit.Bare;

    /// <summary>
    /// The lights that the pieces on an area's walls, floors and ceilings and its voxel props give. One whose piece or prop
    /// was shot away, or whose wall is no longer the one the area's data wrote, is gone.
    /// </summary>
    public static IEnumerable<PlaceLightDef> LightsOf(CampaignRunner runner, Definition area) =>
        PieceLightsOf(runner, area).Concat(VoxelPropLamps.LightsOf(runner, area));

    private static IEnumerable<PlaceLightDef> PieceLightsOf(CampaignRunner runner, Definition area)
    {
        if (!area.Json.TryGetProperty("voxels", out _))
        {
            yield break;
        }

        VoxelDressing? dressing = VoxelDressing.Read(runner.Rules, runner.State, area);
        if (dressing is null)
        {
            yield break;
        }

        AreaMap written = runner.Grid.Map(area);
        AreaMap map = runner.Grid.PlayerMap(area);
        Definition? fallbackKit = VoxelAreaResolver.KitDefinitionsOf(runner.Rules, area).FirstOrDefault().Kit;
        Dictionary<(int X, int Y, int Z), string?>? cuts = runner.State.Features.VoxelEdits.GetValueOrDefault(area.QualifiedId);
        Dictionary<(int X, int Y, int Z), string?>? falls = runner.State.Features.VoxelFalls.GetValueOrDefault(area.QualifiedId);
        double cell = dressing.Voxels.Resolution;
        foreach (VoxelLamp lamp in dressing.Lamps)
        {
            // An area's voxels are counted x east, y up and z south; Tales has x east, y south and z up.
            VoxelPieceLight light = lamp.Light;
            yield return new PlaceLightDef(
                lamp.Id,
                new SpatialVec3(lamp.From.X / cell, lamp.From.Z / cell, lamp.From.Y / cell),
                light.Color,
                light.Intensity,
                light.Range,
                StartsOn: true,
                light.WhenPath,
                light.Mode,
                light.Speed,
                light.MinIntensity,
                light.Beam with { Aim = new SpatialVec3(lamp.Aim.X, lamp.Aim.Z, lamp.Aim.Y) })
            {
                WhenOf = light.Source ?? fallbackKit,
                Gone = IsShotOut(lamp, cuts, falls)
                    || (lamp.Wall is (int x, int y, Facing side) && VoxelDressing.IsChanged(map, written, x, y, side)),
            };
        }
    }

    /// <summary>
    /// Has what still stands of the lamps that were shot out go dark, as each says under <c>light.spent</c>. What was cut,
    /// scorched or written since stays as it is.
    /// </summary>
    public static void PutOut(CampaignRunner runner, Definition area)
    {
        FeatureState features = runner.State.Features;
        Dictionary<(int X, int Y, int Z), string?>? edits = features.VoxelEdits.GetValueOrDefault(area.QualifiedId);
        Dictionary<(int X, int Y, int Z), string?>? falls = features.VoxelFalls.GetValueOrDefault(area.QualifiedId);
        if (edits is null && falls is null)
        {
            return;
        }

        VoxelDressing? dressing = VoxelDressing.Read(runner.Rules, runner.State, area);
        IEnumerable<((int X, int Y, int Z) At, string Surface)> ofPieces = dressing is null
            ? []
            : dressing.Lamps.Where(lamp => lamp.Light.Spent.Count > 0 && IsShotOut(lamp, edits, falls)).SelectMany(dressing.SpentBy);
        List<(int X, int Y, int Z)> written = features.WrittenIn(area.QualifiedId);
        int before = written.Count;
        foreach (((int X, int Y, int Z) at, string surface) in ofPieces.Concat(VoxelPropLamps.SpentIn(runner, area)))
        {
            if (falls?.ContainsKey(at) == true)
            {
                continue;
            }

            // What a blast takes counts as fallen, so an area may have no cuts yet.
            edits ??= features.VoxelEdits[area.QualifiedId] = [];
            if (edits.TryAdd(at, surface))
            {
                written.Add(at);
            }
        }

        if (written.Count > before)
        {
            features.VoxelEditRevision++;
            features.PresentationRevision++;
        }
    }

    /// <summary>Whether the voxel that a lamp shines from was cut away or fell.</summary>
    private static bool IsShotOut(VoxelLamp lamp, Dictionary<(int X, int Y, int Z), string?>? cuts, Dictionary<(int X, int Y, int Z), string?>? falls) =>
        IsGone(lamp.Voxel, cuts, falls);

    /// <summary>Whether what the area's data has at a voxel was cut away or fell.</summary>
    internal static bool IsGone((int X, int Y, int Z) at, Dictionary<(int X, int Y, int Z), string?>? cuts, Dictionary<(int X, int Y, int Z), string?>? falls) =>
        (cuts is not null && cuts.TryGetValue(at, out string? now) && now is null) || falls?.ContainsKey(at) == true;

    /// <summary>What a script tells to have a wall piece of an area show <paramref name="piece"/> can't be done for, or null when it can.</summary>
    public static string? ProblemWithPiece(RuleSet rules, Definition area, string id, string? piece)
    {
        List<string> ids = area.Json.TryGetProperty("voxels", out JsonElement voxels)
            ? Each(voxels, "pieces", "$.voxels").Select(entry => entry.Item.GetProperty("id").GetString()!).ToList()
            : [];
        if (!ids.Contains(id, StringComparer.Ordinal))
        {
            return $"'{id}' is not one of {area.QualifiedId}'s voxels.pieces{(ids.Count == 0 ? ", which has none" : $" ({Listed(ids)})")}.";
        }

        if (piece is null)
        {
            return null;
        }

        VoxelKit? kit = VoxelAreaResolver.EffectiveKitOf(rules, area);
        if (kit is null)
        {
            return $"'{area.QualifiedId}' has no voxel kit.";
        }

        List<(string Path, Definition Kit)> kitDefs = VoxelAreaResolver.KitDefinitionsOf(rules, area);
        string kitLabel = kitDefs.Count == 1 ? kitDefs[0].Kit.QualifiedId : string.Join(", ", kitDefs.Select(k => k.Kit.QualifiedId));
        if (!kit.Pieces.TryGetValue(piece, out VoxelPiece? drawn))
        {
            return $"'{piece}' is not a piece of {kitLabel}, which has {Listed(kit.Pieces.Keys)}.";
        }

        VoxelDressing dressing = VoxelDressing.Read(rules, area)!;
        VoxelPlacedPiece placed = dressing.Voxels.Pieces.First(one => one.Id == id);
        return dressing.NoRoomFor(placed, drawn)?.Why
            ?? Against(area, dressing.Voxels, dressing, VoxelAreaResolver.SurfaceSetOf(rules, area)!, [drawn], StyleAt(dressing, placed, kit)).FirstOrDefault();
    }

    private static void CheckPlaced(JsonElement voxels, AreaMap map, VoxelKit kit, string kitLabel, Action<string, string> problem)
    {
        HashSet<string> ids = new(StringComparer.Ordinal);
        foreach ((JsonElement placed, string path) in Each(voxels, "pieces", "$.voxels"))
        {
            if (!ids.Add(placed.GetProperty("id").GetString()!))
            {
                problem($"{path}.id", $"Another piece of this area is called '{placed.GetProperty("id").GetString()}'.");
            }

            string piece = placed.GetProperty("piece").GetString()!;
            if (!kit.Pieces.TryGetValue(piece, out VoxelPiece? drawn))
            {
                problem($"{path}.piece", $"'{piece}' is not a piece of {kitLabel}, which has {Listed(kit.Pieces.Keys)}.");
            }
            else if (placed.TryGetProperty("on_break", out _) && !drawn.Materials.Any())
            {
                problem($"{path}.on_break", $"The piece '{piece}' only cuts into the wall, so there is nothing of it to break.");
            }

            JsonElement at = placed.GetProperty("at");
            (int x, int y) = (at[0].GetInt32(), at[1].GetInt32());
            Facings.TryParse(placed.GetProperty("wall").GetString()!, out Facing side);
            if (!map.Contains(x, y))
            {
                problem($"{path}.at", $"[{x}, {y}] is outside the map, which is {map.Width} by {map.Height}.");
            }
            else if (map.EdgeOf(x, y, side) is Edge.Open or Edge.Door)
            {
                problem($"{path}.wall", $"The cell [{x}, {y}] has no wall to the {Facings.Name(side)}{(map.EdgeOf(x, y, side) == Edge.Door ? ", but a door" : "")}.");
            }
        }
    }

    /// <summary>Checks that no ceiling piece hangs down to the eyes of whoever stands under it, who would look into it.</summary>
    private static void CheckHeadroom(Definition area, AreaVoxels read, VoxelDressing dressing, Func<string, string> pathOf, Action<string, string> problem)
    {
        double eyes = (ContinuousAreaConfig.IsContinuous(area) ? ContinuousAreaConfig.Read(area).EyeHeight : read.EyeHeightInCells) * read.Resolution;
        HashSet<(string, string)> told = [];
        foreach (VoxelLaid laid in dressing.Laid)
        {
            if (laid.Wall is not null || laid.Face.Out.Y > 0)
            {
                continue;
            }

            (int x, int y) = (laid.Face.Corner.X / read.Resolution, laid.Face.Corner.Z / read.Resolution);
            VoxelProfile cell = read.At(x, y);
            double over = (cell.Ceiling - Math.Max(cell.FloorAt(0.5, 0.5), Math.Max(cell.FloorAt(0, 0), cell.FloorAt(1, 1))) - (laid.Piece.Proud * dressing.Scale)) / dressing.Scale;
            double eyesUp = eyes / dressing.Scale;
            if (over < eyesUp + 1 && told.Add((laid.Style.Id, laid.Piece.Id)))
            {
                problem(
                    pathOf(laid.Style.Id),
                    $"The ceiling piece '{laid.Piece.Id}' of the style '{laid.Style.Id}' hangs {laid.Piece.Proud} voxels down over the cell [{x}, {y}], to {over:0.#} above its floor, and whoever stands there sees from {eyesUp:0.#}. Make it flatter, or give low ceilings a style of their own.");
            }
        }
    }

    /// <summary>Everything of a style that goes on walls.</summary>
    private static IEnumerable<VoxelPiece> PiecesOf(VoxelStyle style) =>
        style.Bands.Select(band => band.Piece)
            .Concat(style.Panels.Select(panel => panel.Piece))
            .Concat(style.Inserts.Select(insert => insert.Piece))
            .Concat(new[] { style.Rib, style.Post, style.Edge, style.DoorFrame, style.DoorLip, style.DoorLeaf }.OfType<VoxelPiece>())
            .Distinct();

    private static IEnumerable<VoxelPiece> TilesOf(VoxelTiles? tiles) =>
        tiles is null ? [] : tiles.Pieces.Values.SelectMany(choices => choices.Select(tile => tile.Piece)).Distinct();

    private static IEnumerable<string> SurfacesOf(VoxelPiece piece, VoxelStyle style) =>
        piece.Materials.Select(material => style.Surface(material, VoxelKit.Main)).Distinct(StringComparer.Ordinal);

    private static HashSet<string> SurfacesOf(Definition set) =>
        set.Json.GetProperty("surfaces").EnumerateObject().Select(surface => surface.Name).ToHashSet(StringComparer.Ordinal);

    private static IEnumerable<(JsonElement Item, string Path)> Each(JsonElement json, string field, string path) =>
        json.TryGetProperty(field, out JsonElement list) ? list.EnumerateArray().Select((item, index) => (item, $"{path}.{field}[{index}]")) : [];

    private static string Listed(IEnumerable<string> names) => string.Join(", ", names.Order(StringComparer.Ordinal));

    private static int Integer(JsonElement json, string field, int fallback) =>
        json.TryGetProperty(field, out JsonElement value) ? value.GetInt32() : fallback;
}
