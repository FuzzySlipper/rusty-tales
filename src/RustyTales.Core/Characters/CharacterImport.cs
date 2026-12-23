using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Combat;
using RustyTales.Core.Conditions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Core.Characters;

/// <summary>How a campaign accepts imported characters from a ruleset stable or external character file.</summary>
public sealed record CharacterImportPolicy(bool AllowHigherLevel = false, int? MaxLevel = null)
{
    public static CharacterImportPolicy Default { get; } = new();

    /// <summary>Reads a campaign's optional <c>import</c> policy, defaulting to level-1 start.</summary>
    public static CharacterImportPolicy FromCampaign(Definition? campaign)
    {
        if (campaign is null || !campaign.Json.TryGetProperty("import", out JsonElement policy) || policy.ValueKind != JsonValueKind.Object)
        {
            return Default;
        }

        bool allowHigher = policy.TryGetProperty("allow_higher_level", out JsonElement allow) && allow.ValueKind == JsonValueKind.True;
        int? maxLevel = policy.TryGetProperty("max_level", out JsonElement max) && max.ValueKind == JsonValueKind.Number && max.TryGetInt32(out int parsed) && parsed >= 1
            ? parsed
            : null;
        return new CharacterImportPolicy(allowHigher, maxLevel);
    }
}

/// <summary>Outcome of a best-effort ruleset-bound character import.</summary>
public sealed record CharacterImportResult(Character? Character, IReadOnlyList<string> Log, IReadOnlyList<ModuleDiagnostic> Problems)
{
    public bool Succeeded => Character is not null && Problems.Count == 0;
}

/// <summary>Outcome of a declared legacy binary/external character import via the <c>character.import</c> hook.</summary>
public sealed record LegacyCharacterImportResult(
    Character? Character,
    IReadOnlyDictionary<string, Value> StoryFlags,
    IReadOnlyList<string> Log,
    IReadOnlyList<ModuleDiagnostic> Problems)
{
    public bool Succeeded => Character is not null && Problems.Count == 0;
}

/// <summary>
/// Brings a character built under a baseline ruleset into any campaign (or
/// ruleset + extensions) sharing that ruleset. References are moved to the
/// target modules' definitions, the character is read with
/// <see cref="CharacterFile"/>'s own readers, and what the target can't hold is
/// left out. A character the target allows as it is keeps everything but its last
/// campaign's state; any other has its levels, features, gear and spells mapped
/// to the closest legal ones. Every change is in
/// <see cref="CharacterImportResult.Log"/>. Only structural errors or a
/// mismatched baseline ruleset refuse import.
/// </summary>
public static class CharacterImport
{
    /// <summary>Deterministic RNG scope used by CLI and explicit-seed legacy character imports (#12022).</summary>
    public const string DefaultRandomScope = "tales.character";

    /// <summary>Fields that belong to the campaign a character leaves, and what the log says when one is cleared.</summary>
    private static readonly (string Name, string Log)[] CampaignFields =
    [
        ("definition", "Cleared the link to the definition it was made from in the previous campaign."),
        ("perception", "Cleared previous campaign's perception state."),
        ("keep", "Cleared whether the previous campaign kept them once dead."),
        ("faction", "Left the previous campaign's faction."),
        ("attitudes", "Cleared attitudes to people of the previous campaign."),
        ("services", "Cleared what had changed about the services they gave."),
        ("forfeits_experience", "Cleared the previous adventure's forfeited experience."),
        ("prepared", "Refreshed prepared spells to the full memorised list."),
        ("casts_left", "Cleared the casts left in the previous fight."),
    ];

    public static CharacterImportResult ImportFile(string path, ModuleSet targetSet, Definition? campaign = null, CharacterImportPolicy? policy = null)
    {
        List<ModuleDiagnostic> problems = [];
        using JsonDocument? document = JsonFiles.Parse(path, null, problems);
        if (document is null)
        {
            return new CharacterImportResult(null, [], problems);
        }

        return Import(document.RootElement, path, targetSet, campaign, policy);
    }

    /// <summary>Imports a legacy binary or external-format character file through the ruleset/campaign's declared <c>character.import</c> hook.</summary>
    public static LegacyCharacterImportResult ImportLegacyFile(
        string path,
        string format,
        ModuleSet targetSet,
        Definition? campaign = null,
        CharacterImportPolicy? policy = null,
        DiceRoller? dice = null)
    {
        if (!File.Exists(path))
        {
            return new LegacyCharacterImportResult(
                null,
                new Dictionary<string, Value>(StringComparer.Ordinal),
                [],
                [new ModuleDiagnostic("character.import.legacy", $"Legacy character file '{path}' was not found.", File: path)]);
        }

        byte[] raw = File.ReadAllBytes(path);
        return ImportLegacy(raw, format, path, targetSet, campaign, policy, dice);
    }

