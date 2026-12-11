using System.Globalization;
using RustyTales.Kernel.Random;

namespace RustyTales.Kernel.Facts;

/// <summary>Something that happened in play, recorded after it took effect.</summary>
public abstract record PlayFact
{
    public IReadOnlyList<DiceRoll> Rolls { get; init; } = [];

    public abstract string Kind { get; }

    public abstract string Describe();

    /// <summary>
    /// The fact's own fields for JSON output (<c>tales play --json</c>, live
    /// debug), under <c>Key</c>; null for a fact with nothing beyond its text.
    /// </summary>
    public virtual (string Key, object Value)? Details => null;

    protected static string N(decimal value) => value.ToString("0.############", CultureInfo.InvariantCulture);
}

/// <summary>A command that was refused, and why; nothing changed.</summary>
public sealed record RefusedFact(string Reason) : PlayFact
{
    public override string Kind => "refused";

    public override string Describe() => $"Can't: {Reason}";
}

/// <summary>Plain narration.</summary>
public sealed record TextFact(string Text) : PlayFact
{
    public override string Kind => "text";

    public override string Describe() => Text;
}
