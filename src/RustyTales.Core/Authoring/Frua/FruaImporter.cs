using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using RustyTales.Core.Authoring.Uaf;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;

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

        // Read optional GAME.DAT header.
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

        // 1. Parse binary items & monsters from ITEMS.DAT / ITEM###.DAT / MONST*.DAT.
        List<FruaItemRecord> rawItems = DiscoverAndParseItems(sourceDir);
        List<FruaMonsterRecord> rawMonsters = DiscoverAndParseMonsters(sourceDir);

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

        // 2. Extract and convert .DAX / .TLB / loose art files into 8-bit RGBA PNGs.
        (Dictionary<int, string> pictureById, Dictionary<int, string> figureById, int assetCount) = WriteArtModule(
            sourceDir,
            artDir,
            artModuleId,
            title,
            warnings);

        // 3. Parse GEO###.DAT maps, STRG###.DAT string banks, and LEVEL###.DAT / EVENT###.DAT event tables.
        List<FruaGeoLevel> geoLevels = DiscoverAndParseGeoLevels(sourceDir, warnings);
        Dictionary<int, Dictionary<int, string>> stringsByLevel = DiscoverAndParseStrings(sourceDir);
        Dictionary<int, List<FruaEventRecord>> eventsByLevel = DiscoverAndParseEvents(sourceDir);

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
            JsonSerializer.Serialize(report, ReportJsonOptions),
            new UTF8Encoding(false));

        return report;
    }

    private static FruaGameHeader? ReadGameHeader(string sourceDir)
    {
        foreach (string file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.TopDirectoryOnly))
        {
            if (Path.GetFileName(file).Equals("GAME.DAT", StringComparison.OrdinalIgnoreCase))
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

    private static List<FruaItemRecord> DiscoverAndParseItems(string sourceDir)
    {
        List<FruaItemRecord> items = [];
        foreach (string file in EnumerateDatFiles(sourceDir))
        {
            string name = Path.GetFileName(file);
            if (name.StartsWith("ITEM", StringComparison.OrdinalIgnoreCase))
            {
                items.AddRange(FruaDatabaseParser.ParseItems(File.ReadAllBytes(file), Path.GetRelativePath(sourceDir, file)));
            }
        }

        return items;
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

    private static Dictionary<int, Dictionary<int, string>> DiscoverAndParseStrings(string sourceDir)
    {
        Dictionary<int, Dictionary<int, string>> result = [];
        foreach (string file in EnumerateDatFiles(sourceDir))
        {
            string name = Path.GetFileName(file);
            if (!name.StartsWith("STRG", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            int levelNum = FruaGeoParser.ExtractTrailingNumber(name, 1);
            result[levelNum] = FruaEventParser.ParseStrings(File.ReadAllBytes(file));
        }

        return result;
    }

    private static Dictionary<int, List<FruaEventRecord>> DiscoverAndParseEvents(string sourceDir)
    {
        Dictionary<int, List<FruaEventRecord>> result = [];
        foreach (string file in EnumerateDatFiles(sourceDir))
        {
            string name = Path.GetFileName(file);
            if (!name.StartsWith("LEVEL", StringComparison.OrdinalIgnoreCase)
                && !name.StartsWith("EVENT", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            int levelNum = FruaGeoParser.ExtractTrailingNumber(name, 1);
            List<FruaEventRecord> parsed = FruaEventParser.ParseEvents(File.ReadAllBytes(file), levelNum, Path.GetRelativePath(sourceDir, file));
            if (!result.TryGetValue(levelNum, out List<FruaEventRecord>? existing))
            {
                result[levelNum] = parsed;
            }
            else
            {
                existing.AddRange(parsed);
            }
        }

        return result;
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
            requires.Add(new JsonObject { ["id"] = baseRulesetId, ["version"] = "^0.1.0" });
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
                new JsonObject { ["type"] = "race", ["id"] = "human", ["name"] = "Human" },
            });
            WriteJson(rulesDir, "classes.json", new JsonArray
            {
                UafDatabaseConverter.BuildFallbackFighterClass(profile),
            });
            profile.KnownRacesByKey["human"] = $"{rulesModuleId}:human";
            profile.KnownClassesByKey["fighter"] = $"{rulesModuleId}:fighter";
        }

        // Convert items (emitting `patch` or `extends` onto base ruleset when matching!).
        JsonArray itemsJson = [];
        JsonArray patchesJson = [];
        HashSet<string> usedItemIds = new(StringComparer.Ordinal);
        HashSet<string> usedPatchIds = new(StringComparer.Ordinal);
        int itemsCount = 0;
        int itemOverrides = 0;

        foreach (FruaItemRecord rec in rawItems)
        {
            string? baseMatch = ResolveBaseMatch(rec.ExtendsBaseId, rec.Name, profile.KnownItemsByKey, profile.UsesBaseRuleset);

            if (rec.IsPatchOverride && baseMatch is not null && profile.UsesBaseRuleset)
            {
                string patchId = EnsureUnique($"patch_item_{UafTextParser.ToDefinitionId(rec.Name, "item")}", usedPatchIds);
                JsonObject setFields = BuildItemFields(rec, profile, forPatch: true);
                patchesJson.Add(new JsonObject
                {
                    ["type"] = "patch",
                    ["id"] = patchId,
                    ["target_type"] = "item",
                    ["target"] = baseMatch,
                    ["set"] = setFields,
                });
                itemRefByIndex[rec.Index] = baseMatch;
                itemOverrides++;
                continue;
            }

            string localId = EnsureUnique(UafTextParser.ToDefinitionId(rec.Name, "item"), usedItemIds);
            JsonObject itemObj = BuildItemFields(rec, profile, forPatch: false);
            itemObj["type"] = "item";
            itemObj["id"] = localId;

            if (baseMatch is not null && profile.UsesBaseRuleset)
            {
                itemObj["extends"] = baseMatch;
                itemOverrides++;
            }

            itemsJson.Add(itemObj);
            string qualified = profile.QualifyInContent(localId);
            itemRefByIndex[rec.Index] = qualified;
            profile.KnownItemsByKey.TryAdd(localId, qualified);
            profile.KnownItemsByKey.TryAdd(rec.Name, qualified);
            itemsCount++;
        }

        // Convert monsters (emitting `patch` or `extends` onto base ruleset when matching!).
        JsonArray monstersJson = [];
        HashSet<string> usedMonsterIds = new(StringComparer.Ordinal);
        int monstersCount = 0;
        int monsterOverrides = 0;

        foreach (FruaMonsterRecord rec in rawMonsters)
        {
            string? baseMatch = ResolveBaseMatch(rec.ExtendsBaseId, rec.Name, profile.KnownMonstersByKey, profile.UsesBaseRuleset);

            if (rec.IsPatchOverride && baseMatch is not null && profile.UsesBaseRuleset)
            {
                string patchId = EnsureUnique($"patch_monster_{UafTextParser.ToDefinitionId(rec.Name, "monster")}", usedPatchIds);
                JsonObject setFields = BuildMonsterFields(rec, profile, forPatch: true);
                patchesJson.Add(new JsonObject
                {
                    ["type"] = "patch",
                    ["id"] = patchId,
                    ["target_type"] = "monster",
                    ["target"] = baseMatch,
                    ["set"] = setFields,
                });
                monsterRefByIndex[rec.Index] = baseMatch;
                if (rec.IconId > 0)
                {
                    monsterIconIds[baseMatch] = rec.IconId;
                }

                monsterOverrides++;
                continue;
            }

            string localId = EnsureUnique(UafTextParser.ToDefinitionId(rec.Name, "monster"), usedMonsterIds);
            JsonObject monObj = BuildMonsterFields(rec, profile, forPatch: false);
            monObj["type"] = "monster";
            monObj["id"] = localId;

            if (baseMatch is not null && profile.UsesBaseRuleset)
            {
                monObj["extends"] = baseMatch;
                monsterOverrides++;
            }

            monstersJson.Add(monObj);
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

        // Ensure standalone mode has at least one monster if combat events exist without MONST*.DAT.
        if (!profile.UsesBaseRuleset && monstersJson.Count == 0)
        {
            monstersJson.Add(new JsonObject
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
                    new JsonObject { ["action"] = "monster_attack", ["name"] = "attack", ["damage"] = "1d6" },
                    new JsonObject { ["action"] = "close" },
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
        string kind = rec.LocationCode switch
        {
            1 => "weapon",
            2 => "armour",
            3 => "shield",
            4 => "helm",
            5 => "ring",
            6 => "boots",
            7 => "cloak",
            8 => "consumable",
            9 => "key",
            _ when rec.Usable => "consumable",
            _ => "gear",
        };

        JsonObject obj = new()
        {
            ["name"] = rec.Name,
            ["cost"] = Math.Max(0, rec.Cost),
            ["weight"] = Math.Max(0, rec.Weight),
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

        if (kind == "weapon" && rec.DamageCount > 0 && rec.DamageSides > 0)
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
            modifiers.Add(new JsonObject
            {
                ["check"] = FormatRulesetRef(profile.AttackCheck, profile),
                ["value"] = rec.AttackBonus.ToString(CultureInfo.InvariantCulture),
            });
        }

        int acDelta = 0;
        if (kind == "armour" && rec.AcBase > 0 && rec.AcBase < 10)
        {
            acDelta -= (10 - rec.AcBase);
        }

        if (kind == "shield" && rec.AcBonus == 0)
        {
            acDelta -= 1;
        }

        if (rec.AcBonus != 0)
        {
            acDelta -= Math.Abs(rec.AcBonus);
        }

        if (acDelta != 0 && profile.DerivedStats.Contains("ac"))
        {
            modifiers.Add(new JsonObject
            {
                ["stat"] = "ac",
                ["value"] = acDelta.ToString(CultureInfo.InvariantCulture),
            });
        }

        if (modifiers.Count > 0)
        {
            obj["modifiers"] = modifiers;
        }

        if (rec.Usable || kind == "consumable")
        {
            obj["use"] = new JsonObject
            {
                ["operations"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["op"] = "heal",
                        ["track"] = FormatRulesetRef(profile.HitPointsTrack, profile),
                        ["amount"] = "1d8 + 1",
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
                1 => "'small'",
                3 => "'large'",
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
            actions.Add(new JsonObject
            {
                ["action"] = atkRef,
                ["name"] = atk.Verb,
                ["damage"] = FormatDice(atk.Count, atk.Sides, atk.Bonus),
            });
        }

        if (actions.Count == 0)
        {
            actions.Add(new JsonObject
            {
                ["action"] = atkRef,
                ["name"] = "attack",
                ["damage"] = "1d6",
            });
        }

        if (profile.MonsterCloseAction is not null)
        {
            actions.Add(new JsonObject { ["action"] = FormatRulesetRef(profile.MonsterCloseAction, profile) });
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
                mods.Add(new JsonObject
                {
                    ["damage_type"] = dmgType,
                    ["multiplier"] = "0",
                });
            }

            obj["modifiers"] = mods;
        }

        return obj;
    }

    private static (Dictionary<int, string> PictureById, Dictionary<int, string> FigureById, int AssetCount) WriteArtModule(
        string sourceDir,
        string artDir,
        string artModuleId,
        string title,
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

        // Emit starter fallback wall_set, overland tilesheet, hero, foe, and icons.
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

        // Extract images from .DAX and .TLB archives.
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

                    assets.Add(def);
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

                assets.Add(asFigure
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
                    });

                int num = FruaGeoParser.ExtractTrailingNumber(stem, 0);
                string qualified = $"{artModuleId}:{assetId}";
                if (num > 0)
                {
                    if (asFigure) figureById.TryAdd(num, qualified);
                    pictureById.TryAdd(num, qualified);
                }
            }
        }

        WriteJson(artDir, "assets.json", assets);
        return (pictureById, figureById, assets.Count - 1);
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
        List<string> warnings,
        List<FruaTodoItem> todos)
    {
        Directory.CreateDirectory(campaignDir);

        JsonArray requires = [];
        if (!string.IsNullOrWhiteSpace(baseRulesetId))
        {
            requires.Add(new JsonObject { ["id"] = baseRulesetId, ["version"] = "^0.1.0" });
            requires.Add(new JsonObject { ["id"] = rulesModuleId, ["version"] = "^0.1.0" });
        }
        else
        {
            requires.Add(new JsonObject { ["id"] = rulesModuleId, ["version"] = "^0.1.0" });
        }

        requires.Add(new JsonObject { ["id"] = artModuleId, ["version"] = "^0.1.0" });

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

        // Index area IDs by level number.
        Dictionary<int, string> areaIdByLevel = [];
        HashSet<string> usedAreaIds = new(StringComparer.Ordinal);
        foreach (FruaGeoLevel level in geoLevels)
        {
            string candidate = UafTextParser.ToDefinitionId(level.Name, $"level_{level.LevelNumber}");
            string areaId = EnsureUnique(candidate, usedAreaIds);
            areaIdByLevel[level.LevelNumber] = areaId;
        }

        if (areaIdByLevel.Count == 0)
        {
            areaIdByLevel[1] = "level_1";
        }

        // Index all events by (levelNumber, eventIndex) -> local Tales event ID.
        Dictionary<(int Level, int Index), string> eventIdLookup = [];
        Dictionary<(int Level, int Index), bool> eventOnceLookup = [];
        foreach ((int levelNum, List<FruaEventRecord> list) in eventsByLevel)
        {
            foreach (FruaEventRecord ev in list)
            {
                string id = $"l{levelNum}_ev{ev.EventIndex}";
                eventIdLookup[(levelNum, ev.EventIndex)] = id;
                eventOnceLookup[(levelNum, ev.EventIndex)] = ev.DoOnlyOnce;
            }
        }

        // Default starting hero NPC + extra joinable companion NPCs referenced by AddNpc events.
        JsonArray npcs = [];
        HashSet<string> usedNpcIds = new(StringComparer.Ordinal);
        Dictionary<int, string> npcIdByIndex = [];
        string heroId = EnsureUnique("adventurer", usedNpcIds);
        npcs.Add(BuildNpcDefinition(heroId, "Adventurer", hp: 18, gold: 100, profile));

        // Convert all events across all levels.
        JsonArray eventsJson = [];
        JsonArray encountersJson = [];
        JsonArray lootTablesJson = [];
        Dictionary<string, JsonObject> variablesById = new(StringComparer.Ordinal);
        HashSet<string> usedEncounterIds = new(StringComparer.Ordinal);
        HashSet<string> usedLootIds = new(StringComparer.Ordinal);

        foreach ((int levelNum, List<FruaEventRecord> list) in eventsByLevel.OrderBy(kv => kv.Key))
        {
            Dictionary<int, string> strings = stringsByLevel.GetValueOrDefault(levelNum) ?? [];
            foreach (FruaEventRecord ev in list.OrderBy(e => e.EventIndex))
            {
                string eventId = eventIdLookup[(levelNum, ev.EventIndex)];
                JsonObject converted = ConvertEvent(
                    eventId,
                    ev,
                    strings,
                    profile,
                    eventIdLookup,
                    areaIdByLevel,
                    itemRefByIndex,
                    monsterRefByIndex,
                    pictureById,
                    npcIdByIndex,
                    npcs,
                    usedNpcIds,
                    variablesById,
                    encountersJson,
                    usedEncounterIds,
                    lootTablesJson,
                    usedLootIds,
                    warnings,
                    todos);
                eventsJson.Add(converted);
            }
        }

        // Convert GEO levels -> Tales areas.
        JsonArray areasJson = [];
        bool needsOverlandTileset = false;
        foreach (FruaGeoLevel level in geoLevels)
        {
            string areaId = areaIdByLevel[level.LevelNumber];
            JsonObject area = ConvertGeoArea(areaId, level, artModuleId, profile, eventIdLookup, eventOnceLookup, out bool isOverland);
            if (isOverland)
            {
                needsOverlandTileset = true;
            }

            areasJson.Add(area);
        }

        if (areasJson.Count == 0)
        {
            areasJson.Add(new JsonObject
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

        // Build figures linking monster icons decoded from .TLB/.DAX -> monster definitions.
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
            figures.Add(new JsonObject
            {
                ["type"] = "figure",
                ["id"] = figId,
                ["monster"] = qualifiedMonster,
                ["sprite"] = spriteRef,
                ["icon"] = spriteRef == $"{artModuleId}:foe" ? $"{artModuleId}:foe_icon" : spriteRef,
            });
        }

        figures.Add(new JsonObject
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
                    ["entry"] = "start",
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
            campaignDefs.Add(new JsonObject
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
            foreach (JsonObject v in variablesById.Values) vArr.Add(v);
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

    private static JsonObject ConvertGeoArea(
        string areaId,
        FruaGeoLevel level,
        string artModuleId,
        UafRulesetProfile profile,
        Dictionary<(int Level, int Index), string> eventIdLookup,
        Dictionary<(int Level, int Index), bool> eventOnceLookup,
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
                    byte tile = level.Cells[y * level.Width + x].OverlandTile;
                    row.Append(tile switch
                    {
                        1 => '+',
                        2 => '~',
                        3 => '#',
                        _ => '.',
                    });
                }

                layer.Add(row.ToString());
            }

            area["tilemap"] = new JsonObject
            {
                ["tileset"] = "overland",
                ["layers"] = new JsonArray { layer },
            };
        }
        else
        {
            area["wall_set"] = $"{artModuleId}:wall_set";
            int[,] horiz = new int[level.Width, level.Height + 1];
            int[,] vert = new int[level.Width + 1, level.Height];
            JsonArray lockedDoors = [];
            HashSet<string> lockedKeys = new(StringComparer.Ordinal);

            // Solid outer perimeter by default; interior walls come from cell nibbles.
            for (int x = 0; x < level.Width; x++)
            {
                horiz[x, 0] = 1;
                horiz[x, level.Height] = 1;
            }

            for (int y = 0; y < level.Height; y++)
            {
                vert[0, y] = 1;
                vert[level.Width, y] = 1;
            }

            foreach (FruaGeoCell cell in level.Cells)
            {
                int n = FruaGeoParser.ClassifyWallNibble(cell.NorthWall);
                int e = FruaGeoParser.ClassifyWallNibble(cell.EastWall);
                int s = FruaGeoParser.ClassifyWallNibble(cell.SouthWall);
                int w = FruaGeoParser.ClassifyWallNibble(cell.WestWall);

                ApplyEdge(horiz, cell.X, cell.Y, n, cell.X, cell.Y, "north", lockedDoors, lockedKeys, profile);
                ApplyEdge(vert, cell.X + 1, cell.Y, e, cell.X, cell.Y, "east", lockedDoors, lockedKeys, profile);
                ApplyEdge(horiz, cell.X, cell.Y + 1, s, cell.X, cell.Y, "south", lockedDoors, lockedKeys, profile);
                ApplyEdge(vert, cell.X, cell.Y, w, cell.X, cell.Y, "west", lockedDoors, lockedKeys, profile);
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
                        1 => "--",
                        2 => "DD",
                        3 => "SS",
                        _ => "  ",
                    });
                    hLine.Append('+');
                }

                rows.Add(hLine.ToString());

                if (y < level.Height)
                {
                    StringBuilder vLine = new(level.Width * 3 + 1);
                    for (int x = 0; x <= level.Width; x++)
                    {
                        vLine.Append(vert[x, y] switch
                        {
                            1 => '|',
                            2 => 'D',
                            3 => 'S',
                            _ => ' ',
                        });
                        if (x < level.Width)
                        {
                            vLine.Append("  ");
                        }
                    }

                    rows.Add(vLine.ToString());
                }
            }

            area["map"] = rows;
            if (lockedDoors.Count > 0)
            {
                area["doors"] = lockedDoors;
            }
        }

        // Convert cell metadata (zones, darkness, antimagic, spinner, event triggers).
        JsonArray cellsJson = [];
        foreach (FruaGeoCell cell in level.Cells)
        {
            JsonObject cellObj = new()
            {
                ["at"] = new JsonArray(cell.X, cell.Y),
            };
            bool hasAny = false;

            if (cell.Zone > 0)
            {
                cellObj["zone"] = $"zone_{cell.Zone}";
                hasAny = true;
            }

            if (cell.Darkness)
            {
                cellObj["darkness"] = true;
                hasAny = true;
            }

            if (cell.Antimagic)
            {
                cellObj["antimagic"] = true;
                hasAny = true;
            }

            if (cell.Spinner)
            {
                cellObj["spinner"] = true;
                hasAny = true;
            }

            if (cell.EventIndex > 0 && eventIdLookup.TryGetValue((level.LevelNumber, cell.EventIndex), out string? evId))
            {
                cellObj["event"] = evId;
                if (eventOnceLookup.GetValueOrDefault((level.LevelNumber, cell.EventIndex)))
                {
                    cellObj["once"] = true;
                }

                hasAny = true;
            }

            if (hasAny)
            {
                cellsJson.Add(cellObj);
            }
        }

        if (cellsJson.Count > 0)
        {
            area["cells"] = cellsJson;
        }

        area["entries"] = new JsonObject
        {
            ["start"] = new JsonObject
            {
                ["at"] = new JsonArray(level.EntryX, level.EntryY),
                ["facing"] = level.EntryFacing,
            },
        };

        return area;
    }

    private static void ApplyEdge(
        int[,] grid,
        int gx,
        int gy,
        int code,
        int cellX,
        int cellY,
        string facing,
        JsonArray lockedDoors,
        HashSet<string> lockedKeys,
        UafRulesetProfile profile)
    {
        if (code == 0)
        {
            return;
        }

        int mapCode = code == 4 ? 2 : code;
        if (mapCode > grid[gx, gy])
        {
            grid[gx, gy] = mapCode;
        }

        if (code == 4)
        {
            // Canonicalize shared edge key so a locked door declared on both adjacent cells emits once.
            string canonical = facing switch
            {
                "south" => $"h:{cellX},{cellY + 1}",
                "north" => $"h:{cellX},{cellY}",
                "east" => $"v:{cellX + 1},{cellY}",
                _ => $"v:{cellX},{cellY}",
            };
            if (lockedKeys.Add(canonical))
            {
                lockedDoors.Add(new JsonObject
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
    }

    private static JsonObject ConvertEvent(
        string eventId,
        FruaEventRecord rec,
        Dictionary<int, string> strings,
        UafRulesetProfile profile,
        Dictionary<(int Level, int Index), string> eventIdLookup,
        Dictionary<int, string> areaIdByLevel,
        Dictionary<int, string> itemRefByIndex,
        Dictionary<int, string> monsterRefByIndex,
        Dictionary<int, string> pictureById,
        Dictionary<int, string> npcIdByIndex,
        JsonArray npcs,
        HashSet<string> usedNpcIds,
        Dictionary<string, JsonObject> variablesById,
        JsonArray encounters,
        HashSet<string> usedEncounterIds,
        JsonArray lootTables,
        HashSet<string> usedLootIds,
        List<string> warnings,
        List<FruaTodoItem> todos)
    {
        string text = rec.TextStringId > 0 && strings.TryGetValue(rec.TextStringId, out string? foundText)
            ? foundText
            : $"FRUA {rec.EventType} event #{rec.EventIndex}.";
        string? nextRef = rec.NextEventIndex > 0 ? eventIdLookup.GetValueOrDefault((rec.LevelNumber, rec.NextEventIndex)) : null;
        string? failRef = rec.FailEventIndex > 0 ? eventIdLookup.GetValueOrDefault((rec.LevelNumber, rec.FailEventIndex)) : null;
        string? picRef = rec.PictureId > 0 ? pictureById.GetValueOrDefault(rec.PictureId) : null;

        JsonObject ev = rec.EventType switch
        {
            FruaEventType.TextStatement or FruaEventType.SmallTown or FruaEventType.TavernTales =>
                BuildTextEvent(eventId, text, nextRef),

            FruaEventType.Combat => BuildCombatEvent(eventId, rec, profile, nextRef, failRef, monsterRefByIndex, encounters, usedEncounterIds),

            FruaEventType.Camp => BuildRestEvent(eventId, rec, text, profile, nextRef, monsterRefByIndex, encounters, usedEncounterIds),

            FruaEventType.GiveTreasure => BuildTreasureEvent(eventId, rec, profile, nextRef, itemRefByIndex, lootTables, usedLootIds),

            FruaEventType.Tavern => BuildSimpleChainEvent(eventId, "tavern", text, nextRef, o => o["currency"] = profile.Currency),

            FruaEventType.Temple => BuildTempleEvent(eventId, rec, text, profile, nextRef),

            FruaEventType.Shop => BuildShopEvent(eventId, rec, text, profile, nextRef, itemRefByIndex),

            FruaEventType.TrainingHall => BuildSimpleChainEvent(eventId, "training", text, nextRef),

            FruaEventType.Vault => BuildSimpleChainEvent(eventId, "vault", text, nextRef),

            FruaEventType.QuestionYesNo => BuildYesNoEvent(eventId, text, nextRef, failRef),

            FruaEventType.QuestionList or FruaEventType.QuestionButton => BuildMenuEvent(eventId, rec, text, strings, eventIdLookup),

            FruaEventType.Damage => BuildEffectEvent(eventId, "damage", rec, profile, nextRef),

            FruaEventType.Heal => BuildEffectEvent(eventId, "heal", rec, profile, nextRef),

            FruaEventType.TransferModule => BuildTeleportEvent(eventId, rec, areaIdByLevel, nextRef, warnings),

            FruaEventType.WhoTries => BuildWhoTriesEvent(eventId, text, profile, nextRef, failRef),

            FruaEventType.WhoPays => BuildWhoPaysEvent(eventId, rec, text, profile, nextRef, failRef, itemRefByIndex),

            FruaEventType.QuestStage => BuildSetEvent(eventId, rec, nextRef, variablesById),

            FruaEventType.LogicBlock => BuildBranchEvent(eventId, rec, nextRef, failRef, variablesById, todos),

            FruaEventType.GiveItem => BuildGiveEvent(eventId, rec, profile, nextRef, itemRefByIndex),

            FruaEventType.TakeItem => BuildTakeEvent(eventId, rec, profile, nextRef, failRef, itemRefByIndex),

            FruaEventType.AddNpc => BuildJoinEvent(eventId, rec, profile, nextRef, failRef, npcIdByIndex, npcs, usedNpcIds),

            FruaEventType.RemoveNpc => BuildDismissEvent(eventId, rec, nextRef, failRef, npcIdByIndex),

            FruaEventType.GainExperience => BuildExperienceEvent(eventId, rec, text, nextRef),

            FruaEventType.End => new JsonObject
            {
                ["type"] = "event",
                ["id"] = eventId,
                ["kind"] = "end",
                ["text"] = text,
            },

            _ => BuildUnmappedOpcodeTodo(eventId, rec, text, nextRef, todos),
        };

        if (picRef is not null && SupportsPicture(ev["kind"]!.GetValue<string>()))
        {
            ev["picture"] = picRef;
        }

        return ev;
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
        string? onLose,
        Dictionary<int, string> monsterRefByIndex,
        JsonArray encounters,
        HashSet<string> usedEncounterIds)
    {
        string monsterRef = monsterRefByIndex.GetValueOrDefault(rec.Param1)
            ?? profile.KnownMonstersByKey.Values.First();
        int count = Math.Max(1, (int)rec.Param2);

        string encId = EnsureUnique($"enc_{eventId}", usedEncounterIds);
        encounters.Add(new JsonObject
        {
            ["type"] = "encounter",
            ["id"] = encId,
            ["name"] = $"Encounter {rec.EventIndex}",
            ["monsters"] = new JsonArray
            {
                new JsonObject
                {
                    ["monster"] = monsterRef,
                    ["count"] = count.ToString(CultureInfo.InvariantCulture),
                },
            },
        });

        JsonObject ev = new()
        {
            ["type"] = "event",
            ["id"] = eventId,
            ["kind"] = "combat",
            ["encounter"] = encId,
        };
        if (onWin is not null) ev["on_win"] = onWin;
        if (onLose is not null) ev["on_lose"] = onLose;
        return ev;
    }

    private static JsonObject BuildRestEvent(
        string eventId,
        FruaEventRecord rec,
        string text,
        UafRulesetProfile profile,
        string? nextRef,
        Dictionary<int, string> monsterRefByIndex,
        JsonArray encounters,
        HashSet<string> usedEncounterIds)
    {
        JsonArray tracks = [profile.HitPointsTrack];
        foreach (string t in profile.SpellTracksByLevel.OrderBy(kv => kv.Key).Select(kv => kv.Value))
        {
            tracks.Add(t);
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

        if (rec.Param1 > 0 && profile.Resting is not null)
        {
            ev["resting"] = profile.Resting;
            ev["periods"] = (int)rec.Param1;
        }

        // Param2 = ambush percent (1..100), Param3 = ambush monster index.
        if (rec.Param2 > 0)
        {
            string monsterRef = monsterRefByIndex.GetValueOrDefault(rec.Param3)
                ?? profile.KnownMonstersByKey.Values.First();
            string encId = EnsureUnique($"enc_{eventId}_ambush", usedEncounterIds);
            encounters.Add(new JsonObject
            {
                ["type"] = "encounter",
                ["id"] = encId,
                ["name"] = "Camp Ambush",
                ["monsters"] = new JsonArray
                {
                    new JsonObject { ["monster"] = monsterRef, ["count"] = "1" },
                },
            });
            ev["ambush"] = new JsonObject
            {
                ["chance"] = Math.Clamp(rec.Param2 / 100.0, 0.01, 1.0),
                ["encounter"] = encId,
            };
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
        JsonObject ev = new() { ["type"] = "event", ["id"] = eventId, ["kind"] = "treasure" };

        // Param1 = gold amount, Param2 = item index 1, Param3 = item index 2 (if Param4 > 0, weighted loot table!).
        if (rec.Param4 > 0 && itemRefByIndex.TryGetValue(rec.Param2, out string? tableItem))
        {
            string tableId = EnsureUnique($"loot_{eventId}", usedLootIds);
            JsonObject table = new()
            {
                ["type"] = "loot-table",
                ["id"] = tableId,
                ["name"] = $"Treasure {rec.EventIndex}",
                ["rolls"] = "1",
                ["entries"] = new JsonArray
                {
                    new JsonObject { ["item"] = tableItem, ["weight"] = (int)rec.Param4 },
                    new JsonObject { ["nothing"] = true, ["weight"] = Math.Max(1, 100 - rec.Param4) },
                },
            };
            if (rec.Param1 > 0)
            {
                table["currency"] = profile.Currency;
                table["amount"] = rec.Param1.ToString(CultureInfo.InvariantCulture);
            }

            lootTables.Add(table);
            ev["loot_table"] = tableId;
        }
        else
        {
            if (rec.Param1 > 0)
            {
                ev["currency"] = profile.Currency;
                ev["amount"] = rec.Param1.ToString(CultureInfo.InvariantCulture);
            }

            JsonArray items = [];
            if (rec.Param2 > 0 && itemRefByIndex.TryGetValue(rec.Param2, out string? item1)) items.Add(item1);
            if (rec.Param3 > 0 && itemRefByIndex.TryGetValue(rec.Param3, out string? item2)) items.Add(item2);
            if (items.Count > 0) ev["items"] = items;

            if (ev["currency"] is null && ev["items"] is null)
            {
                ev["currency"] = profile.Currency;
                ev["amount"] = "10";
            }
        }

        if (nextRef is not null) ev["next"] = nextRef;
        return ev;
    }

    private static JsonObject BuildTempleEvent(string eventId, FruaEventRecord rec, string text, UafRulesetProfile profile, string? nextRef)
    {
        int healCost = rec.Param1 > 0 ? rec.Param1 : 10;
        JsonObject ev = new()
        {
            ["type"] = "event",
            ["id"] = eventId,
            ["kind"] = "temple",
            ["text"] = text,
            ["services"] = new JsonArray
            {
                new JsonObject
                {
                    ["label"] = "Cure Light Wounds",
                    ["cost"] = healCost.ToString(CultureInfo.InvariantCulture),
                    ["currency"] = profile.Currency,
                    ["operations"] = new JsonArray
                    {
                        new JsonObject { ["op"] = "heal", ["track"] = profile.HitPointsTrack, ["amount"] = "1d8" },
                    },
                },
            },
        };
        if (nextRef is not null) ev["next"] = nextRef;
        return ev;
    }

    private static JsonObject BuildShopEvent(
        string eventId,
        FruaEventRecord rec,
        string text,
        UafRulesetProfile profile,
        string? nextRef,
        Dictionary<int, string> itemRefByIndex)
    {
        JsonArray items = [];
        HashSet<string> added = new(StringComparer.Ordinal);
        foreach (int idx in new[] { rec.Param1, rec.Param2, rec.Param3, rec.Param4 })
        {
            if (idx > 0 && itemRefByIndex.TryGetValue(idx, out string? itemRef) && added.Add(itemRef))
            {
                items.Add(new JsonObject { ["item"] = itemRef });
            }
        }

        if (items.Count == 0)
        {
            foreach (string itemRef in profile.KnownItemsByKey.Values.Distinct(StringComparer.Ordinal).Take(6))
            {
                items.Add(new JsonObject { ["item"] = itemRef });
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

    private static JsonObject BuildYesNoEvent(string eventId, string text, string? yesRef, string? noRef)
    {
        JsonObject yesOpt = new() { ["label"] = "Yes" };
        if (yesRef is not null) yesOpt["next"] = yesRef;
        JsonObject noOpt = new() { ["label"] = "No" };
        if (noRef is not null) noOpt["next"] = noRef;

        return new JsonObject
        {
            ["type"] = "event",
            ["id"] = eventId,
            ["kind"] = "menu",
            ["text"] = text,
            ["options"] = new JsonArray { yesOpt, noOpt },
        };
    }

    private static JsonObject BuildMenuEvent(
        string eventId,
        FruaEventRecord rec,
        string text,
        Dictionary<int, string> strings,
        Dictionary<(int Level, int Index), string> eventIdLookup)
    {
        JsonArray options = [];
        for (int i = 0; i < rec.OptionEventIndices.Length; i++)
        {
            ushort optEv = rec.OptionEventIndices[i];
            ushort labelId = rec.OptionLabelStringIds[i];
            if (optEv == 0 && labelId == 0)
            {
                continue;
            }

            string label = labelId > 0 && strings.TryGetValue(labelId, out string? found) ? found : $"Option {i + 1}";
            JsonObject opt = new() { ["label"] = label };
            if (optEv > 0 && eventIdLookup.TryGetValue((rec.LevelNumber, optEv), out string? target))
            {
                opt["next"] = target;
            }

            options.Add(opt);
        }

        if (options.Count == 0)
        {
            options.Add(new JsonObject { ["label"] = "Continue" });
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

    private static JsonObject BuildEffectEvent(string eventId, string op, FruaEventRecord rec, UafRulesetProfile profile, string? nextRef)
    {
        int count = Math.Max(1, (int)rec.Param1);
        int sides = Math.Max(1, (int)rec.Param2);
        int bonus = rec.Param3;
        string amount = sides > 1 ? FormatDice((byte)count, (byte)sides, (sbyte)Math.Clamp(bonus, -128, 127)) : Math.Max(1, count + bonus).ToString(CultureInfo.InvariantCulture);

        JsonObject ev = new()
        {
            ["type"] = "event",
            ["id"] = eventId,
            ["kind"] = "effect",
            ["operations"] = new JsonArray
            {
                new JsonObject
                {
                    ["op"] = op,
                    ["track"] = profile.HitPointsTrack,
                    ["amount"] = amount,
                },
            },
        };
        if (nextRef is not null) ev["next"] = nextRef;
        return ev;
    }

    private static JsonObject BuildTeleportEvent(
        string eventId,
        FruaEventRecord rec,
        Dictionary<int, string> areaIdByLevel,
        string? nextRef,
        List<string> warnings)
    {
        int targetLevel = rec.Param1 > 0 ? rec.Param1 : rec.LevelNumber;
        if (!areaIdByLevel.TryGetValue(targetLevel, out string? areaId))
        {
            areaId = areaIdByLevel.Values.First();
            warnings.Add($"Transfer event '{eventId}' targeted missing level {targetLevel}; defaulted to '{areaId}'.");
        }

        JsonObject ev = new()
        {
            ["type"] = "event",
            ["id"] = eventId,
            ["kind"] = "teleport",
            ["area"] = areaId,
            ["entry"] = "start",
        };
        if (nextRef is not null) ev["next"] = nextRef;
        return ev;
    }

    private static JsonObject BuildWhoTriesEvent(string eventId, string text, UafRulesetProfile profile, string? onSuccess, string? onFailure)
    {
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
        UafRulesetProfile profile,
        string? onSuccess,
        string? onFailure,
        Dictionary<int, string> itemRefByIndex)
    {
        JsonObject ev = new()
        {
            ["type"] = "event",
            ["id"] = eventId,
            ["kind"] = "pay",
            ["member"] = rec.Param4 == 1 ? "party" : "choose",
            ["prompt"] = text,
        };

        if (rec.Param1 > 0)
        {
            ev["currency"] = profile.Currency;
            ev["amount"] = rec.Param1.ToString(CultureInfo.InvariantCulture);
        }

        if (rec.Param2 > 0 && itemRefByIndex.TryGetValue(rec.Param2, out string? itemRef))
        {
            ev["item"] = itemRef;
            if (rec.Param3 > 1)
            {
                ev["count"] = rec.Param3.ToString(CultureInfo.InvariantCulture);
            }
        }

        if (ev["currency"] is null && ev["item"] is null)
        {
            ev["currency"] = profile.Currency;
            ev["amount"] = "10";
        }

        if (onSuccess is not null) ev["on_success"] = onSuccess;
        if (onFailure is not null) ev["on_failure"] = onFailure;
        return ev;
    }

    private static JsonObject BuildSetEvent(string eventId, FruaEventRecord rec, string? nextRef, Dictionary<string, JsonObject> variablesById)
    {
        int questId = Math.Max(1, (int)rec.Param1);
        string varId = $"quest_{questId}";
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

        JsonObject ev = new()
        {
            ["type"] = "event",
            ["id"] = eventId,
            ["kind"] = "set",
            ["variable"] = varId,
            ["value"] = rec.Param2.ToString(CultureInfo.InvariantCulture),
        };
        if (nextRef is not null) ev["next"] = nextRef;
        return ev;
    }

    private static JsonObject BuildBranchEvent(
        string eventId,
        FruaEventRecord rec,
        string? onTrue,
        string? onFalse,
        Dictionary<string, JsonObject> variablesById,
        List<FruaTodoItem> todos)
    {
        int questId = Math.Max(1, (int)rec.Param1);
        string varId = $"quest_{questId}";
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

        if (onTrue is null)
        {
            todos.Add(new FruaTodoItem(
                Kind: "branch-target-missing",
                SourceFile: rec.SourceFile,
                RecordName: eventId,
                TargetPath: $"events.json#{eventId}",
                Reason: "FRUA Logic Block had no resolvable true-branch target; emitted placeholder text event."));
            return BuildTextEvent(eventId, $"[TODO: FRUA Logic Block #{rec.EventIndex} on {varId}]", onFalse);
        }

        JsonObject ev = new()
        {
            ["type"] = "event",
            ["id"] = eventId,
            ["kind"] = "branch",
            ["branches"] = new JsonArray
            {
                new JsonObject
                {
                    ["when"] = $"campaign.var.{varId} == {rec.Param2}",
                    ["next"] = onTrue,
                },
            },
        };
        if (onFalse is not null) ev["otherwise"] = onFalse;
        return ev;
    }

    private static JsonObject BuildGiveEvent(
        string eventId,
        FruaEventRecord rec,
        UafRulesetProfile profile,
        string? nextRef,
        Dictionary<int, string> itemRefByIndex)
    {
        string? itemRef = itemRefByIndex.GetValueOrDefault(rec.Param1) ?? profile.KnownItemsByKey.Values.FirstOrDefault();
        if (itemRef is null)
        {
            return BuildTextEvent(eventId, "You receive an item.", nextRef);
        }

        JsonObject ev = new()
        {
            ["type"] = "event",
            ["id"] = eventId,
            ["kind"] = "give",
            ["item"] = itemRef,
            ["count"] = Math.Max(1, (int)rec.Param2),
        };
        if (nextRef is not null) ev["next"] = nextRef;
        return ev;
    }

    private static JsonObject BuildTakeEvent(
        string eventId,
        FruaEventRecord rec,
        UafRulesetProfile profile,
        string? nextRef,
        string? onRefused,
        Dictionary<int, string> itemRefByIndex)
    {
        string? itemRef = itemRefByIndex.GetValueOrDefault(rec.Param1) ?? profile.KnownItemsByKey.Values.FirstOrDefault();
        if (itemRef is null)
        {
            return BuildTextEvent(eventId, "An item check occurs.", nextRef);
        }

        JsonObject ev = new()
        {
            ["type"] = "event",
            ["id"] = eventId,
            ["kind"] = "take",
            ["item"] = itemRef,
            ["count"] = Math.Max(1, (int)rec.Param2),
        };
        if (nextRef is not null) ev["next"] = nextRef;
        if (onRefused is not null) ev["on_refused"] = onRefused;
        return ev;
    }

    private static JsonObject BuildJoinEvent(
        string eventId,
        FruaEventRecord rec,
        UafRulesetProfile profile,
        string? nextRef,
        string? onRefused,
        Dictionary<int, string> npcIdByIndex,
        JsonArray npcs,
        HashSet<string> usedNpcIds)
    {
        int npcIndex = Math.Max(1, (int)rec.Param1);
        if (!npcIdByIndex.TryGetValue(npcIndex, out string? npcId))
        {
            npcId = EnsureUnique($"npc_{npcIndex}", usedNpcIds);
            npcs.Add(BuildNpcDefinition(npcId, $"Companion {npcIndex}", hp: 14, gold: 25, profile));
            npcIdByIndex[npcIndex] = npcId;
        }

        JsonObject ev = new() { ["type"] = "event", ["id"] = eventId, ["kind"] = "join", ["npc"] = npcId };
        if (nextRef is not null) ev["next"] = nextRef;
        if (onRefused is not null) ev["on_refused"] = onRefused;
        return ev;
    }

    private static JsonObject BuildDismissEvent(
        string eventId,
        FruaEventRecord rec,
        string? nextRef,
        string? onRefused,
        Dictionary<int, string> npcIdByIndex)
    {
        int npcIndex = Math.Max(1, (int)rec.Param1);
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
        if (onRefused is not null) ev["on_refused"] = onRefused;
        return ev;
    }

    private static JsonObject BuildExperienceEvent(string eventId, FruaEventRecord rec, string text, string? nextRef)
    {
        JsonObject ev = new()
        {
            ["type"] = "event",
            ["id"] = eventId,
            ["kind"] = "experience",
            ["amount"] = Math.Max(1, (int)rec.Param1).ToString(CultureInfo.InvariantCulture),
            ["text"] = text,
        };
        if (rec.Param2 != 0) ev["each"] = true;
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
            Reason: $"FRUA opcode {(byte)rec.EventType} ({rec.EventType}) requires manual conversion (for example FRUA Utilities or a custom hack); emitted placeholder text event.",
            Detail: $"params=[{rec.Param1},{rec.Param2},{rec.Param3},{rec.Param4}]"));

        return BuildTextEvent(eventId, text, nextRef);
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
                    new JsonObject { ["class"] = profile.DefaultClass, ["gain"] = hp },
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

    private static string? ResolveBaseMatch(string? explicitBase, string name, Dictionary<string, string> lookup, bool usesBase)
    {
        if (!usesBase)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(explicitBase))
        {
            if (lookup.TryGetValue(explicitBase, out string? exact)
                || lookup.TryGetValue(UafTextParser.ToDefinitionId(explicitBase, "def"), out exact))
            {
                return exact;
            }
        }

        if (lookup.TryGetValue(name, out string? byName)
            || lookup.TryGetValue(UafTextParser.ToDefinitionId(name, "def"), out byName))
        {
            return byName;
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
