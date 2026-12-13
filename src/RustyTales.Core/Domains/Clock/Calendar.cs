using System.Globalization;
using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;

namespace RustyTales.Core.Domains;

/// <summary>
/// Ruleset calendar configuration parsed from a <c>calendar</c> definition (or the
/// default 24-hour / 60-minute / 28-day standard calendar when none is declared).
/// </summary>
public sealed record CalendarConfig(
    bool Declared,
    double TimeScale,
    int MinutesPerHour,
    int HoursPerDay,
    int DaysPerMonth,
    IReadOnlyList<string> Months,
    IReadOnlyList<string> Weekdays,
    double DaylightSunrise,
    double DaylightSunset,
    int StartYear,
    int StartMonth,
    int StartDay,
    int StartHour,
    int StartMinute,
    double PeriodicTickMinutes)
{
    public static readonly IReadOnlyList<string> DefaultMonths =
    [
        "January", "February", "March", "April", "May", "June",
        "July", "August", "September", "October", "November", "December",
    ];

    public static readonly IReadOnlyList<string> DefaultWeekdays =
    [
        "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday",
    ];

    public static CalendarConfig Default { get; } = new(
        Declared: false,
        TimeScale: 1.0,
        MinutesPerHour: 60,
        HoursPerDay: 24,
        DaysPerMonth: 28,
        Months: DefaultMonths,
        Weekdays: DefaultWeekdays,
        DaylightSunrise: 6.0,
        DaylightSunset: 18.0,
        StartYear: 1,
        StartMonth: 1,
        StartDay: 1,
        StartHour: 9,
        StartMinute: 0,
        PeriodicTickMinutes: 0.0);

    public long MsPerMinute => 60_000L;

    public long MsPerHour => checked(MinutesPerHour * MsPerMinute);

    public long MsPerDay => checked(HoursPerDay * MsPerHour);

    public long PeriodicTickMs => PeriodicTickMinutes > 0 ? Math.Max(1L, (long)Math.Round(PeriodicTickMinutes * MsPerMinute)) : 0L;

    public static CalendarConfig Of(RuleSet rules) => rules.Calendar is Definition def ? Parse(def) : Default;

    public static CalendarConfig Parse(Definition def)
    {
        JsonElement json = def.Json;
        double timeScale = json.TryGetProperty("time_scale", out JsonElement ts) ? ts.GetDouble() : 1.0;
        int minutesPerHour = json.TryGetProperty("minutes_per_hour", out JsonElement mph) ? mph.GetInt32() : 60;
        int hoursPerDay = json.TryGetProperty("hours_per_day", out JsonElement hpd) ? hpd.GetInt32() : 24;
        int daysPerMonth = json.TryGetProperty("days_per_month", out JsonElement dpm) ? dpm.GetInt32() : 28;
        IReadOnlyList<string> months = json.TryGetProperty("months", out JsonElement monthsEl) && monthsEl.GetArrayLength() > 0
            ? monthsEl.EnumerateArray().Select(e => e.GetString()!).ToList()
            : DefaultMonths;
        IReadOnlyList<string> weekdays = json.TryGetProperty("weekdays", out JsonElement wdEl) && wdEl.GetArrayLength() > 0
            ? wdEl.EnumerateArray().Select(e => e.GetString()!).ToList()
            : DefaultWeekdays;
        double sunrise = 6.0;
        double sunset = 18.0;
        if (json.TryGetProperty("daylight", out JsonElement daylight))
        {
            if (daylight.TryGetProperty("sunrise", out JsonElement sr))
            {
                sunrise = sr.GetDouble();
            }

            if (daylight.TryGetProperty("sunset", out JsonElement ss))
            {
                sunset = ss.GetDouble();
            }
        }

        int startYear = 1;
        int startMonth = 1;
        int startDay = 1;
        int startHour = 9;
        int startMinute = 0;
        if (json.TryGetProperty("start", out JsonElement start))
        {
            if (start.TryGetProperty("year", out JsonElement sy))
            {
                startYear = sy.GetInt32();
            }

            if (start.TryGetProperty("month", out JsonElement sm))
            {
                startMonth = sm.GetInt32();
            }

            if (start.TryGetProperty("day", out JsonElement sd))
            {
                startDay = sd.GetInt32();
            }

            if (start.TryGetProperty("hour", out JsonElement sh))
            {
                startHour = sh.GetInt32();
            }

            if (start.TryGetProperty("minute", out JsonElement smin))
            {
                startMinute = smin.GetInt32();
            }
        }

        double periodic = json.TryGetProperty("periodic_tick_minutes", out JsonElement pt) ? pt.GetDouble() : 0.0;
        return new CalendarConfig(
            Declared: true,
            TimeScale: timeScale,
            MinutesPerHour: minutesPerHour,
            HoursPerDay: hoursPerDay,
            DaysPerMonth: daysPerMonth,
            Months: months,
            Weekdays: weekdays,
            DaylightSunrise: sunrise,
            DaylightSunset: sunset,
            StartYear: startYear,
            StartMonth: startMonth,
            StartDay: startDay,
            StartHour: startHour,
            StartMinute: startMinute,
            PeriodicTickMinutes: periodic);
    }

    /// <summary>Converts game milliseconds into simulation milliseconds using <see cref="TimeScale"/>.</summary>
    public long ToSimMs(long deltaGameMs)
    {
        if (deltaGameMs <= 0)
        {
            return 0;
        }

        if (TimeScale <= 0 || Math.Abs(TimeScale - 1.0) < 1e-9)
        {
            return deltaGameMs;
        }

        return Math.Max(1L, (long)Math.Round(deltaGameMs / TimeScale, MidpointRounding.AwayFromZero));
    }

    /// <summary>Converts simulation milliseconds (one real-time step) into game milliseconds using <see cref="TimeScale"/>.</summary>
    public long ToGameMs(long deltaSimMs)
    {
        if (deltaSimMs <= 0)
        {
            return 0;
        }

        if (TimeScale <= 0 || Math.Abs(TimeScale - 1.0) < 1e-9)
        {
            return deltaSimMs;
        }

        return (long)Math.Round(deltaSimMs * TimeScale, MidpointRounding.AwayFromZero);
    }

    /// <summary>Converts fractional campaign days into game milliseconds.</summary>
    public long DaysToGameMs(decimal days)
    {
        if (days <= 0m)
        {
            return 0;
        }

        return (long)Math.Round(days * MsPerDay, MidpointRounding.AwayFromZero);
    }

    /// <summary>Converts elapsed game milliseconds into fractional campaign days.</summary>
    public decimal GameMsToDays(long gameMs) => gameMs / (decimal)MsPerDay;

    /// <summary>Resolves the current calendar date/time from elapsed game milliseconds.</summary>
    public CalendarDate DateAt(long elapsedGameMs)
    {
        long startOffsetMs = checked((((long)StartHour * MinutesPerHour) + StartMinute) * MsPerMinute);
        long totalMs = checked(Math.Max(0L, elapsedGameMs) + startOffsetMs);

        long totalDaysFromStartDate = totalMs / MsPerDay;
        long msInDay = totalMs % MsPerDay;

        int hour = (int)(msInDay / MsPerHour);
        long msInHour = msInDay % MsPerHour;
        int minute = (int)(msInHour / MsPerMinute);
        int second = (int)((msInHour % MsPerMinute) / 1000L);
        decimal hourOfDay = msInDay / (decimal)MsPerHour;

        long startAbsoluteDay = checked((((long)(StartMonth - 1) * DaysPerMonth) + (StartDay - 1)) + totalDaysFromStartDate);
        long daysPerYear = checked((long)Months.Count * DaysPerMonth);
        long yearOffset = startAbsoluteDay / daysPerYear;
        long dayOfYear = startAbsoluteDay % daysPerYear;

        int year = checked(StartYear + (int)yearOffset);
        int monthIndex = (int)(dayOfYear / DaysPerMonth);
        int day = (int)(dayOfYear % DaysPerMonth) + 1;
        int weekday = Weekdays.Count > 0 ? (int)(startAbsoluteDay % Weekdays.Count) : 0;

        string monthName = Months[monthIndex];
        string weekdayName = Weekdays.Count > 0 ? Weekdays[weekday] : "";
        bool isDaylight = DaylightSunrise <= DaylightSunset
            ? (double)hourOfDay >= DaylightSunrise && (double)hourOfDay < DaylightSunset
            : (double)hourOfDay >= DaylightSunrise || (double)hourOfDay < DaylightSunset;

        string formattedTime = string.Create(CultureInfo.InvariantCulture, $"{hour:D2}:{minute:D2}");
        string formattedDate = string.IsNullOrEmpty(weekdayName)
            ? string.Create(CultureInfo.InvariantCulture, $"{monthName} {day}, {year}")
            : string.Create(CultureInfo.InvariantCulture, $"{weekdayName}, {monthName} {day}, {year}");
        string formatted = $"{formattedDate} {formattedTime}";

        return new CalendarDate(
            Year: year,
            Month: monthIndex + 1,
            MonthName: monthName,
            Day: day,
            Weekday: weekday,
            WeekdayName: weekdayName,
            Hour: hour,
            Minute: minute,
            Second: second,
            HourOfDay: hourOfDay,
            IsDaylight: isDaylight,
            ElapsedGameMs: elapsedGameMs,
            ElapsedDays: GameMsToDays(elapsedGameMs),
            FormattedTime: formattedTime,
            FormattedDate: formattedDate,
            Formatted: formatted);
    }
}

