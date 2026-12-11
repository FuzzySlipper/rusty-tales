using System.Globalization;
using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Generation;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Campaigns;

public sealed partial class CampaignRunner
{
    /// <summary>
    /// The area a teleport's generator makes for its instance: the one this
    /// campaign already made for that key, or a new one from the campaign seed,
    /// with its parameters evaluated now and kept.
    /// </summary>
    private Definition GeneratedArea(Definition evt, DiceRoller dice)
    {
        Definition generator = _rules.Reference(evt, "$.generator");
        string instance = InstanceKey(evt, dice);
        GeneratedArea? made = _state.Generated.FirstOrDefault(existing => existing.Generator == generator && existing.Instance == instance);
        if (made is not null)
        {
            return made.Area;
        }

        Dictionary<string, decimal> parameters = new(StringComparer.Ordinal);
        if (evt.Json.TryGetProperty("params", out JsonElement given))
        {
            foreach (JsonProperty entry in given.EnumerateObject())
            {
                parameters[entry.Name] = Evaluate(evt, $"$.params.{entry.Name}", dice).Number;
            }
        }

        made = Located(evt, "$.generator", () => GeneratedAreas.Make(_rules, generator, _state.Seed, instance, parameters));
        _state.Generated.Add(made);
        _rules = _rules.ModuleRules.With(_state.Generated.Select(each => each.Area).ToList());
        InitializeArea(_rules, _state, made.Area);
        return made.Area;
    }

    private string InstanceKey(Definition evt, DiceRoller dice)
    {
        if (!evt.Json.TryGetProperty("instance", out _))
        {
            return GenRequest.DefaultInstance;
        }

        Value value = Evaluate(evt, "$.instance", dice);
        string key = value.Type switch
        {
            ExprType.Number when value.Number == decimal.Truncate(value.Number) => value.Number.ToString("0", CultureInfo.InvariantCulture),
            ExprType.Text => value.Text,
            _ => value.Type == ExprType.Number ? value.Number.ToString(CultureInfo.InvariantCulture) : value.Boolean.ToString(),
        };
        if (!GeneratedAreas.IsValidInstance(key))
        {
            (string module, string file, string path) = evt.DiagnosticLocation("$.instance");
            throw new RuleFailure(new ModuleDiagnostic(
                "event.instance",
                $"The instance key came out as '{key}', but a key is {GeneratedAreas.InstanceFormat}. Use a whole number of 0 or more or such text.",
                module,
                file,
                path));
        }

        return key;
    }

    /// <summary>
    /// A campaign variable's starting value drawn from its pick list by weight,
    /// keyed by the variable so it is the same for a seed whatever else draws.
    /// </summary>
    private static Value Picked(RuleSet rules, Definition variable, ulong seed, Evaluator evaluator)
    {
        JsonElement options = variable.Json.GetProperty("pick");
        List<int> weights = options.EnumerateArray().Select(option => option.TryGetProperty("weight", out JsonElement weight) ? weight.GetInt32() : 1).ToList();
        uint draw = DeterministicRandom.Shared.DrawKeyed(seed, DefinitionTypes.VariablePickScope, variable.QualifiedId, (uint)weights.Sum());
        int index = 0;
        while (draw >= weights[index])
        {
            draw -= (uint)weights[index];
            index++;
        }

        string path = $"$.pick[{index}].value";
        return Located(variable, path, () => evaluator.Evaluate(rules.Expression(variable, path), null, null));
    }

    /// <summary>Sets up what a fresh campaign sets for every area: its area variables' initial values and its floor items.</summary>
    internal static void InitializeArea(RuleSet rules, CampaignState state, Definition area)
    {
        Evaluator evaluator = new(rules, null);
        Dictionary<string, Value> values = state.ValuesFor(area);
        foreach (Definition variable in rules.AreaVariables.Values)
        {
            values[variable.Id] = Located(variable, "$.initial", () => evaluator.Evaluate(rules.Expression(variable, "$.initial"), null, null));
        }

        Puzzles.SeedFloorItems(rules, state, area);
    }
}
