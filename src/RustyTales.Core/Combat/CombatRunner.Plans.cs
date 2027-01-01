using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;

namespace RustyTales.Core.Combat;

/// <summary>
/// Simultaneous turns, the combat's <c>"turns": "simultaneous"</c>. Everyone's turn starts, then everyone gives
/// orders while the clock holds, then the orders land, each at its own moment of the round. What can still be done is
/// worked out for all the orders of a moment before any of them is carried out, and nobody falls or gets away until
/// all of them have been, so two killing blows of the same speed both land. What the clock had due at that moment
/// happens after them. A reaction is part of the order it interrupts.
/// </summary>
public sealed partial class CombatRunner
{
    /// <summary>When an order lands without a <c>lands_at</c>, in hundredths of the round.</summary>
    private const decimal DefaultLandsAt = 50m;

    /// <summary>The round being planned or landing, or null in a fight of turns and between rounds.</summary>
    private RoundPlan? _plan;

    private bool Simultaneous => _combat.Json.TryGetProperty("turns", out JsonElement turns) && turns.GetString() == "simultaneous";

    /// <summary>Whether everyone's turn ends together, with the round, instead of once each has acted.</summary>
    private bool TurnsEndWithRound => IsActionSlotsSchedule || Simultaneous;

    /// <summary>Whether falls and escapes wait for the rest of a moment's orders.</summary>
    private bool Held => _plan is { Held: true };

    /// <summary>
    /// Whether orders land as soon as the time owed has passed. They come before whatever else is due at that
    /// moment, which then runs as the clock moves on.
    /// </summary>
    internal bool OrdersLandNext => _plan is { Stage: RoundPlanStage.Landing, Held: false, Orders.Count: > 0 } plan
        && plan.Orders.Min(order => order.LandsAtMs) <= _roundElapsedMs;

    /// <summary>Whether <paramref name="member"/> is out of the fight, or will be once this moment's orders have landed.</summary>
    private bool IsFalling(Combatant member) =>
        member.Defeated || (Held && (member.Character.Durable.Dead || Evaluate(_combat, "$.defeated", new Scope(member.Creature, null)).Boolean));

    private RoundPlanObservation? ObservePlan() => _plan is null ? null : new RoundPlanObservation(_plan.Stage, _plan.Waiting.ToList(), _plan.Orders.ToList());

    /// <summary>Takes the round one step further.</summary>
    private void TakePlanStep(RoundPlan plan)
    {
        switch (plan.Stage)
        {
            case RoundPlanStage.Starting when _turnIndex < _order.Count:
                BeginTurn(_order[_turnIndex++]);
                break;
            case RoundPlanStage.Starting:
                plan.Stage = RoundPlanStage.Ordering;
                break;
            case RoundPlanStage.Ordering:
                TakeOrders(plan);
                break;
            case RoundPlanStage.Landing:
                LandNext(plan);
                break;
            default:
                FinishRound();
                break;
        }
    }

    /// <summary>
    /// Waits for the next player's fighter who may still give an order. Once there is none, the others choose for
    /// themselves in listing order, from the same state the players saw, so nobody's orders depend on another's.
    /// </summary>
    private void TakeOrders(RoundPlan plan)
    {
        List<Combatant> waiting = Everyone.Where(member => plan.Waiting.Contains(member.Id)).ToList();
        if ((waiting.FirstOrDefault(member => IsAsked(plan, member)) ?? waiting.FirstOrDefault()) is not Combatant actor)
        {
            SetMoments(plan);
            plan.Stage = RoundPlanStage.Landing;
            return;
        }

        _activeActor = actor;
        _turn = actor;
        if (!IsAsked(plan, actor))
        {
            ResolveAutomaticTurn(actor);
            FinishCurrentTurn();
            _phase = CombatPhase.Advancing;
            return;
        }

        CombatDecision decision = BuildDecision(actor);
        if (decision.Actions.Count == 0 && decision.Moves.Count == 0)
        {
            if (plan.Orders.All(order => order.ActorId != actor.Id))
            {
                Record(new TurnSkippedFact(actor.DisplayName, "no action it can take"), subject: actor);
            }

            FinishCurrentTurn();
            return;
        }

        _pendingDecision = decision;
        _phase = CombatPhase.AwaitingAction;
    }

