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

    /// <summary>Whether this advance may pause for too much work: nothing but what is saved follows it, or the one it was made in.</summary>
    private bool _mayPause;

    /// <summary>Whether this advance may stop for the player, and so may one made inside it.</summary>
    private bool _mayInterrupt;

    /// <summary>Set for an advance that goes on partway through a moment, so that it finishes that moment before anything can stop it.</summary>
    private bool _finishMoment;

    /// <summary>With nobody playing, what else ends the advance; null in play.</summary>
    private Func<string?>? _unplayed;

    /// <summary>How many journeys, and wakings of a defeated party, are under way in this call.</summary>
    private int _travelling;

    /// <summary>Whether the party is on a journey, or has yet to wake after a defeat, and so is on no map.</summary>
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
        _state.Time.Interruptions.Add(new Interruption(reason, evt, ++_state.Time.InterruptionsAsked));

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
        while (waiting.Count > 0 && !_state.Ended && !Halted)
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
                _state.PendingEvents.Add(new PendingEvent(evt));
            }
            else
            {
                InScope(random, facts, () => Chain.Run(evt, new DiceRoller(random, _state.Seed, FormattableString.Invariant($"tales.interrupt.{next.Number}")), facts));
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
            InScope(random, facts, () =>
            {
                call();
                ItemMoves.Settle(new DiceRoller(random, _state.Seed, "tales.clock.advance"), facts);
            });
            Domains.Tactics.TacticsRounds.Meet(new CampaignContext(this, null, facts));
        }
        finally
        {
            _answersLater--;
        }

        AnswerInterruptions(random, facts);
    }

    /// <summary>Runs a fight's command, which is a call from outside unless another one is under way.</summary>
    internal void AnsweringFight(ITalesRandom random, List<PlayFact> facts, Action call)
    {
        if (_answersLater > 0)
        {
            call();
            return;
        }

        BeginWork();
        Answering(random, facts, call);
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

    /// <summary>What begins once the body under way is done, in order; null when nothing does.</summary>
    private List<OwedTime>? _begun;

    private int _scopes;
    private bool _separate;

    /// <summary>Whether something begins once the body under way is done.</summary>
    internal bool HasBegun => _begun is not null;

    /// <summary>Whether a journey does, so the party is about to leave where it stands.</summary>
    internal bool SettingOut => _begun is not null && _begun.Any(time => time.Next is Journey);

    /// <summary>Runs <paramref name="body"/> and gives what it began, which has not started yet.</summary>
    private List<OwedTime> Collect(Action body)
    {
        (List<OwedTime>? outer, bool separate) = (_begun, _separate);
        (_begun, _separate) = (null, false);
        _scopes++;
        try
        {
            body();
            return _begun ?? [];
        }
        finally
        {
            _scopes--;
            (_begun, _separate) = (outer, separate);
        }
    }

    private void Begin(OwedTime time)
    {
        (_begun ??= []).Add(time with { Separate = _separate });
        _separate = false;
    }

    /// <summary>
    /// Says that what comes now has nothing to do with what has begun, though it may have to wait for it: a
    /// journey that is interrupted keeps only the events that its own beginner put after it.
    /// </summary>
    internal void Separate() => _separate = true;

    /// <summary>Runs <paramref name="body"/> as <see cref="Separate"/> says.</summary>
    internal void Separately(Action body)
    {
        Separate();
        body();
        _separate = false;
    }

    /// <summary>
    /// Gives a journey or lesson that was just interrupted what comes after it: it happens when the activity has
    /// ended, and not at all when that is given up. Returns whether that was all of <paramref name="later"/>, so
    /// that what follows it may belong to the activity too.
    /// </summary>
    private bool KeepWithSuspended(List<OwedTime> later, OwedWithin within)
    {
        int end = later.FindIndex(time => time.Separate || time.Within != within || time.Way is not (Passing.Activity or Passing.Event or Passing.Reopen));
        List<OwedTime> own = later.GetRange(0, end < 0 ? later.Count : end);
        later.RemoveRange(0, own.Count);

        // A conversation doesn't wait for the journey: it opens again if the party still stands there, or closes.
        later.InsertRange(0, own.Where(time => time.Way == Passing.Reopen));
        _state.Time.Suspended!.Later.AddRange(own.Where(time => time.Way != Passing.Reopen).Select(time => time with { Within = OwedWithin.Nothing }));
        return end < 0;
    }

    /// <summary>Runs <paramref name="body"/> and then what it began.</summary>
    private void InScope(ITalesRandom random, List<PlayFact> facts, Action body) => RunBegun(Collect(body), random, facts);

    /// <summary>
    /// Runs <paramref name="body"/> and what it began without a pause, for a caller that goes on with
    /// something no save holds. A failed wake still leaves the rest owed.
    /// </summary>
    internal void RunWhole(ITalesRandom random, List<PlayFact> facts, Action body) => RunBegun(Collect(body), random, facts, paced: false);

    /// <summary>
    /// Runs what a body began, each with everything it begins itself before the next. Where time stops, the
    /// rest is owed in the same order. Returns whether one was interrupted and waits for <c>continue</c>, with
    /// everything that came after it here.
    /// </summary>
    private bool RunBegun(List<OwedTime> begun, ITalesRandom random, List<PlayFact> facts, bool paced = true)
    {
        bool interrupted = false;
        while (begun.Count > 0 && !_state.Ended)
        {
            if (Halted)
            {
                foreach (OwedTime time in begun)
                {
                    Owe(time);
                }

                break;
            }

            OwedTime next = begun[0];
            begun.RemoveAt(0);
            bool suspended = false;
            DiceRoller dice = new(random, _state.Seed, "tales.clock.advance");
            List<OwedTime> first = Collect(() =>
            {
                suspended = Start(next, dice, facts, paced);
                ItemMoves.Settle(dice, facts);
            });
            if (suspended)
            {
                interrupted = KeepWithSuspended(begun, OwedWithin.Nothing);
            }

            begun.InsertRange(0, first);
            Domains.Tactics.PartyFormation.Settle(_rules, _state);
            Lighting.RecordExploredCells();
            AutomapDomain.SweepExplored(this);
        }

        return interrupted;
    }

    /// <summary>Runs one of them, and returns whether it is an activity that was interrupted and waits for <c>continue</c>.</summary>
    private bool Start(OwedTime time, DiceRoller dice, List<PlayFact> facts, bool paced)
    {
        bool suspended = false;
        switch (time.Way)
        {
            case Passing.Activity:
                Activity activity = time.Next switch
                {
                    Journey journey => journey with { From = _state.Area },
                    RestPeriod rest => Resting.Begin(rest),
                    _ => time.Next!,
                };
                End(Undergo(activity, time.GameMs, dice, facts, paced), activity);
                break;
            case Passing.Jump:
                Func<string?>? stop = time.Jump!.Activity is null && !ClockIsMoving ? _unplayed : null;
                End(Jump(time.GameMs, time.Jump, dice, facts, stop, paced), time.Jump.Activity);
                break;
            case Passing.Event:
                Chain.Run(time.Event!, dice.Keyed(_state.Seed, FormattableString.Invariant($"tales.event.{time.Event!.QualifiedId}.{_state.Time.GameMs}")), facts);
                break;
            case Passing.Reopen:
                Asking.Reopen(time.Event!, time.Area!);
                break;
        }

        return suspended;

        void End(JumpEnd end, Activity? ended)
        {
            if (!end.Owed && ended is not null)
            {
                SuspendedActivity? before = _state.Time.Suspended;
                Conclude(ended, end.LeftGameMs, ActivityDice(ended, dice), facts);
                suspended = _state.Time.Suspended is not null && !ReferenceEquals(before, _state.Time.Suspended);
            }
        }
    }

    /// <summary>
    /// Begins an activity: its time passes, and then it has its result. That happens once the event, trigger,
    /// script, command or scheduled work that began it is done, so nothing is left in the middle while its time
    /// passes and it can stop anywhere. One that takes no time ends at once.
    /// </summary>
    internal void Undertake(Activity activity, decimal gameMs, DiceRoller dice, List<PlayFact> facts)
    {
        if (gameMs <= 0 && !HasBegun && activity is not RestPeriod)
        {
            Conclude(activity, 0, ActivityDice(activity, dice), facts);
        }
        else if (_scopes == 0)
        {
            RunWhole(dice.Random, facts, () => Undertake(activity, gameMs, dice, facts));
        }
        else
        {
            Begin(new OwedTime(Math.Max(0, gameMs), Passing.Activity, Next: activity));
        }
    }

    /// <summary>Puts an event off until after the activity that has begun; false when none has, so it runs now.</summary>
    internal bool AfterActivity(Definition evt)
    {
        if (HasBegun)
        {
            Begin(new OwedTime(0, Passing.Event, Event: evt));
        }

        return HasBegun;
    }

    /// <summary>
    /// Opens a conversation or prompt again after the activity that was begun from it, if the party is still in
    /// the area and free then; false when none has begun or something else has opened.
    /// </summary>
    internal bool ReopenAfterActivity(Definition talk)
    {
        if (!HasBegun || NeedsPlayer() || _state.Ended)
        {
            return false;
        }

        Begin(new OwedTime(0, Passing.Reopen, Event: talk, Area: _state.Area));
        InteractionDomain.StateOf(_state.Domains).Reopens = talk.Json.GetProperty("kind").GetString() == "ask";
        return true;
    }

    /// <summary>Passes an activity's time only.</summary>
    private JumpEnd Undergo(Activity activity, decimal gameMs, DiceRoller dice, List<PlayFact> facts, bool paced)
    {
        if (gameMs <= 0)
        {
            return default;
        }

        if (activity is Journey)
        {
            Claims.PlayerSetsOut(facts);
        }

        OwedJump jump = new(
            _state.Clock.PresentMs,
            _state.Time.GameMs,
            checked((long)decimal.Ceiling(gameMs)),
            activity.Kind,
            EmitFact: false,
            // Only one can wait for `continue`, so while one does, another goes through to its end.
            Interruptible: activity.Interruptible && CanStopForPlayer() && (activity is RestPeriod || _state.Time.Suspended is null),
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
                Resting.AfterPeriod(rest, leftGameMs, dice, facts);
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
        facts.Add(new TextFact($"{suspended.Activity.Name} goes on, with {DurationText(suspended.LeftGameMs)} left."));
        Undertake(suspended.Activity, suspended.LeftGameMs, dice, facts);
        foreach (OwedTime later in suspended.Later)
        {
            Begin(later);
        }
    }

    internal void AbandonActivity(List<PlayFact> facts)
    {
        facts.Add(new TextFact($"{_state.Time.Suspended!.Activity.Name} is given up."));
        _state.Time.Suspended = null;
    }

    internal static string Lower(string sentence) => sentence.StartsWith("The ", StringComparison.Ordinal) ? "the " + sentence[4..] : sentence;

    /// <summary>
    /// What a command does after its handler: queued events, its exploration turn and the exploration pass. An
    /// activity that has begun comes before the pass, which then waits for <see cref="FinishCommand"/>.
    /// </summary>
    private void RunRest(CommandRest rest, DiceRoller dice, List<PlayFact> facts)
    {
        string verb = SplitWords(rest.Text) is [string first, ..] ? first.ToLowerInvariant() : "";
        if (!_state.Ended && !NeedsPlayer() && Chain.HasContinuations)
        {
            Chain.RunQueued(dice, facts);
            PartyStatus.EnsureEmptyPartyWipeFallback(_state.Area, dice, facts);
        }

        rest.Refused |= facts.Any(fact => fact is RefusedFact);
        if (!rest.Turned && !rest.Passed && rest.Explored && rest.CostsTime && !rest.Refused && !_state.Ended)
        {
            // Account for the spent exploration action even when movement triggered combat (R12005-9).
            rest.Turned = true;
            Separately(() => AdvanceExplorationTurn(verb, null, 1, dice, facts, allowDuringPendingCombat: true));
        }

        if (!rest.Passed && !HasBegun)
        {
            // The command has finished (and either settled turn upkeep or refused);
            // any fight started inside exploration.pass must never flush a second/unowed upkeep (R12005-14).
            _pendingExplorationTurnUpkeep = false;
            rest.Passed = true;
            rest.Refused |= facts.Any(fact => fact is RefusedFact);
            if (!_state.Ended && (rest.Explored || !IsAwaitingInput()))
            {
                RaiseExplorationPass(rest.Text.Trim(), verb, rest.Turned, rest.Refused, dice, facts);
            }
        }

        rest.Refused |= facts.Any(fact => fact is RefusedFact);
        if (_state.PendingCombat is not null)
        {
            // Persist any live combatant mutations applied by turn.after / exploration.pass before returning (R12005-11).
            Fights.SyncPendingCombatIfActive();
        }

        Lighting.RecordExploredCells();
    }

    /// <summary>The rest of a command that began an activity, now that it has ended. It waits if time stopped.</summary>
    private void FinishCommand(CommandRest rest, ITalesRandom random, List<PlayFact> facts)
    {
        while (!Halted && !_state.Ended && (!rest.Passed || (Chain.HasContinuations && !NeedsPlayer())))
        {
            // What the activity refused is not the command's, whether or not time stopped in between.
            List<PlayFact> said = [];
            DiceRoller dice = new(random, _state.Seed, FormattableString.Invariant($"tales.play.{_state.Commands}.after.{_state.Time.GameMs}"));
            List<OwedTime> begun = Collect(() => RunRest(rest, dice, said));
            facts.AddRange(said);
            RunBegun(begun, random, facts);
        }

        PassActionTime(rest, random, facts);
    }

    /// <summary>The time a stepped or Superhot area gives a command that wasn't refused. What asks for the player on the way waits for the end of it.</summary>
    private void PassActionTime(CommandRest rest, ITalesRandom random, List<PlayFact> facts)
    {
        if (_state.Ended || (rest.Refused && !Halted))
        {
            return;
        }

        RunUntilPartyFree(random, facts);
        if (Halted)
        {
            Owe(new OwedTime(0, Passing.Command, Command: rest));
            return;
        }

        AdvanceSuperhotDiscreteAction(rest.CostsTime, random, facts);
    }
}
