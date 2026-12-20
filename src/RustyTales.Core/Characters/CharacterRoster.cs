using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Modules;

namespace RustyTales.Core.Characters;

/// <summary>
/// One ruleset-bound character stored in the player's persistent character
/// stable, ready to be imported into any campaign built on the same ruleset.
/// </summary>
public sealed record StableEntry(
    string Id,
    string RulesetId,
    ModuleVersion RulesetVersion,
    string RulesetTitle,
    string Name,
    string? Race,
    string ClassText,
    int Level,
    string? PortraitId,
    string? OriginCampaign,
    DateTimeOffset UpdatedUtc,
    JsonObject Data,
    bool Active = false)
{
    public ModuleStamp RulesetStamp => new(RulesetId, RulesetVersion);
}

/// <summary>
/// Portable JSON codec and compatibility helpers for the player's ruleset-bound
/// character stable. Both the Game and the CLI share this format over Engine persistence.
/// </summary>
public static class CharacterRoster
{
    public const int CurrentFormat = 1;
    public const int DefaultMaxSlots = 16;
    public const int DefaultMaxActive = 6;

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Builds a stable entry for <paramref name="character"/> bound to <paramref name="set"/>'s baseline ruleset.</summary>
    public static StableEntry CreateEntry(ModuleSet set, Character character, string? existingId = null, string? originCampaign = null, IReadOnlyList<StableEntry>? existing = null)
    {
        LoadedModule ruleset = set.LoadOrder.FirstOrDefault(loaded => loaded.Manifest.Kind == ModuleKind.Ruleset)
            ?? throw new InvalidOperationException("Cannot store a character in the stable without a loaded ruleset module.");

        string id = string.IsNullOrWhiteSpace(existingId) ? NewId(character.Name, existing ?? []) : existingId;
        JsonObject data = JsonNode.Parse(CharacterFile.ToJson(character))!.AsObject();
        string classText = character.ClassLevels().Count > 1
            ? character.ClassText
            : character.Class is not null ? $"{character.Class.Name} {character.Level}" : $"Level {character.Level}";
        return new StableEntry(
            id,
            ruleset.Manifest.Id,
            ruleset.Manifest.Version,
            ruleset.Manifest.Title,
            character.Name,
            character.Race?.Name,
            classText,
            character.Level,
            character.Portrait?.QualifiedId,
            originCampaign,
            DateTimeOffset.UtcNow,
            data);
    }

    /// <summary>Whether <paramref name="entry"/> shares a compatible baseline ruleset with <paramref name="targetRuleset"/>.</summary>
    public static bool IsCompatibleWith(StableEntry entry, ModuleStamp targetRuleset)
    {
        if (!string.Equals(entry.RulesetId, targetRuleset.Id, StringComparison.Ordinal))
        {
            return false;
        }

        if (VersionRange.TryParse($"^{entry.RulesetVersion}", out VersionRange? forward) && forward!.Contains(targetRuleset.Version))
        {
            return true;
        }

        return VersionRange.TryParse($"^{targetRuleset.Version}", out VersionRange? backward) && backward!.Contains(entry.RulesetVersion);
    }

    public static byte[] Write(IReadOnlyList<StableEntry> entries)
    {
        JsonArray list = new(entries.Select(entry =>
        {
            JsonObject obj = new()
            {
                ["id"] = entry.Id,
                ["rulesetId"] = entry.RulesetId,
                ["rulesetVersion"] = entry.RulesetVersion.ToString(),
                ["rulesetTitle"] = entry.RulesetTitle,
                ["name"] = entry.Name,
                ["race"] = entry.Race,
                ["classText"] = entry.ClassText,
                ["level"] = entry.Level,
                ["portraitId"] = entry.PortraitId,
                ["originCampaign"] = entry.OriginCampaign,
                ["updatedUtc"] = entry.UpdatedUtc.ToString("O"),
                ["data"] = entry.Data.DeepClone(),
            };
            if (entry.Active)
            {
                obj["active"] = true;
            }

            return (JsonNode)obj;
        }).ToArray());
        JsonObject root = new()
        {
            ["format"] = CurrentFormat,
            ["characters"] = list,
        };
        return Encoding.UTF8.GetBytes(root.ToJsonString(WriteOptions));
    }

