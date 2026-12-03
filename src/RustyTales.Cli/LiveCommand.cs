using System.Text.Json;
using System.Text.Json.Nodes;

namespace RustyTales.Cli;

/// <summary>
/// <c>tales live</c>: thin proxy-player CLI over a running Game's
/// <c>rusty-live-debug</c> endpoint. Discovers local <c>rusty dev</c> sessions
/// and forwards <c>tales.observe</c>, <c>tales.act</c>, <c>tales.play</c> and
/// raw live-debug commands.
/// </summary>
internal static class LiveCommand
{
    private const string Usage = """
        Usage:
          tales live list [--json]
          tales live observe [--section <keys>] [--origin <url> | --instance <id>] [--json]
          tales live act (<json> | @<file> | --stdin) [--origin <url> | --instance <id>] [--json]
          tales live play <command...> [--origin <url> | --instance <id>] [--json]
          tales live cmd <debug-command...> [--origin <url> | --instance <id>] [--json]

        Observe sections (--section):
          summary (default: compact screen-appropriate readout, trimmed combat paths)
          all     (full SessionProjection JSON)
          Or comma-separated keys: screen,status,notes,position,map,log,menu,ask,actors,
          party,packs,inventory,shop,temple,tavern,vault,commands,fight,campaigns,table,hosting

        Play commands (`tales live play`):
          Works in both exploration and combat, printing the new log/menu/refusal inline:
          forward, north/east/south/west, look, search, talk, ask <topic>, choose <n>,
          inv [member|close], equip party1 C5, move A1 1/worn, save [slot], help,
          inspect, attack Skeleton 2, act <action> <target>, move <x,y>, end, auto, continue

        Act payloads (`tales live act`, tales.command.v1 JSON):
          {"action":"open","campaign":"ultima-vale","seed":"7"}
          {"action":"play","command":"choose 1"}
          {"action":"combat-action","actor":"side-1-member-1","choice":"...","targets":["side-2-member-1"]}
          {"action":"combat-end-turn","actor":"side-1-member-1"}
          {"action":"continue"}
        """;

    public static int Run(IReadOnlyList<string> args, Output output, string workingDirectory)
    {
        if (args.Count == 0 || args[0] is "--help" or "-h" or "help")
        {
            if (args.Count == 0)
            {
                return output.UsageError(Usage.TrimEnd());
            }

            output.Line(Usage.TrimEnd());
            return TalesCli.Ok;
        }

        string sub = args[0];
        IEnumerable<string> rest = args.Skip(1);
        return sub switch
        {
            "list" => RunList(rest, output),
            "observe" => RunObserve(rest, output),
            "act" => RunAct(rest, output, workingDirectory),
            "play" => RunPlay(rest, output),
            "cmd" => RunRaw(rest, output),
            _ => output.UsageError($"Unknown live subcommand '{sub}'.\n{Usage.TrimEnd()}"),
        };
    }

