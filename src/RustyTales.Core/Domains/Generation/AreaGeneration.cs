using RustyTales.Core.Campaigns;
using System.Globalization;
using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Generation;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Domains;

/// <summary>The areas a running campaign generates (<see cref="GenerationDomain"/>): a teleport's generated area for its instance, made once from the campaign seed.</summary>
public sealed class AreaGeneration(CampaignRunner runner)
{
    private CampaignState State => runner.State;

    private RuleSet Rules => runner.Rules;

    /// <summary>
    /// The area a teleport's generator makes for its instance: the one this
    /// campaign already made for that key, or a new one from the campaign seed,
    /// with its parameters evaluated now and kept.
    /// </summary>
    internal Definition GeneratedArea(Definition evt, DiceRoller dice)
    {
        Definition generator = Rules.Reference(evt, "$.generator");
        string instance = InstanceKey(evt, dice);
        GeneratedArea? made = State.Generated.FirstOrDefault(existing => existing.Generator == generator && existing.Instance == instance);
        if (made is not null)
        {
            return made.Area;
        }

        Dictionary<string, decimal> parameters = new(StringComparer.Ordinal);
        if (evt.Json.TryGetProperty("params", out JsonElement given))
        {
            foreach (JsonProperty entry in given.EnumerateObject())
            {
                parameters[entry.Name] = runner.Evaluate(evt, $"$.params.{entry.Name}", dice).Number;
            }
        }

        made = CampaignRunner.Located(evt, "$.generator", () => GeneratedAreas.Make(Rules, generator, State.Seed, instance, parameters));
        State.Generated.Add(made);
        runner.UseGeneratedAreas();
        Placing.Settle(Rules, State);
        InitializeArea(Rules, State, made.Area);
        return made.Area;
    }

    private string InstanceKey(Definition evt, DiceRoller dice)
    {
        if (!evt.Json.TryGetProperty("instance", out _))
        {
            return GenRequest.DefaultInstance;
        }

        Value value = runner.Evaluate(evt, "$.instance", dice);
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

    /// <summary>Sets up what a fresh campaign sets for every area: its area variables' initial values and its floor items.</summary>
    private static void InitializeArea(RuleSet rules, CampaignState state, Definition area)
    {
        Evaluator evaluator = new(rules, null);
        Dictionary<string, Value> values = state.ValuesFor(area);
        foreach (Definition variable in rules.AreaVariables.Values)
        {
            values[variable.Id] = CampaignRunner.Located(variable, "$.initial", () => evaluator.Evaluate(rules.Expression(variable, "$.initial"), null, null));
        }

        Puzzles.SeedFloorItems(rules, state, area);
    }
}
