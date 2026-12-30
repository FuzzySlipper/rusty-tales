using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>
/// The world features' checks on a loaded module set: an area's lighting and
/// sky, its floor triggers and pits, its cell prefabs and its tilemap doors,
/// and an encounter's triggers. They run with the other domains' checks, once
/// everything they reference has loaded.
/// </summary>
internal sealed class FeatureChecks(RuleSet rules, Action<ModuleDiagnostic> report)
{
    /// <summary>Checks every area and encounter in <paramref name="definitions"/>.</summary>
    public static void Check(IDefinitionLookup definitions, Action<ModuleDiagnostic> report)
    {
        RuleSet rules = CampaignContext.RulesOf(definitions);
        FeatureChecks checks = new(rules, report);
        foreach (Definition area in rules.OfType(DefinitionTypes.Area))
        {
            checks.CheckAreaLighting(area);
            checks.CheckAreaSky(area);
            checks.CheckAreaTriggers(area);
            checks.CheckAreaPits(area);
            checks.CheckAreaPrefabs(area);
            CubeObjectStructures.CheckArea(rules, area, report);
            checks.CheckTilemapDoors(area);
        }

        foreach (Definition encounter in rules.OfType(DefinitionTypes.Encounter))
        {
            checks.CheckEncounterTriggers(encounter);
        }
    }

    private void CheckAreaLighting(Definition area)
    {
        if (!area.Json.TryGetProperty("lighting", out JsonElement lighting))
        {
            return;
        }

        if (lighting.TryGetProperty("tint", out JsonElement tints))
        {
            int index = 0;
            foreach (JsonElement tint in tints.EnumerateArray())
            {
                string color = tint.GetProperty("color").GetString()!;
                if (!IsColor(color))
                {
                    Error(area, "area.lighting", $"$.lighting.tint[{index}].color", $"'{color}' is not a colour; write #rgb, #rrggbb or #rrggbbaa.");
                }

                index++;
            }
        }

        if (lighting.TryGetProperty("sun", out JsonElement sun))
        {
            CheckLightColor(area, sun, "$.lighting.sun");
            bool timed = sun.TryGetProperty("time", out _);
            bool fixedDirection = sun.TryGetProperty("direction", out JsonElement direction);
            if (timed == fixedDirection)
            {
                Error(area, "area.lighting", "$.lighting.sun", "A sun needs either \"time\" (the hour of the day, which places it) or \"direction\" (a fixed [x, y, z]), not both or neither.");
            }
            else if (fixedDirection && direction.EnumerateArray().All(component => component.GetDouble() == 0))
            {
                Error(area, "area.lighting", "$.lighting.sun.direction", "A sun's direction can't be [0, 0, 0]; give the way its light travels, for example [0.4, -1, 0.3].");
            }
        }

        if (lighting.TryGetProperty("carried", out JsonElement carried))
        {
            CheckLightColor(area, carried, "$.lighting.carried");
            if (carried.TryGetProperty("range", out JsonElement range) && range.GetDouble() <= 0)
            {
                Error(area, "area.lighting", "$.lighting.carried.range", "A carried light's range is in cells and must be above 0.");
            }

            foreach (string name in new[] { "intensity", "decay" })
            {
                if (carried.TryGetProperty(name, out JsonElement value) && value.GetDouble() < 0)
                {
                    Error(area, "area.lighting", $"$.lighting.carried.{name}", $"A carried light's {name} can't be negative.");
                }
            }
        }

        if (lighting.TryGetProperty("bounced", out JsonElement bounced))
        {
            AreaBouncedLight.Check(rules, area, bounced, (path, message) => Error(area, "area.lighting", $"$.lighting.bounced{path}", message));
        }

        if (lighting.OptionalDouble("exposure") is <= 0)
        {
            Error(area, "area.lighting", "$.lighting.exposure", "Exposure multiplies the picture's brightness and must be above 0; 1 leaves it as it is.");
        }
    }

    private void CheckLightColor(Definition area, JsonElement light, string path)
    {
        if (light.TryGetProperty("color", out JsonElement colorEl) && colorEl.GetString() is string color && (!IsColor(color) || color.Length == 9))
        {
            Error(area, "area.lighting", $"{path}.color", $"'{color}' is not a light colour; write #rgb or #rrggbb.");
        }
    }

