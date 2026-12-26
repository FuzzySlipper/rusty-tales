using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Generation;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>
/// The built-in generator steps, registered like any domain's steps, and the
/// areas a running campaign generated, saved in the <c>generated</c> section.
/// </summary>
internal sealed class GenerationDomain : ITalesDomain
{
    internal const string SectionId = "generated";

    private static readonly GeneratedSection Section = new();

    public string Id => "generation";

    public string Description => "The built-in generator layer steps: fill, noise, cellular, regions, rooms, connect, shortcut, stamp, scatter, place, wfc, populate, room_grid, mark_path, assemble_blocks and place_props; and the areas a campaign generated.";

    /// <summary>The areas the campaign generated, in the order it made them, or null when the module set leaves this domain out.</summary>
    public static List<GeneratedArea>? Find(DomainState state) => state.Find(Section)?.Areas;

    public void Register(DomainRegistration domain)
    {
        domain.StateSection(Section);
        domain.GeneratorStep(new GeneratorStep(GenerationTypes.Fill, GenSteps.Fill));
        domain.GeneratorStep(new GeneratorStep(GenerationTypes.Noise, GenSteps.Noise));
        domain.GeneratorStep(new GeneratorStep(GenerationTypes.Cellular, GenSteps.Cellular));
        domain.GeneratorStep(new GeneratorStep(GenerationTypes.Regions, GenSteps.Regions));
        domain.GeneratorStep(new GeneratorStep(GenerationTypes.Rooms, GenSteps.Rooms));
        domain.GeneratorStep(new GeneratorStep(GenerationTypes.Connect, GenSteps.Connect));
        domain.GeneratorStep(new GeneratorStep(GenerationTypes.Shortcut, GenSteps.Shortcut));
        domain.GeneratorStep(new GeneratorStep(GenerationTypes.Stamp, GenSteps.Stamp));
        domain.GeneratorStep(new GeneratorStep(GenerationTypes.Scatter, GenSteps.Scatter));
        domain.GeneratorStep(new GeneratorStep(GenerationTypes.Place, GenSteps.Place));
        domain.GeneratorStep(new GeneratorStep(GenerationTypes.Wfc, GenSteps.Wfc));
        domain.GeneratorStep(new GeneratorStep(GenerationTypes.Populate, GenSteps.Populate));
        domain.GeneratorStep(new GeneratorStep(GenerationTypes.RoomGrid, GenSteps.RoomGrid));
        domain.GeneratorStep(new GeneratorStep(GenerationTypes.MarkPath, GenSteps.MarkPath));
        domain.GeneratorStep(new GeneratorStep(GenerationTypes.AssembleBlocks, GenSteps.AssembleBlocks));
        domain.GeneratorStep(new GeneratorStep(GenerationTypes.PlaceProps, GenSteps.PlaceProps));
    }

    /// <summary>
    /// Makes a save's generated areas again from its seed, in order. A save
    /// loads them before any section reads, since the party's position and
    /// other state may be in them; <paramref name="statePath"/> is where the
    /// section's state sits in the save.
    /// </summary>
    internal static List<GeneratedArea> Remake(JsonElement state, RuleSet rules, ulong seed, string statePath, Action<string, string> error)
    {
        List<GeneratedArea> made = [];
        foreach ((Definition generator, string instance, Dictionary<string, decimal> parameters, string at) in ReadEntries(state, rules, statePath, error))
        {
            try
            {
                made.Add(GeneratedAreas.Make(rules, generator, seed, instance, parameters));
            }
            catch (Exception exception) when (exception is RuleFailure or ArgumentException)
            {
                string message = exception is RuleFailure failure ? failure.Diagnostic.Message : exception.Message;
                error(at, $"{generator.QualifiedId} instance '{instance}' can't be made again under these modules: {message}");
            }
        }

        return made;
    }

