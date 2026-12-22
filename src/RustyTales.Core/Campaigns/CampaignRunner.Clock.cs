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

public sealed partial class CampaignRunner
{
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
    /// (or issues an explicit <c>wait</c> command), freezing automatically while thinking.
    /// </summary>
    public bool SuperhotMode { get; set; }

    /// <summary>
    /// Evaluates the centralized clock status for the current area, incorporating
    /// area mode, <see cref="Paused"/>, <see cref="SuperhotMode"/>, held inputs,
    /// registered domain <see cref="ClockActivityCheck"/> and <see cref="ClockHoldCheck"/> probes,
    /// campaign end / awaiting-input gates, and any host-level <paramref name="externalHold"/>
    /// (such as a presentation-only modal overlay or open inventory).
    /// </summary>
    public ClockStatus GetClockStatus(bool externalHold = false)
    {
        AreaClock clock = EvaluateClock(_state.Area);
        bool hasActivity = _inExplicitWait || HasHeldClockInput() || AnyDomainClockActivity();
        bool active = !SuperhotMode || hasActivity;
        bool domainHolding = AnyDomainClockHold();
        bool holding = !clock.RunsClock
            || _state.Ended
            || IsAwaitingInput()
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

    /// <summary>The continuous inputs held now (<c>hold forward</c>); clock steps see them. Saves don't keep them.</summary>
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
        JumpInternal(deltaGameMs, days, reason, dice, facts, emitFact);
    }

    /// <summary>
    /// Jumps the unified game clock forward discretely by <paramref name="deltaGameMs"/> game milliseconds.
    /// </summary>
    public void JumpTime(long deltaGameMs, string reason, DiceRoller dice, List<PlayFact> facts, bool emitFact = false)
    {
        if (deltaGameMs <= 0)
        {
            return;
        }

        CalendarConfig calendar = Calendar;
        decimal deltaDays = calendar.GameMsToDays(deltaGameMs);
        JumpInternal(deltaGameMs, deltaDays, reason, dice, facts, emitFact);
    }

    internal bool SuppressRoamingClockJump { get; set; }

    private void JumpInternal(long deltaGameMs, decimal deltaDays, string reason, DiceRoller dice, List<PlayFact> facts, bool emitFact)
    {
        CalendarConfig calendar = Calendar;
        long fromMs = _state.Clock.ElapsedMs;
        long deltaSimMs = calendar.ToSimMs(deltaGameMs);
        _state.Clock.Jump(deltaSimMs);
        long toMs = _state.Clock.ElapsedMs;

        _state.Time.GameMs = checked(_state.Time.GameMs + deltaGameMs);
        _state.ElapsedDays = calendar.Declared
            ? calendar.GameMsToDays(_state.Time.GameMs)
            : checked(_state.ElapsedDays + deltaDays);

        CampaignContext context = new(this, dice, facts);
        FirePeriodicTicks(context, calendar);
        Upkeep.ExpireConditions(facts);
        context.Scripts?.RunTimers(context, toMs);

        ClockJump jump = new(fromMs, toMs, deltaGameMs, deltaDays, reason);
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
            facts.Add(new ClockJumpedFact(reason, deltaGameMs, deltaDays, now.Formatted));
        }

