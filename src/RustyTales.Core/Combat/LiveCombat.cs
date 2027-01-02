using System.Text.Json;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Combat;

/// <summary>The point at which a live combat is waiting or has stopped.</summary>
/// <remarks>Saved continuations store these numbers.</remarks>
public enum CombatPhase
{
    NotStarted = 0,
    Advancing = 1,
    AwaitingAction = 2,
    AwaitingInterrupt = 4,
    Ended = 5,
}

/// <summary>Who supplies a combatant's decisions at its turns.</summary>
public enum CombatControlMode
{
    Automatic,
    Manual,
}

/// <summary>The kind of choice a live combat can expose.</summary>
/// <remarks>Saved continuations store these numbers.</remarks>
public enum CombatDecisionKind
{
    Action = 0,
    Targets = 1,
    Interrupt = 4,
    PostRoll = 5,
    Initiative = 6,
}

/// <summary>A target the current actor may inspect or select.</summary>
public sealed record CombatTargetChoice(
    string Id,
    string Name,
    int Side,
    bool Defeated,
    bool Escaped,
    Cell? Position,
    decimal? Track,
    decimal? MaximumTrack,
    int Group = 0,
    int Row = 1,
    bool Identified = true,
    int Depth = 0);

/// <summary>
/// A destination and path that can be reached by an explicit move choice.
/// Target IDs bind the path to the target-relative legality that produced it;
/// generated live choices always carry the target that was used to calculate
/// the path.
/// </summary>
public sealed record CombatMoveChoice(
    Cell Destination,
    IReadOnlyList<Cell> Path,
    int Cost,
    IReadOnlyList<string>? TargetIds = null);

/// <summary>Committed track and named-pool spell prices for one attempted cast power level on a combat decision.</summary>
public sealed record CombatSpellQuote(
    IReadOnlyDictionary<string, decimal> TrackCosts,
    IReadOnlyDictionary<string, decimal> PoolCosts);

/// <summary>
/// One legal use of an action. IDs are stable for the life of a combat and
/// include the actor's stable ID, so duplicate display names remain distinct.
/// </summary>
public sealed record CombatActionChoice(
    string Id,
    string ActionId,
    string Name,
    string? SpellId,
    IReadOnlyDictionary<string, int> Cost,
    IReadOnlyList<CombatTargetChoice> Targets,
    IReadOnlyList<CombatMoveChoice> Moves,
    string? TargetKind = null,
    string TargetMode = "one",
    int? PortionCount = null,
    IReadOnlyDictionary<string, decimal>? SpellCosts = null,
    bool IsMoveAction = false,
    IReadOnlyList<CombatMoveChoice>? FreeMoves = null,
    decimal? Range = null,
    string? ItemId = null,
    int? ItemCharges = null,
    bool IsEquipmentUse = false,
    int? SwingCount = null,
    IReadOnlyDictionary<string, decimal>? SpellPoolCosts = null,
    int? CommittedSpellPower = null,
    int? PowerMin = null,
    int? PowerMax = null,
    int? PowerDefault = null,
    IReadOnlyDictionary<int, CombatSpellQuote>? SpellQuotes = null,
    string? AreaShape = null,
    int? AreaSize = null,
    string? AreaOrigin = null,
    string? AreaHits = null,
    int? AmmoRemaining = null,
    string? AmmoKind = null);

/// <summary>An action owned by the active actor that is currently unavailable (out of range, unaffordable, etc.).</summary>
public sealed record CombatUnavailableAction(
    string Id,
    string ActionId,
    string Name,
    string? SpellId,
    IReadOnlyDictionary<string, int> Cost,
    string? TargetKind,
    decimal? Range,
    string Reason);

/// <summary>The decision currently required from a controller.</summary>
public sealed record CombatDecision(
    string Id,
    CombatDecisionKind Kind,
    string ActorId,
    int Round,
    IReadOnlyList<CombatActionChoice> Actions,
    IReadOnlyList<CombatMoveChoice> Moves,
    bool CanEndTurn,
    string? OperationOwner = null,
    string? OperationPath = null,
    IReadOnlyList<CombatDecisionOption>? Options = null,
    CombatInterruptState? Interrupt = null,
    CombatCheckState? Check = null,
    string? ActionId = null,
    int? MaximumTargets = null,
    IReadOnlyList<CombatUnavailableAction>? UnavailableActions = null,
    decimal? TargetBudget = null);

