using System.Text.Json;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;

namespace RustyTales.Core.Rules;

/// <summary>Resolved cast windup phase from an <c>fx_cue</c>.</summary>
public sealed record ResolvedFxCast(
    Definition? Fx,
    string? Socket,
    float Duration,
    Definition? Sound);

/// <summary>Resolved projectile/arc/beam travel phase from an <c>fx_cue</c>.</summary>
public sealed record ResolvedFxTravel(
    Definition? Fx,
    string Style,
    float Speed,
    float? Duration,
    float ArcHeight,
    string ColorHex,
    float Size,
    Definition? Sound);

/// <summary>Resolved impact or heal phase from an <c>fx_cue</c>.</summary>
public sealed record ResolvedFxImpact(
    Definition? Fx,
    float Duration,
    float HitStop,
    float Shake,
    string? FlashColorHex,
    float DecalDuration,
    Definition? Sound);

/// <summary>Resolved persistent condition aura from a condition <c>fx_cue</c>.</summary>
public sealed record ResolvedFxAura(
    Definition Fx,
    string? Socket,
    float OffsetX,
    float OffsetY,
    float OffsetZ,
    Definition? Sound);

/// <summary>Combined resolved phases for one combat action or damage/heal beat.</summary>
public sealed record ResolvedCombatFxCue(
    ResolvedFxCast? Cast,
    ResolvedFxTravel? Travel,
    ResolvedFxImpact? Impact,
    ResolvedFxImpact? Heal)
{
    public bool HasAny => Cast is not null || Travel is not null || Impact is not null || Heal is not null;
}

/// <summary>
/// Pure-Core resolver for <c>fx_cue</c> bindings in specificity order:
/// <c>spell</c> → <c>item</c> → <c>action</c> → <c>damage_type</c> → <c>defaults</c>.
/// </summary>
public static class FxCueResolver
{
    public static ResolvedCombatFxCue ResolveAction(
        RuleSet rules,
        ActionFact? action,
        string? damageType = null,
        bool isHeal = false)
    {
        List<Definition> chain = [];
        if (action?.SpellDefinition is Definition spell && rules.SpellFxCues.TryGetValue(spell, out Definition? spellCue))
        {
            chain.Add(spellCue);
        }

        if (action?.ItemDefinition is Definition item && rules.ItemFxCues.TryGetValue(item, out Definition? itemCue))
        {
            chain.Add(itemCue);
        }

        if (action?.ActionDefinition is Definition actDef && rules.ActionFxCues.TryGetValue(actDef, out Definition? actCue))
        {
            chain.Add(actCue);
        }

        if (!string.IsNullOrWhiteSpace(damageType)
            && rules.DamageTypeFxCues.TryGetValue(damageType.Trim(), out Definition? dmgCue))
        {
            chain.Add(dmgCue);
        }

        if (rules.DefaultFxCue is Definition defCue)
        {
            chain.Add(defCue);
        }

        ResolvedFxCast? cast = null;
        ResolvedFxTravel? travel = null;
        ResolvedFxImpact? impact = null;
        ResolvedFxImpact? heal = null;

        foreach (Definition cue in chain)
        {
            if (cast is null && cue.Json.TryGetProperty("cast", out JsonElement castEl))
            {
                cast = ParseCast(rules, cue, castEl);
            }

            if (travel is null && cue.Json.TryGetProperty("travel", out JsonElement travelEl))
            {
                travel = ParseTravel(rules, cue, travelEl);
            }

            if (impact is null && cue.Json.TryGetProperty("impact", out JsonElement impactEl))
            {
                impact = ParseImpact(rules, cue, "$.impact", impactEl);
            }

            if (heal is null && cue.Json.TryGetProperty("heal", out JsonElement healEl))
            {
                heal = ParseImpact(rules, cue, "$.heal", healEl);
            }
        }

        // Non-spell melee actions shouldn't inherit a generic spell projectile travel phase from defaults
        // unless the action/item/spell itself declared travel.
        if (travel is not null
            && action is not null
            && !chain.Take(chain.Count - (rules.DefaultFxCue is not null ? 1 : 0)).Any(c => c.Json.TryGetProperty("travel", out _))
            && action.SpellDefinition is null)
        {
            travel = null;
        }

        if (isHeal && heal is not null)
        {
            impact = heal;
        }

        return new ResolvedCombatFxCue(cast, travel, impact, heal);
    }

