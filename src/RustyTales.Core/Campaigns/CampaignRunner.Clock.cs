using System.Globalization;
using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Clock;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;
using RustyTales.Sdk.Simulations;

namespace RustyTales.Core.Campaigns;

/// <summary>
/// An area's clock: <c>turn</c> (time passes only with commands), <c>real_time</c> (time runs
/// on its own, the host advancing the clock) or <c>stepped</c> (the clock runs after each party
/// command until the party's actors are free again). In the last two the tactics domain acts on the clock.
/// </summary>
public sealed record AreaClock(
    string Mode,
    bool StartPaused = false,
    bool StartSuperhot = false,
    int SuperhotActionMs = AreaClock.DefaultSuperhotActionMs)
{
    public const string RealTime = "real_time";

    public const string Stepped = "stepped";

    public const string Superhot = "superhot";

    /// <summary>Default active-time quantum (ms) advanced per discrete gameplay command under Superhot mode.</summary>
    public const int DefaultSuperhotActionMs = 500;

    /// <summary>Whether this area defaults to Superhot active-time mode.</summary>
    public bool IsSuperhot => string.Equals(Mode, Superhot, StringComparison.Ordinal) || StartSuperhot;

    /// <summary>Whether game time runs on its own (or via Superhot active-time gating): the Game advances the clock every frame.</summary>
    public bool IsRealTime => string.Equals(Mode, RealTime, StringComparison.Ordinal) || string.Equals(Mode, Superhot, StringComparison.Ordinal);

    /// <summary>Whether the clock runs only after the party's commands, until its actors are free again.</summary>
    public bool IsStepped => string.Equals(Mode, Stepped, StringComparison.Ordinal);

    /// <summary>Whether this area's time is the campaign clock's (real time, superhot, or stepped), where the tactics domain acts.</summary>
    public bool RunsClock => IsRealTime || IsStepped;
}

/// <summary>
/// Centralized snapshot of the campaign clock's current gating and pacing state.
/// Hosts, projections, and UI panels read this single authority instead of checking
/// <c>Paused</c>, <c>SuperhotMode</c>, or domain-specific timers individually.
/// </summary>
public readonly record struct ClockStatus(
    string Mode,
    bool RunsClock,
    bool IsRealTime,
    bool IsStepped,
    bool Paused,
    bool Superhot,
    bool Active,
    bool Holding,
    int SuperhotActionMs)
{
    /// <summary>Whether live frame ticks should currently advance the real-time simulation clock.</summary>
    public bool Advancing => IsRealTime && !Holding;
}

/// <summary>
/// The outcome of advancing the clock, in the requested deadline's own time basis. For an advance by an
/// amount of time, a jump made on the way moves the deadline by as much.
/// </summary>
public readonly record struct ClockAdvanceResult(
    ClockDeadline Requested,
    long ReachedSimulationMs,
    long ReachedCalendarMs,
    long RemainingMs,
    string? StopReason)
{
    /// <summary>What is left in exact calendar milliseconds, whatever the deadline's basis.</summary>
    public decimal RemainingGameMs { get; init; }
}

public sealed partial class CampaignRunner
{
    private static readonly HashSet<string> NothingHeld = [];
    private readonly HashSet<string> _held = new(StringComparer.Ordinal);
    private Definition? _clockArea;
    private bool _inExplicitWait;

    /// <summary>
    /// Whether the player has paused the clock. Pausing holds time: nothing
    /// advances, and the step remainder waits. It is the session's, not the
    /// game's, so saves don't keep it.
    /// </summary>
    public bool Paused { get; set; }

    /// <summary>
    /// Whether Superhot (active-time) mode is enabled: in real-time/superhot areas,
    /// time advances only while the player moves, acts/animates, or holds <c>pass_time</c>/<c>wait</c>
    /// (or issues an explicit <c>wait</c> command), freezing automatically while thinking. The area says so
    /// until the player chooses otherwise there (<c>superhot off</c>), which saves keep.
    /// </summary>
    public bool SuperhotMode
    {
        get => _state.Time.Superhot ?? _areaSuperhot;
        set => _state.Time.Superhot = value == _areaSuperhot ? null : value;
    }

    private bool _areaSuperhot;

