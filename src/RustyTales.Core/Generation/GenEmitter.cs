using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Generation;
using RustyTales.Kernel.Modules;

namespace RustyTales.Core.Generation;

/// <summary>
/// Turns a finished canvas into an ordinary area definition, as its
/// generator's <c>emit</c> says: an edge-wall map for first_person or a
/// tilemap for overhead, with entries and cells from features. The result is
/// read and checked like any authored area.
/// </summary>
public static partial class GenEmitter
{
    /// <summary>How far under its cell's ceiling a light with that mount hangs, in cells, unless it says.</summary>
    private const double DefaultCeilingDrop = 0.1;

    private static readonly (string Name, int Dx, int Dy)[] Facings = [("north", 0, -1), ("east", 1, 0), ("south", 0, 1), ("west", -1, 0)];

    /// <exception cref="RuleFailure">Two features give the same cell different values for a field.</exception>
    public static JsonObject Area(Definition generator, GenCanvas canvas, string? areaId = null, RuleSet? rules = null)
    {
        JsonElement emit = generator.Json.GetProperty("emit");
        string view = emit.GetProperty("view").GetString()!;
        JsonObject area = new()
        {
            ["type"] = "area",
            ["id"] = areaId ?? (emit.TryGetProperty("id", out JsonElement id) ? id.GetString() : generator.Id),
        };

        JsonObject? extra = emit.TryGetProperty("area", out JsonElement given) ? JsonNode.Parse(given.GetRawText())!.AsObject() : null;
        string name = extra?["name"]?.GetValue<string>()
            ?? (generator.Json.TryGetProperty("name", out JsonElement generatorName) ? generatorName.GetString()! : generator.Id);
        area["name"] = name;
        area["view"] = view;
        if (extra is not null)
        {
            foreach ((string field, JsonNode? value) in extra.ToList())
            {
                if (field != "name")
                {
                    extra.Remove(field);
                    area[field] = value;
                }
            }
        }

        if (view == "overhead")
        {
            area["tilemap"] = Tilemap(emit, canvas);
        }
        else
        {
            area["map"] = new JsonArray(MapRows(canvas).Select(row => (JsonNode)row).ToArray());
        }

        JsonArray cells = Cells(generator, emit, canvas);
        if (cells.Count > 0)
        {
            area["cells"] = cells;
        }

        JsonArray doors = Doors(emit, canvas);
        if (doors.Count > 0)
        {
            if (area["doors"] is JsonArray existingDoors)
            {
                foreach (JsonNode? door in doors)
                {
                    existingDoors.Add(door?.DeepClone());
                }
            }
            else
            {
                area["doors"] = doors;
            }
        }

        ApplyEmittedVoxels(generator, emit, canvas, area, rules);
        ApplyEmittedObjects(emit, canvas, area);
        ApplyEmittedCharacters(emit, canvas, area);
        ApplyEmittedInteractables(emit, canvas, area);
        ApplyEmittedLights(emit, canvas, area);
        ApplyEmittedFlows(emit, canvas, area);
        ApplyMeshKitCells(emit, canvas, area);
        if (canvas.Rooms.Count > 0 && area["rooms"] is null)
        {
            JsonArray rooms = [];
            foreach (GenRoomBounds r in canvas.Rooms)
            {
                rooms.Add((JsonNode)new JsonObject
                {
                    ["x"] = r.X,
                    ["y"] = r.Y,
                    ["width"] = r.Width,
                    ["height"] = r.Height,
                });
            }

            area["rooms"] = rooms;
        }

        area["entries"] = Entries(generator, emit, canvas, view);
        return area;
    }

    /// <summary>Stands a voxel prop at every feature that <c>feature_props</c> names, against a wall or under the ceiling where <c>feature_mounts</c> says so.</summary>
    private static void AddProps(JsonElement emitVoxels, GenCanvas canvas, JsonObject voxels)
    {
        if (!emitVoxels.TryGetProperty("feature_props", out JsonElement shapes))
        {
            return;
        }

        JsonArray props = voxels["props"] as JsonArray ?? [];
        foreach (GenFeature feature in canvas.Features)
        {
            if (!shapes.TryGetProperty(feature.Kind, out JsonElement shape))
            {
                continue;
            }

            JsonObject prop = new()
            {
                ["shape"] = shape.GetString(),
                ["at"] = new JsonArray(feature.X, feature.Y),
                ["turn"] = PropTurn(emitVoxels, canvas, feature),
            };
            if (MountOf(emitVoxels, feature) is "ceiling" and string ceiling)
            {
                prop["anchor"] = ceiling;
            }

            AddBreak(emitVoxels, feature, prop);
            props.Add((JsonNode?)prop);
        }

        voxels["props"] = props;
    }

    /// <summary>Emits props chosen by <c>place_props</c> steps into <c>area.voxels.prop_sets</c> and <c>area.voxels.props</c>.</summary>
    private static void AddPlacedProps(GenCanvas canvas, JsonObject voxels)
    {
        if (canvas.PlacedProps.Count == 0)
        {
            return;
        }

        JsonArray propSets = voxels["prop_sets"] as JsonArray ?? [];
        HashSet<string> existingSets = new(StringComparer.Ordinal);
        foreach (JsonNode? node in propSets)
        {
            if (node?.GetValue<string>() is string existing)
            {
                existingSets.Add(existing);
            }
        }

        JsonArray props = voxels["props"] as JsonArray ?? [];
        foreach (GenPlacedProp placed in canvas.PlacedProps)
        {
            if (existingSets.Add(placed.PropSetId))
            {
                propSets.Add((JsonNode?)placed.PropSetId);
            }

            JsonObject entry = new()
            {
                ["prop"] = placed.PropId,
                ["set"] = placed.PropSetId,
                ["at"] = new JsonArray(placed.X, placed.Y),
                ["turn"] = placed.Turn,
                ["yaw"] = placed.YawDegrees,
            };
            if (placed.Anchor == "ceiling")
            {
                entry["anchor"] = "ceiling";
            }

            props.Add((JsonNode?)entry);
        }

        voxels["prop_sets"] = propSets;
        voxels["props"] = props;
    }

