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
        bool baseCubeObject = json.TryGetProperty("cube_object", out _);
        int baseVisualKinds = (baseSprite ? 1 : 0) + (baseMesh ? 1 : 0) + (baseCubeObject ? 1 : 0);
        if (baseVisualKinds > 1)
        {
            Error(prefab, "prefab.media", "$", "Specify at most one of \"sprite\", \"mesh\", or \"cube_object\" on a prefab's base visual.");
        }
        else if (baseMesh)
        {
            CheckPrefabMeshFile(prefab, "$.mesh", baseMeshEl.GetString()!);
        }

        Definition? baseCubeSurfaces = _rules.References.GetValueOrDefault((prefab, "$.surfaces"));
        Dictionary<string, string>? baseCubeMatMap = null;
        if (json.TryGetProperty("cube_materials", out JsonElement baseCubeMats) && baseCubeMats.ValueKind == JsonValueKind.Object)
        {
            CheckPrefabCubeMaterials(prefab, "$.cube_materials", baseCubeMats, baseCubeSurfaces);
            baseCubeMatMap = ReadStringMap(baseCubeMats);
        }

        if (baseCubeObject && _rules.References.TryGetValue((prefab, "$.cube_object"), out Definition? baseCubeAsset))
        {
            Domains.CubeObjectStructures.CheckModelSurfacesAgainstPalette(
                _rules,
                baseCubeAsset,
                baseCubeSurfaces,
                baseCubeMatMap,
                "cube_materials",
                msg => Error(prefab, "prefab.cube_object", "$.cube_object", msg));
        }

        if (json.TryGetProperty("materials", out JsonElement matsEl) && matsEl.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty entry in matsEl.EnumerateObject())
            {
                Domains.MeshKitDomain.CheckMaterialSpec(
                    entry.Value,
                    $"$.materials.{entry.Name}",
                    (path, message) => Error(prefab, "prefab.material", path, message));
            }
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
        bool anyVisual = baseSprite || baseMesh || baseCubeObject;
        bool anyCubeObject = baseCubeObject;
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
                bool stCubeObject = st.TryGetProperty("cube_object", out _);
                int stVisualKinds = (stSprite ? 1 : 0) + (stMesh ? 1 : 0) + (stCubeObject ? 1 : 0);
                if (stVisualKinds > 1)
                {
                    Error(prefab, "prefab.media", stPath, $"State '{id}' can set at most one of \"sprite\", \"mesh\", or \"cube_object\".");
                }
                else if (stMesh)
                {
                    CheckPrefabMeshFile(prefab, $"{stPath}.mesh", stMeshEl.GetString()!);
                }

                bool stateUsesCubeObject = stCubeObject || (!stSprite && !stMesh && baseCubeObject);
                bool stHasSurfaces = st.TryGetProperty("surfaces", out _);
                bool stHasCubeMats = st.TryGetProperty("cube_materials", out JsonElement stCubeMats);
                if (!stateUsesCubeObject)
                {
                    if (stHasSurfaces)
                    {
                        Error(prefab, "prefab.cube_object", $"{stPath}.surfaces", $"\"surfaces\" on state '{id}' is only valid when the state draws a \"cube_object\".");
                    }

                    if (stHasCubeMats)
                    {
                        Error(prefab, "prefab.cube_object", $"{stPath}.cube_materials", $"\"cube_materials\" on state '{id}' is only valid when the state draws a \"cube_object\".");
                    }
                }
                else
                {
                    Definition? effectiveSurfaces = _rules.References.GetValueOrDefault((prefab, $"{stPath}.surfaces")) ?? baseCubeSurfaces;
                    Dictionary<string, string>? stCubeMatMap = baseCubeMatMap is not null
                        ? new Dictionary<string, string>(baseCubeMatMap, StringComparer.Ordinal)
                        : null;
                    if (stHasCubeMats && stCubeMats.ValueKind == JsonValueKind.Object)
                    {
                        CheckPrefabCubeMaterials(prefab, $"{stPath}.cube_materials", stCubeMats, effectiveSurfaces);
                        stCubeMatMap ??= new Dictionary<string, string>(StringComparer.Ordinal);
                        foreach (JsonProperty entry in stCubeMats.EnumerateObject())
                        {
                            if (entry.Value.ValueKind == JsonValueKind.String)
                            {
                                stCubeMatMap[entry.Name] = entry.Value.GetString()!;
                            }
                        }
                    }

                    Definition? effectiveCubeAsset = stCubeObject
                        ? _rules.References.GetValueOrDefault((prefab, $"{stPath}.cube_object"))
                        : _rules.References.GetValueOrDefault((prefab, "$.cube_object"));
                    if (effectiveCubeAsset is not null && effectiveSurfaces is not null)
                    {
                        string assetPath = stCubeObject ? $"{stPath}.cube_object" : stPath;
                        Domains.CubeObjectStructures.CheckModelSurfacesAgainstPalette(
                            _rules,
                            effectiveCubeAsset,
                            effectiveSurfaces,
                            stCubeMatMap,
                            "cube_materials",
                            msg => Error(prefab, "prefab.cube_object", assetPath, msg));
                    }
                }

                anyVisual |= stSprite || stMesh || stCubeObject;
                anyCubeObject |= stCubeObject;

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

        if (!anyCubeObject)
        {
            if (json.TryGetProperty("surfaces", out _))
            {
                Error(prefab, "prefab.cube_object", "$.surfaces", "\"surfaces\" is only used with \"cube_object\" on a prefab.");
            }

            if (json.TryGetProperty("cube_materials", out _))
            {
                Error(prefab, "prefab.cube_object", "$.cube_materials", "\"cube_materials\" is only used with \"cube_object\" on a prefab.");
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
            Error(prefab, "prefab.empty", "$", $"Prefab '{prefab.QualifiedId}' must define at least one visual (sprite/mesh/cube_object), fx, light, or state.");
        }
    }

    private void CheckPrefabCubeMaterials(Definition prefab, string path, JsonElement matsEl, Definition? surfaceSet)
    {
        if (surfaceSet is null || !surfaceSet.Json.TryGetProperty("surfaces", out JsonElement surfMap))
        {
            return;
        }

        foreach (JsonProperty entry in matsEl.EnumerateObject())
        {
            string target = entry.Value.GetString()!;
            if (!surfMap.TryGetProperty(target, out _))
            {
                Error(prefab, "prefab.cube_object", $"{path}.{entry.Name}", $"'{target}' is not a surface of {surfaceSet.QualifiedId}.");
            }
        }
    }

    private static Dictionary<string, string>? ReadStringMap(JsonElement obj)
    {
        Dictionary<string, string> map = new(StringComparer.Ordinal);
        foreach (JsonProperty entry in obj.EnumerateObject())
        {
            if (entry.Value.ValueKind == JsonValueKind.String)
            {
                map[entry.Name] = entry.Value.GetString()!;
            }
        }

        return map.Count > 0 ? map : null;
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