    public static ResolvedFxAura? ResolveConditionAura(RuleSet rules, string conditionQualifiedId)
    {
        if (rules.Find(DefinitionTypes.Condition, conditionQualifiedId, out _) is not Definition cond)
        {
            return null;
        }

        return ResolveConditionAura(rules, cond);
    }

    public static ResolvedFxAura? ResolveConditionAura(RuleSet rules, Definition condition)
    {
        if (!rules.ConditionFxCues.TryGetValue(condition, out Definition? cue)
            || !cue.Json.TryGetProperty("aura", out JsonElement auraEl)
            || rules.TryReference(cue, "$.aura.fx") is not Definition fx)
        {
            return null;
        }

        string? socket = auraEl.TryGetProperty("socket", out JsonElement sEl) ? sEl.GetString() : null;
        float ox = 0f, oy = 0f, oz = 0f;
        if (auraEl.TryGetProperty("offset", out JsonElement offEl) && offEl.GetArrayLength() >= 3)
        {
            ox = (float)offEl[0].GetDouble();
            oy = (float)offEl[1].GetDouble();
            oz = (float)offEl[2].GetDouble();
        }

        Definition? sound = rules.TryReference(cue, "$.aura.sound");
        return new ResolvedFxAura(fx, socket, ox, oy, oz, sound);
    }

    private static ResolvedFxCast ParseCast(RuleSet rules, Definition cue, JsonElement el)
    {
        Definition? fx = rules.TryReference(cue, "$.cast.fx");
        string? socket = el.TryGetProperty("socket", out JsonElement sEl) ? sEl.GetString() : null;
        float duration = el.TryGetProperty("duration", out JsonElement dEl) ? (float)dEl.GetDouble() : 0.18f;
        Definition? sound = rules.TryReference(cue, "$.cast.sound");
        return new ResolvedFxCast(fx, socket, duration, sound);
    }

    private static ResolvedFxTravel ParseTravel(RuleSet rules, Definition cue, JsonElement el)
    {
        Definition? fx = rules.TryReference(cue, "$.travel.fx");
        string style = el.TryGetProperty("style", out JsonElement stEl) ? stEl.GetString()! : "projectile";
        float speed = el.TryGetProperty("speed", out JsonElement spEl) ? (float)spEl.GetDouble() : 8.0f;
        float? duration = el.TryGetProperty("duration", out JsonElement dEl)
            ? (float)dEl.GetDouble()
            : style == "beam" ? 0.26f : null;
        float arcHeight = el.TryGetProperty("arc_height", out JsonElement aEl)
            ? (float)aEl.GetDouble()
            : style == "arc" ? 0.65f : 0f;
        string color = el.TryGetProperty("color", out JsonElement cEl) ? cEl.GetString()! : "#ffd46a";
        float size = el.TryGetProperty("size", out JsonElement szEl) ? (float)szEl.GetDouble() : 0.16f;
        Definition? sound = rules.TryReference(cue, "$.travel.sound");
        return new ResolvedFxTravel(fx, style, speed, duration, arcHeight, color, size, sound);
    }

    private static ResolvedFxImpact ParseImpact(RuleSet rules, Definition cue, string path, JsonElement el)
    {
        Definition? fx = rules.TryReference(cue, $"{path}.fx");
        float duration = el.TryGetProperty("duration", out JsonElement dEl) ? (float)dEl.GetDouble() : 0.28f;
        float hitStop = el.TryGetProperty("hit_stop", out JsonElement hsEl) ? (float)hsEl.GetDouble() : 0.06f;
        float shake = el.TryGetProperty("shake", out JsonElement shEl) ? (float)shEl.GetDouble() : 0f;
        string? flash = el.TryGetProperty("flash_color", out JsonElement flEl) ? flEl.GetString() : null;
        float decalDuration = el.TryGetProperty("decal_duration", out JsonElement decEl) ? (float)decEl.GetDouble() : 6.0f;
        Definition? sound = rules.TryReference(cue, $"{path}.sound");
        return new ResolvedFxImpact(fx, duration, hitStop, shake, flash, decalDuration, sound);
    }
}
