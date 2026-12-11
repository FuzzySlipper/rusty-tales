using System.Text.Json;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Generation;

namespace RustyTales.Sdk;

/// <summary>
/// A step a generator layer can run (<c>"step": name</c>): its shape, which
/// <c>tales schema gen-steps</c> prints and module loading checks, and what it
/// does to the canvas. A step draws only from the layer's random scope and
/// changes only the canvas.
/// </summary>
public interface IGeneratorStep
{
    /// <summary>The step's fields beyond the common layer fields; its name is the shape's name.</summary>
    DefinitionType Shape { get; }

    void Run(GenLayer layer);
}

/// <summary>A generator step made from its shape and a method.</summary>
public sealed record GeneratorStep(DefinitionType Shape, Action<GenLayer> Body) : IGeneratorStep
{
    public void Run(GenLayer layer) => Body(layer);
}

/// <summary>
/// One layer running: its JSON, the canvas, its random scope, and its rules
/// evaluated against the canvas. The host that runs generators supplies it.
/// </summary>
public abstract class GenLayer
{
    /// <summary>The layer's JSON path in its generator: <c>$.layers[2]</c>.</summary>
    public abstract string Path { get; }

    public abstract JsonElement Json { get; }

    public abstract GenCanvas Canvas { get; }

    public abstract GenRandom Random { get; }

    /// <summary>The generator the layer belongs to.</summary>
    public abstract IDefinition Generator { get; }

    /// <summary>Why the layer couldn't finish, when it couldn't; the attempt then fails.</summary>
    public string? Failure { get; private set; }

    /// <summary>Ends the layer unfinished: the runner stops this attempt and starts the next.</summary>
    public void Fail(string message) => Failure = message;

    public bool Has(string field) => Json.TryGetProperty(field, out _);

    public string Text(string field) => Json.GetProperty(field).GetString()!;

    public string? OptionalText(string field) => Json.TryGetProperty(field, out JsonElement value) ? value.GetString() : null;

    public int Integer(string field, int fallback) => Json.TryGetProperty(field, out JsonElement value) ? value.GetInt32() : fallback;

    public bool Flag(string field, bool fallback) => Json.TryGetProperty(field, out JsonElement value) ? value.GetBoolean() : fallback;

    public GenTerrain Terrain(string field) => TerrainNamed(Text(field));

    public GenTerrain TerrainNamed(string name) => Canvas.Terrains.First(terrain => terrain.Name == name);

    /// <summary>A whole-canvas rule's value.</summary>
    public Value Value(string field) => Value(field, $"{Path}.{field}");

    /// <summary>The whole-canvas rule at <paramref name="fieldPath"/> in the generator.</summary>
    public abstract Value Value(string field, string fieldPath);

    /// <summary>A whole-canvas number rule, or <paramref name="fallback"/> without the field.</summary>
    public decimal Number(string field, decimal fallback) => Has(field) ? Value(field).Number : fallback;

    /// <summary>A per-cell rule's value at (x, y).</summary>
    public abstract Value ValueAt(string field, int x, int y);

    /// <summary>Whether "where" holds at (x, y); <paramref name="fallback"/> decides without it.</summary>
    public bool Where(int x, int y, Func<int, int, bool>? fallback = null) =>
        Has("where") ? ValueAt("where", x, y).Boolean : fallback?.Invoke(x, y) ?? true;

    /// <summary>The definition a reference at <paramref name="fieldPath"/> in the generator names.</summary>
    public abstract IDefinition Reference(string fieldPath);
}
