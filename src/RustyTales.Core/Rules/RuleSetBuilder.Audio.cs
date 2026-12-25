using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Modules;

namespace RustyTales.Core.Rules;

public sealed partial class RuleSetBuilder
{
    private void CheckSoundBank(Definition bank)
    {
        ModuleKind kind = _manifests[bank.Module].Kind;
        if (kind == ModuleKind.Ruleset)
        {
            Error(bank, "sound_bank.module", "$", $"Sound banks are audio assets, so they live in assets, extension or campaign modules; '{bank.Module}' is a {ModuleKinds.Name(kind)}.");
        }

        JsonElement json = bank.Json;
        JsonElement clips = json.GetProperty("clips");
        if (clips.GetArrayLength() == 0)
        {
            Error(bank, "sound_bank.clips", "$.clips", "A sound_bank must list at least one audio clip.");
        }
        else
        {
            for (int i = 0; i < clips.GetArrayLength(); i++)
            {
                string path = $"$.clips[{i}]";
                if (_rules.References.TryGetValue((bank, path), out Definition? clip) && clip.Type != DefinitionTypes.Asset)
                {
                    Error(bank, "sound_bank.clips", path, $"{clip.QualifiedId} is a {clip.Type.Name}; sound_bank clips must reference concrete audio assets, not another sound_bank.");
                }
            }
        }

        if (json.TryGetProperty("volume", out JsonElement volume))
        {
            double min = volume[0].GetDouble();
            double max = volume[1].GetDouble();
            if (min <= 0 || max < min || max > 2)
            {
                Error(bank, "sound_bank.volume", "$.volume", $"volume [{min}, {max}] must satisfy 0 < min <= max <= 2.");
            }
        }

        if (json.TryGetProperty("pitch", out JsonElement pitch))
        {
            double min = pitch[0].GetDouble();
            double max = pitch[1].GetDouble();
            if (min < 0.25 || max < min || max > 4)
            {
                Error(bank, "sound_bank.pitch", "$.pitch", $"pitch [{min}, {max}] must satisfy 0.25 <= min <= max <= 4.");
            }
        }

        if (json.TryGetProperty("cooldown_ms", out JsonElement cooldown) && cooldown.GetInt32() < 0)
        {
            Error(bank, "sound_bank.cooldown", "$.cooldown_ms", "cooldown_ms must be 0 or greater.");
        }
    }

    private void CheckSoundCue(Definition cue)
    {
        ModuleKind kind = _manifests[cue.Module].Kind;
        if (kind == ModuleKind.Ruleset)
        {
            Error(cue, "sound_cue.module", "$", $"Sound cues bind audio art, so they live in campaign, extension or assets modules; '{cue.Module}' is a {ModuleKinds.Name(kind)}.");
        }

        JsonElement json = cue.Json;
        bool hasAction = json.TryGetProperty("action", out _);
        bool hasSpell = json.TryGetProperty("spell", out _);
        bool hasItem = json.TryGetProperty("item", out _);
        bool hasDamageType = json.TryGetProperty("damage_type", out JsonElement dmgTypeEl);
        bool hasCondition = json.TryGetProperty("condition", out _);
        bool hasDefaults = json.TryGetProperty("defaults", out JsonElement defaultsEl) && defaultsEl.GetBoolean();

        int subjects = (hasAction ? 1 : 0) + (hasSpell ? 1 : 0) + (hasItem ? 1 : 0) + (hasDamageType ? 1 : 0) + (hasCondition ? 1 : 0) + (hasDefaults ? 1 : 0);
        if (subjects != 1)
        {
            Error(cue, "sound_cue.subject", "$", "A sound_cue binds audio to exactly one subject: give one of \"action\", \"spell\", \"item\", \"damage_type\", \"condition\", or \"defaults\": true.");
            return;
        }

        bool anySound = DefinitionTypes.SoundCueSlots.Any(slot => json.TryGetProperty(slot, out _));
        if (!anySound)
        {
            Error(cue, "sound_cue.empty", "$", $"A sound_cue must declare at least one cue slot ({string.Join(", ", DefinitionTypes.SoundCueSlots)}).");
            return;
        }

        if (hasDefaults)
        {
            if (_rules.DefaultSoundCue is not null)
            {
                Error(cue, "sound_cue.duplicate", "$.defaults", $"Default sound cues are already defined by {_rules.DefaultSoundCue.QualifiedId}; a module set has at most one defaults sound_cue.");
                return;
            }

            _rules.DefaultSoundCue = cue;
            return;
        }

        if (hasDamageType)
        {
            string tag = dmgTypeEl.GetString()!.Trim().ToLowerInvariant();
            if (tag.Length == 0)
            {
                Error(cue, "sound_cue.damage_type", "$.damage_type", "damage_type must be a non-empty tag such as \"fire\" or \"slashing\".");
                return;
            }

            if (_rules.DamageTypeSoundCues.TryGetValue(tag, out Definition? existing))
            {
                Error(cue, "sound_cue.duplicate", "$.damage_type", $"Damage type '{tag}' already has a sound_cue ({existing.QualifiedId}).");
                return;
            }

            _rules.DamageTypeSoundCues[tag] = cue;
            return;
        }

        (string path, Dictionary<Definition, Definition> targetMap, string label) = hasAction
            ? ("$.action", _rules.ActionSoundCues, "action")
            : hasSpell
                ? ("$.spell", _rules.SpellSoundCues, "spell")
                : hasItem
                    ? ("$.item", _rules.ItemSoundCues, "item")
                    : ("$.condition", _rules.ConditionSoundCues, "condition");

        if (!_rules.References.TryGetValue((cue, path), out Definition? subject))
        {
            return;
        }

        if (targetMap.TryGetValue(subject, out Definition? earlier))
        {
            Error(cue, "sound_cue.duplicate", path, $"{subject.QualifiedId} already has a {label} sound_cue ({earlier.QualifiedId}).");
            return;
        }

        targetMap[subject] = cue;
    }

