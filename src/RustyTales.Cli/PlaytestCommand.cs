using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RustyTales.Cli;

/// <summary>
/// <c>tales playtest</c>: stages a reusable <c>RustyTales.Game</c> CoreCLR product bundle once
/// (<c>stage</c>) and spawns fast, isolated <c>rusty-product-host</c> stream + live-debug instances
/// (<c>spawn</c>, <c>list</c>, <c>stop</c>, <c>status</c>) without running MSBuild on every launch.
/// Spawned instances register in a local session directory and are automatically discovered by
/// <c>tales live</c>.
/// </summary>
internal static partial class PlaytestCommand
{
    private const string Usage = """
        Usage:
          tales playtest stage [--project <csproj>] [--dir <stage-dir>] [--bind-host <addr>] [--configuration <Debug|Release>] [--json]
          tales playtest status [--dir <stage-dir>] [--json]
          tales playtest spawn [--instance <name>] [--workspace <dir>]... [--campaign <id>] [--seed <n>]
                               [--dir <stage-dir>] [--persistence-root <dir>] [--label <text>] [--json]
          tales playtest list [--json]
          tales playtest stop (<instance|id|port> | --all) [--json]

        Defaults:
          Stage dir:        $TALES_PLAYTEST_STAGE, else ~/.local/share/rusty-tales/staged-host/current
          Session records:  $TALES_PLAYTEST_SESSIONS, else ~/.local/state/rusty-tales/playtest-sessions
          Persistence base: $TALES_PLAYTEST_PERSISTENCE, else ~/.local/state/rusty-tales/playtest-persistence
        """;

    internal sealed record StagedSessionRecord(
        string Id,
        string Instance,
        string Label,
        int Pid,
        int Port,
        string Url,
        string StageDir,
        IReadOnlyList<string> Workspaces,
        string PersistenceRoot,
        string LogPath,
        string StartedAtUtc);

