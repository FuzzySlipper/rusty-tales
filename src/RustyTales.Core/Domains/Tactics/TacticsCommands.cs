using RustyTales.Core.Campaigns;
using RustyTales.Kernel.Facts;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains.Tactics;

/// <summary>
/// The tactics domain's text commands. They take their words only in an area
/// with tactics (elsewhere the plain movement verbs stay the campaign's own);
/// the plain verbs need a party body there. A motion starts at the command's
/// step boundary and commits when its time is up.
/// </summary>
internal static class TacticsCommands
{
    public static IReadOnlyList<ICommand> All { get; } =
    [
        .. new[] { "forward", "back", "left", "right", "around", "north", "east", "south", "west", "strafe" }.Select(verb => (ICommand)new PlainVerb(verb)),
        new BodyVerb("step", "step [body] <forward|back|left|right|north|east|south|west>", "Starts a timed step of a body (the party's by default); left and right strafe."),
        new BodyVerb("dodge", "dodge [body] <forward|back|left|right|north|east|south|west>", "Starts a quick dodge of a body that can dodge; it keeps its facing."),
        new BodyVerb("turn", "turn [body] <left|right|around>", "Starts a timed turn of a body."),
        new BodiesCommand(),
    ];

    /// <summary>An order to one body: a motion and its direction word.</summary>
    internal sealed record Order(string Motion, string? Body, string Direction);

    private static TacticalWorld? World(DomainContext context) => TacticalWorld.Open(CampaignContext.Of(context), CampaignContext.Of(context).Campaign.Clock.ElapsedMs);

    private static bool HasTactics(DomainContext context) =>
        TacticsArea.Find(context.Definitions, CampaignContext.Of(context).Campaign.Area.QualifiedId) is not null;

    private static string? RealTimeRefusal(DomainContext context) =>
        CampaignContext.Of(context).Runner.EvaluateClock().IsRealTime ? null : "tactical movement needs the area's clock in real time.";

    private static string? Refusal(DomainContext context, Order order)
    {
        if (RealTimeRefusal(context) is string clock)
        {
            return clock;
        }

        TacticsArea setup = TacticsArea.Find(context.Definitions, CampaignContext.Of(context).Campaign.Area.QualifiedId)!;
        BodyPlacement? placement = order.Body is null ? setup.Party : setup.Placement(order.Body);
        if (placement is null)
        {
            return order.Body is null
                ? "this area has no party body; name the body: " + string.Join(", ", setup.Placements.Where(p => p.Player).Select(p => p.Id)) + "."
                : $"there is no body '{order.Body}' here.";
        }

        if (!placement.Player)
        {
            return $"{placement.Name} isn't yours to move.";
        }

        return null;
    }

    private static void Run(DomainContext context, Order order)
    {
        TacticalWorld world = World(context)!;
        BodyPlacement placement = order.Body is null ? world.Setup.Party! : world.Setup.Placement(order.Body)!;
        if (world.Body(placement.Id) is not TacticalBody body)
        {
            context.Emit(new RefusedFact($"{placement.Name} isn't in this area."));
            return;
        }

        string? why;
        if (order.Motion == "turn")
        {
            why = world.StartTurn(body, order.Direction switch { "left" => -1, "right" => 1, _ => 2 });
        }
        else
        {
            Facing direction = order.Direction switch
            {
                "forward" => body.Facing,
                "back" => Facings.Turn(body.Facing, 2),
                "left" => Facings.Turn(body.Facing, -1),
                "right" => Facings.Turn(body.Facing, 1),
                _ => Enum.Parse<Facing>(order.Direction, ignoreCase: true),
            };
            why = world.StartStep(body, direction, order.Motion, body.Facing);
        }

        if (why is not null)
        {
            context.Emit(new RefusedFact(why));
        }
    }

