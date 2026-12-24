using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Clock;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Scripts;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Core.Domains;

/// <summary>
/// What time still has to do, left by an advance that a failed wake or a pause for too much work stopped. In a
/// call it is also what begins once the event, command or scheduled work under way is done
/// (<see cref="CampaignRunner.Undertake"/>).
/// </summary>
/// <param name="GameMs">How much time, in exact calendar milliseconds.</param>
/// <param name="Way">How it passes.</param>
/// <param name="Jump">For <see cref="Passing.Jump"/>, the whole jump, which reports itself once when it arrives.</param>
/// <param name="Within">What it was passing inside of, which goes on after it.</param>
/// <param name="Command">For <see cref="Passing.Command"/>, the rest of the command.</param>
/// <param name="Steps">For <see cref="Passing.Steps"/>, what they are for.</param>
/// <param name="Next">For <see cref="Passing.Activity"/>, the activity that begins.</param>
/// <param name="Event">For <see cref="Passing.Event"/>, the event; for <see cref="Passing.Reopen"/>, the conversation or prompt.</param>
/// <param name="Area">For <see cref="Passing.Reopen"/>, where the party must still be.</param>
/// <param name="Separate">Whether something else began it than what comes before it (<see cref="CampaignRunner.Separate"/>).</param>
internal sealed record OwedTime(
    decimal GameMs,
    Passing Way,
    OwedJump? Jump = null,
    OwedWithin Within = OwedWithin.Nothing,
    CommandRest? Command = null,
    OwedSteps? Steps = null,
    Activity? Next = null,
    Definition? Event = null,
    Definition? Area = null,
    bool Separate = false)
{
    private const string Shape = "Owed time is { \"game_ms\": n, \"way\": \"steps\", \"turns\", \"calendar\", \"jump\", \"fight\", \"command\", \"activity\", \"event\" or \"reopen\", \"within\"?: \"advance\" or \"fight\" }, with \"separate\"? for an activity, event or reopen, and with a command's text and flags, an activity's activity, an event's event, a wait's wait_game_ms, and a jump's from_ms, from_game_ms, total_game_ms, reason, report, interruptible and activity.";

    public void Write(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteNumber("game_ms", GameMs / 1.0000000000000000000000000000m);
        writer.WriteString("way", Way.ToString().ToLowerInvariant());
        if (Within != OwedWithin.Nothing)
        {
            writer.WriteString("within", Within.ToString().ToLowerInvariant());
        }

        if (Separate)
        {
            writer.WriteBoolean("separate", true);
        }

        if (Jump is not null)
        {
            writer.WriteNumber("from_ms", Jump.FromMs);
            writer.WriteNumber("from_game_ms", Jump.FromGameMs);
            writer.WriteNumber("total_game_ms", Jump.DeltaGameMs);
            writer.WriteString("reason", Jump.Reason);
            writer.WriteBoolean("report", Jump.EmitFact);
            if (Jump.Interruptible)
            {
                writer.WriteBoolean("interruptible", true);
            }

            if (Jump.Activity is not null)
            {
                writer.WritePropertyName("activity");
                Jump.Activity.Write(writer);
            }
        }

        if (Steps is { Interruptible: true })
        {
            writer.WriteBoolean("interruptible", true);
        }

        if (Steps?.WaitGameMs is decimal wait)
        {
            writer.WriteNumber("wait_game_ms", wait / 1.0000000000000000000000000000m);
        }

        if (Next is not null)
        {
            writer.WritePropertyName("activity");
            Next.Write(writer);
        }

        ActivityReader.WriteDefinition(writer, "event", Event);
        ActivityReader.WriteText(writer, "area", Area?.QualifiedId);
        Command?.Write(writer);
        writer.WriteEndObject();
    }

    public static OwedTime? Read(JsonElement json, string at, StateReadContext context)
    {
        string[] fields = ["game_ms", "way", "within", "from_ms", "from_game_ms", "total_game_ms", "reason", "report", "interruptible", "activity", "event", "area", "separate", "wait_game_ms", .. CommandRest.Fields];
        if (json.ValueKind != JsonValueKind.Object
            || json.EnumerateObject().Any(property => !fields.Contains(property.Name))
            || !json.TryGetProperty("game_ms", out JsonElement gameMs) || gameMs.ValueKind != JsonValueKind.Number || !gameMs.TryGetDecimal(out decimal owed) || owed < 0
            || !json.TryGetProperty("way", out JsonElement wayText) || wayText.ValueKind != JsonValueKind.String || !Enum.TryParse(wayText.GetString(), ignoreCase: true, out Passing way) || !Enum.IsDefined(way))
        {
            context.Error(at, Shape);
            return null;
        }

        OwedWithin within = OwedWithin.Nothing;
        if (json.TryGetProperty("within", out JsonElement withinText)
            && (withinText.ValueKind != JsonValueKind.String || !Enum.TryParse(withinText.GetString(), ignoreCase: true, out within) || !Enum.IsDefined(within)))
        {
            context.Error(at, "Owed time's within is \"advance\" or \"fight\".");
            return null;
        }

        if (way == Passing.Command)
        {
            if (CommandRest.Read(json) is CommandRest command)
            {
                return new OwedTime(owed, way, Command: command);
            }

            context.Error(at, "An owed command needs command, as text.");
            return null;
        }

        bool interruptible = json.TryGetProperty("interruptible", out JsonElement stops) && stops.ValueKind == JsonValueKind.True;
        bool separate = json.TryGetProperty("separate", out JsonElement apart) && apart.ValueKind == JsonValueKind.True;
        if (way == Passing.Activity)
        {
            if (json.TryGetProperty("activity", out JsonElement next))
            {
                // One that the modules no longer have is left out, with a warning.
                return Activity.Read(next, $"{at}.activity", context) is Activity begins ? new OwedTime(owed, way, Within: within, Next: begins, Separate: separate) : null;
            }

            context.Error(at, "An owed activity needs activity.");
            return null;
        }

        if (way is Passing.Event or Passing.Reopen)
        {
            ActivityReader reader = new(json, at, context);
            Definition? evt = reader.Definition(DefinitionTypes.Event, "event");
            Definition? area = way == Passing.Reopen ? reader.Definition(DefinitionTypes.Area, "area") : null;
            if (reader.Problem is string problem)
            {
                context.Dropped(at, problem);
                return null;
            }

            return new OwedTime(owed, way, Within: within, Event: evt, Area: area, Separate: separate);
        }

        if (way == Passing.Steps)
        {
            decimal? wait = json.TryGetProperty("wait_game_ms", out JsonElement waitGame) && waitGame.ValueKind == JsonValueKind.Number && waitGame.TryGetDecimal(out decimal asked) ? asked : null;
            return new OwedTime(owed, way, Within: within, Steps: new OwedSteps(interruptible, wait));
        }

        if (way != Passing.Jump)
        {
            return new OwedTime(owed, way, Within: within);
        }

        if (json.TryGetProperty("from_ms", out JsonElement from) && from.ValueKind == JsonValueKind.Number && from.TryGetInt64(out long fromMs) && fromMs >= 0
            && json.TryGetProperty("from_game_ms", out JsonElement fromGame) && fromGame.ValueKind == JsonValueKind.Number && fromGame.TryGetInt64(out long fromGameMs) && fromGameMs >= 0
            && json.TryGetProperty("total_game_ms", out JsonElement total) && total.ValueKind == JsonValueKind.Number && total.TryGetInt64(out long totalMs) && totalMs > 0
            && json.TryGetProperty("reason", out JsonElement reason) && reason.ValueKind == JsonValueKind.String
            && json.TryGetProperty("report", out JsonElement report) && report.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            Activity? activity = json.TryGetProperty("activity", out JsonElement saved) ? Activity.Read(saved, $"{at}.activity", context) : null;
            return new OwedTime(owed, way, new OwedJump(fromMs, fromGameMs, totalMs, reason.GetString()!, report.GetBoolean(), interruptible, activity), within);
        }

        context.Error(at, "An owed jump needs from_ms, from_game_ms, total_game_ms, reason and report.");
        return null;
    }
}