/// <summary>
/// One legal choice for an interrupt or other non-action decision. The
/// primitive fields keep the live snapshot and continuation JSON-friendly;
/// Core resolves the referenced definition and never treats this as a rule.
/// </summary>
public sealed record CombatDecisionOption(
    string Id,
    string Name,
    string Kind,
    string? QualifiedId = null,
    string? TargetId = null,
    string? TrackId = null,
    decimal Cost = 0,
    decimal? Bonus = null,
    bool Reroll = false,
    decimal? Score = null,
    int? Index = null);

/// <summary>
/// The committed parts of a check that is waiting for a post-roll choice.
/// Keeping this in the pending decision prevents observation or save/load from
/// making the original roll again.
/// </summary>
public sealed record CombatCheckState(
    string CheckId,
    decimal Roll,
    decimal Bonus,
    decimal Modifier,
    decimal Total,
    decimal Target,
    decimal Margin,
    bool Success,
    string Tier,
    IReadOnlyList<DiceRoll>? Rolls = null,
    int? FactIndex = null,
    string? ById = null,
    string? AgainstId = null);

/// <summary>Snapshot of a committed action use carried across a save independently of refreshed available choices.</summary>
public sealed record CombatUseState(
    string ActionId,
    string Name,
    string? SpellId = null,
    string? FromItem = null,
    string? ItemKey = null,
    string? ItemId = null,
    string? UseId = null,
    string? DeviceSpellId = null);

/// <summary>
/// The operation boundary at which a reaction is waiting. Pending damage is
/// carried as data so accepting or declining the choice resumes the original
/// operation rather than replaying it.
/// </summary>
public sealed record CombatInterruptState(
    string Trigger,
    string ReactorId,
    string SourceId,
    string? ReactionId = null,
    string? ActionId = null,
    string? TargetId = null,
    string? TrackId = null,
    decimal? PendingDamage = null,
    string? OperationOwner = null,
    string? OperationPath = null,
    string? UseId = null,
    string? DamageType = null);

/// <summary>
/// One operation list that was running when a fight stopped for a choice, and
/// the next of its operations to run. For a check operation waiting for a
/// post-roll choice, the path is that operation's own.
/// </summary>
public sealed record CombatOperationState(
    string OwnerId,
    string Path,
    string ActorId,
    string? TargetId = null,
    string? SourceId = null,
    int Index = 0,
    string? UserId = null,
    CombatUseState? Use = null,
    CheckResult? Check = null,
    CheckResult? Outer = null,
    HitLocationResult? Hit = null,
    IReadOnlyDictionary<string, decimal>? ConditionValues = null,
    string? SpellId = null,
    int SpellPower = 1,
    int SpellMaxPower = 1,
    IReadOnlyDictionary<string, decimal>? UseValues = null);

/// <summary>
/// How far an action had got when a fight stopped for a choice: the target,
/// portion or swing it is on, the stage that comes next for it, and what its
/// earlier stages found.
/// </summary>
public sealed record CombatActionState(
    string ActorId,
    CombatUseState Use,
    string TargetId,
    CombatActionStage Stage,
    CombatActionRepeat Repeat,
    IReadOnlyList<string> TargetIds,
    int Count,
    int Started,
    int FrameStart,
    CheckResult? Check = null,
    HitLocationResult? Hit = null,
    CheckResult? LocationCheck = null,
    IReadOnlyList<Cell>? Path = null,
    string? SpellId = null,
    int SpellPower = 1,
    int SpellMaxPower = 1,
    string? ItemDefinitionId = null,
    string? ResolvedSpellId = null,
    bool IsItemUse = false,
    bool IsReaction = false,
    int Hits = 0,
    int Misses = 0,
    string? LastOutcome = null,
    decimal TotalDamageDealt = 0m,
    IReadOnlyList<string>? ResolvedTargets = null,
    IReadOnlyList<string>? DefeatedTargets = null,
    bool Interrupted = false,
    bool AnyBlowCompleted = false,
    IReadOnlyDictionary<string, decimal>? SharedUseValues = null);

/// <summary>What a reaction interrupts: the reaction itself, the damage it answers and the dice rolled for that, and the action and move under way.</summary>
public sealed class CombatInterruptFrameState
{
    public CombatInterruptState Interrupt { get; set; } = new("", "", "");

    public List<DiceRoll> Rolls { get; set; } = [];

    public CombatActionState? Action { get; set; }

    public CombatMovementState? Movement { get; set; }

