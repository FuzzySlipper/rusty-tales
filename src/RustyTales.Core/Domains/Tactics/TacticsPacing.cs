using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Domains.Tactics;

/// <summary>
/// Recovery-ordered turn-based pacing over the live <see cref="TacticsState"/> (no separate combat
/// scene, no duplicated actor state): fast actors act multiple times inside a round whose length is
/// the slowest combatant's action duration, followed by a round-end party movement-budget phase
/// where turning/facing is free. World time holds whenever awaiting a player turn order or during
/// an idle movement phase, and toggling back to real-time releases the hold with zero state loss.
/// </summary>
internal static class TacticsPacing
{
    public sealed record OrderEntry(
        string ActorKey,
        string BodyId,
        string ActorId,
        string Name,
        bool IsParty,
        long RemainingMs,
        bool Waiting,
        bool Current);

    private const long MinRoundLengthMs = 1000;
    private const long DefaultTurnCostMs = 1000;

    /// <summary>Whether the campaign clock should pause because turn-based tactics is awaiting player input.</summary>
    public static bool IsHoldingClock(CampaignRunner runner)
    {
        if (TacticsDomain.Find(runner.State.Domains) is not TacticsState state || !state.Pacing.IsHolding)
        {
            return false;
        }

        // Hold while the player chooses an action or gives orders, and during the movement phase (until they step or end it).
        return state.Pacing.Phase is "action" or "orders" or "movement";
    }

    /// <summary>Why the party can't walk now: it is time to act or to give orders, or its movement is spent.</summary>
    public static string? MoveRefusal(CampaignRunner runner)
    {
        if (TacticsDomain.Find(runner.State.Domains) is not TacticsState state || !state.Pacing.IsHolding)
        {
            return null;
        }

        if (state.Pacing.Phase == "action")
        {
            string? actorId = state.Pacing.CurrentActor is string current ? DisplayActorKey(current) : null;
            string who = actorId is null ? "the active combatant" : runner.State.Characters.AllCharacters.Find(actorId)?.Name ?? actorId;
            return $"Turn-based action phase: waiting for {who} to act (or pass/wait-turn; turning is free).";
        }

        if (state.Pacing.Phase is "orders" or "landing")
        {
            return "Simultaneous turns: everyone moves after the round's orders have played out (turning is free).";
        }

        if (state.Pacing.Phase == "movement" && state.Pacing.MovementLeftMs <= 0)
        {
            return "No movement budget left this round; use end-move to begin the next round.";
        }

        return null;
    }

    /// <summary>Spends movement budget during the turn-based movement phase; starts next round when exhausted.</summary>
    public static void SpendMovement(CampaignRunner runner, long spentMs, DiceRoller dice, List<PlayFact> facts)
    {
        if (TacticsDomain.Find(runner.State.Domains) is not TacticsState state
            || !state.Pacing.IsHolding
            || state.Pacing.Phase != "movement"
            || spentMs <= 0)
        {
            return;
        }

        state.Pacing.MovementLeftMs = Math.Max(0, state.Pacing.MovementLeftMs - spentMs);
        if (state.Pacing.MovementLeftMs == 0)
        {
            CampaignContext ctx = new(runner, dice, facts);
            if (TacticalWorld.Open(ctx, runner.State.Clock.PresentMs) is TacticalWorld world)
            {
                EndMovement(world, runner, dice, facts);
            }
        }
    }