    /// <summary>Reads a stable payload fail-open: malformed individual entries become warnings rather than wiping the roster.</summary>
    public static List<StableEntry> Read(ReadOnlySpan<byte> utf8, List<string> warnings)
    {
        List<StableEntry> entries = [];
        if (utf8.IsEmpty)
        {
            return entries;
        }

        try
        {
            JsonNode? parsed = JsonNode.Parse(utf8);
            if (parsed is not JsonObject root || root["characters"] is not JsonArray characters)
            {
                warnings.Add("Character stable payload is missing its characters list.");
                return entries;
            }

            foreach (JsonNode? item in characters)
            {
                if (item is not JsonObject obj
                    || obj["id"]?.GetValue<string>() is not string id
                    || obj["rulesetId"]?.GetValue<string>() is not string rulesetId
                    || obj["rulesetVersion"]?.GetValue<string>() is not string versionText
                    || !ModuleVersion.TryParse(versionText, out ModuleVersion version)
                    || obj["name"]?.GetValue<string>() is not string name
                    || obj["data"] is not JsonObject data)
                {
                    warnings.Add("Skipped an unreadable entry in the character stable.");
                    continue;
                }

                string rulesetTitle = obj["rulesetTitle"]?.GetValue<string>() ?? rulesetId;
                string? race = obj["race"]?.GetValue<string>();
                string classText = obj["classText"]?.GetValue<string>() ?? "Level 1";
                int level = obj["level"]?.GetValue<int>() ?? 1;
                string? portraitId = obj["portraitId"]?.GetValue<string>();
                string? originCampaign = obj["originCampaign"]?.GetValue<string>();
                DateTimeOffset updated = obj["updatedUtc"]?.GetValue<string>() is string stamp && DateTimeOffset.TryParse(stamp, out DateTimeOffset dto)
                    ? dto
                    : DateTimeOffset.UnixEpoch;
                bool active = obj["active"]?.GetValueKind() == JsonValueKind.True;
                entries.Add(new StableEntry(id, rulesetId, version, rulesetTitle, name, race, classText, level, portraitId, originCampaign, updated, data.DeepClone().AsObject(), active));
            }
        }
        catch (JsonException exception)
        {
            warnings.Add($"Could not read the character stable: {exception.Message}");
        }

        return entries;
    }

