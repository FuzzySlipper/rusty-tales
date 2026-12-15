using RustyTales.Core.Domains;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;

namespace RustyTales.Core.Authoring.Uaf;

/// <summary>Resolved ruleset references shared by database conversion and campaign design conversion.</summary>
internal sealed class UafRulesetProfile
{
    public required string RulesetId { get; init; }

    public required string ContentModuleId { get; init; }

    public required bool UsesBaseRuleset { get; init; }

    public required string Currency { get; init; }

    public required string HitPointsTrack { get; init; }

    public required Dictionary<int, string> SpellTracksByLevel { get; init; }

    public required string AttackCheck { get; init; }

    public required string SaveSpellCheck { get; init; }

    public required string TryCheck { get; init; }

    public required string MeleeAction { get; init; }

    public required string MonsterAttackAction { get; init; }

    public string? MonsterCloseAction { get; init; }

    public string? SpellDamageAction { get; init; }

    public bool SpellDamageNeedsRangeAndMissiles { get; init; }

    public string? SpellHealAction { get; init; }

    public required string Combat { get; init; }

    public string? Resting { get; init; }

    public required string Creation { get; init; }

    public required IReadOnlyList<string> Attributes { get; init; }

    public required IReadOnlyList<string> AllTracks { get; init; }

    public required IReadOnlyList<string> AllCurrencies { get; init; }

    public required HashSet<string> DerivedStats { get; init; }

    public required string DefaultRace { get; set; }

    public required string DefaultClass { get; set; }

    public required Dictionary<string, string> KnownClassesByKey { get; init; }

    public required Dictionary<string, string> KnownRacesByKey { get; init; }

    public required Dictionary<string, string> KnownItemsByKey { get; init; }

    public required Dictionary<string, string> KnownMonstersByKey { get; init; }

    public required Dictionary<string, string> KnownSpellsByKey { get; init; }

    public required Dictionary<string, UafConvertedSpellInfo> BaseSpellsByKey { get; init; }

    public string QualifyInContent(string localId) => $"{ContentModuleId}:{localId}";

    public string QualifyInRuleset(string localId) => $"{RulesetId}:{localId}";
}

internal sealed record UafConvertedSpellInfo(
    string QualifiedId,
    string? HealAmount,
    bool HasCombatEffect,
    string? HealTrack = null);

internal sealed class UafDatabaseResult
{
    public required UafRulesetProfile Profile { get; init; }

    public required Dictionary<string, JsonArray> ModuleFiles { get; init; }

    public required Dictionary<string, UafIconSpec> MonsterIcons { get; init; }

    public required int RacesCount { get; init; }

    public required int ClassesCount { get; init; }

    public required int ItemsCount { get; init; }

    public required int MonstersCount { get; init; }

    public required int SpellsCount { get; init; }

    public required int SpecialAbilitiesMapped { get; init; }
}

/// <summary>
/// Converts Dungeon Craft (UAF) flat-text database files (<c>races.txt</c>,
/// <c>baseclass.txt</c>, <c>classes.txt</c>, <c>items.txt</c>,
/// <c>monsters.txt</c>, <c>spells.txt</c>, <c>specialAbilities.txt</c>) into
/// either a standalone Rusty Tales ruleset module or an extension module
/// layered on a base ruleset such as <c>classic</c>.
/// </summary>
internal static class UafDatabaseConverter
{
    private static readonly string[] ScriptFieldPrefixes =
    [
        "activate script",
        "begin script",
        "end script",
        "savingThrowScript",
        "script",
    ];

    public static UafDatabaseResult Convert(
        string sourceDirectory,
        string contentModuleId,
        string? baseRulesetId,
        RuleSet? baseRuleset,
        List<string> warnings,
        List<UafTodoItem> todos)
    {
        UafRulesetProfile profile = BuildProfile(contentModuleId, baseRulesetId, baseRuleset);
        Dictionary<string, JsonArray> files = [];
        Dictionary<string, UafIconSpec> monsterIcons = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, UafConvertedSpellInfo> convertedSpells = new(StringComparer.OrdinalIgnoreCase);

        int specialAbilitiesMapped = 0;
        if (FindDatabaseFile(sourceDirectory, "specialAbilities.txt") is string saPath)
        {
            specialAbilitiesMapped = AnalyzeSpecialAbilities(saPath, sourceDirectory, contentModuleId, todos);
        }

        Dictionary<string, UafRecord> baseClassesByName = ReadBaseClasses(sourceDirectory);
        List<UafRecord> classRecords = ReadRecordsIfPresent(sourceDirectory, "classes.txt");
        List<UafRecord> raceRecords = ReadRecordsIfPresent(sourceDirectory, "races.txt");
        List<UafRecord> itemRecords = ReadRecordsIfPresent(sourceDirectory, "items.txt");
        List<UafRecord> monsterRecords = ReadRecordsIfPresent(sourceDirectory, "monsters.txt");
        List<UafRecord> spellRecords = ReadRecordsIfPresent(sourceDirectory, "spells.txt");

        JsonArray classesJson = ConvertClasses(baseClassesByName, classRecords, profile, warnings, todos, out List<string> newClassLocalIds);
        JsonArray racesJson = ConvertRaces(raceRecords, profile, newClassLocalIds, todos);

        if (!profile.UsesBaseRuleset)
        {
            files["stats.json"] = BuildStandaloneCoreDefinitions(newClassLocalIds);
        }

        if (racesJson.Count > 0)
        {
            files["races.json"] = racesJson;
        }

        if (classesJson.Count > 0)
        {
            files["classes.json"] = classesJson;
        }

        // Convert spells before items so usable items referencing spells can resolve exact effects cleanly.
        JsonArray spellsJson = ConvertSpells(spellRecords, profile, convertedSpells, warnings, todos);
        if (spellsJson.Count > 0)
        {
            files["spells.json"] = spellsJson;
        }

        JsonArray itemsJson = ConvertItems(itemRecords, profile, convertedSpells, warnings, todos);
        if (itemsJson.Count > 0)
        {
            files["items.json"] = itemsJson;
        }

        JsonArray monstersJson = ConvertMonsters(monsterRecords, profile, monsterIcons, warnings, todos);
        if (monstersJson.Count > 0)
        {
            files["monsters.json"] = monstersJson;
        }

        return new UafDatabaseResult
        {
            Profile = profile,
            ModuleFiles = files,
            MonsterIcons = monsterIcons,
            RacesCount = racesJson.Count,
            ClassesCount = classesJson.Count,
            ItemsCount = itemsJson.Count,
            MonstersCount = monstersJson.Count,
            SpellsCount = spellsJson.Count,
            SpecialAbilitiesMapped = specialAbilitiesMapped,
        };
    }

    public static string? FindDatabaseFile(string sourceDirectory, string fileName)
    {
        foreach (string candidateDir in new[] { sourceDirectory, Path.Combine(sourceDirectory, "Data"), Path.Combine(sourceDirectory, "data") })
        {
            if (!Directory.Exists(candidateDir))
            {
                continue;
            }

            string direct = Path.Combine(candidateDir, fileName);
            if (File.Exists(direct))
            {
                return direct;
            }

            foreach (string file in Directory.EnumerateFiles(candidateDir))
            {
                if (string.Equals(Path.GetFileName(file), fileName, StringComparison.OrdinalIgnoreCase))
                {
                    return file;
                }
            }
        }

        return null;
    }

    private static List<UafRecord> ReadRecordsIfPresent(string sourceDirectory, string fileName)
    {
        string? path = FindDatabaseFile(sourceDirectory, fileName);
        return path is null ? [] : UafTextParser.ParseFile(path, Path.GetRelativePath(sourceDirectory, path));
    }

    private static Dictionary<string, UafRecord> ReadBaseClasses(string sourceDirectory)
    {
        Dictionary<string, UafRecord> result = new(StringComparer.OrdinalIgnoreCase);
        foreach (UafRecord record in ReadRecordsIfPresent(sourceDirectory, "baseclass.txt"))
        {
            string? name = record.First("name");
            if (!string.IsNullOrWhiteSpace(name))
            {
                result[UafTextParser.DisplayName(name)] = record;
                result[name] = record;
            }
        }

        return result;
    }