    /// <summary>
    /// Switches between real time, recovery-ordered turns (<c>turn</c>) and simultaneous turns over the same
    /// <see cref="TacticsState"/>; <c>toggle</c> leaves turns, or takes them as the ruleset's combat does. A change drops the round and its orders; actions already begun go on.
    /// </summary>
    public static void SetMode(TacticalWorld world, CampaignRunner runner, string mode, DiceRoller dice, List<PlayFact> facts)
    {
        TacticsPacingState p = TacticsDomain.StateOf(runner.State.Domains).Pacing;
        bool turnBased = mode == "toggle" ? !p.TurnBased : mode != "real_time";
        bool simultaneous = turnBased && (mode == "simultaneous" || (mode == "toggle" && DefeatedRule.SimultaneousTurns(runner.Rules)));
        p.Chosen = true;
        if (p.Simultaneous != simultaneous)
        {
            bool fell = p.PartyFell;
            p.ResetRoundState();
            p.Simultaneous = simultaneous;
            if (fell)
            {
                p.TurnBased = turnBased;
                runner.PartyStatus.Defeat(dice, facts);
                return;
            }
        }

        if (!turnBased)
        {
            p.TurnBased = false;
            p.ResetRoundState();
            facts.Add(new TacticsPacingFact(world.Setup.Area.QualifiedId, false, 0, "none", null, 0));
            return;
        }

        p.TurnBased = true;
        if (p.Phase == "none")
        {
            BeginRound(world, p, round: 1, runner.State.Clock.PresentMs);
        }

        DriveUntilPlayerOrMovement(world, runner, dice, facts);
    }

