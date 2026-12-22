using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Grids;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Clock;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>
/// The campaign's turn fights (<see cref="CombatDomain"/>): starting one from
/// an event, an encounter or a rest ambush, the waiting fight's typed
/// commands, restoring a saved one and finishing it. The fight itself is
/// <see cref="CombatRunner"/>'s. It runs on the campaign's clock, which moves
/// only as each turn's result plays out; the party fights as the characters
/// themselves, so what the world does to them meanwhile reaches the fight.
/// </summary>
public sealed class Fights(CampaignRunner runner) : IFightClock
{
    private CombatRunner? _combat;
    private DiceRoller? _combatDice;

    /// <summary>Where what the world does while a turn plays out is reported: the facts of the command being run.</summary>
    private List<PlayFact> _facts = [];

    /// <summary>Whether a turn's result is playing out now, so that the clock moves although a fight is waiting.</summary>
    internal bool Playing { get; private set; }

    /// <summary>
    /// Whether the fight stopped with time still to play: it began while the clock was already
    /// moving, or what came due as it played failed. <see cref="ResumeCombat"/> takes it on.
    /// </summary>
    public bool WaitsForClock => !_running && StoppedShort;

    /// <summary>Whether a command or an event is working through the fight now.</summary>
    private bool _running;

    private bool StoppedShort => State.PendingCombat is { Finalized: false } pending
        && (_combat?.Phase ?? pending.Continuation.Phase) is CombatPhase.Advancing or CombatPhase.NotStarted;

    /// <summary>The live combat runner while a campaign fight is active, or null outside combat.</summary>
    internal CombatRunner? ActiveCombatRunner => _combat;

    private CampaignState State => runner.State;

    private RuleSet Rules => runner.Rules;

    /// <summary>The current live combat view, or null while campaign events run.</summary>
    public CombatObservation? Current => _combat?.Observe();

    /// <summary>Loads a saved live combat when needed and observes it without advancing or drawing.</summary>
    public CombatObservation? ObserveCombat(ITalesRandom random)
    {
        if (State.PendingCombat is null)
        {
            return null;
        }

        return InCombat(random, [], () => _combat!.Observe());
    }

    /// <summary>Submits one typed combat command through the campaign owner.</summary>
    public CampaignCombatCommandResult SubmitCombat(CombatCommand command, ITalesRandom random)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (Refused(random) is CampaignCombatCommandResult refused)
        {
            return refused;
        }

