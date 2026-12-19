using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Scripts;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>
/// The named presentation cues a script asks for, on top of <c>play_sound</c>, <c>spawn_fx</c>,
/// <c>set_light</c> and <c>tween_object</c>: an area's atmosphere and sky (<c>set_atmosphere</c>),
/// saved decal stamps (<c>set_decal</c>), a camera cue (<c>camera_cue</c>) and map cell changes
/// (<c>change_cells</c>). Each is checked against what's loaded when it applies; what it changes is
/// saved game state or a fact, so headless <c>tales play</c> records it and the Game draws it.
/// Registered by <see cref="RpgScriptsDomain"/>.
/// </summary>
internal static class PresentationCues
{
    private static readonly ObjectKind Atmosphere = DefinitionTypes.AreaAtmosphereFieldKind;

    private static FieldKind AtmosphereField(string name) => Atmosphere.Fields.Single(field => field.Name == name).Kind;

    public static DefinitionType SetAtmosphereOp { get; } = new(
        "set_atmosphere",
        "Overrides an area's atmosphere at runtime: each of fog, bloom, wind and precipitation given replaces the authored block (same fields as area.atmosphere), and sky replaces area.sky's colours. Saved with the game; presentation eases into it over transition seconds.",
        [
            new("fog", AtmosphereField("fog"), false, "Replacement distance fog (as area.atmosphere.fog)."),
            new("bloom", AtmosphereField("bloom"), false, "Replacement bloom (as area.atmosphere.bloom)."),
            new("wind", AtmosphereField("wind"), false, "Replacement wind (as area.atmosphere.wind)."),
            new("precipitation", AtmosphereField("precipitation"), false, "Replacement weather particles (as area.atmosphere.precipitation); drops 0 stops them."),
            new("sky", new ObjectKind(
            [
                new("color", new TextKind(), false, "Zenith colour (#rgb or #rrggbb)."),
                new("horizon", new TextKind(), false, "Horizon colour (#rgb or #rrggbb)."),
            ]), false, "Replacement sky colours, for an area that declares sky."),
            new("transition", new NumberKind(), false, "Seconds presentation takes to ease fog, bloom and sky colours into the new values (>= 0; default 0, at once)."),
            new("clear", new ListKind(new EnumKind(["fog", "bloom", "wind", "precipitation", "sky"])), false, "Sub-blocks to drop from the override, going back to the authored ones."),
            new("reset", new BooleanKind(), false, "If true, removes the whole override: the area's authored atmosphere and sky apply again, at once."),
            new("area", new ReferenceKind("area"), false, "Optional target area (defaults to the current area)."),
        ],
        """{ "op": "set_atmosphere", "fog": { "mode": "exponential", "color": "#3a2a40", "density": 0.3 }, "precipitation": { "drops": 600, "shape": "streak" }, "sky": { "color": "#1a1024", "horizon": "#5a3050" }, "transition": 4 }""");

    public static DefinitionType SetDecalOp { get; } = new(
        "set_decal",
        "Places, moves or removes a saved stamp of an fx definition's decals (only its decals: not its particles, sprites or lights) on a cell of an area. Saved with the game. Until the Engine draws several decal images in one view (rusty-engine #11971), an area's decals share one image: a stamp whose image differs from the area's fx decals or its other stamps is refused.",
        [
            new("id", new TextKind(), true, "Decal ID, unique within the area; setting it again moves or replaces the stamp."),
            new("fx", new ReferenceKind("fx"), false, "The fx definition (module:id) whose decals to stamp; it must declare decals. Required unless remove is true."),
            new("at", new ListKind(new IntegerKind(), 2), false, "Cell [x, y] (defaults to the party's cell)."),
            new("rotation", new NumberKind(), false, "Extra yaw in degrees added to each decal's own rotation (default 0)."),
            new("remove", new BooleanKind(), false, "If true, removes the stamp."),
            new("area", new ReferenceKind("area"), false, "Optional target area (defaults to the current area)."),
        ],
        """{ "op": "set_decal", "id": "scorch_1", "fx": "art:fx_scorch", "at": [4, 6], "rotation": 30 }""");

    public static DefinitionType CameraCueOp { get; } = new(
        "camera_cue",
        "Plays a one-shot camera cue in the current view: \"shake\" jolts the camera and settles over duration seconds. Presentation only; recorded as a camera_cue fact.",
        [
            new("cue", new EnumKind(["shake"]), true, "The cue to play."),
            new("strength", new NumberKind(), false, "Peak strength in world units (> 0, at most 1; default 0.15)."),
            new("duration", new NumberKind(), false, "Seconds it lasts (> 0, at most 5; default 0.4)."),
        ],
        """{ "op": "camera_cue", "cue": "shake", "strength": 0.2, "duration": 0.5 }""");