    /// <summary>Quotes a string as a single <c>DebugCommandLine</c> token.</summary>
    internal static string QuoteDebugArg(string value)
    {
        string escaped = value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal);
        return $"\"{escaped}\"";
    }

    /// <summary>Resolves which running session origin to target, or returns a clear error message.</summary>
    internal static (string? Origin, string? Error) ResolveOrigin(
        string? explicitOrigin,
        string? instanceSelector,
        IReadOnlyList<PlaytestSession.SessionInfo> discovered)
    {
        if (!string.IsNullOrWhiteSpace(explicitOrigin) && !string.IsNullOrWhiteSpace(instanceSelector))
        {
            return (null, "Pass either --origin or --instance, not both.");
        }

        if (!string.IsNullOrWhiteSpace(explicitOrigin))
        {
            string trimmed = explicitOrigin.Trim().TrimEnd('/');
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri) || uri.Scheme is not ("http" or "https"))
            {
                return (null, $"--origin '{explicitOrigin}' must be an http:// or https:// URL.");
            }

            return (trimmed, null);
        }

        if (discovered.Count == 0)
        {
            return (null, "No running live-debug sessions were found. Start the Game with `rusty dev --live-debug` or pass --origin http://127.0.0.1:<port>.");
        }

        if (!string.IsNullOrWhiteSpace(instanceSelector))
        {
            string wanted = instanceSelector.Trim();
            List<PlaytestSession.SessionInfo> matches = discovered.Where(session =>
                string.Equals(session.Instance, wanted, StringComparison.OrdinalIgnoreCase)
                || string.Equals(session.Id, wanted, StringComparison.OrdinalIgnoreCase)
                || string.Equals(session.Label, wanted, StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count == 1)
            {
                return (PlaytestSession.LocalOriginFor(matches[0]), null);
            }

            string available = FormatSessionSummary(discovered);
            return matches.Count == 0
                ? (null, $"No running session matches --instance '{wanted}'. Running: {available}")
                : (null, $"Multiple running sessions match --instance '{wanted}'. Specify --origin or an exact session ID. Running: {available}");
        }

        if (discovered.Count == 1)
        {
            return (PlaytestSession.LocalOriginFor(discovered[0]), null);
        }

        return (null, $"Multiple live-debug sessions are running; specify --instance or --origin. Running: {FormatSessionSummary(discovered)}");
    }

    private static int RunList(IEnumerable<string> args, Output output)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, [], []);
        if (error is null && parsed.Positionals.Count != 0)
        {
            error = "Usage: tales live list [--json]";
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        List<PlaytestSession.SessionInfo> sessions = PlaytestSession.DiscoverRunningSessions();
        if (output.Json)
        {
            output.WriteJson(new
            {
                ok = true,
                sessions = sessions.Select(session => new
                {
                    id = session.Id,
                    url = session.Url,
                    origin = PlaytestSession.LocalOriginFor(session),
                    port = session.Port,
                    pid = session.Pid,
                    instance = session.Instance,
                    label = session.Label,
                }),
            });
            return TalesCli.Ok;
        }

        if (sessions.Count == 0)
        {
            output.Line("No running live-debug sessions found.");
            return TalesCli.Ok;
        }

        foreach (PlaytestSession.SessionInfo session in sessions)
        {
            string inst = string.IsNullOrWhiteSpace(session.Instance) ? "" : $" instance={session.Instance}";
            string label = string.IsNullOrWhiteSpace(session.Label) ? "" : $" label={session.Label}";
            output.Line($"{session.Id}  {PlaytestSession.LocalOriginFor(session)}{inst}{label}");
        }

        return TalesCli.Ok;
    }

    private static int RunObserve(IEnumerable<string> args, Output output)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--section", "--origin", "--instance"], []);
        if (error is null && parsed.Positionals.Count != 0)
        {
            error = "Usage: tales live observe [--section <keys>] [--origin <url> | --instance <id>] [--json]";
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        (string? origin, string? resolveError) = ResolveOrigin(
            parsed.Single("--origin"),
            parsed.Single("--instance"),
            PlaytestSession.DiscoverRunningSessions());
        if (resolveError is not null)
        {
            return Fail(output, "session", resolveError);
        }

        string? section = parsed.Single("--section");
        string requested = string.IsNullOrWhiteSpace(section) ? "summary" : section.Trim();
        string debugCommand = $"tales.observe {QuoteDebugArg(requested)}";
        (int exitCode, string stdout, string stderr) = PlaytestSession.RunLiveDebug(origin!, debugCommand);
        if (exitCode != 0)
        {
            return Fail(output, "live-debug", CombineError(exitCode, stdout, stderr));
        }

        string? jsonSlice = PlaytestSession.ExtractJsonPayload(stdout);
        JsonNode? observation = jsonSlice is not null ? JsonNode.Parse(jsonSlice) : null;
        if (observation is null)
        {
            return Fail(output, "live-debug", $"tales.observe returned non-JSON output: {stdout.Trim()}");
        }

        if (output.Json)
        {
            output.WriteJson(new { ok = true, origin, observation });
        }
        else
        {
            output.WriteJson(observation);
        }

        return TalesCli.Ok;
    }

    private static int RunAct(IEnumerable<string> args, Output output, string workingDirectory)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--origin", "--instance"], ["--stdin"]);
        bool useStdin = parsed.Has("--stdin");
        if (error is null && ((useStdin && parsed.Positionals.Count != 0) || (!useStdin && parsed.Positionals.Count != 1)))
        {
            error = "Usage: tales live act (<json> | @<file> | --stdin) [--origin <url> | --instance <id>] [--json]";
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        string rawJson;
        if (useStdin)
        {
            rawJson = Console.In.ReadToEnd();
        }
        else if (parsed.Positionals[0].StartsWith('@'))
        {
            string filePath = Path.GetFullPath(parsed.Positionals[0][1..], workingDirectory);
            if (!File.Exists(filePath))
            {
                return output.UsageError($"Action payload file not found: {filePath}");
            }

            rawJson = File.ReadAllText(filePath);
        }
        else
        {
            rawJson = parsed.Positionals[0];
        }

        string compactJson;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(rawJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return output.UsageError("Action payload must be a JSON object with an \"action\" field.");
            }

            compactJson = JsonSerializer.Serialize(doc.RootElement);
        }
        catch (JsonException exception)
        {
            return output.UsageError($"Action payload is not valid JSON: {exception.Message}");
        }

        (string? origin, string? resolveError) = ResolveOrigin(
            parsed.Single("--origin"),
            parsed.Single("--instance"),
            PlaytestSession.DiscoverRunningSessions());
        if (resolveError is not null)
        {
            return Fail(output, "session", resolveError);
        }

        string debugCommand = $"tales.act {QuoteDebugArg(compactJson)}";
        (int exitCode, string stdout, string stderr) = PlaytestSession.RunLiveDebug(origin!, debugCommand);
        if (exitCode != 0)
        {
            return Fail(output, "live-debug", CombineError(exitCode, stdout, stderr));
        }

        string? jsonSlice = PlaytestSession.ExtractJsonPayload(stdout);
        JsonNode? result = jsonSlice is not null ? JsonNode.Parse(jsonSlice) : null;
        if (result is null)
        {
            return Fail(output, "live-debug", $"tales.act returned non-JSON output: {stdout.Trim()}");
        }

        if (output.Json)
        {
            output.WriteJson(new { ok = true, origin, result });
        }
        else
        {
            output.WriteJson(result);
        }

        return TalesCli.Ok;
    }

    private static int RunPlay(IEnumerable<string> args, Output output)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--origin", "--instance"], []);
        if (error is null && parsed.Positionals.Count == 0)
        {
            error = "Usage: tales live play <command...> [--origin <url> | --instance <id>] [--json]";
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        (string? origin, string? resolveError) = ResolveOrigin(
            parsed.Single("--origin"),
            parsed.Single("--instance"),
            PlaytestSession.DiscoverRunningSessions());
        if (resolveError is not null)
        {
            return Fail(output, "session", resolveError);
        }

        string commandText = string.Join(' ', parsed.Positionals);
        string debugCommand = $"tales.play {QuoteDebugArg(commandText)}";
        (int exitCode, string stdout, string stderr) = PlaytestSession.RunLiveDebug(origin!, debugCommand);
        if (exitCode != 0)
        {
            return Fail(output, "live-debug", CombineError(exitCode, stdout, stderr));
        }

        string text = stdout.Trim();
        if (output.Json)
        {
            output.WriteJson(new { ok = true, origin, command = commandText, output = text });
        }
        else
        {
            output.Line(text);
        }

        return TalesCli.Ok;
    }

    private static int RunRaw(IEnumerable<string> args, Output output)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--origin", "--instance"], []);
        if (error is null && parsed.Positionals.Count == 0)
        {
            error = "Usage: tales live cmd <debug-command...> [--origin <url> | --instance <id>] [--json]";
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        (string? origin, string? resolveError) = ResolveOrigin(
            parsed.Single("--origin"),
            parsed.Single("--instance"),
            PlaytestSession.DiscoverRunningSessions());
        if (resolveError is not null)
        {
            return Fail(output, "session", resolveError);
        }

        string debugCommand = string.Join(' ', parsed.Positionals);
        (int exitCode, string stdout, string stderr) = PlaytestSession.RunLiveDebug(origin!, debugCommand);
        if (exitCode != 0)
        {
            return Fail(output, "live-debug", CombineError(exitCode, stdout, stderr));
        }

        string text = stdout.Trim();
        if (output.Json)
        {
            output.WriteJson(new { ok = true, origin, command = debugCommand, output = text });
        }
        else
        {
            output.Line(text);
        }

        return TalesCli.Ok;
    }

    private static int Fail(Output output, string rule, string message)
    {
        if (output.Json)
        {
            output.WriteJson(new { ok = false, diagnostics = new[] { new { rule, message } } });
        }
        else
        {
            output.Line($"error[{rule}] {message}");
        }

        return TalesCli.Invalid;
    }

    private static string CombineError(int exitCode, string stdout, string stderr)
    {
        string detail = string.IsNullOrWhiteSpace(stderr) ? stdout : $"{stderr}\n{stdout}";
        return string.IsNullOrWhiteSpace(detail)
            ? $"rusty-live-debug exited with code {exitCode}."
            : detail.Trim();
    }

    private static string FormatSessionSummary(IReadOnlyList<PlaytestSession.SessionInfo> sessions) =>
        string.Join(", ", sessions.Select(session =>
            $"{session.Id} ({PlaytestSession.LocalOriginFor(session)}"
            + (string.IsNullOrWhiteSpace(session.Instance) ? "" : $", instance={session.Instance}")
            + ")"));
}