/// <summary>How time passes: in clock steps, in clock steps between the turns of turn-based pacing, along the calendar only, or as one jump.</summary>
internal enum Passing
{
    Steps,
    Turns,
    Calendar,
    Jump,

    /// <summary>No time of its own: what is left of a command once the activity it began has ended.</summary>
    Command,

    /// <summary>As an activity that has not begun.</summary>
    Activity,

    /// <summary>No time of its own: an event that comes after an activity.</summary>
    Event,

    /// <summary>No time of its own: a conversation or prompt that is open again after an activity begun from it.</summary>
    Reopen,

    /// <summary>As a fight's turn plays out. The fight keeps how much is left (<see cref="Combat.CombatRunner.OwedMs"/>).</summary>
    Fight,
}

/// <summary>What an advance in clock steps is for.</summary>
/// <param name="Interruptible">Whether it stops where something asks for the player: a host's frames and <c>wait</c> do, an action's own time doesn't.</param>
/// <param name="WaitGameMs">For <c>wait</c>, how much calendar time it asked for, to report where it stopped.</param>
internal sealed record OwedSteps(bool Interruptible, decimal? WaitGameMs = null);

/// <summary>
/// What follows a command once its handler, and any activity it began, is done: queued events, the
/// exploration pass, and the time a stepped or Superhot area gives it.
/// </summary>
internal sealed class CommandRest(string text, bool explored, bool costsTime)
{
    internal static readonly string[] Fields = ["command", "explored", "costs_time", "refused", "turned", "passed"];

    public string Text => text;

    /// <summary>Whether the party was free to explore when the command came.</summary>
    public bool Explored => explored;

    public bool CostsTime => costsTime;

    /// <summary>Whether the command itself refused something.</summary>
    public bool Refused { get; set; }

    /// <summary>Whether it took its exploration turn.</summary>
    public bool Turned { get; set; }

    /// <summary>Whether <c>exploration.pass</c> has been raised for it.</summary>
    public bool Passed { get; set; }

    public void Write(Utf8JsonWriter writer)
    {
        writer.WriteString("command", Text);
        writer.WriteBoolean("explored", Explored);
        writer.WriteBoolean("costs_time", CostsTime);
        writer.WriteBoolean("refused", Refused);
        writer.WriteBoolean("turned", Turned);
        writer.WriteBoolean("passed", Passed);
    }

    public static CommandRest? Read(JsonElement json)
    {
        bool Flag(string name) => json.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.True;
        return json.TryGetProperty("command", out JsonElement command) && command.ValueKind == JsonValueKind.String
            ? new CommandRest(command.GetString()!, Flag("explored"), Flag("costs_time")) { Refused = Flag("refused"), Turned = Flag("turned"), Passed = Flag("passed") }
            : null;
    }
}

/// <summary>What a stopped advance was made inside of.</summary>
internal enum OwedWithin
{
    Nothing,

    /// <summary>Another advance, made by something that came due during it.</summary>
    Advance,

    /// <summary>A fight's turn playing out, made by something that came due during it.</summary>
    Fight,
}

/// <summary>A whole clock jump, as it reports itself when it arrives.</summary>
/// <param name="Interruptible">Whether it stops where something asks for the player.</param>
/// <param name="Activity">What the time is spent on, which ends when the jump does.</param>
internal sealed record OwedJump(long FromMs, long FromGameMs, long DeltaGameMs, string Reason, bool EmitFact, bool Interruptible = false, Activity? Activity = null);

/// <summary>A campaign's unified time: calendar milliseconds, fictional days, exploration steps, fixed-step game clock, and dated history.</summary>
public sealed class CampaignTime
{
    /// <summary>Fictional campaign time in days, unified with <see cref="GameMs"/> when a calendar is active.</summary>
    public decimal Days { get; set; }

    /// <summary>Total exploration steps taken across areas, used for step-duration conditions and wandering checks.</summary>
    public long Steps { get; set; }

    /// <summary>Total exploration action turns taken (incremented once per successful world-mutating player action or pass).</summary>
    public long Turns { get; set; }

