using System.Text.Json;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Tests.Beacons;

/// <summary>A non-RPG domain proving that character slots use only the SDK.</summary>
public sealed class TemperatureDomain : ITalesDomain
{
    public static TemperatureCapability Temperature { get; } = new();

    public string Id => "temperature";

    public string Description => "A temperature range carried by a character.";

    public void Register(DomainRegistration domain) => domain.CharacterCapability(Temperature);
}

public sealed class TemperatureState(int minimum, int maximum, int current)
{
    public int Minimum { get; } = minimum;

    public int Maximum { get; } = maximum;

    public int Current { get; set; } = current;
}

public sealed class TemperatureCapability : CharacterCapability<TemperatureState>
{
    public override string Id => "temperature";

    public override int Version => 1;

    public override DefinitionType Shape { get; } = new(
        "temperature",
        "A character's temperature range.",
        [
            new("minimum", new IntegerKind(), true, "Lowest temperature in the range."),
            new("maximum", new IntegerKind(), true, "Highest temperature in the range."),
        ],
        """{ "minimum": 10, "maximum": 20 }""");

    public override ScriptRecord ScriptView { get; } = new(
        "TemperatureInfo",
        "The character's current temperature.",
        [new("current", ExprType.Number, "The current temperature."), new("range", ExprType.Number, "Degrees between the lowest and the highest.")]);

    /// <summary>The fields scripts have had made, in order.</summary>
    public List<string> FieldsRead { get; } = [];

    public override void CheckDefinition(IDefinition definition, JsonElement block, Action<string, string> report)
    {
        if (block.GetProperty("minimum").GetInt32() > block.GetProperty("maximum").GetInt32())
        {
            report("$.minimum", "The minimum must not exceed the maximum.");
        }
    }

    public override TemperatureState Create(IDefinition definition, JsonElement block, IDefinitionLookup definitions, DiceRoller dice)
    {
        int minimum = block.GetProperty("minimum").GetInt32();
        int maximum = block.GetProperty("maximum").GetInt32();
        return new TemperatureState(minimum, maximum, minimum);
    }

    public override void Write(Utf8JsonWriter writer, TemperatureState state)
    {
        writer.WriteNumber("minimum", state.Minimum);
        writer.WriteNumber("maximum", state.Maximum);
        writer.WriteNumber("current", state.Current);
    }

    public override TemperatureState Read(JsonElement json, IDefinitionLookup definitions, Action<string, string> error, Action<string, string> dropped)
    {
        int Number(string name)
        {
            if (json.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number))
            {
                return number;
            }

            error($"$.{name}", "Expected an integer temperature.");
            return 0;
        }

        int minimum = Number("minimum");
        int maximum = Number("maximum");
        int current = Number("current");
        return new TemperatureState(minimum, maximum, current);
    }

    public override TemperatureState Copy(TemperatureState state) => new(state.Minimum, state.Maximum, state.Current);

    public override ScriptArg ViewField(TemperatureState state, string field)
    {
        FieldsRead.Add(field);
        return ScriptArg.Of(field == "current" ? state.Current : state.Maximum - state.Minimum);
    }
}
