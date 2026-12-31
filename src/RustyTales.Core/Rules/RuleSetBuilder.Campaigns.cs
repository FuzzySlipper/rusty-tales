using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Conditions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk.Presentation;

namespace RustyTales.Core.Rules;

public sealed partial class RuleSetBuilder
{
    /// <summary>A check event that waits for the player to choose its member needs the choices domain.</summary>
    private void CheckVariables()
    {
        if (RustyTales.Core.Domains.VariablesDomain.IsIn(_rules.Domains))
        {
            return;
        }

        foreach (Definition variable in _rules.Variables.Values.Concat(_rules.AreaVariables.Values))
        {
            Error(variable, "variable.domain", "$", "Variables keep their values in the variables domain, and this module set leaves it out; remove the variable or add the domain.");
        }
    }

    private void CheckInteraction()
    {
        if (RustyTales.Core.Domains.InteractionDomain.IsIn(_rules.Domains))
        {
            return;
        }

        foreach (Definition area in _rules.OfType(DefinitionTypes.Area).Where(area => area.Json.TryGetProperty("objects", out _)))
        {
            Error(area, "area.objects", "$.objects", "objects are interacted with through the interaction domain, and this module set leaves it out; remove them or add the domain.");
        }
    }

    private void CheckChoices()
    {
        if (RustyTales.Core.Domains.ChoicesDomain.IsIn(_rules.Domains))
        {
            return;
        }

        foreach (Definition definition in _rules.OfType(DefinitionTypes.Event).Where(evt => evt.Json.GetProperty("kind").GetString() == "check"))
        {
            if (definition.Json.TryGetProperty("member", out JsonElement member) && member.ValueKind == JsonValueKind.String && member.GetString() == "choose")
            {
                Error(definition, "event.check", "$.member", "member \"choose\" waits for the player to choose, and this module set leaves out the choices domain; name a member, or \"selected\".");
            }
        }
    }

    private void CheckCampaigns()
    {
        foreach (Definition variable in _rules.Variables.Values.Concat(_rules.AreaVariables.Values))
        {
            CheckVariableStart(variable);
        }

        foreach (Definition state in _rules.ItemStates.Values)
        {
            CheckValueType(state, "$.initial", state);
            ConstantValue(state, "$.initial");
        }

        foreach (Definition definition in _rules.Definitions)
        {
            if (definition.Type == DefinitionTypes.Item)
            {
                CheckItem(definition);
            }
            else if (definition.Type == DefinitionTypes.Condition)
            {
                CheckConditionStepOps(definition);
            }
            else if (definition.Type == DefinitionTypes.Area)
            {
                CheckAreaWandering(definition);
                CheckAreaObjects(definition);
            }
            else if (definition.Type == DefinitionTypes.Spell)
            {
                CheckSpell(definition);
            }
            else if (definition.Type == Domains.Tactics.TacticsActionTypes.TimedAction)
            {
                CheckOnMapCombatAction(definition);
            }
            else if (definition.Type == DefinitionTypes.Slot)
            {
                CheckSlot(definition);
            }
            else if (definition.Type == DefinitionTypes.Asset && _readFiles)
            {
                string file = definition.Json.GetProperty("file").GetString()!;
                ModuleSource source = _manifests[definition.Module].Source;
                if (file.Split('/').Any(part => part is "" or "." or "..") || file.Contains('\\', StringComparison.Ordinal) || file.Contains(':', StringComparison.Ordinal))
                {
                    Error(definition, "asset.file", "$.file", $"'{file}' must be a relative path inside the module, with forward slashes.");
                }
                else if (InSource(file))
                {
                    Error(definition, "asset.file", "$.file", SourceProblem(file));
                }
                else if (source.Excludes(file))
                {
                    Error(definition, "asset.file", "$.file", ExcludedProblem(file));
                }
                else if (!source.Contains(file))
                {
                    Error(definition, "asset.file", "$.file", $"There is no file '{file}' in module '{definition.Module}' ({source.PathOf(file)}).");
                }
                else if (Media.MediaOf(definition) == "audio")
                {
                    CheckAudio(definition, source, file);
                }
                else if (Media.MediaOf(definition) == "video")
                {
                    CheckVideo(definition, source, file);
                }
                else if (Media.MediaOf(definition) == "font")
                {
                    CheckFont(definition, source, file);
                }
                else if (Media.MediaOf(definition) == "model")
                {
                    CheckModel(definition, source, file);
                }
                else if (Media.MediaOf(definition) == "mesh")
                {
                    CheckStaticMesh(definition, source, file);
                }
                else if (Media.MediaOf(definition) == "cube_object")
                {
                    CheckCubeObject(definition, source, file);
                }
                else
                {
                    CheckImage(definition, source, file);
                }
            }
            else if (definition.Type == DefinitionTypes.Figure)
            {
                CheckFigure(definition);
            }
            else if (definition.Type == DefinitionTypes.Campaign)
            {
                CheckEntry(definition, "$.start.area", definition.Json.GetProperty("start").GetProperty("entry").GetString()!, "$.start.entry");
                HashSet<Definition> starting = [];
                bool hasParty = RustyTales.Core.Domains.PartyDomain.IsIn(_rules.Domains);
                if (definition.Json.TryGetProperty("party", out JsonElement party))
                {
                    int min = party.TryGetProperty("min", out JsonElement minEl) ? minEl.GetInt32() : 0;
                    int max = party.GetProperty("max").GetInt32();
                    if (!hasParty)
                    {
                        Error(definition, "campaign.party", "$.party", "party sizes a party, and this module set has no party domain; remove it or add the domain.");
                    }
                    else if (min < 0 || max < min)
                    {
                        Error(definition, "campaign.party", "$.party", $"Party size needs 0 <= min <= max, but min is {min} and max is {max}.");
                    }
                }

                if (RustyTales.Core.Domains.PartyDomain.PlaysAlone(definition))
                {
                    if (!hasParty)
                    {
                        Error(definition, "campaign.player", "$.player", "player names the character the player plays, and this module set has no party domain, which holds characters; remove it or add the domain.");
                    }

                    foreach (string field in new[] { "party", "starting_party", "starting_roster", "wipe" }.Where(field => definition.Json.TryGetProperty(field, out _)))
                    {
                        Error(definition, "campaign.player", $"$.{field}", $"A campaign with a player has no party, so it takes no {field}. Remove {field}, or give the character as starting_party instead.");
                    }
                }

                foreach (string field in new[] { "starting_party", "starting_roster" }.Where(field => !hasParty && definition.Json.TryGetProperty(field, out _)))
                {
                    Error(definition, $"campaign.{field.Replace('_', '-')}", $"$.{field}", $"{field} names party characters, and this module set has no party domain; remove it or add the domain.");
                }

                if (definition.Json.TryGetProperty("starting_party", out JsonElement startingParty))
                {
                    int count = startingParty.GetArrayLength();
                    (int min, int max) = RustyTales.Core.Domains.PartyDomain.SizeOf(definition);
                    if (hasParty && (count < min || count > max))
                    {
                        Error(definition, "campaign.starting-party", "$.starting_party", $"starting_party has {count} member(s), outside the campaign's party size {min}..{max}.");
                    }

                    for (int index = 0; index < count; index++)
                    {
                        string path = $"$.starting_party[{index}]";
                        if (_rules.References.TryGetValue((definition, path), out Definition? member) && !starting.Add(member))
                        {
                            Error(definition, "campaign.starting-party", path, $"Duplicate starting_party character '{member.QualifiedId}'. Each starting member must be distinct.");
                        }
                    }
                }

                if (definition.Json.TryGetProperty("starting_roster", out JsonElement startingRoster))
                {
                    HashSet<Definition> reserves = [];
                    for (int index = 0; index < startingRoster.GetArrayLength(); index++)
                    {
                        string path = $"$.starting_roster[{index}]";
                        if (_rules.References.TryGetValue((definition, path), out Definition? member))
                        {
                            if (!reserves.Add(member))
                            {
                                Error(definition, "campaign.starting-roster", path, $"Duplicate starting_roster character '{member.QualifiedId}'. Each reserve member must be distinct.");
                            }
                            else if (starting.Contains(member))
                            {
                                Error(definition, "campaign.starting-roster", path, $"character '{member.QualifiedId}' is already in starting_party; list each character in either starting_party or starting_roster.");
                            }
                        }
                    }
                }

                if (definition.Json.TryGetProperty("wipe", out JsonElement wipe))
                {
                    CheckEntry(definition, "$.wipe.area", wipe.GetProperty("entry").GetString()!, "$.wipe.entry");
                }

                CheckCampaignHudAndActions(definition);
            }
        }

        // After the loop above, so every asset's image size is known.
        foreach (Definition skin in _rules.OfType(DefinitionTypes.Skin))
        {
            CheckSkin(skin);
        }

        foreach (Definition bank in _rules.OfType(DefinitionTypes.SoundBank))
        {
            CheckSoundBank(bank);
        }

        foreach (Definition cue in _rules.OfType(DefinitionTypes.SoundCue))
        {
            CheckSoundCue(cue);
        }

        foreach (Definition fx in _rules.OfType(DefinitionTypes.Fx))
        {
            CheckFx(fx);
        }

        foreach (Definition fxCue in _rules.OfType(DefinitionTypes.FxCue))
        {
            CheckFxCue(fxCue);
        }

        foreach (Definition attachment in _rules.OfType(DefinitionTypes.Attachment))
        {
            CheckAttachment(attachment);
        }

        foreach (Definition prefab in _rules.OfType(DefinitionTypes.Prefab))
        {
            CheckPrefab(prefab);
        }

        foreach (Definition vignette in _rules.OfType(DefinitionTypes.Vignette))
        {
            CheckVignette(vignette);
        }

        foreach (Definition asset in _rules.OfType(DefinitionTypes.Asset))
        {
            CheckAssetPortraitMaps(asset);
        }

        CheckTilesetsAndTilemaps();

        foreach (Definition area in _rules.OfType(DefinitionTypes.Area))
        {
            CheckAreaAtmosphere(area);
            CheckAreaAudio(area);
            CheckAreaExits(area);
            CheckAreaView2D(area);
            CheckAreaPropAnimations(area);
        }

        foreach (Definition evt in _rules.OfType(DefinitionTypes.Event))
        {
            CheckEvent(evt);
        }


        foreach (Definition campaign in _rules.OfType(DefinitionTypes.Campaign))
        {
            if (campaign.Json.TryGetProperty("rendering", out JsonElement rendering))
            {
                CheckRendering(campaign, rendering);
            }

            CheckAtmosphere(campaign, "campaign.atmosphere");
            if (campaign.Json.TryGetProperty("atmosphere", out JsonElement campAtmo)
                && campAtmo.TryGetProperty("ambient", out JsonElement campAmbient))
            {
                CheckAudioGainAndPitch(campaign, "campaign.audio", "$.atmosphere.ambient", campAmbient);
            }

            CheckCampaignControls(campaign);
            CheckCampaignTitleScreen(campaign);
        }

        foreach (ModuleManifest module in _manifests.Values)
        {
            List<Definition> campaigns = _rules.OfType(DefinitionTypes.Campaign).Where(definition => definition.Module == module.Id).ToList();
            if (module.Kind == ModuleKind.Campaign && campaigns.Count != 1)
            {
                _diagnostics.Add(new ModuleDiagnostic("campaign.definition", campaigns.Count == 0
                    ? "A campaign module needs one campaign definition (see `tales schema campaign`)."
                    : $"A campaign module has exactly one campaign definition, but this one has {campaigns.Count}.", module.Id, module.ManifestPath));
            }
            else if (module.Kind != ModuleKind.Campaign)
            {
                foreach (Definition campaign in campaigns)
                {
                    Error(campaign, "campaign.definition", "$", $"Only campaign modules can define a campaign; '{module.Id}' is a {ModuleKinds.Name(module.Kind)}.");
                }
            }
        }
    }

    private void CheckRendering(Definition campaign, JsonElement rendering)
    {
        if (rendering.OptionalInt32("shadow_budget") is < 0)
        {
            Error(campaign, "campaign.rendering", "$.rendering.shadow_budget", "A shadow budget counts shadow layers and can't be negative; 0 means no limit.");
        }

        if (rendering.OptionalDouble("ambient_occlusion_strength") is < 0)
        {
            Error(campaign, "campaign.rendering", "$.rendering.ambient_occlusion_strength", "ambient_occlusion_strength is 0 (none) or more; 1 is full.");
        }

        if (rendering.OptionalDouble("ambient_occlusion_radius") is <= 0)
        {
            Error(campaign, "campaign.rendering", "$.rendering.ambient_occlusion_radius", "ambient_occlusion_radius is a distance in world units and must be above 0. To draw without ambient occlusion, leave ambient_occlusion out.");
        }
    }

    /// <summary>A skin is art: it lives in an assets or campaign module, its colours parse, and its slices fit their images.</summary>
    private void CheckSkin(Definition skin)
    {
        ModuleKind kind = _manifests[skin.Module].Kind;
        if (kind is not (ModuleKind.Assets or ModuleKind.Campaign))
        {
            Error(skin, "skin.module", "$", $"Skins are art, so they live in assets or campaign modules; '{skin.Module}' is a {ModuleKinds.Name(kind)}.");
        }

        if (skin.Json.TryGetProperty("colors", out JsonElement colors))
        {
            foreach (JsonProperty color in colors.EnumerateObject())
            {
                string at = $"$.colors.{color.Name}";
                if (!DefinitionTypes.SkinColors.Contains(color.Name))
                {
                    Error(skin, "skin.color", at, $"'{color.Name}' is not a skin colour; colours are {string.Join(", ", DefinitionTypes.SkinColors)}.");
                }
                else if (!IsColor(color.Value.GetString()!))
                {
                    Error(skin, "skin.color", at, $"'{color.Value.GetString()}' is not a colour; write #rgb, #rrggbb or #rrggbbaa.");
                }
            }
        }

        if (skin.Json.TryGetProperty("layout", out JsonElement layout) && layout.ValueKind == JsonValueKind.Object)
        {
            Dictionary<string, double> values = layout.EnumerateObject()
                .Where(part => part.Name is not ("preset" or "right_stack" or "right_map_side") && part.Value.ValueKind == JsonValueKind.Number)
                .ToDictionary(part => part.Name, part => part.Value.GetDouble());
            foreach ((string part, string problem) in SkinLayout.Problems(values))
            {
                Error(skin, "skin.layout", $"$.layout.{part}", problem);
            }
        }

        foreach (string part in new[] { "frame", "button", "hud_chrome", "hotbar_slot", "hotbar_slot_active", "portrait_frame", "portrait_active_frame" })
        {
            string path = $"$.{part}.picture";
            if (!skin.Json.TryGetProperty(part, out JsonElement nine)
                || nine.ValueKind != JsonValueKind.Object
                || !_rules.References.TryGetValue((skin, path), out Definition? picture)
                || !_rules.ImageSizes.TryGetValue(picture, out (int Width, int Height) size))
            {
                continue;
            }

            int slice = nine.GetProperty("slice").GetInt32();
            if (slice < 1 || slice * 2 >= size.Width || slice * 2 >= size.Height)
            {
                Error(skin, "skin.slice", $"$.{part}.slice", $"A slice of {slice} doesn't cut the {size.Width} x {size.Height} image into nine; it must be at least 1 and under half of each side.");
            }
        }

        if (skin.Json.TryGetProperty("hud_backdrop_opacity", out JsonElement opacityEl) && opacityEl.ValueKind == JsonValueKind.Number)
        {
            double op = opacityEl.GetDouble();
            if (op < 0.0 || op > 1.0)
            {
                Error(skin, "skin.hud-backdrop-opacity", "$.hud_backdrop_opacity", $"hud_backdrop_opacity must be between 0 and 1 (got {op}).");
            }
        }

        if (skin.Json.TryGetProperty("spell_schools", out JsonElement schoolsEl) && schoolsEl.ValueKind == JsonValueKind.Array)
        {
            int idx = 0;
            foreach (JsonElement schoolEl in schoolsEl.EnumerateArray())
            {
                if (schoolEl.TryGetProperty("color", out JsonElement colEl) && colEl.ValueKind == JsonValueKind.String
                    && !IsColor(colEl.GetString()!))
                {
                    Error(skin, "skin.color", $"$.spell_schools[{idx}].color", $"'{colEl.GetString()}' is not a colour; write #rgb, #rrggbb or #rrggbbaa.");
                }

                idx++;
            }
        }

        foreach (string micro in new[]
        {
            "reticle", "cursor", "marker",
            "minimap_bezel", "hud_flank_left", "hud_flank_right", "hud_center_cap", "hud_divider",
            "portrait_frame", "portrait_active_frame",
            "spellbook_background", "inventory_background", "journal_background",
        })
        {
            string path = $"$.{micro}";
            if (_rules.References.TryGetValue((skin, path), out Definition? asset)
                && (asset.Type != DefinitionTypes.Asset || Media.MediaOf(asset) is not ("image" or "sheet")))
            {
                Error(skin, "skin.media", path, $"Skin \"{micro}\" must reference an image or sheet asset (got {asset.Type.Name} '{asset.QualifiedId}').");
            }
        }
    }

    private static bool IsColor(string text)
    {
        return text.Length is 4 or 7 or 9 && text[0] == '#' && text[1..].All(Uri.IsHexDigit);
    }