    /// <summary>Total top-level exploration command-loop passes (including look, blocked moves, refusals, no-ops, and submenu returns).</summary>
    public long Passes { get; set; }

    /// <summary>Total elapsed game milliseconds since campaign start (unified across real-time steps and discrete clock jumps).</summary>
    public long GameMs { get; set; }

    /// <summary>The fraction of a calendar millisecond retained across scaled clock advances.</summary>
    public decimal GameFractionMs { get; set; }

    /// <summary>Highest periodic boundary tick index fired so far (for <c>calendar.periodic_tick_minutes</c>).</summary>
    public long LastPeriodicTick { get; set; }

    /// <summary>Timestamped campaign history/journal entries recorded during play.</summary>
    public List<DatedHistoryEntry> History { get; } = [];

    /// <summary>The fixed-step game clock: steps run so far, discrete jumps, and the time toward the next step.</summary>
    public KernelClock Clock { get; set; } = new(KernelClock.DefaultStepMs);

    /// <summary>
    /// The time that a failed wake kept from passing, which passes once the host has dealt with the wake
    /// (<see cref="CampaignRunner.TimeStopped"/>): an advance made on the way comes before the one it was made in.
    /// After a pause for too much work it is what <see cref="CampaignRunner.ContinuePassing"/> goes on with.
    /// </summary>
    internal List<OwedTime> Owed { get; } = [];

    /// <summary>Whether the player had paused the clock when time stopped with some <see cref="Owed"/>, which goes on as it was.</summary>
    internal bool OwedPaused { get; set; }

    /// <summary>The inputs held then.</summary>
    internal List<string> OwedHeld { get; set; } = [];

    /// <summary>Superhot mode, where the player has chosen otherwise than the area.</summary>
    internal bool? Superhot { get; set; }

    /// <summary>What has asked for the player and isn't answered yet, first come first.</summary>
    internal List<Interruption> Interruptions { get; } = [];

    /// <summary>How many times something has asked for the player; each request rolls the dice of its number.</summary>
    internal long InterruptionsAsked { get; set; }

    /// <summary>The journey or lesson that an interruption cut short, or null.</summary>
    internal SuspendedActivity? Suspended { get; set; }

    /// <summary>
    /// The clock a save read, in milliseconds, until the save knows the
    /// campaign's step and restores <see cref="Clock"/> from it
    /// (<see cref="ClockDomain.Restore"/>).
    /// </summary>
    internal (long ElapsedMs, int RemainderMs, long JumpMs)? Saved { get; set; }
}

/// <summary>
/// Unified campaign time, ruleset <c>calendar</c> definitions, discrete clock jumps,
/// periodic boundary ticks, dated journal history, and the <c>clock</c> save section &amp; projection slice.
/// </summary>
public sealed class ClockDomain : ITalesDomain
{
    private static readonly ClockSection Section = new();

    /// <summary>Shared schema for <c>opening_hours</c> on events, services, doors, and residences.</summary>
    public static readonly ObjectKind OpeningHoursFieldKind = new(
    [
        new("open", new NumberKind(), true, "Opening hour of day (e.g. 6 or 8.5)."),
        new("close", new NumberKind(), true, "Closing hour of day (e.g. 21; may be less than open for overnight hours)."),
        new("closed_days", new ListKind(new TextKind()), false, "Optional weekday names when closed all day (e.g. [\"Sunday\"])."),
        new("closed_text", new TextKind(), false, "Optional custom refusal message when accessed outside opening hours."),
        new("closed_event", new ReferenceKind("event"), false, "Optional event run instead of a plain refusal when accessed outside opening hours."),
    ]);

    /// <summary>The <c>calendar</c> ruleset definition type.</summary>
    public static DefinitionType CalendarType { get; } = new(
        "calendar",
        "Declares the ruleset's unified game calendar: real-to-game time scale, minutes/hours/days/months/years, daylight sunrise/sunset window (feeding SceneLights sun arcs), starting date/time, and optional periodic boundary tick interval.",
        [
            new("time_scale", new NumberKind(), false, "Game seconds elapsed per real second during live play (default 1; e.g. 60 means 1 real second = 1 game minute)."),
            new("minutes_per_hour", new IntegerKind(), false, "Minutes per game hour (default 60)."),
            new("hours_per_day", new IntegerKind(), false, "Hours per game day (default 24)."),
            new("days_per_month", new IntegerKind(), false, "Days per game month (default 28)."),
            new("months", new ListKind(new TextKind()), false, "Ordered month names (defaults to January..December)."),
            new("weekdays", new ListKind(new TextKind()), false, "Ordered weekday names (defaults to Monday..Sunday)."),
            new("daylight", new ObjectKind(
            [
                new("sunrise", new NumberKind(), true, "Hour of day when the sun rises (e.g. 6)."),
                new("sunset", new NumberKind(), true, "Hour of day when the sun sets (e.g. 20)."),
            ]), false, "Daylight window used by campaign.is_day and SceneLights sun elevation arcs (default 6..18)."),
            new("start", new ObjectKind(
            [
                new("year", new IntegerKind(), false, "Starting calendar year (default 1)."),
                new("month", new IntegerKind(), false, "Starting month 1..months.length (default 1)."),
                new("day", new IntegerKind(), false, "Starting day of month 1..days_per_month (default 1)."),
                new("hour", new IntegerKind(), false, "Starting hour 0..hours_per_day-1 (default 9)."),
                new("minute", new IntegerKind(), false, "Starting minute 0..minutes_per_hour-1 (default 0)."),
            ]), false, "Starting date and time when a new campaign begins."),
            new("periodic_tick_minutes", new NumberKind(), false, "Optional periodic boundary interval in game minutes (e.g. 5). Fires clock.periodic at each boundary, in live play and in clock jumps."),
        ],
        """{ "type": "calendar", "id": "enroth", "time_scale": 60, "minutes_per_hour": 60, "hours_per_day": 24, "days_per_month": 28, "daylight": { "sunrise": 6, "sunset": 20 }, "start": { "year": 1168, "month": 1, "day": 1, "hour": 9, "minute": 0 }, "periodic_tick_minutes": 5 }""");

