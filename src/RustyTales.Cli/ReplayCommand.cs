using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Domains;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;

namespace RustyTales.Cli;

/// <summary>
/// <c>tales replay</c>: lists recorded live-session JSONL logs (written by
/// <c>SessionRecorder</c> under <c>.runtime/sessions/</c>) and exports them into
/// deterministic <c>tales play --script</c> files with a ready-to-run command.
/// </summary>
internal static class ReplayCommand
{
    public const string Usage = """
        Usage:
          tales replay list [--dir <sessions-dir>] [--json]
          tales replay export <session.jsonl | session-id | latest> [--out <script.txt>]
                              [--branch <latest|all|n>] [--include-refused] [--no-preserve-rng]
                              [--campaign <path>] [--dir <sessions-dir>] [--json]
          tales replay watch <session.jsonl | session-id | latest>
                             [--from <n>] [--until <n>] [--step <k>] [--milestones]
                             [--delay <ms>] [--settle-ms <ms>]
                             [--screenshots <dir>] [--movie <out.mp4>] [--fps <n>]
                             [--width <px>] [--height <px>]
                             [--instance <id> | --origin <url>] [--workspace <dir>]...
                             [--campaign <path>] [--branch <latest|all|n>] [--include-refused]
                             [--no-preserve-rng] [--keep-alive] [--dir <sessions-dir>] [--json]

        Recorded sessions live in $TALES_SESSION_LOG_DIR or .runtime/sessions/ by default.
        By default, skipped refused play commands are replaced with `status` so per-command
        RNG scopes stay aligned for wandering characters and encounters under --fail-on-refusal
        (pass --no-preserve-rng to omit them completely).
        `tales replay watch` fast-forwards steps 0..--from headlessly in Core (milliseconds,
        even for multi-hour runs), loads the checkpoint into a graphical host, and optionally
        captures PNG screenshots (+ manifest.json) and/or an H.264 MP4 movie via Chromium + ffmpeg.
        """;

    private sealed record SessionHeader(
        string SessionId,
        string CampaignId,
        string CampaignBundle,
        string CampaignName,
        string Seed,
        IReadOnlyList<string> Extensions,
        bool HasFixedStartingParty,
        IReadOnlyList<string> PartyFiles,
        string? LoadedFromSlot,
        string StartedAt);

    private sealed record CommandEntry(
        ulong Seq,
        int Branch,
        string Screen,
        string Seat,
        string Source,
        string Action,
        IReadOnlyList<string> ScriptLines,
        bool Accepted,
        string? Refusal);

    private sealed record ParsedSession(
        string Path,
        SessionHeader Header,
        int MaxBranch,
        List<CommandEntry> Commands,
        bool HasDebugJumps);

    internal sealed record WatchStateSnapshot(
        string Screen,
        string? Area,
        int? X,
        int? Y,
        string? Facing,
        int? CombatRound,
        bool Ended,
        string? TimeStopped = null);

    internal sealed record WatchFrameRecord(
        int Index,
        int Step,
        string File,
        string Command,
        string? Milestone,
        string Screen,
        string? Area,
        int? X,
        int? Y,
        string? Facing,
        int? CombatRound,
        bool Ended);