    /// <summary>Validates reusable 2D tilesets and compiles area/encounter tilemaps against their sheets and dimensions.</summary>
    private void CheckTilesetsAndTilemaps()
    {
        foreach (Definition tileset in _rules.OfType(DefinitionTypes.Tileset))
        {
            CheckTileset(tileset);
        }

        foreach (Definition area in _rules.OfType(DefinitionTypes.Area))
        {
            if (!area.Json.TryGetProperty("tilemap", out JsonElement tilemapEl))
            {
                if (area.Json.TryGetProperty("roofs", out JsonElement nonTilemapRoofs))
                {
                    bool roofsValid = true;
                    List<Campaigns.RoofFootprint> footprints = ReadAreaRoofs(area, nonTilemapRoofs, null, null, ref roofsValid);
                    if (roofsValid && footprints.Count > 0)
                    {
                        _rules.AreaRoofs[area] = footprints;
                    }
                }

                continue;
            }

            int? expectedW = null;
            int? expectedH = null;
            if (area.Json.TryGetProperty("map", out JsonElement mapEl))
            {
                Campaigns.AreaMap? parsed = Campaigns.AreaMap.Parse(mapEl.EnumerateArray().Select(r => r.GetString()!).ToList(), []);
                if (parsed is not null)
                {
                    expectedW = parsed.Width;
                    expectedH = parsed.Height;
                }
            }

            (IReadOnlyDictionary<(int X, int Y), string>? cellPassableWhenPaths,
             IReadOnlyDictionary<(int X, int Y), Facing>? cellOneWay,
             IReadOnlyDictionary<(int X, int Y), IReadOnlySet<Facing>>? cellPassableFrom) = ReadCellPassabilityOverrides(area);
            if (CheckTilemap(area, tilemapEl, "$.tilemap", expectedW, expectedH, cellPassableWhenPaths, cellOneWay, cellPassableFrom) is Campaigns.ResolvedTilemap resolved)
            {
                _rules.AreaTilemaps[area] = resolved;
                if (resolved.Roofs.Count > 0)
                {
                    _rules.AreaRoofs[area] = resolved.Roofs;
                }
                if (!area.Json.TryGetProperty("map", out _))
                {
                    foreach (JsonProperty entry in area.Json.GetProperty("entries").EnumerateObject())
                    {
                        JsonElement at = entry.Value.GetProperty("at");
                        int ex = at[0].GetInt32();
                        int ey = at[1].GetInt32();
                        if (!resolved.IsPotentiallyPassable(ex, ey))
                        {
                            Error(area, "area.entry", $"$.entries.{entry.Name}.at",
                                $"Entry '{entry.Name}' at [{ex}, {ey}] lands on an impassable tile. Place entries on passable tiles.");
                        }
                    }
                }
            }
        }

        List<Definition> fieldedCombats = _rules.OfType(DefinitionTypes.Combat)
            .Where(combat => combat.Json.TryGetProperty("field", out _))
            .ToList();
        foreach (Definition encounter in _rules.OfType(DefinitionTypes.Encounter))
        {
            if (!encounter.Json.TryGetProperty("tilemap", out JsonElement tilemapEl))
            {
                continue;
            }

            if (fieldedCombats.Count == 0)
            {
                Error(encounter, "encounter.tilemap", "$.tilemap", "An encounter tilemap needs a combat definition with a \"field\".");
                continue;
            }

            int? expectedW = null;
            int? expectedH = null;
            if (fieldedCombats.Count == 1)
            {
                JsonElement field = fieldedCombats[0].Json.GetProperty("field");
                expectedW = field.GetProperty("width").GetInt32();
                expectedH = field.GetProperty("height").GetInt32();
            }

            if (CheckTilemap(encounter, tilemapEl, "$.tilemap", expectedW, expectedH) is Campaigns.ResolvedTilemap resolved)
            {
                foreach (Definition combat in fieldedCombats)
                {
                    JsonElement field = combat.Json.GetProperty("field");
                    int cw = field.GetProperty("width").GetInt32();
                    int ch = field.GetProperty("height").GetInt32();
                    if (resolved.Width != cw || resolved.Height != ch)
                    {
                        Error(encounter, "encounter.tilemap", "$.tilemap.layers",
                            $"Combat '{combat.Id}' has a {cw} by {ch} field, but this encounter tilemap is {resolved.Width} by {resolved.Height}.");
                    }
                }

                _rules.EncounterTilemaps[encounter] = resolved;
            }
        }
    }

    private void CheckTileset(Definition tileset)
    {
        ModuleKind kind = _manifests[tileset.Module].Kind;
        if (kind is not (ModuleKind.Assets or ModuleKind.Extension or ModuleKind.Campaign))
        {
            Error(tileset, "tileset.module", "$", $"Tilesets live in assets, extension or campaign modules; '{tileset.Module}' is a {ModuleKinds.Name(kind)}.");
        }

        if (!_rules.References.TryGetValue((tileset, "$.sheet"), out Definition? sheet)
            || !_rules.ImageSizes.TryGetValue(sheet, out (int Width, int Height) imageSize)
            || !sheet.Json.TryGetProperty("frame_size", out JsonElement frameSize))
        {
            return;
        }

        int fw = frameSize[0].GetInt32();
        int fh = frameSize[1].GetInt32();
        if (fw < 1 || fh < 1 || imageSize.Width % fw != 0 || imageSize.Height % fh != 0)
        {
            return;
        }

        int cols = imageSize.Width / fw;
        int rows = imageSize.Height / fh;
        int frameCount = sheet.Json.TryGetProperty("frame_count", out JsonElement countEl)
            ? countEl.GetInt32()
            : cols * rows;
        if (frameCount < 1)
        {
            return;
        }

        JsonElement tilesEl = tileset.Json.GetProperty("tiles");
        if (!tilesEl.EnumerateObject().Any())
        {
            Error(tileset, "tileset.tiles", "$.tiles", "A tileset must declare at least one tile glyph.");
            return;
        }

        Dictionary<char, Campaigns.TileGlyph> glyphs = [];
        foreach (JsonProperty entry in tilesEl.EnumerateObject())
        {
            string at = $"$.tiles.{entry.Name}";
            if (entry.Name.Length != 1 || entry.Name[0] == ' ')
            {
                Error(tileset, "tileset.glyph", at, $"Tile glyph '{entry.Name}' must be a single non-space character (space ' ' is reserved for empty overlay cells).");
                continue;
            }

            char ch = entry.Name[0];
            JsonElement obj = entry.Value;
            string name = obj.GetProperty("name").GetString()!;
            int? tile = obj.TryGetProperty("tile", out JsonElement tileEl) ? tileEl.GetInt32() : null;
            if (tile is int t && (t < 0 || t >= frameCount))
            {
                Error(tileset, "tileset.frame", $"{at}.tile", $"Frame {t} is outside sheet '{sheet.QualifiedId}' (0..{frameCount - 1}).");
            }

            List<int> variants = [];
            if (obj.TryGetProperty("variants", out JsonElement varEl))
            {
                int vi = 0;
                foreach (JsonElement item in varEl.EnumerateArray())
                {
                    int v = item.GetInt32();
                    if (v < 0 || v >= frameCount)
                    {
                        Error(tileset, "tileset.frame", $"{at}.variants[{vi}]", $"Variant frame {v} is outside sheet '{sheet.QualifiedId}' (0..{frameCount - 1}).");
                    }

                    variants.Add(v);
                    vi++;
                }

                if (variants.Count == 0)
                {
                    Error(tileset, "tileset.variants", $"{at}.variants", "variants must contain at least one frame index, or omit it.");
                }
            }

            Campaigns.TileAutotileRule? autotile = null;
            if (obj.TryGetProperty("autotile", out JsonElement autoEl))
            {
                string mode = autoEl.GetProperty("mode").GetString()!;
                int? baseFrame = autoEl.TryGetProperty("base", out JsonElement baseEl) ? baseEl.GetInt32() : null;
                Dictionary<string, int> explicitFrames = new(StringComparer.Ordinal);
                if (autoEl.TryGetProperty("frames", out JsonElement framesEl))
                {
                    foreach (JsonProperty fp in framesEl.EnumerateObject())
                    {
                        int f = fp.Value.GetInt32();
                        if (f < 0 || f >= frameCount)
                        {
                            Error(tileset, "tileset.frame", $"{at}.autotile.frames.{fp.Name}", $"Frame {f} is outside sheet '{sheet.QualifiedId}' (0..{frameCount - 1}).");
                        }

                        explicitFrames[fp.Name] = f;
                    }
                }

                if (baseFrame is int bf)
                {
                    int needed = mode switch
                    {
                        "4bit" => 16,
                        "wall_top" => 2,
                        "blob47" => 47,
                        _ => 1,
                    };
                    if (bf < 0 || bf + needed > frameCount)
                    {
                        Error(tileset, "tileset.frame", $"{at}.autotile.base",
                            $"Autotile mode '{mode}' from base {bf} needs frames {bf}..{bf + needed - 1}, outside sheet '{sheet.QualifiedId}' (0..{frameCount - 1}).");
                    }
                }
                else if (explicitFrames.Count == 0)
                {
                    Error(tileset, "tileset.autotile", $"{at}.autotile", "Autotile needs \"base\" and/or \"frames\" specifying sheet frame indices.");
                }

                HashSet<char> connectsTo = [];
                if (autoEl.TryGetProperty("connects_to", out JsonElement connEl))
                {
                    int ci = 0;
                    foreach (JsonElement item in connEl.EnumerateArray())
                    {
                        string text = item.GetString()!;
                        if (text.Length != 1 || text[0] == ' ')
                        {
                            Error(tileset, "tileset.autotile", $"{at}.autotile.connects_to[{ci}]", $"connects_to entries must be single non-space glyphs, got '{text}'.");
                        }
                        else
                        {
                            connectsTo.Add(text[0]);
                        }

                        ci++;
                    }
                }

                bool oobSame = !autoEl.TryGetProperty("out_of_bounds", out JsonElement oobEl) || oobEl.GetString() != "empty";
                autotile = new Campaigns.TileAutotileRule(mode, baseFrame, explicitFrames, connectsTo, oobSame);
            }

            if (tile is null && variants.Count == 0 && autotile is null)
            {
                Error(tileset, "tileset.frame", at, $"Tile '{ch}' needs at least one of \"tile\", \"variants\", or \"autotile\".");
            }

            string? color = obj.TryGetProperty("color", out JsonElement colorEl) ? colorEl.GetString() : null;
            if (color is not null && !IsColor(color))
            {
                Error(tileset, "tileset.color", $"{at}.color", $"'{color}' is not a colour; write #rgb, #rrggbb or #rrggbbaa.");
            }

            bool passable = !obj.TryGetProperty("passable", out JsonElement passEl) || passEl.GetBoolean();
            string? passableWhenPath = obj.TryGetProperty("passable_when", out _) ? $"{at}.passable_when" : null;
            string? onStepPath = null;
            if (obj.TryGetProperty("on_step", out JsonElement onStepEl))
            {
                onStepPath = $"{at}.on_step";
                CheckTileOnStep(tileset, onStepEl, onStepPath);
            }

            bool door = obj.TryGetProperty("door", out JsonElement doorEl) && doorEl.GetBoolean();
            int cost = obj.TryGetProperty("cost", out JsonElement costEl) ? costEl.GetInt32() : 1;
            if (cost < 1)
            {
                Error(tileset, "tileset.cost", $"{at}.cost", "A tile's movement cost must be at least 1.");
                cost = 1;
            }

            List<Campaigns.TileFrameOverride> tileWhen = [];
            if (obj.TryGetProperty("tile_when", out JsonElement tileWhenEl))
            {
                int wi = 0;
                foreach (JsonElement whenEntry in tileWhenEl.EnumerateArray())
                {
                    int overrideFrame = whenEntry.GetProperty("tile").GetInt32();
                    if (overrideFrame < 0 || overrideFrame >= frameCount)
                    {
                        Error(tileset, "tileset.frame", $"{at}.tile_when[{wi}].tile", $"Frame {overrideFrame} is outside sheet '{sheet.QualifiedId}' (0..{frameCount - 1}).");
                    }
                    else
                    {
                        tileWhen.Add(new Campaigns.TileFrameOverride($"{at}.tile_when[{wi}].when", overrideFrame));
                    }

                    wi++;
                }
            }

            bool blocksSight = obj.TryGetProperty("blocks_sight", out JsonElement sightEl) && sightEl.GetBoolean();
            glyphs[ch] = new Campaigns.TileGlyph(
                ch,
                name,
                tile,
                variants,
                autotile,
                passable,
                door,
                color,
                cost,
                blocksSight,
                passableWhenPath,
                onStepPath,
                tileWhen.Count > 0 ? tileWhen : null);
        }

        _rules.Tilesets[tileset] = new Campaigns.TilesetDefinition(
            tileset,
            sheet,
            imageSize.Width,
            imageSize.Height,
            fw,
            fh,
            cols,
            rows,
            frameCount,
            glyphs);
    }

    private void CheckTileOnStep(Definition tileset, JsonElement onStep, string path)
    {
        bool hasEvent = onStep.TryGetProperty("event", out _);
        bool hasOperations = onStep.TryGetProperty("operations", out JsonElement operations);
        if (hasEvent == hasOperations)
        {
            Error(tileset, "tileset.on-step", path, "Tile on_step needs exactly one of \"event\" or \"operations\".");
            return;
        }

        if (hasEvent)
        {
            if (onStep.TryGetProperty("member", out _))
            {
                Error(tileset, "tileset.on-step", $"{path}.member", "member applies to inline operations; omit it when on_step runs an event.");
            }

            if (onStep.TryGetProperty("duration_days", out _))
            {
                Error(tileset, "tileset.on-step", $"{path}.duration_days", "duration_days applies to inline operations; omit it when on_step runs an event.");
            }

            if (onStep.TryGetProperty("duration_steps", out _))
            {
                Error(tileset, "tileset.on-step", $"{path}.duration_steps", "duration_steps applies to inline operations; omit it when on_step runs an event.");
            }

            return;
        }

        if (operations.GetArrayLength() == 0)
        {
            Error(tileset, "tileset.on-step", $"{path}.operations", "Tile on_step operations needs at least one operation.");
            return;
        }

        bool hasDurationDays = onStep.TryGetProperty("duration_days", out _);
        bool hasDurationSteps = onStep.TryGetProperty("duration_steps", out _);
        bool hasCondition = CheckNonCombatOperations(tileset, "tileset.on-step", $"{path}.operations", operations, "tile step effects");
        WalkOperations(tileset, operations, $"{path}.operations");

        if (hasDurationDays && !hasCondition)
        {
            Error(tileset, "tileset.on-step", $"{path}.duration_days", "duration_days applies to an apply_condition operation; omit it when on_step applies no condition.");
        }

        if (hasDurationSteps && !hasCondition)
        {
            Error(tileset, "tileset.on-step", $"{path}.duration_steps", "duration_steps applies to an apply_condition operation; omit it when on_step applies no condition.");
        }
    }

    private (
        IReadOnlyDictionary<(int X, int Y), string>? PassableWhenPaths,
        IReadOnlyDictionary<(int X, int Y), Facing>? OneWay,
        IReadOnlyDictionary<(int X, int Y), IReadOnlySet<Facing>>? PassableFrom) ReadCellPassabilityOverrides(Definition area)
    {
        if (!area.Json.TryGetProperty("cells", out JsonElement cellsEl))
        {
            return (null, null, null);
        }

        Dictionary<(int X, int Y), string>? paths = null;
        Dictionary<(int X, int Y), Facing>? oneWay = null;
        Dictionary<(int X, int Y), IReadOnlySet<Facing>>? passableFrom = null;
        int index = 0;
        foreach (JsonElement cell in cellsEl.EnumerateArray())
        {
            JsonElement at = cell.GetProperty("at");
            (int x, int y) = (at[0].GetInt32(), at[1].GetInt32());

            if (cell.TryGetProperty("passable_when", out _))
            {
                paths ??= [];
                paths[(x, y)] = $"$.cells[{index}].passable_when";
            }

            bool hasOneWay = cell.TryGetProperty("one_way", out JsonElement oneWayEl);
            bool hasPassableFrom = cell.TryGetProperty("passable_from", out JsonElement passableFromEl);
            if (hasOneWay && hasPassableFrom)
            {
                Error(area, "area.cell.directional", $"$.cells[{index}]", "A cell cannot declare both \"one_way\" and \"passable_from\"; choose one.");
            }
            else if (hasOneWay && Facings.TryParse(oneWayEl.GetString() ?? "", out Facing dir))
            {
                oneWay ??= [];
                oneWay[(x, y)] = dir;
            }
            else if (hasPassableFrom)
            {
                if (passableFromEl.GetArrayLength() == 0)
                {
                    Error(area, "area.cell.directional", $"$.cells[{index}].passable_from", "passable_from must name at least one cardinal side (north, east, south, west).");
                }
                else
                {
                    HashSet<Facing> sides = [];
                    foreach (JsonElement sideEl in passableFromEl.EnumerateArray())
                    {
                        if (Facings.TryParse(sideEl.GetString() ?? "", out Facing side))
                        {
                            sides.Add(side);
                        }
                    }

                    passableFrom ??= [];
                    passableFrom[(x, y)] = sides;
                }
            }

            index++;
        }

        return (paths, oneWay, passableFrom);
    }

