using RustyTales.Core.Campaigns;
using RustyTales.Core.Combat;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains.Tactics;

/// <summary>
/// One fighter's part in a round of simultaneous turns on the map: what a player ordered, or, without an
/// action, that they are to choose for themselves. It begins at <paramref name="AtMs"/>, once they are free.
/// </summary>
/// <param name="Key">Whose it is (<see cref="TacticsPacing.ActorKey"/>).</param>
/// <param name="Action">The ordered action's ID.</param>
/// <param name="Target">Whom the player named, as they typed it.</param>
/// <param name="Otherwise">What they do instead when the action can't begin, or no longer reaches whom it was aimed at as it lands.</param>
/// <param name="Begun">Whether the action has begun, and only <paramref name="Otherwise"/> may still be needed.</param>
public sealed record RoundOrder(string Key, string? Action = null, string? Target = null, RoundOrder? Otherwise = null, long AtMs = 0, bool Begun = false);

/// <summary>
/// Everything that lands at one moment of such a round. Whoever it fells, and whatever it would cut short of what
/// lands at that same moment, waits until all of it has landed.
/// </summary>
internal sealed class RoundMoment
{
    /// <summary>Whose actions take effect at this moment and haven't yet, with the bodies each could reach as it began.</summary>
    public Dictionary<string, List<TacticalWorld.Reach>> Landing { get; } = new(StringComparer.Ordinal);

    public List<(TacticalWorld.Actor Fallen, TacticalWorld.Actor? By)> Falls { get; } = [];

    /// <summary>What would have cut an action short that was still to land, to be asked again after it.</summary>
    public List<Action> Interruptions { get; } = [];

    public bool IsFalling(string characterId) => Falls.Any(fall => fall.Fallen.Id == characterId);
}

/// <summary>
/// Simultaneous turns on the map: the clock holds while everyone the player controls is given one order, then
/// all orders play out together over one round. Each action keeps its own timing, so a quick one lands before a slow
/// one, and those that land at the same moment all do. A movement phase follows, as in recovery-ordered rounds.
/// </summary>
internal static class TacticsRounds
{
    /// <summary>
    /// In a ruleset whose combat has simultaneous turns, or where they were chosen: begins a round as soon as a foe
    /// notices the player's people, so that the clock holds for their orders. Until then time runs as the area has it.
    /// </summary>
    public static void Meet(CampaignContext context)
    {
        CampaignRunner runner = context.Runner;
        if (TacticsDomain.Find(context.State) is not TacticsState { Pacing: TacticsPacingState p } state)
        {
            return;
        }

        if (!p.Chosen && DefeatedRule.SimultaneousTurns(runner.Rules))
        {
            p.Chosen = p.TurnBased = p.Simultaneous = true;
        }

        if (!p.TurnBased || !p.Simultaneous || p.Phase != "none"
            || context.Campaign.Ended || runner.IsWorldHeld() || runner.SettingOut || !runner.EvaluateClock().RunsClock)
        {
            return;
        }

        long nowMs = state.Now(context.Campaign.Clock);
        if (TacticalWorld.OpenReadOnly(context, nowMs) is not TacticalWorld world || !world.IsPlayerNoticed())
        {
            return;
        }

        TacticsPacing.BeginRound(world, p, round: 1, nowMs);
        if (p.Phase != "orders")
        {
            return;
        }

        // With everyone busy for longer than the round, it waits until someone can be given an order.
        if (Waiting(world, p).Count == 0)
        {
            p.ResetRoundState();
            return;
        }

        context.Emit(State(world, p));
    }

    /// <summary>
    /// Whether the party's defeat waits, because a round of simultaneous turns is being played: the round passes whole.
    /// Nobody acts in what is left of it.
    /// </summary>
    public static bool DefeatWaits(CampaignRunner runner)
    {
        if (TacticsDomain.Find(runner.State.Domains)?.Pacing is not { TurnBased: true, Simultaneous: true, Phase: "landing" } p)
        {
            return false;
        }

        p.PartyFell = true;
        p.Orders.Clear();
        return true;
    }

    /// <summary>The player's fighters who can act in this round and have neither an order nor passed.</summary>
    public static List<TacticalWorld.Actor> Waiting(TacticalWorld world, TacticsPacingState p) =>
        Orderable(world)
            .Where(actor => FreeAt(world, actor) < world.NowMs + p.RoundLengthMs)
            .Where(actor => KeyOf(actor) is string key && !p.SkippedThisRound.Contains(key) && !p.Orders.Any(order => order.Key == key))
            .ToList();