    /// <summary>How many of the operation lists belong to what it interrupts.</summary>
    public int FrameStart { get; set; }
}

/// <summary>One thing still to happen at a boundary: a condition's operations, a field's, or, naming neither, those of whichever fields the creature then stands in.</summary>
public sealed record CombatBoundaryStep(string CreatureId, string? ConditionId = null, string? FieldId = null);

/// <summary>What was still to happen as a round or turn started, or a turn ended, when a fight stopped for a choice.</summary>
public sealed record CombatBoundaryState(
    CombatBoundary Boundary,
    string? ActorId,
    bool Downed,
    IReadOnlyList<CombatBoundaryStep> Steps);

/// <summary>How far a move had got when a fight stopped for a choice.</summary>
public sealed record CombatMovementState(
    string ActorId,
    string TargetId,
    Cell Start,
    Cell Here,
    decimal Allowed,
    decimal Within,
    decimal? Beyond,
    bool Away,
    bool Escape,
    bool Provokes,
    decimal Spent,
    int Steps,
    Cell? PendingStep,
    int EnemiesAsked,
    IReadOnlyList<string>? Entering,
    IReadOnlyList<Cell>? Path,
    int FrameStart);

/// <summary>A read-only live combat view. Constructed without advancing or rolling.</summary>
public sealed record CombatObservation(
    CombatPhase Phase,
    int Round,
    string? ActiveActorId,
    CombatDecision? PendingDecision,
    int? Winner,
    int? FledSide,
    IReadOnlyList<CombatFact> Facts,
    IReadOnlyList<CombatantObservation> Combatants,
    CombatBehaviorTrace? BehaviorTrace = null)
{
    /// <summary>Actual authored proposals collected when trace capture is enabled.</summary>
    public IReadOnlyList<CombatBehaviorTrace> BehaviorTraces { get; init; } = [];

    /// <summary>Terrain cells cleared into open ground by encounter floor triggers.</summary>
    public IReadOnlyList<Cell> OpenedCells { get; init; } = [];

    /// <summary>Active persistent combat fields placed on grid cells.</summary>
    public IReadOnlyList<CellFieldObservation> ActiveFields { get; init; } = [];

    /// <summary>Active time-stop state freezing other combatants, or null when time flows normally.</summary>
    public CombatTimeStopState? TimeStop { get; init; }

    /// <summary>Active global lighting override (for example Eclipse), or null under normal lighting.</summary>
    public CombatLightingState? Lighting { get; init; }

    /// <summary>Current combat timeline clock state (round, tick, schedule mode, active slot).</summary>
    public CombatClockObservation? Clock { get; init; }

    /// <summary>Scheduled action slots in the current round (empty in default initiative mode unless scripts enqueue slots).</summary>
    public IReadOnlyList<CombatScheduleSlotState> ScheduledSlots { get; init; } = [];

    /// <summary>Per-combatant rule-defined battle orders and stances.</summary>
    public IReadOnlyList<CombatOrderState> CombatantOrders { get; init; } = [];

    /// <summary>Active first-class timed combat effects (wards, clouds, barriers, auras, countdowns).</summary>
    public IReadOnlyList<CombatTimedEffectState> TimedEffects { get; init; } = [];

    /// <summary>The round's orders, in a fight of simultaneous turns.</summary>
    public RoundPlanObservation? Plan { get; init; }

    /// <summary>Side index that surrendered (0 = party, 1 = enemies), or null.</summary>
    public int? SurrenderedSide { get; init; }

    /// <summary>Whether this fight runs in-place directly on the live exploration world (#13375).</summary>
    public bool InPlace { get; init; }

    /// <summary>World-grid origin cell corresponding to combat cell (0, 0) for in-place fights, or null.</summary>
    public Cell? WorldOrigin { get; init; }

    /// <summary>Metres per cell on the live exploration grid for in-place fights (default 1.0).</summary>
    public float CellSize { get; init; } = 1f;

    /// <summary>Whether side 0 (the party) may exit this fight cleanly via <c>combat disengage</c>.</summary>
    public bool CanDisengage { get; init; }

    /// <summary>Read-only tactical grid topology snapshot (cell terrain and directed edge barriers) when the combat has a field (#13375).</summary>
    public CombatFieldObservation? Field { get; init; }
}

/// <summary>One non-open terrain cell on the active combat field.</summary>
public sealed record CombatTerrainObservation(
    Cell Cell,
    char Key,
    string Name,
    bool Passable,
    int Cost,
    bool BlocksSight);