    /// <summary>Script operation <c>{ "op": "advance_time", "minutes"?: n, "hours"?: n, "days"?: n, "reason"?: text }</c>.</summary>
    public static DefinitionType AdvanceTimeOp { get; } = new(
        "advance_time",
        "Jumps the unified game clock forward by minutes, hours, and/or days, notifying all clock-observing domains, timers, buff expiries, and periodic boundaries without running per-step loops.",
        [
            new("minutes", new NumberKind(), false, "Game minutes to jump forward."),
            new("hours", new NumberKind(), false, "Game hours to jump forward."),
            new("days", new NumberKind(), false, "Game days to jump forward."),
            new("reason", new TextKind(), false, "Optional reason recorded in clock_jumped and clock.jumped (default \"script\")."),
        ],
        """{ "op": "advance_time", "hours": 8, "reason": "rest" }""");

    /// <summary>Script operation <c>{ "op": "record_history", "text": "...", "category"?: "...", "title"?: "..." }</c>.</summary>
    public static DefinitionType RecordHistoryOp { get; } = new(
        "record_history",
        "Appends a dated entry stamped with the current calendar date/time to the campaign's persistent history log.",
        [
            new("text", new TextKind(), true, "The journal/history entry text."),
            new("category", new TextKind(), false, "Optional category label (default \"history\")."),
            new("title", new TextKind(), false, "Optional short heading."),
        ],
        """{ "op": "record_history", "category": "milestone", "title": "Dragon Slain", "text": "The party defeated the red wyrm of Emerald Isle." }""");

    /// <summary>Script operation <c>{ "op": "advance_turn", "action"?: "custom", "cost"?: 1 }</c>.</summary>
    public static DefinitionType AdvanceTurnOp { get; } = new(
        "advance_turn",
        "Explicitly advances the persisted exploration action-turn counter by cost (default 1), runs per-turn condition/item upkeep and the turns of the people on a per_action map, and raises turn.after once (guarded against re-entrancy inside turn.after).",
        [
            new("action", new TextKind(), false, "Optional action category recorded on turn.after (default \"script\")."),
            new("cost", new IntegerKind(), false, "Positive number of turns to advance (default 1)."),
        ],
        """{ "op": "advance_turn", "action": "board_resolve", "cost": 1 }""");

    public string Id => "clock";

    public string Description => "Unified campaign time: ruleset calendar, fictional days, exploration steps, fixed-step clock, discrete jumps, periodic boundaries, and dated history.";

    /// <summary>The campaign's time in <paramref name="state"/>, or null when the module set leaves this domain out.</summary>
    public static CampaignTime? Find(DomainState state) => state.Find(Section);

    public void Register(DomainRegistration domain)
    {
        domain.DefinitionType(CalendarType);
        domain.SetCheck("calendar", CheckCalendar);
        domain.StateSection(Section);
        domain.ClockWork(new ClockWork("calendar.periodic", ClockPhase.Events,
            context => CampaignContext.Of(context).Runner.NextPeriodicClockWork(),
            context => CampaignContext.Of(context).Runner.RunPeriodicClockWork(CampaignContext.Of(context))));
        domain.EventPoint(RpgHooks.ClockJumped);
        domain.EventPoint(RpgHooks.ClockPeriodic);
        domain.ScriptOperation(new ScriptOperation(AdvanceTimeOp, ApplyAdvanceTime));
        domain.ScriptOperation(new ScriptOperation(RecordHistoryOp, ApplyRecordHistory));
        domain.ScriptOperation(new ScriptOperation(AdvanceTurnOp, ApplyAdvanceTurn));
        domain.Command(new PassCommand());
        ActivityCommands.Register(domain);
        const string historyEntryType = "{ game_ms: number; date: string; category: string; title?: string; text: string }";
        const string calendarSliceType = "{ elapsed_ms: number; game_ms: number; days: number; steps: number; turns: number; paused: boolean; has_calendar: boolean; year: number; month: number; month_name: string; day: number; weekday: string; hour: number; minute: number; hour_of_day: number; is_daylight: boolean; time: string; date: string; formatted: string; history: Array<" + historyEntryType + "> }";
        domain.ProjectionSlice(new ProjectionSlice("calendar", Project, calendarSliceType));
        domain.Fact("clock_jumped", "The unified game clock jumped discretely (rest, wait, travel, training, or advance_time).");
        domain.Fact("clock_periodic", "The calendar reached a periodic boundary (periodic_tick_minutes).");
        domain.Fact("history_entry", "A dated entry was recorded in the campaign journal/history log.");
    }