    public static DefinitionType ChangeCellsOp { get; } = new(
        "change_cells",
        "Changes an area's map the way an area trigger does, from a script: rewrite edges (set_walls), tilemap cells (set_tiles), or open, close or toggle cells. Works where the area's map supports it (edge-wall, voxel and tilemap areas); saved with the game.",
        [
            new("set_walls", new ListKind(FeaturesDomain.EdgeRewriteFieldKind), false, "Map edges to rewrite (by named edge/door ID or [x, y] + facing)."),
            new("set_tiles", new ListKind(FeaturesDomain.TileRewriteFieldKind), false, "Tilemap cells to change or restore (in this op's area: an entry's own area field isn't taken here)."),
            new("open_cells", new ListKind(new ListKind(new IntegerKind(), 2)), false, "Cells [x, y] to open."),
            new("close_cells", new ListKind(new ListKind(new IntegerKind(), 2)), false, "Cells [x, y] to close."),
            new("toggle_cells", new ListKind(new ListKind(new IntegerKind(), 2)), false, "Cells [x, y] to toggle."),
            new("area", new ReferenceKind("area"), false, "Optional target area (defaults to the current area)."),
        ],
        """{ "op": "change_cells", "set_walls": [{ "at": [3, 4], "facing": "east", "edge": "open" }], "open_cells": [[5, 5]] }""");

    public static void Register(DomainRegistration domain)
    {
        domain.ScriptOperation(new ScriptOperation(SetAtmosphereOp, ApplySetAtmosphere));
        domain.ScriptOperation(new ScriptOperation(SetDecalOp, ApplySetDecal));
        domain.ScriptOperation(new ScriptOperation(CameraCueOp, ApplyCameraCue));
        domain.ScriptOperation(new ScriptOperation(ChangeCellsOp, ApplyChangeCells));
    }

    private static void ApplySetAtmosphere(DomainContext context, JsonElement json)
    {
        Check(json, SetAtmosphereOp, "set_atmosphere");
        CampaignContext campaign = CampaignContext.Of(context);
        Definition area = Area(campaign, json);
        FeatureState features = campaign.Campaign.Features;
        if (json.TryGetProperty("reset", out JsonElement reset) && reset.ValueKind == JsonValueKind.True)
        {
            features.PresentationRevision++;
            features.AtmosphereOverrides.Remove(area.QualifiedId);
            return;
        }

        // Check every value before changing anything, so a refused cue leaves the saved override as it was.
        if (json.TryGetProperty("fog", out JsonElement fog) && fog.TryGetProperty("color", out JsonElement fogColor)
            && !string.Equals(fogColor.GetString(), "horizon", StringComparison.OrdinalIgnoreCase))
        {
            Color(fogColor.GetString()!, "set_atmosphere fog.color");
        }

        string? skyColor = null;
        string? skyHorizon = null;
        if (json.TryGetProperty("sky", out JsonElement sky))
        {
            if (sky.TryGetProperty("color", out JsonElement color))
            {
                skyColor = Color(color.GetString()!, "set_atmosphere sky.color");
            }

            if (sky.TryGetProperty("horizon", out JsonElement horizon))
            {
                skyHorizon = Color(horizon.GetString()!, "set_atmosphere sky.horizon");
            }
        }

        double? transitionSeconds = null;
        if (json.TryGetProperty("transition", out JsonElement transition))
        {
            transitionSeconds = transition.GetDouble() >= 0
                ? transition.GetDouble()
                : throw new ScriptValueException("set_atmosphere transition must be >= 0 seconds.");
        }

        AtmosphereOverride entry = features.AtmosphereOverrides.TryGetValue(area.QualifiedId, out AtmosphereOverride? existing)
            ? existing.Copy()
            : new AtmosphereOverride();
        if (json.TryGetProperty("clear", out JsonElement clear))
        {
            foreach (JsonElement block in clear.EnumerateArray())
            {
                if (block.GetString() == "sky")
                {
                    entry.SkyColor = null;
                    entry.SkyHorizon = null;
                }
                else
                {
                    FeaturesSection.SetAtmosphereBlock(entry, block.GetString()!, null);
                }
            }
        }

        foreach (string block in new[] { "fog", "bloom", "wind", "precipitation" })
        {
            if (json.TryGetProperty(block, out JsonElement value))
            {
                FeaturesSection.SetAtmosphereBlock(entry, block, value.Clone());
            }
        }

        entry.SkyColor = skyColor ?? entry.SkyColor;
        entry.SkyHorizon = skyHorizon ?? entry.SkyHorizon;
        entry.Transition = transitionSeconds ?? entry.Transition;
        features.PresentationRevision++;
        features.AtmosphereOverrides[area.QualifiedId] = entry;
    }

