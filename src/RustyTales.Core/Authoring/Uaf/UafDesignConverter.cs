using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Modules;

namespace RustyTales.Core.Authoring.Uaf;

/// <summary>
/// Stage 1 importer converting a Dungeon Craft (UAF) flat-text design
/// directory into validated Rusty Tales modules (<c>&lt;id&gt;-rules</c> or
/// <c>&lt;id&gt;-ext</c>, <c>&lt;id&gt;-art</c>, and <c>&lt;id&gt;</c>) plus a
/// machine-readable <c>conversion-report.json</c>.
/// </summary>
public static class UafImporter
{
    public static readonly JsonSerializerOptions ReportJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
    };

    private static readonly JsonSerializerOptions ModuleJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static UafConversionReport Import(UafImportOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        string sourceDir = Path.GetFullPath(options.SourceDirectory);
        if (!Directory.Exists(sourceDir))
        {
            throw new DirectoryNotFoundException($"UAF source directory does not exist: '{sourceDir}'.");
        }

        string outputDir = Path.GetFullPath(options.OutputDirectory);
        if (Directory.Exists(outputDir) && Directory.EnumerateFileSystemEntries(outputDir).Any() && !options.Overwrite)
        {
            throw new IOException($"Output directory '{outputDir}' is not empty. Pass --overwrite to replace existing files.");
        }

        Directory.CreateDirectory(outputDir);

        List<string> warnings = [];
        List<UafTodoItem> todos = [];

        // Read optional design.txt metadata (title, starting area, party limits, etc.).
        UafRecord? designRecord = ReadDesignRecord(sourceDir);
        string dirName = Path.GetFileName(Path.TrimEndingDirectorySeparator(sourceDir));
        string campaignId = !string.IsNullOrWhiteSpace(options.ModuleId)
            ? options.ModuleId.Trim()
            : UafTextParser.ToModuleId(designRecord?.First("id", "module_id", "name") ?? dirName, "uaf-module");

        if (!ModuleIds.IsValid(campaignId))
        {
            throw new ArgumentException($"'{campaignId}' is not a valid module ID. Use {ModuleIds.FormatDescription}.");
        }

        string title = !string.IsNullOrWhiteSpace(options.Title)
            ? options.Title.Trim()
            : designRecord?.First("title", "name") ?? ToDisplayTitle(campaignId);

        bool usesBase = !string.IsNullOrWhiteSpace(options.BaseRuleset);
        string? baseRulesetId = usesBase ? options.BaseRuleset!.Trim() : null;
        string rulesModuleId = usesBase ? $"{campaignId}-ext" : $"{campaignId}-rules";
        string artModuleId = $"{campaignId}-art";

        RuleSet? baseRuleset = null;
        if (usesBase)
        {
            baseRuleset = LoadBaseRuleset(baseRulesetId!, options.SearchDirectories, warnings);
        }

        // 1. Convert flat-text ruleset databases (races, baseclass, classes, items, monsters, spells, specialAbilities).
        UafDatabaseResult db = UafDatabaseConverter.Convert(sourceDir, rulesModuleId, baseRulesetId, baseRuleset, warnings, todos);
        UafRulesetProfile profile = db.Profile;

        string modulesRoot = Path.Combine(outputDir, "modules");
        string rulesDir = Path.Combine(modulesRoot, rulesModuleId);
        string artDir = Path.Combine(modulesRoot, artModuleId);
        string campaignDir = Path.Combine(modulesRoot, campaignId);

        if (options.Overwrite)
        {
            CleanGeneratedOutputs(outputDir, modulesRoot, campaignId);
        }

        // 2. Write ruleset (standalone) or extension (overlay) module.
        WriteRulesModule(rulesDir, rulesModuleId, baseRulesetId, title, db);

        // 3. Convert art assets (.png, .bmp, .pcx -> 8-bit RGBA PNG) and write <id>-art module.
        Dictionary<string, string> artAssetsByFileName = WriteArtModule(sourceDir, artDir, artModuleId, title, db.MonsterIcons, warnings, out int assetCount);

        // 4. Convert levels, events, encounters, loot tables, variables, figures, NPCs and write <id> campaign module.
        CampaignConversionSummary campaignSummary = WriteCampaignModule(
            sourceDir,
            campaignDir,
            campaignId,
            rulesModuleId,
            baseRulesetId,
            artModuleId,
            title,
            designRecord,
            profile,
            db.MonsterIcons,
            artAssetsByFileName,
            warnings,
            todos);

        // 5. Run Core validation (ModuleLoader.Load) and structural graph check (ModuleGraphBuilder.Build).
        List<string> validationSearch = [modulesRoot, .. options.SearchDirectories];
        ModuleSet loaded = ModuleLoader.Load(campaignDir, validationSearch);
        bool valid = loaded.IsValid;
        int graphAreas = 0;
        int graphEvents = 0;
        List<string> graphDiagnostics = [];

        if (valid)
        {
            ModuleGraph graph = ModuleGraphBuilder.Build(loaded);
            graphAreas = graph.Areas.Count;
            graphEvents = graph.Events.Count;
            foreach (GraphIssue issue in graph.Issues)
            {
                graphDiagnostics.Add($"[{issue.Severity}] {issue.Code}: {issue.Message}");
            }
        }

        UafImportCounts counts = new(
            Races: db.RacesCount,
            Classes: db.ClassesCount,
            Items: db.ItemsCount,
            Monsters: db.MonstersCount,
            Spells: db.SpellsCount,
            SpecialAbilitiesMapped: db.SpecialAbilitiesMapped,
            Areas: campaignSummary.AreasCount,
            Events: campaignSummary.EventsCount,
            Encounters: campaignSummary.EncountersCount,
            LootTables: campaignSummary.LootTablesCount,
            Variables: campaignSummary.VariablesCount,
            Npcs: campaignSummary.NpcsCount,
            Assets: assetCount,
            Figures: campaignSummary.FiguresCount);

        UafConversionReport report = new(
            SourceDirectory: sourceDir,
            OutputDirectory: outputDir,
            CampaignModuleId: campaignId,
            RulesetModuleId: usesBase ? baseRulesetId! : rulesModuleId,
            AssetsModuleId: artModuleId,
            UsesBaseRuleset: usesBase,
            Counts: counts,
            Warnings: warnings,
            Todos: todos,
            Valid: valid,
            ValidationDiagnostics: loaded.Diagnostics,
            GraphAreas: graphAreas,
            GraphEvents: graphEvents,
            GraphDiagnostics: graphDiagnostics);

        string reportPath = Path.Combine(outputDir, "conversion-report.json");
        File.WriteAllText(reportPath, JsonSerializer.Serialize(report, CoreCamelIndentedJsonContext.Default.UafConversionReport), new UTF8Encoding(false));

        return report;
    }

    private static void CleanGeneratedOutputs(string outputDir, string modulesRoot, string campaignId)
    {
        foreach (string dir in new[]
        {
            Path.Combine(modulesRoot, $"{campaignId}-rules"),
            Path.Combine(modulesRoot, $"{campaignId}-ext"),
            Path.Combine(modulesRoot, $"{campaignId}-art"),
            Path.Combine(modulesRoot, campaignId),
        })
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }

        string reportPath = Path.Combine(outputDir, "conversion-report.json");
        if (File.Exists(reportPath))
        {
            File.Delete(reportPath);
        }
    }

    private static UafRecord? ReadDesignRecord(string sourceDir)
    {
        string? path = UafDatabaseConverter.FindDatabaseFile(sourceDir, "design.txt");
        if (path is null)
        {
            return null;
        }

        List<UafRecord> records = UafTextParser.ParseFile(path, Path.GetRelativePath(sourceDir, path));
        return records.FirstOrDefault();
    }

    private static RuleSet? LoadBaseRuleset(string baseRulesetId, IReadOnlyList<string> searchDirectories, List<string> warnings)
    {
        foreach (string dir in searchDirectories)
        {
            string fullDir = Path.GetFullPath(dir);
            if (!Directory.Exists(fullDir))
            {
                continue;
            }

            string candidate = Path.Combine(fullDir, baseRulesetId);
            if (Directory.Exists(candidate) && File.Exists(Path.Combine(candidate, ManifestReader.FileName)))
            {
                ModuleSet set = ModuleLoader.Load(candidate, searchDirectories);
                if (set.IsValid && set.Rules is not null)
                {
                    return set.Rules;
                }
            }
        }

        warnings.Add($"Base ruleset '{baseRulesetId}' was not found in search directories while importing; using default Gold Box reference conventions.");
        return null;
    }

    private static void WriteRulesModule(
        string rulesDir,
        string rulesModuleId,
        string? baseRulesetId,
        string title,
        UafDatabaseResult db)
    {
        Directory.CreateDirectory(rulesDir);

        JsonArray requires = [];
        if (!string.IsNullOrWhiteSpace(baseRulesetId))
        {
            requires.Add((JsonNode?)new JsonObject
            {
                ["id"] = baseRulesetId,
                ["version"] = "^0.1.0",
            });
        }

        JsonObject manifest = new()
        {
            ["format"] = 1,
            ["id"] = rulesModuleId,
            ["kind"] = string.IsNullOrWhiteSpace(baseRulesetId) ? "ruleset" : "extension",
            ["version"] = "0.1.0",
            ["title"] = string.IsNullOrWhiteSpace(baseRulesetId) ? $"{title} Ruleset" : $"{title} Rules Extension",
            ["requires"] = requires,
            ["provenance"] = "Converted from a Dungeon Craft (UAF) design by `tales import uaf`. Verify original module licence before redistribution.",
        };

        WriteJson(rulesDir, ManifestReader.FileName, manifest);
        WriteText(rulesDir, BundleExclusions.FileName, BundleExclusions.Standard);
        WriteText(rulesDir, "PROVENANCE.md", $"""
            # Provenance: {rulesModuleId}

            Generated by `tales import uaf` from Dungeon Craft (UAF) flat-text database files.
            Review `conversion-report.json` for any GPDL script TODOs and confirm the original
            design's licence terms before distributing this module.
            """);

        foreach ((string fileName, JsonArray content) in db.ModuleFiles)
        {
            WriteJson(rulesDir, fileName, content);
        }
    }

    private static Dictionary<string, string> WriteArtModule(
        string sourceDir,
        string artDir,
        string artModuleId,
        string title,
        Dictionary<string, UafIconSpec> monsterIcons,
        List<string> warnings,
        out int assetCount)
    {
        Directory.CreateDirectory(artDir);

        JsonObject manifest = new()
        {
            ["format"] = 1,
            ["id"] = artModuleId,
            ["kind"] = "assets",
            ["version"] = "0.1.0",
            ["title"] = $"{title} Art",
            ["requires"] = new JsonArray(),
            ["provenance"] = "Converted art assets and fallback starter textures from `tales import uaf`.",
        };

        WriteJson(artDir, ManifestReader.FileName, manifest);
        WriteText(artDir, BundleExclusions.FileName, BundleExclusions.Standard);
        WriteText(artDir, "PROVENANCE.md", $"""
            # Provenance: {artModuleId}

            Art assets normalized to 8-bit RGBA PNG by `tales import uaf`, plus procedural fallback
            textures for walls, heroes, and monsters without bespoke icons.
            """);

        // Always emit clean fallback starter textures so walls, overland tiles, and figures validate out of the box.
        WriteBytes(artDir, "walls/stone.png", StarterPng.WallSet(
            wall: new(82, 86, 102),
            mortar: new(38, 42, 54),
            door: new(118, 80, 48),
            trim: new(196, 174, 126),
            floor: new(56, 58, 68),
            ceiling: new(34, 36, 46)));
        WriteBytes(artDir, "sprites/hero.png", StarterPng.Sprite(
            primary: new(82, 138, 214),
            secondary: new(46, 78, 126),
            accent: new(232, 206, 132),
            humanoid: true));
        WriteBytes(artDir, "sprites/foe.png", StarterPng.Sprite(
            primary: new(166, 78, 72),
            secondary: new(98, 44, 42),
            accent: new(226, 198, 130),
            humanoid: false));
        WriteBytes(artDir, "icons/hero.png", StarterPng.Icon(new(82, 138, 214), new(232, 206, 132)));
        WriteBytes(artDir, "icons/foe.png", StarterPng.Icon(new(166, 78, 72), new(226, 198, 130)));
        WriteBytes(artDir, "tiles/overland.png", BuildOverlandTilesheetPng());

        JsonArray assets =
        [
            new JsonObject
            {
                ["type"] = "asset",
                ["id"] = "wall_set",
                ["media"] = "image",
                ["file"] = "walls/stone.png",
                ["regions"] = new JsonObject
                {
                    ["wall"] = new JsonArray(0, 0, 32, 32),
                    ["door"] = new JsonArray(32, 0, 32, 32),
                    ["floor"] = new JsonArray(0, 32, 32, 32),
                    ["ceiling"] = new JsonArray(32, 32, 32, 32),
                },
            },
            new JsonObject
            {
                ["type"] = "asset",
                ["id"] = "overland_tiles",
                ["media"] = "sheet",
                ["file"] = "tiles/overland.png",
                ["frame_size"] = new JsonArray(16, 16),
            },
            new JsonObject
            {
                ["type"] = "asset",
                ["id"] = "hero",
                ["media"] = "sheet",
                ["file"] = "sprites/hero.png",
                ["frame_size"] = new JsonArray(32, 48),
                ["faces"] = "right",
                ["anchor"] = new JsonArray(16, 46),
                ["height"] = 0.85,
            },
            new JsonObject
            {
                ["type"] = "asset",
                ["id"] = "foe",
                ["media"] = "sheet",
                ["file"] = "sprites/foe.png",
                ["frame_size"] = new JsonArray(32, 48),
                ["faces"] = "left",
                ["anchor"] = new JsonArray(16, 46),
                ["height"] = 0.8,
            },
            new JsonObject
            {
                ["type"] = "asset",
                ["id"] = "hero_icon",
                ["media"] = "image",
                ["file"] = "icons/hero.png",
                ["tags"] = new JsonArray("portrait"),
            },
            new JsonObject
            {
                ["type"] = "asset",
                ["id"] = "foe_icon",
                ["media"] = "image",
                ["file"] = "icons/foe.png",
            },
            new JsonObject
            {
                ["type"] = "skin",
                ["id"] = "classic_frame",
                ["name"] = $"{title} Frame",
                ["colors"] = new JsonObject
                {
                    ["background"] = "#10141eee",
                    ["text"] = "#eae4d3",
                    ["muted"] = "#9ba3b4",
                    ["accent"] = "#e8b954",
                    ["border"] = "#4a5368",
                    ["button"] = "#1c2436",
                    ["button_text"] = "#f2ecde",
                },
            },
        ];

        HashSet<string> usedAssetIds = new(["wall_set", "overland_tiles", "hero", "foe", "hero_icon", "foe_icon"], StringComparer.Ordinal);
        Dictionary<string, UafIconSpec> iconSpecByFile = new(StringComparer.OrdinalIgnoreCase);
        foreach (UafIconSpec spec in monsterIcons.Values)
        {
            iconSpecByFile.TryAdd(spec.FileName, spec);
            iconSpecByFile.TryAdd(Path.GetFileName(spec.FileName), spec);
        }

        Dictionary<string, string> convertedByFileName = new(StringComparer.OrdinalIgnoreCase);

        foreach (string imagePath in DiscoverImageFiles(sourceDir))
        {
            string fileName = Path.GetFileName(imagePath);
            string stem = Path.GetFileNameWithoutExtension(imagePath);
            string assetId = EnsureUnique(UafTextParser.ToDefinitionId(stem, "art"), usedAssetIds);

            if (!UafImageConverter.TryConvertToRgbaPng(imagePath, out byte[] pngBytes, out int width, out int height, out string? error))
            {
                warnings.Add($"Could not convert image '{Path.GetRelativePath(sourceDir, imagePath)}': {error}");
                continue;
            }

            string relPng = $"imported/{assetId}.png";
            WriteBytes(artDir, relPng, pngBytes);

            iconSpecByFile.TryGetValue(fileName, out UafIconSpec? iconSpec);
            bool isFigureCandidate = iconSpec is not null
                || fileName.StartsWith("icon_", StringComparison.OrdinalIgnoreCase)
                || fileName.StartsWith("sprite_", StringComparison.OrdinalIgnoreCase);

            JsonObject assetDef;
            if (isFigureCandidate)
            {
                int frameW = width;
                int frameH = height;
                int? declaredCount = iconSpec?.FrameCount;

                if (iconSpec is { FrameWidth: > 0, FrameHeight: > 0 })
                {
                    if (width % iconSpec.FrameWidth.Value == 0 && height % iconSpec.FrameHeight.Value == 0)
                    {
                        frameW = iconSpec.FrameWidth.Value;
                        frameH = iconSpec.FrameHeight.Value;
                    }
                    else
                    {
                        warnings.Add(
                            $"Icon '{fileName}' is {width}x{height}px, which is not evenly divisible by declared frame size {iconSpec.FrameWidth}x{iconSpec.FrameHeight}; falling back to single-frame {width}x{height}.");
                    }
                }
                else if (declaredCount is > 1 && width % declaredCount.Value == 0)
                {
                    frameW = width / declaredCount.Value;
                    frameH = height;
                }

                int totalCells = (width / frameW) * (height / frameH);
                int effectiveFrames = declaredCount is > 0 && declaredCount.Value <= totalCells
                    ? declaredCount.Value
                    : totalCells;

                assetDef = new JsonObject
                {
                    ["type"] = "asset",
                    ["id"] = assetId,
                    ["media"] = "sheet",
                    ["file"] = relPng,
                    ["frame_size"] = new JsonArray(frameW, frameH),
                    ["faces"] = "left",
                    ["height"] = 0.8,
                };

                if (effectiveFrames < totalCells)
                {
                    assetDef["frame_count"] = effectiveFrames;
                }

                if (effectiveFrames >= 2)
                {
                    // Standard Gold Box / Dungeon Craft 2-pose combat icon layout: frame 0 ready/idle, frame 1 attack.
                    assetDef["animations"] = new JsonObject
                    {
                        ["idle"] = new JsonObject { ["frames"] = new JsonArray(0), ["fps"] = 2 },
                        ["attack"] = new JsonObject { ["frames"] = new JsonArray(1), ["fps"] = 4, ["loop"] = false },
                    };
                }
            }
            else
            {
                assetDef = new JsonObject
                {
                    ["type"] = "asset",
                    ["id"] = assetId,
                    ["media"] = "image",
                    ["file"] = relPng,
                };
            }

            assets.Add((JsonNode?)assetDef);
            string qualifiedAsset = $"{artModuleId}:{assetId}";
            convertedByFileName.TryAdd(fileName, qualifiedAsset);
            convertedByFileName.TryAdd(stem, qualifiedAsset);
        }

        WriteJson(artDir, "assets.json", assets);
        assetCount = assets.Count - 1; // exclude skin definition
        return convertedByFileName;
    }

    private static IEnumerable<string> DiscoverImageFiles(string sourceDir)
    {
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        string[] candidates =
        [
            Path.Combine(sourceDir, "Resources"),
            Path.Combine(sourceDir, "resources"),
            Path.Combine(sourceDir, "Art"),
            Path.Combine(sourceDir, "art"),
            sourceDir,
        ];

        foreach (string dir in candidates)
        {
            if (!Directory.Exists(dir))
            {
                continue;
            }

            foreach (string file in Directory.EnumerateFiles(dir).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                string ext = Path.GetExtension(file).ToLowerInvariant();
                if (ext is not (".png" or ".bmp" or ".pcx"))
                {
                    continue;
                }

                if (seen.Add(Path.GetFullPath(file)))
                {
                    yield return file;
                }
            }
        }
    }

    private static byte[] BuildOverlandTilesheetPng()
    {
        // 4 equal 16x16 tiles horizontally (64x16): 0=grass ('.'), 1=road ('+'), 2=water ('~'), 3=wall/mountain ('#')
        const int tileSize = 16;
        const int tileCount = 4;
        int width = tileSize * tileCount;
        int height = tileSize;
        byte[] rgba = new byte[width * height * 4];

        StarterPng.Rgba[] fills =
        [
            new(68, 128, 62),
            new(178, 152, 108),
            new(48, 92, 166),
            new(112, 104, 96),
        ];

        for (int t = 0; t < tileCount; t++)
        {
            StarterPng.Rgba fill = fills[t];
            for (int y = 0; y < tileSize; y++)
            {
                for (int x = 0; x < tileSize; x++)
                {
                    int px = t * tileSize + x;
                    int idx = (y * width + px) * 4;
                    bool shade = ((x + y) & 3) == 0;
                    rgba[idx] = (byte)Math.Max(0, fill.R - (shade ? 12 : 0));
                    rgba[idx + 1] = (byte)Math.Max(0, fill.G - (shade ? 12 : 0));
                    rgba[idx + 2] = (byte)Math.Max(0, fill.B - (shade ? 12 : 0));
                    rgba[idx + 3] = 255;
                }
            }
        }

        return StarterPng.Encode(width, height, rgba);
    }

    private sealed record CampaignConversionSummary(
        int AreasCount,
        int EventsCount,
        int EncountersCount,
        int LootTablesCount,
        int VariablesCount,
        int NpcsCount,
        int FiguresCount);

    private static CampaignConversionSummary WriteCampaignModule(
        string sourceDir,
        string campaignDir,
        string campaignId,
        string rulesModuleId,
        string? baseRulesetId,
        string artModuleId,
        string title,
        UafRecord? designRecord,
        UafRulesetProfile profile,
        Dictionary<string, UafIconSpec> monsterIcons,
        Dictionary<string, string> artAssetsByFileName,
        List<string> warnings,
        List<UafTodoItem> todos)
    {
        Directory.CreateDirectory(campaignDir);

        JsonArray requires = [];
        if (!string.IsNullOrWhiteSpace(baseRulesetId))
        {
            requires.Add((JsonNode?)new JsonObject { ["id"] = baseRulesetId, ["version"] = "^0.1.0" });
            requires.Add((JsonNode?)new JsonObject { ["id"] = rulesModuleId, ["version"] = "^0.1.0" });
        }
        else
        {
            requires.Add((JsonNode?)new JsonObject { ["id"] = rulesModuleId, ["version"] = "^0.1.0" });
        }

        requires.Add((JsonNode?)new JsonObject { ["id"] = artModuleId, ["version"] = "^0.1.0" });

        JsonObject manifest = new()
        {
            ["format"] = 1,
            ["id"] = campaignId,
            ["kind"] = "campaign",
            ["version"] = "0.1.0",
            ["title"] = title,
            ["requires"] = requires,
            ["provenance"] = "Converted from a Dungeon Craft (UAF) design by `tales import uaf`.",
        };

        WriteJson(campaignDir, ManifestReader.FileName, manifest);
        WriteText(campaignDir, BundleExclusions.FileName, BundleExclusions.Standard);
        WriteText(campaignDir, "PROVENANCE.md", $"""
            # Provenance: {campaignId}

            Campaign converted from Dungeon Craft (UAF) flat-text files by `tales import uaf`.
            See `conversion-report.json` for counts, warnings, and GPDL script TODOs.
            """);

        // Gather level, event, and NPC records across design files.
        List<UafRecord> levelRecords = [];
        List<UafRecord> eventRecords = [];
        List<UafRecord> npcRecords = [];
        DiscoverDesignRecords(sourceDir, levelRecords, eventRecords, npcRecords);

        Dictionary<string, JsonObject> variablesById = new(StringComparer.Ordinal);
        JsonArray encounters = [];
        JsonArray lootTables = [];
        JsonArray npcs = [];
        Dictionary<string, string> npcIdsByKey = new(StringComparer.OrdinalIgnoreCase);

        // Pre-pass 1: collect area IDs and entry names so teleport events can resolve them.
        HashSet<string> usedAreaIds = new(StringComparer.Ordinal);
        List<(string AreaId, UafRecord Record)> indexedLevels = [];
        Dictionary<string, string> areaIdByKey = new(StringComparer.OrdinalIgnoreCase);

        foreach (UafRecord rec in levelRecords)
        {
            string rawName = rec.First("id", "name") ?? $"level_{indexedLevels.Count + 1}";
            string areaId = EnsureUnique(UafTextParser.ToDefinitionId(rawName, "area"), usedAreaIds);
            indexedLevels.Add((areaId, rec));
            areaIdByKey.TryAdd(areaId, areaId);
            areaIdByKey.TryAdd(UafTextParser.DisplayName(rawName), areaId);
            if (rec.First("index", "level") is string idx)
            {
                areaIdByKey.TryAdd(idx, areaId);
            }
        }

        if (indexedLevels.Count == 0)
        {
            areaIdByKey["start"] = "start";
        }

        // Pre-pass 2: build NPCs (from npcs.txt / characters.txt or default starting party member so `tales play` works immediately).
        HashSet<string> usedNpcIds = new(StringComparer.Ordinal);
        foreach (UafRecord rec in npcRecords)
        {
            string rawName = rec.First("name", "id") ?? $"npc_{usedNpcIds.Count + 1}";
            string npcId = EnsureUnique(UafTextParser.ToDefinitionId(rawName, "npc"), usedNpcIds);
            npcs.Add((JsonNode?)BuildNpcDefinition(npcId, UafTextParser.DisplayName(rawName), rec, profile));
            npcIdsByKey.TryAdd(npcId, npcId);
            npcIdsByKey.TryAdd(UafTextParser.DisplayName(rawName), npcId);
        }

        List<string> startingPartyIds = [];
        if (designRecord?.All("starting_party") is { Count: > 0 } configuredParty)
        {
            foreach (string member in configuredParty)
            {
                if (npcIdsByKey.TryGetValue(member, out string? npcId)
                    || npcIdsByKey.TryGetValue(UafTextParser.ToDefinitionId(member, "npc"), out npcId))
                {
                    startingPartyIds.Add(npcId);
                }
            }
        }

        if (startingPartyIds.Count == 0)
        {
            string defaultHeroId = EnsureUnique("adventurer", usedNpcIds);
            npcs.Add((JsonNode?)BuildNpcDefinition(defaultHeroId, "Adventurer", null, profile));
            npcIdsByKey.TryAdd(defaultHeroId, defaultHeroId);
            npcIdsByKey.TryAdd("Adventurer", defaultHeroId);
            startingPartyIds.Add(defaultHeroId);
        }

        // Pre-pass 3: index all event IDs so chains (`next`, `on_win`, `on_success`, `on_failure`, options) resolve deterministically.
        HashSet<string> usedEventIds = new(StringComparer.Ordinal);
        List<(string EventId, UafRecord Record)> indexedEvents = [];
        Dictionary<string, string> eventIdByKey = new(StringComparer.OrdinalIgnoreCase);

        foreach (UafRecord rec in eventRecords)
        {
            string rawId = rec.First("id", "name") ?? $"event_{indexedEvents.Count + 1}";
            string eventId = EnsureUnique(UafTextParser.ToDefinitionId(rawId, "event"), usedEventIds);
            indexedEvents.Add((eventId, rec));
            eventIdByKey.TryAdd(eventId, eventId);
            eventIdByKey.TryAdd(rawId, eventId);
            if (rec.First("name") is string evName)
            {
                eventIdByKey.TryAdd(UafTextParser.DisplayName(evName), eventId);
            }
        }

        // Convert all event records.
        JsonArray events = [];
        HashSet<string> usedEncounterIds = new(StringComparer.Ordinal);
        HashSet<string> usedLootIds = new(StringComparer.Ordinal);
        Dictionary<string, string> areaDefaultEntries = new(StringComparer.Ordinal);

        // Pre-scan area entry names for teleport validation.
        foreach ((string areaId, UafRecord levelRec) in indexedLevels)
        {
            string defaultEntry = "start";
            string? firstEntry = levelRec.All("entry").FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(firstEntry))
            {
                string[] parts = firstEntry.Split(',', StringSplitOptions.TrimEntries);
                if (parts.Length >= 1 && !string.IsNullOrWhiteSpace(parts[0]))
                {
                    defaultEntry = UafTextParser.ToDefinitionId(parts[0], "entry");
                }
            }

            areaDefaultEntries[areaId] = defaultEntry;
        }

        if (areaDefaultEntries.Count == 0)
        {
            areaDefaultEntries["start"] = "start";
        }

        foreach ((string eventId, UafRecord rec) in indexedEvents)
        {
            JsonObject ev = ConvertEvent(
                eventId,
                rec,
                profile,
                eventIdByKey,
                areaIdByKey,
                areaDefaultEntries,
                npcIdsByKey,
                artAssetsByFileName,
                variablesById,
                encounters,
                usedEncounterIds,
                lootTables,
                usedLootIds,
                npcs,
                usedNpcIds,
                warnings,
                todos);
            events.Add((JsonNode?)ev);
        }

        // Convert levels -> areas (+ optional overland tileset).
        JsonArray areas = [];
        bool needsOverlandTileset = false;
        string? startAreaId = null;
        string startEntry = "start";

        foreach ((string areaId, UafRecord rec) in indexedLevels)
        {
            JsonObject area = ConvertArea(areaId, rec, artModuleId, eventIdByKey, out bool isOverland, out string primaryEntry);
            if (isOverland)
            {
                needsOverlandTileset = true;
            }

            areas.Add((JsonNode?)area);
            if (startAreaId is null)
            {
                startAreaId = areaId;
                startEntry = primaryEntry;
            }
        }

        if (areas.Count == 0)
        {
            startAreaId = "start";
            startEntry = "start";
            areas.Add((JsonNode?)BuildFallbackArea(artModuleId, indexedEvents.FirstOrDefault().EventId));
        }

        // Override start area/entry if design.txt specifies one that exists.
        if (designRecord?.First("start_area", "start level") is string cfgStart
            && areaIdByKey.TryGetValue(cfgStart, out string? resolvedStart))
        {
            startAreaId = resolvedStart;
            if (designRecord.First("start_entry") is string cfgEntry)
            {
                startEntry = UafTextParser.ToDefinitionId(cfgEntry, "entry");
            }
            else if (areaDefaultEntries.TryGetValue(resolvedStart, out string? fallbackEntry))
            {
                startEntry = fallbackEntry;
            }
        }

        // Build figures for monsters (preferring converted icons when available, falling back to starter foe sprite).
        JsonArray figures = [];
        HashSet<string> usedFigureIds = new(StringComparer.Ordinal);
        HashSet<string> coveredMonsters = new(StringComparer.Ordinal);

        foreach ((string qualifiedMonster, UafIconSpec iconSpec) in monsterIcons)
        {
            if (!coveredMonsters.Add(qualifiedMonster))
            {
                continue;
            }

            string iconFile = iconSpec.FileName;
            string spriteRef = artAssetsByFileName.TryGetValue(iconFile, out string? mapped)
                || artAssetsByFileName.TryGetValue(Path.GetFileNameWithoutExtension(iconFile), out mapped)
                ? mapped
                : $"{artModuleId}:foe";
            string figId = EnsureUnique($"fig_{UafTextParser.ToDefinitionId(qualifiedMonster.Split(':')[^1], "monster")}", usedFigureIds);
            figures.Add((JsonNode?)new JsonObject
            {
                ["type"] = "figure",
                ["id"] = figId,
                ["monster"] = qualifiedMonster,
                ["sprite"] = spriteRef,
                ["icon"] = spriteRef == $"{artModuleId}:foe" ? $"{artModuleId}:foe_icon" : spriteRef,
            });
        }

        // Give the default class a hero figure so combat views render cleanly.
        figures.Add((JsonNode?)new JsonObject
        {
            ["type"] = "figure",
            ["id"] = EnsureUnique("hero_figure", usedFigureIds),
            ["class"] = profile.DefaultClass,
            ["sprite"] = $"{artModuleId}:hero",
            ["icon"] = $"{artModuleId}:hero_icon",
        });

        // Build campaign definition (+ optional overland tileset).
        JsonArray campaignDefs = [];
        JsonObject campaignDef = new()
        {
            ["type"] = "campaign",
            ["id"] = UafTextParser.ToDefinitionId(campaignId, "campaign"),
            ["name"] = title,
            ["start"] = new JsonObject
            {
                ["area"] = startAreaId!,
                ["entry"] = startEntry,
            },
            ["party"] = new JsonObject
            {
                ["min"] = Math.Max(1, designRecord?.Int("party_min", 1) ?? 1),
                ["max"] = Math.Clamp(designRecord?.Int("party_max", 6) ?? 6, 1, 8),
            },
            ["skin"] = $"{artModuleId}:classic_frame",
            ["starting_party"] = new JsonArray(startingPartyIds.Select(id => (JsonNode)JsonValue.Create(id)!).ToArray()),
        };

        if (designRecord?.First("intro", "intro_event") is string introRaw
            && eventIdByKey.TryGetValue(introRaw, out string? resolvedIntro))
        {
            campaignDef["intro"] = resolvedIntro;
        }

        campaignDefs.Add((JsonNode?)campaignDef);

        if (needsOverlandTileset)
        {
            campaignDefs.Add((JsonNode?)new JsonObject
            {
                ["type"] = "tileset",
                ["id"] = "overland",
                ["name"] = "Overland tiles",
                ["sheet"] = $"{artModuleId}:overland_tiles",
                ["tiles"] = new JsonObject
                {
                    ["."] = new JsonObject { ["name"] = "Plains", ["tile"] = 0, ["color"] = "#44803e" },
                    ["+"] = new JsonObject { ["name"] = "Road", ["tile"] = 1, ["color"] = "#b2986c" },
                    ["~"] = new JsonObject { ["name"] = "Water", ["tile"] = 2, ["passable"] = false, ["color"] = "#305ca6" },
                    ["#"] = new JsonObject { ["name"] = "Mountain", ["tile"] = 3, ["passable"] = false, ["blocks_sight"] = true, ["color"] = "#706860" },
                },
            });
        }

        WriteJson(campaignDir, "campaign.json", campaignDefs);
        WriteJson(campaignDir, "areas.json", areas);

        if (events.Count > 0)
        {
            WriteJson(campaignDir, "events.json", events);
        }

        if (encounters.Count > 0)
        {
            WriteJson(campaignDir, "encounters.json", encounters);
        }

        if (lootTables.Count > 0)
        {
            WriteJson(campaignDir, "loot.json", lootTables);
        }

        if (variablesById.Count > 0)
        {
            JsonArray varArray = [];
            foreach (JsonObject v in variablesById.Values)
            {
                varArray.Add((JsonNode?)v);
            }

            WriteJson(campaignDir, "variables.json", varArray);
        }

        if (npcs.Count > 0)
        {
            WriteJson(campaignDir, "npcs.json", npcs);
        }

        if (figures.Count > 0)
        {
            WriteJson(campaignDir, "figures.json", figures);
        }

        return new CampaignConversionSummary(
            AreasCount: areas.Count,
            EventsCount: events.Count,
            EncountersCount: encounters.Count,
            LootTablesCount: lootTables.Count,
            VariablesCount: variablesById.Count,
            NpcsCount: npcs.Count,
            FiguresCount: figures.Count);
    }

    private static void DiscoverDesignRecords(
        string sourceDir,
        List<UafRecord> levelRecords,
        List<UafRecord> eventRecords,
        List<UafRecord> npcRecords)
    {
        HashSet<string> visited = new(StringComparer.OrdinalIgnoreCase);
        string[] candidateDirs =
        [
            sourceDir,
            Path.Combine(sourceDir, "Data"),
            Path.Combine(sourceDir, "data"),
            Path.Combine(sourceDir, "Levels"),
            Path.Combine(sourceDir, "levels"),
            Path.Combine(sourceDir, "Data", "Levels"),
            Path.Combine(sourceDir, "data", "levels"),
        ];

        HashSet<string> dbFileNames = new(
            ["items.txt", "monsters.txt", "spells.txt", "classes.txt", "baseclass.txt", "races.txt", "specialabilities.txt", "design.txt"],
            StringComparer.OrdinalIgnoreCase);

        foreach (string dir in candidateDirs)
        {
            if (!Directory.Exists(dir))
            {
                continue;
            }

            foreach (string file in Directory.EnumerateFiles(dir)
                .Where(p => Path.GetExtension(p).Equals(".txt", StringComparison.OrdinalIgnoreCase))
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                string full = Path.GetFullPath(file);
                if (!visited.Add(full))
                {
                    continue;
                }

                string fileName = Path.GetFileName(file);
                if (dbFileNames.Contains(fileName))
                {
                    continue;
                }

                string relPath = Path.GetRelativePath(sourceDir, full);
                List<UafRecord> records = UafTextParser.ParseFile(full, relPath);
                bool fileLooksLikeNpc = fileName.StartsWith("npc", StringComparison.OrdinalIgnoreCase)
                    || fileName.StartsWith("char", StringComparison.OrdinalIgnoreCase);
                bool fileLooksLikeEvent = fileName.StartsWith("event", StringComparison.OrdinalIgnoreCase);
                bool fileLooksLikeLevel = fileName.StartsWith("level", StringComparison.OrdinalIgnoreCase)
                    || fileName.StartsWith("map", StringComparison.OrdinalIgnoreCase)
                    || Path.GetFileName(dir).Equals("levels", StringComparison.OrdinalIgnoreCase);

                foreach (UafRecord rec in records)
                {
                    string? recType = rec.First("record", "type", "record_type");
                    if (string.Equals(recType, "level", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(recType, "area", StringComparison.OrdinalIgnoreCase)
                        || rec.All("row", "cell").Count > 0)
                    {
                        levelRecords.Add(rec);
                    }
                    else if (string.Equals(recType, "npc", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(recType, "character", StringComparison.OrdinalIgnoreCase)
                        || fileLooksLikeNpc)
                    {
                        npcRecords.Add(rec);
                    }
                    else if (string.Equals(recType, "event", StringComparison.OrdinalIgnoreCase)
                        || rec.First("event_type", "event type", "kind") is not null
                        || fileLooksLikeEvent)
                    {
                        eventRecords.Add(rec);
                    }
                    else if (fileLooksLikeLevel)
                    {
                        levelRecords.Add(rec);
                    }
                }
            }
        }
    }

    private static JsonObject ConvertArea(
        string areaId,
        UafRecord rec,
        string artModuleId,
        Dictionary<string, string> eventIdByKey,
        out bool isOverland,
        out string primaryEntry)
    {
        string displayName = UafTextParser.DisplayName(rec.First("name", "title") ?? ToDisplayTitle(areaId));
        isOverland = rec.Bool("overland") || string.Equals(rec.First("view"), "overhead", StringComparison.OrdinalIgnoreCase);

        int width = Math.Max(1, rec.Int("width", 4));
        int height = Math.Max(1, rec.Int("height", 4));

        // Parse entries ("name,x,y,facing" or default [0,0] east).
        JsonObject entries = [];
        primaryEntry = "";
        foreach (string entryRaw in rec.All("entry"))
        {
            string[] parts = entryRaw.Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length >= 3
                && int.TryParse(parts[1], out int ex)
                && int.TryParse(parts[2], out int ey))
            {
                string entryName = UafTextParser.ToDefinitionId(parts[0], "entry");
                string facing = parts.Length >= 4 ? NormalizeFacing(parts[3]) : "north";
                entries[entryName] = new JsonObject
                {
                    ["at"] = new JsonArray(Math.Clamp(ex, 0, width - 1), Math.Clamp(ey, 0, height - 1)),
                    ["facing"] = facing,
                };
                if (primaryEntry.Length == 0)
                {
                    primaryEntry = entryName;
                }
            }
        }

        if (entries.Count == 0)
        {
            primaryEntry = "start";
            entries["start"] = new JsonObject
            {
                ["at"] = new JsonArray(0, 0),
                ["facing"] = "east",
            };
        }

        JsonObject area = new()
        {
            ["type"] = "area",
            ["id"] = areaId,
            ["name"] = displayName,
        };

        if (isOverland)
        {
            area["view"] = "overhead";
            List<string> rows = NormalizeOverlandRows(rec.All("row"), width, height);
            JsonArray layer = [];
            foreach (string row in rows)
            {
                layer.Add((JsonNode?)row);
            }

            area["tilemap"] = new JsonObject
            {
                ["tileset"] = "overland",
                ["layers"] = new JsonArray { (JsonNode?)layer },
            };
        }
        else
        {
            area["wall_set"] = $"{artModuleId}:wall_set";
            JsonArray mapRows = BuildFirstPersonAsciiMap(rec, width, height);
            area["map"] = mapRows;
        }

        // Convert cell flags & events: "x,y,key=val,..." or "x,y,event_id"
        Dictionary<(int X, int Y), JsonObject> cellsByCoord = [];
        foreach (string cellRaw in rec.All("cell_event", "cell_flag", "cell"))
        {
            string[] parts = cellRaw.Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length < 3
                || !int.TryParse(parts[0], out int cx)
                || !int.TryParse(parts[1], out int cy)
                || cx < 0 || cx >= width || cy < 0 || cy >= height)
            {
                continue;
            }

            // Skip pure wall definitions ("cell = x,y,N,E,S,W" where parts[2] is a wall code 0..4).
            bool isWallSpec = parts.Length >= 6
                && int.TryParse(parts[2], out _)
                && int.TryParse(parts[3], out _)
                && int.TryParse(parts[4], out _)
                && int.TryParse(parts[5], out _);

            int startIdx = isWallSpec ? 6 : 2;
            if (startIdx >= parts.Length)
            {
                continue;
            }

            if (!cellsByCoord.TryGetValue((cx, cy), out JsonObject? cellObj))
            {
                cellObj = new JsonObject
                {
                    ["at"] = new JsonArray(cx, cy),
                };
                cellsByCoord[(cx, cy)] = cellObj;
            }

            for (int i = startIdx; i < parts.Length; i++)
            {
                string token = parts[i];
                if (token.Length == 0)
                {
                    continue;
                }

                int eq = token.IndexOf('=');
                if (eq > 0)
                {
                    string k = token[..eq].Trim().ToLowerInvariant();
                    string v = token[(eq + 1)..].Trim();
                    ApplyCellProperty(cellObj, k, v, eventIdByKey);
                }
                else
                {
                    string lower = token.ToLowerInvariant();
                    if (lower is "dark" or "darkness")
                    {
                        cellObj["darkness"] = true;
                    }
                    else if (lower is "antimagic" or "anti_magic")
                    {
                        cellObj["antimagic"] = true;
                    }
                    else if (lower == "spinner")
                    {
                        cellObj["spinner"] = true;
                    }
                    else if (lower == "once")
                    {
                        cellObj["once"] = true;
                    }
                    else if (eventIdByKey.TryGetValue(token, out string? evId)
                        || eventIdByKey.TryGetValue(UafTextParser.ToDefinitionId(token, "event"), out evId))
                    {
                        cellObj["event"] = evId;
                    }
                }
            }
        }

        if (cellsByCoord.Count > 0)
        {
            JsonArray cellsArray = [];
            foreach (JsonObject cell in cellsByCoord.Values)
            {
                if (cell.Count > 1)
                {
                    cellsArray.Add((JsonNode?)cell);
                }
            }

            if (cellsArray.Count > 0)
            {
                area["cells"] = cellsArray;
            }
        }

        area["entries"] = entries;
        return area;
    }

    private static void ApplyCellProperty(JsonObject cellObj, string key, string value, Dictionary<string, string> eventIdByKey)
    {
        switch (key)
        {
            case "event":
                if (eventIdByKey.TryGetValue(value, out string? evId)
                    || eventIdByKey.TryGetValue(UafTextParser.ToDefinitionId(value, "event"), out evId))
                {
                    cellObj["event"] = evId;
                }
                break;
            case "zone":
                cellObj["zone"] = value;
                break;
            case "facing":
                cellObj["facing"] = NormalizeFacing(value);
                break;
            case "dark":
            case "darkness":
                if (IsTruthy(value))
                {
                    cellObj["darkness"] = true;
                }
                break;
            case "antimagic":
            case "anti_magic":
                if (IsTruthy(value))
                {
                    cellObj["antimagic"] = true;
                }
                break;
            case "spinner":
                if (IsTruthy(value))
                {
                    cellObj["spinner"] = true;
                }
                break;
            case "once":
                if (IsTruthy(value))
                {
                    cellObj["once"] = true;
                }
                break;
        }
    }

    private static List<string> NormalizeOverlandRows(IReadOnlyList<string> rawRows, int width, int height)
    {
        List<string> rows = [];
        int targetWidth = rawRows.Count > 0 ? Math.Max(width, rawRows.Max(r => r.Length)) : width;
        int targetHeight = rawRows.Count > 0 ? Math.Max(height, rawRows.Count) : height;

        for (int y = 0; y < targetHeight; y++)
        {
            string src = y < rawRows.Count ? rawRows[y] : "";
            StringBuilder sb = new(targetWidth);
            for (int x = 0; x < targetWidth; x++)
            {
                char ch = x < src.Length ? src[x] : '.';
                sb.Append(ch is '.' or '+' or '~' or '#' ? ch : '.');
            }

            rows.Add(sb.ToString());
        }

        return rows;
    }

    private static JsonArray BuildFirstPersonAsciiMap(UafRecord rec, int width, int height)
    {
        // Horizontal edges: [x, y] where y in 0..height (0=north border, height=south border).
        // Vertical edges: [x, y] where x in 0..width (0=west border, width=east border).
        // Codes: 0=open, 1=wall, 2=door, 3=secret
        int[,] horiz = new int[width, height + 1];
        int[,] vert = new int[width + 1, height];

        // Default outer perimeter is solid wall; interior is open unless walls are specified.
        for (int x = 0; x < width; x++)
        {
            horiz[x, 0] = 1;
            horiz[x, height] = 1;
        }

        for (int y = 0; y < height; y++)
        {
            vert[0, y] = 1;
            vert[width, y] = 1;
        }

        // Support ASCII row syntax ("row = ...") if directly provided as a valid edge-wall grid.
        IReadOnlyList<string> rawRows = rec.All("row");
        if (rawRows.Count == 2 * height + 1 && rawRows.All(r => r.Length == 3 * width + 1 && (r.StartsWith('+') || r.StartsWith('|') || r.StartsWith(' ') || r.StartsWith('D') || r.StartsWith('S'))))
        {
            JsonArray direct = [];
            foreach (string r in rawRows)
            {
                direct.Add((JsonNode?)r);
            }

            return direct;
        }

        // Parse per-cell wall declarations: "cell = x,y,N,E,S,W[,...]" where 0=open, 1=wall, 2=door, 3=secret, 4=locked door(DD).
        foreach (string cellRaw in rec.All("cell"))
        {
            string[] parts = cellRaw.Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length >= 6
                && int.TryParse(parts[0], out int x)
                && int.TryParse(parts[1], out int y)
                && int.TryParse(parts[2], out int n)
                && int.TryParse(parts[3], out int e)
                && int.TryParse(parts[4], out int s)
                && int.TryParse(parts[5], out int w)
                && x >= 0 && x < width && y >= 0 && y < height)
            {
                horiz[x, y] = Math.Max(horiz[x, y], MapWallCode(n));
                vert[x + 1, y] = Math.Max(vert[x + 1, y], MapWallCode(e));
                horiz[x, y + 1] = Math.Max(horiz[x, y + 1], MapWallCode(s));
                vert[x, y] = Math.Max(vert[x, y], MapWallCode(w));
            }
        }

        JsonArray rows = [];
        for (int y = 0; y <= height; y++)
        {
            StringBuilder hLine = new(width * 3 + 1);
            hLine.Append('+');
            for (int x = 0; x < width; x++)
            {
                hLine.Append(horiz[x, y] switch
                {
                    1 => "--",
                    2 => "DD",
                    3 => "SS",
                    _ => "  ",
                });
                hLine.Append('+');
            }

            rows.Add((JsonNode?)hLine.ToString());

            if (y < height)
            {
                StringBuilder vLine = new(width * 3 + 1);
                for (int x = 0; x <= width; x++)
                {
                    vLine.Append(vert[x, y] switch
                    {
                        1 => '|',
                        2 => 'D',
                        3 => 'S',
                        _ => ' ',
                    });
                    if (x < width)
                    {
                        vLine.Append("  ");
                    }
                }

                rows.Add((JsonNode?)vLine.ToString());
            }
        }

        return rows;
    }

    private static int MapWallCode(int uafCode) => uafCode switch
    {
        <= 0 => 0,
        1 => 1,
        2 or 4 => 2,
        3 => 3,
        _ => 1,
    };

    private static JsonObject BuildFallbackArea(string artModuleId, string? firstEventId)
    {
        JsonObject area = new()
        {
            ["type"] = "area",
            ["id"] = "start",
            ["name"] = "Starting Hall",
            ["wall_set"] = $"{artModuleId}:wall_set",
            ["map"] = new JsonArray(
                "+--+--+",
                "|     |",
                "+--+--+"),
            ["entries"] = new JsonObject
            {
                ["start"] = new JsonObject
                {
                    ["at"] = new JsonArray(0, 0),
                    ["facing"] = "east",
                },
            },
        };

        if (!string.IsNullOrWhiteSpace(firstEventId))
        {
            area["cells"] = new JsonArray
            {
                (JsonNode?)new JsonObject
                {
                    ["at"] = new JsonArray(1, 0),
                    ["event"] = firstEventId,
                },
            };
        }

        return area;
    }

    private static JsonObject ConvertEvent(
        string eventId,
        UafRecord rec,
        UafRulesetProfile profile,
        Dictionary<string, string> eventIdByKey,
        Dictionary<string, string> areaIdByKey,
        Dictionary<string, string> areaDefaultEntries,
        Dictionary<string, string> npcIdsByKey,
        Dictionary<string, string> artAssetsByFileName,
        Dictionary<string, JsonObject> variablesById,
        JsonArray encounters,
        HashSet<string> usedEncounterIds,
        JsonArray lootTables,
        HashSet<string> usedLootIds,
        JsonArray npcs,
        HashSet<string> usedNpcIds,
        List<string> warnings,
        List<UafTodoItem> todos)
    {
        string rawType = (rec.First("event_type", "event type", "kind") ?? "text").Trim();
        string normalizedType = rawType.ToLowerInvariant().Replace('_', ' ').Replace('-', ' ');
        string? text = rec.First("text", "message", "prompt", "greeting");

        // Record any embedded GPDL script on the event as a structured TODO while still emitting a valid event.
        foreach ((string key, List<string> values) in rec.Fields)
        {
            if (key.Contains("script", StringComparison.OrdinalIgnoreCase) || key.Equals("gpdl", StringComparison.OrdinalIgnoreCase))
            {
                foreach (string val in values)
                {
                    if (!string.IsNullOrWhiteSpace(val))
                    {
                        todos.Add(new UafTodoItem(
                            Kind: "gpdl-event-script",
                            SourceFile: rec.SourceFile,
                            RecordName: eventId,
                            TargetPath: $"events.json#{eventId}",
                            Reason: $"Event '{eventId}' ({rawType}) carries a GPDL script in '{key}' that needs manual porting.",
                            Snippet: Truncate(val, 160)));
                    }
                }
            }
        }

        string? nextRef = ResolveEventRef(rec.First("next", "chain"), eventIdByKey);
        string? pictureRef = ResolveArtRef(rec.First("picture", "backdrop", "pic"), artAssetsByFileName);

        JsonObject ev = normalizedType switch
        {
            "text" or "text statement" or "small town" or "narrative" => BuildTextEvent(eventId, text ?? $"Event {eventId}.", nextRef),

            "question yes no" or "question yes/no" or "yes no" => BuildYesNoMenuEvent(eventId, rec, text, eventIdByKey),

            "question list" or "question button" or "menu" or "question" => BuildMenuEvent(eventId, rec, text, eventIdByKey),

            "combat" or "encounter" => BuildCombatEvent(eventId, rec, profile, eventIdByKey, encounters, usedEncounterIds, warnings),

            "give treasure" or "treasure" or "loot" => BuildTreasureEvent(eventId, rec, profile, nextRef, lootTables, usedLootIds),

            "shop" or "store" => BuildShopEvent(eventId, rec, profile, text, nextRef),

            "temple" or "healer" => BuildTempleEvent(eventId, rec, profile, text, nextRef),

            "training" or "training hall" or "trainer" => BuildTrainingEvent(eventId, text, nextRef),

            "tavern" or "inn" or "tavern tales" => BuildTavernEvent(eventId, profile, text, nextRef),

            "vault" or "bank" or "storage" => BuildVaultEvent(eventId, text, nextRef),

            "camp" or "rest" => BuildRestEvent(eventId, rec, profile, text, nextRef, eventIdByKey, encounters, usedEncounterIds),

            "who tries" or "check" => BuildWhoTriesEvent(eventId, rec, profile, text, eventIdByKey),

            "who pays" or "pay" => BuildWhoPaysEvent(eventId, rec, profile, text, nextRef, eventIdByKey),

            "quest stage" or "set variable" or "set" => BuildSetEvent(eventId, rec, nextRef, variablesById),

            "logic block" or "branch" => BuildBranchEvent(eventId, rec, eventIdByKey, variablesById, todos),

            "transfer module" or "transfer" or "stairs" or "teleporter" or "teleport" => BuildTeleportEvent(eventId, rec, areaIdByKey, areaDefaultEntries, nextRef, warnings),

            "damage" or "heal" or "effect" => BuildEffectEvent(eventId, normalizedType, rec, profile, nextRef),

            "give item" or "special item" or "give" => BuildGiveEvent(eventId, rec, profile, nextRef, warnings),

            "take item" or "take" => BuildTakeEvent(eventId, rec, profile, nextRef, eventIdByKey, warnings),

            "add npc" or "join" => BuildJoinEvent(eventId, rec, profile, nextRef, eventIdByKey, npcIdsByKey, npcs, usedNpcIds),

            "remove npc" or "dismiss" => BuildDismissEvent(eventId, rec, nextRef, eventIdByKey, npcIdsByKey),

            "experience" or "gain experience" or "xp" => BuildExperienceEvent(eventId, rec, text, nextRef),

            "end" or "end game" => new JsonObject
            {
                ["type"] = "event",
                ["id"] = eventId,
                ["kind"] = "end",
                ["text"] = text ?? "Your adventure comes to an end.",
            },

            _ => BuildTodoPlaceholderEvent(eventId, rawType, rec, text, nextRef, todos),
        };

        if (pictureRef is not null && SupportsPicture(ev["kind"]!.GetValue<string>()))
        {
            ev["picture"] = pictureRef;
        }

        return ev;
    }

    private static bool SupportsPicture(string kind) =>
        kind is "text" or "menu" or "combat" or "open" or "shop" or "temple" or "training" or "tavern" or "vault" or "pay";

    private static JsonObject BuildTextEvent(string eventId, string text, string? nextRef)
    {
        JsonObject ev = new()
        {
            ["type"] = "event",
            ["id"] = eventId,
            ["kind"] = "text",
            ["text"] = text,
        };
        if (nextRef is not null)
        {
            ev["next"] = nextRef;
        }

        return ev;
    }

    private static JsonObject BuildYesNoMenuEvent(string eventId, UafRecord rec, string? text, Dictionary<string, string> eventIdByKey)
    {
        JsonObject yesOpt = new() { ["label"] = rec.First("yes_label") ?? "Yes" };
        if (ResolveEventRef(rec.First("yes", "on_yes", "yes_chain"), eventIdByKey) is string yesNext)
        {
            yesOpt["next"] = yesNext;
        }

        JsonObject noOpt = new() { ["label"] = rec.First("no_label") ?? "No" };
        if (ResolveEventRef(rec.First("no", "on_no", "no_chain"), eventIdByKey) is string noNext)
        {
            noOpt["next"] = noNext;
        }

        return new JsonObject
        {
            ["type"] = "event",
            ["id"] = eventId,
            ["kind"] = "menu",
            ["text"] = text ?? "What do you choose?",
            ["options"] = new JsonArray { (JsonNode?)yesOpt, (JsonNode?)noOpt },
        };
    }

    private static JsonObject BuildMenuEvent(string eventId, UafRecord rec, string? text, Dictionary<string, string> eventIdByKey)
    {
        JsonArray options = [];
        foreach (string optRaw in rec.All("option", "button", "choice"))
        {
            // Format: "Label|next_event" or "Label"
            string[] parts = optRaw.Split('|', 2, StringSplitOptions.TrimEntries);
            string label = parts[0].Length > 0 ? parts[0] : "Continue";
            JsonObject opt = new() { ["label"] = label };
            if (parts.Length >= 2 && ResolveEventRef(parts[1], eventIdByKey) is string optNext)
            {
                opt["next"] = optNext;
            }

            options.Add((JsonNode?)opt);
        }

        if (options.Count == 0)
        {
            options.Add((JsonNode?)new JsonObject { ["label"] = "Continue" });
        }

        return new JsonObject
        {
            ["type"] = "event",
            ["id"] = eventId,
            ["kind"] = "menu",
            ["text"] = text ?? "Choose an option.",
            ["options"] = options,
        };
    }

    private static JsonObject BuildCombatEvent(
        string eventId,
        UafRecord rec,
        UafRulesetProfile profile,
        Dictionary<string, string> eventIdByKey,
        JsonArray encounters,
        HashSet<string> usedEncounterIds,
        List<string> warnings)
    {
        string encounterId = CreateEncounterFromRecord(eventId, rec, profile, encounters, usedEncounterIds, warnings);
        JsonObject ev = new()
        {
            ["type"] = "event",
            ["id"] = eventId,
            ["kind"] = "combat",
            ["encounter"] = encounterId,
        };

        if (rec.Bool("defer_loot"))
        {
            ev["defer_loot"] = true;
        }

        if (ResolveEventRef(rec.First("on_win", "win", "next"), eventIdByKey) is string winRef)
        {
            ev["on_win"] = winRef;
        }

        if (ResolveEventRef(rec.First("on_lose", "lose"), eventIdByKey) is string loseRef)
        {
            ev["on_lose"] = loseRef;
        }

        if (ResolveEventRef(rec.First("on_flee", "flee"), eventIdByKey) is string fleeRef)
        {
            ev["on_flee"] = fleeRef;
        }

        return ev;
    }

    private static string CreateEncounterFromRecord(
        string baseName,
        UafRecord rec,
        UafRulesetProfile profile,
        JsonArray encounters,
        HashSet<string> usedEncounterIds,
        List<string> warnings)
    {
        string encounterId = EnsureUnique($"enc_{UafTextParser.ToDefinitionId(baseName, "fight")}", usedEncounterIds);
        JsonArray monstersArray = [];

        foreach (string entry in rec.All("monster", "ambush_monster"))
        {
            // Format: "Monster Name,2" or "Monster Name,1d4" or "Monster Name"
            string[] parts = entry.Split(',', 2, StringSplitOptions.TrimEntries);
            string monsterKey = parts[0];
            string countExpr = parts.Length >= 2 && !string.IsNullOrWhiteSpace(parts[1])
                ? UafTextParser.NormalizeDice(parts[1], "1")
                : "1";

            string? resolved = ResolveMonster(monsterKey, profile);
            if (resolved is not null)
            {
                monstersArray.Add((JsonNode?)new JsonObject
                {
                    ["monster"] = resolved,
                    ["count"] = countExpr,
                });
            }
            else
            {
                warnings.Add($"Combat event '{baseName}' referenced unknown monster '{monsterKey}'.");
            }
        }

        if (monstersArray.Count == 0)
        {
            string? anyMonster = profile.KnownMonstersByKey.Values.FirstOrDefault();
            if (anyMonster is not null)
            {
                monstersArray.Add((JsonNode?)new JsonObject
                {
                    ["monster"] = anyMonster,
                    ["count"] = "1",
                });
            }
        }

        encounters.Add((JsonNode?)new JsonObject
        {
            ["type"] = "encounter",
            ["id"] = encounterId,
            ["name"] = UafTextParser.DisplayName(rec.First("name") ?? ToDisplayTitle(baseName)),
            ["monsters"] = monstersArray,
        });

        return encounterId;
    }

    private static JsonObject BuildTreasureEvent(
        string eventId,
        UafRecord rec,
        UafRulesetProfile profile,
        string? nextRef,
        JsonArray lootTables,
        HashSet<string> usedLootIds)
    {
        JsonObject ev = new()
        {
            ["type"] = "event",
            ["id"] = eventId,
            ["kind"] = "treasure",
        };

        string? amountRaw = rec.First("gold", "amount", "money");
        bool hasLootEntries = rec.All("loot_entry").Count > 0;

        if (hasLootEntries)
        {
            string tableId = EnsureUnique($"loot_{UafTextParser.ToDefinitionId(eventId, "table")}", usedLootIds);
            JsonArray entries = [];
            foreach (string rawEntry in rec.All("loot_entry"))
            {
                // Format: "item_name,weight" or "nothing,weight"
                string[] parts = rawEntry.Split(',', 2, StringSplitOptions.TrimEntries);
                int weight = parts.Length >= 2 && int.TryParse(parts[1], out int w) && w > 0 ? w : 10;
                if (parts[0].Equals("nothing", StringComparison.OrdinalIgnoreCase))
                {
                    entries.Add((JsonNode?)new JsonObject { ["nothing"] = true, ["weight"] = weight });
                }
                else if (ResolveItem(parts[0], profile) is string itemRef)
                {
                    entries.Add((JsonNode?)new JsonObject { ["item"] = itemRef, ["weight"] = weight });
                }
            }

            JsonObject table = new()
            {
                ["type"] = "loot-table",
                ["id"] = tableId,
                ["name"] = ToDisplayTitle(eventId),
            };
            if (!string.IsNullOrWhiteSpace(amountRaw))
            {
                table["currency"] = profile.Currency;
                table["amount"] = UafTextParser.NormalizeDice(amountRaw, "10");
            }

            if (entries.Count > 0)
            {
                table["rolls"] = "1";
                table["entries"] = entries;
            }

            lootTables.Add((JsonNode?)table);
            ev["loot_table"] = tableId;
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(amountRaw))
            {
                ev["currency"] = profile.Currency;
                ev["amount"] = UafTextParser.NormalizeDice(amountRaw, "10");
            }

            JsonArray itemsArray = [];
            foreach (string itemKey in rec.All("item"))
            {
                if (ResolveItem(itemKey, profile) is string itemRef)
                {
                    itemsArray.Add((JsonNode?)itemRef);
                }
            }

            if (itemsArray.Count > 0)
            {
                ev["items"] = itemsArray;
            }

            if (rec.Bool("from_combat"))
            {
                ev["from_combat"] = true;
            }

            if (rec.Bool("unidentified"))
            {
                ev["unidentified"] = true;
            }

            if (ev["currency"] is null && ev["items"] is null && ev["from_combat"] is null)
            {
                ev["currency"] = profile.Currency;
                ev["amount"] = "10";
            }
        }

        if (nextRef is not null)
        {
            ev["next"] = nextRef;
        }

        return ev;
    }

    private static JsonObject BuildShopEvent(string eventId, UafRecord rec, UafRulesetProfile profile, string? text, string? nextRef)
    {
        JsonArray items = [];
        HashSet<string> added = new(StringComparer.Ordinal);
        foreach (string itemKey in rec.All("item", "stock"))
        {
            if (ResolveItem(itemKey, profile) is string itemRef && added.Add(itemRef))
            {
                items.Add((JsonNode?)new JsonObject { ["item"] = itemRef });
            }
        }

        if (items.Count == 0)
        {
            foreach (string itemRef in profile.KnownItemsByKey.Values.Distinct(StringComparer.Ordinal).Take(8))
            {
                items.Add((JsonNode?)new JsonObject { ["item"] = itemRef });
            }
        }

        JsonObject ev = new()
        {
            ["type"] = "event",
            ["id"] = eventId,
            ["kind"] = "shop",
            ["text"] = text ?? "Welcome! Browse my wares.",
            ["items"] = items,
        };

        if (rec.Bool("identify"))
        {
            ev["identify_fraction"] = 0.25;
        }

        if (nextRef is not null)
        {
            ev["next"] = nextRef;
        }

        return ev;
    }

    private static JsonObject BuildTempleEvent(string eventId, UafRecord rec, UafRulesetProfile profile, string? text, string? nextRef)
    {
        JsonArray services = [];
        foreach (string rawService in rec.All("service"))
        {
            // Format: "Label|cost|heal_expr"
            string[] parts = rawService.Split('|', StringSplitOptions.TrimEntries);
            string label = parts.Length >= 1 && parts[0].Length > 0 ? parts[0] : "Healing";
            string cost = parts.Length >= 2 && parts[1].Length > 0 ? parts[1] : "10";
            string heal = parts.Length >= 3 && parts[2].Length > 0 ? UafTextParser.NormalizeDice(parts[2], "1d8") : "1d8";
            services.Add((JsonNode?)new JsonObject
            {
                ["label"] = label,
                ["cost"] = cost,
                ["currency"] = profile.Currency,
                ["operations"] = new JsonArray
                {
                    (JsonNode?)new JsonObject
                    {
                        ["op"] = "heal",
                        ["track"] = profile.HitPointsTrack,
                        ["amount"] = heal,
                    },
                },
            });
        }

        if (services.Count == 0)
        {
            services.Add((JsonNode?)new JsonObject
            {
                ["label"] = "Cure Light Wounds",
                ["cost"] = "10",
                ["currency"] = profile.Currency,
                ["operations"] = new JsonArray
                {
                    (JsonNode?)new JsonObject
                    {
                        ["op"] = "heal",
                        ["track"] = profile.HitPointsTrack,
                        ["amount"] = "1d8",
                    },
                },
            });
        }

        JsonObject ev = new()
        {
            ["type"] = "event",
            ["id"] = eventId,
            ["kind"] = "temple",
            ["text"] = text ?? "Peace be upon you. What healing do you seek?",
            ["services"] = services,
        };

        if (nextRef is not null)
        {
            ev["next"] = nextRef;
        }

        return ev;
    }

    private static JsonObject BuildTrainingEvent(string eventId, string? text, string? nextRef)
    {
        JsonObject ev = new()
        {
            ["type"] = "event",
            ["id"] = eventId,
            ["kind"] = "training",
            ["text"] = text ?? "Welcome to the training hall.",
        };
        if (nextRef is not null)
        {
            ev["next"] = nextRef;
        }

        return ev;
    }

    private static JsonObject BuildTavernEvent(string eventId, UafRulesetProfile profile, string? text, string? nextRef)
    {
        JsonObject ev = new()
        {
            ["type"] = "event",
            ["id"] = eventId,
            ["kind"] = "tavern",
            ["text"] = text ?? "Welcome to the tavern. Manage your party or share coin.",
            ["currency"] = profile.Currency,
        };
        if (nextRef is not null)
        {
            ev["next"] = nextRef;
        }

        return ev;
    }

    private static JsonObject BuildVaultEvent(string eventId, string? text, string? nextRef)
    {
        JsonObject ev = new()
        {
            ["type"] = "event",
            ["id"] = eventId,
            ["kind"] = "vault",
            ["text"] = text ?? "Your strongbox awaits. Deposit or withdraw items and coin.",
        };
        if (nextRef is not null)
        {
            ev["next"] = nextRef;
        }

        return ev;
    }

    private static JsonObject BuildRestEvent(
        string eventId,
        UafRecord rec,
        UafRulesetProfile profile,
        string? text,
        string? nextRef,
        Dictionary<string, string> eventIdByKey,
        JsonArray encounters,
        HashSet<string> usedEncounterIds)
    {
        JsonArray tracks = [profile.HitPointsTrack];
        foreach (string spellTrack in profile.SpellTracksByLevel.OrderBy(kv => kv.Key).Select(kv => kv.Value))
        {
            tracks.Add((JsonNode?)spellTrack);
        }

        JsonObject ev = new()
        {
            ["type"] = "event",
            ["id"] = eventId,
            ["kind"] = "rest",
            ["text"] = text ?? "You make camp and rest.",
            ["tracks"] = tracks,
            ["prepare"] = true,
        };

        int periods = rec.Int("periods", 0);
        if (periods > 0 && profile.Resting is not null)
        {
            ev["resting"] = profile.Resting;
            ev["periods"] = periods;
        }

        decimal ambushChance = rec.Decimal("ambush_chance", 0m);
        if (ambushChance > 0m)
        {
            if (ambushChance > 1m)
            {
                ambushChance /= 100m;
            }

            string ambushEncounterId = CreateEncounterFromRecord($"{eventId}_ambush", rec, profile, encounters, usedEncounterIds, []);
            JsonObject ambush = new()
            {
                ["chance"] = (double)Math.Clamp(ambushChance, 0.01m, 1m),
                ["encounter"] = ambushEncounterId,
            };

            if (rec.First("ambush_text") is string ambushText)
            {
                ambush["text"] = ambushText;
            }

            if (ResolveEventRef(rec.First("ambush_on_win"), eventIdByKey) is string winRef)
            {
                ambush["on_win"] = winRef;
            }

            ev["ambush"] = ambush;
        }

        if (nextRef is not null)
        {
            ev["next"] = nextRef;
        }

        return ev;
    }

    private static JsonObject BuildWhoTriesEvent(string eventId, UafRecord rec, UafRulesetProfile profile, string? text, Dictionary<string, string> eventIdByKey)
    {
        JsonObject ev = new()
        {
            ["type"] = "event",
            ["id"] = eventId,
            ["kind"] = "check",
            ["check"] = profile.TryCheck,
            ["member"] = "choose",
            ["prompt"] = text ?? "Who tries?",
        };

        if (ResolveEventRef(rec.First("on_success", "success", "pass", "next"), eventIdByKey) is string okRef)
        {
            ev["on_success"] = okRef;
        }

        if (ResolveEventRef(rec.First("on_failure", "failure", "fail"), eventIdByKey) is string failRef)
        {
            ev["on_failure"] = failRef;
        }

        return ev;
    }

    private static JsonObject BuildWhoPaysEvent(string eventId, UafRecord rec, UafRulesetProfile profile, string? text, string? nextRef, Dictionary<string, string> eventIdByKey)
    {
        JsonObject ev = new()
        {
            ["type"] = "event",
            ["id"] = eventId,
            ["kind"] = "pay",
            ["member"] = rec.First("member") is string m && m.Equals("party", StringComparison.OrdinalIgnoreCase) ? "party" : "choose",
            ["prompt"] = text ?? "Who pays?",
        };

        string? amountRaw = rec.First("amount", "gold", "cost");
        if (!string.IsNullOrWhiteSpace(amountRaw))
        {
            ev["currency"] = profile.Currency;
            ev["amount"] = UafTextParser.NormalizeDice(amountRaw, "10");
        }

        if (rec.First("item") is string itemKey && ResolveItem(itemKey, profile) is string itemRef)
        {
            ev["item"] = itemRef;
            int count = rec.Int("count", 1);
            if (count > 1)
            {
                ev["count"] = count.ToString(CultureInfo.InvariantCulture);
            }
        }

        if (ev["currency"] is null && ev["item"] is null)
        {
            ev["currency"] = profile.Currency;
            ev["amount"] = "10";
        }

        if (ResolveEventRef(rec.First("on_success", "success", "paid"), eventIdByKey) is string okRef)
        {
            ev["on_success"] = okRef;
        }
        else if (nextRef is not null)
        {
            ev["on_success"] = nextRef;
        }

        if (ResolveEventRef(rec.First("on_failure", "failure", "refused"), eventIdByKey) is string failRef)
        {
            ev["on_failure"] = failRef;
        }

        return ev;
    }

    private static JsonObject BuildSetEvent(string eventId, UafRecord rec, string? nextRef, Dictionary<string, JsonObject> variablesById)
    {
        string rawVar = rec.First("variable", "quest", "flag") ?? $"{eventId}_flag";
        string varId = UafTextParser.ToDefinitionId(rawVar, "flag");
        string rawValue = rec.First("value", "stage") ?? "true";

        string valueType = InferVariableType(rawValue, out string normalizedInitial, out string normalizedValue);
        if (!variablesById.ContainsKey(varId))
        {
            variablesById[varId] = new JsonObject
            {
                ["type"] = "variable",
                ["id"] = varId,
                ["value_type"] = valueType,
                ["initial"] = normalizedInitial,
            };
        }

        JsonObject ev = new()
        {
            ["type"] = "event",
            ["id"] = eventId,
            ["kind"] = "set",
            ["variable"] = varId,
            ["value"] = normalizedValue,
        };

        if (nextRef is not null)
        {
            ev["next"] = nextRef;
        }

        return ev;
    }

    private static JsonObject BuildBranchEvent(
        string eventId,
        UafRecord rec,
        Dictionary<string, string> eventIdByKey,
        Dictionary<string, JsonObject> variablesById,
        List<UafTodoItem> todos)
    {
        string rawVar = rec.First("variable", "quest", "flag") ?? $"{eventId}_flag";
        string varId = UafTextParser.ToDefinitionId(rawVar, "flag");
        string rawExpected = rec.First("equals", "stage", "value") ?? "true";
        string valueType = InferVariableType(rawExpected, out string initial, out string exprVal);

        if (!variablesById.ContainsKey(varId))
        {
            variablesById[varId] = new JsonObject
            {
                ["type"] = "variable",
                ["id"] = varId,
                ["value_type"] = valueType,
                ["initial"] = initial,
            };
        }

        string whenExpr = valueType == "boolean" && exprVal == "true"
            ? $"campaign.var.{varId}"
            : $"campaign.var.{varId} == {exprVal}";

        string? onTrue = ResolveEventRef(rec.First("on_true", "then", "next"), eventIdByKey);
        string? onFalse = ResolveEventRef(rec.First("on_false", "otherwise", "else"), eventIdByKey);

        if (onTrue is null)
        {
            todos.Add(new UafTodoItem(
                Kind: "branch-target-missing",
                SourceFile: rec.SourceFile,
                RecordName: eventId,
                TargetPath: $"events.json#{eventId}",
                Reason: "Logic block had no resolvable true-branch target; emitted as placeholder text event."));
            return BuildTextEvent(eventId, $"[TODO: Logic block '{eventId}' condition on '{varId}']", onFalse);
        }

        JsonObject ev = new()
        {
            ["type"] = "event",
            ["id"] = eventId,
            ["kind"] = "branch",
            ["branches"] = new JsonArray
            {
                (JsonNode?)new JsonObject
                {
                    ["when"] = whenExpr,
                    ["next"] = onTrue,
                },
            },
        };

        if (onFalse is not null)
        {
            ev["otherwise"] = onFalse;
        }

        return ev;
    }

    private static JsonObject BuildTeleportEvent(
        string eventId,
        UafRecord rec,
        Dictionary<string, string> areaIdByKey,
        Dictionary<string, string> areaDefaultEntries,
        string? nextRef,
        List<string> warnings)
    {
        string? targetAreaRaw = rec.First("area", "level", "destination");
        string areaId = targetAreaRaw is not null && areaIdByKey.TryGetValue(targetAreaRaw, out string? resolved)
            ? resolved
            : areaDefaultEntries.Keys.First();

        if (targetAreaRaw is not null && !areaIdByKey.ContainsKey(targetAreaRaw))
        {
            warnings.Add($"Teleport event '{eventId}' targeted unknown area '{targetAreaRaw}'; defaulted to '{areaId}'.");
        }

        string entry = rec.First("entry") is string rawEntry
            ? UafTextParser.ToDefinitionId(rawEntry, "entry")
            : areaDefaultEntries.GetValueOrDefault(areaId, "start");

        JsonObject ev = new()
        {
            ["type"] = "event",
            ["id"] = eventId,
            ["kind"] = "teleport",
            ["area"] = areaId,
            ["entry"] = entry,
        };
        if (nextRef is not null)
        {
            ev["next"] = nextRef;
        }

        return ev;
    }

    private static JsonObject BuildEffectEvent(string eventId, string normalizedType, UafRecord rec, UafRulesetProfile profile, string? nextRef)
    {
        string op = normalizedType == "heal" ? "heal" : "damage";
        string amount = UafTextParser.NormalizeDice(rec.First("amount", "damage", "dice"), "1d6");
        JsonObject ev = new()
        {
            ["type"] = "event",
            ["id"] = eventId,
            ["kind"] = "effect",
            ["operations"] = new JsonArray
            {
                (JsonNode?)new JsonObject
                {
                    ["op"] = op,
                    ["track"] = profile.HitPointsTrack,
                    ["amount"] = amount,
                },
            },
        };
        if (nextRef is not null)
        {
            ev["next"] = nextRef;
        }

        return ev;
    }

    private static JsonObject BuildGiveEvent(string eventId, UafRecord rec, UafRulesetProfile profile, string? nextRef, List<string> warnings)
    {
        string? itemKey = rec.First("item");
        string? itemRef = itemKey is not null ? ResolveItem(itemKey, profile) : profile.KnownItemsByKey.Values.FirstOrDefault();
        if (itemRef is null)
        {
            warnings.Add($"Give event '{eventId}' could not resolve item '{itemKey}'; emitted text fallback.");
            return BuildTextEvent(eventId, $"You receive {itemKey ?? "an item"}.", nextRef);
        }

        JsonObject ev = new()
        {
            ["type"] = "event",
            ["id"] = eventId,
            ["kind"] = "give",
            ["item"] = itemRef,
            ["count"] = Math.Max(1, rec.Int("count", 1)),
        };
        if (nextRef is not null)
        {
            ev["next"] = nextRef;
        }

        return ev;
    }

    private static JsonObject BuildTakeEvent(
        string eventId,
        UafRecord rec,
        UafRulesetProfile profile,
        string? nextRef,
        Dictionary<string, string> eventIdByKey,
        List<string> warnings)
    {
        string? itemKey = rec.First("item");
        string? itemRef = itemKey is not null ? ResolveItem(itemKey, profile) : profile.KnownItemsByKey.Values.FirstOrDefault();
        if (itemRef is null)
        {
            warnings.Add($"Take event '{eventId}' could not resolve item '{itemKey}'; emitted text fallback.");
            return BuildTextEvent(eventId, $"The item {itemKey ?? "requested"} is checked.", nextRef);
        }

        JsonObject ev = new()
        {
            ["type"] = "event",
            ["id"] = eventId,
            ["kind"] = "take",
            ["item"] = itemRef,
            ["count"] = Math.Max(1, rec.Int("count", 1)),
        };
        if (nextRef is not null)
        {
            ev["next"] = nextRef;
        }

        if (ResolveEventRef(rec.First("on_refused", "refused", "on_failure"), eventIdByKey) is string refused)
        {
            ev["on_refused"] = refused;
        }

        return ev;
    }

    private static JsonObject BuildJoinEvent(
        string eventId,
        UafRecord rec,
        UafRulesetProfile profile,
        string? nextRef,
        Dictionary<string, string> eventIdByKey,
        Dictionary<string, string> npcIdsByKey,
        JsonArray npcs,
        HashSet<string> usedNpcIds)
    {
        string rawNpc = rec.First("npc", "character") ?? $"{eventId}_ally";
        if (!npcIdsByKey.TryGetValue(rawNpc, out string? npcId)
            && !npcIdsByKey.TryGetValue(UafTextParser.ToDefinitionId(rawNpc, "npc"), out npcId))
        {
            npcId = EnsureUnique(UafTextParser.ToDefinitionId(rawNpc, "npc"), usedNpcIds);
            npcs.Add((JsonNode?)BuildNpcDefinition(npcId, UafTextParser.DisplayName(rawNpc), null, profile));
            npcIdsByKey[rawNpc] = npcId;
            npcIdsByKey[npcId] = npcId;
        }

        JsonObject ev = new()
        {
            ["type"] = "event",
            ["id"] = eventId,
            ["kind"] = "join",
            ["npc"] = npcId,
        };
        if (nextRef is not null)
        {
            ev["next"] = nextRef;
        }

        if (ResolveEventRef(rec.First("on_refused", "refused"), eventIdByKey) is string refused)
        {
            ev["on_refused"] = refused;
        }

        return ev;
    }

    private static JsonObject BuildDismissEvent(
        string eventId,
        UafRecord rec,
        string? nextRef,
        Dictionary<string, string> eventIdByKey,
        Dictionary<string, string> npcIdsByKey)
    {
        string rawNpc = rec.First("npc", "character") ?? "";
        string? npcId = npcIdsByKey.GetValueOrDefault(rawNpc)
            ?? npcIdsByKey.GetValueOrDefault(UafTextParser.ToDefinitionId(rawNpc, "npc"))
            ?? npcIdsByKey.Values.FirstOrDefault();

        if (npcId is null)
        {
            return BuildTextEvent(eventId, "Your companion departs.", nextRef);
        }

        JsonObject ev = new()
        {
            ["type"] = "event",
            ["id"] = eventId,
            ["kind"] = "dismiss",
            ["npc"] = npcId,
        };
        if (nextRef is not null)
        {
            ev["next"] = nextRef;
        }

        if (ResolveEventRef(rec.First("on_refused", "refused"), eventIdByKey) is string refused)
        {
            ev["on_refused"] = refused;
        }

        return ev;
    }

    private static JsonObject BuildExperienceEvent(string eventId, UafRecord rec, string? text, string? nextRef)
    {
        JsonObject ev = new()
        {
            ["type"] = "event",
            ["id"] = eventId,
            ["kind"] = "experience",
            ["amount"] = UafTextParser.NormalizeDice(rec.First("amount", "xp"), "100"),
        };
        if (rec.Bool("each"))
        {
            ev["each"] = true;
        }

        if (!string.IsNullOrWhiteSpace(text))
        {
            ev["text"] = text;
        }

        if (nextRef is not null)
        {
            ev["next"] = nextRef;
        }

        return ev;
    }

    private static JsonObject BuildTodoPlaceholderEvent(
        string eventId,
        string rawType,
        UafRecord rec,
        string? text,
        string? nextRef,
        List<UafTodoItem> todos)
    {
        todos.Add(new UafTodoItem(
            Kind: "unmapped-event-type",
            SourceFile: rec.SourceFile,
            RecordName: eventId,
            TargetPath: $"events.json#{eventId}",
            Reason: $"Dungeon Craft event type '{rawType}' has no direct automatic mapping yet; emitted placeholder text event."));

        return BuildTextEvent(eventId, text ?? $"[TODO: Review imported Dungeon Craft '{rawType}' event '{eventId}'.]", nextRef);
    }

    private static JsonObject BuildNpcDefinition(string npcId, string name, UafRecord? rec, UafRulesetProfile profile)
    {
        string raceRef = profile.DefaultRace;
        if (rec?.First("race") is string rawRace
            && (profile.KnownRacesByKey.TryGetValue(rawRace, out string? foundRace)
                || profile.KnownRacesByKey.TryGetValue(UafTextParser.ToDefinitionId(rawRace, "race"), out foundRace)))
        {
            raceRef = foundRace;
        }

        string classRef = profile.DefaultClass;
        if (rec?.First("class") is string rawClass
            && (profile.KnownClassesByKey.TryGetValue(rawClass, out string? foundClass)
                || profile.KnownClassesByKey.TryGetValue(UafTextParser.ToDefinitionId(rawClass, "class"), out foundClass)))
        {
            classRef = foundClass;
        }

        int hp = Math.Max(4, rec?.Int("hp", 12) ?? 12);
        int gold = Math.Max(0, rec?.Int("gold", 50) ?? 50);

        JsonObject attrs = [];
        foreach (string attr in profile.Attributes)
        {
            int val = rec?.Int(attr, 12) ?? 12;
            attrs[attr] = Math.Clamp(val, 3, 18);
        }

        JsonArray equipment = [];
        if (rec is not null)
        {
            foreach (string eq in rec.All("item", "equipment"))
            {
                if (ResolveItem(eq, profile) is string itemRef)
                {
                    equipment.Add((JsonNode?)itemRef);
                }
            }
        }

        string currencyLocal = profile.Currency.Contains(':') ? profile.Currency.Split(':')[^1] : profile.Currency;
        string hpLocal = profile.HitPointsTrack.Contains(':') ? profile.HitPointsTrack.Split(':')[^1] : profile.HitPointsTrack;

        JsonObject tracksObj = [];
        foreach (string trackLocal in profile.AllTracks)
        {
            int val = string.Equals(trackLocal, hpLocal, StringComparison.Ordinal) ? hp : 0;
            tracksObj[trackLocal] = new JsonObject { ["current"] = val, ["max"] = val };
        }

        if (tracksObj[hpLocal] is null)
        {
            tracksObj[hpLocal] = new JsonObject { ["current"] = hp, ["max"] = hp };
        }

        JsonObject balancesObj = [];
        foreach (string currLocal in profile.AllCurrencies)
        {
            balancesObj[currLocal] = string.Equals(currLocal, currencyLocal, StringComparison.Ordinal) ? gold : 0;
        }

        if (balancesObj[currencyLocal] is null)
        {
            balancesObj[currencyLocal] = gold;
        }

        return new JsonObject
        {
            ["type"] = "npc",
            ["id"] = npcId,
            ["character"] = new JsonObject
            {
                ["name"] = name,
                ["race"] = raceRef,
                ["creation"] = profile.Creation,
                ["levels"] = new JsonArray
                {
                    (JsonNode?)new JsonObject { ["class"] = classRef, ["gain"] = hp },
                },
                ["experience"] = 0,
                ["attributes"] = attrs,
                ["tracks"] = tracksObj,
                ["balances"] = balancesObj,
                ["equipment"] = equipment,
                ["conditions"] = new JsonArray(),
            },
        };
    }

    private static string InferVariableType(string rawValue, out string initial, out string exprValue)
    {
        string trimmed = rawValue.Trim();
        if (trimmed.Equals("true", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("yes", StringComparison.OrdinalIgnoreCase))
        {
            initial = "false";
            exprValue = "true";
            return "boolean";
        }

        if (trimmed.Equals("false", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("no", StringComparison.OrdinalIgnoreCase))
        {
            initial = "false";
            exprValue = "false";
            return "boolean";
        }

        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out int num))
        {
            initial = "0";
            exprValue = num.ToString(CultureInfo.InvariantCulture);
            return "number";
        }

        initial = "''";
        exprValue = $"'{trimmed.Replace("'", "", StringComparison.Ordinal)}'";
        return "text";
    }

    private static string? ResolveEventRef(string? raw, Dictionary<string, string> eventIdByKey)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (eventIdByKey.TryGetValue(raw, out string? found))
        {
            return found;
        }

        string id = UafTextParser.ToDefinitionId(raw, "event");
        return eventIdByKey.GetValueOrDefault(id);
    }

    private static string? ResolveArtRef(string? raw, Dictionary<string, string> artAssetsByFileName)
    {
        string? fileName = UafTextParser.ExtractFileName(raw);
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return null;
        }

        if (artAssetsByFileName.TryGetValue(fileName, out string? found))
        {
            return found;
        }

        return artAssetsByFileName.GetValueOrDefault(Path.GetFileNameWithoutExtension(fileName));
    }

    private static string? ResolveItem(string key, UafRulesetProfile profile)
    {
        string clean = UafTextParser.DisplayName(key);
        if (profile.KnownItemsByKey.TryGetValue(key, out string? found)
            || profile.KnownItemsByKey.TryGetValue(clean, out found)
            || profile.KnownItemsByKey.TryGetValue(UafTextParser.ToDefinitionId(key, "item"), out found)
            || profile.KnownItemsByKey.TryGetValue(UafTextParser.ToDefinitionId(clean, "item"), out found))
        {
            return found;
        }

        return null;
    }

    private static string? ResolveMonster(string key, UafRulesetProfile profile)
    {
        string clean = UafTextParser.DisplayName(key);
        if (profile.KnownMonstersByKey.TryGetValue(key, out string? found)
            || profile.KnownMonstersByKey.TryGetValue(clean, out found)
            || profile.KnownMonstersByKey.TryGetValue(UafTextParser.ToDefinitionId(key, "monster"), out found)
            || profile.KnownMonstersByKey.TryGetValue(UafTextParser.ToDefinitionId(clean, "monster"), out found))
        {
            return found;
        }

        return null;
    }

    private static string NormalizeFacing(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "n" or "north" => "north",
        "e" or "east" => "east",
        "s" or "south" => "south",
        "w" or "west" => "west",
        _ => "north",
    };

    private static bool IsTruthy(string value) =>
        value.Equals("true", StringComparison.OrdinalIgnoreCase)
        || value.Equals("yes", StringComparison.OrdinalIgnoreCase)
        || value == "1";

    private static string ToDisplayTitle(string id) =>
        string.Join(' ', id.Split(['-', '_'], StringSplitOptions.RemoveEmptyEntries)
            .Select(word => char.ToUpperInvariant(word[0]) + word[1..]));

    private static string EnsureUnique(string candidate, HashSet<string> used)
    {
        if (used.Add(candidate))
        {
            return candidate;
        }

        for (int suffix = 2; ; suffix++)
        {
            string next = $"{candidate}_{suffix}";
            if (used.Add(next))
            {
                return next;
            }
        }
    }

    private static string Truncate(string text, int maxLength)
    {
        string oneLine = text.Replace('\n', ' ').Trim();
        return oneLine.Length <= maxLength ? oneLine : oneLine[..maxLength] + "...";
    }

    private static void WriteJson(string root, string relativePath, JsonNode node)
    {
        WriteText(root, relativePath, node.ToJsonString(ModuleJsonOptions) + "\n");
    }

    private static void WriteText(string root, string relativePath, string content)
    {
        string full = Path.Combine(root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content.TrimStart('\r', '\n'), new UTF8Encoding(false));
    }

    private static void WriteBytes(string root, string relativePath, byte[] bytes)
    {
        string full = Path.Combine(root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, bytes);
    }
}