        List<PlayFact> facts = [];
        return InCombat(random, facts, () =>
        {
            if (StoppedShort)
            {
                return StoppedForClock();
            }

            CombatCommandResult result = _combat!.Submit(command);
            return Committed(result.Accepted, result.Reason, result.Observation, facts);
        });
    }

    /// <summary>Changes one combatant's controller without changing its turn or resources.</summary>
    public CampaignCombatCommandResult SetCombatController(string actorId, CombatControlMode mode, ITalesRandom random)
    {
        if (Refused(random) is CampaignCombatCommandResult refused)
        {
            return refused;
        }

        List<PlayFact> facts = [];
        return InCombat(random, facts, () =>
        {
            if (!_combat!.SetController(actorId, mode))
            {
                return new CampaignCombatCommandResult(false, $"Unknown combatant '{actorId}'.", _combat.Observe(), []);
            }

            if (_combat.Sides.SelectMany(side => side.Members).FirstOrDefault(member => member.Id == actorId)?.Character is Character character)
            {
                character.CombatControlPreference = mode;
            }

            return Committed(true, null, _combat.Observe(), facts);
        });
    }

    /// <summary>Temporarily resolves one manual actor's current turn automatically.</summary>
    public CampaignCombatCommandResult StepCombatAutomatically(string actorId, ITalesRandom random)
    {
        if (Refused(random) is CampaignCombatCommandResult refused)
        {
            return refused;
        }

        List<PlayFact> facts = [];
        return InCombat(random, facts, () =>
        {
            if (StoppedShort)
            {
                return StoppedForClock();
            }

            CombatCommandResult result = _combat!.StepAutomaticTurn(actorId);
            return Committed(result.Accepted, result.Reason, result.Observation, facts);
        });
    }

    /// <summary>
    /// Takes a fight that stopped with time still to play (<see cref="WaitsForClock"/>) on to its next
    /// choice or its end. The turn that owes the time has happened and isn't taken again.
    /// </summary>
    public CampaignCombatCommandResult ResumeCombat(ITalesRandom random)
    {
        if (Refused(random) is CampaignCombatCommandResult refused)
        {
            return refused;
        }

        List<PlayFact> facts = [];
        return ResumeCombat(random, facts);
    }

    internal CampaignCombatCommandResult ResumeCombat(ITalesRandom random, List<PlayFact> facts) => InCombat(random, facts, () =>
    {
        if (!StoppedShort)
        {
            return new CampaignCombatCommandResult(false, "The fight is waiting for a choice, not for the clock.", _combat!.Observe(), []);
        }

        return Committed(true, null, _combat!.Advance(), facts);
    });

    private CampaignCombatCommandResult StoppedForClock() => new(
        false,
        "The last turn's time hasn't finished playing out; go on with `combat continue` first.",
        _combat!.Observe(),
        []);

    /// <summary>Why no combat command can run now: there is no fight, or a failed wake has stopped time.</summary>
    private CampaignCombatCommandResult? Refused(ITalesRandom random) =>
        State.PendingCombat is null ? NoCombat()
        : runner.TimeStopped ? new CampaignCombatCommandResult(false, runner.StoppedRefusal(), ObserveCombat(random) ?? NoCombatObservation(), [])
        : null;

    private CampaignCombatCommandResult NoCombat() => new(false, "No combat is waiting for a command.", NoCombatObservation(), []);

    /// <summary>
    /// Runs one step against the live fight, loading it from the save first
    /// when needed. A step that fails partway reloads the fight from its last
    /// committed continuation before the failure is reported.
    /// </summary>
    private T InCombat<T>(ITalesRandom random, List<PlayFact> facts, Func<T> step)
    {
        EnsureCombat(random);
        List<PlayFact> outerFacts = _facts;
        bool wasRunning = _running;
        _facts = facts;
        _running = true;
        try
        {
            T result = step();
            Domains.Tactics.PartyFormation.Settle(Rules, State);
            return result;
        }
        catch
        {
            Reload(random);
            throw;
        }
        finally
        {
            _facts = outerFacts;
            _running = wasRunning;
        }
    }

    /// <summary>Puts the fight, and the party in it, back to its last committed continuation, if it wasn't over yet.</summary>
    private void Reload(ITalesRandom random)
    {
        _combat = null;
        _combatDice = null;
        if (State.PendingCombat is not null)
        {
            EnsureCombat(random);
        }
    }

    long IFightClock.NowMs => Systemic.StimulusEngine.CurrentGameMs(runner);

    /// <summary>The campaign ends a character's conditions wherever they are; a monster is in no other place than this fight.</summary>
    bool IFightClock.KeepsConditionsOf(Combatant member) => member.Character is not null;

    void IFightClock.Commit() => SyncPendingCombat(State.PendingCombat!);

    bool IFightClock.StoppedPartway => runner.FightTimeStopped;

    bool IFightClock.Play(CombatRunner fight)
    {
        if (runner.ClockIsMoving)
        {
            // Something the clock was already doing began this fight; it goes on once that is done.
            return false;
        }

        foreach (Combatant member in fight.Sides.SelectMany(side => side.Members))
        {
            if (member.Character is Character character)
            {
                Systemic.SystemicDomain.SyncPartyMemberClockIndex(State, character);
            }
        }

        List<(Character Holder, CombatItemCopy Item, ItemCopy Before)> carried = Carried(fight).ToList();
        Playing = true;
        try
        {
            runner.PlayFightTime(fight.OwedMs, _combatDice!.Random, _facts, left => fight.OwedMs = left);
        }
        catch
        {
            // The turn stands and so does the time that did pass; only the rest is still owed.
            SyncPendingCombat(State.PendingCombat!);
            throw;
        }
        finally
        {
            Playing = false;
        }

        foreach ((Character holder, CombatItemCopy item, ItemCopy before) in carried)
        {
            // The fight has its own copies of what the party carries: give them what time did to the originals.
            if (CarriedCopy(holder, item) is ItemCopy now && !ReferenceEquals(now, before))
            {
                item.Copy = now.Item == item.Item ? item.Copy.WithConditions(now.Conditions) : now;
            }
        }

        return !State.Ended && !runner.TimeStopped;
    }

    private IEnumerable<(Character Holder, CombatItemCopy Item, ItemCopy Before)> Carried(CombatRunner fight) =>
        from member in fight.Sides[0].Members
        where member.Character is not null
        from item in member.Items
        where !item.Consumed
        let copy = CarriedCopy(member.Character!, item)
        where copy is not null
        select (member.Character!, item, copy);

    /// <summary>The campaign's own copy of an item in the fight, or null for one taken during it.</summary>
    private ItemCopy? CarriedCopy(Character holder, CombatItemCopy item)
    {
        if (item.SlotIndex < 0)
        {
            return null;
        }

        if (item.IsEquipped)
        {
            return item.SlotIndex < holder.Equipment.Count ? holder.Equipment.CopyAt(item.SlotIndex) : null;
        }

        return (item.IsSharedPack ? State.Inventory : holder.Pack).CopyAt(item.SlotIndex);
    }

    /// <summary>When a condition on a creature only the fight has is due to end, on the calendar.</summary>
    internal ClockDeadline? NextConditionEnd() =>
        Playing && _combat?.NextConditionEndMs() is long due ? new ClockDeadline(ClockTimeBasis.Calendar, due) : null;

    internal void EndDueConditions() => _combat?.EndDueConditions(State.Time.GameMs);

    /// <summary>After an accepted command: saves the fight's continuation and, once it has ended, completes it and runs its outcome chain.</summary>
    private CampaignCombatCommandResult Committed(bool accepted, string? reason, CombatObservation observation, List<PlayFact> facts)
    {
        if (accepted && State.Ended)
        {
            // The adventure ended while a turn played out, so no one is left to finish the fight.
            DropFight();
        }
        else if (accepted)
        {
            SyncPendingCombat(State.PendingCombat!);
            DiceRoller dice = _combatDice!;
            if (_combat!.Phase == CombatPhase.Ended)
            {
                if (CompleteCombat(dice, facts) is Definition next)
                {
                    runner.Chain.Run(next, dice, facts);
                }

                runner.Chain.RunQueued(dice, facts);
            }
        }

        return new CampaignCombatCommandResult(accepted, reason, _combat?.Observe() ?? observation, facts);
    }

    private void DropFight()
    {
        State.PendingCombat = null;
        _combat = null;
        _combatDice = null;
    }

    private CombatObservation NoCombatObservation() => new(
        CombatPhase.NotStarted,
        0,
        null,
        null,
        null,
        null,
        [],
        []);

    /// <summary>The live fight, kept between commands; loaded from the saved continuation after a save load or a failed step.</summary>
    private void EnsureCombat(ITalesRandom random)
    {
        if (_combat is not null)
        {
            _combatDice!.Use(random);
            return;
        }

        if (State.PendingCombat is not PendingCombatState pending)
        {
            throw new InvalidOperationException("No campaign combat is pending.");
        }

        string scope = pending.Continuation.RandomScope
            ?? throw new InvalidOperationException("A campaign combat continuation has no random scope.");
        _combatDice = new DiceRoller(random, State.Seed, scope, pending.Continuation.NextRandomKey);
        (List<CombatSide> sides, _) = RestoreSides(pending);
        ProjectedBattlefield? projected = ProjectedBattlefieldFor(pending);
        _combat = CombatRunner.Restore(Rules, pending.Combat, sides, _combatDice, pending.Continuation, pending.Encounter, Setup(pending.Event), projected);
        _combat.CollectBehaviorTraces = runner.CollectCombatBehaviorTraces;
        _combat.Domains = State.Domains;
        _combat.HookContext = hookFacts => new CampaignContext(runner, _combatDice, hookFacts);
        _combat.Clock = this;
    }

    /// <summary>
    /// Computes the deterministic area-projected battlefield for <paramref name="pending"/> when
    /// the fight opted into <c>"layout": "from_area"</c>, or null for standard encounter layouts.
    /// </summary>
    public ProjectedBattlefield? ProjectedBattlefieldFor(PendingCombatState pending)
    {
        if (pending.AreaOrigin is not CombatAreaOrigin origin)
        {
            return null;
        }

        if (!pending.Combat.Json.TryGetProperty("field", out JsonElement fieldEl))
        {
            return null;
        }

        Definition? area = Rules.Find(DefinitionTypes.Area, origin.AreaId, out _);
        if (area is null)
        {
            return null;
        }

        int width = fieldEl.GetProperty("width").GetInt32();
        int height = fieldEl.GetProperty("height").GetInt32();
        return AreaCombatProjector.Project(Rules, area, StructuralMap(area), origin.X, origin.Y, origin.Facing, width, height, State.TileOverridesIn(area));
    }

    /// <summary>Returns an area's structural map: discovered secrets become doorways while opened doors remain doorways.</summary>
    private AreaMap StructuralMap(Definition area)
    {
        AreaMap map = runner.Grid.Map(area);
        return map.WithEdges((x, y, facing, edge) =>
        {
            if (edge == Edge.Secret && State.FoundSecrets.Contains(State.EdgeKey(area, new AreaEdge(x, y, facing))))
            {
                return Edge.Door;
            }

            if (edge == Edge.Illusory && State.FoundIllusions.Contains(State.EdgeKey(area, new AreaEdge(x, y, facing))))
            {
                return Edge.Open;
            }

            return edge;
        });
    }

    private (List<CombatSide> Sides, List<Combatant> Members) RestoreSides(PendingCombatState pending)
    {
        List<CombatItemCopy>? sharedItems = runner.Packs.Shared ? Combatant.SharedPackItems(State.Inventory) : null;
        List<Combatant> party = [];
        List<Combatant> monsters = [];
        foreach (PendingCombatantSource source in pending.Participants)
        {
            Combatant member;
            if (source.PartyIndex is int partyIndex)
            {
                member = Combatant.FromCharacter(Rules, State.Party[partyIndex], sharedItems, live: true);
            }
            else if (source.MonsterId is string monsterId)
            {
                Definition monster = Rules.Find(DefinitionTypes.Monster, monsterId, out string? problem)
                    ?? throw new RuleFailure(new ModuleDiagnostic("save.combat", problem ?? $"Unknown monster '{monsterId}'.", pending.Encounter.Module, pending.Encounter.File, "$.monsters"));
                member = Combatant.FromMonsterState(Rules, monster, source.Name);
            }
            else
            {
                throw new RuleFailure(new ModuleDiagnostic("save.combat", $"Combatant '{source.Id}' has no party or monster source.", (pending.Event ?? pending.Encounter).Module, (pending.Event ?? pending.Encounter).File, "$.combatants"));
            }

            if (member.Name != source.Name)
            {
                member = member.Renamed(source.Name);
            }

            member.Id = source.Id;
            member.Side = source.Side;
            (source.Side == 0 ? party : monsters).Add(member);
        }

        return ([new CombatSide("Party", party), new CombatSide(pending.Encounter.Name, monsters)], [.. party, .. monsters]);
    }

    /// <summary>Who is in a fight and where they start on its track, for presenting it.</summary>
    private List<FightMember> Members(Definition combat, IReadOnlyList<CombatSide> sides)
    {
        Definition track = Rules.Reference(combat, "$.track");
        Evaluator evaluator = new(Rules, null);
        List<FightMember> members = [];
        for (int side = 0; side < sides.Count; side++)
        {
            for (int index = 0; index < sides[side].Members.Count; index++)
            {
                Combatant member = sides[side].Members[index];
                Creature creature = member.Creature;
                decimal start = evaluator.TrackCurrent(creature, track);
                decimal? max = evaluator.KnownTrackMax(creature, track);
                members.Add(new FightMember(member.Name, side, creature.Monster, creature.Monster is null ? creature.Class : null, start, max, creature.Position, member.Id));
            }
        }

        return members;
    }

    internal Definition? Fight(Definition evt, DiceRoller dice, List<PlayFact> facts)
    {
        Definition encounter = Rules.Reference(evt, "$.encounter");
        Definition combat = evt.Json.TryGetProperty("combat", out _)
            ? Rules.Reference(evt, "$.combat")
            : Rules.OfType(DefinitionTypes.Combat).Single();
        return StartFight(evt, encounter, combat, dice, facts);
    }

    internal Definition? StartFight(Definition? evt, Definition encounter, Definition combat, DiceRoller dice, List<PlayFact> facts)
    {
        if (State.PendingCombat is not null)
        {
            throw new InvalidOperationException("A campaign combat is already pending.");
        }

        if (runner.TryFlushExplorationTurnUpkeepBeforeFight(dice, facts) && State.Ended)
        {
            return null;
        }

        long combatSequence = checked(++CombatDomain.StateOf(State.Domains).Sequence);
        // Every campaign fight draws from its own keyed scope, so the same seed
        // rolls the same fight whether members are manual or automatic, and a
        // saved fight resumes without replaying the caller's command stream.
        DiceRoller combatDice = dice.Keyed(State.Seed, CombatScope(evt ?? encounter, combatSequence));
        foreach (Conditions.ActiveCondition held in State.Party.SelectMany(character => character.ActiveConditions.Entries))
        {
            // The fight's turns run it from here.
            held.NextTurnMs = null;
        }

        List<CombatItemCopy>? sharedItems = runner.Packs.Shared ? Combatant.SharedPackItems(State.Inventory) : null;
        List<Combatant> party = State.Party.Select(character => Combatant.FromCharacter(Rules, character, sharedItems, live: true)).ToList();
        if (CombatRunner.BoardWidth(combat) is not null)
        {
            // A fight on boards stands the party on its formation's board, where it has one: each
            // member at its position, on the row of its line (the leading line is row 1). Without
            // a formation the party is laid out from its order, as every other side is.
            for (int index = 0; index < party.Count; index++)
            {
                if (PartyFormation.PositionOf(runner, State.Party[index]) is FormationPosition position && runner.FormationRow(State.Party[index]) is int row)
                {
                    party[index].Board = (position.X, position.Y);
                    party[index].ExplicitRow = row + 1;
                }
            }
        }

        List<CombatSide> sides = Encounters.Distinct(
        [
            new CombatSide("Party", party),
            new CombatSide(encounter.Name, Encounters.Spawn(Rules, encounter, combatDice)),
        ]);
        CombatSetup? setup = Setup(evt);
        CombatAreaOrigin? areaOrigin = AreaCombatProjector.UsesAreaLayout(State.Campaign, combat, encounter)
            ? new CombatAreaOrigin(State.Area.QualifiedId, State.X, State.Y, State.Facing)
            : null;
        ProjectedBattlefield? projected = areaOrigin is CombatAreaOrigin origin && combat.Json.TryGetProperty("field", out JsonElement fieldEl)
            ? AreaCombatProjector.Project(
                Rules,
                State.Area,
                StructuralMap(State.Area),
                origin.X,
                origin.Y,
                origin.Facing,
                fieldEl.GetProperty("width").GetInt32(),
                fieldEl.GetProperty("height").GetInt32(),
                State.TileOverridesIn(State.Area))
            : null;
        _combatDice = combatDice;
        _combat = CombatRunner.Create(Rules, combat, sides, combatDice, encounter, setup, projected);
        _combat.CollectBehaviorTraces = runner.CollectCombatBehaviorTraces;
        _combat.Domains = State.Domains;
        _combat.HookContext = hookFacts => new CampaignContext(runner, _combatDice, hookFacts);
        _combat.Clock = this;
        ApplyDefaultControllers(_combat);
        PendingCombatState pending = new()
        {
            Event = evt,
            Encounter = encounter,
            Combat = combat,
            Continuation = _combat.Capture(),
            AreaOrigin = areaOrigin,
        };
        pending.Participants.AddRange(Sources(_combat.Sides));
        pending.Members.AddRange(Members(combat, _combat.Sides).Select(ToPendingMember));
        State.PendingCombat = pending;

        List<PlayFact> outerFacts = _facts;
        bool wasRunning = _running;
        _facts = facts;
        _running = true;
        try
        {
            _combat.Start(CombatRunner.RoundLimit(combat));
        }
        catch
        {
            Reload(dice.Random);
            throw;
        }
        finally
        {
            _facts = outerFacts;
            _running = wasRunning;
        }

        if (State.Ended)
        {
            DropFight();
            return null;
        }

        SyncPendingCombat(pending);
        return _combat.Phase == CombatPhase.Ended ? CompleteCombat(combatDice, facts) : null;
    }

    internal void SyncPendingCombatIfActive()
    {
        if (_combat is not null && State.PendingCombat is PendingCombatState pending)
        {
            SyncPendingCombat(pending);
        }
    }

    private void SyncPendingCombat(PendingCombatState pending)
    {
        pending.Continuation = _combat!.Capture();
        if (pending.Participants.Count != pending.Continuation.Combatants.Count)
        {
            pending.Participants.Clear();
            pending.Participants.AddRange(Sources(_combat.Sides));
            pending.Members.Clear();
            pending.Members.AddRange(Members(pending.Combat, _combat.Sides).Select(ToPendingMember));
        }
    }

    private string CombatScope(Definition owner, long combatSequence) => $"tales.campaign.combat.{combatSequence}.{owner.QualifiedId}";

    private void ApplyDefaultControllers(CombatRunner combat)
    {
        IReadOnlyList<CombatSide> sides = combat.Sides;
        foreach (CombatSide side in sides)
        {
            foreach (Combatant member in side.Members)
            {
                member.Controller = side == sides[0] ? PartyCombatControl(member.Character) : CombatControlMode.Automatic;
            }
        }
    }

    private CombatControlMode PartyCombatControl(Character? character)
    {
        if (character?.CombatControlPreference is CombatControlMode preference)
        {
            return preference;
        }

        if (character?.Npc?.Json.TryGetProperty("control", out JsonElement control) == true
            && control.ValueKind == JsonValueKind.String)
        {
            return control.GetString() switch
            {
                "automatic" => CombatControlMode.Automatic,
                "manual" => CombatControlMode.Manual,
                _ => runner.DefaultCombatControl,
            };
        }

        return runner.DefaultCombatControl;
    }

    private List<PendingCombatantSource> Sources(IReadOnlyList<CombatSide> sides)
    {
        List<PendingCombatantSource> sources = [];
        for (int side = 0; side < sides.Count; side++)
        {
            foreach (Combatant member in sides[side].Members)
            {
                int? partyIndex = member.Character is Character character
                    ? State.Party.FindIndex(candidate => ReferenceEquals(candidate, character))
                    : null;
                sources.Add(new PendingCombatantSource(
                    member.Id,
                    side,
                    member.Name,
                    member.Creature.Monster?.QualifiedId,
                    side == 0 && partyIndex is >= 0 ? partyIndex : null));
            }
        }

        return sources;
    }

    private static PendingFightMember ToPendingMember(FightMember member) => new(
        member.Name,
        member.Side,
        member.Monster?.QualifiedId,
        member.Class?.QualifiedId,
        member.Start,
        member.Max,
        member.Position);

    private Definition? CompleteCombat(DiceRoller dice, List<PlayFact> facts)
    {
        if (State.PendingCombat is not PendingCombatState pending || _combat is null)
        {
            return null;
        }

        if (pending.Finalized)
        {
            return null;
        }

        CombatResult result = _combat.Result();
        SyncParty(result.Sides[0], pending, facts);
        bool drawFlees = result.Winner is null && pending.Event?.Json.TryGetProperty("flee_on_draw", out JsonElement draw) == true && draw.GetBoolean();
        FightOutcome outcome = result.FledSide is not null || drawFlees
            ? FightOutcome.Fled
            : result.Winner switch
            {
                0 => FightOutcome.Won,
                null => FightOutcome.Undecided,
                _ => FightOutcome.Lost,
            };
        List<FightMember> members = pending.Members
            .Select((member, index) => ToFightMember(member, index < pending.Participants.Count ? pending.Participants[index].Id : null))
            .ToList();
        facts.Add(new FightFact(pending.Encounter.Name, result.Track, members, result.Facts, outcome, result.FledSide, _combat.Observe(), pending));
        runner.Actors.OnRoamingCombatCompleted(outcome, dice, facts);

        if (result.TriggerVariableChanges is { Count: > 0 } triggerVars)
        {
            foreach (CombatTriggerVariable change in triggerVars)
            {
                if (change.AreaScoped)
                {
                    State.ValuesFor(State.Area)[change.VariableId] = change.Value;
                }
                else
                {
                    State.Variables[change.VariableId] = change.Value;
                }

                facts.Add(new VariableFact(change.VariableId, change.Value));
            }
        }

        decimal earned = result.Sides.Count > 1
            ? result.Sides[1].Members.Where(member => member.Defeated && !member.Escaped && member.Creature.Monster is not null)
                .Sum(member => member.Creature.Monster!.Json.GetProperty("xp").GetDecimal())
            : 0;
        if (earned > 0)
        {
            runner.Advancement.Award(pending.Event ?? pending.Encounter, pending.Event is null ? "$" : "$.encounter", earned, false, result.Sides[0].Members.Select(member => !member.Defeated).ToList(), dice, facts, distributionSource: "combat");
        }

        if (outcome == FightOutcome.Won)
        {
            List<Definition> lootTables = [];
            if (pending.Encounter.Json.TryGetProperty("loot_table", out _))
            {
                lootTables.Add(Rules.Reference(pending.Encounter, "$.loot_table"));
            }

            if (result.Sides.Count > 1)
            {
                foreach (Combatant defeated in result.Sides[1].Members.Where(member => member.Defeated && !member.Escaped && member.Creature.Monster is not null))
                {
                    Definition monster = defeated.Creature.Monster!;
                    if (monster.Json.TryGetProperty("loot_table", out _))
                    {
                        lootTables.Add(Rules.Reference(monster, "$.loot_table"));
                    }
                }
            }

            bool deferLoot = pending.Event?.Json.TryGetProperty("defer_loot", out JsonElement deferEl) == true && deferEl.GetBoolean();
            if (deferLoot)
            {
                State.PendingLootTables.AddRange(lootTables);
            }
            else if (lootTables.Count > 0)
            {
                runner.Loot.RollLootTables(lootTables, dice, facts);
            }
        }

        pending.Finalized = true;
        Definition? next = null;
        if (pending.Event is Definition combatEvt)
        {
            if (combatEvt.Json.GetProperty("kind").GetString() == "rest" && combatEvt.Json.TryGetProperty("ambush", out JsonElement ambushEl))
            {
                string? outcomeField = outcome switch
                {
                    FightOutcome.Won => "on_win",
                    FightOutcome.Fled => "on_flee",
                    FightOutcome.Lost => "on_lose",
                    _ => null,
                };
                if (outcomeField is not null && ambushEl.TryGetProperty(outcomeField, out _))
                {
                    next = Rules.Reference(combatEvt, $"$.ambush.{outcomeField}");
                }
            }
            else
            {
                next = outcome switch
                {
                    FightOutcome.Won => runner.Chain.Next(combatEvt, "$.on_win"),
                    FightOutcome.Undecided => runner.Chain.Next(combatEvt, "$.on_draw"),
                    FightOutcome.Fled => runner.Chain.Next(combatEvt, "$.on_flee"),
                    _ => combatEvt.Json.TryGetProperty("on_lose", out _) ? runner.Chain.Next(combatEvt, "$.on_lose") : null,
                };
            }
        }
        DropFight();

        // The fight's turns ran the party's conditions; from here the clock does.
        foreach (Character character in State.Party)
        {
            Systemic.SystemicDomain.SyncPartyMemberClockIndex(State, character);
        }

        List<string> allMonsters = result.Sides.Count > 1
            ? result.Sides[1].Members.Where(m => m.Creature.Monster is not null).Select(m => m.Creature.Monster!.QualifiedId).ToList()
            : [];
        List<string> defeatedMonsters = result.Sides.Count > 1
            ? result.Sides[1].Members.Where(m => m.Defeated && !m.Escaped && m.Creature.Monster is not null).Select(m => m.Creature.Monster!.QualifiedId).ToList()
            : [];
        string outcomeText = outcome switch
        {
            FightOutcome.Won => "win",
            FightOutcome.Lost => "lose",
            FightOutcome.Fled => "flee",
            _ => "draw",
        };
        runner.Context(dice, facts).Raise(
            Sdk.RpgHooks.CombatEnded,
            new Sdk.CombatEndedRaised(State.Area.QualifiedId, pending.Encounter.QualifiedId, outcomeText, result.Rounds, allMonsters, defeatedMonsters));

        if (outcome != FightOutcome.Lost && result.TriggerEventIds is { Count: > 0 } triggerEventIds)
        {
            List<Definition> queued = [];
            foreach (string triggerEventId in triggerEventIds)
            {
                if (Rules.Find(DefinitionTypes.Event, triggerEventId, out _) is Definition triggerEvt)
                {
                    queued.Add(triggerEvt);
                }
            }

            if (next is not null)
            {
                queued.Add(next);
                next = null;
            }

            if (queued.Count > 0)
            {
                State.PendingEvents.InsertRange(0, queued);
                runner.Chain.RunQueued(dice, facts);
            }
        }

        if (outcome == FightOutcome.Lost && next is null)
        {
            State.PendingLootTables.Clear();
            State.PendingEvents.Clear();
            if (runner.PartyStatus.TryRespawn(dice, facts))
            {
                return null;
            }

            if (State.Campaign.Json.TryGetProperty("wipe", out JsonElement wipe))
            {
                Definition strandedArea = State.Area;
                int sx = State.X;
                int sy = State.Y;
                List<string> fallen = [];
                foreach (Character character in State.Party)
                {
                    State.Stranded.Add(new StrandedCharacter(character, strandedArea, sx, sy));
                    fallen.Add(character.Name);
                }

                State.Party.Clear();
                facts.Add(new StrandedFact(strandedArea.Name, sx, sy, fallen));
                runner.PartyStatus.RaiseDefeated(strandedArea, "stranded", dice, facts);
                if (wipe.TryGetProperty("text", out JsonElement wipeText) && wipeText.GetString() is string narration && !string.IsNullOrWhiteSpace(narration))
                {
                    facts.Add(new TextFact(narration));
                }

                Definition hubArea = Rules.Reference(State.Campaign, "$.wipe.area");
                string hubEntry = wipe.GetProperty("entry").GetString()!;
                runner.MovePartyToArea(hubArea, hubEntry, dice, facts, carry: false);
                if (wipe.TryGetProperty("event", out _))
                {
                    next = Rules.Reference(State.Campaign, "$.wipe.event");
                }
                else
                {
                    if (runner.Grid.CellOf(hubArea, State.X, State.Y) is (JsonElement cell, int cellIndex) && cell.TryGetProperty("event", out _))
                    {
                        Definition entryEvent = Rules.Reference(hubArea, $"$.cells[{cellIndex}].event");
                        runner.Chain.Run(entryEvent, dice, facts);
                    }

                    if (runner.PartyStatus.NeedsEmptyPartyWipeFallback())
                    {
                        next = runner.PartyStatus.FindWipeFallbackTavern(hubArea);
                    }
                }
            }
            else
            {
                const string fallenText = "The party has fallen.";
                State.Ended = true;
                State.EndedText = fallenText;
                facts.Add(new EndedFact(fallenText));
                runner.PartyStatus.RaiseDefeated(State.Area, "ended", dice, facts);
            }
        }

        return next;
    }

    private void SyncParty(CombatSide partySide, PendingCombatState pending, List<PlayFact> facts)
    {
        HashSet<string> syncedShared = new(StringComparer.Ordinal);
        List<(ItemCopy Copy, Character Taker)> taken = [];
        foreach (PendingCombatantSource source in pending.Participants.Where(source => source.Side == 0 && source.PartyIndex is int))
        {
            Character character = State.Party[source.PartyIndex!.Value];
            Combatant member = partySide.Members.Single(member => member.Id == source.Id);

            // The fight already worked out what the drain does to the tracks; the sheet catches up without doing it again.
            DurableCombatantState asFought = character.Durable.Copy();
            if (member.PendingLevelDelta < 0)
            {
                CharacterMutations.ApplyAlterLevel(Rules, character, member.PendingLevelDelta, out _);
            }

            foreach ((string stat, decimal delta) in member.PendingStatDeltas)
            {
                if (delta != 0 && !(Rules.TryTrack(stat, out _, out bool isMax) && isMax))
                {
                    CharacterMutations.ApplyAlterStat(Rules, character, stat, delta, out _);
                }
            }

            asFought.CopyInto(character.Durable);
            foreach (Definition condition in character.Conditions.Where(condition => Conditions.ActiveCondition.OutsideCombat(condition) == "end").ToList())
            {
                character.ActiveConditions.Remove(condition);
                facts.Add(new SceneConditionFact(source.PartyIndex.Value + 1, character.Name, condition.Name, false));
            }

            character.Prepared = member.Preparing.Count == 0 ? character.Prepared : member.Prepared.ToList();

            foreach (CombatItemCopy copy in member.Items.Where(item => item.IsEquipped).OrderByDescending(item => item.SlotIndex))
            {
                if (copy.SlotIndex < 0 || copy.SlotIndex >= character.Equipment.Count)
                {
                    continue;
                }

                if (copy.Consumed)
                {
                    character.Equipment.RemoveAt(copy.SlotIndex);
                }
                else
                {
                    character.Equipment.SetCopy(copy.SlotIndex, copy.ToItemCopy());
                }
            }

            foreach (CombatItemCopy copy in member.Items.Where(item => item.SlotIndex >= 0 && !item.IsEquipped && !item.IsSharedPack))
            {
                if (copy.Consumed)
                {
                    character.Pack.RemoveAt(copy.SlotIndex);
                }
                else
                {
                    character.Pack.Put(copy.SlotIndex, copy.ToItemCopy());
                }
            }

            taken.AddRange(member.Items.Where(item => item.SlotIndex < 0 && !item.Consumed).Select(item => (item.ToItemCopy(), character)));
            foreach (CombatItemCopy copy in member.Items.Where(item => item.SlotIndex >= 0 && item.IsSharedPack))
            {
                if (!syncedShared.Add(copy.Key))
                {
                    continue;
                }

                if (copy.Consumed)
                {
                    State.Inventory.RemoveAt(copy.SlotIndex);
                }
                else
                {
                    State.Inventory.Put(copy.SlotIndex, copy.ToItemCopy());
                }
            }
        }

        // What a member took in the fight has no place yet: stow it once the used and taken copies have left theirs.
        foreach ((ItemCopy copy, Character taker) in taken)
        {
            runner.Packs.Stow(State, copy, taker);
        }
    }

    private FightMember ToFightMember(PendingFightMember member, string? id)
    {
        Definition? monster = member.MonsterId is string monsterId ? Rules.Find(DefinitionTypes.Monster, monsterId, out _) : null;
        Definition? characterClass = member.ClassId is string classId ? Rules.Find(DefinitionTypes.Class, classId, out _) : null;
        return new FightMember(member.Name, member.Side, monster, characterClass, member.Start, member.Max, member.Position, id);
    }

    private CombatSetup Setup(Definition? evt)
    {
        bool antiMagic = runner.Grid.IsAntiMagicAtParty();
        Scope campaignScope = runner.Operations.Scope();
        if (evt is null)
        {
            return new CombatSetup([], AntiMagic: antiMagic, CampaignScope: campaignScope);
        }

        List<Cell?> starts = [];
        Cell? party = GridExploration.Coordinate(evt, "$.party_start");
        Cell? monsters = GridExploration.Coordinate(evt, "$.monsters_start");
        if (party is not null || monsters is not null)
        {
            starts.Add(party);
            starts.Add(monsters);
        }

        if (!evt.Json.TryGetProperty("surprise", out JsonElement surprise))
        {
            return new CombatSetup(starts, AntiMagic: antiMagic, CampaignScope: campaignScope);
        }

        int side = surprise.GetString() == "party" ? 0 : 1;
        decimal rounds = evt.Json.TryGetProperty("surprise_rounds", out JsonElement count) ? count.GetInt32() : 1;
        return new CombatSetup(starts, side, rounds, antiMagic, campaignScope);
    }
}
