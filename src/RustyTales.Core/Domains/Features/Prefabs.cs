using RustyTales.Core.Rules;
using RustyTales.Core.Campaigns;
using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Expressions;

namespace RustyTales.Core.Domains;

/// <summary>Resolved dynamic light attached to a prefab's active state.</summary>
public sealed record ResolvedPrefabLight(
    string ColorHex,
    float Intensity,
    float Range,
    float OffsetX,
    float OffsetY,
    float OffsetZ,
    float FlickerSpeed,
    float FlickerAmount,
    bool Shadows = false);

/// <summary>Resolved spatial ambient sound loop attached to a prefab's active state.</summary>
public sealed record ResolvedPrefabSound(
    Definition Sound,
    float Volume,
    float Pitch,
    float Range,
    string Rolloff,
    string Acoustics,
    float OffsetX,
    float OffsetY,
    float OffsetZ);

/// <summary>Live, state-evaluated snapshot of one cell's placed <c>prefab</c>.</summary>
public sealed record ResolvedCellPrefab(
    Definition Prefab,
    int CellIndex,
    int X,
    int Y,
    string StateId,
    bool Visible,
    string Anchor,
    string? Facing,
    float OffsetX,
    float OffsetY,
    float OffsetZ,
    float Scale,
    Definition? Sprite,
    string? MeshFile,
    string Animation,
    string? TintHex,
    IReadOnlyList<Definition> Fx,
    ResolvedPrefabLight? Light,
    ResolvedPrefabSound? Sound,
    Definition? DefaultEvent,
    bool DefaultInteract,
    string? Label,
    Definition? CubeObject = null,
    Definition? CubeSurfaces = null,
    IReadOnlyDictionary<string, string>? CubeMaterials = null);

/// <summary>Cell prefabs: which prefab, state, lights and sounds an area's cell shows.</summary>
public sealed class Prefabs(CampaignRunner runner)
{
    private CampaignState State => runner.State;

    private RuleSet Rules => runner.Rules;

    /// <summary>
    /// Evaluates the active state, visual, FX, light, spatial audio, and interaction hint
    /// of a cell's <c>prefab</c> placement against live campaign and area variables.
    /// Returns null when the cell has no <c>prefab</c>.
    /// </summary>
    public ResolvedCellPrefab? ResolveCellPrefab(Definition area, int cellIndex)
    {
        if (!area.Json.TryGetProperty("cells", out JsonElement cells) || cellIndex < 0 || cellIndex >= cells.GetArrayLength())
        {
            return null;
        }

        JsonElement cell = cells[cellIndex];
        if (!cell.TryGetProperty("prefab", out JsonElement placement))
        {
            return null;
        }

        string cellPath = $"$.cells[{cellIndex}].prefab";
        if (!Rules.References.TryGetValue((area, $"{cellPath}.prefab"), out Definition? prefab))
        {
            return null;
        }

        JsonElement at = cell.GetProperty("at");
        int x = at[0].GetInt32();
        int y = at[1].GetInt32();

        bool visible = true;
        if (placement.TryGetProperty("hidden", out _) && runner.IsTrue(area, $"{cellPath}.hidden"))
        {
            visible = false;
        }

        if (visible && placement.TryGetProperty("when", out _) && !runner.IsTrue(area, $"{cellPath}.when"))
        {
            visible = false;
        }

        JsonElement pJson = prefab.Json;
        string anchor = pJson.TryGetProperty("anchor", out JsonElement ancEl) ? ancEl.GetString()! : "floor";
        string? facing = placement.TryGetProperty("facing", out JsonElement fEl) ? fEl.GetString() : null;
        (float ox, float oy, float oz) = ReadVec3(pJson, "offset");
        (float ix, float iy, float iz) = ReadVec3(placement, "offset");
        float baseScale = pJson.TryGetProperty("scale", out JsonElement bsEl) ? (float)bsEl.GetDouble() : 1f;
        float instScale = placement.TryGetProperty("scale", out JsonElement isEl) ? (float)isEl.GetDouble() : 1f;

        // Resolve active state index on prefab.states (if any).
        int chosenStateIndex = ResolvePrefabStateIndex(prefab, placement);
        return ResolvePrefabDetails(prefab, cellIndex, x, y, visible, anchor, facing, ox + ix, oy + iy, oz + iz, baseScale * instScale, chosenStateIndex);
    }

