using RustyTales.Core.Definitions;
using RustyTales.Kernel.Modules;
using RustyTales.Core.Domains;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Core.Campaigns;

public sealed partial class CampaignRunner
{
    /// <summary>
    /// Advances the simulation to an absolute millisecond deadline. The caller chooses when
    /// time may run and may supply a stop reason for a newly raised hold or interruption.
    /// A partial fixed step stays on the clock and in the save instead of being rounded up.
    /// </summary>
    public ClockAdvanceResult AdvanceClockTo(long deadlineMs, ITalesRandom random, List<PlayFact> facts, Func<string?>? stopReason = null)
    {
        DiceRoller dice = new(random, _state.Seed, "tales.clock.advance");
        return AdvanceTimeline(new ClockDeadline(ClockTimeBasis.Simulation, deadlineMs), CalendarInstantAtSimulation(deadlineMs), dice, random, facts, stopReason);
    }

    /// <summary>
    /// Advances by simulation milliseconds while retaining any fractional position left by a scaled calendar.
    /// Time a timer jumps on the way is added to <paramref name="durationMs"/>, not taken out of it, so
    /// one 16 ms frame and two of 8 ms end at the same moment.
    /// </summary>
    public ClockAdvanceResult AdvanceClockBy(long durationMs, ITalesRandom random, List<PlayFact> facts, Func<string?>? stopReason = null)
    {
        long duration = Math.Max(0, durationMs);
        long deadline = checked(_state.Clock.PresentMs + duration);
        decimal target = ExactCalendarTime + (duration * TimelineScale);
        DiceRoller dice = new(random, _state.Seed, "tales.clock.advance");
        return AdvanceTimeline(new ClockDeadline(ClockTimeBasis.Simulation, deadline), target, dice, random, facts, stopReason, relative: true);
    }

    /// <summary>Advances by calendar milliseconds; as in <see cref="AdvanceClockBy"/>, a jump on the way comes on top.</summary>
    internal ClockAdvanceResult AdvanceCalendarTime(long deltaGameMs, DiceRoller dice, List<PlayFact> facts, bool discretePassage = false)
    {
        ClockDeadline deadline = new(ClockTimeBasis.Calendar, checked(_state.Time.GameMs + deltaGameMs));
        return AdvanceTimeline(deadline, ExactCalendarTime + deltaGameMs, dice, null, facts, null, discretePassage, relative: true);
    }

    private int _timelineDepth;

    /// <summary>Whether the clock is being moved now, by something that has not finished with it.</summary>
    internal bool ClockIsMoving => _timelineDepth > 0;

    /// <summary>
    /// Plays <paramref name="gameMs"/> of a turn-based fight: calendar time, with the clock's steps
    /// where the area runs them. <paramref name="left"/> hears how much is still to play each time it moves.
    /// </summary>
    internal void PlayFightTime(decimal gameMs, ITalesRandom random, List<PlayFact> facts, Action<decimal> left)
    {
        decimal target = ExactCalendarTime + gameMs;
        ClockDeadline deadline = new(ClockTimeBasis.Calendar, checked((long)decimal.Floor(target)));
        DiceRoller dice = new(random, _state.Seed, "tales.clock.advance");
        AdvanceTimeline(deadline, target, dice, EvaluateClock().RunsClock ? random : null, facts, null, relative: true, left: left);
    }

    /// <summary>How much due work may run at one moment before the game stops with a report instead of never moving on.</summary>
    private const int ClockWorkRunsPerInstant = 100_000;

    private decimal TimelineScale => (decimal)Calendar.TimeScale;

    private decimal ExactCalendarTime => _state.Time.GameMs + _state.Time.GameFractionMs;

    // Both clocks start at zero and only this file moves them, so the calendar is always the simulation times its speed.
    internal decimal CalendarInstantAtSimulation(long simulationMs) => simulationMs * TimelineScale;

    internal long SimulationAtCalendar(long gameMs) => Math.Max(0, checked((long)decimal.Floor(gameMs / TimelineScale)));

    internal long CalendarAtSimulation(long simulationMs) => Math.Max(0, checked((long)decimal.Floor(CalendarInstantAtSimulation(simulationMs))));

    private ClockAdvanceResult AdvanceTimeline(
        ClockDeadline requested,
        decimal targetExactGame,
        DiceRoller dice,
        ITalesRandom? stepRandom,
        List<PlayFact> facts,
        Func<string?>? stopReason,
        bool discretePassage = false,
        bool relative = false,
        Action<decimal>? left = null)
    {
        _timelineDepth++;
        ClockAdvanceResult result;
        try
        {
            result = MoveTimeline(requested, targetExactGame, dice, stepRandom, facts, stopReason, discretePassage, relative, left);
        }
        finally
        {
            _timelineDepth--;
        }

        if (!ClockIsMoving && Fights.WaitsForClock)
        {
            Fights.ResumeCombat(dice.Random, facts);
        }

        return result;
    }

