using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Modules;

namespace RustyTales.Core.Rules;

public sealed partial class RuleSetBuilder
{
    private void CheckPrefab(Definition prefab)
    {
        if (_manifests[prefab.Module].Kind == ModuleKind.Ruleset)
        {
            Error(prefab, "prefab.module", "$", $"Ruleset module '{prefab.Module}' cannot declare prefab definitions; put prefabs in an assets, extension or campaign module.");
            return;
        }

        JsonElement json = prefab.Json;
        if (json.TryGetProperty("scale", out JsonElement scaleEl) && scaleEl.GetDouble() <= 0)
        {
            Error(prefab, "prefab.scale", "$.scale", "Prefab scale must be > 0.");
        }

        bool baseSprite = json.TryGetProperty("sprite", out _);
        bool baseMesh = json.TryGetProperty("mesh", out JsonElement baseMeshEl);
        if (baseSprite && baseMesh)
        {
            Error(prefab, "prefab.media", "$", "Specify at most one of \"sprite\" or \"mesh\" on a prefab's base visual.");
        }
        else if (baseMesh)
        {
            CheckPrefabMeshFile(prefab, "$.mesh", baseMeshEl.GetString()!);
        }

        if (json.TryGetProperty("light", out JsonElement baseLight))
        {
            CheckPrefabLight(prefab, "$.light", baseLight);
        }

        if (json.TryGetProperty("sound", out JsonElement baseSound))
        {
            CheckAudioGainAndPitch(prefab, "prefab.sound", "$.sound", baseSound);
            if (baseSound.TryGetProperty("range", out JsonElement bRange) && bRange.GetDouble() <= 0)
            {
                Error(prefab, "prefab.sound", "$.sound.range", "Spatial emitter range must be greater than 0.");
            }
        }

        HashSet<string> stateIds = new(StringComparer.Ordinal);
        bool anyVisual = baseSprite || baseMesh;
        if (json.TryGetProperty("states", out JsonElement statesEl))
        {
            int idx = 0;
            foreach (JsonElement st in statesEl.EnumerateArray())
            {
                string stPath = $"$.states[{idx++}]";
                string id = st.GetProperty("id").GetString()!;
                if (!DefinitionIds.IsValid(id))
                {
                    Error(prefab, "prefab.state-id", $"{stPath}.id", $"State ID '{id}' must use lowercase letters, digits and underscores.");
                }
                else if (!stateIds.Add(id))
                {
                    Error(prefab, "prefab.state-duplicate", $"{stPath}.id", $"Duplicate state ID '{id}' on prefab '{prefab.QualifiedId}'.");
                }

                bool stSprite = st.TryGetProperty("sprite", out _);
                bool stMesh = st.TryGetProperty("mesh", out JsonElement stMeshEl);
                if (stSprite && stMesh)
                {
                    Error(prefab, "prefab.media", stPath, $"State '{id}' cannot set both \"sprite\" and \"mesh\".");
                }
                else if (stMesh)
                {
                    CheckPrefabMeshFile(prefab, $"{stPath}.mesh", stMeshEl.GetString()!);
                }

                anyVisual |= stSprite || stMesh;

                if (st.TryGetProperty("tint", out JsonElement tintEl))
                {
                    CheckFxHexColor(prefab, "prefab.color", $"{stPath}.tint", tintEl.GetString()!);
                }

                if (st.TryGetProperty("light", out JsonElement stLight))
                {
                    CheckPrefabLight(prefab, $"{stPath}.light", stLight);
                }

                if (st.TryGetProperty("sound", out JsonElement stSound))
                {
                    CheckAudioGainAndPitch(prefab, "prefab.sound", $"{stPath}.sound", stSound);
                    if (stSound.TryGetProperty("range", out JsonElement sRange) && sRange.GetDouble() <= 0)
                    {
                        Error(prefab, "prefab.sound", $"{stPath}.sound.range", "Spatial emitter range must be greater than 0.");
                    }
                }
            }
        }

        if (json.TryGetProperty("default_state", out JsonElement defStateEl))
        {
            string defState = defStateEl.GetString()!;
            if (stateIds.Count == 0 || !stateIds.Contains(defState))
            {
                Error(prefab, "prefab.default-state", "$.default_state", $"default_state '{defState}' does not match any declared state on prefab '{prefab.QualifiedId}'.");
            }
        }

        bool hasAnyFxOrLight = json.TryGetProperty("fx", out _) || json.TryGetProperty("light", out _)
            || (json.TryGetProperty("states", out JsonElement s2) && s2.EnumerateArray().Any(st => st.TryGetProperty("fx", out _) || st.TryGetProperty("light", out _) || st.TryGetProperty("sound", out _)));
        if (!anyVisual && !hasAnyFxOrLight)
        {
            Error(prefab, "prefab.empty", "$", $"Prefab '{prefab.QualifiedId}' must define at least one visual (sprite/mesh), fx, light, or state.");
        }
    }

