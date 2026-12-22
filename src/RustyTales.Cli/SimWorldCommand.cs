using System.Globalization;
using System.Text;
using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Kernel.Scripts;
using RustyTales.Sdk;
using RustyTales.Sdk.Simulations;

namespace RustyTales.Cli;

/// <summary>
/// <c>tales sim world</c>: passes a campaign's time with nobody playing, to see what its distant
/// world does (<see cref="Groups"/>), and to prove that how the time is split makes no difference.
/// </summary>
internal static class SimWorldCommand
{
    public const string Usage =
        "Usage: tales sim world <campaign> [--days <n>] [--party <file>,... | --roster <dir> | --load <save>] [--seed <n>] [--seeds <count>] [--trace] [--until <fact kind | module:name | module:name/group>] [--save <save>] [--check-splits] [--store <dir>] [--modules <dir>]... [--extension <id>]...";

    private const string FailedSave = "failed-wake.json";

    /// <summary>One way of passing the whole time.</summary>
    /// <param name="Pieces">How many equal waits it is split into.</param>
    /// <param name="Reload">Saves and loads the game after each piece.</param>
    /// <param name="StepAround">
    /// Moments to pass in clock steps, as live play does, with jumps between them: thirty days hold
    /// 130 million steps of 20 ms, and what matters is how they meet something that is due.
    /// </param>
    /// <param name="WorkPerTurn">Pauses after this much scheduled work, and saves and loads the game there, even between two wakes at one moment.</param>
    private sealed record Split(string Name, int Pieces, bool Reload = false, IReadOnlyList<long>? StepAround = null, int? WorkPerTurn = null);

    /// <summary>About how often the lane that pauses for work does so, however busy the world is: each pause is also a save and a load.</summary>
    private const int Pauses = 400;

    private const int StepsEachSide = 10;

    private static readonly Split OneJump = new("one jump", 1);

    private sealed record Ran(CampaignState State, CampaignRunner Runner, List<GroupTrace> Wakes, List<PlayFact> Facts, string? Stopped);

