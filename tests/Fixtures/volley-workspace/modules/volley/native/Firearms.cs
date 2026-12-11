using RustyTales.Kernel.Expressions;
using System.Text.Json;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Facts;
using RustyTales.Sdk;

namespace Volley.Native;

/// <summary>Reads a firearm definition.</summary>
public static class Firearms
{
    public static string Name(IDefinition firearm) => DefinitionJson.Text(firearm, "name")!;

    public static IReadOnlyList<string> Steps(IDefinition firearm)
    {
        return firearm.Json.TryGetProperty("drill", out JsonElement drill)
            ? drill.EnumerateArray().Select(step => step.GetString()!).ToList()
            : [];
    }

    public static decimal Misfire(IDefinition firearm)
    {
        return firearm.Json.TryGetProperty("misfire", out JsonElement misfire) ? misfire.GetDecimal() : 0m;
    }
}

/// <summary><c>load &lt;firearm&gt;</c>: one step of the firearm's drill.</summary>
internal sealed class LoadCommand : Command<IDefinition?>
{
    public override string Verb => "load";

    public override IReadOnlyList<string> Syntax => ["load <firearm>"];

    public override string Description => "Takes a firearm (module:id) through its next loading step.";

    public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out IDefinition? payload)
    {
        payload = null;
        if (words.Count != 2)
        {
            return false;
        }

        payload = context.Definitions.Find("firearm", words[1]);
        return true;
    }

    public override string? Refusal(DomainContext context, IDefinition? firearm)
    {
        if (firearm is null)
        {
            return "there is no such firearm; name one as module:id.";
        }

        int done = context.State.Get(VolleyDomain.Drill).StepsOf(firearm.QualifiedId);
        return done >= Firearms.Steps(firearm).Count ? $"the {Firearms.Name(firearm)} is loaded already; fire it." : null;
    }

    public override void Run(DomainContext context, IDefinition? firearm)
    {
        DrillState state = context.State.Get(VolleyDomain.Drill);
        IReadOnlyList<string> steps = Firearms.Steps(firearm!);
        int done = state.StepsOf(firearm!.QualifiedId) + 1;
        state.Steps[firearm.QualifiedId] = done;
        context.Emit(new DrillStepFact(firearm.QualifiedId, Firearms.Name(firearm), steps[done - 1], done, steps.Count));
    }
}

/// <summary><c>fire &lt;firearm&gt;</c>: fires a loaded firearm, which may misfire.</summary>
internal sealed class FireCommand : Command<IDefinition?>
{
    public override string Verb => "fire";

    public override IReadOnlyList<string> Syntax => ["fire <firearm>"];

    public override string Description => "Fires a loaded firearm (module:id); its misfire chance is rolled.";

    public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out IDefinition? payload)
    {
        payload = null;
        if (words.Count != 2)
        {
            return false;
        }

        payload = context.Definitions.Find("firearm", words[1]);
        return true;
    }

    public override string? Refusal(DomainContext context, IDefinition? firearm)
    {
        if (firearm is null)
        {
            return "there is no such firearm; name one as module:id.";
        }

        int done = context.State.Get(VolleyDomain.Drill).StepsOf(firearm.QualifiedId);
        int needed = Firearms.Steps(firearm).Count;
        return done < needed ? $"the {Firearms.Name(firearm)} isn't loaded: {needed - done} drill step(s) to go." : null;
    }

    public override void Run(DomainContext context, IDefinition? firearm)
    {
        DrillState state = context.State.Get(VolleyDomain.Drill);
        state.Steps.Remove(firearm!.QualifiedId);
        // A module's script may decide the misfire (hook volley.misfires);
        // without one, the firearm's own chance is rolled.
        Value? decided = context.Decide(
            VolleyDomain.Misfires.Name,
            ("firearm", Value.Of(firearm.QualifiedId)),
            ("chance", Value.Of(Firearms.Misfire(firearm))),
            ("shots", Value.Of(state.Shots)));
        bool misfired = decided?.Boolean ?? context.Dice.Chance(Firearms.Misfire(firearm));
        if (!misfired)
        {
            state.Shots++;
        }

        context.Emit(new VolleyFiredFact(firearm.QualifiedId, Firearms.Name(firearm), misfired, state.Shots));
        context.Raise(
            VolleyDomain.Fired.Name,
            ("firearm", Value.Of(firearm.QualifiedId)),
            ("misfired", Value.Of(misfired)),
            ("shots", Value.Of(state.Shots)));
    }
}

public sealed record DrillStepFact(string Firearm, string Name, string Step, int Done, int Of) : PlayFact
{
    public override string Kind => "drill_step";

    public override (string Key, object Value)? Details => ("drill", new { firearm = Firearm, step = Step, done = Done, of = Of });

    public override string Describe() => $"{Name}: {Step} ({Done}/{Of}).";
}

/// <summary>A firearm's loading drill was cleared, with the steps it had done.</summary>
public sealed record VolleyUnloadedFact(string Firearm, string Name, int Steps) : PlayFact
{
    public override string Kind => "volley_unloaded";

    public override (string Key, object Value)? Details => ("volley", new { firearm = Firearm, unloaded_steps = Steps });

    public override string Describe() => $"The {Name}'s drill starts over ({Steps} step(s) undone).";
}

public sealed record VolleyFiredFact(string Firearm, string Name, bool Misfired, int Shots) : PlayFact
{
    public override string Kind => "volley_fired";

    public override (string Key, object Value)? Details => ("volley", new { firearm = Firearm, misfired = Misfired, shots = Shots });

    public override string Describe() => Misfired ? $"The {Name} flashes in the pan: a misfire." : $"The {Name} fires. Shots so far: {Shots}.";
}