    private static void ApplySetDecal(DomainContext context, JsonElement json)
    {
        Check(json, SetDecalOp, "set_decal");
        CampaignContext campaign = CampaignContext.Of(context);
        Definition area = Area(campaign, json);
        string id = json.GetProperty("id").GetString()!.Trim();
        if (id.Length == 0)
        {
            throw new ScriptValueException("set_decal needs a non-empty id.");
        }

        FeatureState features = campaign.Campaign.Features;
        string key = BoardObjects.KeyOf(area.QualifiedId, id);
        if (json.TryGetProperty("remove", out JsonElement remove) && remove.ValueKind == JsonValueKind.True)
        {
            features.PresentationRevision++;
            features.ScriptDecals.Remove(key);
            return;
        }

        string rawFx = json.TryGetProperty("fx", out JsonElement fxEl)
            ? fxEl.GetString()!.Trim()
            : throw new ScriptValueException("set_decal needs \"fx\", the fx definition whose decals to stamp (or remove: true).");
        Definition fx = campaign.Rules.Find(DefinitionTypes.Fx, rawFx, out _)
            ?? throw new ScriptValueException($"set_decal names \"{rawFx}\", which isn't a loaded fx definition.");
        if (!fx.Json.TryGetProperty("decals", out JsonElement decals) || decals.GetArrayLength() == 0)
        {
            throw new ScriptValueException($"set_decal's fx {fx.QualifiedId} declares no decals; give it a \"decals\" list, or use spawn_fx for a one-shot effect.");
        }

        // One decal image per view until rusty-engine #11971: refuse a stamp that would need a second.
        List<Definition> images = DecalImages.OfFx(campaign.Rules, fx);
        if (images.Count > 1)
        {
            throw new ScriptValueException($"set_decal's fx {fx.QualifiedId} needs {images.Count} decal images ({string.Join(", ", images.Select(image => image.QualifiedId))}), but {DecalImages.EngineLimit}.");
        }

        if (images.Count == 1 && DecalImages.OtherIn(campaign.Rules, campaign.Campaign, area, images[0], key) is (Definition shown, string source))
        {
            throw new ScriptValueException(
                $"set_decal can't stamp {fx.QualifiedId} in {area.QualifiedId}: its image {images[0].QualifiedId} would join {shown.QualifiedId} from {source}, and {DecalImages.EngineLimit}. "
                + "Remove the other stamps first (set_decal with remove: true), or stamp an fx whose decals use the same image.");
        }

        (int x, int y) = json.TryGetProperty("at", out JsonElement at)
            ? (at[0].GetInt32(), at[1].GetInt32())
            : (campaign.Campaign.X, campaign.Campaign.Y);
        double rotation = json.TryGetProperty("rotation", out JsonElement rot) ? rot.GetDouble() : 0;
        features.PresentationRevision++;
        features.ScriptDecals[key] = new ScriptDecal(fx.QualifiedId, x, y, rotation);
    }

    private static void ApplyCameraCue(DomainContext context, JsonElement json)
    {
        Check(json, CameraCueOp, "camera_cue");
        double strength = json.TryGetProperty("strength", out JsonElement s) ? s.GetDouble() : 0.15;
        double duration = json.TryGetProperty("duration", out JsonElement d) ? d.GetDouble() : 0.4;
        if (strength is <= 0 or > 1)
        {
            throw new ScriptValueException($"camera_cue strength must be > 0 and at most 1 (got {strength}).");
        }

        if (duration is <= 0 or > 5)
        {
            throw new ScriptValueException($"camera_cue duration must be > 0 and at most 5 seconds (got {duration}).");
        }

        CampaignContext.Of(context).Emit(new ScriptCameraCueFact(json.GetProperty("cue").GetString()!, strength, duration));
    }