    private static bool IsAsked(RoundPlan plan, Combatant member) =>
        member.Controller == CombatControlMode.Manual && !plan.LeftToThemselves.Contains(member.Id);

    /// <summary>Stops asking the fighter whose orders are wanted now, and goes on with the round.</summary>
    private CombatObservation PassOver()
    {
        _pendingDecision = null;
        _activeActor = null;
        _turn = null;
        _phase = CombatPhase.Advancing;
        return Advance();
    }

    /// <summary>
    /// Turns to the fighter <paramref name="actorId"/>, whose player gives orders out of turn or has more to say.
    /// Returns why it can't, or null.
    /// </summary>
    private string? TurnTo(RoundPlan plan, string actorId)
    {
        if (_activeActor?.Id == actorId)
        {
            return null;
        }

        if (Find(actorId) is not Combatant actor)
        {
            return $"'{actorId}' is not in this fight.";
        }

        if (!plan.Planners.Contains(actorId) || !IsAsked(plan, actor))
        {
            return $"{actor.DisplayName} takes no orders this round.";
        }

        _activeActor = actor;
        _turn = actor;
        _pendingDecision = BuildDecision(actor);
        return null;
    }

    /// <summary>One command while orders are given. Any player's fighter may be named, whoever is asked for.</summary>
    private CombatCommandResult SubmitToPlan(RoundPlan plan, CombatCommand command)
    {
        if (command is CombatCommand.Ready)
        {
            plan.Waiting.RemoveAll(id => IsAsked(plan, Find(id)!));
            return CombatCommandResult.AcceptedResult(PassOver());
        }

        string? actorId = command switch
        {
            CombatCommand.UseAction use => use.ActorId,
            CombatCommand.EndTurn end => end.ActorId,
            CombatCommand.TakeBack takeBack => takeBack.ActorId,
            _ => null,
        };
        if (actorId is null)
        {
            return Refused("The combat command is not supported.");
        }

        (Combatant? asked, CombatDecision? decision) = (_activeActor, _pendingDecision);
        if (TurnTo(plan, actorId) is string refusal)
        {
            return Refused(refusal);
        }

        CombatCommandResult result = command switch
        {
            CombatCommand.UseAction use => SubmitAction(use),
            CombatCommand.EndTurn end => SubmitEndTurn(end),
            _ => TakeBackOrders(plan, _activeActor!),
        };
        if (result.Accepted)
        {
            return result;
        }

        _activeActor = asked;
        _turn = asked;
        _pendingDecision = decision;
        return Refused(result.Reason!);
    }

    /// <summary>Takes back all of <paramref name="actor"/>'s orders and asks for them again.</summary>
    private CombatCommandResult TakeBackOrders(RoundPlan plan, Combatant actor)
    {
        List<PlannedOrder> given = plan.Orders.Where(order => order.ActorId == actor.Id && order.Use is not null).ToList();
        if (given.Count == 0)
        {
            return Refused($"{actor.DisplayName} has given no order to take back.");
        }

        foreach (PlannedOrder order in given)
        {
            plan.Orders.Remove(order);
            GiveBack(actor, order.Cost);
        }

        AskAgain(plan, actor);
        _pendingDecision = BuildDecision(actor);
        return CombatCommandResult.AcceptedResult(Observe());
    }

    private static void AskAgain(RoundPlan plan, Combatant actor)
    {
        if (!plan.Waiting.Contains(actor.Id))
        {
            plan.Waiting.Add(actor.Id);
        }
    }