    private Campaigns.ResolvedTilemap? CheckTilemap(
        Definition owner,
        JsonElement tilemapEl,
        string path,
        int? expectedWidth,
        int? expectedHeight,
        IReadOnlyDictionary<(int X, int Y), string>? cellPassableWhenPaths = null,
        IReadOnlyDictionary<(int X, int Y), Facing>? cellOneWay = null,
        IReadOnlyDictionary<(int X, int Y), IReadOnlySet<Facing>>? cellPassableFrom = null)
    {
        if (!_rules.References.TryGetValue((owner, $"{path}.tileset"), out Definition? tilesetDef)
            || !_rules.Tilesets.TryGetValue(tilesetDef, out Campaigns.TilesetDefinition? tileset))
        {
            return null;
        }

        List<IReadOnlyList<string>> layers = [];
        int height = -1;
        int width = -1;
        bool valid = true;

        if (tilemapEl.TryGetProperty("layers_file", out JsonElement layersFileEl))
        {
            string relPath = layersFileEl.GetString()!;
            List<IReadOnlyList<string>>? loadedLayers = null;
            if (_readFiles)
            {
                ModuleSource source = _manifests[owner.Module].Source;
                byte[] bytes;
                try
                {
                    bytes = source.Read(relPath);
                }
                catch (Exception ex) when (ex is IOException or FileNotFoundException)
                {
                    Error(owner, "tilemap.layers_file", $"{path}.layers_file", $"Could not read tilemap file '{relPath}': {ex.Message}");
                    return null;
                }

                if (!Campaigns.TilemapBinary.TryRead(bytes, out List<IReadOnlyList<string>> decoded, out int fw, out int fh, out string? decodeError))
                {
                    Error(owner, "tilemap.layers_file", $"{path}.layers_file", $"Invalid tilemap file '{relPath}': {decodeError}");
                    return null;
                }

                loadedLayers = decoded;
                width = fw;
                height = fh;
                _rules.TilemapLayerFiles[(owner, path)] = decoded;
            }
            else if (_rules.TilemapLayerFiles.TryGetValue((owner, path), out List<IReadOnlyList<string>>? seeded))
            {
                loadedLayers = seeded;
                height = seeded[0].Count;
                width = seeded[0][0].Length;
            }
            else
            {
                Error(owner, "tilemap.layers_file", $"{path}.layers_file", $"Missing preloaded tilemap file '{relPath}'.");
                return null;
            }

            if (tilemapEl.TryGetProperty("size", out JsonElement sizeEl))
            {
                int sw = sizeEl[0].GetInt32();
                int sh = sizeEl[1].GetInt32();
                if (sw != width || sh != height)
                {
                    Error(owner, "tilemap.size", $"{path}.size", $"Tilemap file '{relPath}' is {width} by {height}, but size says {sw} by {sh}.");
                    valid = false;
                }
            }

            for (int li = 0; li < loadedLayers.Count; li++)
            {
                IReadOnlyList<string> rows = loadedLayers[li];
                for (int y = 0; y < rows.Count; y++)
                {
                    string row = rows[y];
                    for (int x = 0; x < row.Length; x++)
                    {
                        char glyph = row[x];
                        if (glyph == ' ')
                        {
                            if (li == 0)
                            {
                                Error(owner, "tilemap.glyph", $"{path}.layers_file", $"Base layer cannot use empty space ' ' at [{x}, {y}] in '{relPath}'. Use a ground glyph from tileset '{tilesetDef.QualifiedId}'.");
                                valid = false;
                                break;
                            }

                            continue;
                        }

                        if (!tileset.Tiles.ContainsKey(glyph))
                        {
                            Error(owner, "tilemap.glyph", $"{path}.layers_file",
                                $"Unknown tile glyph '{glyph}' at [{x}, {y}] in layer {li} of '{relPath}'. Tileset '{tilesetDef.QualifiedId}' declares: {string.Join(", ", tileset.Tiles.Keys.Order().Select(k => $"'{k}'"))}.");
                            valid = false;
                            break;
                        }
                    }

                    if (!valid)
                    {
                        break;
                    }
                }

                layers.Add(rows);
            }
        }
        else if (tilemapEl.TryGetProperty("layers", out JsonElement layersEl))
        {
            if (layersEl.GetArrayLength() == 0)
            {
                Error(owner, "tilemap.layers", $"{path}.layers", "A tilemap needs at least one layer.");
                return null;
            }

            for (int li = 0; li < layersEl.GetArrayLength(); li++)
            {
                List<string> rows = layersEl[li].EnumerateArray().Select(r => r.GetString()!).ToList();
                if (rows.Count == 0 || rows[0].Length == 0)
                {
                    Error(owner, "tilemap.layers", $"{path}.layers[{li}]", "Tilemap layers must be non-empty.");
                    valid = false;
                    continue;
                }

                if (height < 0)
                {
                    height = rows.Count;
                    width = rows[0].Length;
                }
                else if (rows.Count != height)
                {
                    Error(owner, "tilemap.layers", $"{path}.layers[{li}]", $"Layer {li} has {rows.Count} rows, expected {height}.");
                    valid = false;
                    continue;
                }

                for (int y = 0; y < rows.Count; y++)
                {
                    string row = rows[y];
                    if (row.Length != width)
                    {
                        Error(owner, "tilemap.layers", $"{path}.layers[{li}][{y}]", $"Row {y} has length {row.Length}, expected {width}.");
                        valid = false;
                        continue;
                    }

                    for (int x = 0; x < row.Length; x++)
                    {
                        char glyph = row[x];
                        if (glyph == ' ')
                        {
                            if (li == 0)
                            {
                                Error(owner, "tilemap.glyph", $"{path}.layers[0][{y}]", $"Base layer cannot use empty space ' ' at [{x}, {y}]. Use a ground glyph from tileset '{tilesetDef.QualifiedId}'.");
                                valid = false;
                            }

                            continue;
                        }

                        if (!tileset.Tiles.ContainsKey(glyph))
                        {
                            Error(owner, "tilemap.glyph", $"{path}.layers[{li}][{y}]",
                                $"Unknown tile glyph '{glyph}' at [{x}, {y}]. Tileset '{tilesetDef.QualifiedId}' declares: {string.Join(", ", tileset.Tiles.Keys.Order().Select(k => $"'{k}'"))}.");
                            valid = false;
                        }
                    }
                }

                layers.Add(rows);
            }
        }
        else
        {
            Error(owner, "tilemap.layers", path, "A tilemap needs either \"layers\" or \"layers_file\".");
            return null;
        }

        if (valid && expectedWidth is int ew && expectedHeight is int eh && (width != ew || height != eh))
        {
            Error(owner, "tilemap.size", $"{path}.layers", $"Tilemap is {width} by {height}, but must match the {ew} by {eh} map/field.");
            valid = false;
        }

        double? zoom = null;
        if (tilemapEl.TryGetProperty("zoom", out JsonElement zoomEl))
        {
            double z = zoomEl.GetDouble();
            if (z < 2 || z > 100)
            {
                Error(owner, "tilemap.zoom", $"{path}.zoom", "zoom must be between 2 and 100 tiles.");
                valid = false;
            }
            else
            {
                zoom = z;
            }
        }

        int? roofLayerIndex = null;
        if (tilemapEl.TryGetProperty("roof_layer", out JsonElement roofLayerEl))
        {
            int idx = roofLayerEl.GetInt32();
            if (idx < 1 || idx >= layers.Count)
            {
                Error(owner, "tilemap.roof_layer", $"{path}.roof_layer", $"roof_layer {idx} must be an overlay layer index between 1 and {Math.Max(1, layers.Count - 1)}.");
                valid = false;
            }
            else
            {
                roofLayerIndex = idx;
            }
        }

        IReadOnlyList<Campaigns.RoofFootprint>? roofs = null;
        if (valid && owner.Type == DefinitionTypes.Area && owner.Json.TryGetProperty("roofs", out JsonElement roofsEl))
        {
            roofs = ReadAreaRoofs(owner, roofsEl, width, height, ref valid);
        }

        return valid ? Campaigns.AutoTiler.Resolve(tileset, layers, zoom, cellPassableWhenPaths, cellOneWay, cellPassableFrom, roofLayerIndex, roofs) : null;
    }

    private List<Campaigns.RoofFootprint> ReadAreaRoofs(Definition area, JsonElement roofsEl, int? width, int? height, ref bool valid)
    {
        List<Campaigns.RoofFootprint> footprints = [];
        HashSet<string> seenIds = new(StringComparer.Ordinal);
        for (int index = 0; index < roofsEl.GetArrayLength(); index++)
        {
            JsonElement entry = roofsEl[index];
            string entryPath = $"$.roofs[{index}]";
            string id = entry.GetProperty("id").GetString()!;
            if (string.IsNullOrWhiteSpace(id))
            {
                Error(area, "area.roofs", $"{entryPath}.id", "Roof id must be non-empty.");
                valid = false;
                continue;
            }

            if (!seenIds.Add(id))
            {
                Error(area, "area.roofs", $"{entryPath}.id", $"Duplicate roof id '{id}' in area '{area.QualifiedId}'.");
                valid = false;
                continue;
            }

            HashSet<(int X, int Y)> cells = [];
            if (entry.TryGetProperty("rect", out JsonElement rectEl))
            {
                int rx = rectEl[0].GetInt32();
                int ry = rectEl[1].GetInt32();
                int rw = rectEl[2].GetInt32();
                int rh = rectEl[3].GetInt32();
                bool outOfBounds = (width is int w && (rx < 0 || rx + rw > w)) || (height is int h && (ry < 0 || ry + rh > h));
                if (rw <= 0 || rh <= 0 || outOfBounds)
                {
                    string boundsMsg = width is int bw && height is int bh ? $" and fit within the {bw}x{bh} tilemap" : "";
                    Error(area, "area.roofs", $"{entryPath}.rect", $"Roof rect [{rx}, {ry}, {rw}, {rh}] must have positive size{boundsMsg}.");
                    valid = false;
                }
                else
                {
                    for (int cy = ry; cy < ry + rh; cy++)
                    {
                        for (int cx = rx; cx < rx + rw; cx++)
                        {
                            cells.Add((cx, cy));
                        }
                    }
                }
            }

            if (entry.TryGetProperty("cells", out JsonElement cellsEl))
            {
                for (int ci = 0; ci < cellsEl.GetArrayLength(); ci++)
                {
                    int cx = cellsEl[ci][0].GetInt32();
                    int cy = cellsEl[ci][1].GetInt32();
                    bool outOfBounds = (width is int w && (cx < 0 || cx >= w)) || (height is int h && (cy < 0 || cy >= h));
                    if (outOfBounds)
                    {
                        Error(area, "area.roofs", $"{entryPath}.cells[{ci}]", $"Roof cell [{cx}, {cy}] is outside the {width}x{height} tilemap.");
                        valid = false;
                    }
                    else
                    {
                        cells.Add((cx, cy));
                    }
                }
            }

            if (cells.Count == 0)
            {
                Error(area, "area.roofs", entryPath, $"Roof '{id}' must specify a non-empty rect and/or cells list.");
                valid = false;
                continue;
            }

            footprints.Add(new Campaigns.RoofFootprint(id, cells));
        }

        return footprints;
    }

    /// <summary>An audio asset's file is one the Engine decodes, and it has no picture fields.</summary>
    private void CheckAudio(Definition asset, ModuleSource source, string file)
    {
        byte[] bytes;
        try
        {
            bytes = source.Read(file);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Error(asset, "asset.file", "$.file", $"Can't read '{file}': {exception.Message}");
            return;
        }

        bool ogg = Starts(bytes, "OggS");
        bool wav = Starts(bytes, "RIFF") && bytes.Length >= 12 && System.Text.Encoding.ASCII.GetString(bytes, 8, 4) == "WAVE";
        bool flac = Starts(bytes, "fLaC");
        if (!ogg && !wav && !flac)
        {
            Error(asset, "asset.audio", "$.file", $"'{file}' is not audio the Engine decodes; use {string.Join(", ", Media.AudioFormats)}.");
        }

        foreach (string field in Media.SheetFields.Concat(Media.VisualMaterialFields).Concat(Media.ImageOnlyFields).Append("sampling").Append("fallback").Where(field => asset.Json.TryGetProperty(field, out _)))
        {
            Error(asset, "asset.audio", $"$.{field}", $"\"{field}\" is for visual assets; this asset is audio.");
        }
    }

    /// <summary>The asset's file is a WebM video the Engine video service admits, with no image/sheet fields.</summary>
    private void CheckVideo(Definition asset, ModuleSource source, string file)
    {
        if (!file.EndsWith(".webm", StringComparison.OrdinalIgnoreCase))
        {
            Error(asset, "asset.video", "$.file", $"'{file}' must use the .webm extension for the Engine video service; use {string.Join(", ", Media.VideoFormats)}.");
        }
        else
        {
            byte[] bytes;
            try
            {
                bytes = source.Read(file);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Error(asset, "asset.file", "$.file", $"Can't read '{file}': {exception.Message}");
                return;
            }

            if (WebmVideo.Read(bytes) is string problem)
            {
                Error(asset, "asset.video", "$.file", $"'{file}' {problem} Save it as a WebM (.webm) video.");
            }
        }

        foreach (string field in Media.SheetFields.Concat(Media.VisualMaterialFields).Concat(Media.ImageOnlyFields).Append("sampling").Where(field => asset.Json.TryGetProperty(field, out _)))
        {
            Error(asset, "asset.video", $"$.{field}", $"\"{field}\" is for images or sheets; this asset is a video.");
        }

        if (_rules.References.TryGetValue((asset, "$.fallback"), out Definition? fallback) && Media.MediaOf(fallback) == "video")
        {
            Error(asset, "asset.video", "$.fallback", $"{fallback.QualifiedId} is a video; a video's \"fallback\" must be a still image or sheet.");
        }
    }

    private void CheckFont(Definition asset, ModuleSource source, string file)
    {
        byte[] bytes;
        try
        {
            bytes = source.Read(file);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Error(asset, "asset.file", "$.file", $"Can't read '{file}': {exception.Message}");
            return;
        }

        bool validMagic = bytes.Length >= 4
            && ((bytes[0] == 0x00 && bytes[1] == 0x01 && bytes[2] == 0x00 && bytes[3] == 0x00)
                || Starts(bytes, "true")
                || Starts(bytes, "typ1")
                || Starts(bytes, "OTTO")
                || Starts(bytes, "wOFF")
                || Starts(bytes, "wOF2"));
        if (!validMagic)
        {
            Error(asset, "asset.font", "$.file", $"'{file}' is not a valid font file; expected {string.Join(", ", Media.FontFormats)}.");
        }

        foreach (string field in Media.SheetFields.Concat(Media.VisualMaterialFields).Concat(Media.ImageOnlyFields).Append("sampling").Append("fallback").Append("portrait_states").Append("wardrobe_portraits").Where(field => asset.Json.TryGetProperty(field, out _)))
        {
            Error(asset, "asset.font", $"$.{field}", $"\"{field}\" is not valid on a font asset.");
        }
    }

    private static bool Starts(byte[] bytes, string magic)
    {
        return bytes.Length >= magic.Length && System.Text.Encoding.ASCII.GetString(bytes, 0, magic.Length) == magic;
    }

    /// <summary>The asset's file is an admissible PNG (or SVG for DOM-rendered skin UI images), and a wall set's frames lie inside it.</summary>
    private void CheckImage(Definition asset, ModuleSource source, string file)
    {
        byte[] bytes;
        try
        {
            bytes = source.Read(file);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Error(asset, "asset.file", "$.file", $"Can't read '{file}': {exception.Message}");
            return;
        }

        bool sheet = Media.MediaOf(asset) == "sheet";
        bool svg = SvgImage.IsSvgPath(file);
        int width;
        int height;
        if (svg)
        {
            if (sheet)
            {
                Error(asset, "asset.image", "$.file", $"'{file}' is an SVG, which can't be used as a sprite sheet. Save sheets as an 8-bit RGBA PNG.");
                return;
            }

            if (SvgImage.Read(bytes, out width, out height) is string svgProblem)
            {
                Error(asset, "asset.image", "$.file", $"'{file}' {svgProblem} Save it as a valid SVG with a viewBox or positive width/height, or as an 8-bit RGBA PNG.");
                return;
            }

            _rules.ImageSizes[asset] = (width, height);
            if (_rules.References.Any(reference => reference.Value == asset && AreaTerrain.ReadsMap(reference.Key.Path)))
            {
                Error(asset, "asset.image", "$.file", $"'{file}' is an SVG and can't be read as a terrain map. Save terrain maps as an 8-bit RGBA PNG.");
            }
            if (asset.Json.TryGetProperty("fallback", out _))
            {
                Error(asset, "asset.video", "$.fallback", "\"fallback\" is only for video assets.");
            }
            if (asset.Json.TryGetProperty("regions", out _))
            {
                Error(asset, "asset.regions", "$.regions", "SVG UI images can't define pixel \"regions\"; use an 8-bit RGBA PNG for regional images or wall sets.");
            }
            foreach (string field in Media.SheetFields.Concat(Media.VisualMaterialFields).Append("wall_style").Where(field => asset.Json.TryGetProperty(field, out _)))
            {
                Error(asset, "asset.sheet", $"$.{field}", $"\"{field}\" is not valid on an SVG UI image.");
            }

            return;
        }

        if (PngImage.Read(bytes, out width, out height) is string problem)
        {
            Error(asset, "asset.image", "$.file", $"'{file}' {problem} Save it as an 8-bit RGBA PNG.");
            return;
        }

        _rules.ImageSizes[asset] = (width, height);
        if (_rules.References.Any(reference => reference.Value == asset && AreaTerrain.ReadsMap(reference.Key.Path)))
        {
            try
            {
                _rules.MapImages[asset] = PngRgba.Decode(bytes);
            }
            catch (Exception exception) when (exception is InvalidDataException or NotSupportedException)
            {
                Error(asset, "asset.image", "$.file", $"'{file}' can't be read as a map: {exception.Message} Save it as an 8-bit RGBA PNG.");
            }
        }
        if (asset.Json.TryGetProperty("fallback", out _))
        {
            Error(asset, "asset.video", "$.fallback", "\"fallback\" is only for video assets.");
        }

        if (asset.Json.TryGetProperty("alpha_cutoff", out JsonElement alphaCutoffEl))
        {
            double cutoff = alphaCutoffEl.GetDouble();
            if (cutoff < 0 || cutoff > 1)
            {
                Error(asset, "asset.alpha", "$.alpha_cutoff", "alpha_cutoff must be between 0 and 1.");
            }
        }

        if (sheet && asset.Json.TryGetProperty("wall_style", out _))
        {
            Error(asset, "asset.wall-style", "$.wall_style", "\"wall_style\" applies only to wall_set image assets, not sprite sheets.");
        }

        if (asset.Json.TryGetProperty("regions", out JsonElement regions))
        {
            if (sheet)
            {
                Error(asset, "asset.regions", "$.regions", "Only an image has regions; a sheet is cut into frames by its frame_size.");
            }
            else
            {
                CheckRegions(asset, regions, width, height);
            }
        }

        if (sheet)
        {
            CheckSheet(asset, source, width, height);
            CheckPuppet(asset, source);
        }
        else
        {
            foreach (string field in Media.SheetFields.Where(field => asset.Json.TryGetProperty(field, out _)))
            {
                Error(asset, "asset.sheet", $"$.{field}", $"\"{field}\" is a sheet field; this asset is an image. Make it \"media\": \"sheet\" to cut it into frames.");
            }
        }
    }

    private void CheckRegions(Definition asset, JsonElement regions, int width, int height)
    {
        foreach (JsonProperty region in regions.EnumerateObject())
        {
            int[] rect = region.Value.EnumerateArray().Select(value => value.GetInt32()).ToArray();
            if (rect[0] < 0 || rect[1] < 0 || rect[2] < 1 || rect[3] < 1 || (long)rect[0] + rect[2] > width || (long)rect[1] + rect[3] > height)
            {
                Error(asset, "asset.regions", $"$.regions.{region.Name}", $"[{string.Join(", ", rect)}] must be [x, y, width, height] with a positive size inside the {width} x {height} image.");
                continue;
            }

            CheckLinearCrop(asset, $"$.regions.{region.Name}", rect[0], rect[1], rect[2], rect[3], width, height, "region");
        }
    }

