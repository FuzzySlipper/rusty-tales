using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;
using RustyTales.Sdk.Presentation;

namespace RustyTales.Core.Domains;

/// <summary>
/// Voxel areas: the <c>voxels</c> area renderer kind, the <c>surface_set</c>
/// definitions its faces are textured from, and the checks that an area's
/// <c>voxels</c> block fits its map and its surface set. The voxels are
/// presentation over the logical grid; nothing here changes where the party
/// may go.
/// </summary>
public sealed class VoxelDomain : ITalesDomain
{
    /// <summary>The area renderer kind.</summary>
    public const string Kind = "voxels";

    /// <summary>Kilograms in a cubic metre of a surface that says nothing: light rubble, which floats.</summary>
    public const float DefaultDensity = 700f;

    /// <summary>Optional wall-attachment support metadata shared by wall-mounted interactables, lights, and tactical bodies.</summary>
    public static ObjectKind WallMountFieldKind { get; } = new(
    [
        new("at", new ListKind(new IntegerKind(), 2), true, "Open cell [x, y] the wall-mounted entity sits inside."),
        new("wall_cell", new ListKind(new IntegerKind(), 2), true, "Adjacent supporting wall cell [wx, wy] behind the mounted face."),
        new("face", new EnumKind(["north", "east", "south", "west"]), true, "Wall side of cell `at` the entity is mounted against (\"north\", \"east\", \"south\", or \"west\")."),
    ]);

    /// <summary>How the voxels of a surface differ from each other.</summary>
    private static readonly ObjectKind TonesKind = new(
    [
        new("cube", new NumberKind(), false, "How far tone varies from voxel to voxel, 0 to 1. Defaults to 0.12."),
        new("patch", new NumberKind(), false, "How far it varies between patches of a few voxels. Defaults to 0.1."),
        new("patch_size", new ListKind(new IntegerKind(), 2), false, "[width, height] of a patch in voxels. Defaults to [3, 1]."),
        new("stretch", new NumberKind(), false, "How far it varies over whole stretches. Defaults to 0.2."),
        new("stretch_size", new NumberKind(), false, "How long a stretch is in voxels. Defaults to 40."),
        new("grain", new NumberKind(), false, "How far it varies inside a voxel, seen from close by. Defaults to 0.1."),
        new("dark", new TextKind(), false, "What dark voxels lean to. Defaults to a cool white, #e6e8f4."),
        new("light", new TextKind(), false, "What light voxels lean to. Defaults to a warm white, #fff6e4."),
        new("grime", new TextKind(), false, "What gathers in corners. Defaults to #1c1712."),
        new("grime_amount", new NumberKind(), false, "How much of it, 0 to 1. Defaults to 0.55. Corners are dark only in an area with \"vertex_occlusion\"."),
        new("odd", new TextKind(), false, "The colour of single odd voxels: rust, moss, ore."),
        new("odd_share", new NumberKind(), false, "The share of the voxels that are odd, 0 to 1. Defaults to 0."),
        new("odd_clump", new NumberKind(), false, "How far they keep together, 0 (scattered) to 1 (in patches). Defaults to 1."),
        new("flicker", new NumberKind(), false, "How far a glow wavers from voxel to voxel, 0 to 1. Defaults to 0."),
        new("flicker_speed", new NumberKind(), false, "How fast it wavers. Defaults to 1."),
    ]);

    public static DefinitionType SurfaceSet { get; } = new(
        "surface_set",
        "Named surfaces a voxel area's faces or a terrain's grounds are textured with: each a picture repeated across the faces it covers, at a size in metres, with a tint, roughness and glow. "
        + "An area's \"voxels\" block names a surface set and which of its surfaces its walls, floors, ceilings and doors wear; a \"terrain\" block names one for its grounds. "
        + "Keep surface sets in an art module so several campaigns can share them.",
        [
            SurfaceRelief.SetField,
            new("surfaces", new MapKind(new TextKind(), new ObjectKind(
            [
                new("texture", new ReferenceKind("asset", "surface"), true, "The picture repeated across the surface (a surface slot: an image that tiles)."),
                new("normal", new ReferenceKind("asset", "surface"), false, "Optional tangent-space normal map image asset (surface slot, loaded linear)."),
                new("normal_scale", new NumberKind(), false, "Optional normal-map intensity (>= 0; defaults to 1)."),
                new("density", new NumberKind(), false, $"What a cubic metre of it weighs in kilograms, for pieces broken off a breakable area: a crate's boards 300, brick 1800, steel plate 7800. Pieces lighter than water, 1000, float in an area's flows.water. Defaults to {DefaultDensity}."),
                .. Flows.SurfaceMatter.Fields,
                SurfaceSounds.Field,
                new("bump_strength", new NumberKind(), false, "Optional alias for normal_scale (>= 0; defaults to 1)."),
                new("projection", new EnumKind(["planar", "triplanar"]), false, "UV projection mode: \"planar\" (default) or \"triplanar\" (box-projects from X/Y/Z planes by surface normal so steep terrain cliffs don't stretch planar UVs)."),
                new("triplanar_sharpness", new NumberKind(), false, "Triplanar plane-blend exponent (>= 1; defaults to 4 when projection is \"triplanar\"). Higher values sharpen axis-plane transitions."),
                new("size", new ListKind(new NumberKind(), 2), false, "[width, height] in metres one repeat of the texture covers. Defaults to [1, 1]."),
                new("color", new TextKind(), false, "#rgb or #rrggbb the texture is multiplied by. Defaults to white."),
                new("roughness", new NumberKind(), false, "From 0 (polished) to 1 (matte). Defaults to 0.9."),
                new("alpha", new NumberKind(), false, "Optional opacity from 0 (fully transparent) to 1 (opaque; default 1). Values below 1 enable alpha-blended rendering and treat the surface as clear (non-occluding, water visible behind it)."),
                new("clear", new BooleanKind(), false, "Whether the surface can be seen through, such as window glass (default false). Marks its voxel slots non-occluding (ConfigureMaterialOcclusion) and exposes water standing behind it (PlaceWater ClearSlots)."),
                new("glow", new TextKind(), false, "#rgb or #rrggbb light the surface gives off itself, unlit by anything. Defaults to none."),
                new("glow_strength", new NumberKind(), false, "How bright \"glow\" is, 1 as the screen shows the colour and more for what lights up. Defaults to 1. Only with \"tones\"."),
                new("glow_picture", new BooleanKind(), false, "Whether the texture glows in its own colours, times \"glow\": a screen, a lamp's glass. Defaults to false. Only with \"tones\"."),
                new("metalness", new NumberKind(), false, "From 0 (paint, stone, wood) to 1 (bare metal). Defaults to 0. Only with \"tones\"."),
                new("tones", TonesKind, false, "Gives every voxel of the surface a tone of its own, so that a wall reads as cubes though its texture is quiet, and gathers grime in its corners. Colours here and the surface's own are as a screen shows them. {} takes every default."),
                SurfaceRelief.SurfaceField,
                new("worn", new TextKind(), false, "Another surface of this set that outer edges of this one wear to here and there, where a voxel is open on two sides."),
                new("surface_mode", new EnumKind(AreaVoxels.SurfaceModeNames), false, "Optional per-surface voxel surfacing mode override: \"greedy_cubes\", \"dual_contouring\", or \"marching_cubes\". Lets one area mix crisp cube masonry with organic dual-contoured rock."),
                new("placement", new EnumKind(AreaVoxels.VertexPlacementNames), false, "For reconstructed voxel surfaces (dual_contouring / marching_cubes): how each surface cell places its vertex — \"sharp\" (default: keeps corners and edges), \"smooth\" (rounded/organic), or \"blocky\" (snapped to voxel faces)."),
                new("crease_angle", new NumberKind(), false, "For reconstructed voxel surfaces: dihedral angle in degrees (0..180, default 180) beyond which faces shade flat; 0 shades every facet flat, 180 everything smooth."),
                new("vertex_roughness", new NumberKind(), false, "For reconstructed voxel surfaces: deterministic per-cell vertex displacement (0..0.5, default 0) for natural rocky/organic irregularity."),
            ])), true, "The surfaces by name."),
        ],
        """{ "type": "surface_set", "id": "crypt_stone", "reliefs": { "plate": { "picture": ["######", "#....#", "#....#", "######"], "border": 2, "wear": 0.2 } }, "surfaces": { "stone": { "texture": "crypt_wall", "size": [1.5, 1.5], "relief": "plate" }, "flags": { "texture": "crypt_floor", "size": [1, 1], "roughness": 0.8 }, "oak": { "texture": "crypt_door", "size": [1.5, 2.25], "color": "#d8c8b0" } } }""")
    {
        Blocks = ["reliefs", "surfaces"],
    };

