using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RustyTales.Cli;

/// <summary>
/// <c>tales live</c>: thin proxy-player CLI over a running Game's
/// <c>rusty-live-debug</c> endpoint. Discovers local <c>rusty dev</c> sessions
/// and forwards <c>tales.observe</c>, <c>tales.act</c>, <c>tales.play</c>,
/// <c>tales.wake</c>, push-driven <c>watch</c>, and raw live-debug commands.
/// </summary>
internal static class LiveCommand
{
    public const string Usage = """
        Usage:
          tales live list [--json]
          tales live observe [--section <keys>] [--origin <url> | --instance <id>] [--json]
          tales live act (<json> | @<file> | --stdin) [--origin <url> | --instance <id>] [--json]
          tales live play <command...> [--origin <url> | --instance <id>] [--json]
          tales live screenshot <out.png> [--width <px>] [--height <px>] [--settle-ms <ms>] [--origin <url> | --instance <id>] [--json]
          tales live history [--tail <n|all>] [--refusals] [--origin <url> | --instance <id>] [--json]
          tales live wake [status | off | <loopback-url>] [--origin <url> | --instance <id>] [--json]
          tales live watch [--seat <name>] [--on-turn <cmd>] [--wake-url <url>] [--port <n>] [--timeout <sec>] [--once] [--origin <url> | --instance <id>] [--json]
          tales live seat list [--origin <url> | --instance <id>] [--json]
          tales live seat join <name> [--chars <list>] [--lead] [--origin <url> | --instance <id>] [--json]
          tales live seat claim <name> <chars|none> [--origin <url> | --instance <id>] [--json]
          tales live seat pass-lead <name|host> [--origin <url> | --instance <id>] [--json]
          tales live seat observe <name> [--section <keys>] [--origin <url> | --instance <id>] [--json]
          tales live seat leave <name> [--origin <url> | --instance <id>] [--json]
          tales live seat remove <name> [--origin <url> | --instance <id>] [--json]
          tales live seat say <name> <message...> [--origin <url> | --instance <id>] [--json]
          tales live seat act <name> (<json> | @<file> | --stdin) [--seen <turnId>] [--origin <url> | --instance <id>] [--json]
          tales live seat play <name> <command...> [--origin <url> | --instance <id>] [--json]
          tales live cmd <debug-command...> [--origin <url> | --instance <id>] [--json]

        Observe sections (--section):
          summary (default: compact screen-appropriate readout, trimmed combat paths)
          all     (full SessionProjection JSON)
          Or comma-separated keys: screen,status,notes,pendingTurn,hud,journal,codex,position,map,terrainMap,localNav,log,busy,openPlace,menu,ask,actors,objects,floorItems,endedText,
          party,packs,inventory,commands,fight,campaigns,table,hosting
          A domain's slice by its key (tactics, shop, systemic, ...) comes back under "slices"; where the readout has a field of
          the same name, slices.<key> names the slice (slices.party). A name there is nothing for now is null and listed in "absent".

        Play commands (`tales live play`):
          Works in both exploration and combat, printing the new log/menu/refusal inline:
          forward, north/east/south/west, look, map, journal [category], codex [category], inspect [dir|here|x y [z]|id], search, talk [name|dir],
          ask <topic>, ask <name> about <topic>, bye, choose <n>, recipes, mix <recipe>, buy <n> [qty], sell <n>, leave,
          objects (move adjacent; check `objects` in observe): look at <obj>, <verb> <obj>, throw <item> at <obj>,
          use <item> on <obj>, give <item> to <obj>, cast <spell> at <obj>,
          inv [member|close], equip party1 C5, unequip <member> <item|slot>, move A1 1/worn,
          use <member> <item|C5> [target], cast <member> <spell> [target],
          combatmode <auto|manual> [member], save [slot], load [slot], say <msg>, help,
          attack Skeleton 2, act <action> <target> [--else <action> <target>], move <x,y>, end, take-back [actor], ready, auto [actor|all], continue

        Act payloads (`tales live act`, tales.command.v1 JSON):
          {"action":"open","campaign":"ultima-vale","seed":"7"}
          {"action":"play","command":"choose 1"}
          {"action":"combat-action","actor":"ada.2","choice":"...","targets":["tale.goblin.4"]}
          {"action":"combat-end-turn","actor":"ada.2"}
          {"action":"combat-take-back","actor":"ada.2"}  {"action":"combat-ready"}   (orders of simultaneous turns; combat-action also takes "otherwise": {"choice","targets"})
          {"action":"continue"}

        External companion seats (`tales live seat`):
          Attaches an external agent to PartyTable (bootstrapping a local table in solo games).
          Seats can claim party members (--chars 2 or 2,3), vote at menus, send table chat (`say`),
          and take combat turns for their owned characters. `seat leave` hands characters to Core
          automatic combat control so a disconnecting agent never softlocks the fight.

        Push wakes (`tales live watch`):
          Binds a local loopback listener, registers it with `tales.wake`, and streams NDJSON
          turn wakes (plus optional --wake-url JSON POST or --on-turn shell hook) until Ctrl-C or --once.
          Pass --seat <name> to wake only for that seat's turns (and shared menu votes).
        """;