    private static void ApplyChangeCells(DomainContext context, JsonElement json)
    {
        Check(json, ChangeCellsOp, "change_cells");
        if (json.TryGetProperty("set_tiles", out JsonElement tiles))
        {
            foreach (JsonElement tile in tiles.EnumerateArray())
            {
                if (tile.TryGetProperty("area", out _))
                {
                    throw new ScriptValueException("change_cells set_tiles entries take no \"area\"; give the op's own \"area\" instead.");
                }
            }
        }

        CampaignContext campaign = CampaignContext.Of(context);
        Definition area = Area(campaign, json);
        CheckCells(campaign, area, json);
        List<Kernel.Facts.PlayFact> facts = [];
        campaign.Runner.Puzzles.ApplyTriggerCellChanges(area, json, campaign.Dice, facts);
        foreach (Kernel.Facts.PlayFact fact in facts)
        {
            campaign.Emit(fact);
        }
    }

    /// <summary>Refuses a cell outside <paramref name="area"/>'s map or an edge ID it doesn't name, which a trigger would skip.</summary>
    private static void CheckCells(CampaignContext campaign, Definition area, JsonElement json)
    {
        AreaMap map = campaign.Runner.Grid.Map(area);
        void Cell(JsonElement at, string path)
        {
            if (!map.Contains(at[0].GetInt32(), at[1].GetInt32()))
            {
                throw new ScriptValueException($"change_cells {path} {at.GetRawText()} is outside {area.QualifiedId}, whose map is {map.Width} by {map.Height}.");
            }
        }

        if (json.TryGetProperty("set_walls", out JsonElement walls))
        {
            int index = 0;
            foreach (JsonElement wall in walls.EnumerateArray())
            {
                string path = $"$.set_walls[{index++}]";
                if (wall.TryGetProperty("id", out JsonElement id))
                {
                    _ = GridExploration.FindNamedEdge(area, id.GetString()!)
                        ?? throw new ScriptValueException($"change_cells {path}.id: {area.QualifiedId} has no named edge or door \"{id.GetString()}\".");
                }
                else if (wall.TryGetProperty("at", out JsonElement at) && wall.TryGetProperty("facing", out _))
                {
                    Cell(at, $"{path}.at");
                }
                else
                {
                    throw new ScriptValueException($"change_cells {path} needs an \"id\", or \"at\" with \"facing\".");
                }

                bool toggles = wall.TryGetProperty("toggle", out JsonElement toggle) && toggle.ValueKind == JsonValueKind.True;
                if (!toggles && !wall.TryGetProperty("edge", out _))
                {
                    throw new ScriptValueException($"change_cells {path} needs \"edge\" (the edge to set), or \"toggle\": true.");
                }
            }
        }

        if (json.TryGetProperty("set_tiles", out JsonElement tiles))
        {
            CheckTiles(campaign, area, tiles);
        }

        foreach (string list in new[] { "open_cells", "close_cells", "toggle_cells" })
        {
            if (json.TryGetProperty(list, out JsonElement cells))
            {
                int index = 0;
                foreach (JsonElement at in cells.EnumerateArray())
                {
                    Cell(at, $"$.{list}[{index++}]");
                }
            }
        }
    }

    /// <summary>Refuses a tile entry a trigger would skip or misread: no tilemap, a cell off a map that doesn't wrap, an unknown tile, or neither tile nor clear.</summary>
    private static void CheckTiles(CampaignContext campaign, Definition area, JsonElement tiles)
    {
        if (!campaign.Rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? tilemap))
        {
            throw new ScriptValueException($"change_cells $.set_tiles: {area.QualifiedId} has no tilemap; set_tiles changes tilemap cells (use set_walls or open_cells on other maps).");
        }