    /// <summary>One voxel prop box ([min, max], optional surface, optional repeat); shared by <c>area.voxels.prop_shapes</c> and <c>prop_set.props.*.shapes</c>.</summary>
    internal static readonly ObjectKind PropBoxFieldKind = new(
    [
        new("min", new ListKind(new NumberKind(), 3), true, "The box's low corner [east, south, up] in cells' widths from the middle of the prop's cell at its floor. For a prop that hangs from the ceiling, up counts down from there."),
        new("max", new ListKind(new NumberKind(), 3), true, "The box's high corner [east, south, up]."),
        new("surface", new TextKind(), false, "The surface it is made of. Without one the box is cut out of those before it."),
        new("repeat", new ObjectKind(
        [
            new("by", new ListKind(new NumberKind(), 3), true, "The step [east, south, up] from each box to the next, in cells' widths."),
            new("times", new IntegerKind(), true, "How many boxes there are, with the first."),
        ]), false, "Stands the box more than once: a ladder's rungs, a crate's slats."),
    ]);

    private static readonly Lazy<DefinitionType> LazyPropSet = new(CreatePropSet);

    /// <summary>Reusable tagged prop catalog supporting voxel shapes, breakable cube objects, and static .glb meshes.</summary>
    public static DefinitionType PropSet => LazyPropSet.Value;

    private static DefinitionType CreatePropSet() => new(
        "prop_set",
        "A reusable catalog of tagged props shared across procedural generators (place_props) and hand-authored voxel areas (area.voxels.prop_sets). "
        + "Each prop entry carries non-exclusive room/theme tags, placement rules (anchor, footprint, clearance, spacing, weight, yaw), and one of three backing forms: "
        + "shapes (area-baked voxel boxes + optional light), object (breakable .cubeobject furniture), or mesh (static non-breakable .glb mesh). "
        + "Supports single or multi-parent extends, merging props entry-by-entry.",
        [
            new("name", new TextKind(), false, "Optional display name for this prop catalog."),
            new("surfaces", new ReferenceKind("surface_set"), false, "Optional default surface_set whose surface names shapes boxes and cube_object material remaps are validated against."),
            new("props", new MapKind(new TextKind(), new ObjectKind(
            [
                new("name", new TextKind(), false, "Optional display name for this prop."),
                new("tags", new ListKind(new TextKind()), false, "Non-exclusive room/theme tags (valid IDs; defaults to [\"universal\"]). \"universal\" matches any room."),
                new("breakable", new BooleanKind(), false, "Whether shots, blasts, and fire can break this prop (default true for shapes/object; ignored on static mesh props)."),
                new("anchor", new EnumKind(Campaigns.PropSet.AnchorNames), false, "Placement anchor rule: \"floor\" (default), \"wall\", \"corner\", \"alcove\", or \"ceiling\"."),
                new("footprint", new ListKind(new IntegerKind(), 2), false, "[width, depth] footprint in map cells (both >= 1; default [1, 1])."),
                new("clearance", new IntegerKind(), false, "Minimum open cell margin around the footprint (>= 0; default 0)."),
                new("spacing", new IntegerKind(), false, "Minimum distance in cells from other placed props (>= 0; default 0)."),
                new("weight", new NumberKind(), false, "Relative draw weight for place_props (> 0; default 1)."),
                new("yaw", new EnumKind(Campaigns.PropSet.YawModes), false, "Orientation rule for place_props: \"quarter\" (default for floor/ceiling: 0/90/180/270), \"wall\" (default for wall/corner/alcove: faces outward from wall), or \"any\" (arbitrary angle for object/mesh)."),
                new("on_break", new ReferenceKind("event"), false, "Optional event run once when more than half of a shapes or cube_object prop is broken."),
                new("shapes", new ListKind(PropBoxFieldKind), false, "Area-baked voxel box shapes (same format as area.voxels.prop_shapes). Give exactly one of shapes, object, or mesh."),
                new("light", VoxelKitDomain.PropLightKind, false, "Optional light emitted by a shapes-backed prop (same format as area.voxels.prop_lights). Only valid with shapes."),
                new("object", new ReferenceKind("asset", "cube_object"), false, "Breakable .cubeobject furniture asset (media: \"cube_object\"). Give exactly one of shapes, object, or mesh."),
                new("materials", new MapKind(new TextKind(), new TextKind()), false, "Optional surface remap from .cubeobject surface names to area surface_set names. Only valid with object."),
                new("loose", new BooleanKind(), false, "If true, a cube_object prop starts awake/unheld instead of sleeping (default false). Only valid with object."),
                new("mesh", new ReferenceKind("asset", "mesh"), false, "Static non-breakable .glb mesh asset (media: \"mesh\"). Give exactly one of shapes, object, or mesh."),
                new("solid", new BooleanKind(), false, "Whether a static mesh prop blocks movement and shots in the spatial collision session (default true; set false for decorative pass-through props). Only valid with mesh."),
                new("collider", new ListKind(new NumberKind(), 3), false, "Optional [width, depth, height] solid collider box in cells (before scale; default [0.6, 0.6, 0.8]) for static mesh props. Only valid with mesh."),
                new("offset", new ListKind(new NumberKind(), 3), false, "Optional local [east, south, up] offset in world units for object or mesh props (default [0, 0, 0])."),
                new("scale", new NumberKind(), false, "Optional uniform scale multiplier (> 0; default 1) for object or mesh props."),
            ])), true, "The catalog's props, keyed by prop ID."),
        ],
        """{ "type": "prop_set", "id": "dungeon_props", "surfaces": "crypt_stone", "props": { "crate": { "tags": ["universal"], "anchor": "floor", "spacing": 1, "weight": 2, "object": "crate_cube" }, "sconce": { "tags": ["crypt", "hall"], "anchor": "wall", "shapes": [{ "min": [-0.15, -0.5, 0.3], "max": [0.15, -0.3, 0.7], "surface": "oak" }] }, "statue": { "tags": ["crypt"], "anchor": "alcove", "mesh": "gargoyle_glb", "scale": 1.0 } } }""")
    {
        Blocks = ["props"],
    };

    public string Id => "voxels";

    public string Description => "Voxel areas: the voxels area renderer kind and the surface sets its faces are textured with.";

    /// <summary>How often one box of a prop may stand: more would be a mistake in the data.</summary>
    private const int MostRepeats = 64;

    public void Register(DomainRegistration domain)
    {
        domain.DefinitionType(SurfaceSet);
        domain.DefinitionType(PropSet);
        domain.ReadCheck("surface_set", null, "surface_set.surface", CheckSurfaceSet);
        domain.SetCheck("prop_set", CheckPropSets);
        domain.SetCheck("area.voxels", CheckAreas);
        domain.SetCheck("surface_set.sounds", CheckSounds);
        domain.ClockStep(new ClockStep(ClockPhase.Events, "voxels.props", (context, _) => BreakProps(CampaignContext.Of(context))));
        domain.RendererKind(new RendererKind(
            Kind,
            RendererSubject.Area,
            "The area built from voxels over its edge-wall \"map\" and its \"voxels\" block: thick walls on the map's edges, doors and arches, "
            + "floors and ceilings at each cell's height (raised, sloped, diagonal or solid rock, from \"voxels.profiles\"), "
            + "faced with the surfaces of a \"surface_set\" (walls on the sides, floors on top, ceilings beneath), lit and shadowed by the area's lights. "
            + "No ceiling under a \"sky\". The camera and figures stand on each cell's floor."));
    }