    /// <summary>Decodes raw legacy character bytes via the <c>character.import</c> hook and imports the resulting canonical character record into <paramref name="targetSet"/>.</summary>
    public static LegacyCharacterImportResult ImportLegacy(
        byte[] rawBytes,
        string format,
        string sourceLabel,
        ModuleSet targetSet,
        Definition? campaign = null,
        CharacterImportPolicy? policy = null,
        DiceRoller? dice = null)
    {
        if (targetSet.Rules is null)
        {
            return new LegacyCharacterImportResult(
                null,
                new Dictionary<string, Value>(StringComparer.Ordinal),
                [],
                [new ModuleDiagnostic("character.import.legacy", "The target module set has no loaded ruleset.", File: sourceLabel)]);
        }

        ModuleStamp? targetRuleset = Character.RulesetStampOf(targetSet);
        if (targetRuleset is null)
        {
            return new LegacyCharacterImportResult(
                null,
                new Dictionary<string, Value>(StringComparer.Ordinal),
                [],
                [new ModuleDiagnostic("character.import.legacy", "The target module set does not contain a ruleset module.", File: sourceLabel)]);
        }

        return ImportLegacy(rawBytes, format, sourceLabel, targetSet.Rules, Character.StampsOf(targetSet), targetRuleset, campaign, policy, dice);
    }

    /// <summary>Decodes raw legacy character bytes via the <c>character.import</c> hook against a loaded <see cref="RuleSet"/>.</summary>
    public static LegacyCharacterImportResult ImportLegacy(
        byte[] rawBytes,
        string format,
        string sourceLabel,
        RuleSet rules,
        IReadOnlyList<ModuleStamp> targetStamps,
        ModuleStamp targetRuleset,
        Definition? campaign = null,
        CharacterImportPolicy? policy = null,
        DiceRoller? dice = null)
    {
        List<ModuleDiagnostic> problems = [];
        List<string> log = [];
        Dictionary<string, Value> storyFlags = new(StringComparer.Ordinal);

        string effectiveFormat = string.IsNullOrWhiteSpace(format) ? "auto" : format.Trim();
        DomainContext hookContext = new(DomainState.New(rules.Domains), rules, rules.Domains, dice, [], rules.Scripts);
        CharacterImportLegacyQuery query = new(
            effectiveFormat,
            sourceLabel,
            rawBytes.Length,
            Convert.ToBase64String(rawBytes),
            targetRuleset.Id,
            campaign?.QualifiedId ?? "");

        bool claimed = rules.Domains.TryAsk(RpgHooks.CharacterImportLegacy, hookContext, query, out CharacterImportLegacyAnswer? answer);
        if (!claimed || string.IsNullOrWhiteSpace(answer?.ResponseJson))
        {
            problems.Add(new ModuleDiagnostic(
                "character.import.legacy",
                claimed && answer is null
                    ? dice is null
                        ? $"character.import hook failed while decoding '{sourceLabel}' (format '{effectiveFormat}'). No DiceRoller was supplied; pass a DiceRoller (or --seed on CLI) if the hook calls roll()."
                        : $"character.import hook failed while decoding '{sourceLabel}' (format '{effectiveFormat}')."
                    : $"No character.import handler recognized format '{effectiveFormat}' ({rawBytes.Length} bytes) for '{sourceLabel}'.",
                File: sourceLabel));
            return new LegacyCharacterImportResult(null, storyFlags, log, problems);
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(answer!.ResponseJson!);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                problems.Add(new ModuleDiagnostic("character.import.legacy", "character.import must return a JSON object.", File: sourceLabel));
                return new LegacyCharacterImportResult(null, storyFlags, log, problems);
            }

            if (root.TryGetProperty("error", out JsonElement errEl) && errEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(errEl.GetString()))
            {
                problems.Add(new ModuleDiagnostic("character.import.legacy", errEl.GetString()!, File: sourceLabel));
                return new LegacyCharacterImportResult(null, storyFlags, log, problems);
            }

            if (root.TryGetProperty("log", out JsonElement logEl) && logEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement entry in logEl.EnumerateArray())
                {
                    if (entry.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(entry.GetString()))
                    {
                        log.Add(entry.GetString()!);
                    }
                }
            }

