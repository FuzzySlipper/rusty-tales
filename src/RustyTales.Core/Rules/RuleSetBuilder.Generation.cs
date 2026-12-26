using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk.Presentation;

namespace RustyTales.Core.Rules;

public sealed partial class RuleSetBuilder
{
    private void CheckGenerators()
    {
        foreach (Definition fragment in _rules.OfType(DefinitionTypes.Fragment))
        {
            CheckGenerationModule(fragment);
            CheckFragment(fragment);
        }

        foreach (Definition generator in _rules.OfType(DefinitionTypes.Generator))
        {
            CheckGenerationModule(generator);
            CheckGenerator(generator);
        }
    }

    private void CheckGenerationModule(Definition definition)
    {
        if (_manifests[definition.Module].Kind is not (ModuleKind.Campaign or ModuleKind.Extension))
        {
            Error(definition, "generator.module", "$", $"{_manifests[definition.Module].Kind.ToString().ToLowerInvariant()} module '{definition.Module}' cannot declare {definition.Type.Name} definitions; put them in a campaign or extension module, beside the areas they make.");
        }
    }

    private void CheckFragment(Definition fragment)
    {
        List<string> rows = fragment.Json.GetProperty("rows").EnumerateArray().Select(row => row.GetString()!).ToList();
        if (rows.Count == 0 || rows[0].Length == 0)
        {
            Error(fragment, "fragment.rows", "$.rows", "A fragment needs at least one row of at least one glyph.");
            return;
        }

        for (int index = 1; index < rows.Count; index++)
        {
            if (rows[index].Length != rows[0].Length)
            {
                Error(fragment, "fragment.rows", $"$.rows[{index}]", $"Every row must be as wide as row 0 ({rows[0].Length} glyphs); this one has {rows[index].Length}.");
            }
        }

        Dictionary<char, string> legend = [];
        foreach (JsonProperty entry in fragment.Json.GetProperty("legend").EnumerateObject())
        {
            if (entry.Name.Length != 1 || entry.Name == " ")
            {
                Error(fragment, "fragment.legend", $"$.legend.{entry.Name}", $"Legend keys are single glyphs other than a space (which keeps the canvas); '{entry.Name}' isn't one.");
                continue;
            }

            legend[entry.Name[0]] = entry.Value.GetString()!;
        }

        HashSet<char> unknown = rows.SelectMany(row => row).Where(glyph => glyph != ' ' && !legend.ContainsKey(glyph)).ToHashSet();
        foreach (char glyph in unknown.Order())
        {
            Error(fragment, "fragment.legend", "$.legend", $"Glyph '{glyph}' appears in the rows but not in the legend. Give it a terrain, or use a space to keep the canvas.");
        }

        if (fragment.Json.TryGetProperty("features", out JsonElement features))
        {
            foreach (JsonProperty entry in features.EnumerateObject())
            {
                if (entry.Name.Length != 1 || !legend.ContainsKey(entry.Name[0]))
                {
                    Error(fragment, "fragment.features", $"$.features.{entry.Name}", $"'{entry.Name}' is not a glyph of the legend; a feature glyph also needs a terrain there.");
                }

                CheckFeatureName(fragment, $"$.features.{entry.Name}", entry.Value.GetString()!);
            }
        }

        int fragWidth = rows[0].Length;
        int fragHeight = rows.Count;
        if (fragment.Json.TryGetProperty("ports", out JsonElement ports))
        {
            for (int i = 0; i < ports.GetArrayLength(); i++)
            {
                JsonElement port = ports[i];
                string pPath = $"$.ports[{i}]";
                string edge = port.GetProperty("edge").GetString()!;
                int offset = port.GetProperty("offset").GetInt32();
                int pWidth = port.TryGetProperty("width", out JsonElement pwEl) ? pwEl.GetInt32() : 1;
                int edgeLength = edge is "north" or "south" ? fragWidth : fragHeight;
                if (pWidth < 1)
                {
                    Error(fragment, "fragment.ports", $"{pPath}.width", "A port's width must be at least 1.");
                }

                if (offset < 0 || offset + pWidth > edgeLength)
                {
                    Error(fragment, "fragment.ports", $"{pPath}.offset", $"Port on {edge} edge (offset {offset}, width {pWidth}) exceeds the fragment's {edge} length of {edgeLength}.");
                }
            }
        }

        if (fragment.Json.TryGetProperty("tags", out JsonElement tags))
        {
            for (int i = 0; i < tags.GetArrayLength(); i++)
            {
                string tag = tags[i].GetString()!;
                if (!DefinitionIds.IsValid(tag))
                {
                    Error(fragment, "fragment.tags", $"$.tags[{i}]", $"'{tag}' is not a valid tag ID. Use {DefinitionIds.FormatDescription}.");
                }
            }
        }

        if (fragment.Json.TryGetProperty("channels", out JsonElement channels))
        {
            foreach (JsonProperty ch in channels.EnumerateObject())
            {
                if (!DefinitionIds.IsValid(ch.Name))
                {
                    Error(fragment, "fragment.channels", $"$.channels.{ch.Name}", $"'{ch.Name}' is not a valid channel name. Use {DefinitionIds.FormatDescription}.");
                }

                foreach (JsonProperty glyphEntry in ch.Value.EnumerateObject())
                {
                    if (glyphEntry.Name.Length != 1 || !legend.ContainsKey(glyphEntry.Name[0]))
                    {
                        Error(fragment, "fragment.channels", $"$.channels.{ch.Name}.{glyphEntry.Name}", $"'{glyphEntry.Name}' is not a glyph of the legend.");
                    }
                }
            }
        }

        if (fragment.Json.TryGetProperty("cell_fields", out JsonElement cellFields))
        {
            foreach (JsonProperty entry in cellFields.EnumerateObject())
            {
                if (entry.Name.Length != 1 || !legend.ContainsKey(entry.Name[0]))
                {
                    Error(fragment, "fragment.cell_fields", $"$.cell_fields.{entry.Name}", $"'{entry.Name}' is not a glyph of the legend.");
                }
            }
        }
    }