    /// <summary>Called after a party member commits an action during turn-based mode.</summary>
    public static void OnPartyActed(TacticalWorld world, CampaignRunner runner, string actorId, DiceRoller dice, List<PlayFact> facts)
    {
        TacticsPacingState p = TacticsDomain.StateOf(runner.State.Domains).Pacing;
        if (!p.IsHolding || p.Phase != "action")
        {
            return;
        }

        string key = ActorKey(world.Setup.Party?.Id ?? "party", actorId);
        if (p.CurrentActor is not null && !string.Equals(p.CurrentActor, key, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        p.ActedAtMoment.Add(key);
        p.WaitingThisRound.Remove(key);
        p.CurrentActor = null;
        DriveUntilPlayerOrMovement(world, runner, dice, facts);
    }

    /// <summary>Passes the current party member's turn: forfeits the round and charges default recovery.</summary>
    public static string? SkipCurrentTurn(TacticalWorld world, CampaignRunner runner, DiceRoller dice, List<PlayFact> facts)
    {
        TacticsPacingState p = TacticsDomain.StateOf(runner.State.Domains).Pacing;
        if (!p.IsHolding || p.Phase != "action" || p.CurrentActor is null)
        {
            return "not waiting for a party turn in turn-based mode.";
        }

        (TacticalWorld.Actor? actor, bool isParty) = ResolveActorByKey(world, p.CurrentActor);
        if (actor is null || !isParty)
        {
            return "no active party member turn to pass.";
        }

        long cost = DefaultActionDurationMs(world, actor);
        long nowMs = runner.State.Clock.PresentMs;
        if (!actor.Body.Actors.TryGetValue(actor.Id, out ActorState? st))
        {
            st = new ActorState();
            actor.Body.Actors[actor.Id] = st;
        }

        st.ReadyMs = Math.Max(st.ReadyMs, nowMs + cost);
        p.ActedAtMoment.Add(p.CurrentActor);
        p.SkippedThisRound.Add(p.CurrentActor);
        p.WaitingThisRound.Remove(p.CurrentActor);
        p.CurrentActor = null;
        DriveUntilPlayerOrMovement(world, runner, dice, facts);
        return null;
    }

    /// <summary>Defers the current party member's turn once to the end of this round.</summary>
    public static string? WaitCurrentTurn(TacticalWorld world, CampaignRunner runner, DiceRoller dice, List<PlayFact> facts)
    {
        TacticsPacingState p = TacticsDomain.StateOf(runner.State.Domains).Pacing;
        if (p.Simultaneous)
        {
            return "simultaneous turns have no order to wait in; pass does nothing this round.";
        }

        if (!p.IsHolding || p.Phase != "action" || p.CurrentActor is null)
        {
            return "not waiting for a party turn in turn-based mode.";
        }

        if (!p.WaitedThisRound.Add(p.CurrentActor))
        {
            return "this actor already deferred its turn once this round.";
        }

        p.WaitingThisRound.Add(p.CurrentActor);
        p.CurrentActor = null;
        DriveUntilPlayerOrMovement(world, runner, dice, facts);
        return null;
    }

    /// <summary>Ends the round-end party movement phase and starts the next round.</summary>
    public static string? EndMovement(TacticalWorld world, CampaignRunner runner, DiceRoller dice, List<PlayFact> facts)
    {
        TacticsPacingState p = TacticsDomain.StateOf(runner.State.Domains).Pacing;
        if (!p.IsHolding || p.Phase != "movement")
        {
            return "not in the turn-based movement phase.";
        }

        BeginRound(world, p, p.Round + 1, runner.State.Clock.PresentMs);
        DriveUntilPlayerOrMovement(world, runner, dice, facts);
        return null;
    }

    /// <summary>Checks whether <paramref name="actor"/> is allowed to start an action right now under turn-based pacing.</summary>
    public static string? ActionTurnRefusal(TacticalWorld world, TacticsState state, TacticalWorld.Actor actor)
    {
        TacticsPacingState p = state.Pacing;
        if (!p.IsHolding || !world.PlacementOf(actor.Body).Party)
        {
            return null;
        }

        if (p.Phase == "movement")
        {
            return "currently in the movement phase; finish moving or use end-move to start the next round.";
        }

        if (p.Phase == "landing")
        {
            return "this round's orders are playing out.";
        }

        string key = ActorKey(actor.Body.Id, actor.Id);
        if (p.CurrentActor is not null && !string.Equals(p.CurrentActor, key, StringComparison.OrdinalIgnoreCase))
        {
            string who = ResolveActorByKey(world, p.CurrentActor).Actor?.Name ?? DisplayActorKey(p.CurrentActor);
            return $"it is {who}'s turn, not {actor.Name}'s.";
        }

        return null;
    }

    /// <summary>Recomputes the ascending recovery-ordered turn queue from live <see cref="TacticsState"/>.</summary>
    public static List<OrderEntry> ComputeOrder(TacticalWorld world, TacticsState state, long nowMs)
    {
        TacticsPacingState p = state.Pacing;
        List<OrderEntry> entries = [];
        foreach ((TacticalWorld.Actor actor, bool isParty) in EngagedActors(world))
        {
            string key = ActorKey(actor.Body.Id, actor.Id);
            long rem = RemainingRecoveryMs(actor, nowMs);
            entries.Add(new OrderEntry(
                key,
                actor.Body.Id,
                actor.Id,
                actor.Name,
                isParty,
                rem,
                p.WaitingThisRound.Contains(key),
                string.Equals(p.CurrentActor, key, StringComparison.Ordinal)));
        }

        return entries.OrderBy(e => e.RemainingMs).ToList();
    }

    /// <summary>Builds the JSON projection slice for active turn-based pacing.</summary>
    public static JsonObject ProjectPacing(TacticalWorld world, TacticsState state, long nowMs)
    {
        TacticsPacingState p = state.Pacing;
        JsonObject obj = new()
        {
            ["turn_based"] = p.TurnBased,
            ["round"] = p.Round,
            ["phase"] = p.Phase,
            ["round_elapsed_ms"] = p.RoundElapsedMs,
            ["round_length_ms"] = p.RoundLengthMs,
            ["movement_left_ms"] = p.MovementLeftMs,
        };
        if (p.Simultaneous)
        {
            obj["simultaneous"] = true;
            obj["waiting"] = new JsonArray(p.Phase == "orders" ? TacticsRounds.Waiting(world, p).Select(actor => (JsonNode)actor.Id).ToArray() : []);
            obj["orders"] = new JsonArray(p.Orders.Where(order => order.Action is not null).Select(order => (JsonNode)OrderJson(order)).ToArray());
        }

        if (p.CurrentActor is string cur)
        {
            obj["current_actor_id"] = DisplayActorKey(cur);
            obj["current_actor"] = ResolveActorByKey(world, cur).Actor?.Name ?? DisplayActorKey(cur);
        }

        JsonArray order = [];
        foreach (OrderEntry entry in ComputeOrder(world, state, nowMs))
        {
            order.Add((JsonNode?)new JsonObject
            {
                ["actor"] = entry.Name,
                ["actor_id"] = entry.ActorId,
                ["body"] = entry.BodyId,
                ["party"] = entry.IsParty,
                ["remaining_ms"] = entry.RemainingMs,
                ["waiting"] = entry.Waiting,
                ["current"] = entry.Current,
            });
        }

        obj["order"] = order;
        return obj;
    }

    private static JsonObject OrderJson(RoundOrder order)
    {
        JsonObject json = new() { ["actor_id"] = DisplayActorKey(order.Key), ["action"] = order.Action };
        if (order.Target is not null)
        {
            json["target"] = order.Target;
        }

        if (order.Otherwise is RoundOrder otherwise)
        {
            json["otherwise"] = OrderJson(otherwise);
        }

        return json;
    }

    /// <summary>Whether the party and someone it is at odds with both still stand here.</summary>
    public static bool IsEngaged(TacticalWorld world)
    {
        List<(TacticalWorld.Actor Actor, bool IsParty)> engaged = EngagedActors(world);
        return engaged.Any(e => e.IsParty) && engaged.Any(e => !e.IsParty);
    }

    public static void BeginRound(TacticalWorld world, TacticsPacingState p, int round, long nowMs)
    {
        List<(TacticalWorld.Actor Actor, bool IsParty)> engaged = EngagedActors(world);
        bool hasHostile = engaged.Any(e => !e.IsParty);
        bool hasParty = engaged.Any(e => e.IsParty);
        bool over = p.Simultaneous && round > 1 && !world.IsPlayerNoticed();
        if (!hasHostile || !hasParty || over)
        {
            p.ResetRoundState();
            return;
        }

        long maxRecovery = MinRoundLengthMs;
        foreach ((TacticalWorld.Actor actor, _) in engaged)
        {
            long dur = DefaultActionDurationMs(world, actor);
            if (dur > maxRecovery)
            {
                maxRecovery = dur;
            }
        }

        p.Round = round;
        p.Phase = p.Simultaneous ? "orders" : "action";
        p.Orders.Clear();
        p.RoundElapsedMs = 0;
        p.RoundLengthMs = (p.Simultaneous ? world.CombatRoundMs : null) ?? maxRecovery;
        p.MovementLeftMs = 0;
        p.CurrentActor = null;
        p.ActedAtMoment.Clear();
        p.SkippedThisRound.Clear();
        p.WaitingThisRound.Clear();
        p.WaitedThisRound.Clear();
    }

    private static void DriveUntilPlayerOrMovement(TacticalWorld world, CampaignRunner runner, DiceRoller dice, List<PlayFact> facts)
    {
        TacticsState state = TacticsDomain.StateOf(runner.State.Domains);
        TacticsPacingState p = state.Pacing;
        if (!p.TurnBased)
        {
            return;
        }

        if (p.Simultaneous)
        {
            TacticsRounds.Ask(world, runner, facts);
            return;
        }

        for (int guard = 0; guard < 64; guard++)
        {
            if (runner.State.Ended)
            {
                p.ResetRoundState();
                return;
            }

            List<(TacticalWorld.Actor Actor, bool IsParty)> engaged = EngagedActors(world);
            if (!engaged.Any(e => !e.IsParty) || !engaged.Any(e => e.IsParty))
            {
                p.ResetRoundState();
                facts.Add(new TacticsPacingFact(world.Setup.Area.QualifiedId, p.TurnBased, 0, "none", null, 0));
                return;
            }

            if (p.Phase == "none")
            {
                BeginRound(world, p, 1, runner.State.Clock.PresentMs);
            }

            if (p.Phase == "movement")
            {
                facts.Add(new TacticsPacingFact(world.Setup.Area.QualifiedId, true, p.Round, "movement", null, p.MovementLeftMs));
                return;
            }

            if (p.CurrentActor is not null)
            {
                (TacticalWorld.Actor? curActor, bool curIsParty) = ResolveActorByKey(world, p.CurrentActor);
                if (curActor is not null && curIsParty)
                {
                    facts.Add(new TacticsPacingFact(world.Setup.Area.QualifiedId, true, p.Round, "action", curActor.Name, 0));
                    return;
                }

                p.CurrentActor = null;
            }

            long nowMs = runner.State.Clock.PresentMs;
            long left = Math.Max(0, p.RoundLengthMs - p.RoundElapsedMs);
            (TacticalWorld.Actor Actor, bool IsParty)? best = null;
            string? bestKey = null;
            long bestDue = long.MaxValue;
            bool bestWaiting = false;

            foreach ((TacticalWorld.Actor candidate, bool isParty) in engaged)
            {
                string key = ActorKey(candidate.Body.Id, candidate.Id);
                if (p.SkippedThisRound.Contains(key))
                {
                    continue;
                }

                long rem = RemainingRecoveryMs(candidate, nowMs);
                if (rem == 0 && p.ActedAtMoment.Contains(key))
                {
                    continue;
                }

                bool waiting = p.WaitingThisRound.Contains(key);
                long wants = waiting ? left : rem;
                if (wants > left)
                {
                    continue;
                }

                bool isBetter = best is null
                    || wants < bestDue
                    || (wants == bestDue && !waiting && bestWaiting);
                if (isBetter)
                {
                    best = (candidate, isParty);
                    bestKey = key;
                    bestDue = wants;
                    bestWaiting = waiting;
                }
            }

            if (best is null || bestKey is null)
            {
                // Remainder of round elapses on the one clock, then party gets its movement-budget phase.
                if (left > 0)
                {
                    runner.AdvanceClockForPacing(left, DeterministicRandom.Shared, facts);
                }

                p.RoundElapsedMs = p.RoundLengthMs;
                p.Phase = "movement";
                p.MovementLeftMs = world.Setup.TurnMovementMs;
                p.CurrentActor = null;
                facts.Add(new TacticsPacingFact(world.Setup.Area.QualifiedId, true, p.Round, "movement", null, p.MovementLeftMs));
                return;
            }

            if (bestDue > 0)
            {
                runner.AdvanceClockForPacing(bestDue, DeterministicRandom.Shared, facts);
                p.ActedAtMoment.Clear();
                p.RoundElapsedMs += bestDue;
            }

            // Re-verify actor is still alive after advancing clock (e.g., an in-flight projectile may have downed it).
            if (ResolveActorByKey(world, bestKey).Actor is null)
            {
                continue;
            }

            p.CurrentActor = bestKey;
            if (best.Value.IsParty)
            {
                facts.Add(new TacticsPacingFact(world.Setup.Area.QualifiedId, true, p.Round, "action", best.Value.Actor.Name, 0));
                return;
            }

            // Execute this character actor's turn on the live tactical world, then advance to the next turn.
            ExecuteTurn(world, runner, best.Value.Actor, bestKey);
            p.ActedAtMoment.Add(bestKey);
            p.WaitingThisRound.Remove(bestKey);
            p.CurrentActor = null;
        }
    }

    private static void ExecuteTurn(TacticalWorld world, CampaignRunner runner, TacticalWorld.Actor actor, string key)
    {
        long nowMs = runner.State.Clock.PresentMs;
        world.ThinkSingleBody(actor.Body, nowMs);

        // Ensure the character owes at least one action/turn recovery so it doesn't spin infinitely at 0ms.
        if (RemainingRecoveryMs(actor, nowMs) == 0)
        {
            if (!actor.Body.Actors.TryGetValue(actor.Id, out ActorState? st))
            {
                st = new ActorState();
                actor.Body.Actors[actor.Id] = st;
            }

            st.ReadyMs = Math.Max(st.ReadyMs, nowMs + DefaultActionDurationMs(world, actor));
        }
    }

    private static List<(TacticalWorld.Actor Actor, bool IsParty)> EngagedActors(TacticalWorld world)
    {
        List<(TacticalWorld.Actor Actor, bool IsParty)> list = [];
        TacticalBody? partyBody = world.Setup.Party is BodyPlacement pp ? world.Body(pp.Id) : null;

        if (partyBody is not null)
        {
            foreach (TacticalWorld.Actor member in world.ActorsOf(partyBody))
            {
                if (!world.IsActorDown(member))
                {
                    list.Add((member, true));
                }
            }
        }

        foreach (TacticalBody body in world.Bodies)
        {
            if (body == partyBody)
            {
                continue;
            }

            if (partyBody is not null && !world.IsHostile(partyBody, body) && !world.IsHostile(body, partyBody))
            {
                continue;
            }

            foreach (TacticalWorld.Actor foe in world.ActorsOf(body))
            {
                if (!world.IsActorDown(foe))
                {
                    list.Add((foe, false));
                }
            }
        }

        return list;
    }

    private static (TacticalWorld.Actor? Actor, bool IsParty) ResolveActorByKey(TacticalWorld world, string key)
    {
        foreach ((TacticalWorld.Actor actor, bool isParty) in EngagedActors(world))
        {
            if (string.Equals(ActorKey(actor.Body.Id, actor.Id), key, StringComparison.OrdinalIgnoreCase))
            {
                return (actor, isParty);
            }
        }

        return (null, false);
    }

    internal static long RemainingRecoveryMs(TacticalWorld.Actor actor, long nowMs)
    {
        if (!actor.Body.Actors.TryGetValue(actor.Id, out ActorState? st))
        {
            return 0;
        }

        long actionRem = st.Action is RunningAction running ? Math.Max(0, running.EndMs - nowMs) : 0;
        long readyRem = Math.Max(0, st.ReadyMs - nowMs);
        return Math.Max(actionRem, readyRem);
    }

    private static long DefaultActionDurationMs(TacticalWorld world, TacticalWorld.Actor actor)
    {
        IReadOnlyList<TimedAction> actions = world.ActionsOf(actor.Body);
        if (actions.Count > 0)
        {
            TimedAction first = actions[0];
            long total = 0;
            foreach (string phase in TacticsActionTypes.Phases)
            {
                if (first.Definition.Json.TryGetProperty($"{phase}_ms", out System.Text.Json.JsonElement pEl))
                {
                    if (pEl.ValueKind == System.Text.Json.JsonValueKind.Number && pEl.TryGetInt64(out long num))
                    {
                        total += Math.Max(0, num);
                    }
                    else if (pEl.ValueKind == System.Text.Json.JsonValueKind.String && long.TryParse(pEl.GetString(), out long parsed))
                    {
                        total += Math.Max(0, parsed);
                    }
                }
            }

            if (first.Definition.Json.TryGetProperty("actor_cooldown_ms", out System.Text.Json.JsonElement cdEl) && cdEl.TryGetInt64(out long cd))
            {
                total += Math.Max(0, cd);
            }

            if (total > 0)
            {
                return total;
            }
        }

        return DefaultTurnCostMs;
    }

    internal static string ActorKey(string bodyId, string actorId) => $"{bodyId}:{actorId}";

    private static string DisplayActorKey(string key)
    {
        int colon = key.IndexOf(':');
        return colon >= 0 && colon + 1 < key.Length ? key[(colon + 1)..] : key;
    }
}