/// <summary>One directed edge barrier between two adjacent cells on the active combat field.</summary>
public sealed record CombatBlockedEdgeObservation(
    Cell From,
    Cell To,
    bool BlocksMovement,
    bool BlocksSight);

/// <summary>One walkable floor level at a multi-story combat cell (#13375 R13375-9).</summary>
public sealed record CombatFloorLevelObservation(Cell Cell, float Height);

/// <summary>One cross-story stair/ramp/ladder link between two walkable combat cells (#13375 R13375-9).</summary>
public sealed record CombatVerticalLinkObservation(Cell From, Cell To);

/// <summary>Read-only tactical field topology exposed on <see cref="CombatObservation"/> for headless CLI/agent inspection.</summary>
public sealed record CombatFieldObservation(
    int Width,
    int Height,
    bool Zones,
    bool Diagonal,
    IReadOnlyList<CombatTerrainObservation> Terrain,
    IReadOnlyList<CombatBlockedEdgeObservation> BlockedEdges,
    string MovementUnit = "cells",
    float? Stride = null,
    int? StrideCells = null,
    IReadOnlyList<CombatFloorLevelObservation>? FloorLevels = null,
    IReadOnlyList<CombatVerticalLinkObservation>? VerticalLinks = null);

/// <summary>Read-only combat clock snapshot for schedule-driven combat rounds.</summary>
public sealed record CombatClockObservation(
    string ScheduleMode,
    int Round,
    int Tick,
    int TicksPerRound,
    string Direction,
    string? ActiveSlotId,
    int ActiveSlotIndex);

/// <summary>Serializable snapshot of one scheduled action/event slot on the combat timeline.</summary>
public sealed record CombatScheduleSlotState(
    string Id,
    string ActorId,
    int Tick,
    int SlotIndex,
    string Order = "",
    string? ActionId = null,
    List<string>? TargetIds = null,
    string? Tag = null,
    int Priority = 0,
    bool Executed = false);

/// <summary>Serializable per-combatant battle order and stance state for the current round.</summary>
public sealed record CombatOrderState(
    string ActorId,
    string Order = "",
    string Stance = "",
    string? ActionId = null,
    List<string>? TargetIds = null);

/// <summary>Serializable snapshot of one active timed combat effect (ward, cloud, barrier, aura, countdown).</summary>
public sealed record CombatTimedEffectState(
    string Id,
    string Kind,
    string Tag,
    string Name,
    string Scope,
    int? TargetSide,
    int? TargetGroup,
    string? TargetActorId,
    string OwnerId,
    decimal Power,
    int RemainingRounds,
    int? TickAt = null,
    string TickPhase = "round_end",
    decimal DecayPerRound = 0m,
    string? SourceDefinitionId = null,
    string? TickOperationPath = null,
    int PlacedRound = 0,
    int LastTickedRound = 0);

/// <summary>A queued script <c>op(...)</c> invocation persisted in exact script call order across manual reaction interrupts and saves (R12004-11 &amp; R12004-18).</summary>
public sealed record CombatQueuedScriptOp(
    string ModuleId,
    string OpName,
    string RawJson);

/// <summary>Serializable continuation for an in-progress timed combat effect pulse suspended by a manual reaction.</summary>
public sealed record CombatPendingEffectPulseState(
    string EffectId,
    string Phase,
    int? Tick,
    bool FallbackRoundEnd,
    List<string> AllAffectedIds,
    int NextTargetIndex,
    bool NeedsTickEvent = true,
    bool NeedsDecrement = true,
    string ContinuationStage = "tick");

/// <summary>Serializable snapshot of an active combat time stop.</summary>
public sealed record CombatTimeStopState(
    string ActorId,
    int ActorSide,
    int RemainingRounds,
    string Affects,
    bool AppliedThisTurn = false);

/// <summary>Serializable snapshot of a global combat lighting override.</summary>
public sealed record CombatLightingState(
    string? Name,
    decimal? Ambient,
    string? Tint,
    bool Darkness,
    int? LightRadius,
    decimal? Sun,
    int? RemainingRounds,
    int AppliedRound);

/// <summary>Serializable snapshot of an active mid-combat transformation on one combatant.</summary>
public sealed record CombatTransformState(
    string FormId,
    string DisplayName,
    Dictionary<string, decimal> FormValues,
    Dictionary<string, decimal?> OriginalTrackMaximums,
    string TracksMode,
    int? RemainingRounds,
    bool AppliedThisTurn = false);