    private static void CheckCalendar(IDefinitionLookup definitions, Action<ModuleDiagnostic> report)
    {
        RuleSet rules = CampaignContext.RulesOf(definitions);
        List<Definition> calendars = rules.OfType(CalendarType).ToList();
        rules.Calendar = calendars.FirstOrDefault();

        void Error(Definition def, string rule, string path, string message)
        {
            (string module, string file, string jsonPath) = def.DiagnosticLocation(path);
            report(new ModuleDiagnostic(rule, message, module, file, jsonPath));
        }

        foreach (Definition extra in calendars.Skip(1))
        {
            Error(extra, "calendar.duplicate", "$.id", $"A module set has at most one calendar; {calendars[0].QualifiedId} already defines it. Patch that one instead.");
        }

        if (rules.Calendar is not Definition calendar)
        {
            return;
        }

        JsonElement json = calendar.Json;
        if (json.TryGetProperty("time_scale", out JsonElement ts) && ts.GetDouble() <= 0)
        {
            Error(calendar, "calendar.time-scale", "$.time_scale", "calendar.time_scale must be greater than 0.");
        }

        int minutesPerHour = json.TryGetProperty("minutes_per_hour", out JsonElement mph) ? mph.GetInt32() : 60;
        if (minutesPerHour < 1)
        {
            Error(calendar, "calendar.minutes-per-hour", "$.minutes_per_hour", "calendar.minutes_per_hour must be at least 1.");
        }

        int hoursPerDay = json.TryGetProperty("hours_per_day", out JsonElement hpd) ? hpd.GetInt32() : 24;
        if (hoursPerDay < 1)
        {
            Error(calendar, "calendar.hours-per-day", "$.hours_per_day", "calendar.hours_per_day must be at least 1.");
        }

        int daysPerMonth = json.TryGetProperty("days_per_month", out JsonElement dpm) ? dpm.GetInt32() : 28;
        if (daysPerMonth < 1)
        {
            Error(calendar, "calendar.days-per-month", "$.days_per_month", "calendar.days_per_month must be at least 1.");
        }

        int monthCount = json.TryGetProperty("months", out JsonElement monthsEl) ? monthsEl.GetArrayLength() : 12;
        if (json.TryGetProperty("months", out _) && monthCount == 0)
        {
            Error(calendar, "calendar.months", "$.months", "calendar.months must contain at least one month name.");
        }

        if (json.TryGetProperty("weekdays", out JsonElement wdEl) && wdEl.GetArrayLength() == 0)
        {
            Error(calendar, "calendar.weekdays", "$.weekdays", "calendar.weekdays must contain at least one weekday name when specified.");
        }

        if (json.TryGetProperty("daylight", out JsonElement daylight))
        {
            double sunrise = daylight.GetProperty("sunrise").GetDouble();
            double sunset = daylight.GetProperty("sunset").GetDouble();
            if (sunrise < 0 || sunrise > hoursPerDay)
            {
                Error(calendar, "calendar.daylight", "$.daylight.sunrise", $"calendar.daylight.sunrise must be between 0 and {hoursPerDay}.");
            }

            if (sunset < 0 || sunset > hoursPerDay || Math.Abs(sunset - sunrise) < 1e-6)
            {
                Error(calendar, "calendar.daylight", "$.daylight.sunset", $"calendar.daylight.sunset must be between 0 and {hoursPerDay} and distinct from sunrise.");
            }
        }

        if (json.TryGetProperty("start", out JsonElement start))
        {
            if (start.TryGetProperty("month", out JsonElement sm) && (sm.GetInt32() < 1 || sm.GetInt32() > Math.Max(1, monthCount)))
            {
                Error(calendar, "calendar.start", "$.start.month", $"calendar.start.month must be between 1 and {Math.Max(1, monthCount)}.");
            }

            if (start.TryGetProperty("day", out JsonElement sd) && (sd.GetInt32() < 1 || sd.GetInt32() > Math.Max(1, daysPerMonth)))
            {
                Error(calendar, "calendar.start", "$.start.day", $"calendar.start.day must be between 1 and {Math.Max(1, daysPerMonth)}.");
            }

            if (start.TryGetProperty("hour", out JsonElement sh) && (sh.GetInt32() < 0 || sh.GetInt32() >= Math.Max(1, hoursPerDay)))
            {
                Error(calendar, "calendar.start", "$.start.hour", $"calendar.start.hour must be between 0 and {Math.Max(1, hoursPerDay) - 1}.");
            }

            if (start.TryGetProperty("minute", out JsonElement smin) && (smin.GetInt32() < 0 || smin.GetInt32() >= Math.Max(1, minutesPerHour)))
            {
                Error(calendar, "calendar.start", "$.start.minute", $"calendar.start.minute must be between 0 and {Math.Max(1, minutesPerHour) - 1}.");
            }
        }

        if (json.TryGetProperty("periodic_tick_minutes", out JsonElement pt) && pt.GetDouble() < 0)
        {
            Error(calendar, "calendar.periodic", "$.periodic_tick_minutes", "calendar.periodic_tick_minutes must be nonnegative.");
        }
    }

    private static void ApplyAdvanceTime(DomainContext context, JsonElement json)
    {
        SharedOperation operation = SharedOperation.FromScript(context, json);
        SharedOperation.Refused(AdvanceTimeBy(operation, out long gameMs));
        if (gameMs > 0)
        {
            string reason = json.OptionalText("reason") is { } given && !string.IsNullOrWhiteSpace(given) ? given : "script";
            operation.Campaign.Runner.JumpTime(gameMs, reason, operation.Campaign.Dice, operation.Campaign.FactSink, emitFact: true);
        }
    }

    /// <summary>How far an <c>advance_time</c> operation moves the clock, in game milliseconds; returns why it was refused, or null.</summary>
    internal static string? AdvanceTimeBy(SharedOperation operation, out long gameMs)
    {
        CalendarConfig calendar = operation.Campaign.Runner.Calendar;
        decimal minutes = operation.Number("minutes");
        decimal hours = operation.Number("hours");
        decimal days = operation.Number("days");
        gameMs = 0;
        if (minutes < 0 || hours < 0 || days < 0)
        {
            return "advance_time can't turn the clock back: minutes, hours and days must be 0 or more.";
        }

        if (operation.Campaign.Runner.TimeRefusal is string refusal)
        {
            return refusal;
        }

        gameMs = checked(
            (long)Math.Round(minutes * calendar.MsPerMinute, MidpointRounding.AwayFromZero)
            + (long)Math.Round(hours * calendar.MsPerHour, MidpointRounding.AwayFromZero)
            + calendar.DaysToGameMs(days));
        return null;
    }

    private static void ApplyRecordHistory(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        if (!json.TryGetProperty("text", out JsonElement textEl) || textEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(textEl.GetString()))
        {
            throw new ScriptValueException("record_history needs text");
        }

        string category = json.TryGetProperty("category", out JsonElement catEl) && catEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(catEl.GetString())
            ? catEl.GetString()!
            : "history";
        string? title = json.TryGetProperty("title", out JsonElement titleEl) && titleEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(titleEl.GetString())
            ? titleEl.GetString()
            : null;
        campaign.Runner.RecordHistory(textEl.GetString()!, category, title, campaign.FactSink);
    }

    private static void ApplyAdvanceTurn(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        int cost = json.TryGetProperty("cost", out JsonElement costEl) && costEl.ValueKind == JsonValueKind.Number
            ? costEl.GetInt32()
            : 1;
        if (cost < 1)
        {
            throw new ScriptValueException("advance_turn cost must be a positive integer");
        }

        string action = json.TryGetProperty("action", out JsonElement actEl) && actEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(actEl.GetString())
            ? actEl.GetString()!
            : "script";
        campaign.Runner.AdvanceExplorationTurn("advance_turn", action, cost, campaign.Dice, campaign.FactSink);
    }

