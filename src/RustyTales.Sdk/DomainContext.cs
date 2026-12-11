using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Sdk;

/// <summary>
/// What a domain's command, clock step, kind or projection slice works with:
/// the domain state of the running game, the loaded definitions, the dice for
/// this step and the facts it reports. A host passes its own subclass (the RPG passes one that also
/// carries the campaign), so domains written for that host can reach it.
/// </summary>
public class DomainContext(DomainState state, IDefinitionLookup definitions, DiceRoller? dice, List<PlayFact> facts)
{
    private readonly List<PlayFact> _facts = facts;

    public DomainState State => state;

    /// <summary>The loaded module set's definitions.</summary>
    public IDefinitionLookup Definitions => definitions;

    /// <summary>The dice for this step, drawn from the step's own keyed scope.</summary>
    /// <exception cref="InvalidOperationException">The context is a projection, which never rolls.</exception>
    public DiceRoller Dice => dice ?? throw new InvalidOperationException("A projection reads state; it never rolls dice.");

    /// <summary>The facts reported so far in this step.</summary>
    public IReadOnlyList<PlayFact> Facts => _facts;

    /// <summary>The facts list itself, for a host passing it on to its own code.</summary>
    protected List<PlayFact> FactList => _facts;

    /// <summary>Reports a fact: transcripts, logs, audio and presentation read it.</summary>
    public void Emit(PlayFact fact) => _facts.Add(fact);
}