    private void CheckAreaSky(Definition area)
    {
        if (!area.Json.TryGetProperty("sky", out JsonElement sky))
        {
            return;
        }

        if (sky.TryGetProperty("color", out JsonElement colorEl))
        {
            string color = colorEl.GetString()!;
            if (!IsColor(color))
            {
                Error(area, "area.sky", "$.sky.color", $"'{color}' is not a colour; write #rgb, #rrggbb or #rrggbbaa.");
            }
        }
        else if (!sky.TryGetProperty("panorama", out _))
        {
            Error(area, "area.sky", "$.sky", "A sky needs a \"color\" or a \"panorama\" to draw.");
        }

        if (sky.TryGetProperty("night", out JsonElement night))
        {
            bool nightColor = night.TryGetProperty("color", out JsonElement nightColorEl);
            bool nightPanorama = night.TryGetProperty("panorama", out _);
            if (!nightColor && !nightPanorama)
            {
                Error(area, "area.sky", "$.sky.night", "A night sky needs a \"color\", a \"panorama\" or both.");
            }

            if (nightColor && nightColorEl.GetString() is string c && (!IsColor(c) || c.Length == 9))
            {
                Error(area, "area.sky", "$.sky.night.color", $"'{c}' is not a sky colour; write #rgb or #rrggbb.");
            }

            if (nightPanorama && !sky.TryGetProperty("panorama", out _))
            {
                Error(area, "area.sky", "$.sky.night.panorama", "A night panorama blends with the day one; give the sky a \"panorama\" too, or a night \"color\" instead.");
            }

            bool timedSun = area.Json.TryGetProperty("lighting", out JsonElement lighting)
                && lighting.TryGetProperty("sun", out JsonElement sun)
                && sun.TryGetProperty("time", out _);
            if (!timedSun)
            {
                Error(area, "area.sky", "$.sky.night", "A night sky follows the hour of the area's sun; give the area lighting.sun.time, or leave the night out.");
            }
        }

        if (sky.TryGetProperty("light", out JsonElement light) && light.GetDouble() < 0)
        {
            Error(area, "area.sky", "$.sky.light", "The sky's light can't be negative; 0 turns it off.");
        }

        if (sky.TryGetProperty("horizon", out JsonElement horizonEl))
        {
            string horizon = horizonEl.GetString()!;
            if (!IsColor(horizon))
            {
                Error(area, "area.sky", "$.sky.horizon", $"'{horizon}' is not a colour; write #rgb, #rrggbb or #rrggbbaa.");
            }
        }

        if (sky.TryGetProperty("when", out JsonElement overrides))
        {
            int index = 0;
            foreach (JsonElement entry in overrides.EnumerateArray())
            {
                string c = entry.GetProperty("color").GetString()!;
                if (!IsColor(c))
                {
                    Error(area, "area.sky", $"$.sky.when[{index}].color", $"'{c}' is not a colour; write #rgb, #rrggbb or #rrggbbaa.");
                }

                if (entry.TryGetProperty("horizon", out JsonElement hEl))
                {
                    string h = hEl.GetString()!;
                    if (!IsColor(h))
                    {
                        Error(area, "area.sky", $"$.sky.when[{index}].horizon", $"'{h}' is not a colour; write #rgb, #rrggbb or #rrggbbaa.");
                    }
                }

                index++;
            }
        }
    }

    private void CheckAreaTriggers(Definition area)
    {
        if (!area.Json.TryGetProperty("triggers", out JsonElement triggers))
        {
            return;
        }

        HashSet<string> doorIds = area.Json.TryGetProperty("doors", out JsonElement doors)
            ? doors.EnumerateArray().Select(d => d.GetProperty("id").GetString()!).ToHashSet(StringComparer.Ordinal)
            : [];

        int index = 0;
        foreach (JsonElement trigger in triggers.EnumerateArray())
        {
            string path = $"$.triggers[{index}]";
            if (trigger.TryGetProperty("open", out JsonElement doorEl))
            {
                string doorId = doorEl.GetString()!;
                if (!doorIds.Contains(doorId))
                {
                    Error(area, "area.trigger", $"{path}.open", $"Door '{doorId}' is not declared in area '{area.Id}'.");
                }
            }

            if (trigger.TryGetProperty("set", out JsonElement setMap))
            {
                CheckTriggerSetTypes(area, setMap, $"{path}.set");
            }

            if (trigger.TryGetProperty("on_release", out JsonElement onRelease))
            {
                if (onRelease.TryGetProperty("close", out JsonElement closeDoorEl))
                {
                    string doorId = closeDoorEl.GetString()!;
                    if (!doorIds.Contains(doorId))
                    {
                        Error(area, "area.trigger", $"{path}.on_release.close", $"Door '{doorId}' is not declared in area '{area.Id}'.");
                    }
                }

                if (onRelease.TryGetProperty("set", out JsonElement releaseSetMap))
                {
                    CheckTriggerSetTypes(area, releaseSetMap, $"{path}.on_release.set");
                }
            }

            index++;
        }
    }

    private void CheckTriggerSetTypes(Definition owner, JsonElement setMap, string path)
    {
        foreach (JsonProperty prop in setMap.EnumerateObject())
        {
            string valuePath = $"{path}.{prop.Name}";
            if (rules.References.TryGetValue((owner, valuePath), out Definition? variable))
            {
                CheckValueType(owner, valuePath, variable);
            }
        }
    }

