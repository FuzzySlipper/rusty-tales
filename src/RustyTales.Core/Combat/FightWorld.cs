using RustyTales.Core.Characters;

namespace RustyTales.Core.Combat;

/// <summary>
/// What a fight needs of the world around it: its clock, and somewhere to put what a fighter takes.
/// Nothing moves the clock while anyone chooses: each turn owes its share of the round once its result
/// stands (<see cref="CombatRunner.OwedMs"/>), and the fight plays that time before it goes on.
/// </summary>
internal interface IFightWorld
{
    /// <summary>The moment condition timers count from, in game milliseconds.</summary>
    long NowMs { get; }

    /// <summary>Whether something else ends <paramref name="member"/>'s timed conditions when they are due.</summary>
    bool KeepsConditionsOf(Combatant member);

    /// <summary>Records the fight as it stands, so that a failure later goes back no further than this.</summary>
    void Commit();

    /// <summary>
    /// Plays the time <paramref name="fight"/> owes, keeping <see cref="CombatRunner.OwedMs"/> to what is
    /// left. False when the fight can't go on now: the clock is already moving or was stopped, or the game ended.
    /// </summary>
    bool Play(CombatRunner fight);

    /// <summary>Puts <paramref name="item"/>, which <paramref name="taker"/> took in the fight, where the taker's things go.</summary>
    void Stow(ItemCopy item, Character taker);
}

/// <summary>The world of a fight with no campaign around it, as <c>tales sim</c> runs.</summary>
internal sealed class LoneFightWorld : IFightWorld
{
    private decimal _nowMs;

    public long NowMs => (long)decimal.Floor(_nowMs);

    public bool KeepsConditionsOf(Combatant member) => false;

    public void Commit()
    {
    }

    public bool Play(CombatRunner fight)
    {
        _nowMs += fight.OwedMs ?? 0;
        fight.EndDueConditions(NowMs);
        return true;
    }

    public void Stow(ItemCopy item, Character taker) => taker.Pack.Add(item);
}

/// <summary>What a turn costs the clock, settled as the turn begins.</summary>
public enum CombatTurnTime
{
    /// <summary>Nothing: a creature that was already down when its turn came.</summary>
    None,

    /// <summary>Its share of the round.</summary>
    Share,

    /// <summary>Its share of the round, while <c>time_stop</c> held the clock still.</summary>
    Stopped,
}