/// <summary>Read-only projection of one active persistent combat field on the tactical grid.</summary>
public sealed record CellFieldObservation(
    string Id,
    string Kind,
    string Name,
    string OwnerId,
    int OwnerSide,
    int RemainingRounds,
    IReadOnlyList<Cell> Cells,
    bool BlocksMovement,
    bool BlocksSight,
    string Affects,
    string? Color = null,
    string? Fx = null);

/// <summary>Serializable snapshot of a delayed action/spell waiting to finish casting later in the round.</summary>
public sealed record PendingCastState(
    string Id,
    string ActorId,
    decimal LandingValue,
    CombatUseState Use,
    List<string> TargetIds,
    Cell? TargetCell = null,
    int? Power = null,
    int? SlotTick = null,
    bool InterruptOnDamage = false,
    bool Disrupted = false,
    int? CommittedMaxTargets = null,
    decimal? CommittedTargetBudget = null,
    bool ExplicitTargets = false);

/// <summary>Serializable snapshot of one active persistent combat field.</summary>
public sealed record ActiveCellFieldState(
    string Id,
    string Kind,
    string Name,
    string OwnerId,
    int OwnerSide,
    int RemainingRounds,
    int PlacedRound,
    IReadOnlyList<Cell> Cells,
    bool BlocksMovement,
    bool BlocksSight,
    string Affects,
    string SourceDefinitionId,
    string OperationPath,
    string? UseId = null,
    string? Color = null,
    string? Fx = null);

/// <summary>A primitive transcript entry retained across a combat continuation.</summary>
public sealed record CombatFactState(
    string Kind,
    string Description,
    IReadOnlyList<DiceRoll> Rolls,
    IReadOnlyList<string> SubjectIds,
    IReadOnlyList<string> TargetIds,
    bool TraceOnly = false);

/// <summary>Opaque fact restored from a continuation when its concrete definition is not needed.</summary>
internal sealed record RestoredCombatFact(string FactKind, string Text, bool IsTraceOnly = false) : CombatFact
{
    public override string Kind => FactKind;

    public override bool TraceOnly => IsTraceOnly;

    public override string Describe() => Text;
}

/// <summary>An item copy consumed during combat and deferred for post-combat recovery.</summary>
public sealed record CombatDroppedItem(
    RustyTales.Core.Characters.ItemCopy Copy,
    string Destination = "loot",
    Cell? Cell = null,
    string? ActorId = null);

/// <summary>Serializable snapshot of a <see cref="CombatDroppedItem"/> inside <see cref="CombatContinuationState"/>.</summary>
public sealed record CombatDroppedItemState(
    string ItemJson,
    string Destination = "loot",
    Cell? Cell = null,
    string? ActorId = null);

/// <summary>Mutable combat state projected for observation and save coordination.</summary>
public sealed record CombatantObservation(
    string Id,
    string Name,
    int Side,
    CombatControlMode Controller,
    bool Defeated,
    bool Escaped,
    decimal SurprisedRounds,
    Cell? Position,
    IReadOnlyDictionary<string, int> Budget,
    IReadOnlyDictionary<string, decimal?> Tracks,
    int Group = 0,
    int Row = 1,
    bool Identified = true,
    string? DefinitionId = null,
    bool Summoned = false,
    IReadOnlyList<string>? Conditions = null,
    int Depth = 0,
    (int X, int Y)? Board = null,
    IReadOnlyDictionary<string, decimal>? LocationDefense = null,
    int? OriginalSide = null,
    string? FormId = null,
    int FootprintWidth = 1,
    int FootprintHeight = 1,
    IReadOnlyList<string>? ConditionNames = null)
{
    /// <summary>Human-readable roster status distinguishing fled/escaped combatants from defeated ones.</summary>
    public string Status => Escaped ? "fled" : Defeated ? "defeated" : "standing";
}

/// <summary>A command submitted to the one live combat owner.</summary>
public abstract record CombatCommand
{
    /// <summary>
    /// Take one action with explicit targets and, when applicable, a path and optional spell cast power level.
    /// In simultaneous turns it is an order for the round, and <paramref name="Otherwise"/> is what the same actor
    /// does at that moment if it has become impossible.
    /// </summary>
    public sealed record UseAction(
        string ActorId,
        string ActionId,
        IReadOnlyList<string> TargetIds,
        IReadOnlyList<Cell>? Path = null,
        int? Power = null,
        UseAction? Otherwise = null,
        Cell? TargetCell = null,
        bool AutomaticTargets = false) : CombatCommand;