    /// <summary>Evaluates a streamed sector cell prefab (<c>s_&lt;sx&gt;_&lt;sy&gt;.cells.json</c>) into a live <see cref="ResolvedCellPrefab"/>.</summary>
    public ResolvedCellPrefab? ResolveSectorPrefab(Definition area, SectorCellPrefab cell, int syntheticKey)
    {
        Definition? prefab = Rules.Find(DefinitionTypes.Prefab, cell.PrefabId, out _);
        if (prefab is null)
        {
            return null;
        }

        JsonElement pJson = prefab.Json;
        string anchor = cell.Anchor ?? (pJson.TryGetProperty("anchor", out JsonElement ancEl) ? ancEl.GetString()! : "floor");
        (float ox, float oy, float oz) = ReadVec3(pJson, "offset");
        float baseScale = pJson.TryGetProperty("scale", out JsonElement bsEl) ? (float)bsEl.GetDouble() : 1f;

        int chosenStateIndex = ResolveSectorStateIndex(prefab, cell.StateId);

        return ResolvePrefabDetails(
            prefab,
            syntheticKey,
            cell.X,
            cell.Y,
            visible: true,
            anchor,
            cell.Facing,
            ox + cell.OffsetX,
            oy + cell.OffsetY,
            oz + cell.OffsetZ,
            baseScale * cell.Scale,
            chosenStateIndex);
    }

    private int ResolveSectorStateIndex(Definition prefab, string? fixedStateId)
    {
        if (!prefab.Json.TryGetProperty("states", out JsonElement statesEl) || statesEl.GetArrayLength() == 0)
        {
            return -1;
        }

        int count = statesEl.GetArrayLength();
        if (!string.IsNullOrWhiteSpace(fixedStateId))
        {
            for (int i = 0; i < count; i++)
            {
                if (string.Equals(statesEl[i].GetProperty("id").GetString(), fixedStateId, StringComparison.Ordinal))
                {
                    return i;
                }
            }
        }

        for (int i = 0; i < count; i++)
        {
            if (statesEl[i].TryGetProperty("when", out _) && runner.IsTrue(prefab, $"$.states[{i}].when"))
            {
                return i;
            }
        }

        string? defaultStateId = prefab.Json.TryGetProperty("default_state", out JsonElement dsEl) ? dsEl.GetString() : null;
        if (defaultStateId is not null)
        {
            for (int i = 0; i < count; i++)
            {
                if (statesEl[i].GetProperty("id").GetString() == defaultStateId)
                {
                    return i;
                }
            }
        }

        for (int i = 0; i < count; i++)
        {
            if (!statesEl[i].TryGetProperty("when", out _))
            {
                return i;
            }
        }

        return -1;
    }

