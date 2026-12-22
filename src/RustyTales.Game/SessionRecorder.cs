using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Combat;

namespace RustyTales.Game;

/// <summary>One gameplay or table command recorded during a live <see cref="GameSession"/>.</summary>
internal sealed record RecordedCommand(
    ulong Seq,
    int Branch,
    string Timestamp,
    string Screen,
    string Seat,
    string Source,
    string Action,
    JsonObject Payload,
    IReadOnlyList<string> ScriptLines,
    bool Accepted,
    string? Refusal,
    string? Area,
    int? X,
    int? Y,
    string? Facing,
    long? ElapsedSteps,
    int? CombatRound,
    string? ActiveActor,
    long? Step = null)
{
    public JsonObject ToJson()
    {
        JsonObject obj = new()
        {
            ["type"] = "command",
            ["seq"] = Seq,
            ["branch"] = Branch,
            ["ts"] = Timestamp,
            ["screen"] = Screen,
            ["seat"] = Seat,
            ["source"] = Source,
            ["action"] = Action,
            ["payload"] = Payload.DeepClone(),
            ["script"] = new JsonArray(ScriptLines.Select(line => (JsonNode)line).ToArray()),
            ["accepted"] = Accepted,
        };
        if (Refusal is not null)
        {
            obj["refusal"] = Refusal;
        }

        if (Area is not null)
        {
            obj["area"] = Area;
            obj["x"] = X;
            obj["y"] = Y;
            obj["facing"] = Facing;
        }

        if (ElapsedSteps is long steps)
        {
            obj["elapsedSteps"] = steps;
        }

        if (Step is long step)
        {
            obj["step"] = step;
        }

        if (CombatRound is int round)
        {
            obj["combatRound"] = round;
        }

        if (ActiveActor is not null)
        {
            obj["activeActor"] = ActiveActor;
        }

        return obj;
    }
}