        bool wrap = area.Json.TryGetProperty("wrap", out JsonElement wrapEl) && wrapEl.ValueKind == JsonValueKind.True;
        int index = 0;
        foreach (JsonElement tile in tiles.EnumerateArray())
        {
            string path = $"$.set_tiles[{index++}]";
            bool clears = tile.TryGetProperty("clear", out JsonElement clear) && clear.ValueKind == JsonValueKind.True;
            if (tile.TryGetProperty("tile", out JsonElement name))
            {
                if (!tilemap.TryFindGlyph(name.GetString()!, out _))
                {
                    string known = string.Join(", ", tilemap.Tileset.Tiles.Values.Select(glyph => $"{glyph.Name} ('{glyph.Glyph}')"));
                    throw new ScriptValueException($"change_cells {path}.tile: \"{name.GetString()}\" isn't a tile of {area.QualifiedId}'s tileset. Tiles: {known}.");
                }
            }
            else if (!clears)
            {
                throw new ScriptValueException($"change_cells {path} needs \"tile\" (a glyph or tile name), or \"clear\": true to restore the authored cell.");
            }

            if (wrap)
            {
                continue;
            }

            (int x, int y) = tile.TryGetProperty("at", out JsonElement at)
                ? (at[0].GetInt32(), at[1].GetInt32())
                : tile.TryGetProperty("direction", out JsonElement direction)
                    ? campaign.Runner.Puzzles.ResolveDirectionalCell(
                        area,
                        tilemap,
                        direction.GetString()!,
                        tile.TryGetProperty("distance", out JsonElement distance)
                            ? Math.Max(0, distance.GetInt32())
                            : string.Equals(direction.GetString(), "here", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                    : (campaign.Campaign.X, campaign.Campaign.Y);
            if (x < 0 || y < 0 || x >= tilemap.Width || y >= tilemap.Height)
            {
                throw new ScriptValueException($"change_cells {path} [{x},{y}] is outside {area.QualifiedId}, whose tilemap is {tilemap.Width} by {tilemap.Height}.");
            }
        }
    }

    private static Definition Area(CampaignContext campaign, JsonElement json)
    {
        if (!json.TryGetProperty("area", out JsonElement areaEl))
        {
            return campaign.Campaign.Area;
        }

        string raw = areaEl.GetString()!.Trim();
        return campaign.Rules.Find(DefinitionTypes.Area, raw, out _)
            ?? throw new ScriptValueException($"\"{raw}\" isn't a loaded area.");
    }

    private static string Color(string raw, string what)
    {
        string text = raw.Trim();
        bool hex = text.Length is 4 or 7 && text[0] == '#' && text.Skip(1).All(Uri.IsHexDigit);
        return hex ? text : throw new ScriptValueException($"{what} must be a hex colour (#rgb or #rrggbb), not \"{raw}\".");
    }

    /// <summary>
    /// Checks <paramref name="json"/> against the op's declared fields, as module loading checks a
    /// definition: no unknown fields, required ones present, each value of its kind. The message names
    /// the field's path and what it takes.
    /// </summary>
    internal static void Check(JsonElement json, DefinitionType shape, string op)
    {
        CheckObject(json, shape.Fields, op, "$");
    }

    private static void CheckObject(JsonElement json, IReadOnlyList<Field> fields, string op, string path)
    {
        if (json.ValueKind != JsonValueKind.Object)
        {
            throw new ScriptValueException($"{op} {path} must be an object.");
        }

        foreach (JsonProperty property in json.EnumerateObject())
        {
            if (property.Name == "op" && path == "$")
            {
                continue;
            }

            Field field = fields.FirstOrDefault(candidate => candidate.Name == property.Name)
                ?? throw new ScriptValueException($"{op} {path}.{property.Name}: '{property.Name}' isn't a field here. Fields: {string.Join(", ", fields.Select(candidate => candidate.Name))}.");
            CheckValue(property.Value, field.Kind, op, $"{path}.{property.Name}");
        }

        foreach (Field field in fields.Where(field => field.Required && !json.TryGetProperty(field.Name, out _)))
        {
            throw new ScriptValueException($"{op} {path}: missing required field \"{field.Name}\": {field.Kind.Describe()}.");
        }
    }

    private static void CheckValue(JsonElement value, FieldKind kind, string op, string path)
    {
        bool ok = kind switch
        {
            TextKind or ReferenceKind => value.ValueKind == JsonValueKind.String,
            IntegerKind => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out _),
            NumberKind => value.ValueKind == JsonValueKind.Number,
            BooleanKind => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            EnumKind choice => value.ValueKind == JsonValueKind.String && choice.Values.Contains(value.GetString()!),
            ListKind list => value.ValueKind == JsonValueKind.Array && (list.Count is not int length || value.GetArrayLength() == length),
            ObjectKind => value.ValueKind == JsonValueKind.Object,
            _ => true,
        };
        if (!ok)
        {
            throw new ScriptValueException($"{op} {path} must be {kind.Describe()}, not {value.GetRawText()}.");
        }

        if (kind is ListKind items)
        {
            int index = 0;
            foreach (JsonElement item in value.EnumerateArray())
            {
                CheckValue(item, items.Item, op, $"{path}[{index++}]");
            }
        }
        else if (kind is ObjectKind shape)
        {
            CheckObject(value, shape.Fields, op, path);
        }
    }
}