    /// <summary>Voluntarily surrender the given side (default 0 = party), ending the fight.</summary>
    public sealed record Surrender(int Side = 0) : CombatCommand;

    /// <summary>Cleanly disengage the given side (default 0 = party) from an in-place or disengageable fight, ending it as a flee without loss.</summary>
    public sealed record Disengage(int Side = 0) : CombatCommand;

    /// <summary>Finish the active actor's turn, even when some budget remains. In simultaneous turns, the actor has given all its orders.</summary>
    public sealed record EndTurn(string ActorId) : CombatCommand;

    /// <summary>In simultaneous turns, take back every order the actor has given this round.</summary>
    public sealed record TakeBack(string ActorId) : CombatCommand;

    /// <summary>In simultaneous turns, every player's fighter has given all its orders.</summary>
    public sealed record Ready : CombatCommand;

    /// <summary>
    /// Accept one currently offered option, or decline when
    /// <paramref name="OptionId"/> is null. The decision ID makes a stale
    /// response a refusal without changing combat or consuming random draws.
    /// </summary>
    public sealed record Decide(string DecisionId, string? OptionId = null) : CombatCommand;
}

/// <summary>The result of accepting or refusing a command.</summary>
public sealed record CombatCommandResult(
    bool Accepted,
    string? Reason,
    CombatObservation Observation)
{
    public static CombatCommandResult Refused(string reason, CombatObservation observation) => new(false, reason, observation);

    public static CombatCommandResult AcceptedResult(CombatObservation observation) => new(true, null, observation);
}

/// <summary>
/// Serializable state for resuming a combat at a decision or an operation
/// boundary. It contains IDs and primitive values only; no delegates, closures,
/// evaluator objects or replay instructions are persisted.
/// </summary>
public sealed class CombatContinuationState
{
    /// <summary>The only format this version reads. A fight saved in another is refused.</summary>
    public const int CurrentFormat = 5;

    public int Format { get; set; } = CurrentFormat;

    public string CombatId { get; set; } = "";

    public int MaxRounds { get; set; }

    public CombatPhase Phase { get; set; }

    public int Round { get; set; }

    /// <summary>Whether the one-time combat setup (tracks, surprise and budgets) has run.</summary>
    public bool CombatInitialized { get; set; }

    /// <summary>Whether a round has begun and still has turns to run.</summary>
    public bool RoundOpen { get; set; }

    /// <summary>Whether the active actor has completed start-of-turn preparation.</summary>
    public bool TurnPrepared { get; set; }

    /// <summary>How much of the round its turns have shared out, in game milliseconds.</summary>
    public decimal RoundElapsedMs { get; set; }

    /// <summary>
    /// Time the turns taken still owe the campaign's clock, in game milliseconds; the fight plays it before it goes on.
    /// Zero when it has passed but something due at its last moment is still to happen; null when nothing is owed.
    /// </summary>
    public decimal? OwedMs { get; set; }

    /// <summary>What the active turn costs the clock.</summary>
    public CombatTurnTime TurnTime { get; set; }

    /// <summary>Index into the fixed initiative order when initiative is not elective.</summary>
    public int TurnIndex { get; set; }

    public string? ActiveActorId { get; set; }

    public string? LastActorId { get; set; }

    public int? FledSide { get; set; }

    public int? SurrenderedSide { get; set; }

    public int? Winner { get; set; }

    /// <summary>Pending delayed casts/actions scheduled to land later in the current round.</summary>
    public List<PendingCastState> PendingCasts { get; set; } = [];

    /// <summary>Next deterministic sequence number for delayed cast IDs (persisted across save/reload).</summary>
    public int NextPendingCastSequence { get; set; }

    /// <summary>Last round in which a side-scoped morale rule fired, keyed by side index.</summary>
    public Dictionary<int, int> LastMoraleRound { get; set; } = [];

    /// <summary>Rolled initiative scores for the current round, keyed by combatant ID, used to interleave delayed casts deterministically.</summary>
    public Dictionary<string, decimal> RoundInitiatives { get; set; } = [];

    public List<string> TurnOrder { get; set; } = [];

    public List<string> TookTurns { get; set; } = [];

