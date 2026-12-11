using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Sdk;

/// <summary>
/// What a domain's command, clock step, kind or projection slice works with:
/// the domain state of the running game, the loaded definitions, the dice for
/// this step and the facts it reports. A host passes its own subclass (the RPG passes one that also
/// carries the campaign), so domains written for that host can reach it.
/// </summary>
public class DomainContext(DomainState state, IDefinitionLookup definitions, DiceRoller? dice, List<PlayFact> facts, ScriptSet? scripts = null)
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

    /// <summary>The loaded modules' scripts, or null where the host runs none (a projection).</summary>
    public ScriptSet? Scripts => scripts;

    /// <summary>The game time now, in milliseconds: when a script's <c>after(ms, ...)</c> counts from.</summary>
    public virtual long NowMs => 0;

    /// <summary>
    /// Asks the loaded scripts to make the decision <paramref name="hook"/>
    /// names (a <see cref="ScriptHook"/> the domain registered) and returns
    /// their answer, or null when no module answers it, or its script failed
    /// (a fact says so): the domain then decides by its own rule.
    /// </summary>
    public Value? Decide(string hook, params (string Name, Value Value)[] input) => scripts?.Decide(this, hook, input);

    /// <summary>Announces <paramref name="scriptEvent"/> (a <see cref="ScriptEvent"/> the domain registered) to every loaded script handling it.</summary>
    public void Raise(string scriptEvent, params (string Name, Value Value)[] fields) => scripts?.Raise(this, scriptEvent, fields);
}
