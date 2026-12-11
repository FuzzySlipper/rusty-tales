using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>The values of a campaign's variables: the campaign's own, and each area's.</summary>
public sealed class VariableValues
{
    public Dictionary<string, Value> Campaign { get; } = [];

    /// <summary>Values of area-scoped variables, keyed by each area's qualified ID.</summary>
    public Dictionary<string, Dictionary<string, Value>> Areas { get; } = [];
}

/// <summary>
/// Campaign and area variables, saved in the <c>variables</c> section. Their
/// values are read by expressions anywhere (conditions, cell and object
/// <c>when</c>, shops, triggers' <c>set</c>, scripts), not only by events, so
/// they are a section of their own rather than part of the event chain's.
/// </summary>
public sealed class VariablesDomain : ITalesDomain
{
    private static readonly VariablesSection Section = new();

    public string Id => "variables";

    public string Description => "Campaign and area variables: their values, set by events, triggers, objects and scripts and read by expressions.";

    /// <summary>The variable values in <paramref name="state"/>, or null when the module set leaves this domain out.</summary>
    public static VariableValues? Find(DomainState state) => state.Find(Section);

    /// <summary>Whether <paramref name="domains"/> has this domain.</summary>
    public static bool IsIn(DomainRegistry domains) => domains.Sections.Contains(Section);

    public void Register(DomainRegistration domain)
    {
        domain.StateSection(Section);
    }

    /// <summary>
    /// A campaign variable's starting value drawn from its pick list by weight,
    /// keyed by the variable so it is the same for a seed whatever else draws.
    /// </summary>
    internal static Value Picked(RuleSet rules, Definition variable, ulong seed, Evaluator evaluator)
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
        return CampaignRunner.Located(variable, path, () => evaluator.Evaluate(rules.Expression(variable, path), null, null));
    }

    /// <summary>
    /// The <c>variables</c> section: <c>{ "campaign": { id: value }, "areas": { area: { id: value } } }</c>.
    /// Every variable the module set defines must have a value of its type, in
    /// every area for an area variable.
    /// </summary>
    private sealed class VariablesSection : StateSection<VariableValues>
    {
        private static readonly string[] Fields = ["campaign", "areas"];

        public override string Id => "variables";

        public override int Version => 1;

        public override VariableValues Create() => new();

        public override void Write(Utf8JsonWriter writer, VariableValues state)
        {
            writer.WriteStartObject("campaign");
            foreach ((string id, Value value) in state.Campaign.OrderBy(entry => entry.Key, StringComparer.Ordinal))
            {
                WriteValue(writer, id, value);
            }

            writer.WriteEndObject();
            writer.WriteStartObject("areas");
            foreach ((string area, Dictionary<string, Value> values) in state.Areas.OrderBy(entry => entry.Key, StringComparer.Ordinal))
            {
                writer.WriteStartObject(area);
                foreach ((string id, Value value) in values.OrderBy(entry => entry.Key, StringComparer.Ordinal))
                {
                    WriteValue(writer, id, value);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        public override VariableValues Read(JsonElement json, StateReadContext context)
        {
            VariableValues state = new();
            if (json.ValueKind != JsonValueKind.Object)
            {
                context.Error("$", "The variables state must be an object { \"campaign\", \"areas\" }.");
                return state;
            }

            foreach (JsonProperty property in json.EnumerateObject().Where(property => !Fields.Contains(property.Name)))
            {
                context.Error($"$.{property.Name}", $"'{property.Name}' is not a variables field. Fields: {string.Join(", ", Fields)}.");
            }

            RuleSet rules = CampaignContext.RulesOf(context.Definitions);
            if (!json.TryGetProperty("campaign", out JsonElement campaign) || campaign.ValueKind != JsonValueKind.Object)
            {
                context.Error("$.campaign", "campaign must be an object containing the campaign-scoped variable values.");
            }
            else
            {
                ReadValues(campaign, "$.campaign", rules.Variables, state.Campaign, "campaign", context);
            }

            if (!json.TryGetProperty("areas", out JsonElement areas) || areas.ValueKind != JsonValueKind.Object)
            {
                context.Error("$.areas", "areas must be an object mapping each area ID to its area-scoped variable values.");
                return state;
            }

            foreach (Definition area in rules.OfType(DefinitionTypes.Area))
            {
                if (!areas.TryGetProperty(area.QualifiedId, out JsonElement values) || values.ValueKind != JsonValueKind.Object)
                {
                    context.Error($"$.areas.{area.QualifiedId}", $"Missing values for area {area.QualifiedId}.");
                    continue;
                }

                Dictionary<string, Value> destination = [];
                state.Areas[area.QualifiedId] = destination;
                ReadValues(values, $"$.areas.{area.QualifiedId}", rules.AreaVariables, destination, "area", context);
            }

            foreach (JsonProperty extra in areas.EnumerateObject().Where(property => rules.OfType(DefinitionTypes.Area).All(area => area.QualifiedId != property.Name)))
            {
                context.Error($"$.areas.{extra.Name}", $"'{extra.Name}' is not an area of this module set.");
            }

            return state;
        }

        private static void ReadValues(JsonElement values, string at, Dictionary<string, Definition> definitions, Dictionary<string, Value> destination, string scope, StateReadContext context)
        {
            foreach (Definition variable in definitions.Values)
            {
                if (!values.TryGetProperty(variable.Id, out JsonElement value))
                {
                    context.Error(at, $"Missing {scope} variable {variable.Id}.");
                    continue;
                }

                string type = variable.Json.GetProperty("value_type").GetString()!;
                Value? read = (type, value.ValueKind) switch
                {
                    ("number", JsonValueKind.Number) when value.TryGetDecimal(out decimal number) => Value.Of(number),
                    ("boolean", JsonValueKind.True or JsonValueKind.False) => Value.Of(value.GetBoolean()),
                    ("text", JsonValueKind.String) => Value.Of(value.GetString()!),
                    _ => null,
                };
                if (read is null)
                {
                    context.Error($"{at}.{variable.Id}", $"{variable.Id} is a {type} variable, but the saved value is {JsonFiles.Describe(value.ValueKind)}.");
                }
                else
                {
                    destination[variable.Id] = read.Value;
                }
            }

            foreach (JsonProperty extra in values.EnumerateObject().Where(property => !definitions.ContainsKey(property.Name)))
            {
                context.Error($"{at}.{extra.Name}", $"'{extra.Name}' is not a {scope} variable of this module set.");
            }
        }

        private static void WriteValue(Utf8JsonWriter writer, string id, Value value)
        {
            switch (value.Type)
            {
                case ExprType.Number:
                    writer.WriteNumber(id, value.Number);
                    break;
                case ExprType.Boolean:
                    writer.WriteBoolean(id, value.Boolean);
                    break;
                default:
                    writer.WriteString(id, value.Text);
                    break;
            }
        }
    }
}