    private ResolvedCellPrefab ResolvePrefabDetails(
        Definition prefab,
        int cellIndex,
        int x,
        int y,
        bool visible,
        string anchor,
        string? facing,
        float totalOx,
        float totalOy,
        float totalOz,
        float totalScale,
        int chosenStateIndex)
    {
        JsonElement pJson = prefab.Json;
        string stateId = "default";
        JsonElement? activeState = null;
        string? statePath = null;
        if (chosenStateIndex >= 0 && pJson.TryGetProperty("states", out JsonElement statesEl))
        {
            activeState = statesEl[chosenStateIndex];
            stateId = activeState.Value.GetProperty("id").GetString()!;
            statePath = $"$.states[{chosenStateIndex}]";
            if (activeState.Value.TryGetProperty("hidden", out JsonElement hEl) && hEl.GetBoolean())
            {
                visible = false;
            }
        }

        // Visual: state overrides base (mutually exclusive sprite vs mesh vs cube_object).
        Definition? sprite = null;
        string? meshFile = null;
        Definition? cubeObject = null;
        Definition? cubeSurfaces = null;
        IReadOnlyDictionary<string, string>? cubeMaterials = null;
        if (activeState is JsonElement st && (st.TryGetProperty("sprite", out _) || st.TryGetProperty("mesh", out _) || st.TryGetProperty("cube_object", out _)))
        {
            if (st.TryGetProperty("sprite", out _))
            {
                sprite = Rules.TryReference(prefab, $"{statePath}.sprite");
            }
            else if (st.TryGetProperty("mesh", out JsonElement mEl))
            {
                meshFile = mEl.GetString();
            }
            else if (st.TryGetProperty("cube_object", out _))
            {
                cubeObject = Rules.TryReference(prefab, $"{statePath}.cube_object");
            }
        }
        else
        {
            if (pJson.TryGetProperty("sprite", out _))
            {
                sprite = Rules.TryReference(prefab, "$.sprite");
            }
            else if (pJson.TryGetProperty("mesh", out JsonElement mEl))
            {
                meshFile = mEl.GetString();
            }
            else if (pJson.TryGetProperty("cube_object", out _))
            {
                cubeObject = Rules.TryReference(prefab, "$.cube_object");
            }
        }

        if (cubeObject is not null)
        {
            cubeSurfaces = (activeState is JsonElement stSurf && stSurf.TryGetProperty("surfaces", out _)
                ? Rules.TryReference(prefab, $"{statePath}.surfaces")
                : null)
                ?? Rules.TryReference(prefab, "$.surfaces");

            Dictionary<string, string>? mergedMats = null;
            if (pJson.TryGetProperty("cube_materials", out JsonElement baseMatsEl) && baseMatsEl.ValueKind == JsonValueKind.Object)
            {
                mergedMats = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (JsonProperty entry in baseMatsEl.EnumerateObject())
                {
                    mergedMats[entry.Name] = entry.Value.GetString()!;
                }
            }

            if (activeState is JsonElement stMatsOwner && stMatsOwner.TryGetProperty("cube_materials", out JsonElement stMatsEl) && stMatsEl.ValueKind == JsonValueKind.Object)
            {
                mergedMats ??= new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (JsonProperty entry in stMatsEl.EnumerateObject())
                {
                    mergedMats[entry.Name] = entry.Value.GetString()!;
                }
            }

            cubeMaterials = mergedMats;
        }

        string animation = activeState is JsonElement stAnim && stAnim.TryGetProperty("animation", out JsonElement aEl)
            ? aEl.GetString()!
            : pJson.TryGetProperty("animation", out JsonElement baEl) ? baEl.GetString()! : "idle";

        string? tintHex = activeState is JsonElement stTint && stTint.TryGetProperty("tint", out JsonElement tEl)
            ? tEl.GetString()
            : null;

        // FX list: state replaces base when present (allowing [] to turn off FX in a state).
        List<Definition> fxList = [];
        if (activeState is JsonElement stFx && stFx.TryGetProperty("fx", out JsonElement stFxEl))
        {
            for (int i = 0; i < stFxEl.GetArrayLength(); i++)
            {
                if (Rules.TryReference(prefab, $"{statePath}.fx[{i}]") is Definition fxDef)
                {
                    fxList.Add(fxDef);
                }
            }
        }
        else if (pJson.TryGetProperty("fx", out JsonElement baseFxEl))
        {
            for (int i = 0; i < baseFxEl.GetArrayLength(); i++)
            {
                if (Rules.TryReference(prefab, $"$.fx[{i}]") is Definition fxDef)
                {
                    fxList.Add(fxDef);
                }
            }
        }

        // Light: state replaces base when present.
        ResolvedPrefabLight? light = null;
        if (activeState is JsonElement stLight && stLight.TryGetProperty("light", out JsonElement stLightEl))
        {
            light = ReadPrefabLight(stLightEl);
        }
        else if (pJson.TryGetProperty("light", out JsonElement baseLightEl))
        {
            light = ReadPrefabLight(baseLightEl);
        }

        // Spatial ambient sound: state replaces base when present.
        ResolvedPrefabSound? sound = null;
        if (activeState is JsonElement stSound && stSound.TryGetProperty("sound", out JsonElement stSoundEl)
            && Rules.TryReference(prefab, $"{statePath}.sound.sound") is Definition stSoundDef)
        {
            sound = ReadPrefabSound(stSoundEl, stSoundDef);
        }
        else if (pJson.TryGetProperty("sound", out JsonElement baseSoundEl)
            && Rules.TryReference(prefab, "$.sound.sound") is Definition baseSoundDef)
        {
            sound = ReadPrefabSound(baseSoundEl, baseSoundDef);
        }

        Definition? defaultEvent = Rules.TryReference(prefab, "$.event");
        bool defaultInteract = pJson.TryGetProperty("interact", out JsonElement intEl) && intEl.GetBoolean();
        string? label = activeState is JsonElement stLbl && stLbl.TryGetProperty("label", out JsonElement lEl)
            ? lEl.GetString()
            : pJson.TryGetProperty("label", out JsonElement blEl) ? blEl.GetString() : null;

        return new ResolvedCellPrefab(
            prefab,
            cellIndex,
            x,
            y,
            stateId,
            visible,
            anchor,
            facing,
            totalOx,
            totalOy,
            totalOz,
            totalScale,
            sprite,
            meshFile,
            animation,
            tintHex,
            fxList,
            light,
            sound,
            defaultEvent,
            defaultInteract,
            label,
            cubeObject,
            cubeSurfaces,
            cubeMaterials);
    }