    /// <summary>
    /// <c>forward</c>, <c>back</c>, <c>left</c>, <c>right</c>, <c>around</c>, the four
    /// compass steps and <c>strafe left|right</c>, for the party body.
    /// </summary>
    private sealed class PlainVerb(string verb) : Command<Order>
    {
        private static readonly string[] Steps = ["forward", "back", "north", "east", "south", "west"];

        public override string Verb => verb;

        public override IReadOnlyList<string> Syntax => [verb == "strafe" ? "strafe <left|right>" : verb];

        public override string Description => verb switch
        {
            "forward" or "back" => $"In a tactical area, starts the party body's timed step {verb}.",
            "left" or "right" or "around" => $"In a tactical area, starts the party body's timed turn {verb}.",
            "strafe" => "In a tactical area, starts the party body's timed sidestep, keeping its facing.",
            _ => $"In a tactical area, starts the party body's timed step {verb} without turning.",
        };

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out Order payload)
        {
            payload = new Order("", null, "");
            string verb = words.Count == 0 ? "" : words[0].ToLowerInvariant();
            if (words.Count == 1 && Steps.Contains(verb))
            {
                payload = new Order("step", null, verb);
            }
            else if (words.Count == 1 && verb is "left" or "right" or "around")
            {
                payload = new Order("turn", null, verb);
            }
            else if (words.Count == 2 && verb == "strafe" && words[1].ToLowerInvariant() is "left" or "right")
            {
                payload = new Order("step", null, words[1].ToLowerInvariant());
            }
            else
            {
                return false;
            }

            return HasTactics(context) && TacticsArea.Find(context.Definitions, CampaignContext.Of(context).Campaign.Area.QualifiedId)!.Party is not null;
        }

        public override string? Refusal(DomainContext context, Order payload) => TacticsCommands.Refusal(context, payload);

        public override void Run(DomainContext context, Order payload) => TacticsCommands.Run(context, payload);
    }

    /// <summary><c>step</c>, <c>dodge</c> and <c>turn</c>, naming a body or the party body by default.</summary>
    private sealed class BodyVerb(string verb, string syntax, string description) : Command<Order>
    {
        private static readonly string[] StepWords = ["forward", "back", "left", "right", "north", "east", "south", "west"];

        private static readonly string[] TurnWords = ["left", "right", "around"];

        public override string Verb => verb;

        public override IReadOnlyList<string> Syntax => [syntax];

        public override string Description => description;

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out Order payload)
        {
            payload = new Order(verb, null, "");
            if (words.Count is not (2 or 3) || !words[0].Equals(verb, StringComparison.OrdinalIgnoreCase) || !HasTactics(context))
            {
                return false;
            }

            string direction = words[^1].ToLowerInvariant();
            if (!(verb == "turn" ? TurnWords : StepWords).Contains(direction))
            {
                return false;
            }

            payload = new Order(verb, words.Count == 3 ? words[1] : null, direction);
            return true;
        }

        public override string? Refusal(DomainContext context, Order payload) => TacticsCommands.Refusal(context, payload);

        public override void Run(DomainContext context, Order payload) => TacticsCommands.Run(context, payload);
    }

    /// <summary><c>bodies</c>: where every body of the area stands and what it is doing.</summary>
    private sealed class BodiesCommand : Command<bool>
    {
        public override string Verb => "bodies";

        public override IReadOnlyList<string> Syntax => ["bodies"];

        public override string Description => "Lists the area's bodies: cell, facing, slots, and whether each is ready or in a motion until when.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out bool payload)
        {
            payload = true;
            return words.Count == 1 && words[0].Equals("bodies", StringComparison.OrdinalIgnoreCase) && HasTactics(context);
        }

        public override void Run(DomainContext context, bool payload)
        {
            TacticalWorld world = World(context)!;
            context.Emit(new BodiesFact(
                world.Setup.Area.QualifiedId,
                world.NowMs,
                world.Bodies.Select(body => new BodiesFact.Entry(body.Id, world.PlacementOf(body).Name, body.Pose, body.Motion?.Kind, body.Destination, body.Motion?.EndMs)).ToList()));
        }
    }
}
