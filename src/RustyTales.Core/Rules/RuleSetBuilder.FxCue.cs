using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Modules;

namespace RustyTales.Core.Rules;

public sealed partial class RuleSetBuilder
{
    private void CheckFxCue(Definition cue)
    {
        if (_manifests[cue.Module].Kind == ModuleKind.Ruleset)
        {
            Error(cue, "fx_cue.module", "$", $"Ruleset module '{cue.Module}' cannot declare fx_cue definitions; put combat FX bindings in a campaign, extension or assets module.");
            return;
        }

        JsonElement json = cue.Json;
        bool hasAction = json.TryGetProperty("action", out _);
        bool hasSpell = json.TryGetProperty("spell", out _);
        bool hasItem = json.TryGetProperty("item", out _);
        bool hasDamageType = json.TryGetProperty("damage_type", out JsonElement dmgTypeEl);
        bool hasCondition = json.TryGetProperty("condition", out _);
        bool hasDefaults = json.TryGetProperty("defaults", out JsonElement defaultsEl) && defaultsEl.GetBoolean();

        int subjects = (hasAction ? 1 : 0)
            + (hasSpell ? 1 : 0)
            + (hasItem ? 1 : 0)
            + (hasDamageType ? 1 : 0)
            + (hasCondition ? 1 : 0)
            + (hasDefaults ? 1 : 0);

        if (subjects != 1)
        {
            Error(cue, "fx_cue.subject", "$", "An fx_cue binds combat FX to exactly one subject: give one of \"action\", \"spell\", \"item\", \"damage_type\", \"condition\", or \"defaults\": true.");
            return;
        }

        bool hasCast = json.TryGetProperty("cast", out JsonElement castEl);
        bool hasTravel = json.TryGetProperty("travel", out JsonElement travelEl);
        bool hasImpact = json.TryGetProperty("impact", out JsonElement impactEl);
        bool hasHeal = json.TryGetProperty("heal", out JsonElement healEl);
        bool hasAura = json.TryGetProperty("aura", out JsonElement auraEl);

        if (!hasCast && !hasTravel && !hasImpact && !hasHeal && !hasAura)
        {
            Error(cue, "fx_cue.empty", "$", "An fx_cue must declare at least one phase: \"cast\", \"travel\", \"impact\", \"heal\", or \"aura\".");
            return;
        }

        if (hasAura && !hasCondition && !hasDefaults)
        {
            Error(cue, "fx_cue.aura", "$.aura", "\"aura\" is only valid on a \"condition\" or \"defaults\" fx_cue.");
        }

        if (hasCast)
        {
            CheckFxCastPhase(cue, "$.cast", castEl);
        }

        if (hasTravel)
        {
            CheckFxTravelPhase(cue, "$.travel", travelEl);
        }

        if (hasImpact)
        {
            CheckFxImpactPhase(cue, "$.impact", impactEl);
        }

        if (hasHeal)
        {
            CheckFxImpactPhase(cue, "$.heal", healEl);
        }

        if (hasAura)
        {
            CheckFxAuraPhase(cue, "$.aura", auraEl);
        }

        if (hasDefaults)
        {
            if (_rules.DefaultFxCue is not null)
            {
                Error(cue, "fx_cue.duplicate", "$.defaults", $"Default combat FX cues are already defined by {_rules.DefaultFxCue.QualifiedId}; a module set has at most one defaults fx_cue.");
                return;
            }

            _rules.DefaultFxCue = cue;
            return;
        }

        if (hasDamageType)
        {
            string tag = dmgTypeEl.GetString()!.Trim().ToLowerInvariant();
            if (tag.Length == 0)
            {
                Error(cue, "fx_cue.damage_type", "$.damage_type", "damage_type must be a non-empty tag such as \"fire\" or \"slashing\".");
                return;
            }

            if (_rules.DamageTypeFxCues.TryGetValue(tag, out Definition? existing))
            {
                Error(cue, "fx_cue.duplicate", "$.damage_type", $"Damage type '{tag}' already has an fx_cue ({existing.QualifiedId}).");
                return;
            }

            _rules.DamageTypeFxCues[tag] = cue;
            return;
        }

        (string path, Dictionary<Definition, Definition> targetMap, string label) = hasAction
            ? ("$.action", _rules.ActionFxCues, "action")
            : hasSpell
                ? ("$.spell", _rules.SpellFxCues, "spell")
                : hasItem
                    ? ("$.item", _rules.ItemFxCues, "item")
                    : ("$.condition", _rules.ConditionFxCues, "condition");

        if (!_rules.References.TryGetValue((cue, path), out Definition? subject))
        {
            return;
        }

        if (targetMap.TryGetValue(subject, out Definition? earlier))
        {
            Error(cue, "fx_cue.duplicate", path, $"{subject.QualifiedId} already has a {label} fx_cue ({earlier.QualifiedId}).");
            return;
        }

        targetMap[subject] = cue;
    }

