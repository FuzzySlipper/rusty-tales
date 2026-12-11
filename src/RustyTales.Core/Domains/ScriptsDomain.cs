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
        domain.ClockStep(new ClockStep(ClockPhase.Events, "scripts.timers", (context, tick) => context.Scripts?.RunTimers(context, tick.EndMs)));
    }
}
