using System.Text.Json.Nodes;
using RustyTales.Kernel.Expressions;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Core.Domains;

/// <summary>
/// The script tier's own domain: the <c>scripts</c> save section, where
/// module scripts keep their state and timers, and the clock step that fires
/// due timers. Hooks and events belong to the domains that register them.
/// </summary>
public sealed class ScriptsDomain : ITalesDomain
{
    public string Id => "scripts";

    public string Description => "Module scripts (TypeScript compiled to JavaScript): their saved state and kernel-clock timers.";

    public void Register(DomainRegistration domain)
    {
        domain.StateSection(ScriptsSection.Instance);
        domain.Fact("script_said", "A line a module's script said with say(text).");
        domain.Fact("script_failed", "A module's script call failed (threw, ran past its statement budget, or gave the wrong type); nothing it did applied.");
        domain.Fact("script_refused", "The game refused an operation a module's script asked for (an actor busy or down, an unknown event); the rest of what it did stands.");
        domain.ProjectionSlice(new ProjectionSlice("scripts", Project));
        domain.ClockStep(new ClockStep(ClockPhase.Events, "scripts.timers", (context, tick) => context.Scripts?.RunTimers(context, tick.EndMs)));
    }

    /// <summary>Each module's script state, by module, for the panels that read it (source "scripts").</summary>
    private static JsonNode? Project(DomainContext context)
    {
        if (context.Scripts is not ScriptSet scripts || scripts.Modules.Count == 0)
        {
            return null;
        }

        JsonObject modules = [];
        foreach (ModuleScriptsLoaded module in scripts.Modules)
        {
            JsonObject fields = [];
            foreach ((string name, Value _) in module.Declared.State)
            {
                Value value = ScriptSet.Field(context, module, name);
                fields[name] = value.Type switch
                {
                    ExprType.Number => JsonValue.Create(value.Number),
                    ExprType.Boolean => JsonValue.Create(value.Boolean),
                    _ => JsonValue.Create(value.Text),
                };
            }

            modules[module.Id] = fields;
        }

        return modules;
    }
}
