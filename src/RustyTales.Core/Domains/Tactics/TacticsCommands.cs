using RustyTales.Core.Campaigns;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Facts;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains.Tactics;

/// <summary>
/// The tactics domain's text commands. They take their words only in an area
/// with tactics (elsewhere the plain movement verbs stay the campaign's own);
/// the plain verbs need a party body there. A motion starts at the command's
/// step boundary and commits when its time is up.
/// </summary>
internal static partial class TacticsCommands
{
    public static IReadOnlyList<ICommand> All { get; } =
    [
        .. new[] { "forward", "back", "left", "right", "around", "north", "east", "south", "west", "strafe" }.Select(verb => (ICommand)new PlainVerb(verb)),
        new BodyVerb("step", "step [body] <forward|back|left|right|north|east|south|west>", "Starts a timed step of a body (the party's by default); left and right strafe."),
        new BodyVerb("dodge", "dodge [body] <forward|back|left|right|north|east|south|west>", "Starts a quick dodge of a body that can dodge; it keeps its facing."),
        new BodyVerb("turn", "turn [body] <left|right|around>", "Starts a timed turn of a body."),
        new BodiesCommand(),
        new ActCommand(),
        new InterruptCommand(),
        new ReadyCommand(),
    ];

    /// <summary>An order to one body: a motion and its direction word.</summary>
    internal sealed record Order(string Motion, string? Body, string Direction);

    private static TacticalWorld? World(DomainContext context) => TacticalWorld.Open(CampaignContext.Of(context), CampaignContext.Of(context).Campaign.Clock.ElapsedMs);

    private static bool HasTactics(DomainContext context) =>
        TacticsArea.Find(context.Definitions, CampaignContext.Of(context).Campaign.Area.QualifiedId) is not null;

    private static string? RealTimeRefusal(DomainContext context) =>
        CampaignContext.Of(context).Runner.EvaluateClock().RunsClock ? null : "tactical movement needs the area's clock in real time or stepped.";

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

    /// <summary>
    /// The actor <paramref name="word"/> names: a party member by number or name, or a body
    /// by ID; with no word, the only actor the player may order. Returns why none when
    /// there is no such actor (or, with <paramref name="ordered"/>, the player may not order it).
    /// </summary>
    private static (TacticalWorld.Actor? Actor, string? Why) FindActor(TacticalWorld world, string? word, bool ordered)
    {
        List<TacticalWorld.Actor> actors = world.Bodies.SelectMany(world.ActorsOf).ToList();
        List<TacticalWorld.Actor> orderable = actors.Where(actor => world.PlacementOf(actor.Body).Player).ToList();
        if (word is null)
        {
            return orderable.Count == 1
                ? (orderable[0], null)
                : (null, "name who acts: " + string.Join(", ", orderable.Select(actor => actor.Member is null ? actor.Id : actor.Name)) + ".");
        }

        List<TacticalWorld.Actor> members = actors.Where(actor => actor.Member is not null).ToList();
        TacticalWorld.Actor? found = int.TryParse(word, out int number)
            ? (number >= 1 && number <= members.Count ? members[number - 1] : null)
            : members.FirstOrDefault(actor => actor.Name.Equals(word, StringComparison.OrdinalIgnoreCase))
                ?? actors.FirstOrDefault(actor => actor.Member is null && actor.Id.Equals(word, StringComparison.OrdinalIgnoreCase));
        if (found is null)
        {
            return (null, $"there is no one here called '{word}'.");
        }

        if (ordered && !world.PlacementOf(found.Body).Player)
        {
            return (null, $"{found.Name} isn't yours to order.");
        }

        return (found, null);
    }

    /// <summary>The timed action <paramref name="word"/> names (its ID, with or without the module), if any body in the area lists it.</summary>
    private static TimedAction? FindAction(DomainContext context, IEnumerable<IDefinition> bodies, string word)
    {
        foreach (IDefinition body in bodies)
        {
            foreach (TimedAction action in TimedAction.Of(context.Definitions, body))
            {
                if (action.Definition.Id.Equals(word, StringComparison.OrdinalIgnoreCase) || action.Id.Equals(word, StringComparison.OrdinalIgnoreCase))
                {
                    return action;
                }
            }
        }

        return null;
    }

    /// <summary><c>act &lt;action&gt; [actor]</c>: starts a timed action.</summary>
    private sealed class ActCommand : Command<(string Action, string? Actor, string? At)>
    {
        public override string Verb => "act";

