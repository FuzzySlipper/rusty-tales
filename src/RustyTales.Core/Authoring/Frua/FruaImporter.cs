using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using RustyTales.Core.Authoring.Uaf;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Modules;

namespace RustyTales.Core.Authoring.Frua;

/// <summary>
/// Stage 2 importer converting a binary FRUA (<c>.DSN</c>) directory directly into
/// validated Rusty Tales modules (<c>&lt;id&gt;-rules</c> or <c>&lt;id&gt;-ext</c>,
/// <c>&lt;id&gt;-art</c>, and <c>&lt;id&gt;</c>) plus <c>conversion-report.json</c>.
/// </summary>
public static class FruaImporter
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

    public static FruaConversionReport Import(FruaImportOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        string sourceDir = Path.GetFullPath(options.SourceDirectory);
        if (!Directory.Exists(sourceDir))
        {
            throw new DirectoryNotFoundException($"FRUA source directory does not exist: '{sourceDir}'.");
        }

        string outputDir = Path.GetFullPath(options.OutputDirectory);
        if (Directory.Exists(outputDir) && Directory.EnumerateFileSystemEntries(outputDir).Any() && !options.Overwrite)
        {
            throw new IOException($"Output directory '{outputDir}' is not empty. Pass --overwrite to replace existing files.");
        }

        Directory.CreateDirectory(outputDir);

        List<string> warnings = [];
        List<FruaTodoItem> todos = [];

        // Detect CKIT.EXE binary hacks and UA-Shell patch files early.
        List<FruaTodoItem> ckitHacks = FruaDatabaseParser.DetectCkitHacks(sourceDir);
        todos.AddRange(ckitHacks);

        // Read optional GAME001.DAT / GAME.DAT header.
        FruaGameHeader? gameHeader = ReadGameHeader(sourceDir);
        string dirName = Path.GetFileName(Path.TrimEndingDirectorySeparator(sourceDir));
        string rawIdBase = dirName.EndsWith(".dsn", StringComparison.OrdinalIgnoreCase) ? dirName[..^4] : dirName;

        string campaignId = !string.IsNullOrWhiteSpace(options.ModuleId)
            ? options.ModuleId.Trim()
            : UafTextParser.ToModuleId(gameHeader?.Title ?? rawIdBase, "frua-module");

        if (!ModuleIds.IsValid(campaignId))
        {
            throw new ArgumentException($"'{campaignId}' is not a valid module ID. Use {ModuleIds.FormatDescription}.");
        }

        string title = !string.IsNullOrWhiteSpace(options.Title)
            ? options.Title.Trim()
            : gameHeader?.Title ?? ToDisplayTitle(campaignId);

        bool usesBase = !string.IsNullOrWhiteSpace(options.BaseRuleset);
        string? baseRulesetId = usesBase ? options.BaseRuleset!.Trim() : null;
        string rulesModuleId = usesBase ? $"{campaignId}-ext" : $"{campaignId}-rules";
        string artModuleId = $"{campaignId}-art";

        RuleSet? baseRuleset = usesBase ? LoadBaseRuleset(baseRulesetId!, options.SearchDirectories, warnings) : null;
        UafRulesetProfile profile = UafDatabaseConverter.BuildProfile(rulesModuleId, baseRulesetId, baseRuleset);

        // 1. Parse and join ITEMS.DAT (16-byte class table) with ITEM.DAT (18-byte instances), plus MONST*.DAT.
        List<FruaItemRecord> rawItems = DiscoverAndParseItems(sourceDir, warnings);
        List<FruaMonsterRecord> rawMonsters = DiscoverAndParseMonsters(sourceDir);

        // 2. Parse authentic GEO###.DAT containers (header, MAP cells, embedded ENCR events & STRG strings).
        List<FruaGeoLevel> geoLevels = DiscoverAndParseGeoLevels(sourceDir, warnings);

        Dictionary<int, Dictionary<int, string>> stringsByLevel = [];
        Dictionary<int, List<FruaEventRecord>> eventsByLevel = [];
        HashSet<byte> referencedBackdropIds = [];

        foreach (FruaGeoLevel level in geoLevels)
        {
            stringsByLevel[level.LevelNumber] = new Dictionary<int, string>(level.EmbeddedStrings);
            eventsByLevel[level.LevelNumber] = [.. level.EmbeddedEvents];

            if (!level.IsOverland)
            {
                foreach (FruaGeoCell cell in level.Cells)
                {
                    if (cell.BackdropSlot < level.BackdropSlots.Length)
                    {
                        byte artId = level.BackdropSlots[cell.BackdropSlot];
                        if (artId > 0 && artId < 255)
                        {
                            referencedBackdropIds.Add(artId);
                        }
                    }
                }
            }
        }

        Dictionary<int, string> itemRefByIndex = [];
        Dictionary<int, string> monsterRefByIndex = [];
        Dictionary<string, ushort> monsterIconIds = new(StringComparer.Ordinal);

        string modulesRoot = Path.Combine(outputDir, "modules");
        string rulesDir = Path.Combine(modulesRoot, rulesModuleId);
        string artDir = Path.Combine(modulesRoot, artModuleId);
        string campaignDir = Path.Combine(modulesRoot, campaignId);

        if (options.Overwrite)
        {
            foreach (string dir in new[]
            {
                Path.Combine(modulesRoot, $"{campaignId}-rules"),
                Path.Combine(modulesRoot, $"{campaignId}-ext"),
                artDir,
                campaignDir,
            })
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, recursive: true);
                }
            }

            string staleReport = Path.Combine(outputDir, "conversion-report.json");
            if (File.Exists(staleReport))
            {
                File.Delete(staleReport);
            }
        }

        (int itemsCount, int itemOverrides, int monstersCount, int monsterOverrides) = WriteRulesModule(
            rulesDir,
            rulesModuleId,
            baseRulesetId,
            title,
            profile,
            rawItems,
            rawMonsters,
            itemRefByIndex,
            monsterRefByIndex,
            monsterIconIds);

        // 3. Extract and convert .DAX / .TLB / loose art files into 8-bit RGBA PNGs (plus backdrop placeholders).
        (Dictionary<int, string> pictureById, Dictionary<int, string> figureById, Dictionary<byte, string> backdropById, int assetCount) = WriteArtModule(
            sourceDir,
            artDir,
            artModuleId,
            title,
            referencedBackdropIds,
            warnings);

        // 4. Write campaign module.
        CampaignSummary summary = WriteCampaignModule(
            campaignDir,
            campaignId,
            rulesModuleId,
            baseRulesetId,
            artModuleId,
            title,
            gameHeader,
            profile,
            geoLevels,
            stringsByLevel,
            eventsByLevel,
            itemRefByIndex,
            monsterRefByIndex,
            monsterIconIds,
            pictureById,
            figureById,
            backdropById,
            warnings,
            todos);

        // 5. Run Core ModuleLoader validation + ModuleGraph structural verification.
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

        FruaImportCounts counts = new(
            Areas: summary.AreasCount,
            Events: summary.EventsCount,
            Encounters: summary.EncountersCount,
            LootTables: summary.LootTablesCount,
            Items: itemsCount,
            ItemOverrides: itemOverrides,
            Monsters: monstersCount,
            MonsterOverrides: monsterOverrides,
            Variables: summary.VariablesCount,
            Npcs: summary.NpcsCount,
            Assets: assetCount,
            Figures: summary.FiguresCount,
            CkitHacks: ckitHacks.Count);

        FruaConversionReport report = new(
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

        File.WriteAllText(
            Path.Combine(outputDir, "conversion-report.json"),
            JsonSerializer.Serialize(report, CoreCamelIndentedJsonContext.Default.FruaConversionReport),
            new UTF8Encoding(false));

        return report;
    }

    private static FruaGameHeader? ReadGameHeader(string sourceDir)
    {
        foreach (string file in EnumerateDatFiles(sourceDir))
        {
            string name = Path.GetFileName(file);
            if (name.Equals("GAME001.DAT", StringComparison.OrdinalIgnoreCase)
                || name.Equals("GAME.DAT", StringComparison.OrdinalIgnoreCase))
            {
                return FruaDatabaseParser.TryParseGameHeader(File.ReadAllBytes(file));
            }
        }

        return null;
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

        warnings.Add($"Base ruleset '{baseRulesetId}' was not found in search directories; falling back to default Gold Box references.");
        return null;
    }

    private static IEnumerable<string> EnumerateDatFiles(string sourceDir) =>
        Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories)
            .Where(p => Path.GetExtension(p).Equals(".dat", StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Explicitly separates 16-byte <c>ITEMS.DAT</c> class records from 18-byte <c>ITEM.DAT</c>
    /// instance records, then joins both tables before emitting item definitions.
    /// </summary>
    private static List<FruaItemRecord> DiscoverAndParseItems(string sourceDir, List<string> warnings)
    {
        Dictionary<int, FruaItemClassRecord> itemClasses = [];
        List<(string RelPath, List<FruaItemInstanceRecord> Instances)> instanceTables = [];

        foreach (string file in EnumerateDatFiles(sourceDir))
        {
            string name = Path.GetFileName(file);
            string rel = Path.GetRelativePath(sourceDir, file);

            if (name.Equals("ITEMS.DAT", StringComparison.OrdinalIgnoreCase))
            {
                byte[] bytes = File.ReadAllBytes(file);
                if (bytes.Length % FruaDatabaseParser.ItemClassRecordSize != 0)
                {
                    warnings.Add($"'{rel}' length ({bytes.Length}) is not a multiple of 16-byte ITEMS.DAT class records; trailing bytes ignored.");
                }

                foreach ((int idx, FruaItemClassRecord cls) in FruaDatabaseParser.ParseItemClasses(bytes))
                {
                    itemClasses[idx] = cls;
                }
            }
            else if (name.Equals("ITEM.DAT", StringComparison.OrdinalIgnoreCase))
            {
                byte[] bytes = File.ReadAllBytes(file);
                if (bytes.Length % FruaDatabaseParser.ItemInstanceRecordSize != 0)
                {
                    warnings.Add($"'{rel}' length ({bytes.Length}) is not a multiple of 18-byte ITEM.DAT instance records; trailing bytes ignored.");
                }

                instanceTables.Add((rel, FruaDatabaseParser.ParseItemInstances(bytes)));
            }
        }

        if (instanceTables.Count == 0)
        {
            if (itemClasses.Count > 0)
            {
                warnings.Add("Found ITEMS.DAT item-class table without ITEM.DAT instance records; no concrete items were emitted.");
            }

            return [];
        }

        Dictionary<int, string> vocab = FruaDatabaseParser.LoadVocabulary(sourceDir);
        List<FruaItemRecord> joined = [];
        foreach ((string relPath, List<FruaItemInstanceRecord> instances) in instanceTables)
        {
            joined.AddRange(FruaDatabaseParser.JoinItems(instances, itemClasses, vocab, relPath));
        }

        return joined;
    }

    private static List<FruaMonsterRecord> DiscoverAndParseMonsters(string sourceDir)
    {
        List<FruaMonsterRecord> monsters = [];
        foreach (string file in EnumerateDatFiles(sourceDir))
        {
            string name = Path.GetFileName(file);
            if (name.StartsWith("MONST", StringComparison.OrdinalIgnoreCase))
            {
                int idx = FruaGeoParser.ExtractTrailingNumber(name, monsters.Count + 1);
                monsters.AddRange(FruaDatabaseParser.ParseMonsters(File.ReadAllBytes(file), idx, Path.GetRelativePath(sourceDir, file)));
            }
        }

        return monsters;
    }

    private static List<FruaGeoLevel> DiscoverAndParseGeoLevels(string sourceDir, List<string> warnings)
    {
        List<FruaGeoLevel> levels = [];
        foreach (string file in EnumerateDatFiles(sourceDir))
        {
            string name = Path.GetFileName(file);
            if (!name.StartsWith("GEO", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            int levelNum = FruaGeoParser.ExtractTrailingNumber(name, levels.Count + 1);
            try
            {
                levels.Add(FruaGeoParser.Parse(File.ReadAllBytes(file), levelNum, Path.GetRelativePath(sourceDir, file)));
            }
            catch (InvalidDataException ex)
            {
                warnings.Add(ex.Message);
            }
        }

        return levels.OrderBy(l => l.LevelNumber).ToList();
    }

    private static (int Items, int ItemOverrides, int Monsters, int MonsterOverrides) WriteRulesModule(
        string rulesDir,
        string rulesModuleId,
        string? baseRulesetId,
        string title,
        UafRulesetProfile profile,
        List<FruaItemRecord> rawItems,
        List<FruaMonsterRecord> rawMonsters,
        Dictionary<int, string> itemRefByIndex,
        Dictionary<int, string> monsterRefByIndex,
        Dictionary<string, ushort> monsterIconIds)
    {
        Directory.CreateDirectory(rulesDir);

        JsonArray requires = [];
        if (!string.IsNullOrWhiteSpace(baseRulesetId))
        {
            requires.Add((JsonNode?)new JsonObject { ["id"] = baseRulesetId, ["version"] = "^0.1.0" });
        }

        WriteJson(rulesDir, ManifestReader.FileName, new JsonObject
        {
            ["format"] = 1,
            ["id"] = rulesModuleId,
            ["kind"] = string.IsNullOrWhiteSpace(baseRulesetId) ? "ruleset" : "extension",
            ["version"] = "0.1.0",
            ["title"] = string.IsNullOrWhiteSpace(baseRulesetId) ? $"{title} Ruleset" : $"{title} Rules Extension",
            ["requires"] = requires,
            ["provenance"] = "Converted from a FRUA (.DSN) binary design by `tales import frua`. Verify original module licence before redistribution.",
        });
        WriteText(rulesDir, BundleExclusions.FileName, BundleExclusions.Standard);
        WriteText(rulesDir, "PROVENANCE.md", $"""
            # Provenance: {rulesModuleId}

            Generated directly from binary FRUA (`.DSN`) database files by `tales import frua`.
            Check `conversion-report.json` for any detected `CKIT.EXE` binary hacks or unmapped opcodes.
            """);

        if (!profile.UsesBaseRuleset)
        {
            WriteJson(rulesDir, "stats.json", UafDatabaseConverter.BuildStandaloneCoreDefinitions(["fighter"]));
            WriteJson(rulesDir, "races.json", new JsonArray
            {
                (JsonNode?)new JsonObject { ["type"] = "race", ["id"] = "human", ["name"] = "Human" },
            });
            WriteJson(rulesDir, "classes.json", new JsonArray
            {
                (JsonNode?)UafDatabaseConverter.BuildFallbackFighterClass(profile),
            });
            profile.KnownRacesByKey["human"] = $"{rulesModuleId}:human";
            profile.KnownClassesByKey["fighter"] = $"{rulesModuleId}:fighter";
        }

        // Convert joined ITEM.DAT + ITEMS.DAT records (emitting `patch` for exact base matches
        // and `extends` for magical/custom variants of base items).
        JsonArray itemsJson = [];
        JsonArray patchesJson = [];
        HashSet<string> usedItemIds = new(StringComparer.Ordinal);
        HashSet<string> usedPatchIds = new(StringComparer.Ordinal);
        HashSet<string> patchedTargets = new(StringComparer.Ordinal);
        int itemsCount = 0;
        int itemOverrides = 0;

        foreach (FruaItemRecord rec in rawItems)
        {
            string? exactBase = ResolveExactBaseMatch(rec.Name, profile.KnownItemsByKey, profile.UsesBaseRuleset);

            if (exactBase is not null && profile.UsesBaseRuleset && patchedTargets.Add(exactBase))
            {
                string patchId = EnsureUnique($"patch_item_{UafTextParser.ToDefinitionId(rec.Name, "item")}", usedPatchIds);
                JsonObject setFields = BuildItemFields(rec, profile, forPatch: true);
                patchesJson.Add((JsonNode?)new JsonObject
                {
                    ["type"] = "patch",
                    ["id"] = patchId,
                    ["target_type"] = "item",
                    ["target"] = exactBase,
                    ["set"] = setFields,
                });
                itemRefByIndex[rec.Index] = exactBase;
                itemOverrides++;
                continue;
            }

            string? extendsBase = ResolveExtendsBaseMatch(rec.BaseNameHint, rec.Name, profile.KnownItemsByKey, profile.UsesBaseRuleset);
            string localId = EnsureUnique(UafTextParser.ToDefinitionId(rec.Name, "item"), usedItemIds);
            JsonObject itemObj = BuildItemFields(rec, profile, forPatch: false);
            itemObj["type"] = "item";
            itemObj["id"] = localId;

            if (extendsBase is not null && profile.UsesBaseRuleset)
            {
                itemObj["extends"] = extendsBase;
                itemOverrides++;
            }

            itemsJson.Add((JsonNode?)itemObj);
            string qualified = profile.QualifyInContent(localId);
            itemRefByIndex[rec.Index] = qualified;
            profile.KnownItemsByKey.TryAdd(localId, qualified);
            profile.KnownItemsByKey.TryAdd(rec.Name, qualified);
            itemsCount++;
        }

        // Convert monsters (emitting `patch` for exact base matches and `extends` for named variants).
        JsonArray monstersJson = [];
        HashSet<string> usedMonsterIds = new(StringComparer.Ordinal);
        int monstersCount = 0;
        int monsterOverrides = 0;

        foreach (FruaMonsterRecord rec in rawMonsters)
        {
            string? exactBase = ResolveExactBaseMatch(rec.Name, profile.KnownMonstersByKey, profile.UsesBaseRuleset);

            if (exactBase is not null && profile.UsesBaseRuleset && patchedTargets.Add(exactBase))
            {
                string patchId = EnsureUnique($"patch_monster_{UafTextParser.ToDefinitionId(rec.Name, "monster")}", usedPatchIds);
                JsonObject setFields = BuildMonsterFields(rec, profile, forPatch: true);
                patchesJson.Add((JsonNode?)new JsonObject
                {
                    ["type"] = "patch",
                    ["id"] = patchId,
                    ["target_type"] = "monster",
                    ["target"] = exactBase,
                    ["set"] = setFields,
                });
                monsterRefByIndex[rec.Index] = exactBase;
                if (rec.IconId > 0)
                {
                    monsterIconIds[exactBase] = rec.IconId;
                }

                monsterOverrides++;
                continue;
            }

            string? extendsBase = DeriveMonsterBaseMatch(rec.Name, profile.KnownMonstersByKey, profile.UsesBaseRuleset);
            string localId = EnsureUnique(UafTextParser.ToDefinitionId(rec.Name, "monster"), usedMonsterIds);
            JsonObject monObj = BuildMonsterFields(rec, profile, forPatch: false);
            monObj["type"] = "monster";
            monObj["id"] = localId;

            if (extendsBase is not null && profile.UsesBaseRuleset)
            {
                monObj["extends"] = extendsBase;
                monsterOverrides++;
            }

            monstersJson.Add((JsonNode?)monObj);
            string qualified = profile.QualifyInContent(localId);
            monsterRefByIndex[rec.Index] = qualified;
            profile.KnownMonstersByKey.TryAdd(localId, qualified);
            profile.KnownMonstersByKey.TryAdd(rec.Name, qualified);
            if (rec.IconId > 0)
            {
                monsterIconIds[qualified] = rec.IconId;
            }

            monstersCount++;
        }

        if (!profile.UsesBaseRuleset && monstersJson.Count == 0)
        {
            monstersJson.Add((JsonNode?)new JsonObject
            {
                ["type"] = "monster",
                ["id"] = "dungeon_foe",
                ["name"] = "Dungeon Foe",
                ["class"] = "fighter",
                ["level"] = 1,
                ["tracks"] = new JsonObject { ["hit_points"] = "1d8" },
                ["stats"] = new JsonObject { ["ac"] = "7", ["thac0"] = "19", ["movement"] = "120" },
                ["actions"] = new JsonArray
                {
                    (JsonNode?)new JsonObject { ["action"] = "monster_attack", ["name"] = "attack", ["damage"] = "1d6" },
                    (JsonNode?)new JsonObject { ["action"] = "close" },
                },
                ["xp"] = 25,
            });
            string q = profile.QualifyInContent("dungeon_foe");
            profile.KnownMonstersByKey["dungeon_foe"] = q;
        }

        if (itemsJson.Count > 0)
        {
            WriteJson(rulesDir, "items.json", itemsJson);
        }

        if (monstersJson.Count > 0)
        {
            WriteJson(rulesDir, "monsters.json", monstersJson);
        }

        if (patchesJson.Count > 0)
        {
            WriteJson(rulesDir, "patches.json", patchesJson);
        }

        return (itemsCount, itemOverrides, monstersCount, monsterOverrides);
    }

    private static JsonObject BuildItemFields(FruaItemRecord rec, UafRulesetProfile profile, bool forPatch)
    {
        string kind = rec.IsWeapon
            ? "weapon"
            : rec.IsScroll || rec.Usable
                ? "consumable"
                : rec.LocationCode switch
                {
                    0 => "weapon",
                    1 => "shield",
                    2 or 6 => "armour",
                    4 => "helm",
                    7 => "cloak",
                    8 => "boots",
                    9 => "ring",
                    10 => "ammunition",
                    _ => "gear",
                };

        // FRUA ITEM.DAT stores prices in platinum pieces (1 pp = 5 gp).
        // When the target ruleset uses platinum, keep raw pp; otherwise convert to gold (* 5).
        string currencyLocal = profile.Currency.Contains(':') ? profile.Currency.Split(':')[^1] : profile.Currency;
        bool currencyIsPlatinum = currencyLocal.Equals("platinum", StringComparison.OrdinalIgnoreCase)
            || currencyLocal.Equals("pp", StringComparison.OrdinalIgnoreCase);
        int cost = currencyIsPlatinum ? Math.Max(0, rec.PricePlatinum) : Math.Max(0, rec.PricePlatinum * 5);

        JsonObject obj = new()
        {
            ["name"] = rec.Name,
            ["cost"] = cost,
            ["weight"] = rec.Weight == decimal.Truncate(rec.Weight)
                ? JsonValue.Create((int)rec.Weight)
                : JsonValue.Create(rec.Weight),
        };

        if (!forPatch)
        {
            obj["kind"] = kind;
            obj["currency"] = FormatRulesetRef(profile.Currency, profile);
        }

        if (!string.IsNullOrWhiteSpace(rec.UnknownName) && !rec.UnknownName.Equals(rec.Name, StringComparison.OrdinalIgnoreCase))
        {
            obj["unknown_name"] = rec.UnknownName;
        }

        if (rec.Cursed)
        {
            obj["cursed"] = true;
        }

        if ((kind == "weapon" || kind == "ammunition") && rec.DamageCount > 0 && rec.DamageSides > 0)
        {
            string small = FormatDice(rec.DamageCount, rec.DamageSides, rec.DamageBonus);
            string large = rec.LargeCount > 0 && rec.LargeSides > 0
                ? FormatDice(rec.LargeCount, rec.LargeSides, rec.LargeBonus)
                : small;
            string dmg = large != small && profile.DerivedStats.Contains("size")
                ? $"if target.size == 'large' then {large} else {small}"
                : small;
            obj["parameters"] = new JsonObject { ["damage"] = dmg };
        }

        JsonArray modifiers = [];
        if (rec.AttackBonus != 0)
        {
            modifiers.Add((JsonNode?)new JsonObject
            {
                ["check"] = FormatRulesetRef(profile.AttackCheck, profile),
                ["value"] = rec.AttackBonus.ToString(CultureInfo.InvariantCulture),
            });
        }

        // Descending AC convention: positive AcBonus improves (lowers) AC; negative cursed bonus worsens (raises) AC.
        int acDelta = 0;
        if (rec.AcBase > 0 && rec.AcBase < 10)
        {
            acDelta -= (10 - rec.AcBase);
        }

        if (rec.AcBonus != 0)
        {
            acDelta -= rec.AcBonus;
        }

        if (acDelta != 0 && profile.DerivedStats.Contains("ac"))
        {
            modifiers.Add((JsonNode?)new JsonObject
            {
                ["stat"] = "ac",
                ["value"] = acDelta.ToString(CultureInfo.InvariantCulture),
            });
        }

        if (modifiers.Count > 0)
        {
            obj["modifiers"] = modifiers;
        }

        // Only emit healing `use` for items whose FRUA spell/effect code or name actually heals.
        string? healAmount = ResolveHealingAmount(rec);
        if (healAmount is not null)
        {
            obj["use"] = new JsonObject
            {
                ["operations"] = new JsonArray
                {
                    (JsonNode?)new JsonObject
                    {
                        ["op"] = "heal",
                        ["track"] = FormatRulesetRef(profile.HitPointsTrack, profile),
                        ["amount"] = healAmount,
                    },
                },
            };
            if (rec.Charges > 0)
            {
                obj["charges"] = (int)rec.Charges;
            }
        }

        return obj;
    }

    private static string? ResolveHealingAmount(FruaItemRecord rec)
    {
        // Known FRUA healing spell/effect codes:
        //   2 / 97 = Cure Light Wounds (1d8)
        //   57     = Cure Serious Wounds (2d8 + 1)
        //   70     = Cure Critical Wounds (3d8 + 3)
        //   35     = Heal (6d8)
        //   130    = Potion of Healing (2d4 + 2)
        //   136    = Potion of Extra Healing (3d8 + 3)
        if (rec.SpecialCode == 0 && rec.MagicEffectCode > 0)
        {
            return rec.MagicEffectCode switch
            {
                2 or 97 => "1d8",
                57 => "2d8 + 1",
                70 or 136 => "3d8 + 3",
                35 => "6d8",
                130 => "2d4 + 2",
                _ => null,
            };
        }

        if (rec.Usable && (rec.Name.Contains("Extra Healing", StringComparison.OrdinalIgnoreCase)))
        {
            return "3d8 + 3";
        }

        if (rec.Usable && (rec.Name.Contains("Healing", StringComparison.OrdinalIgnoreCase)
            || rec.Name.Contains("Elixir", StringComparison.OrdinalIgnoreCase)))
        {
            return "2d4 + 2";
        }

        return null;
    }

    private static JsonObject BuildMonsterFields(FruaMonsterRecord rec, UafRulesetProfile profile, bool forPatch)
    {
        int level = Math.Max(1, rec.HdAsHitPoints ? Math.Max(1, rec.HitDiceCount / 4) : (int)rec.HitDiceCount);
        string hpExpr = rec.HdAsHitPoints
            ? Math.Max(1, rec.HitDiceCount + rec.HitDiceBonus).ToString(CultureInfo.InvariantCulture)
            : FormatDice(rec.HitDiceCount, 8, rec.HitDiceBonus);

        JsonObject stats = [];
        if (profile.DerivedStats.Contains("ac"))
        {
            stats["ac"] = rec.ArmorClass.ToString(CultureInfo.InvariantCulture);
        }

        if (profile.DerivedStats.Contains("thac0"))
        {
            stats["thac0"] = rec.Thac0.ToString(CultureInfo.InvariantCulture);
        }

        if (profile.DerivedStats.Contains("movement"))
        {
            stats["movement"] = (rec.Movement * 10).ToString(CultureInfo.InvariantCulture);
        }

        if (profile.DerivedStats.Contains("size"))
        {
            stats["size"] = rec.SizeCode switch
            {
                >= 4 => "'large'",
                1 => "'small'",
                _ => "'medium'",
            };
        }

        if (rec.Undead && profile.DerivedStats.Contains("undead"))
        {
            stats["undead"] = "true";
        }

        JsonArray actions = [];
        string atkRef = FormatRulesetRef(profile.MonsterAttackAction, profile);
        foreach (FruaMonsterAttack atk in rec.Attacks)
        {
            actions.Add((JsonNode?)new JsonObject
            {
                ["action"] = atkRef,
                ["name"] = atk.Verb,
                ["damage"] = FormatDice(atk.Count, atk.Sides, atk.Bonus),
            });
        }

        if (actions.Count == 0)
        {
            actions.Add((JsonNode?)new JsonObject
            {
                ["action"] = atkRef,
                ["name"] = "attack",
                ["damage"] = "1d6",
            });
        }

        if (profile.MonsterCloseAction is not null)
        {
            actions.Add((JsonNode?)new JsonObject { ["action"] = FormatRulesetRef(profile.MonsterCloseAction, profile) });
        }

        JsonObject obj = new()
        {
            ["name"] = rec.Name,
            ["level"] = level,
            ["tracks"] = new JsonObject
            {
                [FormatRulesetRef(profile.HitPointsTrack, profile)] = hpExpr,
            },
            ["stats"] = stats,
            ["actions"] = actions,
            ["xp"] = Math.Max(0, rec.XpValue),
        };

        if (!forPatch)
        {
            obj["class"] = FormatClassRef(profile.DefaultClass, profile);
        }

        if (rec.Undead)
        {
            obj["tags"] = new JsonArray("undead");
        }

        IReadOnlyList<string> immunities = FruaDatabaseParser.DecodeImmunities(rec.ImmunityMask);
        if (immunities.Count > 0)
        {
            JsonArray mods = [];
            foreach (string dmgType in immunities)
            {
                mods.Add((JsonNode?)new JsonObject
                {
                    ["damage_type"] = dmgType,
                    ["multiplier"] = "0",
                });
            }

            obj["modifiers"] = mods;
        }

        return obj;
    }

    private static (Dictionary<int, string> PictureById, Dictionary<int, string> FigureById, Dictionary<byte, string> BackdropById, int AssetCount) WriteArtModule(
        string sourceDir,
        string artDir,
        string artModuleId,
        string title,
        HashSet<byte> referencedBackdropIds,
        List<string> warnings)
    {
        Directory.CreateDirectory(artDir);

        WriteJson(artDir, ManifestReader.FileName, new JsonObject
        {
            ["format"] = 1,
            ["id"] = artModuleId,
            ["kind"] = "assets",
            ["version"] = "0.1.0",
            ["title"] = $"{title} Art",
            ["requires"] = new JsonArray(),
            ["provenance"] = "Decoded FRUA .DAX/.TLB EGA/VGA art and fallback textures from `tales import frua`.",
        });
        WriteText(artDir, BundleExclusions.FileName, BundleExclusions.Standard);
        WriteText(artDir, "PROVENANCE.md", $"""
            # Provenance: {artModuleId}

            Decoded 8-bit RGBA PNG assets extracted from FRUA `.DAX` / `.TLB` binary archives
            (plus fallback wall/hero/foe textures) by `tales import frua`.
            """);

        WriteBytes(artDir, "walls/stone.png", StarterPng.WallSet(
            wall: new(86, 82, 98),
            mortar: new(40, 38, 50),
            door: new(122, 82, 46),
            trim: new(202, 178, 124),
            floor: new(58, 56, 66),
            ceiling: new(34, 34, 44)));
        WriteBytes(artDir, "sprites/hero.png", StarterPng.Sprite(new(80, 140, 210), new(44, 78, 124), new(230, 206, 134), humanoid: true));
        WriteBytes(artDir, "sprites/foe.png", StarterPng.Sprite(new(168, 76, 70), new(100, 42, 40), new(224, 198, 130), humanoid: false));
        WriteBytes(artDir, "icons/hero.png", StarterPng.Icon(new(80, 140, 210), new(230, 206, 134)));
        WriteBytes(artDir, "icons/foe.png", StarterPng.Icon(new(168, 76, 70), new(224, 198, 130)));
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
            new JsonObject { ["type"] = "asset", ["id"] = "hero_icon", ["media"] = "image", ["file"] = "icons/hero.png", ["tags"] = new JsonArray("portrait") },
            new JsonObject { ["type"] = "asset", ["id"] = "foe_icon", ["media"] = "image", ["file"] = "icons/foe.png" },
            new JsonObject
            {
                ["type"] = "skin",
                ["id"] = "goldbox_frame",
                ["name"] = $"{title} Frame",
                ["colors"] = new JsonObject
                {
                    ["background"] = "#0c1222ee",
                    ["text"] = "#ece4d0",
                    ["muted"] = "#95a0b8",
                    ["accent"] = "#f0be4a",
                    ["border"] = "#4c5c7a",
                    ["button"] = "#18243c",
                    ["button_text"] = "#f5eedc",
                },
            },
        ];

        HashSet<string> usedAssetIds = new(["wall_set", "overland_tiles", "hero", "foe", "hero_icon", "foe_icon"], StringComparer.Ordinal);
        Dictionary<int, string> pictureById = [];
        Dictionary<int, string> figureById = [];
        Dictionary<byte, string> backdropById = [];

        foreach (string file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            string ext = Path.GetExtension(file).ToLowerInvariant();
            string stem = Path.GetFileNameWithoutExtension(file);

            if (ext is ".dax" or ".tlb")
            {
                byte[] bytes = File.ReadAllBytes(file);
                List<FruaBinaryBlock> blocks = ext == ".dax"
                    ? FruaBinaryContainers.ReadDax(bytes)
                    : FruaBinaryContainers.ReadTlb(bytes);

                bool fileHintsFigure = stem.Contains("cpic", StringComparison.OrdinalIgnoreCase)
                    || stem.Contains("icon", StringComparison.OrdinalIgnoreCase)
                    || stem.Contains("monst", StringComparison.OrdinalIgnoreCase)
                    || stem.Contains("spr", StringComparison.OrdinalIgnoreCase);

                foreach (FruaBinaryBlock block in blocks)
                {
                    if (!FruaBinaryContainers.TryDecodeGraphicBlock(block.Data, block.Id, out FruaDecodedImage? decoded) || decoded is null)
                    {
                        continue;
                    }

                    bool asFigure = decoded.Kind == "figure" || fileHintsFigure;
                    string prefix = UafTextParser.ToDefinitionId(stem, ext.TrimStart('.'));
                    string assetId = EnsureUnique($"{prefix}_{decoded.Id}", usedAssetIds);
                    string relPath = $"extracted/{assetId}.png";
                    WriteBytes(artDir, relPath, decoded.PngBytes);

                    JsonObject def = asFigure
                        ? new JsonObject
                        {
                            ["type"] = "asset",
                            ["id"] = assetId,
                            ["media"] = "sheet",
                            ["file"] = relPath,
                            ["frame_size"] = new JsonArray(decoded.Width, decoded.Height),
                            ["faces"] = "left",
                            ["height"] = 0.8,
                        }
                        : new JsonObject
                        {
                            ["type"] = "asset",
                            ["id"] = assetId,
                            ["media"] = "image",
                            ["file"] = relPath,
                        };

                    assets.Add((JsonNode?)def);
                    string qualified = $"{artModuleId}:{assetId}";
                    if (asFigure)
                    {
                        figureById.TryAdd(decoded.Id, qualified);
                    }

                    pictureById.TryAdd(decoded.Id, qualified);
                }
            }
            else if (ext is ".pcx" or ".bmp" or ".png")
            {
                if (!UafImageConverter.TryConvertToRgbaPng(file, out byte[] pngBytes, out int w, out int h, out string? error))
                {
                    warnings.Add($"Could not convert loose image '{Path.GetRelativePath(sourceDir, file)}': {error}");
                    continue;
                }

                string assetId = EnsureUnique(UafTextParser.ToDefinitionId(stem, "art"), usedAssetIds);
                string relPath = $"extracted/{assetId}.png";
                WriteBytes(artDir, relPath, pngBytes);
                bool asFigure = stem.StartsWith("cpic", StringComparison.OrdinalIgnoreCase)
                    || stem.StartsWith("icon", StringComparison.OrdinalIgnoreCase);

                assets.Add((JsonNode?)(asFigure
                    ? new JsonObject
                    {
                        ["type"] = "asset",
                        ["id"] = assetId,
                        ["media"] = "sheet",
                        ["file"] = relPath,
                        ["frame_size"] = new JsonArray(w, h),
                        ["faces"] = "left",
                        ["height"] = 0.8,
                    }
                    : new JsonObject
                    {
                        ["type"] = "asset",
                        ["id"] = assetId,
                        ["media"] = "image",
                        ["file"] = relPath,
                    }));

                int num = FruaGeoParser.ExtractTrailingNumber(stem, 0);
                string qualified = $"{artModuleId}:{assetId}";
                if (num > 0)
                {
                    if (asFigure) figureById.TryAdd(num, qualified);
                    pictureById.TryAdd(num, qualified);
                }
            }
        }

        // Emit backdrop image assets for GEO backdrop slot IDs so cell backdrop metadata is preserved.
        foreach (byte artId in referencedBackdropIds.OrderBy(id => id))
        {
            string assetId = EnsureUnique($"backdrop_{artId}", usedAssetIds);
            string relPath = $"backdrops/{assetId}.png";
            WriteBytes(artDir, relPath, BuildBackdropPlaceholderPng(artId));
            assets.Add((JsonNode?)new JsonObject
            {
                ["type"] = "asset",
                ["id"] = assetId,
                ["media"] = "image",
                ["file"] = relPath,
            });
            backdropById[artId] = $"{artModuleId}:{assetId}";
        }

        WriteJson(artDir, "assets.json", assets);
        return (pictureById, figureById, backdropById, assets.Count - 1);
    }

    private sealed record CampaignSummary(
        int AreasCount,
        int EventsCount,
        int EncountersCount,
        int LootTablesCount,
        int VariablesCount,
        int NpcsCount,
        int FiguresCount);

    private static CampaignSummary WriteCampaignModule(
        string campaignDir,
        string campaignId,
        string rulesModuleId,
        string? baseRulesetId,
        string artModuleId,
        string title,
        FruaGameHeader? gameHeader,
        UafRulesetProfile profile,
        List<FruaGeoLevel> geoLevels,
        Dictionary<int, Dictionary<int, string>> stringsByLevel,
        Dictionary<int, List<FruaEventRecord>> eventsByLevel,
        Dictionary<int, string> itemRefByIndex,
        Dictionary<int, string> monsterRefByIndex,
        Dictionary<string, ushort> monsterIconIds,
        Dictionary<int, string> pictureById,
        Dictionary<int, string> figureById,
        Dictionary<byte, string> backdropById,
        List<string> warnings,
        List<FruaTodoItem> todos)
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

        WriteJson(campaignDir, ManifestReader.FileName, new JsonObject
        {
            ["format"] = 1,
            ["id"] = campaignId,
            ["kind"] = "campaign",
            ["version"] = "0.1.0",
            ["title"] = title,
            ["requires"] = requires,
            ["provenance"] = "Converted from a FRUA (.DSN) binary design by `tales import frua`.",
        });
        WriteText(campaignDir, BundleExclusions.FileName, BundleExclusions.Standard);
        WriteText(campaignDir, "PROVENANCE.md", $"""
            # Provenance: {campaignId}

            Campaign converted directly from binary FRUA (`.DSN`) files by `tales import frua`.
            See `conversion-report.json` for counts, warnings, and any `CKIT.EXE` or opcode TODOs.
            """);

        Dictionary<int, string> areaIdByLevel = [];
        Dictionary<int, FruaGeoLevel> geoByLevel = [];
        HashSet<string> usedAreaIds = new(StringComparer.Ordinal);
        foreach (FruaGeoLevel level in geoLevels)
        {
            string candidate = UafTextParser.ToDefinitionId(level.Name, $"level_{level.LevelNumber}");
            string areaId = EnsureUnique(candidate, usedAreaIds);
            areaIdByLevel[level.LevelNumber] = areaId;
            geoByLevel[level.LevelNumber] = level;
        }

        if (areaIdByLevel.Count == 0)
        {
            areaIdByLevel[1] = "level_1";
        }

        // Index all embedded ENCR events by (levelNumber, eventIndex) -> Tales event ID.
        Dictionary<(int Level, int Index), string> eventIdLookup = [];
        Dictionary<(int Level, int Index), FruaEventRecord> eventRecordLookup = [];
        foreach ((int levelNum, List<FruaEventRecord> list) in eventsByLevel)
        {
            foreach (FruaEventRecord ev in list)
            {
                string id = $"l{levelNum}_ev{ev.EventIndex}";
                eventIdLookup[(levelNum, ev.EventIndex)] = id;
                eventRecordLookup[(levelNum, ev.EventIndex)] = ev;
            }
        }

        JsonArray npcs = [];
        HashSet<string> usedNpcIds = new(StringComparer.Ordinal);
        Dictionary<int, string> npcIdByIndex = [];
        string heroId = EnsureUnique("adventurer", usedNpcIds);
        npcs.Add((JsonNode?)BuildNpcDefinition(heroId, "Adventurer", hp: 18, gold: 100, profile));

        // Extra named entries generated by direct-coordinate teleporters/stairs.
        Dictionary<int, Dictionary<string, (int X, int Y, string Facing)>> extraEntriesByLevel = [];

        JsonArray eventsJson = [];
        JsonArray encountersJson = [];
        JsonArray lootTablesJson = [];
        Dictionary<string, JsonObject> variablesById = new(StringComparer.Ordinal);
        HashSet<string> usedEventIds = new(eventIdLookup.Values, StringComparer.Ordinal);
        HashSet<string> usedEncounterIds = new(StringComparer.Ordinal);
        HashSet<string> usedLootIds = new(StringComparer.Ordinal);

        foreach ((int levelNum, List<FruaEventRecord> list) in eventsByLevel.OrderBy(kv => kv.Key))
        {
            Dictionary<int, string> strings = stringsByLevel.GetValueOrDefault(levelNum) ?? [];
            foreach (FruaEventRecord ev in list.OrderBy(e => e.EventIndex))
            {
                string eventId = eventIdLookup[(levelNum, ev.EventIndex)];
                ConvertEventWithCondition(
                    eventId,
                    ev,
                    strings,
                    profile,
                    eventIdLookup,
                    areaIdByLevel,
                    geoByLevel,
                    extraEntriesByLevel,
                    itemRefByIndex,
                    monsterRefByIndex,
                    pictureById,
                    npcIdByIndex,
                    npcs,
                    usedNpcIds,
                    variablesById,
                    eventsJson,
                    usedEventIds,
                    encountersJson,
                    usedEncounterIds,
                    lootTablesJson,
                    usedLootIds,
                    warnings,
                    todos);
            }
        }

        JsonArray areasJson = [];
        bool needsOverlandTileset = false;
        foreach (FruaGeoLevel level in geoLevels)
        {
            string areaId = areaIdByLevel[level.LevelNumber];
            Dictionary<string, (int X, int Y, string Facing)>? extraEntries = extraEntriesByLevel.GetValueOrDefault(level.LevelNumber);
            JsonObject area = ConvertGeoArea(
                areaId,
                level,
                artModuleId,
                profile,
                eventIdLookup,
                eventRecordLookup,
                backdropById,
                extraEntries,
                out bool isOverland);
            if (isOverland)
            {
                needsOverlandTileset = true;
            }

            areasJson.Add((JsonNode?)area);
        }

        if (areasJson.Count == 0)
        {
            areasJson.Add((JsonNode?)new JsonObject
            {
                ["type"] = "area",
                ["id"] = "level_1",
                ["name"] = "Level 1",
                ["wall_set"] = $"{artModuleId}:wall_set",
                ["map"] = new JsonArray("+--+--+", "|     |", "+--+--+"),
                ["entries"] = new JsonObject
                {
                    ["start"] = new JsonObject { ["at"] = new JsonArray(0, 0), ["facing"] = "east" },
                },
            });
        }

        int startLevelNum = gameHeader?.StartLevel ?? geoLevels.FirstOrDefault()?.LevelNumber ?? 1;
        string startAreaId = areaIdByLevel.TryGetValue(startLevelNum, out string? foundStart)
            ? foundStart
            : areaIdByLevel.Values.First();
        string startEntryId = "start";
        if (gameHeader is not null && gameHeader.StartEntry > 1
            && geoByLevel.TryGetValue(startLevelNum, out FruaGeoLevel? startGeo))
        {
            string candidateEntry = $"entry_{gameHeader.StartEntry}";
            FruaEntryPoint? ep = startGeo.EntryPoints.FirstOrDefault(e => e.Index == gameHeader.StartEntry);
            if (ep is not null && ep.X >= 0 && ep.X < startGeo.Width && ep.Y >= 0 && ep.Y < startGeo.Height)
            {
                startEntryId = candidateEntry;
            }
        }

        JsonArray figures = [];
        HashSet<string> usedFigureIds = new(StringComparer.Ordinal);
        HashSet<string> coveredMonsters = new(StringComparer.Ordinal);

        foreach ((string qualifiedMonster, ushort iconId) in monsterIconIds)
        {
            if (!coveredMonsters.Add(qualifiedMonster))
            {
                continue;
            }

            string spriteRef = figureById.TryGetValue(iconId, out string? mapped)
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

        figures.Add((JsonNode?)new JsonObject
        {
            ["type"] = "figure",
            ["id"] = EnsureUnique("hero_figure", usedFigureIds),
            ["class"] = profile.DefaultClass,
            ["sprite"] = $"{artModuleId}:hero",
            ["icon"] = $"{artModuleId}:hero_icon",
        });

        JsonArray campaignDefs =
        [
            new JsonObject
            {
                ["type"] = "campaign",
                ["id"] = UafTextParser.ToDefinitionId(campaignId, "campaign"),
                ["name"] = title,
                ["start"] = new JsonObject
                {
                    ["area"] = startAreaId,
                    ["entry"] = startEntryId,
                },
                ["party"] = new JsonObject
                {
                    ["min"] = gameHeader?.PartyMin ?? 1,
                    ["max"] = gameHeader?.PartyMax ?? 6,
                },
                ["skin"] = $"{artModuleId}:goldbox_frame",
                ["starting_party"] = new JsonArray(heroId),
            },
        ];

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
        WriteJson(campaignDir, "areas.json", areasJson);
        if (eventsJson.Count > 0) WriteJson(campaignDir, "events.json", eventsJson);
        if (encountersJson.Count > 0) WriteJson(campaignDir, "encounters.json", encountersJson);
        if (lootTablesJson.Count > 0) WriteJson(campaignDir, "loot.json", lootTablesJson);
        if (variablesById.Count > 0)
        {
            JsonArray vArr = [];
            foreach (JsonObject v in variablesById.Values) vArr.Add((JsonNode?)v);
            WriteJson(campaignDir, "variables.json", vArr);
        }

        WriteJson(campaignDir, "npcs.json", npcs);
        WriteJson(campaignDir, "figures.json", figures);

        return new CampaignSummary(
            AreasCount: areasJson.Count,
            EventsCount: eventsJson.Count,
            EncountersCount: encountersJson.Count,
            LootTablesCount: lootTablesJson.Count,
            VariablesCount: variablesById.Count,
            NpcsCount: npcs.Count,
            FiguresCount: figures.Count);
    }

    private enum ResolvedEdge
    {
        Open = 0,
        Wall = 1,
        Door = 2,
        Secret = 3,
        OneWayPositive = 4, // East ('>') or South ('vv')
        OneWayNegative = 5, // West ('<') or North ('^^')
    }

    private static JsonObject ConvertGeoArea(
        string areaId,
        FruaGeoLevel level,
        string artModuleId,
        UafRulesetProfile profile,
        Dictionary<(int Level, int Index), string> eventIdLookup,
        Dictionary<(int Level, int Index), FruaEventRecord> eventRecordLookup,
        Dictionary<byte, string> backdropById,
        Dictionary<string, (int X, int Y, string Facing)>? extraEntries,
        out bool isOverland)
    {
        isOverland = level.IsOverland;
        JsonObject area = new()
        {
            ["type"] = "area",
            ["id"] = areaId,
            ["name"] = level.Name,
        };

        if (level.IsOverland)
        {
            area["view"] = "overhead";
            JsonArray layer = [];
            for (int y = 0; y < level.Height; y++)
            {
                StringBuilder row = new(level.Width);
                for (int x = 0; x < level.Width; x++)
                {
                    FruaGeoCell cell = level.Cells[y * level.Width + x];
                    row.Append((cell.NorthWall & 0x03) switch
                    {
                        1 => '+',
                        2 => '~',
                        3 => '#',
                        _ => '.',
                    });
                }

                layer.Add((JsonNode?)row.ToString());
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
            ResolvedEdge[,] horiz = new ResolvedEdge[level.Width, level.Height + 1];
            ResolvedEdge[,] vert = new ResolvedEdge[level.Width + 1, level.Height];
            JsonArray lockedDoors = [];
            HashSet<string> lockedKeys = new(StringComparer.Ordinal);

            FruaWallClassification[,] north = new FruaWallClassification[level.Width, level.Height];
            FruaWallClassification[,] east = new FruaWallClassification[level.Width, level.Height];
            FruaWallClassification[,] south = new FruaWallClassification[level.Width, level.Height];
            FruaWallClassification[,] west = new FruaWallClassification[level.Width, level.Height];

            foreach (FruaGeoCell cell in level.Cells)
            {
                north[cell.X, cell.Y] = FruaWallSetMetadata.ClassifyWall(cell.NorthWall, level.WallSlots);
                east[cell.X, cell.Y] = FruaWallSetMetadata.ClassifyWall(cell.EastWall, level.WallSlots);
                south[cell.X, cell.Y] = FruaWallSetMetadata.ClassifyWall(cell.SouthWall, level.WallSlots);
                west[cell.X, cell.Y] = FruaWallSetMetadata.ClassifyWall(cell.WestWall, level.WallSlots);
            }

            // Outer boundary edges (faithful to the boundary cells' own FRUA wall bytes).
            for (int x = 0; x < level.Width; x++)
            {
                horiz[x, 0] = ResolveBoundaryEdge(north[x, 0], x, 0, "north", lockedDoors, lockedKeys, profile);
                horiz[x, level.Height] = ResolveBoundaryEdge(south[x, level.Height - 1], x, level.Height - 1, "south", lockedDoors, lockedKeys, profile);
            }

            for (int y = 0; y < level.Height; y++)
            {
                vert[0, y] = ResolveBoundaryEdge(west[0, y], 0, y, "west", lockedDoors, lockedKeys, profile);
                vert[level.Width, y] = ResolveBoundaryEdge(east[level.Width - 1, y], level.Width - 1, y, "east", lockedDoors, lockedKeys, profile);
            }

            // Shared interior horizontal edges: (x, y).South vs (x, y+1).North.
            for (int y = 0; y < level.Height - 1; y++)
            {
                for (int x = 0; x < level.Width; x++)
                {
                    horiz[x, y + 1] = ResolveSharedEdge(
                        south[x, y],
                        north[x, y + 1],
                        x,
                        y,
                        "south",
                        lockedDoors,
                        lockedKeys,
                        profile);
                }
            }

            // Shared interior vertical edges: (x, y).East vs (x+1, y).West.
            for (int y = 0; y < level.Height; y++)
            {
                for (int x = 0; x < level.Width - 1; x++)
                {
                    vert[x + 1, y] = ResolveSharedEdge(
                        east[x, y],
                        west[x + 1, y],
                        x,
                        y,
                        "east",
                        lockedDoors,
                        lockedKeys,
                        profile);
                }
            }

            JsonArray rows = [];
            for (int y = 0; y <= level.Height; y++)
            {
                StringBuilder hLine = new(level.Width * 3 + 1);
                hLine.Append('+');
                for (int x = 0; x < level.Width; x++)
                {
                    hLine.Append(horiz[x, y] switch
                    {
                        ResolvedEdge.Wall => "--",
                        ResolvedEdge.Door => "DD",
                        ResolvedEdge.Secret => "SS",
                        ResolvedEdge.OneWayPositive => "vv",
                        ResolvedEdge.OneWayNegative => "^^",
                        _ => "  ",
                    });
                    hLine.Append('+');
                }

                rows.Add((JsonNode?)hLine.ToString());

                if (y < level.Height)
                {
                    StringBuilder vLine = new(level.Width * 3 + 1);
                    for (int x = 0; x <= level.Width; x++)
                    {
                        vLine.Append(vert[x, y] switch
                        {
                            ResolvedEdge.Wall => '|',
                            ResolvedEdge.Door => 'D',
                            ResolvedEdge.Secret => 'S',
                            ResolvedEdge.OneWayPositive => '>',
                            ResolvedEdge.OneWayNegative => '<',
                            _ => ' ',
                        });
                        if (x < level.Width)
                        {
                            vLine.Append("  ");
                        }
                    }

                    rows.Add((JsonNode?)vLine.ToString());
                }
            }

            area["map"] = rows;
            if (lockedDoors.Count > 0)
            {
                area["doors"] = lockedDoors;
            }
        }

        // Convert cell metadata (zones, backdrops, event triggers, once & facing flags).
        JsonArray cellsJson = [];
        foreach (FruaGeoCell cell in level.Cells)
        {
            JsonObject cellObj = new()
            {
                ["at"] = new JsonArray(cell.X, cell.Y),
            };
            bool hasAny = false;

            string zoneName = cell.Zone < level.ZoneNames.Count ? level.ZoneNames[cell.Zone] : "";
            if (!string.IsNullOrWhiteSpace(zoneName))
            {
                cellObj["zone"] = UafTextParser.ToDefinitionId(zoneName, $"zone_{cell.Zone + 1}");
                hasAny = true;
            }
            else if (cell.Zone > 0)
            {
                cellObj["zone"] = $"zone_{cell.Zone + 1}";
                hasAny = true;
            }

            if (!level.IsOverland && cell.BackdropSlot < level.BackdropSlots.Length)
            {
                byte artId = level.BackdropSlots[cell.BackdropSlot];
                if (artId > 0 && artId < 255 && backdropById.TryGetValue(artId, out string? backdropRef))
                {
                    cellObj["backdrop"] = backdropRef;
                    hasAny = true;
                }
            }

            if (cell.EventIndex > 0 && eventIdLookup.TryGetValue((level.LevelNumber, cell.EventIndex), out string? evId))
            {
                cellObj["event"] = evId;
                hasAny = true;
            }

            if (hasAny)
            {
                cellsJson.Add((JsonNode?)cellObj);
            }
        }

        if (cellsJson.Count > 0)
        {
            area["cells"] = cellsJson;
        }

        // Emit all valid entry points (start aliases entry 1, plus entry_1..entry_8).
        JsonObject entries = [];
        FruaEntryPoint firstEntry = level.EntryPoints.Count > 0
            ? level.EntryPoints[0]
            : new FruaEntryPoint(1, 0, 0, "north");
        int startX = Math.Clamp(firstEntry.X, 0, Math.Max(0, level.Width - 1));
        int startY = Math.Clamp(firstEntry.Y, 0, Math.Max(0, level.Height - 1));
        entries["start"] = new JsonObject
        {
            ["at"] = new JsonArray(startX, startY),
            ["facing"] = firstEntry.Facing,
        };

        foreach (FruaEntryPoint ep in level.EntryPoints)
        {
            if (ep.X < 0 || ep.X >= level.Width || ep.Y < 0 || ep.Y >= level.Height)
            {
                continue;
            }

            if (ep.Index > 1 && ep.X == 0 && ep.Y == 0 && ep.Facing == "north")
            {
                continue;
            }

            entries[$"entry_{ep.Index}"] = new JsonObject
            {
                ["at"] = new JsonArray(ep.X, ep.Y),
                ["facing"] = ep.Facing,
            };
        }

        if (extraEntries is not null)
        {
            foreach ((string key, (int ex, int ey, string ef)) in extraEntries)
            {
                entries[key] = new JsonObject
                {
                    ["at"] = new JsonArray(Math.Clamp(ex, 0, Math.Max(0, level.Width - 1)), Math.Clamp(ey, 0, Math.Max(0, level.Height - 1))),
                    ["facing"] = ef,
                };
            }
        }

        area["entries"] = entries;
        return area;
    }

    private static ResolvedEdge ResolveBoundaryEdge(
        FruaWallClassification side,
        int cellX,
        int cellY,
        string facing,
        JsonArray lockedDoors,
        HashSet<string> lockedKeys,
        UafRulesetProfile profile)
    {
        if (side.Kind == FruaWallKind.LockedDoor)
        {
            AddLockedDoor(cellX, cellY, facing, lockedDoors, lockedKeys, profile);
            return ResolvedEdge.Door;
        }

        return side.Kind switch
        {
            FruaWallKind.Wall => ResolvedEdge.Wall,
            FruaWallKind.Door => ResolvedEdge.Door,
            FruaWallKind.SecretDoor or FruaWallKind.LockedSecretDoor => ResolvedEdge.Secret,
            _ => ResolvedEdge.Open,
        };
    }

    /// <summary>
    /// Resolves a shared interior edge between two neighboring cells.
    /// <paramref name="fromNegativeSide"/> is the East side of (x,y) or South side of (x,y);
    /// <paramref name="fromPositiveSide"/> is the West side of (x+1,y) or North side of (x,y+1).
    /// Asymmetric solid-vs-open walls map cleanly to Tales one-way edges (<c>&gt;</c>, <c>&lt;</c>, <c>vv</c>, <c>^^</c>).
    /// </summary>
    private static ResolvedEdge ResolveSharedEdge(
        FruaWallClassification fromNegativeSide,
        FruaWallClassification fromPositiveSide,
        int cellX,
        int cellY,
        string facing,
        JsonArray lockedDoors,
        HashSet<string> lockedKeys,
        UafRulesetProfile profile)
    {
        FruaWallKind a = fromNegativeSide.Kind;
        FruaWallKind b = fromPositiveSide.Kind;

        if (a is FruaWallKind.SecretDoor or FruaWallKind.LockedSecretDoor
            || b is FruaWallKind.SecretDoor or FruaWallKind.LockedSecretDoor)
        {
            return ResolvedEdge.Secret;
        }

        if (a == FruaWallKind.LockedDoor || b == FruaWallKind.LockedDoor)
        {
            AddLockedDoor(cellX, cellY, facing, lockedDoors, lockedKeys, profile);
            return ResolvedEdge.Door;
        }

        if (a == FruaWallKind.Door || b == FruaWallKind.Door)
        {
            return ResolvedEdge.Door;
        }

        if (a == FruaWallKind.Wall && b == FruaWallKind.Wall)
        {
            return ResolvedEdge.Wall;
        }

        // Asymmetric walls:
        //   a == Open, b == Wall => stepping in +direction (East/South) is passable, stepping in -direction (West/North) is blocked!
        if (a == FruaWallKind.Open && b == FruaWallKind.Wall)
        {
            return ResolvedEdge.OneWayPositive;
        }

        //   a == Wall, b == Open => stepping in -direction (West/North) is passable, stepping in +direction (East/South) is blocked!
        if (a == FruaWallKind.Wall && b == FruaWallKind.Open)
        {
            return ResolvedEdge.OneWayNegative;
        }

        return ResolvedEdge.Open;
    }

    private static void AddLockedDoor(
        int cellX,
        int cellY,
        string facing,
        JsonArray lockedDoors,
        HashSet<string> lockedKeys,
        UafRulesetProfile profile)
    {
        string canonical = facing switch
        {
            "south" => $"h:{cellX},{cellY + 1}",
            "north" => $"h:{cellX},{cellY}",
            "east" => $"v:{cellX + 1},{cellY}",
            _ => $"v:{cellX},{cellY}",
        };
        if (lockedKeys.Add(canonical))
        {
            lockedDoors.Add((JsonNode?)new JsonObject
            {
                ["id"] = $"door_{cellX}_{cellY}_{facing}",
                ["at"] = new JsonArray(cellX, cellY),
                ["facing"] = facing,
                ["locked"] = true,
                ["pick"] = profile.TryCheck,
                ["force"] = profile.TryCheck,
            });
        }
    }

    private static void ConvertEventWithCondition(
        string eventId,
        FruaEventRecord rec,
        Dictionary<int, string> strings,
        UafRulesetProfile profile,
        Dictionary<(int Level, int Index), string> eventIdLookup,
        Dictionary<int, string> areaIdByLevel,
        Dictionary<int, FruaGeoLevel> geoByLevel,
        Dictionary<int, Dictionary<string, (int X, int Y, string Facing)>> extraEntriesByLevel,
        Dictionary<int, string> itemRefByIndex,
        Dictionary<int, string> monsterRefByIndex,
        Dictionary<int, string> pictureById,
        Dictionary<int, string> npcIdByIndex,
        JsonArray npcs,
        HashSet<string> usedNpcIds,
        Dictionary<string, JsonObject> variablesById,
        JsonArray eventsJson,
        HashSet<string> usedEventIds,
        JsonArray encounters,
        HashSet<string> usedEncounterIds,
        JsonArray lootTables,
        HashSet<string> usedLootIds,
        List<string> warnings,
        List<FruaTodoItem> todos)
    {
        string? chainRef = rec.ChainEventIndex > 0
            ? eventIdLookup.GetValueOrDefault((rec.LevelNumber, rec.ChainEventIndex))
            : null;
        string? conditionExpr = BuildConditionExpression(rec, variablesById);
        string? bodyNext = rec.ChainTrigger == FruaChainTrigger.IfDoesNotHappen ? null : chainRef;
        string? skipNext = rec.ChainTrigger is FruaChainTrigger.Always or FruaChainTrigger.IfDoesNotHappen ? chainRef : null;

        if (rec.DoOnlyOnce || conditionExpr is not null)
        {
            // Wrap gated and/or once-only events in a Tales `branch` event under the primary
            // eventId so cell triggers and upstream chains both enforce FRUA trigger conditions,
            // event-level once state (consumed only when the event actually runs), and
            // Always / IfHappens / IfDoesNotHappen chain decisions.
            string bodyId = EnsureUnique($"{eventId}_body", usedEventIds);
            string whenExpr;
            string happenTarget;

            if (rec.DoOnlyOnce)
            {
                string doneVar = EnsureBooleanVariable(variablesById, $"frua_done_{eventId}");
                string markDoneId = EnsureUnique($"{eventId}_mark_done", usedEventIds);
                whenExpr = conditionExpr is null
                    ? $"not campaign.var.{doneVar}"
                    : $"(not campaign.var.{doneVar}) and ({conditionExpr})";
                happenTarget = markDoneId;

                eventsJson.Add((JsonNode?)new JsonObject
                {
                    ["type"] = "event",
                    ["id"] = markDoneId,
                    ["kind"] = "set",
                    ["variable"] = doneVar,
                    ["value"] = "true",
                    ["next"] = bodyId,
                });
            }
            else
            {
                whenExpr = conditionExpr!;
                happenTarget = bodyId;
            }

            JsonObject branch = new()
            {
                ["type"] = "event",
                ["id"] = eventId,
                ["kind"] = "branch",
                ["branches"] = new JsonArray
                {
                    (JsonNode?)new JsonObject
                    {
                        ["when"] = whenExpr,
                        ["next"] = happenTarget,
                    },
                },
            };
            if (skipNext is not null)
            {
                branch["otherwise"] = skipNext;
            }

            eventsJson.Add((JsonNode?)branch);

            JsonObject body = ConvertEventBody(
                bodyId,
                rec,
                bodyNext,
                strings,
                profile,
                eventIdLookup,
                areaIdByLevel,
                geoByLevel,
                extraEntriesByLevel,
                itemRefByIndex,
                monsterRefByIndex,
                pictureById,
                npcIdByIndex,
                npcs,
                usedNpcIds,
                variablesById,
                eventsJson,
                usedEventIds,
                encounters,
                usedEncounterIds,
                lootTables,
                usedLootIds,
                warnings,
                todos);
            eventsJson.Add((JsonNode?)body);
            return;
        }

        JsonObject converted = ConvertEventBody(
            eventId,
            rec,
            bodyNext,
            strings,
            profile,
            eventIdLookup,
            areaIdByLevel,
            geoByLevel,
            extraEntriesByLevel,
            itemRefByIndex,
            monsterRefByIndex,
            pictureById,
            npcIdByIndex,
            npcs,
            usedNpcIds,
            variablesById,
            eventsJson,
            usedEventIds,
            encounters,
            usedEncounterIds,
            lootTables,
            usedLootIds,
            warnings,
            todos);
        eventsJson.Add((JsonNode?)converted);
    }

    private static string? BuildConditionExpression(FruaEventRecord rec, Dictionary<string, JsonObject> variablesById)
    {
        switch (rec.ConditionType)
        {
            case FruaConditionType.PartyHasSpecialItem:
            {
                string varId = EnsureNumberVariable(variablesById, $"frua_special_{rec.ConditionParam}");
                return $"campaign.var.{varId} > 0";
            }

            case FruaConditionType.PartyDoesNotHaveSpecialItem:
            {
                string varId = EnsureNumberVariable(variablesById, $"frua_special_{rec.ConditionParam}");
                return $"campaign.var.{varId} == 0";
            }

            case FruaConditionType.QuestComplete:
            {
                string varId = EnsureNumberVariable(variablesById, $"frua_quest_{rec.ConditionParam}");
                return $"campaign.var.{varId} >= 255";
            }

            case FruaConditionType.QuestInProgress:
            {
                string varId = EnsureNumberVariable(variablesById, $"frua_quest_{rec.ConditionParam}");
                return $"campaign.var.{varId} > 0";
            }

            case FruaConditionType.QuestFailed:
            {
                string varId = EnsureNumberVariable(variablesById, $"frua_quest_{rec.ConditionParam}");
                return $"campaign.var.{varId} == 128";
            }

            case FruaConditionType.RandomPercentage:
            {
                int pct = Math.Clamp((int)rec.ConditionParam, 1, 100);
                return $"1d100 <= {pct}";
            }

            case FruaConditionType.FacingDirection:
            {
                int mask = rec.ConditionParam & 0x0F;
                if (mask == 0x0F)
                {
                    return null;
                }

                List<string> checks = [];
                if ((mask & 1) != 0) checks.Add("party_facing() == 'north'");
                if ((mask & 2) != 0) checks.Add("party_facing() == 'east'");
                if ((mask & 4) != 0) checks.Add("party_facing() == 'south'");
                if ((mask & 8) != 0) checks.Add("party_facing() == 'west'");
                return checks.Count == 0 ? "false" : string.Join(" or ", checks);
            }

            default:
                return null;
        }
    }

    private static JsonObject ConvertEventBody(
        string eventId,
        FruaEventRecord rec,
        string? chainRef,
        Dictionary<int, string> strings,
        UafRulesetProfile profile,
        Dictionary<(int Level, int Index), string> eventIdLookup,
        Dictionary<int, string> areaIdByLevel,
        Dictionary<int, FruaGeoLevel> geoByLevel,
        Dictionary<int, Dictionary<string, (int X, int Y, string Facing)>> extraEntriesByLevel,
        Dictionary<int, string> itemRefByIndex,
        Dictionary<int, string> monsterRefByIndex,
        Dictionary<int, string> pictureById,
        Dictionary<int, string> npcIdByIndex,
        JsonArray npcs,
        HashSet<string> usedNpcIds,
        Dictionary<string, JsonObject> variablesById,
        JsonArray eventsJson,
        HashSet<string> usedEventIds,
        JsonArray encounters,
        HashSet<string> usedEncounterIds,
        JsonArray lootTables,
        HashSet<string> usedLootIds,
        List<string> warnings,
        List<FruaTodoItem> todos)
    {
        string text = ResolveEventText(rec, strings);
        string? picRef = rec.PictureId > 0 ? pictureById.GetValueOrDefault(rec.PictureId) : null;

        JsonObject ev = rec.EventType switch
        {
            FruaEventType.TextStatement or FruaEventType.NpcSays or FruaEventType.SmallTown
                or FruaEventType.TavernTales or FruaEventType.PassTime or FruaEventType.Chain or FruaEventType.Null =>
                BuildTextEvent(eventId, text, chainRef),

            FruaEventType.Combat or FruaEventType.PickOneCombat =>
                BuildCombatEvent(eventId, rec, profile, chainRef, monsterRefByIndex, encounters, usedEncounterIds),

            FruaEventType.GiveTreasure or FruaEventType.CombatTreasure =>
                BuildTreasureEvent(eventId, rec, profile, chainRef, itemRefByIndex, lootTables, usedLootIds),

            FruaEventType.Damage =>
                BuildDamageEvent(eventId, rec, profile, chainRef),

            FruaEventType.Stairs or FruaEventType.TransferModule or FruaEventType.Teleporter =>
                BuildTeleportEvent(eventId, rec, areaIdByLevel, geoByLevel, extraEntriesByLevel, chainRef, warnings),

            FruaEventType.TrainingHall =>
                BuildSimpleChainEvent(eventId, "training", text, chainRef),

            FruaEventType.Tavern =>
                BuildSimpleChainEvent(eventId, "tavern", text, chainRef, o => o["currency"] = profile.Currency),

            FruaEventType.Shop =>
                BuildShopEvent(eventId, text, profile, chainRef, itemRefByIndex),

            FruaEventType.Temple =>
                BuildTempleEvent(eventId, rec, text, strings, profile, chainRef),

            FruaEventType.Vault =>
                BuildSimpleChainEvent(eventId, "vault", text, chainRef),

            FruaEventType.Camp =>
                BuildRestEvent(eventId, text, profile, chainRef),

            FruaEventType.QuestionYesNo =>
                BuildYesNoEvent(eventId, rec, text, chainRef, strings, eventIdLookup, eventsJson, usedEventIds),

            FruaEventType.QuestionButton or FruaEventType.QuestionList =>
                BuildMenuEvent(eventId, rec, text, chainRef, strings, eventIdLookup),

            FruaEventType.WhoTries =>
                BuildWhoTriesEvent(eventId, rec, text, chainRef, profile, eventIdLookup),

            FruaEventType.WhoPays =>
                BuildWhoPaysEvent(eventId, rec, text, chainRef, profile, eventIdLookup),

            FruaEventType.GainExperience =>
                BuildExperienceEvent(eventId, rec, text, chainRef),

            FruaEventType.QuestStage =>
                BuildQuestStageEvent(eventId, rec, chainRef, eventIdLookup, variablesById),

            FruaEventType.SpecialItem =>
                BuildSpecialItemEvent(eventId, rec, chainRef, variablesById),

            FruaEventType.AddNpc =>
                BuildJoinEvent(eventId, rec, profile, chainRef, npcIdByIndex, npcs, usedNpcIds),

            FruaEventType.RemoveNpc =>
                BuildDismissEvent(eventId, rec, chainRef, npcIdByIndex),

            FruaEventType.Utilities =>
                BuildUtilitiesEvent(eventId, rec, text, chainRef, variablesById, todos),

            _ => BuildUnmappedOpcodeTodo(eventId, rec, text, chainRef, todos),
        };

        if (picRef is not null && SupportsPicture(ev["kind"]!.GetValue<string>()))
        {
            ev["picture"] = picRef;
        }

        return ev;
    }

    private static string ResolveEventText(FruaEventRecord rec, Dictionary<int, string> strings)
    {
        if (rec.TextStringIds.Length > 0)
        {
            List<string> lines = [];
            foreach (ushort id in rec.TextStringIds)
            {
                if (id > 0 && strings.TryGetValue(id, out string? line) && line.Length > 0)
                {
                    lines.Add(line);
                }
            }

            if (lines.Count > 0)
            {
                return string.Join("\n\n", lines);
            }
        }

        if (rec.TextStringId > 0 && strings.TryGetValue(rec.TextStringId, out string? found) && found.Length > 0)
        {
            return found;
        }

        return $"FRUA {rec.EventType} event #{rec.EventIndex}.";
    }

    private static bool SupportsPicture(string kind) =>
        kind is "text" or "menu" or "combat" or "open" or "shop" or "temple" or "training" or "tavern" or "vault" or "pay";

    private static JsonObject BuildTextEvent(string eventId, string text, string? nextRef)
    {
        JsonObject ev = new() { ["type"] = "event", ["id"] = eventId, ["kind"] = "text", ["text"] = text };
        if (nextRef is not null) ev["next"] = nextRef;
        return ev;
    }

    private static JsonObject BuildSimpleChainEvent(string eventId, string kind, string text, string? nextRef, Action<JsonObject>? extra = null)
    {
        JsonObject ev = new() { ["type"] = "event", ["id"] = eventId, ["kind"] = kind, ["text"] = text };
        extra?.Invoke(ev);
        if (nextRef is not null) ev["next"] = nextRef;
        return ev;
    }

    private static JsonObject BuildCombatEvent(
        string eventId,
        FruaEventRecord rec,
        UafRulesetProfile profile,
        string? onWin,
        Dictionary<int, string> monsterRefByIndex,
        JsonArray encounters,
        HashSet<string> usedEncounterIds)
    {
        JsonArray monsters = [];
        foreach (FruaMonsterGroup group in rec.MonsterGroups)
        {
            if (group.Friendly)
            {
                continue;
            }

            string monRef = monsterRefByIndex.GetValueOrDefault(group.MonsterId)
                ?? profile.KnownMonstersByKey.Values.First();
            monsters.Add((JsonNode?)new JsonObject
            {
                ["monster"] = monRef,
                ["count"] = Math.Max((byte)1, group.Count).ToString(CultureInfo.InvariantCulture),
            });

            if (rec.EventType == FruaEventType.PickOneCombat)
            {
                break;
            }
        }

        if (monsters.Count == 0)
        {
            monsters.Add((JsonNode?)new JsonObject
            {
                ["monster"] = profile.KnownMonstersByKey.Values.First(),
                ["count"] = "1",
            });
        }

        string encId = EnsureUnique($"enc_{eventId}", usedEncounterIds);
        encounters.Add((JsonNode?)new JsonObject
        {
            ["type"] = "encounter",
            ["id"] = encId,
            ["name"] = $"Encounter {rec.EventIndex}",
            ["monsters"] = monsters,
        });

        JsonObject ev = new()
        {
            ["type"] = "event",
            ["id"] = eventId,
            ["kind"] = "combat",
            ["encounter"] = encId,
        };
        if (onWin is not null) ev["on_win"] = onWin;
        return ev;
    }

    private static JsonObject BuildRestEvent(string eventId, string text, UafRulesetProfile profile, string? nextRef)
    {
        JsonArray tracks = [profile.HitPointsTrack];
        foreach (string t in profile.SpellTracksByLevel.OrderBy(kv => kv.Key).Select(kv => kv.Value))
        {
            tracks.Add((JsonNode?)t);
        }

        JsonObject ev = new()
        {
            ["type"] = "event",
            ["id"] = eventId,
            ["kind"] = "rest",
            ["text"] = text,
            ["tracks"] = tracks,
            ["prepare"] = true,
        };

        if (profile.Resting is not null)
        {
            ev["resting"] = profile.Resting;
            ev["periods"] = 1;
        }

        if (nextRef is not null) ev["next"] = nextRef;
        return ev;
    }

    private static JsonObject BuildTreasureEvent(
        string eventId,
        FruaEventRecord rec,
        UafRulesetProfile profile,
        string? nextRef,
        Dictionary<int, string> itemRefByIndex,
        JsonArray lootTables,
        HashSet<string> usedLootIds)
    {
        string currencyLocal = profile.Currency.Contains(':') ? profile.Currency.Split(':')[^1] : profile.Currency;
        bool currencyIsPlatinum = currencyLocal.Equals("platinum", StringComparison.OrdinalIgnoreCase)
            || currencyLocal.Equals("pp", StringComparison.OrdinalIgnoreCase);

        long totalCoin = currencyIsPlatinum
            ? rec.TreasurePlatinum
            : rec.TreasurePlatinum * 5L;

        // Include approximate gem/jewelry value when ruleset uses gold and no separate gem currency exists.
        if (!currencyIsPlatinum)
        {
            totalCoin += rec.TreasureGems * 10L + rec.TreasureJewelry * 100L;
        }

        JsonArray items = [];
        foreach (byte itemId in rec.TreasureItemIds)
        {
            if (itemRefByIndex.TryGetValue(itemId, out string? itemRef))
            {
                items.Add((JsonNode?)itemRef);
            }
        }

        JsonObject ev = new() { ["type"] = "event", ["id"] = eventId, ["kind"] = "treasure" };

        if (totalCoin > 0)
        {
            ev["currency"] = profile.Currency;
            ev["amount"] = totalCoin.ToString(CultureInfo.InvariantCulture);
        }

        if (items.Count > 0)
        {
            ev["items"] = items;
        }

        if (ev["currency"] is null && ev["items"] is null)
        {
            ev["currency"] = profile.Currency;
            ev["amount"] = "10";
        }

        if (nextRef is not null) ev["next"] = nextRef;
        return ev;
    }

    private static JsonObject BuildDamageEvent(string eventId, FruaEventRecord rec, UafRulesetProfile profile, string? nextRef)
    {
        int totalDice = Math.Max(1, (int)rec.DamageAttacks * Math.Max(1, (int)rec.DamageDice));
        int totalBonus = rec.DamageAttacks * rec.DamageBonus;
        string amount = rec.DamageSides > 1
            ? FormatDice((byte)Math.Min(255, totalDice), rec.DamageSides, (sbyte)Math.Clamp(totalBonus, -128, 127))
            : Math.Max(1, totalDice + totalBonus).ToString(CultureInfo.InvariantCulture);

        JsonObject ev = new()
        {
            ["type"] = "event",
            ["id"] = eventId,
            ["kind"] = "effect",
            ["operations"] = new JsonArray
            {
                (JsonNode?)new JsonObject
                {
                    ["op"] = "damage",
                    ["track"] = profile.HitPointsTrack,
                    ["amount"] = amount,
                },
            },
        };
        if (nextRef is not null) ev["next"] = nextRef;
        return ev;
    }

    private static JsonObject BuildTempleEvent(
        string eventId,
        FruaEventRecord rec,
        string text,
        Dictionary<int, string> strings,
        UafRulesetProfile profile,
        string? nextRef)
    {
        if (rec.TemplePromptTextId > 0 && strings.TryGetValue(rec.TemplePromptTextId, out string? prompt) && prompt.Length > 0)
        {
            text = text.StartsWith("FRUA ", StringComparison.Ordinal) ? prompt : $"{text}\n\n{prompt}";
        }

        JsonObject ev = new()
        {
            ["type"] = "event",
            ["id"] = eventId,
            ["kind"] = "temple",
            ["text"] = text,
            ["services"] = new JsonArray
            {
                (JsonNode?)new JsonObject
                {
                    ["label"] = "Cure Light Wounds",
                    ["cost"] = "10",
                    ["currency"] = profile.Currency,
                    ["operations"] = new JsonArray
                    {
                        (JsonNode?)new JsonObject { ["op"] = "heal", ["track"] = profile.HitPointsTrack, ["amount"] = "1d8" },
                    },
                },
            },
        };
        if (nextRef is not null) ev["next"] = nextRef;
        return ev;
    }

    private static JsonObject BuildShopEvent(
        string eventId,
        string text,
        UafRulesetProfile profile,
        string? nextRef,
        Dictionary<int, string> itemRefByIndex)
    {
        JsonArray items = [];
        HashSet<string> added = new(StringComparer.Ordinal);
        foreach (string itemRef in itemRefByIndex.Values.Concat(profile.KnownItemsByKey.Values))
        {
            if (added.Add(itemRef))
            {
                items.Add((JsonNode?)new JsonObject { ["item"] = itemRef });
                if (items.Count >= 8) break;
            }
        }

        JsonObject ev = new()
        {
            ["type"] = "event",
            ["id"] = eventId,
            ["kind"] = "shop",
            ["text"] = text,
            ["items"] = items,
        };
        if (nextRef is not null) ev["next"] = nextRef;
        return ev;
    }

    private static JsonObject BuildYesNoEvent(
        string eventId,
        FruaEventRecord rec,
        string text,
        string? chainRef,
        Dictionary<int, string> strings,
        Dictionary<(int Level, int Index), string> eventIdLookup,
        JsonArray eventsJson,
        HashSet<string> usedEventIds)
    {
        string? yesTarget = rec.YesEventIndex > 0
            ? eventIdLookup.GetValueOrDefault((rec.LevelNumber, rec.YesEventIndex))
            : chainRef;
        string? noTarget = rec.NoEventIndex > 0
            ? eventIdLookup.GetValueOrDefault((rec.LevelNumber, rec.NoEventIndex))
            : chainRef;

        if (rec.YesTextId > 0 && strings.TryGetValue(rec.YesTextId, out string? yesSay) && yesSay.Length > 0)
        {
            string yesTextEvId = EnsureUnique($"{eventId}_yes_text", usedEventIds);
            eventsJson.Add((JsonNode?)BuildTextEvent(yesTextEvId, yesSay, yesTarget));
            yesTarget = yesTextEvId;
        }

        if (rec.NoTextId > 0 && strings.TryGetValue(rec.NoTextId, out string? noSay) && noSay.Length > 0)
        {
            string noTextEvId = EnsureUnique($"{eventId}_no_text", usedEventIds);
            eventsJson.Add((JsonNode?)BuildTextEvent(noTextEvId, noSay, noTarget));
            noTarget = noTextEvId;
        }

        JsonObject yesOpt = new() { ["label"] = "Yes" };
        if (yesTarget is not null) yesOpt["next"] = yesTarget;
        JsonObject noOpt = new() { ["label"] = "No" };
        if (noTarget is not null) noOpt["next"] = noTarget;

        return new JsonObject
        {
            ["type"] = "event",
            ["id"] = eventId,
            ["kind"] = "menu",
            ["text"] = text,
            ["options"] = new JsonArray { (JsonNode?)yesOpt, (JsonNode?)noOpt },
        };
    }

    private static JsonObject BuildMenuEvent(
        string eventId,
        FruaEventRecord rec,
        string text,
        string? chainRef,
        Dictionary<int, string> strings,
        Dictionary<(int Level, int Index), string> eventIdLookup)
    {
        // FRUA stores button/list labels in a single STRG entry separated by '^', e.g. "^OPT1^OPT2^^^".
        string[] parsedLabels = [];
        if (rec.OptionLabelsStringId > 0 && strings.TryGetValue(rec.OptionLabelsStringId, out string? rawLabels))
        {
            string trimmed = rawLabels.StartsWith('^') ? rawLabels[1..] : rawLabels;
            parsedLabels = trimmed.Split('^');
        }

        JsonArray options = [];
        for (int i = 0; i < rec.OptionEventIndices.Length; i++)
        {
            byte optEv = rec.OptionEventIndices[i];
            string label = i < parsedLabels.Length ? parsedLabels[i].Trim() : "";
            if (optEv == 0 && label.Length == 0)
            {
                continue;
            }

            if (label.Length == 0)
            {
                label = $"Option {i + 1}";
            }

            JsonObject opt = new() { ["label"] = label };
            string? target = optEv > 0 ? eventIdLookup.GetValueOrDefault((rec.LevelNumber, optEv)) : chainRef;
            if (target is not null)
            {
                opt["next"] = target;
            }

            options.Add((JsonNode?)opt);
        }

        if (options.Count == 0)
        {
            JsonObject cont = new() { ["label"] = "Continue" };
            if (chainRef is not null) cont["next"] = chainRef;
            options.Add((JsonNode?)cont);
        }

        return new JsonObject
        {
            ["type"] = "event",
            ["id"] = eventId,
            ["kind"] = "menu",
            ["text"] = text,
            ["options"] = options,
        };
    }

    private static JsonObject BuildTeleportEvent(
        string eventId,
        FruaEventRecord rec,
        Dictionary<int, string> areaIdByLevel,
        Dictionary<int, FruaGeoLevel> geoByLevel,
        Dictionary<int, Dictionary<string, (int X, int Y, string Facing)>> extraEntriesByLevel,
        string? nextRef,
        List<string> warnings)
    {
        int targetLevel = rec.DestLevel > 0 ? rec.DestLevel : rec.LevelNumber;
        if (!areaIdByLevel.TryGetValue(targetLevel, out string? areaId))
        {
            targetLevel = areaIdByLevel.Keys.First();
            areaId = areaIdByLevel[targetLevel];
            warnings.Add($"Transfer event '{eventId}' targeted missing level {rec.DestLevel}; defaulted to '{areaId}'.");
        }

        string entryName = "start";
        if (rec.UseEntryPoint)
        {
            int epNum = rec.DestEntryPoint + 1;
            if (epNum > 1 && geoByLevel.TryGetValue(targetLevel, out FruaGeoLevel? targetGeo))
            {
                FruaEntryPoint? ep = targetGeo.EntryPoints.FirstOrDefault(e => e.Index == epNum);
                if (ep is not null && ep.X >= 0 && ep.X < targetGeo.Width && ep.Y >= 0 && ep.Y < targetGeo.Height)
                {
                    entryName = $"entry_{epNum}";
                }
            }
        }
        else if (geoByLevel.TryGetValue(targetLevel, out FruaGeoLevel? targetGeo)
            && rec.DestX < targetGeo.Width && rec.DestY < targetGeo.Height)
        {
            entryName = $"tp_{eventId}";
            if (!extraEntriesByLevel.TryGetValue(targetLevel, out Dictionary<string, (int, int, string)>? dict))
            {
                dict = new Dictionary<string, (int, int, string)>(StringComparer.Ordinal);
                extraEntriesByLevel[targetLevel] = dict;
            }

            dict[entryName] = (rec.DestX, rec.DestY, rec.DestFacing);
        }

        JsonObject ev = new()
        {
            ["type"] = "event",
            ["id"] = eventId,
            ["kind"] = "teleport",
            ["area"] = areaId,
            ["entry"] = entryName,
        };
        if (nextRef is not null) ev["next"] = nextRef;
        return ev;
    }

    private static JsonObject BuildWhoTriesEvent(
        string eventId,
        FruaEventRecord rec,
        string text,
        string? chainRef,
        UafRulesetProfile profile,
        Dictionary<(int Level, int Index), string> eventIdLookup)
    {
        string? onSuccess = rec.SuccessEventIndex > 0 ? eventIdLookup.GetValueOrDefault((rec.LevelNumber, rec.SuccessEventIndex)) : chainRef;
        string? onFailure = rec.FailEventIndex > 0 ? eventIdLookup.GetValueOrDefault((rec.LevelNumber, rec.FailEventIndex)) : null;

        JsonObject ev = new()
        {
            ["type"] = "event",
            ["id"] = eventId,
            ["kind"] = "check",
            ["check"] = profile.TryCheck,
            ["member"] = "choose",
            ["prompt"] = text,
        };
        if (onSuccess is not null) ev["on_success"] = onSuccess;
        if (onFailure is not null) ev["on_failure"] = onFailure;
        return ev;
    }

    private static JsonObject BuildWhoPaysEvent(
        string eventId,
        FruaEventRecord rec,
        string text,
        string? chainRef,
        UafRulesetProfile profile,
        Dictionary<(int Level, int Index), string> eventIdLookup)
    {
        string? onSuccess = rec.SuccessEventIndex > 0 ? eventIdLookup.GetValueOrDefault((rec.LevelNumber, rec.SuccessEventIndex)) : chainRef;
        string? onFailure = rec.FailEventIndex > 0 ? eventIdLookup.GetValueOrDefault((rec.LevelNumber, rec.FailEventIndex)) : null;

        string currencyLocal = profile.Currency.Contains(':') ? profile.Currency.Split(':')[^1] : profile.Currency;
        bool currencyIsPlatinum = currencyLocal.Equals("platinum", StringComparison.OrdinalIgnoreCase)
            || currencyLocal.Equals("pp", StringComparison.OrdinalIgnoreCase);

        int amount = rec.PayAmount > 0 ? rec.PayAmount : 10;
        if (!currencyIsPlatinum && rec.PayType == 12) // platinum -> gold
        {
            amount *= 5;
        }

        JsonObject ev = new()
        {
            ["type"] = "event",
            ["id"] = eventId,
            ["kind"] = "pay",
            ["member"] = "choose",
            ["prompt"] = text,
            ["currency"] = profile.Currency,
            ["amount"] = amount.ToString(CultureInfo.InvariantCulture),
        };
        if (onSuccess is not null) ev["on_success"] = onSuccess;
        if (onFailure is not null) ev["on_failure"] = onFailure;
        return ev;
    }

    private static JsonObject BuildExperienceEvent(string eventId, FruaEventRecord rec, string text, string? nextRef)
    {
        JsonObject ev = new()
        {
            ["type"] = "event",
            ["id"] = eventId,
            ["kind"] = "experience",
            ["amount"] = Math.Max(1U, rec.ExperienceAmount).ToString(CultureInfo.InvariantCulture),
            ["text"] = text,
        };
        if (!rec.ExperienceActiveOnly) ev["each"] = true;
        if (nextRef is not null) ev["next"] = nextRef;
        return ev;
    }

    private static JsonObject BuildQuestStageEvent(
        string eventId,
        FruaEventRecord rec,
        string? chainRef,
        Dictionary<(int Level, int Index), string> eventIdLookup,
        Dictionary<string, JsonObject> variablesById)
    {
        string varId = EnsureNumberVariable(variablesById, $"frua_quest_{rec.QuestOrSpecialCode}");
        string? next = rec.SuccessEventIndex > 0
            ? eventIdLookup.GetValueOrDefault((rec.LevelNumber, rec.SuccessEventIndex))
            : chainRef;

        JsonObject ev = new()
        {
            ["type"] = "event",
            ["id"] = eventId,
            ["kind"] = "set",
            ["variable"] = varId,
            ["value"] = rec.QuestStageValue.ToString(CultureInfo.InvariantCulture),
        };
        if (next is not null) ev["next"] = next;
        return ev;
    }

    private static JsonObject BuildSpecialItemEvent(
        string eventId,
        FruaEventRecord rec,
        string? chainRef,
        Dictionary<string, JsonObject> variablesById)
    {
        string varId = EnsureNumberVariable(variablesById, $"frua_special_{rec.QuestOrSpecialCode}");
        JsonObject ev = new()
        {
            ["type"] = "event",
            ["id"] = eventId,
            ["kind"] = "set",
            ["variable"] = varId,
            ["value"] = rec.TakeSpecialItem ? "0" : "1",
        };
        if (chainRef is not null) ev["next"] = chainRef;
        return ev;
    }

    private static JsonObject BuildUtilitiesEvent(
        string eventId,
        FruaEventRecord rec,
        string text,
        string? chainRef,
        Dictionary<string, JsonObject> variablesById,
        List<FruaTodoItem> todos)
    {
        int opCode = rec.UtilityOp & 0x03;
        if (opCode is 1 or 2 or 3 && (rec.UtilityOp & 0x0C) == 0)
        {
            string varId = EnsureNumberVariable(variablesById, $"frua_var_{rec.UtilityTarget}");
            string valueExpr = opCode switch
            {
                1 => rec.UtilityValue.ToString(CultureInfo.InvariantCulture),
                2 => $"campaign.var.{varId} + {rec.UtilityValue}",
                _ => $"max(0, campaign.var.{varId} - {rec.UtilityValue})",
            };

            JsonObject ev = new()
            {
                ["type"] = "event",
                ["id"] = eventId,
                ["kind"] = "set",
                ["variable"] = varId,
                ["value"] = valueExpr,
            };
            if (chainRef is not null) ev["next"] = chainRef;
            return ev;
        }

        return BuildUnmappedOpcodeTodo(eventId, rec, text, chainRef, todos);
    }

    private static JsonObject BuildJoinEvent(
        string eventId,
        FruaEventRecord rec,
        UafRulesetProfile profile,
        string? nextRef,
        Dictionary<int, string> npcIdByIndex,
        JsonArray npcs,
        HashSet<string> usedNpcIds)
    {
        int npcIndex = Math.Max(1, (int)rec.NpcIndex);
        if (!npcIdByIndex.TryGetValue(npcIndex, out string? npcId))
        {
            npcId = EnsureUnique($"npc_{npcIndex}", usedNpcIds);
            npcs.Add((JsonNode?)BuildNpcDefinition(npcId, $"Companion {npcIndex}", hp: 14, gold: 25, profile));
            npcIdByIndex[npcIndex] = npcId;
        }

        JsonObject ev = new() { ["type"] = "event", ["id"] = eventId, ["kind"] = "join", ["npc"] = npcId };
        if (nextRef is not null) ev["next"] = nextRef;
        return ev;
    }

    private static JsonObject BuildDismissEvent(
        string eventId,
        FruaEventRecord rec,
        string? nextRef,
        Dictionary<int, string> npcIdByIndex)
    {
        int npcIndex = Math.Max(1, (int)rec.NpcIndex);
        if (!npcIdByIndex.TryGetValue(npcIndex, out string? npcId))
        {
            npcId = npcIdByIndex.Values.FirstOrDefault();
        }

        if (npcId is null)
        {
            return BuildTextEvent(eventId, "Your companion departs.", nextRef);
        }

        JsonObject ev = new() { ["type"] = "event", ["id"] = eventId, ["kind"] = "dismiss", ["npc"] = npcId };
        if (nextRef is not null) ev["next"] = nextRef;
        return ev;
    }

    private static JsonObject BuildUnmappedOpcodeTodo(
        string eventId,
        FruaEventRecord rec,
        string text,
        string? nextRef,
        List<FruaTodoItem> todos)
    {
        todos.Add(new FruaTodoItem(
            Kind: "unmapped-frua-event",
            SourceFile: rec.SourceFile,
            RecordName: eventId,
            TargetPath: $"events.json#{eventId}",
            Reason: $"FRUA opcode {(byte)rec.EventType} ({rec.EventType}) requires manual conversion; emitted placeholder text event.",
            Detail: $"opcode={(byte)rec.EventType}, chain={rec.ChainEventIndex}"));

        return BuildTextEvent(eventId, text, nextRef);
    }

    private static string EnsureNumberVariable(Dictionary<string, JsonObject> variablesById, string varId)
    {
        if (!variablesById.ContainsKey(varId))
        {
            variablesById[varId] = new JsonObject
            {
                ["type"] = "variable",
                ["id"] = varId,
                ["value_type"] = "number",
                ["initial"] = "0",
            };
        }

        return varId;
    }

    private static string EnsureBooleanVariable(Dictionary<string, JsonObject> variablesById, string varId)
    {
        if (!variablesById.ContainsKey(varId))
        {
            variablesById[varId] = new JsonObject
            {
                ["type"] = "variable",
                ["id"] = varId,
                ["value_type"] = "boolean",
                ["initial"] = "false",
            };
        }

        return varId;
    }

    private static JsonObject BuildNpcDefinition(string npcId, string name, int hp, int gold, UafRulesetProfile profile)
    {
        JsonObject attrs = [];
        foreach (string attr in profile.Attributes)
        {
            attrs[attr] = 14;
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
                ["race"] = profile.DefaultRace,
                ["creation"] = profile.Creation,
                ["levels"] = new JsonArray
                {
                    (JsonNode?)new JsonObject { ["class"] = profile.DefaultClass, ["gain"] = hp },
                },
                ["experience"] = 0,
                ["attributes"] = attrs,
                ["tracks"] = tracksObj,
                ["balances"] = balancesObj,
                ["equipment"] = new JsonArray(),
                ["conditions"] = new JsonArray(),
            },
        };
    }

    private static string? ResolveExactBaseMatch(string name, Dictionary<string, string> lookup, bool usesBase)
    {
        if (!usesBase || string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        if (lookup.TryGetValue(name, out string? byName)
            || lookup.TryGetValue(UafTextParser.ToDefinitionId(name, "def"), out byName))
        {
            return byName;
        }

        // Normalize US/UK "armor"/"armour" spelling for base ruleset matching.
        string alt = name.Replace("Armor", "Armour", StringComparison.OrdinalIgnoreCase);
        if (!alt.Equals(name, StringComparison.OrdinalIgnoreCase)
            && (lookup.TryGetValue(alt, out string? byAlt)
                || lookup.TryGetValue(UafTextParser.ToDefinitionId(alt, "def"), out byAlt)))
        {
            return byAlt;
        }

        return null;
    }

    private static string? ResolveExtendsBaseMatch(string? baseHint, string fullName, Dictionary<string, string> lookup, bool usesBase)
    {
        if (!usesBase)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(baseHint))
        {
            string? match = ResolveExactBaseMatch(baseHint, lookup, usesBase: true);
            if (match is not null)
            {
                return match;
            }
        }

        // Strip trailing enchantment modifiers like " +1", " -2", " of ..." to find a base item.
        int plusIdx = fullName.IndexOfAny(['+', '-']);
        if (plusIdx > 1)
        {
            string prefix = fullName[..plusIdx].Trim();
            string? match = ResolveExactBaseMatch(prefix, lookup, usesBase: true);
            if (match is not null)
            {
                return match;
            }
        }

        return null;
    }

    private static string? DeriveMonsterBaseMatch(string name, Dictionary<string, string> lookup, bool usesBase)
    {
        if (!usesBase || string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        string[] words = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int start = 1; start < words.Length; start++)
        {
            string suffix = string.Join(' ', words[start..]);
            string? match = ResolveExactBaseMatch(suffix, lookup, usesBase: true);
            if (match is not null)
            {
                return match;
            }
        }

        return null;
    }

    private static string FormatDice(byte count, byte sides, sbyte bonus)
    {
        string baseDice = $"{Math.Max((byte)1, count)}d{Math.Max((byte)1, sides)}";
        if (bonus > 0) return $"{baseDice} + {bonus}";
        if (bonus < 0) return $"max(1, {baseDice} - {Math.Abs(bonus)})";
        return baseDice;
    }

    private static string FormatRulesetRef(string qualified, UafRulesetProfile profile)
    {
        if (!profile.UsesBaseRuleset)
        {
            int colon = qualified.IndexOf(':');
            if (colon >= 0 && qualified[..colon] == profile.ContentModuleId)
            {
                return qualified[(colon + 1)..];
            }
        }

        return qualified;
    }

    private static string FormatClassRef(string qualified, UafRulesetProfile profile)
    {
        int colon = qualified.IndexOf(':');
        return colon >= 0 && qualified[..colon] == profile.ContentModuleId ? qualified[(colon + 1)..] : qualified;
    }

    private static byte[] BuildBackdropPlaceholderPng(byte artId)
    {
        const int w = 32;
        const int h = 24;
        byte[] rgba = new byte[w * h * 4];
        byte r = (byte)(36 + ((artId * 37) % 120));
        byte g = (byte)(44 + ((artId * 53) % 120));
        byte b = (byte)(64 + ((artId * 71) % 120));
        for (int i = 0; i < w * h; i++)
        {
            int o = i * 4;
            rgba[o] = r;
            rgba[o + 1] = g;
            rgba[o + 2] = b;
            rgba[o + 3] = 255;
        }

        return StarterPng.Encode(w, h, rgba);
    }

    private static byte[] BuildOverlandTilesheetPng()
    {
        const int tileSize = 16;
        int width = tileSize * 4;
        int height = tileSize;
        byte[] rgba = new byte[width * height * 4];
        StarterPng.Rgba[] fills =
        [
            new(68, 128, 62),
            new(178, 152, 108),
            new(48, 92, 166),
            new(112, 104, 96),
        ];

        for (int t = 0; t < 4; t++)
        {
            StarterPng.Rgba fill = fills[t];
            for (int y = 0; y < tileSize; y++)
            {
                for (int x = 0; x < tileSize; x++)
                {
                    int idx = (y * width + t * tileSize + x) * 4;
                    rgba[idx] = fill.R;
                    rgba[idx + 1] = fill.G;
                    rgba[idx + 2] = fill.B;
                    rgba[idx + 3] = 255;
                }
            }
        }

        return StarterPng.Encode(width, height, rgba);
    }

    private static string ToDisplayTitle(string id) =>
        string.Join(' ', id.Split(['-', '_'], StringSplitOptions.RemoveEmptyEntries)
            .Select(word => char.ToUpperInvariant(word[0]) + word[1..]));

    private static string EnsureUnique(string candidate, HashSet<string> used)
    {
        if (used.Add(candidate)) return candidate;
        for (int s = 2; ; s++)
        {
            string next = $"{candidate}_{s}";
            if (used.Add(next)) return next;
        }
    }

    private static void WriteJson(string root, string relativePath, JsonNode node) =>
        WriteText(root, relativePath, node.ToJsonString(ModuleJsonOptions) + "\n");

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