    /// <summary>Finds a roster entry index by stable ID, 1-based slot index, or exact name (case-insensitive).</summary>
    public static int FindIndex(IReadOnlyList<StableEntry> entries, string selector)
    {
        if (string.IsNullOrWhiteSpace(selector))
        {
            return -1;
        }

        string trimmed = selector.Trim();
        for (int i = 0; i < entries.Count; i++)
        {
            if (string.Equals(entries[i].Id, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        if (int.TryParse(trimmed, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int slot)
            && slot >= 1 && slot <= entries.Count)
        {
            return slot - 1;
        }

        for (int i = 0; i < entries.Count; i++)
        {
            if (string.Equals(entries[i].Name, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>Adds a new entry to <paramref name="entries"/> while enforcing <paramref name="maxSlots"/> and <paramref name="maxActive"/>.</summary>
    public static bool TryAdd(List<StableEntry> entries, StableEntry entry, out string? error, int maxSlots = DefaultMaxSlots, int maxActive = DefaultMaxActive)
    {
        if (entries.Count >= maxSlots)
        {
            error = $"Roster is full ({entries.Count}/{maxSlots} slots). Delete an existing character first.";
            return false;
        }

        if (entry.Active && entries.Count(e => e.Active) >= maxActive)
        {
            error = $"Active party is full ({maxActive}/{maxActive} active members). Deactivate a member first.";
            return false;
        }

        entries.Add(entry);
        error = null;
        return true;
    }

    /// <summary>Removes the entry selected by ID, 1-based slot number, or name.</summary>
    public static bool TryDelete(List<StableEntry> entries, string selector, out StableEntry? removed, out string? error)
    {
        int index = FindIndex(entries, selector);
        if (index < 0)
        {
            removed = null;
            error = $"No roster character matches '{selector}'.";
            return false;
        }

        removed = entries[index];
        entries.RemoveAt(index);
        error = null;
        return true;
    }

    /// <summary>Renames the selected roster entry and updates its embedded character JSON name.</summary>
    public static bool TryRename(List<StableEntry> entries, string selector, string newName, out StableEntry? updated, out string? error)
    {
        if (string.IsNullOrWhiteSpace(newName))
        {
            updated = null;
            error = "Character name cannot be empty.";
            return false;
        }

        int index = FindIndex(entries, selector);
        if (index < 0)
        {
            updated = null;
            error = $"No roster character matches '{selector}'.";
            return false;
        }

        string trimmed = newName.Trim();
        StableEntry current = entries[index];
        JsonObject cloned = current.Data.DeepClone().AsObject();
        cloned["name"] = trimmed;
        updated = current with { Name = trimmed, Data = cloned, UpdatedUtc = DateTimeOffset.UtcNow };
        entries[index] = updated;
        error = null;
        return true;
    }

    /// <summary>Marks a roster entry active or inactive while enforcing <paramref name="maxActive"/> within the compatible ruleset scope.</summary>
    public static bool TrySetActive(List<StableEntry> entries, string selector, bool active, out StableEntry? updated, out string? error, int maxActive = DefaultMaxActive, ModuleStamp? rulesetScope = null)
    {
        int index = FindIndex(entries, selector);
        if (index < 0)
        {
            updated = null;
            error = $"No roster character matches '{selector}'.";
            return false;
        }

        StableEntry current = entries[index];
        // R12007-15: Scope active capacity to entries compatible with the target/entry ruleset so active
        // characters from another ruleset never fill or block an unrelated campaign's roster.
        ModuleStamp scope = rulesetScope ?? current.RulesetStamp;
        if (active && !current.Active && entries.Count(e => e.Active && IsCompatibleWith(e, scope)) >= maxActive)
        {
            updated = null;
            error = $"Active party is full ({maxActive}/{maxActive} active members). Deactivate a member first.";
            return false;
        }

        updated = current with { Active = active, UpdatedUtc = DateTimeOffset.UtcNow };
        entries[index] = updated;
        error = null;
        return true;
    }

    public static IReadOnlyList<StableEntry> ActiveEntries(IReadOnlyList<StableEntry> entries) =>
        entries.Where(e => e.Active).ToList();

    /// <summary>
    /// Imports a persisted roster selection into a campaign's starting active party and reserve roster (R12007-2).
    /// Active entries become the starting party (enforcing campaign min/max); compatible inactive entries become reserves.
    /// </summary>
    public static (List<Character> Party, List<Character> Reserves)? LoadStartingPartyAndReserves(
        ModuleSet set,
        Definition campaign,
        IReadOnlyList<StableEntry> entries,
        List<ModuleDiagnostic> problems,
        List<string>? log = null,
        Dictionary<Character, string>? stableIds = null)
    {
        ModuleStamp? targetRuleset = Character.RulesetStampOf(set);
        if (targetRuleset is null)
        {
            problems.Add(new ModuleDiagnostic("roster.start", "Cannot load a roster without a loaded ruleset module."));
            return null;
        }

        List<StableEntry> compatible = entries.Where(e => IsCompatibleWith(e, targetRuleset)).ToList();
        IReadOnlyList<StableEntry> active = ActiveEntries(compatible);
        (int min, int max) = PartyDomain.SizeOf(campaign);
        if (active.Count < min || active.Count > max)
        {
            problems.Add(new ModuleDiagnostic(
                "roster.start",
                $"{campaign.Name} takes an active party of {min} to {max}; the roster has {active.Count} active character(s).",
                campaign.Module,
                campaign.File,
                "$.party"));
            return null;
        }

        List<Character> party = [];
        List<Character> reserves = [];
        CharacterImportPolicy policy = CharacterImportPolicy.FromCampaign(campaign);

        foreach (StableEntry entry in compatible)
        {
            using JsonDocument doc = JsonDocument.Parse(entry.Data.ToJsonString());
            Character? loaded = null;

            // R12007-14: Preserve canonical same-ruleset CharacterFile item copies (charges, state, container contents)
            // directly when the stored character already satisfies campaign import policy; otherwise run cross-campaign import.
            if (entry.RulesetStamp == targetRuleset)
            {
                List<ModuleDiagnostic> canonicalProblems = [];
                Character? canonical = CharacterFile.Read(doc.RootElement, entry.Name, "$", set, canonicalProblems);
                if (canonical is not null
                    && canonicalProblems.Count == 0
                    && ((policy.AllowHigherLevel && (policy.MaxLevel is null || canonical.Level <= policy.MaxLevel.Value)) || canonical.Level <= 1))
                {
                    loaded = canonical;
                }
            }

            if (loaded is null)
            {
                CharacterImportResult result = CharacterImport.Import(doc.RootElement, entry.Name, set, campaign, policy, entry.RulesetStamp);
                if (!result.Succeeded || result.Character is null)
                {
                    problems.AddRange(result.Problems);
                    return null;
                }

                log?.AddRange(result.Log);
                loaded = result.Character;
            }

            if (string.IsNullOrWhiteSpace(loaded.Id))
            {
                loaded.Id = entry.Id;
            }

            if (stableIds is not null)
            {
                stableIds[loaded] = entry.Id;
            }

            if (entry.Active)
            {
                party.Add(loaded);
            }
            else
            {
                reserves.Add(loaded);
            }
        }

        return (party, reserves);
    }

    private static string NewId(string name, IReadOnlyList<StableEntry> existing)
    {
        string slug = new string(name.ToLowerInvariant().Select(ch => char.IsLetterOrDigit(ch) ? ch : '-').ToArray()).Trim('-');
        if (string.IsNullOrEmpty(slug))
        {
            slug = "hero";
        }

        HashSet<string> used = existing.Select(entry => entry.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int suffix = 1;
        while (used.Contains($"{slug}-{suffix}"))
        {
            suffix++;
        }

        return $"{slug}-{suffix}";
    }
}