    /// <summary>Notes an order a player or a behavior gave, once its fallback has been checked too.</summary>
    private CombatCommandResult PlaceOrder(Combatant actor, CheckedUse asked, CombatCommand.UseAction command)
    {
        if (OrderRefusal(actor, asked, command) is string refusal)
        {
            return Refused(refusal);
        }

        PlannedOrder? otherwise = null;
        if (command.Otherwise is CombatCommand.UseAction fallback)
        {
            if (fallback.Otherwise is not null || fallback.ActorId != actor.Id)
            {
                return Refused("A fallback is one other action of the same fighter's, with no fallback of its own.");
            }

            if ((CheckUse(actor, _pendingDecision!, fallback, out CheckedUse? second) ?? OrderRefusal(actor, second!, fallback)) is string problem)
            {
                return Refused($"The fallback can't be ordered: {problem}");
            }

            otherwise = OrderOf(actor, second!.Use, second.Targets, fallback.Path, fallback.Power, chosen: second.Targets.Count > 0, targetCell: fallback.TargetCell);
        }

        RoundPlan plan = _plan!;
        if (!_resolvingBehavior)
        {
            AskAgain(plan, actor);
        }
        else if (IsOrderedOnce(actor, asked.Use))
        {
            _behaviorRejectedActionIds?.Add(asked.Choice.Id);
        }

        AddOrder(plan, actor, OrderOf(actor, asked.Use, asked.Targets, command.Path, command.Power, chosen: asked.Targets.Count > 0, targetCell: command.TargetCell) with { Otherwise = otherwise });
        _pendingDecision = null;
        return CombatCommandResult.AcceptedResult(AdvanceAfterAction());
    }

    /// <summary>Why a use can't be ordered at the power, or along the path, it was asked for.</summary>
    private string? OrderRefusal(Combatant actor, CheckedUse asked, CombatCommand.UseAction command)
    {
        CombatActionChoice choice = asked.Choice;
        if (command.Power is int power && choice.PowerMin is int least && choice.PowerMax is int most && (power < least || power > most))
        {
            return $"{choice.Name} can only be cast at power {least}–{most} (requested {power}).";
        }

        return asked.FreeMove && !CanMoveAlong(actor, asked.Use, choice, command.Path!, command.Power ?? choice.PowerDefault ?? 1, choice.PowerMax ?? 1, preview: true)
            ? PathRefusal
            : null;
    }

    private PlannedOrder OrderOf(Combatant actor, UseOption use, IReadOnlyList<Combatant> targets, IReadOnlyList<Cell>? path, int? power, bool chosen, Cell? targetCell = null) => new(
        actor.Id,
        0,
        use.Name,
        CaptureUse(actor, use),
        use.Action.Json.GetProperty("cost").EnumerateObject().ToDictionary(cost => cost.Name, cost => cost.Value.GetInt32()),
        targets.Select(target => target.Id).ToList(),
        path,
        power,
        chosen,
        TargetCell: targetCell);

    /// <summary>Adds an order after its fighter's others, keeping every fighter's together in listing order, and takes what it costs from the budget.</summary>
    private void AddOrder(RoundPlan plan, Combatant actor, PlannedOrder order)
    {
        foreach ((string budget, int amount) in order.Cost)
        {
            actor.Budget[budget] -= amount;
        }

        int index = plan.Orders.Where(given => given.ActorId == actor.Id).Select(given => given.Index + 1).DefaultIfEmpty(0).Max();
        plan.Orders.Add(order with { Index = index });
        List<string> listed = Everyone.Select(member => member.Id).ToList();
        plan.Orders = plan.Orders.OrderBy(given => listed.IndexOf(given.ActorId)).ThenBy(given => given.Index).ToList();
    }

    private static void GiveBack(Combatant actor, IReadOnlyDictionary<string, int> cost)
    {
        foreach ((string budget, int amount) in cost)
        {
            actor.Budget[budget] = actor.Budget.GetValueOrDefault(budget) + amount;
        }
    }