    /// <summary>Runs the events of the props and wall pieces the host saw break since the last step, each once.</summary>
    private static void BreakProps(CampaignContext context)
    {
        FeatureState features = context.Campaign.Features;
        if (features.PropsToBreak.Count == 0)
        {
            return;
        }

        (Definition Area, string List, int Index)[] broken = [.. features.PropsToBreak];
        features.PropsToBreak.Clear();
        foreach ((Definition area, string list, int index) in broken)
        {
            JsonElement voxelsJson = area.Json.GetProperty("voxels");
            JsonElement entry = voxelsJson.GetProperty(list)[index];
            PropSetEntry? propEntry = list == "props"
                && entry.TryGetProperty("prop", out JsonElement propNameEl)
                && propNameEl.ValueKind == JsonValueKind.String
                ? ResolveAreaPropEntry(context.Rules, area, voxelsJson, entry, index, propNameEl.GetString()!)
                : null;

            string? explicitId = entry.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(idEl.GetString())
                ? idEl.GetString()!.Trim()
                : null;
            string key;
            if (explicitId is not null)
            {
                key = BoardObjects.KeyOf(area.QualifiedId, explicitId);
            }
            else if (list == "objects")
            {
                string rawAsset = entry.GetProperty("object").GetString()!;
                string assetId = context.Rules.TryReference(area, $"$.voxels.objects[{index}].object")?.QualifiedId ?? rawAsset;
                key = BoardObjects.KeyOf(area.QualifiedId, $"{assetId}@{index}");
            }
            else if (list == "props" && propEntry is { Backing: PropBackingKind.CubeObject })
            {
                key = BoardObjects.KeyOf(area.QualifiedId, $"{propEntry.Id}@{index}");
            }
            else
            {
                JsonElement at = entry.GetProperty("at");
                bool hangs = (entry.OptionalText("anchor") ?? (propEntry?.Anchor == "ceiling" ? "ceiling" : "floor")) == "ceiling";
                key = AreaVoxels.PropBreakKey(area.QualifiedId, null, at[0].GetInt32(), at[1].GetInt32(), hangs);
            }

            Definition? onBreak = context.Rules.TryReference(area, $"$.voxels.{list}[{index}].on_break");
            if (onBreak is null && propEntry?.OnBreakEventId is string inheritedEventId)
            {
                onBreak = context.Rules.Find(DefinitionTypes.Event, inheritedEventId, out _);
            }

            if (features.BrokenProps.Add(key) && onBreak is not null)
            {
                context.RunChain(onBreak);
            }
        }
    }

    private static PropSetEntry? ResolveAreaPropEntry(IDefinitionLookup definitions, Definition area, JsonElement voxels, JsonElement prop, int propIndex, string propId)
    {
        if (prop.TryGetProperty("set", out _) && definitions.TryReferenceValue(area, $"$.voxels.props[{propIndex}].set") is Definition explicitSet)
        {
            return Campaigns.PropSet.Read(definitions, explicitSet).Props.GetValueOrDefault(propId);
        }

        if (voxels.TryGetProperty("prop_sets", out JsonElement propSetsEl) && propSetsEl.ValueKind == JsonValueKind.Array)
        {
            List<Definition> sets = [];
            for (int i = 0; i < propSetsEl.GetArrayLength(); i++)
            {
                if (definitions.TryReferenceValue(area, $"$.voxels.prop_sets[{i}]") is Definition setDef)
                {
                    sets.Add(setDef);
                }
            }

            if (sets.Count > 0)
            {
                return Campaigns.PropSet.Compose(definitions, sets).GetValueOrDefault(propId);
            }
        }

        return null;
    }

    private static void CheckPropSets(IDefinitionLookup definitions, Action<ModuleDiagnostic> report)
    {
        foreach (Definition propSet in definitions.OfType("prop_set").Cast<Definition>())
        {
            void Problem(string path, string message)
            {
                (string module, string file, string jsonPath) = propSet.DiagnosticLocation(path);
                report(new ModuleDiagnostic("prop_set", message, module, file, jsonPath));
            }

            HashSet<string>? setSurfaces = null;
            string? surfacesId = null;
            if (propSet.Json.TryGetProperty("surfaces", out _) && definitions.TryReferenceValue(propSet, "$.surfaces") is Definition surfaceSet)
            {
                surfacesId = surfaceSet.QualifiedId;
                setSurfaces = surfaceSet.Json.GetProperty("surfaces").EnumerateObject().Select(s => s.Name).ToHashSet(StringComparer.Ordinal);
            }

            JsonElement props = propSet.Json.GetProperty("props");
            foreach (JsonProperty entry in props.EnumerateObject())
            {
                string path = $"$.props.{entry.Name}";
                JsonElement val = entry.Value;

                bool hasShapes = val.TryGetProperty("shapes", out JsonElement shapesEl);
                bool hasObject = val.TryGetProperty("object", out _);
                bool hasMesh = val.TryGetProperty("mesh", out _);
                int backingCount = (hasShapes ? 1 : 0) + (hasObject ? 1 : 0) + (hasMesh ? 1 : 0);
                if (backingCount != 1)
                {
                    Problem(path, $"Prop '{entry.Name}' must declare exactly one backing form: \"shapes\", \"object\" (cube_object asset), or \"mesh\" (.glb asset).");
                    continue;
                }

                if (val.TryGetProperty("tags", out JsonElement tagsEl))
                {
                    int ti = 0;
                    foreach (JsonElement tag in tagsEl.EnumerateArray())
                    {
                        string t = tag.GetString()!;
                        if (!DefinitionIds.IsValid(t))
                        {
                            Problem($"{path}.tags[{ti}]", $"'{t}' is not a valid tag ID ({DefinitionIds.FormatDescription}).");
                        }

                        ti++;
                    }
                }

                if (val.TryGetProperty("footprint", out JsonElement fpEl) && (fpEl[0].GetInt32() < 1 || fpEl[1].GetInt32() < 1))
                {
                    Problem($"{path}.footprint", "footprint is [width, depth] in cells, both at least 1.");
                }

                if (val.TryGetProperty("clearance", out JsonElement clEl) && clEl.GetInt32() < 0)
                {
                    Problem($"{path}.clearance", "clearance must be 0 or more.");
                }

                if (val.TryGetProperty("spacing", out JsonElement spEl) && spEl.GetInt32() < 0)
                {
                    Problem($"{path}.spacing", "spacing must be 0 or more.");
                }

                if (val.TryGetProperty("weight", out JsonElement wEl) && wEl.GetDouble() <= 0)
                {
                    Problem($"{path}.weight", "weight must be greater than 0.");
                }

                if (val.TryGetProperty("scale", out JsonElement scEl))
                {
                    if (hasShapes)
                    {
                        Problem($"{path}.scale", "scale applies only to \"object\" or \"mesh\" props, not \"shapes\".");
                    }
                    else if (scEl.GetDouble() <= 0)
                    {
                        Problem($"{path}.scale", "scale must be greater than 0.");
                    }
                }

                if (val.TryGetProperty("offset", out _) && hasShapes)
                {
                    Problem($"{path}.offset", "offset applies only to \"object\" or \"mesh\" props; adjust box coordinates in \"shapes\" directly.");
                }

                if (val.TryGetProperty("light", out JsonElement lightEl))
                {
                    if (!hasShapes)
                    {
                        Problem($"{path}.light", "\"light\" is only supported on \"shapes\" props (cube_object assets carry their own lamps).");
                    }
                    else
                    {
                        string lightPath = $"{path}.light";
                        MeshKitDomain.CheckPieceLight(lightEl, lightPath, Problem);
                        if (lightEl.TryGetProperty("spent", out JsonElement spentEl))
                        {
                            HashSet<string> made = shapesEl.EnumerateArray()
                                .Select(box => box.OptionalText("surface")).OfType<string>().ToHashSet(StringComparer.Ordinal);
                            foreach (JsonProperty spent in spentEl.EnumerateObject())
                            {
                                if (setSurfaces is not null && !setSurfaces.Contains(spent.Value.GetString()!))
                                {
                                    Problem($"{lightPath}.spent.{spent.Name}", $"'{spent.Value.GetString()}' is not a surface of {surfacesId}, which has {string.Join(", ", setSurfaces.Order(StringComparer.Ordinal))}.");
                                }

                                if (!made.Contains(spent.Name))
                                {
                                    Problem($"{lightPath}.spent.{spent.Name}", $"Nothing of the shape is made of '{spent.Name}'. It has {string.Join(", ", made.Order(StringComparer.Ordinal))}.");
                                }
                            }
                        }
                    }
                }

                if (!hasObject)
                {
                    if (val.TryGetProperty("materials", out _))
                    {
                        Problem($"{path}.materials", "\"materials\" remap is only valid on \"object\" (cube_object) props.");
                    }

                    if (val.TryGetProperty("loose", out _))
                    {
                        Problem($"{path}.loose", "\"loose\" is only valid on \"object\" (cube_object) props.");
                    }
                }

                if (hasMesh && val.TryGetProperty("on_break", out _))
                {
                    Problem($"{path}.on_break", "Static \"mesh\" (.glb) props are non-breakable and do not trigger \"on_break\".");
                }

                if (!hasMesh)
                {
                    if (val.TryGetProperty("solid", out _))
                    {
                        Problem($"{path}.solid", "\"solid\" applies only to static \"mesh\" (.glb) props.");
                    }

                    if (val.TryGetProperty("collider", out _))
                    {
                        Problem($"{path}.collider", "\"collider\" applies only to static \"mesh\" (.glb) props.");
                    }
                }
                else if (val.TryGetProperty("collider", out JsonElement colEl) && colEl.EnumerateArray().Any(v => v.GetDouble() <= 0))
                {
                    Problem($"{path}.collider", "collider is [width, depth, height] in cells, all greater than 0.");
                }

                if (hasShapes)
                {
                    int boxIndex = 0;
                    foreach (JsonElement box in shapesEl.EnumerateArray())
                    {
                        string boxPath = $"{path}.shapes[{boxIndex++}]";
                        if (setSurfaces is not null && box.TryGetProperty("surface", out JsonElement boxSurf) && !setSurfaces.Contains(boxSurf.GetString()!))
                        {
                            Problem($"{boxPath}.surface", $"'{boxSurf.GetString()}' is not a surface of {surfacesId}, which has {string.Join(", ", setSurfaces.Order(StringComparer.Ordinal))}.");
                        }

                        if (box.TryGetProperty("repeat", out JsonElement repeat) && repeat.GetProperty("times").GetInt32() is < 1 or > MostRepeats)
                        {
                            Problem($"{boxPath}.repeat.times", $"times is how many boxes there are, with the first: 1 to {MostRepeats}.");
                        }
                    }
                }

                if (hasObject && setSurfaces is not null && val.TryGetProperty("materials", out JsonElement matsEl))
                {
                    foreach (JsonProperty mat in matsEl.EnumerateObject())
                    {
                        string target = mat.Value.GetString()!;
                        if (!setSurfaces.Contains(target))
                        {
                            Problem($"{path}.materials.{mat.Name}", $"'{target}' is not a surface of {surfacesId}, which has {string.Join(", ", setSurfaces.Order(StringComparer.Ordinal))}.");
                        }
                    }
                }
            }
        }
    }

