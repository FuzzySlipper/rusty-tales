using System.Text.Json.Nodes;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Sdk;
using RustyTales.Sdk.Presentation;
using Volley.Native.Procgen;

namespace Volley.Native;

/// <summary>
/// Musket drill, laid out the way a consumer such as Rusty Rifles lays out
/// its own domain: firearms are definitions, how far each is through its
/// loading drill is a save section, <c>load</c> and <c>fire</c> are text
/// commands, the trench field is a generator step, and the front rank is a
/// figure renderer kind the Game draws (native/game/).
/// </summary>
public sealed class VolleyDomain : ITalesDomain
{
    public static DrillSection Drill { get; } = new();

    public static DefinitionType Firearm { get; } = new(
        "firearm",
        "A muzzle-loaded firearm: the drill steps that load it, and how often a shot misfires.",
        [
            new("name", new TextKind(), true, "What the firearm is called."),
            new("drill", new ListKind(new TextKind()), true, "The loading steps in order, each one `load` command."),
            new("misfire", new NumberKind(), false, "The chance from 0 to 1 that a loaded shot misfires; 0 without it."),
        ],
        """{ "type": "firearm", "id": "musket", "name": "Musket", "drill": ["bite the cartridge", "prime the pan", "ram the ball"], "misfire": 0.25 }""");

    /// <summary>Whether a shot misfires: a module's script or another domain may decide in the dice's place.</summary>
    public static HookPoint<MisfireQuery, MisfireAnswer> Misfires { get; } = new(
        "volley.misfires",
        "Whether a loaded firearm misfires as it fires; without another answer, its misfire chance is rolled.",
        [
            new("firearm", ExprType.Text, "The firearm firing (module:id).", "firearm"),
            new("chance", ExprType.Number, "Its misfire chance, 0 to 1."),
            new("shots", ExprType.Number, "Shots fired so far, before this one."),
        ],
        query => [("firearm", ScriptArg.Of(query.Firearm)), ("chance", ScriptArg.Of(query.Chance)), ("shots", ScriptArg.Of(query.Shots))],
        ExprType.Boolean,
        answer => new MisfireAnswer(answer!.Value.Boolean));

    /// <summary>Raised after every shot, misfire or not.</summary>
    public static EventPoint<VolleyFired> Fired { get; } = new(
        "volley.fired",
        "A loaded firearm fired or misfired.",
        [
            new("firearm", ExprType.Text, "The firearm (module:id).", "firearm"),
            new("misfired", ExprType.Boolean, "Whether it misfired."),
            new("shots", ExprType.Number, "Shots fired so far, this one included."),
        ],
        fired => [("firearm", ScriptArg.Of(fired.Firearm)), ("misfired", ScriptArg.Of(fired.Misfired)), ("shots", ScriptArg.Of(fired.Shots))]);

    /// <summary><c>{ "op": "volley_unload", "firearm": "volley:musket" }</c>: clears a firearm's drill, so it must be loaded again from the first step.</summary>
    public static DefinitionType Unload { get; } = new(
        "volley_unload",
        "Clears a firearm's loading drill: it must be loaded again from the first step.",
        [
            new("firearm", new ReferenceKind("firearm"), true, "The firearm to unload (module:id)."),
        ],
        """{ "op": "volley_unload", "firearm": "volley:musket" }""");

    public string Id => "volley";

    public string Description => "Musket drill: firearms, their loading drill, volleys, trench fields and the front rank.";

    public void Register(DomainRegistration domain)
    {
        domain.DefinitionType(Firearm);
        domain.ReadCheck("firearm", null, "firearm.misfire", (firearm, report) =>
        {
            decimal misfire = Firearms.Misfire(firearm);
            if (misfire < 0 || misfire > 1)
            {
                report("$.misfire", "misfire is a chance from 0 to 1.");
            }

            if (Firearms.Steps(firearm).Count == 0)
            {
                report("$.drill", "A firearm needs at least one drill step.");
            }
        });
        domain.StateSection(Drill);
        domain.Command(new LoadCommand());
        domain.Command(new FireCommand());
        domain.Fact("drill_step", "A firearm went through one loading step.");
        domain.Fact("volley_fired", "A loaded firearm fired, or misfired.");
        domain.Fact("volley_unloaded", "A firearm's loading drill was cleared (the volley_unload operation).");
        domain.ProjectionSlice(new ProjectionSlice("volley", context =>
        {
            DrillState state = context.State.Get(Drill);
            JsonObject loaded = [];
            JsonArray drill = [];
            foreach ((string firearm, int steps) in state.Steps.OrderBy(entry => entry.Key, StringComparer.Ordinal))
            {
                loaded[firearm] = steps;
                drill.Add((JsonNode)new JsonObject { ["firearm"] = firearm, ["steps"] = steps });
            }

            return new JsonObject { ["loaded"] = loaded, ["drill"] = drill, ["shots"] = state.Shots };
        }));
        domain.HookPoint(Misfires);
        domain.Hook(Misfires, "volley.misfires.dice", "The firearm's own rule: its misfire chance is rolled.", (context, query) => new MisfireAnswer(context.Dice.Chance(query.Chance)));
        domain.EventPoint(Fired);
        domain.ScriptOperation(new ScriptOperation(Unload, (context, json) =>
        {
            string firearm = json.GetProperty("firearm").GetString()!;
            int steps = context.State.Get(Drill).StepsOf(firearm);
            context.State.Get(Drill).Steps.Remove(firearm);
            context.Emit(new VolleyUnloadedFact(firearm, context.Definitions.Find(Firearm.Name, firearm) is IDefinition known ? Firearms.Name(known) : firearm, steps));
        }));
        domain.ScriptRoot(new ScriptRoot(
            "volley",
            "The drill: volley.shots, and volley.steps.<module:id> for each firearm's loading steps done.",
            ["shots", "steps.<firearm>"],
            (context, member) =>
            {
                DrillState state = context.State.Get(Drill);
                if (member == "shots")
                {
                    return Value.Of(state.Shots);
                }

                return member.StartsWith("steps.", StringComparison.Ordinal) ? Value.Of(state.StepsOf(member["steps.".Length..])) : null;
            }));
        domain.GeneratorStep(new GeneratorStep(TrenchStep.Shape, TrenchStep.Run));
        domain.RendererKind(new RendererKind(Ranks.Kind, RendererSubject.Figure, "A front rank: one figure drawn as a shoulder-to-shoulder rank of musketeers."));
    }
}

/// <summary>The figure kind the Game draws a rank with (see native/game/).</summary>
public static class Ranks
{
    public const string Kind = "volley_rank";
}

/// <summary><paramref name="Firearm"/> (module:id), with misfire <paramref name="Chance"/>, fires after <paramref name="Shots"/> shots.</summary>
public sealed record MisfireQuery(string Firearm, decimal Chance, int Shots);

public sealed record MisfireAnswer(bool Misfires);

/// <summary><paramref name="Firearm"/> fired, or <paramref name="Misfired"/>; <paramref name="Shots"/> counts this one.</summary>
public sealed record VolleyFired(string Firearm, bool Misfired, int Shots);