    /// <summary>
    /// The pinned Engine rejects a degenerate sprite-atlas UV rectangle. A
    /// half-pixel inset keeps linear filtering inside a crop, but a one-pixel
    /// cropped axis would collapse when both edges move inward. Reject that
    /// one concrete case at the module boundary so the DOM and Engine retain
    /// the same authored sampling policy.
    /// </summary>
    private void CheckLinearCrop(Definition asset, string path, int x, int y, int cropWidth, int cropHeight, int imageWidth, int imageHeight, string kind)
    {
        if (!asset.Json.TryGetProperty("sampling", out JsonElement sampling)
            || sampling.ValueKind != JsonValueKind.String
            || sampling.GetString() != "linear")
        {
            return;
        }

        string? axis = x > 0 || cropWidth < imageWidth
            ? cropWidth == 1 ? "width" : null
            : null;
        axis ??= y > 0 || cropHeight < imageHeight
            ? cropHeight == 1 ? "height" : null
            : null;
        if (axis is not null)
        {
            Error(asset, "asset.sampling", path, $"linear sampling cannot inset a one-pixel cropped {kind} on its {axis} axis without bleeding into adjacent texels or collapsing to a degenerate UV rectangle (a CSHARP_SPRITE_ATLAS_FRAME warning in the Engine). Use \"nearest\" for this crop or make its {axis} dimension at least 2 pixels.");
        }
    }

    /// <summary>A figure draws or icons exactly one subject, and nothing has two figures.</summary>
    private void CheckFigure(Definition figure)
    {
        bool template = figure.Json.TryGetProperty("character", out _);
        bool characterClass = figure.Json.TryGetProperty("class", out _);
        bool body = figure.Json.TryGetProperty("body", out _);
        bool item = figure.Json.TryGetProperty("item", out _);
        bool terrain = figure.Json.TryGetProperty("terrain", out _);
        bool spell = figure.Json.TryGetProperty("spell", out _);
        bool condition = figure.Json.TryGetProperty("condition", out _);
        bool action = figure.Json.TryGetProperty("action", out _);
        bool track = figure.Json.TryGetProperty("track", out _);
        bool currency = figure.Json.TryGetProperty("currency", out _);
        bool evt = figure.Json.TryGetProperty("event", out _);
        int subjects = (template ? 1 : 0) + (characterClass ? 1 : 0) + (body ? 1 : 0) + (item ? 1 : 0) + (terrain ? 1 : 0)
            + (spell ? 1 : 0) + (condition ? 1 : 0) + (action ? 1 : 0) + (track ? 1 : 0) + (currency ? 1 : 0) + (evt ? 1 : 0);
        if (subjects != 1)
        {
            Error(figure, "figure.subject", "$", "A figure binds exactly one subject: give one of \"character\", \"class\", \"body\", \"item\", \"terrain\" (with \"combat\"), \"spell\", \"condition\", \"action\", \"track\", \"currency\" or \"event\".");
            return;
        }

        if (spell || condition || action || track || currency || evt)
        {
            string kindName = spell ? "spell" : condition ? "condition" : action ? "action" : track ? "track" : currency ? "currency" : "event";
            Dictionary<Definition, Definition> targetMap = spell ? _rules.SpellIcons
                : condition ? _rules.ConditionIcons
                : action ? _rules.ActionIcons
                : track ? _rules.TrackIcons
                : currency ? _rules.CurrencyIcons
                : _rules.EventIcons;
            CheckIconFigure(figure, kindName, targetMap);
            return;
        }

        if (item)
        {
            CheckItemFigure(figure);
            return;
        }

        if (figure.Json.TryGetProperty("wears", out _))
        {
            Error(figure, "figure.wears", "$.wears", "Only an item figure has \"wears\": what equipping the item puts on its wearer.");
        }

        if (figure.Json.TryGetProperty("attachment", out _) || figure.Json.TryGetProperty("attachments", out _) || figure.Json.TryGetProperty("fx", out _) || figure.Json.TryGetProperty("viewmodel", out _))
        {
            string badPath = figure.Json.TryGetProperty("attachment", out _) ? "$.attachment"
                : figure.Json.TryGetProperty("attachments", out _) ? "$.attachments"
                : figure.Json.TryGetProperty("fx", out _) ? "$.fx"
                : "$.viewmodel";
            Error(figure, "figure.attachment", badPath, "Only an item figure may set \"attachment\", \"attachments\", \"fx\" or \"viewmodel\".");
        }

        bool hasSprite = figure.Json.TryGetProperty("sprite", out _);
        bool hasCubeObject = figure.Json.TryGetProperty("cube_object", out _);
        if (terrain)
        {
            if (figure.Json.TryGetProperty("combat_scale", out _))
            {
                Error(figure, "figure.combat-scale", "$.combat_scale", "Only character and class figures may set \"combat_scale\".");
            }

            if (hasCubeObject)
            {
                Error(figure, "figure.cube_object", "$.cube_object", "A terrain figure draws a \"sprite\" sheet; remove \"cube_object\".");
                return;
            }

            if (!hasSprite)
            {
                Error(figure, "figure.sprite", "$.sprite", "A character, class, body or terrain figure needs the \"sprite\" that draws it.");
                return;
            }

            CheckTerrainFigure(figure);
            return;
        }

        if (hasSprite && hasCubeObject)
        {
            Error(figure, "figure.cube_object", "$.cube_object", "Give either \"sprite\" or \"cube_object\", not both.");
            return;
        }

        if (!hasSprite && !hasCubeObject)
        {
            Error(figure, "figure.sprite", "$.sprite", "A character, class, body or terrain figure needs the \"sprite\" (or \"cube_object\") that draws it.");
            return;
        }

        if (!hasCubeObject)
        {
            foreach (string cubeOnly in new[] { "surfaces", "materials", "scale" })
            {
                if (figure.Json.TryGetProperty(cubeOnly, out _))
                {
                    Error(figure, "figure.cube_object", $"$.{cubeOnly}", $"\"{cubeOnly}\" is only used with \"cube_object\" on a figure.");
                }
            }
        }

        string path = template ? "$.character" : body ? "$.body" : "$.class";
        string visualPath = hasCubeObject ? "$.cube_object" : "$.sprite";
        if (!_rules.References.TryGetValue((figure, path), out Definition? subject) || !_rules.References.TryGetValue((figure, visualPath), out Definition? visualAsset))
        {
            return;
        }

        Definition? earlier = _rules.OfType(DefinitionTypes.Figure)
            .TakeWhile(other => other != figure)
            .FirstOrDefault(other => _rules.References.TryGetValue((other, path), out Definition? drawn) && drawn == subject);
        if (earlier is not null)
        {
            Error(figure, "figure.duplicate", path, $"{subject.QualifiedId} already has a figure ({earlier.QualifiedId}); a module set has one figure for each character, class or body.");
            return;
        }

        _rules.Figures[subject] = visualAsset;
        if (hasCubeObject)
        {
            double scale = 1.0;
            if (figure.Json.TryGetProperty("scale", out JsonElement scaleEl))
            {
                scale = scaleEl.GetDouble();
                if (scale <= 0)
                {
                    Error(figure, "figure.cube_object", "$.scale", "scale must be > 0.");
                }
            }

            Definition? surfaceSet = _rules.References.GetValueOrDefault((figure, "$.surfaces"));
            Dictionary<string, string>? materials = null;
            if (figure.Json.TryGetProperty("materials", out JsonElement matsEl))
            {
                materials = new Dictionary<string, string>(StringComparer.Ordinal);
                JsonElement? knownSurfaces = surfaceSet is not null && surfaceSet.Json.TryGetProperty("surfaces", out JsonElement surfMap) ? surfMap : null;
                foreach (JsonProperty entry in matsEl.EnumerateObject())
                {
                    string target = entry.Value.GetString()!;
                    if (knownSurfaces is JsonElement known && !known.TryGetProperty(target, out _))
                    {
                        Error(figure, "figure.cube_object", $"$.materials.{entry.Name}", $"'{target}' is not a surface of {surfaceSet!.QualifiedId}.");
                    }

                    materials[entry.Name] = target;
                }
            }

            _rules.CubeObjectFigures[subject] = new CubeObjectFigureBinding(visualAsset, surfaceSet, materials, scale);
        }

        if (_rules.References.TryGetValue((figure, "$.icon"), out Definition? icon))
        {
            _rules.Icons[subject] = icon;
        }

        if (figure.Json.TryGetProperty("combat_scale", out JsonElement combatScaleEl))
        {
            if (body)
            {
                Error(figure, "figure.combat-scale", "$.combat_scale", "Only character and class figures may set \"combat_scale\".");
            }
            else
            {
                double combatScale = combatScaleEl.GetDouble();
                if (!double.IsFinite(combatScale) || combatScale <= 0.0)
                {
                    Error(figure, "figure.combat-scale", "$.combat_scale", "combat_scale must be greater than 0.");
                }
                else
                {
                    _rules.FigureCombatScales[subject] = (float)combatScale;
                }
            }
        }

        CheckFigurePortraits(figure, subject);
        if (hasSprite)
        {
            CheckFigureAnimations(figure, subject, visualAsset);
        }

        if (!template && (figure.Json.TryGetProperty("unknown_sprite", out _) || figure.Json.TryGetProperty("unknown_icon", out _)))
        {
            Error(figure, "figure.unknown", figure.Json.TryGetProperty("unknown_sprite", out _) ? "$.unknown_sprite" : "$.unknown_icon", "Only a character figure may set \"unknown_sprite\" or \"unknown_icon\".");
        }
        else if (template)
        {
            if (_rules.References.TryGetValue((figure, "$.unknown_sprite"), out Definition? unknownSprite))
            {
                _rules.UnknownFigures[subject] = unknownSprite;
            }

            if (_rules.References.TryGetValue((figure, "$.unknown_icon"), out Definition? unknownIcon))
            {
                _rules.UnknownIcons[subject] = unknownIcon;
            }
        }
    }

    /// <summary>An icon-only figure binds an icon asset to a spell, condition, action, track, currency, or event.</summary>
    private void CheckIconFigure(Definition figure, string kindName, Dictionary<Definition, Definition> targetMap)
    {
        foreach (string forbidden in new[] { "sprite", "cube_object", "surfaces", "materials", "scale", "combat_scale", "wears", "attachment", "attachments", "fx", "viewmodel", "world_mesh", "world_scale", "unknown_sprite", "unknown_icon", "portrait", "portrait_states", "wardrobe_portraits", "animations", "combat" })
        {
            if (figure.Json.TryGetProperty(forbidden, out _))
            {
                Error(figure, "figure.icon-only", $"$.{forbidden}", $"A {kindName} figure binds only \"icon\"; remove \"{forbidden}\".");
            }
        }

        if (!figure.Json.TryGetProperty("icon", out _))
        {
            Error(figure, "figure.icon", "$.icon", $"A {kindName} figure needs an \"icon\" asset (picture slot).");
            return;
        }

        string subjectPath = $"$.{kindName}";
        if (!_rules.References.TryGetValue((figure, subjectPath), out Definition? subject)
            || !_rules.References.TryGetValue((figure, "$.icon"), out Definition? icon))
        {
            return;
        }

        if (icon.Type != DefinitionTypes.Asset || Media.MediaOf(icon) is not ("image" or "sheet"))
        {
            Error(figure, "figure.icon", "$.icon", $"Icon '{icon.QualifiedId}' must be an image or sheet asset.");
            return;
        }

        Definition? earlier = _rules.OfType(DefinitionTypes.Figure)
            .TakeWhile(other => other != figure)
            .FirstOrDefault(other => _rules.References.TryGetValue((other, subjectPath), out Definition? bound) && bound == subject);
        if (earlier is not null)
        {
            Error(figure, "figure.duplicate", subjectPath, $"{subject.QualifiedId} already has a figure ({earlier.QualifiedId}); a module set has one figure for each {kindName}.");
            return;
        }

        targetMap[subject] = icon;
    }

    /// <summary>
    /// An item figure says which wardrobe choices the item puts on, each one a
    /// choice some figure sheet's wardrobe declares; it draws nothing itself.
    /// </summary>
    private void CheckItemFigure(Definition figure)
    {
        if (figure.Json.TryGetProperty("sprite", out _))
        {
            Error(figure, "figure.item", "$.sprite", "An item figure dresses its wearer or gives the item an icon; it draws no sprite itself. Remove \"sprite\".");
        }

        if (figure.Json.TryGetProperty("cube_object", out _))
        {
            Error(figure, "figure.item", "$.cube_object", "An item figure draws no cube_object itself; place pickups as interactables with \"cube_object\" instead.");
        }

        if (figure.Json.TryGetProperty("animations", out _))
        {
            Error(figure, "figure.animations", "$.animations", "Only a character, class, or body figure with a sprite sheet may declare \"animations\".");
        }

        if (figure.Json.TryGetProperty("unknown_sprite", out _) || figure.Json.TryGetProperty("unknown_icon", out _))
        {
            Error(figure, "figure.unknown", figure.Json.TryGetProperty("unknown_sprite", out _) ? "$.unknown_sprite" : "$.unknown_icon", "Only a character figure may set \"unknown_sprite\" or \"unknown_icon\".");
        }

        if (figure.Json.TryGetProperty("combat_scale", out _))
        {
            Error(figure, "figure.combat-scale", "$.combat_scale", "Only character and class figures may set \"combat_scale\".");
        }

        bool icon = figure.Json.TryGetProperty("icon", out _);
        bool dresses = figure.Json.TryGetProperty("wears", out JsonElement wears) && wears.EnumerateObject().Any();
        bool hasSingleAtt = figure.Json.TryGetProperty("attachment", out _);
        bool hasMultiAtt = figure.Json.TryGetProperty("attachments", out JsonElement attMap) && attMap.EnumerateObject().Any();
        bool hasFx = figure.Json.TryGetProperty("fx", out _);
        bool hasViewmodel = figure.Json.TryGetProperty("viewmodel", out _);
        bool hasWorldMesh = figure.Json.TryGetProperty("world_mesh", out _);
        if (hasSingleAtt && hasMultiAtt)
        {
            Error(figure, "figure.attachment", "$.attachments", "Give either \"attachment\" or \"attachments\", not both.");
        }

        if (hasFx && !hasSingleAtt && !hasMultiAtt)
        {
            Error(figure, "figure.attachment", "$.fx", "An item figure's \"fx\" enchantment overlay requires \"attachment\" or \"attachments\".");
        }

        if (figure.Json.TryGetProperty("world_scale", out JsonElement scaleEl) && scaleEl.GetDouble() <= 0)
        {
            Error(figure, "figure.world-scale", "$.world_scale", "world_scale must be greater than 0.");
        }

        if (!icon && !dresses && !hasSingleAtt && !hasMultiAtt && !hasViewmodel && !hasWorldMesh)
        {
            Error(figure, "figure.item", "$.wears", "An item figure needs \"wears\", \"icon\", \"attachment\", \"attachments\", \"viewmodel\", or \"world_mesh\".");
            return;
        }

        if (!_rules.References.TryGetValue((figure, "$.item"), out Definition? item))
        {
            return;
        }

        // Every sheet's choices for each param, in the order the sheets declare them.
        Dictionary<string, List<string>> known = [];
        foreach (Definition sheet in _rules.OfType(DefinitionTypes.Asset).Where(asset => asset.Json.TryGetProperty("wardrobe", out _)))
        {
            foreach (JsonProperty param in sheet.Json.GetProperty("wardrobe").EnumerateObject())
            {
                if (!known.TryGetValue(param.Name, out List<string>? names))
                {
                    known[param.Name] = names = [];
                }

                names.AddRange(param.Value.EnumerateArray().Select(choice => choice.GetString()!).Where(choice => !names.Contains(choice)));
            }
        }

        Dictionary<string, string> chosen = [];
        List<JsonProperty> worn = dresses ? [.. wears.EnumerateObject()] : [];
        foreach (JsonProperty wear in worn)
        {
            string choice = wear.Value.GetString()!;
            if (!known.TryGetValue(wear.Name, out List<string>? names))
            {
                string parameters = known.Count == 0 ? "No sheet in the module set has a \"wardrobe\"." : $"Wardrobe params: {string.Join(", ", known.Keys.Order(StringComparer.Ordinal))}.";
                Error(figure, "figure.wears", $"$.wears.{wear.Name}", $"'{wear.Name}' is not a param any figure sheet's wardrobe declares. {parameters}");
                continue;
            }

            if (!names.Contains(choice))
            {
                Error(figure, "figure.wears", $"$.wears.{wear.Name}", $"No figure sheet's wardrobe has the {wear.Name} '{choice}'. Its choices: {string.Join(", ", names)}.");
                continue;
            }

            chosen[wear.Name] = choice;
        }

        Definition? earlier = _rules.OfType(DefinitionTypes.Figure)
            .TakeWhile(other => other != figure)
            .FirstOrDefault(other => _rules.References.TryGetValue((other, "$.item"), out Definition? dressed) && dressed == item);
        if (earlier is not null)
        {
            Error(figure, "figure.duplicate", "$.item", $"{item.QualifiedId} already has a figure ({earlier.QualifiedId}); a module set has one figure for each item.");
            return;
        }

        if (dresses)
        {
            _rules.Wears[item] = chosen;
        }

        if (icon && _rules.References.TryGetValue((figure, "$.icon"), out Definition? picture))
        {
            _rules.ItemIcons[item] = picture;
        }

        if (hasViewmodel)
        {
            _rules.ItemViewmodels[item] = figure;
        }

        if (hasWorldMesh && _rules.References.TryGetValue((figure, "$.world_mesh"), out Definition? worldMeshAsset))
        {
            float worldScale = figure.Json.TryGetProperty("world_scale", out JsonElement wsEl) ? (float)wsEl.GetDouble() : 1f;
            _rules.ItemWorldMeshes[item] = (worldMeshAsset, worldScale > 0f ? worldScale : 1f);
        }

        Definition? fxOverride = hasFx && _rules.References.TryGetValue((figure, "$.fx"), out Definition? fxRef) ? fxRef : null;
        if (hasSingleAtt && _rules.References.TryGetValue((figure, "$.attachment"), out Definition? singleAtt))
        {
            string socket = singleAtt.Json.GetProperty("socket").GetString()!;
            _rules.ItemAttachments[item] = [new RuleSet.ItemAttachmentBinding(socket, singleAtt, fxOverride)];
        }
        else if (hasMultiAtt)
        {
            List<RuleSet.ItemAttachmentBinding> list = [];
            foreach (JsonProperty entry in attMap.EnumerateObject())
            {
                if (!DefinitionIds.IsValid(entry.Name))
                {
                    Error(figure, "figure.attachment", $"$.attachments.{entry.Name}", $"'{entry.Name}' is not a valid socket ID ({DefinitionIds.FormatDescription}).");
                    continue;
                }

                if (_rules.References.TryGetValue((figure, $"$.attachments.{entry.Name}"), out Definition? attDef))
                {
                    list.Add(new RuleSet.ItemAttachmentBinding(entry.Name, attDef, fxOverride));
                }
            }

            if (list.Count > 0)
            {
                _rules.ItemAttachments[item] = list;
            }
        }
    }