    /// <summary>
    /// Evaluates the centralized clock status for the current area, incorporating
    /// area mode, <see cref="Paused"/>, <see cref="SuperhotMode"/>, held inputs,
    /// registered domain <see cref="ClockActivityCheck"/> and <see cref="ClockHoldCheck"/> probes,
    /// campaign end / awaiting-input gates, and any host-level <paramref name="externalHold"/>
    /// (such as a presentation-only modal overlay or open inventory). A failed wake
    /// (<see cref="TimeStopped"/>) holds it too.
    /// </summary>
    public ClockStatus GetClockStatus(bool externalHold = false)
    {
        ClockStatus status = StatusBesidesFailure(externalHold);
        return status with { Holding = status.Holding || TimeStopped || StillPassing };
    }

    private ClockStatus StatusBesidesFailure(bool externalHold = false)
    {
        AreaClock clock = EvaluateClock(_state.Area);
        bool hasActivity = _inExplicitWait || HasHeldClockInput() || AnyDomainClockActivity();
        bool active = !SuperhotMode || hasActivity;
        bool domainHolding = AnyDomainClockHold();
        bool holding = !clock.RunsClock
            || _state.Ended
            || IsWorldHeld()
            || Paused
            || externalHold
            || domainHolding
            || (SuperhotMode && !hasActivity);
        return new ClockStatus(
            clock.Mode,
            clock.RunsClock,
            clock.IsRealTime,
            clock.IsStepped,
            Paused,
            SuperhotMode,
            active,
            holding,
            clock.SuperhotActionMs);
    }

    /// <summary>Returns <see langword="true"/> when the centralized clock is currently holding simulation time.</summary>
    public bool IsClockHolding(bool externalHold = false) => GetClockStatus(externalHold).Holding;

    /// <summary>
    /// When <see cref="SuperhotMode"/> is enabled, returns <see langword="true"/> only while the
    /// centralized clock sees active player input, domain activity, or an explicit wait/action pulse.
    /// </summary>
    public bool IsSuperhotActive() => GetClockStatus().Active;

    private bool HasHeldClockInput() =>
        _held.Contains("pass_time")
        || _held.Contains("wait")
        || _held.Any(h => !string.Equals(h, "sprint", StringComparison.Ordinal));

    private bool AnyDomainClockActivity()
    {
        if (_rules.Domains.ClockActivityChecks.Count == 0)
        {
            return false;
        }

        CampaignContext ctx = new(this, null, []);
        foreach (ClockActivityCheck check in _rules.Domains.ClockActivityChecks)
        {
            if (check.IsActive(ctx))
            {
                return true;
            }
        }

        return false;
    }