/// <summary>
/// Harness-independent per-session command recorder for <see cref="GameSession"/>.
/// Keeps an in-memory log for <c>tales.history</c> and, when <see cref="LogDirectory"/>
/// is configured, streams append-only JSONL files (plus rolled starting-party snapshots)
/// so any live session can be inspected or exported to a deterministic <c>tales play</c>
/// script via <c>tales replay export</c>.
/// </summary>
internal sealed class SessionRecorder
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions LineOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly List<RecordedCommand> _entries = [];
    private ulong _seq;

    /// <summary>
    /// Directory where per-session <c>.jsonl</c> logs and <c>.party/</c> snapshots are written,
    /// or <see langword="null"/> for in-memory recording only (the default for unit tests).
    /// </summary>
    public string? LogDirectory { get; set; }

    public bool Active => SessionId is not null;

    public string? SessionId { get; private set; }

    public string? LogPath { get; private set; }

    public int CurrentBranch { get; private set; }

    public IReadOnlyList<string> PartyFiles => _partyFiles;

    private readonly List<string> _partyFiles = [];

    public IReadOnlyList<RecordedCommand> Entries => _entries;

    /// <summary>Begins recording a new campaign session and writes the JSONL session header.</summary>
    public void StartSession(
        GameSession session,
        IReadOnlyList<string>? initialPartyJson = null,
        string? loadedFromSlot = null)
    {
        _waitSteps = 0;
        _flushedRemainderMs = session.Runner?.State.Clock.RemainderMs ?? 0;
        _entries.Clear();
        _partyFiles.Clear();
        _seq = 0;
        CurrentBranch = 0;

        string campaignId = session.Set?.Root?.Id ?? session.Campaign?.Module ?? "campaign";
        string campaignBundle = session.CampaignBundle ?? campaignId;
        string campaignName = session.Campaign?.Name ?? campaignId;
        string startedAt = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        string stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        string nonce = Guid.NewGuid().ToString("N")[..4];
        SessionId = $"{SanitizeFileSegment(campaignId)}-seed{session.Seed.ToString(CultureInfo.InvariantCulture)}-{stamp}-{nonce}";
        LogPath = null;

        if (!string.IsNullOrWhiteSpace(LogDirectory))
        {
            try
            {
                Directory.CreateDirectory(LogDirectory);
                if (!session.HasFixedStartingParty && initialPartyJson is { Count: > 0 })
                {
                    string partyFolderName = $"{SessionId}.party";
                    string partyFolderPath = Path.Combine(LogDirectory, partyFolderName);
                    Directory.CreateDirectory(partyFolderPath);
                    for (int index = 0; index < initialPartyJson.Count; index++)
                    {
                        string fileName = $"member-{index + 1}.json";
                        File.WriteAllText(Path.Combine(partyFolderPath, fileName), initialPartyJson[index], Utf8NoBom);
                        _partyFiles.Add($"{partyFolderName}/{fileName}");
                    }
                }

                LogPath = Path.Combine(LogDirectory, $"{SessionId}.jsonl");
                JsonObject header = new()
                {
                    ["type"] = "session",
                    ["format"] = 1,
                    ["sessionId"] = SessionId,
                    ["campaignId"] = campaignId,
                    ["campaignBundle"] = campaignBundle,
                    ["campaignName"] = campaignName,
                    ["seed"] = session.Seed.ToString(CultureInfo.InvariantCulture),
                    ["extensions"] = new JsonArray((session.Set?.Extensions ?? []).Select(ext => (JsonNode)ext).ToArray()),
                    ["hasFixedStartingParty"] = session.HasFixedStartingParty,
                    ["partyFiles"] = new JsonArray(_partyFiles.Select(path => (JsonNode)path).ToArray()),
                    ["startedAt"] = startedAt,
                };
                if (loadedFromSlot is not null)
                {
                    header["loadedFromSlot"] = loadedFromSlot;
                }

                AppendLine(header);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                LogPath = null;
            }
        }
    }

    /// <summary>Marks a save-reload branch boundary in the current session.</summary>
    public void MarkBranch(string reason, string? detail = null)
    {
        if (!Active)
        {
            return;
        }

        CurrentBranch++;
        JsonObject marker = new()
        {
            ["type"] = "branch",
            ["branch"] = CurrentBranch,
            ["reason"] = reason,
            ["ts"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
        };
        if (detail is not null)
        {
            marker["detail"] = detail;
        }

        AppendLine(marker);
    }

    /// <summary>
    /// Counts clock steps the Game ran on its own. They are written as one
    /// <c>wait</c> record of whole steps (<c>wait 640ms</c> for 32 steps of 20 ms)
    /// before the next command, and with any trailing sub-step remainder on
    /// <see cref="Flush"/> or <see cref="EndSession"/>, so a replay runs the same
    /// steps before each command and lands on an identical clock save at the end.
    /// </summary>
    public void AddClockSteps(int steps, int stepMs, long stepAfter)
    {
        if (!Active || steps <= 0)
        {
            return;
        }

        if (_waitSteps == 0)
        {
            _waitFromStep = stepAfter - steps;
        }

        _waitSteps += steps;
        _waitStepMs = stepMs;
    }

    private long _waitSteps;
    private long _waitFromStep;
    private int _waitStepMs;
    private int _flushedRemainderMs;

    private void FlushWait(GameSession session, bool includeRemainder = false)
    {
        CampaignRunner? runner = session.Runner;
        CampaignState? state = runner?.State;
        bool canIncludeRemainder = includeRemainder
            && runner is not null
            && state is not null
            && !state.Ended
            && !runner.Paused
            && !runner.IsAwaitingInput()
            && runner.EvaluateClock().RunsClock;
        int targetRemainder = canIncludeRemainder ? state!.Clock.RemainderMs : 0;

        long ms;
        int nextFlushedRemainder;
        if (_waitSteps > 0)
        {
            ms = (_waitSteps * _waitStepMs) + targetRemainder - _flushedRemainderMs;
            nextFlushedRemainder = targetRemainder;
        }
        else if (canIncludeRemainder && targetRemainder > _flushedRemainderMs)
        {
            ms = targetRemainder - _flushedRemainderMs;
            nextFlushedRemainder = targetRemainder;
        }
        else
        {
            return;
        }

        long from = _waitSteps > 0 ? _waitFromStep : (runner?.Step ?? 0);
        _waitSteps = 0;
        if (ms <= 0)
        {
            return;
        }

        _flushedRemainderMs = nextFlushedRemainder;
        _seq++;
        RecordedCommand entry = new(
            Seq: _seq,
            Branch: CurrentBranch,
            Timestamp: DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            Screen: session.Screen.ToString().ToLowerInvariant(),
            Seat: "clock",
            Source: "clock",
            Action: "wait",
            Payload: new JsonObject { ["action"] = "wait", ["ms"] = ms },
            ScriptLines: [$"wait {ms.ToString(CultureInfo.InvariantCulture)}ms"],
            Accepted: true,
            Refusal: null,
            Area: state?.Area.Id,
            X: state?.X,
            Y: state?.Y,
            Facing: state is null ? null : Facings.Name(state.Facing),
            ElapsedSteps: state?.ElapsedSteps,
            CombatRound: null,
            ActiveActor: null,
            Step: from);
        _entries.Add(entry);
        AppendLine(entry.ToJson());
    }

    /// <summary>Writes the clock time run since the last command (including any trailing sub-step remainder), for a reader that wants the log so far.</summary>
    public void Flush(GameSession session) => FlushWait(session, includeRemainder: true);

    /// <summary>Closes the active recording handle (leaving any written file intact on disk).</summary>
    public void EndSession(GameSession session)
    {
        if (Active)
        {
            FlushWait(session, includeRemainder: true);
        }

        _waitSteps = 0;
        _flushedRemainderMs = 0;
        SessionId = null;
        LogPath = null;
    }

    /// <summary>Records one command after it has been evaluated against <paramref name="session"/>.</summary>
    public void Record(
        GameSession session,
        string seat,
        string source,
        string action,
        JsonObject payload,
        IReadOnlyList<string> scriptLines,
        bool accepted,
        string? refusal)
    {
        if (!Active)
        {
            return;
        }

        // A wait typed in the Game that moved the clock went into the coalesced
        // steps; its words would replay from a whole step where the Game started
        // part of one in. One that didn't (paused, blocked) replays as it is.
        if (session.TakePassedTime())
        {
            scriptLines = [];
        }

        FlushWait(session);
        _seq++;
        CampaignState? state = session.Runner?.State;
        CombatObservation? combat = session.Combat;
        RecordedCommand entry = new(
            Seq: _seq,
            Branch: CurrentBranch,
            Timestamp: DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            Screen: session.Screen.ToString().ToLowerInvariant(),
            Seat: seat,
            Source: source,
            Action: action,
            Payload: (JsonObject)payload.DeepClone(),
            ScriptLines: [.. scriptLines],
            Accepted: accepted,
            Refusal: refusal,
            Area: state?.Area.Id,
            X: state?.X,
            Y: state?.Y,
            Facing: state is null ? null : Facings.Name(state.Facing),
            ElapsedSteps: state?.ElapsedSteps,
            CombatRound: session.Screen == Screen.Combat ? combat?.Round : null,
            ActiveActor: session.Screen == Screen.Combat ? combat?.ActiveActorId : null,
            Step: session.Runner?.Step);

        _entries.Add(entry);
        AppendLine(entry.ToJson());
    }

    /// <summary>Builds the JSON summary returned by <c>tales.history</c>.</summary>
    public JsonObject StatusJson(int tail, bool refusalsOnly)
    {
        IEnumerable<RecordedCommand> filtered = refusalsOnly
            ? _entries.Where(entry => !entry.Accepted)
            : _entries;
        List<RecordedCommand> selected = tail > 0
            ? filtered.TakeLast(tail).ToList()
            : filtered.ToList();

        return new JsonObject
        {
            ["active"] = Active,
            ["sessionId"] = SessionId,
            ["logPath"] = LogPath,
            ["branch"] = CurrentBranch,
            ["partyFiles"] = new JsonArray(_partyFiles.Select(path => (JsonNode)path).ToArray()),
            ["total"] = _entries.Count,
            ["refusals"] = _entries.Count(entry => !entry.Accepted),
            ["entries"] = new JsonArray(selected.Select(entry => (JsonNode)entry.ToJson()).ToArray()),
        };
    }

    /// <summary>Formats one <c>tales.command.v1</c> gameplay action as zero or more <c>tales play</c> script lines.</summary>
    public static IReadOnlyList<string> ScriptLinesFor(
        Screen screenBefore,
        string action,
        JsonElement payload,
        IReadOnlyList<string>? overrideLines = null)
    {
        if (overrideLines is not null)
        {
            return overrideLines;
        }

        switch (action)
        {
            case "play":
                if (payload.TryGetProperty("command", out JsonElement cmdEl) && cmdEl.ValueKind == JsonValueKind.String)
                {
                    string cmd = cmdEl.GetString()!.Trim();
                    if (cmd.Length == 0)
                    {
                        return [];
                    }

                    // The console's unpause is resume to the campaign's clock.
                    return [cmd.Equals("unpause", StringComparison.OrdinalIgnoreCase) ? "resume" : cmd];
                }

                return [];

            case "reorder":
                if (screenBefore == Screen.Play
                    && payload.TryGetProperty("from", out JsonElement fromEl) && fromEl.TryGetInt32(out int from)
                    && payload.TryGetProperty("to", out JsonElement toEl) && toEl.TryGetInt32(out int to))
                {
                    return [$"reorder {from + 1} {to + 1}"];
                }

                return [];

            case "combat-control":
                if (payload.TryGetProperty("actor", out JsonElement ctrlActorEl) && ctrlActorEl.ValueKind == JsonValueKind.String
                    && payload.TryGetProperty("mode", out JsonElement ctrlModeEl) && ctrlModeEl.ValueKind == JsonValueKind.String)
                {
                    string mode = ctrlModeEl.GetString()!.Trim().ToLowerInvariant() is "auto" or "automatic" ? "auto" : "manual";
                    return [$"combat control {QuoteToken(ctrlActorEl.GetString()!)} {mode}"];
                }

                return [];

            case "combat-action":
                return BuildCombatActionLine(payload) is string actionLine ? [actionLine] : [];

            case "combat-end-turn":
                if (payload.TryGetProperty("actor", out JsonElement endActorEl) && endActorEl.ValueKind == JsonValueKind.String)
                {
                    return [$"combat end-turn {QuoteToken(endActorEl.GetString()!)}"];
                }

                return [];

            case "combat-decide":
                if (payload.TryGetProperty("decision", out JsonElement decEl) && decEl.ValueKind == JsonValueKind.String)
                {
                    string decision = QuoteToken(decEl.GetString()!);
                    string option = payload.TryGetProperty("option", out JsonElement optEl)
                        && optEl.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(optEl.GetString())
                        ? QuoteToken(optEl.GetString()!)
                        : "decline";
                    return [$"combat decide {decision} {option}"];
                }

                return [];

            default:
                return [];
        }
    }

    public static string QuoteToken(string value)
    {
        if (value.Length == 0 || value.Any(ch => char.IsWhiteSpace(ch) || ch is '"' or '\'' or '\\'))
        {
            string escaped = value
                .Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("\"", "\\\"", StringComparison.Ordinal);
            return $"\"{escaped}\"";
        }

        return value;
    }

    private static string? BuildCombatActionLine(JsonElement payload)
    {
        if (!payload.TryGetProperty("actor", out JsonElement actorEl) || actorEl.ValueKind != JsonValueKind.String
            || !payload.TryGetProperty("choice", out JsonElement choiceEl) || choiceEl.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        StringBuilder line = new();
        line.Append("combat action ");
        line.Append(QuoteToken(actorEl.GetString()!));
        line.Append(' ');
        line.Append(QuoteToken(choiceEl.GetString()!));

        if (payload.TryGetProperty("targets", out JsonElement targetsEl) && targetsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement target in targetsEl.EnumerateArray())
            {
                if (target.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(target.GetString()))
                {
                    line.Append(" --target ");
                    line.Append(QuoteToken(target.GetString()!));
                }
            }
        }

        if (payload.TryGetProperty("path", out JsonElement pathEl) && pathEl.ValueKind == JsonValueKind.Array)
        {
            List<string> points = [];
            foreach (JsonElement point in pathEl.EnumerateArray())
            {
                if (point.ValueKind == JsonValueKind.Object
                    && point.TryGetProperty("x", out JsonElement xEl) && xEl.TryGetInt32(out int x)
                    && point.TryGetProperty("y", out JsonElement yEl) && yEl.TryGetInt32(out int y))
                {
                    points.Add($"{x},{y}");
                }
            }

            if (points.Count > 0)
            {
                line.Append(" --path ");
                line.Append(string.Join(';', points));
            }
        }

        if (payload.TryGetProperty("power", out JsonElement powerEl) && powerEl.ValueKind == JsonValueKind.Number && powerEl.TryGetInt32(out int power))
        {
            line.Append(CultureInfo.InvariantCulture, $" --power {power}");
        }

        return line.ToString();
    }

    private void AppendLine(JsonObject entry)
    {
        if (LogPath is null)
        {
            return;
        }

        try
        {
            File.AppendAllText(LogPath, entry.ToJsonString(LineOptions) + "\n", Utf8NoBom);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Never disrupt gameplay if the log directory becomes unwritable.
        }
    }

    private static string SanitizeFileSegment(string value)
    {
        StringBuilder cleaned = new();
        foreach (char ch in value.ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_')
            {
                cleaned.Append(ch);
            }
            else if (cleaned.Length > 0 && cleaned[^1] != '-')
            {
                cleaned.Append('-');
            }
        }

        string trimmed = cleaned.ToString().Trim('-');
        return trimmed.Length > 0 ? trimmed : "session";
    }
}