    private ClockAdvanceResult MoveTimeline(
        ClockDeadline requested,
        decimal targetExactGame,
        DiceRoller dice,
        ITalesRandom? stepRandom,
        List<PlayFact> facts,
        Func<string?>? stopReason,
        bool discretePassage,
        bool relative,
        Action<decimal>? reportLeft)
    {
        CalendarConfig calendar = Calendar;
        targetExactGame = Math.Max(ExactCalendarTime, targetExactGame);
        ClockDeadline LeftAt(ClockTimeBasis basis) => new(basis, basis == ClockTimeBasis.Simulation ? _state.Clock.PresentMs : _state.Time.GameMs);
        ClockDeadline left = LeftAt(requested.Basis);
        decimal leftExact = ExactCalendarTime;
        CampaignContext context = new(this, dice, facts);
        string? stopped = _state.Ended ? "ended" : stopReason?.Invoke();

        // A hold raised while time moves takes effect once everything due at that moment has run.
        while (stopped is null)
        {
            RunDueClockWork(context);
            if (relative)
            {
                // Whatever moved the clock since this loop last did is a jump made by the work it ran.
                targetExactGame += ExactCalendarTime - leftExact;
                requested = requested with { AtMs = requested.AtMs + LeftAt(requested.Basis).AtMs - left.AtMs };
            }

            stopped = _state.Ended ? "ended" : stopReason?.Invoke();
            if (stopped is not null || ExactCalendarTime >= targetExactGame)
            {
                break;
            }

            long nowSim = _state.Clock.PresentMs;
            long nowGame = _state.Time.GameMs;
            decimal nowExact = ExactCalendarTime;
            decimal nextExact = targetExactGame;

            foreach (ClockWork work in _rules.Domains.ClockWorkItems)
            {
                if (work.Next(context) is ClockDeadline due)
                {
                    Consider(due);
                }
            }

            if (stepRandom is not null)
            {
                Consider(new ClockDeadline(ClockTimeBasis.Simulation, checked(_state.Clock.ElapsedMs + _state.Clock.StepMs)));
            }

            long nextSim = Math.Max(nowSim, checked((long)decimal.Floor(nextExact / TimelineScale)));
            long simDelta = nextSim - nowSim;
            long? step = null;
            if (stepRandom is null)
            {
                _state.Clock.Jump(simDelta);
            }
            else
            {
                step = _state.Clock.AdvancePartial(checked((int)simDelta));
            }

            _state.Time.GameMs = checked((long)decimal.Floor(nextExact));
            _state.Time.GameFractionMs = nextExact - _state.Time.GameMs;
            _state.ElapsedDays = calendar.GameMsToDays(_state.Time.GameMs);
            leftExact = nextExact;
            reportLeft?.Invoke(targetExactGame - nextExact);
            left = LeftAt(requested.Basis);
            long nextGame = _state.Time.GameMs;
            if (discretePassage && (nextSim != nowSim || nextGame != nowGame))
            {
                ClockPassage passage = new(nowSim, nextSim, nowGame, nextGame);
                foreach (ClockPassageObserver observer in _rules.Domains.ClockPassageObservers)
                {
                    observer.Run(context.WithoutDice(), passage);
                }
            }

            if (step is long index)
            {
                RunDueClockWork(context, ClockPhase.Movement);
                if (!_state.Ended && stopReason?.Invoke() is null)
                {
                    RunClockStep(index, stepRandom!, facts);
                }
            }

            void Consider(ClockDeadline due)
            {
                decimal instant = due.Basis == ClockTimeBasis.Simulation
                    ? CalendarInstantAtSimulation(due.AtMs)
                    : due.AtMs;
                if (instant <= nowExact || instant > nextExact)
                {
                    return;
                }

                nextExact = instant;
            }
        }

        decimal remaining = Math.Max(0, targetExactGame - ExactCalendarTime) / (requested.Basis == ClockTimeBasis.Simulation ? TimelineScale : 1);
        return new ClockAdvanceResult(requested, _state.Clock.PresentMs, _state.Time.GameMs, checked((long)decimal.Ceiling(remaining)), stopped);
    }

    private void RunDueClockWork(CampaignContext context, ClockPhase? throughPhase = null)
    {
        int runs = 0;
        while (!_state.Ended)
        {
            ClockWork? dueWork = null;
            ClockDeadline due = default;
            foreach (ClockWork work in _rules.Domains.ClockWorkItems)
            {
                if (throughPhase is ClockPhase phase && work.Phase > phase)
                {
                    break;
                }

                if (work.Next(context) is ClockDeadline candidate
                    && candidate.AtMs <= (candidate.Basis == ClockTimeBasis.Simulation ? _state.Clock.PresentMs : _state.Time.GameMs))
                {
                    dueWork = work;
                    due = candidate;
                    break;
                }
            }

            if (dueWork is null)
            {
                return;
            }

            if (++runs > ClockWorkRunsPerInstant)
            {
                throw new RuleFailure(new ModuleDiagnostic(
                    "clock.stuck",
                    $"Scheduled work '{dueWork.Name}' is still due at {due.AtMs} ms ({due.Basis}) after {ClockWorkRunsPerInstant} runs at one moment, so time can't move on. Something keeps scheduling more work for the same moment.",
                    _state.Campaign.Module,
                    _state.Campaign.File));
            }

            DomainContext scheduled = context.ForScheduledWork(FormattableString.Invariant($"tales.clock_work.{dueWork.Name}.{due.Basis}.{due.AtMs}"));
            dueWork.Run(scheduled);
        }
    }
}