    private int ResolvePrefabStateIndex(Definition prefab, JsonElement placement)
    {
        if (!prefab.Json.TryGetProperty("states", out JsonElement statesEl) || statesEl.GetArrayLength() == 0)
        {
            return -1;
        }

        int count = statesEl.GetArrayLength();
        string? defaultStateId = prefab.Json.TryGetProperty("default_state", out JsonElement dsEl) ? dsEl.GetString() : null;

        // 1. Explicit fixed state override on the cell placement.
        if (placement.TryGetProperty("state", out JsonElement fixedStateEl))
        {
            string fixedId = fixedStateEl.GetString()!;
            for (int i = 0; i < count; i++)
            {
                if (statesEl[i].GetProperty("id").GetString() == fixedId)
                {
                    return i;
                }
            }
        }

        // 2. Per-instance variable binding (`cell.prefab.var`).
        if (placement.TryGetProperty("var", out JsonElement varEl))
        {
            string varId = varEl.GetString()!;
            Value val = ReadBoundVariable(varId);
            if (val.Type == ExprType.Text)
            {
                for (int i = 0; i < count; i++)
                {
                    if (string.Equals(statesEl[i].GetProperty("id").GetString(), val.Text, StringComparison.OrdinalIgnoreCase))
                    {
                        return i;
                    }
                }
            }
            else
            {
                bool truthy = val.Type == ExprType.Boolean ? val.Boolean : val.Number != 0;
                if (truthy)
                {
                    for (int i = 0; i < count; i++)
                    {
                        if (statesEl[i].GetProperty("id").GetString() != defaultStateId)
                        {
                            return i;
                        }
                    }
                }
                else if (defaultStateId is not null)
                {
                    for (int i = 0; i < count; i++)
                    {
                        if (statesEl[i].GetProperty("id").GetString() == defaultStateId)
                        {
                            return i;
                        }
                    }
                }
            }
        }

        // 3. Guarded state expressions evaluated in declaration order (first match wins).
        for (int i = 0; i < count; i++)
        {
            if (statesEl[i].TryGetProperty("when", out _) && runner.IsTrue(prefab, $"$.states[{i}].when"))
            {
                return i;
            }
        }

        // 4. Explicit default_state fallback.
        if (defaultStateId is not null)
        {
            for (int i = 0; i < count; i++)
            {
                if (statesEl[i].GetProperty("id").GetString() == defaultStateId)
                {
                    return i;
                }
            }
        }

        // 5. First unguarded state.
        for (int i = 0; i < count; i++)
        {
            if (!statesEl[i].TryGetProperty("when", out _))
            {
                return i;
            }
        }

        return -1;
    }