    public static int Run(IEnumerable<string> args, Output output, string workingDirectory, DomainRegistry domains)
    {
        (Arguments parsed, string? error) = Arguments.Parse(
            args,
            ["--days", "--party", "--roster", "--load", "--seed", "--seeds", "--until", "--save", "--store", "--modules", "--extension"],
            ["--trace", "--check-splits"]);
        decimal days = 30;
        ulong seed = 1;
        int seeds = 1;
        string? load = parsed.Single("--load");
        string? store = parsed.Single("--store") is string storeText ? Path.GetFullPath(storeText, workingDirectory) : null;
        if (error is null && parsed.Positionals.Count != 1)
        {
            error = Usage;
        }

        if (error is null && parsed.Single("--days") is string daysText && (!decimal.TryParse(daysText, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out days) || days <= 0))
        {
            error = $"--days must be a number of days above 0, but was '{daysText}'.";
        }

        if (error is null && parsed.Single("--seed") is string seedText && !ulong.TryParse(seedText, NumberStyles.None, CultureInfo.InvariantCulture, out seed))
        {
            error = $"--seed must be a whole number from 0 to {ulong.MaxValue}, but was '{seedText}'.";
        }

        if (error is null && parsed.Single("--seeds") is string seedsText && (!int.TryParse(seedsText, NumberStyles.None, CultureInfo.InvariantCulture, out seeds) || seeds < 1))
        {
            error = $"--seeds must be a whole number, 1 or more, but was '{seedsText}'.";
        }

        if (error is null && load is not null && (parsed.Single("--party") ?? parsed.Single("--roster") ?? parsed.Single("--seed") ?? parsed.Single("--seeds")) is not null)
        {
            error = "--load continues a save with its own party and seed, so it takes no --party, --roster, --seed or --seeds.";
        }

        if (error is null && parsed.Has("--check-splits") && (parsed.Single("--until") ?? parsed.Single("--save")) is not null)
        {
            error = "--check-splits compares whole runs, so it takes no --until or --save.";
        }

        if (error is null && seeds > 1 && parsed.Single("--save") is not null)
        {
            error = "--save keeps one run's end, so it takes no --seeds.";
        }

        if (error is null && store is not null)
        {
            error = PlayCommand.SlotError("--load", load) ?? PlayCommand.SlotError("--save", parsed.Single("--save"));
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        List<ModuleDiagnostic> problems = [];
        (byte[] Json, string Location)? save = null;
        if (load is not null && (save = PlayCommand.ReadSave(store, load, workingDirectory, problems)) is null)
        {
            return output.Problems(problems);
        }

        ModuleSet set = ModuleSets.Load(
            Path.GetFullPath(parsed.Positionals[0], workingDirectory),
            parsed.All("--modules").Select(directory => Path.GetFullPath(directory, workingDirectory)).ToList(),
            domains,
            ModuleSets.Extensions(parsed),
            save is { } saved ? SaveFile.Modules(saved.Json) : null);
        if (set.Rules is not RuleSet rules || !set.IsValid)
        {
            return output.ModuleErrors(set);
        }

        try
        {
            int exit = TalesCli.Ok;
            List<object> runs = [];
            for (ulong each = seed; each < seed + (ulong)seeds; each++)
            {
                byte[]? start = save?.Json ?? Started(set, parsed, each, workingDirectory, problems);
                if (start is null)
                {
                    return output.Problems(problems);
                }

                int one = parsed.Has("--check-splits")
                    ? CheckSplits(output, set, start, days, runs)
                    : Watch(output, set, start, days, parsed, store, workingDirectory, runs);
                exit = one == TalesCli.Ok ? exit : one;
            }

            if (output.Json)
            {
                output.WriteJson(new { ok = exit == TalesCli.Ok, days, runs });
            }

            return exit;
        }
        catch (RuleFailure failure)
        {
            return output.Problems([failure.Diagnostic]);
        }
    }

    /// <summary>A new game's save, just after it begins; every run starts from the same bytes.</summary>
    private static byte[]? Started(ModuleSet set, Arguments parsed, ulong seed, string workingDirectory, List<ModuleDiagnostic> problems)
    {
        RuleSet rules = set.Rules!;
        if (PlayCommand.NewGame(rules, set, parsed.Single("--party"), parsed.Single("--roster"), seed, workingDirectory, problems) is not CampaignState state)
        {
            return null;
        }

        CampaignRunner runner = new(rules, state);
        PlayCommand.Headless(rules, runner, () => runner.Begin(DeterministicRandom.Shared));
        return Encoding.UTF8.GetBytes(SaveFile.ToJson(state, set));
    }

    private static CampaignState Loaded(ModuleSet set, byte[] save)
    {
        List<ModuleDiagnostic> problems = [];
        return SaveFile.Read(save, "the run's own save", set, problems, [])
            ?? throw new RuleFailure(problems[0]);
    }

    private static Ran Pass(ModuleSet set, byte[] start, long gameMs, Split split, Func<GroupTrace?, PlayFact?, bool>? until = null)
    {
        RuleSet rules = set.Rules!;
        List<GroupTrace> wakes = [];
        CampaignState state = null!;
        CampaignRunner runner = null!;
        Load(start);
        List<PlayFact> facts = [];
        string? stopped = null;
        long left = gameMs;
        foreach ((long pass, bool steps) in PiecesOf(split, gameMs, StepsEachSide * (long)(state.Clock.StepMs * runner.Calendar.TimeScale), () => state.Time.GameMs))
        {
            left -= pass;
            PlayCommand.Headless(rules, runner, () => runner.PassUnplayed(pass, steps, DeterministicRandom.Shared, facts, until is null ? null : Stop));
            while (runner.StillPassing)
            {
                Load(Encoding.UTF8.GetBytes(SaveFile.ToJson(state, set)));
                PlayCommand.Headless(rules, runner, () => runner.PassUnplayed(0, steps, DeterministicRandom.Shared, facts));
            }

            if (runner.TimeStopped)
            {
                stopped = CampaignRunner.FailedWake;
            }
            else if (state.Ended)
            {
                stopped = "ended";
            }
            else if (split.Reload && left > 0)
            {
                Load(Encoding.UTF8.GetBytes(SaveFile.ToJson(state, set)));
            }

            if (stopped is not null)
            {
                break;
            }
        }

        return new Ran(state, runner, wakes, facts, stopped);

        void Load(byte[] save)
        {
            state = Loaded(set, save);
            state.Domains.Get(SimulationsSection.Instance).Trace = wakes.Add;
            runner = new CampaignRunner(rules, state) { WorkPerTurn = split.WorkPerTurn };
        }

        string? Stop()
        {
            return wakes.Any(wake => until!(wake, null)) || facts.Any(fact => until!(null, fact)) ? stopped = "until" : null;
        }
    }

    /// <summary>
    /// How long each piece of a split is, and whether it passes in clock steps. The pieces add up to
    /// <paramref name="gameMs"/> whatever jumps the world itself makes on the way, which come on top.
    /// </summary>
    private static IEnumerable<(long Pass, bool Steps)> PiecesOf(Split split, long gameMs, long margin, Func<long> now)
    {
        long passed = 0;
        if (split.StepAround is null)
        {
            for (int piece = 1; piece <= split.Pieces; piece++)
            {
                // Pieces end at the same moments however many there are, with nothing lost to rounding.
                long end = (long)(gameMs * (decimal)piece / split.Pieces);
                yield return (end - passed, false);
                passed = end;
            }

            yield break;
        }

        foreach (long moment in split.StepAround)
        {
            foreach ((long until, bool steps) in new[] { (moment - margin, false), (moment + margin, true) })
            {
                long pass = Math.Min(gameMs - passed, until - now());
                if (pass > 0)
                {
                    passed += pass;
                    yield return (pass, steps);
                }
            }
        }

        if (passed < gameMs)
        {
            yield return (gameMs - passed, false);
        }
    }

    private static long LengthOf(ModuleSet set, byte[] start, decimal days) =>
        new CampaignRunner(set.Rules!, Loaded(set, start)).Calendar.DaysToGameMs(days);

    private static int Watch(Output output, ModuleSet set, byte[] start, decimal days, Arguments parsed, string? store, string workingDirectory, List<object> runs)
    {
        Func<GroupTrace?, PlayFact?, bool>? until = parsed.Single("--until") is string wanted
            ? (wake, fact) => fact?.Kind == wanted || (wake is not null && (wake.Simulation == wanted || $"{wake.Simulation}/{wake.Group}" == wanted))
            : null;
        Ran ran = Pass(set, start, LengthOf(set, start, days), OneJump, until);
        SimulationsState simulations = ran.State.Domains.Get(SimulationsSection.Instance);
        ModuleDiagnostic? failed = PlayCommand.FailedWake(ran.Runner, ran.State);
        string? saveTo = parsed.Single("--save") ?? (failed is null ? null : store is null ? FailedSave : "failed-wake");
        if (saveTo is not null && PlayCommand.Save(store, saveTo, SaveFile.ToJson(ran.State, set), workingDirectory) is ModuleDiagnostic problem)
        {
            return output.Problems([problem]);
        }

        CalendarConfig calendar = ran.Runner.Calendar;
        if (output.Json)
        {
            runs.Add(new
            {
                seed = ran.State.Seed.ToString(CultureInfo.InvariantCulture),
                at_ms = ran.State.Time.GameMs,
                date = calendar.DateAt(ran.State.Time.GameMs).Formatted,
                stopped = ran.Stopped,
                error = failed?.Message,
                saved = saveTo,
                wakes = parsed.Has("--trace") ? ran.Wakes.Select(wake => WakeJson(wake, calendar)) : null,
                wake_count = ran.Wakes.Count,
                groups = simulations.All.Select(group => new { simulation = group.Simulation, group = group.Id, wakes = group.Wakes, next = group.NextMs, settled = group.SettledMs, set_aside = group.SetAside, state = group.State }),
            });
            return failed is null ? TalesCli.Ok : TalesCli.Invalid;
        }

        output.Line($"seed {ran.State.Seed}");
        if (parsed.Has("--trace"))
        {
            foreach (GroupTrace wake in ran.Wakes)
            {
                WriteWake(output, wake, calendar);
            }
        }

        string end = ran.Stopped switch
        {
            "until" => $"stopped at the first {parsed.Single("--until")}",
            "ended" => "the campaign ended",
            CampaignRunner.FailedWake => "time stopped",
            _ => $"{days.ToString(CultureInfo.InvariantCulture)} days passed",
        };
        output.Line($"{calendar.DateAt(ran.State.Time.GameMs).Formatted}: {end}, with {ran.Wakes.Count} wakes.");
        foreach (GroupState group in simulations.All)
        {
            string next = group.SetAside ? "set aside" : group.NextMs is long at ? $"next {calendar.DateAt(at).Formatted}" : "asleep";
            output.Line($"  {group.Simulation} \"{group.Id}\": {group.Wakes} wakes, {next}, {ScriptSchema.FormatValue(group.State)}");
        }

        if (failed is not null)
        {
            output.Line($"error: {failed.Message}");
        }

        if (saveTo is not null)
        {
            string next = failed is null ? $"tales sim world {parsed.Positionals[0]} --load {saveTo}" : $"tales play --campaign {parsed.Positionals[0]} --load {saveTo}";
            output.Line($"Saved to {saveTo}. {(failed is null ? "Continue it" : "Deal with it")} with `{next}`.");
        }

        return failed is null ? TalesCli.Ok : TalesCli.Invalid;
    }

    private static void WriteWake(Output output, GroupTrace wake, CalendarConfig calendar)
    {
        string late = wake.DueMs == wake.NowMs ? "" : $", due {calendar.DateAt(wake.DueMs).Formatted}";
        output.Line($"{calendar.DateAt(wake.NowMs).Formatted} [{wake.NowMs} ms, pass {wake.Pass}{late}] {wake.Simulation} \"{wake.Group}\" woke: {wake.Cause}");
        foreach (GroupMessage message in wake.Messages)
        {
            output.Line($"    message sent at {message.SentMs}, due {message.AtMs}: {ScriptSchema.FormatValue(message.Body)}");
        }

        foreach (GroupReply reply in wake.Replies)
        {
            output.Line($"    reply to {reply.Request}: {(reply.Ok ? "done" : $"refused: {reply.Reason}")}");
        }

        foreach (GroupNews news in wake.News)
        {
            output.Line($"    news: {news.Kind}{(news.Area is string area ? $" {area}" : "")}{(news.Characters.Count + news.Parties.Count > 0 ? $": {string.Join(", ", news.Characters.Concat(news.Parties))}" : "")}");
        }

        foreach ((string path, string before, string after) in Differences(wake.Before, wake.After))
        {
            output.Line($"    {path}: {before} -> {after}");
        }

        foreach (GroupReply request in wake.Requests)
        {
            output.Line($"    asked for {request.Request}: {(request.Ok ? "done" : $"refused: {request.Reason}")}");
        }

        output.Line($"    next: {(wake.NextMs is long next ? calendar.DateAt(next).Formatted : "when a message comes")}; wake {wake.Wakes}, {wake.Rolls} rolls");
    }

    private static object WakeJson(GroupTrace wake, CalendarConfig calendar) => new
    {
        simulation = wake.Simulation,
        group = wake.Group,
        at_ms = wake.NowMs,
        date = calendar.DateAt(wake.NowMs).Formatted,
        due_ms = wake.DueMs,
        pass = wake.Pass,
        cause = wake.Cause,
        messages = wake.Messages.Select(message => new { at = message.AtMs, sent = message.SentMs, message = message.Body }),
        replies = wake.Replies.Select(ReplyJson),
        news = wake.News.Select(news => new { kind = news.Kind, at = news.AtMs, area = news.Area, characters = news.Characters, parties = news.Parties }),
        changes = Differences(wake.Before, wake.After).Select(change => new { path = change.Path, before = change.Before, after = change.After }),
        requests = wake.Requests.Select(ReplyJson),
        next_ms = wake.NextMs,
        wakes = wake.Wakes,
        rolls = wake.Rolls,
    };

    private static object ReplyJson(GroupReply reply) => new { request = reply.Request, ok = reply.Ok, reason = reply.Reason };

    private static int CheckSplits(Output output, ModuleSet set, byte[] start, decimal days, List<object> runs)
    {
        long gameMs = LengthOf(set, start, days);
        int hours = (int)Math.Clamp(Math.Ceiling(days * 24), 2, 24 * 366);
        Ran whole = Pass(set, start, gameMs, OneJump);
        Split[] others =
        [
            new("smaller jumps", hours),
            new("uneven jumps", 7),
            new("saves and reloads", Math.Max(3, hours / 6), Reload: true),
            new("pauses for work, each saved and reloaded", 1, WorkPerTurn: 1 + (whole.Wakes.Count / Pauses)),
            new("clock steps around each wake", 1, StepAround: whole.Wakes.Select(wake => wake.NowMs).Distinct().ToList()),
        ];
        CalendarConfig calendar = whole.Runner.Calendar;
        string? different = null;
        string? failed = PlayCommand.FailedWake(whole.Runner, whole.State)?.Message;
        List<string> passed = [];
        foreach (Split other in others)
        {
            Ran ran = Pass(set, start, gameMs, other);
            different = FirstDifference(set, start, gameMs, other, whole, ran, calendar);
            if (different is not null)
            {
                different = $"one jump and {other.Name} differ first at {different}";
                break;
            }

            passed.Add(other.Name);
        }

        bool ok = different is null && failed is null;
        if (output.Json)
        {
            runs.Add(new { seed = whole.State.Seed.ToString(CultureInfo.InvariantCulture), ok, wake_count = whole.Wakes.Count, same = passed, difference = different, error = failed });
        }
        else
        {
            output.Line($"seed {whole.State.Seed}: {whole.Wakes.Count} wakes");
            if (passed.Count > 0)
            {
                output.Line($"  the same as in one jump: {string.Join(", ", passed)}");
            }

            foreach (string line in new[] { different, failed }.OfType<string>())
            {
                output.Line($"  error: {line}");
            }
        }

        return ok ? TalesCli.Ok : TalesCli.Invalid;
    }

    /// <summary>
    /// The first moment two runs differ: at a wake, or else in what they leave behind. For the second,
    /// shorter runs find how much time has to pass before it shows.
    /// </summary>
    private static string? FirstDifference(ModuleSet set, byte[] start, long gameMs, Split split, Ran whole, Ran other, CalendarConfig calendar)
    {
        long from = Loaded(set, start).Time.GameMs;
        long beforeWake = 0;
        string? atWake = null;
        for (int index = 0; index < Math.Max(whole.Wakes.Count, other.Wakes.Count) && atWake is null; index++)
        {
            GroupTrace? expected = whole.Wakes.ElementAtOrDefault(index);
            GroupTrace? actual = other.Wakes.ElementAtOrDefault(index);
            if (expected is null || actual is null)
            {
                GroupTrace extra = (expected ?? actual)!;
                beforeWake = Before(index, extra, expected is null ? split : OneJump);
                atWake = $"{calendar.DateAt(extra.NowMs).Formatted} ({extra.NowMs} ms): only {(expected is null ? split.Name : "one jump")} woke {extra.Simulation} \"{extra.Group}\" ({extra.Cause})";
                break;
            }

            (string path, string before, string after) = Differences(Comparable(expected, calendar), Comparable(actual, calendar)).FirstOrDefault();
            if (path is not null)
            {
                GroupTrace first = expected.NowMs <= actual.NowMs ? expected : actual;
                beforeWake = Before(index, first, first == expected ? OneJump : split);
                atWake = $"{calendar.DateAt(first.NowMs).Formatted} ({first.NowMs} ms), when {first.Simulation} \"{first.Group}\" woke: {path} is {before} in one jump and {after} in {split.Name}";
            }
        }

        // Unless the worlds already differ just before that wake, it is where they part.
        long differs = atWake is null ? gameMs : beforeWake;
        if (differs <= 0 || DifferenceAfter(differs) is not string found)
        {
            return atWake;
        }

        long same = 0;
        while (differs - same > 1000)
        {
            long middle = same + ((differs - same) / 2);
            if (DifferenceAfter(middle) is string there)
            {
                (differs, found) = (middle, there);
            }
            else
            {
                same = middle;
            }
        }

        return found;

        string? DifferenceAfter(long length)
        {
            Ran one = length == gameMs ? whole : Pass(set, start, length, OneJump);
            Ran two = length == gameMs ? other : Pass(set, start, length, split);
            long at = one.State.Time.GameMs;
            return WorldDifference(set, one, two, split) is string left ? $"{calendar.DateAt(at).Formatted} ({at} ms): {left}" : null;
        }

        // How much time to pass to stop just short of a wake: what the clock says, unless the world jumped on the way.
        long Before(int index, GroupTrace wake, Split run)
        {
            if (whole.State.Time.GameMs <= from + gameMs && other.State.Time.GameMs <= from + gameMs)
            {
                return wake.NowMs - from - 1;
            }

            long before = 0;
            long reaches = gameMs;
            while (reaches - before > 1)
            {
                long middle = before + ((reaches - before) / 2);
                if (Pass(set, start, middle, run).Wakes.Count > index)
                {
                    reaches = middle;
                }
                else
                {
                    before = middle;
                }
            }

            return before;
        }
    }

    private static JsonElement Comparable(GroupTrace wake, CalendarConfig calendar) =>
        JsonSerializer.SerializeToElement(new { wake = WakeJson(wake, calendar), after = wake.After });

    /// <summary>
    /// What two runs' saves disagree on. Clock steps also play out the area the party is in, which a jump
    /// passes over, so against those only the groups, scripts and the calendar are compared.
    /// </summary>
    private static string? WorldDifference(ModuleSet set, Ran whole, Ran other, Split split)
    {
        JsonElement expected = World(set, whole, split.StepAround is not null);
        JsonElement actual = World(set, other, split.StepAround is not null);
        (string path, string before, string after) = Differences(expected, actual).FirstOrDefault();
        return path is null ? null : $"{path} is {before} in one jump and {after} in {split.Name}";
    }

    private static JsonElement World(ModuleSet set, Ran ran, bool groupsOnly)
    {
        using JsonDocument save = JsonDocument.Parse(SaveFile.ToJson(ran.State, set));
        Dictionary<string, JsonElement> world = new(StringComparer.Ordinal);
        foreach (JsonProperty section in save.RootElement.GetProperty("sections").EnumerateObject())
        {
            if (section.Name == "clock")
            {
                world["game_ms"] = JsonSerializer.SerializeToElement(ran.State.Time.GameMs);
                world["present_ms"] = JsonSerializer.SerializeToElement(ran.State.Clock.PresentMs);
            }
            else if (!groupsOnly || section.Name is "simulations" or "scripts")
            {
                world[section.Name] = section.Value.Clone();
            }
        }

        return JsonSerializer.SerializeToElement(world);
    }

    /// <summary>Where two JSON values differ, in their own order.</summary>
    private static IEnumerable<(string Path, string Before, string After)> Differences(JsonElement before, JsonElement after, string path = "")
    {
        if (before.ValueKind == JsonValueKind.Object && after.ValueKind == JsonValueKind.Object)
        {
            IEnumerable<string> names = before.EnumerateObject().Select(property => property.Name)
                .Concat(after.EnumerateObject().Select(property => property.Name))
                .Distinct(StringComparer.Ordinal);
            foreach (string name in names)
            {
                string at = path.Length == 0 ? name : $"{path}.{name}";
                bool had = before.TryGetProperty(name, out JsonElement was);
                bool has = after.TryGetProperty(name, out JsonElement now);
                if (had && has)
                {
                    foreach ((string, string, string) inner in Differences(was, now, at))
                    {
                        yield return inner;
                    }
                }
                else
                {
                    yield return (at, had ? Text(was) : "nothing", has ? Text(now) : "nothing");
                }
            }
        }
        else if (before.ValueKind == JsonValueKind.Array && after.ValueKind == JsonValueKind.Array && before.GetArrayLength() == after.GetArrayLength())
        {
            for (int index = 0; index < before.GetArrayLength(); index++)
            {
                foreach ((string, string, string) inner in Differences(before[index], after[index], $"{path}[{index}]"))
                {
                    yield return inner;
                }
            }
        }
        else if (!JsonElement.DeepEquals(before, after))
        {
            yield return (path, Text(before), Text(after));
        }
    }

    private static string Text(JsonElement value)
    {
        string text = value.GetRawText();
        return text.Length <= 160 ? text : text[..160] + "...";
    }
}
