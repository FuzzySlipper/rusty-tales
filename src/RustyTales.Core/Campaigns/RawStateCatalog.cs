using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Scripts;
using RustyTales.Kernel.Trace;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Core.Campaigns;

/// <summary>Optional domain/module hook for contributing additional named raw-state catalog entries to a canonical trace snapshot.</summary>
public interface IRawStateProvider
{
    string Key { get; }

    JsonNode? Capture(CampaignRunner runner);
}

/// <summary>
/// Ruleset-agnostic raw-state catalog capturing deterministic sorted runtime state
/// (position, clock, variables, scoped keyed maps &amp; bitsets, characters with maps/bitsets,
/// module script state, and module-projected <c>raw_state</c> views) for canonical trace emission and oracle comparison.
/// </summary>
public static class RawStateCatalog
{
    public const string RawStateViewName = "raw_state";

    public static RawStateSnapshot Capture(CampaignRunner runner, IReadOnlyList<IRawStateProvider>? providers = null)
    {
        CampaignState state = runner.State;
        SortedDictionary<string, JsonNode?> entries = new(StringComparer.Ordinal)
        {
            ["position"] = new JsonObject
            {
                ["area"] = state.Area.QualifiedId,
                ["x"] = state.X,
                ["y"] = state.Y,
                ["facing"] = Facings.Name(state.Facing),
            },
            ["clock"] = new JsonObject
            {
                ["step"] = state.Clock.Step,
                ["present_ms"] = state.Clock.PresentMs,
                ["calendar_ms"] = runner.Calendar.DaysToGameMs(state.ElapsedDays),
                ["elapsed_days"] = (double)state.ElapsedDays,
                ["elapsed_steps"] = state.ElapsedSteps,
            },
            ["variables"] = CaptureScalarMap(state.Variables),
            ["area_variables"] = CaptureNestedScalarMap(state.AreaVariables),
            ["maps"] = new JsonObject
            {
                ["campaign"] = CaptureMaps(state.Values.CampaignMaps),
                ["area"] = CaptureScopedMaps(state.Values.AreaMaps),
                ["faction"] = CaptureScopedMaps(state.Values.FactionMaps),
            },
            ["bitsets"] = new JsonObject
            {
                ["campaign"] = CaptureBitsets(state.Values.CampaignBitsets),
                ["area"] = CaptureScopedBitsets(state.Values.AreaBitsets),
                ["faction"] = CaptureScopedBitsets(state.Values.FactionBitsets),
            },
            ["characters"] = CaptureCharacters(state),
        };

        if (runner.Rules.Scripts is ScriptSet scripts && scripts.Modules.Count > 0)
        {
            CampaignContext ctx = new(runner, null, []);
            JsonObject scriptModules = [];
            JsonObject catalogViews = [];
            foreach (ModuleScriptsLoaded module in scripts.Modules.OrderBy(m => m.Id, StringComparer.Ordinal))
            {
                if (module.Declared.State.Count > 0)
                {
                    JsonObject fields = [];
                    foreach (ScriptStateField field in module.Declared.State.OrderBy(f => f.Name, StringComparer.Ordinal))
                    {
                        JsonElement val = ScriptSet.Field(ctx, module, field.Name);
                        fields[field.Name] = ScriptSchema.ToJsonNode(val);
                    }

                    scriptModules[module.Id] = fields;
                }

                if (scripts.HasView(module.Id, RawStateViewName))
                {
                    JsonElement? viewEl = scripts.ProjectView(ctx, module.Id, RawStateViewName);
                    if (viewEl is JsonElement el)
                    {
                        catalogViews[module.Id] = ScriptSchema.ToJsonNode(el);
                    }
                }
            }

            if (scriptModules.Count > 0)
            {
                entries["scripts"] = scriptModules;
            }

            if (catalogViews.Count > 0)
            {
                entries["catalog"] = catalogViews;
            }
        }

        if (providers is not null)
        {
            foreach (IRawStateProvider provider in providers.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                entries[provider.Key] = provider.Capture(runner);
            }
        }

        return new RawStateSnapshot(entries);
    }