        public override IReadOnlyList<string> Syntax => ["act <action> [actor] [at <body>]"];

        public override string Description => "In a tactical area, starts a timed action of an actor: a party member by number or name, or a body by ID (needed when more than one may act). It runs windup, commit, effect and recovery on the game clock. An action with a target aims at the body at names (which it must reach and see), else at the one its select policy picks.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (string Action, string? Actor, string? At) payload)
        {
            payload = ("", null, null);
            if (words.Count is < 2 or > 5 || !words[0].Equals("act", StringComparison.OrdinalIgnoreCase)
                || TacticsArea.Find(context.Definitions, CampaignContext.Of(context).Campaign.Area.QualifiedId) is not TacticsArea setup
                || FindAction(context, setup.Placements.Select(placement => placement.Body), words[1]) is null)
            {
                return false;
            }

            int at = words.Count >= 4 && words[^2].Equals("at", StringComparison.OrdinalIgnoreCase) ? words.Count - 2 : words.Count;
            if (at < words.Count - 2 || at > 3)
            {
                return false;
            }

            payload = (words[1], at == 3 ? words[2] : null, at < words.Count ? words[^1] : null);
            return true;
        }

        public override string? Refusal(DomainContext context, (string Action, string? Actor, string? At) payload) => RealTimeRefusal(context);

        public override void Run(DomainContext context, (string Action, string? Actor, string? At) payload)
        {
            TacticalWorld world = World(context)!;
            (TacticalWorld.Actor? actor, string? why) = FindActor(world, payload.Actor, ordered: true);
            if (actor is not null)
            {
                TimedAction? action = FindAction(context, [world.PlacementOf(actor.Body).Body], payload.Action);
                why = action is null
                    ? $"{actor.Name} has no action '{payload.Action}'; it has: {string.Join(", ", world.ActionsOf(actor.Body).Select(listed => listed.Definition.Id))}."
                    : world.StartAction(actor, action, at: payload.At);
            }

            if (why is not null)
            {
                context.Emit(new RefusedFact(why));
            }
        }
    }

    /// <summary><c>interrupt [actor]</c>: cuts short an actor's action, where its phase allows it.</summary>
    private sealed class InterruptCommand : Command<string?>
    {
        public override string Verb => "interrupt";

        public override IReadOnlyList<string> Syntax => ["interrupt [actor]"];

        public override string Description => "In a tactical area, cuts short an actor's timed action if it is in a phase the action lists as interruptible.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out string? payload)
        {
            payload = words.Count == 2 ? words[1] : null;
            return words.Count is 1 or 2 && words[0].Equals("interrupt", StringComparison.OrdinalIgnoreCase) && HasTactics(context);
        }

        public override string? Refusal(DomainContext context, string? payload) => RealTimeRefusal(context);

        public override void Run(DomainContext context, string? payload)
        {
            TacticalWorld world = World(context)!;
            (TacticalWorld.Actor? actor, string? why) = FindActor(world, payload, ordered: true);
            if (actor is not null)
            {
                RunningAction? running = actor.Body.Actors.GetValueOrDefault(actor.Id)?.Action;
                why = running is null
                    ? $"{actor.Name} isn't doing anything."
                    : world.Interrupt(actor.Body, actor.Id, "order", null) == 0
                        ? $"{actor.Name} can't stop now: the action is in its {running.PhaseName}."
                        : null;
            }

            if (why is not null)
            {
                context.Emit(new RefusedFact(why));
            }
        }
    }

    /// <summary><c>ready [actor]</c>: what actors are doing and which actions each may start.</summary>
    private sealed class ReadyCommand : Command<string?>
    {
        public override string Verb => "ready";

        public override IReadOnlyList<string> Syntax => ["ready [actor]"];

        public override string Description => "In a tactical area, lists what each actor (or the one named) is doing, its cooldowns, and which of its actions it may start now or why not.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out string? payload)
        {
            payload = words.Count == 2 ? words[1] : null;
            return words.Count is 1 or 2 && words[0].Equals("ready", StringComparison.OrdinalIgnoreCase) && HasTactics(context);
        }

        public override void Run(DomainContext context, string? payload)
        {
            TacticalWorld world = World(context)!;
            TacticalWorld.Actor? actor = null;
            if (payload is not null)
            {
                (actor, string? why) = FindActor(world, payload, ordered: false);
                if (actor is null)
                {
                    context.Emit(new RefusedFact(why!));
                    return;
                }
            }

            context.Emit(world.Readiness(actor));
        }
    }
}
