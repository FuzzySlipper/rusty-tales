using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains.Tactics;

/// <summary>
/// Actors and their timed actions. A party body's actors are the party's
/// members, each with its own timeline; any other body is one actor. An action
/// runs windup, commit, effect and recovery back to back on the game clock;
/// every transition happens at its own millisecond, in time order across
/// actors, whatever the clock step's length.
/// </summary>
internal sealed partial class TacticalWorld
{
    /// <summary>
    /// One actor: a body's member, or a body with no members acting as itself (<see cref="Member"/> is null).
    /// </summary>
    /// <param name="Id">The member's character ID, or the body's ID.</param>
    /// <param name="Local">The short ID a player may type for it here, or null for a party member.</param>
    internal sealed record Actor(TacticalBody Body, string Id, string Name, Character? Member, string? Local);

    /// <summary>
    /// Whether <paramref name="actor"/> is a member out of the fight: the combat's defeated rule
    /// holds for it now (<see cref="DefeatedRule"/>).
    /// </summary>
    private bool Down(Actor actor) => actor.Member is Character member && DownNow(member);

    /// <summary>Whether <paramref name="member"/> is down, and didn't only fall to something of the moment still being played.</summary>
    private bool DownNow(Character member)
    {
        if (_readOnly && _down.TryGetValue(member, out bool known))
        {
            return known;
        }

        bool down = DefeatedRule.Holds(_context.Rules, member) && _state.Moment?.IsFalling(member.Id) != true;
        if (_readOnly)
        {
            _down[member] = down;
        }

        return down;
    }

    internal bool IsActorDown(Actor actor) => Down(actor);

    /// <summary>The actors of <paramref name="body"/>, in order: the party's members for the party body (or active pointman when companions are enabled), a companion's Character, a body's own members, else the body itself.</summary>
    public IReadOnlyList<Actor> ActorsOf(TacticalBody body)
    {
        BodyPlacement placement = PlacementOf(body);
        if (placement.Party)
        {
            if (CompanionsActive && Campaign.Party.Count > 0)
            {
                Character leader = Campaign.Party[ActiveLeaderIndex];
                return [new Actor(body, leader.Id, leader.Name, leader, null)];
            }

            return Campaign.Party.Select(member => new Actor(body, member.Id, member.Name, member, null)).ToList();
        }

        if (placement.CompanionId is string companionId && Campaign.Party.FirstOrDefault(member => member.Id == companionId) is Character comp)
        {
            return [new Actor(body, comp.Id, comp.Name, comp, null)];
        }

        if (placement.Members.Count > 0)
        {
            return placement.Members
                .Select(member => (member.Id, Character: MemberOf(body, member)))
                .Where(member => member.Character is not null)
                .Select(member => new Actor(body, member.Character!.Id, member.Character.Name, member.Character, member.Id))
                .ToList();
        }

        return [new Actor(body, body.Id, placement.Name, null, body.Id)];
    }

    /// <summary>The actions <paramref name="body"/>'s actors may take.</summary>
    public IReadOnlyList<TimedAction> ActionsOf(TacticalBody body) => TimedAction.Of(_context.Definitions, PlacementOf(body).Body);

    private ActorState StateOf(Actor actor)
    {
        if (!actor.Body.Actors.TryGetValue(actor.Id, out ActorState? state))
        {
            state = new ActorState();
            actor.Body.Actors[actor.Id] = state;
        }

        return state;
    }

    /// <summary>The actor with this exact ID: a character's, or a body's that acts as itself.</summary>
    internal Actor? ActorById(string id) => Bodies.SelectMany(ActorsOf).FirstOrDefault(actor => actor.Id == id);

    private string NoActor(string id) => $"no one here has the ID '{id}'; here are: {string.Join(", ", Bodies.SelectMany(ActorsOf).Select(actor => actor.Id))}.";