            if (root.TryGetProperty("story_flags", out JsonElement flagsEl) && flagsEl.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty fp in flagsEl.EnumerateObject())
                {
                    switch (fp.Value.ValueKind)
                    {
                        case JsonValueKind.True:
                        case JsonValueKind.False:
                            storyFlags[fp.Name] = Value.Of(fp.Value.GetBoolean());
                            break;
                        case JsonValueKind.Number when fp.Value.TryGetDecimal(out decimal num):
                            storyFlags[fp.Name] = Value.Of(num);
                            break;
                        case JsonValueKind.String:
                            storyFlags[fp.Name] = Value.Of(fp.Value.GetString() ?? "");
                            break;
                    }
                }
            }

            JsonElement charEl = root.TryGetProperty("character", out JsonElement wrapped) && wrapped.ValueKind == JsonValueKind.Object
                ? wrapped
                : root;

            JsonObject? canonical = ImportReferences.Plain(charEl) as JsonObject;
            if (canonical is not null && charEl.ValueKind == JsonValueKind.Object && root.TryGetProperty("character", out _))
            {
                Merge(canonical, root, "maps");
                Merge(canonical, root, "bitsets");
            }

            using JsonDocument merged = JsonDocument.Parse(canonical?.ToJsonString() ?? "null");
            CharacterImportResult inner = ImportCore(merged.RootElement, sourceLabel, rules, targetStamps, targetRuleset, campaign, policy, knownRuleset: targetRuleset);
            log.AddRange(inner.Log);
            problems.AddRange(inner.Problems);
            if (!inner.Succeeded || inner.Character is null)
            {
                return new LegacyCharacterImportResult(null, storyFlags, log, problems);
            }

            foreach ((string fk, Value fv) in storyFlags)
            {
                inner.Character.StoryFlags[fk] = fv;
            }

            // R12007-12: Return the merged story_flags from both the outer wrapper and wrapped canonical character.
            Dictionary<string, Value> mergedStoryFlags = new(inner.Character.StoryFlags, StringComparer.Ordinal);
            return new LegacyCharacterImportResult(inner.Character, mergedStoryFlags, log, problems);
        }
        catch (JsonException ex)
        {
            problems.Add(new ModuleDiagnostic("character.import.legacy", $"character.import returned invalid JSON: {ex.Message}", File: sourceLabel));
            return new LegacyCharacterImportResult(null, storyFlags, log, problems);
        }
    }

    public static CharacterImportResult Import(JsonElement root, string sourceLabel, ModuleSet targetSet, Definition? campaign = null, CharacterImportPolicy? policy = null, ModuleStamp? knownRuleset = null)
    {
        List<ModuleDiagnostic> problems = [];
        RuleSet? rules = targetSet.Rules;
        if (rules is null)
        {
            problems.Add(new ModuleDiagnostic("character.import", "The target module set has no loaded ruleset.", File: sourceLabel));
            return new CharacterImportResult(null, [], problems);
        }

        ModuleStamp? targetRuleset = Character.RulesetStampOf(targetSet);
        if (targetRuleset is null)
        {
            problems.Add(new ModuleDiagnostic("character.import", "The target module set does not contain a ruleset module.", File: sourceLabel));
            return new CharacterImportResult(null, [], problems);
        }

        return ImportCore(root, sourceLabel, rules, Character.StampsOf(targetSet), targetRuleset, campaign, policy, knownRuleset);
    }

    private static CharacterImportResult ImportCore(
        JsonElement root,
        string sourceLabel,
        RuleSet rules,
        IReadOnlyList<ModuleStamp> targetStamps,
        ModuleStamp targetRuleset,
        Definition? campaign,
        CharacterImportPolicy? policy,
        ModuleStamp? knownRuleset)
    {
        List<ModuleDiagnostic> problems = [];
        List<string> log = [];

        if (root.ValueKind != JsonValueKind.Object)
        {
            problems.Add(new ModuleDiagnostic("character.import", "Character data must be a JSON object.", File: sourceLabel, JsonPath: "$"));
            return new CharacterImportResult(null, log, problems);
        }

        if (root.TryGetProperty("format", out JsonElement formatElement)
            && (formatElement.ValueKind != JsonValueKind.Number || !formatElement.TryGetDecimal(out decimal format) || format != CharacterFile.CurrentFormat))
        {
            problems.Add(new ModuleDiagnostic("character.import", $"Unsupported character format; expected {CharacterFile.CurrentFormat}.", File: sourceLabel, JsonPath: "$.format"));
            return new CharacterImportResult(null, log, problems);
        }

        if (!root.TryGetProperty("name", out JsonElement nameElement) || nameElement.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(nameElement.GetString()))
        {
            problems.Add(new ModuleDiagnostic("character.import", "Character is missing a valid name.", File: sourceLabel, JsonPath: "$.name"));
            return new CharacterImportResult(null, log, problems);
        }

        List<ModuleStamp> sourceStamps = ReadStamps(root);
        if (!CheckRulesetCompatibility(targetRuleset, knownRuleset, sourceStamps, sourceLabel, problems))
        {
            return new CharacterImportResult(null, log, problems);
        }

        CharacterImportPolicy effectivePolicy = policy ?? CharacterImportPolicy.FromCampaign(campaign);
        JsonObject source = ImportReferences.Remap(root, rules, log);
        source["format"] = CharacterFile.CurrentFormat;
        source["modules"] = new JsonArray([.. targetStamps.Select(stamp => new JsonObject { ["id"] = stamp.Id, ["version"] = stamp.Version.ToString() })]);
        foreach ((string field, string cleared) in CampaignFields)
        {
            if (source.TryGetPropertyValue(field, out JsonNode? held))
            {
                source.Remove(field);
                if (held is not JsonValue flag || !flag.TryGetValue(out bool set) || set)
                {
                    log.Add(cleared);
                }
            }
        }

        MapCreation(source, rules, log);
        ModuleStamp? sourceRuleset = knownRuleset ?? sourceStamps.FirstOrDefault(stamp => stamp.Id == targetRuleset.Id);
        // This ruleset's own characters may go without a race or class, unless creation made them.
        bool mayLack = sourceRuleset is not null && !source.ContainsKey("creation");
        string? sourceRace = TextOf(source, "race");
        Definition? race = mayLack && !source.ContainsKey("race") ? null : MapRace(source, rules, log);
        bool sameRace = race is null || (sourceRace is not null && rules.Find(DefinitionTypes.Race, sourceRace, out _) == race);
        bool aged = source.ContainsKey("age");
        MapLifepath(source, rules, log);
        bool sameRuleset = sourceRuleset?.Version == targetRuleset.Version;
        (bool trimmed, List<string> lostBoosts) = MapLevels(source, rules, race, sameRuleset, mayLack, effectivePolicy, log);

        using JsonDocument mapped = JsonDocument.Parse(source.ToJsonString());
        Character? character = CharacterFile.ReadForImport(mapped.RootElement, rules, targetStamps, (path, message) => log.Add($"{path}: {message}"));
        if (character is null)
        {
            problems.Add(new ModuleDiagnostic("character.import", "The character's name or race can't be read.", File: sourceLabel));
            return new CharacterImportResult(null, log, problems);
        }

        // A race's limits are for making a character: play may have taken one past them since.
        bool asMade = trimmed || !sameRace || !sameRuleset;
        FitAttributes(rules, character, asMade, log);
        CharacterMutations.ReverseBoosts(rules, character, lostBoosts);
        FitTerms(character, aged);
        FitClasses(character, trimmed, log);
        FitExperience(rules, character, effectivePolicy, trimmed, log);
        ClearTimedConditions(character, log);
        FitLevelTrack(rules, character, trimmed, log);
        bool legal = CharacterFile.IsLegal(rules, character);
        if (!legal)
        {
            FitChoices(rules, character, log);
            FitEquipment(rules, character, log);
        }

        if (!legal || trimmed)
        {
            FitSpells(rules, character, log);
        }

        FitTracks(rules, character, log);
        return new CharacterImportResult(character, log, problems);
    }

    /// <summary>Adds the keyed maps or bitsets an import hook returned beside its character to that character's own.</summary>
    private static void Merge(JsonObject character, JsonElement wrapper, string name)
    {
        if (!wrapper.TryGetProperty(name, out JsonElement given) || given.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (character[name] is not JsonObject into)
        {
            character[name] = into = [];
        }

        foreach (JsonProperty entry in given.EnumerateObject())
        {
            JsonNode? added = ImportReferences.Plain(entry.Value);
            if (into[entry.Name] is JsonObject map && added is JsonObject more)
            {
                foreach ((string key, JsonNode? value) in more)
                {
                    map[key] = value?.DeepClone();
                }
            }
            else if (into[entry.Name] is JsonArray bits && added is JsonArray moreBits)
            {
                foreach (JsonNode? bit in moreBits)
                {
                    bits.Add(bit?.DeepClone());
                }
            }
            else
            {
                into[entry.Name] = added;
            }
        }
    }

    private static bool CheckRulesetCompatibility(
        ModuleStamp targetRuleset,
        ModuleStamp? knownRuleset,
        List<ModuleStamp> sourceStamps,
        string sourceLabel,
        List<ModuleDiagnostic> problems)
    {
        ModuleStamp? sourceRuleset = knownRuleset ?? sourceStamps.FirstOrDefault(stamp => stamp.Id == targetRuleset.Id);
        if (sourceRuleset is null)
        {
            string listed = sourceStamps.Count == 0 ? "none" : string.Join(", ", sourceStamps.Select(s => $"{s.Id} {s.Version}"));
            problems.Add(new ModuleDiagnostic(
                "character.import.ruleset",
                $"Character belongs to a different ruleset (modules: {listed}); this campaign requires '{targetRuleset.Id} {targetRuleset.Version}'.",
                File: sourceLabel,
                JsonPath: "$.modules"));
            return false;
        }

        if (sourceRuleset.Id != targetRuleset.Id)
        {
            problems.Add(new ModuleDiagnostic(
                "character.import.ruleset",
                $"Character uses ruleset '{sourceRuleset.Id} {sourceRuleset.Version}', which does not match this campaign's ruleset '{targetRuleset.Id} {targetRuleset.Version}'.",
                File: sourceLabel,
                JsonPath: "$.modules"));
            return false;
        }

        if (VersionRange.TryParse($"^{sourceRuleset.Version}", out VersionRange? forward)
            && VersionRange.TryParse($"^{targetRuleset.Version}", out VersionRange? backward)
            && !forward!.Contains(targetRuleset.Version)
            && !backward!.Contains(sourceRuleset.Version))
        {
            problems.Add(new ModuleDiagnostic(
                "character.import.ruleset",
                $"Character ruleset version '{sourceRuleset.Id} {sourceRuleset.Version}' is not compatible with '{targetRuleset.Id} {targetRuleset.Version}'.",
                File: sourceLabel,
                JsonPath: "$.modules"));
            return false;
        }

        return true;
    }

    /// <summary>The creation the character names, or the ruleset's default; a ruleset needs none.</summary>
    private static void MapCreation(JsonObject source, RuleSet rules, List<string> log)
    {
        string? named = TextOf(source, "creation");
        if (named is not null && rules.Find(DefinitionTypes.CharacterCreation, named, out _) is not null)
        {
            return;
        }

        source.Remove("creation");
        if (CharacterRules.DefaultCreation(rules) is Definition standard)
        {
            source["creation"] = standard.QualifiedId;
        }

        if (named is not null)
        {
            log.Add(TextOf(source, "creation") is string used
                ? $"Mapped creation '{named}' to '{used}'."
                : $"Dropped creation '{named}' (the target ruleset has no character creation).");
        }
    }

    private static Definition? MapRace(JsonObject source, RuleSet rules, List<string> log)
    {
        string? named = TextOf(source, "race");
        Definition? fallback = rules.OfType(DefinitionTypes.Race).FirstOrDefault();
        if (fallback is null)
        {
            source.Remove("race");
            if (named is not null)
            {
                log.Add($"Ignored race '{named}' (target ruleset does not use races).");
            }

            return null;
        }

        if (named is not null && rules.Find(DefinitionTypes.Race, named, out _) is Definition race)
        {
            return race;
        }

        source["race"] = fallback.QualifiedId;
        log.Add($"Race '{named ?? "(none)"}' not found in target ruleset; mapped to '{fallback.Name}'.");
        return fallback;
    }

    private static void MapLifepath(JsonObject source, RuleSet rules, List<string> log)
    {
        if (!source.ContainsKey("lifepath"))
        {
            return;
        }

        if (TextOf(source, "lifepath") is string named && rules.Find(DefinitionTypes.Lifepath, named, out _) is Definition lifepath)
        {
            source.TryAdd("age", lifepath.Json.GetProperty("start_age").GetInt32());
            source.TryAdd("career_terms", new JsonArray());
            return;
        }

        log.Add($"Dropped lifepath '{TextOf(source, "lifepath") ?? "(none)"}' and its career terms (not present in target ruleset).");
        source.Remove("lifepath");
        source.Remove("career_terms");
    }

    /// <summary>
    /// Gives every level a class the target allows the race, and takes away the levels past
    /// the campaign's policy or a class's last. A promotion can turn more levels into a class
    /// than it has, so under the same ruleset only a level given another class here is held to
    /// the class's last. Returns whether any were taken, and their boosts, first to last.
    /// </summary>
    private static (bool Trimmed, List<string> LostBoosts) MapLevels(JsonObject source, RuleSet rules, Definition? race, bool sameRuleset, bool mayLackClass, CharacterImportPolicy policy, List<string> log)
    {
        List<Definition> classes = rules.OfType(DefinitionTypes.Class).ToList();
        List<Definition> allowed = classes;
        if (race is not null && race.Json.TryGetProperty("classes", out JsonElement raceClasses) && raceClasses.ValueKind == JsonValueKind.Array)
        {
            allowed = Enumerable.Range(0, raceClasses.GetArrayLength()).Select(index => rules.Reference(race, $"$.classes[{index}]")).ToList();
        }

        List<JsonObject> levels = source["levels"] is JsonArray given ? given.OfType<JsonObject>().ToList() : [];
        bool classless = mayLackClass && source["levels"] is null or JsonArray && levels.All(level => !level.ContainsKey("class"));
        Definition? fallback = classless ? null : classes.FirstOrDefault(allowed.Contains) ?? classes.FirstOrDefault();
        if (levels.Count == 0 && fallback is not null)
        {
            levels.Add(new JsonObject { ["class"] = fallback.QualifiedId, ["gain"] = 1 });
            log.Add("No valid levels found in source data; initialized at level 1.");
        }

        int max = policy.AllowHigherLevel ? policy.MaxLevel ?? int.MaxValue : 1;
        Dictionary<Definition, int> taken = [];
        List<JsonObject> kept = [];
        List<string> lostBoosts = [];
        for (int index = 0; index < levels.Count; index++)
        {
            JsonObject level = levels[index];
            level.TryAdd("gain", 0);
            if (index >= max)
            {
                lostBoosts.AddRange(BoostsOf(level));
                continue;
            }

            if (fallback is not null)
            {
                string? named = TextOf(level, "class");
                Definition? characterClass = named is null ? null : rules.Find(DefinitionTypes.Class, named, out _);
                bool replaced = characterClass is null || !allowed.Contains(characterClass);
                if (characterClass is null || replaced)
                {
                    log.Add(characterClass is null
                        ? $"Class '{named ?? "(none)"}' not found in target ruleset; mapped to '{fallback.Name}'."
                        : $"Class '{characterClass.Name}' is not allowed for {race!.Name} under target rules; mapped to '{fallback.Name}'.");
                    characterClass = fallback;
                    level["class"] = fallback.QualifiedId;
                }

                int count = taken.GetValueOrDefault(characterClass) + 1;
                if ((replaced || !sameRuleset) && CharacterRules.ClassMaxLevel(rules, characterClass) is int cap && count > cap)
                {
                    lostBoosts.AddRange(BoostsOf(level));
                    log.Add($"Trimmed excess level in '{characterClass.Name}' (target ruleset caps '{characterClass.Name}' at level {cap}).");
                    continue;
                }

                taken[characterClass] = count;
            }

            kept.Add(level);
        }

        if (levels.Count > max)
        {
            log.Add(policy.AllowHigherLevel
                ? $"Scaled character from level {levels.Count} down to level {kept.Count} (campaign max import level)."
                : $"Scaled character from level {levels.Count} down to level 1 (campaign starts imported characters at level 1).");
        }

        source["levels"] = new JsonArray([.. kept.Select(level => level.DeepClone())]);
        return (kept.Count < levels.Count, lostBoosts);
    }

    private static IEnumerable<string> BoostsOf(JsonObject level)
    {
        return level["boosts"] is JsonArray boosts
            ? boosts.OfType<JsonValue>().Select(boost => boost.TryGetValue(out string? id) ? id : null).OfType<string>()
            : [];
    }

    /// <summary>Gives each attribute the target has a score within its limits, and <paramref name="asMade"/>, within the race's too.</summary>
    private static void FitAttributes(RuleSet rules, Character character, bool asMade, List<string> log)
    {
        decimal standard = character.Creation is Definition creation && creation.Json.TryGetProperty("base", out JsonElement given) && given.TryGetDecimal(out decimal parsed)
            ? parsed
            : 10;
        JsonElement limits = default;
        bool limited = asMade && character.Race is Definition race && race.Json.TryGetProperty("ability_limits", out limits) && limits.ValueKind == JsonValueKind.Object;
        foreach (Definition attribute in rules.OfType(DefinitionTypes.Attribute))
        {
            if (!character.Attributes.TryGetValue(attribute.Id, out decimal score))
            {
                score = NumberOf(attribute, "default") ?? standard;
                log.Add($"Initialized missing attribute '{attribute.Id}' to {score}.");
            }

            decimal fitted = Math.Min(Math.Max(score, NumberOf(attribute, "min") ?? score), NumberOf(attribute, "max") ?? decimal.MaxValue);
            if (limited && limits.TryGetProperty(attribute.Id, out JsonElement range))
            {
                fitted = Math.Min(Math.Max(fitted, range[0].GetDecimal()), range[1].GetDecimal());
            }

            if (fitted != score)
            {
                log.Add($"Clamped attribute '{attribute.Id}' from {score} to {fitted} (target ruleset/race limit).");
            }

            character.Attributes[attribute.Id] = fitted;
        }
    }

    private static decimal? NumberOf(Definition definition, string field)
    {
        return definition.Json.TryGetProperty(field, out JsonElement value) && value.ValueKind == JsonValueKind.Number ? value.GetDecimal() : null;
    }

    /// <summary>
    /// Joins up the career terms again when some were left out, so their numbers and ages follow on.
    /// A character with no age of its own is as old as its last term left it.
    /// </summary>
    private static void FitTerms(Character character, bool aged)
    {
        if (character.Lifepath is not Definition lifepath)
        {
            return;
        }

        int age = lifepath.Json.GetProperty("start_age").GetInt32();
        for (int index = 0; index < character.CareerTerms.Count; index++)
        {
            LifepathTerm term = character.CareerTerms[index];
            int after = Math.Max(age, term.AgeAfter);
            character.CareerTerms[index] = term with { Number = index + 1, AgeBefore = age, AgeAfter = after };
            age = after;
        }

        if (!aged)
        {
            character.Age = age;
        }
    }

    /// <summary>Brings the classes the character left, and what it kept from them, in line with the levels it has now.</summary>
    private static void FitClasses(Character character, bool trimmed, List<string> log)
    {
        bool usedFormer = character.UsesFormerClasses;
        if (trimmed)
        {
            List<Definition> left = [.. character.LeftClasses];
            CharacterMutations.ForgetLostClasses(character);
            foreach (Definition resumed in left.Except(character.LeftClasses))
            {
                log.Add(character.ClassLevels().ContainsKey(resumed)
                    ? $"Went back to '{resumed.Name}', a class it had left."
                    : $"Forgot '{resumed.Name}', a class it had left and has no levels of now.");
            }

            if (character.RetainedSpells)
            {
                character.RetainedSpells = false;
                log.Add("Stopped keeping spells from a former class; each is checked against the classes it has now.");
            }
        }

        character.UsesFormerClasses &= character.HasDormantClasses();
        if (usedFormer && !character.UsesFormerClasses)
        {
            log.Add("Stopped calling on a former class's abilities; none is waiting.");
        }
    }

    /// <summary>Takes away experience the policy doesn't let the character bring: what already pays for a level past the one it starts at.</summary>
    private static void FitExperience(RuleSet rules, Character character, CharacterImportPolicy policy, bool trimmed, List<string> log)
    {
        decimal before = character.Experience;
        Dictionary<Definition, decimal> byClass = new(character.ClassExperience);
        character.Experience = Math.Max(0, before);
        if (trimmed && policy.AllowHigherLevel)
        {
            character.Experience = Math.Min(character.Experience, LevelThresholdExperience(rules, character));
            foreach ((Definition held, int level) in character.ClassLevels())
            {
                if (byClass.TryGetValue(held, out decimal earned))
                {
                    character.ClassExperience[held] = Math.Min(earned, CharacterRules.ClassLevelExperience(rules, character, held, level) ?? 0);
                }
            }
        }
        else if (trimmed || (!policy.AllowHigherLevel && CharacterRules.ReadyToLevel(rules, character)))
        {
            character.Experience = 0;
            character.ClassExperience.Clear();
        }

        if (character.Experience != before)
        {
            log.Add($"Reset experience from {before} to {character.Experience}, for level {character.Level}.");
        }

        foreach ((Definition held, decimal earned) in byClass)
        {
            decimal kept = character.ClassExperience.GetValueOrDefault(held);
            if (kept != earned)
            {
                log.Add($"Reset experience as '{held.Name}' from {earned} to {kept}, for level {character.Level}.");
            }
        }

        if (rules.ExperienceSplit)
        {
            foreach (Definition held in character.ClassLevels().Keys)
            {
                character.ClassExperience.TryAdd(held, 0);
            }
        }
    }

    private static decimal LevelThresholdExperience(RuleSet rules, Character character)
    {
        if (rules.AdvancementKind != "experience" || rules.ExperienceSplit || character.Level <= 1)
        {
            return 0;
        }

        if (rules.ExperienceByCharacter && rules.Advancement is not null)
        {
            return CharacterRules.CharacterLevelExperience(rules, character, character.Level) ?? 0;
        }

        return character.Class is Definition held
            ? CharacterRules.ClassLevelExperience(rules, character, held, character.Level) ?? 0
            : 0;
    }

    /// <summary>Ends the conditions whose time was counted on the previous campaign's clocks.</summary>
    private static void ClearTimedConditions(Character character, List<string> log)
    {
        foreach (ActiveCondition held in character.ActiveConditions.Entries.ToList())
        {
            // Nobody directs them here, so what was held only goes by its times, which are dealt with below.
            held.ExpiryHeldAt = held.EmitHeldAt = held.TurnHeldAt = null;
            if (held.NextTurnMs is not null)
            {
                held.NextTurnMs = null;
                log.Add($"Stopped the turns of condition '{held.Condition.QualifiedId}' until the next campaign.");
            }

            if (!held.Expiry.IsPermanent)
            {
                character.ActiveConditions.Remove(held.Condition);
                log.Add($"Cleared temporary campaign condition '{held.Condition.QualifiedId}'.");
            }
            else if (held.NextEmitGameMs is not null)
            {
                held.NextEmitGameMs = 0;
                log.Add($"Restarted the timer of condition '{held.Condition.QualifiedId}'.");
            }
        }
    }

    /// <summary>Goes through the levels again, keeping each choice the target grants and filling the rest with the first feature that fits.</summary>
    private static void FitChoices(RuleSet rules, Character character, List<string> log)
    {
        Evaluator evaluator = new(rules, null);
        List<LevelTaken> levels = [.. character.Levels];
        character.Levels.Clear();
        for (int index = 0; index < levels.Count; index++)
        {
            LevelTaken level = levels[index];
            List<Definition> candidates = [.. level.Features];
            character.Levels.Add(level with { Features = [], Boosts = [] });
            List<Grant> grants = [
                .. index == 0 ? CharacterRules.CreationGrants(character.Creation, character.Lifepath is null) : [],
                .. CharacterRules.LevelGrants(rules, character, evaluator),
            ];
            List<Definition> accepted = [];
            foreach (Grant grant in grants)
            {
                for (int slot = 0; slot < grant.Count; slot++)
                {
                    bool Fits(Definition candidate) => grant.Takes(candidate) && CharacterRules.Problem(rules, character, candidate, evaluator) is null;
                    Definition? picked = candidates.FirstOrDefault(Fits);
                    if (picked is not null)
                    {
                        candidates.Remove(picked);
                    }
                    else if (rules.OfType(DefinitionTypes.Feature).FirstOrDefault(Fits) is Definition standard)
                    {
                        picked = standard;
                        log.Add($"Level {index + 1}: assigned default {grant.KindText} '{picked.Name}' to satisfy target ruleset grant.");
                    }

                    if (picked is not null)
                    {
                        accepted.Add(picked);
                        character.Levels[^1] = character.Levels[^1] with { Features = [.. accepted] };
                    }
                }
            }

            foreach (Definition unused in candidates)
            {
                log.Add($"Dropped extra/ineligible feature '{unused.Name}' at level {index + 1}.");
            }

            List<string> boosts = level.Boosts.Take(CharacterRules.BoostsGranted(rules, character, evaluator)).ToList();
            if (boosts.Count != level.Boosts.Count)
            {
                log.Add($"Adjusted level {index + 1} attribute boosts to match target ruleset ({boosts.Count} kept).");
            }

            character.Levels[^1] = character.Levels[^1] with { Boosts = boosts };
        }
    }

    private static void FitEquipment(RuleSet rules, Character character, List<string> log)
    {
        List<ItemCopy> worn = [.. character.Equipment.Copies];
        character.Equipment.Clear();
        foreach (ItemCopy copy in worn)
        {
            if (!copy.Cursed && CharacterRules.EquipmentProblem(rules, character, copy) is string refused)
            {
                log.Add($"Dropped item '{copy.Item.Name}' ({refused}).");
            }
            else
            {
                character.Equipment.Add(copy);
            }
        }
    }

    private static void FitSpells(RuleSet rules, Character character, List<string> log)
    {
        if (!character.RetainedSpells)
        {
            foreach (Definition spell in character.Spells.ToList())
            {
                if (!CharacterRules.IsInertSpell(spell) && CharacterRules.SpellProblem(rules, character, spell) is string refused)
                {
                    character.Spells.Remove(spell);
                    log.Add($"Dropped spell '{spell.Name}' ({refused}).");
                }
            }
        }

        List<Definition> memorised = [.. character.Memorised];
        character.Memorised.Clear();
        Dictionary<Definition, decimal> budgets = CharacterRules.Budgets(rules, character);
        foreach (Definition spell in memorised)
        {
            if (CharacterRules.MemorisedProblem(rules, character, spell, budgets) is string refused)
            {
                log.Add($"Unmemorised '{spell.Name}' ({refused}).");
            }
            else
            {
                character.Memorised.Add(spell);
            }
        }
    }

    /// <summary>Works out the level track's maximum again from the levels the character has, when some were taken or it had none.</summary>
    private static void FitLevelTrack(RuleSet rules, Character character, bool trimmed, List<string> log)
    {
        if (rules.LevelTrack is not Definition track)
        {
            return;
        }

        if (!character.Tracks.TryGetValue(track.Id, out TrackValue? held))
        {
            character.Tracks[track.Id] = held = new TrackValue();
        }

        if (trimmed || held.Max is null)
        {
            decimal max = character.Levels.Sum(level => level.Gain);
            if (held.Max is decimal before && before != max)
            {
                log.Add($"Changed the maximum {track.Name} from {before} to {max}, for level {character.Level}.");
            }

            held.Max = max;
        }
    }

    /// <summary>Starts the tracks the character lacks, and brings each value down to the most it can now be.</summary>
    private static void FitTracks(RuleSet rules, Character character, List<string> log)
    {
        Evaluator evaluator = new(rules, null);
        CharacterRules.StartTracks(rules, character, evaluator);
        Creature creature = character.ToCreature();
        foreach (Definition track in rules.Tracks.Values)
        {
            TrackValue held = character.Tracks[track.Id];
            if (evaluator.KnownTrackMax(creature, track) is decimal max && held.Current > max)
            {
                log.Add($"Clamped {track.Name} from {held.Current} to {max} (target max {max}).");
                held.Current = max;
            }
        }
    }

    private static List<ModuleStamp> ReadStamps(JsonElement root)
    {
        List<ModuleStamp> stamps = [];
        if (!root.TryGetProperty("modules", out JsonElement modules) || modules.ValueKind != JsonValueKind.Array)
        {
            return stamps;
        }

        foreach (JsonElement entry in modules.EnumerateArray())
        {
            if (entry.ValueKind == JsonValueKind.Object
                && StringOf(entry, "id") is string id
                && StringOf(entry, "version") is string versionText
                && ModuleVersion.TryParse(versionText, out ModuleVersion version))
            {
                stamps.Add(new ModuleStamp(id, version));
            }
        }

        return stamps;
    }

    private static string? StringOf(JsonElement owner, string name)
    {
        return owner.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static string? TextOf(JsonObject owner, string name)
    {
        return owner[name] is JsonValue value && value.TryGetValue(out string? text) ? text : null;
    }
}