    private static void CheckSurfaceSet(IDefinition definition, Action<string, string> report)
    {
        JsonElement root = ((Definition)definition).Json;
        SurfaceRelief.CheckSet(root, report);
        JsonElement surfaces = root.GetProperty("surfaces");
        foreach (JsonProperty surface in surfaces.EnumerateObject())
        {
            string path = $"$.surfaces.{surface.Name}";
            if (surface.Value.TryGetProperty("size", out JsonElement size) && size.EnumerateArray().Any(side => side.GetDouble() <= 0))
            {
                report($"{path}.size", "A surface's size is [width, height] in metres, both above 0.");
            }

            foreach (string field in new[] { "color", "glow" })
            {
                if (surface.Value.TryGetProperty(field, out JsonElement color) && !IsColor(color.GetString()!))
                {
                    report($"{path}.{field}", $"'{color.GetString()}' is not a colour; write #rgb or #rrggbb.");
                }
            }

            if (surface.Value.TryGetProperty("roughness", out JsonElement roughness) && roughness.GetDouble() is < 0 or > 1)
            {
                report($"{path}.roughness", "roughness runs from 0 (polished) to 1 (matte).");
            }

            if (surface.Value.TryGetProperty("alpha", out JsonElement alpha) && alpha.GetDouble() is < 0 or > 1)
            {
                report($"{path}.alpha", "alpha runs from 0 (fully transparent) to 1 (opaque).");
            }

            foreach (string field in new[] { "normal_scale", "bump_strength" })
            {
                if (surface.Value.TryGetProperty(field, out JsonElement ns) && ns.GetDouble() < 0)
                {
                    report($"{path}.{field}", $"{field} must be 0 or more.");
                }
            }

            if (surface.Value.TryGetProperty("density", out JsonElement density) && density.GetDouble() <= 0)
            {
                report($"{path}.density", "density is a weight in kilograms, more than 0.");
            }

            Flows.SurfaceMatter.Check(surfaces, surface.Value, path, report);
            SurfaceSounds.Check(surface.Value, path, report);
            if (surface.Value.TryGetProperty("triplanar_sharpness", out JsonElement ts) && ts.GetDouble() < 1)
            {
                report($"{path}.triplanar_sharpness", "triplanar_sharpness must be 1 or more.");
            }

            if (surface.Value.TryGetProperty("metalness", out JsonElement metalness) && metalness.GetDouble() is < 0 or > 1)
            {
                report($"{path}.metalness", "metalness runs from 0 (paint, stone, wood) to 1 (bare metal).");
            }

            if (surface.Value.TryGetProperty("glow_strength", out JsonElement strength) && strength.GetDouble() < 0)
            {
                report($"{path}.glow_strength", "glow_strength must be 0 or more.");
            }

            if (surface.Value.TryGetProperty("worn", out JsonElement worn) && !surfaces.TryGetProperty(worn.GetString()!, out _))
            {
                report($"{path}.worn", $"'{worn.GetString()}' is not a surface of this set, which has {string.Join(", ", surfaces.EnumerateObject().Select(other => other.Name).Order(StringComparer.Ordinal))}.");
            }

            if (surface.Value.TryGetProperty("tones", out JsonElement tones))
            {
                CheckTones(tones, $"{path}.tones", report);
            }
            else
            {
                foreach (string field in new[] { "metalness", "glow_strength", "glow_picture" })
                {
                    if (surface.Value.TryGetProperty(field, out _))
                    {
                        report($"{path}.{field}", $"Only a surface with \"tones\" reads \"{field}\". Add \"tones\": {{}}, or remove it.");
                    }
                }
            }

            if (surface.Value.TryGetProperty("crease_angle", out JsonElement crease) && crease.GetDouble() is < 0 or > 180)
            {
                report($"{path}.crease_angle", "crease_angle runs from 0 (every facet flat) to 180 (everything smooth).");
            }

            if (surface.Value.TryGetProperty("vertex_roughness", out JsonElement vr) && vr.GetDouble() is < 0 or > 0.5)
            {
                report($"{path}.vertex_roughness", "vertex_roughness runs from 0 (none) to 0.5 (half a voxel).");
            }
        }
    }

    private static void CheckTones(JsonElement tones, string path, Action<string, string> report)
    {
        foreach (string field in new[] { "cube", "patch", "stretch", "grain", "grime_amount", "odd_share", "odd_clump", "flicker" })
        {
            if (tones.TryGetProperty(field, out JsonElement amount) && amount.GetDouble() is < 0 or > 1)
            {
                report($"{path}.{field}", $"{field} runs from 0 to 1.");
            }
        }

        foreach (string field in new[] { "dark", "light", "grime", "odd" })
        {
            if (tones.TryGetProperty(field, out JsonElement color) && !IsColor(color.GetString()!))
            {
                report($"{path}.{field}", $"'{color.GetString()}' is not a colour; write #rgb or #rrggbb.");
            }
        }

        if (tones.TryGetProperty("patch_size", out JsonElement patch) && patch.EnumerateArray().Any(side => side.GetInt32() < 1))
        {
            report($"{path}.patch_size", "A patch's size is [width, height] in voxels, both at least 1.");
        }

        foreach (string field in new[] { "stretch_size", "flicker_speed" })
        {
            if (tones.TryGetProperty(field, out JsonElement size) && size.GetDouble() <= 0)
            {
                report($"{path}.{field}", $"{field} is above 0.");
            }
        }
    }

    private static void CheckSounds(IDefinitionLookup definitions, Action<ModuleDiagnostic> report) =>
        SurfaceSounds.CheckHits(definitions, (set, path, message) =>
        {
            (string module, string file, string jsonPath) = set.DiagnosticLocation(path);
            report(new ModuleDiagnostic("surface_set.sounds", message, module, file, jsonPath));
        });