    private void CheckGenerator(Definition generator)
    {
        JsonElement json = generator.Json;
        JsonElement size = json.GetProperty("size");
        int width = size[0].GetInt32();
        int height = size[1].GetInt32();
        if (width < 1 || height < 1)
        {
            Error(generator, "generator.size", "$.size", "A canvas is at least 1 × 1 cells.");
            return;
        }

        Dictionary<string, bool> terrains = new(StringComparer.Ordinal);
        Dictionary<char, string> glyphs = [];
        foreach (JsonProperty entry in json.GetProperty("terrain").EnumerateObject())
        {
            string at = $"$.terrain.{entry.Name}";
            if (!DefinitionIds.IsValid(entry.Name))
            {
                Error(generator, "generator.terrain", at, $"'{entry.Name}' is not a valid terrain name. Use {DefinitionIds.FormatDescription}.");
            }

            string glyph = entry.Value.GetProperty("glyph").GetString()!;
            if (glyph.Length != 1 || glyph == " ")
            {
                Error(generator, "generator.terrain", $"{at}.glyph", $"A terrain's glyph is one character other than a space; '{glyph}' isn't.");
            }
            else if (glyphs.TryGetValue(glyph[0], out string? other))
            {
                Error(generator, "generator.terrain", $"{at}.glyph", $"Terrain '{other}' already uses glyph '{glyph}'. Give each terrain its own.");
            }
            else
            {
                glyphs[glyph[0]] = entry.Name;
            }

            terrains[entry.Name] = entry.Value.TryGetProperty("solid", out JsonElement solid) && solid.GetBoolean();
        }

        if (terrains.Count == 0)
        {
            Error(generator, "generator.terrain", "$.terrain", "A generator declares at least one terrain; the canvas starts as the first.");
            return;
        }

        if (json.TryGetProperty("params", out JsonElement parameters))
        {
            foreach (JsonProperty entry in parameters.EnumerateObject().Where(entry => !DefinitionIds.IsValid(entry.Name)))
            {
                Error(generator, "generator.params", $"$.params.{entry.Name}", $"'{entry.Name}' is not a valid parameter name. Use {DefinitionIds.FormatDescription}.");
            }
        }

        if (json.TryGetProperty("attempts", out JsonElement attempts) && attempts.GetInt32() < 1)
        {
            Error(generator, "generator.attempts", "$.attempts", "A generator gets at least 1 attempt.");
        }

        HashSet<string> layerIds = new(StringComparer.Ordinal);
        JsonElement layers = json.GetProperty("layers");
        for (int index = 0; index < layers.GetArrayLength(); index++)
        {
            JsonElement layer = layers[index];
            string at = $"$.layers[{index}]";
            string id = layer.GetProperty("id").GetString()!;
            if (!DefinitionIds.IsValid(id))
            {
                Error(generator, "generator.layer", $"{at}.id", $"'{id}' is not a valid layer ID. Use {DefinitionIds.FormatDescription}.");
            }
            else if (!layerIds.Add(id))
            {
                Error(generator, "generator.layer", $"{at}.id", $"Another layer is already '{id}'. Layer IDs name random scopes, so each is unique.");
            }

            CheckLayer(generator, layer, at, terrains, width, height);
        }

        if (json.TryGetProperty("require", out JsonElement checks))
        {
            for (int index = 0; index < checks.GetArrayLength(); index++)
            {
                JsonElement check = checks[index];
                string at = $"$.require[{index}]";
                bool connected = check.TryGetProperty("connected", out JsonElement kinds);
                bool separated = check.TryGetProperty("separated_by_locked_door", out JsonElement sepKinds);
                bool keyGroup = check.TryGetProperty("key_group", out JsonElement keyKindEl);
                bool holds = check.TryGetProperty("holds", out _);
                int kindCount = (connected ? 1 : 0) + (separated ? 1 : 0) + (keyGroup ? 1 : 0) + (holds ? 1 : 0);
                if (kindCount != 1)
                {
                    Error(generator, "generator.require", at, "Each check gives exactly one of \"connected\", \"separated_by_locked_door\", \"key_group\", or \"holds\".");
                }

                bool hasAvoidLocked = check.TryGetProperty("avoid_locked_doors", out JsonElement avoidLockedEl);
                bool hasThroughLocked = check.TryGetProperty("through_locked_door", out JsonElement throughLockedEl);
                bool hasThroughDoors = check.TryGetProperty("through_doors", out JsonElement throughDoorsEl);
                if (!connected && (hasAvoidLocked || hasThroughLocked || hasThroughDoors))
                {
                    Error(generator, "generator.require", at, "\"avoid_locked_doors\", \"through_locked_door\" and \"through_doors\" apply only to a \"connected\" check.");
                }

                bool hasKeyGroupFields = check.TryGetProperty("count", out JsonElement kgCountEl)
                    || check.TryGetProperty("from", out _)
                    || check.TryGetProperty("to", out _)
                    || check.TryGetProperty("behind_lock", out _)
                    || check.TryGetProperty("spread_regions", out _);
                if (!keyGroup && hasKeyGroupFields)
                {
                    Error(generator, "generator.require", at, "\"count\", \"from\", \"to\", \"behind_lock\" and \"spread_regions\" apply only to a \"key_group\" check.");
                }

                if (keyGroup)
                {
                    CheckFeatureName(generator, $"{at}.key_group", keyKindEl.GetString()!);
                    if (check.TryGetProperty("count", out JsonElement kc) && kc.GetInt32() < 1)
                    {
                        Error(generator, "generator.require", $"{at}.count", "count is at least 1.");
                    }

                    if (check.TryGetProperty("from", out JsonElement fromEl))
                    {
                        CheckFeatureName(generator, $"{at}.from", fromEl.GetString()!);
                    }

                    if (check.TryGetProperty("to", out JsonElement toEl))
                    {
                        CheckFeatureName(generator, $"{at}.to", toEl.GetString()!);
                    }

                    if (check.TryGetProperty("spread_regions", out JsonElement srEl) && srEl.GetInt32() < 1)
                    {
                        Error(generator, "generator.require", $"{at}.spread_regions", "spread_regions is at least 1.");
                    }
                }

                if (hasThroughLocked && throughLockedEl.GetBoolean()
                    && ((hasAvoidLocked && avoidLockedEl.GetBoolean()) || (hasThroughDoors && !throughDoorsEl.GetBoolean())))
                {
                    Error(generator, "generator.require", at, "\"through_locked_door\": true cannot be combined with \"avoid_locked_doors\": true or \"through_doors\": false.");
                }

                if (connected)
                {
                    if (kinds.GetArrayLength() == 0)
                    {
                        Error(generator, "generator.require", $"{at}.connected", "Name at least one feature, such as [\"entry\", \"exit\"].");
                    }

                    for (int kind = 0; kind < kinds.GetArrayLength(); kind++)
                    {
                        CheckFeatureName(generator, $"{at}.connected[{kind}]", kinds[kind].GetString()!);
                    }
                }

                if (separated)
                {
                    if (sepKinds.GetArrayLength() < 2)
                    {
                        Error(generator, "generator.require", $"{at}.separated_by_locked_door", "Name at least two features, such as [\"entry\", \"exit\"].");
                    }

                    for (int kind = 0; kind < sepKinds.GetArrayLength(); kind++)
                    {
                        CheckFeatureName(generator, $"{at}.separated_by_locked_door[{kind}]", sepKinds[kind].GetString()!);
                    }
                }
            }
        }

        CheckEmit(generator, json.GetProperty("emit"), terrains);
    }

