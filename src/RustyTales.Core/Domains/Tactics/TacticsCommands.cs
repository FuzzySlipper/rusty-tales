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
        new ReleaseCommand(),
        new InterruptCommand(),
        new ReadyCommand(),
        new PacingCommand(),
        new PassTurnCommand(),
        new TakeBackCommand(),
        new WaitTurnCommand(),
        new EndMoveCommand(),
        new LootCorpseCommand(),
        new LeadCommand(),
        new SquadCommand(),
    ];

    /// <summary>An order to one body: a motion and its direction word.</summary>
    internal sealed record Order(string Motion, string? Body, string Direction);

    private static TacticalWorld? World(DomainContext context) => TacticalWorld.Open(CampaignContext.Of(context), CampaignContext.Of(context).Campaign.Clock.PresentMs);

    private static bool HasTactics(DomainContext context) =>
        TacticsArea.Find(context.Definitions, CampaignContext.Of(context).Campaign.Area.QualifiedId) is not null;

    internal static string? RealTimeRefusal(DomainContext context) =>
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
        CampaignRunner runner = CampaignContext.Of(context).Runner;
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
            why = placement.Party ? TacticsPacing.MoveRefusal(runner) : null;
            why ??= world.StartStep(body, direction, order.Motion, body.Facing);
        }

        if (why is null && placement.Party)
        {
            world.MoveWhileHeld(body);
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

            if (ContinuousAreaConfig.IsContinuous(CampaignContext.Of(context).Campaign.Area))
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

            if (ContinuousAreaConfig.IsContinuous(CampaignContext.Of(context).Campaign.Area) && verb == "turn")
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

        public override bool CostsTime(IReadOnlyList<string> words) => false;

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

    /// <summary><c>release [actor|all]</c>: releases a held windup timed action.</summary>
    private sealed class ReleaseCommand : Command<string?>
    {
        public override string Verb => "release";

        public override IReadOnlyList<string> Syntax => ["release [actor|all]"];

        public override string Description => "In a tactical area, releases an actor's held windup timed action (computing action.charge from time held and entering commit).";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out string? payload)
        {
            payload = null;
            if (words.Count is < 1 or > 2 || !words[0].Equals("release", StringComparison.OrdinalIgnoreCase) || !HasTactics(context))
            {
                return false;
            }

            payload = words.Count == 2 ? words[1] : null;
            return true;
        }

        public override string? Refusal(DomainContext context, string? payload) => RealTimeRefusal(context);

        public override void Run(DomainContext context, string? payload)
        {
            TacticalWorld world = World(context)!;
            if (payload is not null && payload.Equals("all", StringComparison.OrdinalIgnoreCase))
            {
                int released = 0;
                foreach (TacticalWorld.Actor actor in world.Bodies.Where(body => world.PlacementOf(body).Player).SelectMany(world.ActorsOf))
                {
                    if (world.ReleaseAction(actor) is null)
                    {
                        released++;
                    }
                }

                if (released == 0)
                {
                    context.Emit(new RefusedFact("no one you order is holding a windup action."));
                }

                return;
            }

            if (world.Release(payload, ordered: true) is string why)
            {
                context.Emit(new RefusedFact(why));
            }
        }
    }

    /// <summary>What <c>act</c> was given: an action, who does it, whom at, and in simultaneous turns what they do if it has become impossible.</summary>
    private sealed record ActWords(string Action, string? Actor, string? At, (string Action, string? At)? Otherwise);

    /// <summary><c>act &lt;action&gt; [actor]</c>: starts a timed action.</summary>
    private sealed class ActCommand : Command<ActWords>
    {
        public override string Verb => "act";

        public override IReadOnlyList<string> Syntax => ["act <action> [actor|all] [at <body>] [--else <action> [at <body>]]"];

        public override string Description => "In a tactical area, starts a timed action of an actor: a party member by number or name, or a body by ID (needed when more than one may act). With all, every actor you order whose body lists the action starts it, and each that can't is reported with the reason (refused only when none starts). It runs windup, commit, effect and recovery on the game clock. An action with a target aims at the body at names (which it must reach and see), else at the one its select policy picks. While orders of simultaneous turns are being given it gives one instead (in place of any before it), and --else adds what the actor does if it can't begin or no longer reaches its target as it lands.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out ActWords payload)
        {
            payload = new ActWords("", null, null, null);
            (string, string?)? otherwise = null;
            int split = words.ToList().FindIndex(word => word == "--else");
            if (split >= 0)
            {
                IReadOnlyList<string> second = [.. words.Skip(split + 1)];
                if (second.Count is not (1 or 3) || (second.Count == 3 && !second[1].Equals("at", StringComparison.OrdinalIgnoreCase)))
                {
                    return false;
                }

                otherwise = (second[0], second.Count == 3 ? second[2] : null);
                words = [.. words.Take(split)];
            }

            if (words.Count is < 2 or > 5 || !words[0].Equals("act", StringComparison.OrdinalIgnoreCase)
                || TacticsArea.Find(context.Definitions, CampaignContext.Of(context).Campaign.Area.QualifiedId) is not TacticsArea setup)
            {
                return false;
            }

            // Keep 2-word `act <campaignActionId>` falling through to CampaignRunner when the word isn't a tactical action.
            if (words.Count == 2
                && TacticalWorld.FindAction(context.Definitions, setup.Placements.Select(placement => placement.Body), words[1]) is null)
            {
                return false;
            }

            int at = words.Count >= 4 && words[^2].Equals("at", StringComparison.OrdinalIgnoreCase) ? words.Count - 2 : words.Count;
            if (at < words.Count - 2 || at > 3)
            {
                return false;
            }

            payload = new ActWords(words[1], at == 3 ? words[2] : null, at < words.Count ? words[^1] : null, otherwise);
            return true;
        }

        public override string? Refusal(DomainContext context, ActWords payload) => RealTimeRefusal(context);

        public override void Run(DomainContext context, ActWords payload)
        {
            TacticalWorld world = World(context)!;
            if (payload.Actor is not null && payload.Actor.Equals("all", StringComparison.OrdinalIgnoreCase))
            {
                ActAll(context, world, payload);
                return;
            }

            (TacticalWorld.Actor? actor, string? why) = world.FindActor(payload.Actor, ordered: true);
            if (actor is not null)
            {
                why = Act(context, world, actor, payload);
            }
            else if (payload.Actor is not null && payload.At is null && why is not null
                && why.EndsWith("isn't yours to order.", StringComparison.Ordinal))
            {
                why = $"{why} Try: act {payload.Action} <actor|all> at {payload.Actor}";
            }

            if (why is not null)
            {
                context.Emit(new RefusedFact(why));
            }
        }
    }

    /// <summary>Starts or orders what <paramref name="words"/> say for <paramref name="actor"/>. Returns why they can't.</summary>
    private static string? Act(DomainContext context, TacticalWorld world, TacticalWorld.Actor actor, ActWords words)
    {
        TimedAction? Named(string word) => TacticalWorld.FindAction(context.Definitions, [world.PlacementOf(actor.Body).Body], word);
        if (Named(words.Action) is not TimedAction action)
        {
            return world.NoAction(actor, words.Action);
        }

        if (words.Otherwise is not (string second, var secondAt))
        {
            return world.StartAction(actor, action, at: words.At);
        }

        return Named(second) is TimedAction fallback
            ? world.StartAction(actor, action, at: words.At, otherwise: (fallback, secondAt))
            : world.NoAction(actor, second);
    }

    /// <summary>
    /// <c>act &lt;action&gt; all</c>: every actor the player orders whose body lists the action
    /// starts it, in the order <c>ready</c> lists them; each that can't is reported with why.
    /// Refused when none lists it or none could start it.
    /// </summary>
    private static void ActAll(DomainContext context, TacticalWorld world, ActWords words)
    {
        string word = words.Action;
        List<ActSkippedFact> skipped = [];
        int listed = 0;
        int started = 0;
        foreach (TacticalWorld.Actor actor in world.Bodies.Where(body => world.PlacementOf(body).Player).SelectMany(world.ActorsOf))
        {
            if (TacticalWorld.FindAction(context.Definitions, [world.PlacementOf(actor.Body).Body], word) is not TimedAction action)
            {
                continue;
            }

            listed++;
            if (Act(context, world, actor, words) is string why)
            {
                skipped.Add(new ActSkippedFact(world.Setup.Area.QualifiedId, actor.Body.Id, actor.Id, actor.Name, action.Id, why, world.NowMs));
            }
            else
            {
                started++;
            }
        }

        if (listed == 0)
        {
            context.Emit(new RefusedFact($"no one you order has an action '{word}'."));
        }
        else if (started == 0)
        {
            context.Emit(new RefusedFact(string.Join(" ", skipped.Select(fact => fact.Reason))));
        }
        else
        {
            skipped.ForEach(context.Emit);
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
            (TacticalWorld.Actor? actor, string? why) = world.FindActor(payload, ordered: true);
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
                (actor, string? why) = world.FindActor(payload, ordered: false);
                if (actor is null)
                {
                    context.Emit(new RefusedFact(why!));
                    return;
                }
            }

            context.Emit(world.Readiness(actor));
        }
    }

    /// <summary><c>pacing [turn|simultaneous|real_time|toggle|status]</c>: chooses how combat on the map is paced.</summary>
    private sealed class PacingCommand : Command<string>
    {
        public override string Verb => "pacing";

        public override bool CostsTime(IReadOnlyList<string> words) => false;

        public override IReadOnlyList<string> Syntax => ["pacing [turn|simultaneous|real_time|toggle|status]"];

        public override string Description => "Switches live combat pacing between real time, recovery-ordered turns and simultaneous turns (the clock holds while everyone is given an order with act, then all act at once over one round), or reports the current pacing state. A ruleset whose combat has turns \"simultaneous\" starts with those.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out string payload)
        {
            payload = "status";
            if (words.Count is < 1 or > 2 || !words[0].Equals("pacing", StringComparison.OrdinalIgnoreCase) || !HasTactics(context))
            {
                return false;
            }

            if (words.Count == 2)
            {
                string mode = words[1].ToLowerInvariant().Replace('-', '_') switch
                {
                    "turn_based" or "tb" => "turn",
                    "realtime" or "rt" => "real_time",
                    string other => other,
                };
                if (mode is not ("turn" or "simultaneous" or "real_time" or "toggle" or "status"))
                {
                    return false;
                }

                payload = mode;
            }

            return true;
        }

        public override void Run(DomainContext context, string payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            TacticalWorld world = World(context)!;
            TacticsPacingState p = TacticsDomain.StateOf(context.State).Pacing;
            if (payload != "status")
            {
                TacticsPacing.SetMode(world, campaign.Runner, payload, campaign.Dice!, campaign.FactSink);
                return;
            }

            context.Emit(p.Simultaneous
                ? TacticsRounds.State(world, p)
                : new TacticsPacingFact(world.Setup.Area.QualifiedId, p.TurnBased, p.Round, p.Phase, p.CurrentActor, p.MovementLeftMs));
        }
    }

    /// <summary><c>pass [actor|all]</c>: passes the active party actor's turn, or leaves someone without an order in simultaneous turns.</summary>
    private sealed class PassTurnCommand : Command<string?>
    {
        public override string Verb => "pass";

        public override IReadOnlyList<string> Syntax => ["pass [actor|all]"];

        public override string Description => "Forfeits the active party actor's turn in turn-based combat pacing (charging default recovery). In simultaneous turns, the next actor asked, the one named, or all still without an order do nothing this round.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out string? payload)
        {
            payload = words.Count == 2 ? words[1] : null;
            return words.Count is 1 or 2 && words[0].Equals("pass", StringComparison.OrdinalIgnoreCase) && HasTactics(context);
        }

        public override void Run(DomainContext context, string? payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            TacticalWorld world = World(context)!;
            string? why = TacticsDomain.StateOf(context.State).Pacing.Simultaneous ? TacticsRounds.Pass(world, campaign.Runner, payload, campaign.FactSink)
                : payload is not null ? "only simultaneous turns can name who passes."
                : TacticsPacing.SkipCurrentTurn(world, campaign.Runner, campaign.Dice!, campaign.FactSink);
            if (why is not null)
            {
                context.Emit(new RefusedFact(why));
            }
        }
    }

    /// <summary><c>take-back [actor|all]</c>: takes back an order of simultaneous turns before the round plays.</summary>
    private sealed class TakeBackCommand : Command<string?>
    {
        public override string Verb => "take-back";

        public override IReadOnlyList<string> Syntax => ["take-back [actor|all]"];

        public override string Description => "In simultaneous turns, takes back the last order given, the one of the actor named, or all of them, until the last one starts the round.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out string? payload)
        {
            payload = words.Count == 2 ? words[1] : null;
            return words.Count is 1 or 2 && words[0].Equals("take-back", StringComparison.OrdinalIgnoreCase) && HasTactics(context);
        }

        public override void Run(DomainContext context, string? payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            if (TacticsRounds.TakeBack(World(context)!, campaign.Runner, payload, campaign.FactSink) is string why)
            {
                context.Emit(new RefusedFact(why));
            }
        }
    }

    /// <summary><c>wait-turn</c>: defers the active party actor's turn once to the end of the current round.</summary>
    private sealed class WaitTurnCommand : Command<bool>
    {
        public override string Verb => "wait-turn";

        public override IReadOnlyList<string> Syntax => ["wait-turn"];

        public override string Description => "Defers the active party actor's turn once to the end of the current turn-based round.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out bool payload)
        {
            payload = true;
            return words.Count == 1 && words[0].Equals("wait-turn", StringComparison.OrdinalIgnoreCase) && HasTactics(context);
        }

        public override void Run(DomainContext context, bool payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            TacticalWorld world = World(context)!;
            if (TacticsPacing.WaitCurrentTurn(world, campaign.Runner, campaign.Dice!, campaign.FactSink) is string why)
            {
                context.Emit(new RefusedFact(why));
            }
        }
    }

    /// <summary><c>end-move</c>: finishes the turn-based movement phase and starts the next round.</summary>
    private sealed class EndMoveCommand : Command<bool>
    {
        public override string Verb => "end-move";

        public override IReadOnlyList<string> Syntax => ["end-move"];

        public override string Description => "Ends the turn-based round-end movement phase and begins the next round.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out bool payload)
        {
            payload = true;
            return words.Count == 1 && words[0].Equals("end-move", StringComparison.OrdinalIgnoreCase) && HasTactics(context);
        }

        public override void Run(DomainContext context, bool payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            TacticalWorld world = World(context)!;
            if (TacticsPacing.EndMovement(world, campaign.Runner, campaign.Dice!, campaign.FactSink) is string why)
            {
                context.Emit(new RefusedFact(why));
            }
        }
    }

    /// <summary><c>loot [character|body]</c>: searches someone lying nearby.</summary>
    private sealed class LootCorpseCommand : Command<string?>
    {
        public override string Verb => "loot";

        public override IReadOnlyList<string> Syntax => ["loot [character|body]"];

        public override string Description => "Searches someone lying dead or down near the party and takes what they carried: the one a name, character ID, character: place, party ID or body ID names, else the nearest with anything on them.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out string? payload)
        {
            payload = words.Count == 2 ? words[1] : null;
            return words.Count is 1 or 2 && words[0].Equals("loot", StringComparison.OrdinalIgnoreCase)
                && (HasTactics(context) || CampaignContext.Of(context).Runner.Actors.Lying().Count > 0);
        }

        public override void Run(DomainContext context, string? payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            AreaActors actors = campaign.Runner.Actors;
            IReadOnlyList<Characters.Character> lying = actors.LyingInReach(payload);
            string? refused = lying.Count == 0 && HasTactics(context) ? World(context)!.Loot(payload) : actors.Search(lying, payload, campaign.FactSink);
            if (refused is string why)
            {
                context.Emit(new RefusedFact(why));
            }
        }
    }

    /// <summary><c>lead &lt;1..N|name&gt;</c> (or <c>party lead &lt;1..N|name&gt;</c>): switches the active pointman in the party.</summary>
    private sealed class LeadCommand : Command<string>
    {
        public override string Verb => "lead";

        public override IReadOnlyList<string> Syntax => ["lead <1..N|name>", "party lead <1..N|name>"];

        public override string Description => "Switches the active pointman to the chosen party member (moving camera & controls to their 3D companion body when companions are enabled).";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out string payload)
        {
            if (words.Count >= 2 && words[0].Equals("lead", StringComparison.OrdinalIgnoreCase))
            {
                payload = string.Join(' ', words.Skip(1));
                return true;
            }

            if (words.Count >= 3
                && words[0].Equals("party", StringComparison.OrdinalIgnoreCase)
                && words[1].Equals("lead", StringComparison.OrdinalIgnoreCase))
            {
                payload = string.Join(' ', words.Skip(2));
                return true;
            }

            payload = "";
            return false;
        }

        public override void Run(DomainContext context, string payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            IReadOnlyList<Characters.Character> party = campaign.Campaign.Party;
            if (party.Count == 0)
            {
                context.Emit(new RefusedFact("there is no active party."));
                return;
            }

            if (!Characters.CharacterSelector.TryPartyMember(party, payload, aliases: true, out int number, out bool ambiguous))
            {
                context.Emit(new RefusedFact(ambiguous
                    ? $"more than one party member is called '{payload}'; use a number (1..{party.Count}) or a character ID."
                    : $"there is no party member '{payload}' (1..{party.Count})."));
                return;
            }

            int targetIndex = number - 1;

            if (World(context) is TacticalWorld world)
            {
                if (world.SwapLeader(targetIndex) is string why)
                {
                    context.Emit(new RefusedFact(why));
                }

                return;
            }

            if (Combat.DefeatedRule.Holds(campaign.Rules, party[targetIndex]))
            {
                context.Emit(new RefusedFact($"{party[targetIndex].Name} is down and cannot take point."));
                return;
            }

            TacticsDomain.StateOf(campaign.State).ActiveLeaderId = party[targetIndex].Id;
            HotbarDomain.StateOf(campaign.State).ActiveMemberId = party[targetIndex].Id;
            context.Emit(new TextFact($"Switched pointman to {party[targetIndex].Name}."));
        }
    }

    /// <summary><c>squad [follow|hold|engage|focus] [target]</c>: sets the ruleset-agnostic fireteam stance or focus target.</summary>
    private sealed class SquadCommand : Command<(string? Stance, string? Target)>
    {
        public override string Verb => "squad";

        public override IReadOnlyList<string> Syntax => ["squad", "squad <follow|hold|engage|focus> [target]"];

        public override string Description => "Sets the fireteam's stance (follow, hold, engage, or focus) for companion and allied follow_party behaviors.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (string? Stance, string? Target) payload)
        {
            if (words.Count >= 1 && words[0].Equals("squad", StringComparison.OrdinalIgnoreCase))
            {
                string? stance = words.Count >= 2 ? words[1].ToLowerInvariant() : null;
                string? target = words.Count >= 3 ? string.Join(' ', words.Skip(2)) : null;
                payload = (stance, target);
                return true;
            }

            payload = default;
            return false;
        }

        public override void Run(DomainContext context, (string? Stance, string? Target) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            TacticsState state = TacticsDomain.StateOf(campaign.State);

            if (payload.Stance is null)
            {
                string leaderName = TacticsDomain.ActiveLeader(campaign.Campaign)?.Name ?? "none";
                string focusNote = !string.IsNullOrWhiteSpace(state.SquadFocusTarget) ? $", focus={state.SquadFocusTarget}" : "";
                context.Emit(new TextFact($"Squad stance: {state.SquadStance}{focusNote} (pointman: {leaderName})."));
                return;
            }

            if (payload.Stance is not ("follow" or "hold" or "engage" or "focus"))
            {
                context.Emit(new RefusedFact($"unknown squad stance '{payload.Stance}'. Use: follow, hold, engage, or focus."));
                return;
            }

            state.SquadStance = payload.Stance;
            if (payload.Stance == "focus")
            {
                TacticalWorld? world = World(context);
                if (!string.IsNullOrWhiteSpace(payload.Target))
                {
                    if (world is not null && world.BodyNamed(payload.Target) is TacticalBody explicitBody)
                    {
                        state.SquadFocusTarget = explicitBody.Id;
                        context.Emit(new TextFact($"Squad stance: focus on {world.PlacementOf(explicitBody).Name} ({explicitBody.Id})."));
                        return;
                    }

                    state.SquadFocusTarget = payload.Target;
                    context.Emit(new TextFact($"Squad stance: focus on {payload.Target}."));
                    return;
                }

                TacticalBody? crosshair = world?.FindCrosshairHostile();
                state.SquadFocusTarget = crosshair?.Id;
                if (crosshair is not null && world is not null)
                {
                    context.Emit(new TextFact($"Squad stance: focus on {world.PlacementOf(crosshair).Name} ({crosshair.Id})."));
                }
                else
                {
                    context.Emit(new TextFact("Squad stance: focus (no hostile in sight)."));
                }

                return;
            }

            state.SquadFocusTarget = null;
            context.Emit(new TextFact($"Squad stance: {state.SquadStance}."));
        }
    }
}