    private static void CheckAreas(IDefinitionLookup definitions, Action<ModuleDiagnostic> report)
    {
        foreach (Definition area in definitions.OfType("area").Cast<Definition>())
        {
            bool voxelArea = area.Json.TryGetProperty("renderer", out JsonElement renderer) && renderer.GetString() == Kind;
            bool hasVoxels = area.Json.TryGetProperty("voxels", out JsonElement voxels);
            if (!voxelArea && !hasVoxels)
            {
                continue;
            }

            void Problem(string path, string message)
            {
                (string module, string file, string jsonPath) = area.DiagnosticLocation(path);
                report(new ModuleDiagnostic("area.voxels", message, module, file, jsonPath));
            }

            if (!hasVoxels)
            {
                Problem("$.renderer", "The voxels renderer builds the area from its \"voxels\" block, and this area has none. Add one (`tales schema area` shows it), or use \"edge_walls\".");
                continue;
            }

            if (!voxelArea)
            {
                Problem("$.voxels", "Only the voxels renderer reads \"voxels\". Add \"renderer\": \"voxels\", or remove the block.");
                continue;
            }

            if (area.Json.TryGetProperty("generate", out _))
            {
                continue;
            }

            if (!area.Json.TryGetProperty("map", out JsonElement mapJson))
            {
                Problem("$.renderer", "The voxels renderer builds the area over its edge-wall \"map\", and this area has none.");
                continue;
            }

            AreaMap? map = AreaMap.Parse(mapJson.EnumerateArray().Select(row => row.GetString()!).ToList(), []);
            if (map is null)
            {
                continue;
            }

            Definition? surfaceSet = VoxelAreaResolver.SurfaceSetOf(definitions, area);
            if (surfaceSet is null)
            {
                Problem("$.voxels", "Missing required field \"surfaces\" (or a \"tileset\" that supplies a surface_set).");
                continue;
            }

            bool sound = true;
            CheckVoxels(definitions, area, voxels, map, surfaceSet, (path, message) =>
            {
                sound = false;
                Problem(path, message);
            });
            if (sound)
            {
                VoxelKitDomain.CheckArea(definitions, area, voxels, map, surfaceSet, Problem);
            }
        }
    }