    private Value ReadBoundVariable(string varId)
    {
        if (State.AreaVariables.TryGetValue(State.Area.QualifiedId, out Dictionary<string, Value>? areaVars)
            && areaVars.TryGetValue(varId, out Value av))
        {
            return av;
        }

        if (State.Variables.TryGetValue(varId, out Value cv))
        {
            return cv;
        }

        if (Rules.AreaVariables.TryGetValue(varId, out Definition? areaDef))
        {
            return VariableInitialValue(areaDef);
        }

        if (Rules.Variables.TryGetValue(varId, out Definition? campDef))
        {
            return VariableInitialValue(campDef);
        }

        return new Value(ExprType.Boolean, 0, false, string.Empty);
    }

    private static Value VariableInitialValue(Definition variable)
    {
        if (!variable.Json.TryGetProperty("initial", out JsonElement initial))
        {
            return new Value(ExprType.Boolean, 0, false, string.Empty);
        }

        return initial.ValueKind switch
        {
            JsonValueKind.True => new Value(ExprType.Boolean, 0, true, string.Empty),
            JsonValueKind.False => new Value(ExprType.Boolean, 0, false, string.Empty),
            JsonValueKind.Number => new Value(ExprType.Number, initial.GetDecimal(), false, string.Empty),
            JsonValueKind.String => new Value(ExprType.Text, 0, false, initial.GetString()!),
            _ => new Value(ExprType.Boolean, 0, false, string.Empty),
        };
    }

    private static (float X, float Y, float Z) ReadVec3(JsonElement obj, string name)
    {
        if (obj.TryGetProperty(name, out JsonElement el) && el.GetArrayLength() >= 3)
        {
            return ((float)el[0].GetDouble(), (float)el[1].GetDouble(), (float)el[2].GetDouble());
        }

        return (0f, 0f, 0f);
    }

    private static ResolvedPrefabLight ReadPrefabLight(JsonElement el)
    {
        string color = el.GetProperty("color").GetString()!;
        float intensity = el.TryGetProperty("intensity", out JsonElement iEl) ? (float)iEl.GetDouble() : 1.5f;
        float range = el.TryGetProperty("range", out JsonElement rEl) ? (float)rEl.GetDouble() : 4.0f;
        (float ox, float oy, float oz) = el.TryGetProperty("offset", out _) ? ReadVec3(el, "offset") : (0f, 0.7f, 0f);
        float flickerSpeed = el.TryGetProperty("flicker_speed", out JsonElement fsEl) ? (float)fsEl.GetDouble() : 0f;
        float flickerAmount = el.TryGetProperty("flicker_amount", out JsonElement faEl) ? (float)faEl.GetDouble() : 0f;
        bool shadows = el.TryGetProperty("shadows", out JsonElement shEl) && shEl.GetBoolean();
        return new ResolvedPrefabLight(color, intensity, range, ox, oy, oz, flickerSpeed, flickerAmount, shadows);
    }

    private static ResolvedPrefabSound ReadPrefabSound(JsonElement el, Definition soundDef)
    {
        float volume = el.TryGetProperty("volume", out JsonElement vEl) ? (float)vEl.GetDouble() : 0.85f;
        float pitch = el.TryGetProperty("pitch", out JsonElement pEl) ? (float)pEl.GetDouble() : 1.0f;
        float range = el.TryGetProperty("range", out JsonElement rEl) ? (float)rEl.GetDouble() : 8.0f;
        string rolloff = el.TryGetProperty("rolloff", out JsonElement roEl) ? roEl.GetString()! : "linear";
        string acoustics = el.TryGetProperty("acoustics", out JsonElement acEl) ? acEl.GetString()! : "world";
        (float ox, float oy, float oz) = ReadVec3(el, "offset");
        return new ResolvedPrefabSound(soundDef, volume, pitch, range, rolloff, acoustics, ox, oy, oz);
    }
}
