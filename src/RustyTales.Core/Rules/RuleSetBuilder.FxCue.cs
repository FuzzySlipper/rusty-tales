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
        bool hasTimedAction = json.TryGetProperty("timed_action", out _);

        int subjects = (hasTimedAction ? 1 : 0)
            + (hasAction ? 1 : 0)
            + (hasSpell ? 1 : 0)
            + (hasItem ? 1 : 0)
            + (hasDamageType ? 1 : 0)
            + (hasCondition ? 1 : 0)
            + (hasDefaults ? 1 : 0);

        if (subjects != 1)
        {
            Error(cue, "fx_cue.subject", "$", "An fx_cue binds combat FX to exactly one subject: give one of \"action\", \"spell\", \"item\", \"damage_type\", \"condition\", \"timed_action\", or \"defaults\": true.");
            return;
        }

        List<string> beats = DefinitionTypes.FxActionBeats.Where(beat => json.TryGetProperty(beat, out _)).ToList();
        if (hasTimedAction)
        {
            CheckTimedActionCue(cue, beats);
            return;
        }

        foreach (string beat in beats)
        {
            Error(cue, "fx_cue.phase", $"$.{beat}", $"\"{beat}\" is a timed action's beat: only an fx_cue with \"timed_action\" gives it.");
        }

        if (json.TryGetProperty("shot", out _))
        {
            Error(cue, "fx_cue.phase", "$.shot", "\"shot\" is for a timed_action projectile: only an fx_cue with \"timed_action\" gives it.");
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

    /// <summary>A timed action's cue gives beats for its phases and nothing else; one cue for each action.</summary>
    private void CheckTimedActionCue(Definition cue, List<string> beats)
    {
        foreach (string combat in new[] { "cast", "travel", "impact", "heal", "aura" })
        {
            if (cue.Json.TryGetProperty(combat, out _))
            {
                Error(cue, "fx_cue.phase", $"$.{combat}", $"A timed_action fx_cue gives beats for the action's phases (windup, commit, effect, recovery) and its hit, not \"{combat}\".");
            }
        }

        bool hasShot = cue.Json.TryGetProperty("shot", out JsonElement shotEl);
        if (beats.Count == 0 && !hasShot)
        {
            Error(cue, "fx_cue.empty", "$", "A timed_action fx_cue must give at least one beat (\"windup\", \"commit\", \"effect\", \"recovery\", \"hit\", \"world_hit\") or \"shot\".");
            return;
        }

        if (hasShot)
        {
            CheckAttachmentBinaryFile(cue, shotEl.GetProperty("mesh").GetString()!, "$.shot.mesh", ".glb", "glTF", "fx_cue.shot.mesh");
            if (shotEl.TryGetProperty("scale", out JsonElement scaleEl))
            {
                double scale = scaleEl.GetDouble();
                if (!double.IsFinite(scale) || scale <= 0)
                {
                    Error(cue, "fx_cue.shot.scale", "$.shot.scale", "shot.scale must be > 0.");
                }
            }

            if (shotEl.TryGetProperty("spin_deg_per_sec", out JsonElement spinEl) && !double.IsFinite(spinEl.GetDouble()))
            {
                Error(cue, "fx_cue.shot.spin", "$.shot.spin_deg_per_sec", "shot.spin_deg_per_sec must be finite.");
            }
        }

        foreach (string beat in beats)
        {
            JsonElement phase = cue.Json.GetProperty(beat);
            string path = $"$.{beat}";
            if (phase.TryGetProperty("socket", out JsonElement socket) && !DefinitionIds.IsValid(socket.GetString()!))
            {
                Error(cue, "fx_cue.socket", $"{path}.socket", $"Socket name '{socket.GetString()}' must use lowercase letters, digits and underscores.");
            }

            if ((beat == "hit" || beat == "world_hit") && phase.TryGetProperty("lunge", out _))
            {
                Error(cue, "fx_cue.lunge", $"{path}.lunge", $"The {beat} beat plays where the blow lands: it has no lunge.");
            }
            else if (phase.TryGetProperty("lunge", out JsonElement lunge) && lunge.GetDouble() is < 0 or > 1)
            {
                Error(cue, "fx_cue.lunge", $"{path}.lunge", $"{beat}.lunge is how far the figure punches forward, from 0 to 1 cell.");
            }

            if (phase.TryGetProperty("decal_duration", out JsonElement decal) && decal.GetDouble() < 0)
            {
                Error(cue, "fx_cue.duration", $"{path}.decal_duration", $"{beat}.decal_duration must be >= 0.");
            }

            if (phase.TryGetProperty("hit_stop_ms", out JsonElement hsEl) && hsEl.GetDouble() is < 0 or > 250)
            {
                Error(cue, "fx_cue.range", $"{path}.hit_stop_ms", $"{beat}.hit_stop_ms must be between 0 and 250.");
            }

            if (phase.TryGetProperty("shake", out JsonElement shakeEl) && shakeEl.GetDouble() is < 0 or > 1)
            {
                Error(cue, "fx_cue.range", $"{path}.shake", $"{beat}.shake must be between 0 and 1.");
            }

            if (phase.TryGetProperty("camera_kick", out JsonElement kickEl) && kickEl.GetDouble() is < -1 or > 1)
            {
                Error(cue, "fx_cue.range", $"{path}.camera_kick", $"{beat}.camera_kick must be between -1 and 1.");
            }

            if (phase.TryGetProperty("hit_flash_ms", out JsonElement hfEl) && hfEl.GetDouble() is < 0 or > 500)
            {
                Error(cue, "fx_cue.range", $"{path}.hit_flash_ms", $"{beat}.hit_flash_ms must be between 0 and 500.");
            }

            if (phase.TryGetProperty("hit_recoil", out JsonElement hrEl) && hrEl.GetDouble() is < 0 or > 1)
            {
                Error(cue, "fx_cue.range", $"{path}.hit_recoil", $"{beat}.hit_recoil must be between 0 and 1.");
            }

            bool hasHitFeel = phase.TryGetProperty("hit_stop_ms", out _)
                || phase.TryGetProperty("shake", out _)
                || phase.TryGetProperty("camera_kick", out _)
                || phase.TryGetProperty("hit_marker", out _)
                || phase.TryGetProperty("hit_flash_ms", out _)
                || phase.TryGetProperty("hit_recoil", out _);
            if (!phase.TryGetProperty("fx", out _) && !phase.TryGetProperty("sound", out _) && !phase.TryGetProperty("lunge", out _) && !hasHitFeel)
            {
                Error(cue, "fx_cue.empty", path, $"The {beat} beat plays nothing: give it \"fx\", \"sound\", \"lunge\", or hit-feel feedback fields.");
            }
        }

        if (!_rules.References.TryGetValue((cue, "$.timed_action"), out Definition? action))
        {
            return;
        }

        if (_rules.TimedActionFxCues.TryGetValue(action, out Definition? earlier))
        {
            Error(cue, "fx_cue.duplicate", "$.timed_action", $"{action.QualifiedId} already has a timed_action fx_cue ({earlier.QualifiedId}).");
            return;
        }

        _rules.TimedActionFxCues[action] = cue;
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
