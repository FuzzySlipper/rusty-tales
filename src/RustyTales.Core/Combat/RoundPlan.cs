namespace RustyTales.Core.Combat;

/// <summary>How far a round of simultaneous turns has got.</summary>
public enum RoundPlanStage
{
    /// <summary>Everyone's turn is starting, one after another: conditions act and budgets fill.</summary>
    Starting,

    /// <summary>Orders are being given, and the clock holds.</summary>
    Ordering,

    /// <summary>The orders land, each at its moment.</summary>
    Landing,

    /// <summary>No order is left. What remains of the round passes, then everyone's turn ends.</summary>
    Over,
}

/// <summary>What one fighter is to do in a round of simultaneous turns.</summary>
/// <param name="Index">Which of its fighter's orders this is, from 0. A later one never lands before an earlier one.</param>
/// <param name="Use">The use to take, or null to flee.</param>
/// <param name="Cost">What it took from the budget when it was given.</param>
/// <param name="TargetIds">Whom it is aimed at; none for a use that takes as many as it can reach.</param>
/// <param name="Chosen">Whether someone picked the targets, rather than leaving portions and extra targets to the rules.</param>
/// <param name="Otherwise">What to do at that moment if this has become impossible.</param>
/// <param name="LandsAtMs">Its moment, in game milliseconds from the round's start; null until everyone has given their orders.</param>
public sealed record PlannedOrder(
    string ActorId,
    int Index,
    string Name,
    CombatUseState? Use,
    IReadOnlyDictionary<string, int> Cost,
    IReadOnlyList<string> TargetIds,
    IReadOnlyList<Cell>? Path = null,
    int? Power = null,
    bool Chosen = true,
    PlannedOrder? Otherwise = null,
    decimal? LandsAtMs = null,
    Cell? TargetCell = null)
{
    /// <summary>The order in words, with <paramref name="nameOf"/> naming its targets.</summary>
    public string Describe(Func<string, string> nameOf)
    {
        string at = TargetIds.Count == 0 ? "" : $" at {string.Join(", ", TargetIds.Select(nameOf))}";
        return Otherwise is null ? $"{Name}{at}" : $"{Name}{at}, else {Otherwise.Describe(nameOf)}";
    }
}

/// <summary>An order found possible at its moment, with the choice it was found possible as, which stands until it is carried out.</summary>
/// <param name="Later">
/// Whether its fighter carries out another order at the same moment first, which may bring this one within reach. It is
/// then looked at once more after that one.
/// </param>
/// <param name="AtFirst">For such a one, what it was found possible as when the moment began, if it was.</param>
public sealed record LandingOrder(PlannedOrder Order, CombatActionChoice? Choice, bool Later = false, LandingOrder? AtFirst = null);

/// <summary>Someone who fell to an enemy's order, and whose allies may react.</summary>
public sealed record PlannedFall(string FallenId, string ById);

/// <summary>A round of simultaneous turns, saved with the fight.</summary>
public sealed class RoundPlan
{
    public RoundPlanStage Stage { get; set; }

    /// <summary>Who can give orders this round.</summary>
    public List<string> Planners { get; set; } = [];

    /// <summary>The planners who may still give an order.</summary>
    public List<string> Waiting { get; set; } = [];

    /// <summary>Planners a player has left to choose for themselves this round.</summary>
    public List<string> LeftToThemselves { get; set; } = [];

    /// <summary>Orders yet to land, by fighter and then in the order given.</summary>
    public List<PlannedOrder> Orders { get; set; } = [];

    /// <summary>Orders landing at this moment that are still to be carried out.</summary>
    public List<LandingOrder> Landing { get; set; } = [];

    /// <summary>Whether orders of one moment are being carried out: nobody falls or gets away until all of them have been.</summary>
    public bool Held { get; set; }

    /// <summary>Who gets away once this moment's orders have been carried out, unless they fell.</summary>
    public List<string> Leaving { get; set; } = [];

    /// <summary>The enemy who last harmed each fighter at this moment, by the fighter's ID.</summary>
    public Dictionary<string, string> HarmedBy { get; set; } = [];

    /// <summary>Falls the fallen's allies have yet to react to.</summary>
    public List<PlannedFall> Falls { get; set; } = [];

    public RoundPlan Copy() => new()
    {
        Stage = Stage,
        Planners = [.. Planners],
        Waiting = [.. Waiting],
        LeftToThemselves = [.. LeftToThemselves],
        Orders = [.. Orders],
        Landing = [.. Landing],
        Held = Held,
        Leaving = [.. Leaving],
        HarmedBy = new Dictionary<string, string>(HarmedBy),
        Falls = [.. Falls],
    };
}

/// <summary>What a round of simultaneous turns shows: whether it is still being planned, and the orders yet to land.</summary>
/// <param name="WaitingIds">Who may still give an order.</param>
public sealed record RoundPlanObservation(RoundPlanStage Stage, IReadOnlyList<string> WaitingIds, IReadOnlyList<PlannedOrder> Orders);