    /// <summary>Takes what <see cref="GiveBack"/> gave.</summary>
    private static void TakeBack(Combatant actor, IReadOnlyDictionary<string, int> cost)
    {
        foreach ((string budget, int amount) in cost)
        {
            actor.Budget[budget] -= amount;
        }
    }

    /// <summary><paramref name="actor"/> gets away: at once, or in simultaneous turns as its order for the round.</summary>
    private void Flee(Combatant actor)
    {
        if (_plan is RoundPlan plan)
        {
            AddOrder(plan, actor, new PlannedOrder(actor.Id, 0, "Flee", null, new Dictionary<string, int>(), []));
        }
        else
        {
            Escape(actor);
        }
    }

    /// <summary>Gives a fighter's orders by the rules' own choice, until its budget is spent.</summary>
    private void ChooseOrders(RoundPlan plan, Combatant actor)
    {
        List<UseOption> ordered = [];
        while (Choose(actor, ordered) is { } selected)
        {
            AddOrder(plan, actor, OrderOf(actor, selected.Use, selected.Targets, path: null, power: null, chosen: false));
            if (IsOrderedOnce(actor, selected.Use))
            {
                ordered.Add(selected.Use);
            }
        }

        if (plan.Orders.All(order => order.ActorId != actor.Id))
        {
            Record(new TurnSkippedFact(actor.DisplayName, "no action it can take"), subject: actor);
        }
    }

    /// <summary>
    /// Whether a fighter that chooses for itself orders <paramref name="use"/> no more than once a round: one that costs
    /// no budget could be chosen forever, and a spell or a charge is only paid for as it lands, when there may be no more.
    /// </summary>
    private static bool IsOrderedOnce(Combatant actor, UseOption use) =>
        use.Spell is not null
        || use.DeviceSpell is not null
        || actor.ItemCharges(use) is not null
        || use.Action.Json.GetProperty("cost").EnumerateObject().All(cost => cost.Value.GetInt32() == 0);

    /// <summary>Works out when each order lands, now that all are given, so that a speed may be rolled.</summary>
    private void SetMoments(RoundPlan plan)
    {
        for (int index = 0; index < plan.Orders.Count; index++)
        {
            PlannedOrder order = plan.Orders[index];
            Combatant actor = Find(order.ActorId)!;
            int rollsBefore = _dice.Rolls.Count;
            decimal at = decimal.Round(RoundMs * Math.Clamp(LandsAt(actor, order), 0m, 100m) / 100m, ShareDecimals);
            if (index > 0 && plan.Orders[index - 1].ActorId == order.ActorId)
            {
                at = Math.Max(at, plan.Orders[index - 1].LandsAtMs!.Value);
            }

            plan.Orders[index] = order with { LandsAtMs = at };
            if (_dice.Rolls.Count > rollsBefore)
            {
                Record(new OrderMomentFact(actor.DisplayName, order.Name, at / 1000m), rollsBefore, actor);
            }
        }
    }

    private decimal LandsAt(Combatant actor, PlannedOrder order)
    {
        UseOption? use = UseOf(actor, order);
        decimal baseMoment = use is not null && use.Action.Json.TryGetProperty("lands_at", out _)
            ? Number(use.Action, "$.lands_at", new Scope(actor.Creature, null, use.Parameters, Item: use.ItemCopy))
            : (_combat.Json.TryGetProperty("lands_at", out _) ? Number(_combat, "$.lands_at", new Scope(actor.Creature, null)) : DefaultLandsAt);
        decimal extraDelay = use is not null ? ComputeActionDelay(actor, use) : 0m;
        return baseMoment + extraDelay;
    }

    private UseOption? UseOf(Combatant actor, PlannedOrder order) => order.Use is CombatUseState use ? RestoreCommittedUse(actor, use) : null;