    private static JsonObject CaptureCharacters(CampaignState state)
    {
        JsonObject characters = [];
        List<Character> allChars = state.Characters.AllCharacters.All.ToList();
        List<Character> ordered = allChars.Count > 0
            ? allChars.OrderBy(c => c.Id, StringComparer.Ordinal).ToList()
            : state.Party.OrderBy(c => c.Id, StringComparer.Ordinal).ToList();
        foreach (Character ch in ordered)
        {
            JsonObject attrs = [];
            foreach (KeyValuePair<string, decimal> attr in ch.Attributes.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                attrs[attr.Key] = (double)attr.Value;
            }

            JsonObject tracks = [];
            foreach (KeyValuePair<string, TrackValue> track in ch.Tracks.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                tracks[track.Key] = new JsonObject
                {
                    ["current"] = track.Value.Current is decimal c ? (double)c : null,
                    ["max"] = track.Value.Max is decimal m ? (double)m : null,
                };
            }

            JsonObject pools = [];
            foreach (KeyValuePair<string, ResourcePoolValue> pool in ch.Pools.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                pools[pool.Key] = new JsonObject
                {
                    ["current"] = (double)pool.Value.Current,
                    ["max"] = (double)pool.Value.Max,
                };
            }

            JsonObject balances = [];
            foreach (KeyValuePair<string, decimal> bal in ch.Balances.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                balances[bal.Key] = (double)bal.Value;
            }

            JsonObject entry = new()
            {
                ["name"] = ch.Name,
                ["level"] = ch.Level,
                ["experience"] = (double)ch.Experience,
                ["attributes"] = attrs,
                ["tracks"] = tracks,
                ["pools"] = pools,
                ["conditions"] = new JsonArray(ch.Conditions.Select(c => (JsonNode)c.QualifiedId).OrderBy(n => n.GetValue<string>(), StringComparer.Ordinal).ToArray()),
                ["balances"] = balances,
                ["equipment"] = new JsonArray(ch.Equipment.Copies.Select(copy => (JsonNode)copy.Item.QualifiedId).ToArray()),
                ["pack"] = new JsonArray(ch.Pack.Copies.Select(copy => (JsonNode)copy.Item.QualifiedId).ToArray()),
                ["spells"] = new JsonArray(ch.Spells.Select(s => (JsonNode)s.QualifiedId).OrderBy(n => n.GetValue<string>(), StringComparer.Ordinal).ToArray()),
                ["maps"] = CaptureMaps(ch.Maps),
                ["bitsets"] = CaptureBitsets(ch.Bitsets),
            };
            characters[ch.Id] = entry;
        }

        return characters;
    }

    private static JsonObject CaptureScalarMap(IReadOnlyDictionary<string, Value> values)
    {
        JsonObject obj = [];
        foreach (KeyValuePair<string, Value> kv in values.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            obj[kv.Key] = ValueToJson(kv.Value);
        }

        return obj;
    }

    private static JsonObject CaptureNestedScalarMap(IReadOnlyDictionary<string, Dictionary<string, Value>> nested)
    {
        JsonObject obj = [];
        foreach (KeyValuePair<string, Dictionary<string, Value>> outer in nested.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            obj[outer.Key] = CaptureScalarMap(outer.Value);
        }

        return obj;
    }

    private static JsonObject CaptureMaps(IReadOnlyDictionary<string, SortedDictionary<string, decimal>> maps)
    {
        JsonObject obj = [];
        foreach (KeyValuePair<string, SortedDictionary<string, decimal>> map in maps.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            JsonObject entries = [];
            foreach (KeyValuePair<string, decimal> entry in map.Value)
            {
                entries[entry.Key] = (double)entry.Value;
            }

            obj[map.Key] = entries;
        }

        return obj;
    }

    private static JsonObject CaptureScopedMaps(IReadOnlyDictionary<string, Dictionary<string, SortedDictionary<string, decimal>>> scoped)
    {
        JsonObject obj = [];
        foreach (KeyValuePair<string, Dictionary<string, SortedDictionary<string, decimal>>> outer in scoped.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            obj[outer.Key] = CaptureMaps(outer.Value);
        }

        return obj;
    }

    private static JsonObject CaptureBitsets(IReadOnlyDictionary<string, SortedSet<int>> bitsets)
    {
        JsonObject obj = [];
        foreach (KeyValuePair<string, SortedSet<int>> set in bitsets.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            obj[set.Key] = new JsonArray(set.Value.Select(bit => (JsonNode)bit).ToArray());
        }

        return obj;
    }

    private static JsonObject CaptureScopedBitsets(IReadOnlyDictionary<string, Dictionary<string, SortedSet<int>>> scoped)
    {
        JsonObject obj = [];
        foreach (KeyValuePair<string, Dictionary<string, SortedSet<int>>> outer in scoped.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            obj[outer.Key] = CaptureBitsets(outer.Value);
        }

        return obj;
    }

    private static JsonNode? ValueToJson(Value value) => value.Type switch
    {
        ExprType.Boolean => JsonValue.Create(value.Boolean),
        ExprType.Number => JsonValue.Create((double)value.Number),
        ExprType.Text => JsonValue.Create(value.Text),
        _ => null,
    };
}