    private void CheckLayer(Definition generator, JsonElement layer, string at, Dictionary<string, bool> terrains, int width, int height)
    {
        string step = layer.GetProperty("step").GetString()!;
        // "fill" names a terrain everywhere but cellular, where it is the share of cells seeded solid.
        string[] terrainFields = step == "cellular" ? ["terrain", "solid", "open"] : ["terrain", "solid", "open", "fill"];
        foreach (string field in terrainFields)
        {
            if (layer.TryGetProperty(field, out JsonElement value) && value.ValueKind == JsonValueKind.String)
            {
                Terrain(generator, $"{at}.{field}", value.GetString()!, terrains);
            }
        }

        if (layer.TryGetProperty("feature", out JsonElement feature))
        {
            CheckFeatureName(generator, $"{at}.feature", feature.GetString()!);
        }

        switch (step)
        {
            case "noise":
                string channel = layer.GetProperty("channel").GetString()!;
                if (!DefinitionIds.IsValid(channel))
                {
                    Error(generator, "generator.layer", $"{at}.channel", $"'{channel}' is not a valid channel name. Use {DefinitionIds.FormatDescription}.");
                }

                CheckNoise(generator, layer.GetProperty("noise"), $"{at}.noise");
                break;
            case "cellular":
                Solidity(generator, $"{at}.solid", layer, "solid", terrains, true);
                Solidity(generator, $"{at}.open", layer, "open", terrains, false);
                if (layer.TryGetProperty("passes", out JsonElement passes) && passes.GetInt32() < 0)
                {
                    Error(generator, "generator.layer", $"{at}.passes", "passes is 0 or more.");
                }

                foreach (string field in new[] { "birth", "survive" })
                {
                    if (layer.TryGetProperty(field, out JsonElement count) && count.GetInt32() is < 0 or > 9)
                    {
                        Error(generator, "generator.layer", $"{at}.{field}", $"{field} counts neighbours, 0 to 8 (9 for never).");
                    }
                }

                break;
            case "regions":
                if (layer.TryGetProperty("terrain", out JsonElement grouped))
                {
                    for (int index = 0; index < grouped.GetArrayLength(); index++)
                    {
                        Terrain(generator, $"{at}.terrain[{index}]", grouped[index].GetString()!, terrains);
                    }
                }

                bool drops = (layer.TryGetProperty("keep", out JsonElement keep) && keep.GetString() == "largest") || layer.TryGetProperty("min_size", out _);
                if (drops && !layer.TryGetProperty("fill", out _))
                {
                    Error(generator, "generator.layer", at, "keep \"largest\" and min_size fill the groups they drop; give \"fill\" a terrain.");
                }

                break;
            case "rooms":
                Range(generator, layer, $"{at}.width", "width", width);
                Range(generator, layer, $"{at}.height", "height", height);
                Solidity(generator, $"{at}.terrain", layer, "terrain", terrains, false);
                if (layer.TryGetProperty("spacing", out JsonElement spacing) && spacing.GetInt32() < 0)
                {
                    Error(generator, "generator.layer", $"{at}.spacing", "spacing is 0 or more.");
                }

                if (layer.TryGetProperty("tries", out JsonElement tries) && tries.GetInt32() < 1)
                {
                    Error(generator, "generator.layer", $"{at}.tries", "tries is at least 1.");
                }

                break;
            case "connect":
                Solidity(generator, $"{at}.terrain", layer, "terrain", terrains, false);
                if (layer.TryGetProperty("loop_door_fields", out _)
                    && layer.TryGetProperty("loop_edge", out JsonElement loopEdgeEl)
                    && loopEdgeEl.GetString() != "door")
                {
                    Error(generator, "generator.layer", $"{at}.loop_door_fields", "loop_door_fields applies only when loop_edge is \"door\".");
                }

                if (layer.TryGetProperty("min_corridor_length", out JsonElement minCorrEl) && minCorrEl.GetInt32() < 0)
                {
                    Error(generator, "generator.layer", $"{at}.min_corridor_length", "min_corridor_length is 0 or more.");
                }

                CheckCorridorWidth(generator, layer, $"{at}.width", "width");
                CheckCorridorWidth(generator, layer, $"{at}.loop_width", "loop_width");
                break;
            case "shortcut":
                Solidity(generator, $"{at}.terrain", layer, "terrain", terrains, false);
                CheckFeatureName(generator, $"{at}.from", layer.GetProperty("from").GetString()!);
                CheckFeatureName(generator, $"{at}.to", layer.GetProperty("to").GetString()!);
                if (layer.TryGetProperty("max_dig", out JsonElement maxDigEl) && maxDigEl.GetInt32() < 0)
                {
                    Error(generator, "generator.layer", $"{at}.max_dig", "max_dig is 0 or more.");
                }

                if (layer.TryGetProperty("door_fields", out _)
                    && (!layer.TryGetProperty("edge", out JsonElement scEdgeEl) || scEdgeEl.GetString() != "door"))
                {
                    Error(generator, "generator.layer", $"{at}.door_fields", "door_fields applies only when edge is \"door\".");
                }

                CheckCorridorWidth(generator, layer, $"{at}.width", "width");
                break;
            case "stamp":
                CheckStamp(generator, layer, at, terrains, width, height);
                break;
            case "assemble_blocks":
                CheckAssembleBlocks(generator, layer, at, terrains, width, height);
                break;
            case "scatter":
                if (!layer.TryGetProperty("terrain", out _) && !layer.TryGetProperty("feature", out _))
                {
                    Error(generator, "generator.layer", at, "A scatter layer sets a terrain, places a feature, or both; give \"terrain\" or \"feature\".");
                }

                break;
            case "place":
                if (layer.TryGetProperty("spacing", out JsonElement apart) && apart.GetInt32() < 0)
                {
                    Error(generator, "generator.layer", $"{at}.spacing", "spacing is 0 or more.");
                }

                break;
            case "wfc":
                CheckWfc(generator, layer, at, terrains);
                break;
            case "populate":
                CheckPopulate(generator, layer, at);
                break;
            case "room_grid":
                CheckRoomGrid(generator, layer, at, terrains);
                break;
            case "mark_path":
                CheckFeatureName(generator, $"{at}.from", layer.GetProperty("from").GetString()!);
                CheckFeatureName(generator, $"{at}.to", layer.GetProperty("to").GetString()!);
                if (layer.TryGetProperty("channel", out JsonElement mpChEl))
                {
                    string mpCh = mpChEl.GetString()!;
                    if (!string.IsNullOrEmpty(mpCh) && !DefinitionIds.IsValid(mpCh))
                    {
                        Error(generator, "generator.layer", $"{at}.channel", $"'{mpCh}' is not a valid channel name. Use {DefinitionIds.FormatDescription}.");
                    }
                }

                if (layer.TryGetProperty("feature", out JsonElement mpFeatEl))
                {
                    CheckFeatureName(generator, $"{at}.feature", mpFeatEl.GetString()!);
                }

                if (layer.TryGetProperty("radius", out JsonElement mpRadEl) && mpRadEl.GetInt32() < 0)
                {
                    Error(generator, "generator.layer", $"{at}.radius", "radius is 0 or more.");
                }

                break;
            case "place_props":
                CheckPlaceProps(generator, layer, at);
                break;
        }
    }

    private void CheckPlaceProps(Definition generator, JsonElement layer, string at)
    {
        if (!layer.TryGetProperty("prop_sets", out JsonElement setsEl) || setsEl.GetArrayLength() == 0)
        {
            Error(generator, "generator.layer", $"{at}.prop_sets", "place_props requires at least one prop_set.");
        }

        if (layer.TryGetProperty("spacing", out JsonElement spEl) && spEl.GetInt32() < 0)
        {
            Error(generator, "generator.layer", $"{at}.spacing", "spacing is 0 or more.");
        }

        if (layer.TryGetProperty("tags", out JsonElement tagsEl))
        {
            for (int i = 0; i < tagsEl.GetArrayLength(); i++)
            {
                string tag = tagsEl[i].GetString()!;
                if (!DefinitionIds.IsValid(tag))
                {
                    Error(generator, "generator.layer", $"{at}.tags[{i}]", $"'{tag}' is not a valid tag ID. Use {DefinitionIds.FormatDescription}.");
                }
            }
        }

        if (layer.TryGetProperty("avoid_features", out JsonElement afEl))
        {
            for (int i = 0; i < afEl.GetArrayLength(); i++)
            {
                CheckFeatureName(generator, $"{at}.avoid_features[{i}]", afEl[i].GetString()!);
            }
        }

        if (layer.TryGetProperty("avoid_channels", out JsonElement acEl))
        {
            for (int i = 0; i < acEl.GetArrayLength(); i++)
            {
                string ch = acEl[i].GetString()!;
                if (!DefinitionIds.IsValid(ch))
                {
                    Error(generator, "generator.layer", $"{at}.avoid_channels[{i}]", $"'{ch}' is not a valid channel name. Use {DefinitionIds.FormatDescription}.");
                }
            }
        }
    }