/// <summary>One resolved instant on the campaign calendar.</summary>
public sealed record CalendarDate(
    int Year,
    int Month,
    string MonthName,
    int Day,
    int Weekday,
    string WeekdayName,
    int Hour,
    int Minute,
    int Second,
    decimal HourOfDay,
    bool IsDaylight,
    long ElapsedGameMs,
    decimal ElapsedDays,
    string FormattedTime,
    string FormattedDate,
    string Formatted);

/// <summary>
/// Declarative <c>opening_hours</c> schedule evaluated against the campaign calendar for
/// services, doors, and residences. Supports daytime windows (<c>open &lt; close</c>),
/// overnight windows (<c>open &gt; close</c>), and optional <c>closed_days</c>.
/// </summary>
public sealed record OpeningHoursSchedule(
    double OpenHour,
    double CloseHour,
    IReadOnlyList<string> ClosedDays,
    string? ClosedText,
    string? ClosedEventPath)
{
    public static OpeningHoursSchedule? TryRead(JsonElement owner, string pathPrefix = "$")
    {
        if (!owner.TryGetProperty("opening_hours", out JsonElement schedule) || schedule.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        double open = schedule.GetProperty("open").GetDouble();
        double close = schedule.GetProperty("close").GetDouble();
        List<string> closedDays = [];
        if (schedule.TryGetProperty("closed_days", out JsonElement daysEl) && daysEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement day in daysEl.EnumerateArray())
            {
                if (day.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(day.GetString()))
                {
                    closedDays.Add(day.GetString()!);
                }
            }
        }

        string? closedText = schedule.TryGetProperty("closed_text", out JsonElement textEl) && textEl.ValueKind == JsonValueKind.String
            ? textEl.GetString()
            : null;
        string? closedEventPath = schedule.TryGetProperty("closed_event", out JsonElement evtEl) && evtEl.ValueKind == JsonValueKind.String
            ? $"{pathPrefix}.opening_hours.closed_event"
            : null;

        return new OpeningHoursSchedule(open, close, closedDays, closedText, closedEventPath);
    }

    public (bool IsOpen, string? ClosedMessage) Check(CalendarDate now)
    {
        if (ClosedDays.Count > 0
            && !string.IsNullOrEmpty(now.WeekdayName)
            && ClosedDays.Any(d => string.Equals(d, now.WeekdayName, StringComparison.OrdinalIgnoreCase)))
        {
            return (false, ClosedText ?? FormatDefaultClosed(now, closedDay: true));
        }

        double hour = (double)now.HourOfDay;
        bool withinHours = OpenHour <= CloseHour
            ? hour >= OpenHour && hour < CloseHour
            : hour >= OpenHour || hour < CloseHour;
        if (!withinHours)
        {
            return (false, ClosedText ?? FormatDefaultClosed(now, closedDay: false));
        }

        return (true, null);
    }

    private string FormatDefaultClosed(CalendarDate now, bool closedDay)
    {
        string window = $"{FormatHour(OpenHour)}–{FormatHour(CloseHour)}";
        if (closedDay)
        {
            return $"Closed on {now.WeekdayName} (current time: {now.FormattedTime}). Open {window}.";
        }

        return $"Closed right now (current time: {now.FormattedTime}). Open {window}.";
    }

    private static string FormatHour(double hour)
    {
        int whole = (int)Math.Floor(hour);
        int mins = (int)Math.Round((hour - whole) * 60.0);
        if (mins >= 60)
        {
            whole++;
            mins = 0;
        }

        return string.Create(CultureInfo.InvariantCulture, $"{whole:D2}:{mins:D2}");
    }
}

