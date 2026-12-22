using System.Globalization;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Core.Campaigns;

/// <summary>
/// What takes time and can stop partway: activities that have their result at the end, requests for the
/// player, and the pause that spreads a lot of scheduled work over several updates.
/// </summary>
public sealed partial class CampaignRunner
{
    /// <summary><see cref="ClockAdvanceResult.StopReason"/> when a request for the player (<see cref="Interrupt"/>) stopped the advance.</summary>
    public const string Interrupted = "interrupted";

    /// <summary><see cref="ClockAdvanceResult.StopReason"/> when the advance paused for too much work (<see cref="WorkPerTurn"/>).</summary>
    internal const string WorkPause = "paused";

    /// <summary>How many requests for the player are answered at one moment before the game stops with a report.</summary>
    private const int InterruptionsPerInstant = 1_000;

    /// <summary>How a jump ended.</summary>
    /// <param name="Owed">Whether the rest of it is owed, so that it ends later.</param>
    /// <param name="LeftGameMs">What it was cut short by, in exact calendar milliseconds.</param>
    internal readonly record struct JumpEnd(bool Owed, decimal LeftGameMs);

    /// <summary>
    /// How much scheduled work one call may run before the time still to pass is left for
    /// <see cref="ContinuePassing"/>; null for no limit. A host with frames to draw sets it. It counts
    /// work, never real time, and the result is the same with it as without.
    /// </summary>
    public int? WorkPerTurn { get; set; }

    /// <summary>Whether time is still passing after a pause for too much work. Nothing is asked of the player; the host calls <see cref="ContinuePassing"/>.</summary>
    public bool StillPassing => _state.Time.Owed.Count > 0 && !TimeStopped && !_state.Ended;

    private int _workLeft;
    private bool _pausedForWork;

    /// <summary>How much work had run at the moment a pause fell in, so that work without end is still found (<see cref="ClockWorkRunsPerInstant"/>).</summary>
    private int _runsBeforePause;

    /// <summary>Whether this advance may pause for too much work: nothing but the saved rest of it follows.</summary>
    private bool _mayPause;

    /// <summary>Whether this advance may stop for the player, and so may one made inside it.</summary>
    private bool _mayInterrupt;

    /// <summary>Set for an advance that goes on partway through a moment, so that it finishes that moment before anything can stop it.</summary>
    private bool _finishMoment;

    /// <summary>With nobody playing, what else ends the advance; null in play.</summary>
    private Func<string?>? _unplayed;

    /// <summary>How many journeys are under way in this call.</summary>
    private int _travelling;

    /// <summary>Whether the party is on a journey, and so on no map.</summary>
    public bool PartyAway => _travelling > 0 || _state.Time.Owed.Any(IsJourney);

    /// <summary>Whether time can't go on in this call: a wake failed, or the rest is left for <see cref="ContinuePassing"/>.</summary>
    private bool Halted => TimeStopped || _pausedForWork;

    private static bool IsJourney(OwedTime time) => time.Jump?.Activity is Journey;

    private void BeginWork()
    {
        _workLeft = WorkPerTurn ?? 0;
        _pausedForWork = false;
    }

    /// <summary>
    /// Goes on with time that paused for too much work, up to the next pause. It is part of the command
    /// that passes the time, not another turn.
    /// </summary>
    public List<PlayFact> ContinuePassing(ITalesRandom random)
    {
        List<PlayFact> facts = [];
        if (StillPassing)
        {
            BeginWork();
            Answering(random, facts, () => PassOwedTime(random, facts));
        }

        return facts;
    }

    /// <summary>Goes on without pausing until no time is left to pass: whatever comes next acts on the finished world.</summary>
    private void FinishPassing(ITalesRandom random, List<PlayFact> facts)
    {
        int? limit = WorkPerTurn;
        WorkPerTurn = null;
        try
        {
            facts.AddRange(ContinuePassing(random));
        }
        finally
        {
            WorkPerTurn = limit;
        }
    }

    /// <summary>
    /// Asks for the player. Time that can be interrupted (<c>wait</c>, rest, and travel and training that
    /// allow it) stops once everything due at this moment has run; otherwise the request waits until the time
    /// has passed. <paramref name="evt"/> runs after whatever was stopped has wrapped up.
    /// </summary>
    public void Interrupt(string reason, Definition? evt = null) =>
        _state.Time.Interruptions.Add(new Interruption(reason, evt, _state.Time.GameMs));

    /// <summary>The reason something asks for the player now, or null: what a rest is broken off for.</summary>
    internal string? WantsPlayer => _state.Time.Interruptions.Count > 0 ? _state.Time.Interruptions[0].Reason : null;

