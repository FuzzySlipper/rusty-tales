using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;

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

    /// <summary>Records the fight as it stands, so that a failure later goes back no further than this.</summary>
    void Commit();

    /// <summary>
    /// Plays the time <paramref name="fight"/> owes, keeping <see cref="CombatRunner.OwedMs"/> to what is
    /// left. False when the fight can't go on now: the clock is already moving or was stopped, or the game ended.
    /// </summary>
    bool Play(CombatRunner fight);

    /// <summary>Puts <paramref name="item"/>, which <paramref name="taker"/> took in the fight, where the taker's things go.</summary>
    void Stow(ItemCopy item, Character taker);

    /// <summary>Makes a character from <paramref name="definition"/> during the fight, with an ID and a place in the world while the fight lasts.</summary>
    /// <param name="fight">The fight's dice, for a world with none of its own.</param>
    Character Make(Definition definition, string name, Evaluator fight);

    /// <summary>Has <paramref name="arrival"/>, just made, stay with <paramref name="by"/> for <paramref name="lastsMs"/> of game time, after the fight too.</summary>
    /// <param name="items">What becomes of its things when it goes (<c>drop</c> or <c>vanish</c>), or null for what its definition says.</param>
    void Bind(Character arrival, Character by, long lastsMs, string? items);

    /// <summary>ID of the character <paramref name="fighter"/> is bound to, and flees with, or null.</summary>
    string? BoundTo(Character fighter);

    /// <summary>Whether <paramref name="fighter"/> is in the player's party.</summary>
    bool InParty(Character fighter);

    /// <summary>Gives <paramref name="fighter"/> <paramref name="count"/> levels, as many as need no choice nobody has made. Returns how many.</summary>
    int GiveLevels(Character fighter, int count, Evaluator fight);
}

/// <summary>The world of a fight with no campaign around it, as <c>tales sim</c> runs.</summary>
internal sealed class LoneFightWorld : IFightWorld
{
    private readonly CharacterIds _ids = new();
    private readonly SortedDictionary<string, (long EndsMs, string By)> _stays = new(StringComparer.Ordinal);
    private decimal _nowMs;

    public long NowMs => (long)decimal.Floor(_nowMs);

    public void Commit()
    {
    }

    public bool Play(CombatRunner fight)
    {
        _nowMs += fight.OwedMs ?? 0;

        // Orders that land now come before what is due at this very moment.
        long dueMs = fight.OrdersLandNext ? (long)decimal.Ceiling(_nowMs) - 1 : NowMs;
        fight.EndDueConditions(dueMs);
        foreach (string id in _stays.Where(stay => stay.Value.EndsMs <= dueMs).OrderBy(stay => stay.Value.EndsMs).Select(stay => stay.Key).ToList())
        {
            _stays.Remove(id);
            fight.Depart(fight.CombatantById(id)!);
        }

        return true;
    }

    public void Stow(ItemCopy item, Character taker) => taker.Pack.Add(item);

    public Character Make(Definition definition, string name, Evaluator fight)
    {
        Character arrival = CharacterMaker.Make(fight.Rules, definition, name, fight);
        arrival.Id = _ids.Numbered(definition);
        return arrival;
    }

    public void Bind(Character arrival, Character by, long lastsMs, string? items) => _stays[arrival.Id] = (checked(NowMs + lastsMs), by.Id);

    public string? BoundTo(Character fighter) => _stays.TryGetValue(fighter.Id, out (long EndsMs, string By) stay) ? stay.By : null;

    public bool InParty(Character fighter) => false;

    public int GiveLevels(Character fighter, int count, Evaluator fight) => LevelPlan.Give(fight.Rules, fighter, count, chooses: false, fight.Dice!, []);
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
