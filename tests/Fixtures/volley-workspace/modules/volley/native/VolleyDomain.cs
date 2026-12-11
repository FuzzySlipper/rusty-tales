using System.Text.Json.Nodes;
using RustyTales.Kernel.Definitions;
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
        domain.ProjectionSlice(new ProjectionSlice("volley", context =>
        {
            DrillState state = context.State.Get(Drill);
            JsonObject loaded = [];
            foreach ((string firearm, int steps) in state.Steps.OrderBy(entry => entry.Key, StringComparer.Ordinal))
            {
                loaded[firearm] = steps;
            }

            return new JsonObject { ["loaded"] = loaded, ["shots"] = state.Shots };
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