    /// <summary>Runs what asked for the player, now that no time is passing.</summary>
    private void AnswerInterruptions(ITalesRandom random, List<PlayFact> facts)
    {
        List<Interruption> waiting = _state.Time.Interruptions;
        if (waiting.Count == 0 || Halted || StillPassing || _state.Ended)
        {
            return;
        }

        int answered = 0;
        while (waiting.Count > 0 && !_state.Ended && !TimeStopped)
        {
            Interruption next = waiting[0];
            waiting.RemoveAt(0);
            InterruptionsAnswered++;
            if (++answered > InterruptionsPerInstant)
            {
                throw new RuleFailure(new ModuleDiagnostic(
                    "clock.interrupted",
                    $"{InterruptionsPerInstant} requests for the player were answered at one moment, the last for \"{next.Reason}\". Something keeps asking for the player again from the event that answers it.",
                    _state.Campaign.Module,
                    _state.Campaign.File));
            }

            if (!next.Told)
            {
                facts.Add(new InterruptedFact(null, "", next.Reason, 0, 0, "", "", false));
            }

            if (next.Event is not Definition evt)
            {
                continue;
            }

            if (IsWorldHeld())
            {
                _state.PendingEvents.Add(evt);
            }
            else
            {
                Chain.Run(evt, new DiceRoller(random, _state.Seed, FormattableString.Invariant($"tales.interrupt.{next.AtMs}.{answered}")), facts);
            }
        }

        Domains.Tactics.PartyFormation.Settle(_rules, _state);
        Lighting.RecordExploredCells();
    }

    /// <summary>
    /// How many requests for the player this runner has answered. A host that records the time it ran ends an
    /// entry where this grew, since a replayed <c>wait</c> stops there too.
    /// </summary>
    public int InterruptionsAnswered { get; private set; }

    /// <summary>How many calls are under way that end by answering what asked for the player.</summary>
    private int _answersLater;

    /// <summary>Runs one call from outside, then answers what asked for the player on the way.</summary>
    private void Answering(ITalesRandom random, List<PlayFact> facts, Action call)
    {
        _answersLater++;
        try
        {
            call();
        }
        finally
        {
            _answersLater--;
        }

        AnswerInterruptions(random, facts);
    }

    /// <summary>A fight that ended by its own command answers what asked for the player in it; inside another call, that call does.</summary>
    internal void AnswerAfterFight(ITalesRandom random, List<PlayFact> facts)
    {
        if (_answersLater == 0)
        {
            AnswerInterruptions(random, facts);
        }
    }

    /// <summary>What has asked for the player, as one sentence, when that is why time stopped; otherwise that something is already waiting.</summary>
    private string TellInterruptions()
    {
        List<string> reasons = [];
        foreach (Interruption interruption in _state.Time.Interruptions.Where(each => !each.Told))
        {
            interruption.Told = true;
            reasons.Add(interruption.Reason);
        }

        return reasons.Count > 0 ? string.Join(" ", reasons) : "Something is waiting for the party.";
    }

    /// <summary>A duration of the calendar, in words.</summary>
    internal string DurationText(decimal gameMs)
    {
        CalendarConfig calendar = Calendar;
        long left = checked((long)decimal.Ceiling(gameMs));
        List<string> parts = [];
        foreach ((long unit, string name) in new[] { (calendar.DaysToGameMs(1), "day"), (calendar.MsPerHour, "hour"), (calendar.MsPerMinute, "minute") })
        {
            long count = left / unit;
            left %= unit;
            if (count > 0)
            {
                parts.Add($"{count.ToString(CultureInfo.InvariantCulture)} {name}{(count == 1 ? "" : "s")}");
            }
        }

        return parts.Count == 0 ? "less than a minute" : string.Join(" ", parts);
    }

    private (Activity Activity, decimal GameMs)? _begun;
    private bool _takesActivity;

    /// <summary>
    /// Starts an activity for a command that does nothing else. It runs after the command's handler, and what
    /// is left of the command after it, so a pause or a failed wake on the way changes no order.
    /// </summary>
    internal void UndertakeCommand(Activity activity, decimal gameMs, DiceRoller dice, List<PlayFact> facts)
    {
        if (_takesActivity && _nestedCommandDepth == 0 && !ClockIsMoving)
        {
            _begun = (activity, gameMs);
            return;
        }

        Undertake(activity, gameMs, dice, facts);
    }

    /// <summary>
    /// Passes an activity's time and then has its result. When a failed wake or a pause for too much work
    /// stops the time, the activity is saved with what is left, and has its result once that has passed.
    /// </summary>
    internal void Undertake(Activity activity, decimal gameMs, DiceRoller dice, List<PlayFact> facts, bool paced = false)
    {
        JumpEnd end = Undergo(activity, gameMs, dice, facts, paced);
        if (!end.Owed)
        {
            Conclude(activity, end.LeftGameMs, ActivityDice(activity, dice), facts);
        }
    }

    /// <summary>Passes an activity's time only; the caller, or the owed time once it has passed, sees to its result.</summary>
    internal JumpEnd Undergo(Activity activity, decimal gameMs, DiceRoller dice, List<PlayFact> facts, bool paced = false)
    {
        if (gameMs <= 0)
        {
            return default;
        }

        OwedJump jump = new(
            _state.Clock.PresentMs,
            _state.Time.GameMs,
            checked((long)decimal.Ceiling(gameMs)),
            activity.Kind,
            EmitFact: false,
            Interruptible: activity.Interruptible && CanStopForPlayer(),
            activity);
        return Jump(gameMs, jump, dice, facts, paced: paced);
    }