    private void CheckAreaAudio(Definition area)
    {
        if (area.Json.TryGetProperty("atmosphere", out JsonElement atmo)
            && atmo.TryGetProperty("ambient", out JsonElement ambient))
        {
            CheckAudioGainAndPitch(area, "area.audio", "$.atmosphere.ambient", ambient);
        }

        if (area.Json.TryGetProperty("flows", out JsonElement flows))
        {
            CheckFlowSounds(area, flows);
        }

        if (!area.Json.TryGetProperty("cells", out JsonElement cells))
        {
            return;
        }

        int cellIndex = 0;
        foreach (JsonElement cell in cells.EnumerateArray())
        {
            string cellPath = $"$.cells[{cellIndex++}]";
            if (cell.TryGetProperty("sounds", out JsonElement sounds))
            {
                int soundIndex = 0;
                foreach (JsonElement emitter in sounds.EnumerateArray())
                {
                    CheckSpatialEmitter(area, $"{cellPath}.sounds[{soundIndex++}]", emitter);
                }
            }

            if (cell.TryGetProperty("prop", out JsonElement prop)
                && prop.TryGetProperty("sound", out JsonElement propSound))
            {
                CheckSpatialEmitter(area, $"{cellPath}.prop.sound", propSound);
            }
        }
    }

    private void CheckFlowSounds(Definition area, JsonElement flows)
    {
        foreach (string kind in (string[])["smoke", "water", "fire"])
        {
            if (!flows.TryGetProperty(kind, out JsonElement block))
            {
                continue;
            }

            Check($"$.flows.{kind}.fall_sound", block, "fall_sound");
            Check($"$.flows.{kind}.sound", block, "sound");
            if (block.TryGetProperty("sources", out JsonElement sources))
            {
                for (int i = 0; i < sources.GetArrayLength(); i++)
                {
                    Check($"$.flows.{kind}.sources[{i}].sound", sources[i], "sound");
                }
            }
        }

        void Check(string path, JsonElement owner, string field)
        {
            if (owner.TryGetProperty(field, out JsonElement sound))
            {
                CheckSpatialEmitter(area, path, sound);
            }
        }
    }

    private void CheckSpatialEmitter(Definition area, string path, JsonElement emitter)
    {
        CheckAudioGainAndPitch(area, "area.audio", path, emitter);
        if (emitter.TryGetProperty("range", out JsonElement range) && range.GetDouble() <= 0)
        {
            Error(area, "area.audio", $"{path}.range", "Spatial emitter range must be greater than 0.");
        }
    }

    private void CheckAudioGainAndPitch(Definition def, string rule, string path, JsonElement obj)
    {
        if (obj.TryGetProperty("volume", out JsonElement volume))
        {
            double v = volume.GetDouble();
            if (v < 0 || v > 2)
            {
                Error(def, rule, $"{path}.volume", $"volume ({v}) must be between 0 and 2.");
            }
        }

        if (obj.TryGetProperty("pitch", out JsonElement pitch))
        {
            double p = pitch.GetDouble();
            if (p < 0.25 || p > 4)
            {
                Error(def, rule, $"{path}.pitch", $"pitch ({p}) must be between 0.25 and 4.");
            }
        }
    }
}
