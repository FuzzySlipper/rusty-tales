using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Modules;

namespace RustyTales.Core.Rules;

public sealed partial class RuleSetBuilder
{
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
                CheckAreaTriggers(definition);
                CheckAreaObjects(definition);
                CheckAreaPits(definition);
            }
            else if (definition.Type == DefinitionTypes.Encounter)
            {
                CheckEncounterTriggers(definition);
            }
            else if (definition.Type == DefinitionTypes.Spell)
            {
                CheckSpell(definition);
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
                JsonElement party = definition.Json.GetProperty("party");
                int min = party.GetProperty("min").GetInt32();
                int max = party.GetProperty("max").GetInt32();
                if (min < 1 || max < min)
                {
                    Error(definition, "campaign.party", "$.party", $"Party size needs 1 <= min <= max, but min is {min} and max is {max}.");
                }

                CheckInventory(definition);

                HashSet<Definition> startingNpcs = [];
                if (definition.Json.TryGetProperty("starting_party", out JsonElement startingParty))
                {
                    int count = startingParty.GetArrayLength();
                    if (count < min || count > max)
                    {
                        Error(definition, "campaign.starting-party", "$.starting_party", $"starting_party has {count} member(s), outside the campaign's party size {min}..{max}.");
                    }

                    for (int index = 0; index < count; index++)
                    {
                        string path = $"$.starting_party[{index}]";
                        if (_rules.References.TryGetValue((definition, path), out Definition? npc) && !startingNpcs.Add(npc))
                        {
                            Error(definition, "campaign.starting-party", path, $"Duplicate starting_party NPC '{npc.QualifiedId}'. Each starting member must be distinct.");
                        }
                    }
                }

                if (definition.Json.TryGetProperty("starting_roster", out JsonElement startingRoster))
                {
                    HashSet<Definition> rosterNpcs = [];
                    for (int index = 0; index < startingRoster.GetArrayLength(); index++)
                    {
                        string path = $"$.starting_roster[{index}]";
                        if (_rules.References.TryGetValue((definition, path), out Definition? npc))
                        {
                            if (!rosterNpcs.Add(npc))
                            {
                                Error(definition, "campaign.starting-roster", path, $"Duplicate starting_roster NPC '{npc.QualifiedId}'. Each reserve member must be distinct.");
                            }
                            else if (startingNpcs.Contains(npc))
                            {
                                Error(definition, "campaign.starting-roster", path, $"NPC '{npc.QualifiedId}' is already in starting_party; list each NPC in either starting_party or starting_roster.");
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
            CheckAreaActors(area);
            CheckAreaLighting(area);
            CheckAreaSky(area);
            CheckAreaAtmosphere(area);
            CheckAreaAudio(area);
            CheckAreaPrefabs(area);
            CheckAreaExits(area);
        }

        foreach (Definition evt in _rules.OfType(DefinitionTypes.Event))
        {
            CheckEvent(evt);
        }

        CheckLootTables();
        CheckClockSteps();

        foreach (Definition campaign in _rules.OfType(DefinitionTypes.Campaign))
        {
            if (campaign.Json.TryGetProperty("rendering", out JsonElement rendering)
                && rendering.TryGetProperty("shadow_budget", out JsonElement budget)
                && budget.GetInt32() < 0)
            {
                Error(campaign, "campaign.rendering", "$.rendering.shadow_budget", "A shadow budget counts shadow layers and can't be negative; 0 means no limit.");
            }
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

    /// <summary>A grid beat (tick_ms) is a whole number of the campaign clock's steps, in the campaign and every area.</summary>
    private void CheckClockSteps()
    {
        if (_rules.OfType(DefinitionTypes.Campaign).ToList() is not [Definition campaign])
        {
            return;
        }

        int stepMs = CampaignRunner.StepMsOf(campaign);
        foreach (Definition owner in _rules.OfType(DefinitionTypes.Area).Prepend(campaign))
        {
            if (owner.Json.TryGetProperty("clock", out JsonElement clock)
                && clock.TryGetProperty("tick_ms", out JsonElement tickMs)
                && tickMs.GetInt32() is int tick and > 0
                && tick % stepMs != 0)
            {
                Error(owner, $"{owner.Type.Name}.clock", "$.clock.tick_ms", $"tick_ms {tick} isn't a whole number of the campaign's {stepMs} ms clock steps; make it a multiple of {stepMs}, or change the campaign's clock.step_ms.");
            }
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

        if (skin.Json.TryGetProperty("layout", out JsonElement layout))
        {
            Dictionary<string, double> values = layout.EnumerateObject().ToDictionary(part => part.Name, part => part.Value.GetDouble());
            foreach ((string part, string problem) in SkinLayout.Problems(values))
            {
                Error(skin, "skin.layout", $"$.layout.{part}", problem);
            }
        }

        foreach (string part in new[] { "frame", "button" })
        {
            string path = $"$.{part}.picture";
            if (!skin.Json.TryGetProperty(part, out JsonElement nine)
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

        foreach (string micro in new[] { "reticle", "cursor", "marker" })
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

            if (CheckTilemap(area, tilemapEl, "$.tilemap", expectedW, expectedH) is Campaigns.ResolvedTilemap resolved)
            {
                _rules.AreaTilemaps[area] = resolved;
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

                    if (area.Json.TryGetProperty("doors", out JsonElement doors))
                    {
                        bool wrap = area.Json.TryGetProperty("wrap", out JsonElement wrapEl) && wrapEl.ValueKind == JsonValueKind.True;
                        Campaigns.AreaMap synthesized = resolved.SynthesizeAreaMap(wrap, allowConditional: true);
                        int doorIdx = 0;
                        foreach (JsonElement door in doors.EnumerateArray())
                        {
                            int dx = door.GetProperty("at")[0].GetInt32();
                            int dy = door.GetProperty("at")[1].GetInt32();
                            Campaigns.Facing facing = Enum.Parse<Campaigns.Facing>(door.GetProperty("facing").GetString()!, ignoreCase: true);
                            Campaigns.AreaEdge edge = new Campaigns.AreaEdge(dx, dy, facing).Canonical;
                            if (!synthesized.ContainsEdge(edge.X, edge.Y, edge.Facing) || synthesized.EdgeOf(edge.X, edge.Y, edge.Facing) != Campaigns.Edge.Door)
                            {
                                Error(area, "area.door", $"$.doors[{doorIdx}].at",
                                    $"Door at [{dx}, {dy}] {Campaigns.Facings.Name(facing)} must border a tile with \"door\": true in the tilemap.");
                            }

                            doorIdx++;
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

    private Campaigns.ResolvedTilemap? CheckTilemap(Definition owner, JsonElement tilemapEl, string path, int? expectedWidth, int? expectedHeight)
    {
        if (!_rules.References.TryGetValue((owner, $"{path}.tileset"), out Definition? tilesetDef)
            || !_rules.Tilesets.TryGetValue(tilesetDef, out Campaigns.TilesetDefinition? tileset))
        {
            return null;
        }

        JsonElement layersEl = tilemapEl.GetProperty("layers");
        if (layersEl.GetArrayLength() == 0)
        {
            Error(owner, "tilemap.layers", $"{path}.layers", "A tilemap needs at least one layer.");
            return null;
        }

        List<IReadOnlyList<string>> layers = [];
        int height = -1;
        int width = -1;
        bool valid = true;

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

        return valid ? Campaigns.AutoTiler.Resolve(tileset, layers, zoom) : null;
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

        foreach (string field in Media.SheetFields.Append("regions").Append("sampling").Append("fallback").Where(field => asset.Json.TryGetProperty(field, out _)))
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

        foreach (string field in Media.SheetFields.Append("regions").Append("sampling").Where(field => asset.Json.TryGetProperty(field, out _)))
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

        foreach (string field in Media.SheetFields.Append("regions").Append("sampling").Append("fallback").Append("portrait_states").Append("wardrobe_portraits").Where(field => asset.Json.TryGetProperty(field, out _)))
        {
            Error(asset, "asset.font", $"$.{field}", $"\"{field}\" is not valid on a font asset.");
        }
    }

    private static bool Starts(byte[] bytes, string magic)
    {
        return bytes.Length >= magic.Length && System.Text.Encoding.ASCII.GetString(bytes, 0, magic.Length) == magic;
    }

    /// <summary>The asset's file is a PNG the renderer admits, and a wall set's frames lie inside it.</summary>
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

        if (PngImage.Read(bytes, out int width, out int height) is string problem)
        {
            Error(asset, "asset.image", "$.file", $"'{file}' {problem} Save it as an 8-bit RGBA PNG.");
            return;
        }

        _rules.ImageSizes[asset] = (width, height);
        if (asset.Json.TryGetProperty("fallback", out _))
        {
            Error(asset, "asset.video", "$.fallback", "\"fallback\" is only for video assets.");
        }

        bool sheet = Media.MediaOf(asset) == "sheet";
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
            CheckSheet(asset, width, height);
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
            Error(asset, "asset.sampling", path, $"linear sampling cannot safely filter a one-pixel cropped {kind} on its {axis} axis: the pinned Engine rejects a degenerate sprite-atlas UV rectangle (CSHARP_SPRITE_ATLAS_FRAME: DegenerateRect). Use \"nearest\" for this crop or make its {axis} dimension at least 2 pixels.");
        }
    }

    /// <summary>A figure draws or icons exactly one subject, and nothing has two figures.</summary>
    private void CheckFigure(Definition figure)
    {
        bool monster = figure.Json.TryGetProperty("monster", out _);
        bool characterClass = figure.Json.TryGetProperty("class", out _);
        bool item = figure.Json.TryGetProperty("item", out _);
        bool terrain = figure.Json.TryGetProperty("terrain", out _);
        bool spell = figure.Json.TryGetProperty("spell", out _);
        bool condition = figure.Json.TryGetProperty("condition", out _);
        bool action = figure.Json.TryGetProperty("action", out _);
        bool track = figure.Json.TryGetProperty("track", out _);
        bool currency = figure.Json.TryGetProperty("currency", out _);
        bool evt = figure.Json.TryGetProperty("event", out _);
        int subjects = (monster ? 1 : 0) + (characterClass ? 1 : 0) + (item ? 1 : 0) + (terrain ? 1 : 0)
            + (spell ? 1 : 0) + (condition ? 1 : 0) + (action ? 1 : 0) + (track ? 1 : 0) + (currency ? 1 : 0) + (evt ? 1 : 0);
        if (subjects != 1)
        {
            Error(figure, "figure.subject", "$", "A figure binds exactly one subject: give one of \"monster\", \"class\", \"item\", \"terrain\" (with \"combat\"), \"spell\", \"condition\", \"action\", \"track\", \"currency\" or \"event\".");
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

        if (figure.Json.TryGetProperty("attachment", out _) || figure.Json.TryGetProperty("attachments", out _) || figure.Json.TryGetProperty("fx", out _))
        {
            string badPath = figure.Json.TryGetProperty("attachment", out _) ? "$.attachment" : figure.Json.TryGetProperty("attachments", out _) ? "$.attachments" : "$.fx";
            Error(figure, "figure.attachment", badPath, "Only an item figure may set \"attachment\", \"attachments\" or \"fx\".");
        }

        if (!figure.Json.TryGetProperty("sprite", out _))
        {
            Error(figure, "figure.sprite", "$.sprite", "A monster, class or terrain figure needs the \"sprite\" that draws it.");
            return;
        }

        if (terrain)
        {
            CheckTerrainFigure(figure);
            return;
        }

        string path = monster ? "$.monster" : "$.class";
        if (!_rules.References.TryGetValue((figure, path), out Definition? subject) || !_rules.References.TryGetValue((figure, "$.sprite"), out Definition? sprite))
        {
            return;
        }

        Definition? earlier = _rules.OfType(DefinitionTypes.Figure)
            .TakeWhile(other => other != figure)
            .FirstOrDefault(other => _rules.References.TryGetValue((other, path), out Definition? drawn) && drawn == subject);
        if (earlier is not null)
        {
            Error(figure, "figure.duplicate", path, $"{subject.QualifiedId} already has a figure ({earlier.QualifiedId}); a module set has one figure for each monster or class.");
            return;
        }

        _rules.Figures[subject] = sprite;
        if (_rules.References.TryGetValue((figure, "$.icon"), out Definition? icon))
        {
            _rules.Icons[subject] = icon;
        }

        CheckFigurePortraits(figure, subject);

        if (!monster && (figure.Json.TryGetProperty("unknown_sprite", out _) || figure.Json.TryGetProperty("unknown_icon", out _)))
        {
            Error(figure, "figure.unknown", figure.Json.TryGetProperty("unknown_sprite", out _) ? "$.unknown_sprite" : "$.unknown_icon", "Only a monster figure may set \"unknown_sprite\" or \"unknown_icon\".");
        }
        else if (monster)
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
        foreach (string forbidden in new[] { "sprite", "wears", "attachment", "attachments", "fx", "unknown_sprite", "unknown_icon", "portrait", "portrait_states", "wardrobe_portraits", "combat" })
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

        if (figure.Json.TryGetProperty("unknown_sprite", out _) || figure.Json.TryGetProperty("unknown_icon", out _))
        {
            Error(figure, "figure.unknown", figure.Json.TryGetProperty("unknown_sprite", out _) ? "$.unknown_sprite" : "$.unknown_icon", "Only a monster figure may set \"unknown_sprite\" or \"unknown_icon\".");
        }

        bool icon = figure.Json.TryGetProperty("icon", out _);
        bool dresses = figure.Json.TryGetProperty("wears", out JsonElement wears) && wears.EnumerateObject().Any();
        bool hasSingleAtt = figure.Json.TryGetProperty("attachment", out _);
        bool hasMultiAtt = figure.Json.TryGetProperty("attachments", out JsonElement attMap) && attMap.EnumerateObject().Any();
        bool hasFx = figure.Json.TryGetProperty("fx", out _);
        if (hasSingleAtt && hasMultiAtt)
        {
            Error(figure, "figure.attachment", "$.attachments", "Give either \"attachment\" or \"attachments\", not both.");
        }

        if (hasFx && !hasSingleAtt && !hasMultiAtt)
        {
            Error(figure, "figure.attachment", "$.fx", "An item figure's \"fx\" enchantment overlay requires \"attachment\" or \"attachments\".");
        }

        if (!icon && !dresses && !hasSingleAtt && !hasMultiAtt)
        {
            Error(figure, "figure.item", "$.wears", "An item figure needs \"wears\", \"icon\", \"attachment\" or \"attachments\".");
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

        if (!asset.Json.TryGetProperty("puppet", out _) && !asset.Json.TryGetProperty("vdtm", out _))
        {
            Error(asset, "asset.wardrobe", "$.wardrobe", "A wardrobe's choices drive a puppet or vdtm figure, but this sheet has neither \"puppet\" nor \"vdtm\".");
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
    private void CheckSheet(Definition asset, int width, int height)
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

        foreach (JsonProperty animation in animations.EnumerateObject())
        {
            string at = $"$.animations.{animation.Name}";
            JsonElement played = animation.Value.GetProperty("frames");
            if (played.GetArrayLength() == 0)
            {
                Error(asset, "asset.sheet", $"{at}.frames", "An animation plays at least one frame.");
            }

            int index = 0;
            foreach (JsonElement frame in played.EnumerateArray())
            {
                if (frame.GetInt32() < 0 || frame.GetInt32() >= count)
                {
                    Error(asset, "asset.sheet", $"{at}.frames[{index}]", $"Frame {frame.GetInt32()} isn't in the sheet; frames are 0 to {count - 1}.");
                }

                index++;
            }

            if (animation.Value.GetProperty("fps").GetDouble() <= 0)
            {
                Error(asset, "asset.sheet", $"{at}.fps", "fps must be more than 0.");
            }
        }
    }

    private void CheckResting()
    {
        foreach (Definition resting in _rules.OfType(DefinitionTypes.Resting))
        {
            bool rounds = resting.Json.GetProperty("unit").GetString() == "rounds";
            bool combat = resting.Json.TryGetProperty("combat", out _);
            if (rounds && !combat)
            {
                Error(resting, "resting.duration", "$.combat", "A rounds policy needs a combat reference for the ruleset's round_seconds.");
            }
            else if (!rounds && combat)
            {
                Error(resting, "resting.duration", "$.combat", "combat only applies to a rounds policy; omit it for hours or days.");
            }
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
            case "check":
                CheckSceneCheck(definition);
                break;
            case "effect":
                CheckSceneEffect(definition);
                break;
            case "give" or "take":
                if (definition.Json.TryGetProperty("count", out JsonElement copies) && copies.GetInt32() <= 0)
                {
                    Error(definition, "event.items", "$.count", "An item count must be a positive whole number; omit count for one copy.");
                }

                break;
            case "treasure":
                bool hasCurrency = definition.Json.TryGetProperty("currency", out _);
                bool hasAmount = definition.Json.TryGetProperty("amount", out _);
                if (hasCurrency != hasAmount)
                {
                    Error(definition, "event.treasure", "$", "A treasure event needs both \"currency\" and \"amount\", or neither for item-only treasure.");
                }

                break;
            case "pay":
                CheckPayEvent(definition);
                break;
            case "rest":
                bool timed = definition.Json.TryGetProperty("resting", out _);
                if (timed && (!definition.Json.TryGetProperty("periods", out JsonElement count) || count.GetInt32() <= 0))
                {
                    Error(definition, "event.rest", "$.periods", "Timed rest requires a positive whole number of periods.");
                }
                else if (!timed && (definition.Json.TryGetProperty("periods", out _) || definition.Json.TryGetProperty("wandering", out _)))
                {
                    Error(definition, "event.rest", "$", "periods and wandering require a resting policy; omit them for immediate rest.");
                }

                if (_rules.References.TryGetValue((definition, "$.wandering.event"), out Definition? roaming) && roaming.Json.GetProperty("kind").GetString() != "combat")
                {
                    Error(definition, "event.rest", "$.wandering.event", "The wandering event must have kind combat, with an encounter and its outcome chains.");
                }

                if (definition.Json.TryGetProperty("ambush", out JsonElement ambush))
                {
                    decimal chance = ambush.GetProperty("chance").GetDecimal();
                    if (chance < 0 || chance > 1)
                    {
                        Error(definition, "event.rest", "$.ambush.chance", "Camp ambush chance must be between 0 and 1.");
                    }

                    if (!ambush.TryGetProperty("combat", out _) && _rules.OfType(DefinitionTypes.Combat).Count() != 1)
                    {
                        Error(definition, "event.rest", "$.ambush.combat", "Specify ambush.combat when the ruleset declares more than one combat definition.");
                    }
                }

                break;
            case "training" when !Characters.CharacterRules.RequiresTraining(_rules)
                && !(_rules.Advancement?.Json.TryGetProperty("reclass", out _) == true):
                Error(definition, "event.training", "$", "A training event needs advancement.training or advancement.reclass in its ruleset.");
                break;
            case "temple":
                CheckTempleEvent(definition);
                break;
            case "spell_reward" when definition.Json.TryGetProperty("member", out JsonElement member) && member.GetInt32() < 1:
                Error(definition, "event.spell-reward", "$.member", "A spell reward member number must be at least 1; omit it to reward every active party member.");
                break;
            case "shop":
                if (_rules.Economy is null)
                {
                    Error(definition, "event.shop", "$", "A shop needs an economy definition in its ruleset, for example { \"type\": \"economy\", \"id\": \"standard\", \"sell_fraction\": 0.5 }.");
                }

                if (definition.Json.TryGetProperty("buying", out JsonElement buying)
                    && buying.TryGetProperty("fraction", out JsonElement fractionValue)
                    && (!fractionValue.TryGetDecimal(out decimal fraction) || fraction is < 0 or > 1))
                {
                    Error(definition, "event.shop.buying-fraction", "$.buying.fraction", "A shop buying fraction must be from 0 to 1, for example 0.9 for ninety percent of the item's cost.");
                }

                if (definition.Json.TryGetProperty("buying", out buying)
                    && buying.TryGetProperty("max_value", out JsonElement maximum)
                    && (!maximum.TryGetDecimal(out decimal maxValue) || maxValue < 0))
                {
                    Error(definition, "event.shop.buying-max-value", "$.buying.max_value", "A shop maximum item value must be a nonnegative decimal number that fits the currency range.");
                }

                if (_rules.References.TryGetValue((definition, "$.buying.balance"), out Definition? balance)
                    && balance.Json.GetProperty("value_type").GetString() != "number")
                {
                    Error(definition, "event.shop.buying-balance", "$.buying.balance", "A shop buying balance must reference a numeric campaign or area variable.");
                }

                JsonElement items = definition.Json.GetProperty("items");
                Evaluator initialEvaluator = new(_rules, null);
                for (int index = 0; index < items.GetArrayLength(); index++)
                {
                    string stockPath = $"$.items[{index}].stock";
                    if (!_rules.References.TryGetValue((definition, stockPath), out Definition? stock))
                    {
                        continue;
                    }

                    if (stock.Json.GetProperty("value_type").GetString() != "number")
                    {
                        Error(definition, "event.shop.stock-type", stockPath, "A shop stock reference must name a numeric campaign or area variable.");
                        continue;
                    }

                    string initial = stock.Json.GetProperty("initial").GetString()!;
                    if (_rules.TryExpression(stock, "$.initial", out CompiledExpression? initialExpression)
                        && initialExpression!.Type == ExprType.Number)
                    {
                        try
                        {
                            decimal initialValue = initialEvaluator.Evaluate(initialExpression, new Scope(null, null)).Number;
                            if (initialValue < 0 || decimal.Truncate(initialValue) != initialValue)
                            {
                                Error(definition, "event.shop.stock-integral", stockPath, "A shop stock variable must start at a nonnegative whole number.");
                            }
                        }
                        catch (ExpressionException exception)
                        {
                            Error(definition, "event.shop.stock-integral", stockPath,
                                $"A shop stock variable must evaluate to a nonnegative whole number: {exception.Message}");
                        }
                    }
                    else if (double.TryParse(initial, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double oversized)
                        && (double.IsInfinity(oversized) || oversized > (double)decimal.MaxValue || oversized < (double)decimal.MinValue))
                    {
                        Error(definition, "event.shop.stock-integral", stockPath, "A shop stock variable must fit the decimal range and start at a nonnegative whole number.");
                    }
                }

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
            case "move_actor":
                CheckMoveActorEvent(definition);
                break;
            case "teleport":
                CheckTeleport(definition);
                break;
            case "combat":
                CheckCombatEvent(definition);
                break;
        }
    }

    private void CheckLootTables()
    {
        List<Definition> tables = _rules.OfType(DefinitionTypes.LootTable).ToList();
        foreach (Definition table in tables)
        {
            bool hasCurrency = table.Json.TryGetProperty("currency", out _);
            bool hasAmount = table.Json.TryGetProperty("amount", out _);
            if (hasCurrency != hasAmount)
            {
                Error(table, "loot-table.currency", "$", "A loot-table needs both \"currency\" and \"amount\", or neither.");
            }

            bool hasEntries = table.Json.TryGetProperty("entries", out JsonElement entries) && entries.GetArrayLength() > 0;
            if (table.Json.TryGetProperty("entries", out entries) && entries.GetArrayLength() == 0)
            {
                Error(table, "loot-table.entries", "$.entries", "entries must not be empty; omit entries for a currency-only loot table.");
            }

            if (!hasCurrency && !hasEntries)
            {
                Error(table, "loot-table.empty", "$", "A loot-table needs currency+amount, entries, or both.");
            }

            if (!hasEntries)
            {
                continue;
            }

            for (int index = 0; index < entries.GetArrayLength(); index++)
            {
                JsonElement entry = entries[index];
                string path = $"$.entries[{index}]";
                if (entry.TryGetProperty("weight", out JsonElement weight) && weight.GetInt32() < 1)
                {
                    Error(table, "loot-table.weight", $"{path}.weight", "A loot-table entry weight must be at least 1.");
                }

                bool hasItem = entry.TryGetProperty("item", out _);
                bool hasSubTable = entry.TryGetProperty("table", out _);
                bool hasNothing = entry.TryGetProperty("nothing", out JsonElement nothing) && nothing.GetBoolean();
                int kinds = (hasItem ? 1 : 0) + (hasSubTable ? 1 : 0) + (hasNothing ? 1 : 0);
                if (kinds != 1)
                {
                    Error(table, "loot-table.entry", path, "Each loot-table entry must specify exactly one of \"item\", \"table\", or \"nothing\": true.");
                }
            }
        }

        // Detect cycles across nested loot-table references.
        Dictionary<Definition, int> state = [];
        HashSet<Definition> reported = [];
        foreach (Definition table in tables)
        {
            Visit(table, []);
        }

        void Visit(Definition current, List<Definition> stack)
        {
            if (state.TryGetValue(current, out int mark))
            {
                if (mark == 1 && reported.Add(current))
                {
                    int start = stack.IndexOf(current);
                    string cycle = string.Join(" -> ", stack.Skip(Math.Max(0, start)).Append(current).Select(d => d.QualifiedId));
                    Error(current, "loot-table.cycle", "$.entries", $"Nested loot-table references form a cycle ({cycle}). Break the loop so rolling always terminates.");
                }

                return;
            }

            state[current] = 1;
            stack.Add(current);
            if (current.Json.TryGetProperty("entries", out JsonElement entries))
            {
                for (int index = 0; index < entries.GetArrayLength(); index++)
                {
                    if (_rules.References.TryGetValue((current, $"$.entries[{index}].table"), out Definition? subTable))
                    {
                        Visit(subTable, stack);
                    }
                }
            }

            stack.RemoveAt(stack.Count - 1);
            state[current] = 2;
        }
    }

    private void CheckSceneCheck(Definition definition)
    {
        JsonElement member = definition.Json.GetProperty("member");
        if (member.ValueKind == JsonValueKind.Number && member.GetInt32() < 1)
        {
            Error(definition, "event.check", "$.member", "A scene check member must be a positive 1-based party member number, \"choose\", or \"selected\".");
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

    private void CheckSceneEffect(Definition definition)
    {
        if (definition.Json.TryGetProperty("member", out JsonElement member) && member.ValueKind == JsonValueKind.Number && member.GetInt32() < 1)
        {
            Error(definition, "event.effect", "$.member", "An effect member must be a positive 1-based party member number or \"selected\" when given.");
        }

        JsonElement operations = definition.Json.GetProperty("operations");
        if (operations.GetArrayLength() == 0)
        {
            Error(definition, "event.effect", "$.operations", "An effect needs at least one operation; use a text or branch event for a no-op scene step.");
            return;
        }

        CheckNonCombatOperations(definition, "event.effect", "$.operations", operations, "campaign effects");
        WalkOperations(definition, operations, "$.operations");
    }

    private void CheckInventory(Definition campaign)
    {
        if (!campaign.Json.TryGetProperty("inventory", out _))
        {
            return;
        }

        PackRules packs = PackRules.Of(campaign);
        if (packs.Spaces < 1)
        {
            Error(campaign, "campaign.inventory", "$.inventory.spaces", $"A pack needs at least 1 space; spaces is {packs.Spaces}.");
        }

        if (packs.Columns < 1)
        {
            Error(campaign, "campaign.inventory", "$.inventory.columns", $"A grid row needs at least 1 space; columns is {packs.Columns}.");
        }
        else if (packs.Spaces % packs.Columns != 0)
        {
            int below = packs.Spaces / packs.Columns * packs.Columns;
            int above = below + packs.Columns;
            Error(campaign, "campaign.inventory", "$.inventory.spaces",
                $"spaces must fill whole rows of {packs.Columns} columns; {packs.Spaces} doesn't. Use {(below > 0 ? $"{below} or " : "")}{above}, or change columns.");
        }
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

    private void CheckItem(Definition definition)
    {
        CheckItemStateStart(definition);
        if (definition.Json.TryGetProperty("each_step", out JsonElement eachStep))
        {
            WalkOperations(definition, eachStep, "$.each_step");
        }
        bool hasUse = definition.Json.TryGetProperty("use", out JsonElement use);
        bool hasCombatUse = definition.Json.TryGetProperty("combat_use", out JsonElement combatUse);

        if (!hasUse && !hasCombatUse)
        {
            if (definition.Json.TryGetProperty("charges", out _))
            {
                Error(definition, "item.charges", "$.charges", "charges only applies to items with \"use\" or \"combat_use\".");
            }

            if (definition.Json.TryGetProperty("decay_chance", out _))
            {
                Error(definition, "item.decay-chance", "$.decay_chance", "decay_chance only applies to items with \"use\" or \"combat_use\".");
            }

            if (definition.Json.TryGetProperty("decay_to", out _))
            {
                Error(definition, "item.decay-to", "$.decay_to", "decay_to only applies to items with \"use\" or \"combat_use\".");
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

    private void CheckMoveActorEvent(Definition definition)
    {
        string actorId = definition.Json.GetProperty("actor").GetString()!;
        if (string.IsNullOrWhiteSpace(actorId))
        {
            Error(definition, "event.move-actor", "$.actor", "A move_actor event needs the ID of an actor declared on the target area.");
            return;
        }

        if (_rules.References.TryGetValue((definition, "$.area"), out Definition? area))
        {
            bool found = area.Json.TryGetProperty("actors", out JsonElement actors)
                && actors.EnumerateArray().Any(a => string.Equals(a.GetProperty("id").GetString(), actorId, StringComparison.Ordinal));
            if (!found)
            {
                Error(definition, "event.move-actor", "$.actor", $"Actor '{actorId}' is not declared in area '{area.QualifiedId}'.");
            }

            if (definition.Json.TryGetProperty("at", out JsonElement at))
            {
                int x = at[0].GetInt32();
                int y = at[1].GetInt32();
                if (TryAreaDimensions(area, out int width, out int height) && (x < 0 || y < 0 || x >= width || y >= height))
                {
                    Error(definition, "event.move-actor", "$.at", $"Destination [{x}, {y}] is outside area '{area.QualifiedId}' ({width}×{height}).");
                }
            }
        }
    }

    private bool TryAreaDimensions(Definition area, out int width, out int height)
    {
        if (area.Json.TryGetProperty("map", out JsonElement mapEl)
            && Campaigns.AreaMap.Parse(mapEl.EnumerateArray().Select(row => row.GetString()!).ToList(), []) is Campaigns.AreaMap map)
        {
            width = map.Width;
            height = map.Height;
            return true;
        }

        if (_rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? tilemap))
        {
            width = tilemap.Width;
            height = tilemap.Height;
            return true;
        }

        width = 0;
        height = 0;
        return false;
    }

    private void CheckConditionStepOps(Definition definition)
    {
        if (definition.Json.TryGetProperty("each_step", out JsonElement stepOps))
        {
            CheckNonCombatOperations(definition, "condition.each-step", "$.each_step", stepOps, "condition step ticks");
        }
    }

    private void CheckAreaActors(Definition area)
    {
        if (area.Json.TryGetProperty("map", out _)
            || !_rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? resolvedTilemap)
            || !area.Json.TryGetProperty("actors", out JsonElement actors))
        {
            return;
        }

        int index = 0;
        foreach (JsonElement actor in actors.EnumerateArray())
        {
            string path = $"$.actors[{index}]";
            string id = actor.GetProperty("id").GetString()!;
            CheckActorTilePassable(area, id, actor.GetProperty("at"), $"{path}.at", resolvedTilemap);
            CheckActorWaypointsPassable(area, id, actor, path, resolvedTilemap);

            if (actor.TryGetProperty("schedule", out JsonElement schedule))
            {
                int slotIdx = 0;
                foreach (JsonElement slot in schedule.EnumerateArray())
                {
                    string slotPath = $"{path}.schedule[{slotIdx}]";
                    if (slot.TryGetProperty("at", out JsonElement slotAt))
                    {
                        CheckActorTilePassable(area, id, slotAt, $"{slotPath}.at", resolvedTilemap);
                    }

                    CheckActorWaypointsPassable(area, id, slot, slotPath, resolvedTilemap);
                    slotIdx++;
                }
            }

            index++;
        }
    }

    private void CheckActorWaypointsPassable(Definition area, string actorId, JsonElement container, string path, ResolvedTilemap resolvedTilemap)
    {
        if (!container.TryGetProperty("waypoints", out JsonElement waypoints))
        {
            return;
        }

        int wpIdx = 0;
        foreach (JsonElement point in waypoints.EnumerateArray())
        {
            CheckActorTilePassable(area, actorId, point, $"{path}.waypoints[{wpIdx}]", resolvedTilemap);
            wpIdx++;
        }
    }

    private void CheckActorTilePassable(Definition area, string actorId, JsonElement at, string path, ResolvedTilemap resolvedTilemap)
    {
        int x = at[0].GetInt32();
        int y = at[1].GetInt32();
        if (!resolvedTilemap.IsPotentiallyPassable(x, y))
        {
            Error(area, "area.actor", path, $"Actor '{actorId}' at [{x}, {y}] lands on an impassable tile. Place actors on passable tiles.");
        }
    }

    private void CheckAreaLighting(Definition area)
    {
        if (!area.Json.TryGetProperty("lighting", out JsonElement lighting))
        {
            return;
        }

        if (lighting.TryGetProperty("tint", out JsonElement tints))
        {
            int index = 0;
            foreach (JsonElement tint in tints.EnumerateArray())
            {
                string color = tint.GetProperty("color").GetString()!;
                if (!IsColor(color))
                {
                    Error(area, "area.lighting", $"$.lighting.tint[{index}].color", $"'{color}' is not a colour; write #rgb, #rrggbb or #rrggbbaa.");
                }

                index++;
            }
        }

        if (lighting.TryGetProperty("sun", out JsonElement sun))
        {
            CheckLightColor(area, sun, "$.lighting.sun");
            bool timed = sun.TryGetProperty("time", out _);
            bool fixedDirection = sun.TryGetProperty("direction", out JsonElement direction);
            if (timed == fixedDirection)
            {
                Error(area, "area.lighting", "$.lighting.sun", "A sun needs either \"time\" (the hour of the day, which places it) or \"direction\" (a fixed [x, y, z]), not both or neither.");
            }
            else if (fixedDirection && direction.EnumerateArray().All(component => component.GetDouble() == 0))
            {
                Error(area, "area.lighting", "$.lighting.sun.direction", "A sun's direction can't be [0, 0, 0]; give the way its light travels, for example [0.4, -1, 0.3].");
            }
        }

        if (lighting.TryGetProperty("carried", out JsonElement carried))
        {
            CheckLightColor(area, carried, "$.lighting.carried");
            if (carried.TryGetProperty("range", out JsonElement range) && range.GetDouble() <= 0)
            {
                Error(area, "area.lighting", "$.lighting.carried.range", "A carried light's range is in cells and must be above 0.");
            }

            foreach (string name in new[] { "intensity", "decay" })
            {
                if (carried.TryGetProperty(name, out JsonElement value) && value.GetDouble() < 0)
                {
                    Error(area, "area.lighting", $"$.lighting.carried.{name}", $"A carried light's {name} can't be negative.");
                }
            }
        }
    }

    private void CheckLightColor(Definition area, JsonElement light, string path)
    {
        if (light.TryGetProperty("color", out JsonElement colorEl) && colorEl.GetString() is string color && (!IsColor(color) || color.Length == 9))
        {
            Error(area, "area.lighting", $"{path}.color", $"'{color}' is not a light colour; write #rgb or #rrggbb.");
        }
    }

    private void CheckAreaSky(Definition area)
    {
        if (!area.Json.TryGetProperty("sky", out JsonElement sky))
        {
            return;
        }

        if (sky.TryGetProperty("color", out JsonElement colorEl))
        {
            string color = colorEl.GetString()!;
            if (!IsColor(color))
            {
                Error(area, "area.sky", "$.sky.color", $"'{color}' is not a colour; write #rgb, #rrggbb or #rrggbbaa.");
            }
        }
        else if (!sky.TryGetProperty("panorama", out _))
        {
            Error(area, "area.sky", "$.sky", "A sky needs a \"color\" or a \"panorama\" to draw.");
        }

        if (sky.TryGetProperty("night", out JsonElement night))
        {
            bool nightColor = night.TryGetProperty("color", out JsonElement nightColorEl);
            bool nightPanorama = night.TryGetProperty("panorama", out _);
            if (!nightColor && !nightPanorama)
            {
                Error(area, "area.sky", "$.sky.night", "A night sky needs a \"color\", a \"panorama\" or both.");
            }

            if (nightColor && nightColorEl.GetString() is string c && (!IsColor(c) || c.Length == 9))
            {
                Error(area, "area.sky", "$.sky.night.color", $"'{c}' is not a sky colour; write #rgb or #rrggbb.");
            }

            if (nightPanorama && !sky.TryGetProperty("panorama", out _))
            {
                Error(area, "area.sky", "$.sky.night.panorama", "A night panorama blends with the day one; give the sky a \"panorama\" too, or a night \"color\" instead.");
            }

            bool timedSun = area.Json.TryGetProperty("lighting", out JsonElement lighting)
                && lighting.TryGetProperty("sun", out JsonElement sun)
                && sun.TryGetProperty("time", out _);
            if (!timedSun)
            {
                Error(area, "area.sky", "$.sky.night", "A night sky follows the hour of the area's sun; give the area lighting.sun.time, or leave the night out.");
            }
        }

        if (sky.TryGetProperty("light", out JsonElement light) && light.GetDouble() < 0)
        {
            Error(area, "area.sky", "$.sky.light", "The sky's light can't be negative; 0 turns it off.");
        }

        if (sky.TryGetProperty("horizon", out JsonElement horizonEl))
        {
            string horizon = horizonEl.GetString()!;
            if (!IsColor(horizon))
            {
                Error(area, "area.sky", "$.sky.horizon", $"'{horizon}' is not a colour; write #rgb, #rrggbb or #rrggbbaa.");
            }
        }

        if (sky.TryGetProperty("when", out JsonElement overrides))
        {
            int index = 0;
            foreach (JsonElement entry in overrides.EnumerateArray())
            {
                string c = entry.GetProperty("color").GetString()!;
                if (!IsColor(c))
                {
                    Error(area, "area.sky", $"$.sky.when[{index}].color", $"'{c}' is not a colour; write #rgb, #rrggbb or #rrggbbaa.");
                }

                if (entry.TryGetProperty("horizon", out JsonElement hEl))
                {
                    string h = hEl.GetString()!;
                    if (!IsColor(h))
                    {
                        Error(area, "area.sky", $"$.sky.when[{index}].horizon", $"'{h}' is not a colour; write #rgb, #rrggbb or #rrggbbaa.");
                    }
                }

                index++;
            }
        }
    }

    private void CheckAreaExits(Definition area)
    {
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

    private void CheckAreaTriggers(Definition area)
    {
        if (!area.Json.TryGetProperty("triggers", out JsonElement triggers))
        {
            return;
        }

        HashSet<string> doorIds = area.Json.TryGetProperty("doors", out JsonElement doors)
            ? doors.EnumerateArray().Select(d => d.GetProperty("id").GetString()!).ToHashSet(StringComparer.Ordinal)
            : [];

        int index = 0;
        foreach (JsonElement trigger in triggers.EnumerateArray())
        {
            string path = $"$.triggers[{index}]";
            if (trigger.TryGetProperty("open", out JsonElement doorEl))
            {
                string doorId = doorEl.GetString()!;
                if (!doorIds.Contains(doorId))
                {
                    Error(area, "area.trigger", $"{path}.open", $"Door '{doorId}' is not declared in area '{area.Id}'.");
                }
            }

            if (trigger.TryGetProperty("set", out JsonElement setMap))
            {
                CheckTriggerSetTypes(area, setMap, $"{path}.set");
            }

            if (trigger.TryGetProperty("on_release", out JsonElement onRelease))
            {
                if (onRelease.TryGetProperty("close", out JsonElement closeDoorEl))
                {
                    string doorId = closeDoorEl.GetString()!;
                    if (!doorIds.Contains(doorId))
                    {
                        Error(area, "area.trigger", $"{path}.on_release.close", $"Door '{doorId}' is not declared in area '{area.Id}'.");
                    }
                }

                if (onRelease.TryGetProperty("set", out JsonElement releaseSetMap))
                {
                    CheckTriggerSetTypes(area, releaseSetMap, $"{path}.on_release.set");
                }
            }

            index++;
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

        return null;
    }

    private void CheckAreaPits(Definition area)
    {
        if (!area.Json.TryGetProperty("cells", out JsonElement cells))
        {
            return;
        }

        int index = 0;
        foreach (JsonElement cell in cells.EnumerateArray())
        {
            if (cell.TryGetProperty("pit", out JsonElement pit))
            {
                string path = $"$.cells[{index}].pit";
                Definition targetArea = pit.TryGetProperty("to_area", out _)
                    ? (_rules.TryReference(area, $"{path}.to_area") ?? area)
                    : area;
                if (pit.TryGetProperty("to_entry", out JsonElement entryEl))
                {
                    string entryName = entryEl.GetString()!;
                    if (!targetArea.Json.TryGetProperty("entries", out JsonElement entries) || !entries.TryGetProperty(entryName, out _))
                    {
                        Error(area, "area.pit", $"{path}.to_entry", $"Area '{targetArea.Id}' has no entry '{entryName}'.");
                    }
                }
                else
                {
                    int dx;
                    int dy;
                    string coordPath;
                    if (pit.TryGetProperty("to_at", out JsonElement toAt))
                    {
                        dx = toAt[0].GetInt32();
                        dy = toAt[1].GetInt32();
                        coordPath = $"{path}.to_at";
                    }
                    else
                    {
                        JsonElement at = cell.GetProperty("at");
                        dx = at[0].GetInt32();
                        dy = at[1].GetInt32();
                        coordPath = path;
                    }

                    AreaMap targetMap = AutoTiler.MapOf(_rules, targetArea);
                    if (!targetMap.Contains(dx, dy))
                    {
                        Error(area, "area.pit", coordPath, $"Pit destination [{dx}, {dy}] is outside target area '{targetArea.Id}' ({targetMap.Width}x{targetMap.Height}).");
                    }
                }
            }

            index++;
        }
    }

    private void CheckEncounterTriggers(Definition encounter)
    {
        if (!encounter.Json.TryGetProperty("triggers", out JsonElement triggers))
        {
            return;
        }

        int index = 0;
        foreach (JsonElement trigger in triggers.EnumerateArray())
        {
            string path = $"$.triggers[{index}]";
            if (trigger.TryGetProperty("set", out JsonElement setMap))
            {
                CheckTriggerSetTypes(encounter, setMap, $"{path}.set");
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
            if (op is ("damage" or "heal") && !operation.TryGetProperty("track", out _))
            {
                Error(definition, rule, $"{path}.track", $"A non-combat {op} operation needs an explicit track; there is no combat track here.");
            }
            else if (op == "apply_condition")
            {
                hasCondition = true;
                if (operation.TryGetProperty("rounds", out _))
                {
                    Error(definition, rule, $"{path}.rounds", $"Timed condition rounds belong to combat turns; {context} use duration_days or duration_steps.");
                }

                if (operation.TryGetProperty("values", out _))
                {
                    Error(definition, rule, $"{path}.values", $"Non-combat {context} do not keep transient condition values; define the condition's durable state instead.");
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
        bool hasDuration = field.TryGetProperty("duration_days", out _);
        bool hasDurationSteps = field.TryGetProperty("duration_steps", out _);

        if (field.TryGetProperty("operations", out operations) && operations.GetArrayLength() == 0)
        {
            Error(definition, "spell.field", "$.field.operations", "field.operations must contain at least one operation, or omit operations for utility spells.");
        }

        if (!hasOperations && !locate && !locateStranded && !returnToStart && !hasText)
        {
            Error(definition, "spell.field", "$.field", "A field spell needs at least one effect: operations, locate, locate_stranded, return_to_start, or text.");
        }

        if (target == "none" && hasOperations)
        {
            Error(definition, "spell.field", "$.field.target", "Field spell operations need a target of \"self\", \"ally\" or \"party\", not \"none\".");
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

    private void CheckDurableCondition(Definition owner, string rule, string path, string context)
    {
        if (!_rules.References.TryGetValue((owner, path), out Definition? condition))
        {
            return;
        }

        if (condition.Json.TryGetProperty("instant", out JsonElement instant) && instant.GetBoolean())
        {
            Error(owner, rule, path, $"Instant conditions are combat operations; {context} need a condition that remains on the character.");
        }

        if (condition.Json.TryGetProperty("on_apply", out _))
        {
            Error(owner, rule, path, $"Conditions with on_apply need the combat operation executor; {context} need a durable condition without an apply hook.");
        }

        bool hasStepTick = condition.Json.TryGetProperty("each_step", out _);
        if (condition.Json.TryGetProperty("rounds_end", out _)
            || (!hasStepTick && (condition.Json.TryGetProperty("each_turn", out _) || condition.Json.TryGetProperty("end_of_turn", out _))))
        {
            Error(owner, rule, path, $"Turn hooks and turn duration belong to combat; {context} need a durable condition without combat timing.");
        }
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

    private void CheckPayEvent(Definition definition)
    {
        JsonElement json = definition.Json;
        if (json.TryGetProperty("member", out JsonElement memberEl) && memberEl.ValueKind == JsonValueKind.Number && memberEl.GetInt32() < 1)
        {
            Error(definition, "event.pay", "$.member", "A pay event member number must be a positive whole number.");
        }

        bool hasCurrency = json.TryGetProperty("currency", out _);
        bool hasAmount = json.TryGetProperty("amount", out _);
        bool hasItem = json.TryGetProperty("item", out _);
        bool hasCount = json.TryGetProperty("count", out _);
        if (hasCurrency != hasAmount)
        {
            Error(definition, "event.pay", "$", "A pay event needs both \"currency\" and \"amount\", or neither.");
        }

        if (hasCount && !hasItem)
        {
            Error(definition, "event.pay", "$.count", "count requires item on a pay event.");
        }

        if (!hasCurrency && !hasItem)
        {
            Error(definition, "event.pay", "$", "A pay event must request a currency+amount, an item, or both.");
        }
    }

    private void CheckCombatEvent(Definition definition)
    {
        Definition? combat = null;
        _rules.References.TryGetValue((definition, "$.encounter"), out Definition? encounter);
        if (definition.Json.TryGetProperty("combat", out _))
        {
            _rules.References.TryGetValue((definition, "$.combat"), out combat);
        }
        else
        {
            List<Definition> combats = _rules.OfType(DefinitionTypes.Combat).ToList();
            if (combats.Count != 1)
            {
                Error(definition, "event.combat", "$", combats.Count == 0
                    ? "There is no combat definition in the module set to fight with."
                    : "The module set has more than one combat definition; name one with \"combat\".");
            }
            else
            {
                combat = combats[0];
            }
        }

        if (definition.Json.TryGetProperty("surprise_rounds", out JsonElement rounds) && rounds.GetInt32() < 1)
        {
            Error(definition, "event.combat-surprise", "$.surprise_rounds", "surprise_rounds must be at least 1.");
        }

        if (!definition.Json.TryGetProperty("surprise", out _) && definition.Json.TryGetProperty("surprise_rounds", out _))
        {
            Error(definition, "event.combat-surprise", "$.surprise_rounds", "surprise_rounds needs surprise to name party or monsters.");
        }

        foreach (string path in new[] { "$.party_start", "$.monsters_start" })
        {
            if (!definition.Json.TryGetProperty(path[2..], out JsonElement start))
            {
                continue;
            }

            if (combat is null || !combat.Json.TryGetProperty("field", out JsonElement field))
            {
                Error(definition, "event.combat-placement", path, "A starting cell needs the selected combat definition to have a field.");
                continue;
            }

            int x = start[0].GetInt32();
            int y = start[1].GetInt32();
            int width = field.GetProperty("width").GetInt32();
            int height = field.GetProperty("height").GetInt32();
            if (x < 0 || y < 0 || x >= width || y >= height)
            {
                Error(definition, "event.combat-placement", path, $"Starting cell [{x}, {y}] is outside the combat field's {width} by {height} cells.");
            }
            else if (encounter is not null && !CombatField.Of(_rules, combat, encounter)!.Passable(new Cell(x, y)))
            {
                Error(definition, "event.combat-placement", path, $"Starting cell [{x}, {y}] is impassable in encounter '{encounter.Name}'. Choose an open or passable terrain cell.");
            }
        }
    }
}