    private void CheckPopulate(Definition generator, JsonElement layer, string at)
    {
        JsonElement pool = layer.GetProperty("pool");
        if (pool.GetArrayLength() == 0)
        {
            Error(generator, "generator.layer", $"{at}.pool", "A populate layer needs at least one pool entry.");
            return;
        }

        for (int i = 0; i < pool.GetArrayLength(); i++)
        {
            JsonElement entry = pool[i];
            string entryAt = $"{at}.pool[{i}]";
            CheckFeatureName(generator, $"{entryAt}.feature", entry.GetProperty("feature").GetString()!);
            if (entry.TryGetProperty("max_per_region", out JsonElement mpr) && mpr.GetInt32() < 0)
            {
                Error(generator, "generator.layer", $"{entryAt}.max_per_region", "max_per_region is 0 or more.");
            }

            if (entry.TryGetProperty("spacing", out JsonElement sp) && sp.GetInt32() < 0)
            {
                Error(generator, "generator.layer", $"{entryAt}.spacing", "spacing is 0 or more.");
            }

            if (entry.TryGetProperty("footprint", out JsonElement fp) && (fp[0].GetInt32() < 1 || fp[1].GetInt32() < 1))
            {
                Error(generator, "generator.layer", $"{entryAt}.footprint", "footprint width and height must each be at least 1.");
            }
        }

        foreach (string capField in new[] { "max_per_region", "max_types", "max_types_per_region" })
        {
            if (layer.TryGetProperty(capField, out JsonElement val) && val.GetInt32() < 0)
            {
                Error(generator, "generator.layer", $"{at}.{capField}", $"{capField} is 0 or more.");
            }
        }
    }

    private void CheckRoomGrid(Definition generator, JsonElement layer, string at, Dictionary<string, bool> terrains)
    {
        Solidity(generator, $"{at}.terrain", layer, "terrain", terrains, false);
        if (layer.TryGetProperty("wall", out JsonElement wallEl))
        {
            Terrain(generator, $"{at}.wall", wallEl.GetString()!, terrains);
            Solidity(generator, $"{at}.wall", layer, "wall", terrains, true);
        }

        if (layer.GetProperty("room_width").GetInt32() < 2)
        {
            Error(generator, "generator.layer", $"{at}.room_width", "room_width is at least 2.");
        }

        if (layer.GetProperty("room_height").GetInt32() < 2)
        {
            Error(generator, "generator.layer", $"{at}.room_height", "room_height is at least 2.");
        }

        if (layer.TryGetProperty("door_width", out JsonElement dw) && dw.GetInt32() < 1)
        {
            Error(generator, "generator.layer", $"{at}.door_width", "door_width is at least 1.");
        }

        foreach (string featField in new[] { "room_feature", "start_feature", "exit_feature" })
        {
            if (layer.TryGetProperty(featField, out JsonElement featEl))
            {
                CheckFeatureName(generator, $"{at}.{featField}", featEl.GetString()!);
            }
        }
    }

    private void CheckWfc(Definition generator, JsonElement layer, string at, Dictionary<string, bool> terrains)
    {
        HashSet<string> tiles = new(StringComparer.Ordinal);
        bool example = layer.TryGetProperty("example", out JsonElement rows);
        bool neighbours = layer.TryGetProperty("neighbours", out JsonElement pairs);
        if (!example && !neighbours)
        {
            Error(generator, "generator.wfc", at, "A wfc layer learns which tiles may sit together from \"example\" (rows of terrain glyphs), \"neighbours\" (terrain to the terrains beside it) or both; give one.");
            return;
        }

        if (example)
        {
            Dictionary<char, string> glyphs = generator.Json.GetProperty("terrain").EnumerateObject()
                .Select(entry => (Name: entry.Name, Glyph: entry.Value.GetProperty("glyph").GetString()!))
                .Where(entry => entry.Glyph.Length == 1)
                .GroupBy(entry => entry.Glyph[0])
                .ToDictionary(group => group.Key, group => group.First().Name);
            int width = rows.GetArrayLength() == 0 ? 0 : rows[0].GetString()!.Length;
            if (width == 0)
            {
                Error(generator, "generator.wfc", $"{at}.example", "An example needs at least one row of at least one glyph.");
            }

            for (int index = 0; index < rows.GetArrayLength(); index++)
            {
                string row = rows[index].GetString()!;
                if (row.Length != width)
                {
                    Error(generator, "generator.wfc", $"{at}.example[{index}]", $"Every row must be as wide as row 0 ({width} glyphs); this one has {row.Length}.");
                }

                foreach (char glyph in row.Where(glyph => glyph != ' ').Distinct())
                {
                    if (glyphs.TryGetValue(glyph, out string? terrain))
                    {
                        tiles.Add(terrain);
                    }
                    else
                    {
                        Error(generator, "generator.wfc", $"{at}.example[{index}]", $"Glyph '{glyph}' is not a terrain's glyph. Its terrains: {string.Join(", ", glyphs.Select(entry => $"{entry.Value} '{entry.Key}'"))}; a space is no tile.");
                    }
                }
            }
        }

        if (neighbours)
        {
            foreach (JsonProperty entry in pairs.EnumerateObject())
            {
                Terrain(generator, $"{at}.neighbours.{entry.Name}", entry.Name, terrains);
                tiles.Add(entry.Name);
                for (int index = 0; index < entry.Value.GetArrayLength(); index++)
                {
                    string other = entry.Value[index].GetString()!;
                    Terrain(generator, $"{at}.neighbours.{entry.Name}[{index}]", other, terrains);
                    tiles.Add(other);
                }
            }
        }

        if (layer.TryGetProperty("weights", out JsonElement weights))
        {
            foreach (JsonProperty entry in weights.EnumerateObject().Where(entry => !tiles.Contains(entry.Name)))
            {
                string known = tiles.Count == 0 ? "" : $" Its tiles: {string.Join(", ", tiles.Order(StringComparer.Ordinal))}.";
                Error(generator, "generator.wfc", $"{at}.weights.{entry.Name}", $"'{entry.Name}' is not one of this layer's tiles: it appears in neither \"example\" nor \"neighbours\".{known}");
            }
        }

        if (layer.TryGetProperty("tries", out JsonElement tries) && tries.GetInt32() < 1)
        {
            Error(generator, "generator.layer", $"{at}.tries", "tries is at least 1.");
        }
    }

