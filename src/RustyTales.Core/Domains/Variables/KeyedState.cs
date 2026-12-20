using System.Globalization;
using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;

namespace RustyTales.Core.Domains;

/// <summary>
/// Scoped persistent keyed numeric maps and integer-indexed bitsets shared across expressions,
/// inline data operations, TypeScript script ops/queries, and saves (#12006).
/// <para>
/// Supported <c>scope</c> strings:
/// <list type="bullet">
/// <item><c>"campaign"</c> — campaign-wide maps/bitsets.</item>
/// <item><c>"area"</c> or <c>"area:&lt;area_id&gt;"</c> — current or named area.</item>
/// <item><c>"faction:&lt;faction_id&gt;"</c> — named faction (supports signed values and 2D keys such as <c>"f1:f2"</c>).</item>
/// <item><c>"character"</c> or <c>"character:&lt;char_id&gt;"</c> — current character (<c>self</c>/leader) or character by stable <see cref="Character.EffectiveId"/> across party, roster, absent NPCs, and stranded characters.</item>
/// <item><c>""</c> or <c>"auto"</c> — documented resolution order: current character (if it owns the map/bitset), then current area (if it owns the map/bitset), then campaign.</item>
/// </list>
/// </para>
/// </summary>
public static class KeyedState
{
    public const string ScopeDocumentation =
        "Scope: \"campaign\", \"area\", \"area:<area_id>\", \"faction:<faction_id>\", \"character\", \"character:<character_id>\", or \"auto\"/\"\" (resolves character -> current area -> campaign).";

    /// <summary>Assigns deterministic unique <see cref="Character.Id"/> values to every character in <paramref name="state"/> that lacks one or collides with an earlier character's ID.</summary>
    public static void EnsureStableCharacterIds(CampaignState state)
    {
        HashSet<string> used = new(StringComparer.Ordinal);
        List<Character> all = state.Party
            .Concat(state.Roster)
            .Concat(state.AbsentNpcs)
            .Concat(state.Stranded.Select(s => s.Character))
            .ToList();
        List<Character> needsId = [];

        foreach (Character c in all)
        {
            if (!string.IsNullOrWhiteSpace(c.Id) && used.Add(c.Id))
            {
                continue;
            }

            needsId.Add(c);
        }

        foreach (Character c in needsId)
        {
            c.Id = AllocateStableId(c, used);
        }
    }

    /// <summary>Ensures a single newly added character has a deterministic unique <see cref="Character.Id"/> within <paramref name="state"/>.</summary>
    public static string EnsureStableId(CampaignState state, Character character)
    {
        HashSet<string> used = new(StringComparer.Ordinal);
        foreach (Character c in state.Party
            .Concat(state.Roster)
            .Concat(state.AbsentNpcs)
            .Concat(state.Stranded.Select(s => s.Character)))
        {
            if (!ReferenceEquals(c, character) && !string.IsNullOrWhiteSpace(c.Id))
            {
                used.Add(c.Id);
            }
        }

        if (!string.IsNullOrWhiteSpace(character.Id) && !used.Contains(character.Id))
        {
            return character.Id;
        }

        character.Id = AllocateStableId(character, used);
        return character.Id;
    }

    private static string AllocateStableId(Character character, HashSet<string> used)
    {
        string baseId = character.Npc is Definition npc
            ? npc.QualifiedId
            : Slugify(character.Name);
        if (string.IsNullOrWhiteSpace(baseId))
        {
            baseId = "character";
        }

        string candidate = baseId;
        int suffix = 2;
        while (!used.Add(candidate))
        {
            candidate = $"{baseId}_{suffix++}";
        }

        return candidate;
    }

    private static string Slugify(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "character";
        }

