using RustyTales.Kernel.Expressions;

namespace RustyTales.Sdk;

/// <summary>
/// The fixed phases of one committed movement step, run in this order.
/// Domains subscribe <see cref="MovementStep"/>s to phases; within a phase,
/// steps run in registration order (domains in the registry's order, then each
/// domain's own order). Returning <see cref="MovementOutcome.Stop"/> or an
/// interruption (relocation, blocking input/combat, or end) halts the remaining
/// phases cleanly so old-area effects never run after a portal, pit, dialogue,
/// or fight.
/// </summary>
public enum MovementPhase
{
    /// <summary>Explored cells, automap sweep, passive secret checks, and proximity auto-pickups.</summary>
    Visibility,

    /// <summary>Location presence notices (stranded characters) and area/cell antimagic dispels.</summary>
    Presence,

    /// <summary>Step-based upkeep (condition/item each_step, step expiries, stepped systemic clock).</summary>
    Upkeep,

    /// <summary>Weighted pressure plates and object triggers synced on movement.</summary>
    Plates,

    /// <summary>Vertical pit / floor-drop hazards that may relocate or halt movement.</summary>
    Hazards,

    /// <summary>Periodic <c>step_events</c> (area and campaign) keyed to <c>ElapsedSteps</c>.</summary>
    Periodic,

    /// <summary>Tilemap tile step effects (on-enter terrain hazards and events).</summary>
    Tile,

    /// <summary>Floor triggers (<c>area.triggers</c>) and 3D continuous trigger volumes.</summary>
    Triggers,

    /// <summary>Authored cell events and portals (<c>area.cells</c>).</summary>
    Cell,

    /// <summary>Turn-based area character actor cadence and contact checks.</summary>
    Actors,

    /// <summary>Step-based wandering encounter rolls (<c>area.wandering</c>).</summary>
    Encounters,

    /// <summary>Post-move domain observers after ordered consequences.</summary>
    Post,
}

/// <summary>Whether the movement pipeline should continue to subsequent phases or halt immediately.</summary>
public enum MovementOutcome
{
    /// <summary>Continue running subsequent movement steps.</summary>
    Continue,

    /// <summary>Halt remaining movement steps immediately (for example after a pit fall, portal, dialogue, or fight).</summary>
    Stop,
}

/// <summary>
/// Context passed through every registered <see cref="MovementStep"/> for one committed move
/// (or one discrete travel step within a multi-step continuous move).
/// </summary>
public sealed class CommittedMovement
{
    public required string Mover { get; init; }

    public required string Cause { get; init; }

    public required string AreaId { get; init; }

    public required WorldPoint Start { get; init; }

    public required WorldPoint End { get; init; }

    public required IReadOnlyList<(int X, int Y)> CrossedCells { get; init; }

    public required double Distance { get; init; }

    public bool Continuous { get; init; }

    /// <summary>Whether this pass accounts for a completed travel step (<c>ElapsedSteps</c> incremented; upkeep, periodic <c>step_events</c>, and wandering are eligible).</summary>
    public bool HasTravelStep { get; init; } = true;

    /// <summary>Whether this pass entered a new integer cell (cell-scoped presence, hazards, tile effects, triggers, and actor cadence).</summary>
    public bool EnteredNewCell { get; init; } = true;

    /// <summary>Elapsed step duration in milliseconds for continuous trigger-volume stay timing (0 for discrete grid steps).</summary>
    public long StepMs { get; init; }

    /// <summary>Set by <see cref="MovementPhase.Tile"/>, <see cref="MovementPhase.Triggers"/>, <see cref="MovementPhase.Cell"/>, or <see cref="MovementPhase.Actors"/> when an event/contact ran that suppresses wandering encounters for this step.</summary>
    public bool SuppressEncounters { get; set; }

    /// <summary>Set when any step returned <see cref="MovementOutcome.Stop"/> or an interruption halted the remaining phases.</summary>
    public bool Interrupted { get; set; }

    /// <summary>True when the party is the mover (as opposed to a character or non-party tactical body).</summary>
    public bool IsParty => string.Equals(Mover, "party", StringComparison.Ordinal);
}

/// <summary>A domain's work in one phase of a committed movement step.</summary>
/// <param name="Name">Names the step in traces: <c>features.step_events</c>.</param>
public sealed record MovementStep(
    MovementPhase Phase,
    string Name,
    Func<DomainContext, CommittedMovement, MovementOutcome> Run);

/// <summary>Post-move event raised via <see cref="MovementHooks.Committed"/> after ordered movement consequences complete.</summary>
public sealed record MovementCommittedRaised(
    string Mover,
    string Cause,
    string Area,
    double FromX,
    double FromY,
    double FromZ,
    double ToX,
    double ToY,
    double ToZ,
    double Distance,
    int Steps,
    IReadOnlyList<(int X, int Y)> CrossedCells,
    bool Interrupted);

/// <summary>Movement event points shared across grid, tactics, and continuous 3D travel.</summary>
public static class MovementHooks
{
    /// <summary>Raised after a committed movement finishes its ordered consequences (or stops on interruption).</summary>
    public static EventPoint<MovementCommittedRaised> Committed { get; } = new(
        "movement.committed",
        "A mover committed a resolved move (grid step, stepped tactics step, continuous travel, sector exit, forced move, or character move): raised after ordered movement consequences complete or halt on interruption.",
        [
            new("mover", ExprType.Text, "Who moved: \"party\", \"body:<id>\", \"character:<id>\", or \"party:<id>\" for a party that travels together."),
            new("cause", ExprType.Text, "Why the move occurred: \"walk\", \"continuous\", \"tactics\", \"sector_exit\", \"forced\", \"teleport\", or \"character\"."),
            new("area", ExprType.Text, "The area where the move started (module:id).", "area"),
            ScriptField.RecordOf("from", TacticsHooks.Point3D, "Starting position before the move."),
            ScriptField.RecordOf("to", TacticsHooks.Point3D, "Reached position after collision."),
            new("distance", ExprType.Number, "Actual travel distance covered after collision, rounded to 4 decimal places."),
            new("steps", ExprType.Number, "Number of discrete travel steps completed by this move (0 for partial continuous travel or character motion)."),
            ScriptField.RecordOf("crossed_cells", FormationHooks.Point, "Integer cells entered during this move, in traversal order.", list: true),
            new("interrupted", ExprType.Boolean, "True when relocation, pit, blocking choice, combat, or campaign end halted remaining movement consequences."),
        ],
        raised =>
        [
            ("mover", ScriptArg.Of(raised.Mover)),
            ("cause", ScriptArg.Of(raised.Cause)),
            ("area", ScriptArg.Of(raised.Area)),
            ("from", TacticsHooks.Point3DArg(raised.FromX, raised.FromY, raised.FromZ)),
            ("to", TacticsHooks.Point3DArg(raised.ToX, raised.ToY, raised.ToZ)),
            ("distance", ScriptArg.Of((decimal)Math.Round(raised.Distance, 4))),
            ("steps", ScriptArg.Of(raised.Steps)),
            ("crossed_cells", ScriptArg.Records(raised.CrossedCells.Select(cell => (IReadOnlyList<(string, ScriptArg)>)[
                ("x", ScriptArg.Of(cell.X)),
                ("y", ScriptArg.Of(cell.Y)),
            ]))),
            ("interrupted", ScriptArg.Of(raised.Interrupted)),
        ]);
}