    private void CheckAreaPrefabs(Definition area)
    {
        if (!area.Json.TryGetProperty("cells", out JsonElement cells))
        {
            return;
        }

        int idx = 0;
        foreach (JsonElement cell in cells.EnumerateArray())
        {
            string path = $"$.cells[{idx++}].prefab";
            if (!cell.TryGetProperty("prefab", out JsonElement cellPrefab))
            {
                continue;
            }

            if (cellPrefab.TryGetProperty("scale", out JsonElement scEl) && scEl.GetDouble() <= 0)
            {
                Error(area, "area.prefab-scale", $"{path}.scale", "Cell prefab scale must be > 0.");
            }

            if (_rules.References.TryGetValue((area, $"{path}.prefab"), out Definition? prefabDef)
                && cellPrefab.TryGetProperty("state", out JsonElement stEl))
            {
                string want = stEl.GetString()!;
                bool found = prefabDef.Json.TryGetProperty("states", out JsonElement states)
                    && states.EnumerateArray().Any(s => s.GetProperty("id").GetString() == want);
                if (!found)
                {
                    Error(area, "area.prefab-state", $"{path}.state", $"State '{want}' is not declared on prefab '{prefabDef.QualifiedId}'.");
                }
            }

            if (cellPrefab.TryGetProperty("var", out JsonElement varEl))
            {
                string varId = varEl.GetString()!;
                bool declared = _rules.Variables.ContainsKey(varId) || _rules.AreaVariables.ContainsKey(varId);
                if (!declared)
                {
                    Error(area, "area.prefab-var", $"{path}.var", $"Variable '{varId}' referenced by cell prefab is not declared as a campaign or area variable.");
                }
            }
        }
    }

    private void CheckPrefabLight(Definition prefab, string path, JsonElement light)
    {
        CheckFxHexColor(prefab, "prefab.color", $"{path}.color", light.GetProperty("color").GetString()!);
        if (light.TryGetProperty("intensity", out JsonElement iEl) && iEl.GetDouble() < 0)
        {
            Error(prefab, "prefab.light", $"{path}.intensity", "light.intensity must be >= 0.");
        }

        if (light.TryGetProperty("range", out JsonElement rEl) && rEl.GetDouble() <= 0)
        {
            Error(prefab, "prefab.light", $"{path}.range", "light.range must be > 0.");
        }

        if (light.TryGetProperty("flicker_speed", out JsonElement fsEl) && fsEl.GetDouble() < 0)
        {
            Error(prefab, "prefab.light", $"{path}.flicker_speed", "light.flicker_speed must be >= 0.");
        }

        if (light.TryGetProperty("flicker_amount", out JsonElement faEl))
        {
            double amt = faEl.GetDouble();
            if (amt < 0 || amt > 1)
            {
                Error(prefab, "prefab.light", $"{path}.flicker_amount", "light.flicker_amount must be between 0 and 1.");
            }
        }
    }

    private void CheckPrefabMeshFile(Definition prefab, string path, string file)
    {
        if (!_readFiles)
        {
            return;
        }

        ModuleSource source = _manifests[prefab.Module].Source;
        if (file.Split('/').Any(part => part is "" or "." or "..") || file.Contains('\\', StringComparison.Ordinal) || file.Contains(':', StringComparison.Ordinal))
        {
            Error(prefab, "prefab.mesh", path, $"'{file}' must be a relative path inside the module, with forward slashes.");
        }
        else if (InSource(file))
        {
            Error(prefab, "prefab.mesh", path, SourceProblem(file));
        }
        else if (source.Excludes(file))
        {
            Error(prefab, "prefab.mesh", path, ExcludedProblem(file));
        }
        else if (!file.EndsWith(".glb", StringComparison.OrdinalIgnoreCase))
        {
            Error(prefab, "prefab.mesh", path, $"Prefab mesh '{file}' must be a binary glTF (.glb) file.");
        }
        else if (!source.Contains(file))
        {
            Error(prefab, "prefab.mesh", path, $"There is no mesh file '{file}' in module '{prefab.Module}' ({source.PathOf(file)}).");
        }
        else
        {
            byte[] bytes = source.Read(file);
            if (bytes.Length < 12 || bytes[0] != (byte)'g' || bytes[1] != (byte)'l' || bytes[2] != (byte)'T' || bytes[3] != (byte)'F')
            {
                Error(prefab, "prefab.mesh", path, $"Prefab mesh '{file}' is not a valid binary glTF (.glb) container.");
            }
        }
    }
}