    private void CheckStamp(Definition generator, JsonElement layer, string at, Dictionary<string, bool> terrains, int width, int height)
    {
        JsonElement fragments = layer.GetProperty("fragments");
        if (fragments.GetArrayLength() == 0)
        {
            Error(generator, "generator.layer", $"{at}.fragments", "Give at least one fragment to stamp.");
        }

        for (int index = 0; index < fragments.GetArrayLength(); index++)
        {
            string path = $"{at}.fragments[{index}].fragment";
            if (!_rules.References.TryGetValue((generator, path), out Definition? fragment))
            {
                continue;
            }

            foreach (JsonProperty entry in fragment.Json.GetProperty("legend").EnumerateObject())
            {
                string terrain = entry.Value.GetString()!;
                if (!terrains.ContainsKey(terrain))
                {
                    Error(generator, "generator.stamp", path, $"Fragment {fragment.QualifiedId} sets glyph '{entry.Name}' to terrain '{terrain}', which this generator doesn't declare. Its terrains: {string.Join(", ", terrains.Keys)}.");
                }
            }

            List<string> rows = fragment.Json.GetProperty("rows").EnumerateArray().Select(row => row.GetString()!).ToList();
            int fragmentWidth = rows.Count == 0 ? 0 : rows[0].Length;
            bool rotate = layer.TryGetProperty("rotate", out JsonElement turns) && turns.GetBoolean();
            int needWidth = rotate ? Math.Max(fragmentWidth, rows.Count) : fragmentWidth;
            int needHeight = rotate ? Math.Max(fragmentWidth, rows.Count) : rows.Count;
            if (layer.TryGetProperty("at", out JsonElement position))
            {
                int x = position[0].GetInt32();
                int y = position[1].GetInt32();
                if (x < 0 || y < 0 || x + needWidth > width || y + needHeight > height)
                {
                    Error(generator, "generator.stamp", $"{at}.at", $"Fragment {fragment.QualifiedId} ({fragmentWidth} × {rows.Count}) at [{x}, {y}] runs off the {width} × {height} canvas.");
                }
            }
            else if (needWidth > width || needHeight > height)
            {
                Error(generator, "generator.stamp", path, $"Fragment {fragment.QualifiedId} ({fragmentWidth} × {rows.Count}) is bigger than the {width} × {height} canvas.");
            }
        }
    }

    private void CheckNoise(Definition generator, JsonElement noise, string at)
    {
        string kind = noise.GetProperty("kind").GetString()!;
        if (noise.TryGetProperty("scale", out JsonElement scale) && scale.GetDecimal() <= 0)
        {
            Error(generator, "generator.noise", $"{at}.scale", "scale is more than 0 cells.");
        }

        if (noise.TryGetProperty("jitter", out JsonElement jitter) && jitter.GetDecimal() is < 0 or > 1)
        {
            Error(generator, "generator.noise", $"{at}.jitter", "jitter is 0 to 1.");
        }

        if (noise.TryGetProperty("amount", out JsonElement amount) && amount.GetDecimal() < 0)
        {
            Error(generator, "generator.noise", $"{at}.amount", "amount is 0 or more cells.");
        }

        if (kind == "fbm")
        {
            int octaves = noise.TryGetProperty("octaves", out JsonElement count) ? count.GetInt32() : 4;
            decimal lacunarity = noise.TryGetProperty("lacunarity", out JsonElement lac) ? lac.GetDecimal() : 2;
            if (octaves < 1)
            {
                Error(generator, "generator.noise", $"{at}.octaves", "An fbm has at least 1 octave.");
            }
            else if (lacunarity < 1)
            {
                Error(generator, "generator.noise", $"{at}.lacunarity", "lacunarity is at least 1: each octave is as fine as the last or finer.");
            }
            else if (Math.Pow((double)lacunarity, octaves - 1) > 65536)
            {
                Error(generator, "generator.noise", $"{at}.octaves", $"The finest octave would be {lacunarity}^{octaves - 1} times the first, past what fixed-point noise holds (65536). Use fewer octaves or a smaller lacunarity.");
            }

            if (noise.TryGetProperty("gain", out JsonElement gain) && gain.GetDecimal() <= 0)
            {
                Error(generator, "generator.noise", $"{at}.gain", "gain is more than 0.");
            }
        }

        foreach (string inner in new[] { "base", "by" })
        {
            if (noise.TryGetProperty(inner, out JsonElement wrapped))
            {
                CheckNoise(generator, wrapped, $"{at}.{inner}");
            }
        }
    }

    private void CheckEmit(Definition generator, JsonElement emit, Dictionary<string, bool> terrains)
    {
        bool overhead = emit.GetProperty("view").GetString() == "overhead";
        if (emit.TryGetProperty("id", out JsonElement id) && !DefinitionIds.IsValid(id.GetString()!))
        {
            Error(generator, "generator.emit", "$.emit.id", $"'{id.GetString()}' is not a valid area ID. Use {DefinitionIds.FormatDescription}.");
        }

        if (!overhead)
        {
            foreach (string field in new[] { "tileset", "tiles", "ground", "door", "zoom" })
            {
                if (emit.TryGetProperty(field, out _))
                {
                    Error(generator, "generator.emit", $"$.emit.{field}", $"\"{field}\" is for overhead output; a first_person map draws walls and doors on edges.");
                }
            }
        }
        else if (!_rules.References.TryGetValue((generator, "$.emit.tileset"), out Definition? tileset))
        {
            if (!emit.TryGetProperty("tileset", out _))
            {
                Error(generator, "generator.emit", "$.emit", "Overhead output needs \"tileset\": the tileset its tilemap is drawn with.");
            }
        }
        else
        {
            HashSet<string> tiles = tileset.Json.GetProperty("tiles").EnumerateObject().Select(entry => entry.Name).ToHashSet(StringComparer.Ordinal);
            Dictionary<string, string> mapped = emit.TryGetProperty("tiles", out JsonElement given)
                ? given.EnumerateObject().ToDictionary(entry => entry.Name, entry => entry.Value.GetString()!, StringComparer.Ordinal)
                : [];
            foreach (string terrain in mapped.Keys.Where(terrain => !terrains.ContainsKey(terrain)))
            {
                Error(generator, "generator.emit", $"$.emit.tiles.{terrain}", $"'{terrain}' is not a terrain of this generator. Its terrains: {string.Join(", ", terrains.Keys)}.");
            }

            foreach (JsonProperty entry in generator.Json.GetProperty("terrain").EnumerateObject())
            {
                string glyph = mapped.TryGetValue(entry.Name, out string? tile) ? tile : entry.Value.GetProperty("glyph").GetString()!;
                string at = mapped.ContainsKey(entry.Name) ? $"$.emit.tiles.{entry.Name}" : $"$.terrain.{entry.Name}.glyph";
                if (!tiles.Contains(glyph))
                {
                    Error(generator, "generator.emit", at, $"Terrain '{entry.Name}' is drawn as '{glyph}', which tileset {tileset.QualifiedId} has no tile for. Map it in emit.tiles to one of: {string.Join(" ", tiles.Order(StringComparer.Ordinal))}.");
                }
            }

            foreach (string field in new[] { "door", "ground" })
            {
                if (emit.TryGetProperty(field, out JsonElement glyph) && !tiles.Contains(glyph.GetString()!))
                {
                    Error(generator, "generator.emit", $"$.emit.{field}", $"Tileset {tileset.QualifiedId} has no tile '{glyph.GetString()}' for \"{field}\". Its tiles: {string.Join(" ", tiles.Order(StringComparer.Ordinal))}.");
                }
            }
        }

        foreach (string field in new[] { "entries", "cells", "objects", AreaCharacters.FieldName, "interactables", "lights" })
        {
            if (!emit.TryGetProperty(field, out JsonElement map))
            {
                continue;
            }

            foreach (JsonProperty entry in map.EnumerateObject())
            {
                string feature = field == "entries" ? entry.Value.GetString()! : entry.Name;
                CheckFeatureName(generator, $"$.emit.{field}.{entry.Name}", feature);
            }
        }

        // What RendererKinds.AreaKindOf says of the area it makes.
        JsonElement? area = emit.TryGetProperty("area", out JsonElement areaEl) ? areaEl : null;
        bool placed = area?.TryGetProperty("place_mesh", out _) == true;
        string renderer = area?.OptionalText("renderer")
            ?? (overhead ? RendererKinds.Tilemap : placed ? PlaceMeshDomain.Kind : RendererKinds.EdgeWalls);
        if (emit.TryGetProperty("lights", out JsonElement lights))
        {
            CheckEmittedLights(generator, lights, renderer);
        }

        if (area is JsonElement fields && fields.TryGetProperty("lighting", out JsonElement lighting) && lighting.TryGetProperty("bounced", out JsonElement bounced))
        {
            JsonElement size = generator.Json.GetProperty("size");
            AreaBouncedLight.CheckEmitted(
                fields,
                renderer,
                size[0].GetInt32(),
                size[1].GetInt32(),
                bounced,
                (path, message) => Error(generator, "generator.emit", $"$.emit.area.lighting.bounced{path}", message));
        }

        if (emit.TryGetProperty("voxels", out JsonElement emitVoxels))
        {
            bool hasAreaVoxels = emit.TryGetProperty("area", out JsonElement emitAreaEl)
                && emitAreaEl.TryGetProperty("voxels", out JsonElement areaVoxelsEl)
                && areaVoxelsEl.ValueKind == JsonValueKind.Object;
            if (!hasAreaVoxels)
            {
                Error(generator, "generator.emit", "$.emit.voxels", "\"emit.voxels\" requires \"emit.area.voxels\" (with \"renderer\": \"voxels\").");
            }
            else
            {
                HashSet<string> authoredProfiles = [];
                if (emitAreaEl.GetProperty("voxels").TryGetProperty("profiles", out JsonElement profilesEl)
                    && profilesEl.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty p in profilesEl.EnumerateObject())
                    {
                        authoredProfiles.Add(p.Name);
                    }
                }

                void CheckProfileKey(string path, string key)
                {
                    if (key != "." && !authoredProfiles.Contains(key))
                    {
                        Error(generator, "generator.emit", path, $"Profile '{key}' is not declared in emit.area.voxels.profiles (or '.').");
                    }
                }

                if (emitVoxels.TryGetProperty("terrain_profiles", out JsonElement tpEl))
                {
                    foreach (JsonProperty entry in tpEl.EnumerateObject())
                    {
                        if (!terrains.ContainsKey(entry.Name))
                        {
                            Error(generator, "generator.emit", $"$.emit.voxels.terrain_profiles.{entry.Name}", $"'{entry.Name}' is not a terrain of this generator. Its terrains: {string.Join(", ", terrains.Keys)}.");
                        }

                        CheckProfileKey($"$.emit.voxels.terrain_profiles.{entry.Name}", entry.Value.GetString()!);
                    }
                }

                if (emitVoxels.TryGetProperty("feature_profiles", out JsonElement fpEl))
                {
                    foreach (JsonProperty entry in fpEl.EnumerateObject())
                    {
                        CheckFeatureName(generator, $"$.emit.voxels.feature_profiles.{entry.Name}", entry.Name);
                        CheckProfileKey($"$.emit.voxels.feature_profiles.{entry.Name}", entry.Value.GetString()!);
                    }
                }

                if (emitVoxels.TryGetProperty("solid_profile", out JsonElement spEl))
                {
                    CheckProfileKey("$.emit.voxels.solid_profile", spEl.GetString()!);
                }

                CheckEmittedVoxelThings(generator, emitVoxels, emitAreaEl.GetProperty("voxels"), terrains);

                foreach (string chField in new[] { "floor_channel", "ceiling_channel" })
                {
                    if (emitVoxels.TryGetProperty(chField, out JsonElement chEl) && !DefinitionIds.IsValid(chEl.GetString()!))
                    {
                        Error(generator, "generator.emit", $"$.emit.voxels.{chField}", $"'{chEl.GetString()}' is not a valid channel name. Use {DefinitionIds.FormatDescription}.");
                    }
                }
            }
        }

