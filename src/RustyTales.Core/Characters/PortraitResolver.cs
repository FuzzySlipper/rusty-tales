using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;

namespace RustyTales.Core.Characters;

/// <summary>
/// The resolved portrait asset for a character or combatant at a moment in time,
/// together with the semantic state name (such as <c>normal</c>, <c>hurt</c>,
/// <c>critical</c>, <c>dead</c>, <c>speaking</c>, or an active condition ID)
/// and whether a dedicated state variant asset was selected over the base portrait.
/// </summary>
public sealed record ResolvedPortrait(Definition Asset, string State, bool IsVariant);

/// <summary>
/// Resolves dynamic condition/health/speaking portrait state variants and
/// wardrobe-synced portrait overrides from live campaign or combat state, with
/// graceful fallback to the base portrait. Pure-.NET and ruleset-agnostic.
/// </summary>
public static class PortraitResolver
{
    public const decimal HurtThreshold = 0.65m;
    public const decimal CriticalThreshold = 0.25m;

    /// <summary>
    /// Resolves the active portrait asset and semantic state for a character or combatant.
    /// Priority: <c>dead</c> &gt; active condition with explicit variant &gt; <c>critical</c>
    /// &gt; <c>hurt</c> &gt; <c>speaking</c> &gt; active condition &gt; <c>acting</c> (only if
    /// an explicit variant exists) &gt; <c>normal</c>.
    /// </summary>
    public static ResolvedPortrait? Resolve(
        RuleSet rules,
        Character? character = null,
        Definition? basePortrait = null,
        bool defeated = false,
        decimal? vitalCurrent = null,
        decimal? vitalMax = null,
        IReadOnlyCollection<string>? activeConditions = null,
        bool speaking = false,
        bool acting = false)
    {
        Definition? classDef = character?.Class;
        Definition? originBase = basePortrait
            ?? character?.Portrait
            ?? (classDef is not null && rules.FigurePortraits.TryGetValue(classDef, out Definition? figPortrait) ? figPortrait : null);

        if (originBase is null)
        {
            return null;
        }

        // 1. Apply wardrobe-synced base portrait override if any equipped/chosen wardrobe param=choice matches.
        Definition effectiveBase = ResolveWardrobeBase(rules, character, originBase, classDef);

        // 2. Gather declared state overrides (effectiveBase > originBase > class figure).
        Dictionary<string, Definition> stateMap = new(StringComparer.OrdinalIgnoreCase);
        if (classDef is not null && rules.FigurePortraitStates.TryGetValue(classDef, out IReadOnlyDictionary<string, Definition>? figStates))
        {
            foreach ((string k, Definition v) in figStates)
            {
                stateMap[k] = v;
            }
        }

        MergeAssetStates(rules, originBase, stateMap);
        if (effectiveBase != originBase)
        {
            MergeAssetStates(rules, effectiveBase, stateMap);
        }

        // 3. Collect normalized active condition keys (local ID and lowercase name).
        List<string> conditionKeys = [];
        if (activeConditions is not null)
        {
            foreach (string raw in activeConditions)
            {
                AddConditionKeys(raw, conditionKeys);
            }
        }
        else if (character is not null)
        {
            foreach (Definition cond in character.Conditions)
            {
                AddConditionKeys(cond.Id, conditionKeys);
                AddConditionKeys(cond.Name, conditionKeys);
            }
        }

        // 4. Compute vital health state if not explicitly provided.
        if (character is not null && (vitalCurrent is null || vitalMax is null))
        {
            (decimal? cur, decimal? max) = PrimaryVital(rules, character);
            vitalCurrent ??= cur;
            vitalMax ??= max;
        }

        bool isDead = defeated || (vitalMax is decimal m0 && m0 > 0m && vitalCurrent is decimal c0 && c0 <= 0m);
        decimal? ratio = vitalMax is decimal m && m > 0m && vitalCurrent is decimal c ? c / m : null;
        bool isCritical = !isDead && ratio is decimal r1 && r1 <= CriticalThreshold;
        bool isHurt = !isDead && !isCritical && ratio is decimal r2 && r2 <= HurtThreshold;

        // 5. Select semantic state and matching variant with graceful fallback.
        if (isDead)
        {
            return Pick(effectiveBase, stateMap, "dead", ["critical", "hurt"]);
        }

        // Active condition with an explicit portrait variant takes precedence over generic hurt/speaking.
        foreach (string key in conditionKeys)
        {
            if (stateMap.TryGetValue(key, out Definition? condPortrait))
            {
                return new ResolvedPortrait(condPortrait, key, condPortrait != effectiveBase);
            }
        }

        if (isCritical)
        {
            return Pick(effectiveBase, stateMap, "critical", ["hurt"]);
        }

        if (isHurt)
        {
            return Pick(effectiveBase, stateMap, "hurt", []);
        }

        if (speaking)
        {
            return Pick(effectiveBase, stateMap, "speaking", []);
        }

        if (conditionKeys.Count > 0)
        {
            return new ResolvedPortrait(effectiveBase, conditionKeys[0], false);
        }

        if (acting && stateMap.TryGetValue("acting", out Definition? actingPortrait))
        {
            return new ResolvedPortrait(actingPortrait, "acting", actingPortrait != effectiveBase);
        }

        return new ResolvedPortrait(effectiveBase, "normal", false);
    }