    /// <summary>
    /// The next thing to happen as orders land: the next order of this moment, then who fell to them, then the reactions
    /// to that, then the clock moves to the next moment.
    /// </summary>
    private void LandNext(RoundPlan plan)
    {
        if (plan.Landing.Count > 0)
        {
            LandingOrder landing = plan.Landing[0];
            plan.Landing.RemoveAt(0);
            CarryOut(plan, landing);
        }
        else if (plan.Held)
        {
            SettleFalls(plan);
        }
        else if (plan.Falls.Count > 0)
        {
            PlannedFall fall = plan.Falls[0];
            plan.Falls.RemoveAt(0);
            ReactToFall(Find(fall.FallenId)!.Side, Find(fall.ById)!, after: null);
        }
        else if (plan.Orders.Count == 0)
        {
            EndPlan(plan);
        }
        else if (plan.Orders.Min(order => order.LandsAtMs!.Value) is decimal at && at > _roundElapsedMs)
        {
            Owe(at - _roundElapsedMs, _timeStop is not null);
        }
        else
        {
            GatherOrders(plan);
        }
    }

    /// <summary>
    /// Finds out which orders can be carried out at this moment, before any of them is. A fighter's second one lands after
    /// everyone's first, whatever those did to the fighter.
    /// </summary>
    private void GatherOrders(RoundPlan plan)
    {
        List<(PlannedOrder Order, int Place)> due = plan.Orders
            .Where(order => order.LandsAtMs <= _roundElapsedMs)
            .GroupBy(order => order.ActorId)
            .SelectMany(orders => orders.Select((order, place) => (Order: order, Place: place)))
            .OrderBy(entry => entry.Place)
            .ToList();
        foreach ((PlannedOrder order, int place) in due)
        {
            plan.Orders.Remove(order);
            Combatant actor = Find(order.ActorId)!;
            string? problem = WhyItCannotAct(actor);
            if (problem is null && order.Use is null)
            {
                plan.Landing.Add(new LandingOrder(order, null));
                continue;
            }

            if (problem is null && place > 0)
            {
                GiveBack(actor, order.Cost);
                CheckLanding(actor, order, out LandingOrder? atFirst);
                TakeBack(actor, order.Cost);
                plan.Landing.Add(new LandingOrder(order, null, Later: true, atFirst));
                continue;
            }

            GiveBack(actor, order.Cost);
            LandingOrder? landing = null;
            if ((problem ?? CheckLanding(actor, order, out landing)) is not string reason)
            {
                plan.Landing.Add(landing!);
            }
            else if (problem is null && order.Otherwise is PlannedOrder otherwise && CheckLanding(actor, otherwise, out landing) is null)
            {
                Record(new OrderLostFact(actor.DisplayName, order.Name, reason, otherwise.Name), subject: actor);
                plan.Landing.Add(landing!);
            }
            else
            {
                Record(new OrderLostFact(actor.DisplayName, order.Name, reason), subject: actor);
                continue;
            }

            Spend(actor, UseOf(actor, plan.Landing[^1].Order)!.Action);
        }

        plan.Held = plan.Landing.Count > 0;
    }

    private string? WhyItCannotAct(Combatant actor) =>
        actor.Escaped ? "gone"
        : actor.Defeated ? "down"
        : IsFrozenByTimeStop(actor) ? "time stopped"
        : PreventingCondition(actor)?.Name.ToLowerInvariant();

    private static Definition? PreventingCondition(Combatant actor) => actor.Creature.Conditions.FirstOrDefault(condition =>
        condition.Json.TryGetProperty("prevents_actions", out JsonElement prevents) && prevents.GetBoolean());

