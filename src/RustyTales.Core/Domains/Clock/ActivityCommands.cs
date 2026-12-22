using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Scripts;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>Something asked for the player: an activity or a wait stopped partway, or it had ended when the request was answered.</summary>
/// <param name="Activity">"travel", "train" or "wait", or null when nothing was cut short.</param>
/// <param name="Name">What stopped, to start a clause: "The journey to Mist Isle".</param>
/// <param name="GameMs">How much of the time passed, in calendar milliseconds.</param>
/// <param name="LeftGameMs">How much was left; 0 when nothing was cut short.</param>
/// <param name="CanContinue">Whether <c>continue</c> goes on with it.</param>
public sealed record InterruptedFact(string? Activity, string Name, string Reason, long GameMs, long LeftGameMs, string Passed, string Left, bool CanContinue) : PlayFact
{
    public override string Kind => "interrupted";

    public override string Describe() =>
        LeftGameMs == 0
            ? Reason
            : $"{Reason} {Name} stops after {Passed}, with {Left} left.{(CanContinue ? " `continue` goes on with it, and `abandon` gives it up." : "")}";

    public override (string Key, object Value)? Details => ("interrupted", new
    {
        activity = Activity,
        reason = Reason,
        game_ms = GameMs,
        left_game_ms = LeftGameMs,
        can_continue = CanContinue,
    });
}

/// <summary>What stops time partway for the player, and how the party goes on afterwards: registered with <see cref="ClockDomain"/>.</summary>
internal static class ActivityCommands
{
    public static DefinitionType InterruptOp { get; } = new(
        "interrupt",
        "Asks for the player. `wait`, rest, and travel and training that allow it (interrupted_at, interruptible) stop once everything due at this moment has run. Time that can't be interrupted passes to its end first: advance_time, the other journeys and lessons, an exploration turn, and a fight. The reason is then told and the event runs. From a group, use group.request.",
        [
            new("reason", new TextKind(), true, "What happened, as a sentence for the player."),
            new("event", new ReferenceKind("event"), false, "Event run once the time has stopped."),
        ],
        """{ "op": "interrupt", "reason": "A rider catches up with you.", "event": "rider_arrives" }""");

    public static void Register(DomainRegistration domain)
    {
        domain.ScriptOperation(new ScriptOperation(InterruptOp, ApplyInterrupt));
        domain.Command(new ContinueCommand());
        domain.Command(new AbandonCommand());
        domain.Fact("interrupted", "Something asked for the player: what stopped, why, how much time passed, how much was left, and whether `continue` goes on with it.");
        domain.ProjectionSlice(new ProjectionSlice(
            "activity",
            Project,
            "{ readonly kind: string; readonly name: string; readonly left_game_ms: number; readonly suspended: boolean; readonly area: string } | null"));
    }

    private static void ApplyInterrupt(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Definition? evt = null;
        if (json.OptionalText("event") is string id)
        {
            evt = campaign.Rules.Find(DefinitionTypes.Event, id, out string? problem) ?? throw new ScriptValueException(problem ?? $"interrupt names event \"{id}\", which isn't loaded.");
        }

        string reason = json.GetProperty("reason").GetString()!;
        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new ScriptValueException("interrupt needs a reason for the player");
        }

        campaign.Runner.Interrupt(reason, evt);
    }

    /// <summary>The activity under way (its time paused or stopped), or the interrupted one, or null.</summary>
    private static JsonNode? Project(DomainContext context)
    {
        CampaignTime time = CampaignContext.Of(context).Campaign.Time;
        if (time.Owed.FirstOrDefault(owed => (owed.Jump?.Activity ?? owed.Next) is not null) is OwedTime left)
        {
            return Of((left.Jump?.Activity ?? left.Next)!, left.GameMs, suspended: false, CampaignContext.Of(context).Campaign.Area);
        }

        return time.Suspended is SuspendedActivity stopped ? Of(stopped.Activity, stopped.LeftGameMs, suspended: true, stopped.Area) : null;
    }

    private static JsonObject Of(Activity activity, decimal leftGameMs, bool suspended, Definition area) => new()
    {
        ["kind"] = activity.Kind,
        ["name"] = activity.Name,
        ["left_game_ms"] = checked((long)decimal.Ceiling(leftGameMs)),
        ["suspended"] = suspended,
        ["area"] = area.QualifiedId,
    };

    private abstract class ActivityCommand(string verb, string description) : Command<string>
    {
        public override string Verb => verb;

        public override IReadOnlyList<string> Syntax => [verb];

        public override string Description => description;

        // The time that passes is the activity's own, and giving one up takes none.
        public override bool CostsTime(IReadOnlyList<string> words) => false;

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out string payload)
        {
            payload = verb;
            return words.Count == 1 && words[0].Equals(verb, StringComparison.OrdinalIgnoreCase);
        }
    }

    private sealed class ContinueCommand() : ActivityCommand("continue", "Goes on with the journey or lesson that was interrupted, for the time it had left and at no further cost. Only from where it stopped.")
    {
        public override string? Refusal(DomainContext context, string payload) =>
            CampaignContext.Of(context).Runner.ContinueRefusal();

        public override void Run(DomainContext context, string payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.ContinueActivity(campaign.Dice, campaign.FactSink);
        }
    }

    private sealed class AbandonCommand() : ActivityCommand("abandon", "Gives up the journey or lesson that was interrupted. What was paid for it is spent.")
    {
        public override string? Refusal(DomainContext context, string payload) =>
            CampaignContext.Of(context).Campaign.Time.Suspended is null ? "nothing was interrupted, so there is nothing to abandon." : null;

        public override void Run(DomainContext context, string payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.AbandonActivity(campaign.FactSink);
        }
    }
}
