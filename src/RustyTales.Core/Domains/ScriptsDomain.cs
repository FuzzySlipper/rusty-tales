using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Scripts;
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
        domain.Fact("script_refused", "The game refused an operation or exported action a module's script asked for (an actor busy or down, an unknown event); the rest of what it did stands.");
        domain.Fact("script_action", "A module's script queued an exported cross-module action with action(\"module:name\", args); the action's own facts follow.");
        domain.Fact("script_timer_cancelled", "A module's script cancelled pending timer(s) matching a tag via cancel_timer(tag).");
        domain.Fact("behavior_state", "An attached module behavior set one of its per-instance state fields with self.set(field, value).");
        domain.Fact("behavior_timer", "An attached module behavior set (self.after), fired, or cancelled (self.cancel_timer) one of its per-instance timers.");
        domain.Fact("behavior_owner", "An owner's attached behavior state and pending timers were cleared (it was destroyed) or moved (it was carried to another area).");
        domain.Fact("script_view", "Raw projected JSON returned by a module's pure project() view when inspected via `view <name>`.");
        domain.ProjectionSlice(new ProjectionSlice("scripts", Project));
        domain.ProjectionSlice(new ProjectionSlice("views", ProjectViews));
        domain.ClockWork(new ClockWork(
            "scripts.timers",
            ClockPhase.Events,
            context => context.Scripts?.NextTimerMs(context) is long at ? new ClockDeadline(ClockTimeBasis.Simulation, at) : null,
            context => context.Scripts?.RunTimers(context, context.NowMs, CampaignContext.Of(context).Runner.Separate)));
    }

    /// <summary>Evaluates every module's registered <c>project()</c> views, keyed by <c>module:view</c>, for panels (<c>"source": "view:&lt;name&gt;"</c>).</summary>
    private static JsonNode? ProjectViews(DomainContext context)
    {
        return context.Scripts?.ProjectAllViews(context);
    }

    /// <summary>Each module's non-private script state, by module, for the panels that read it (source "scripts").</summary>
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
            foreach (ScriptStateField field in module.Declared.State)
            {
                if (field.Private)
                {
                    continue;
                }

                JsonElement value = ScriptSet.Field(context, module, field.Name);
                fields[field.Name] = ScriptSchema.ToJsonNode(value);
            }

            modules[module.Id] = fields;
        }

        return modules;
    }
}