        Span<char> buf = stackalloc char[Math.Min(raw.Length, 64)];
        int len = 0;
        bool prevUnderscore = false;
        foreach (char ch in raw.Trim())
        {
            if (len >= buf.Length)
            {
                break;
            }

            if (char.IsLetterOrDigit(ch))
            {
                buf[len++] = char.ToLowerInvariant(ch);
                prevUnderscore = false;
            }
            else if (!prevUnderscore && len > 0)
            {
                buf[len++] = '_';
                prevUnderscore = true;
            }
        }

        while (len > 0 && buf[len - 1] == '_')
        {
            len--;
        }

        return len == 0 ? "character" : new string(buf[..len]);
    }

    /// <summary>Finds a character across active party, roster, absent NPCs, and stranded members by stable ID, name, or 1-based party index.</summary>
    public static Character? FindCharacter(CampaignState state, string selector)
    {
        if (string.IsNullOrWhiteSpace(selector))
        {
            return state.Party.FirstOrDefault();
        }

        string trimmed = selector.Trim();
        IEnumerable<Character> all = state.Party
            .Concat(state.Roster)
            .Concat(state.AbsentNpcs)
            .Concat(state.Stranded.Select(s => s.Character));

        // 1. Exact stable ID match (case-sensitive, then case-insensitive).
        foreach (Character c in all)
        {
            if (string.Equals(c.EffectiveId, trimmed, StringComparison.Ordinal))
            {
                return c;
            }
        }

        foreach (Character c in all)
        {
            if (string.Equals(c.EffectiveId, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return c;
            }
        }

        // 2. 1-based active party index fallback.
        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out int oneBased)
            && oneBased >= 1 && oneBased <= state.Party.Count)
        {
            return state.Party[oneBased - 1];
        }

        // 3. Name fallback.
        foreach (Character c in all)
        {
            if (string.Equals(c.Name, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return c;
            }
        }

        return null;
    }

    /// <summary>Formats a numeric key canonically (stripping trailing decimal zeros so 12 and 12.0 both become "12").</summary>
    public static string NormalizeDecimalKey(decimal number)
    {
        if (number == 0m)
        {
            return "0";
        }

        if (decimal.Truncate(number) == number && number >= long.MinValue && number <= long.MaxValue)
        {
            return ((long)number).ToString(CultureInfo.InvariantCulture);
        }

        return number.ToString("0.############################", CultureInfo.InvariantCulture);
    }

    public static string NormalizeKey(Value key) => key.Type switch
    {
        ExprType.Number => NormalizeDecimalKey(key.Number),
        ExprType.Boolean => key.Boolean ? "true" : "false",
        _ => key.Text,
    };

    public static string NormalizeJsonKey(JsonElement keyEl) => keyEl.ValueKind switch
    {
        JsonValueKind.Number when keyEl.TryGetDecimal(out decimal n) => NormalizeDecimalKey(n),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.String => keyEl.GetString() ?? "",
        _ => keyEl.GetRawText(),
    };

    public static decimal GetMapValue(
        RuleSet rules,
        CampaignState state,
        string? scope,
        string mapName,
        string key,
        decimal defaultValue = 0m,
        string? currentCharacterId = null,
        Definition? currentArea = null)
    {
        SortedDictionary<string, decimal>? map = ResolveMapForRead(rules, state, scope, mapName, currentCharacterId, currentArea);
        return map is not null && map.TryGetValue(key, out decimal val) ? val : defaultValue;
    }

    public static bool HasMapKey(
        RuleSet rules,
        CampaignState state,
        string? scope,
        string mapName,
        string key,
        string? currentCharacterId = null,
        Definition? currentArea = null)
    {
        SortedDictionary<string, decimal>? map = ResolveMapForRead(rules, state, scope, mapName, currentCharacterId, currentArea);
        return map is not null && map.ContainsKey(key);
    }

    public static int CountMapKeys(
        RuleSet rules,
        CampaignState state,
        string? scope,
        string mapName,
        string? currentCharacterId = null,
        Definition? currentArea = null)
    {
        SortedDictionary<string, decimal>? map = ResolveMapForRead(rules, state, scope, mapName, currentCharacterId, currentArea);
        return map?.Count ?? 0;
    }

    public static IReadOnlyList<(string Key, decimal Value)> GetMapEntries(
        RuleSet rules,
        CampaignState state,
        string? scope,
        string mapName,
        string? currentCharacterId = null)
    {
        SortedDictionary<string, decimal>? map = ResolveMapForRead(rules, state, scope, mapName, currentCharacterId);
        if (map is null || map.Count == 0)
        {
            return [];
        }

        List<(string Key, decimal Value)> entries = new(map.Count);
        foreach (KeyValuePair<string, decimal> kv in map)
        {
            entries.Add((kv.Key, kv.Value));
        }

        return entries;
    }

    public static decimal SetMapValue(
        RuleSet rules,
        CampaignState state,
        string? scope,
        string mapName,
        string key,
        decimal value,
        string? currentCharacterId = null)
    {
        SortedDictionary<string, decimal> map = ResolveMapForWrite(rules, state, scope, mapName, currentCharacterId);
        map[key] = value;
        return value;
    }

    public static decimal AddMapValue(
        RuleSet rules,
        CampaignState state,
        string? scope,
        string mapName,
        string key,
        decimal delta,
        string? currentCharacterId = null)
    {
        SortedDictionary<string, decimal> map = ResolveMapForWrite(rules, state, scope, mapName, currentCharacterId);
        decimal next = map.TryGetValue(key, out decimal cur) ? cur + delta : delta;
        map[key] = next;
        return next;
    }

    public static bool RemoveMapKey(
        RuleSet rules,
        CampaignState state,
        string? scope,
        string mapName,
        string key,
        string? currentCharacterId = null)
    {
        Dictionary<string, SortedDictionary<string, decimal>>? container = ResolveMapContainer(rules, state, scope, mapName, create: false, currentCharacterId);
        if (container is null || !container.TryGetValue(mapName, out SortedDictionary<string, decimal>? map))
        {
            return false;
        }

        bool removed = map.Remove(key);
        if (map.Count == 0)
        {
            container.Remove(mapName);
        }

        return removed;
    }

    public static void ClearMap(
        RuleSet rules,
        CampaignState state,
        string? scope,
        string mapName,
        string? currentCharacterId = null)
    {
        Dictionary<string, SortedDictionary<string, decimal>>? container = ResolveMapContainer(rules, state, scope, mapName, create: false, currentCharacterId);
        container?.Remove(mapName);
    }

    public static bool TestBit(
        RuleSet rules,
        CampaignState state,
        string? scope,
        string bitsetName,
        int index,
        string? currentCharacterId = null,
        Definition? currentArea = null)
    {
        if (index < 0)
        {
            return false;
        }

        SortedSet<int>? bits = ResolveBitsetForRead(rules, state, scope, bitsetName, currentCharacterId, currentArea);
        return bits is not null && bits.Contains(index);
    }

    public static int CountBits(
        RuleSet rules,
        CampaignState state,
        string? scope,
        string bitsetName,
        string? currentCharacterId = null,
        Definition? currentArea = null)
    {
        SortedSet<int>? bits = ResolveBitsetForRead(rules, state, scope, bitsetName, currentCharacterId, currentArea);
        return bits?.Count ?? 0;
    }

    public static int FirstSetBit(
        RuleSet rules,
        CampaignState state,
        string? scope,
        string bitsetName,
        string? currentCharacterId = null,
        Definition? currentArea = null)
    {
        SortedSet<int>? bits = ResolveBitsetForRead(rules, state, scope, bitsetName, currentCharacterId, currentArea);
        return bits is not null && bits.Count > 0 ? bits.Min : -1;
    }

    public static IReadOnlyList<int> ListBits(
        RuleSet rules,
        CampaignState state,
        string? scope,
        string bitsetName,
        string? currentCharacterId = null)
    {
        SortedSet<int>? bits = ResolveBitsetForRead(rules, state, scope, bitsetName, currentCharacterId);
        return bits is not null && bits.Count > 0 ? bits.ToList() : [];
    }

    public static bool SetBit(
        RuleSet rules,
        CampaignState state,
        string? scope,
        string bitsetName,
        int index,
        bool value = true,
        string? currentCharacterId = null)
    {
        if (index < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(index), $"Bit index must be >= 0 (got {index}).");
        }

        if (!value)
        {
            ClearBit(rules, state, scope, bitsetName, index, currentCharacterId);
            return false;
        }

        SortedSet<int> bits = ResolveBitsetForWrite(rules, state, scope, bitsetName, currentCharacterId);
        bits.Add(index);
        return true;
    }

    public static void ClearBit(
        RuleSet rules,
        CampaignState state,
        string? scope,
        string bitsetName,
        int index,
        string? currentCharacterId = null)
    {
        if (index < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(index), $"Bit index must be >= 0 (got {index}).");
        }

        Dictionary<string, SortedSet<int>>? container = ResolveBitsetContainer(rules, state, scope, bitsetName, create: false, currentCharacterId);
        if (container is null || !container.TryGetValue(bitsetName, out SortedSet<int>? bits))
        {
            return;
        }

        bits.Remove(index);
        if (bits.Count == 0)
        {
            container.Remove(bitsetName);
        }
    }

    public static bool ToggleBit(
        RuleSet rules,
        CampaignState state,
        string? scope,
        string bitsetName,
        int index,
        string? currentCharacterId = null)
    {
        if (index < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(index), $"Bit index must be >= 0 (got {index}).");
        }

        if (TestBit(rules, state, scope, bitsetName, index, currentCharacterId))
        {
            ClearBit(rules, state, scope, bitsetName, index, currentCharacterId);
            return false;
        }

        SetBit(rules, state, scope, bitsetName, index, true, currentCharacterId);
        return true;
    }

    public static void ClearBitset(
        RuleSet rules,
        CampaignState state,
        string? scope,
        string bitsetName,
        string? currentCharacterId = null)
    {
        Dictionary<string, SortedSet<int>>? container = ResolveBitsetContainer(rules, state, scope, bitsetName, create: false, currentCharacterId);
        container?.Remove(bitsetName);
    }

    private static SortedDictionary<string, decimal>? ResolveMapForRead(
        RuleSet rules,
        CampaignState state,
        string? scope,
        string mapName,
        string? currentCharacterId,
        Definition? currentArea = null)
    {
        Dictionary<string, SortedDictionary<string, decimal>>? container = ResolveMapContainer(rules, state, scope, mapName, create: false, currentCharacterId, currentArea);
        return container is not null && container.TryGetValue(mapName, out SortedDictionary<string, decimal>? map) ? map : null;
    }

    private static SortedDictionary<string, decimal> ResolveMapForWrite(
        RuleSet rules,
        CampaignState state,
        string? scope,
        string mapName,
        string? currentCharacterId,
        Definition? currentArea = null)
    {
        Dictionary<string, SortedDictionary<string, decimal>> container = ResolveMapContainer(rules, state, scope, mapName, create: true, currentCharacterId, currentArea)
            ?? throw new InvalidOperationException($"Could not resolve keyed map scope '{scope ?? "auto"}'.");
        if (!container.TryGetValue(mapName, out SortedDictionary<string, decimal>? map))
        {
            map = new SortedDictionary<string, decimal>(StringComparer.Ordinal);
            container[mapName] = map;
        }

        return map;
    }

    private static SortedSet<int>? ResolveBitsetForRead(
        RuleSet rules,
        CampaignState state,
        string? scope,
        string bitsetName,
        string? currentCharacterId,
        Definition? currentArea = null)
    {
        Dictionary<string, SortedSet<int>>? container = ResolveBitsetContainer(rules, state, scope, bitsetName, create: false, currentCharacterId, currentArea);
        return container is not null && container.TryGetValue(bitsetName, out SortedSet<int>? bits) ? bits : null;
    }

    private static SortedSet<int> ResolveBitsetForWrite(
        RuleSet rules,
        CampaignState state,
        string? scope,
        string bitsetName,
        string? currentCharacterId,
        Definition? currentArea = null)
    {
        Dictionary<string, SortedSet<int>> container = ResolveBitsetContainer(rules, state, scope, bitsetName, create: true, currentCharacterId, currentArea)
            ?? throw new InvalidOperationException($"Could not resolve bitset scope '{scope ?? "auto"}'.");
        if (!container.TryGetValue(bitsetName, out SortedSet<int>? bits))
        {
            bits = [];
            container[bitsetName] = bits;
        }

        return bits;
    }

    private static Dictionary<string, SortedDictionary<string, decimal>>? ResolveMapContainer(
        RuleSet rules,
        CampaignState state,
        string? rawScope,
        string mapName,
        bool create,
        string? currentCharacterId,
        Definition? currentArea = null)
    {
        Definition? activeArea = currentArea ?? state.Position.Area;
        string scope = (rawScope ?? "").Trim();
        if (scope.Length == 0 || string.Equals(scope, "auto", StringComparison.OrdinalIgnoreCase))
        {
            // Documented resolution order: current character -> current area -> campaign.
            Character? curChar = currentCharacterId is not null
                ? FindCharacter(state, currentCharacterId)
                : state.Party.FirstOrDefault();
            if (curChar is not null && curChar.Maps.ContainsKey(mapName))
            {
                return curChar.Maps;
            }

            if (activeArea is Definition curArea
                && state.Values.AreaMaps.TryGetValue(curArea.QualifiedId, out Dictionary<string, SortedDictionary<string, decimal>>? curAreaMaps)
                && curAreaMaps.ContainsKey(mapName))
            {
                return curAreaMaps;
            }

            return state.Values.CampaignMaps;
        }

        if (string.Equals(scope, "campaign", StringComparison.OrdinalIgnoreCase))
        {
            return state.Values.CampaignMaps;
        }

        if (string.Equals(scope, "area", StringComparison.OrdinalIgnoreCase))
        {
            if (activeArea is not Definition area)
            {
                return null;
            }

            return GetOrCreateNestedMap(state.Values.AreaMaps, area.QualifiedId, create);
        }

        if (scope.StartsWith("area:", StringComparison.OrdinalIgnoreCase))
        {
            string areaRef = scope[5..].Trim();
            string areaQid = rules.Find(DefinitionTypes.Area, areaRef, out _)?.QualifiedId ?? areaRef;
            return GetOrCreateNestedMap(state.Values.AreaMaps, areaQid, create);
        }

        if (scope.StartsWith("faction:", StringComparison.OrdinalIgnoreCase))
        {
            string factionId = scope[8..].Trim();
            if (factionId.Length == 0)
            {
                return null;
            }

            return GetOrCreateNestedMap(state.Values.FactionMaps, factionId, create);
        }

        if (string.Equals(scope, "character", StringComparison.OrdinalIgnoreCase))
        {
            Character? ch = currentCharacterId is not null
                ? FindCharacter(state, currentCharacterId)
                : state.Party.FirstOrDefault();
            return ch?.Maps;
        }

        if (scope.StartsWith("character:", StringComparison.OrdinalIgnoreCase))
        {
            Character? ch = FindCharacter(state, scope[10..]);
            return ch?.Maps;
        }

        if (scope.StartsWith("member:", StringComparison.OrdinalIgnoreCase))
        {
            Character? ch = FindCharacter(state, scope[7..]);
            return ch?.Maps;
        }

        return null;
    }

    private static Dictionary<string, SortedSet<int>>? ResolveBitsetContainer(
        RuleSet rules,
        CampaignState state,
        string? rawScope,
        string bitsetName,
        bool create,
        string? currentCharacterId,
        Definition? currentArea = null)
    {
        Definition? activeArea = currentArea ?? state.Position.Area;
        string scope = (rawScope ?? "").Trim();
        if (scope.Length == 0 || string.Equals(scope, "auto", StringComparison.OrdinalIgnoreCase))
        {
            // Documented resolution order: current character -> current area -> campaign.
            Character? curChar = currentCharacterId is not null
                ? FindCharacter(state, currentCharacterId)
                : state.Party.FirstOrDefault();
            if (curChar is not null && curChar.Bitsets.ContainsKey(bitsetName))
            {
                return curChar.Bitsets;
            }

            if (activeArea is Definition curArea
                && state.Values.AreaBitsets.TryGetValue(curArea.QualifiedId, out Dictionary<string, SortedSet<int>>? curAreaBits)
                && curAreaBits.ContainsKey(bitsetName))
            {
                return curAreaBits;
            }

            return state.Values.CampaignBitsets;
        }

        if (string.Equals(scope, "campaign", StringComparison.OrdinalIgnoreCase))
        {
            return state.Values.CampaignBitsets;
        }

        if (string.Equals(scope, "area", StringComparison.OrdinalIgnoreCase))
        {
            if (activeArea is not Definition area)
            {
                return null;
            }

            return GetOrCreateNestedBitset(state.Values.AreaBitsets, area.QualifiedId, create);
        }

        if (scope.StartsWith("area:", StringComparison.OrdinalIgnoreCase))
        {
            string areaRef = scope[5..].Trim();
            string areaQid = rules.Find(DefinitionTypes.Area, areaRef, out _)?.QualifiedId ?? areaRef;
            return GetOrCreateNestedBitset(state.Values.AreaBitsets, areaQid, create);
        }

        if (scope.StartsWith("faction:", StringComparison.OrdinalIgnoreCase))
        {
            string factionId = scope[8..].Trim();
            if (factionId.Length == 0)
            {
                return null;
            }

            return GetOrCreateNestedBitset(state.Values.FactionBitsets, factionId, create);
        }

        if (string.Equals(scope, "character", StringComparison.OrdinalIgnoreCase))
        {
            Character? ch = currentCharacterId is not null
                ? FindCharacter(state, currentCharacterId)
                : state.Party.FirstOrDefault();
            return ch?.Bitsets;
        }

        if (scope.StartsWith("character:", StringComparison.OrdinalIgnoreCase))
        {
            Character? ch = FindCharacter(state, scope[10..]);
            return ch?.Bitsets;
        }

        if (scope.StartsWith("member:", StringComparison.OrdinalIgnoreCase))
        {
            Character? ch = FindCharacter(state, scope[7..]);
            return ch?.Bitsets;
        }

        return null;
    }

    private static Dictionary<string, SortedDictionary<string, decimal>>? GetOrCreateNestedMap(
        Dictionary<string, Dictionary<string, SortedDictionary<string, decimal>>> root,
        string scopeId,
        bool create)
    {
        if (root.TryGetValue(scopeId, out Dictionary<string, SortedDictionary<string, decimal>>? existing))
        {
            return existing;
        }

        if (!create)
        {
            return null;
        }

        Dictionary<string, SortedDictionary<string, decimal>> created = new(StringComparer.Ordinal);
        root[scopeId] = created;
        return created;
    }

    private static Dictionary<string, SortedSet<int>>? GetOrCreateNestedBitset(
        Dictionary<string, Dictionary<string, SortedSet<int>>> root,
        string scopeId,
        bool create)
    {
        if (root.TryGetValue(scopeId, out Dictionary<string, SortedSet<int>>? existing))
        {
            return existing;
        }

        if (!create)
        {
            return null;
        }

        Dictionary<string, SortedSet<int>> created = new(StringComparer.Ordinal);
        root[scopeId] = created;
        return created;
    }
}
