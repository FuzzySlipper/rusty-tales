using RustyTales.Core.Definitions;
using RustyTales.Kernel.Modules;
using RustyTales.Core.Domains;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;
using RustyTales.Sdk.Simulations;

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

    /// <summary><see cref="ClockAdvanceResult.StopReason"/> when a group's wake failed (<see cref="TimeStopped"/>).</summary>
    public const string FailedWake = "failed";

    /// <summary>
    /// Whether a group's wake has failed. Nothing in the world moves on until <c>simulation retry</c> or
    /// <c>simulation set_aside</c>. A command already running finishes what it does, and the time it still
    /// had to pass is owed (<see cref="CampaignTime.Owed"/>) until then.
    /// </summary>
    public bool TimeStopped => SimulationsDomain.FailureIn(_state.Domains) is not null;

    /// <summary>
    /// Why time can't pass now, or null: a group's request is being carried out, and its answer is due at this
    /// moment. Whatever costs time asks this first, before it takes a fare or changes anything.
    /// </summary>
    internal string? TimeRefusal => _state.Domains.Find(SimulationsSection.Instance) is { Requesting: true }
        ? "a group's request can't pass time; the group can wake later instead, by returning a later next"
        : null;

    /// <summary>What a fight's turn had set going when a failed wake stopped it, to finish before the turn's own time; null when none did.</summary>
    private List<OwedTime>? _owedInFight;

    /// <summary>
    /// Keeps what is left of an advance that a failed wake or a pause for too much work stopped. One with
    /// nothing left is kept too, since what waits for its end (a jump's report, a fight that began on the way) still has to come.
    /// </summary>
    private ClockAdvanceResult Owing(ClockAdvanceResult result, Passing way, OwedJump? jump = null, OwedSteps? steps = null)
    {
        if (result.StopReason is FailedWake or WorkPause)
        {
            Owe(new OwedTime(result.RemainingGameMs, way, jump, Steps: steps));
        }

        return result;
    }

    private void Owe(OwedTime time)
    {
        _state.Time.Owed.Add(time with { Within = WithinNow });
        KeepInput();
    }

    /// <summary>Keeps how the player had set the clock, for the time that is owed. Later changes, or a save and load, don't change what was begun.</summary>
    private void KeepInput() => (_state.Time.OwedPaused, _state.Time.OwedHeld) = (Paused, [.. _held.Order(StringComparer.Ordinal)]);

    private void Hold(IReadOnlyCollection<string> inputs)
    {
        _held.Clear();
        _held.UnionWith(inputs);
    }

    private OwedWithin WithinNow => Fights.Playing ? OwedWithin.Fight : ClockIsMoving ? OwedWithin.Advance : OwedWithin.Nothing;

    /// <summary>
    /// Once the host has dealt with a failed wake, or goes on after a pause: runs what is still due at this
    /// moment, then passes the time owed as it would have passed. If time stops again, what is left is owed
    /// again, in the same order.
    /// </summary>
    private void PassOwedTime(ITalesRandom random, List<PlayFact> facts)
    {
        DiceRoller dice = new(random, _state.Seed, "tales.clock.advance");
        List<OwedTime> owed = [.. _state.Time.Owed];
        _state.Time.Owed.Clear();
        (bool paused, List<string> held) = (Paused, [.. _held]);
        bool pausedThen = _state.Time.OwedPaused;
        bool explicitWait = _inExplicitWait;
        bool mayInterrupt = _mayInterrupt;
        bool mayPause = _mayPause;
        Paused = pausedThen;
        Hold(_state.Time.OwedHeld);
        (_state.Time.OwedPaused, _state.Time.OwedHeld) = (false, []);
        _inExplicitWait = true;
        _mayInterrupt = owed.Any(time => time is { Within: OwedWithin.Nothing, Steps.Interruptible: true } or { Within: OwedWithin.Nothing, Jump.Interruptible: true });
        _mayPause = WorkPerTurn is not null;
        int away = owed.Count(IsJourney);
        _travelling += away;
        try
        {
            // Time stopped partway through a moment. The advance that goes on first finishes it, and so does
            // each that another was made in, once that one is done.
            bool partway = owed.Count > 0 && Moves(owed[0]);
            if (!partway && owed is not [{ Within: OwedWithin.Fight } or { Way: Passing.Fight }, ..])
            {
                WithinAnAdvance(() => RunDueClockWork(new CampaignContext(this, dice, facts)));
            }

            List<OwedTime> inFight = [];
            while (owed.Count > 0)
            {
                OwedTime time = owed[0];
                owed.RemoveAt(0);
                if (IsJourney(time))
                {
                    away--;
                    _travelling--;
                }

                if (Halted)
                {
                    _state.Time.Owed.Add(time);
                }
                else if (time.Within == OwedWithin.Fight)
                {
                    inFight.Add(time);
                }
                else if (time.Way == Passing.Fight)
                {
                    _owedInFight = inFight;
                    ResumeWaitingFight(random, facts);
                }
                else
                {
                    _finishMoment = partway && Moves(time);
                    partway = time.Within == OwedWithin.Advance;
                    bool suspended = false;
                    if (partway)
                    {
                        WithinAnAdvance(() => suspended = Pass(time, dice, facts));
                    }
                    else
                    {
                        suspended = Pass(time, dice, facts);
                    }

                    if (suspended)
                    {
                        KeepWithSuspended(owed, time.Within);
                    }
                }
            }

            ResumeWaitingFight(random, facts);
        }
        finally
        {
            _owedInFight = null;
            _finishMoment = false;
            _travelling -= away;
            if (_state.Time.Owed.Count > 0)
            {
                KeepInput();
            }

            // What the player has set since stands; otherwise what the time itself did, such as entering an area that starts paused.
            Paused = paused == pausedThen ? Paused : paused;
            Hold(held);
            _inExplicitWait = explicitWait;
            _mayInterrupt = mayInterrupt;
            _mayPause = mayPause;
        }

        static bool Moves(OwedTime time) => time.Way is Passing.Steps or Passing.Turns or Passing.Calendar or Passing.Jump;
    }

    /// <summary>Passes one piece of owed time; returns whether it ended in an activity that was interrupted and waits for <c>continue</c>.</summary>
    private bool Pass(OwedTime time, DiceRoller dice, List<PlayFact> facts)
    {
        switch (time.Way)
        {
            case Passing.Steps:
                PassSteps(time.GameMs, time.Steps!, dice.Random, facts, paced: true);
                break;
            case Passing.Turns:
                PassTurns(time.GameMs, dice.Random, facts);
                break;
            case Passing.Calendar:
                AdvanceCalendarTime(time.GameMs, dice, facts);
                break;
            case Passing.Command:
                FinishCommand(time.Command!, dice.Random, facts);
                break;
            default:
                return RunBegun([time], dice.Random, facts);
        }

        return false;
    }

    /// <summary>Runs <paramref name="work"/> as part of an advance that has not finished, so that a fight it begins waits for the end.</summary>
    private void WithinAnAdvance(Action work)
    {
        _timelineDepth++;
        try
        {
            work();
        }
        finally
        {
            _timelineDepth--;
        }
    }

    private void ResumeWaitingFight(ITalesRandom random, List<PlayFact> facts)
    {
        if (!Halted && !ClockIsMoving && Fights.WaitsForClock)
        {
            Fights.ResumeCombat(random, facts);
        }
    }

    /// <summary>
    /// Passes calendar time with nobody playing (<c>tales sim world</c>), so nothing that waits for the player holds
    /// it, and what asks for the player is answered at once. Time left over from a pause for too much work passes
    /// first, and <see cref="StillPassing"/> says whether some is left again.
    /// </summary>
    /// <param name="inSteps">In clock steps, as live play does, or as one jump.</param>
    /// <param name="stop">Asked after each due moment; a reason ends the advance there.</param>
    public void PassUnplayed(long gameMs, bool inSteps, ITalesRandom random, List<PlayFact> facts, Func<string?>? stop = null)
    {
        if (TimeStopped)
        {
            return;
        }

        BeginWork();
        _unplayed = stop ?? (() => null);
        _answersLater++;
        try
        {
            if (StillPassing)
            {
                InScope(random, facts, () => PassOwedTime(random, facts));
            }

            if (gameMs > 0 && !Halted)
            {
                InScope(random, facts, PassAsked);
            }
        }
        finally
        {
            _unplayed = null;
            _answersLater--;
        }

        void PassAsked()
        {
            if (inSteps)
            {
                PassSteps(gameMs, new OwedSteps(Interruptible: true), random, facts, paced: true);
                return;
            }

            OwedJump jump = new(_state.Clock.PresentMs, _state.Time.GameMs, gameMs, "wait", EmitFact: false);
            Jump(gameMs, jump, new DiceRoller(random, _state.Seed, "tales.clock.advance"), facts, _unplayed, paced: true);
        }
    }

    /// <summary>
    /// Passes calendar time in clock steps, until something holds the clock or, where that may stop it, asks
    /// for the player. A <c>wait</c> then tells how far it came.
    /// </summary>
    private ClockAdvanceResult PassSteps(decimal gameMs, OwedSteps steps, ITalesRandom random, List<PlayFact> facts, bool paced, Func<bool>? holds = null)
    {
        Func<string?> stop = _unplayed ?? (() => ClockBlocked() || holds?.Invoke() == true ? "held" : null);
        ClockAdvanceResult result = Owing(AdvanceSteps(gameMs, random, facts, stop, steps.Interruptible && _unplayed is null, paced), Passing.Steps, steps: steps);
        if (steps.WaitGameMs is decimal asked
            && result.StopReason is not (FailedWake or WorkPause)
            && result.RemainingGameMs > 0
            && _state.Time.Interruptions.Count > 0
            && !_state.Ended)
        {
            facts.Add(Stopped(null, asked - result.RemainingGameMs, result.RemainingGameMs));
        }

        return result;
    }

    /// <summary>Passes calendar time in clock steps between the turns of turn-based pacing, which itself holds the clock.</summary>
    private void PassTurns(decimal gameMs, ITalesRandom random, List<PlayFact> facts)
    {
        bool prior = InPacingAdvance;
        InPacingAdvance = true;
        try
        {
            Owing(AdvanceSteps(gameMs, random, facts, () => IsAwaitingInput() ? "input" : null), Passing.Turns);
        }
        finally
        {
            InPacingAdvance = prior;
        }
    }

    private ClockAdvanceResult AdvanceSteps(decimal gameMs, ITalesRandom random, List<PlayFact> facts, Func<string?> stopReason, bool interruptible = false, bool paced = false)
    {
        decimal target = ExactCalendarTime + gameMs;
        ClockDeadline deadline = new(ClockTimeBasis.Simulation, (long)decimal.Floor(target / TimelineScale));
        return AdvanceTimeline(deadline, target, new DiceRoller(random, _state.Seed, "tales.clock.advance"), random, facts, stopReason, relative: true, interruptible: interruptible, paced: paced);
    }

    /// <summary>Advances by calendar milliseconds; as in <see cref="AdvanceClockBy"/>, a jump on the way comes on top.</summary>
    internal ClockAdvanceResult AdvanceCalendarTime(decimal deltaGameMs, DiceRoller dice, List<PlayFact> facts) =>
        Owing(AdvanceCalendar(deltaGameMs, dice, facts, discretePassage: false), Passing.Calendar);

    private ClockAdvanceResult AdvanceCalendar(decimal deltaGameMs, DiceRoller dice, List<PlayFact> facts, bool discretePassage, Func<string?>? stopReason = null, bool interruptible = false, bool paced = false)
    {
        decimal target = ExactCalendarTime + deltaGameMs;
        return AdvanceTimeline(new ClockDeadline(ClockTimeBasis.Calendar, (long)decimal.Floor(target)), target, dice, null, facts, stopReason, discretePassage, relative: true, interruptible: interruptible, paced: paced);
    }

    private int _timelineDepth;

    /// <summary>Whether the clock is being moved now, by something that has not finished with it.</summary>
    internal bool ClockIsMoving => _timelineDepth > 0;

    /// <summary>
    /// Plays <paramref name="gameMs"/> of a turn-based fight: calendar time, with the clock's steps
    /// where the area runs them. <paramref name="left"/> hears how much is still to play each time it moves.
    /// With <paramref name="leaveDue"/>, what is due at the very moment it reaches waits for the next time the clock moves.
    /// </summary>
    internal void PlayFightTime(decimal gameMs, ITalesRandom random, List<PlayFact> facts, Action<decimal> left, bool leaveDue = false)
    {
        DiceRoller dice = new(random, _state.Seed, "tales.clock.advance");

        // What a turn moved is told of before its time passes.
        ItemMoves.Settle(dice, facts);
        List<OwedTime> owed = _owedInFight ?? [];
        _owedInFight = null;
        foreach (OwedTime time in owed)
        {
            WithinAnAdvance(() => Pass(time, dice, facts));
        }

        decimal target = ExactCalendarTime + gameMs;
        ClockDeadline deadline = new(ClockTimeBasis.Calendar, checked((long)decimal.Floor(target)));
        ClockAdvanceResult result = AdvanceTimeline(deadline, target, dice, EvaluateClock().RunsClock ? random : null, facts, null, relative: true, left: left, leaveDue: leaveDue);
        if (result.StopReason == FailedWake)
        {
            _state.Time.Owed.Add(new OwedTime(0, Passing.Fight));
        }
    }

    /// <summary>How much due work may run at one moment before the game stops with a report instead of never moving on.</summary>
    private const int ClockWorkRunsPerInstant = 100_000;

    internal decimal TimelineScale => (decimal)Calendar.TimeScale;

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
        Action<decimal>? left = null,
        bool interruptible = false,
        bool paced = false,
        bool leaveDue = false)
    {
        bool mayInterrupt = _mayInterrupt;
        bool mayPause = _mayPause;
        _mayInterrupt = interruptible && (mayInterrupt || !ClockIsMoving);
        _mayPause = paced && WorkPerTurn is not null && (mayPause || !ClockIsMoving);
        _timelineDepth++;
        ClockAdvanceResult result;
        try
        {
            result = MoveTimeline(requested, targetExactGame, dice, stepRandom, facts, stopReason, discretePassage, relative, left, leaveDue);
        }
        finally
        {
            _timelineDepth--;
            _mayInterrupt = mayInterrupt;
            _mayPause = mayPause;
        }

        ResumeWaitingFight(dice.Random, facts);

        // A wake that fails in that fight also stops what was to follow this advance.
        return TimeStopped && result.StopReason is null ? result with { StopReason = FailedWake } : result;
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
        Action<decimal>? reportLeft,
        bool leaveDue)
    {
        CalendarConfig calendar = Calendar;
        targetExactGame = Math.Max(ExactCalendarTime, targetExactGame);
        ClockDeadline LeftAt(ClockTimeBasis basis) => new(basis, basis == ClockTimeBasis.Simulation ? _state.Clock.PresentMs : _state.Time.GameMs);
        ClockDeadline left = LeftAt(requested.Basis);
        decimal leftExact = ExactCalendarTime;
        CampaignContext context = new(this, dice, facts);
        string? Ended() => _state.Ended ? "ended" : TimeStopped ? FailedWake : _pausedForWork ? WorkPause : null;
        string? Stopped() => Ended() ?? (_mayInterrupt && _state.Time.Interruptions.Count > 0 ? Interrupted : stopReason?.Invoke());
        string? stopped = _finishMoment ? Ended() : Stopped();
        _finishMoment = false;

        // A hold raised while time moves takes effect once everything due at that moment has run.
        while (stopped is null)
        {
            if (leaveDue && ExactCalendarTime >= targetExactGame)
            {
                break;
            }

            RunDueClockWork(context);
            while (_unplayed is not null && _timelineDepth == 1 && !Halted && !_state.Ended && _state.Time.Interruptions.Count > 0)
            {
                AnswerInterruptions(dice.Random, facts);
                RunDueClockWork(context);
            }

            if (relative)
            {
                // Whatever moved the clock since this loop last did is a jump made by the work it ran.
                targetExactGame += ExactCalendarTime - leftExact;
                requested = requested with { AtMs = requested.AtMs + LeftAt(requested.Basis).AtMs - left.AtMs };
            }

            // A pause can fall partway through a moment, which goes on before anything else can stop it.
            stopped = Stopped();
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
                InScope(stepRandom!, facts, () =>
                {
                    RunDueClockWork(context, ClockPhase.Movement);
                    if (!_state.Ended && stopReason?.Invoke() is null)
                    {
                        RunClockStep(index, stepRandom!, facts);
                    }
                });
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

        decimal remainingGame = Math.Max(0, targetExactGame - ExactCalendarTime);
        decimal remaining = remainingGame / (requested.Basis == ClockTimeBasis.Simulation ? TimelineScale : 1);
        return new ClockAdvanceResult(requested, _state.Clock.PresentMs, _state.Time.GameMs, checked((long)decimal.Ceiling(remaining)), stopped)
        {
            RemainingGameMs = remainingGame,
        };
    }

    /// <summary>
    /// Runs any simulation groups (and chained scheduled clock work) already due at the current moment
    /// without advancing the clock, emitting time-advance text, or raising <c>clock.jumped</c> (#12152).
    /// </summary>
    internal void SettleCurrentMoment(ITalesRandom random, List<PlayFact> facts)
    {
        if (_state.Ended || Halted || _state.PendingCombat is not null || ClockIsMoving)
        {
            return;
        }

        if (_state.Domains.Find(SimulationsSection.Instance) is null)
        {
            return;
        }

        CampaignContext probe = new(this, null, facts);
        if (!Groups.InPass(probe) && !(Groups.NextDueMs(probe) is long dueAt && dueAt <= _state.Time.GameMs))
        {
            return;
        }

        // Each external settle_moment gets a fresh pass budget for this moment; an infinite loop
        // inside a single settle_moment still stops at Groups.PassLimit (#12212).
        Groups.BeginExternalSettle(probe);

        DiceRoller dice = new(random, _state.Seed, "tales.clock.advance");
        WithinAnAdvance(() => RunDueClockWork(new CampaignContext(this, dice, facts)));
        if (_pausedForWork)
        {
            Owe(new OwedTime(0, Passing.Calendar));
        }
    }

    private void RunDueClockWork(CampaignContext context, ClockPhase? throughPhase = null)
    {
        bool pausable = _mayPause && throughPhase is null;
        int runs = 0;
        if (pausable)
        {
            (runs, _runsBeforePause) = (_runsBeforePause, 0);
        }

        while (!_state.Ended && !Halted)
        {
            ClockWork? dueWork = null;
            ClockDeadline due = default;
            foreach (ClockWork work in _rules.Domains.ClockWorkItems)
            {
                if (throughPhase is ClockPhase phase && work.Phase > phase)
                {
                    break;
                }

                if (work.Unfinished?.Invoke(context) == true && work.Next(context) is ClockDeadline begun)
                {
                    dueWork = work;
                    due = begun;
                    break;
                }

                if (dueWork is null && work.Next(context) is ClockDeadline candidate
                    && candidate.AtMs <= (candidate.Basis == ClockTimeBasis.Simulation ? _state.Clock.PresentMs : _state.Time.GameMs))
                {
                    // The first due runs, unless a later one has begun work it must finish first.
                    dueWork = work;
                    due = candidate;
                }
            }

            if (dueWork is null)
            {
                return;
            }

            if (pausable && _workLeft-- <= 0)
            {
                _pausedForWork = true;
                _runsBeforePause = runs;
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
            if (throughPhase is null)
            {
                InScope(context.Dice!.Random, context.FactSink, Run);
            }
            else
            {
                // What it begins waits for the clock step it is part of.
                Separately(Run);
            }

            void Run()
            {
                dueWork.Run(scheduled);
                ItemMoves.Settle(scheduled.Dice!, context.FactSink);
            }
        }
    }
}