    public Dictionary<string, CombatControlMode> Controllers { get; set; } = [];

    /// <summary>
    /// The explicit continuation phase of each authored behavior. The live
    /// owner fills this from <see cref="CombatBehaviorController.States"/> and
    /// restores it before the next proposal; it contains no evaluator or
    /// executable state.
    /// </summary>
    public Dictionary<string, CombatBehaviorState> BehaviorStates { get; set; } = [];

    /// <summary>Explicit behavior overrides, including null opt-outs, by actor ID.</summary>
    public Dictionary<string, string?> BehaviorAssignments { get; set; } = [];

    /// <summary>Behavior proposal committed by an action waiting on an interrupt.</summary>
    public string? BehaviorPendingActorId { get; set; }

    public string? BehaviorPendingId { get; set; }

    public int? BehaviorPendingRuleIndex { get; set; }

    public int? BehaviorPendingStepIndex { get; set; }

    public bool BehaviorPendingMovementOnly { get; set; }

    public CombatDecision? PendingDecision { get; set; }

    /// <summary>
    /// The keyed random scope and next logical draw used by a live combat.
    /// Engine streams do not expose a serializable cursor, so persistence
    /// carries the deterministic continuation key instead of an opaque Rng.
    /// </summary>
    public string? RandomScope { get; set; }

    public long NextRandomKey { get; set; }

    /// <summary>What the pending reaction choice interrupts.</summary>
    public CombatInterruptFrameState? PendingInterrupt { get; set; }

    public CombatCheckState? PendingCheck { get; set; }

    /// <summary>Committed dice journal for the pending check, kept separate from the observable choice record.</summary>
    public List<DiceRoll> PendingCheckRolls { get; set; } = [];

    /// <summary>The check operation a post-roll choice waits in, when it isn't an action's own check.</summary>
    public CombatOperationState? PendingCheckOperation { get; set; }

    /// <summary>The action a post-roll choice waits in.</summary>
    public CombatActionState? PendingCheckAction { get; set; }

    /// <summary>The move a post-roll choice waits in.</summary>
    public CombatMovementState? PendingCheckMovement { get; set; }

    /// <summary>What the reactions resolving around the pending choice interrupted, outermost first.</summary>
    public List<CombatInterruptFrameState> ParentInterrupts { get; set; } = [];

    public List<CombatFactState> Facts { get; set; } = [];

    /// <summary>Snapshot of the already-paid committed use so target selection survives item consumption or decay across save/reload.</summary>
    public CombatUseState? CommittedUse { get; set; }

    public string? CommittedActorId { get; set; }

    public int? CommittedMaximumTargets { get; set; }

    public decimal? CommittedTargetBudget { get; set; }

    public string? CommittedSpellId { get; set; }

    public int? CommittedSpellPower { get; set; }

    public int? CommittedSpellMaxPower { get; set; }

    public long? CommittedTargetRollStart { get; set; }

    /// <summary>Dice consumed while evaluating a committed target cap.</summary>
    public List<DiceRoll> CommittedTargetRolls { get; set; } = [];

    /// <summary>The start or end of a round or turn that a choice is holding up.</summary>
    public CombatBoundaryState? Boundary { get; set; }

    /// <summary>Whose turns have already ended in an action-slots round.</summary>
    public List<string> EndedTurns { get; set; } = [];

    /// <summary>The operation lists that were running, outermost first.</summary>
    public List<CombatOperationState> OperationStack { get; set; } = [];

    /// <summary>Indices of once-only encounter floor triggers already fired in this fight.</summary>
    public List<int> FiredTriggers { get; set; } = [];

    /// <summary>Terrain cells cleared into open ground by encounter floor triggers.</summary>
    public List<Cell> OpenedCells { get; set; } = [];

    /// <summary>Campaign or area variable assignments recorded by encounter floor triggers.</summary>
    public List<CombatTriggerVariable> TriggerVariables { get; set; } = [];

    /// <summary>Qualified event IDs queued by encounter floor triggers to run after combat.</summary>
    public List<string> TriggerEventIds { get; set; } = [];

    public List<CombatDroppedItemState> DroppedItems { get; set; } = [];

    /// <summary>Next deterministic sequence number for persistent combat field IDs.</summary>
    public int NextFieldSequence { get; set; }

    /// <summary>Active persistent combat fields currently on the battlefield.</summary>
    public List<ActiveCellFieldState> ActiveFields { get; set; } = [];