    private void CheckAreaPits(Definition area)
    {
        if (!area.Json.TryGetProperty("cells", out JsonElement cells))
        {
            return;
        }

        int index = 0;
        foreach (JsonElement cell in cells.EnumerateArray())
        {
            if (cell.TryGetProperty("pit", out JsonElement pit))
            {
                string path = $"$.cells[{index}].pit";
                Definition targetArea = pit.TryGetProperty("to_area", out _)
                    ? (rules.TryReference(area, $"{path}.to_area") ?? area)
                    : area;
                if (pit.TryGetProperty("to_entry", out JsonElement entryEl))
                {
                    string entryName = entryEl.GetString()!;
                    if (!targetArea.Json.TryGetProperty("entries", out JsonElement entries) || !entries.TryGetProperty(entryName, out _))
                    {
                        Error(area, "area.pit", $"{path}.to_entry", $"Area '{targetArea.Id}' has no entry '{entryName}'.");
                    }
                }
                else
                {
                    int dx;
                    int dy;
                    string coordPath;
                    if (pit.TryGetProperty("to_at", out JsonElement toAt))
                    {
                        dx = toAt[0].GetInt32();
                        dy = toAt[1].GetInt32();
                        coordPath = $"{path}.to_at";
                    }
                    else
                    {
                        JsonElement at = cell.GetProperty("at");
                        dx = at[0].GetInt32();
                        dy = at[1].GetInt32();
                        coordPath = path;
                    }

                    AreaMap targetMap = AutoTiler.MapOf(rules, targetArea);
                    if (!targetMap.Contains(dx, dy))
                    {
                        Error(area, "area.pit", coordPath, $"Pit destination [{dx}, {dy}] is outside target area '{targetArea.Id}' ({targetMap.Width}x{targetMap.Height}).");
                    }
                }
            }

            index++;
        }
    }

    private void CheckEncounterTriggers(Definition encounter)
    {
        if (!encounter.Json.TryGetProperty("triggers", out JsonElement triggers))
        {
            return;
        }

        int index = 0;
        foreach (JsonElement trigger in triggers.EnumerateArray())
        {
            string path = $"$.triggers[{index}]";
            if (trigger.TryGetProperty("set", out JsonElement setMap))
            {
                CheckTriggerSetTypes(encounter, setMap, $"{path}.set");
            }

            index++;
        }
    }