        context.Raise(RpgHooks.ClockJumped, new ClockJumpedRaised(reason, deltaGameMs, deltaDays, _state.Time.GameMs, now.Formatted));
    }

    private void FirePeriodicTicks(CampaignContext context, CalendarConfig calendar)
    {
        long periodMs = calendar.PeriodicTickMs;
        if (periodMs <= 0)
        {
            return;
        }

        long currentIndex = _state.Time.GameMs / periodMs;
        if (currentIndex <= _state.Time.LastPeriodicTick)
        {
            return;
        }

        long crossed = currentIndex - _state.Time.LastPeriodicTick;
        _state.Time.LastPeriodicTick = currentIndex;
        CalendarDate now = CurrentDate;
        context.Emit(new ClockPeriodicFact(currentIndex, crossed, _state.Time.GameMs, now.Formatted));
        context.Raise(RpgHooks.ClockPeriodic, new ClockPeriodicRaised(currentIndex, crossed, _state.Time.GameMs, now.Formatted));
    }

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
        SuperhotMode = clock.IsSuperhot;
    }

    /// <summary>
    /// Advances game time by <paramref name="deltaMs"/>: runs every whole clock
    /// step it completes, each through the registered domains' clock phases with
    /// dice keyed by the step's index. Time doesn't run while paused, while the
    /// game waits on the player, in a turn-based area, or once the game ends.
    /// </summary>
    public List<PlayFact> Advance(int deltaMs, ITalesRandom random)
    {
        List<PlayFact> facts = [];
        if (Paused)
        {
            return facts;
        }

        _state.Clock.Advance(deltaMs, ClockBlocked, index => RunClockStep(index, random, facts));
        return facts;
    }

    /// <summary>True while turn-based pacing is explicitly advancing the clock to the next actor's turn.</summary>
    internal bool InPacingAdvance { get; set; }

    private bool ClockBlocked() => IsClockHolding();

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
            facts.AddRange(Advance(clock.SuperhotActionMs, random));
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

        bool prior = InPacingAdvance;
        InPacingAdvance = true;
        try
        {
            long remaining = deltaMs;
            while (remaining > 0 && !_state.Ended && !IsAwaitingInput())
            {
                int chunk = (int)Math.Min(remaining, int.MaxValue);
                _state.Clock.Advance(chunk, ClockBlocked, index => RunClockStep(index, random, facts));
                remaining -= chunk;
                if (_state.Clock.RemainderMs > 0 && remaining == 0)
                {
                    // Ensure an exact turn-due millisecond isn't stranded in the sub-step remainder.
                    int pad = _state.Clock.StepMs - _state.Clock.RemainderMs;
                    _state.Clock.Advance(pad, ClockBlocked, index => RunClockStep(index, random, facts));
                }
            }
        }
        finally
        {
            InPacingAdvance = prior;
        }
    }

    /// <summary>
    /// In a stepped area, after a party command: runs the clock, as <c>wait</c> does, until every
    /// party actor is free again (no step, turn or timed action in progress), so the world moves as
    /// far as the party's own act takes. Stops when the game ends or waits on the player, the party
    /// leaves the area, or the clock is paused.
    /// </summary>
    private void RunUntilPartyFree(ITalesRandom random, List<PlayFact> facts)
    {
        Definition area = _state.Area;
        while (!_state.Ended
            && !IsAwaitingInput()
            && !Paused
            && _state.Area == area
            && EvaluateClock(area).IsStepped
            && Domains.Tactics.TacticsDomain.PartyBusyUntil(new CampaignContext(this, null, [])) is long until)
        {
            long steps = Math.Max(1, (until - _state.Clock.ElapsedMs + _state.Clock.StepMs - 1) / _state.Clock.StepMs);
            facts.AddRange(Advance(_state.Clock.MillisecondsUntil(steps), random));
        }
    }

    private void RunClockStep(long index, ITalesRandom random, List<PlayFact> facts)
    {
        using ITalesRandomStream stream = random.CreateScoped(_state.Seed, $"tales.clock.{index}");
        DiceRoller dice = new(random, stream);
        CampaignContext context = new(this, dice, facts);
        CalendarConfig calendar = Calendar;
        if (calendar.Declared)
        {
            long stepGameMs = calendar.ToGameMs(_state.Clock.StepMs);
            _state.Time.GameMs = checked(_state.Time.GameMs + stepGameMs);
            _state.ElapsedDays = calendar.GameMsToDays(_state.Time.GameMs);
            FirePeriodicTicks(context, calendar);
        }

        ClockTick tick = new(index, _state.Clock.StepMs, _held, _state.Clock.ElapsedMs);
        foreach (ClockStep step in _rules.Domains.ClockSteps)
        {
            if (_state.Ended || IsAwaitingInput())
            {
                break;
            }

            step.Run(context, tick);
        }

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
                    return Wait(waitMs, random);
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

    private List<PlayFact> Wait(int ms, ITalesRandom random)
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
            return Advance(ms, random);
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
        using ITalesRandomStream stream = random.CreateScoped(_state.Seed, $"tales.jump.{_state.Time.GameMs}.{deltaGameMs}");
        DiceRoller dice = new(random, stream);
        JumpTime(deltaGameMs, "wait", dice, facts, emitFact: true);
        return facts;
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