    /// <summary>Says whose orders are still wanted, or plays the round when no one's are.</summary>
    public static void Ask(TacticalWorld world, CampaignRunner runner, List<PlayFact> facts)
    {
        TacticsPacingState p = TacticsDomain.StateOf(runner.State.Domains).Pacing;
        if (!TacticsPacing.IsEngaged(world))
        {
            p.ResetRoundState();
        }
        else if (p.Phase == "orders" && Waiting(world, p).Count == 0)
        {
            Play(world, p, runner, facts);
            return;
        }

        facts.Add(State(world, p));
    }

    public static TacticsPacingFact State(TacticalWorld world, TacticsPacingState p)
    {
        string? waiting = p.Phase == "orders" ? string.Join(", ", Waiting(world, p).Select(actor => actor.Name)) : null;
        return new TacticsPacingFact(world.Setup.Area.QualifiedId, p.TurnBased, p.Round, p.Phase, waiting, p.MovementLeftMs, Simultaneous: true);
    }

    /// <summary>Gives <paramref name="actor"/> an order for this round in place of any before it. Returns why it can't have it.</summary>
    public static string? Give(TacticalWorld world, CampaignRunner runner, TacticalWorld.Actor actor, RoundOrder order, string words, List<PlayFact> facts)
    {
        TacticsPacingState p = TacticsDomain.StateOf(runner.State.Domains).Pacing;
        long free = FreeAt(world, actor);
        if (free >= world.NowMs + p.RoundLengthMs)
        {
            return $"{actor.Name} is still recovering until {free} ms, after this round.";
        }

        if (world.OrderRefusal(actor, order, free) is string why)
        {
            return why;
        }

        p.SkippedThisRound.Remove(order.Key);
        p.Orders.RemoveAll(before => before.Key == order.Key);
        p.Orders.Add(order);
        facts.Add(new RoundOrderFact(world.Setup.Area.QualifiedId, actor.Id, actor.Name, words, "given", null, world.NowMs));
        Ask(world, runner, facts);
        return null;
    }

    /// <summary>Leaves the fighter <paramref name="word"/> names (<c>all</c> for everyone; without one, the next asked) without an order this round.</summary>
    public static string? Pass(TacticalWorld world, CampaignRunner runner, string? word, List<PlayFact> facts)
    {
        TacticsPacingState p = TacticsDomain.StateOf(runner.State.Domains).Pacing;
        if (p.Phase != "orders")
        {
            return "no orders are being given now.";
        }

        List<TacticalWorld.Actor> passing = Waiting(world, p);
        if (word is null)
        {
            passing = passing.Take(1).ToList();
        }
        else if (!word.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            (TacticalWorld.Actor? named, string? why) = world.FindActor(word, ordered: true);
            if (named is null)
            {
                return why;
            }

            passing = [named];
        }

        foreach (string key in passing.Select(KeyOf))
        {
            p.Orders.RemoveAll(order => order.Key == key);
            p.SkippedThisRound.Add(key);
        }

        Ask(world, runner, facts);
        return null;
    }

    /// <summary>Takes back the order (or the passing) of the fighter <paramref name="word"/> names, or of the last to have been given one.</summary>
    public static string? TakeBack(TacticalWorld world, CampaignRunner runner, string? word, List<PlayFact> facts)
    {
        TacticsPacingState p = TacticsDomain.StateOf(runner.State.Domains).Pacing;
        if (p.Phase != "orders")
        {
            return "no orders are being given now, so there are none to take back.";
        }

        if (word?.Equals("all", StringComparison.OrdinalIgnoreCase) == true)
        {
            p.Orders.Clear();
            p.SkippedThisRound.Clear();
            Ask(world, runner, facts);
            return null;
        }

        string? key = p.Orders.LastOrDefault()?.Key;
        if (word is not null)
        {
            (TacticalWorld.Actor? named, string? why) = world.FindActor(word, ordered: true);
            if (named is null)
            {
                return why;
            }

            key = KeyOf(named);
        }

        if (key is null || p.Orders.RemoveAll(order => order.Key == key) + (p.SkippedThisRound.Remove(key) ? 1 : 0) == 0)
        {
            return word is null ? "no orders have been given." : $"{word} has no order to take back.";
        }

        Ask(world, runner, facts);
        return null;
    }