    /// <summary>A terrain figure names a key its combat's field declares, once in the module set.</summary>
    private void CheckTerrainFigure(Definition figure)
    {
        if (!figure.Json.TryGetProperty("combat", out _))
        {
            Error(figure, "figure.subject", "$.combat", "A terrain figure needs the \"combat\" whose field declares the terrain.");
            return;
        }

        if (!_rules.References.TryGetValue((figure, "$.combat"), out Definition? combat) || !_rules.References.TryGetValue((figure, "$.sprite"), out Definition? sprite))
        {
            return;
        }

        string key = figure.Json.GetProperty("terrain").GetString()!;
        Dictionary<char, Terrain> kinds = combat.Json.TryGetProperty("field", out JsonElement field) ? CombatField.Kinds(field) : [];
        if (key.Length != 1 || !kinds.ContainsKey(key[0]))
        {
            string known = kinds.Count == 0 ? $"Combat '{combat.Id}' declares no terrain." : $"Its terrain: {string.Join(", ", kinds.Keys.Select(k => $"'{k}'"))}.";
            Error(figure, "figure.subject", "$.terrain", $"'{key}' is not terrain the field of combat '{combat.Id}' declares. {known}");
            return;
        }

        if (!_rules.TerrainFigures.TryAdd((combat, key[0]), sprite))
        {
            Error(figure, "figure.duplicate", "$.terrain", $"Terrain '{key}' of {combat.QualifiedId} already has a figure; a module set has one figure for each.");
        }
    }

    private static bool Inside(int value, int size) => value >= 0 && value < size;

    private static bool InSource(string file) => file.Split('/')[0] == ManifestReader.SourceDirectory;

    private static string SourceProblem(string file)
    {
        return $"'{file}' is in the module's {ManifestReader.SourceDirectory}/ folder, which holds what made the module (prompts, generators, source art) and is never loaded. "
            + "Export the runtime file outside it (for example sprites/ or puppets/) and point here.";
    }

    private static string ExcludedProblem(string file)
    {
        return $"'{file}' is left out of the module by its {BundleExclusions.FileName}, so the Game never has it. "
            + $"Point at a file the module ships, or remove the pattern that matches it from {BundleExclusions.FileName}.";
    }

    /// <summary>A wardrobe belongs to a puppet and names each param's choices once.</summary>
    private void CheckWardrobe(Definition asset)
    {
        if (!asset.Json.TryGetProperty("wardrobe", out JsonElement wardrobe))
        {
            return;
        }

        bool isParahuman = Media.MediaOf(asset) == "model" && RendererKinds.FigureKindOf(asset) == RendererKinds.Parahuman;
        if (!asset.Json.TryGetProperty("puppet", out _) && !asset.Json.TryGetProperty("vdtm", out _) && !isParahuman)
        {
            Error(asset, "asset.wardrobe", "$.wardrobe", "A wardrobe's choices drive a puppet, vdtm, or parahuman figure, but this asset has none of them.");
            return;
        }

        foreach (JsonProperty param in wardrobe.EnumerateObject())
        {
            HashSet<string> seen = [];
            int index = 0;
            foreach (JsonElement choice in param.Value.EnumerateArray())
            {
                string name = choice.GetString()!;
                if (name.Length == 0 || !seen.Add(name))
                {
                    Error(asset, "asset.wardrobe", $"$.wardrobe.{param.Name}[{index}]", name.Length == 0
                        ? "A wardrobe choice needs a name."
                        : $"'{name}' is already a {param.Name} choice; each choice is named once, since its place sets the param.");
                }

                index++;
            }
        }
    }

    /// <summary>A sheet's puppet (.clm) and/or Bone-Local VDTM (.vdtm.json) files in the same module.</summary>
    private void CheckPuppet(Definition asset, ModuleSource source)
    {
        CheckWardrobe(asset);
        CheckVdtm(asset, source);
        bool hasVdtm = asset.Json.TryGetProperty("vdtm", out _);
        if (!asset.Json.TryGetProperty("puppet", out JsonElement puppet))
        {
            if (!hasVdtm && asset.Json.TryGetProperty("animations", out JsonElement animations))
            {
                foreach (JsonProperty animation in animations.EnumerateObject().Where(animation => animation.Value.TryGetProperty("clip", out _)))
                {
                    Error(asset, "asset.puppet", $"$.animations.{animation.Name}.clip", "\"clip\" names a puppet or vdtm clip, but this sheet has neither \"puppet\" nor \"vdtm\".");
                }
            }

            return;
        }

        string file = puppet.GetString()!;
        if (file.Split('/').Any(part => part is "" or "." or "..") || file.Contains('\\', StringComparison.Ordinal) || file.Contains(':', StringComparison.Ordinal))
        {
            Error(asset, "asset.puppet", "$.puppet", $"'{file}' must be a relative path inside the module, with forward slashes.");
            return;
        }

        if (InSource(file))
        {
            Error(asset, "asset.puppet", "$.puppet", SourceProblem(file));
            return;
        }

        if (source.Excludes(file))
        {
            Error(asset, "asset.puppet", "$.puppet", ExcludedProblem(file));
            return;
        }

        if (!source.Contains(file))
        {
            Error(asset, "asset.puppet", "$.puppet", $"There is no file '{file}' in module '{asset.Module}' ({source.PathOf(file)}).");
            return;
        }

        if (!Starts(source.Read(file), "NYANPASU"))
        {
            Error(asset, "asset.puppet", "$.puppet", $"'{file}' is not a Catchlight .clm model; build one with puppet-studio (build/puppet.clm).");
        }

        if (!asset.Json.TryGetProperty("faces", out _) || !asset.Json.TryGetProperty("height", out _))
        {
            Error(asset, "asset.puppet", "$.puppet", "A puppet stands in the world like a figure, so its sheet needs \"faces\" and \"height\".");
        }
    }

    /// <summary>A sheet's live GPU Bone-Local VDTM descriptor (.vdtm.json) and its referenced GLB and PNG atlases.</summary>
    private void CheckVdtm(Definition asset, ModuleSource source)
    {
        if (!asset.Json.TryGetProperty("vdtm", out JsonElement vdtm))
        {
            return;
        }

        if (!asset.Json.TryGetProperty("faces", out _) || !asset.Json.TryGetProperty("height", out _))
        {
            Error(asset, "asset.vdtm", "$.vdtm", "A VDTM figure stands in the world like a figure, so its sheet needs \"faces\" and \"height\".");
        }

        string file = vdtm.GetString()!;
        CheckVdtmDescriptor(asset, source, file, "$.vdtm", checkWardrobeVariants: true);
    }