    private void CheckFxCastPhase(Definition cue, string path, JsonElement phase)
    {
        if (phase.TryGetProperty("socket", out JsonElement sockEl))
        {
            string socket = sockEl.GetString()!;
            if (!DefinitionIds.IsValid(socket))
            {
                Error(cue, "fx_cue.socket", $"{path}.socket", $"Socket name '{socket}' must use lowercase letters, digits and underscores.");
            }
        }

        if (phase.TryGetProperty("duration", out JsonElement durEl) && durEl.GetDouble() < 0)
        {
            Error(cue, "fx_cue.duration", $"{path}.duration", "cast.duration must be >= 0.");
        }
    }

    private void CheckFxTravelPhase(Definition cue, string path, JsonElement phase)
    {
        if (phase.TryGetProperty("speed", out JsonElement speedEl) && speedEl.GetDouble() <= 0)
        {
            Error(cue, "fx_cue.speed", $"{path}.speed", "travel.speed must be > 0.");
        }

        if (phase.TryGetProperty("duration", out JsonElement durEl) && durEl.GetDouble() <= 0)
        {
            Error(cue, "fx_cue.duration", $"{path}.duration", "travel.duration must be > 0.");
        }

        if (phase.TryGetProperty("arc_height", out JsonElement arcEl) && arcEl.GetDouble() < 0)
        {
            Error(cue, "fx_cue.arc_height", $"{path}.arc_height", "travel.arc_height must be >= 0.");
        }

        if (phase.TryGetProperty("size", out JsonElement sizeEl) && sizeEl.GetDouble() <= 0)
        {
            Error(cue, "fx_cue.size", $"{path}.size", "travel.size must be > 0.");
        }

        if (phase.TryGetProperty("color", out JsonElement colEl))
        {
            CheckFxHexColor(cue, "fx_cue.color", $"{path}.color", colEl.GetString()!);
        }
    }

    private void CheckFxImpactPhase(Definition cue, string path, JsonElement phase)
    {
        if (phase.TryGetProperty("duration", out JsonElement durEl) && durEl.GetDouble() < 0)
        {
            Error(cue, "fx_cue.duration", $"{path}.duration", $"{path}.duration must be >= 0.");
        }

        if (phase.TryGetProperty("hit_stop", out JsonElement hsEl))
        {
            double hs = hsEl.GetDouble();
            if (hs < 0 || hs > 0.5)
            {
                Error(cue, "fx_cue.hit_stop", $"{path}.hit_stop", $"{path}.hit_stop must be between 0 and 0.5 seconds.");
            }
        }

        if (phase.TryGetProperty("shake", out JsonElement shakeEl))
        {
            double shake = shakeEl.GetDouble();
            if (shake < 0 || shake > 1.0)
            {
                Error(cue, "fx_cue.shake", $"{path}.shake", $"{path}.shake must be between 0 and 1.");
            }
        }

        if (phase.TryGetProperty("decal_duration", out JsonElement decEl) && decEl.GetDouble() < 0)
        {
            Error(cue, "fx_cue.decal_duration", $"{path}.decal_duration", $"{path}.decal_duration must be >= 0.");
        }

        if (phase.TryGetProperty("flash_color", out JsonElement fcEl))
        {
            CheckFxHexColor(cue, "fx_cue.color", $"{path}.flash_color", fcEl.GetString()!);
        }
    }

    private void CheckFxAuraPhase(Definition cue, string path, JsonElement phase)
    {
        if (phase.TryGetProperty("socket", out JsonElement sockEl))
        {
            string socket = sockEl.GetString()!;
            if (!DefinitionIds.IsValid(socket))
            {
                Error(cue, "fx_cue.socket", $"{path}.socket", $"Socket name '{socket}' must use lowercase letters, digits and underscores.");
            }
        }
    }
}