    private sealed class PassCommand : Command<int>
    {
        public override string Verb => "pass";

        public override bool Extensible => true;

        public override IReadOnlyList<string> Syntax => ["pass"];

        public override string Description => "Waits in place for one exploration action turn, advancing campaign.turns, running per-turn upkeep, giving the people on the map their turns, and firing turn.after.";

        public override bool CostsTime(IReadOnlyList<string> words) => true;

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out int payload)
        {
            payload = 1;
            if (words.Count != 1 || !words[0].Equals("pass", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // In tactical areas, TacticsCommands's pass command owns turn-based tactical turn passing.
            CampaignContext campaign = CampaignContext.Of(context);
            return Tactics.TacticsArea.Find(campaign.Rules, campaign.Campaign.Area.QualifiedId) is null;
        }

        public override void Run(DomainContext context, int payload)
        {
            context.Emit(new RustyTales.Kernel.Facts.TextFact("You pass a turn."));
        }
    }

    private static JsonNode? Project(DomainContext context)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        CampaignState state = campaign.Campaign;
        CalendarConfig config = campaign.Runner.Calendar;
        CalendarDate now = campaign.Runner.CurrentDate;
        JsonArray history = [];
        foreach (DatedHistoryEntry entry in state.Time.History)
        {
            JsonObject item = new()
            {
                ["game_ms"] = entry.GameMs,
                ["date"] = entry.Date,
                ["category"] = entry.Category,
                ["text"] = entry.Text,
            };
            if (!string.IsNullOrEmpty(entry.Title))
            {
                item["title"] = entry.Title;
            }

            history.Add((JsonNode?)item);
        }

        return new JsonObject
        {
            ["elapsed_ms"] = state.Clock.PresentMs,
            ["game_ms"] = state.Time.GameMs,
            ["days"] = state.ElapsedDays,
            ["steps"] = state.ElapsedSteps,
            ["turns"] = state.ElapsedTurns,
            ["paused"] = campaign.Runner.Paused,
            ["has_calendar"] = config.Declared,
            ["year"] = now.Year,
            ["month"] = now.Month,
            ["month_name"] = now.MonthName,
            ["day"] = now.Day,
            ["weekday"] = now.WeekdayName,
            ["hour"] = now.Hour,
            ["minute"] = now.Minute,
            ["hour_of_day"] = now.HourOfDay,
            ["is_daylight"] = now.IsDaylight,
            ["time"] = now.FormattedTime,
            ["date"] = now.FormattedDate,
            ["formatted"] = now.Formatted,
            ["history"] = history,
        };
    }

    /// <summary>
    /// Builds the clock with the campaign's <paramref name="stepMs"/> and puts it
    /// where the save left it; <paramref name="error"/> takes a path under the
    /// section's state when the saved time isn't whole steps of it.
    /// </summary>
    internal static void Restore(CampaignTime time, int stepMs, Action<string, string> error)
    {
        time.Clock = new KernelClock(stepMs);
        if (time.Saved is not (long elapsedMs, int remainderMs, long jumpMs))
        {
            return;
        }

        time.Saved = null;
        long stepElapsed = elapsedMs - jumpMs;
        if (stepElapsed < 0 || stepElapsed % stepMs != 0)
        {
            error("elapsed_ms", $"elapsed_ms minus jump_ms must be a nonnegative whole number of the campaign's {stepMs} ms clock steps.");
        }
        else if (remainderMs >= stepMs)
        {
            error("remainder_ms", $"remainder_ms must be a whole number of milliseconds from 0 to {stepMs - 1}, under one {stepMs} ms clock step.");
        }
        else
        {
            time.Clock.Restore(stepElapsed / stepMs, remainderMs, jumpMs);
        }
    }

    /// <summary>The clock section stores elapsed time, the fixed-step remainder, timeline origin, fractional calendar time and history.</summary>
    private sealed class ClockSection : StateSection<CampaignTime>
    {
        private static readonly string[] Fields = ["days", "steps", "turns", "passes", "elapsed_ms", "remainder_ms", "jump_ms", "game_ms", "game_fraction_ms", "last_periodic_tick", "owed", "owed_paused", "owed_held", "superhot", "interruptions", "interruptions_asked", "suspended", "history"];

        private static void WriteOwed(Utf8JsonWriter writer, string name, List<OwedTime> owed)
        {
            writer.WriteStartArray(name);
            foreach (OwedTime time in owed)
            {
                time.Write(writer);
            }

            writer.WriteEndArray();
        }

        private static void ReadOwed(JsonElement json, string name, string at, List<OwedTime> owed, StateReadContext context)
        {
            if (!json.TryGetProperty(name, out JsonElement list))
            {
                return;
            }

            if (list.ValueKind != JsonValueKind.Array)
            {
                context.Error(at, $"{name} must be an array of what time still has to do.");
                return;
            }

            int index = 0;
            foreach (JsonElement entry in list.EnumerateArray())
            {
                if (OwedTime.Read(entry, $"{at}[{index++}]", context) is OwedTime time)
                {
                    owed.Add(time);
                }
            }
        }

        public override string Id => "clock";

        public override int Version => 5;

        public override CampaignTime Create() => new();