    public static int Run(IReadOnlyList<string> args, Output output, string workingDirectory)
    {
        if (args.Count == 0)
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
            "screenshot" => RunScreenshot(rest, output, workingDirectory),
            "history" => RunHistory(rest, output),
            "wake" => RunWake(rest, output),
            "watch" => RunWatch(rest, output, workingDirectory),
            "seat" => RunSeat(rest.ToList(), output, workingDirectory),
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

    private static int RunScreenshot(IEnumerable<string> args, Output output, string workingDirectory)
    {
        (Arguments parsed, string? error) = Arguments.Parse(
            args,
            ["--width", "--height", "--settle-ms", "--origin", "--instance"],
            []);
        if (error is null && parsed.Positionals.Count != 1)
        {
            error = "Usage: tales live screenshot <out.png> [--width <px>] [--height <px>] [--settle-ms <ms>] [--origin <url> | --instance <id>] [--json]";
        }

        int width = 1280;
        int height = 720;
        int settleMs = 300;
        if (error is null && parsed.Single("--width") is string wText
            && (!int.TryParse(wText, NumberStyles.Integer, CultureInfo.InvariantCulture, out width) || width < 320 || width > 3840))
        {
            error = $"--width must be between 320 and 3840, not '{wText}'.";
        }

        if (error is null && parsed.Single("--height") is string hText
            && (!int.TryParse(hText, NumberStyles.Integer, CultureInfo.InvariantCulture, out height) || height < 240 || height > 2160))
        {
            error = $"--height must be between 240 and 2160, not '{hText}'.";
        }

        if (error is null && parsed.Single("--settle-ms") is string sText
            && (!int.TryParse(sText, NumberStyles.Integer, CultureInfo.InvariantCulture, out settleMs) || settleMs < 0 || settleMs > 10_000))
        {
            error = $"--settle-ms must be between 0 and 10000, not '{sText}'.";
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        (string? origin, string? resolveError) = ResolveOrigin(
            parsed.Single("--origin"),
            parsed.Single("--instance"),
            PlaytestSession.DiscoverRunningSessions());
        if (resolveError is not null || origin is null)
        {
            return Fail(output, "session", resolveError ?? "Could not resolve live session.");
        }

        string outPath = Path.GetFullPath(parsed.Positionals[0], workingDirectory);
        (ReplayBrowserCapture? browser, string? startErr) = ReplayBrowserCapture.Start(width, height);
        if (startErr is not null || browser is null)
        {
            return Fail(output, "capture", startErr ?? "Could not start headless Chromium capture.");
        }

        using (browser)
        {
            if (browser.NavigateAndWaitReady(origin) is string navErr)
            {
                return Fail(output, "capture", navErr);
            }

            if (settleMs > 0)
            {
                Thread.Sleep(settleMs);
            }

            if (browser.CapturePng(outPath) is string capErr)
            {
                return Fail(output, "capture", capErr);
            }
        }

        long bytes = new FileInfo(outPath).Length;
        if (output.Json)
        {
            output.WriteJson(new { ok = true, origin, path = outPath, width, height, bytes });
        }
        else
        {
            output.Line($"Saved screenshot ({width}x{height}, {bytes} bytes) -> {outPath}");
        }

        return TalesCli.Ok;
    }

    private static int RunHistory(IEnumerable<string> args, Output output)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--tail", "--origin", "--instance"], ["--refusals"]);
        if (error is null && parsed.Positionals.Count != 0)
        {
            error = "Usage: tales live history [--tail <n|all>] [--refusals] [--origin <url> | --instance <id>] [--json]";
        }

        string tail = (parsed.Single("--tail") ?? "20").Trim();
        if (error is null
            && !string.Equals(tail, "all", StringComparison.OrdinalIgnoreCase)
            && (!int.TryParse(tail, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedTail) || parsedTail < 0))
        {
            error = $"--tail must be a non-negative whole number or 'all', not '{tail}'.";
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

        string filter = parsed.Has("--refusals") ? "refusals" : "all";
        string debugCommand = $"tales.history {QuoteDebugArg(tail)} {QuoteDebugArg(filter)}";
        (int exitCode, string stdout, string stderr) = PlaytestSession.RunLiveDebug(origin!, debugCommand);
        if (exitCode != 0)
        {
            return Fail(output, "live-debug", CombineError(exitCode, stdout, stderr));
        }

        string? jsonSlice = PlaytestSession.ExtractJsonPayload(stdout);
        JsonObject? result = jsonSlice is not null ? JsonNode.Parse(jsonSlice) as JsonObject : null;
        if (result is null)
        {
            return Fail(output, "live-debug", $"tales.history returned non-JSON output: {stdout.Trim()}");
        }

        if (output.Json)
        {
            output.WriteJson(new { ok = true, origin, history = result });
            return TalesCli.Ok;
        }

        string sessionId = result["sessionId"]?.GetValue<string>() ?? "(no active session)";
        string? logPath = result["logPath"]?.GetValue<string>();
        int total = result["total"]?.GetValue<int>() ?? 0;
        int refusals = result["refusals"]?.GetValue<int>() ?? 0;
        int branch = result["branch"]?.GetValue<int>() ?? 0;
        output.Line($"Session: {sessionId} (branch {branch}, total {total}, refusals {refusals})");
        if (!string.IsNullOrWhiteSpace(logPath))
        {
            output.Line($"Log: {logPath}");
        }

        if (result["entries"] is JsonArray entries)
        {
            foreach (JsonNode? node in entries)
            {
                if (node is not JsonObject entry)
                {
                    continue;
                }

                ulong seq = entry["seq"]?.GetValue<ulong>() ?? 0;
                int entryBranch = entry["branch"]?.GetValue<int>() ?? 0;
                string seat = entry["seat"]?.GetValue<string>() ?? "host";
                string source = entry["source"]?.GetValue<string>() ?? "";
                string action = entry["action"]?.GetValue<string>() ?? "";
                bool accepted = entry["accepted"]?.GetValue<bool>() ?? true;
                string? refusal = entry["refusal"]?.GetValue<string>();
                string status = accepted ? "ok" : $"REFUSED ({refusal})";
                string detail = entry["script"] is JsonArray scriptArr && scriptArr.Count > 0
                    ? string.Join(" ; ", scriptArr.Select(item => item?.GetValue<string>() ?? ""))
                    : action;
                output.Line($"  #{seq} [b{entryBranch}] {seat}/{source}: {detail} -> {status}");
            }
        }

        return TalesCli.Ok;
    }

    private static int RunWake(IEnumerable<string> args, Output output)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--origin", "--instance"], []);
        if (error is null && parsed.Positionals.Count > 1)
        {
            error = "Usage: tales live wake [status | off | <loopback-url>] [--origin <url> | --instance <id>] [--json]";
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

        string target = parsed.Positionals.Count == 1 ? parsed.Positionals[0].Trim() : "status";
        string debugCommand = $"tales.wake {QuoteDebugArg(target)}";
        (int exitCode, string stdout, string stderr) = PlaytestSession.RunLiveDebug(origin!, debugCommand);
        if (exitCode != 0)
        {
            return Fail(output, "live-debug", CombineError(exitCode, stdout, stderr));
        }

        string? jsonSlice = PlaytestSession.ExtractJsonPayload(stdout);
        JsonNode? wake = jsonSlice is not null ? JsonNode.Parse(jsonSlice) : null;
        if (wake is null)
        {
            return Fail(output, "live-debug", $"tales.wake returned non-JSON output: {stdout.Trim()}");
        }

        if (output.Json)
        {
            output.WriteJson(new { ok = true, origin, wake });
        }
        else
        {
            output.WriteJson(wake);
        }

        return TalesCli.Ok;
    }

    private static int RunWatch(IEnumerable<string> args, Output output, string workingDirectory)
    {
        (Arguments parsed, string? error) = Arguments.Parse(
            args,
            ["--origin", "--instance", "--seat", "--on-turn", "--wake-url", "--port", "--timeout"],
            ["--once"]);
        if (error is null && parsed.Positionals.Count != 0)
        {
            error = "Usage: tales live watch [--seat <name>] [--on-turn <cmd>] [--wake-url <url>] [--port <n>] [--timeout <sec>] [--once] [--origin <url> | --instance <id>] [--json]";
        }

        string? seatFilter = parsed.Single("--seat")?.Trim();
        if (error is null && seatFilter is not null && seatFilter.Length == 0)
        {
            error = "--seat requires a non-empty seat name.";
        }

        int port = 0;
        if (error is null && parsed.Single("--port") is string portText
            && (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out port) || port > 65535))
        {
            error = $"--port must be a whole number from 0 to 65535, not '{portText}'.";
        }

        int? timeoutSeconds = null;
        if (error is null && parsed.Single("--timeout") is string timeoutText)
        {
            if (!int.TryParse(timeoutText, NumberStyles.None, CultureInfo.InvariantCulture, out int parsedTimeout) || parsedTimeout < 1)
            {
                error = $"--timeout must be a positive whole number of seconds, not '{timeoutText}'.";
            }
            else
            {
                timeoutSeconds = parsedTimeout;
            }
        }

        string? forwardWakeUrl = parsed.Single("--wake-url")?.Trim();
        if (error is null && !string.IsNullOrWhiteSpace(forwardWakeUrl)
            && (!Uri.TryCreate(forwardWakeUrl, UriKind.Absolute, out Uri? fwdUri) || fwdUri.Scheme is not ("http" or "https")))
        {
            error = $"--wake-url '{forwardWakeUrl}' must be an http:// or https:// URL.";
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

        string? onTurnCmd = parsed.Single("--on-turn");
        bool once = parsed.Has("--once");

        if (port == 0)
        {
            using TcpListener probe = new(IPAddress.Loopback, 0);
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        string listenerUrl = $"http://127.0.0.1:{port}/wake";
        using HttpListener listener = new();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        try
        {
            listener.Start();
        }
        catch (HttpListenerException exception)
        {
            return Fail(output, "watch", $"Could not bind local wake listener on {listenerUrl}: {exception.Message}");
        }

        (int regCode, string regOut, string regErr) = PlaytestSession.RunLiveDebug(origin!, $"tales.wake {QuoteDebugArg(listenerUrl)}");
        if (regCode != 0)
        {
            listener.Stop();
            return Fail(output, "live-debug", CombineError(regCode, regOut, regErr));
        }

        using CancellationTokenSource cts = new();
        if (timeoutSeconds is int seconds)
        {
            cts.CancelAfter(TimeSpan.FromSeconds(seconds));
        }

        ConsoleCancelEventHandler cancelHandler = (_, cancelArgs) =>
        {
            cancelArgs.Cancel = true;
            cts.Cancel();
        };
        Console.CancelKeyPress += cancelHandler;

        using HttpClient? forwardClient = string.IsNullOrWhiteSpace(forwardWakeUrl) ? null : new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        int received = 0;

        try
        {
            while (!cts.IsCancellationRequested)
            {
                HttpListenerContext context;
                try
                {
                    context = listener.GetContextAsync().WaitAsync(cts.Token).GetAwaiter().GetResult();
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (HttpListenerException)
                {
                    break;
                }

                JsonObject wake = ParseWakeRequest(context.Request, origin!);
                byte[] okBytes = Encoding.UTF8.GetBytes("{\"ok\":true}\n");
                context.Response.StatusCode = 200;
                context.Response.ContentType = "application/json";
                context.Response.ContentLength64 = okBytes.Length;
                context.Response.OutputStream.Write(okBytes, 0, okBytes.Length);
                context.Response.Close();

                if (!MatchesSeatFilter(seatFilter, wake))
                {
                    continue;
                }

                received++;
                string line = wake.ToJsonString();
                if (once && output.Json)
                {
                    output.WriteJson(new { ok = true, origin, wake });
                }
                else
                {
                    output.Line(line);
                }

                if (forwardClient is not null && !string.IsNullOrWhiteSpace(forwardWakeUrl))
                {
                    try
                    {
                        using StringContent body = new(line, Encoding.UTF8, "application/json");
                        _ = forwardClient.PostAsync(forwardWakeUrl, body, cts.Token).GetAwaiter().GetResult();
                    }
                    catch
                    {
                    }
                }

                if (!string.IsNullOrWhiteSpace(onTurnCmd))
                {
                    RunTurnHook(onTurnCmd, workingDirectory, origin!, wake, line);
                }

                if (once)
                {
                    break;
                }
            }
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
            listener.Stop();
            _ = PlaytestSession.RunLiveDebug(origin!, "tales.wake off", timeoutMs: 3000);
        }

        if (once && received == 0)
        {
            return Fail(output, "timeout", "Timed out waiting for a turn wake.");
        }

        return TalesCli.Ok;
    }

    /// <summary>Parses a loopback JSON POST wake from the Game into the canonical wake JSON object.</summary>
    internal static JsonObject ParseWakeRequest(HttpListenerRequest request, string origin)
    {
        using StreamReader reader = new(request.InputStream, request.ContentEncoding ?? Encoding.UTF8);
        string body = reader.ReadToEnd();
        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                if (JsonNode.Parse(body) is JsonObject parsed)
                {
                    parsed["origin"] = origin;
                    return parsed;
                }
            }
            catch (JsonException)
            {
            }
        }

        return new JsonObject
        {
            ["turnId"] = 0UL,
            ["instance"] = "rusty-tales",
            ["origin"] = origin,
            ["screen"] = "",
            ["kind"] = "",
            ["seat"] = null,
            ["actor"] = null,
            ["campaign"] = null,
            ["summary"] = "",
        };
    }

    private static void RunTurnHook(string command, string workingDirectory, string origin, JsonObject wake, string jsonLine)
    {
        bool windows = OperatingSystem.IsWindows();
        ProcessStartInfo start = new(windows ? "cmd.exe" : "/bin/sh")
        {
            WorkingDirectory = Directory.Exists(workingDirectory) ? workingDirectory : Environment.CurrentDirectory,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (windows)
        {
            start.ArgumentList.Add("/c");
            start.ArgumentList.Add(command);
        }
        else
        {
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add(command);
        }

        start.Environment["TALES_ORIGIN"] = origin;
        start.Environment["TALES_INSTANCE"] = (string?)wake["instance"] ?? "";
        start.Environment["TALES_TURN_ID"] = wake["turnId"]?.ToJsonString() ?? "0";
        start.Environment["TALES_TURN_SCREEN"] = (string?)wake["screen"] ?? "";
        start.Environment["TALES_TURN_KIND"] = (string?)wake["kind"] ?? "";
        start.Environment["TALES_TURN_SEAT"] = (string?)wake["seat"] ?? "";
        start.Environment["TALES_TURN_ACTOR"] = (string?)wake["actor"] ?? "";
        start.Environment["TALES_TURN_CAMPAIGN"] = (string?)wake["campaign"] ?? "";
        start.Environment["TALES_TURN_SUMMARY"] = (string?)wake["summary"] ?? "";

        try
        {
            using Process? proc = Process.Start(start);
            if (proc is not null)
            {
                proc.StandardInput.WriteLine(jsonLine);
                proc.StandardInput.Close();
                proc.WaitForExit(15_000);
            }
        }
        catch
        {
        }
    }

    /// <summary>Returns true when a wake matches an optional <c>--seat</c> filter (exact seat name, shared menu <c>voters</c>, or non-self <c>chat</c>).</summary>
    internal static bool MatchesSeatFilter(string? seatFilter, JsonObject wake)
    {
        if (string.IsNullOrWhiteSpace(seatFilter))
        {
            return true;
        }

        string wanted = seatFilter.Trim();
        string? kind = (string?)wake["kind"];
        if (string.Equals(kind, "chat", StringComparison.OrdinalIgnoreCase))
        {
            string? sender = (string?)wake["actor"];
            return !string.Equals(sender, wanted, StringComparison.OrdinalIgnoreCase);
        }

        string? wakeSeat = (string?)wake["seat"];
        if (string.IsNullOrWhiteSpace(wakeSeat))
        {
            return false;
        }

        return string.Equals(wakeSeat, wanted, StringComparison.OrdinalIgnoreCase)
            || string.Equals(wakeSeat, "voters", StringComparison.OrdinalIgnoreCase)
            || string.Equals(wakeSeat, "table", StringComparison.OrdinalIgnoreCase);
    }

    public const string SeatUsage = """
        Usage:
          tales live seat list [--origin <url> | --instance <id>] [--json]
          tales live seat join <name> [--chars <list>] [--lead] [--origin <url> | --instance <id>] [--json]
          tales live seat claim <name> <chars|none> [--origin <url> | --instance <id>] [--json]
          tales live seat pass-lead <name|host> [--origin <url> | --instance <id>] [--json]
          tales live seat observe <name> [--section <keys>] [--origin <url> | --instance <id>] [--json]
          tales live seat leave <name> [--origin <url> | --instance <id>] [--json]
          tales live seat remove <name> [--origin <url> | --instance <id>] [--json]
          tales live seat say <name> <message...> [--origin <url> | --instance <id>] [--json]
          tales live seat act <name> (<json> | @<file> | --stdin) [--seen <turnId>] [--origin <url> | --instance <id>] [--json]
          tales live seat play <name> <command...> [--origin <url> | --instance <id>] [--json]
        """;

    private static int RunSeat(IReadOnlyList<string> args, Output output, string workingDirectory)
    {
        if (args.Count == 0)
        {
            if (args.Count == 0)
            {
                return output.UsageError(SeatUsage.TrimEnd());
            }

            output.Line(SeatUsage.TrimEnd());
            return TalesCli.Ok;
        }

        string sub = args[0];
        IEnumerable<string> rest = args.Skip(1);
        return sub switch
        {
            "list" => RunSeatList(rest, output),
            "join" => RunSeatJoin(rest, output),
            "claim" => RunSeatClaim(rest, output),
            "pass-lead" => RunSeatPassLead(rest, output),
            "observe" => RunSeatObserve(rest, output),
            "leave" => RunSeatLeave(rest, output),
            "remove" => RunSeatRemove(rest, output),
            "say" => RunSeatSay(rest, output),
            "act" => RunSeatAct(rest, output, workingDirectory),
            "play" => RunSeatPlay(rest, output),
            _ => output.UsageError($"Unknown seat subcommand '{sub}'.\n{SeatUsage.TrimEnd()}"),
        };
    }

    private static int RunSeatList(IEnumerable<string> args, Output output)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--origin", "--instance"], []);
        if (error is null && parsed.Positionals.Count != 0)
        {
            error = "Usage: tales live seat list [--origin <url> | --instance <id>] [--json]";
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        return RunJsonDebugCommand(parsed, "tales.seat-list", "table", output);
    }

    private static int RunSeatJoin(IEnumerable<string> args, Output output)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--chars", "--origin", "--instance"], ["--lead"]);
        if (error is null && parsed.Positionals.Count != 1)
        {
            error = "Usage: tales live seat join <name> [--chars <list>] [--lead] [--origin <url> | --instance <id>] [--json]";
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        string name = parsed.Positionals[0].Trim();
        string chars = parsed.Single("--chars")?.Trim() is { Length: > 0 } c ? c : "none";
        if (!parsed.Has("--lead"))
        {
            return RunJsonDebugCommand(parsed, $"tales.seat-join {QuoteDebugArg(name)} {QuoteDebugArg(chars)}", "result", output);
        }

        (string? origin, string? resolveError) = ResolveOrigin(
            parsed.Single("--origin"),
            parsed.Single("--instance"),
            PlaytestSession.DiscoverRunningSessions());
        if (resolveError is not null)
        {
            return Fail(output, "session", resolveError);
        }

        (int joinCode, string joinOut, string joinErr) = PlaytestSession.RunLiveDebug(
            origin!,
            $"tales.seat-join {QuoteDebugArg(name)} {QuoteDebugArg(chars)}");
        if (joinCode != 0)
        {
            return Fail(output, "live-debug", CombineError(joinCode, joinOut, joinErr));
        }

        return RunJsonDebugCommand(parsed, $"tales.seat-lead {QuoteDebugArg(name)}", "result", output);
    }

    private static int RunSeatPassLead(IEnumerable<string> args, Output output)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--origin", "--instance"], []);
        if (error is null && parsed.Positionals.Count != 1)
        {
            error = "Usage: tales live seat pass-lead <name|host> [--origin <url> | --instance <id>] [--json]";
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        string target = parsed.Positionals[0].Trim();
        return RunJsonDebugCommand(parsed, $"tales.seat-lead {QuoteDebugArg(target)}", "result", output);
    }

    private static int RunSeatObserve(IEnumerable<string> args, Output output)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--section", "--origin", "--instance"], []);
        if (error is null && parsed.Positionals.Count != 1)
        {
            error = "Usage: tales live seat observe <name> [--section <keys>] [--origin <url> | --instance <id>] [--json]";
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        string name = parsed.Positionals[0].Trim();
        string requested = parsed.Single("--section")?.Trim() is { Length: > 0 } section ? section : "summary";
        return RunJsonDebugCommand(parsed, $"tales.seat-observe {QuoteDebugArg(name)} {QuoteDebugArg(requested)}", "observation", output);
    }

    private static int RunSeatSay(IEnumerable<string> args, Output output)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--origin", "--instance"], []);
        if (error is null && parsed.Positionals.Count < 2)
        {
            error = "Usage: tales live seat say <name> <message...> [--origin <url> | --instance <id>] [--json]";
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        string name = parsed.Positionals[0].Trim();
        string text = string.Join(' ', parsed.Positionals.Skip(1)).Trim();
        string payload = new JsonObject { ["action"] = "chat", ["text"] = text }.ToJsonString();
        return RunJsonDebugCommand(parsed, $"tales.seat-act {QuoteDebugArg(name)} {QuoteDebugArg(payload)}", "result", output);
    }

    private static int RunSeatClaim(IEnumerable<string> args, Output output)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--origin", "--instance"], []);
        if (error is null && parsed.Positionals.Count != 2)
        {
            error = "Usage: tales live seat claim <name> <chars|none> [--origin <url> | --instance <id>] [--json]";
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        string name = parsed.Positionals[0].Trim();
        string chars = parsed.Positionals[1].Trim();
        return RunJsonDebugCommand(parsed, $"tales.seat-claim {QuoteDebugArg(name)} {QuoteDebugArg(chars)}", "result", output);
    }

    private static int RunSeatLeave(IEnumerable<string> args, Output output)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--origin", "--instance"], []);
        if (error is null && parsed.Positionals.Count != 1)
        {
            error = "Usage: tales live seat leave <name> [--origin <url> | --instance <id>] [--json]";
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        string name = parsed.Positionals[0].Trim();
        return RunJsonDebugCommand(parsed, $"tales.seat-leave {QuoteDebugArg(name)}", "result", output);
    }

    private static int RunSeatRemove(IEnumerable<string> args, Output output)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--origin", "--instance"], []);
        if (error is null && parsed.Positionals.Count != 1)
        {
            error = "Usage: tales live seat remove <name> [--origin <url> | --instance <id>] [--json]";
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        string name = parsed.Positionals[0].Trim();
        return RunJsonDebugCommand(parsed, $"tales.seat-remove {QuoteDebugArg(name)}", "result", output);
    }

    private static int RunSeatAct(IEnumerable<string> args, Output output, string workingDirectory)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--seen", "--origin", "--instance"], ["--stdin"]);
        bool useStdin = parsed.Has("--stdin");
        if (error is null && ((useStdin && parsed.Positionals.Count != 1) || (!useStdin && parsed.Positionals.Count != 2)))
        {
            error = "Usage: tales live seat act <name> (<json> | @<file> | --stdin) [--seen <turnId>] [--origin <url> | --instance <id>] [--json]";
        }

        ulong? seenTurnId = null;
        if (error is null && parsed.Single("--seen") is string seenText)
        {
            if (!ulong.TryParse(seenText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out ulong parsedSeen))
            {
                error = $"--seen must be a non-negative turn ID, not '{seenText}'.";
            }
            else
            {
                seenTurnId = parsedSeen;
            }
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        string name = parsed.Positionals[0].Trim();
        string rawJson;
        if (useStdin)
        {
            rawJson = Console.In.ReadToEnd();
        }
        else if (parsed.Positionals[1].StartsWith('@'))
        {
            string filePath = Path.GetFullPath(parsed.Positionals[1][1..], workingDirectory);
            if (!File.Exists(filePath))
            {
                return output.UsageError($"Action payload file not found: {filePath}");
            }

            rawJson = File.ReadAllText(filePath);
        }
        else
        {
            rawJson = parsed.Positionals[1];
        }

        string compactJson;
        try
        {
            JsonNode? parsedNode = JsonNode.Parse(rawJson);
            if (parsedNode is not JsonObject payloadObject)
            {
                return output.UsageError("Action payload must be a JSON object with an \"action\" field.");
            }

            if (seenTurnId is ulong seen)
            {
                payloadObject["seenTurnId"] = seen;
            }

            compactJson = payloadObject.ToJsonString();
        }
        catch (JsonException exception)
        {
            return output.UsageError($"Action payload is not valid JSON: {exception.Message}");
        }

        return RunJsonDebugCommand(parsed, $"tales.seat-act {QuoteDebugArg(name)} {QuoteDebugArg(compactJson)}", "result", output);
    }

    private static int RunSeatPlay(IEnumerable<string> args, Output output)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--origin", "--instance"], []);
        if (error is null && parsed.Positionals.Count < 2)
        {
            error = "Usage: tales live seat play <name> <command...> [--origin <url> | --instance <id>] [--json]";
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

        string name = parsed.Positionals[0].Trim();
        string commandText = string.Join(' ', parsed.Positionals.Skip(1));
        string debugCommand = $"tales.seat-play {QuoteDebugArg(name)} {QuoteDebugArg(commandText)}";
        (int exitCode, string stdout, string stderr) = PlaytestSession.RunLiveDebug(origin!, debugCommand);
        if (exitCode != 0)
        {
            return Fail(output, "live-debug", CombineError(exitCode, stdout, stderr));
        }

        string? jsonSlice = PlaytestSession.ExtractJsonPayload(stdout);
        JsonObject? result = jsonSlice is not null ? JsonNode.Parse(jsonSlice) as JsonObject : null;
        if (result is null)
        {
            return Fail(output, "live-debug", $"tales.seat-play returned non-JSON output: {stdout.Trim()}");
        }

        if (output.Json)
        {
            output.WriteJson(new { ok = true, origin, command = commandText, result });
            return TalesCli.Ok;
        }

        bool accepted = result["accepted"]?.GetValue<bool>() ?? false;
        string seat = (string?)result["seat"] ?? name;
        string screen = (string?)result["screen"] ?? "";
        string? message = (string?)result["message"];
        output.Line($"{seat} ({screen}): {(accepted ? "accepted" : "refused")}{(string.IsNullOrWhiteSpace(message) ? "" : $" — {message}")}");
        if (result["chatDelta"] is JsonArray chatDelta)
        {
            foreach (JsonNode? entry in chatDelta)
            {
                if (entry is not null)
                {
                    output.Line((string?)entry ?? "");
                }
            }
        }

        if (result["logDelta"] is JsonArray logDelta)
        {
            foreach (JsonNode? entry in logDelta)
            {
                if (entry is not null)
                {
                    output.Line((string?)entry ?? "");
                }
            }
        }

        if (result["combatLogDelta"] is JsonArray combatDelta)
        {
            foreach (JsonNode? entry in combatDelta)
            {
                if (entry is not null)
                {
                    output.Line((string?)entry ?? "");
                }
            }
        }

        return TalesCli.Ok;
    }

    private static int RunJsonDebugCommand(Arguments parsed, string debugCommand, string fieldName, Output output)
    {
        (string? origin, string? resolveError) = ResolveOrigin(
            parsed.Single("--origin"),
            parsed.Single("--instance"),
            PlaytestSession.DiscoverRunningSessions());
        if (resolveError is not null)
        {
            return Fail(output, "session", resolveError);
        }

        (int exitCode, string stdout, string stderr) = PlaytestSession.RunLiveDebug(origin!, debugCommand);
        if (exitCode != 0)
        {
            return Fail(output, "live-debug", CombineError(exitCode, stdout, stderr));
        }

        string? jsonSlice = PlaytestSession.ExtractJsonPayload(stdout);
        JsonNode? payload = jsonSlice is not null ? JsonNode.Parse(jsonSlice) : null;
        if (payload is null)
        {
            return Fail(output, "live-debug", $"Live-debug returned non-JSON output: {stdout.Trim()}");
        }

        if (output.Json)
        {
            JsonObject envelope = new()
            {
                ["ok"] = true,
                ["origin"] = origin,
                [fieldName] = payload,
            };
            output.WriteJson(envelope);
        }
        else
        {
            output.WriteJson(payload);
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