/// <summary>One timestamped entry persisted in the campaign's dated journal/history log.</summary>
public sealed record DatedHistoryEntry(
    long GameMs,
    string Date,
    string Category,
    string? Title,
    string Text);

/// <summary>Emitted when the game clock jumps discretely (rest, multi-hour wait, travel, training).</summary>
public sealed record ClockJumpedFact(string Reason, long DeltaGameMs, decimal DeltaDays, string Date) : PlayFact
{
    public override string Kind => "clock_jumped";

    public override string Describe()
    {
        if (DeltaDays >= 1m)
        {
            return string.Create(CultureInfo.InvariantCulture, $"Time advances ({Reason}: {DeltaDays:0.##} days). Now {Date}.");
        }

        double minutes = DeltaGameMs / 60_000.0;
        if (minutes >= 60.0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"Time advances ({Reason}: {minutes / 60.0:0.##} hours). Now {Date}.");
        }

        return string.Create(CultureInfo.InvariantCulture, $"Time advances ({Reason}: {minutes:0.##} minutes). Now {Date}.");
    }
}

/// <summary>Emitted when one or more calendar periodic boundaries (e.g. 5-minute ticks) are crossed.</summary>
public sealed record ClockPeriodicFact(long PeriodIndex, long PeriodsCrossed, long GameMs, string Date) : PlayFact
{
    public override string Kind => "clock_periodic";

    public override string Describe() =>
        string.Create(CultureInfo.InvariantCulture, $"Periodic tick #{PeriodIndex} ({PeriodsCrossed} crossed) at {Date}.");
}

/// <summary>Emitted when a dated entry is recorded in the campaign history/journal.</summary>
public sealed record HistoryEntryFact(string Date, string Category, string? Title, string Text) : PlayFact
{
    public override string Kind => "history_entry";

    public override string Describe() =>
        string.IsNullOrEmpty(Title) ? $"[{Date}] {Text}" : $"[{Date}] {Title}: {Text}";
}
