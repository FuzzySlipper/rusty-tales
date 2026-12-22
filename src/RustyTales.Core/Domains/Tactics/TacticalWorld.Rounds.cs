using RustyTales.Core.Definitions;

namespace RustyTales.Core.Domains.Tactics;

/// <summary>A round of simultaneous turns as it plays out (<see cref="TacticsRounds"/>): its orders begin, and what lands at one moment lands together.</summary>
internal sealed partial class TacticalWorld
{
    /// <summary>Why <paramref name="actor"/> can't be given <paramref name="order"/>, to begin at <paramref name="atMs"/>.</summary>
    internal string? OrderRefusal(Actor actor, RoundOrder order, long atMs)
    {
        TimedAction action = ActionNamed(order.Action!);
        if (Unready(actor, StateOf(actor), action, out _, out _, checkAim: order.Target is null, atMs) is string why)
        {
            return $"{actor.Name} can't {action.Name}: {why}.";
        }

        return order.Target is string at && Aim(actor, action, at).Why is string aimWhy
            ? $"{actor.Name} can't {action.Name} at {at}: {aimWhy}."
            : null;
    }

    /// <summary>
    /// Everything of the round that is due at <paramref name="atMs"/>: first what lands, all of it together; then what
    /// begins. What takes no time to land once begun lands after that, together again.
    /// </summary>
    internal void PlayMoment(long atMs)
    {
        while (!SimulationHalted && (LandTogether(atMs) || BeginOrders(atMs)))
        {
        }
    }

    private bool LandTogether(long atMs)
    {
        if (NextTransition(atMs) is null)
        {
            return false;
        }

        _state.NowMs = atMs;
        RoundMoment moment = new();
        foreach (Actor actor in Bodies.SelectMany(ActorsOf))
        {
            if (actor.Body.Actors.GetValueOrDefault(actor.Id)?.Action is { Holding: false, Phase: < 2 } running
                && running.PhaseEndMs + (running.Phase == 0 ? running.Durations[1] : 0) <= atMs)
            {
                TargetShape? shape = ActionNamed(running.Action).Target;
                moment.Landing[TacticsRounds.KeyOf(actor)] = shape is null || shape.IsAlly ? [] : Aimable(actor, shape, running.Target);
            }
        }

        _state.Moment = moment;
        try
        {
            while (!Over && NextTransition(atMs) is (Actor actor, ActorState state))
            {
                Advance(actor, state);
            }
        }
        finally
        {
            _state.Moment = null;
            Settle(moment);
        }

        return true;
    }

    /// <summary>What waited for a moment's orders to land: whoever they felled falls, the party last, and those still up are cut short.</summary>
    private void Settle(RoundMoment moment)
    {
        foreach ((Actor fallen, Actor? by) in moment.Falls.OrderBy(fall => InParty(fall.Fallen)).ToList())
        {
            if (Down(fallen))
            {
                Fall(fallen, by);
            }
        }

        foreach (Action interrupt in moment.Interruptions.TakeWhile(_ => !Over))
        {
            interrupt();
        }
    }

    /// <summary>Whether <paramref name="actor"/>'s action lands at the moment being played and hasn't yet, so <paramref name="interrupt"/> is asked again after it.</summary>
    private bool LandsFirst(Actor actor, Action interrupt)
    {
        if (_state.Moment is not RoundMoment moment || !moment.Landing.ContainsKey(TacticsRounds.KeyOf(actor)))
        {
            return false;
        }

        moment.Interruptions.Add(interrupt);
        return true;
    }

    private bool BeginOrders(long atMs)
    {
        List<RoundOrder> orders = _state.Pacing.Orders;
        List<RoundOrder> due = orders.Where(order => !order.Begun && order.AtMs <= atMs).ToList();
        if (due.Count == 0)
        {
            return false;
        }

        _state.NowMs = atMs;
        foreach (RoundOrder order in due)
        {
            orders.Remove(order);
            if (SimulationHalted)
            {
                continue;
            }

            Actor? actor = Bodies.SelectMany(ActorsOf).FirstOrDefault(candidate => TacticsRounds.KeyOf(candidate) == order.Key);
            if (order.Action is null)
            {
                if (actor is not null && !IsBodyDown(actor.Body) && !Chooses(actor.Body))
                {
                    orders.Add(order with { AtMs = atMs + Math.Max(Campaign.Clock.StepMs, BehaviorOf(actor.Body)?.ThinkMs ?? 0) });
                }

                continue;
            }

            if (actor is null || Down(actor))
            {
                ReportLost(actor, order, "down", null);
                continue;
            }

            TimedAction action = ActionNamed(order.Action);
            if (StartAction(actor, action, at: order.Target, ordered: true) is not string why)
            {
                if (order.Otherwise is not null)
                {
                    orders.Add(order with { Begun = true });
                }

                continue;
            }

            ReportLost(actor, order, why, order.Otherwise);
            if (order.Otherwise is RoundOrder otherwise)
            {
                orders.Add(otherwise with { AtMs = atMs });
            }
        }

        return true;
    }

    /// <summary>
    /// Has a body no player controls decide what to do; whether one of its members began to act. Until one does it
    /// may turn, come closer or wait, and is asked again.
    /// </summary>
    private bool Chooses(TacticalBody body)
    {
        if (body.Motion is not null)
        {
            return false;
        }

        List<(RunningAction?, long)> before = Doing();
        ThinkSingleBody(body, NowMs);
        return !before.SequenceEqual(Doing());

        List<(RunningAction?, long)> Doing() => ActorsOf(body).Select(actor => (StateOf(actor).Action, StateOf(actor).ReadyMs)).ToList();
    }

    /// <summary>
    /// <paramref name="actor"/>'s action no longer reaches whom it was aimed at as it lands. With a fallback in the order,
    /// it ends there and the fallback begins once they are ready; without one, the action goes on as it would anyway.
    /// </summary>
    private bool FallBack(Actor actor, ActorState state)
    {
        List<RoundOrder> orders = _state.Pacing.Orders;
        string key = TacticsRounds.KeyOf(actor);
        if (orders.FirstOrDefault(order => order.Begun && order.Key == key) is not { Otherwise: RoundOrder otherwise } order)
        {
            return false;
        }

        orders.Remove(order);
        state.Action = null;
        ReportLost(actor, order, "its target is out of reach", otherwise);
        orders.Add(otherwise with { AtMs = Math.Max(NowMs, state.ReadyMs) });
        return true;
    }

    private void ReportLost(Actor? actor, RoundOrder order, string why, RoundOrder? instead)
    {
        string id = actor?.Id ?? order.Key[(order.Key.IndexOf(':') + 1)..];
        string name = actor?.Name ?? Characters.Find(id)?.Name ?? id;
        _context.Emit(new RoundOrderFact(Area.QualifiedId, id, name, ActionNamed(order.Action!).Name, "lost", instead is null ? why : $"{why.TrimEnd('.')}, so {ActionNamed(instead.Action!).Name}", NowMs));
    }
}