    private static void CheckVoxels(IDefinitionLookup definitions, Definition area, JsonElement voxels, AreaMap map, Definition surfaceSet, Action<string, string> problem)
    {
        HashSet<string> surfaces = surfaceSet.Json.GetProperty("surfaces").EnumerateObject().Select(surface => surface.Name).ToHashSet(StringComparer.Ordinal);
        void Surface(JsonElement json, string field, string path)
        {
            if (json.TryGetProperty(field, out JsonElement name) && !surfaces.Contains(name.GetString()!))
            {
                problem($"{path}.{field}", $"'{name.GetString()}' is not a surface of {surfaceSet.QualifiedId}, which has {string.Join(", ", surfaces.Order(StringComparer.Ordinal))}.");
            }
        }

        VoxelTileset? defaultTileset = definitions.TryReferenceValue(area, "$.voxels.tileset") is Definition tsDef
            ? VoxelTileset.Read(definitions, tsDef)
            : null;
        bool hasTheme = voxels.TryGetProperty("theme", out _);
        if (!voxels.TryGetProperty("walls", out _) && defaultTileset?.WallSurface is null && !hasTheme)
        {
            problem("$.voxels", "Missing required field \"walls\" (or provide a \"tileset\" / \"theme\" with a default wall surface).");
        }

        if (!voxels.TryGetProperty("floors", out _) && defaultTileset?.FloorSurface is null && !hasTheme)
        {
            problem("$.voxels", "Missing required field \"floors\" (or provide a \"tileset\" / \"theme\" with a default floor surface).");
        }

        foreach (string field in new[] { "walls", "floors", "ceilings", "doors", "inside" })
        {
            Surface(voxels, field, "$.voxels");
        }

        if (area.Json.TryGetProperty("doors", out JsonElement areaDoors) && areaDoors.ValueKind == JsonValueKind.Array)
        {
            int doorIndex = 0;
            foreach (JsonElement door in areaDoors.EnumerateArray())
            {
                string doorPath = $"$.doors[{doorIndex}]";
                Surface(door, "surface", doorPath);
                Surface(door, "jamb_surface", doorPath);
                doorIndex++;
            }
        }

        HashSet<string> shapes = new(StringComparer.Ordinal);
        if (voxels.TryGetProperty("prop_shapes", out JsonElement propShapes))
        {
            foreach (JsonProperty shape in propShapes.EnumerateObject())
            {
                shapes.Add(shape.Name);
                int boxIndex = 0;
                foreach (JsonElement box in shape.Value.EnumerateArray())
                {
                    string boxPath = $"$.voxels.prop_shapes.{shape.Name}[{boxIndex++}]";
                    Surface(box, "surface", boxPath);
                    if (box.TryGetProperty("repeat", out JsonElement repeat) && repeat.GetProperty("times").GetInt32() is < 1 or > MostRepeats)
                    {
                        problem($"{boxPath}.repeat.times", $"times is how many boxes there are, with the first: 1 to {MostRepeats}.");
                    }
                }
            }
        }

        if (voxels.TryGetProperty("prop_lights", out JsonElement propLights))
        {
            foreach (JsonProperty light in propLights.EnumerateObject())
            {
                string lightPath = $"$.voxels.prop_lights.{light.Name}";
                if (!shapes.Contains(light.Name))
                {
                    problem(lightPath, $"'{light.Name}' is not one of this area's prop_shapes{(shapes.Count == 0 ? "" : $", which are {string.Join(", ", shapes.Order(StringComparer.Ordinal))}")}.");
                    continue;
                }

                MeshKitDomain.CheckPieceLight(light.Value, lightPath, problem);
                if (!light.Value.TryGetProperty("spent", out JsonElement spent))
                {
                    continue;
                }

                HashSet<string> made = propShapes.GetProperty(light.Name).EnumerateArray()
                    .Select(box => box.OptionalText("surface")).OfType<string>().ToHashSet(StringComparer.Ordinal);
                foreach (JsonProperty entry in spent.EnumerateObject())
                {
                    Surface(spent, entry.Name, $"{lightPath}.spent");
                    if (!made.Contains(entry.Name))
                    {
                        problem($"{lightPath}.spent.{entry.Name}", $"Nothing of the shape is made of '{entry.Name}'. It has {string.Join(", ", made.Order(StringComparer.Ordinal))}.");
                    }
                }
            }
        }

        Dictionary<string, PropSetEntry>? areaPropCatalog = null;
        HashSet<string> rawAreaPropIds = new(StringComparer.Ordinal);
        if (voxels.TryGetProperty("prop_sets", out JsonElement propSetsEl) && propSetsEl.ValueKind == JsonValueKind.Array)
        {
            List<Definition> sets = [];
            for (int i = 0; i < propSetsEl.GetArrayLength(); i++)
            {
                if (definitions.TryReferenceValue(area, $"$.voxels.prop_sets[{i}]") is Definition setDef)
                {
                    sets.Add(setDef);
                    if (setDef.Json.TryGetProperty("props", out JsonElement rawProps) && rawProps.ValueKind == JsonValueKind.Object)
                    {
                        foreach (JsonProperty p in rawProps.EnumerateObject())
                        {
                            rawAreaPropIds.Add(p.Name);
                        }
                    }
                }
            }

            if (sets.Count > 0)
            {
                areaPropCatalog = Campaigns.PropSet.Compose(definitions, sets);
            }
        }

        HashSet<string> objectIds = new(StringComparer.Ordinal);
        bool areaHasSky = area.Json.TryGetProperty("sky", out _);
        HashSet<char> skyProfiles = [];
        if (voxels.TryGetProperty("profiles", out JsonElement preProfiles))
        {
            foreach (JsonProperty p in preProfiles.EnumerateObject())
            {
                if (p.Name.Length == 1 && p.Value.TryGetProperty("sky", out JsonElement skyEl) && skyEl.GetBoolean())
                {
                    skyProfiles.Add(p.Name[0]);
                }
            }
        }

        List<string>? skyCellRows = voxels.TryGetProperty("cells", out JsonElement preCells) && preCells.ValueKind == JsonValueKind.Array
            ? preCells.EnumerateArray().Select(r => r.GetString()!).ToList()
            : null;
        bool CellIsSky(int cx, int cy)
        {
            if (!areaHasSky)
            {
                return false;
            }

            if (skyProfiles.Count == 0)
            {
                return true;
            }

            if (skyCellRows is null || cy < 0 || cy >= skyCellRows.Count || cx < 0 || cx >= skyCellRows[cy].Length)
            {
                return false;
            }

            return skyProfiles.Contains(skyCellRows[cy][cx]);
        }

        if (voxels.TryGetProperty("props", out JsonElement props))
        {
            HashSet<string> tellingKeys = new(StringComparer.Ordinal);
            int propIndex = 0;
            foreach (JsonElement prop in props.EnumerateArray())
            {
                string propPath = $"$.voxels.props[{propIndex}]";
                JsonElement at = prop.GetProperty("at");
                int cellX = at[0].GetInt32();
                int cellY = at[1].GetInt32();
                bool hasShape = prop.TryGetProperty("shape", out JsonElement shapeEl);
                bool hasProp = prop.TryGetProperty("prop", out JsonElement propEl);
                PropSetEntry? resolvedProp = null;

                string? explicitId = null;
                if (prop.TryGetProperty("id", out JsonElement idEl))
                {
                    string trimmed = idEl.GetString()!.Trim();
                    if (trimmed.Length == 0)
                    {
                        problem($"{propPath}.id", "id must not be blank.");
                    }
                    else
                    {
                        explicitId = trimmed;
                    }
                }

                if (hasShape == hasProp)
                {
                    problem(propPath, "A voxels.props entry needs either \"shape\" (from prop_shapes) or \"prop\" (from prop_sets), not both.");
                }
                else if (hasShape)
                {
                    if (!shapes.Contains(shapeEl.GetString()!))
                    {
                        problem($"{propPath}.shape", $"'{shapeEl.GetString()}' is not one of this area's prop_shapes{(shapes.Count == 0 ? "" : $", which are {string.Join(", ", shapes.Order(StringComparer.Ordinal))}")}.");
                    }
                }
                else
                {
                    string propId = propEl.GetString()!;
                    if (prop.TryGetProperty("set", out _))
                    {
                        if (definitions.TryReferenceValue(area, $"{propPath}.set") is Definition explicitSet)
                        {
                            bool existsInRaw = explicitSet.Json.TryGetProperty("props", out JsonElement rawSetProps)
                                && rawSetProps.ValueKind == JsonValueKind.Object
                                && rawSetProps.TryGetProperty(propId, out _);
                            Campaigns.PropSet.Read(definitions, explicitSet).Props.TryGetValue(propId, out resolvedProp);
                            if (resolvedProp is null && !existsInRaw)
                            {
                                problem($"{propPath}.prop", $"'{propId}' is not a prop in {explicitSet.QualifiedId}.");
                            }
                        }
                    }
                    else if (areaPropCatalog is null || !areaPropCatalog.TryGetValue(propId, out resolvedProp))
                    {
                        if (!rawAreaPropIds.Contains(propId))
                        {
                            string available = areaPropCatalog is { Count: > 0 }
                                ? $", which has {string.Join(", ", areaPropCatalog.Keys.Order(StringComparer.Ordinal))}"
                                : " (declare \"prop_sets\" on area.voxels or pass \"set\" on the entry)";
                            problem($"{propPath}.prop", $"'{propId}' is not a prop in this area's prop_sets{available}.");
                        }
                    }

                    if (resolvedProp is not null)
                    {
                        if (resolvedProp.Backing == PropBackingKind.Shapes && resolvedProp.Boxes is not null)
                        {
                            foreach (VoxelPropBox box in resolvedProp.Boxes)
                            {
                                if (box.Surface is string boxSurf && !surfaces.Contains(boxSurf))
                                {
                                    problem($"{propPath}.prop", $"Prop '{propId}' from {resolvedProp.SourceSetId} uses surface '{boxSurf}', which is not in {surfaceSet.QualifiedId}.");
                                    break;
                                }
                            }
                        }
                        else if (resolvedProp.Backing == PropBackingKind.CubeObject)
                        {
                            // Validate effective merged materials (catalog defaults overlaid with placement overrides).
                            Dictionary<string, string>? mergedMats = resolvedProp.Materials is not null
                                ? new Dictionary<string, string>(resolvedProp.Materials, StringComparer.Ordinal)
                                : null;
                            if (prop.TryGetProperty("materials", out JsonElement overrideMats) && overrideMats.ValueKind == JsonValueKind.Object)
                            {
                                mergedMats ??= new Dictionary<string, string>(StringComparer.Ordinal);
                                foreach (JsonProperty mat in overrideMats.EnumerateObject())
                                {
                                    mergedMats[mat.Name] = mat.Value.GetString()!;
                                }
                            }

                            if (mergedMats is not null)
                            {
                                foreach ((string sourceSurf, string targetSurf) in mergedMats)
                                {
                                    if (!surfaces.Contains(targetSurf))
                                    {
                                        bool fromOverride = prop.TryGetProperty("materials", out JsonElement ovEl) && ovEl.TryGetProperty(sourceSurf, out _);
                                        if (!fromOverride)
                                        {
                                            problem($"{propPath}.prop", $"Prop '{propId}' from {resolvedProp.SourceSetId} maps '{sourceSurf}' to '{targetSurf}', which is not in {surfaceSet.QualifiedId} (override it in \"materials\" or add the surface).");
                                            break;
                                        }
                                    }
                                }
                            }

                            string effectiveObjId = explicitId ?? $"{resolvedProp.Id}@{propIndex}";
                            if (!objectIds.Add(effectiveObjId))
                            {
                                problem(explicitId is not null ? $"{propPath}.id" : propPath, $"Duplicate cube object id '{effectiveObjId}' in area '{area.Id}'.");
                            }
                        }

                        if (resolvedProp.Anchor == "ceiling" && !prop.TryGetProperty("anchor", out _) && map.Contains(cellX, cellY) && CellIsSky(cellX, cellY))
                        {
                            problem($"{propPath}.prop", skyProfiles.Count > 0
                                ? $"Prop '{propId}' hangs from the ceiling, but cell [{cellX}, {cellY}] is open to the sky (\"sky\": true)."
                                : $"Prop '{propId}' hangs from the ceiling, but this area has a \"sky\".");
                        }
                    }
                }

                if (prop.TryGetProperty("scale", out JsonElement scaleEl) && scaleEl.GetDouble() <= 0)
                {
                    problem($"{propPath}.scale", "scale must be > 0.");
                }

                if (prop.TryGetProperty("collider", out JsonElement propColEl) && propColEl.EnumerateArray().Any(v => v.GetDouble() <= 0))
                {
                    problem($"{propPath}.collider", "collider is [width, depth, height] in cells, all greater than 0.");
                }

                if (prop.TryGetProperty("materials", out JsonElement propMats))
                {
                    foreach (JsonProperty entry in propMats.EnumerateObject())
                    {
                        Surface(propMats, entry.Name, $"{propPath}.materials");
                    }
                }

                if (!map.Contains(cellX, cellY))
                {
                    problem($"{propPath}.at", $"[{cellX}, {cellY}] is outside the map, which is {map.Width} by {map.Height}.");
                }

                if (prop.TryGetProperty("anchor", out JsonElement anchor) && anchor.GetString() == "ceiling" && map.Contains(cellX, cellY) && CellIsSky(cellX, cellY))
                {
                    problem($"{propPath}.anchor", skyProfiles.Count > 0
                        ? $"There is no ceiling to hang it from: cell [{cellX}, {cellY}] is open to the sky (\"sky\": true)."
                        : "There is no ceiling to hang it from: the area has a \"sky\".");
                }

                bool hasExplicitOnBreak = prop.TryGetProperty("on_break", out _);
                bool hasEffectiveOnBreak = hasExplicitOnBreak || resolvedProp?.OnBreakEventId is not null;
                if (hasEffectiveOnBreak)
                {
                    bool hangs = (prop.OptionalText("anchor") ?? (resolvedProp?.Anchor == "ceiling" ? "ceiling" : "floor")) == "ceiling";
                    string breakKey = resolvedProp is { Backing: PropBackingKind.CubeObject }
                        ? BoardObjects.KeyOf(area.QualifiedId, explicitId ?? $"{resolvedProp.Id}@{propIndex}")
                        : AreaVoxels.PropBreakKey(area.QualifiedId, explicitId, cellX, cellY, hangs);
                    if (!tellingKeys.Add(breakKey))
                    {
                        problem(
                            hasExplicitOnBreak ? $"{propPath}.on_break" : propPath,
                            $"Another prop in cell [{cellX}, {cellY}] shares the same break identity ('{breakKey}'), so only one on_break event would run. Give each prop a distinct \"id\", move one to another cell, or run both effects from one event.");
                    }
                }

                propIndex++;
            }
        }

        if (voxels.TryGetProperty("meshes", out JsonElement meshes))
        {
            int meshIndex = 0;
            foreach (JsonElement mesh in meshes.EnumerateArray())
            {
                string meshPath = $"$.voxels.meshes[{meshIndex}]";
                bool hasAt = mesh.TryGetProperty("at", out JsonElement atEl);
                bool hasPos = mesh.TryGetProperty("pos", out _);
                if (hasAt == hasPos)
                {
                    problem(meshPath, "A static mesh prop placement needs either \"at\": [x, y] or \"pos\": [x, y, z], not both.");
                }
                else if (hasAt && !map.Contains(atEl[0].GetInt32(), atEl[1].GetInt32()))
                {
                    problem($"{meshPath}.at", $"[{atEl[0].GetInt32()}, {atEl[1].GetInt32()}] is outside the map, which is {map.Width} by {map.Height}.");
                }

                if (mesh.TryGetProperty("scale", out JsonElement scaleEl) && scaleEl.GetDouble() <= 0)
                {
                    problem($"{meshPath}.scale", "scale must be > 0.");
                }

                if (mesh.TryGetProperty("collider", out JsonElement colEl) && colEl.EnumerateArray().Any(v => v.GetDouble() <= 0))
                {
                    problem($"{meshPath}.collider", "collider is [width, depth, height] in cells, all greater than 0.");
                }

                if (mesh.TryGetProperty("anchor", out JsonElement anchor) && anchor.GetString() == "ceiling")
                {
                    bool meshCellSky = hasAt
                        ? map.Contains(atEl[0].GetInt32(), atEl[1].GetInt32()) && CellIsSky(atEl[0].GetInt32(), atEl[1].GetInt32())
                        : hasPos && mesh.TryGetProperty("pos", out JsonElement mPosEl) && mPosEl.GetArrayLength() >= 2
                            ? CellIsSky((int)Math.Floor(mPosEl[0].GetDouble()), (int)Math.Floor(mPosEl[1].GetDouble()))
                            : areaHasSky && skyProfiles.Count == 0;
                    if (meshCellSky)
                    {
                        problem($"{meshPath}.anchor", skyProfiles.Count > 0
                            ? "There is no ceiling to hang it from: this cell is open to the sky (\"sky\": true)."
                            : "There is no ceiling to hang it from: the area has a \"sky\".");
                    }
                }

                meshIndex++;
            }
        }

        if (voxels.TryGetProperty("objects", out JsonElement objects))
        {
            int objIndex = 0;
            foreach (JsonElement obj in objects.EnumerateArray())
            {
                string objPath = $"$.voxels.objects[{objIndex}]";
                bool hasAt = obj.TryGetProperty("at", out JsonElement atEl);
                bool hasPos = obj.TryGetProperty("pos", out _);
                if (hasAt == hasPos)
                {
                    problem(objPath, "A cube object placement needs either \"at\": [x, y] or \"pos\": [x, y, z], not both.");
                }
                else if (hasAt && !map.Contains(atEl[0].GetInt32(), atEl[1].GetInt32()))
                {
                    problem($"{objPath}.at", $"[{atEl[0].GetInt32()}, {atEl[1].GetInt32()}] is outside the map, which is {map.Width} by {map.Height}.");
                }

                if (obj.TryGetProperty("scale", out JsonElement scaleEl) && scaleEl.GetDouble() <= 0)
                {
                    problem($"{objPath}.scale", "scale must be > 0.");
                }

                string rawAsset = obj.GetProperty("object").GetString()!;
                string assetId = definitions.TryReferenceValue(area, $"{objPath}.object") is Definition resolvedAsset
                    ? resolvedAsset.QualifiedId
                    : rawAsset;
                string effectiveObjId = $"{assetId}@{objIndex}";
                bool hasExplicitId = false;
                if (obj.TryGetProperty("id", out JsonElement idEl))
                {
                    string objId = idEl.GetString()!.Trim();
                    if (objId.Length == 0)
                    {
                        problem($"{objPath}.id", "id must not be blank.");
                    }
                    else
                    {
                        effectiveObjId = objId;
                        hasExplicitId = true;
                    }
                }

                if (!objectIds.Add(effectiveObjId))
                {
                    problem(hasExplicitId ? $"{objPath}.id" : objPath, $"Duplicate cube object id '{effectiveObjId}' in area '{area.Id}'.");
                }

                if (obj.TryGetProperty("materials", out JsonElement matsEl))
                {
                    foreach (JsonProperty entry in matsEl.EnumerateObject())
                    {
                        Surface(matsEl, entry.Name, $"{objPath}.materials");
                    }
                }

                objIndex++;
            }
        }

        int resolution = Integer(voxels, "resolution", defaultTileset?.Resolution ?? 8);
        double cellSize = Number(voxels, "cell_size", defaultTileset?.CellSize ?? 3);
        int defaultCeiling = defaultTileset is not null
            ? Math.Max(1, (int)Math.Round(defaultTileset.Height * resolution / Math.Max(0.001, cellSize)))
            : resolution;
        int ceiling = Integer(voxels, "ceiling", defaultCeiling);
        int thickness = Integer(voxels, "wall_thickness", defaultTileset?.WallThickness ?? 1);
        if (resolution < 1)
        {
            problem("$.voxels.resolution", "resolution is how many voxels a cell is across, at least 1.");
            return;
        }

        if (Integer(voxels, "detail", 1) < 1)
        {
            problem("$.voxels.detail", "detail is how many voxels an authored voxel splits into a side, at least 1.");
            return;
        }

        if (cellSize <= 0)
        {
            problem("$.voxels.cell_size", "cell_size is how many metres a cell is across, above 0.");
            return;
        }

        if (thickness < 0 || thickness * 2 >= resolution)
        {
            problem("$.voxels.wall_thickness", $"An edge wall reaches wall_thickness voxels into each cell it bounds, so it is from 0 to {(resolution - 1) / 2} at resolution {resolution}, leaving room to stand.");
        }

        if (ceiling < 1)
        {
            problem("$.voxels.ceiling", "ceiling is the height in voxels of a cell's ceiling above the area's base, at least 1.");
        }

        if (voxels.TryGetProperty("door_height", out JsonElement doorHeight) && (doorHeight.GetInt32() < 1 || doorHeight.GetInt32() > ceiling))
        {
            problem("$.voxels.door_height", $"door_height is how many voxels a door stands, from 1 to the ceiling ({ceiling}).");
        }

        double eye = Number(voxels, "eye_height", cellSize * 0.5);
        if (eye <= 0 || eye * resolution / cellSize >= ceiling)
        {
            problem("$.voxels.eye_height", $"eye_height is metres above the floor, above 0 and under the ceiling ({ceiling * cellSize / resolution:0.##} m at this resolution and cell size).");
        }

        if (voxels.TryGetProperty("vertex_occlusion", out JsonElement vo) && vo.GetDouble() is < 0 or > 1)
        {
            problem("$.voxels.vertex_occlusion", "vertex_occlusion runs from 0 (off) to 1 (full occlusion).");
        }

        if (voxels.TryGetProperty("brushes", out JsonElement brushesJson))
        {
            int brushIndex = 0;
            foreach (JsonElement brush in brushesJson.EnumerateArray())
            {
                string brushPath = $"$.voxels.brushes[{brushIndex++}]";
                string shape = brush.GetProperty("shape").GetString()!;
                string op = brush.GetProperty("op").GetString()!;
                if (brush.TryGetProperty("strength", out JsonElement strengthEl) && strengthEl.GetDouble() is <= 0 or > 1)
                {
                    problem($"{brushPath}.strength", "strength must be > 0 and <= 1.");
                }

                if (op is "add" or "paint")
                {
                    if (!brush.TryGetProperty("surface", out _))
                    {
                        problem($"{brushPath}.surface", $"A '{op}' brush needs \"surface\" from {surfaceSet.QualifiedId}.");
                    }
                    else
                    {
                        Surface(brush, "surface", brushPath);
                    }
                }
                else if (brush.TryGetProperty("surface", out _))
                {
                    Surface(brush, "surface", brushPath);
                }

                if (shape == "sphere")
                {
                    if (!brush.TryGetProperty("center", out _))
                    {
                        problem($"{brushPath}.center", "A sphere brush needs \"center\": [x, y, z] in world cells.");
                    }

                    if (!brush.TryGetProperty("radius", out JsonElement radiusEl) || radiusEl.GetDouble() <= 0)
                    {
                        problem($"{brushPath}.radius", "A sphere brush needs \"radius\" > 0 in world cells.");
                    }
                }
                else if (shape == "box")
                {
                    bool hasMin = brush.TryGetProperty("min", out JsonElement minEl);
                    bool hasMax = brush.TryGetProperty("max", out JsonElement maxEl);
                    if (!hasMin)
                    {
                        problem($"{brushPath}.min", "A box brush needs \"min\": [x, y, z] in world cells.");
                    }

                    if (!hasMax)
                    {
                        problem($"{brushPath}.max", "A box brush needs \"max\": [x, y, z] in world cells.");
                    }

                    if (hasMin && hasMax)
                    {
                        for (int axis = 0; axis < 3; axis++)
                        {
                            if (minEl[axis].GetDouble() >= maxEl[axis].GetDouble())
                            {
                                problem(brushPath, "A box brush's \"min\" must be strictly less than \"max\" on every axis [x, y, z].");
                                break;
                            }
                        }
                    }
                }
            }
        }

        HashSet<char> tilesetGlyphs = [];
        if (voxels.TryGetProperty("tilesets", out JsonElement tilesetsJson))
        {
            foreach (JsonProperty entry in tilesetsJson.EnumerateObject())
            {
                string path = $"$.voxels.tilesets['{entry.Name}']";
                if (entry.Name.Length != 1 || entry.Name == AreaVoxels.Default)
                {
                    problem(path, $"A tileset override is keyed by the one character that marks its cells in \"cells\", and '{AreaVoxels.Default}' is the plain cell.");
                    continue;
                }

                tilesetGlyphs.Add(entry.Name[0]);
            }
        }

        Dictionary<char, JsonElement> profiles = [];
        if (voxels.TryGetProperty("profiles", out JsonElement profilesJson))
        {
            foreach (JsonProperty profile in profilesJson.EnumerateObject())
            {
                string path = $"$.voxels.profiles['{profile.Name}']";
                if (profile.Name.Length != 1 || profile.Name == AreaVoxels.Default)
                {
                    problem(path, $"A profile is named by the one character that marks its cells in \"cells\", and '{AreaVoxels.Default}' is the plain cell.");
                    continue;
                }

                if (tilesetGlyphs.Contains(profile.Name[0]))
                {
                    problem(path, $"'{profile.Name}' is declared in both \"voxels.tilesets\" and \"voxels.profiles\". Use one, or put \"tileset\" inside the profile.");
                }

                profiles[profile.Name[0]] = profile.Value;
                CheckProfile(profile.Value, path, ceiling, problem);
                if (profile.Value.TryGetProperty("sky", out JsonElement profileSkyEl) && profileSkyEl.GetBoolean() && !areaHasSky)
                {
                    problem($"{path}.sky", $"Profile '{profile.Name}' sets \"sky\": true, which requires a \"sky\" block on the area.");
                }

                foreach (string field in new[] { "walls", "floors", "ceilings" })
                {
                    Surface(profile.Value, field, path);
                }
            }
        }

        if (!voxels.TryGetProperty("cells", out JsonElement cells))
        {
            return;
        }

        List<string> rows = cells.EnumerateArray().Select(row => row.GetString()!).ToList();
        if (rows.Count != map.Height)
        {
            problem("$.voxels.cells", $"\"cells\" has a row for each row of the map: {map.Height}, not {rows.Count}.");
            return;
        }

        for (int y = 0; y < rows.Count; y++)
        {
            if (rows[y].Length != map.Width)
            {
                problem($"$.voxels.cells[{y}]", $"Each row of \"cells\" has a character for each cell of the map: {map.Width}, not {rows[y].Length}.");
                continue;
            }

            for (int x = 0; x < map.Width; x++)
            {
                char key = rows[y][x];
                if (key != AreaVoxels.Default[0] && !profiles.ContainsKey(key) && !tilesetGlyphs.Contains(key))
                {
                    problem($"$.voxels.cells[{y}]", $"'{key}' at column {x} is not a profile or tileset glyph; add it to \"voxels.profiles\" or \"voxels.tilesets\", or use '{AreaVoxels.Default}' for a plain cell.");
                }
            }
        }

        // Solid rock can't be walked into: every edge it shares with an open neighbour is a wall.
        bool IsSolid(int x, int y) =>
            profiles.TryGetValue(rows[y][x], out JsonElement profile)
            && profile.TryGetProperty("shape", out JsonElement shape)
            && shape.GetString() == "solid";
        for (int y = 0; y < map.Height; y++)
        {
            if (rows[y].Length != map.Width)
            {
                continue;
            }

            for (int x = 0; x < map.Width; x++)
            {
                if (!IsSolid(x, y))
                {
                    continue;
                }

                foreach (Facing facing in Enum.GetValues<Facing>())
                {
                    (int nx, int ny) = map.StepFrom(x, y, facing);
                    bool neighbourOpen = map.Contains(nx, ny) && rows[ny].Length == map.Width && !IsSolid(nx, ny);
                    if (neighbourOpen && map.EdgeOf(x, y, facing) != Edge.Wall)
                    {
                        problem($"$.voxels.cells[{y}]", $"The solid cell at ({x}, {y}) is open to the {Facings.Name(facing)} on the map, so the party could walk into rock. Wall that edge, or make the cell open.");
                    }
                }
            }
        }
    }

