using RustyTales.Core.Conditions;
using RustyTales.Core.Definitions;

namespace RustyTales.Core.Combat;

/// <summary>
/// A fight's time. A round lasts the combat's <c>round_seconds</c>, and each turn takes an
/// equal share of what is left of it, so a round adds up to exactly its length however many
/// fighters drop out. A reaction is part of the turn it interrupts and adds nothing.
/// </summary>
public sealed partial class CombatRunner
{
    /// <summary>Shares are rounded to this many decimals of a millisecond, so that saved sums stay exact.</summary>
    private const int ShareDecimals = 6;

    private decimal _roundElapsedMs;
    private CombatTurnTime _turnTime;

    /// <summary>The clock this fight runs on; its own until a campaign gives it the central one.</summary>
    internal IFightClock Clock { get; set; } = new LoneFightClock();

    /// <summary>
    /// Time the turns taken so far still owe the clock, in game milliseconds: zero when it has passed but
    /// something due at its last moment is still to happen, null once everything has.
    /// </summary>
    internal decimal? OwedMs { get; set; }

    private decimal RoundMs => _combat.Json.GetProperty("round_seconds").GetDecimal() * 1000m;

    /// <summary>Gives the turn that just ended its share of the round.</summary>
    private void OweTurnTime()
    {
        if (_turnTime != CombatTurnTime.None)
        {
            int toCome = TurnsToCome();
            decimal left = RoundMs - _roundElapsedMs;
            Owe(toCome == 0 ? left : decimal.Round(left / (toCome + 1), ShareDecimals), _turnTime == CombatTurnTime.Stopped);
        }

        _turnTime = CombatTurnTime.None;
    }

    /// <summary>Owes what the round's turns left of it, when the last fighters due to act dropped out. False when nothing was left.</summary>
    private bool OweRestOfRound()
    {
        decimal left = RoundMs - _roundElapsedMs;
        if (left <= 0)
        {
            return false;
        }

        Owe(left, _timeStop is not null);
        return true;
    }

    private void Owe(decimal ms, bool stopped)
    {
        _roundElapsedMs += ms;
        if (!stopped)
        {
            OwedMs = (OwedMs ?? 0) + ms;
        }
    }

    /// <summary>How many turns this round still has for creatures that are up.</summary>
    private int TurnsToCome()
    {
        static bool Up(Combatant? member) => member is { Defeated: false, Escaped: false };
        if (IsActionSlotsSchedule)
        {
            return _scheduledSlots.Count(slot => !slot.Executed && !string.IsNullOrEmpty(slot.ActorId) && Up(Find(slot.ActorId)));
        }

        IEnumerable<Combatant> waiting = ElectiveInitiative ? Everyone : _order.Skip(_turnIndex);
        return waiting.Count(member => Up(member) && !_tookTurns.Contains(member));
    }

    /// <summary>
    /// Plays the time owed. The world is live while it plays, so who is still standing is worked out again after it.
    /// </summary>
    private bool PlayOwedTime()
    {
        Clock.Commit();
        if (!Clock.Play(this))
        {
            return false;
        }

        OwedMs = null;
        foreach (Combatant member in Everyone.ToList())
        {
            CheckDefeated(member);
        }

        ClearTimeStopIfCasterDefeated();
        Clock.Commit();
        return true;
    }

    /// <summary>When the first timed condition this fight must end itself is due, or null.</summary>
    internal long? NextConditionEndMs()
    {
        long? next = null;
        foreach (ActiveCondition entry in OwnTimedConditions().Select(held => held.Entry))
        {
            next = next is long earlier ? Math.Min(earlier, entry.Expiry.LongValue) : entry.Expiry.LongValue;
        }

        return next;
    }

    /// <summary>Ends the timed conditions this fight keeps that are due by <paramref name="nowMs"/>; the fallen lose theirs without a word.</summary>
    internal void EndDueConditions(long nowMs)
    {
        foreach ((Combatant member, ActiveCondition entry) in OwnTimedConditions().Where(held => held.Entry.Expiry.LongValue <= nowMs).ToList())
        {
            member.ActiveConditions.Remove(entry.Condition);
            if (!member.Defeated)
            {
                Record(new ConditionFact(member.DisplayName, entry.Condition.Name, false, null, entry.Condition), subject: member);
            }
        }
    }

    private IEnumerable<(Combatant Member, ActiveCondition Entry)> OwnTimedConditions() =>
        from member in Everyone
        where !Clock.KeepsConditionsOf(member)
        from entry in member.ActiveConditions.Entries
        where entry.TurnsLeft is null && entry.Expiry.Kind == ConditionExpiryKind.SystemicGameMs
        select (member, entry);

    /// <summary>
    /// Holds <paramref name="condition"/> on <paramref name="who"/> for <paramref name="rounds"/>: a timer on the
    /// clock, and while the holder takes turns in this fight, a count of those turns. The count is what makes
    /// "1 round" cover the holder's next turn whatever the initiative order; the timer is what is left without it.
    /// </summary>
    private void HoldForRounds(Combatant who, Definition condition, decimal rounds)
    {
        ActiveCondition entry = who.ActiveConditions.Find(condition)!;
        entry.Expiry = ConditionExpiry.SystemicGameMs(checked(Clock.NowMs + (long)decimal.Ceiling(Math.Max(0, rounds) * RoundMs)));
        entry.TurnsLeft = TakesTurns(who) ? rounds : null;
    }

    /// <summary>Whether <paramref name="member"/>'s turns still come round, which is what counts its conditions down.</summary>
    private bool TakesTurns(Combatant member) => !member.Escaped && (!member.Defeated || DownedConditions);

    /// <summary>Leaves <paramref name="member"/>'s conditions to the clock alone: it takes no more turns here.</summary>
    private static void StopCountingTurns(Combatant member)
    {
        foreach (ActiveCondition entry in member.ActiveConditions.Entries)
        {
            entry.TurnsLeft = null;
        }
    }
}