    /// <summary>An activity's result rolls on its own dice, whichever command or update it comes in.</summary>
    private DiceRoller ActivityDice(Activity activity, DiceRoller dice) =>
        dice.Keyed(_state.Seed, FormattableString.Invariant($"tales.activity.{activity.Kind}.{_state.Time.GameMs}"));

    /// <summary>
    /// Whether time beginning now may stop for the player: nothing is open already, and what it passes inside
    /// of, if anything, may stop too.
    /// </summary>
    private bool CanStopForPlayer() => !IsAwaitingInput() && (!ClockIsMoving || _mayInterrupt);

    private void Conclude(Activity activity, decimal leftGameMs, DiceRoller dice, List<PlayFact> facts)
    {
        if (_state.Ended)
        {
            return;
        }

        switch (activity)
        {
            case Journey journey:
                Journeys.Conclude(journey, leftGameMs, dice, facts);
                break;
            case Lesson lesson:
                Trainer.Conclude(lesson, leftGameMs, dice, facts);
                break;
            case RestPeriod rest:
                Resting.Resume(rest, leftGameMs, dice, facts);
                break;
        }
    }

    /// <summary>Keeps an interrupted activity for <c>continue</c>, which goes on from <paramref name="area"/>.</summary>
    internal void Suspend(Activity activity, decimal leftGameMs, Definition area) =>
        _state.Time.Suspended = new SuspendedActivity(activity, leftGameMs, area);

    /// <summary>
    /// Why an activity that can be interrupted can't begin, or null: only one can wait to go on, so an
    /// interrupted one is continued or given up first, and nothing paid for is lost without a word.
    /// </summary>
    internal string? UnfinishedRefusal(Activity activity) =>
        activity.Interruptible && _state.Time.Suspended is SuspendedActivity suspended
            ? $"{Lower(suspended.Activity.Name)} was interrupted and isn't finished; `continue` it or `abandon` it first."
            : null;

    /// <summary>Why the interrupted activity can't go on here, or null.</summary>
    internal string? ContinueRefusal() => _state.Time.Suspended switch
    {
        null => "nothing was interrupted, so there is nothing to continue.",
        SuspendedActivity suspended when suspended.Area != _state.Area => $"{Lower(suspended.Activity.Name)} goes on from {suspended.Area.Name}.",
        _ => TimeRefusal,
    };

    internal void ContinueActivity(DiceRoller dice, List<PlayFact> facts)
    {
        SuspendedActivity suspended = _state.Time.Suspended!;
        _state.Time.Suspended = null;
        Activity activity = suspended.Activity is Journey journey ? journey with { From = _state.Area } : suspended.Activity;
        facts.Add(new TextFact($"{activity.Name} goes on, with {DurationText(suspended.LeftGameMs)} left."));
        UndertakeCommand(activity, suspended.LeftGameMs, dice, facts);
    }

    internal void AbandonActivity(List<PlayFact> facts)
    {
        facts.Add(new TextFact($"{_state.Time.Suspended!.Activity.Name} is given up."));
        _state.Time.Suspended = null;
    }

    internal static string Lower(string sentence) => sentence.StartsWith("The ", StringComparison.Ordinal) ? "the " + sentence[4..] : sentence;

    /// <summary>The activity a command began, and then the rest of that command.</summary>
    private void RunBegun(string command, (Activity Activity, decimal GameMs) begun, ITalesRandom random, List<PlayFact> facts)
    {
        Undertake(begun.Activity, begun.GameMs, new DiceRoller(random, _state.Seed, "tales.clock.advance"), facts, paced: true);
        FinishCommand(command, random, facts);
    }

    /// <summary>
    /// What a command that began an activity does after it, as every other does after its handler: queued
    /// events, the exploration pass, and the time a stepped or Superhot area gives it. It waits if time stopped.
    /// </summary>
    private void FinishCommand(string command, ITalesRandom random, List<PlayFact> facts)
    {
        if (Halted)
        {
            _state.Time.Owed.Add(new OwedTime(0, Passing.Command, Command: command));
            return;
        }

        if (_state.Ended)
        {
            return;
        }

        string verb = SplitWords(command)[0].ToLowerInvariant();
        DiceRoller dice = new(random, _state.Seed, $"tales.play.{_state.Commands}.after");
        if (!IsAwaitingInput() && _state.PendingEvents.Count > 0)
        {
            Chain.RunQueued(dice, facts);
            PartyStatus.EnsureEmptyPartyWipeFallback(_state.Area, dice, facts);
        }

        if (!_state.Ended && !IsAwaitingInput())
        {
            RaiseExplorationPass(command.Trim(), verb, consumedTurn: false, refused: false, dice, facts);
        }

        if (_state.PendingCombat is not null)
        {
            Fights.SyncPendingCombatIfActive();
        }

        Lighting.RecordExploredCells();
        Domains.Tactics.PartyFormation.Settle(_rules, _state);
        AnswerInterruptions(random, facts);
        RunUntilPartyFree(random, facts);
        AdvanceSuperhotDiscreteAction(true, random, facts);
    }
}