    private static void CheckProfile(JsonElement profile, string path, int areaCeiling, Action<string, string> problem)
    {
        string shape = profile.TryGetProperty("shape", out JsonElement shapeJson) ? shapeJson.GetString()! : "open";
        int floor = Integer(profile, "floor", 0);
        int ceiling = Integer(profile, "ceiling", areaCeiling);
        int rise = Integer(profile, "rise", 0);
        if (floor < 0)
        {
            problem($"{path}.floor", "floor is the height in voxels above the area's base, 0 or more.");
        }

        if (shape != "solid" && floor + Math.Max(rise, 0) >= ceiling)
        {
            problem(path, $"The floor (up to {floor + Math.Max(rise, 0)} voxels) must stay under the ceiling ({ceiling}).");
        }

        if (shape == "slope")
        {
            if (!profile.TryGetProperty("rises", out _))
            {
                problem(path, "A slope says which side its floor rises toward in \"rises\": north, east, south or west.");
            }

            if (rise < 1)
            {
                problem($"{path}.rise", "A slope's rise is how many voxels its floor climbs across the cell, at least 1.");
            }
        }
        else
        {
            if (profile.TryGetProperty("rises", out _) || profile.TryGetProperty("rise", out _))
            {
                problem(path, "Only a slope has \"rises\" and \"rise\".");
            }
        }

        if (shape == "diagonal" ? !profile.TryGetProperty("open", out _) : profile.TryGetProperty("open", out _))
        {
            problem(path, shape == "diagonal"
                ? "A diagonal says which corner its open half lies in with \"open\": north_east, north_west, south_east or south_west."
                : "Only a diagonal has \"open\".");
        }
    }

    private static bool IsColor(string text) =>
        text.Length is 4 or 7 && text[0] == '#' && text.Skip(1).All(char.IsAsciiHexDigit);

    private static int Integer(JsonElement json, string field, int fallback) =>
        json.TryGetProperty(field, out JsonElement value) ? value.GetInt32() : fallback;

    private static double Number(JsonElement json, string field, double fallback) =>
        json.TryGetProperty(field, out JsonElement value) ? value.GetDouble() : fallback;
}