        public override void Write(Utf8JsonWriter writer, CampaignTime state)
        {
            writer.WriteNumber("days", state.Days);
            if (state.Steps > 0)
            {
                writer.WriteNumber("steps", state.Steps);
            }

            if (state.Turns > 0)
            {
                writer.WriteNumber("turns", state.Turns);
            }

            if (state.Passes > 0)
            {
                writer.WriteNumber("passes", state.Passes);
            }

            if (state.Clock.Step > 0 || state.Clock.RemainderMs > 0 || state.Clock.JumpMs > 0)
            {
                writer.WriteNumber("elapsed_ms", state.Clock.ElapsedMs);
                writer.WriteNumber("remainder_ms", state.Clock.RemainderMs);
                if (state.Clock.JumpMs > 0)
                {
                    writer.WriteNumber("jump_ms", state.Clock.JumpMs);
                }
            }

            if (state.GameMs > 0)
            {
                writer.WriteNumber("game_ms", state.GameMs);
            }

            if (state.GameFractionMs != 0m)
            {
                writer.WriteNumber("game_fraction_ms", state.GameFractionMs);
            }

            if (state.LastPeriodicTick > 0)
            {
                writer.WriteNumber("last_periodic_tick", state.LastPeriodicTick);
            }

            if (state.Owed.Count > 0)
            {
                WriteOwed(writer, "owed", state.Owed);
                if (state.OwedPaused)
                {
                    writer.WriteBoolean("owed_paused", true);
                }

                if (state.OwedHeld.Count > 0)
                {
                    writer.WriteStartArray("owed_held");
                    foreach (string input in state.OwedHeld)
                    {
                        writer.WriteStringValue(input);
                    }

                    writer.WriteEndArray();
                }
            }

            if (state.Superhot is bool superhot)
            {
                writer.WriteBoolean("superhot", superhot);
            }

            if (state.Interruptions.Count > 0)
            {
                writer.WriteStartArray("interruptions");
                foreach (Interruption interruption in state.Interruptions)
                {
                    writer.WriteStartObject();
                    writer.WriteString("reason", interruption.Reason);
                    writer.WriteNumber("number", interruption.Number);
                    if (interruption.Told)
                    {
                        writer.WriteBoolean("told", true);
                    }

                    ActivityReader.WriteDefinition(writer, "event", interruption.Event);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            if (state.InterruptionsAsked > 0)
            {
                writer.WriteNumber("interruptions_asked", state.InterruptionsAsked);
            }

            if (state.Suspended is SuspendedActivity suspended)
            {
                writer.WriteStartObject("suspended");
                writer.WriteNumber("left_ms", suspended.LeftGameMs / 1.0000000000000000000000000000m);
                writer.WriteString("area", suspended.Area.QualifiedId);
                writer.WritePropertyName("activity");
                suspended.Activity.Write(writer);
                if (suspended.Later.Count > 0)
                {
                    WriteOwed(writer, "later", suspended.Later);
                }

                writer.WriteEndObject();
            }

            if (state.History.Count > 0)
            {
                writer.WriteStartArray("history");
                foreach (DatedHistoryEntry entry in state.History)
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("game_ms", entry.GameMs);
                    writer.WriteString("date", entry.Date);
                    writer.WriteString("category", entry.Category);
                    if (!string.IsNullOrEmpty(entry.Title))
                    {
                        writer.WriteString("title", entry.Title);
                    }

                    writer.WriteString("text", entry.Text);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }
        }

        private static void ReadInterruptions(JsonElement json, CampaignTime time, StateReadContext context)
        {
            if (json.ValueKind != JsonValueKind.Array)
            {
                context.Error("$.interruptions", "interruptions must be an array of { \"reason\", \"number\", \"event\"?, \"told\"? }.");
                return;
            }

            int index = 0;
            foreach (JsonElement entry in json.EnumerateArray())
            {
                ActivityReader reader = new(entry, $"$.interruptions[{index}]", context);
                Interruption interruption = new(
                    reader.Text("reason"),
                    reader.Has("event") ? reader.Definition(DefinitionTypes.Event, "event") : null,
                    (long)reader.Number("number")) { Told = reader.Has("told") && reader.Flag("told") };
                if (reader.Problem is string problem)
                {
                    context.Dropped($"$.interruptions[{index}]", problem);
                }
                else
                {
                    time.Interruptions.Add(interruption);
                }

                index++;
            }
        }

        public override CampaignTime Read(JsonElement json, StateReadContext context)
        {
            CampaignTime time = new();
            if (json.ValueKind != JsonValueKind.Object)
            {
                context.Error("$", "The clock state must be an object { \"days\", \"steps\"?, \"elapsed_ms\"?, \"remainder_ms\"?, \"jump_ms\"?, \"game_ms\"?, \"last_periodic_tick\"?, \"history\"? }.");
                return time;
            }

            foreach (JsonProperty property in json.EnumerateObject().Where(property => !Fields.Contains(property.Name)))
            {
                context.Error($"$.{property.Name}", $"'{property.Name}' is not a clock field. Fields: {string.Join(", ", Fields)}.");
            }

            if (!json.TryGetProperty("days", out JsonElement days) || days.ValueKind != JsonValueKind.Number || !days.TryGetDecimal(out decimal elapsedDays) || elapsedDays < 0)
            {
                context.Error("$.days", "days must be a nonnegative number of fictional campaign days.");
            }
            else
            {
                time.Days = elapsedDays;
            }

            if (json.TryGetProperty("steps", out JsonElement steps))
            {
                if (steps.ValueKind != JsonValueKind.Number || !steps.TryGetInt64(out long elapsedSteps) || elapsedSteps < 0)
                {
                    context.Error("$.steps", "steps must be a nonnegative whole number of exploration steps.");
                }
                else
                {
                    time.Steps = elapsedSteps;
                }
            }

            if (json.TryGetProperty("turns", out JsonElement turns))
            {
                if (turns.ValueKind != JsonValueKind.Number || !turns.TryGetInt64(out long elapsedTurns) || elapsedTurns < 0)
                {
                    context.Error("$.turns", "turns must be a nonnegative whole number of exploration action turns.");
                }
                else
                {
                    time.Turns = elapsedTurns;
                }
            }

            if (json.TryGetProperty("passes", out JsonElement passes))
            {
                if (passes.ValueKind != JsonValueKind.Number || !passes.TryGetInt64(out long elapsedPasses) || elapsedPasses < 0)
                {
                    context.Error("$.passes", "passes must be a nonnegative whole number of exploration passes.");
                }
                else
                {
                    time.Passes = elapsedPasses;
                }
            }

            if (json.TryGetProperty("game_ms", out JsonElement gameMsEl))
            {
                if (gameMsEl.ValueKind != JsonValueKind.Number || !gameMsEl.TryGetInt64(out long gameMs) || gameMs < 0)
                {
                    context.Error("$.game_ms", "game_ms must be a nonnegative whole number of elapsed game milliseconds.");
                }
                else
                {
                    time.GameMs = gameMs;
                }
            }
            else if (time.Days > 0)
            {
                time.GameMs = CalendarConfig.Default.DaysToGameMs(time.Days);
            }

            if (json.TryGetProperty("game_fraction_ms", out JsonElement fractionEl))
            {
                if (fractionEl.ValueKind != JsonValueKind.Number || !fractionEl.TryGetDecimal(out decimal fraction) || fraction < 0m || fraction >= 1m)
                {
                    context.Error("$.game_fraction_ms", "game_fraction_ms must be a number from zero up to, but not including, one.");
                }
                else
                {
                    time.GameFractionMs = fraction;
                }
            }

            if (json.TryGetProperty("last_periodic_tick", out JsonElement lptEl))
            {
                if (lptEl.ValueKind != JsonValueKind.Number || !lptEl.TryGetInt64(out long lpt) || lpt < 0)
                {
                    context.Error("$.last_periodic_tick", "last_periodic_tick must be a nonnegative integer.");
                }
                else
                {
                    time.LastPeriodicTick = lpt;
                }
            }

            ReadOwed(json, "owed", "$.owed", time.Owed, context);
            time.OwedPaused = ReadFlag("owed_paused") ?? false;
            time.Superhot = ReadFlag("superhot");
            if (json.TryGetProperty("owed_held", out JsonElement heldEl))
            {
                if (heldEl.ValueKind == JsonValueKind.Array && heldEl.EnumerateArray().All(input => input.ValueKind == JsonValueKind.String))
                {
                    time.OwedHeld = [.. heldEl.EnumerateArray().Select(input => input.GetString()!)];
                }
                else
                {
                    context.Error("$.owed_held", "owed_held must be an array of input names.");
                }
            }

            bool? ReadFlag(string name)
            {
                if (!json.TryGetProperty(name, out JsonElement flag))
                {
                    return null;
                }

                if (flag.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    return flag.GetBoolean();
                }

                context.Error($"$.{name}", $"{name} must be true or false.");
                return null;
            }

            if (json.TryGetProperty("interruptions", out JsonElement interruptionsEl))
            {
                ReadInterruptions(interruptionsEl, time, context);
            }

            if (json.TryGetProperty("interruptions_asked", out JsonElement askedEl))
            {
                if (askedEl.ValueKind == JsonValueKind.Number && askedEl.TryGetInt64(out long askedCount) && askedCount >= 0)
                {
                    time.InterruptionsAsked = askedCount;
                }
                else
                {
                    context.Error("$.interruptions_asked", "interruptions_asked must be a whole number from 0.");
                }
            }

            if (json.TryGetProperty("suspended", out JsonElement suspendedEl))
            {
                ActivityReader reader = new(suspendedEl, "$.suspended", context);
                decimal left = reader.Number("left_ms");
                Definition? area = reader.Definition(DefinitionTypes.Area, "area");
                if (reader.Problem is not null || !reader.Has("activity"))
                {
                    context.Dropped("$.suspended", reader.Problem ?? "What was interrupted needs activity.");
                }
                else if (Activity.Read(suspendedEl.GetProperty("activity"), "$.suspended.activity", context) is Activity activity)
                {
                    time.Suspended = new SuspendedActivity(activity, left, area!);
                    ReadOwed(suspendedEl, "later", "$.suspended.later", time.Suspended.Later, context);
                }
            }

            if (json.TryGetProperty("history", out JsonElement historyEl))
            {
                if (historyEl.ValueKind != JsonValueKind.Array)
                {
                    context.Error("$.history", "history must be an array of dated history records.");
                }
                else
                {
                    int idx = 0;
                    foreach (JsonElement item in historyEl.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object)
                        {
                            context.Error($"$.history[{idx}]", "each history record must be an object.");
                        }
                        else
                        {
                            long entryGameMs = item.TryGetProperty("game_ms", out JsonElement egm) && egm.TryGetInt64(out long g) ? g : 0;
                            string date = item.TryGetProperty("date", out JsonElement ed) && ed.ValueKind == JsonValueKind.String ? ed.GetString()! : "";
                            string category = item.TryGetProperty("category", out JsonElement ec) && ec.ValueKind == JsonValueKind.String ? ec.GetString()! : "history";
                            string? title = item.TryGetProperty("title", out JsonElement et) && et.ValueKind == JsonValueKind.String ? et.GetString() : null;
                            string text = item.TryGetProperty("text", out JsonElement ex) && ex.ValueKind == JsonValueKind.String ? ex.GetString()! : "";
                            time.History.Add(new DatedHistoryEntry(entryGameMs, date, category, title, text));
                        }

                        idx++;
                    }
                }
            }

            bool hasElapsed = json.TryGetProperty("elapsed_ms", out JsonElement elapsed);
            bool hasRemainder = json.TryGetProperty("remainder_ms", out JsonElement remainder);
            long jumpMs = 0;
            if (json.TryGetProperty("jump_ms", out JsonElement jumpEl))
            {
                if (jumpEl.ValueKind != JsonValueKind.Number || !jumpEl.TryGetInt64(out jumpMs) || jumpMs < 0)
                {
                    context.Error("$.jump_ms", "jump_ms must be a nonnegative whole number of milliseconds.");
                    return time;
                }
            }

            if (!hasElapsed && !hasRemainder)
            {
                return time;
            }

            if (!hasElapsed || elapsed.ValueKind != JsonValueKind.Number || !elapsed.TryGetInt64(out long elapsedMs) || elapsedMs < 0)
            {
                context.Error("$.elapsed_ms", "elapsed_ms must be a nonnegative whole number of milliseconds of clock steps run.");
            }
            else if (!hasRemainder || remainder.ValueKind != JsonValueKind.Number || !remainder.TryGetInt32(out int remainderMs) || remainderMs < 0)
            {
                context.Error("$.remainder_ms", "remainder_ms must be a nonnegative whole number of milliseconds toward the next clock step.");
            }
            else
            {
                time.Saved = (elapsedMs, remainderMs, jumpMs);
            }

            return time;
        }
    }
}