    /// <summary>
    /// Checks an order against what its fighter can do now. One at a whole side or group takes in whoever is in it now,
    /// and one at several targets goes on without those out of reach. Returns why it is impossible, or null.
    /// </summary>
    private string? CheckLanding(Combatant actor, PlannedOrder order, out LandingOrder? landing)
    {
        landing = null;
        CombatDecision decision = BuildDecision(actor);
        CombatActionChoice? choice = UseOf(actor, order) is UseOption use && UseId(actor, use) is string id
            ? decision.Actions.FirstOrDefault(action => action.Id == id)
            : null;
        if (choice is null)
        {
            string reason = decision.UnavailableActions?.FirstOrDefault(action => action.Name == order.Name)?.Reason ?? "It can no longer be done";
            return char.ToLowerInvariant(reason[0]) + reason[1..];
        }

        List<string> targets = choice.TargetKind switch
        {
            "all_enemies" or "all_allies" => choice.Targets.Select(target => target.Id).ToList(),
            "enemy_group" or "ally_group" => choice.Targets
                .Where(target => order.TargetIds.Any(aimed => Find(aimed)?.Group == Find(target.Id)!.Group))
                .Select(target => target.Id)
                .ToList(),
            _ => order.TargetIds.Where(aimed => aimed == actor.Id && order.Path is not null || choice.Targets.Any(target => target.Id == aimed)).ToList(),
        };
        if (targets.Count == 0 && order.TargetIds.Count > 0)
        {
            Combatant? aimed = Find(order.TargetIds[0]);
            return aimed is null or { Escaped: true } ? "its target is gone"
                : aimed.Defeated ? $"{aimed.DisplayName} is down"
                : $"{aimed.DisplayName} is out of reach";
        }

        // Someone aimed at may have moved, and then the way there is another.
        PlannedOrder now = order with { TargetIds = targets };
        string? problem = CheckUse(actor, decision, CommandOf(now, choice), out _);
        if (problem is not null && order.Path is not null && !choice.IsMoveAction)
        {
            now = now with { Path = null };
            problem = CheckUse(actor, decision, CommandOf(now, choice), out _);
        }

        if (problem is null)
        {
            landing = new LandingOrder(now, choice);
        }

        return problem;
    }

    private static CombatCommand.UseAction CommandOf(PlannedOrder order, CombatActionChoice choice) =>
        new(order.ActorId, choice.Id, order.TargetIds, order.Path, order.Power, TargetCell: order.TargetCell);

    /// <summary>Carries out an order that was found possible, paying for it now.</summary>
    private void CarryOut(RoundPlan plan, LandingOrder landing)
    {
        PlannedOrder order = landing.Order;
        Combatant actor = Find(order.ActorId)!;
        _activeActor = actor;
        _turn = actor;
        if (landing.Later)
        {
            CarryOutLater(actor, landing);
        }
        else if (landing.Choice is not CombatActionChoice choice)
        {
            Escape(actor);
        }
        else if (Perform(actor, order, choice) is string reason)
        {
            Record(new OrderLostFact(actor.DisplayName, order.Name, reason), subject: actor);
        }

        FinishCurrentTurn();
    }

    /// <summary>
    /// Carries out an order that follows another of the same fighter's at the same moment: as it is possible after that
    /// one, else as it was when the moment began, else its fallback.
    /// </summary>
    private void CarryOutLater(Combatant actor, LandingOrder landing)
    {
        PlannedOrder order = landing.Order;
        GiveBack(actor, order.Cost);
        string? reason = CheckLanding(actor, order, out LandingOrder? now);
        foreach (LandingOrder possible in new[] { now, landing.AtFirst }.OfType<LandingOrder>())
        {
            Spend(actor, UseOf(actor, possible.Order)!.Action);
            string? refused = Perform(actor, possible.Order, possible.Choice!);
            if (refused is null)
            {
                return;
            }

            reason ??= refused;
        }

        if (order.Otherwise is not PlannedOrder otherwise || CheckLanding(actor, otherwise, out LandingOrder? instead) is not null)
        {
            Record(new OrderLostFact(actor.DisplayName, order.Name, reason!), subject: actor);
            return;
        }

        Record(new OrderLostFact(actor.DisplayName, order.Name, reason!, otherwise.Name), subject: actor);
        Spend(actor, UseOf(actor, instead!.Order)!.Action);
        if (Perform(actor, instead.Order, instead.Choice!) is string failed)
        {
            Record(new OrderLostFact(actor.DisplayName, otherwise.Name, failed), subject: actor);
        }
    }