    internal static UafRulesetProfile BuildProfile(string contentModuleId, string? baseRulesetId, RuleSet? baseRuleset)
    {
        if (baseRuleset is null || string.IsNullOrWhiteSpace(baseRulesetId))
        {
            Dictionary<int, string> spellTracks = [];
            for (int level = 1; level <= 7; level++)
            {
                spellTracks[level] = $"{contentModuleId}:spells_{level}";
            }

            return new UafRulesetProfile
            {
                RulesetId = contentModuleId,
                ContentModuleId = contentModuleId,
                UsesBaseRuleset = false,
                Currency = $"{contentModuleId}:gp",
                HitPointsTrack = $"{contentModuleId}:hit_points",
                SpellTracksByLevel = spellTracks,
                AttackCheck = $"{contentModuleId}:attack",
                SaveSpellCheck = $"{contentModuleId}:save_spell",
                TryCheck = $"{contentModuleId}:try_check",
                MeleeAction = $"{contentModuleId}:melee_attack",
                MonsterAttackAction = $"{contentModuleId}:monster_attack",
                MonsterCloseAction = $"{contentModuleId}:close",
                SpellDamageAction = $"{contentModuleId}:spell_damage",
                SpellDamageNeedsRangeAndMissiles = false,
                SpellHealAction = $"{contentModuleId}:spell_heal",
                Combat = $"{contentModuleId}:standard",
                Resting = $"{contentModuleId}:camp",
                Creation = $"{contentModuleId}:standard",
                Attributes = ["str", "int", "wis", "dex", "con", "cha"],
                AllTracks = ["hit_points", "spells_1", "spells_2", "spells_3", "spells_4", "spells_5", "spells_6", "spells_7"],
                AllCurrencies = ["cp", "sp", "ep", "gp", "pp"],
                DerivedStats = new HashSet<string>(["ac", "thac0", "str_to_hit", "str_damage", "movement", "size", "undead"], StringComparer.Ordinal),
                DefaultRace = $"{contentModuleId}:human",
                DefaultClass = $"{contentModuleId}:fighter",
                KnownClassesByKey = new(StringComparer.OrdinalIgnoreCase),
                KnownRacesByKey = new(StringComparer.OrdinalIgnoreCase),
                KnownItemsByKey = new(StringComparer.OrdinalIgnoreCase),
                KnownMonstersByKey = new(StringComparer.OrdinalIgnoreCase),
                KnownSpellsByKey = new(StringComparer.OrdinalIgnoreCase),
                BaseSpellsByKey = new(StringComparer.OrdinalIgnoreCase),
            };
        }

        IReadOnlyList<Definition> OfType(DefinitionType type) =>
            baseRuleset.Definitions.Where(d => d.Type == type).ToList();

        static string DefName(Definition def) =>
            def.Json.TryGetProperty("name", out JsonElement n) && n.ValueKind == JsonValueKind.String
                ? n.GetString() ?? def.Id
                : def.Id;

        static bool HasParam(Definition def, string paramName) =>
            def.Json.TryGetProperty("parameters", out JsonElement p)
            && p.ValueKind == JsonValueKind.Array
            && p.EnumerateArray().Any(e => string.Equals(e.GetString(), paramName, StringComparison.Ordinal));

        string currency = baseRuleset.Currencies.Values.FirstOrDefault(c => c.Id is "gp" or "gold")?.QualifiedId
            ?? baseRuleset.Currencies.Values.FirstOrDefault()?.QualifiedId
            ?? $"{baseRulesetId}:gold";

        string hpTrack = baseRuleset.Tracks.Values
            .FirstOrDefault(t => t.Json.TryGetProperty("from_levels", out JsonElement fl) && fl.ValueKind == JsonValueKind.True)
            ?.QualifiedId
            ?? baseRuleset.Tracks.Values.FirstOrDefault()?.QualifiedId
            ?? $"{baseRulesetId}:hit_points";

        Dictionary<int, string> baseSpellTracks = [];
        foreach (Definition track in baseRuleset.Tracks.Values)
        {
            if (track.Id.StartsWith("spells_", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(track.Id["spells_".Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int lvl)
                && lvl >= 1)
            {
                baseSpellTracks[lvl] = track.QualifiedId;
            }
        }

        IReadOnlyList<Definition> checks = OfType(DefinitionTypes.Check);
        string attackCheck = checks.FirstOrDefault(c => c.Id == "attack")?.QualifiedId
            ?? checks.First().QualifiedId;
        string saveSpell = checks.FirstOrDefault(c => c.Id == "save_spell")?.QualifiedId
            ?? attackCheck;
        string tryCheck = checks.FirstOrDefault(c => c.Id is "try_check" or "save_death" or "save_spell")?.QualifiedId
            ?? attackCheck;

        IReadOnlyList<Definition> actions = OfType(DefinitionTypes.Action);
        Definition meleeActionDef = actions.FirstOrDefault(a => a.Id is "melee_attack" or "strike" or "attack")
            ?? actions.FirstOrDefault(a => HasParam(a, "damage"))
            ?? actions.First();
        Definition? closeActionDef = actions.FirstOrDefault(a => a.Id == "close");
        Definition? spellDmgDef = actions.FirstOrDefault(a => a.Id == "spell_damage");
        Definition? spellHealDef = actions.FirstOrDefault(a => a.Id == "spell_heal");

        string combat = OfType(DefinitionTypes.Combat).First().QualifiedId;
        string? resting = OfType(RestDomain.Policy).FirstOrDefault()?.QualifiedId;
        IReadOnlyList<Definition> creations = OfType(DefinitionTypes.CharacterCreation);
        string creation = creations.FirstOrDefault(c => c.Json.TryGetProperty("default", out JsonElement d) && d.ValueKind == JsonValueKind.True)?.QualifiedId
            ?? creations.First().QualifiedId;

        Dictionary<string, string> knownClasses = new(StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<Definition> baseClasses = OfType(DefinitionTypes.Class);
        foreach (Definition cls in baseClasses)
        {
            RegisterLookup(knownClasses, cls.Id, DefName(cls), cls.QualifiedId);
        }

        Dictionary<string, string> knownRaces = new(StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<Definition> baseRaces = OfType(DefinitionTypes.Race);
        foreach (Definition race in baseRaces)
        {
            RegisterLookup(knownRaces, race.Id, DefName(race), race.QualifiedId);
        }

        Dictionary<string, string> knownItems = new(StringComparer.OrdinalIgnoreCase);
        foreach (Definition item in OfType(DefinitionTypes.Item))
        {
            RegisterLookup(knownItems, item.Id, DefName(item), item.QualifiedId);
        }

        Dictionary<string, string> knownMonsters = new(StringComparer.OrdinalIgnoreCase);
        foreach (Definition monster in OfType(DefinitionTypes.Monster))
        {
            RegisterLookup(knownMonsters, monster.Id, DefName(monster), monster.QualifiedId);
        }

        Dictionary<string, string> knownSpells = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, UafConvertedSpellInfo> baseSpellsByKey = new(StringComparer.OrdinalIgnoreCase);
        foreach (Definition spell in OfType(DefinitionTypes.Spell))
        {
            string spellName = DefName(spell);
            RegisterLookup(knownSpells, spell.Id, spellName, spell.QualifiedId);
            UafConvertedSpellInfo info = ExtractBaseSpellInfo(spell, baseRuleset, baseRulesetId);
            baseSpellsByKey.TryAdd(spell.Id, info);
            baseSpellsByKey.TryAdd(spellName, info);
            baseSpellsByKey.TryAdd(spell.QualifiedId, info);
        }

        List<string> attrs = OfType(DefinitionTypes.Attribute).Select(a => a.Id).ToList();
        HashSet<string> derivedStats = new(OfType(DefinitionTypes.Derived).Select(d => d.Id), StringComparer.Ordinal);

        return new UafRulesetProfile
        {
            RulesetId = baseRulesetId,
            ContentModuleId = contentModuleId,
            UsesBaseRuleset = true,
            Currency = currency,
            HitPointsTrack = hpTrack,
            SpellTracksByLevel = baseSpellTracks,
            AttackCheck = attackCheck,
            SaveSpellCheck = saveSpell,
            TryCheck = tryCheck,
            MeleeAction = meleeActionDef.QualifiedId,
            MonsterAttackAction = meleeActionDef.QualifiedId,
            MonsterCloseAction = closeActionDef?.QualifiedId,
            SpellDamageAction = spellDmgDef?.QualifiedId,
            SpellDamageNeedsRangeAndMissiles = spellDmgDef is not null
                && HasParam(spellDmgDef, "range")
                && HasParam(spellDmgDef, "missiles"),
            SpellHealAction = spellHealDef?.QualifiedId,
            Combat = combat,
            Resting = resting,
            Creation = creation,
            Attributes = attrs,
            AllTracks = baseRuleset.Tracks.Keys.ToList(),
            AllCurrencies = baseRuleset.Currencies.Keys.ToList(),
            DerivedStats = derivedStats,
            DefaultRace = baseRaces.FirstOrDefault(r => r.Id == "human")?.QualifiedId
                ?? baseRaces.First().QualifiedId,
            DefaultClass = baseClasses.FirstOrDefault(c => c.Id == "fighter")?.QualifiedId
                ?? baseClasses.First().QualifiedId,
            KnownClassesByKey = knownClasses,
            KnownRacesByKey = knownRaces,
            KnownItemsByKey = knownItems,
            KnownMonstersByKey = knownMonsters,
            KnownSpellsByKey = knownSpells,
            BaseSpellsByKey = baseSpellsByKey,
        };
    }

    private static UafConvertedSpellInfo ExtractBaseSpellInfo(Definition spell, RuleSet baseRuleset, string baseRulesetId)
    {
        bool hasCombatEffect = spell.Json.TryGetProperty("effect", out _);
        string? healAmount = null;
        string? healTrack = null;
        if (spell.Json.TryGetProperty("field", out JsonElement field)
            && field.ValueKind == JsonValueKind.Object
            && field.TryGetProperty("operations", out JsonElement ops)
            && ops.ValueKind == JsonValueKind.Array
            && ops.GetArrayLength() == 1
            && ops[0].ValueKind == JsonValueKind.Object
            && ops[0].TryGetProperty("op", out JsonElement opEl)
            && string.Equals(opEl.GetString(), "heal", StringComparison.Ordinal)
            && ops[0].TryGetProperty("track", out _)
            && ops[0].TryGetProperty("amount", out JsonElement amountEl)
            && amountEl.ValueKind == JsonValueKind.String
            && amountEl.GetString() is string amountText
            && !amountText.Contains("target.", StringComparison.Ordinal))
        {
            Definition trackDef = baseRuleset.Reference(spell, "$.field.operations[0].track");
            if (string.Equals(trackDef.Module, baseRulesetId, StringComparison.Ordinal))
            {
                healAmount = amountText;
                healTrack = trackDef.QualifiedId;
            }
        }

        return new UafConvertedSpellInfo(spell.QualifiedId, healAmount, hasCombatEffect, healTrack);
    }

    private static int AnalyzeSpecialAbilities(
        string path,
        string sourceDirectory,
        string contentModuleId,
        List<UafTodoItem> todos)
    {
        string relPath = Path.GetRelativePath(sourceDirectory, path);
        List<UafRecord> records = UafTextParser.ParseFile(path, relPath);
        int mapped = 0;

        foreach (UafRecord record in records)
        {
            string name = record.First("name") ?? $"special_ability_{record.StartLine}";
            bool hadScript = false;

            foreach ((string key, List<string> values) in record.Fields)
            {
                if (key.StartsWith('[') && key.EndsWith(']'))
                {
                    hadScript = true;
                    string snippet = Truncate(values.FirstOrDefault() ?? "", 160);
                    todos.Add(new UafTodoItem(
                        Kind: "gpdl-special-ability",
                        SourceFile: relPath,
                        RecordName: name,
                        TargetPath: $"{contentModuleId}/specialAbilities/{UafTextParser.ToDefinitionId(name, "sa")}",
                        Reason: $"Dungeon Craft special ability hook {key} uses a GPDL script; translate into Tales modifiers, operations, or combat reactions if needed.",
                        Snippet: snippet));
                }
            }

            if (!hadScript)
            {
                mapped++;
            }
        }

        return mapped;
    }

    internal static JsonArray BuildStandaloneCoreDefinitions(IReadOnlyList<string> classIds)
    {
        JsonArray defs =
        [
            new JsonObject { ["type"] = "attribute", ["id"] = "str", ["name"] = "Strength", ["min"] = 3, ["max"] = 18, ["default"] = 10 },
            new JsonObject { ["type"] = "attribute", ["id"] = "int", ["name"] = "Intelligence", ["min"] = 3, ["max"] = 18, ["default"] = 10 },
            new JsonObject { ["type"] = "attribute", ["id"] = "wis", ["name"] = "Wisdom", ["min"] = 3, ["max"] = 18, ["default"] = 10 },
            new JsonObject { ["type"] = "attribute", ["id"] = "dex", ["name"] = "Dexterity", ["min"] = 3, ["max"] = 18, ["default"] = 10 },
            new JsonObject { ["type"] = "attribute", ["id"] = "con", ["name"] = "Constitution", ["min"] = 3, ["max"] = 18, ["default"] = 10 },
            new JsonObject { ["type"] = "attribute", ["id"] = "cha", ["name"] = "Charisma", ["min"] = 3, ["max"] = 18, ["default"] = 10 },
            new JsonObject { ["type"] = "derived", ["id"] = "ac", ["name"] = "Armour class", ["value"] = "10 - floor((self.dex - 10) / 2)", ["show_on_sheet"] = true },
            new JsonObject { ["type"] = "derived", ["id"] = "thac0", ["name"] = "THAC0", ["value"] = "20 - floor(self.level / 2)", ["show_on_sheet"] = true },
            new JsonObject { ["type"] = "derived", ["id"] = "str_to_hit", ["name"] = "Strength to hit", ["value"] = "floor((self.str - 10) / 2)" },
            new JsonObject { ["type"] = "derived", ["id"] = "str_damage", ["name"] = "Strength damage", ["value"] = "max(0, floor((self.str - 10) / 2))" },
            new JsonObject { ["type"] = "derived", ["id"] = "movement", ["name"] = "Movement", ["value"] = "120" },
            new JsonObject { ["type"] = "derived", ["id"] = "size", ["name"] = "Size", ["value"] = "'medium'" },
            new JsonObject { ["type"] = "derived", ["id"] = "undead", ["name"] = "Undead", ["value"] = "false" },
            new JsonObject { ["type"] = "track", ["id"] = "hit_points", ["name"] = "Hit points", ["from_levels"] = true },
        ];

        for (int lvl = 1; lvl <= 7; lvl++)
        {
            defs.Add((JsonNode?)new JsonObject
            {
                ["type"] = "track",
                ["id"] = $"spells_{lvl}",
                ["name"] = $"Level {lvl} spells",
                ["max"] = $"spell_slots({lvl})",
            });
        }

        defs.Add((JsonNode?)new JsonObject { ["type"] = "currency", ["id"] = "cp", ["name"] = "Copper" });
        defs.Add((JsonNode?)new JsonObject { ["type"] = "currency", ["id"] = "sp", ["name"] = "Silver" });
        defs.Add((JsonNode?)new JsonObject { ["type"] = "currency", ["id"] = "ep", ["name"] = "Electrum" });
        defs.Add((JsonNode?)new JsonObject { ["type"] = "currency", ["id"] = "gp", ["name"] = "Gold" });
        defs.Add((JsonNode?)new JsonObject { ["type"] = "currency", ["id"] = "pp", ["name"] = "Platinum" });

        defs.Add((JsonNode?)new JsonObject
        {
            ["type"] = "economy",
            ["id"] = "standard",
            ["sell_fraction"] = 0.5,
            ["exchange"] = new JsonObject
            {
                ["cp"] = 1,
                ["sp"] = 10,
                ["ep"] = 50,
                ["gp"] = 100,
                ["pp"] = 500,
            },
        });

        defs.Add((JsonNode?)new JsonObject
        {
            ["type"] = "resting",
            ["id"] = "camp",
            ["unit"] = "hours",
            ["restore"] = new JsonArray
            {
                (JsonNode?)new JsonObject { ["track"] = "hit_points", ["amount"] = "1" },
            },
        });

        defs.Add((JsonNode?)new JsonObject
        {
            ["type"] = "advancement",
            ["id"] = "standard",
            ["name"] = "Gold Box advancement",
            ["experience"] = "class",
            ["training"] = new JsonObject
            {
                ["cost"] = "self.level * 100",
                ["currency"] = "gp",
                ["days"] = "7",
            },
        });

        JsonObject startingBalances = [];
        foreach (string classId in classIds)
        {
            startingBalances[classId] = new JsonObject { ["gp"] = "(3d6 + 2) * 10" };
        }

        defs.Add((JsonNode?)new JsonObject
        {
            ["type"] = "character-creation",
            ["id"] = "standard",
            ["name"] = "Standard 3d6",
            ["attributes"] = new JsonArray("str", "int", "wis", "dex", "con", "cha"),
            ["method"] = "roll",
            ["attribute_roll"] = "3d6",
            ["assignment"] = "arrange",
            ["default"] = true,
            ["starting"] = startingBalances,
        });

        defs.Add((JsonNode?)new JsonObject { ["type"] = "slot", ["id"] = "weapon", ["name"] = "Weapon", ["kinds"] = new JsonArray("weapon") });
        defs.Add((JsonNode?)new JsonObject { ["type"] = "slot", ["id"] = "armour", ["name"] = "Armour", ["kinds"] = new JsonArray("armour") });
        defs.Add((JsonNode?)new JsonObject { ["type"] = "slot", ["id"] = "shield", ["name"] = "Shield", ["kinds"] = new JsonArray("shield") });
        defs.Add((JsonNode?)new JsonObject { ["type"] = "slot", ["id"] = "helm", ["name"] = "Helm", ["kinds"] = new JsonArray("helm") });
        defs.Add((JsonNode?)new JsonObject { ["type"] = "slot", ["id"] = "accessory", ["name"] = "Accessory", ["kinds"] = new JsonArray("ring", "amulet", "boots", "cloak", "gloves", "belt"), ["count"] = 2 });

        defs.Add((JsonNode?)new JsonObject
        {
            ["type"] = "check",
            ["id"] = "attack",
            ["name"] = "Attack roll",
            ["roll"] = "1d20",
            ["bonus"] = "self.str_to_hit",
            ["target"] = "self.thac0 - target.ac",
            ["succeeds"] = "at-least",
            ["tiers"] = new JsonArray
            {
                (JsonNode?)new JsonObject { ["name"] = "critical", ["when"] = "check.roll == 20" },
            },
        });

        defs.Add((JsonNode?)new JsonObject
        {
            ["type"] = "check",
            ["id"] = "save_spell",
            ["name"] = "Saving throw vs. spell",
            ["roll"] = "1d20",
            ["bonus"] = "floor(self.level / 2)",
            ["target"] = "15",
            ["succeeds"] = "at-least",
        });

        defs.Add((JsonNode?)new JsonObject
        {
            ["type"] = "check",
            ["id"] = "try_check",
            ["name"] = "Ability check",
            ["roll"] = "1d20",
            ["bonus"] = "floor((self.dex - 10) / 2) + floor(self.level / 2)",
            ["target"] = "12",
            ["succeeds"] = "at-least",
        });

        defs.Add((JsonNode?)new JsonObject
        {
            ["type"] = "check",
            ["id"] = "search",
            ["name"] = "Search for secret doors",
            ["roll"] = "1d6",
            ["target"] = "2",
            ["succeeds"] = "at-most",
        });

        defs.Add((JsonNode?)new JsonObject
        {
            ["type"] = "condition",
            ["id"] = "poisoned",
            ["name"] = "Poisoned",
            ["modifiers"] = new JsonArray(),
            ["each_step"] = new JsonArray
            {
                (JsonNode?)new JsonObject { ["op"] = "damage", ["track"] = "hit_points", ["amount"] = "1" },
            },
        });

        defs.Add((JsonNode?)new JsonObject
        {
            ["type"] = "condition",
            ["id"] = "blessed",
            ["name"] = "Blessed",
            ["modifiers"] = new JsonArray
            {
                (JsonNode?)new JsonObject { ["check"] = "attack", ["value"] = "1" },
            },
        });

        defs.Add((JsonNode?)new JsonObject
        {
            ["type"] = "condition",
            ["id"] = "asleep",
            ["name"] = "Asleep",
            ["modifiers"] = new JsonArray(),
            ["prevents_actions"] = true,
        });

        defs.Add((JsonNode?)new JsonObject
        {
            ["type"] = "combat",
            ["id"] = "standard",
            ["name"] = "Tactical combat",
            ["initiative"] = "1d10",
            ["initiative_by"] = "side",
            ["initiative_order"] = "highest-first",
            ["initiative_each"] = "round",
            ["round_seconds"] = 60,
            ["field"] = new JsonObject
            {
                ["width"] = 10,
                ["height"] = 6,
                ["metric"] = "chebyshev",
            },
            ["budget"] = new JsonArray
            {
                (JsonNode?)new JsonObject { ["id"] = "action", ["per_turn"] = 1 },
            },
            ["track"] = "hit_points",
            ["defeated"] = "self.hit_points <= 0",
            ["presentation"] = "tactical",
        });

        defs.Add((JsonNode?)new JsonObject
        {
            ["type"] = "action",
            ["id"] = "melee_attack",
            ["name"] = "Melee attack",
            ["cost"] = new JsonObject { ["action"] = 1 },
            ["target"] = "enemy",
            ["range"] = "1",
            ["parameters"] = new JsonArray("damage"),
            ["check"] = "attack",
            ["outcomes"] = new JsonObject
            {
                ["critical"] = new JsonArray
                {
                    (JsonNode?)new JsonObject { ["op"] = "damage", ["amount"] = "use.damage + use.damage + self.str_damage" },
                },
                ["success"] = new JsonArray
                {
                    (JsonNode?)new JsonObject { ["op"] = "damage", ["amount"] = "use.damage + self.str_damage" },
                },
            },
        });

        defs.Add((JsonNode?)new JsonObject
        {
            ["type"] = "action",
            ["id"] = "monster_attack",
            ["name"] = "Attack",
            ["cost"] = new JsonObject { ["action"] = 1 },
            ["target"] = "enemy",
            ["range"] = "1",
            ["parameters"] = new JsonArray("damage"),
            ["check"] = "attack",
            ["outcomes"] = new JsonObject
            {
                ["critical"] = new JsonArray
                {
                    (JsonNode?)new JsonObject { ["op"] = "damage", ["amount"] = "use.damage + use.damage" },
                },
                ["success"] = new JsonArray
                {
                    (JsonNode?)new JsonObject { ["op"] = "damage", ["amount"] = "use.damage" },
                },
            },
        });

        defs.Add((JsonNode?)new JsonObject
        {
            ["type"] = "action",
            ["id"] = "close",
            ["name"] = "Close",
            ["cost"] = new JsonObject { ["action"] = 1 },
            ["target"] = "enemy",
            ["valid_target"] = "combat.distance > 1",
            ["prefer"] = "0 - combat.distance",
            ["always"] = new JsonArray
            {
                (JsonNode?)new JsonObject { ["op"] = "move", ["distance"] = "floor(self.movement / 10)" },
            },
        });

        defs.Add((JsonNode?)new JsonObject
        {
            ["type"] = "action",
            ["id"] = "spell_damage",
            ["name"] = "Spell damage",
            ["cost"] = new JsonObject { ["action"] = 1 },
            ["target"] = "enemy",
            ["range"] = "6",
            ["parameters"] = new JsonArray("damage"),
            ["always"] = new JsonArray
            {
                (JsonNode?)new JsonObject { ["op"] = "damage", ["amount"] = "use.damage" },
            },
        });

        defs.Add((JsonNode?)new JsonObject
        {
            ["type"] = "action",
            ["id"] = "spell_heal",
            ["name"] = "Spell heal",
            ["cost"] = new JsonObject { ["action"] = 1 },
            ["target"] = "hurt_ally",
            ["range"] = "1",
            ["parameters"] = new JsonArray("amount"),
            ["always"] = new JsonArray
            {
                (JsonNode?)new JsonObject { ["op"] = "heal", ["amount"] = "use.amount" },
            },
        });

        return defs;
    }

    private static JsonArray ConvertClasses(
        Dictionary<string, UafRecord> baseClassesByName,
        List<UafRecord> classRecords,
        UafRulesetProfile profile,
        List<string> warnings,
        List<UafTodoItem> todos,
        out List<string> newClassLocalIds)
    {
        JsonArray result = [];
        newClassLocalIds = [];
        HashSet<string> usedLocalIds = new(StringComparer.Ordinal);

        // Combine classes.txt with any standalone baseclass.txt entries if classes.txt wasn't present.
        List<(string RawName, UafRecord? ClassRec, UafRecord? BaseRec)> sources = [];
        if (classRecords.Count > 0)
        {
            foreach (UafRecord rec in classRecords)
            {
                string? rawName = rec.First("name");
                if (string.IsNullOrWhiteSpace(rawName))
                {
                    continue;
                }

                string? baseName = rec.First("baseclass");
                UafRecord? baseRec = null;
                if (!string.IsNullOrWhiteSpace(baseName))
                {
                    baseClassesByName.TryGetValue(baseName, out baseRec);
                    if (baseRec is null)
                    {
                        baseClassesByName.TryGetValue(UafTextParser.DisplayName(baseName), out baseRec);
                    }
                }
                else
                {
                    baseClassesByName.TryGetValue(UafTextParser.DisplayName(rawName), out baseRec);
                }

                sources.Add((rawName, rec, baseRec));
            }
        }
        else
        {
            HashSet<UafRecord> seen = [];
            foreach (UafRecord baseRec in baseClassesByName.Values)
            {
                if (!seen.Add(baseRec))
                {
                    continue;
                }

                string? rawName = baseRec.First("name");
                if (!string.IsNullOrWhiteSpace(rawName))
                {
                    sources.Add((rawName, null, baseRec));
                }
            }
        }

        foreach ((string rawName, UafRecord? classRec, UafRecord? baseRec) in sources)
        {
            string displayName = UafTextParser.DisplayName(rawName);
            string localId = UafTextParser.ToDefinitionId(displayName, "class");

            // In --base overlay mode, reuse an existing base ruleset class when it already matches by name or alias.
            if (profile.UsesBaseRuleset && TryMatchClass(profile.KnownClassesByKey, displayName, localId, out string existingQualified))
            {
                RegisterLookup(profile.KnownClassesByKey, localId, displayName, existingQualified);
                RegisterLookup(profile.KnownClassesByKey, UafTextParser.ToDefinitionId(rawName, "class"), rawName, existingQualified);
                continue;
            }

            localId = EnsureUnique(localId, usedLocalIds);
            JsonObject def = BuildClassObject(localId, displayName, classRec, baseRec, profile);
            result.Add((JsonNode?)def);
            newClassLocalIds.Add(localId);

            string qualified = profile.QualifyInContent(localId);
            RegisterLookup(profile.KnownClassesByKey, localId, displayName, qualified);
            RegisterLookup(profile.KnownClassesByKey, UafTextParser.ToDefinitionId(rawName, "class"), rawName, qualified);

            RecordScriptTodos(classRec, $"{profile.ContentModuleId}/classes.json#{localId}", todos);
            RecordScriptTodos(baseRec, $"{profile.ContentModuleId}/classes.json#{localId}", todos);
        }

        if (!profile.UsesBaseRuleset && result.Count == 0)
        {
            warnings.Add("No classes found in classes.txt or baseclass.txt; generated fallback 'fighter' class.");
            JsonObject fighter = BuildFallbackFighterClass(profile);
            result.Add((JsonNode?)fighter);
            newClassLocalIds.Add("fighter");
            RegisterLookup(profile.KnownClassesByKey, "fighter", "Fighter", profile.QualifyInContent("fighter"));
        }

        if (!profile.UsesBaseRuleset && newClassLocalIds.Count > 0)
        {
            profile.DefaultClass = profile.QualifyInContent(
                newClassLocalIds.Contains("fighter") ? "fighter" : newClassLocalIds[0]);
        }

        return result;
    }

    private static JsonObject BuildClassObject(
        string localId,
        string displayName,
        UafRecord? classRec,
        UafRecord? baseRec,
        UafRulesetProfile profile)
    {
        JsonArray levels = [];
        List<int> xpThresholds = [];
        List<string> hpByLevel = [];
        List<List<int>> spellSlotsByLevel = [];

        if (baseRec is not null)
        {
            foreach (string expLine in baseRec.All("ExpLevel", "experience"))
            {
                // Format: either "2000" or "2,2000" (level,xp) or "2 2000"
                string[] parts = expLine.Split([',', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                string token = parts.Length >= 2 ? parts[^1] : parts[0];
                if (int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out int xp))
                {
                    xpThresholds.Add(xp);
                }
            }

            foreach (string hdLine in baseRec.All("HitDice", "hit dice"))
            {
                // Format: "level,num,sides,bonus" (e.g., "1,1,10,0") or "1d10"
                string[] parts = hdLine.Split(',', StringSplitOptions.TrimEntries);
                if (parts.Length >= 3
                    && int.TryParse(parts[1], out int count)
                    && int.TryParse(parts[2], out int sides)
                    && sides > 0)
                {
                    int bonus = parts.Length >= 4 && int.TryParse(parts[3], out int b) ? b : 0;
                    string expr = count > 0 ? $"{count}d{sides}" : "0";
                    if (bonus > 0)
                    {
                        expr = count > 0 ? $"{expr} + {bonus}" : bonus.ToString(CultureInfo.InvariantCulture);
                    }

                    hpByLevel.Add(expr);
                }
                else
                {
                    hpByLevel.Add(UafTextParser.NormalizeDice(hdLine, "1d8"));
                }
            }

            foreach (string slotLine in baseRec.All("Base Spell Levels", "spell levels"))
            {
                // Format: "level,school,s1,s2,..." or "s1,s2,..."
                string[] parts = slotLine.Split(',', StringSplitOptions.TrimEntries);
                int start = parts.Length >= 3 && !int.TryParse(parts[1], out _) ? 2 : 0;
                List<int> row = [];
                for (int i = start; i < parts.Length; i++)
                {
                    if (int.TryParse(parts[i], out int n) && n >= 0)
                    {
                        row.Add(n);
                    }
                }

                if (row.Any(n => n > 0))
                {
                    spellSlotsByLevel.Add(row);
                }
            }
        }

        int levelCount = Math.Max(1, Math.Max(xpThresholds.Count, Math.Max(hpByLevel.Count, 10)));
        if (xpThresholds.Count == 0)
        {
            xpThresholds = [0, 2000, 4000, 8000, 16000, 32000, 64000, 125000, 250000, 500000];
        }
        else if (xpThresholds[0] != 0)
        {
            xpThresholds.Insert(0, 0);
        }

        levelCount = Math.Max(xpThresholds.Count, hpByLevel.Count);
        string defaultHd = GuessClassHitDie(displayName);
        int lastXp = 0;

        for (int i = 0; i < levelCount; i++)
        {
            int xp = i < xpThresholds.Count ? xpThresholds[i] : lastXp + 100000;
            if (i > 0 && xp <= lastXp)
            {
                xp = lastXp + 1000;
            }

            lastXp = xp;
            string hp = i < hpByLevel.Count ? hpByLevel[i] : (i == 0 ? defaultHd : defaultHd);
            levels.Add((JsonNode?)new JsonObject
            {
                ["xp"] = xp,
                ["hp"] = hp,
            });
        }

        JsonObject def = new()
        {
            ["type"] = "class",
            ["id"] = localId,
            ["name"] = displayName,
            ["levels"] = levels,
            ["actions"] = new JsonArray
            {
                (JsonNode?)new JsonObject
                {
                    ["action"] = profile.UsesBaseRuleset ? profile.MeleeAction : "melee_attack",
                    ["from_item"] = "weapon",
                },
            },
        };

        if (spellSlotsByLevel.Count > 0)
        {
            JsonArray slotsArray = [];
            for (int i = 0; i < levelCount; i++)
            {
                JsonArray row = [];
                if (i < spellSlotsByLevel.Count)
                {
                    foreach (int s in spellSlotsByLevel[i])
                    {
                        row.Add((JsonNode?)s);
                    }
                }

                slotsArray.Add((JsonNode?)row);
            }

            def["spell_slots"] = slotsArray;
            def["prepares_spells"] = true;
        }

        if (profile.UsesBaseRuleset)
        {
            def["starting"] = new JsonObject { [profile.Currency] = "(3d6 + 2) * 10" };
        }

        // Preserve simple class requirements if present in classes.txt or baseclass.txt.
        JsonObject requirements = [];
        foreach (string req in (classRec?.All("AbilityRequirement") ?? []).Concat(baseRec?.All("AbilityRequirement") ?? []))
        {
            if (TryParseAbilityRange(req, profile.Attributes, out string attr, out int min, out _))
            {
                requirements[attr] = min;
            }
        }

        if (requirements.Count > 0)
        {
            def["requirements"] = requirements;
        }

        return def;
    }

    internal static JsonObject BuildFallbackFighterClass(UafRulesetProfile profile)
    {
        return new JsonObject
        {
            ["type"] = "class",
            ["id"] = "fighter",
            ["name"] = "Fighter",
            ["prime_requisites"] = new JsonArray("str"),
            ["levels"] = new JsonArray
            {
                (JsonNode?)new JsonObject { ["xp"] = 0, ["hp"] = "1d10" },
                (JsonNode?)new JsonObject { ["xp"] = 2000, ["hp"] = "1d10" },
                (JsonNode?)new JsonObject { ["xp"] = 4000, ["hp"] = "1d10" },
                (JsonNode?)new JsonObject { ["xp"] = 8000, ["hp"] = "1d10" },
                (JsonNode?)new JsonObject { ["xp"] = 16000, ["hp"] = "1d10" },
            },
            ["actions"] = new JsonArray
            {
                (JsonNode?)new JsonObject
                {
                    ["action"] = profile.UsesBaseRuleset ? profile.MeleeAction : "melee_attack",
                    ["from_item"] = "weapon",
                },
            },
        };
    }

    private static JsonArray ConvertRaces(
        List<UafRecord> raceRecords,
        UafRulesetProfile profile,
        List<string> newClassLocalIds,
        List<UafTodoItem> todos)
    {
        JsonArray result = [];
        HashSet<string> usedLocalIds = new(StringComparer.Ordinal);

        foreach (UafRecord rec in raceRecords)
        {
            string? rawName = rec.First("name");
            if (string.IsNullOrWhiteSpace(rawName))
            {
                continue;
            }

            string displayName = UafTextParser.DisplayName(rawName);
            string localId = UafTextParser.ToDefinitionId(displayName, "race");

            if (profile.UsesBaseRuleset && profile.KnownRacesByKey.TryGetValue(localId, out string? existing))
            {
                RegisterLookup(profile.KnownRacesByKey, localId, displayName, existing);
                continue;
            }

            localId = EnsureUnique(localId, usedLocalIds);
            JsonObject def = new()
            {
                ["type"] = "race",
                ["id"] = localId,
                ["name"] = displayName,
            };

            JsonObject limits = [];
            foreach (string req in rec.All("AbilityRequirement"))
            {
                if (TryParseAbilityRange(req, profile.Attributes, out string attr, out int min, out int max))
                {
                    limits[attr] = new JsonArray(min, max);
                }
            }

            if (limits.Count > 0)
            {
                def["ability_limits"] = limits;
            }

            result.Add((JsonNode?)def);
            string qualified = profile.QualifyInContent(localId);
            RegisterLookup(profile.KnownRacesByKey, localId, displayName, qualified);
            RecordScriptTodos(rec, $"{profile.ContentModuleId}/races.json#{localId}", todos);
        }

        if (!profile.UsesBaseRuleset && result.Count == 0)
        {
            result.Add((JsonNode?)new JsonObject
            {
                ["type"] = "race",
                ["id"] = "human",
                ["name"] = "Human",
            });
            RegisterLookup(profile.KnownRacesByKey, "human", "Human", profile.QualifyInContent("human"));
        }

        if (!profile.UsesBaseRuleset && result.Count > 0)
        {
            string firstId = result[0]!.AsObject()["id"]!.GetValue<string>();
            bool hasHuman = result.Any(n => string.Equals(n?.AsObject()["id"]?.GetValue<string>(), "human", StringComparison.Ordinal));
            profile.DefaultRace = profile.QualifyInContent(hasHuman ? "human" : firstId);
        }

        _ = newClassLocalIds;
        return result;
    }

    private static JsonArray ConvertSpells(
        List<UafRecord> spellRecords,
        UafRulesetProfile profile,
        Dictionary<string, UafConvertedSpellInfo> convertedSpells,
        List<string> warnings,
        List<UafTodoItem> todos)
    {
        JsonArray result = [];
        HashSet<string> usedLocalIds = new(StringComparer.Ordinal);

        foreach (UafRecord rec in spellRecords)
        {
            string? rawName = rec.First("name");
            if (string.IsNullOrWhiteSpace(rawName))
            {
                continue;
            }

            string displayName = UafTextParser.DisplayName(rawName);
            string localId = EnsureUnique(UafTextParser.ToDefinitionId(rawName, "spell"), usedLocalIds);
            int level = Math.Clamp(rec.Int("level", 1), 1, 9);

            JsonObject lists = [];
            foreach (string caster in rec.All("cast by", "school"))
            {
                if (TryResolveSpellClass(caster, profile, out string classRef))
                {
                    lists[classRef] = level;
                }
            }

            if (lists.Count == 0)
            {
                lists[FormatClassRef(profile.DefaultClass, profile)] = level;
            }

            string range = rec.First("target range", "range") ?? "Touch";
            string durationNum = rec.First("duration") ?? "Instantaneous";
            string? durationUnits = rec.First("duration units");
            string duration = string.IsNullOrWhiteSpace(durationUnits) ? durationNum : $"{durationNum} {durationUnits}";
            string area = rec.First("targeting type", "area") ?? "One target";
            string castingTime = rec.First("casting time") ?? "1 segment";
            string description = rec.First("cast msg", "description") ?? $"Imported Dungeon Craft spell ({displayName}).";

            JsonObject def = new()
            {
                ["type"] = "spell",
                ["id"] = localId,
                ["name"] = displayName,
                ["lists"] = lists,
                ["range"] = range,
                ["duration"] = duration,
                ["area"] = area,
                ["casting_time"] = castingTime,
                ["description"] = description,
            };

            if (profile.SpellTracksByLevel.TryGetValue(level, out string? spellTrack))
            {
                def["cost"] = new JsonObject
                {
                    [FormatRulesetRef(spellTrack, profile)] = "1",
                };
            }

            string? save = rec.First("save versus");
            if (!string.IsNullOrWhiteSpace(save) && !save.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                def["save"] = FormatRulesetRef(profile.SaveSpellCheck, profile);
            }

            // Resolve mechanical combat/field effect only when the record declares actual dice mechanics.
            // Never fabricate healing or damage values solely from a spell's name.
            bool inCombat = rec.Bool("in combat", fallback: true);
            bool inCamp = rec.Bool("in camp", fallback: false);
            string lowerName = displayName.ToLowerInvariant();
            string lowerDesc = description.ToLowerInvariant();
            string? effectDice = ExtractSpellDice(rec);
            string? resolvedHealAmount = null;

            if (effectDice is not null && IsHpHealingSpell(lowerName, lowerDesc))
            {
                resolvedHealAmount = effectDice;
                if (inCombat && profile.SpellHealAction is not null)
                {
                    def["effect"] = new JsonObject
                    {
                        ["action"] = FormatRulesetRef(profile.SpellHealAction, profile),
                        ["amount"] = effectDice,
                    };
                }

                if (inCamp)
                {
                    def["field"] = new JsonObject
                    {
                        ["target"] = "ally",
                        ["operations"] = new JsonArray
                        {
                            (JsonNode?)new JsonObject
                            {
                                ["op"] = "heal",
                                ["track"] = FormatRulesetRef(profile.HitPointsTrack, profile),
                                ["amount"] = effectDice,
                            },
                        },
                    };
                }
            }
            else if (inCombat && profile.SpellDamageAction is not null && effectDice is not null)
            {
                JsonObject effect = new()
                {
                    ["action"] = FormatRulesetRef(profile.SpellDamageAction, profile),
                    ["damage"] = effectDice,
                };
                if (profile.SpellDamageNeedsRangeAndMissiles)
                {
                    effect["range"] = "6";
                    effect["missiles"] = "1";
                }

                def["effect"] = effect;
            }

            result.Add((JsonNode?)def);
            string qualified = profile.QualifyInContent(localId);
            RegisterLookup(profile.KnownSpellsByKey, localId, displayName, qualified);
            RegisterLookup(profile.KnownSpellsByKey, UafTextParser.ToDefinitionId(rawName, "spell"), rawName, qualified);

            UafConvertedSpellInfo spellInfo = new(qualified, resolvedHealAmount, def["effect"] is not null);
            convertedSpells.TryAdd(localId, spellInfo);
            convertedSpells.TryAdd(displayName, spellInfo);
            convertedSpells.TryAdd(rawName, spellInfo);
            convertedSpells.TryAdd(qualified, spellInfo);

            int todosBefore = todos.Count;
            RecordScriptTodos(rec, $"{profile.ContentModuleId}/spells.json#{localId}", todos);
            if (def["effect"] is null && def["field"] is null && todos.Count == todosBefore)
            {
                todos.Add(new UafTodoItem(
                    Kind: "unsupported-spell-effect",
                    SourceFile: rec.SourceFile,
                    RecordName: displayName,
                    TargetPath: $"{profile.ContentModuleId}/spells.json#{localId}",
                    Reason: $"Spell '{displayName}' declares no supported dice-based healing or damage effect; author 'effect' or 'field' operations manually."));
            }
        }

        _ = warnings;
        return result;
    }

    private static JsonArray ConvertItems(
        List<UafRecord> itemRecords,
        UafRulesetProfile profile,
        Dictionary<string, UafConvertedSpellInfo> convertedSpells,
        List<string> warnings,
        List<UafTodoItem> todos)
    {
        JsonArray result = [];
        HashSet<string> usedLocalIds = new(StringComparer.Ordinal);

        foreach (UafRecord rec in itemRecords)
        {
            string? rawName = rec.First("name");
            if (string.IsNullOrWhiteSpace(rawName))
            {
                continue;
            }

            string displayName = UafTextParser.DisplayName(rawName);
            string localId = EnsureUnique(UafTextParser.ToDefinitionId(rawName, "item"), usedLocalIds);
            string location = (rec.First("readied location", "location") ?? "NONE").Trim().ToUpperInvariant();
            bool usable = rec.Bool("usable");
            string kind = MapItemKind(location, usable, displayName);

            int cost = Math.Max(0, rec.Int("cost", 0));
            int weight = Math.Max(0, rec.Int("encumbrance", 0));

            JsonObject def = new()
            {
                ["type"] = "item",
                ["id"] = localId,
                ["name"] = displayName,
                ["kind"] = kind,
                ["cost"] = cost,
                ["currency"] = FormatRulesetRef(profile.Currency, profile),
                ["weight"] = weight,
            };

            string? idName = rec.First("id name");
            if (!string.IsNullOrWhiteSpace(idName))
            {
                string unknown = UafTextParser.DisplayName(idName);
                if (!unknown.Equals(displayName, StringComparison.OrdinalIgnoreCase))
                {
                    def["unknown_name"] = unknown;
                }
            }

            if (rec.Bool("cursed"))
            {
                def["cursed"] = true;
            }

            int charges = rec.Int("number of charges", 0);

            // Weapon damage parameters
            if (kind == "weapon")
            {
                string smallMed = UafTextParser.NormalizeDice(rec.First("small/medium damage dice", "damage"), "1d6");
                string? largeRaw = rec.First("large damage dice");
                string large = string.IsNullOrWhiteSpace(largeRaw) ? smallMed : UafTextParser.NormalizeDice(largeRaw, smallMed);
                string dmgExpr = large != smallMed && profile.DerivedStats.Contains("size")
                    ? $"if target.size == 'large' then {large} else {smallMed}"
                    : smallMed;

                def["parameters"] = new JsonObject
                {
                    ["damage"] = dmgExpr,
                };
            }

            JsonArray modifiers = [];
            int attackBonus = rec.Int("attack bonus", 0);
            if (attackBonus != 0)
            {
                modifiers.Add((JsonNode?)new JsonObject
                {
                    ["check"] = FormatRulesetRef(profile.AttackCheck, profile),
                    ["value"] = attackBonus.ToString(CultureInfo.InvariantCulture),
                });
            }

            int acBase = rec.Int("AC base", 0);
            int acBonus = rec.Int("AC bonus", 0);
            // In AD&D / Dungeon Craft descending AC, armour has AC base < 10 (e.g., chain mail = 5 -> -5 AC modifier) and +1 magic bonus lowers AC further (-1).
            int acDelta = 0;
            if (kind == "armour" && acBase > 0 && acBase < 10)
            {
                acDelta -= (10 - acBase);
            }

            if (kind == "shield" && acBonus == 0)
            {
                acDelta -= 1;
            }

            if (acBonus != 0)
            {
                acDelta -= Math.Abs(acBonus);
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
                def["modifiers"] = modifiers;
            }

            // Tags from Special Ability entries (e.g., "item_WeaponType,piercing")
            List<string> tags = [];
            foreach (string sa in rec.All("Special Ability"))
            {
                string[] parts = sa.Split(',', StringSplitOptions.TrimEntries);
                if (parts.Length >= 2 && parts[0].Equals("item_WeaponType", StringComparison.OrdinalIgnoreCase))
                {
                    string tag = UafTextParser.ToDefinitionId(parts[1], "tag");
                    if (!tags.Contains(tag))
                    {
                        tags.Add(tag);
                    }
                }
            }

            if (tags.Count > 0)
            {
                JsonArray tagArray = [];
                foreach (string t in tags)
                {
                    tagArray.Add((JsonNode?)t);
                }

                def["tags"] = tagArray;
            }

            // Usable items (potions / scrolls / wands): resolve supported mechanics strictly from
            // converted spells or loaded base-ruleset spells. Never invent healing from item/spell names.
            string? spellEffect = rec.First("spell effect");
            if (!string.IsNullOrWhiteSpace(spellEffect) && !spellEffect.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                string spellKey = UafTextParser.DisplayName(spellEffect);
                string spellDefId = UafTextParser.ToDefinitionId(spellEffect, "spell");
                UafConvertedSpellInfo? spellInfo = null;
                if (!convertedSpells.TryGetValue(spellKey, out spellInfo)
                    && !convertedSpells.TryGetValue(spellEffect, out spellInfo)
                    && !convertedSpells.TryGetValue(spellDefId, out spellInfo)
                    && !profile.BaseSpellsByKey.TryGetValue(spellKey, out spellInfo)
                    && !profile.BaseSpellsByKey.TryGetValue(spellEffect, out spellInfo))
                {
                    profile.BaseSpellsByKey.TryGetValue(spellDefId, out spellInfo);
                }

                bool appliedAny = false;
                if (spellInfo is not null)
                {
                    if (!string.IsNullOrWhiteSpace(spellInfo.HealAmount))
                    {
                        def["use"] = new JsonObject
                        {
                            ["operations"] = new JsonArray
                            {
                                (JsonNode?)new JsonObject
                                {
                                    ["op"] = "heal",
                                    ["track"] = FormatRulesetRef(spellInfo.HealTrack ?? profile.HitPointsTrack, profile),
                                    ["amount"] = spellInfo.HealAmount,
                                },
                            },
                        };
                        appliedAny = true;
                    }

                    if (spellInfo.HasCombatEffect)
                    {
                        def["combat_use"] = new JsonObject
                        {
                            ["spell"] = FormatClassRef(spellInfo.QualifiedId, profile),
                        };
                        appliedAny = true;
                    }
                }

                if (!appliedAny)
                {
                    todos.Add(new UafTodoItem(
                        Kind: "unsupported-item-effect",
                        SourceFile: rec.SourceFile,
                        RecordName: displayName,
                        TargetPath: $"{profile.ContentModuleId}/items.json#{localId}",
                        Reason: $"Item '{displayName}' references spell effect '{spellKey}' without a resolved non-combat or combat effect; add 'use' or 'combat_use' manually.",
                        Snippet: $"spell effect = {spellEffect}"));
                }
            }
            else if (usable)
            {
                todos.Add(new UafTodoItem(
                    Kind: "unsupported-item-effect",
                    SourceFile: rec.SourceFile,
                    RecordName: displayName,
                    TargetPath: $"{profile.ContentModuleId}/items.json#{localId}",
                    Reason: $"Usable item '{displayName}' declares no recognized spell effect; add 'use' or 'combat_use' manually."));
            }

            if (charges > 0 && (def["use"] is not null || def["combat_use"] is not null))
            {
                def["charges"] = charges;
            }

            result.Add((JsonNode?)def);
            string qualified = profile.QualifyInContent(localId);
            RegisterLookup(profile.KnownItemsByKey, localId, displayName, qualified);
            RegisterLookup(profile.KnownItemsByKey, UafTextParser.ToDefinitionId(rawName, "item"), rawName, qualified);

            RecordScriptTodos(rec, $"{profile.ContentModuleId}/items.json#{localId}", todos);
        }

        _ = warnings;
        return result;
    }

    private static JsonArray ConvertMonsters(
        List<UafRecord> monsterRecords,
        UafRulesetProfile profile,
        Dictionary<string, UafIconSpec> monsterIcons,
        List<string> warnings,
        List<UafTodoItem> todos)
    {
        JsonArray result = [];
        HashSet<string> usedLocalIds = new(StringComparer.Ordinal);

        foreach (UafRecord rec in monsterRecords)
        {
            string? rawName = rec.First("name");
            if (string.IsNullOrWhiteSpace(rawName))
            {
                continue;
            }

            string displayName = UafTextParser.DisplayName(rawName);
            string localId = EnsureUnique(UafTextParser.ToDefinitionId(rawName, "monster"), usedLocalIds);
            string qualified = profile.QualifyInContent(localId);

            decimal hdRaw = rec.Decimal("hit dice", 1);
            int hdBonus = rec.Int("hit dice bonus", 0);
            bool hdAsHp = rec.Bool("treat HD as hit points");
            int level = Math.Max(1, (int)Math.Ceiling((double)Math.Max(1m, hdAsHp ? hdRaw / 4m : hdRaw)));

            string hpExpr;
            if (hdAsHp)
            {
                hpExpr = Math.Max(1, (int)Math.Round(hdRaw) + hdBonus).ToString(CultureInfo.InvariantCulture);
            }
            else
            {
                int diceCount = Math.Max(1, (int)Math.Floor(hdRaw));
                hpExpr = hdBonus > 0
                    ? $"{diceCount}d8 + {hdBonus}"
                    : hdBonus < 0
                        ? $"max(1, {diceCount}d8 - {Math.Abs(hdBonus)})"
                        : $"{diceCount}d8";
            }

            int ac = rec.Int("armor class", 10);
            int thac0 = rec.Int("THAC0", Math.Max(1, 20 - level));
            int movement = Math.Max(10, rec.Int("movement", 12) * 10);
            int xp = Math.Max(0, rec.Int("experience point value", level * 25));

            JsonObject stats = [];
            if (profile.DerivedStats.Contains("ac"))
            {
                stats["ac"] = ac.ToString(CultureInfo.InvariantCulture);
            }

            if (profile.DerivedStats.Contains("thac0"))
            {
                stats["thac0"] = thac0.ToString(CultureInfo.InvariantCulture);
            }

            if (profile.DerivedStats.Contains("movement"))
            {
                stats["movement"] = movement.ToString(CultureInfo.InvariantCulture);
            }

            string? sizeRaw = rec.First("size");
            if (!string.IsNullOrWhiteSpace(sizeRaw) && profile.DerivedStats.Contains("size"))
            {
                string mappedSize = sizeRaw.Trim().ToLowerInvariant() switch
                {
                    "small" or "tiny" => "'small'",
                    "large" or "huge" or "gargantuan" => "'large'",
                    _ => "'medium'",
                };
                stats["size"] = mappedSize;
            }

            string? undeadRaw = rec.First("Undead");
            bool isUndead = !string.IsNullOrWhiteSpace(undeadRaw)
                && !undeadRaw.Equals("none", StringComparison.OrdinalIgnoreCase)
                && !undeadRaw.Equals("no", StringComparison.OrdinalIgnoreCase)
                && !undeadRaw.Equals("false", StringComparison.OrdinalIgnoreCase);

            if (isUndead && profile.DerivedStats.Contains("undead"))
            {
                stats["undead"] = "true";
            }

            JsonArray actions = [];
            string attackActionRef = FormatRulesetRef(profile.MonsterAttackAction, profile);
            foreach (string atk in rec.All("attack"))
            {
                // Dungeon Craft attack format: "sides,count,bonus,msg,..." (e.g., "6,1,0,claws,")
                string[] parts = atk.Split(',', StringSplitOptions.TrimEntries);
                if (parts.Length >= 2
                    && int.TryParse(parts[0], out int sides)
                    && int.TryParse(parts[1], out int count)
                    && sides > 0
                    && count > 0)
                {
                    int bonus = parts.Length >= 3 && int.TryParse(parts[2], out int b) ? b : 0;
                    string atkName = parts.Length >= 4 && !string.IsNullOrWhiteSpace(parts[3]) ? parts[3] : "attack";
                    string dmg = bonus > 0
                        ? $"{count}d{sides} + {bonus}"
                        : bonus < 0
                            ? $"max(1, {count}d{sides} - {Math.Abs(bonus)})"
                            : $"{count}d{sides}";
                    actions.Add((JsonNode?)new JsonObject
                    {
                        ["action"] = attackActionRef,
                        ["name"] = atkName,
                        ["damage"] = dmg,
                    });
                }
            }

            if (actions.Count == 0)
            {
                actions.Add((JsonNode?)new JsonObject
                {
                    ["action"] = attackActionRef,
                    ["name"] = "attack",
                    ["damage"] = "1d6",
                });
            }

            if (profile.MonsterCloseAction is not null)
            {
                actions.Add((JsonNode?)new JsonObject
                {
                    ["action"] = FormatRulesetRef(profile.MonsterCloseAction, profile),
                });
            }

            JsonObject def = new()
            {
                ["type"] = "monster",
                ["id"] = localId,
                ["name"] = displayName,
                ["class"] = FormatClassRef(profile.DefaultClass, profile),
                ["level"] = level,
                ["tracks"] = new JsonObject
                {
                    [FormatRulesetRef(profile.HitPointsTrack, profile)] = hpExpr,
                },
                ["stats"] = stats,
                ["actions"] = actions,
                ["xp"] = xp,
            };

            List<string> tags = [];
            if (isUndead)
            {
                tags.Add("undead");
            }

            string? form = rec.First("form");
            if (!string.IsNullOrWhiteSpace(form))
            {
                foreach (string token in form.Split(['+', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (!token.Equals("none", StringComparison.OrdinalIgnoreCase))
                    {
                        string tag = UafTextParser.ToDefinitionId(token, "form");
                        if (!tags.Contains(tag))
                        {
                            tags.Add(tag);
                        }
                    }
                }
            }

            if (tags.Count > 0)
            {
                JsonArray tagArray = [];
                foreach (string t in tags)
                {
                    tagArray.Add((JsonNode?)t);
                }

                def["tags"] = tagArray;
            }

            JsonArray modifiers = [];
            string? immunity = rec.First("immunity");
            if (!string.IsNullOrWhiteSpace(immunity) && !immunity.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                foreach (string token in immunity.Split(['+', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    string dmgTag = UafTextParser.ToDefinitionId(token, "immune");
                    if (dmgTag.Length > 0 && dmgTag != "none")
                    {
                        modifiers.Add((JsonNode?)new JsonObject
                        {
                            ["damage_type"] = dmgTag,
                            ["multiplier"] = "0",
                        });
                    }
                }
            }

            if (modifiers.Count > 0)
            {
                def["modifiers"] = modifiers;
            }

            UafIconSpec? iconSpec = UafTextParser.ParseIconSpec(rec.First("icon file", "icon"));
            if (iconSpec is not null)
            {
                monsterIcons[qualified] = iconSpec;
            }

            result.Add((JsonNode?)def);
            RegisterLookup(profile.KnownMonstersByKey, localId, displayName, qualified);
            RegisterLookup(profile.KnownMonstersByKey, UafTextParser.ToDefinitionId(rawName, "monster"), rawName, qualified);

            RecordScriptTodos(rec, $"{profile.ContentModuleId}/monsters.json#{localId}", todos);
        }

        _ = warnings;
        return result;
    }

    private static string MapItemKind(string location, bool usable, string displayName)
    {
        return location switch
        {
            "WEAPON" or "HAND" or "RIGHT HAND" or "LEFT HAND" => "weapon",
            "ARMOR" or "ARMOUR" or "BODY" => "armour",
            "SHIELD" => "shield",
            "HELM" or "HEAD" => "helm",
            "RING" or "FINGER" => "ring",
            "AMULET" or "NECK" => "amulet",
            "BOOTS" or "FEET" => "boots",
            "CLOAK" or "BACK" => "cloak",
            "GLOVES" or "GAUNTLETS" => "gloves",
            "BELT" or "WAIST" => "belt",
            "AMMO" or "QUIVER" => "ammo",
            _ when usable => "consumable",
            _ when displayName.Contains("key", StringComparison.OrdinalIgnoreCase) => "key",
            _ when displayName.Contains("potion", StringComparison.OrdinalIgnoreCase)
                || displayName.Contains("scroll", StringComparison.OrdinalIgnoreCase)
                || displayName.Contains("wand", StringComparison.OrdinalIgnoreCase) => "consumable",
            _ => "gear",
        };
    }

    private static string GuessClassHitDie(string className)
    {
        string lower = className.ToLowerInvariant();
        if (lower.Contains("fighter") || lower.Contains("paladin") || lower.Contains("ranger") || lower.Contains("knight"))
        {
            return "1d10";
        }

        if (lower.Contains("cleric") || lower.Contains("druid") || lower.Contains("priest"))
        {
            return "1d8";
        }

        if (lower.Contains("thief") || lower.Contains("rogue") || lower.Contains("bard"))
        {
            return "1d6";
        }

        if (lower.Contains("magic") || lower.Contains("mage") || lower.Contains("wizard") || lower.Contains("illusion"))
        {
            return "1d4";
        }

        return "1d8";
    }

    private static bool TryParseAbilityRange(string raw, IReadOnlyList<string> validAttrs, out string attrId, out int min, out int max)
    {
        attrId = "";
        min = 3;
        max = 18;

        // Formats: "Strength 3/18(75)", "STR 9/18", "Dexterity 6-18"
        string[] tokens = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length < 2)
        {
            return false;
        }

        string mapped = MapAbilityName(tokens[0]);
        if (!validAttrs.Contains(mapped, StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        string rangePart = tokens[1];
        int paren = rangePart.IndexOf('(');
        if (paren >= 0)
        {
            rangePart = rangePart[..paren];
        }

        string[] bounds = rangePart.Split(['/', '-'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (bounds.Length == 0 || !int.TryParse(bounds[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out min))
        {
            return false;
        }

        max = bounds.Length >= 2 && int.TryParse(bounds[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedMax)
            ? parsedMax
            : 18;
        if (max < min)
        {
            max = min;
        }

        attrId = validAttrs.First(a => a.Equals(mapped, StringComparison.OrdinalIgnoreCase));
        return true;
    }

    private static string MapAbilityName(string name)
    {
        string lower = name.Trim().ToLowerInvariant();
        return lower switch
        {
            "strength" or "str" => "str",
            "intelligence" or "int" => "int",
            "wisdom" or "wis" => "wis",
            "dexterity" or "dex" => "dex",
            "constitution" or "con" => "con",
            "charisma" or "cha" => "cha",
            _ => lower,
        };
    }

    private static bool TryMatchClass(Dictionary<string, string> lookup, string displayName, string localId, out string qualified)
    {
        if (lookup.TryGetValue(localId, out qualified!) || lookup.TryGetValue(displayName, out qualified!))
        {
            return true;
        }

        string lower = displayName.ToLowerInvariant();
        if ((lower.Contains("magic") || lower.Contains("mage") || lower.Contains("wizard")) && lookup.TryGetValue("magic_user", out qualified!))
        {
            return true;
        }

        if ((lower.Contains("priest") || lower.Contains("cleric")) && lookup.TryGetValue("cleric", out qualified!))
        {
            return true;
        }

        if ((lower.Contains("rogue") || lower.Contains("thief")) && lookup.TryGetValue("thief", out qualified!))
        {
            return true;
        }

        if ((lower.Contains("fighter") || lower.Contains("warrior")) && lookup.TryGetValue("fighter", out qualified!))
        {
            return true;
        }

        qualified = "";
        return false;
    }

    private static bool TryResolveSpellClass(string rawCaster, UafRulesetProfile profile, out string formattedRef)
    {
        string clean = UafTextParser.DisplayName(rawCaster);
        string localId = UafTextParser.ToDefinitionId(clean, "class");
        if (TryMatchClass(profile.KnownClassesByKey, clean, localId, out string qualified))
        {
            formattedRef = FormatClassRef(qualified, profile);
            return true;
        }

        formattedRef = "";
        return false;
    }

    private static bool IsHpHealingSpell(string lowerName, string lowerDesc)
    {
        bool mentionsConditionCure = (lowerName.Contains("poison", StringComparison.Ordinal)
            || lowerName.Contains("disease", StringComparison.Ordinal)
            || lowerName.Contains("curse", StringComparison.Ordinal)
            || lowerName.Contains("blind", StringComparison.Ordinal)
            || lowerName.Contains("paraly", StringComparison.Ordinal)
            || lowerName.Contains("stone", StringComparison.Ordinal)
            || lowerName.Contains("petrif", StringComparison.Ordinal))
            && !lowerName.Contains("wound", StringComparison.Ordinal);
        if (mentionsConditionCure)
        {
            return false;
        }

        return lowerName.Contains("cure", StringComparison.Ordinal)
            || lowerName.Contains("heal", StringComparison.Ordinal)
            || lowerName.Contains("mend", StringComparison.Ordinal)
            || lowerDesc.Contains("heal", StringComparison.Ordinal)
            || lowerDesc.Contains("mend", StringComparison.Ordinal);
    }

    private static string? ExtractSpellDice(UafRecord rec)
    {
        foreach (string key in rec.Fields.Keys)
        {
            if (key.StartsWith("spell effect", StringComparison.OrdinalIgnoreCase)
                || key.Equals("damage", StringComparison.OrdinalIgnoreCase))
            {
                foreach (string val in rec.All(key))
                {
                    string normalized = UafTextParser.NormalizeDice(val, "");
                    if (normalized.Contains('d', StringComparison.OrdinalIgnoreCase))
                    {
                        return normalized;
                    }
                }
            }
        }

        return null;
    }

    private static void RecordScriptTodos(UafRecord? rec, string targetPath, List<UafTodoItem> todos)
    {
        if (rec is null)
        {
            return;
        }

        string recordName = rec.First("name") ?? $"record_{rec.StartLine}";
        foreach ((string key, List<string> values) in rec.Fields)
        {
            bool isScript = ScriptFieldPrefixes.Any(prefix => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                || (key.StartsWith('[') && key.EndsWith(']'));
            if (!isScript)
            {
                continue;
            }

            foreach (string value in values)
            {
                if (string.IsNullOrWhiteSpace(value)
                    || value.Equals("none", StringComparison.OrdinalIgnoreCase)
                    || value.Equals("0", StringComparison.Ordinal))
                {
                    continue;
                }

                todos.Add(new UafTodoItem(
                    Kind: "gpdl-script",
                    SourceFile: rec.SourceFile,
                    RecordName: recordName,
                    TargetPath: targetPath,
                    Reason: $"Field '{key}' contains a Dungeon Craft GPDL script that needs manual porting to Tales operations or expressions.",
                    Snippet: Truncate(value, 160)));
            }
        }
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
        if (colon >= 0 && qualified[..colon] == profile.ContentModuleId)
        {
            return qualified[(colon + 1)..];
        }

        return qualified;
    }

    private static void RegisterLookup(Dictionary<string, string> map, string localId, string displayName, string qualified)
    {
        map.TryAdd(localId, qualified);
        map.TryAdd(displayName, qualified);
        map.TryAdd(qualified, qualified);
    }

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
}