    /// <summary>
    /// The actor <paramref name="word"/> names: a party member by number or name, or anyone here by character
    /// ID, by the ID they have in this area or by a name only they have; with no word, the only actor the player may order. Returns why none when
    /// there is no such actor (or, with <paramref name="ordered"/>, the player may not order it).
    /// </summary>
    internal (Actor? Actor, string? Why) FindActor(string? word, bool ordered)
    {
        List<Actor> actors = Bodies.SelectMany(ActorsOf).ToList();
        List<Actor> orderable = actors.Where(actor => PlacementOf(actor.Body).Player).ToList();
        if (word is null)
        {
            if (CompanionsActive && Setup.Party is BodyPlacement partyPlace && Body(partyPlace.Id) is TacticalBody partyBody)
            {
                IReadOnlyList<Actor> leaderActors = ActorsOf(partyBody);
                if (leaderActors.Count == 1)
                {
                    return (leaderActors[0], null);
                }
            }

            return orderable.Count == 1
                ? (orderable[0], null)
                : (null, "name who acts: " + string.Join(", ", orderable.Select(actor => actor.Local ?? actor.Name)) + ".");
        }

        List<Actor> members = actors
            .Where(InParty)
            .OrderBy(actor => Campaign.Party.IndexOf(actor.Member!))
            .ToList();
        Character[] partyMembers = members.Select(actor => actor.Member!).ToArray();
        bool matched = CharacterSelector.TryPartyMember(partyMembers, word, aliases: true, out int number, out bool ambiguous);
        if (ambiguous)
        {
            return (null, $"more than one character is called '{word}'; use a character ID or party number.");
        }

        List<Actor> found = matched ? [members[number - 1]] : Called(actor => actor.Id);
        if (found.Count == 0)
        {
            found = Called(actor => actor.Local);
        }

        if (found.Count == 0)
        {
            found = Called(actor => actor.Name);
        }

        if (found.Count != 1)
        {
            return (null, found.Count == 0
                ? $"there is no one here called '{word}'."
                : $"more than one here is called '{word}'; use an ID: {string.Join(", ", found.Select(actor => actor.Id))}.");
        }

        if (ordered && !PlacementOf(found[0].Body).Player)
        {
            return (null, $"{found[0].Name} isn't yours to order.");
        }

        return (found[0], null);

        List<Actor> Called(Func<Actor, string?> by) => actors.Where(actor => word.Equals(by(actor), StringComparison.OrdinalIgnoreCase)).ToList();
    }

