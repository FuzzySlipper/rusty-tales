using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Kernel.Modules;

namespace RustyTales.Cli;

/// <summary>
/// <c>tales replay</c>: lists recorded live-session JSONL logs (written by
/// <c>SessionRecorder</c> under <c>.runtime/sessions/</c>) and exports them into
/// deterministic <c>tales play --script</c> files with a ready-to-run command.
/// </summary>
internal static class ReplayCommand
{
    private const string Usage = """
        Usage:
          tales replay list [--dir <sessions-dir>] [--json]
          tales replay export <session.jsonl | session-id | latest> [--out <script.txt>]
                              [--branch <latest|all|n>] [--include-refused] [--no-preserve-rng]
                              [--campaign <path>] [--dir <sessions-dir>] [--json]

        Recorded sessions live in $TALES_SESSION_LOG_DIR or .runtime/sessions/ by default.
        By default, skipped refused play commands are replaced with `status` so per-command
        RNG scopes stay aligned for wandering NPCs and encounters under --fail-on-refusal
        (pass --no-preserve-rng to omit them completely).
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
            "list" => RunList(rest, output, workingDirectory),
            "export" => RunExport(rest, output, workingDirectory),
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