    /// <summary>Active combat time-stop state, or null when time flows normally.</summary>
    public CombatTimeStopState? TimeStop { get; set; }

    /// <summary>Active global combat lighting override, or null under normal lighting.</summary>
    public CombatLightingState? Lighting { get; set; }

    /// <summary>Current timeline tick in action_slots schedule mode (0 in initiative mode).</summary>
    public int CurrentTick { get; set; }

    /// <summary>Active scheduled slot ID when waiting inside an action_slots turn.</summary>
    public string? ActiveSlotId { get; set; }

    /// <summary>Next deterministic sequence number for scheduled slot IDs.</summary>
    public int NextSlotSequence { get; set; }

    /// <summary>Scheduled action/event slots for the active round.</summary>
    public List<CombatScheduleSlotState> ScheduledSlots { get; set; } = [];

    /// <summary>Per-combatant battle orders and stances.</summary>
    public List<CombatOrderState> CombatantOrders { get; set; } = [];

    /// <summary>Next deterministic sequence number for timed combat effect IDs.</summary>
    public int NextTimedEffectSequence { get; set; }

    /// <summary>Active timed combat effects (wards, clouds, barriers, auras, countdowns).</summary>
    public List<CombatTimedEffectState> TimedEffects { get; set; } = [];

    /// <summary>In-progress timed effect pulse suspended on a manual reaction, if any.</summary>
    public CombatPendingEffectPulseState? PendingEffectPulse { get; set; }

    /// <summary>Queued script operations waiting to drain in exact script order across manual reactions (R12004-11 &amp; R12004-18).</summary>
    public List<CombatQueuedScriptOp> PendingScriptOps { get; set; } = [];

    /// <summary>True when combat.round_start suspended before scheduling the current round's slots (R12004-17).</summary>
    public bool PendingRoundStartSchedule { get; set; }

    /// <summary>True when the active scheduled slot was already handled by a combat.order hook (R12004-13).</summary>
    public bool ActiveSlotHandledByOrder { get; set; }

    /// <summary>Round in which combat.tick was last raised (R12004-15).</summary>
    public int LastTickEventRound { get; set; }

    /// <summary>Tick on which combat.tick was last raised (R12004-15).</summary>
    public int LastTickEventTick { get; set; } = int.MinValue;

    /// <summary>The open round's orders, in a fight of simultaneous turns.</summary>
    public RoundPlan? Plan { get; set; }

    public List<CombatantState> Combatants { get; set; } = [];

    public static string ToJson(CombatContinuationState state)
    {
        return JsonSerializer.Serialize(state, CoreIndentedJsonContext.Default.CombatContinuationState);
    }

    public static CombatContinuationState FromJson(string json)
    {
        return JsonSerializer.Deserialize(json, CoreJsonContext.Default.CombatContinuationState)
            ?? throw new JsonException("A combat continuation must be a JSON object.");
    }
}

/// <summary>
/// What a fight keeps of one combatant besides its character. Definition references are
/// qualified IDs, so a save loader can resolve them against the already checked
/// module set without replaying prior actions.
/// </summary>
public sealed class CombatantState
{
    public string Id { get; set; } = "";

    public string? Name { get; set; }

    public int Side { get; set; }

    public int? OriginalSide { get; set; }

    public CombatControlMode? OriginalController { get; set; }

    public int? SideOverrideRounds { get; set; }

    public bool SideOverrideAppliedThisTurn { get; set; }

    public CombatTransformState? Transform { get; set; }

    public int Group { get; set; }

    public int Row { get; set; } = 1;

    public int? ExplicitRow { get; set; }

    /// <summary>Its place on its side's board (local x, y), in a fight on boards.</summary>
    public int[]? Board { get; set; }

    public bool Identified { get; set; } = true;

    public string? UnknownName { get; set; }

    public bool Summoned { get; set; }

    public bool Defeated { get; set; }

    public bool Escaped { get; set; }

    public decimal SurprisedRounds { get; set; }

    public Cell? Position { get; set; }

    public Dictionary<string, int> Budget { get; set; } = [];

    public Dictionary<string, int> Rolled { get; set; } = [];

    public List<string> AppliedThisTurn { get; set; } = [];

    /// <summary>By condition, its turns left of each one given in rounds. The condition itself is the character's.</summary>
    public Dictionary<string, decimal> TurnsLeft { get; set; } = [];

    public CombatControlMode Controller { get; set; }
}