    private void CheckAreaPrefabs(Definition area)
    {
        if (!area.Json.TryGetProperty("cells", out JsonElement cells))
        {
            return;
        }

        Definition? areaDefaultSurfaces = CubeObjectStructures.DefaultSurfaceSetOf(rules, area);
        HashSet<Definition> checkedPrefabPalette = [];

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

            if (rules.References.TryGetValue((area, $"{path}.prefab"), out Definition? prefabDef))
            {
                if (cellPrefab.TryGetProperty("state", out JsonElement stEl))
                {
                    string want = stEl.GetString()!;
                    bool found = prefabDef.Json.TryGetProperty("states", out JsonElement states)
                        && states.EnumerateArray().Any(s => s.GetProperty("id").GetString() == want);
                    if (!found)
                    {
                        Error(area, "area.prefab-state", $"{path}.state", $"State '{want}' is not declared on prefab '{prefabDef.QualifiedId}'.");
                    }
                }

                // When a cube_object prefab omits its own "surfaces", check its model surfaces against this area's default surface_set.
                if (areaDefaultSurfaces is not null && checkedPrefabPalette.Add(prefabDef))
                {
                    CheckPrefabCubeSurfacesOnArea(area, path, prefabDef, areaDefaultSurfaces);
                }
            }

            if (cellPrefab.TryGetProperty("var", out JsonElement varEl))
            {
                string varId = varEl.GetString()!;
                bool declared = rules.Variables.ContainsKey(varId) || rules.AreaVariables.ContainsKey(varId);
                if (!declared)
                {
                    Error(area, "area.prefab-var", $"{path}.var", $"Variable '{varId}' referenced by cell prefab is not declared as a campaign or area variable.");
                }
            }
        }
    }

    private void CheckPrefabCubeSurfacesOnArea(Definition area, string cellPrefabPath, Definition prefab, Definition areaDefaultSurfaces)
    {
        Definition? baseSurfaces = rules.TryReference(prefab, "$.surfaces");
        Dictionary<string, string>? baseMats = null;
        if (prefab.Json.TryGetProperty("cube_materials", out JsonElement baseMatsEl) && baseMatsEl.ValueKind == JsonValueKind.Object)
        {
            baseMats = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (JsonProperty entry in baseMatsEl.EnumerateObject())
            {
                if (entry.Value.ValueKind == JsonValueKind.String)
                {
                    baseMats[entry.Name] = entry.Value.GetString()!;
                }
            }
        }

        if (baseSurfaces is null && rules.TryReference(prefab, "$.cube_object") is Definition baseCubeAsset)
        {
            CubeObjectStructures.CheckModelSurfacesAgainstPalette(
                rules,
                baseCubeAsset,
                areaDefaultSurfaces,
                baseMats,
                "cube_materials",
                msg => Error(area, "area.prefab-cube_object", $"{cellPrefabPath}.prefab", $"Prefab '{prefab.QualifiedId}': {msg}"));
        }

        if (prefab.Json.TryGetProperty("states", out JsonElement statesEl) && statesEl.ValueKind == JsonValueKind.Array)
        {
            int sIdx = 0;
            foreach (JsonElement st in statesEl.EnumerateArray())
            {
                string stPath = $"$.states[{sIdx++}]";
                Definition? stSurfaces = rules.TryReference(prefab, $"{stPath}.surfaces") ?? baseSurfaces;
                if (stSurfaces is not null)
                {
                    continue;
                }

                Definition? stCubeAsset = st.TryGetProperty("cube_object", out _)
                    ? rules.TryReference(prefab, $"{stPath}.cube_object")
                    : (!st.TryGetProperty("sprite", out _) && !st.TryGetProperty("mesh", out _)
                        ? rules.TryReference(prefab, "$.cube_object")
                        : null);
                if (stCubeAsset is null)
                {
                    continue;
                }

                Dictionary<string, string>? mergedMats = baseMats is not null
                    ? new Dictionary<string, string>(baseMats, StringComparer.Ordinal)
                    : null;
                if (st.TryGetProperty("cube_materials", out JsonElement stMatsEl) && stMatsEl.ValueKind == JsonValueKind.Object)
                {
                    mergedMats ??= new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (JsonProperty entry in stMatsEl.EnumerateObject())
                    {
                        if (entry.Value.ValueKind == JsonValueKind.String)
                        {
                            mergedMats[entry.Name] = entry.Value.GetString()!;
                        }
                    }
                }

                CubeObjectStructures.CheckModelSurfacesAgainstPalette(
                    rules,
                    stCubeAsset,
                    areaDefaultSurfaces,
                    mergedMats,
                    "cube_materials",
                    msg => Error(area, "area.prefab-cube_object", $"{cellPrefabPath}.prefab", $"Prefab '{prefab.QualifiedId}' state '{st.GetProperty("id").GetString()}': {msg}"));
            }
        }
    }

    /// <summary>A tilemap area's doors border a tile with "door": true.</summary>
    private void CheckTilemapDoors(Definition area)
    {
        if (rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? resolved) && !area.Json.TryGetProperty("map", out _)
            && area.Json.TryGetProperty("doors", out JsonElement doors))
        {
            bool wrap = area.Json.TryGetProperty("wrap", out JsonElement wrapEl) && wrapEl.ValueKind == JsonValueKind.True;
            AreaMap synthesized = resolved.SynthesizeAreaMap(wrap, allowConditional: true);
            int doorIdx = 0;
            foreach (JsonElement door in doors.EnumerateArray())
            {
                int dx = door.GetProperty("at")[0].GetInt32();
                int dy = door.GetProperty("at")[1].GetInt32();
                Facing facing = Enum.Parse<Facing>(door.GetProperty("facing").GetString()!, ignoreCase: true);
                AreaEdge edge = new AreaEdge(dx, dy, facing).Canonical;
                if (!synthesized.ContainsEdge(edge.X, edge.Y, edge.Facing) || synthesized.EdgeOf(edge.X, edge.Y, edge.Facing) != Edge.Door)
                {
                    Error(area, "area.door", $"$.doors[{doorIdx}].at",
                        $"Door at [{dx}, {dy}] {Facings.Name(facing)} must border a tile with \"door\": true in the tilemap.");
                }

                doorIdx++;
            }
        }
    }

    private void CheckValueType(Definition owner, string path, Definition variable)
    {
        ExprTypes.TryParse(variable.Json.GetProperty("value_type").GetString()!, out ExprType expected);
        if (rules.TryExpression(owner, path, out CompiledExpression? value) && value!.Type != expected)
        {
            Error(owner, "expression.type", path, $"In '{value.Text}': {variable.Type.Name} '{variable.Id}' is {ExprTypes.Name(expected)}, but this gives a {ExprTypes.Name(value.Type)}.");
        }
    }

    private static bool IsColor(string text)
    {
        return text.Length is 4 or 7 or 9 && text[0] == '#' && text[1..].All(Uri.IsHexDigit);
    }

    private void Error(Definition definition, string rule, string path, string message)
    {
        (string module, string file, string jsonPath) = definition.DiagnosticLocation(path);
        report(new ModuleDiagnostic(rule, message, module, file, jsonPath));
    }
}