        if (emit.TryGetProperty("mesh_kit_cells", out JsonElement meshKitCells))
        {
            Definition? kit = _rules.References.TryGetValue((generator, "$.emit.area.mesh_kit.kit"), out Definition? foundKit)
                ? foundKit
                : null;
            if (kit is null)
            {
                Error(generator, "generator.emit", "$.emit.mesh_kit_cells", "\"mesh_kit_cells\" requires \"emit.area.mesh_kit.kit\" naming a mesh_kit definition.");
            }
            else
            {
                HashSet<string> knownPieces = kit.Json.GetProperty("pieces").EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
                foreach (JsonProperty entry in meshKitCells.EnumerateObject())
                {
                    string entryPath = $"$.emit.mesh_kit_cells.{entry.Name}";
                    CheckFeatureName(generator, entryPath, entry.Name);
                    foreach (string slot in new[] { "floor", "ceiling", "overlay" })
                    {
                        if (entry.Value.TryGetProperty(slot, out JsonElement pieceEl)
                            && pieceEl.ValueKind == JsonValueKind.String
                            && !knownPieces.Contains(pieceEl.GetString()!))
                        {
                            Error(generator, "generator.emit", $"{entryPath}.{slot}", $"Mesh kit {kit.QualifiedId} has no piece '{pieceEl.GetString()}'. Pieces: {string.Join(", ", knownPieces.Order(StringComparer.Ordinal))}.");
                        }
                    }
                }
            }
        }