    private bool AnyDomainClockHold()
    {
        if (_rules.Domains.ClockHoldChecks.Count == 0)
        {
            return false;
        }

        CampaignContext ctx = new(this, null, []);
        foreach (ClockHoldCheck check in _rules.Domains.ClockHoldChecks)
        {
            if (check.IsHolding(ctx))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The continuous inputs held now (<c>hold forward</c>); clock steps see them. Saves don't keep them, except for time that was already passing.</summary>
    public IReadOnlySet<string> HeldInputs => _held;

    /// <summary>The clock step a command taken now applies at: how many steps have run.</summary>
    public long Step => _state.Clock.Step;

    /// <summary>The active ruleset calendar configuration (or the default 24h calendar when none is declared).</summary>
    public CalendarConfig Calendar => CalendarConfig.Of(_rules);

    /// <summary>The current resolved calendar date and time.</summary>
    public CalendarDate CurrentDate => Calendar.DateAt(
        _state.Time.GameMs > 0 || Calendar.Declared
            ? _state.Time.GameMs
            : Calendar.DaysToGameMs(_state.ElapsedDays));

    /// <summary>Appends a timestamped entry to the campaign's persistent history/journal log.</summary>
    public DatedHistoryEntry RecordHistory(string text, string category, string? title, List<PlayFact> facts)
    {
        CalendarDate now = CurrentDate;
        string normalizedCategory = string.IsNullOrWhiteSpace(category) ? "history" : category.Trim();
        DatedHistoryEntry entry = new(now.ElapsedGameMs, now.Formatted, normalizedCategory, title, text);
        _state.Time.History.Add(entry);
        facts.Add(new HistoryEntryFact(entry.Date, entry.Category, entry.Title, entry.Text));
        return entry;
    }

    /// <summary>
    /// Jumps the unified game clock forward discretely by <paramref name="days"/> fictional campaign days,
    /// advancing both calendar time and simulation clock ms, expiring conditions and script timers,
    /// firing periodic boundaries, and notifying all clock-observing domains without running per-step loops.
    /// </summary>
    public void JumpDays(decimal days, string reason, DiceRoller dice, List<PlayFact> facts, bool emitFact = false)
    {
        if (days <= 0m)
        {
            return;
        }

        CalendarConfig calendar = Calendar;
        long deltaGameMs = calendar.DaysToGameMs(days);
        JumpTime(deltaGameMs, reason, dice, facts, emitFact);
    }

    /// <summary>
    /// Jumps the unified game clock forward discretely by <paramref name="deltaGameMs"/> game milliseconds. This is
    /// for time a rule or a script passes, such as <c>advance_time</c>: it can't be interrupted, so what asks for
    /// the player waits until it has passed. Something the party spends time on, with a result at the end, is an
    /// <see cref="Activity"/> (<see cref="Undertake"/>).
    /// </summary>
    public void JumpTime(long deltaGameMs, string reason, DiceRoller dice, List<PlayFact> facts, bool emitFact = false)
    {
        if (deltaGameMs <= 0)
        {
            return;
        }

        if (TimeRefusal is string refusal)
        {
            facts.Add(new RefusedFact(refusal));
            return;
        }

        Jump(deltaGameMs, new OwedJump(_state.Clock.PresentMs, _state.Time.GameMs, deltaGameMs, reason, emitFact), dice, facts);
    }

    /// <summary>A <see cref="JumpTime"/> the party spends on no map, like a journey: nothing where it was reaches it, and nobody meets it.</summary>
    internal void JumpTimeAway(long deltaGameMs, string reason, DiceRoller dice, List<PlayFact> facts)
    {
        _travelling++;
        Claims.PlayerSetsOut(facts);
        try
        {
            JumpTime(deltaGameMs, reason, dice, facts);
        }
        finally
        {
            _travelling--;
        }
    }

    /// <summary>Passes what is left of a jump, which reports itself when it arrives.</summary>
    private JumpEnd Jump(decimal leftGameMs, OwedJump whole, DiceRoller dice, List<PlayFact> facts, Func<string?>? stopReason = null, bool paced = false)
    {
        Func<string?>? stop = whole.Interruptible ? () => IsAwaitingInput() ? "held" : stopReason?.Invoke() : stopReason;
        int travelling = whole.Activity is Journey ? 1 : 0;
        _travelling += travelling;
        ClockAdvanceResult result;
        try
        {
            result = Owing(AdvanceCalendar(leftGameMs, dice, facts, discretePassage: true, stop, whole.Interruptible, paced), Passing.Jump, whole);
        }
        finally
        {
            _travelling -= travelling;
        }

        if (result.StopReason is FailedWake or WorkPause)
        {
            return new JumpEnd(true, result.RemainingGameMs);
        }

        CalendarConfig calendar = Calendar;
        (long fromMs, long fromGameMs, long deltaGameMs, string reason, bool emitFact) = (whole.FromMs, whole.FromGameMs, whole.DeltaGameMs, whole.Reason, whole.EmitFact);

        // This jump's own time: one made on the way by a timer has already reported its share.
        long reachedGameMs = deltaGameMs - result.RemainingMs;
        long toMs = _state.Clock.PresentMs;
        decimal reachedDays = calendar.GameMsToDays(reachedGameMs);

        // What follows a jump rolls on the jump's own dice, so one that was stopped on the way rolls the same.
        CampaignContext context = new(this, dice.Keyed(_state.Seed, $"tales.jump.{fromGameMs}.{deltaGameMs}.{reason}"), facts);
        ClockJump jump = new(fromMs, toMs, reachedGameMs, reachedDays, reason);
        foreach (ClockJumpHandler handler in _rules.Domains.ClockJumpHandlers)
        {
            if (_state.Ended)
            {
                break;
            }

            handler.Run(context, jump);
        }

        CalendarDate now = CurrentDate;
        if (emitFact)
        {
            facts.Add(new ClockJumpedFact(reason, reachedGameMs, reachedDays, now.Formatted));
        }

        if (whole.Interruptible && result.RemainingGameMs > 0 && !_state.Ended)
        {
            facts.Add(Stopped(whole.Activity, reachedGameMs, result.RemainingGameMs));
        }

        context.Raise(RpgHooks.ClockJumped, new ClockJumpedRaised(reason, reachedGameMs, reachedDays, _state.Time.GameMs, now.Formatted, result.RemainingMs));
        return new JumpEnd(false, result.RemainingGameMs);
    }

    /// <summary>What the player is told when a wait or an activity stops partway.</summary>
    private InterruptedFact Stopped(Activity? activity, decimal passedGameMs, decimal leftGameMs) => new(
        activity?.Kind ?? "wait",
        activity?.Name ?? "The wait",
        TellInterruptions(),
        checked((long)passedGameMs),
        checked((long)decimal.Ceiling(leftGameMs)),
        DurationText(passedGameMs),
        DurationText(leftGameMs),
        activity is Journey or Lesson);

    private void FirePeriodicTicks(CampaignContext context, CalendarConfig calendar)
    {
        long periodMs = calendar.PeriodicTickMs;
        if (periodMs <= 0)
        {
            return;
        }

        long index = _state.Time.LastPeriodicTick + 1;
        if (index * periodMs > _state.Time.GameMs)
        {
            return;
        }

        _state.Time.LastPeriodicTick = index;
        CalendarDate now = CurrentDate;
        context.Emit(new ClockPeriodicFact(index, _state.Time.GameMs, now.Formatted));
        context.Raise(RpgHooks.ClockPeriodic, new ClockPeriodicRaised(index, _state.Time.GameMs, now.Formatted));
    }

    internal ClockDeadline? NextPeriodicClockWork()
    {
        long periodMs = Calendar.PeriodicTickMs;
        return periodMs > 0 ? new ClockDeadline(ClockTimeBasis.Calendar, checked((_state.Time.LastPeriodicTick + 1) * periodMs)) : null;
    }

    internal void RunPeriodicClockWork(CampaignContext context) => FirePeriodicTicks(context, Calendar);

    /// <summary>The campaign clock's fixed step: <c>clock.step_ms</c>, else <see cref="KernelClock.DefaultStepMs"/>.</summary>
    public static int StepMsOf(Definition campaign) =>
        campaign.Json.TryGetProperty("clock", out JsonElement clock) && clock.TryGetProperty("step_ms", out JsonElement stepMs) && stepMs.GetInt32() >= 1
            ? stepMs.GetInt32()
            : KernelClock.DefaultStepMs;

    /// <summary>The game time one exploration step takes in a turn-based area: <c>clock.minutes_per_step</c>, else a minute.</summary>
    internal static long GameMsPerStepOf(Definition campaign) =>
        campaign.Json.TryGetProperty("clock", out JsonElement clock) && clock.TryGetProperty("minutes_per_step", out JsonElement minutes)
            ? (long)Math.Round(minutes.GetDecimal() * 60_000m, MidpointRounding.AwayFromZero)
            : 60_000L;

    /// <summary>
    /// Resolves the active clock for <paramref name="area"/> (or the current area),
    /// falling back from <c>area.clock</c> to <c>campaign.clock</c>, else turn-based (<c>"turn"</c>).
    /// </summary>
    public AreaClock EvaluateClock(Definition? area = null)
    {
        Definition targetArea = area ?? _state.Area;
        bool hasArea = targetArea.Json.TryGetProperty("clock", out JsonElement areaClock);
        bool hasCampaign = _state.Campaign.Json.TryGetProperty("clock", out JsonElement campClock);
        string mode = "turn";
        bool startPaused = false;
        bool startSuperhot = false;
        int superhotActionMs = AreaClock.DefaultSuperhotActionMs;
        if (hasCampaign)
        {
            if (campClock.TryGetProperty("mode", out JsonElement campMode))
            {
                mode = campMode.GetString()!;
            }

            if (campClock.TryGetProperty("start_paused", out JsonElement campPaused))
            {
                startPaused = campPaused.GetBoolean();
            }

            if (campClock.TryGetProperty("superhot", out JsonElement campSuperhot))
            {
                startSuperhot = campSuperhot.GetBoolean();
            }

            if (campClock.TryGetProperty("superhot_action_ms", out JsonElement campActionMs) && campActionMs.GetInt32() >= 0)
            {
                superhotActionMs = campActionMs.GetInt32();
            }
        }

        if (hasArea)
        {
            if (areaClock.TryGetProperty("mode", out JsonElement areaMode))
            {
                mode = areaMode.GetString()!;
            }

            if (areaClock.TryGetProperty("start_paused", out JsonElement areaPaused))
            {
                startPaused = areaPaused.GetBoolean();
            }

            if (areaClock.TryGetProperty("superhot", out JsonElement areaSuperhot))
            {
                startSuperhot = areaSuperhot.GetBoolean();
            }

            if (areaClock.TryGetProperty("superhot_action_ms", out JsonElement areaActionMs) && areaActionMs.GetInt32() >= 0)
            {
                superhotActionMs = areaActionMs.GetInt32();
            }
        }

        return new AreaClock(mode, startPaused, startSuperhot, superhotActionMs);
    }

    internal void ApplyAreaClockOnEnter()
    {
        if (_clockArea == _state.Area)
        {
            return;
        }

        _clockArea = _state.Area;
        AreaClock clock = EvaluateClock(_state.Area);
        Paused = clock.IsRealTime && clock.StartPaused;
        _areaSuperhot = clock.IsSuperhot;
        _state.Time.Superhot = null;
    }

    /// <summary>
    /// Advances game time by <paramref name="deltaMs"/>: runs every whole clock
    /// step it completes, each through the registered domains' clock phases with
    /// dice keyed by the step's index. Time doesn't run while paused, while the
    /// game waits on the player, in a turn-based area, or once the game ends.
    /// </summary>
    public List<PlayFact> Advance(int deltaMs, ITalesRandom random) => Advance(deltaMs, random, out _);

    /// <summary>
    /// As <see cref="Advance(int, ITalesRandom)"/>, with how much of <paramref name="deltaMs"/> ran before a hold stopped it.
    /// All of it counts when a failed wake or a pause for too much work did, since the rest passes later, and when
    /// a request for the player did, since a replay's own wait stops at that same moment.
    /// </summary>
    public List<PlayFact> Advance(int deltaMs, ITalesRandom random, out long ranMs) => Advance(deltaMs, random, null, out ranMs);

    /// <summary>As <see cref="Advance(int, ITalesRandom, out long)"/>, for a host that has to do something first once <paramref name="holds"/> is true: no step starts then.</summary>
    public List<PlayFact> Advance(int deltaMs, ITalesRandom random, Func<bool>? holds, out long ranMs)
    {
        List<PlayFact> facts = [];
        FinishPassing(random, facts);
        BeginWork();
        long ran = 0;
        Answering(random, facts, () => ran = AdvanceBy(deltaMs, new OwedSteps(Interruptible: true), random, facts, paced: true, holds));
        ranMs = ran;
        return facts;
    }

    private long AdvanceBy(int deltaMs, OwedSteps steps, ITalesRandom random, List<PlayFact> facts, bool paced, Func<bool>? holds = null)
    {
        if (Paused || TimeStopped || ClockBlocked() || deltaMs <= 0)
        {
            return 0;
        }

        ClockAdvanceResult result = PassSteps(deltaMs * TimelineScale, steps, random, facts, paced, holds);
        return result.StopReason is FailedWake or WorkPause or Interrupted ? deltaMs : deltaMs - result.RemainingMs;
    }

    /// <summary>True while turn-based pacing is explicitly advancing the clock to the next actor's turn.</summary>
    internal bool InPacingAdvance { get; set; }

    // A failed wake stops an advance by itself, and the clock step it happened in still finishes.
    private bool ClockBlocked() => StatusBesidesFailure().Holding;

    /// <summary>
    /// Under Superhot active-time mode in a real-time area, advances the clock by one deterministic
    /// action quantum (<see cref="AreaClock.SuperhotActionMs"/>) after an accepted discrete gameplay
    /// command that did not already activate a continuous hold or domain busy window.
    /// Non-mutating inspection commands (<paramref name="commandCostTime"/> = false) advance 0 ms.
    /// </summary>
    private void AdvanceSuperhotDiscreteAction(bool commandCostTime, ITalesRandom random, List<PlayFact> facts)
    {
        if (!commandCostTime || !SuperhotMode || Paused || _state.Ended || IsAwaitingInput())
        {
            return;
        }

        AreaClock clock = EvaluateClock(_state.Area);
        if (!clock.IsRealTime || clock.SuperhotActionMs <= 0)
        {
            return;
        }

        // If a continuous hold or domain activity window (e.g. tactics PartyBusyUntil or a leap) is already
        // driving active time, let live frame ticks advance through that window without double-ticking.
        if (HasHeldClockInput() || AnyDomainClockActivity() || AnyDomainClockHold())
        {
            return;
        }

        bool prevExplicit = _inExplicitWait;
        _inExplicitWait = true;
        try
        {
            AdvanceBy(clock.SuperhotActionMs, new OwedSteps(Interruptible: false), random, facts, paced: false);
        }
        finally
        {
            _inExplicitWait = prevExplicit;
        }
    }

    /// <summary>Advances the campaign clock by <paramref name="deltaMs"/> while turn-based pacing steps between turns.</summary>
    internal void AdvanceClockForPacing(long deltaMs, ITalesRandom random, List<PlayFact> facts)
    {
        if (deltaMs <= 0)
        {
            return;
        }

        PassTurns(deltaMs * TimelineScale, random, facts);
    }

    /// <summary>
    /// In a stepped area, after a party command: runs the clock, as <c>wait</c> does, until every
    /// party actor is free again (no step, turn or timed action in progress), so the world moves as
    /// far as the party's own act takes. Stops when the game ends or waits on the player, the party
    /// leaves the area, or the clock is paused or held (as turns on the map hold it).
    /// </summary>
    private void RunUntilPartyFree(ITalesRandom random, List<PlayFact> facts)
    {
        Definition area = _state.Area;
        while (!_state.Ended
            && !Halted
            && !IsAwaitingInput()
            && !ClockBlocked()
            && _state.Area == area
            && EvaluateClock(area).IsStepped
            && Domains.Tactics.TacticsDomain.PartyBusyUntil(new CampaignContext(this, null, [])) is long until)
        {
            long steps = Math.Max(1, (until - _state.Clock.PresentMs + _state.Clock.StepMs - 1) / _state.Clock.StepMs);
            AdvanceBy(_state.Clock.MillisecondsUntil(steps), new OwedSteps(Interruptible: false), random, facts, paced: false);
        }
    }

    private void RunClockStep(long index, ITalesRandom random, List<PlayFact> facts)
    {
        using ITalesRandomStream stream = random.CreateScoped(_state.Seed, $"tales.clock.{index}");
        DiceRoller dice = new(random, stream);
        CampaignContext context = new(this, dice, facts);
        ClockTick tick = new(index, _state.Clock.StepMs, Fights.Playing ? NothingHeld : _held, _state.Clock.PresentMs);
        foreach (ClockStep step in _rules.Domains.ClockSteps)
        {
            if (_state.Ended || IsWorldHeld() || SettingOut)
            {
                break;
            }

            Separately(() => step.Run(context, tick));
        }

        ItemMoves.Settle(dice, facts);

        RecordExploredCells();
        Domains.Tactics.PartyFormation.Settle(_rules, _state);
    }

    /// <summary>
    /// The clock's own commands, which aren't game commands and don't use a
    /// command's dice: <c>wait</c>, <c>pause</c>, <c>resume</c>, <c>hold</c>,
    /// <c>release</c>, and <c>tick</c> refused in a real-time area. Null when
    /// <paramref name="command"/> is none of them.
    /// </summary>
    private List<PlayFact>? ClockCommand(string command, ITalesRandom random)
    {
        string[] words = SplitWords(command);
        if (words.Length == 0)
        {
            return null;
        }

        switch (words[0].ToLowerInvariant())
        {
            case "wait":
                if (words.Length == 2 && ParseDuration(words[1]) is int waitMs)
                {
                    return Wait(waitMs, told: true, random);
                }

                if (words.Length == 3 && words[2].Equals("live", StringComparison.OrdinalIgnoreCase) && ParseDuration(words[1]) is int liveMs)
                {
                    // Time that ran by itself in a recorded session: nobody asked for it, so nothing tells how far it came.
                    return Wait(liveMs, told: false, random);
                }

                if (words.Length == 2 && ParseJumpDuration(words[1], Calendar) is long jumpGameMs)
                {
                    return WaitJump(jumpGameMs, random);
                }

                return [new RefusedFact("Usage: wait <duration>, such as wait 500ms, wait 1.2s, wait 30m, wait 8h, or wait 2d.")];
            case "tick" when EvaluateClock(_state.Area).IsRealTime:
                return [new RefusedFact("Time runs on its own here; pass it with wait <duration>, such as wait 500ms.")];
            case "tick" when EvaluateClock(_state.Area).IsStepped:
                return [new RefusedFact("Time runs here after each of the party's commands; pass more with wait <duration>, such as wait 500ms.")];
            case "pause" when words.Length == 1:
                Paused = true;
                return [];
            case "resume" when words.Length == 1:
                Paused = false;
                return [];
            case "superhot":
            {
                if (words.Length == 1 || (words.Length == 2 && words[1].Equals("toggle", StringComparison.OrdinalIgnoreCase)))
                {
                    SuperhotMode = !SuperhotMode;
                }
                else if (words.Length == 2 && words[1].Equals("on", StringComparison.OrdinalIgnoreCase))
                {
                    SuperhotMode = true;
                }
                else if (words.Length == 2 && words[1].Equals("off", StringComparison.OrdinalIgnoreCase))
                {
                    SuperhotMode = false;
                }
                else
                {
                    return [new RefusedFact("Usage: superhot [on|off|toggle].")];
                }

                return [new TextFact(SuperhotMode
                    ? "Superhot active-time mode enabled: time moves only while you move, act, or hold pass_time."
                    : "Superhot active-time mode disabled: real-time clock runs freely.")];
            }
            case "hold" when EvaluateClock(_state.Area).IsStepped:
                return [new RefusedFact("Held inputs need time that runs on its own; here time runs after each of the party's commands.")];
            case "hold":
                if (words.Length != 2)
                {
                    return [new RefusedFact("Usage: hold <input>, such as hold forward; release <input> lets go.")];
                }

                _held.Add(words[1].ToLowerInvariant());
                return [];
            case "release":
                if (words.Length > 2)
                {
                    return [new RefusedFact("Usage: release <input>, or release alone to let go of everything held.")];
                }

                if (words.Length == 1)
                {
                    if (Domains.Tactics.TacticsDomain.HasHoldingActor(_state))
                    {
                        return null;
                    }

                    _held.Clear();
                    return [];
                }
                else
                {
                    if (_held.Remove(words[1].ToLowerInvariant()))
                    {
                        return [];
                    }

                    return Domains.Tactics.TacticsDomain.HasHoldingActor(_state) ? null : [];
                }
            default:
                return null;
        }
    }

    /// <summary>
    /// Whether <paramref name="command"/> passes game time (<c>wait</c>). A recorder keeps the steps it runs rather than its
    /// words, since a host's own time may have left part of a step before it.
    /// </summary>
    public bool PassesTime(string command)
    {
        if (_state.Ended || _state.PendingCombat is not null)
        {
            return false;
        }

        string[] words = SplitWords(command);
        return words.Length > 0 && words[0].Equals("wait", StringComparison.OrdinalIgnoreCase);
    }

    private List<PlayFact> Wait(int ms, bool told, ITalesRandom random)
    {
        if (!EvaluateClock(_state.Area).RunsClock)
        {
            return [new RefusedFact("Time passes here only with commands: this area's clock is turn-based.")];
        }

        if (Paused)
        {
            return [new TextFact("The clock is paused; no time passes. Resume it with resume.")];
        }

        bool prevExplicit = _inExplicitWait;
        _inExplicitWait = true;
        try
        {
            List<PlayFact> facts = [];
            AdvanceBy(ms, new OwedSteps(Interruptible: true, told ? ms * TimelineScale : null), random, facts, paced: true);
            return facts;
        }
        finally
        {
            _inExplicitWait = prevExplicit;
        }
    }

    private List<PlayFact> WaitJump(long deltaGameMs, ITalesRandom random)
    {
        if (Paused)
        {
            return [new TextFact("The clock is paused; no time passes. Resume it with resume.")];
        }

        List<PlayFact> facts = [];
        OwedJump jump = new(_state.Clock.PresentMs, _state.Time.GameMs, deltaGameMs, "wait", EmitFact: true, Interruptible: CanStopForPlayer());
        Jump(deltaGameMs, jump, new DiceRoller(random, _state.Seed, "tales.clock.advance"), facts, paced: true);
        return facts;
    }

    /// <summary>
    /// <c>simulation</c> and what follows a failed wake: <c>simulation retry</c>, <c>simulation set_aside</c> and
    /// <c>simulation bring_back</c>. Like the clock's commands they aren't game commands and use none of their
    /// dice. Null when <paramref name="command"/> is none of them.
    /// </summary>
    private List<PlayFact>? SimulationCommand(string command, ITalesRandom random)
    {
        string[] words = SplitWords(command);
        if (words.Length == 0
            || !words[0].Equals("simulation", StringComparison.OrdinalIgnoreCase)
            || _state.Domains.Find(SimulationsSection.Instance) is not SimulationsState simulations)
        {
            return null;
        }

        List<PlayFact> facts = [];
        switch (words.Length > 1 ? words[1].ToLowerInvariant() : "")
        {
            case "":
                facts.Add(new TextFact(DescribeSimulations(simulations)));
                return facts;
            case "retry" when words.Length == 2:
                if (simulations.Failure is null)
                {
                    return [new RefusedFact("no group's wake has failed.")];
                }

                Groups.Retry(simulations);
                PassOwedTime(random, facts);
                return facts;
            case "set_aside" when words.Length == 2:
                if (Groups.SetAside(simulations) is not GroupState aside)
                {
                    return [new RefusedFact("no group's wake has failed; only a group whose wake failed can be set aside.")];
                }

                facts.Add(new TextFact($"{aside.Simulation} \"{aside.Id}\" is set aside: it isn't woken, and what is sent to it waits. `simulation bring_back {aside.Simulation} {aside.Id}` wakes it again."));
                PassOwedTime(random, facts);
                return facts;
            case "bring_back" when words.Length == 4:
                if (TimeStopped)
                {
                    return [new RefusedFact(StoppedRefusal())];
                }

                if (Groups.BringBack(simulations, words[2], words[3]) is string refusal)
                {
                    return [new RefusedFact(refusal)];
                }

                PassOwedTime(random, facts);
                return facts;
            default:
                return [new RefusedFact("Usage: simulation, simulation retry, simulation set_aside, or simulation bring_back <module:name> <group>.")];
        }
    }

    private string DescribeSimulations(SimulationsState simulations)
    {
        List<string> lines = [];
        if (simulations.Failure is not null)
        {
            lines.Add(char.ToUpperInvariant(StoppedRefusal()[0]) + StoppedRefusal()[1..]);
        }

        foreach ((string simulation, SortedDictionary<string, GroupState> groups) in simulations.Simulations)
        {
            string next = groups.Values.Where(group => !group.SetAside).Min(group => group.NextMs) is long at ? $", next due {Calendar.DateAt(at).Formatted}" : "";
            string aside = string.Join(", ", groups.Values.Where(group => group.SetAside).Select(group => $"\"{group.Id}\""));
            lines.Add($"{simulation}: {groups.Count} {(groups.Count == 1 ? "group" : "groups")}{next}{(aside.Length > 0 ? $"; set aside: {aside}" : "")}.");
        }

        return lines.Count == 0 ? "No simulation has a group running." : string.Join(" ", lines);
    }

    /// <summary>Why a command that would change the world is refused after a failed wake.</summary>
    internal string StoppedRefusal()
    {
        GroupFailure failure = SimulationsDomain.FailureIn(_state.Domains)!;
        return $"time stopped at {Calendar.DateAt(failure.AtMs).Formatted}, when {failure.Simulation} \"{failure.Group}\" failed: {failure.Cause}. Use `simulation retry` to run it again, or `simulation set_aside` to go on without it.";
    }

    /// <summary>A discrete jump duration in game milliseconds: <c>30m</c>, <c>8h</c>, <c>2d</c>. Null when it isn't one.</summary>
    public static long? ParseJumpDuration(string text, CalendarConfig calendar)
    {
        static decimal? ParseNum(string slice) =>
            decimal.TryParse(slice, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal value) && value > 0m
                ? value
                : null;

        if (text.EndsWith("min", StringComparison.OrdinalIgnoreCase) && ParseNum(text[..^3]) is decimal minsLong)
        {
            return (long)Math.Round(minsLong * calendar.MsPerMinute, MidpointRounding.AwayFromZero);
        }

        if ((text.EndsWith('m') || text.EndsWith('M')) && !text.EndsWith("ms", StringComparison.OrdinalIgnoreCase) && ParseNum(text[..^1]) is decimal mins)
        {
            return (long)Math.Round(mins * calendar.MsPerMinute, MidpointRounding.AwayFromZero);
        }

        if (text.EndsWith("hr", StringComparison.OrdinalIgnoreCase) && ParseNum(text[..^2]) is decimal hrsLong)
        {
            return (long)Math.Round(hrsLong * calendar.MsPerHour, MidpointRounding.AwayFromZero);
        }

        if ((text.EndsWith('h') || text.EndsWith('H')) && ParseNum(text[..^1]) is decimal hrs)
        {
            return (long)Math.Round(hrs * calendar.MsPerHour, MidpointRounding.AwayFromZero);
        }

        if (text.EndsWith("day", StringComparison.OrdinalIgnoreCase) && ParseNum(text[..^3]) is decimal daysWord)
        {
            return calendar.DaysToGameMs(daysWord);
        }

        if (text.EndsWith("days", StringComparison.OrdinalIgnoreCase) && ParseNum(text[..^4]) is decimal daysPlural)
        {
            return calendar.DaysToGameMs(daysPlural);
        }

        if ((text.EndsWith('d') || text.EndsWith('D')) && ParseNum(text[..^1]) is decimal days)
        {
            return calendar.DaysToGameMs(days);
        }

        return null;
    }

    /// <summary>A duration in whole milliseconds: <c>500ms</c>, <c>1.2s</c>, <c>2s</c>. Null when it isn't one.</summary>
    public static int? ParseDuration(string text)
    {
        if (text.EndsWith("ms", StringComparison.OrdinalIgnoreCase))
        {
            return int.TryParse(text[..^2], NumberStyles.None, CultureInfo.InvariantCulture, out int ms) ? ms : null;
        }

        if (text.EndsWith('s') || text.EndsWith('S'))
        {
            if (!decimal.TryParse(text[..^1], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal seconds))
            {
                return null;
            }

            decimal ms = seconds * 1000m;
            return ms == decimal.Truncate(ms) && ms <= int.MaxValue ? (int)ms : null;
        }

        return null;
    }
}