    /// <summary>Puts a piece of the area's voxel kit on the wall beside every feature that <c>feature_pieces</c> names.</summary>
    private static void AddPieces(JsonElement emitVoxels, GenCanvas canvas, JsonObject voxels)
    {
        if (!emitVoxels.TryGetProperty("feature_pieces", out JsonElement templates))
        {
            return;
        }

        JsonArray pieces = voxels["pieces"] as JsonArray ?? [];
        HashSet<string> usedIds = pieces.Select(piece => piece!["id"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        foreach (IGrouping<string, GenFeature> kind in canvas.Features.GroupBy(feature => feature.Kind, StringComparer.Ordinal))
        {
            if (!templates.TryGetProperty(kind.Key, out JsonElement template))
            {
                continue;
            }

            int ordinal = 1;
            bool single = kind.Count() == 1;
            foreach (GenFeature feature in kind)
            {
                if (WallBeside(canvas, feature.X, feature.Y) is not int side)
                {
                    continue;
                }

                JsonObject piece = new()
                {
                    ["id"] = single && usedIds.Add(kind.Key) ? kind.Key : NextUniqueId(kind.Key, usedIds, ref ordinal),
                    ["piece"] = template.OptionalText("piece"),
                    ["at"] = new JsonArray(feature.X, feature.Y),
                    ["wall"] = WallSides[side].Face,
                    ["height"] = template.OptionalInt32("height") ?? 0,
                };
                AddBreak(emitVoxels, feature, piece);
                pieces.Add((JsonNode?)piece);
            }
        }

        voxels["pieces"] = pieces;
    }

    /// <summary>Gives a prop or a wall piece the event that <c>feature_breaks</c> has for its feature.</summary>
    private static void AddBreak(JsonElement emitVoxels, GenFeature feature, JsonObject entry)
    {
        if (emitVoxels.TryGetProperty("feature_breaks", out JsonElement breaks) && breaks.OptionalText(feature.Kind) is string onBreak)
        {
            entry["on_break"] = onBreak;
        }
    }

    private const string VoxelGlyphAlphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789#!@$%^&*-_+=~?";

    private static void ApplyEmittedVoxels(Definition generator, JsonElement emit, GenCanvas canvas, JsonObject area, RuleSet? rules)
    {
        if (area["voxels"] is not JsonObject voxelsObj)
        {
            return;
        }

        bool hasEmitVoxels = emit.TryGetProperty("voxels", out JsonElement emitVoxels) && emitVoxels.ValueKind == JsonValueKind.Object;
        bool isVoxelRenderer = string.Equals(area["renderer"]?.GetValue<string>(), "voxels", StringComparison.Ordinal);
        if (canvas.PlacedProps.Count > 0)
        {
            AddPlacedProps(canvas, voxelsObj);
        }

        if (!hasEmitVoxels && (!isVoxelRenderer || voxelsObj["cells"] is not null))
        {
            return;
        }

        int resolution = voxelsObj["resolution"]?.GetValue<int>() ?? 8;
        int areaCeiling = voxelsObj["ceiling"]?.GetValue<int>() ?? resolution;

        JsonObject profiles = voxelsObj["profiles"] as JsonObject ?? new JsonObject();
        HashSet<char> usedGlyphs = ['.'];
        foreach ((string key, JsonNode? _) in profiles)
        {
            if (key.Length == 1)
            {
                usedGlyphs.Add(key[0]);
            }
        }

        char AllocGlyph()
        {
            foreach (char c in VoxelGlyphAlphabet)
            {
                if (usedGlyphs.Add(c))
                {
                    return c;
                }
            }

            throw new InvalidOperationException("Exhausted available single-character voxel profile glyphs during generation.");
        }

        Dictionary<string, char> terrainProfiles = new(StringComparer.Ordinal);
        Dictionary<string, char> featureProfiles = new(StringComparer.Ordinal);
        List<(string Channel, string Theme)> tagThemes = [];
        Dictionary<string, string> terrainThemes = new(StringComparer.Ordinal);
        Dictionary<string, string> terrainRoles = new(StringComparer.Ordinal);
        Dictionary<string, string> featureRoles = new(StringComparer.Ordinal);
        char? explicitSolid = null;
        string? floorChannel = null;
        string? ceilingChannel = null;
        double floorScale = 1.0;
        double ceilingScale = 1.0;
        int floorOffset = 0;
        int ceilingOffset = areaCeiling;

        if (hasEmitVoxels)
        {
            if (emitVoxels.TryGetProperty("terrain_profiles", out JsonElement tpEl))
            {
                foreach (JsonProperty p in tpEl.EnumerateObject())
                {
                    string v = p.Value.GetString()!;
                    if (v.Length == 1)
                    {
                        terrainProfiles[p.Name] = v[0];
                    }
                }
            }

            if (emitVoxels.TryGetProperty("feature_profiles", out JsonElement fpEl))
            {
                foreach (JsonProperty p in fpEl.EnumerateObject())
                {
                    string v = p.Value.GetString()!;
                    if (v.Length == 1)
                    {
                        featureProfiles[p.Name] = v[0];
                    }
                }
            }

            if (emitVoxels.TryGetProperty("tag_themes", out JsonElement ttEl))
            {
                foreach (JsonProperty p in ttEl.EnumerateObject())
                {
                    tagThemes.Add(($"tag_{p.Name}", p.Value.GetString()!));
                }
            }

            if (emitVoxels.TryGetProperty("auto_tag_themes", out JsonElement autoEl) && autoEl.GetBoolean() && rules is not null)
            {
                VoxelKit? kit = VoxelAreaResolver.EffectiveKitOf(rules, generator, "$.emit.area.voxels");
                if (kit is not null)
                {
                    HashSet<string> seenChannels = tagThemes.Select(entry => entry.Channel).ToHashSet(StringComparer.Ordinal);
                    foreach (VoxelTheme theme in kit.Themes.Values.OrderBy(t => t.Id, StringComparer.Ordinal))
                    {
                        foreach (string tag in theme.Tags)
                        {
                            string ch = $"tag_{tag}";
                            if (seenChannels.Add(ch))
                            {
                                tagThemes.Add((ch, theme.Id));
                            }
                        }
                    }
                }
            }

            if (emitVoxels.TryGetProperty("terrain_themes", out JsonElement tthEl))
            {
                foreach (JsonProperty p in tthEl.EnumerateObject())
                {
                    terrainThemes[p.Name] = p.Value.GetString()!;
                }
            }

            if (emitVoxels.TryGetProperty("terrain_roles", out JsonElement trEl))
            {
                foreach (JsonProperty p in trEl.EnumerateObject())
                {
                    terrainRoles[p.Name] = p.Value.GetString()!;
                }
            }

            if (emitVoxels.TryGetProperty("feature_roles", out JsonElement frEl))
            {
                foreach (JsonProperty p in frEl.EnumerateObject())
                {
                    featureRoles[p.Name] = p.Value.GetString()!;
                }
            }

            if (emitVoxels.TryGetProperty("solid_profile", out JsonElement spEl) && spEl.GetString() is { Length: 1 } spStr)
            {
                explicitSolid = spStr[0];
            }

            if (emitVoxels.TryGetProperty("floor_channel", out JsonElement fcEl))
            {
                floorChannel = fcEl.GetString();
            }

            if (emitVoxels.TryGetProperty("ceiling_channel", out JsonElement ccEl))
            {
                ceilingChannel = ccEl.GetString();
            }

            if (emitVoxels.TryGetProperty("floor_scale", out JsonElement fsEl))
            {
                floorScale = fsEl.GetDouble();
            }

            if (emitVoxels.TryGetProperty("ceiling_scale", out JsonElement csEl))
            {
                ceilingScale = csEl.GetDouble();
            }

            if (emitVoxels.TryGetProperty("floor_offset", out JsonElement foEl))
            {
                floorOffset = foEl.GetInt32();
            }

            if (emitVoxels.TryGetProperty("ceiling_offset", out JsonElement coEl))
            {
                ceilingOffset = coEl.GetInt32();
            }
        }

        if (hasEmitVoxels)
        {
            AddProps(emitVoxels, canvas, voxelsObj);
            AddPieces(emitVoxels, canvas, voxelsObj);
        }

        Dictionary<(int X, int Y), char> featureAtCell = [];
        if (featureProfiles.Count > 0)
        {
            foreach (GenFeature f in canvas.Features)
            {
                if (featureProfiles.TryGetValue(f.Kind, out char g) && !featureAtCell.ContainsKey((f.X, f.Y)))
                {
                    featureAtCell[(f.X, f.Y)] = g;
                }
            }
        }

        Dictionary<(int X, int Y), string> featureRoleAtCell = [];
        if (featureRoles.Count > 0)
        {
            foreach (GenFeature f in canvas.Features)
            {
                if (featureRoles.TryGetValue(f.Kind, out string? role) && !featureRoleAtCell.ContainsKey((f.X, f.Y)))
                {
                    featureRoleAtCell[(f.X, f.Y)] = role;
                }
            }
        }

        string? areaDefaultTheme = voxelsObj["theme"]?.GetValue<string>();
        bool hasThemeResolution = tagThemes.Count > 0 || terrainThemes.Count > 0 || terrainRoles.Count > 0 || featureRoleAtCell.Count > 0;
        char? synthesizedSolid = null;
        Dictionary<(char BaseGlyph, int? Floor, int? Ceil, string? Theme, string? Role), char> dynamicGlyphs = [];
        JsonArray cellRows = [];
        bool anyNonDefault = false;

        for (int y = 0; y < canvas.Height; y++)
        {
            char[] row = new char[canvas.Width];
            for (int x = 0; x < canvas.Width; x++)
            {
                char glyph = '.';
                int? floorOverride = null;
                int? ceilOverride = null;
                GenTerrain terrain = canvas.TerrainAt(x, y);
                if (featureAtCell.TryGetValue((x, y), out char fg))
                {
                    glyph = fg;
                }
                else if (terrainProfiles.TryGetValue(terrain.Name, out char tg))
                {
                    glyph = tg;
                }
                else if (terrain.Solid)
                {
                    if (explicitSolid is char es)
                    {
                        glyph = es;
                    }
                    else
                    {
                        if (synthesizedSolid is null)
                        {
                            synthesizedSolid = AllocGlyph();
                            profiles[synthesizedSolid.Value.ToString()] = new JsonObject { ["shape"] = "solid" };
                        }

                        glyph = synthesizedSolid.Value;
                    }
                }
                else if (floorChannel is not null || ceilingChannel is not null)
                {
                    int ceilVal = areaCeiling;
                    if (ceilingChannel is not null)
                    {
                        double rawC = (double)Fixed.ToDecimal(canvas.ChannelAt(ceilingChannel, x, y));
                        ceilVal = Math.Max(1, (int)Math.Round(ceilingOffset + (rawC * ceilingScale)));
                    }

                    int floorVal = 0;
                    if (floorChannel is not null)
                    {
                        double rawF = (double)Fixed.ToDecimal(canvas.ChannelAt(floorChannel, x, y));
                        floorVal = Math.Clamp((int)Math.Round(floorOffset + (rawF * floorScale)), 0, Math.Max(0, ceilVal - 1));
                    }

                    if (floorVal >= ceilVal)
                    {
                        ceilVal = floorVal + 1;
                    }

                    if (floorVal != 0 || ceilVal != areaCeiling)
                    {
                        floorOverride = floorVal;
                        ceilOverride = ceilVal;
                    }
                }

                string? resolvedTheme = null;
                string? resolvedRole = null;
                if (hasThemeResolution)
                {
                    if (terrainThemes.TryGetValue(terrain.Name, out string? tTheme))
                    {
                        resolvedTheme = tTheme;
                    }
                    else if (tagThemes.Count > 0)
                    {
                        foreach ((string ch, string themeName) in tagThemes)
                        {
                            if (canvas.ChannelAt(ch, x, y) > 0)
                            {
                                resolvedTheme = themeName;
                                break;
                            }
                        }
                    }

                    if (featureRoleAtCell.TryGetValue((x, y), out string? fRole))
                    {
                        resolvedRole = fRole;
                    }
                    else if (terrainRoles.TryGetValue(terrain.Name, out string? tRole))
                    {
                        resolvedRole = tRole;
                    }

                    // A role without a theme only applies when the area has a default theme.
                    if (resolvedTheme is null && resolvedRole is not null && areaDefaultTheme is null)
                    {
                        resolvedRole = null;
                    }
                }

                if (floorOverride is not null || ceilOverride is not null || resolvedTheme is not null || resolvedRole is not null)
                {
                    var key = (glyph, floorOverride, ceilOverride, resolvedTheme, resolvedRole);
                    if (!dynamicGlyphs.TryGetValue(key, out char synth))
                    {
                        synth = AllocGlyph();
                        JsonObject prof = glyph != '.' && profiles[glyph.ToString()] is JsonObject existing
                            ? existing.DeepClone().AsObject()
                            : new JsonObject();
                        if (floorOverride is int fv)
                        {
                            prof["floor"] = fv;
                        }

                        if (ceilOverride is int cv && cv != areaCeiling)
                        {
                            prof["ceiling"] = cv;
                        }

                        if (resolvedTheme is not null && prof["theme"] is null && prof["style"] is null)
                        {
                            prof["theme"] = resolvedTheme;
                        }

                        if (resolvedRole is not null && prof["role"] is null && prof["style"] is null)
                        {
                            prof["role"] = resolvedRole;
                        }

                        profiles[synth.ToString()] = prof;
                        dynamicGlyphs[key] = synth;
                    }

                    glyph = synth;
                }

                if (glyph != '.')
                {
                    anyNonDefault = true;
                }

                row[x] = glyph;
            }

            cellRows.Add((JsonNode)new string(row));
        }

        if (profiles.Count > 0)
        {
            voxelsObj["profiles"] = profiles;
        }

        if (anyNonDefault || hasEmitVoxels)
        {
            voxelsObj["cells"] = cellRows;
        }
    }

    /// <summary>The voxel profile the emitted area gives a cell, or null for its basic one.</summary>
    private static JsonObject? CellProfile(JsonObject voxels, int x, int y)
    {
        if (voxels["cells"] is not JsonArray rows || y < 0 || y >= rows.Count)
        {
            return null;
        }

        string? row = rows[y]?.GetValue<string>();
        if (row is null || x < 0 || x >= row.Length || row[x] == '.')
        {
            return null;
        }

        return voxels["profiles"]?[row[x].ToString()] as JsonObject;
    }

    private static int VoxelResolution(JsonObject voxels) => Math.Max(1, voxels["resolution"]?.GetValue<int>() ?? 8);

    private static double CellFloorZ(JsonObject? area, int x, int y)
    {
        if (area?["voxels"] is not JsonObject voxels)
        {
            return 0.0;
        }

        int floor = CellProfile(voxels, x, y)?["floor"]?.GetValue<int>() ?? 0;
        return (double)floor / VoxelResolution(voxels);
    }

    private static double CellCeilingZ(JsonObject? area, int x, int y)
    {
        if (area?["voxels"] is not JsonObject voxels)
        {
            return AreaMap.WallHeight;
        }

        int resolution = VoxelResolution(voxels);
        int ceiling = CellProfile(voxels, x, y)?["ceiling"]?.GetValue<int>()
            ?? voxels["ceiling"]?.GetValue<int>()
            ?? resolution;
        return (double)ceiling / resolution;
    }

    private static double WallInset(JsonObject? area)
    {
        if (area?["voxels"] is not JsonObject voxelsObj)
        {
            return 0.0;
        }

        int thickness = Math.Max(0, voxelsObj["wall_thickness"]?.GetValue<int>() ?? 1);
        return (double)thickness / VoxelResolution(voxelsObj);
    }

    private sealed record ResolvedWallMount(
        double X,
        double Y,
        double Z,
        int WallX,
        int WallY,
        string Face,
        string Facing,
        double Yaw);

    /// <summary>The sides of a cell, clockwise from the north: the step to the cell beyond, and the way its wall faces.</summary>
    private static readonly (string Face, int Dx, int Dy, string OutFacing, double OutYaw)[] WallSides =
    [
        ("north", 0, -1, "south", 180.0),
        ("east", 1, 0, "west", 270.0),
        ("south", 0, 1, "north", 0.0),
        ("west", -1, 0, "east", 90.0),
    ];

    /// <summary>
    /// The first of <see cref="WallSides"/> with a wall for something to hang on or stand against: one before rock or the
    /// map's border, else any, such as the partition between two rooms. Null where the cell has none.
    /// </summary>
    private static int? WallBeside(GenCanvas canvas, int x, int y)
    {
        int? any = null;
        for (int i = 0; i < WallSides.Length; i++)
        {
            (int nx, int ny) = (x + WallSides[i].Dx, y + WallSides[i].Dy);
            if (Edge(canvas, (x, y), (nx, ny)) != Side.Wall)
            {
                continue;
            }

            if (!canvas.InBounds(nx, ny) || canvas.TerrainAt(nx, ny).Solid)
            {
                return i;
            }

            any ??= i;
        }

        return any;
    }

    private static ResolvedWallMount? TryResolveWallMount(GenCanvas canvas, JsonObject? area, int x, int y, JsonElement template, double defaultHeight)
    {
        if (!template.TryGetProperty("mount", out JsonElement mountEl)
            || !string.Equals(mountEl.GetString(), "wall", StringComparison.Ordinal))
        {
            return null;
        }

        double mountHeight = template.TryGetProperty("mount_height", out JsonElement mhEl) ? mhEl.GetDouble() : defaultHeight;
        double mountOffset = template.TryGetProperty("mount_offset", out JsonElement moEl) ? moEl.GetDouble() : 0.06;
        string requestedFace = template.TryGetProperty("wall_face", out JsonElement wfEl) && wfEl.ValueKind == JsonValueKind.String
            ? wfEl.GetString()!.ToLowerInvariant()
            : "auto";
        int? chosen = requestedFace == "auto" ? WallBeside(canvas, x, y) : Array.FindIndex(WallSides, side => side.Face == requestedFace);
        if (chosen is not int index)
        {
            return null;
        }

        (string face, int dx, int dy, string outFacing, double outYaw) = WallSides[index];
        double inset = WallInset(area) + mountOffset;
        double px = face switch
        {
            "east" => x + 1.0 - inset,
            "west" => x + inset,
            _ => x + 0.5,
        };
        double py = face switch
        {
            "north" => y + inset,
            "south" => y + 1.0 - inset,
            _ => y + 0.5,
        };
        double pz = CellFloorZ(area, x, y) + mountHeight;
        return new ResolvedWallMount(
            Math.Round(px, 4),
            Math.Round(py, 4),
            Math.Round(pz, 4),
            x + dx,
            y + dy,
            face,
            outFacing,
            outYaw);
    }

    private static JsonObject WallMountJson(int atX, int atY, ResolvedWallMount mount) => new()
    {
        ["at"] = new JsonArray(atX, atY),
        ["wall_cell"] = new JsonArray(mount.WallX, mount.WallY),
        ["face"] = mount.Face,
    };

    private static void ApplyEmittedInteractables(JsonElement emit, GenCanvas canvas, JsonObject area)
    {
        if (!emit.TryGetProperty("interactables", out JsonElement byFeature) || byFeature.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        Dictionary<string, JsonElement> templates = byFeature.EnumerateObject()
            .ToDictionary(entry => entry.Name, entry => entry.Value, StringComparer.Ordinal);
        Dictionary<string, int> totals = canvas.Features
            .GroupBy(feature => feature.Kind, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        Dictionary<string, int> counts = new(StringComparer.Ordinal);

        JsonArray list = area["interactables"] as JsonArray ?? [];
        HashSet<string> usedIds = new(StringComparer.Ordinal);
        foreach (JsonNode? existing in list)
        {
            if (existing is JsonObject obj && obj["id"]?.GetValue<string>() is string existingId)
            {
                usedIds.Add(existingId);
            }
        }

        foreach (GenFeature feature in canvas.Features)
        {
            if (!templates.TryGetValue(feature.Kind, out JsonElement template))
            {
                continue;
            }

            int ordinal = counts.TryGetValue(feature.Kind, out int seen) ? seen + 1 : 1;
            counts[feature.Kind] = ordinal;
            string baseId = template.TryGetProperty("id", out JsonElement customId) && customId.ValueKind == JsonValueKind.String
                ? customId.GetString()!
                : feature.Kind;
            string itemId = totals[feature.Kind] == 1 && template.TryGetProperty("id", out _) && usedIds.Add(baseId)
                ? baseId
                : NextUniqueId(baseId, usedIds, ref ordinal);
            counts[feature.Kind] = Math.Max(counts[feature.Kind], ordinal - 1);

            double floorZ = CellFloorZ(area, feature.X, feature.Y);
            ResolvedWallMount? wallMount = TryResolveWallMount(canvas, area, feature.X, feature.Y, template, defaultHeight: 0.65);

            JsonObject entry = new() { ["id"] = itemId };
            foreach (JsonProperty prop in template.EnumerateObject())
            {
                if (prop.Name is "id" or "pos" or "z_offset" or "sprite_height" or "mount" or "mount_height" or "mount_offset" or "wall_face")
                {
                    continue;
                }

                entry[prop.Name] = JsonNode.Parse(prop.Value.GetRawText());
            }

            if (!entry.ContainsKey("height") && template.TryGetProperty("sprite_height", out JsonElement shEl))
            {
                entry["height"] = JsonNode.Parse(shEl.GetRawText());
            }

            if (wallMount is not null)
            {
                entry["pos"] = new JsonArray(wallMount.X, wallMount.Y, wallMount.Z);
                entry["wall_mount"] = WallMountJson(feature.X, feature.Y, wallMount);
                if (!entry.ContainsKey("yaw"))
                {
                    entry["yaw"] = wallMount.Yaw;
                }
            }
            else
            {
                double zOffset = template.TryGetProperty("z_offset", out JsonElement zEl)
                    ? zEl.GetDouble()
                    : (template.TryGetProperty("mount", out JsonElement mEl) && string.Equals(mEl.GetString(), "wall", StringComparison.Ordinal)
                        ? (template.TryGetProperty("mount_height", out JsonElement mhEl) ? mhEl.GetDouble() : 0.65)
                        : 0.0);
                entry["pos"] = new JsonArray(feature.X + 0.5, feature.Y + 0.5, Math.Round(floorZ + zOffset, 4));
            }

            list.Add((JsonNode?)entry);
        }

        if (list.Count > 0)
        {
            area["interactables"] = list;
        }
    }

    private static void ApplyEmittedLights(JsonElement emit, GenCanvas canvas, JsonObject area)
    {
        if (!emit.TryGetProperty("lights", out JsonElement byFeature) || byFeature.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        Dictionary<string, JsonElement> templates = byFeature.EnumerateObject()
            .ToDictionary(entry => entry.Name, entry => entry.Value, StringComparer.Ordinal);
        Dictionary<string, int> totals = canvas.Features
            .GroupBy(feature => feature.Kind, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        Dictionary<string, int> counts = new(StringComparer.Ordinal);

        // The area's own list, which every renderer shows: a place_mesh block would change which renderer draws the area.
        JsonArray list = area["lights"] as JsonArray ?? [];
        HashSet<string> usedIds = new(StringComparer.Ordinal);
        foreach (JsonNode? existing in list.Concat(area["place_mesh"]?["lights"] as JsonArray ?? []))
        {
            if (existing is JsonObject obj && obj["id"]?.GetValue<string>() is string existingId)
            {
                usedIds.Add(existingId);
            }
        }

        foreach (GenFeature feature in canvas.Features)
        {
            if (!templates.TryGetValue(feature.Kind, out JsonElement template))
            {
                continue;
            }

            int ordinal = counts.TryGetValue(feature.Kind, out int seen) ? seen + 1 : 1;
            counts[feature.Kind] = ordinal;
            string baseId = template.TryGetProperty("id", out JsonElement customId) && customId.ValueKind == JsonValueKind.String
                ? customId.GetString()!
                : feature.Kind;
            string lightId = totals[feature.Kind] == 1 && template.TryGetProperty("id", out _) && usedIds.Add(baseId)
                ? baseId
                : NextUniqueId(baseId, usedIds, ref ordinal);
            counts[feature.Kind] = Math.Max(counts[feature.Kind], ordinal - 1);

            double height = template.TryGetProperty("height", out JsonElement hEl) ? hEl.GetDouble() : 0.75;
            double floorZ = CellFloorZ(area, feature.X, feature.Y);
            ResolvedWallMount? wallMount = TryResolveWallMount(canvas, area, feature.X, feature.Y, template, defaultHeight: height);
            bool underCeiling = template.TryGetProperty("mount", out JsonElement mountEl) && mountEl.GetString() == "ceiling";

            JsonObject entry = new() { ["id"] = lightId };
            foreach (JsonProperty prop in template.EnumerateObject())
            {
                if (prop.Name is "id" or "pos" or "height" or "mount" or "mount_height" or "mount_offset" or "wall_face" or "drop")
                {
                    continue;
                }

                entry[prop.Name] = JsonNode.Parse(prop.Value.GetRawText());
            }

            if (wallMount is not null)
            {
                entry["pos"] = new JsonArray(wallMount.X, wallMount.Y, wallMount.Z);
                entry["wall_mount"] = WallMountJson(feature.X, feature.Y, wallMount);
            }
            else if (underCeiling)
            {
                double drop = template.TryGetProperty("drop", out JsonElement dropEl) ? dropEl.GetDouble() : DefaultCeilingDrop;
                entry["pos"] = new JsonArray(feature.X + 0.5, feature.Y + 0.5, Math.Round(CellCeilingZ(area, feature.X, feature.Y) - drop, 4));
            }
            else
            {
                entry["pos"] = new JsonArray(feature.X + 0.5, feature.Y + 0.5, Math.Round(floorZ + height, 4));
            }

            list.Add((JsonNode?)entry);
        }

        if (list.Count > 0)
        {
            area["lights"] = list;
        }
    }

    private static void ApplyEmittedObjects(JsonElement emit, GenCanvas canvas, JsonObject area)
    {
        if (!emit.TryGetProperty("objects", out JsonElement byFeature) || byFeature.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        Dictionary<string, JsonElement> templates = byFeature.EnumerateObject()
            .ToDictionary(entry => entry.Name, entry => entry.Value, StringComparer.Ordinal);
        Dictionary<string, int> totals = canvas.Features
            .GroupBy(feature => feature.Kind, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        Dictionary<string, int> counts = new(StringComparer.Ordinal);

        JsonArray list = area["objects"] as JsonArray ?? [];
        HashSet<string> usedIds = new(StringComparer.Ordinal);
        foreach (JsonNode? existing in list)
        {
            if (existing is JsonObject obj && obj["id"]?.GetValue<string>() is string existingId)
            {
                usedIds.Add(existingId);
            }
        }

        foreach (GenFeature feature in canvas.Features)
        {
            if (!templates.TryGetValue(feature.Kind, out JsonElement template))
            {
                continue;
            }

            int ordinal = counts.TryGetValue(feature.Kind, out int seen) ? seen + 1 : 1;
            counts[feature.Kind] = ordinal;
            string baseId = template.TryGetProperty("id", out JsonElement customId) && customId.ValueKind == JsonValueKind.String
                ? customId.GetString()!
                : feature.Kind;
            string objectId = totals[feature.Kind] == 1 && template.TryGetProperty("id", out _) && usedIds.Add(baseId)
                ? baseId
                : NextUniqueId(baseId, usedIds, ref ordinal);
            counts[feature.Kind] = Math.Max(counts[feature.Kind], ordinal - 1);

            JsonObject entry = new() { ["id"] = objectId };
            foreach (JsonProperty prop in template.EnumerateObject())
            {
                if (prop.Name is "id" or "at")
                {
                    continue;
                }

                entry[prop.Name] = JsonNode.Parse(prop.Value.GetRawText());
            }

            entry["at"] = new JsonArray(feature.X, feature.Y);
            list.Add((JsonNode?)entry);
        }

        if (list.Count > 0)
        {
            area["objects"] = list;
        }
    }

    private static void ApplyEmittedCharacters(JsonElement emit, GenCanvas canvas, JsonObject area)
    {
        if (!emit.TryGetProperty(AreaCharacters.FieldName, out JsonElement byFeature) || byFeature.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        Dictionary<string, JsonElement> templates = byFeature.EnumerateObject()
            .ToDictionary(entry => entry.Name, entry => entry.Value, StringComparer.Ordinal);
        Dictionary<string, int> totals = canvas.Features
            .GroupBy(feature => feature.Kind, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        Dictionary<string, int> counts = new(StringComparer.Ordinal);

        JsonArray list = area[AreaCharacters.FieldName] as JsonArray ?? [];
        HashSet<string> usedIds = new(StringComparer.Ordinal);
        foreach (JsonNode? existing in list)
        {
            if (existing is JsonObject obj && obj["id"]?.GetValue<string>() is string existingId)
            {
                usedIds.Add(existingId);
            }
        }

        foreach (GenFeature feature in canvas.Features)
        {
            if (!templates.TryGetValue(feature.Kind, out JsonElement template))
            {
                continue;
            }

            int ordinal = counts.TryGetValue(feature.Kind, out int seen) ? seen + 1 : 1;
            counts[feature.Kind] = ordinal;
            string baseId = template.TryGetProperty("id", out JsonElement customId) && customId.ValueKind == JsonValueKind.String
                ? customId.GetString()!
                : feature.Kind;
            string ownId = totals[feature.Kind] == 1 && template.TryGetProperty("id", out _) && usedIds.Add(baseId)
                ? baseId
                : NextUniqueId(baseId, usedIds, ref ordinal);
            counts[feature.Kind] = Math.Max(counts[feature.Kind], ordinal - 1);

            JsonObject entry = new() { ["id"] = ownId };
            foreach (JsonProperty prop in template.EnumerateObject())
            {
                if (prop.Name is "id")
                {
                    continue;
                }

                entry[prop.Name] = JsonNode.Parse(prop.Value.GetRawText());
            }

            JsonObject position = entry["position"] as JsonObject ?? [];
            position["at"] = new JsonArray(feature.X, feature.Y);
            entry["position"] = position;
            list.Add((JsonNode?)entry);
        }

        if (list.Count > 0)
        {
            area[AreaCharacters.FieldName] = list;
        }
    }

    private static void ApplyMeshKitCells(JsonElement emit, GenCanvas canvas, JsonObject area)
    {
        if (!emit.TryGetProperty("mesh_kit_cells", out JsonElement byFeature)
            || area["mesh_kit"] is not JsonObject meshKitObj)
        {
            return;
        }

        Dictionary<string, JsonElement> templates = byFeature.EnumerateObject()
            .ToDictionary(entry => entry.Name, entry => entry.Value, StringComparer.Ordinal);
        SortedDictionary<(int Y, int X), JsonObject> merged = [];

        if (meshKitObj["cells"] is JsonArray existingCells)
        {
            foreach (JsonNode? node in existingCells)
            {
                if (node is JsonObject obj && obj["at"] is JsonArray at && at.Count == 2)
                {
                    int x = at[0]!.GetValue<int>();
                    int y = at[1]!.GetValue<int>();
                    merged[(y, x)] = obj.DeepClone().AsObject();
                }
            }
        }

        foreach (GenFeature feature in canvas.Features)
        {
            if (!templates.TryGetValue(feature.Kind, out JsonElement template))
            {
                continue;
            }

            (int y, int x) = (feature.Y, feature.X);
            if (!merged.TryGetValue((y, x), out JsonObject? cell))
            {
                cell = new JsonObject { ["at"] = new JsonArray(x, y) };
                merged[(y, x)] = cell;
            }

            foreach (JsonProperty prop in template.EnumerateObject())
            {
                if (cell.ContainsKey(prop.Name))
                {
                    continue;
                }

                if (prop.Name == "yaw" && prop.Value.ValueKind == JsonValueKind.String
                    && prop.Value.GetString() == "auto")
                {
                    cell["yaw"] = AutoYaw(canvas, x, y);
                }
                else
                {
                    cell[prop.Name] = JsonNode.Parse(prop.Value.GetRawText());
                }
            }
        }

        if (merged.Count > 0)
        {
            meshKitObj["cells"] = new JsonArray(merged.Values.Select(c => (JsonNode)c).ToArray());
        }
    }

    private static int AutoYaw(GenCanvas canvas, int x, int y)
    {
        (int Yaw, int Dx, int Dy)[] dirs = [(0, 0, -1), (90, 1, 0), (180, 0, 1), (270, -1, 0)];
        foreach ((int yaw, int dx, int dy) in dirs)
        {
            int nx = x + dx;
            int ny = y + dy;
            if (canvas.InBounds(nx, ny) && Edge(canvas, (x, y), (nx, ny)) != Side.Wall)
            {
                return yaw;
            }
        }

        return 0;
    }

    /// <summary>
    /// Builds the companion <c>tactics</c> definition when <c>emit.tactics</c> is declared,
    /// placing the party body and any feature-placed bodies on the generated canvas; returns
    /// null when the generator declares no <c>emit.tactics</c>.
    /// </summary>
    public static JsonObject? Tactics(Definition generator, GenCanvas canvas, string? areaId = null, string? targetModule = null)
    {
        JsonElement emit = generator.Json.GetProperty("emit");
        if (!emit.TryGetProperty("tactics", out JsonElement tactics))
        {
            return null;
        }

        string id = areaId ?? (emit.TryGetProperty("id", out JsonElement givenId) ? givenId.GetString()! : generator.Id);
        string view = emit.GetProperty("view").GetString()!;
        bool qualify = targetModule is not null && !string.Equals(targetModule, generator.Module, StringComparison.Ordinal);
        bool isContinuous = emit.TryGetProperty("area", out JsonElement emitAreaEl)
            && emitAreaEl.TryGetProperty("continuous", out _);
        JsonObject? heightArea = null;
        if (isContinuous && (emit.TryGetProperty("voxels", out _) || emitAreaEl.TryGetProperty("voxels", out _)))
        {
            heightArea = new JsonObject();
            if (emitAreaEl.TryGetProperty("renderer", out JsonElement rEl))
            {
                heightArea["renderer"] = rEl.GetString();
            }

            if (emitAreaEl.TryGetProperty("voxels", out JsonElement vEl))
            {
                heightArea["voxels"] = JsonNode.Parse(vEl.GetRawText());
            }

            ApplyEmittedVoxels(generator, emit, canvas, heightArea, null);
        }

        JsonArray bodies = [];
        HashSet<string> usedIds = new(StringComparer.Ordinal);

        if (tactics.TryGetProperty("party", out JsonElement party))
        {
            JsonObject entry = new();
            string partyId = party.TryGetProperty("id", out JsonElement pid) ? pid.GetString()! : "party";
            usedIds.Add(partyId);
            entry["id"] = partyId;
            foreach (JsonProperty prop in party.EnumerateObject())
            {
                if (prop.Name == "id")
                {
                    continue;
                }

                entry[prop.Name] = prop.Name == "body" && qualify
                    ? Qualify(prop.Value.GetString()!, generator.Module)
                    : JsonNode.Parse(prop.Value.GetRawText());
            }

            entry["party"] = true;
            bodies.Add((JsonNode?)entry);
        }

        if (tactics.TryGetProperty("bodies", out JsonElement byFeature))
        {
            Dictionary<string, JsonElement> templates = byFeature.EnumerateObject()
                .ToDictionary(entry => entry.Name, entry => entry.Value, StringComparer.Ordinal);
            Dictionary<string, int> totals = canvas.Features
                .GroupBy(feature => feature.Kind, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
            Dictionary<string, int> counts = new(StringComparer.Ordinal);

            foreach (GenFeature feature in canvas.Features)
            {
                if (!templates.TryGetValue(feature.Kind, out JsonElement template))
                {
                    continue;
                }

                int ordinal = counts.TryGetValue(feature.Kind, out int seen) ? seen + 1 : 1;
                counts[feature.Kind] = ordinal;
                string baseId = template.TryGetProperty("id", out JsonElement customId) ? customId.GetString()! : feature.Kind;
                string bodyId = totals[feature.Kind] == 1 && template.TryGetProperty("id", out _)
                    ? baseId
                    : $"{baseId}_{ordinal}";
                while (!usedIds.Add(bodyId))
                {
                    ordinal++;
                    bodyId = $"{baseId}_{ordinal}";
                }

                JsonObject entry = new() { ["id"] = bodyId };
                foreach (JsonProperty prop in template.EnumerateObject())
                {
                    if (prop.Name is "id" or "patrol" or "mount" or "mount_height" or "mount_offset" or "wall_face")
                    {
                        continue;
                    }

                    if (qualify && prop.Name is "body" or "behavior" or "on_defeat" or "formation")
                    {
                        entry[prop.Name] = Qualify(prop.Value.GetString()!, generator.Module);
                    }
                    else if (qualify && prop.Name == "members")
                    {
                        JsonArray members = new();
                        foreach (JsonElement member in prop.Value.EnumerateArray())
                        {
                            JsonObject copy = JsonNode.Parse(member.GetRawText())!.AsObject();
                            if (copy["character"]?.GetValue<string>() is string made)
                            {
                                copy["character"] = Qualify(made, generator.Module);
                            }

                            members.Add((JsonNode?)copy);
                        }

                        entry["members"] = members;
                    }
                    else
                    {
                        entry[prop.Name] = JsonNode.Parse(prop.Value.GetRawText());
                    }
                }

                ResolvedWallMount? wallMount = TryResolveWallMount(canvas, heightArea, feature.X, feature.Y, template, defaultHeight: 0.65);

                entry["at"] = new JsonArray(feature.X, feature.Y);
                if (!entry.ContainsKey("facing"))
                {
                    entry["facing"] = wallMount?.Facing ?? FirstOpenFacing(canvas, view, feature.X, feature.Y);
                }

                if (wallMount is not null)
                {
                    entry["wall_mount"] = WallMountJson(feature.X, feature.Y, wallMount);
                }

                if (isContinuous)
                {
                    if (!entry.ContainsKey("pos"))
                    {
                        if (wallMount is not null)
                        {
                            entry["pos"] = new JsonArray(wallMount.X, wallMount.Y, wallMount.Z);
                        }
                        else
                        {
                            double floorZ = CellFloorZ(heightArea, feature.X, feature.Y);
                            entry["pos"] = new JsonArray(feature.X + 0.5, feature.Y + 0.5, Math.Round(floorZ, 4));
                        }
                    }

                    if (!entry.ContainsKey("yaw"))
                    {
                        double yaw = wallMount?.Yaw ?? (entry["facing"]?.GetValue<string>() switch
                        {
                            "east" => 90.0,
                            "south" => 180.0,
                            "west" => 270.0,
                            _ => 0.0,
                        });
                        entry["yaw"] = yaw;
                    }
                }

                if (template.TryGetProperty("patrol", out JsonElement patrolEl))
                {
                    JsonArray? route = PatrolRoute(canvas, view, (feature.X, feature.Y), patrolEl.GetInt32());
                    if (route is not null)
                    {
                        entry["route"] = route;
                    }
                }

                bodies.Add((JsonNode?)entry);
            }
        }

        JsonObject result = new()
        {
            ["type"] = "tactics",
            ["id"] = id,
            ["area"] = id,
            ["bodies"] = bodies,
        };

        if (tactics.TryGetProperty("nav_points", out JsonElement navPointMap) && navPointMap.ValueKind == JsonValueKind.Object)
        {
            JsonObject navPoints = new();
            foreach (JsonProperty mapping in navPointMap.EnumerateObject())
            {
                string? featureKind = mapping.Value.GetString();
                if (string.IsNullOrWhiteSpace(featureKind))
                {
                    continue;
                }

                JsonArray pts = [];
                foreach (GenFeature feature in canvas.Features)
                {
                    if (!string.Equals(feature.Kind, featureKind, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    double floorZ = isContinuous ? Math.Round(CellFloorZ(heightArea, feature.X, feature.Y), 4) : 0.0;
                    pts.Add(new JsonArray(feature.X + 0.5, feature.Y + 0.5, floorZ));
                }

                if (pts.Count > 0)
                {
                    navPoints[mapping.Name] = pts;
                }
            }

            if (navPoints.Count > 0)
            {
                result["nav_points"] = navPoints;
            }
        }

        return result;
    }

    /// <summary>An emitted definition (or array of definitions) as file text: indented, with coordinate pairs kept on one line.</summary>
    public static string FileText(JsonNode node)
    {
        string text = node.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        return Regex.Replace(text, @"\[\s+(-?\d+),\s+(-?\d+)\s+\]", "[$1, $2]") + "\n";
    }

    /// <summary>The canvas as an area map: walls between solid and passable cells and between regions, except where layers left a door or opening.</summary>
    public static List<string> MapRows(GenCanvas canvas)
    {
        List<string> rows = [];
        for (int y = 0; y <= canvas.Height; y++)
        {
            StringBuilder edges = new("+");
            for (int x = 0; x < canvas.Width; x++)
            {
                edges.Append(EdgeText(Edge(canvas, (x, y - 1), (x, y)), horizontal: true)).Append('+');
            }

            rows.Add(edges.ToString());
            if (y == canvas.Height)
            {
                break;
            }

            StringBuilder cellRow = new();
            for (int x = 0; x <= canvas.Width; x++)
            {
                cellRow.Append(EdgeText(Edge(canvas, (x - 1, y), (x, y)), horizontal: false));
                if (x < canvas.Width)
                {
                    cellRow.Append("  ");
                }
            }

            rows.Add(cellRow.ToString());
        }

        return rows;
    }

    private enum Side
    {
        Wall,
        Open,
        Door,
        Secret,
        OneWayNorth,
        OneWaySouth,
        OneWayEast,
        OneWayWest,
    }

    private static Side Edge(GenCanvas canvas, (int X, int Y) a, (int X, int Y) b)
    {
        bool inA = canvas.InBounds(a.X, a.Y);
        bool inB = canvas.InBounds(b.X, b.Y);
        if (!inA || !inB)
        {
            return Side.Wall;
        }

        bool solidA = canvas.TerrainAt(a.X, a.Y).Solid;
        bool solidB = canvas.TerrainAt(b.X, b.Y).Solid;
        if (solidA && solidB)
        {
            return Side.Open;
        }

        if (solidA || solidB)
        {
            return Side.Wall;
        }

        return canvas.EdgeBetween(a.X, a.Y, b.X, b.Y) switch
        {
            GenEdge.Door => Side.Door,
            GenEdge.Secret => Side.Secret,
            GenEdge.OneWayNorth => Side.OneWayNorth,
            GenEdge.OneWaySouth => Side.OneWaySouth,
            GenEdge.OneWayEast => Side.OneWayEast,
            GenEdge.OneWayWest => Side.OneWayWest,
            GenEdge.Open => Side.Open,
            GenEdge.Wall => Side.Wall,
            _ => canvas.RegionAt(a.X, a.Y) == canvas.RegionAt(b.X, b.Y) ? Side.Open : Side.Wall,
        };
    }

    private static string EdgeText(Side side, bool horizontal) => (side, horizontal) switch
    {
        (Side.Wall, true) => "--",
        (Side.Door, true) => "DD",
        (Side.Secret, true) => "SS",
        (Side.OneWayNorth, true) => "^^",
        (Side.OneWaySouth, true) => "vv",
        (Side.Open, true) => "  ",
        (Side.Wall, false) => "|",
        (Side.Door, false) => "D",
        (Side.Secret, false) => "S",
        (Side.OneWayEast, false) => ">",
        (Side.OneWayWest, false) => "<",
        _ => " ",
    };

    private static JsonObject Tilemap(JsonElement emit, GenCanvas canvas)
    {
        Dictionary<string, char> tiles = emit.TryGetProperty("tiles", out JsonElement mapped)
            ? mapped.EnumerateObject().ToDictionary(entry => entry.Name, entry => entry.Value.GetString()![0], StringComparer.Ordinal)
            : [];
        char[][] grid = new char[canvas.Height][];
        for (int y = 0; y < canvas.Height; y++)
        {
            grid[y] = new char[canvas.Width];
            for (int x = 0; x < canvas.Width; x++)
            {
                GenTerrain terrain = canvas.TerrainAt(x, y);
                grid[y][x] = tiles.TryGetValue(terrain.Name, out char glyph) ? glyph : terrain.Glyph;
            }
        }

        if (emit.TryGetProperty("door", out JsonElement door))
        {
            char doorGlyph = door.GetString()![0];
            foreach (((int X, int Y) a, (int X, int Y) b, GenEdge edge) in canvas.MarkedEdges())
            {
                if (edge == GenEdge.Door && canvas.Passable(a.X, a.Y) && canvas.Passable(b.X, b.Y))
                {
                    // The door stands on the side outside the region it leads into.
                    (int X, int Y) at = canvas.RegionAt(a.X, a.Y) <= canvas.RegionAt(b.X, b.Y) ? a : b;
                    grid[at.Y][at.X] = doorGlyph;
                }
            }
        }

        JsonArray layers = new();
        if (emit.TryGetProperty("ground", out JsonElement groundGlyph))
        {
            char ground = groundGlyph.GetString()![0];
            layers.Add((JsonNode?)new JsonArray(grid.Select(row => (JsonNode)new string(ground, row.Length)).ToArray()));
            layers.Add((JsonNode?)new JsonArray(grid.Select(row => (JsonNode)new string(row.Select(glyph => glyph == ground ? ' ' : glyph).ToArray())).ToArray()));
        }
        else
        {
            layers.Add((JsonNode?)new JsonArray(grid.Select(row => (JsonNode)new string(row)).ToArray()));
        }

        JsonObject tilemap = new()
        {
            ["tileset"] = emit.GetProperty("tileset").GetString(),
            ["layers"] = layers,
        };
        if (emit.TryGetProperty("zoom", out JsonElement zoom))
        {
            tilemap["zoom"] = zoom.GetDecimal();
        }

        return tilemap;
    }

    private static JsonArray Cells(Definition generator, JsonElement emit, GenCanvas canvas)
    {
        SortedDictionary<(int Y, int X), JsonObject> cells = [];
        Dictionary<string, JsonElement> fields = emit.TryGetProperty("cells", out JsonElement byFeature)
            ? byFeature.EnumerateObject().ToDictionary(entry => entry.Name, entry => entry.Value, StringComparer.Ordinal)
            : [];
        Dictionary<(int Y, int X, string Field), string> givenBy = [];
        foreach (GenFeature feature in canvas.Features)
        {
            bool hasEmit = fields.TryGetValue(feature.Kind, out JsonElement cellFields);
            bool hasFeature = feature.Fields is not null;
            if (!hasEmit && !hasFeature)
            {
                continue;
            }

            if (!cells.TryGetValue((feature.Y, feature.X), out JsonObject? cell))
            {
                cell = new JsonObject { ["at"] = new JsonArray(feature.X, feature.Y) };
                cells[(feature.Y, feature.X)] = cell;
            }

            // Merge emit.cells[kind] first, then layer-provided feature.Fields on top for this feature;
            // still diagnose conflicts between two distinct features standing on the same cell.
            Dictionary<string, JsonNode?> merged = new(StringComparer.Ordinal);
            if (hasEmit)
            {
                foreach (JsonProperty field in cellFields.EnumerateObject())
                {
                    merged[field.Name] = JsonNode.Parse(field.Value.GetRawText());
                }
            }

            if (feature.Fields is JsonElement ownFields)
            {
                foreach (JsonProperty field in ownFields.EnumerateObject())
                {
                    merged[field.Name] = JsonNode.Parse(field.Value.GetRawText());
                }
            }

            foreach ((string fieldName, JsonNode? value) in merged)
            {
                if (cell[fieldName] is JsonNode existing && !JsonNode.DeepEquals(existing, value))
                {
                    (string module, string file, string path) = generator.DiagnosticLocation($"$.emit.cells.{feature.Kind}.{fieldName}");
                    throw new RuleFailure(new ModuleDiagnostic(
                        "gen.emit",
                        $"Features '{givenBy[(feature.Y, feature.X, fieldName)]}' and '{feature.Kind}' both stand at [{feature.X}, {feature.Y}] and give it a different \"{fieldName}\". Keep them apart (place's spacing or where) or give them the same value.",
                        module,
                        file,
                        path));
                }

                cell[fieldName] = value;
                givenBy[(feature.Y, feature.X, fieldName)] = feature.Kind;
            }
        }

        return new JsonArray(cells.Values.Select(cell => (JsonNode)cell).ToArray());
    }

    private static JsonArray Doors(JsonElement emit, GenCanvas canvas)
    {
        bool hasDefault = emit.TryGetProperty("doors", out JsonElement defaultFields);
        List<((int X, int Y) A, (int X, int Y) B, JsonElement? EdgeFields)> candidates = [];
        foreach (((int X, int Y) a, (int X, int Y) b, GenEdge edge) in canvas.MarkedEdges())
        {
            if (edge != GenEdge.Door || !canvas.Passable(a.X, a.Y) || !canvas.Passable(b.X, b.Y))
            {
                continue;
            }

            JsonElement? edgeFields = canvas.EdgeFieldsBetween(a.X, a.Y, b.X, b.Y);
            if (hasDefault || edgeFields is not null)
            {
                candidates.Add((a, b, edgeFields));
            }
        }

        JsonArray doors = [];
        HashSet<string> usedIds = new(StringComparer.Ordinal);
        int nextOrdinal = 1;
        foreach (((int X, int Y) a, (int X, int Y) b, JsonElement? edgeFields) in candidates)
        {
            JsonObject door = new();
            if (hasDefault)
            {
                foreach (JsonProperty field in defaultFields.EnumerateObject())
                {
                    door[field.Name] = JsonNode.Parse(field.Value.GetRawText());
                }
            }

            if (edgeFields is JsonElement specific)
            {
                foreach (JsonProperty field in specific.EnumerateObject())
                {
                    door[field.Name] = JsonNode.Parse(field.Value.GetRawText());
                }
            }

            string baseId = door["id"]?.GetValue<string>() ?? "door";
            string id = door.ContainsKey("id") && candidates.Count == 1 && usedIds.Add(baseId)
                ? baseId
                : NextUniqueId(baseId, usedIds, ref nextOrdinal);
            door["id"] = id;
            door["at"] = new JsonArray(a.X, a.Y);
            door["facing"] = b.X > a.X ? "east" : "south";
            doors.Add((JsonNode?)door);
        }

        return doors;
    }

    private static string NextUniqueId(string prefix, HashSet<string> used, ref int ordinal)
    {
        while (true)
        {
            string candidate = $"{prefix}_{ordinal++}";
            if (used.Add(candidate))
            {
                return candidate;
            }
        }
    }

    private static string Qualify(string reference, string module) =>
        reference.Contains(':', StringComparison.Ordinal) ? reference : $"{module}:{reference}";

    private static string FirstOpenFacing(GenCanvas canvas, string view, int x, int y) =>
        Facings
            .Where(direction => Opens(canvas, view, (x, y), (x + direction.Dx, y + direction.Dy)))
            .Select(direction => direction.Name)
            .FirstOrDefault() ?? "north";

    private static string? MountOf(JsonElement emitVoxels, GenFeature feature) =>
        emitVoxels.ValueKind == JsonValueKind.Object && emitVoxels.TryGetProperty("feature_mounts", out JsonElement mounts) ? mounts.OptionalText(feature.Kind) : null;

    /// <summary>
    /// How many quarters clockwise the prop on <paramref name="feature"/> is turned: until its own north is at the wall
    /// it is mounted on, or else across to face its first open side.
    /// </summary>
    private static int PropTurn(JsonElement emitVoxels, GenCanvas canvas, GenFeature feature) =>
        MountOf(emitVoxels, feature) == "wall" && WallBeside(canvas, feature.X, feature.Y) is int side
            ? side
            : FirstOpenFacing(canvas, "first_person", feature.X, feature.Y) is "east" or "west" ? 1 : 0;

    private static JsonArray? PatrolRoute(GenCanvas canvas, string view, (int X, int Y) start, int maxSteps)
    {
        if (maxSteps < 2)
        {
            return null;
        }

        List<(int X, int Y)> leg = [start];
        HashSet<(int X, int Y)> visited = [start];
        (int Dx, int Dy)? preferred = null;
        while (leg.Count < maxSteps)
        {
            (int cx, int cy) = leg[^1];
            (int X, int Y)? next = null;
            if (preferred is (int pdx, int pdy))
            {
                (int X, int Y) straight = (cx + pdx, cy + pdy);
                if (!visited.Contains(straight) && CanPatrolStep(canvas, view, (cx, cy), straight))
                {
                    next = straight;
                }
            }

            if (next is null)
            {
                foreach ((_, int dx, int dy) in Facings)
                {
                    (int X, int Y) candidate = (cx + dx, cy + dy);
                    if (!visited.Contains(candidate) && CanPatrolStep(canvas, view, (cx, cy), candidate))
                    {
                        next = candidate;
                        preferred = (dx, dy);
                        break;
                    }
                }
            }

            if (next is null)
            {
                break;
            }

            leg.Add(next.Value);
            visited.Add(next.Value);
        }

        if (leg.Count < 2)
        {
            return null;
        }

        JsonArray route = [];
        foreach ((int x, int y) in leg)
        {
            route.Add((JsonNode?)new JsonArray(x, y));
        }

        for (int index = leg.Count - 2; index >= 1; index--)
        {
            route.Add((JsonNode?)new JsonArray(leg[index].X, leg[index].Y));
        }

        return route;
    }

    private static bool CanPatrolStep(GenCanvas canvas, string view, (int X, int Y) from, (int X, int Y) to)
    {
        if (!canvas.InBounds(to.X, to.Y) || !canvas.Passable(to.X, to.Y))
        {
            return false;
        }

        return view == "overhead" || Edge(canvas, from, to) == Side.Open;
    }

    private static JsonObject Entries(Definition generator, JsonElement emit, GenCanvas canvas, string view)
    {
        JsonObject entries = new();
        if (!emit.TryGetProperty("entries", out JsonElement named))
        {
            return entries;
        }

        foreach (JsonProperty entry in named.EnumerateObject())
        {
            string kind = entry.Value.GetString()!;
            GenFeature? feature = canvas.Features.FirstOrDefault(each => each.Kind == kind);
            if (feature is null)
            {
                (string module, string file, string path) = generator.DiagnosticLocation($"$.emit.entries.{entry.Name}");
                throw new RuleFailure(new ModuleDiagnostic(
                    "gen.emit",
                    $"Entry '{entry.Name}' stands on a '{kind}' feature, but no layer placed one. Add a place layer for it, or a require check such as {{ \"connected\": [\"{kind}\"] }} so attempts without one are retried.",
                    module,
                    file,
                    path));
            }

            string facing = Facings
                .Where(direction => Opens(canvas, view, (feature.X, feature.Y), (feature.X + direction.Dx, feature.Y + direction.Dy)))
                .Select(direction => direction.Name)
                .FirstOrDefault() ?? "north";
            entries[entry.Name] = new JsonObject
            {
                ["at"] = new JsonArray(feature.X, feature.Y),
                ["facing"] = facing,
            };
        }

        return entries;
    }

    private static bool Opens(GenCanvas canvas, string view, (int X, int Y) from, (int X, int Y) to)
    {
        if (!canvas.InBounds(to.X, to.Y) || !canvas.Passable(to.X, to.Y))
        {
            return false;
        }

        return view == "overhead" || Edge(canvas, from, to) != Side.Wall;
    }
}