        if (emit.TryGetProperty("tactics", out JsonElement tactics) && tactics.TryGetProperty("bodies", out JsonElement bodies))
        {
            foreach (JsonProperty entry in bodies.EnumerateObject())
            {
                CheckFeatureName(generator, $"$.emit.tactics.bodies.{entry.Name}", entry.Name);
                if (entry.Value.TryGetProperty("patrol", out JsonElement patrol) && patrol.GetInt32() < 2)
                {
                    Error(generator, "generator.emit", $"$.emit.tactics.bodies.{entry.Name}.patrol", "patrol is at least 2 cells.");
                }
            }
        }
    }

    /// <summary>Checks the props, wall pieces, and theme/role mappings that features or rooms put into an emitted voxel area, whose own block is <paramref name="area"/>.</summary>
    private void CheckEmittedVoxelThings(Definition generator, JsonElement emitted, JsonElement area, Dictionary<string, bool> terrains)
    {
        const string At = "$.emit.voxels";
        HashSet<string> things = new(StringComparer.Ordinal);
        if (emitted.TryGetProperty("feature_props", out JsonElement props))
        {
            List<string> shapes = area.TryGetProperty("prop_shapes", out JsonElement drawn) ? drawn.EnumerateObject().Select(shape => shape.Name).ToList() : [];
            foreach (JsonProperty entry in props.EnumerateObject())
            {
                things.Add(entry.Name);
                CheckFeatureName(generator, $"{At}.feature_props.{entry.Name}", entry.Name);
                if (!shapes.Contains(entry.Value.GetString()!, StringComparer.Ordinal))
                {
                    Error(generator, "generator.emit", $"{At}.feature_props.{entry.Name}", $"'{entry.Value.GetString()}' is not one of emit.area.voxels.prop_shapes{(shapes.Count == 0 ? ", which has none" : $" ({string.Join(", ", shapes.Order(StringComparer.Ordinal))})")}.");
                }
            }
        }

        if (emitted.TryGetProperty("feature_mounts", out JsonElement mounts))
        {
            foreach (JsonProperty entry in mounts.EnumerateObject().Where(entry => !things.Contains(entry.Name)))
            {
                Error(generator, "generator.emit", $"{At}.feature_mounts.{entry.Name}", $"feature_mounts says how a prop stands, and feature_props has none for '{entry.Name}'.");
            }
        }

        List<(string Path, Definition Kit)> kitDefs = Campaigns.VoxelAreaResolver.KitDefinitionsOf(_rules, generator, "$.emit.area.voxels");
        Campaigns.VoxelKit? composedKit = Campaigns.VoxelAreaResolver.EffectiveKitOf(_rules, generator, "$.emit.area.voxels");
        string kitLabel = kitDefs.Count == 1 ? kitDefs[0].Kit.QualifiedId : string.Join(", ", kitDefs.Select(k => k.Kit.QualifiedId));

        if (emitted.TryGetProperty("feature_pieces", out JsonElement pieces))
        {
            if (composedKit is null)
            {
                Error(generator, "generator.emit", $"{At}.feature_pieces", "These are pieces of a voxel kit. Name the kit in emit.area.voxels.kit.");
            }

            foreach (JsonProperty entry in pieces.EnumerateObject())
            {
                things.Add(entry.Name);
                CheckFeatureName(generator, $"{At}.feature_pieces.{entry.Name}", entry.Name);
                string piece = entry.Value.GetProperty("piece").GetString()!;
                if (composedKit is not null && !composedKit.Pieces.ContainsKey(piece))
                {
                    Error(generator, "generator.emit", $"{At}.feature_pieces.{entry.Name}.piece", $"'{piece}' is not a piece of {kitLabel}, which has {string.Join(", ", composedKit.Pieces.Keys.Order(StringComparer.Ordinal))}.");
                }
            }
        }

        if (emitted.TryGetProperty("feature_breaks", out JsonElement breaks))
        {
            foreach (JsonProperty entry in breaks.EnumerateObject().Where(entry => !things.Contains(entry.Name)))
            {
                Error(generator, "generator.emit", $"{At}.feature_breaks.{entry.Name}", $"Neither feature_props nor feature_pieces has anything for '{entry.Name}' that could break.");
            }
        }

        void CheckThemeRef(string path, string themeName)
        {
            if (composedKit is null)
            {
                Error(generator, "generator.emit", path, "Named themes require emit.area.voxels.kit or emit.area.voxels.kits.");
            }
            else if (!composedKit.Themes.ContainsKey(themeName))
            {
                Error(generator, "generator.emit", path, $"'{themeName}' is not a theme of {kitLabel}{(composedKit.Themes.Count == 0 ? ", which defines no themes" : $" ({string.Join(", ", composedKit.Themes.Keys.Order(StringComparer.Ordinal))})")}.");
            }
        }

        if (emitted.TryGetProperty("tag_themes", out JsonElement tagThemes))
        {
            foreach (JsonProperty entry in tagThemes.EnumerateObject())
            {
                if (!DefinitionIds.IsValid(entry.Name))
                {
                    Error(generator, "generator.emit", $"{At}.tag_themes.{entry.Name}", $"'{entry.Name}' is not a valid tag ID. Use {DefinitionIds.FormatDescription}.");
                }

                CheckThemeRef($"{At}.tag_themes.{entry.Name}", entry.Value.GetString()!);
            }
        }

        if (emitted.TryGetProperty("terrain_themes", out JsonElement terrainThemes))
        {
            foreach (JsonProperty entry in terrainThemes.EnumerateObject())
            {
                if (!terrains.ContainsKey(entry.Name))
                {
                    Error(generator, "generator.emit", $"{At}.terrain_themes.{entry.Name}", $"'{entry.Name}' is not a terrain of this generator. Its terrains: {string.Join(", ", terrains.Keys)}.");
                }

                CheckThemeRef($"{At}.terrain_themes.{entry.Name}", entry.Value.GetString()!);
            }
        }

        if (emitted.TryGetProperty("terrain_roles", out JsonElement terrainRoles))
        {
            foreach (JsonProperty entry in terrainRoles.EnumerateObject())
            {
                if (!terrains.ContainsKey(entry.Name))
                {
                    Error(generator, "generator.emit", $"{At}.terrain_roles.{entry.Name}", $"'{entry.Name}' is not a terrain of this generator. Its terrains: {string.Join(", ", terrains.Keys)}.");
                }
            }
        }

        if (emitted.TryGetProperty("feature_roles", out JsonElement featureRoles))
        {
            foreach (JsonProperty entry in featureRoles.EnumerateObject())
            {
                CheckFeatureName(generator, $"{At}.feature_roles.{entry.Name}", entry.Name);
            }
        }
    }

    private void CheckEmittedLights(Definition generator, JsonElement lights, string renderer)
    {
        foreach (JsonProperty entry in lights.EnumerateObject())
        {
            string at = $"$.emit.lights.{entry.Name}";
            JsonElement light = entry.Value;
            PlaceMeshDomain.CheckLight(light, at, (path, message) => Error(generator, "generator.emit", path, message));
            if (light.OptionalText("mount") == "ceiling" && renderer is not (VoxelDomain.Kind or RendererKinds.EdgeWalls))
            {
                Error(generator, "generator.emit", $"{at}.mount", $"mount \"ceiling\" hangs the light under its cell's ceiling, and an area drawn by \"{renderer}\" doesn't say how high that is. Give emit.area \"renderer\": \"{VoxelDomain.Kind}\" or \"{RendererKinds.EdgeWalls}\", or give the light a \"height\" above the floor instead.");
            }

            if (light.OptionalDouble("drop") is < 0)
            {
                Error(generator, "generator.emit", $"{at}.drop", "drop is how far under the ceiling the light hangs: 0 or more.");
            }
        }
    }

    private void CheckVariableStart(Definition variable)
    {
        bool initial = variable.Json.TryGetProperty("initial", out _);
        bool pick = variable.Json.TryGetProperty("pick", out JsonElement options);
        if (initial == pick)
        {
            Error(variable, "variable.initial", "$", "A variable gives exactly one of \"initial\" (its starting value) or \"pick\" (starting values to draw one from).");
            return;
        }

        if (initial)
        {
            CheckValueType(variable, "$.initial", variable);
            return;
        }

        if (variable.Json.TryGetProperty("scope", out JsonElement scope) && scope.GetString() == "area")
        {
            Error(variable, "variable.pick", "$.pick", "pick is for campaign variables; an area variable starts with \"initial\" in every area.");
        }

        if (options.GetArrayLength() == 0)
        {
            Error(variable, "variable.pick", "$.pick", "Give at least one value to pick from.");
        }

        for (int index = 0; index < options.GetArrayLength(); index++)
        {
            CheckValueType(variable, $"$.pick[{index}].value", variable);
            if (options[index].TryGetProperty("weight", out JsonElement weight) && weight.GetInt32() < 1)
            {
                Error(variable, "variable.pick", $"$.pick[{index}].weight", "A weight is a whole number of at least 1.");
            }
        }
    }

    private void CheckTeleport(Definition teleport)
    {
        JsonElement json = teleport.Json;
        bool area = json.TryGetProperty("area", out _);
        bool generated = json.TryGetProperty("generator", out _);
        string entry = json.GetProperty("entry").GetString()!;
        if (area == generated)
        {
            Error(teleport, "event.teleport", "$", "A teleport gives exactly one of \"area\" (an authored area) or \"generator\" (an area generated for this campaign).");
            return;
        }

        if (area)
        {
            foreach (string field in new[] { "instance", "params" }.Where(field => json.TryGetProperty(field, out _)))
            {
                Error(teleport, "event.teleport", $"$.{field}", $"\"{field}\" goes with \"generator\"; an authored area has no instances.");
            }

            CheckEntry(teleport, "$.area", entry, "$.entry");
            return;
        }

        if (!_rules.References.TryGetValue((teleport, "$.generator"), out Definition? generator))
        {
            return;
        }

        JsonElement emit = generator.Json.GetProperty("emit");
        if (!emit.TryGetProperty("entries", out JsonElement entries) || !entries.TryGetProperty(entry, out _))
        {
            string known = emit.TryGetProperty("entries", out entries) ? string.Join(", ", entries.EnumerateObject().Select(property => property.Name)) : "none";
            Error(teleport, "area.entry", "$.entry", $"Generator {generator.QualifiedId} emits no entry '{entry}'. Its emit.entries: {known}.");
        }

        if (json.TryGetProperty("params", out JsonElement given))
        {
            HashSet<string> declared = generator.Json.TryGetProperty("params", out JsonElement parameters)
                ? parameters.EnumerateObject().Select(property => property.Name).ToHashSet(StringComparer.Ordinal)
                : [];
            foreach (JsonProperty parameter in given.EnumerateObject().Where(parameter => !declared.Contains(parameter.Name)))
            {
                string known = declared.Count == 0 ? "It declares none." : $"It declares: {string.Join(", ", declared.Order(StringComparer.Ordinal))}.";
                Error(teleport, "event.teleport", $"$.params.{parameter.Name}", $"'{parameter.Name}' is not a parameter of {generator.QualifiedId}. {known}");
            }
        }

        if (json.TryGetProperty("instance", out JsonElement instance) && instance.ValueKind == JsonValueKind.String
            && _rules.TryExpression(teleport, "$.instance", out CompiledExpression? key) && key!.Type == Kernel.Expressions.ExprType.Boolean)
        {
            Error(teleport, "event.instance", "$.instance", $"An instance key is a whole number or text, but '{key.Text}' is true or false.");
        }
    }

    private void CheckFeatureName(Definition definition, string path, string name)
    {
        if (!DefinitionIds.IsValid(name))
        {
            Error(definition, "generator.feature", path, $"'{name}' is not a valid feature name. Use {DefinitionIds.FormatDescription}.");
        }
    }

    private void Terrain(Definition generator, string path, string name, Dictionary<string, bool> terrains)
    {
        if (!terrains.ContainsKey(name))
        {
            Error(generator, "generator.terrain", path, $"'{name}' is not a terrain of this generator. Its terrains: {string.Join(", ", terrains.Keys)}.");
        }
    }

    private void Solidity(Definition generator, string path, JsonElement layer, string field, Dictionary<string, bool> terrains, bool solid)
    {
        if (layer.TryGetProperty(field, out JsonElement value) && terrains.TryGetValue(value.GetString()!, out bool isSolid) && isSolid != solid)
        {
            Error(generator, "generator.terrain", path, $"Terrain '{value.GetString()}' is {(isSolid ? "solid" : "passable")}, but {field} needs a {(solid ? "solid" : "passable")} one.");
        }
    }

    private void CheckCorridorWidth(Definition generator, JsonElement layer, string path, string field)
    {
        if (!layer.TryGetProperty(field, out JsonElement el))
        {
            return;
        }

        if (el.ValueKind == JsonValueKind.Array)
        {
            int least = el[0].GetInt32();
            int most = el[1].GetInt32();
            if (least < 1 || most < least || most > 5)
            {
                Error(generator, "generator.layer", path, $"{field} is [least, most] with 1 <= least <= most <= 5; [{least}, {most}] isn't.");
            }
        }
        else if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int fixedWidth) && fixedWidth is < 1 or > 5)
        {
            Error(generator, "generator.layer", path, $"{field} must be between 1 and 5 cells (got {fixedWidth}).");
        }
    }

    private void CheckAssembleBlocks(Definition generator, JsonElement layer, string at, Dictionary<string, bool> terrains, int width, int height)
    {
        if (layer.TryGetProperty("wall", out JsonElement wallEl))
        {
            Terrain(generator, $"{at}.wall", wallEl.GetString()!, terrains);
            Solidity(generator, $"{at}.wall", layer, "wall", terrains, true);
        }

        if (layer.TryGetProperty("floor", out JsonElement floorEl))
        {
            Terrain(generator, $"{at}.floor", floorEl.GetString()!, terrains);
            Solidity(generator, $"{at}.floor", layer, "floor", terrains, false);
        }

        if (layer.TryGetProperty("margin", out JsonElement marginEl) && marginEl.GetInt32() < 0)
        {
            Error(generator, "generator.layer", $"{at}.margin", "margin is 0 or more.");
        }

        if (layer.TryGetProperty("block_feature", out JsonElement bfEl))
        {
            CheckFeatureName(generator, $"{at}.block_feature", bfEl.GetString()!);
        }

        if (layer.TryGetProperty("block_size", out JsonElement bsEl))
        {
            int bw = bsEl[0].GetInt32();
            int bh = bsEl[1].GetInt32();
            if (bw < 2 || bh < 2)
            {
                Error(generator, "generator.layer", $"{at}.block_size", $"block_size must be at least [2, 2] (got [{bw}, {bh}]).");
            }
        }

        void CheckBlockFragment(Definition fragment, string refPath)
        {
            foreach (JsonProperty entry in fragment.Json.GetProperty("legend").EnumerateObject())
            {
                string terrain = entry.Value.GetString()!;
                if (!terrains.ContainsKey(terrain))
                {
                    Error(generator, "generator.terrain", refPath, $"Fragment {fragment.QualifiedId} uses terrain '{terrain}', which this generator doesn't declare. Its terrains: {string.Join(", ", terrains.Keys)}.");
                }
            }
        }

        if (layer.TryGetProperty("start", out _) && _rules.References.TryGetValue((generator, $"{at}.start"), out Definition? startFrag))
        {
            CheckBlockFragment(startFrag, $"{at}.start");
        }

        JsonElement fragments = layer.GetProperty("fragments");
        if (fragments.GetArrayLength() == 0)
        {
            Error(generator, "generator.layer", $"{at}.fragments", "Give at least one fragment in assemble_blocks.");
            return;
        }

        for (int index = 0; index < fragments.GetArrayLength(); index++)
        {
            string refPath = $"{at}.fragments[{index}].fragment";
            if (_rules.References.TryGetValue((generator, refPath), out Definition? fragment))
            {
                CheckBlockFragment(fragment, refPath);
            }

            JsonElement entry = fragments[index];
            if (entry.TryGetProperty("min_depth", out JsonElement mdEl) && mdEl.GetInt32() < 0)
            {
                Error(generator, "generator.layer", $"{at}.fragments[{index}].min_depth", "min_depth is 0 or more.");
            }

            if (entry.TryGetProperty("max_depth", out JsonElement maxdEl) && maxdEl.GetInt32() < 0)
            {
                Error(generator, "generator.layer", $"{at}.fragments[{index}].max_depth", "max_depth is 0 or more.");
            }
        }
    }

    private void Range(Definition generator, JsonElement layer, string path, string field, int limit)
    {
        JsonElement range = layer.GetProperty(field);
        int least = range[0].GetInt32();
        int most = range[1].GetInt32();
        if (least < 1 || most < least)
        {
            Error(generator, "generator.layer", path, $"{field} is [least, most] with 1 <= least <= most; [{least}, {most}] isn't.");
        }
        else if (least > limit)
        {
            Error(generator, "generator.layer", path, $"The least {field} ({least}) is more than the canvas's {limit}; no room could fit.");
        }
    }
}