    /// <summary>The timed action <paramref name="word"/> names (its ID, with or without the module), if any body in the area lists it.</summary>
    internal static TimedAction? FindAction(IDefinitionLookup definitions, IEnumerable<IDefinition> bodies, string word)
    {
        foreach (IDefinition body in bodies)
        {
            foreach (TimedAction action in TimedAction.Of(definitions, body))
            {
                if (action.Definition.Id.Equals(word, StringComparison.OrdinalIgnoreCase) || action.Id.Equals(word, StringComparison.OrdinalIgnoreCase))
                {
                    return action;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Starts the action <paramref name="action"/> (its ID, with or without the module) for the
    /// actor <paramref name="actor"/> names, whoever may order it, as <c>act</c> does: for a
    /// native domain or a script (<see cref="DomainContext.StartAction"/>). Returns why it
    /// can't start, or null when it started.
    /// </summary>
    public string? Start(string actor, string action, string? at)
    {
        if (ActorById(actor) is not Actor found)
        {
            return NoActor(actor);
        }

        return FindAction(_context.Definitions, [PlacementOf(found.Body).Body], action) is TimedAction named
            ? StartAction(found, named, at: at)
            : NoAction(found, action);
    }

    /// <summary>Why <paramref name="actor"/> can't start <paramref name="action"/>: its body doesn't list it.</summary>
    internal string NoAction(Actor actor, string action) =>
        $"{actor.Name} has no action '{action}'; it has: {string.Join(", ", ActionsOf(actor.Body).Select(listed => listed.Definition.Id))}.";

    private TimedAction ActionNamed(string id) =>
        TimedAction.Read(_context.Definitions, _context.Definitions.Find(TacticsActionTypes.TimedAction.Name, id)!);

    /// <summary>
    /// Starts <paramref name="action"/> for <paramref name="actor"/> at <see cref="NowMs"/>:
    /// returns why it can't, or null when its windup began. An action in progress is cut
    /// short first when the new action interrupts it (and the hooks agree); otherwise the
    /// actor is busy.
    /// </summary>
    /// <param name="ordered">Whether it begins as a round of simultaneous turns plays; otherwise, while orders are being given, it becomes one.</param>
    public string? StartAction(Actor actor, TimedAction action, bool followUp = false, string? at = null, bool ordered = false, (TimedAction Action, string? At)? otherwise = null)
    {
        if (!followUp && !ordered && _state.Pacing.Phase == "orders" && PlacementOf(actor.Body).Player)
        {
            string key = TacticsRounds.KeyOf(actor);
            RoundOrder? fallback = otherwise is (TimedAction second, string secondAt) ? new RoundOrder(key, second.Id, secondAt)
                : otherwise is (TimedAction only, null) ? new RoundOrder(key, only.Id)
                : null;
            string words = $"{action.Name}{(at is null ? "" : $" at {at}")}{(otherwise is null ? "" : $", else {otherwise.Value.Action.Name}")}";
            return TacticsRounds.Give(this, _context.Runner, actor, new RoundOrder(key, action.Id, at, fallback), words, _context.FactSink);
        }

        if (otherwise is not null)
        {
            return "only an order of simultaneous turns can have a fallback (pacing simultaneous).";
        }

        if (!followUp && !ordered && TacticsPacing.ActionTurnRefusal(this, _state, actor) is string turnRefusal)
        {
            return $"{actor.Name} can't {action.Name}: {turnRefusal}";
        }

        ActorState state = StateOf(actor);
        if (Unready(actor, state, action, out int? slot, out ItemCopy? item, checkAim: at is null) is string why)
        {
            return $"{actor.Name} can't {action.Name}: {why}.";
        }

        long[] durations = new long[4];
        try
        {
            for (int phase = 0; phase < 4; phase++)
            {
                durations[phase] = Milliseconds(action, $"$.{TacticsActionTypes.Phases[phase]}_ms", actor, item);
            }
        }
        catch (ExpressionException problem)
        {
            return $"{actor.Name} can't {action.Name}: {problem.Message}";
        }

        (string? target, string? aimWhy) = Aim(actor, action, at);
        if (aimWhy is not null)
        {
            return $"{actor.Name} can't {action.Name}{(at is null ? "" : $" at {at}")}: {aimWhy}.";
        }

        if (state.Action is RunningAction busy)
        {
            TimedAction current = ActionNamed(busy.Action);
            if (!MayCutShort(actor, busy, current, action))
            {
                return busy.PhaseEndMs == long.MaxValue
                    ? $"{actor.Name} is holding {current.Name} {busy.PhaseName} (use 'release' to execute)."
                    : $"{actor.Name} is busy: {current.Name} {busy.PhaseName} until {busy.PhaseEndMs} ms.";
            }

            CutShort(actor, state, current, "action", action.Id);
        }

        ItemBinding? binding = slot is int held && actor.Member is Character holder ? ItemBinding.To(holder, held) : null;
        bool holding = action.HoldWindup;
        long fullChargeMs = 0;
        long maxHoldMs = 0;
        if (holding)
        {
            fullChargeMs = action.Definition.Json.TryGetProperty("full_charge_ms", out _)
                ? Milliseconds(action, "$.full_charge_ms", actor, item)
                : (durations[0] > 0 ? durations[0] : 1000);
            maxHoldMs = action.Definition.Json.TryGetProperty("max_hold_ms", out _)
                ? Milliseconds(action, "$.max_hold_ms", actor, item)
                : 0;
            durations[0] = maxHoldMs > 0 ? maxHoldMs : 0;
        }

        decimal charge = 0m;
        if (holding && ordered)
        {
            // No one is asked to release it as the round plays, so it goes off fully charged.
            (holding, charge, durations[0]) = (false, 1m, fullChargeMs);
        }

        state.Action = new RunningAction(action.Id, 0, NowMs, durations, binding, followUp, target, holding, fullChargeMs, maxHoldMs, charge, charge > 0 ? fullChargeMs : 0);
        EmitPhase(actor, action, state.Action);
        if (target is not null && action.Target is TargetShape targetShape)
        {
            _context.Emit(new ActionAimedFact(Setup.Area.QualifiedId, actor.Body.Id, actor.Id, actor.Name, action.Id, action.Name, target, TargetLabel(actor, targetShape, target), NowMs));
        }

        if (!followUp && PlacementOf(actor.Body).Party && _state.Pacing.IsHolding)
        {
            TacticsPacing.OnPartyActed(this, _context.Runner, actor.Id, _context.Dice, _context.FactSink);
        }

        return null;
    }

    /// <summary>
    /// Cuts short what <paramref name="body"/>'s actors (or the one named <paramref name="actorId"/>)
    /// are doing, each where its action allows it in its phase and the hooks agree.
    /// Returns how many actions were cut short.
    /// </summary>
    public int Interrupt(TacticalBody body, string? actorId, string cause, string? by)
    {
        int stopped = 0;
        foreach (Actor actor in ActorsOf(body).Where(actor => actorId is null || actor.Id.Equals(actorId, StringComparison.OrdinalIgnoreCase)))
        {
            if (!body.Actors.TryGetValue(actor.Id, out ActorState? state) || state.Action is not RunningAction running)
            {
                continue;
            }

            if (LandsFirst(actor, () => Interrupt(body, actor.Id, cause, by)))
            {
                continue;
            }

            TimedAction current = ActionNamed(running.Action);
            if (Decide(actor, running, cause, by, current.Interruptible.Contains(running.PhaseName)))
            {
                CutShort(actor, state, current, cause, by);
                stopped++;
            }
        }

        return stopped;
    }

    /// <summary>
    /// Moves every action on to the phases that begin by <paramref name="endMs"/>, one
    /// transition at a time in time order (then body, then actor), and drops cooldowns
    /// that have passed.
    /// </summary>
    public void Act(long endMs)
    {
        while (!Over && NextTransition(endMs) is (Actor actor, ActorState state))
        {
            _state.NowMs = state.Action!.PhaseEndMs;
            Advance(actor, state);
        }

        _state.NowMs = endMs;
        foreach (TacticalBody body in _bodies.Values)
        {
            HashSet<string> present = ActorsOf(body).Select(actor => actor.Id).ToHashSet(StringComparer.Ordinal);
            foreach ((string id, ActorState state) in body.Actors.ToList())
            {
                foreach (string action in state.Cooldowns.Where(entry => entry.Value <= endMs).Select(entry => entry.Key).ToList())
                {
                    state.Cooldowns.Remove(action);
                }

                if (state.ReadyMs <= endMs)
                {
                    state.ReadyMs = 0;
                }

                if (state.IsIdle || !present.Contains(id))
                {
                    body.Actors.Remove(id);
                }
            }
        }
    }

    /// <summary>What every actor (or the one given) is doing and which of its actions it may start now.</summary>
    public ReadinessFact Readiness(Actor? only) => Readiness(only, _bodies.Values);

    /// <summary>The same for the party's own bodies (including physical companions), which is all the party's panels show.</summary>
    public ReadinessFact PartyReadiness() => Readiness(
        null,
        _bodies.Values.Where(body => PlacementOf(body).Party || TacticsArea.TryParseCompanionBodyId(body.Id, out _)));

    private ReadinessFact Readiness(Actor? only, IEnumerable<TacticalBody> bodies)
    {
        List<ReadinessFact.Actor> listed = [];
        foreach (TacticalBody body in bodies)
        {
            IReadOnlyList<TimedAction> actions = ActionsOf(body);
            foreach (Actor actor in ActorsOf(body).Where(actor => only is null || (actor.Body == only.Body && actor.Id == only.Id)))
            {
                if (actions.Count == 0 && only is null)
                {
                    continue;
                }

                ActorState state = body.Actors.GetValueOrDefault(actor.Id) ?? new ActorState();
                RunningAction? running = state.Action;
                TimedAction? current = running is null ? null : ActionNamed(running.Action);
                List<ReadinessFact.Option> options = [];
                foreach (TimedAction action in actions)
                {
                    string? why = Unready(actor, state, action, out _, out _);
                    if (why is null && running is not null && !MayCutShort(actor, running, current!, action))
                    {
                        why = $"busy until {running.EndMs} ms";
                    }

                    long? cooldown = state.Cooldowns.TryGetValue(action.Id, out long until) && until > NowMs ? until : null;
                    options.Add(new ReadinessFact.Option(action.Id, action.Name, why, cooldown));
                }

                listed.Add(new ReadinessFact.Actor(
                    body.Id,
                    actor.Id,
                    actor.Name,
                    running?.Action,
                    current?.Name,
                    running?.PhaseName,
                    running?.PhaseEndMs,
                    running?.EndMs,
                    state.ReadyMs > NowMs ? state.ReadyMs : null,
                    options));
            }
        }

        return new ReadinessFact(Setup.Area.QualifiedId, NowMs, listed);
    }

    /// <summary>
    /// Checks whether <paramref name="actor"/> currently satisfies static capability requirements
    /// (<c>uses</c> equipment and <c>requires</c> predicate, plus not down) for <paramref name="action"/>,
    /// independent of transient cooldowns, active phases, or target aim.
    /// </summary>
    public bool IsEligible(Actor actor, TimedAction action, out string? reason)
    {
        reason = CheckCapability(actor, action, out _, out _);
        return reason is null;
    }

    private string? CheckCapability(Actor actor, TimedAction action, out int? slot, out ItemCopy? item)
    {
        slot = null;
        item = null;
        if (Down(actor))
        {
            return "down";
        }

        if (action.Uses is string tag)
        {
            if (actor.Member is not Character member)
            {
                return $"no {tag} to use";
            }

            var rules = CampaignContext.RulesOf(_context.Definitions);
            if (HotbarDomain.ResolveActiveSlot(rules, _context.Campaign, member, out ItemCopy? activeItem) is not null
                && activeItem is not null
                && rules.HasTag(activeItem.Item, tag))
            {
                for (int index = 0; index < member.Equipment.Count; index++)
                {
                    if (ReferenceEquals(member.Equipment.CopyAt(index), activeItem))
                    {
                        (slot, item) = (index, activeItem);
                        break;
                    }
                }
            }

            if (slot is null)
            {
                for (int index = 0; index < member.Equipment.Count; index++)
                {
                    if (rules.HasTag(member.Equipment[index], tag))
                    {
                        (slot, item) = (index, member.Equipment.CopyAt(index));
                        break;
                    }
                }
            }

            if (slot is null)
            {
                return $"no {tag} equipped";
            }
        }

        if (action.Definition.Json.TryGetProperty("requires", out _))
        {
            try
            {
                if (!_context.Runner.TacticalValue(action.Definition, "$.requires", SelfOf(actor), item, _readOnly ? null : _context.Dice).Boolean)
                {
                    return DefinitionJson.Text(action.Definition, "unready") ?? "not ready";
                }
            }
            catch (ExpressionException problem)
            {
                return problem.Message.TrimEnd('.');
            }
        }

        return null;
    }

    /// <summary>Why <paramref name="actor"/> can't start <paramref name="action"/> now (a clause, such as "cooling down until 900 ms"), setting aside an action in progress; null when it can.</summary>
    private string? Unready(Actor actor, ActorState state, TimedAction action, out int? slot, out ItemCopy? item, bool checkAim = true, long? atMs = null)
    {
        slot = null;
        item = null;
        long now = atMs ?? NowMs;
        if (Down(actor))
        {
            return "down";
        }

        if (state.ReadyMs > now)
        {
            return $"acts again at {state.ReadyMs} ms";
        }

        if (state.Cooldowns.TryGetValue(action.Id, out long until) && until > now)
        {
            return $"cooling down until {until} ms";
        }

        if (CheckCapability(actor, action, out slot, out item) is string capReason)
        {
            return capReason;
        }

        return checkAim ? CantAim(actor, action) : null;
    }

    private long Milliseconds(TimedAction action, string path, Actor actor, ItemCopy? item)
    {
        if (!action.Definition.Json.TryGetProperty(path[2..], out _))
        {
            return 0;
        }

        decimal value = _context.Runner.TacticalValue(action.Definition, path, SelfOf(actor), item, _context.Dice).Number;
        return Math.Max(0, (long)decimal.Round(value, MidpointRounding.AwayFromZero));
    }

    private int NoiseRadius(TimedAction action, Actor actor, ItemCopy? item)
    {
        if (!action.Definition.Json.TryGetProperty("noise", out _))
        {
            return 0;
        }

        decimal value = _context.Runner.TacticalValue(action.Definition, "$.noise", SelfOf(actor), item, _context.Dice).Number;
        return Math.Max(0, (int)decimal.Round(value, MidpointRounding.AwayFromZero));
    }

    /// <summary>
    /// Whether starting <paramref name="action"/> cuts <paramref name="running"/> short: the data
    /// rule (the phase is interruptible and the action interrupts it), as the interrupt hooks
    /// decide. Starting an action and reporting readiness both ask this, so they agree.
    /// </summary>
    private bool MayCutShort(Actor actor, RunningAction running, TimedAction current, TimedAction action)
    {
        bool byData = current.Interruptible.Contains(running.PhaseName) && action.Interrupts.Contains(current.Id);
        return Decide(actor, running, "action", action.Id, byData);
    }

    private bool Decide(Actor actor, RunningAction running, string cause, string? by, bool byData)
    {
        InterruptQuery query = new(Setup.Area.QualifiedId, actor.Body.Id, actor.Id, running.Action, running.PhaseName, running.PhaseStartMs, NowMs, cause, by, byData);
        return _context.Rules.Domains.Ask(TacticsHooks.Interrupt, _context, query)?.Interrupt ?? byData;
    }

    private void CutShort(Actor actor, ActorState state, TimedAction action, string cause, string? by)
    {
        RunningAction running = state.Action!;
        state.Action = null;
        _context.Emit(new ActionInterruptedFact(Setup.Area.QualifiedId, actor.Body.Id, actor.Id, actor.Name, action.Id, action.Name, running.PhaseName, cause, by, NowMs));
        FormationCutShort(actor, action);
        _context.Raise(Sdk.TacticsHooks.ActionCompleted, new Sdk.ActionCompletedRaised(Setup.Area.QualifiedId, actor.Body.Id, actor.Id, action.Id, "interrupted", cause, NowMs));
    }

    private (Actor, ActorState)? NextTransition(long endMs)
    {
        (Actor Actor, ActorState State)? next = null;
        foreach (TacticalBody body in _bodies.Values)
        {
            foreach (Actor actor in ActorsOf(body))
            {
                if (!body.Actors.TryGetValue(actor.Id, out ActorState? state) || state.Action is not RunningAction running || running.PhaseEndMs > endMs)
                {
                    continue;
                }

                if (next is null || running.PhaseEndMs < next.Value.State.Action!.PhaseEndMs)
                {
                    next = (actor, state);
                }
            }
        }

        return next;
    }

    /// <summary>Releases a held windup action for <paramref name="actor"/>, computing its charge fraction and entering commit immediately.</summary>
    public string? ReleaseAction(Actor actor)
    {
        if (!actor.Body.Actors.TryGetValue(actor.Id, out ActorState? state)
            || state.Action is not RunningAction running
            || !running.Holding
            || running.Phase != 0)
        {
            return $"{actor.Name} is not holding a windup action.";
        }

        CompleteHeldWindup(actor, state, running);
        return null;
    }

    /// <summary>Releases a held windup action for the named actor (for commands or scripts).</summary>
    public string? Release(string? actorWord, bool ordered = false)
    {
        (Actor? found, string? why) = FindActor(actorWord, ordered);
        return found is null ? why : ReleaseAction(found);
    }

    private void CompleteHeldWindup(Actor actor, ActorState state, RunningAction running)
    {
        TimedAction action = ActionNamed(running.Action);
        long heldMs = Math.Max(0, NowMs - running.PhaseStartMs);
        decimal charge = running.FullChargeMs > 0
            ? Math.Clamp((decimal)heldMs / running.FullChargeMs, 0m, 1m)
            : 1m;
        long[] durations = running.Durations.ToArray();
        durations[0] = heldMs;

        int? slot = running.Item is ItemBinding bound ? bound.Slot : null;
        ItemCopy? item = slot is >= 0 and int idx && actor.Member is Character wielder ? wielder.Equipment.CopyAt(idx) : null;
        WithActionCharge(charge, heldMs, () =>
        {
            for (int phase = 1; phase < 4; phase++)
            {
                durations[phase] = Milliseconds(action, $"$.{TacticsActionTypes.Phases[phase]}_ms", actor, item);
            }
        });

        RunningAction released = running with
        {
            Durations = durations,
            Holding = false,
            Charge = charge,
            HeldMs = heldMs,
        };
        state.Action = released;
        _context.Emit(new ActionReleasedFact(Setup.Area.QualifiedId, actor.Body.Id, actor.Id, actor.Name, action.Id, action.Name, heldMs, charge, NowMs));
        Advance(actor, state);
    }

    internal void WithActionCharge(decimal charge, long heldMs, Action work)
    {
        decimal prevCharge = _state.ActiveActionCharge;
        long prevHeld = _state.ActiveActionHeldMs;
        _state.ActiveActionCharge = charge;
        _state.ActiveActionHeldMs = heldMs;
        try
        {
            work();
        }
        finally
        {
            _state.ActiveActionCharge = prevCharge;
            _state.ActiveActionHeldMs = prevHeld;
        }
    }

    /// <summary>Ends <paramref name="state"/>'s current phase at <see cref="NowMs"/>: the next phase begins (paying the commit, running the effect), or the action ends.</summary>
    private void Advance(Actor actor, ActorState state)
    {
        RunningAction running = state.Action!;
        if (Down(actor))
        {
            // Felled by something other than a blow here: poison, an event.
            CutShort(actor, state, ActionNamed(running.Action), "down", null);
            return;
        }

        if (running.Holding && running.Phase == 0)
        {
            CompleteHeldWindup(actor, state, running);
            return;
        }

        TimedAction action = ActionNamed(running.Action);
        if (running.Phase == 3)
        {
            state.Action = null;
            _context.Emit(new ActionDoneFact(Setup.Area.QualifiedId, actor.Body.Id, actor.Id, actor.Name, action.Id, action.Name, NowMs));
            _context.Raise(Sdk.TacticsHooks.ActionCompleted, new Sdk.ActionCompletedRaised(Setup.Area.QualifiedId, actor.Body.Id, actor.Id, action.Id, "completed", null, NowMs));
            WithActionCharge(running.Charge, running.HeldMs, () => FollowUp(actor, state, action, running));
            return;
        }

        // The copy the action started with, wherever it now is; never another copy in its place.
        int? slot = running.Item is ItemBinding bound ? bound.Slot : null;
        int phase = running.Phase + 1;
        if (phase == 1 && slot < 0)
        {
            CutShort(actor, state, action, "item", action.Uses);
            return;
        }

        int? used = slot >= 0 ? slot : null;
        RunningAction entered = running with { Phase = phase, PhaseStartMs = NowMs };
        state.Action = entered;
        EmitPhase(actor, action, entered);
        ItemCopy? item = used is int at && actor.Member is Character wielder ? wielder.Equipment.CopyAt(at) : null;
        WithActionCharge(entered.Charge, entered.HeldMs, () =>
        {
            if (phase == 1)
            {
                long cooldown = Milliseconds(action, "$.cooldown_ms", actor, item);
                if (cooldown > 0)
                {
                    state.Cooldowns[action.Id] = NowMs + cooldown;
                }

                long rest = Milliseconds(action, "$.actor_cooldown_ms", actor, item);
                state.ReadyMs = Math.Max(state.ReadyMs, rest > 0 ? NowMs + rest : 0);
                if (actor.Member is Character member)
                {
                    _context.RunOperations(action.Definition, "$.commit", member, used);
                }
            }
            else if (phase == 2)
            {
                if (actor.Member is Character member)
                {
                    _context.RunOperations(action.Definition, "$.effect", member, used);
                }

                if (!Over && _bodies.ContainsKey(actor.Body.Id) && ReferenceEquals(state.Action, entered)
                    && action.Definition.Json.TryGetProperty("event", out _))
                {
                    _context.RunChain((Definition)_context.Definitions.Reference(action.Definition, "$.event"));
                }

                if (action.Target is not null && !Over && _bodies.ContainsKey(actor.Body.Id) && ReferenceEquals(state.Action, entered))
                {
                    Strike(actor, action, entered);
                }

                _state.Moment?.Landing.Remove(TacticsRounds.KeyOf(actor));

                if (!Over && _bodies.ContainsKey(actor.Body.Id) && ReferenceEquals(state.Action, entered))
                {
                    FormationEffect(actor, action);
                }

                if (!Over && _bodies.ContainsKey(actor.Body.Id) && ReferenceEquals(state.Action, entered))
                {
                    int noise = NoiseRadius(action, actor, item);
                    if (noise > 0)
                    {
                        EmitNoise(actor.Body, noise);
                    }
                }
            }
        });
    }

    /// <summary>Offers the follow-ups of a finished action that hold and are ready; the hooks choose one, which starts at once.</summary>
    private void FollowUp(Actor actor, ActorState state, TimedAction action, RunningAction finished)
    {
        if (action.FollowUps.Count == 0 || finished.Durations.Sum() == 0 || _state.Moment?.IsFalling(actor.Id) == true)
        {
            return;
        }

        ItemCopy? item = finished.Item is ItemBinding { Slot: >= 0 and int slot } && actor.Member is Character member ? member.Equipment.CopyAt(slot) : null;
        List<TimedAction> ready = [];
        foreach (TimedAction.FollowUp offer in action.FollowUps)
        {
            if (offer.HasWhen && !_context.Runner.TacticalValue(action.Definition, $"$.follow_ups[{offer.Index}].when", SelfOf(actor), item, _context.Dice).Boolean)
            {
                continue;
            }

            TimedAction next = TimedAction.Read(_context.Definitions, offer.Action);
            if (ActionsOf(actor.Body).Any(listed => listed.Id == next.Id) && Unready(actor, state, next, out _, out _) is null)
            {
                ready.Add(next);
            }
        }

        if (ready.Count == 0)
        {
            return;
        }

        FollowUpQuery query = new(Setup.Area.QualifiedId, actor.Body.Id, actor.Id, action.Id, NowMs, ready.Select(next => next.Id).ToList());
        _context.Rules.Domains.TryAsk(TacticsHooks.FollowUp, _context, query, out FollowUpAnswer? answer);
        string? chosen = answer?.Action;
        if (ready.FirstOrDefault(next => next.Id == chosen) is TimedAction start)
        {
            StartAction(actor, start, followUp: true);
        }
    }

    private void EmitPhase(Actor actor, TimedAction action, RunningAction running) =>
        _context.Emit(new ActionPhaseFact(
            Setup.Area.QualifiedId,
            actor.Body.Id,
            actor.Id,
            actor.Name,
            action.Id,
            action.Name,
            running.PhaseName,
            running.PhaseStartMs,
            running.Durations[running.Phase],
            running.FollowUp,
            running.PhaseStartMs - running.Durations.Take(running.Phase).Sum(),
            running.Durations.Sum()));
}
