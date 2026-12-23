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
    /// Whether this fact is internal bookkeeping (script state, character data, claims,
    /// or silent/out-of-sight character changes) that belongs in traces and verbose output
    /// rather than ordinary player-facing text (#12221).
    /// </summary>
    public virtual bool TraceOnly => false;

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

/// <summary>Plain narration, with optional stable message ID and page-wait metadata for canonical traces and oracle parity.</summary>
public sealed record TextFact(string Text, string? MessageId = null, bool PageWait = false) : PlayFact
{
    public override string Kind => "text";

    public override string Describe() => Text;

    public override (string Key, object Value)? Details =>
        MessageId is null && !PageWait
            ? null
            : ("message", new { id = MessageId, page_wait = PageWait });
}