    /// <summary>The section's entries: each generator, instance and parameters, with the entry's path.</summary>
    private static List<(Definition Generator, string Instance, Dictionary<string, decimal> Params, string At)> ReadEntries(JsonElement state, RuleSet rules, string statePath, Action<string, string> error)
    {
        List<(Definition, string, Dictionary<string, decimal>, string)> entries = [];
        if (state.ValueKind != JsonValueKind.Object || !state.TryGetProperty("areas", out JsonElement areas) || areas.ValueKind != JsonValueKind.Array)
        {
            error($"{statePath}.areas", "The generated state is { \"areas\": [{ \"generator\", \"instance\", \"params\" }] }.");
            return entries;
        }

        foreach (JsonProperty property in state.EnumerateObject().Where(property => property.Name != "areas"))
        {
            error($"{statePath}.{property.Name}", $"'{property.Name}' is not a generated field. Fields: areas.");
        }

        for (int index = 0; index < areas.GetArrayLength(); index++)
        {
            JsonElement entry = areas[index];
            string at = $"{statePath}.areas[{index}]";
            if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("generator", out JsonElement generatorId) || generatorId.ValueKind != JsonValueKind.String)
            {
                error(at, "Each generated area is { \"generator\", \"instance\", \"params\" }.");
                continue;
            }

            Definition? generator = rules.Find(DefinitionTypes.Generator, generatorId.GetString()!, out string? problem);
            if (generator is null)
            {
                error($"{at}.generator", problem!);
            }

            string? instance = entry.TryGetProperty("instance", out JsonElement key) && key.ValueKind == JsonValueKind.String ? key.GetString() : null;
            if (instance is null || !GeneratedAreas.IsValidInstance(instance))
            {
                error($"{at}.instance", $"instance is a key of {GeneratedAreas.InstanceFormat}.");
                continue;
            }

            Dictionary<string, decimal> parameters = new(StringComparer.Ordinal);
            if (entry.TryGetProperty("params", out JsonElement given))
            {
                foreach (JsonProperty parameter in given.ValueKind == JsonValueKind.Object ? given.EnumerateObject() : Enumerable.Empty<JsonProperty>())
                {
                    if (parameter.Value.ValueKind != JsonValueKind.Number)
                    {
                        error($"{at}.params.{parameter.Name}", "A parameter's value is a number.");
                        continue;
                    }

                    parameters[parameter.Name] = parameter.Value.GetDecimal();
                }
            }

            if (generator is null)
            {
                continue;
            }

            if (entries.Any(made => made.Item1 == generator && made.Item2 == instance))
            {
                error($"{at}.instance", $"{generator.QualifiedId} instance '{instance}' is listed twice.");
                continue;
            }

            entries.Add((generator, instance, parameters, at));
        }

        return entries;
    }

    /// <summary>The areas a campaign generated.</summary>
    internal sealed class GeneratedState
    {
        public List<GeneratedArea> Areas { get; } = [];
    }

    /// <summary>
    /// The <c>generated</c> section: each area's generator, instance and
    /// parameters, in the order the campaign made them. The save makes them
    /// again first (<see cref="Remake"/>); reading the section binds each entry
    /// to the area it made.
    /// </summary>
    private sealed class GeneratedSection : StateSection<GeneratedState>
    {
        public override string Id => SectionId;

        public override int Version => 1;

        public override GeneratedState Create() => new();

        public override void Write(Utf8JsonWriter writer, GeneratedState state)
        {
            writer.WriteStartArray("areas");
            foreach (GeneratedArea made in state.Areas)
            {
                writer.WriteStartObject();
                writer.WriteString("generator", made.Generator.QualifiedId);
                writer.WriteString("instance", made.Instance);
                writer.WriteStartObject("params");
                foreach ((string name, decimal value) in made.Params.OrderBy(entry => entry.Key, StringComparer.Ordinal))
                {
                    writer.WriteNumber(name, value);
                }

                writer.WriteEndObject();
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        public override GeneratedState Read(JsonElement json, StateReadContext context)
        {
            GeneratedState state = new();
            RuleSet rules = CampaignContext.RulesOf(context.Definitions);
            foreach ((Definition generator, string instance, Dictionary<string, decimal> parameters, string at) in ReadEntries(json, rules, "$", context.Error))
            {
                string areaId = $"{generator.Module}:{GeneratedAreas.AreaId(generator, instance)}";
                if (rules.Find(DefinitionTypes.Area, areaId, out string? problem) is Definition area)
                {
                    Definition? tactics = rules.Find(TacticsTypes.Tactics, areaId, out _);
                    state.Areas.Add(new GeneratedArea(generator, instance, parameters, area, tactics, GeneratedAreas.PeopleOf(rules, area)));
                }
                else
                {
                    context.Error(at, problem!);
                }
            }

            return state;
        }
    }
}