    public static int Run(IReadOnlyList<string> args, Output output, string workingDirectory, DomainRegistry? domains = null)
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
            "list" => RunList(rest, output, workingDirectory),
            "export" => RunExport(rest, output, workingDirectory),
            "watch" => RunWatch(rest, output, workingDirectory, domains ?? TalesDomains.Default),
            _ => output.UsageError($"Unknown replay subcommand '{sub}'.\n{Usage.TrimEnd()}"),
        };
    }

    private static string DefaultSessionsDirectory(string workingDirectory)
    {
        string? envDir = Environment.GetEnvironmentVariable("TALES_SESSION_LOG_DIR");
        if (!string.IsNullOrWhiteSpace(envDir) && !string.Equals(envDir, "off", StringComparison.OrdinalIgnoreCase))
        {
            return Path.GetFullPath(envDir, workingDirectory);
        }

        return Path.GetFullPath(Path.Combine(".runtime", "sessions"), workingDirectory);
    }

    private static int RunList(IEnumerable<string> args, Output output, string workingDirectory)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--dir"], []);
        if (error is null && parsed.Positionals.Count != 0)
        {
            error = "Usage: tales replay list [--dir <sessions-dir>] [--json]";
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        string dir = parsed.Single("--dir") is string explicitDir
            ? Path.GetFullPath(explicitDir, workingDirectory)
            : DefaultSessionsDirectory(workingDirectory);

        List<ParsedSession> sessions = [];
        if (Directory.Exists(dir))
        {
            foreach (string file in Directory.GetFiles(dir, "*.jsonl")
                .OrderByDescending(File.GetLastWriteTimeUtc))
            {
                if (TryParseSession(file, out ParsedSession? session, out _))
                {
                    sessions.Add(session!);
                }
            }
        }

        if (output.Json)
        {
            output.WriteJson(new
            {
                ok = true,
                directory = dir,
                sessions = sessions.Select(session => new
                {
                    sessionId = session.Header.SessionId,
                    campaignId = session.Header.CampaignId,
                    campaignName = session.Header.CampaignName,
                    seed = session.Header.Seed,
                    startedAt = session.Header.StartedAt,
                    branches = session.MaxBranch + 1,
                    commands = session.Commands.Count,
                    refusals = session.Commands.Count(entry => !entry.Accepted),
                    scriptLines = session.Commands.Where(entry => entry.Accepted).Sum(entry => entry.ScriptLines.Count),
                    partyFiles = session.Header.PartyFiles.Count,
                    loadedFromSlot = session.Header.LoadedFromSlot,
                    path = session.Path,
                }),
            });
            return TalesCli.Ok;
        }

        if (sessions.Count == 0)
        {
            output.Line($"No recorded sessions found in {dir}.");
            return TalesCli.Ok;
        }

        foreach (ParsedSession session in sessions)
        {
            int refusals = session.Commands.Count(entry => !entry.Accepted);
            int scriptCount = session.Commands.Where(entry => entry.Accepted).Sum(entry => entry.ScriptLines.Count);
            string branches = session.MaxBranch > 0 ? $" branches={session.MaxBranch + 1}" : "";
            output.Line($"{session.Header.SessionId}  campaign={session.Header.CampaignId}  seed={session.Header.Seed}  cmds={session.Commands.Count}  script={scriptCount}  refusals={refusals}{branches}");
        }

        return TalesCli.Ok;
    }

    private static int RunExport(IEnumerable<string> args, Output output, string workingDirectory)
    {
        (Arguments parsed, string? error) = Arguments.Parse(
            args,
            ["--out", "--branch", "--campaign", "--dir"],
            ["--include-refused", "--no-preserve-rng"]);
        if (error is null && parsed.Positionals.Count != 1)
        {
            error = "Usage: tales replay export <session.jsonl | session-id | latest> [--out <script.txt>] [--branch <latest|all|n>] [--include-refused] [--no-preserve-rng] [--campaign <path>] [--dir <sessions-dir>] [--json]";
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        string dir = parsed.Single("--dir") is string explicitDir
            ? Path.GetFullPath(explicitDir, workingDirectory)
            : DefaultSessionsDirectory(workingDirectory);

        (string? sessionPath, string? resolveError) = ResolveSessionFile(parsed.Positionals[0], dir, workingDirectory);
        if (resolveError is not null || sessionPath is null)
        {
            return Fail(output, "session", resolveError ?? "Session log not found.");
        }

        if (!TryParseSession(sessionPath, out ParsedSession? session, out string? parseError) || session is null)
        {
            return Fail(output, "parse", parseError ?? $"Could not parse {sessionPath}.");
        }

        string branchArg = (parsed.Single("--branch") ?? "latest").Trim().ToLowerInvariant();
        int? selectedBranch;
        if (branchArg == "latest")
        {
            selectedBranch = session.MaxBranch;
        }
        else if (branchArg == "all")
        {
            selectedBranch = null;
        }
        else if (int.TryParse(branchArg, NumberStyles.Integer, CultureInfo.InvariantCulture, out int branchNumber)
            && branchNumber >= 0
            && branchNumber <= session.MaxBranch)
        {
            selectedBranch = branchNumber;
        }
        else
        {
            return output.UsageError($"--branch must be 'latest', 'all', or a branch number from 0 to {session.MaxBranch}, not '{branchArg}'.");
        }

        bool includeRefused = parsed.Has("--include-refused");
        bool preserveRng = !parsed.Has("--no-preserve-rng");
        (List<string> scriptLines, int matchedCommands, int skippedRefusals, bool hasOutOfCombatMode) =
            ExtractScriptLines(session, selectedBranch, includeRefused, preserveRng);

        string sessionDir = Path.GetDirectoryName(session.Path) ?? dir;
        List<string> resolvedPartyFiles = session.Header.PartyFiles
            .Select(relative => Path.GetFullPath(relative, sessionDir))
            .ToList();
        string campaignPath = ResolveCampaignPath(parsed.Single("--campaign"), session.Header, workingDirectory);
        string? outPath = parsed.Single("--out") is string outArg
            ? Path.GetFullPath(outArg, workingDirectory)
            : null;

        List<string> warnings = [];
        if (session.Header.LoadedFromSlot is string loadedSlot)
        {
            warnings.Add($"Session started from save slot '{loadedSlot}'; replay from that save with --load {loadedSlot} --store .runtime/persistence instead of --seed.");
        }

        if (selectedBranch is > 0 && session.Header.LoadedFromSlot is null)
        {
            warnings.Add($"Exported branch {selectedBranch} follows an in-session save reload; start from the reloaded save with --load if needed.");
        }

        if (session.HasDebugJumps)
        {
            warnings.Add("Session included debug-goto or debug-event jumps, which are omitted from player replay scripts.");
        }

        if (hasOutOfCombatMode)
        {
            warnings.Add("Session changed out-of-combat combat-mode preferences; pass --combat-control auto if the whole party fought automatically.");
        }

        string scriptArg = outPath ?? "<script.txt>";
        string playCommand = BuildPlayCommand(campaignPath, resolvedPartyFiles, session.Header, scriptArg);
        string scriptText = FormatScript(session.Header, selectedBranch, playCommand, warnings, scriptLines);

        if (outPath is not null)
        {
            try
            {
                if (Path.GetDirectoryName(outPath) is string parent && parent.Length > 0)
                {
                    Directory.CreateDirectory(parent);
                }

                File.WriteAllText(outPath, scriptText, Encoding.UTF8);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return Fail(output, "io", $"Could not write '{outPath}': {exception.Message}");
            }
        }

        if (output.Json)
        {
            output.WriteJson(new
            {
                ok = true,
                sessionPath = session.Path,
                sessionId = session.Header.SessionId,
                campaignId = session.Header.CampaignId,
                campaignPath,
                seed = session.Header.Seed,
                branch = selectedBranch?.ToString(CultureInfo.InvariantCulture) ?? "all",
                branches = session.MaxBranch + 1,
                matchedCommands,
                skippedRefusals,
                lineCount = scriptLines.Count,
                partyFiles = resolvedPartyFiles,
                scriptPath = outPath,
                playCommand,
                warnings,
                scriptLines,
            });
            return TalesCli.Ok;
        }

        if (outPath is null)
        {
            output.Line(scriptText.TrimEnd('\n'));
            return TalesCli.Ok;
        }

        output.Line($"Exported {scriptLines.Count} script line{(scriptLines.Count == 1 ? "" : "s")} from {session.Header.SessionId} (branch {selectedBranch?.ToString(CultureInfo.InvariantCulture) ?? "all"}, skipped {skippedRefusals} refusal{(skippedRefusals == 1 ? "" : "s")}) to {outPath}");
        foreach (string warning in warnings)
        {
            output.Line($"Note: {warning}");
        }

        output.Line($"Run: {playCommand}");
        return TalesCli.Ok;
    }

    private static (List<string> ScriptLines, int MatchedCommands, int SkippedRefusals, bool HasOutOfCombatMode) ExtractScriptLines(
        ParsedSession session,
        int? selectedBranch,
        bool includeRefused,
        bool preserveRng)
    {
        List<string> scriptLines = [];
        int matchedCommands = 0;
        int skippedRefusals = 0;
        bool hasOutOfCombatMode = false;

        foreach (CommandEntry entry in session.Commands)
        {
            if (selectedBranch is int wantedBranch && entry.Branch != wantedBranch)
            {
                continue;
            }

            matchedCommands++;
            if (!entry.Accepted)
            {
                if (!includeRefused)
                {
                    skippedRefusals++;
                    if (preserveRng && NeedsRngSlotPlaceholder(entry))
                    {
                        scriptLines.Add("status");
                    }

                    continue;
                }
            }

            if (entry.Action == "combat-mode" && entry.ScriptLines.Count == 0 && entry.Accepted)
            {
                hasOutOfCombatMode = true;
            }

            foreach (string line in entry.ScriptLines)
            {
                if (!string.IsNullOrWhiteSpace(line))
                {
                    scriptLines.Add(line.Trim());
                }
            }
        }

        return (scriptLines, matchedCommands, skippedRefusals, hasOutOfCombatMode);
    }

    private static int RunWatch(IEnumerable<string> args, Output output, string workingDirectory, DomainRegistry domains)
    {
        (Arguments parsed, string? error) = Arguments.Parse(
            args,
            [
                "--from", "--until", "--step", "--delay", "--settle-ms",
                "--screenshots", "--movie", "--fps", "--width", "--height",
                "--instance", "--origin", "--workspace", "--campaign",
                "--branch", "--dir",
            ],
            ["--milestones", "--include-refused", "--no-preserve-rng", "--keep-alive"]);
        if (error is null && parsed.Positionals.Count != 1)
        {
            error = "Usage: tales replay watch <session.jsonl | session-id | latest> [options]";
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        if (!TryParseIntOption(parsed.Single("--from"), 0, 0, int.MaxValue, "--from", out int fromStep, out string? numErr)
            || !TryParseOptionalIntOption(parsed.Single("--until"), 0, int.MaxValue, "--until", out int? untilStepOpt, out numErr)
            || !TryParseIntOption(parsed.Single("--step"), 1, 1, 100_000, "--step", out int stepStride, out numErr)
            || !TryParseOptionalIntOption(parsed.Single("--delay"), 0, 60_000, "--delay", out int? delayMsOpt, out numErr)
            || !TryParseIntOption(parsed.Single("--settle-ms"), 220, 0, 10_000, "--settle-ms", out int settleMs, out numErr)
            || !TryParseIntOption(parsed.Single("--width"), 1280, 320, 3840, "--width", out int width, out numErr)
            || !TryParseIntOption(parsed.Single("--height"), 720, 240, 2160, "--height", out int height, out numErr))
        {
            return output.UsageError(numErr!);
        }

        double fps = 3.0;
        if (parsed.Single("--fps") is string fpsText
            && (!double.TryParse(fpsText, NumberStyles.Float, CultureInfo.InvariantCulture, out fps) || fps <= 0 || fps > 60))
        {
            return output.UsageError("--fps must be a number between 0.25 and 60.");
        }

        string dir = parsed.Single("--dir") is string explicitDir
            ? Path.GetFullPath(explicitDir, workingDirectory)
            : DefaultSessionsDirectory(workingDirectory);

        (string? sessionPath, string? resolveError) = ResolveSessionFile(parsed.Positionals[0], dir, workingDirectory);
        if (resolveError is not null || sessionPath is null)
        {
            return Fail(output, "session", resolveError ?? "Session log not found.");
        }

        if (!TryParseSession(sessionPath, out ParsedSession? session, out string? parseError) || session is null)
        {
            return Fail(output, "parse", parseError ?? $"Could not parse {sessionPath}.");
        }

        string branchArg = (parsed.Single("--branch") ?? "latest").Trim().ToLowerInvariant();
        int? selectedBranch;
        if (branchArg == "latest")
        {
            selectedBranch = session.MaxBranch;
        }
        else if (branchArg == "all")
        {
            selectedBranch = null;
        }
        else if (int.TryParse(branchArg, NumberStyles.Integer, CultureInfo.InvariantCulture, out int branchNumber)
            && branchNumber >= 0
            && branchNumber <= session.MaxBranch)
        {
            selectedBranch = branchNumber;
        }
        else
        {
            return output.UsageError($"--branch must be 'latest', 'all', or a branch number from 0 to {session.MaxBranch}, not '{branchArg}'.");
        }

        bool includeRefused = parsed.Has("--include-refused");
        bool preserveRng = !parsed.Has("--no-preserve-rng");
        bool milestonesOnly = parsed.Has("--milestones");
        bool keepAlive = parsed.Has("--keep-alive");

        (List<string> scriptLines, _, int skippedRefusals, _) =
            ExtractScriptLines(session, selectedBranch, includeRefused, preserveRng);

        (int clampedFrom, int clampedUntil, string? rangeErr) = SliceRange(scriptLines.Count, fromStep, untilStepOpt);
        if (rangeErr is not null)
        {
            return output.UsageError(rangeErr);
        }

        string? screenshotsDir = parsed.Single("--screenshots") is string ssArg
            ? Path.GetFullPath(ssArg, workingDirectory)
            : null;
        string? moviePath = parsed.Single("--movie") is string movArg
            ? Path.GetFullPath(movArg, workingDirectory)
            : null;
        bool wantCapture = screenshotsDir is not null || moviePath is not null;
        int delayMs = delayMsOpt ?? (wantCapture ? 0 : 350);

        if (moviePath is not null && ReplayMovieEncoder.FindFfmpeg() is null)
        {
            return Fail(output, "ffmpeg", "Could not find `ffmpeg` on PATH (required for --movie).");
        }

        string sessionDir = Path.GetDirectoryName(session.Path) ?? dir;
        List<string> resolvedPartyFiles = session.Header.PartyFiles
            .Select(relative => Path.GetFullPath(relative, sessionDir))
            .ToList();
        string campaignPath = ResolveCampaignPath(parsed.Single("--campaign"), session.Header, workingDirectory);
        string resolvedCampaignFull = Path.GetFullPath(campaignPath, workingDirectory);

        List<string> workspaces = parsed.All("--workspace")
            .Select(ws => Path.GetFullPath(ws, workingDirectory))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (InferWorkspaceRoot(resolvedCampaignFull) is string inferredWs
            && !workspaces.Contains(inferredWs, StringComparer.Ordinal))
        {
            workspaces.Add(inferredWs);
        }

        // Resolve or auto-spawn the graphical host.
        string? explicitOrigin = parsed.Single("--origin");
        string? explicitInstance = parsed.Single("--instance");
        PlaytestCommand.StagedSessionRecord? spawnedHost = null;
        string? origin = null;
        string? persistenceRoot = null;
        string? tempCaptureDir = null;

        try
        {
            if (!string.IsNullOrWhiteSpace(explicitOrigin) || !string.IsNullOrWhiteSpace(explicitInstance))
            {
                List<PlaytestSession.SessionInfo> discovered = PlaytestSession.DiscoverRunningSessions();
                (string? foundOrigin, string? originErr) = LiveCommand.ResolveOrigin(explicitOrigin, explicitInstance, discovered);
                if (originErr is not null || foundOrigin is null)
                {
                    return Fail(output, "session", originErr ?? "Could not resolve running host.");
                }

                origin = foundOrigin;
                PlaytestCommand.StagedSessionRecord? stagedMatch = PlaytestCommand.ListLiveRecords()
                    .FirstOrDefault(r => string.Equals(r.Url.TrimEnd('/'), origin.TrimEnd('/'), StringComparison.OrdinalIgnoreCase)
                        || (!string.IsNullOrWhiteSpace(explicitInstance) && string.Equals(r.Instance, explicitInstance.Trim(), StringComparison.OrdinalIgnoreCase)));
                persistenceRoot = stagedMatch?.PersistenceRoot
                    ?? (Directory.Exists(Path.Combine(workingDirectory, ".runtime", "persistence"))
                        ? Path.Combine(workingDirectory, ".runtime", "persistence")
                        : null);
            }
            else
            {
                string watchInstance = $"replay-watch-{Guid.NewGuid():N}"[..20];
                (PlaytestCommand.StagedSessionRecord? record, string? spawnErr) = PlaytestCommand.SpawnIsolatedHost(
                    watchInstance,
                    workspaces,
                    label: $"replay:{session.Header.SessionId}");
                if (spawnErr is not null || record is null)
                {
                    return Fail(output, "host", spawnErr ?? "Could not spawn staged playtest host.");
                }

                spawnedHost = record;
                origin = record.Url;
                persistenceRoot = record.PersistenceRoot;
            }

            // Initialize the graphical host at `clampedFrom` — using instant headless seek via
            // `tales play --save ... --store` whenever seeking forward or using a rolled starting party.
            bool needsHeadlessSeek = clampedFrom > 0
                || (!session.Header.HasFixedStartingParty && resolvedPartyFiles.Count > 0)
                || session.Header.LoadedFromSlot is not null;

            bool loadedViaCheckpoint = false;
            if (needsHeadlessSeek && persistenceRoot is not null && (Directory.Exists(resolvedCampaignFull) || File.Exists(resolvedCampaignFull)))
            {
                string seekError = PrepareCheckpointSave(
                    domains,
                    resolvedCampaignFull,
                    workspaces,
                    resolvedPartyFiles,
                    session.Header,
                    scriptLines.Take(clampedFrom).ToList(),
                    persistenceRoot,
                    workingDirectory);
                if (string.IsNullOrEmpty(seekError))
                {
                    string loadPayload = new JsonObject { ["action"] = "load", ["slot"] = "replay-watch-seek" }.ToJsonString();
                    (int loadExit, string loadOut, string loadErr) = PlaytestSession.RunLiveDebug(
                        origin,
                        $"tales.act {LiveCommand.QuoteDebugArg(loadPayload)}",
                        timeoutMs: 20_000);
                    if (loadExit == 0)
                    {
                        loadedViaCheckpoint = true;
                    }
                    else if (!output.Json)
                    {
                        output.Line($"[replay watch] Note: checkpoint load fell back to live start ({(string.IsNullOrWhiteSpace(loadErr) ? loadOut : loadErr).Trim()}).");
                    }
                }
                else if (!output.Json)
                {
                    output.Line($"[replay watch] Note: headless seek skipped ({seekError}); stepping live from 0.");
                }
            }

            if (!loadedViaCheckpoint)
            {
                string openPayload = new JsonObject
                {
                    ["action"] = "open",
                    ["campaign"] = session.Header.CampaignId,
                    ["seed"] = session.Header.Seed,
                }.ToJsonString();
                (int openExit, string openOut, string openErr) = PlaytestSession.RunLiveDebug(
                    origin,
                    $"tales.act {LiveCommand.QuoteDebugArg(openPayload)}",
                    timeoutMs: 20_000);
                if (openExit != 0)
                {
                    string startCmd = $"tales.start {LiveCommand.QuoteDebugArg(session.Header.CampaignId)} {session.Header.Seed}";
                    (int startExit, string startOut, string startErr) = PlaytestSession.RunLiveDebug(origin, startCmd, timeoutMs: 20_000);
                    if (startExit != 0)
                    {
                        return Fail(output, "start", $"Could not open campaign '{session.Header.CampaignId}' on {origin}: {(string.IsNullOrWhiteSpace(startErr) ? startOut : startErr).Trim()}");
                    }
                }

                // Fallback slow-forward if checkpoint seek wasn't available and clampedFrom > 0.
                for (int i = 0; i < clampedFrom; i++)
                {
                    _ = PlaytestSession.RunLiveDebug(origin, $"tales.play {LiveCommand.QuoteDebugArg(scriptLines[i])}", timeoutMs: 15_000);
                }
            }

            if (!output.Json)
            {
                output.Line($"[replay watch] {session.Header.SessionId} ({session.Header.CampaignId}, seed {session.Header.Seed})");
                output.Line($"[replay watch] Host: {origin} | range: {clampedFrom}..{clampedUntil} of {scriptLines.Count} steps{(loadedViaCheckpoint && clampedFrom > 0 ? " (fast-forwarded headlessly)" : "")}");
            }

            string? captureDir = screenshotsDir;
            if (captureDir is null && moviePath is not null)
            {
                tempCaptureDir = Path.Combine(Path.GetTempPath(), $"tales-replay-frames-{Guid.NewGuid():N}");
                captureDir = tempCaptureDir;
            }

            if (captureDir is not null)
            {
                Directory.CreateDirectory(captureDir);
            }

            string? browserErr = null;
            using ReplayBrowserCapture? browser = wantCapture
                ? StartCaptureBrowser(origin, width, height, out browserErr)
                : null;
            if (wantCapture && browser is null)
            {
                return Fail(output, "capture", browserErr ?? "Could not start headless Chromium capture.");
            }

            List<WatchFrameRecord> frames = [];
            List<string> framePaths = [];
            WatchStateSnapshot prevState = ProbeWatchState(origin);
            int replayedSteps = 0;
            int refusals = 0;

            if (browser is not null && captureDir is not null)
            {
                if (settleMs > 0)
                {
                    Thread.Sleep(settleMs);
                }

                string initName = $"step-{clampedFrom:D4}.png";
                string initPath = Path.Combine(captureDir, initName);
                if (browser.CapturePng(initPath) is string capErr)
                {
                    return Fail(output, "capture", capErr);
                }

                framePaths.Add(initPath);
                frames.Add(new WatchFrameRecord(
                    Index: 0,
                    Step: clampedFrom,
                    File: initName,
                    Command: clampedFrom > 0 ? $"<checkpoint step {clampedFrom}>" : "<start>",
                    Milestone: "start",
                    Screen: prevState.Screen,
                    Area: prevState.Area,
                    X: prevState.X,
                    Y: prevState.Y,
                    Facing: prevState.Facing,
                    CombatRound: prevState.CombatRound,
                    Ended: prevState.Ended));
            }

            for (int i = clampedFrom; i < clampedUntil; i++)
            {
                int stepNum = i + 1;
                string cmd = scriptLines[i];
                (int playExit, string playOut, string playErr) = PlaytestSession.RunLiveDebug(
                    origin,
                    $"tales.play {LiveCommand.QuoteDebugArg(cmd)}",
                    timeoutMs: 15_000);
                replayedSteps++;
                if (playExit != 0)
                {
                    refusals++;
                }

                WatchStateSnapshot curState = ProbeWatchState(origin);
                string? milestone = DetectMilestone(prevState, curState);
                bool isLast = stepNum == clampedUntil;
                bool onStride = ((stepNum - clampedFrom) % stepStride) == 0;
                bool shouldCapture = browser is not null && captureDir is not null && (
                    (!milestonesOnly && (onStride || isLast))
                    || (milestonesOnly && (milestone is not null || isLast || (stepStride > 1 && onStride))));

                if (!output.Json && (!wantCapture || milestone is not null || isLast || stepNum % 25 == 0))
                {
                    string loc = curState.Area is not null ? $" [{curState.Area} {curState.X},{curState.Y} {curState.Facing}]" : "";
                    string tag = milestone is not null ? $" *({milestone})*" : "";
                    output.Line($"  step {stepNum}/{clampedUntil}: {cmd}{loc}{tag}");
                }

                if (shouldCapture)
                {
                    if (settleMs > 0)
                    {
                        Thread.Sleep(settleMs);
                    }

                    string fileName = $"step-{stepNum:D4}.png";
                    string filePath = Path.Combine(captureDir!, fileName);
                    if (browser!.CapturePng(filePath) is string capErr)
                    {
                        return Fail(output, "capture", capErr);
                    }

                    framePaths.Add(filePath);
                    frames.Add(new WatchFrameRecord(
                        Index: frames.Count,
                        Step: stepNum,
                        File: fileName,
                        Command: cmd,
                        Milestone: milestone,
                        Screen: curState.Screen,
                        Area: curState.Area,
                        X: curState.X,
                        Y: curState.Y,
                        Facing: curState.Facing,
                        CombatRound: curState.CombatRound,
                        Ended: curState.Ended));
                }

                prevState = curState;
                if (delayMs > 0 && !isLast)
                {
                    Thread.Sleep(delayMs);
                }
            }

            if (moviePath is not null)
            {
                if (ReplayMovieEncoder.EncodeMp4(framePaths, moviePath, fps) is string encErr)
                {
                    return Fail(output, "movie", encErr);
                }
            }

            string? manifestPath = null;
            if (screenshotsDir is not null)
            {
                manifestPath = Path.Combine(screenshotsDir, "manifest.json");
                var manifest = new
                {
                    sessionId = session.Header.SessionId,
                    campaignId = session.Header.CampaignId,
                    seed = session.Header.Seed,
                    branch = selectedBranch?.ToString(CultureInfo.InvariantCulture) ?? "all",
                    from = clampedFrom,
                    until = clampedUntil,
                    totalSteps = scriptLines.Count,
                    replayedSteps,
                    skippedRefusals,
                    fps,
                    width,
                    height,
                    movie = moviePath,
                    frames,
                };
                File.WriteAllText(
                    manifestPath,
                    JsonSerializer.Serialize(manifest, new JsonSerializerOptions
                    {
                        WriteIndented = true,
                        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                    }) + "\n",
                    Encoding.UTF8);
            }

            // A recording that goes on past a failed wake has dealt with it; one that ends there replays to the failure.
            string? endedBadly = prevState.TimeStopped
                ?? (prevState.Screen == "unknown" ? "The game's state could not be read after the last step, so whether it replayed is not known." : null);
            if (output.Json)
            {
                output.WriteJson(new
                {
                    ok = endedBadly is null,
                    error = endedBadly,
                    sessionId = session.Header.SessionId,
                    campaignId = session.Header.CampaignId,
                    seed = session.Header.Seed,
                    origin,
                    keepAlive = keepAlive && spawnedHost is not null,
                    instance = spawnedHost?.Instance ?? explicitInstance,
                    from = clampedFrom,
                    until = clampedUntil,
                    totalSteps = scriptLines.Count,
                    replayedSteps,
                    refusals,
                    loadedViaCheckpoint,
                    screenshotsDir,
                    manifestPath,
                    frameCount = frames.Count,
                    moviePath,
                    finalState = prevState,
                });
            }
            else
            {
                output.Line($"Replayed {replayedSteps} step{(replayedSteps == 1 ? "" : "s")} ({clampedFrom}..{clampedUntil} of {scriptLines.Count}).");
                if (screenshotsDir is not null)
                {
                    output.Line($"Screenshots: {frames.Count} PNGs + manifest -> {screenshotsDir}");
                }

                if (moviePath is not null)
                {
                    output.Line($"Movie: {moviePath} ({frames.Count} frames @ {fps.ToString("0.##", CultureInfo.InvariantCulture)} fps)");
                }

                if (keepAlive && spawnedHost is not null)
                {
                    output.Line($"Host left running at {origin} (instance '{spawnedHost.Instance}'). Stop with: tales playtest stop {spawnedHost.Instance}");
                }

                if (endedBadly is not null)
                {
                    output.Line($"error: {endedBadly}");
                }
            }

            return endedBadly is null ? TalesCli.Ok : TalesCli.Invalid;
        }
        finally
        {
            if (spawnedHost is not null && !keepAlive)
            {
                PlaytestCommand.StopStagedRecord(spawnedHost);
            }

            if (tempCaptureDir is not null)
            {
                try
                {
                    if (Directory.Exists(tempCaptureDir))
                    {
                        Directory.Delete(tempCaptureDir, recursive: true);
                    }
                }
                catch
                {
                }
            }
        }
    }

    private static ReplayBrowserCapture? StartCaptureBrowser(string origin, int width, int height, out string? error)
    {
        (ReplayBrowserCapture? browser, string? startErr) = ReplayBrowserCapture.Start(width, height);
        if (startErr is not null || browser is null)
        {
            error = startErr;
            return null;
        }

        string? navErr = browser.NavigateAndWaitReady(origin);
        if (navErr is not null)
        {
            browser.Dispose();
            error = navErr;
            return null;
        }

        error = null;
        return browser;
    }

    private static string PrepareCheckpointSave(
        DomainRegistry domains,
        string campaignPath,
        IReadOnlyList<string> workspaces,
        IReadOnlyList<string> partyFiles,
        SessionHeader header,
        IReadOnlyList<string> prefixLines,
        string persistenceRoot,
        string workingDirectory)
    {
        string tempScript = Path.Combine(Path.GetTempPath(), $"tales-replay-seek-{Guid.NewGuid():N}.script");
        try
        {
            File.WriteAllLines(tempScript, prefixLines, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            List<string> playArgs = ["--campaign", campaignPath];

            HashSet<string> moduleDirs = new(StringComparer.Ordinal);
            if (Path.GetDirectoryName(campaignPath) is string campParent && Directory.Exists(campParent))
            {
                moduleDirs.Add(campParent);
            }

            foreach (string ws in workspaces)
            {
                string wsMods = Path.Combine(ws, "modules");
                if (Directory.Exists(wsMods))
                {
                    moduleDirs.Add(wsMods);
                }
            }

            foreach (string modDir in moduleDirs)
            {
                playArgs.Add("--modules");
                playArgs.Add(modDir);
            }

            foreach (string ext in header.Extensions)
            {
                playArgs.Add("--extension");
                playArgs.Add(ext);
            }

            if (header.LoadedFromSlot is string loadedSlot)
            {
                playArgs.Add("--load");
                playArgs.Add(loadedSlot);
            }
            else
            {
                playArgs.Add("--seed");
                playArgs.Add(header.Seed);
                if (!header.HasFixedStartingParty && partyFiles.Count > 0)
                {
                    playArgs.Add("--party");
                    playArgs.Add(string.Join(',', partyFiles));
                }
            }

            playArgs.Add("--combat-control");
            playArgs.Add("manual");
            playArgs.Add("--script");
            playArgs.Add(tempScript);
            playArgs.Add("--save");
            playArgs.Add("replay-watch-seek");
            playArgs.Add("--store");
            playArgs.Add(persistenceRoot);

            StringWriter sink = new();
            Output quiet = new(sink, workingDirectory, json: false);
            int code = PlayCommand.Run(playArgs, quiet, workingDirectory, domains);
            return code == TalesCli.Ok ? "" : sink.ToString().Trim();
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
        finally
        {
            try
            {
                if (File.Exists(tempScript))
                {
                    File.Delete(tempScript);
                }
            }
            catch
            {
            }
        }
    }

    private static WatchStateSnapshot ProbeWatchState(string origin)
    {
        (int exitCode, string stdout, _) = PlaytestSession.RunLiveDebug(
            origin,
            $"tales.observe {LiveCommand.QuoteDebugArg(WatchSections)}",
            timeoutMs: 10_000);
        if (exitCode != 0)
        {
            return new WatchStateSnapshot("unknown", null, null, null, null, null, false);
        }

        return PlaytestSession.ExtractJsonPayload(stdout) is string observed
            ? ReadWatchState(observed)
            : new WatchStateSnapshot("unknown", null, null, null, null, null, false);
    }

    /// <summary>What a watched replay asks <c>tales.observe</c> for after each step.</summary>
    internal const string WatchSections = "screen,position,status,fight,simulations";

    internal static WatchStateSnapshot ReadWatchState(string observed)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(observed);
            JsonElement root = doc.RootElement;
            string screen = StringOr(root, "screen", "unknown");
            string? area = null;
            int? x = null;
            int? y = null;
            string? facing = null;
            if (root.TryGetProperty("position", out JsonElement pos) && pos.ValueKind == JsonValueKind.Object)
            {
                if (pos.TryGetProperty("area", out JsonElement a) && a.ValueKind == JsonValueKind.String)
                {
                    area = a.GetString();
                }

                if (pos.TryGetProperty("x", out JsonElement xEl) && xEl.ValueKind == JsonValueKind.Number && xEl.TryGetDouble(out double xv))
                {
                    x = (int)Math.Round(xv);
                }

                if (pos.TryGetProperty("y", out JsonElement yEl) && yEl.ValueKind == JsonValueKind.Number && yEl.TryGetDouble(out double yv))
                {
                    y = (int)Math.Round(yv);
                }

                if (pos.TryGetProperty("facing", out JsonElement fEl) && fEl.ValueKind == JsonValueKind.String)
                {
                    facing = fEl.GetString();
                }
            }

            int? combatRound = null;
            if (root.TryGetProperty("fight", out JsonElement fight) && fight.ValueKind == JsonValueKind.Object
                && fight.TryGetProperty("round", out JsonElement rEl) && rEl.TryGetInt32(out int rv))
            {
                combatRound = rv;
            }

            bool ended = root.TryGetProperty("status", out JsonElement status) && status.ValueKind == JsonValueKind.Object
                && status.TryGetProperty("ended", out JsonElement endEl) && endEl.ValueKind == JsonValueKind.True;

            string? timeStopped = root.TryGetProperty("slices", out JsonElement slices)
                && slices.TryGetProperty("simulations", out JsonElement simulations) && simulations.ValueKind == JsonValueKind.Object
                && simulations.TryGetProperty("failure", out JsonElement failure) && failure.ValueKind == JsonValueKind.Object
                    ? $"Time stopped at {StringOr(failure, "date", "")}: {StringOr(failure, "simulation", "")} \"{StringOr(failure, "group", "")}\" failed: {StringOr(failure, "cause", "")}"
                    : null;

            return new WatchStateSnapshot(screen, area, x, y, facing, combatRound, ended, timeStopped);
        }
        catch
        {
            return new WatchStateSnapshot("unknown", null, null, null, null, null, false);
        }
    }

    internal static string? DetectMilestone(WatchStateSnapshot previous, WatchStateSnapshot current)
    {
        if (!previous.Ended && current.Ended)
        {
            return "ended";
        }

        if (!string.Equals(previous.Screen, current.Screen, StringComparison.OrdinalIgnoreCase))
        {
            return $"screen:{current.Screen}";
        }

        if (current.Area is not null
            && previous.Area is not null
            && !string.Equals(previous.Area, current.Area, StringComparison.OrdinalIgnoreCase))
        {
            return $"area:{current.Area}";
        }

        if (current.CombatRound is int r && r != previous.CombatRound)
        {
            return $"combat-round:{r}";
        }

        return null;
    }

    internal static (int From, int Until, string? Error) SliceRange(int totalSteps, int requestedFrom, int? requestedUntil)
    {
        if (requestedFrom < 0)
        {
            return (0, 0, "--from must be >= 0.");
        }

        if (requestedFrom > totalSteps)
        {
            return (0, 0, $"--from {requestedFrom} exceeds total replay steps ({totalSteps}).");
        }

        int until = requestedUntil is int u ? Math.Min(u, totalSteps) : totalSteps;
        if (until < requestedFrom)
        {
            return (0, 0, $"--until ({until}) must be >= --from ({requestedFrom}).");
        }

        return (requestedFrom, until, null);
    }

    internal static string? InferWorkspaceRoot(string campaignFullPath)
    {
        string normalized = campaignFullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (Path.GetDirectoryName(normalized) is not string parent)
        {
            return null;
        }

        if (!string.Equals(Path.GetFileName(parent), "modules", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string? wsRoot = Path.GetDirectoryName(parent);
        return wsRoot is not null && Directory.Exists(wsRoot) ? wsRoot : null;
    }

    private static bool TryParseIntOption(string? raw, int fallback, int min, int max, string name, out int value, out string? error)
    {
        value = fallback;
        error = null;
        if (raw is null)
        {
            return true;
        }

        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) || parsed < min || parsed > max)
        {
            error = $"{name} must be an integer between {min} and {max}, not '{raw}'.";
            return false;
        }

        value = parsed;
        return true;
    }

    private static bool TryParseOptionalIntOption(string? raw, int min, int max, string name, out int? value, out string? error)
    {
        value = null;
        error = null;
        if (raw is null)
        {
            return true;
        }

        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) || parsed < min || parsed > max)
        {
            error = $"{name} must be an integer between {min} and {max}, not '{raw}'.";
            return false;
        }

        value = parsed;
        return true;
    }

    private static bool NeedsRngSlotPlaceholder(CommandEntry entry)
    {
        if (entry.Action != "play" || entry.Screen != "play" || entry.ScriptLines.Count == 0)
        {
            return false;
        }

        if (entry.Refusal is string refusal
            && (refusal.Contains("adventure has ended", StringComparison.OrdinalIgnoreCase)
                || refusal.Contains("Continue past the fight", StringComparison.OrdinalIgnoreCase)
                || refusal.Contains("combat is waiting", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        return true;
    }

    private static string FormatScript(
        SessionHeader header,
        int? selectedBranch,
        string playCommand,
        IReadOnlyList<string> warnings,
        IReadOnlyList<string> scriptLines)
    {
        StringBuilder builder = new();
        builder.Append("# Exported from session ").AppendLine(header.SessionId);
        builder.Append("# Campaign: ").Append(header.CampaignId).Append(" (seed ").Append(header.Seed).AppendLine(")");
        builder.Append("# Branch: ").AppendLine(selectedBranch?.ToString(CultureInfo.InvariantCulture) ?? "all");
        builder.Append("# Replay: ").AppendLine(playCommand);
        foreach (string warning in warnings)
        {
            builder.Append("# Note: ").AppendLine(warning);
        }

        builder.AppendLine();
        foreach (string line in scriptLines)
        {
            builder.AppendLine(line);
        }

        return builder.ToString();
    }

    private static string BuildPlayCommand(
        string campaignPath,
        IReadOnlyList<string> partyFiles,
        SessionHeader header,
        string scriptPath)
    {
        List<string> parts =
        [
            "tales",
            "play",
            "--campaign",
            ShellQuote(campaignPath),
        ];
        if (!header.HasFixedStartingParty && partyFiles.Count > 0)
        {
            parts.Add("--party");
            parts.Add(ShellQuote(string.Join(',', partyFiles)));
        }

        foreach (string ext in header.Extensions)
        {
            parts.Add("--extension");
            parts.Add(ShellQuote(ext));
        }

        if (header.LoadedFromSlot is string loadedSlot)
        {
            parts.Add("--load");
            parts.Add(ShellQuote(loadedSlot));
            parts.Add("--store");
            parts.Add(".runtime/persistence");
        }
        else
        {
            parts.Add("--seed");
            parts.Add(header.Seed);
        }

        parts.Add("--combat-control");
        parts.Add("manual");
        parts.Add("--script");
        parts.Add(ShellQuote(scriptPath));
        parts.Add("--fail-on-refusal");
        return string.Join(' ', parts);
    }

    private static string ShellQuote(string value)
    {
        if (value.Length == 0 || value.Any(ch => char.IsWhiteSpace(ch) || ch is '"' or '\'' or '\\' or '$'))
        {
            return $"\"{value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)}\"";
        }

        return value;
    }

    private static string ResolveCampaignPath(string? explicitCampaign, SessionHeader header, string workingDirectory)
    {
        if (!string.IsNullOrWhiteSpace(explicitCampaign))
        {
            return explicitCampaign.Trim();
        }

        string repoModule = Path.Combine(workingDirectory, "modules", header.CampaignId);
        if (Directory.Exists(repoModule))
        {
            return Path.Combine("modules", header.CampaignId);
        }

        if (!string.IsNullOrWhiteSpace(header.CampaignBundle))
        {
            string bundleCandidate = Path.GetFullPath(header.CampaignBundle, workingDirectory);
            if (Directory.Exists(bundleCandidate) || File.Exists(bundleCandidate))
            {
                return header.CampaignBundle;
            }
        }

        string installedDir = InstalledModules.DefaultDirectory();
        if (Directory.Exists(installedDir))
        {
            string? rpak = Directory.GetFiles(installedDir, $"{header.CampaignId}-*.rpak")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
            if (rpak is not null)
            {
                return rpak;
            }
        }

        return Path.Combine("modules", header.CampaignId);
    }

    private static (string? Path, string? Error) ResolveSessionFile(string target, string sessionsDir, string workingDirectory)
    {
        string trimmed = target.Trim();
        if (string.Equals(trimmed, "latest", StringComparison.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(sessionsDir))
            {
                return (null, $"No sessions directory found at {sessionsDir}.");
            }

            string? latest = Directory.GetFiles(sessionsDir, "*.jsonl")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
            return latest is null
                ? (null, $"No recorded .jsonl sessions found in {sessionsDir}.")
                : (latest, null);
        }

        string direct = Path.GetFullPath(trimmed, workingDirectory);
        if (File.Exists(direct))
        {
            return (direct, null);
        }

        string inDir = Path.Combine(sessionsDir, trimmed);
        if (File.Exists(inDir))
        {
            return (inDir, null);
        }

        string withExt = Path.Combine(sessionsDir, $"{trimmed}.jsonl");
        if (File.Exists(withExt))
        {
            return (withExt, null);
        }

        return (null, $"Session log '{target}' not found (checked {direct} and {sessionsDir}).");
    }

    private static bool TryParseSession(string path, out ParsedSession? session, out string? error)
    {
        session = null;
        error = null;
        try
        {
            SessionHeader? header = null;
            int maxBranch = 0;
            bool hasDebugJumps = false;
            List<CommandEntry> commands = [];
            int lineNumber = 0;

            foreach (string rawLine in File.ReadLines(path))
            {
                lineNumber++;
                string trimmed = rawLine.Trim();
                if (trimmed.Length == 0)
                {
                    continue;
                }

                using JsonDocument doc = JsonDocument.Parse(trimmed);
                JsonElement root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                string type = root.TryGetProperty("type", out JsonElement typeEl) && typeEl.ValueKind == JsonValueKind.String
                    ? typeEl.GetString()!
                    : "";

                if (type == "session")
                {
                    header = new SessionHeader(
                        SessionId: StringOr(root, "sessionId", Path.GetFileNameWithoutExtension(path)),
                        CampaignId: StringOr(root, "campaignId", "campaign"),
                        CampaignBundle: StringOr(root, "campaignBundle", ""),
                        CampaignName: StringOr(root, "campaignName", ""),
                        Seed: StringOr(root, "seed", "1"),
                        Extensions: StringArray(root, "extensions"),
                        HasFixedStartingParty: root.TryGetProperty("hasFixedStartingParty", out JsonElement fixedEl) && fixedEl.ValueKind == JsonValueKind.True,
                        PartyFiles: StringArray(root, "partyFiles"),
                        LoadedFromSlot: root.TryGetProperty("loadedFromSlot", out JsonElement slotEl) && slotEl.ValueKind == JsonValueKind.String ? slotEl.GetString() : null,
                        StartedAt: StringOr(root, "startedAt", ""));
                }
                else if (type == "branch")
                {
                    if (root.TryGetProperty("branch", out JsonElement brEl) && brEl.TryGetInt32(out int branch))
                    {
                        maxBranch = Math.Max(maxBranch, branch);
                    }
                }
                else if (type == "command")
                {
                    ulong seq = root.TryGetProperty("seq", out JsonElement seqEl) && seqEl.TryGetUInt64(out ulong parsedSeq) ? parsedSeq : 0;
                    int branch = root.TryGetProperty("branch", out JsonElement brEl) && brEl.TryGetInt32(out int parsedBranch) ? parsedBranch : 0;
                    maxBranch = Math.Max(maxBranch, branch);
                    string action = StringOr(root, "action", "");
                    if (action is "debug-goto" or "debug-event")
                    {
                        hasDebugJumps = true;
                    }

                    bool accepted = !root.TryGetProperty("accepted", out JsonElement accEl) || accEl.ValueKind != JsonValueKind.False;
                    string? refusal = root.TryGetProperty("refusal", out JsonElement refEl) && refEl.ValueKind == JsonValueKind.String ? refEl.GetString() : null;

                    commands.Add(new CommandEntry(
                        Seq: seq,
                        Branch: branch,
                        Screen: StringOr(root, "screen", ""),
                        Seat: StringOr(root, "seat", ""),
                        Source: StringOr(root, "source", ""),
                        Action: action,
                        ScriptLines: StringArray(root, "script"),
                        Accepted: accepted,
                        Refusal: refusal));
                }
            }

            if (header is null)
            {
                error = $"{path}: missing session header line.";
                return false;
            }

            session = new ParsedSession(path, header, maxBranch, commands, hasDebugJumps);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            error = $"{path}: {exception.Message}";
            return false;
        }
    }

    private static string StringOr(JsonElement obj, string name, string fallback) =>
        obj.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String && value.GetString() is string text
            ? text
            : fallback;

    private static List<string> StringArray(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out JsonElement value) || value.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        List<string> items = [];
        foreach (JsonElement entry in value.EnumerateArray())
        {
            if (entry.ValueKind == JsonValueKind.String && entry.GetString() is string text)
            {
                items.Add(text);
            }
        }

        return items;
    }

    private static int Fail(Output output, string rule, string message)
    {
        if (output.Json)
        {
            output.WriteJson(new { ok = false, rule, message });
        }
        else
        {
            output.Line($"[{rule}] {message}");
        }

        return TalesCli.Invalid;
    }
}