    /// <summary>Returns why the order came to nothing after all, or null once it has been carried out.</summary>
    private string? Perform(Combatant actor, PlannedOrder order, CombatActionChoice choice)
    {
        if (UseOf(actor, order) is not UseOption use)
        {
            return "it can no longer be done";
        }

        GiveBack(actor, order.Cost);
        if (!TryChooseUsePower(actor, use, order.Power, out int power, out int maxPower, out string? problem))
        {
            return problem;
        }

        using SpellInUse spell = UseSpell(use.Spell ?? use.DeviceSpell, power, maxPower);
        List<Combatant> targets = order.TargetIds.Select(id => Find(id)!).ToList();
        IReadOnlyList<Cell>? path = order.Path;
        if (path is not null)
        {
            // Someone else may have moved into the way at this same moment.
            bool open = choice.IsMoveAction && (targets.Count == 0 || targets[0] == actor)
                ? FreeMoveChoices(actor, use, preview: true, powerOverride: power, maxPowerOverride: maxPower).Any(move => move.Path.SequenceEqual(path))
                : MoveChoices(actor, use, targets[0], preview: true).Any(move => move.Path.SequenceEqual(path));
            if (!open && choice.IsMoveAction)
            {
                return "the way is blocked";
            }

            path = open ? path : null;
        }

        if (targets.Count == 0 && order.TargetCell is null && !HasAreaShape(use))
        {
            targets = HasMaximumTargets(use.Action) ? choice.Targets.Select(target => Find(target.Id)!).ToList() : [actor];
        }

        if (CommitPrice(actor, use, ref choice, power, maxPower, out IReadOnlyDictionary<string, decimal>? costs, out IReadOnlyDictionary<string, decimal>? poolCosts) is CombatCommandResult unpaid)
        {
            return unpaid.Reason;
        }

        ResolveChosenAction(
            actor,
            use,
            targets,
            path,
            committedPortions: choice.PortionCount,
            committedSpellCosts: costs,
            committedSpellPoolCosts: poolCosts,
            explicitTargets: order.Chosen,
            targetCell: order.TargetCell);
        return null;
    }

    /// <summary>Works out who is down, and who got away, now that every order of the moment has been carried out. The orders of the fallen are lost.</summary>
    private void SettleFalls(RoundPlan plan)
    {
        plan.Held = false;
        foreach (Combatant member in Everyone.ToList())
        {
            if (CheckDefeated(member) && plan.HarmedBy.TryGetValue(member.Id, out string? by))
            {
                plan.Falls.Add(new PlannedFall(member.Id, by));
            }
        }

        foreach (string id in plan.Leaving.ToList())
        {
            if (Find(id) is { Defeated: false } leaving)
            {
                Escape(leaving);
            }
        }

        plan.Leaving.Clear();
        plan.HarmedBy.Clear();
        foreach (PlannedOrder order in plan.Orders.Where(order => Find(order.ActorId)!.Defeated).ToList())
        {
            plan.Orders.Remove(order);
            Combatant actor = Find(order.ActorId)!;
            Record(new OrderLostFact(actor.DisplayName, order.Name, WhyItCannotAct(actor)!), subject: actor);
        }

        ClearTimeStopIfCasterDefeated();
    }

    /// <summary>Lets the rest of the round pass, with what is due at the moment it has reached, whether or not the fight is over.</summary>
    private void EndPlan(RoundPlan plan)
    {
        plan.Stage = RoundPlanStage.Over;
        plan.Orders.Clear();
        plan.Falls.Clear();
        Owe(Math.Max(0m, RoundMs - _roundElapsedMs), _timeStop is not null);
    }
}