    private static ResolvedPortrait Pick(Definition baseAsset, Dictionary<string, Definition> stateMap, string state, string[] fallbacks)
    {
        if (stateMap.TryGetValue(state, out Definition? direct))
        {
            return new ResolvedPortrait(direct, state, direct != baseAsset);
        }

        foreach (string fb in fallbacks)
        {
            if (stateMap.TryGetValue(fb, out Definition? fallback))
            {
                return new ResolvedPortrait(fallback, state, fallback != baseAsset);
            }
        }

        return new ResolvedPortrait(baseAsset, state, false);
    }

    private static Definition ResolveWardrobeBase(RuleSet rules, Character? character, Definition originBase, Definition? classDef)
    {
        if (character is null)
        {
            return originBase;
        }

        FigureDress? dress = CharacterFigure.Dress(rules, character);
        if (dress is null || dress.Worn.Count == 0)
        {
            return originBase;
        }

        Dictionary<string, Definition> wardrobeMap = new(StringComparer.OrdinalIgnoreCase);
        if (classDef is not null && rules.FigureWardrobePortraits.TryGetValue(classDef, out IReadOnlyDictionary<string, Definition>? figMap))
        {
            foreach ((string k, Definition v) in figMap)
            {
                wardrobeMap[k] = v;
            }
        }

        if (originBase.Json.TryGetProperty("wardrobe_portraits", out JsonElement wpEl) && wpEl.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty prop in wpEl.EnumerateObject())
            {
                if (rules.TryReference(originBase, $"$.wardrobe_portraits.{prop.Name}") is Definition target)
                {
                    wardrobeMap[prop.Name] = target;
                }
            }
        }

        if (wardrobeMap.Count == 0)
        {
            return originBase;
        }

        // Prefer item-equipped wardrobe choices first, then character look choices.
        foreach (WornChoice choice in dress.Worn.OrderByDescending(w => w.Item is not null))
        {
            string key = $"{choice.Param}={choice.Choice}";
            if (wardrobeMap.TryGetValue(key, out Definition? matched))
            {
                return matched;
            }
        }

        return originBase;
    }

    private static void MergeAssetStates(RuleSet rules, Definition asset, Dictionary<string, Definition> stateMap)
    {
        if (!asset.Json.TryGetProperty("portrait_states", out JsonElement statesEl) || statesEl.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (JsonProperty prop in statesEl.EnumerateObject())
        {
            if (rules.TryReference(asset, $"$.portrait_states.{prop.Name}") is Definition target)
            {
                stateMap[prop.Name] = target;
            }
        }
    }

    private static void AddConditionKeys(string? raw, List<string> keys)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return;
        }

        string trimmed = raw.Trim();
        int colon = trimmed.IndexOf(':', StringComparison.Ordinal);
        string local = colon >= 0 ? trimmed[(colon + 1)..] : trimmed;
        string normalized = local.ToLowerInvariant().Replace(' ', '_');
        if (!string.IsNullOrEmpty(normalized) && !keys.Contains(normalized, StringComparer.OrdinalIgnoreCase))
        {
            keys.Add(normalized);
        }
    }

    public static (decimal? Current, decimal? Max) PrimaryVital(RuleSet rules, Character character)
    {
        HashSet<Definition> fought = rules.OfType(DefinitionTypes.Combat)
            .Select(combat => rules.Reference(combat, "$.track"))
            .ToHashSet();
        List<SheetTrack> tracks = CharacterSheet.Tracks(rules, character);
        foreach (SheetTrack track in tracks)
        {
            if (fought.Contains(track.Track))
            {
                return (track.Current, track.Max);
            }
        }

        if (fought.Count == 0 && tracks.Count > 0)
        {
            return (tracks[0].Current, tracks[0].Max);
        }

        return (null, null);
    }
}