    private void CheckVdtmDescriptor(Definition asset, ModuleSource source, string file, string jsonPath, bool checkWardrobeVariants)
    {
        if (!CheckModuleRelativePath(asset, source, "asset.vdtm", jsonPath, file))
        {
            return;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(source.Read(file));
        }
        catch (JsonException ex)
        {
            Error(asset, "asset.vdtm", jsonPath, $"'{file}' is not valid VDTM JSON: {ex.Message}");
            return;
        }

        using (doc)
        {
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("format", out JsonElement fmt)
                || fmt.GetString() != "rvdtm-engine-v1")
            {
                Error(asset, "asset.vdtm", jsonPath, $"'{file}' must have \"format\": \"rvdtm-engine-v1\"; export it with `tales puppet orbit vdtm-engine`.");
                return;
            }

            string dir = file.Contains('/', StringComparison.Ordinal) ? file[..(file.LastIndexOf('/') + 1)] : string.Empty;
            CheckVdtmMember(asset, source, root, dir, "mesh", jsonPath, "glTF", "glTF 2.0 .glb");
            CheckVdtmMember(asset, source, root, dir, "color", jsonPath, "\u0089PNG", "PNG");
            CheckVdtmMember(asset, source, root, dir, "depth", jsonPath, "\u0089PNG", "PNG");
            if (root.TryGetProperty("fallback", out _))
            {
                CheckVdtmMember(asset, source, root, dir, "fallback", jsonPath, "\u0089PNG", "PNG");
            }

            if (checkWardrobeVariants && root.TryGetProperty("wardrobe", out JsonElement wardrobe) && wardrobe.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty param in wardrobe.EnumerateObject())
                {
                    if (param.Value.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    foreach (JsonProperty choice in param.Value.EnumerateObject())
                    {
                        if (choice.Value.ValueKind == JsonValueKind.String && choice.Value.GetString() is string variantFile)
                        {
                            string resolved = ResolveSibling(dir, variantFile);
                            CheckVdtmDescriptor(asset, source, resolved, $"{jsonPath}.wardrobe.{param.Name}.{choice.Name}", checkWardrobeVariants: false);
                        }
                    }
                }
            }
        }
    }

    private void CheckVdtmMember(
        Definition asset,
        ModuleSource source,
        JsonElement root,
        string dir,
        string property,
        string jsonPath,
        string expectedMagic,
        string formatName)
    {
        if (!root.TryGetProperty(property, out JsonElement value) || value.ValueKind != JsonValueKind.String || value.GetString() is not string name)
        {
            Error(asset, "asset.vdtm", jsonPath, $"VDTM descriptor is missing string field \"{property}\".");
            return;
        }

        string resolved = ResolveSibling(dir, name);
        if (!CheckModuleRelativePath(asset, source, "asset.vdtm", $"{jsonPath}.{property}", resolved))
        {
            return;
        }

        byte[] bytes = source.Read(resolved);
        if (expectedMagic == "\u0089PNG")
        {
            if (PngImage.Read(bytes, out _, out _) is string pngProblem)
            {
                Error(asset, "asset.vdtm", $"{jsonPath}.{property}", $"'{resolved}' {pngProblem}");
            }

            return;
        }

        if (!Starts(bytes, expectedMagic))
        {
            Error(asset, "asset.vdtm", $"{jsonPath}.{property}", $"'{resolved}' is not a {formatName} file.");
        }
    }

    private bool CheckModuleRelativePath(Definition asset, ModuleSource source, string code, string jsonPath, string file)
    {
        if (file.Split('/').Any(part => part is "" or "." or "..") || file.Contains('\\', StringComparison.Ordinal) || file.Contains(':', StringComparison.Ordinal))
        {
            Error(asset, code, jsonPath, $"'{file}' must be a relative path inside the module, with forward slashes.");
            return false;
        }

        if (InSource(file))
        {
            Error(asset, code, jsonPath, SourceProblem(file));
            return false;
        }

        if (source.Excludes(file))
        {
            Error(asset, code, jsonPath, ExcludedProblem(file));
            return false;
        }

        if (!source.Contains(file))
        {
            Error(asset, code, jsonPath, $"There is no file '{file}' in module '{asset.Module}' ({source.PathOf(file)}).");
            return false;
        }

        return true;
    }

    private static string ResolveSibling(string dir, string path)
    {
        return path.Contains('/', StringComparison.Ordinal) || dir.Length == 0 ? path : dir + path;
    }

    /// <summary>A sprite sheet is a whole grid of equal frames; its animations play frames it has.</summary>
    private void CheckSheet(Definition asset, ModuleSource source, int width, int height)
    {
        JsonElement json = asset.Json;
        if (!json.TryGetProperty("frame_size", out _))
        {
            Error(asset, "asset.sheet", "$", "A sheet needs \"frame_size\", the [width, height] of one frame (see `tales schema asset`).");
        }

        if (json.TryGetProperty("height", out JsonElement standing) && standing.GetDouble() <= 0)
        {
            Error(asset, "asset.sheet", "$.height", "height must be more than 0 cells.");
        }

        if (json.TryGetProperty("roughness", out JsonElement roughnessEl))
        {
            double roughness = roughnessEl.GetDouble();
            if (roughness < 0 || roughness > 1)
            {
                Error(asset, "asset.sheet", "$.roughness", "roughness must be between 0 and 1.");
            }
        }

        if (json.TryGetProperty("normal_scale", out JsonElement normalScaleEl) && normalScaleEl.GetDouble() < 0)
        {
            Error(asset, "asset.sheet", "$.normal_scale", "normal_scale must be nonnegative.");
        }

        if (json.TryGetProperty("normal", out JsonElement normalEl) && normalEl.GetString() is string normalFile)
        {
            try
            {
                byte[] normalBytes = source.Read(normalFile);
                if (PngImage.Read(normalBytes, out int normalWidth, out int normalHeight) is string problem)
                {
                    Error(asset, "asset.normal", "$.normal", $"'{normalFile}' {problem} Save it as an 8-bit RGBA PNG.");
                }
                else if (normalWidth != width || normalHeight != height)
                {
                    Error(asset, "asset.normal", "$.normal", $"Normal sheet '{normalFile}' is {normalWidth} x {normalHeight}, but albedo sheet is {width} x {height}; both must match pixel-for-pixel.");
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                Error(asset, "asset.normal", "$.normal", $"Can't read normal sheet '{normalFile}': {exception.Message}");
            }
        }

        if (!json.TryGetProperty("frame_size", out JsonElement size))
        {
            return;
        }

        int frameWidth = size[0].GetInt32();
        int frameHeight = size[1].GetInt32();
        if (frameWidth < 1 || frameHeight < 1 || width % frameWidth != 0 || height % frameHeight != 0)
        {
            Error(asset, "asset.sheet", "$.frame_size", $"[{frameWidth}, {frameHeight}] must divide the {width} x {height} image into whole frames.");
            return;
        }

        CheckLinearCrop(asset, "$.frame_size", 0, 0, frameWidth, frameHeight, width, height, "sheet frame");

        int cells = width / frameWidth * (height / frameHeight);
        int count = cells;
        if (json.TryGetProperty("frame_count", out JsonElement declared))
        {
            count = declared.GetInt32();
            if (count < 1 || count > cells)
            {
                Error(asset, "asset.sheet", "$.frame_count", $"frame_count must be from 1 to the {cells} frames the image holds.");
                return;
            }
        }

        if (json.TryGetProperty("anchor", out JsonElement anchor)
            && (!Inside(anchor[0].GetInt32(), frameWidth) || !Inside(anchor[1].GetInt32(), frameHeight)))
        {
            Error(asset, "asset.sheet", "$.anchor", $"The anchor must be a pixel inside the {frameWidth} x {frameHeight} frame.");
        }

        if (!json.TryGetProperty("animations", out JsonElement animations))
        {
            return;
        }

        bool directionalStills = RendererKinds.FigureKindOf(asset) == RendererKinds.DirectionalStills;
        CheckSheetAnimationMap(asset, animations, "$.animations", "asset.sheet", count, directionalStills);
    }

    private void CheckSheetAnimationMap(
        Definition owner,
        JsonElement animations,
        string rootPath,
        string rule,
        int frameCount,
        bool directionalStills)
    {
        foreach (JsonProperty animation in animations.EnumerateObject())
        {
            string at = $"{rootPath}.{animation.Name}";
            JsonElement played = animation.Value.GetProperty("frames");
            int framesLen = played.GetArrayLength();
            if (framesLen == 0)
            {
                Error(owner, rule, $"{at}.frames", "An animation plays at least one frame.");
            }

            if (!directionalStills)
            {
                int index = 0;
                foreach (JsonElement frame in played.EnumerateArray())
                {
                    int f = frame.GetInt32();
                    if (f < 0 || f >= frameCount)
                    {
                        Error(owner, rule, $"{at}.frames[{index}]", $"Frame {f} isn't in the sheet; frames are 0 to {frameCount - 1}.");
                    }

                    index++;
                }
            }

            bool hasFps = animation.Value.TryGetProperty("fps", out JsonElement fpsEl);
            bool hasDelays = animation.Value.TryGetProperty("frame_delays_ms", out JsonElement delaysEl);
            if (!hasFps && !hasDelays)
            {
                Error(owner, rule, at, "An animation needs either \"fps\" or \"frame_delays_ms\".");
            }

            if (hasFps && fpsEl.GetDouble() <= 0)
            {
                Error(owner, rule, $"{at}.fps", "fps must be more than 0.");
            }

            if (hasDelays)
            {
                int delaysLen = delaysEl.GetArrayLength();
                if (delaysLen != framesLen)
                {
                    Error(owner, rule, $"{at}.frame_delays_ms", $"frame_delays_ms length ({delaysLen}) must match frames length ({framesLen}).");
                }

                int di = 0;
                foreach (JsonElement delay in delaysEl.EnumerateArray())
                {
                    double ms = delay.GetDouble();
                    if (ms <= 0 || !double.IsFinite(ms))
                    {
                        Error(owner, rule, $"{at}.frame_delays_ms[{di}]", "Each delay in frame_delays_ms must be more than 0 ms.");
                    }

                    di++;
                }
            }

            if (animation.Value.TryGetProperty("loop_from", out JsonElement loopFromEl))
            {
                int loopFrom = loopFromEl.GetInt32();
                if (framesLen > 0 && (loopFrom < 0 || loopFrom >= framesLen))
                {
                    Error(owner, rule, $"{at}.loop_from", $"loop_from ({loopFrom}) must be a 0-based index within frames (0 to {framesLen - 1}).");
                }
            }
        }
    }

    private void CheckFigureAnimations(Definition figure, Definition subject, Definition sprite)
    {
        if (!figure.Json.TryGetProperty("animations", out JsonElement animations) || animations.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (Media.MediaOf(sprite) != "sheet" || !TryGetSheetFrameCount(sprite, out int frameCount))
        {
            Error(figure, "figure.animations", "$.animations", $"figure.animations requires a sprite sheet asset with frame_size; '{sprite.QualifiedId}' is not a sprite sheet.");
            return;
        }

        int errorsBefore = _diagnostics.Count;
        bool directionalStills = RendererKinds.FigureKindOf(sprite) == RendererKinds.DirectionalStills;
        CheckSheetAnimationMap(figure, animations, "$.animations", "figure.animations", frameCount, directionalStills);
        if (_diagnostics.Count == errorsBefore)
        {
            Dictionary<string, RustyTales.Sdk.Presentation.SheetAnimationClip> parsed = RustyTales.Sdk.Presentation.SheetAnimationTiming.ReadAll(animations);
            if (parsed.Count > 0)
            {
                _rules.FigureAnimations[subject] = parsed;
            }
        }
    }

    private bool TryGetSheetFrameCount(Definition sheet, out int count)
    {
        count = 0;
        if (Media.MediaOf(sheet) != "sheet"
            || !_rules.ImageSizes.TryGetValue(sheet, out (int Width, int Height) size)
            || !sheet.Json.TryGetProperty("frame_size", out JsonElement fs)
            || fs.ValueKind != JsonValueKind.Array
            || fs.GetArrayLength() != 2)
        {
            return false;
        }

        int fw = fs[0].GetInt32();
        int fh = fs[1].GetInt32();
        if (fw < 1 || fh < 1 || size.Width % fw != 0 || size.Height % fh != 0)
        {
            return false;
        }

        int cells = (size.Width / fw) * (size.Height / fh);
        count = sheet.Json.TryGetProperty("frame_count", out JsonElement declared) ? declared.GetInt32() : cells;
        return count >= 1;
    }

    private void CheckAreaView2D(Definition area)
    {
        if (!area.Json.TryGetProperty("view_2d", out JsonElement view2d) || view2d.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        int? mapW = null;
        int? mapH = null;
        if (area.Json.TryGetProperty("map", out JsonElement mapEl))
        {
            AreaMap? parsed = AreaMap.Parse(mapEl.EnumerateArray().Select(r => r.GetString()!).ToList(), []);
            if (parsed is not null)
            {
                mapW = parsed.Width;
                mapH = parsed.Height;
            }
        }
        else if (_rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? tm))
        {
            mapW = tm.Width;
            mapH = tm.Height;
        }

        Definition? areaSheet = _rules.TryReference(area, "$.view_2d.sheet");
        int areaSheetFrames = 0;
        if (areaSheet is not null)
        {
            if (!TryGetSheetFrameCount(areaSheet, out areaSheetFrames))
            {
                Error(area, "area.view-2d", "$.view_2d.sheet", $"view_2d.sheet '{areaSheet.QualifiedId}' must be a sheet asset with frame_size.");
            }
        }

        if (view2d.TryGetProperty("fallback_frame", out JsonElement fbFrameEl))
        {
            int fb = fbFrameEl.GetInt32();
            if (areaSheet is null)
            {
                Error(area, "area.view-2d", "$.view_2d.fallback_frame", "fallback_frame requires view_2d.sheet to be declared.");
            }
            else if (areaSheetFrames > 0 && (fb < 0 || fb >= areaSheetFrames))
            {
                Error(area, "area.view-2d", "$.view_2d.fallback_frame", $"Frame {fb} is outside sheet '{areaSheet.QualifiedId}' (0..{areaSheetFrames - 1}).");
            }
        }

        if (!view2d.TryGetProperty("cells", out JsonElement cellsEl) || cellsEl.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        HashSet<(int X, int Y)> seen = [];
        int index = 0;
        foreach (JsonElement cell in cellsEl.EnumerateArray())
        {
            string cellPath = $"$.view_2d.cells[{index}]";
            JsonElement at = cell.GetProperty("at");
            int cx = at[0].GetInt32();
            int cy = at[1].GetInt32();
            if (!seen.Add((cx, cy)))
            {
                Error(area, "area.view-2d", $"{cellPath}.at", $"Duplicate view_2d entry for cell [{cx}, {cy}].");
            }

            if (mapW is int w && mapH is int h && (cx < 0 || cy < 0 || cx >= w || cy >= h))
            {
                Error(area, "area.view-2d", $"{cellPath}.at", $"Cell [{cx}, {cy}] is outside area '{area.QualifiedId}' ({w} x {h}).");
            }

            Definition? cellSheet = _rules.TryReference(area, $"{cellPath}.sheet");
            int sheetFrames = areaSheetFrames;
            Definition? effectiveSheet = areaSheet;
            if (cellSheet is not null)
            {
                effectiveSheet = cellSheet;
                if (!TryGetSheetFrameCount(cellSheet, out sheetFrames))
                {
                    Error(area, "area.view-2d", $"{cellPath}.sheet", $"Cell sheet '{cellSheet.QualifiedId}' must be a sheet asset with frame_size.");
                    sheetFrames = 0;
                }
            }

            if (cell.TryGetProperty("frames", out JsonElement framesEl) && framesEl.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty entry in framesEl.EnumerateObject())
                {
                    int frame = entry.Value.GetInt32();
                    if (effectiveSheet is null)
                    {
                        Error(area, "area.view-2d", $"{cellPath}.frames.{entry.Name}", "Per-facing \"frames\" requires view_2d.sheet or cell.sheet.");
                    }
                    else if (sheetFrames > 0 && (frame < 0 || frame >= sheetFrames))
                    {
                        Error(area, "area.view-2d", $"{cellPath}.frames.{entry.Name}", $"Frame {frame} is outside sheet '{effectiveSheet.QualifiedId}' (0..{sheetFrames - 1}).");
                    }
                }
            }

            index++;
        }
    }

    private void CheckAreaPropAnimations(Definition area)
    {
        if (area.Json.TryGetProperty("cells", out JsonElement cellsEl) && cellsEl.ValueKind == JsonValueKind.Array)
        {
            int index = 0;
            foreach (JsonElement cell in cellsEl.EnumerateArray())
            {
                if (cell.TryGetProperty("prop", out JsonElement propEl)
                    && propEl.TryGetProperty("animation", out JsonElement animEl)
                    && animEl.GetString() is string animName
                    && _rules.TryReference(area, $"$.cells[{index}].prop.sprite") is Definition sprite)
                {
                    CheckPropAnimationExists(area, sprite, animName, $"$.cells[{index}].prop.animation");
                }

                index++;
            }
        }

        if (area.Json.TryGetProperty("objects", out JsonElement objectsEl) && objectsEl.ValueKind == JsonValueKind.Array)
        {
            int index = 0;
            foreach (JsonElement objEl in objectsEl.EnumerateArray())
            {
                if (objEl.TryGetProperty("animation", out JsonElement animEl)
                    && animEl.GetString() is string animName
                    && _rules.TryReference(area, $"$.objects[{index}].sprite") is Definition sprite)
                {
                    CheckPropAnimationExists(area, sprite, animName, $"$.objects[{index}].animation");
                }

                index++;
            }
        }
    }

    private void CheckPropAnimationExists(Definition area, Definition sprite, string animName, string path)
    {
        if (Media.MediaOf(sprite) != "sheet")
        {
            return;
        }

        if (!sprite.Json.TryGetProperty("animations", out JsonElement anims)
            || anims.ValueKind != JsonValueKind.Object
            || !anims.TryGetProperty(animName, out _))
        {
            string known = sprite.Json.TryGetProperty("animations", out JsonElement knownEl) && knownEl.ValueKind == JsonValueKind.Object
                ? $"Declared animations on '{sprite.QualifiedId}': {string.Join(", ", knownEl.EnumerateObject().Select(p => $"'{p.Name}'"))}"
                : $"'{sprite.QualifiedId}' declares no animations (it displays static frame 0).";
            Error(area, "area.prop-animation", path, $"Animation '{animName}' is not declared on sheet '{sprite.QualifiedId}'. {known}");
        }
    }

    private void CheckEconomy()
    {
        List<Definition> economies = _rules.OfType(DefinitionTypes.Economy).ToList();
        _rules.Economy = economies.FirstOrDefault();
        foreach (Definition extra in economies.Skip(1))
        {
            Error(extra, "economy.duplicate", "$.id", $"A module set has at most one economy; {economies[0].QualifiedId} already defines it. Patch that one instead.");
        }

        foreach (Definition economy in economies.Where(economy => _manifests[economy.Module].Kind != ModuleKind.Ruleset))
        {
            Error(economy, "economy.module", "$", "The economy belongs in the ruleset. Extensions and campaigns can patch its sell_fraction.");
        }

        Dictionary<string, decimal> exchange = new(StringComparer.Ordinal);
        if (_rules.Economy is Definition activeEconomy && activeEconomy.Json.TryGetProperty("exchange", out JsonElement exchangeEl))
        {
            foreach (JsonProperty entry in exchangeEl.EnumerateObject())
            {
                string path = $"$.exchange.{entry.Name}";
                Definition? currency = _rules.TryReference(activeEconomy, path);
                decimal rate = entry.Value.GetDecimal();
                if (rate <= 0)
                {
                    Error(activeEconomy, "economy.exchange", path, "Each exchange rate must be a positive number.");
                }
                else if (currency is not null)
                {
                    exchange[currency.Id] = rate;
                }
            }
        }

        _rules.CurrencyExchange = exchange;
    }

    private void CheckCurrencies()
    {
        foreach (Definition currency in _rules.OfType(DefinitionTypes.Currency))
        {
            if (_manifests[currency.Module].Kind != ModuleKind.Ruleset)
            {
                Error(currency, "currency.module", "$", "A currency belongs in the ruleset. Extensions and campaigns cannot introduce money types.");
            }
        }
    }

    private void CheckEvent(Definition definition)
    {
        string kind = definition.Json.GetProperty("kind").GetString()!;
        switch (kind)
        {
            case "text":
                CheckTextViews(definition);
                break;
            case "perception":
                CheckPerception(definition);
                break;
            case var effect when effect == RustyTales.Core.Domains.ScenesDomain.Effect.Name && _rules.Domains.FindKind("event", effect) is not null:
                CheckSceneEffect(definition);
                break;
            case "temple":
                CheckTempleEvent(definition);
                break;
            case "set":
                if (_rules.References.TryGetValue((definition, "$.variable"), out Definition? variable))
                {
                    CheckValueType(definition, "$.value", variable);
                }

                break;
            case "open" when string.IsNullOrWhiteSpace(definition.Json.GetProperty("door").GetString()):
                Error(definition, "event.open", "$.door", "An open event needs the ID of a door in the current area.");
                break;
            case "teleport":
                CheckTeleport(definition);
                break;
            case "picture":
            {
                bool hasPic = definition.Json.TryGetProperty("picture", out _);
                bool clearPic = definition.Json.TryGetProperty("clear", out JsonElement clearEl) && clearEl.ValueKind == JsonValueKind.True;
                if (!hasPic && !clearPic)
                {
                    Error(definition, "event.picture", "$", "A picture event needs either \"picture\" (asset ID) or \"clear\": true.");
                }
                else if (hasPic && clearPic)
                {
                    Error(definition, "event.picture", "$.clear", "A picture event cannot specify both \"picture\" and \"clear\": true.");
                }

                break;
            }
        }
    }

    private void CheckTempleEvent(Definition definition)
    {
        JsonElement services = definition.Json.GetProperty("services");
        for (int index = 0; index < services.GetArrayLength(); index++)
        {
            JsonElement operations = services[index].GetProperty("operations");
            string opsPath = $"$.services[{index}].operations";
            CheckNonCombatOperations(definition, "event.temple", opsPath, operations, "temple services");
            WalkOperations(definition, operations, opsPath);
        }
    }

    /// <summary>
    /// The operation checks every non-combat operation list shares, for the scenes
    /// domain's effect event; <see cref="RustyTales.Core.Domains.ScenesDomain"/>
    /// checks the effect's own member and operation count.
    /// </summary>
    private void CheckSceneEffect(Definition definition)
    {
        JsonElement operations = definition.Json.GetProperty("operations");
        CheckNonCombatOperations(definition, "event.effect", "$.operations", operations, "campaign effects");
        WalkOperations(definition, operations, "$.operations");
    }

    private void CheckSlot(Definition slot)
    {
        _rules.Slots.Add(slot);
        if (slot.Id is EquipmentSlots.PackWord or EquipmentSlots.WornWord)
        {
            Error(slot, "slot.id", "$.id", $"'{slot.Id}' names a pack or the whole of a character's equipment in move commands; give the slot another ID.");
        }

        if (slot.Json.GetProperty("kinds").GetArrayLength() == 0)
        {
            Error(slot, "slot.kinds", "$.kinds", "A slot takes at least one item kind, for example [\"armour\"].");
        }

        if (slot.Json.TryGetProperty("count", out JsonElement count) && count.GetInt32() < 1)
        {
            Error(slot, "slot.count", "$.count", $"A slot holds at least 1 item; count is {count.GetInt32()}. Leave it out for 1.");
        }
    }

    /// <summary>Works out the state keys an item's copies carry and their start values, checking each declared value's type.</summary>
    private bool HasMatchingSpendChargeInteraction(Definition item)
    {
        HashSet<string> itemTags = Domains.Systemic.SystemicDefinitions.ReadTags(item.Json);
        foreach (Definition interaction in _rules.OfType(Domains.Systemic.SystemicDefinitions.Interaction))
        {
            if (!interaction.Json.TryGetProperty("operations", out JsonElement ops) || ops.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            bool hasSpendCharge = false;
            foreach (JsonElement opEl in ops.EnumerateArray())
            {
                if (opEl.ValueKind == JsonValueKind.Object
                    && opEl.TryGetProperty("op", out JsonElement opName)
                    && opName.ValueKind == JsonValueKind.String
                    && opName.GetString() == "spend_charge")
                {
                    hasSpendCharge = true;
                    break;
                }
            }

            if (!hasSpendCharge)
            {
                continue;
            }

            if (interaction.Json.TryGetProperty("subject", out JsonElement subj) && subj.ValueKind == JsonValueKind.Object
                && MatcherCanMatchItem(subj, item, itemTags))
            {
                return true;
            }

            if (interaction.Json.TryGetProperty("target", out JsonElement targ) && targ.ValueKind == JsonValueKind.Object
                && MatcherCanMatchItem(targ, item, itemTags))
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatcherCanMatchItem(JsonElement matcher, Definition item, HashSet<string> itemTags)
    {
        if (matcher.TryGetProperty("kind", out JsonElement kEl) && kEl.ValueKind == JsonValueKind.String
            && !string.Equals(kEl.GetString(), "item", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (matcher.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String)
        {
            string expected = idEl.GetString()!;
            if (!string.Equals(expected, item.Id, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(expected, item.QualifiedId, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        foreach (string tag in Domains.Systemic.SystemicDefinitions.ReadTags(matcher))
        {
            if (!itemTags.Contains(tag))
            {
                return false;
            }
        }

        return true;
    }

    private void CheckItemStateStart(Definition item)
    {
        Dictionary<string, Value> start = Characters.ItemStates.BuiltInStartOf(item);
        if (item.Json.TryGetProperty("state", out JsonElement declared))
        {
            foreach (JsonProperty entry in declared.EnumerateObject())
            {
                string path = $"$.state.{entry.Name}";
                if (!_rules.References.TryGetValue((item, path), out Definition? state))
                {
                    continue;
                }

                CheckValueType(item, path, state);
                if (ConstantValue(item, path) is Value value)
                {
                    start[state.Id] = value;
                }
            }
        }

        item.ItemStateStart = start;
    }

    /// <summary>The value of a constant expression (no reads, no dice), or null after reporting why it isn't one.</summary>
    private Value? ConstantValue(Definition owner, string path)
    {
        if (!_rules.TryExpression(owner, path, out CompiledExpression? expression))
        {
            return null;
        }

        if (ContainsDice(expression!.Root))
        {
            Error(owner, "expression.dice", path, $"'{expression.Text}' rolls dice; give a fixed value, such as \"0\" or \"true\".");
            return null;
        }

        try
        {
            return new Evaluator(_rules, null).Evaluate(expression, null, null);
        }
        catch (ExpressionException exception)
        {
            Error(owner, "expression.value", path, $"'{expression.Text}': {exception.Message}");
            return null;
        }
    }

    private static bool ReferencesItemDisplayName(Expr expr) => expr switch
    {
        PathExpr path => path.Root == "item" && path.Name == "display_name" && path.Key is null,
        UnaryExpr unary => ReferencesItemDisplayName(unary.Operand),
        BinaryExpr binary => ReferencesItemDisplayName(binary.Left) || ReferencesItemDisplayName(binary.Right),
        ConditionalExpr cond => ReferencesItemDisplayName(cond.Condition) || ReferencesItemDisplayName(cond.Then) || ReferencesItemDisplayName(cond.Else),
        CallExpr call => call.Arguments.Any(ReferencesItemDisplayName),
        _ => false,
    };

    private void CheckItem(Definition definition)
    {
        CheckItemStateStart(definition);
        if (_rules.TryExpression(definition, "$.display_name", out CompiledExpression? displayNameExpr)
            && ReferencesItemDisplayName(displayNameExpr!.Root))
        {
            Error(definition, "item.display-name", "$.display_name", "item.display_name cannot reference item.display_name; read item.name instead.");
        }

        if (definition.Json.TryGetProperty("each_step", out JsonElement eachStep))
        {
            WalkOperations(definition, eachStep, "$.each_step");
        }

        if (definition.Json.TryGetProperty("each_turn", out JsonElement eachTurn))
        {
            WalkOperations(definition, eachTurn, "$.each_turn");
        }
        bool hasUse = definition.Json.TryGetProperty("use", out JsonElement use);
        bool hasCombatUse = definition.Json.TryGetProperty("combat_use", out JsonElement combatUse);
        bool hasDeviceSpell = definition.Json.TryGetProperty("device_spell", out _);
        bool isRechargeable = Characters.ItemProperties.IsRechargeable(definition);

        if (!hasUse && !hasCombatUse && !hasDeviceSpell)
        {
            if (definition.Json.TryGetProperty("charges", out _) && !isRechargeable && !HasMatchingSpendChargeInteraction(definition))
            {
                Error(definition, "item.charges", "$.charges", "charges only applies to items with \"use\", \"combat_use\", \"device_spell\", \"rechargeable\", or a matching \"spend_charge\" interaction.");
            }

            if (definition.Json.TryGetProperty("decay_chance", out _))
            {
                Error(definition, "item.decay-chance", "$.decay_chance", "decay_chance only applies to items with \"use\", \"combat_use\", or \"device_spell\".");
            }

            if (definition.Json.TryGetProperty("decay_to", out _))
            {
                Error(definition, "item.decay-to", "$.decay_to", "decay_to only applies to items with \"use\", \"combat_use\", or \"device_spell\".");
            }
        }

        if (definition.Json.TryGetProperty("max_charges", out JsonElement maxChargesEl) && maxChargesEl.ValueKind == JsonValueKind.Number && maxChargesEl.GetInt32() < 1)
        {
            Error(definition, "item.max-charges", "$.max_charges", "max_charges must be at least 1.");
        }

        if (definition.Json.TryGetProperty("max_stack", out JsonElement maxStackEl) && maxStackEl.ValueKind == JsonValueKind.Number && maxStackEl.GetInt32() < 1)
        {
            Error(definition, "item.max-stack", "$.max_stack", "max_stack must be at least 1.");
        }

        if (definition.Json.TryGetProperty("initial_count", out JsonElement initCountEl) && initCountEl.ValueKind == JsonValueKind.Number)
        {
            int initCount = initCountEl.GetInt32();
            if (initCount < 1)
            {
                Error(definition, "item.initial-count", "$.initial_count", "initial_count must be at least 1.");
            }
            else if (Characters.ItemProperties.MaxStack(definition) is int maxStack && initCount > maxStack)
            {
                Error(definition, "item.initial-count", "$.initial_count", $"initial_count ({initCount}) cannot exceed max_stack ({maxStack}).");
            }
        }

        if (hasCombatUse)
        {
            if (_rules.References.TryGetValue((definition, "$.combat_use.spell"), out Definition? spell)
                && !spell.Json.TryGetProperty("effect", out _))
            {
                Error(definition, "item.combat-use", "$.combat_use.spell",
                    $"Spell '{spell.QualifiedId}' has no combat \"effect\"; combat_use.spell must reference a spell with an effect.");
            }

            if (combatUse.TryGetProperty("action", out JsonElement combatAction)
                && combatAction.TryGetProperty("from_item", out _))
            {
                Error(definition, "item.combat-use", "$.combat_use.action.from_item",
                    "combat_use.action runs on this item directly and cannot use \"from_item\"; provide the action's parameters here.");
            }
        }

        if (definition.Json.TryGetProperty("each_step", out JsonElement stepOps))
        {
            CheckNonCombatOperations(definition, "item.each-step", "$.each_step", stepOps, "item step ticks");
        }

        if (definition.Json.TryGetProperty("each_turn", out JsonElement turnOps))
        {
            CheckNonCombatOperations(definition, "item.each-turn", "$.each_turn", turnOps, "item turn ticks");
        }

        if (!hasUse)
        {
            return;
        }

        string target = use.TryGetProperty("target", out JsonElement targetEl) ? targetEl.GetString()! : "ally";
        bool hasOperations = use.TryGetProperty("operations", out JsonElement operations) && operations.GetArrayLength() > 0;
        bool locate = use.TryGetProperty("locate", out JsonElement locateValue) && locateValue.GetBoolean();
        bool locateStranded = use.TryGetProperty("locate_stranded", out JsonElement locateStrandedValue) && locateStrandedValue.GetBoolean();
        bool returnToStart = use.TryGetProperty("return_to_start", out JsonElement returnValue) && returnValue.GetBoolean();
        bool hasText = use.TryGetProperty("text", out JsonElement textValue) && !string.IsNullOrWhiteSpace(textValue.GetString());
        bool hasDurationDays = use.TryGetProperty("duration_days", out _);
        bool hasDurationSteps = use.TryGetProperty("duration_steps", out _);

        if (use.TryGetProperty("operations", out operations) && operations.GetArrayLength() == 0)
        {
            Error(definition, "item.use", "$.use.operations", "use.operations must contain at least one operation, or omit operations for utility consumables.");
        }

        if (!hasOperations && !locate && !locateStranded && !returnToStart && !hasText)
        {
            Error(definition, "item.use", "$.use", "A consumable use needs at least one effect: operations, locate, locate_stranded, return_to_start, or text.");
            return;
        }

        if (target == "none" && hasOperations)
        {
            Error(definition, "item.use", "$.use.target", "Consumable operations need a target of \"self\", \"ally\" or \"party\", not \"none\".");
        }

        bool hasCondition = hasOperations && CheckNonCombatOperations(definition, "item.use", "$.use.operations", operations, "consumable uses");
        if (hasOperations)
        {
            WalkOperations(definition, operations, "$.use.operations");
        }

        if (hasDurationDays && !hasCondition)
        {
            Error(definition, "item.use", "$.use.duration_days", "duration_days applies to an apply_condition operation; omit it for an immediate track change.");
        }

        if (hasDurationSteps && !hasCondition)
        {
            Error(definition, "item.use", "$.use.duration_steps", "duration_steps applies to an apply_condition operation; omit it for an immediate track change.");
        }
    }

    private void CheckCampaignHudAndActions(Definition campaign)
    {
        if (campaign.Json.TryGetProperty("hud", out JsonElement hud))
        {
            HashSet<string> ids = new(StringComparer.OrdinalIgnoreCase);
            for (int index = 0; index < hud.GetArrayLength(); index++)
            {
                JsonElement entry = hud[index];
                string path = $"$.hud[{index}]";
                if (string.IsNullOrWhiteSpace(entry.GetProperty("label").GetString()))
                {
                    Error(campaign, "campaign.hud", $"{path}.label", "A HUD readout needs a non-empty label.");
                }

                if (entry.TryGetProperty("id", out JsonElement idEl))
                {
                    string id = idEl.GetString()!;
                    if (string.IsNullOrWhiteSpace(id))
                    {
                        Error(campaign, "campaign.hud", $"{path}.id", "A HUD readout id cannot be blank.");
                    }
                    else if (!ids.Add(id))
                    {
                        Error(campaign, "campaign.hud", $"{path}.id", $"Duplicate campaign HUD id '{id}'.");
                    }
                }
            }
        }

        if (campaign.Json.TryGetProperty("actions", out JsonElement actions))
        {
            HashSet<string> ids = new(StringComparer.OrdinalIgnoreCase);
            for (int index = 0; index < actions.GetArrayLength(); index++)
            {
                JsonElement entry = actions[index];
                string path = $"$.actions[{index}]";
                string id = entry.GetProperty("id").GetString()!;
                if (string.IsNullOrWhiteSpace(id) || id.Any(char.IsWhiteSpace))
                {
                    Error(campaign, "campaign.actions", $"{path}.id", "A campaign action id must be a non-empty single token with no whitespace.");
                }
                else if (!ids.Add(id))
                {
                    Error(campaign, "campaign.actions", $"{path}.id", $"Duplicate campaign action id '{id}'.");
                }

                if (string.IsNullOrWhiteSpace(entry.GetProperty("label").GetString()))
                {
                    Error(campaign, "campaign.actions", $"{path}.label", "A campaign action needs a non-empty label.");
                }
            }
        }

        if (campaign.Json.TryGetProperty("codex", out JsonElement codex))
        {
            HashSet<string> ids = new(StringComparer.OrdinalIgnoreCase);
            for (int index = 0; index < codex.GetArrayLength(); index++)
            {
                JsonElement entry = codex[index];
                string path = $"$.codex[{index}]";
                if (entry.TryGetProperty("id", out JsonElement idEl))
                {
                    string id = idEl.GetString()!;
                    if (string.IsNullOrWhiteSpace(id))
                    {
                        Error(campaign, "campaign.codex", $"{path}.id", "A codex entry id cannot be blank.");
                    }
                    else if (!ids.Add(id))
                    {
                        Error(campaign, "campaign.codex", $"{path}.id", $"Duplicate campaign codex id '{id}'.");
                    }
                }

                if (string.IsNullOrWhiteSpace(entry.GetProperty("category").GetString()))
                {
                    Error(campaign, "campaign.codex", $"{path}.category", "A codex entry needs a non-empty category.");
                }

                if (string.IsNullOrWhiteSpace(entry.GetProperty("title").GetString()))
                {
                    Error(campaign, "campaign.codex", $"{path}.title", "A codex entry needs a non-empty title.");
                }

                if (string.IsNullOrWhiteSpace(entry.GetProperty("text").GetString()))
                {
                    Error(campaign, "campaign.codex", $"{path}.text", "A codex entry needs non-empty text.");
                }

                if (entry.TryGetProperty("steps", out JsonElement steps))
                {
                    for (int stepIndex = 0; stepIndex < steps.GetArrayLength(); stepIndex++)
                    {
                        JsonElement step = steps[stepIndex];
                        if (string.IsNullOrWhiteSpace(step.GetProperty("text").GetString()))
                        {
                            Error(campaign, "campaign.codex", $"{path}.steps[{stepIndex}].text", "A codex step needs non-empty text.");
                        }
                    }
                }
            }
        }
    }

    private void CheckConditionStepOps(Definition definition)
    {
        if (definition.Json.TryGetProperty("each_step", out JsonElement stepOps))
        {
            CheckNonCombatOperations(definition, "condition.each-step", "$.each_step", stepOps, "condition step ticks");
        }

        if (definition.Json.TryGetProperty("each_action_turn", out JsonElement actionTurnOps))
        {
            CheckNonCombatOperations(definition, "condition.each-action-turn", "$.each_action_turn", actionTurnOps, "condition action-turn ticks");
        }

        CheckOutsideCombat(definition);
    }

    /// <summary>A condition that acts on its holder's turns in a fight must say what becomes of it where no one takes turns.</summary>
    private void CheckOutsideCombat(Definition condition)
    {
        string[] turnEffects = [.. new[] { "each_turn", "end_of_turn" }.Where(field => condition.Json.TryGetProperty(field, out _))];
        string? outside = ActiveCondition.OutsideCombat(condition);
        if (outside is null)
        {
            if (turnEffects.Length > 0 && !condition.Json.TryGetProperty("each_step", out _) && !condition.Json.TryGetProperty("each_action_turn", out _))
            {
                Error(condition, "condition.outside-combat", "$.outside_combat", $"{turnEffects[0]} only runs on turns in a fight. Say what happens outside one: \"end\" removes the condition when the fight ends, \"continue\" runs its turn effects on the game clock, once per round_seconds, until it ends.");
            }

            return;
        }

        if (outside != "continue")
        {
            return;
        }

        if (turnEffects.Length == 0)
        {
            Error(condition, "condition.outside-combat", "$.outside_combat", "There are no turn effects to continue: it needs each_turn or end_of_turn. A condition without them already lasts outside fights.");
        }

        if (DefeatedRule.DefaultCombat(_rules) is null)
        {
            Error(condition, "condition.outside-combat", "$.outside_combat", "\"continue\" runs once per round_seconds of the combat definition, and this module set has none.");
        }

        foreach (string field in turnEffects)
        {
            CheckNonCombatOperations(condition, "condition.outside-combat", $"$.{field}", condition.Json.GetProperty(field), "the turn effects of a condition that continues outside combat");
        }
    }

    private void CheckAreaExits(Definition area)
    {
        foreach (string linkName in (string[])["parent", "level_up", "level_down"])
        {
            if (area.Json.TryGetProperty(linkName, out JsonElement link)
                && link.TryGetProperty("entry", out JsonElement linkEntry))
            {
                CheckEntry(area, $"$.{linkName}.area", linkEntry.GetString()!, $"$.{linkName}.entry");
            }
        }

        if (!area.Json.TryGetProperty("exits", out JsonElement exits))
        {
            return;
        }

        foreach (JsonProperty side in exits.EnumerateObject())
        {
            if (side.Value.TryGetProperty("entry", out JsonElement entryEl))
            {
                CheckEntry(area, $"$.exits.{side.Name}.area", entryEl.GetString()!, $"$.exits.{side.Name}.entry");
            }
        }
    }

    private void CheckAreaObjects(Definition area)
    {
        if (!area.Json.TryGetProperty("objects", out JsonElement objects))
        {
            return;
        }

        AreaMap? map = TryAreaMap(area);
        HashSet<string> doorIds = area.Json.TryGetProperty("doors", out JsonElement doors)
            ? doors.EnumerateArray().Select(d => d.GetProperty("id").GetString()!).ToHashSet(StringComparer.Ordinal)
            : [];
        HashSet<string> objectIds = new(StringComparer.OrdinalIgnoreCase);

        int index = 0;
        foreach (JsonElement obj in objects.EnumerateArray())
        {
            string path = $"$.objects[{index}]";
            string id = obj.GetProperty("id").GetString()!.Trim();
            if (id.Length == 0)
            {
                Error(area, "area.object", $"{path}.id", "An area object id must not be blank.");
            }
            else if (!objectIds.Add(id))
            {
                Error(area, "area.object", $"{path}.id", $"Duplicate object id '{id}' in area '{area.Id}'.");
            }

            JsonElement at = obj.GetProperty("at");
            int x = at[0].GetInt32();
            int y = at[1].GetInt32();
            if (map is not null && !map.Contains(x, y))
            {
                Error(area, "area.object", $"{path}.at", $"Object '{id}' at [{x}, {y}] is outside area '{area.Id}' ({map.Width}×{map.Height}).");
            }

            if (obj.TryGetProperty("verbs", out JsonElement verbs))
            {
                int verbIndex = 0;
                foreach (JsonElement rule in verbs.EnumerateArray())
                {
                    string rulePath = $"{path}.verbs[{verbIndex}]";
                    string verb = rule.GetProperty("verb").GetString()!.Trim();
                    if (verb.Length == 0)
                    {
                        Error(area, "area.object", $"{rulePath}.verb", "An object verb rule must declare a non-empty verb.");
                    }

                    if (rule.TryGetProperty("consume_item", out JsonElement consumeEl)
                        && consumeEl.GetBoolean()
                        && !rule.TryGetProperty("requires_item", out _))
                    {
                        Error(area, "area.object", $"{rulePath}.consume_item", "consume_item requires requires_item on the same verb rule.");
                    }

                    bool hasCheck = rule.TryGetProperty("check", out _);
                    if (!hasCheck && rule.TryGetProperty("on_success", out _))
                    {
                        Error(area, "area.object", $"{rulePath}.on_success", "on_success requires check on the same verb rule.");
                    }

                    if (!hasCheck && rule.TryGetProperty("on_failure", out _))
                    {
                        Error(area, "area.object", $"{rulePath}.on_failure", "on_failure requires check on the same verb rule.");
                    }

                    CheckAreaObjectOutcome(area, map, doorIds, rule, rulePath);
                    if (rule.TryGetProperty("on_success", out JsonElement onSuccess))
                    {
                        CheckAreaObjectOutcome(area, map, doorIds, onSuccess, $"{rulePath}.on_success");
                    }

                    if (rule.TryGetProperty("on_failure", out JsonElement onFailure))
                    {
                        CheckAreaObjectOutcome(area, map, doorIds, onFailure, $"{rulePath}.on_failure");
                    }

                    verbIndex++;
                }
            }

            index++;
        }
    }

    private void CheckTriggerSetTypes(Definition owner, JsonElement setMap, string path)
    {
        foreach (JsonProperty prop in setMap.EnumerateObject())
        {
            string valuePath = $"{path}.{prop.Name}";
            if (_rules.References.TryGetValue((owner, valuePath), out Definition? variable))
            {
                CheckValueType(owner, valuePath, variable);
            }
        }
    }

    private void CheckAreaObjectOutcome(Definition area, AreaMap? map, HashSet<string> doorIds, JsonElement container, string path)
    {
        if (container.TryGetProperty("open", out JsonElement doorEl))
        {
            string doorId = doorEl.GetString()!;
            if (!doorIds.Contains(doorId))
            {
                Error(area, "area.object", $"{path}.open", $"Door '{doorId}' is not declared in area '{area.Id}'.");
            }
        }

        if (container.TryGetProperty("set", out JsonElement setMap))
        {
            CheckTriggerSetTypes(area, setMap, $"{path}.set");
        }

        if (container.TryGetProperty("open_cells", out JsonElement openCells) && map is not null)
        {
            int cellIdx = 0;
            foreach (JsonElement cell in openCells.EnumerateArray())
            {
                int cx = cell[0].GetInt32();
                int cy = cell[1].GetInt32();
                if (!map.Contains(cx, cy))
                {
                    Error(area, "area.object", $"{path}.open_cells[{cellIdx}]", $"Cell [{cx}, {cy}] is outside area '{area.Id}' ({map.Width}×{map.Height}).");
                }

                cellIdx++;
            }
        }

        if (container.TryGetProperty("close_cells", out JsonElement closeCells) && map is not null)
        {
            int cellIdx = 0;
            foreach (JsonElement cell in closeCells.EnumerateArray())
            {
                int cx = cell[0].GetInt32();
                int cy = cell[1].GetInt32();
                if (!map.Contains(cx, cy))
                {
                    Error(area, "area.object", $"{path}.close_cells[{cellIdx}]", $"Cell [{cx}, {cy}] is outside area '{area.Id}' ({map.Width}×{map.Height}).");
                }

                cellIdx++;
            }
        }

        if (container.TryGetProperty("set_walls", out JsonElement setWalls))
        {
            Domains.FeaturesDomain.ValidateEdgeRewriteList(setWalls, $"{path}.set_walls", area, map, (p, m) => Error(area, "area.object", p, m));
        }

        if (container.TryGetProperty("give_count", out JsonElement countEl) && countEl.GetInt32() < 1)
        {
            Error(area, "area.object", $"{path}.give_count", "give_count must be at least 1.");
        }
    }

    private AreaMap? TryAreaMap(Definition area)
    {
        if (area.Json.TryGetProperty("map", out JsonElement mapEl))
        {
            return AreaMap.Parse(mapEl.EnumerateArray().Select(row => row.GetString()!).ToList(), []);
        }

        if (_rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? tilemap))
        {
            bool wrap = area.Json.TryGetProperty("wrap", out JsonElement wrapEl) && wrapEl.GetBoolean();
            return tilemap.SynthesizeAreaMap(wrap, allowConditional: true);
        }

        if (area.Json.TryGetProperty("continuous", out JsonElement continuous))
        {
            bool wrap = area.Json.TryGetProperty("wrap", out JsonElement wrapEl) && wrapEl.GetBoolean();
            (int cw, int ch) = Domains.ContinuousAreaConfig.GridExtentOf(continuous);
            return AreaMap.FromPassabilityLive(cw, ch, (_, _) => true, (_, _) => false, wrap);
        }

        if (area.Json.TryGetProperty("place_mesh", out _))
        {
            bool wrap = area.Json.TryGetProperty("wrap", out JsonElement wrapEl) && wrapEl.GetBoolean();
            return AreaMap.FromPassabilityLive(32, 32, (_, _) => true, (_, _) => false, wrap);
        }

        return null;
    }

    private void CheckAreaWandering(Definition area)
    {
        if (!area.Json.TryGetProperty("wandering", out JsonElement wandering))
        {
            return;
        }

        bool areaHasCombat = wandering.TryGetProperty("combat", out _);
        CheckWanderingPolicyReferences(area, wandering, "$.wandering", inheritedCombat: false);
        if (wandering.TryGetProperty("zones", out JsonElement zones))
        {
            foreach (JsonProperty zone in zones.EnumerateObject())
            {
                CheckWanderingPolicyReferences(area, zone.Value, $"$.wandering.zones.{zone.Name}", inheritedCombat: areaHasCombat);
            }
        }
    }

    private void CheckWanderingPolicyReferences(Definition area, JsonElement policy, string path, bool inheritedCombat)
    {
        bool hasEvent = policy.TryGetProperty("event", out _);
        bool hasEncounters = policy.TryGetProperty("encounters", out _);
        if (hasEvent && hasEncounters)
        {
            Error(area, "area.wandering", path, "A wandering policy may use \"event\" or \"encounters\", not both.");
        }

        if (_rules.References.TryGetValue((area, $"{path}.event"), out Definition? evt)
            && evt.Json.GetProperty("kind").GetString() != "combat")
        {
            Error(area, "area.wandering", $"{path}.event", "A wandering event must have kind combat.");
        }

        if (hasEncounters && !RustyTales.Core.Domains.CombatDomain.IsIn(_rules.Domains))
        {
            Error(area, "area.wandering", $"{path}.encounters", "Wandering encounters start a turn fight, and this module set leaves out the combat domain. Use a wandering event instead.");
        }
        else if (hasEncounters && !RustyTales.Core.Domains.PartyDomain.IsIn(_rules.Domains))
        {
            Error(area, "area.wandering", $"{path}.encounters", "Wandering encounters put the party in a turn fight, and this module set leaves out the party domain. Use a wandering event instead.");
        }

        if (hasEncounters && !policy.TryGetProperty("combat", out _) && !inheritedCombat && _rules.OfType(DefinitionTypes.Combat).Count() != 1)
        {
            Error(area, "area.wandering", path, "Wandering encounters need \"combat\" when the module set does not define a single combat definition.");
        }
    }

    private bool CheckNonCombatOperations(Definition definition, string rule, string operationsPath, JsonElement operations, string context)
    {
        bool hasCondition = false;
        for (int index = 0; index < operations.GetArrayLength(); index++)
        {
            JsonElement operation = operations[index];
            string path = $"{operationsPath}[{index}]";
            string op = operation.GetProperty("op").GetString()!;
            if (OperationTypes.TurnFightNames.Contains(op))
            {
                Error(definition, rule, path, $"{op} only runs in a turn-based fight, and {context} run outside one.");
            }
            else if (op is ("damage" or "heal" or "set_track") && !operation.TryGetProperty("track", out _))
            {
                Error(definition, rule, $"{path}.track", $"A non-combat {op} operation needs an explicit track; there is no combat track here.");
            }
            else if (op == "apply_condition")
            {
                hasCondition = true;
                if (operation.TryGetProperty("rounds", out _) && DefeatedRule.DefaultCombat(_rules) is null)
                {
                    Error(definition, rule, $"{path}.rounds", "A round lasts the combat definition's round_seconds, and this module set has no combat definition; give the time in duration_ms.");
                }

                CheckDurableCondition(definition, rule, $"{path}.condition", context);
            }
            else if (op == "if")
            {
                if (operation.TryGetProperty("then", out JsonElement thenOps))
                {
                    hasCondition |= CheckNonCombatOperations(definition, rule, $"{path}.then", thenOps, context);
                }

                if (operation.TryGetProperty("else", out JsonElement elseOps))
                {
                    hasCondition |= CheckNonCombatOperations(definition, rule, $"{path}.else", elseOps, context);
                }
            }
            else if (op == "check" && operation.TryGetProperty("outcomes", out JsonElement outcomes))
            {
                foreach (JsonProperty outcome in outcomes.EnumerateObject())
                {
                    hasCondition |= CheckNonCombatOperations(definition, rule, $"{path}.outcomes.{outcome.Name}", outcome.Value, context);
                }
            }
        }

        return hasCondition;
    }

    /// <summary>A timed action's <c>combat_action</c> runs on the map, with no turns: refuses an action that needs what only a turn-based fight has.</summary>
    private void CheckOnMapCombatAction(Definition timedAction)
    {
        if (!_rules.References.TryGetValue((timedAction, "$.combat_action"), out Definition? action))
        {
            return;
        }

        void Refuse(string at, string why) =>
            Error(timedAction, "timed_action.combat_action", "$.combat_action", $"{action.QualifiedId} can't be struck on the map: its {at[2..]} {why}");

        foreach (string field in new[] { "portions", "swings", "check_target_bonus", "hit_location", "location_outcomes" })
        {
            if (action.Json.TryGetProperty(field, out _))
            {
                Refuse($"$.{field}", "is only worked out in a turn-based fight. Give the timed action a combat action without it.");
            }
        }

        void CheckOperations(JsonElement operations, string operationsPath)
        {
            for (int index = 0; index < operations.GetArrayLength(); index++)
            {
                JsonElement operation = operations[index];
                string path = $"{operationsPath}[{index}]";
                string op = operation.GetProperty("op").GetString()!;
                if (OperationTypes.TurnFightNames.Contains(op))
                {
                    Refuse(path, $"is a {op} operation, which only runs in a turn-based fight.");
                }
                else if (op == "apply_condition")
                {
                    if (_rules.References.TryGetValue((action, $"{path}.condition"), out Definition? condition)
                        && TurnFightCondition(condition, "the map's fights") is string why)
                    {
                        Refuse($"{path}.condition", $"is {condition.QualifiedId}. {why}");
                    }
                }

                foreach (string branch in new[] { "then", "else" })
                {
                    if (op == "if" && operation.TryGetProperty(branch, out JsonElement branchOps))
                    {
                        CheckOperations(branchOps, $"{path}.{branch}");
                    }
                }

                if (op == "check" && operation.TryGetProperty("outcomes", out JsonElement checkOutcomes))
                {
                    CheckOutcomes(checkOutcomes, $"{path}.outcomes");
                }
            }
        }

        void CheckOutcomes(JsonElement outcomes, string path)
        {
            foreach (JsonProperty outcome in outcomes.EnumerateObject())
            {
                CheckOperations(outcome.Value, $"{path}.{outcome.Name}");
            }
        }

        if (action.Json.TryGetProperty("outcomes", out JsonElement actionOutcomes))
        {
            CheckOutcomes(actionOutcomes, "$.outcomes");
        }

        if (action.Json.TryGetProperty("always", out JsonElement always))
        {
            CheckOperations(always, "$.always");
        }
    }

    private void CheckSpell(Definition definition)
    {
        if (definition.Json.TryGetProperty("skill", out JsonElement skillEl))
        {
            string skill = skillEl.GetString()!;
            if (!_rules.Stats.ContainsKey(skill))
            {
                Error(definition, "spell.skill", "$.skill", $"'{skill}' is not a stat in this module set.");
            }
        }

        if (!definition.Json.TryGetProperty("field", out JsonElement field))
        {
            return;
        }

        string target = field.GetProperty("target").GetString()!;
        bool hasOperations = field.TryGetProperty("operations", out JsonElement operations) && operations.GetArrayLength() > 0;
        bool locate = field.TryGetProperty("locate", out JsonElement locateValue) && locateValue.GetBoolean();
        bool locateStranded = field.TryGetProperty("locate_stranded", out JsonElement locateStrandedValue) && locateStrandedValue.GetBoolean();
        bool returnToStart = field.TryGetProperty("return_to_start", out JsonElement returnValue) && returnValue.GetBoolean();
        bool hasText = field.TryGetProperty("text", out JsonElement textValue) && !string.IsNullOrWhiteSpace(textValue.GetString());
        bool hasEvent = field.TryGetProperty("event", out _);
        bool hasDuration = field.TryGetProperty("duration_days", out _);
        bool hasDurationSteps = field.TryGetProperty("duration_steps", out _);

        if (field.TryGetProperty("operations", out operations) && operations.GetArrayLength() == 0)
        {
            Error(definition, "spell.field", "$.field.operations", "field.operations must contain at least one operation, or omit operations for utility spells.");
        }

        if (!hasOperations && !locate && !locateStranded && !returnToStart && !hasText && !hasEvent)
        {
            Error(definition, "spell.field", "$.field", "A field spell needs at least one effect: operations, event, locate, locate_stranded, return_to_start, or text.");
        }

        if (target is "none" or "direction" or "argument" && hasOperations && !AllOperationsAreWorldScoped(operations))
        {
            Error(definition, "spell.field", "$.field.target", $"Field spell operations that act on a creature need a target of \"self\", \"ally\" or \"party\", not \"{target}\".");
        }

        bool hasCondition = hasOperations && CheckNonCombatOperations(definition, "spell.field", "$.field.operations", operations, "field spells");
        if (hasOperations)
        {
            WalkOperations(definition, operations, "$.field.operations");
        }

        if (hasDuration && !hasCondition)
        {
            Error(definition, "spell.field", "$.field.duration_days", "duration_days applies to an apply_condition operation; omit it when the field spell applies no condition.");
        }

        if (hasDurationSteps && !hasCondition)
        {
            Error(definition, "spell.field", "$.field.duration_steps", "duration_steps applies to an apply_condition operation; omit it when the field spell applies no condition.");
        }
    }

    private static bool AllOperationsAreWorldScoped(JsonElement operations)
    {
        foreach (JsonElement operation in operations.EnumerateArray())
        {
            string? op = operation.TryGetProperty("op", out JsonElement opEl) ? opEl.GetString() : null;
            if (OperationTypes.WorldScoped.Any(world => world.Name == op))
            {
                continue;
            }

            if (op == "if")
            {
                if (!AllOperationsAreWorldScoped(operation.GetProperty("then")))
                {
                    return false;
                }

                if (operation.TryGetProperty("else", out JsonElement elseOps) && !AllOperationsAreWorldScoped(elseOps))
                {
                    return false;
                }

                continue;
            }

            return false;
        }

        return true;
    }

    private void CheckDurableCondition(Definition owner, string rule, string path, string context)
    {
        if (!_rules.References.TryGetValue((owner, path), out Definition? condition))
        {
            return;
        }

        if (TurnFightCondition(condition, context) is string why)
        {
            Error(owner, rule, path, why);
        }
    }

    /// <summary>Why <paramref name="condition"/> only works in a turn-based fight, or null when it lasts outside one.</summary>
    private static string? TurnFightCondition(Definition condition, string context)
    {
        if (condition.Json.TryGetProperty("instant", out JsonElement instant) && instant.GetBoolean())
        {
            return $"Instant conditions are combat operations; {context} need a condition that remains on the character.";
        }

        if (condition.Json.TryGetProperty("on_apply", out _))
        {
            return $"Conditions with on_apply need the combat operation executor; {context} need a durable condition without an apply hook.";
        }

        if (ActiveCondition.OutsideCombat(condition) == "end")
        {
            return $"It ends with the fight (\"outside_combat\": \"end\"); {context} need a condition that lasts outside one. Say \"continue\" if its turn effects should go on there.";
        }

        return null;
    }

    private void CheckTextViews(Definition definition)
    {
        if (!definition.Json.TryGetProperty("views", out JsonElement views))
        {
            return;
        }

        if (views.GetArrayLength() == 0)
        {
            Error(definition, "event.views", "$.views", "A text event's views must contain at least one authored mode.");
            return;
        }

        HashSet<string> modes = new(StringComparer.Ordinal);
        int index = 0;
        foreach (JsonElement view in views.EnumerateArray())
        {
            string mode = view.GetProperty("mode").GetString()!;
            if (string.IsNullOrWhiteSpace(mode))
            {
                Error(definition, "event.views", $"$.views[{index}].mode", "A view mode must be nonempty text.");
            }
            else if (!modes.Add(mode))
            {
                Error(definition, "event.views", $"$.views[{index}].mode", $"View mode '{mode}' is repeated; each authored view needs a distinct mode.");
            }

            index++;
        }
    }

    private void CheckPerception(Definition definition)
    {
        foreach (string field in new[] { "scope", "success_mode", "failure_mode" })
        {
            if (string.IsNullOrWhiteSpace(definition.Json.GetProperty(field).GetString()))
            {
                Error(definition, "event.perception", $"$.{field}", $"{field} must be nonempty text.");
            }
        }
    }

    private void CheckCampaignControls(Definition campaign)
    {
        if (!campaign.Json.TryGetProperty("controls", out JsonElement controlsEl) || controlsEl.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (controlsEl.TryGetProperty("hide", out JsonElement hideEl) && hideEl.ValueKind == JsonValueKind.Array)
        {
            int idx = 0;
            foreach (JsonElement item in hideEl.EnumerateArray())
            {
                string id = item.GetString()!.Trim();
                if (id != "*" && !ModuleControlsReader.StandardControlIds.Contains(id))
                {
                    Error(campaign, "campaign.controls", $"$.controls.hide[{idx}]", $"'{id}' is not a standard control ID. Known IDs: {string.Join(", ", ModuleControlsReader.StandardControlIds.Order(StringComparer.Ordinal))}.");
                }

                idx++;
            }
        }

        if (controlsEl.TryGetProperty("show", out JsonElement showEl) && showEl.ValueKind == JsonValueKind.Array)
        {
            int idx = 0;
            foreach (JsonElement item in showEl.EnumerateArray())
            {
                string id = item.GetString()!.Trim();
                if (!ModuleControlsReader.StandardControlIds.Contains(id))
                {
                    Error(campaign, "campaign.controls", $"$.controls.show[{idx}]", $"'{id}' is not a standard control ID. Known IDs: {string.Join(", ", ModuleControlsReader.StandardControlIds.Order(StringComparer.Ordinal))}.");
                }

                idx++;
            }
        }

        if (controlsEl.TryGetProperty("extra", out JsonElement extraEl) && extraEl.ValueKind == JsonValueKind.Array)
        {
            HashSet<string> seen = new(StringComparer.Ordinal);
            int idx = 0;
            foreach (JsonElement item in extraEl.EnumerateArray())
            {
                string path = $"$.controls.extra[{idx}]";
                string id = item.GetProperty("id").GetString()!.Trim();
                if (id.Length == 0)
                {
                    Error(campaign, "campaign.controls", $"{path}.id", "Extra control id must not be blank.");
                }
                else if (ModuleControlsReader.StandardControlIds.Contains(id))
                {
                    Error(campaign, "campaign.controls", $"{path}.id", $"'{id}' is a reserved standard control ID; choose a module-specific ID.");
                }
                else if (!seen.Add(id))
                {
                    Error(campaign, "campaign.controls", $"{path}.id", $"Duplicate extra control ID '{id}'.");
                }

                bool hasCommand = item.TryGetProperty("command", out JsonElement cmdEl) && cmdEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(cmdEl.GetString());
                bool hasHold = item.TryGetProperty("hold_input", out JsonElement holdEl) && holdEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(holdEl.GetString());
                if (!hasCommand && !hasHold)
                {
                    Error(campaign, "campaign.controls", path, $"Extra control '{id}' must specify \"command\" or \"hold_input\".");
                }

                idx++;
            }
        }
    }

    private void CheckCampaignTitleScreen(Definition campaign)
    {
        if (!campaign.Json.TryGetProperty("title_screen", out JsonElement ts) || ts.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (ts.TryGetProperty("hide", out JsonElement hideEl) && hideEl.ValueKind == JsonValueKind.Array)
        {
            int idx = 0;
            foreach (JsonElement item in hideEl.EnumerateArray())
            {
                string key = item.GetString()!.Trim();
                if (!CampaignTitleScreen.HideableItems.Contains(key))
                {
                    Error(campaign, "campaign.title_screen", $"$.title_screen.hide[{idx}]", $"'{key}' is not a hideable title screen menu item. Known items: {string.Join(", ", CampaignTitleScreen.HideableItems.Order(StringComparer.Ordinal))}.");
                }

                idx++;
            }
        }

        HashSet<string> declaredOptionIds = new(StringComparer.Ordinal);
        if (ts.TryGetProperty("new_game", out JsonElement ngEl)
            && ngEl.ValueKind == JsonValueKind.Object
            && ngEl.TryGetProperty("options", out JsonElement optEl)
            && optEl.ValueKind == JsonValueKind.Array)
        {
            int idx = 0;
            foreach (JsonElement entry in optEl.EnumerateArray())
            {
                string optPath = $"$.title_screen.new_game.options[{idx++}]";
                NewGameOption? parsed = CampaignTitleScreen.ParseOption(
                    entry,
                    optPath,
                    declaredOptionIds,
                    (p, msg) => Error(campaign, "campaign.title_screen", p, msg));
                if (parsed?.Variable is string varId)
                {
                    Definition? varDef = _rules.Find(DefinitionTypes.Variable, varId, out _)
                        ?? _rules.Find(DefinitionTypes.Variable, $"{campaign.Module}:{varId}", out _);
                    if (varDef is null)
                    {
                        Error(campaign, "campaign.title_screen", $"{optPath}.variable", $"Unknown campaign variable '{varId}'.");
                    }
                    else if (!CampaignTitleScreen.IsCampaignScope(varDef))
                    {
                        Error(campaign, "campaign.title_screen", $"{optPath}.variable", $"Variable '{varId}' must have scope \"campaign\" to be initialized by new_game options.");
                    }
                }
            }
        }

        if (ts.TryGetProperty("quick_starts", out JsonElement qsEl) && qsEl.ValueKind == JsonValueKind.Array)
        {
            HashSet<string> seenQs = new(StringComparer.Ordinal);
            int idx = 0;
            foreach (JsonElement entry in qsEl.EnumerateArray())
            {
                string qsPath = $"$.title_screen.quick_starts[{idx++}]";
                TitleQuickStart? parsed = CampaignTitleScreen.ParseQuickStart(
                    entry,
                    qsPath,
                    seenQs,
                    (p, msg) => Error(campaign, "campaign.title_screen", p, msg));
                if (parsed is not null)
                {
                    foreach (string optKey in parsed.Options.Keys)
                    {
                        if (!declaredOptionIds.Contains(optKey))
                        {
                            Error(campaign, "campaign.title_screen", $"{qsPath}.options.{optKey}", $"Unknown new_game option '{optKey}'. Declare it under title_screen.new_game.options first.");
                        }
                    }
                }
            }
        }
    }

}