    internal sealed record StageMetadata(
        string StagedAtUtc,
        string? GitCommit,
        string GameProject,
        string BindHost,
        string Configuration,
        string HostBinary);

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
        List<string> rest = args.Skip(1).ToList();
        return sub switch
        {
            "stage" => RunStage(rest, output, workingDirectory),
            "status" => RunStatus(rest, output, workingDirectory),
            "spawn" => RunSpawn(rest, output, workingDirectory),
            "list" => RunList(rest, output),
            "stop" => RunStop(rest, output),
            _ => output.UsageError($"Unknown playtest subcommand '{sub}'.\n{Usage.TrimEnd()}"),
        };
    }

    internal static string DefaultStageDir()
    {
        if (Environment.GetEnvironmentVariable("TALES_PLAYTEST_STAGE") is string env && !string.IsNullOrWhiteSpace(env))
        {
            return Path.GetFullPath(env.Trim());
        }

        string dataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME") is string xdg && !string.IsNullOrWhiteSpace(xdg)
            ? xdg.Trim()
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
        return Path.Combine(dataHome, "rusty-tales", "staged-host", "current");
    }

    internal static string SessionsDir()
    {
        if (Environment.GetEnvironmentVariable("TALES_PLAYTEST_SESSIONS") is string env && !string.IsNullOrWhiteSpace(env))
        {
            return Path.GetFullPath(env.Trim());
        }

        string stateHome = Environment.GetEnvironmentVariable("XDG_STATE_HOME") is string xdg && !string.IsNullOrWhiteSpace(xdg)
            ? xdg.Trim()
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "state");
        return Path.Combine(stateHome, "rusty-tales", "playtest-sessions");
    }

    internal static string PersistenceBaseDir()
    {
        if (Environment.GetEnvironmentVariable("TALES_PLAYTEST_PERSISTENCE") is string env && !string.IsNullOrWhiteSpace(env))
        {
            return Path.GetFullPath(env.Trim());
        }

        string stateHome = Environment.GetEnvironmentVariable("XDG_STATE_HOME") is string xdg && !string.IsNullOrWhiteSpace(xdg)
            ? xdg.Trim()
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "state");
        return Path.Combine(stateHome, "rusty-tales", "playtest-persistence");
    }

    /// <summary>Returns all currently alive staged sessions as <see cref="PlaytestSession.SessionInfo"/> for <c>tales live</c> discovery.</summary>
    internal static List<PlaytestSession.SessionInfo> ListLiveSessionInfos() =>
        ListLiveRecords()
            .Select(r => new PlaytestSession.SessionInfo(
                r.Id,
                r.Url,
                r.Port,
                r.Pid,
                r.Instance,
                r.Label,
                ManagedByWorkbench: false))
            .ToList();

    /// <summary>Spawns an isolated staged host for internal callers (e.g. <c>tales replay watch</c>).</summary>
    internal static (StagedSessionRecord? Record, string? Error) SpawnIsolatedHost(
        string instance,
        IReadOnlyList<string> workspaces,
        string? persistenceRoot = null,
        string? stageDir = null,
        string? label = null)
    {
        string effectiveStageDir = string.IsNullOrWhiteSpace(stageDir) ? DefaultStageDir() : Path.GetFullPath(stageDir);
        if (!File.Exists(Path.Combine(effectiveStageDir, "product.json")))
        {
            return (null, $"No staged RustyTales.Game product found at {effectiveStageDir}. Run `tales playtest stage` once first.");
        }

        foreach (string ws in workspaces)
        {
            if (!Directory.Exists(ws))
            {
                return (null, $"Workspace directory '{ws}' does not exist.");
            }
        }

        string hostBinary = TryReadMetadata(effectiveStageDir)?.HostBinary ?? ContentPacker.FindProductHost();
        if (!Path.IsPathRooted(hostBinary) && !File.Exists(hostBinary))
        {
            hostBinary = ContentPacker.FindProductHost();
        }

        string effectivePersistence = string.IsNullOrWhiteSpace(persistenceRoot)
            ? Path.Combine(PersistenceBaseDir(), instance)
            : Path.GetFullPath(persistenceRoot);
        Directory.CreateDirectory(effectivePersistence);
        string sessionLogsDir = Path.Combine(effectivePersistence, "sessions");
        Directory.CreateDirectory(sessionLogsDir);
        string hostLogPath = Path.Combine(effectivePersistence, "host.log");
        TryDeleteFile(hostLogPath);

        (int pid, string? spawnError) = SpawnDetachedHost(hostBinary, effectiveStageDir, effectivePersistence, sessionLogsDir, workspaces, hostLogPath);
        if (spawnError is not null || pid <= 0)
        {
            return (null, spawnError ?? $"Failed to launch {hostBinary}.");
        }

        (string? url, int port, string? waitError) = WaitForListeningUrl(pid, hostLogPath, timeoutMs: 20_000);
        if (waitError is not null || url is null)
        {
            TerminateProcess(pid);
            return (null, waitError ?? "Staged host did not report a listening URL.");
        }

        StagedSessionRecord record = new(
            $"staged:{instance}",
            instance,
            string.IsNullOrWhiteSpace(label) ? $"staged:{instance}" : label,
            pid,
            port,
            url,
            effectiveStageDir,
            workspaces.ToList(),
            effectivePersistence,
            hostLogPath,
            DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        Directory.CreateDirectory(SessionsDir());
        File.WriteAllText(
            RecordPath(instance),
            JsonSerializer.Serialize(record, new JsonSerializerOptions { WriteIndented = true }));
        return (record, null);
    }

    /// <summary>Terminates a staged host spawned by <see cref="SpawnIsolatedHost"/> and removes its session record.</summary>
    internal static void StopStagedRecord(StagedSessionRecord record)
    {
        TerminateProcess(record.Pid);
        TryDeleteFile(RecordPath(record.Instance));
    }

    internal static List<StagedSessionRecord> ListLiveRecords()
    {
        string dir = SessionsDir();
        if (!Directory.Exists(dir))
        {
            return [];
        }

        List<StagedSessionRecord> live = [];
        foreach (string file in Directory.GetFiles(dir, "*.json").Order(StringComparer.Ordinal))
        {
            StagedSessionRecord? record = TryReadRecord(file);
            if (record is null || !IsProcessAlive(record.Pid))
            {
                TryDeleteFile(file);
                continue;
            }

            live.Add(record);
        }

        return live;
    }

    private static int RunStage(List<string> args, Output output, string workingDirectory)
    {
        string? explicitProject = null;
        string stageDir = DefaultStageDir();
        string bindHost = "127.0.0.1";
        string configuration = "Release";

        for (int i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--json":
                    break;
                case "--project" when i + 1 < args.Count:
                    explicitProject = Path.GetFullPath(args[++i], workingDirectory);
                    break;
                case "--dir" when i + 1 < args.Count:
                    stageDir = Path.GetFullPath(args[++i], workingDirectory);
                    break;
                case "--bind-host" when i + 1 < args.Count:
                    bindHost = args[++i].Trim();
                    break;
                case "--configuration" or "-c" when i + 1 < args.Count:
                    configuration = args[++i].Trim();
                    break;
                default:
                    return output.UsageError($"Unknown argument '{args[i]}'.\n{Usage.TrimEnd()}");
            }
        }

        string? gameProject = PlaytestSession.ResolveGameProject(explicitProject, workingDirectory);
        if (gameProject is null)
        {
            return Fail(output, "Could not locate src/RustyTales.Game/RustyTales.Game.csproj. Pass --project <path> or run from inside rusty-tales.");
        }

        Stopwatch sw = Stopwatch.StartNew();
        string gameDir = Path.GetDirectoryName(gameProject)!;
        string repoRoot = Path.GetDirectoryName(Path.GetDirectoryName(gameDir)!) ?? workingDirectory;
        List<string> msbuildArgs =
        [
            "msbuild",
            gameProject,
            "-restore",
            "-nologo",
            "-verbosity:minimal",
            "-t:StageRustyEngineCoreClrProduct",
            $"-p:Configuration={configuration}",
            "-p:RustyEngineProductLiveDebug=true",
            "-p:RustyEngineProductRenderOutput=stream",
            "-p:RustyEngineProductAudioOutput=stream",
            $"-p:RustyEngineProductBindHost={bindHost}",
            "-p:RustyEngineProductPort=0",
        ];

        (int exitCode, string stdout, string stderr) = RunCapture("dotnet", msbuildArgs, repoRoot, timeoutMs: 240_000);
        if (exitCode != 0)
        {
            string detail = string.IsNullOrWhiteSpace(stderr) ? stdout : $"{stderr}\n{stdout}";
            return Fail(output, $"Staging RustyTales.Game failed (exit {exitCode}): {detail.Trim()}");
        }

        string builtProduct = Path.Combine(gameDir, "obj", "Rusty.Engine", "Product");
        if (!File.Exists(Path.Combine(builtProduct, "product.json")))
        {
            return Fail(output, $"Expected staged product.json at {builtProduct}, but it was not found.");
        }

        string parent = Path.GetDirectoryName(stageDir)!;
        Directory.CreateDirectory(parent);
        string tempDir = $"{stageDir}.tmp-{Guid.NewGuid():N}";
        string backupDir = $"{stageDir}.old-{Guid.NewGuid():N}";
        try
        {
            CopyDirectory(builtProduct, tempDir);
            string hostBinary = ContentPacker.FindProductHost();
            StageMetadata meta = new(
                DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                TryGitHead(repoRoot),
                gameProject,
                bindHost,
                configuration,
                hostBinary);
            File.WriteAllText(Path.Combine(tempDir, "stage-meta.json"), JsonSerializer.Serialize(meta, new JsonSerializerOptions { WriteIndented = true }));

            if (Directory.Exists(stageDir))
            {
                Directory.Move(stageDir, backupDir);
            }

            Directory.Move(tempDir, stageDir);
            if (Directory.Exists(backupDir))
            {
                TryDeleteDirectory(backupDir);
            }

            sw.Stop();
            if (output.Json)
            {
                output.WriteJson(new
                {
                    ok = true,
                    stageDir,
                    hostBinary,
                    gitCommit = meta.GitCommit,
                    bindHost,
                    configuration,
                    elapsedMs = sw.ElapsedMilliseconds,
                });
            }
            else
            {
                output.Line($"Staged RustyTales.Game at {stageDir} ({sw.ElapsedMilliseconds} ms, commit {meta.GitCommit ?? "unknown"}).");
                output.Line($"Host binary: {hostBinary}");
            }

            return TalesCli.Ok;
        }
        catch (Exception ex)
        {
            if (!Directory.Exists(stageDir) && Directory.Exists(backupDir))
            {
                Directory.Move(backupDir, stageDir);
            }

            TryDeleteDirectory(tempDir);
            return Fail(output, $"Failed to install staged product at {stageDir}: {ex.Message}");
        }
    }

    private static int RunStatus(List<string> args, Output output, string workingDirectory)
    {
        string stageDir = DefaultStageDir();
        for (int i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--json":
                    break;
                case "--dir" when i + 1 < args.Count:
                    stageDir = Path.GetFullPath(args[++i], workingDirectory);
                    break;
                default:
                    return output.UsageError($"Unknown argument '{args[i]}'.\n{Usage.TrimEnd()}");
            }
        }

        bool staged = File.Exists(Path.Combine(stageDir, "product.json"));
        StageMetadata? meta = TryReadMetadata(stageDir);
        List<StagedSessionRecord> sessions = ListLiveRecords();
        string hostBinary = meta?.HostBinary ?? ContentPacker.FindProductHost();

        if (output.Json)
        {
            output.WriteJson(new
            {
                ok = true,
                staged,
                stageDir,
                hostBinary,
                metadata = meta,
                activeSessions = sessions.Count,
                sessions,
            });
        }
        else if (!staged)
        {
            output.Line($"Not staged ({stageDir}). Run `tales playtest stage` once to build the reusable host.");
        }
        else
        {
            output.Line($"Staged host: {stageDir}");
            if (meta is not null)
            {
                output.Line($"  commit={meta.GitCommit ?? "unknown"}  config={meta.Configuration}  bind={meta.BindHost}  stagedAt={meta.StagedAtUtc}");
            }

            output.Line($"  hostBinary={hostBinary}  activeSessions={sessions.Count}");
        }

        return TalesCli.Ok;
    }

    private static int RunSpawn(List<string> args, Output output, string workingDirectory)
    {
        string? instance = null;
        string? label = null;
        string? campaign = null;
        ulong seed = 1;
        string stageDir = DefaultStageDir();
        string? persistenceRoot = null;
        List<string> workspaces = [];

        for (int i = 0; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--json":
                    break;
                case "--instance" when i + 1 < args.Count:
                    instance = args[++i].Trim();
                    break;
                case "--label" when i + 1 < args.Count:
                    label = args[++i].Trim();
                    break;
                case "--workspace" or "-w" when i + 1 < args.Count:
                    workspaces.Add(Path.GetFullPath(args[++i], workingDirectory));
                    break;
                case "--campaign" when i + 1 < args.Count:
                    campaign = args[++i].Trim();
                    break;
                case "--seed" when i + 1 < args.Count:
                    if (!ulong.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out seed))
                    {
                        return output.UsageError("--seed must be a non-negative integer.");
                    }

                    break;
                case "--dir" when i + 1 < args.Count:
                    stageDir = Path.GetFullPath(args[++i], workingDirectory);
                    break;
                case "--persistence-root" when i + 1 < args.Count:
                    persistenceRoot = Path.GetFullPath(args[++i], workingDirectory);
                    break;
                default:
                    return output.UsageError($"Unknown argument '{args[i]}'.\n{Usage.TrimEnd()}");
            }
        }

        if (!File.Exists(Path.Combine(stageDir, "product.json")))
        {
            return Fail(output, $"No staged RustyTales.Game product found at {stageDir}. Run `tales playtest stage` once first.");
        }

        foreach (string ws in workspaces)
        {
            if (!Directory.Exists(ws))
            {
                return Fail(output, $"Workspace directory '{ws}' does not exist.");
            }
        }

        instance = string.IsNullOrWhiteSpace(instance) ? $"playtest-{Guid.NewGuid():N}"[..17] : instance;
        if (instance.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || instance.Contains('/', StringComparison.Ordinal) || instance.Contains('\\', StringComparison.Ordinal))
        {
            return output.UsageError($"Invalid --instance name '{instance}'.");
        }

        List<StagedSessionRecord> live = ListLiveRecords();
        if (live.Any(r => string.Equals(r.Instance, instance, StringComparison.OrdinalIgnoreCase)))
        {
            return Fail(output, $"Playtest instance '{instance}' is already running. Stop it with `tales playtest stop {instance}` or choose another --instance.");
        }

        string hostBinary = TryReadMetadata(stageDir)?.HostBinary ?? ContentPacker.FindProductHost();
        if (!Path.IsPathRooted(hostBinary) && !File.Exists(hostBinary))
        {
            hostBinary = ContentPacker.FindProductHost();
        }

        persistenceRoot ??= Path.Combine(PersistenceBaseDir(), instance);
        Directory.CreateDirectory(persistenceRoot);
        string sessionLogsDir = Path.Combine(persistenceRoot, "sessions");
        Directory.CreateDirectory(sessionLogsDir);
        string hostLogPath = Path.Combine(persistenceRoot, "host.log");
        TryDeleteFile(hostLogPath);

        Stopwatch sw = Stopwatch.StartNew();
        (int pid, string? spawnError) = SpawnDetachedHost(hostBinary, stageDir, persistenceRoot, sessionLogsDir, workspaces, hostLogPath);
        if (spawnError is not null || pid <= 0)
        {
            return Fail(output, spawnError ?? $"Failed to launch {hostBinary}.");
        }

        (string? url, int port, string? waitError) = WaitForListeningUrl(pid, hostLogPath, timeoutMs: 20_000);
        if (waitError is not null || url is null)
        {
            TerminateProcess(pid);
            return Fail(output, waitError ?? "Staged host did not report a listening URL.");
        }

        string id = $"staged:{instance}";
        string effectiveLabel = string.IsNullOrWhiteSpace(label) ? $"staged:{instance}" : label;
        StagedSessionRecord record = new(
            id,
            instance,
            effectiveLabel,
            pid,
            port,
            url,
            stageDir,
            workspaces,
            persistenceRoot,
            hostLogPath,
            DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        Directory.CreateDirectory(SessionsDir());
        File.WriteAllText(
            RecordPath(instance),
            JsonSerializer.Serialize(record, new JsonSerializerOptions { WriteIndented = true }));

        string? startOutput = null;
        if (!string.IsNullOrWhiteSpace(campaign))
        {
            string startCmd = $"tales.start {LiveCommand.QuoteDebugArg(campaign)} {seed.ToString(CultureInfo.InvariantCulture)}";
            (int liveExit, string liveOut, string liveErr) = RunCapture(
                ContentPacker.FindLiveDebug(),
                ["--origin", url, "--command", startCmd],
                workingDirectory,
                timeoutMs: 15_000);
            if (liveExit != 0)
            {
                string detail = string.IsNullOrWhiteSpace(liveErr) ? liveOut : $"{liveErr}\n{liveOut}";
                return Fail(output, $"Host spawned at {url} (pid {pid}), but `tales.start {campaign}` failed: {detail.Trim()}");
            }

            startOutput = liveOut.Trim();
        }

        sw.Stop();
        if (output.Json)
        {
            output.WriteJson(new
            {
                ok = true,
                record.Id,
                record.Instance,
                record.Label,
                record.Pid,
                record.Port,
                record.Url,
                record.StageDir,
                record.Workspaces,
                record.PersistenceRoot,
                record.LogPath,
                campaign,
                seed = campaign is not null ? seed : (ulong?)null,
                startOutput,
                startupMs = sw.ElapsedMilliseconds,
            });
        }
        else
        {
            output.Line($"Spawned '{instance}' at {url} (pid {pid}, {sw.ElapsedMilliseconds} ms).");
            if (workspaces.Count > 0)
            {
                output.Line($"  workspaces: {string.Join(", ", workspaces)}");
            }

            output.Line($"  persistence: {persistenceRoot}");
            if (!string.IsNullOrWhiteSpace(startOutput))
            {
                output.Line($"  campaign: {startOutput}");
            }
        }

        return TalesCli.Ok;
    }

    private static int RunList(List<string> args, Output output)
    {
        foreach (string arg in args)
        {
            if (arg != "--json")
            {
                return output.UsageError($"Unknown argument '{arg}'.\n{Usage.TrimEnd()}");
            }
        }

        List<StagedSessionRecord> sessions = ListLiveRecords();
        if (output.Json)
        {
            output.WriteJson(new { ok = true, sessions });
            return TalesCli.Ok;
        }

        if (sessions.Count == 0)
        {
            output.Line("No staged playtest sessions running.");
            return TalesCli.Ok;
        }

        foreach (StagedSessionRecord s in sessions)
        {
            string ws = s.Workspaces.Count > 0 ? $"  workspaces=[{string.Join(", ", s.Workspaces)}]" : "";
            output.Line($"{s.Instance}  {s.Url}  pid={s.Pid}{ws}");
        }

        return TalesCli.Ok;
    }

    private static int RunStop(List<string> args, Output output)
    {
        bool stopAll = false;
        string? selector = null;
        foreach (string arg in args)
        {
            if (arg == "--json")
            {
                continue;
            }

            if (arg == "--all")
            {
                stopAll = true;
            }
            else if (selector is null)
            {
                selector = arg.Trim();
            }
            else
            {
                return output.UsageError($"Unexpected argument '{arg}'.\n{Usage.TrimEnd()}");
            }
        }

        if (!stopAll && string.IsNullOrWhiteSpace(selector))
        {
            return output.UsageError($"Provide an instance/id/port to stop, or --all.\n{Usage.TrimEnd()}");
        }

        List<StagedSessionRecord> live = ListLiveRecords();
        List<StagedSessionRecord> targets = stopAll
            ? live
            : live.Where(s =>
                string.Equals(s.Instance, selector, StringComparison.OrdinalIgnoreCase)
                || string.Equals(s.Id, selector, StringComparison.OrdinalIgnoreCase)
                || s.Port.ToString(CultureInfo.InvariantCulture) == selector).ToList();

        if (targets.Count == 0)
        {
            if (stopAll)
            {
                if (output.Json)
                {
                    output.WriteJson(new { ok = true, stopped = Array.Empty<string>() });
                }
                else
                {
                    output.Line("No staged playtest sessions were running.");
                }

                return TalesCli.Ok;
            }

            return Fail(output, $"No running staged playtest session matches '{selector}'.");
        }

        List<string> stopped = [];
        foreach (StagedSessionRecord target in targets)
        {
            TerminateProcess(target.Pid);
            TryDeleteFile(RecordPath(target.Instance));
            stopped.Add(target.Instance);
        }

        if (output.Json)
        {
            output.WriteJson(new { ok = true, stopped });
        }
        else
        {
            output.Line($"Stopped {stopped.Count} staged playtest session(s): {string.Join(", ", stopped)}.");
        }

        return TalesCli.Ok;
    }

    private static (int Pid, string? Error) SpawnDetachedHost(
        string hostBinary,
        string stageDir,
        string persistenceRoot,
        string sessionLogsDir,
        IReadOnlyList<string> workspaces,
        string hostLogPath)
    {
        List<string> hostArgs =
        [
            "--product", stageDir,
            "--loader", "coreclr",
            "--persistence-root", persistenceRoot,
        ];

        ProcessStartInfo start;
        if (OperatingSystem.IsWindows())
        {
            start = new ProcessStartInfo(hostBinary)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (string arg in hostArgs)
            {
                start.ArgumentList.Add(arg);
            }
        }
        else
        {
            string launcher = File.Exists("/usr/bin/setsid") ? "setsid" : "nohup";
            start = new ProcessStartInfo("/bin/sh")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add($"cmd=$1; shift; {launcher} \"$cmd\" \"$@\" </dev/null >\"$TALES_HOST_LOG\" 2>&1 & echo $!");
            start.ArgumentList.Add("_");
            start.ArgumentList.Add(hostBinary);
            foreach (string arg in hostArgs)
            {
                start.ArgumentList.Add(arg);
            }

            start.Environment["TALES_HOST_LOG"] = hostLogPath;
        }

        start.Environment["TALES_SESSION_LOG_DIR"] = sessionLogsDir;
        if (workspaces.Count > 0)
        {
            start.Environment["TALES_WORKSPACES"] = string.Join(Path.PathSeparator, workspaces);
        }
        else
        {
            start.Environment.Remove("TALES_WORKSPACES");
        }

        try
        {
            using Process process = Process.Start(start)!;
            if (OperatingSystem.IsWindows())
            {
                return (process.Id, null);
            }

            string stdout = process.StandardOutput.ReadToEnd();
            string stderr = process.StandardError.ReadToEnd();
            process.WaitForExit(5000);
            if (process.ExitCode != 0 || !int.TryParse(stdout.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int pid) || pid <= 0)
            {
                return (0, $"Could not spawn {hostBinary}: {(string.IsNullOrWhiteSpace(stderr) ? stdout : stderr).Trim()}");
            }

            return (pid, null);
        }
        catch (Exception ex)
        {
            return (0, $"Could not launch {hostBinary}: {ex.Message}");
        }
    }

    private static (string? Url, int Port, string? Error) WaitForListeningUrl(int pid, string hostLogPath, int timeoutMs)
    {
        Stopwatch sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (File.Exists(hostLogPath))
            {
                string log = ReadLogShared(hostLogPath);
                Match match = ListeningUrlRegex().Match(log);
                if (match.Success)
                {
                    string url = match.Groups[1].Value.TrimEnd('/');
                    if (Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) && uri.Port > 0)
                    {
                        return (url, uri.Port, null);
                    }
                }
            }

            if (!IsProcessAlive(pid))
            {
                string tail = File.Exists(hostLogPath) ? ReadLogShared(hostLogPath).Trim() : "(no log output)";
                return (null, 0, $"rusty-product-host (pid {pid}) exited before listening:\n{tail}");
            }

            Thread.Sleep(40);
        }

        string timeoutTail = File.Exists(hostLogPath) ? ReadLogShared(hostLogPath).Trim() : "(no log output)";
        return (null, 0, $"Timed out after {timeoutMs / 1000}s waiting for rusty-product-host (pid {pid}) to listen:\n{timeoutTail}");
    }

    internal static bool IsProcessAlive(int pid)
    {
        if (pid <= 0)
        {
            return false;
        }

        try
        {
            using Process process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private static void TerminateProcess(int pid)
    {
        if (!IsProcessAlive(pid))
        {
            return;
        }

        if (!OperatingSystem.IsWindows())
        {
            RunCapture("kill", ["-TERM", pid.ToString(CultureInfo.InvariantCulture)], Environment.CurrentDirectory, timeoutMs: 3000);
            Stopwatch sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 3000 && IsProcessAlive(pid))
            {
                Thread.Sleep(50);
            }
        }

        if (IsProcessAlive(pid))
        {
            try
            {
                using Process process = Process.GetProcessById(pid);
                process.Kill(entireProcessTree: true);
                process.WaitForExit(2000);
            }
            catch
            {
            }
        }
    }

    private static string RecordPath(string instance) => Path.Combine(SessionsDir(), $"{instance}.json");

    private static StagedSessionRecord? TryReadRecord(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<StagedSessionRecord>(File.ReadAllText(path));
        }
        catch
        {
            return null;
        }
    }

    private static StageMetadata? TryReadMetadata(string stageDir)
    {
        string path = Path.Combine(stageDir, "stage-meta.json");
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<StageMetadata>(File.ReadAllText(path));
        }
        catch
        {
            return null;
        }
    }

    private static string? TryGitHead(string repoRoot)
    {
        (int code, string stdout, _) = RunCapture("git", ["rev-parse", "--short", "HEAD"], repoRoot, timeoutMs: 5000);
        return code == 0 && !string.IsNullOrWhiteSpace(stdout) ? stdout.Trim() : null;
    }

    private static string ReadLogShared(string path)
    {
        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using StreamReader reader = new(stream);
        return reader.ReadToEnd();
    }

    private static void CopyDirectory(string sourceDir, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);
        foreach (string file in Directory.GetFiles(sourceDir))
        {
            File.Copy(file, Path.Combine(destinationDir, Path.GetFileName(file)), overwrite: true);
        }

        foreach (string sub in Directory.GetDirectories(sourceDir))
        {
            CopyDirectory(sub, Path.Combine(destinationDir, Path.GetFileName(sub)));
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }

    private static (int ExitCode, string Stdout, string Stderr) RunCapture(
        string fileName,
        IReadOnlyList<string> args,
        string workingDirectory,
        int timeoutMs)
    {
        ProcessStartInfo start = new(fileName)
        {
            WorkingDirectory = Directory.Exists(workingDirectory) ? workingDirectory : Environment.CurrentDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (string arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        try
        {
            using Process process = Process.Start(start)!;
            Task<string> outTask = process.StandardOutput.ReadToEndAsync();
            Task<string> errTask = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(timeoutMs))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch
                {
                }

                return (-1, "", $"Command `{fileName}` timed out after {timeoutMs / 1000}s.");
            }

            return (process.ExitCode, outTask.GetAwaiter().GetResult(), errTask.GetAwaiter().GetResult());
        }
        catch (Exception ex)
        {
            return (-1, "", $"Could not run `{fileName}`: {ex.Message}");
        }
    }

    private static int Fail(Output output, string message)
    {
        if (output.Json)
        {
            output.WriteJson(new { ok = false, error = message });
        }
        else
        {
            output.Line(message);
        }

        return TalesCli.Invalid;
    }

    [GeneratedRegex(@"listening at (https?://[^\s]+)", RegexOptions.IgnoreCase)]
    private static partial Regex ListeningUrlRegex();
}