    /// <summary>When the round's next order begins or next action moves on, while one plays; null while the world is held.</summary>
    public static ClockDeadline? NextMoment(CampaignContext context)
    {
        if (Playing(context) is not TacticsPacingState { PartyFell: false } p || context.Runner.IsWorldHeld() || context.Runner.SettingOut)
        {
            return null;
        }

        long? next = p.Orders.Where(order => !order.Begun).Select(order => (long?)order.AtMs).Min();
        if (TacticsDomain.StateOf(context.State).Areas.TryGetValue(context.Campaign.Area.QualifiedId, out SortedDictionary<string, TacticalBody>? bodies))
        {
            foreach (RunningAction action in bodies.Values.SelectMany(body => body.Actors.Values).Select(actor => actor.Action).OfType<RunningAction>())
            {
                if (next is null || action.PhaseEndMs < next)
                {
                    next = action.PhaseEndMs;
                }
            }
        }

        return next is long at and < long.MaxValue && at <= p.RoundEndsMs ? new ClockDeadline(ClockTimeBasis.Simulation, at) : null;
    }

    public static ClockDeadline? NextRoundEnd(CampaignContext context) =>
        Playing(context) is TacticsPacingState p ? new ClockDeadline(ClockTimeBasis.Simulation, p.RoundEndsMs) : null;

    /// <summary>The round is over: the party moves, or, with no one left to fight, the clock runs on. A party that fell in it is now defeated.</summary>
    public static void EndRound(CampaignContext context)
    {
        TacticsState state = TacticsDomain.StateOf(context.State);
        TacticsPacingState p = state.Pacing;
        if (p.PartyFell)
        {
            p.ResetRoundState();
            string area = context.Campaign.Area.QualifiedId;
            state.Projectiles.RemoveAll(shot => shot.Area == area);
            foreach (ActorState actor in state.Areas.GetValueOrDefault(area)?.Values.SelectMany(body => body.Actors.Values) ?? [])
            {
                actor.Action = null;
            }

            context.DefeatParty();
            return;
        }

        if (TacticalWorld.Open(context, context.NowMs) is not TacticalWorld world || !TacticsPacing.IsEngaged(world))
        {
            p.ResetRoundState();
        }
        else
        {
            p.Orders.Clear();
            p.RoundEndsMs = 0;
            p.RoundElapsedMs = p.RoundLengthMs;
            p.Phase = "movement";
            p.MovementLeftMs = world.Setup.TurnMovementMs;
        }

        context.Emit(new TacticsPacingFact(context.Campaign.Area.QualifiedId, true, p.Round, p.Phase, null, p.MovementLeftMs, Simultaneous: true));
    }

    public static string KeyOf(TacticalWorld.Actor actor) => TacticsPacing.ActorKey(actor.Body.Id, actor.Id);

    private static TacticsPacingState? Playing(CampaignContext context) =>
        TacticsDomain.Find(context.State)?.Pacing is { TurnBased: true, Phase: "landing" } p ? p : null;

    private static IEnumerable<TacticalWorld.Actor> Orderable(TacticalWorld world) =>
        world.Bodies.Where(body => world.PlacementOf(body).Player).SelectMany(world.ActorsOf).Where(actor => !world.IsActorDown(actor));

    /// <summary>When <paramref name="actor"/> has finished what they are doing and rested from it.</summary>
    private static long FreeAt(TacticalWorld world, TacticalWorld.Actor actor)
    {
        long free = world.NowMs + TacticsPacing.RemainingRecoveryMs(actor, world.NowMs);
        return Math.Max(free, actor.Body.Motion?.EndMs ?? 0);
    }

    /// <summary>
    /// Plays the round. The player's orders come first in it, by body and then by actor whatever order they were given in,
    /// and then everyone else chooses, each from how things stand when they are free. The clock does the rest.
    /// </summary>
    private static void Play(TacticalWorld world, TacticsPacingState p, CampaignRunner runner, List<PlayFact> facts)
    {
        p.Phase = "landing";
        p.RoundEndsMs = world.NowMs + p.RoundLengthMs;
        List<RoundOrder> orders = [];
        foreach (TacticalWorld.Actor actor in Orderable(world))
        {
            if (p.Orders.FirstOrDefault(order => order.Key == KeyOf(actor)) is RoundOrder order)
            {
                orders.Add(order with { AtMs = FreeAt(world, actor) });
            }
        }

        foreach (TacticalBody body in world.Bodies.Where(body => !world.PlacementOf(body).Player && !world.IsBodyDown(body)))
        {
            orders.AddRange(world.ActorsOf(body).Where(actor => !world.IsActorDown(actor)).Select(actor => new RoundOrder(KeyOf(actor), AtMs: FreeAt(world, actor))));
        }

        p.Orders.Clear();
        p.Orders.AddRange(orders.Where(order => order.AtMs < p.RoundEndsMs));
        facts.Add(State(world, p));
        runner.AdvanceClockForPacing(p.RoundLengthMs, DeterministicRandom.Shared, facts);
    }
}
