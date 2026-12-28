using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RustyTales.Inference;

/// <summary>Compact state snapshot sent to Sir so it can map natural language to canonical command(s).</summary>
public sealed record SirContext(
    string Mode,
    string? Area,
    string? Location,
    IReadOnlyList<string> ValidCommands,
    IReadOnlyList<string> Targets,
    IReadOnlyList<string> Exits,
    IReadOnlyList<string> RecentText);

public enum SirOutcome
{
    /// <summary>No safe canonical mapping (disabled, offline, invalid/unsafe output, or below confirm threshold).</summary>
    None,

    /// <summary>Medium confidence (confirm_threshold .. auto_execute_threshold): ask the player to confirm.</summary>
    Confirm,

    /// <summary>High confidence (&gt;= auto_execute_threshold): execute canonical command(s) directly.</summary>
    AutoExecute,

    /// <summary>Sir asked a concise clarifying question or explained why the request cannot be mapped.</summary>
    Clarify,

    /// <summary>Plausible physical/world interaction with present entities/items, but no matching verb/command exists.</summary>
    UnmappedIntent,
}

public sealed record SirUnmappedIntent(
    string Verb,
    string? Item,
    string? Target,
    string Reason);

public sealed record SirDecision(
    SirOutcome Outcome,
    string? CanonicalCommand,
    double Confidence,
    string? RawOutput = null,
    string? Error = null,
    IReadOnlyList<string>? Commands = null,
    string? ClarificationMessage = null,
    SirUnmappedIntent? UnmappedIntent = null);

/// <summary>Closed-vocabulary systemic interaction resolution request for Osiris.</summary>
public sealed record OsirisRequest(
    string Action,
    string Subject,
    string? Target,
    IReadOnlyList<string> AllowedOutcomes,
    string? Context = null);

public sealed record OsirisDecision(
    bool Matched,
    string? Outcome,
    double Confidence,
    string? RawOutput = null,
    string? Error = null);

/// <summary>Tactical suggestion request for Porter constrained to exact legal actions.</summary>
public sealed record PorterRequest(
    string Actor,
    string Situation,
    IReadOnlyList<string> LegalActions);

public sealed record PorterDecision(
    bool HasSuggestion,
    string? Action,
    double Confidence,
    string? RawOutput = null,
    string? Error = null);

/// <summary>
/// Typed specialist role wrappers over <see cref="LocalInferenceClient"/>:
/// Sir (semantic input router), Osiris (closed-vocabulary systemic resolver), and Porter (tactical helper).
/// </summary>
public static partial class SpecialistRouter
{
    /// <summary>
    /// Exact system prompt shared with <c>scripts/parser-router-core.ts</c> and the fine-tuned Sir / Tales-Omni models.
    /// </summary>
    public const string SirSystemPrompt =
        "You are the Rusty Tales Semantic Input Router.\n" +
        "Given [ROOM STATE] and a player's natural-language [INPUT], output ONLY one compact JSON object with no markdown fences and no extra prose.\n" +
        "\n" +
        "Allowed output shapes:\n" +
        "1) {\"kind\":\"command\",\"cmds\":[\"<exact tales command>\", ...]}\n" +
        "   Use when the player's intent can be executed using exact commands, IDs, slots, topics, menu numbers, or verbs present in [ROOM STATE].\n" +
        "   Keep cmds minimal (usually 1 command; up to 3 when a single adjacent step + action is unambiguously needed, e.g. moving 1 tile onto a floor item and taking it, or talking to an adjacent NPC and asking a topic).\n" +
        "2) {\"kind\":\"clarify\",\"msg\":\"<concise 1-sentence reason or question>\"}\n" +
        "   Use when the request is ambiguous (multiple matching targets), references something not present, lacks a required item/prerequisite shown in [ROOM STATE], or is invalid for the current screen.\n" +
        "3) {\"kind\":\"unmapped_intent\",\"verb\":\"<lowercase verb>\",\"item\":\"<item_id or null>\",\"target\":\"<entity_id or null>\",\"reason\":\"<short phrase>\"}\n" +
        "   Use when the player attempts a plausible physical or world interaction with real entities/items present in [ROOM STATE], but no matching verb or command exists in [ROOM STATE].";

    private const string OsirisSystemPrompt =
        "You are Osiris, a closed-vocabulary systemic resolver for Rusty Tales. " +
        "Choose ONE exact entry from the allowed outcomes list, or output NONE if none applies. " +
        "Output ONLY the exact allowed string (or NONE). No prose, no quotes, no markdown.";

    private const string PorterSystemPrompt =
        "You are Porter, a tactical helper for Rusty Tales. " +
        "Choose ONE exact action from the legal actions list. " +
        "Output ONLY the exact legal action string (or NONE). No prose, no quotes, no markdown.";

    private static readonly HashSet<string> CardinalDirections = new(StringComparer.OrdinalIgnoreCase)
    {
        "north", "south", "east", "west", "n", "s", "e", "w",
    };

    public static async Task<SirDecision> RouteSirAsync(
        LocalInferenceClient client,
        HelpersRoleConfig role,
        string rawInput,
        SirContext context,
        CancellationToken ct = default)
    {
        if (!role.Enabled || string.IsNullOrWhiteSpace(rawInput))
        {
            return new SirDecision(SirOutcome.None, null, 0.0);
        }

        string model = string.IsNullOrWhiteSpace(role.Model) ? "sir" : role.Model.Trim();
        string userPrompt = BuildSirPrompt(rawInput, context);
        InferenceCompletion result = await client.CompleteAsync(
            model,
            SirSystemPrompt,
            userPrompt,
            maxTokens: 160,
            stop: null,
            ct: ct).ConfigureAwait(false);

        if (!result.Ok)
        {
            return new SirDecision(SirOutcome.None, null, 0.0, result.Text, result.Error);
        }

        return ParseSirDecision(rawInput, result.Text, result.Confidence, role);
    }

    public static SirDecision ParseSirDecision(
        string rawInput,
        string rawOutput,
        double confidence,
        HelpersRoleConfig role)
    {
        string jsonText = ExtractJsonObject(rawOutput);
        if (string.IsNullOrWhiteSpace(jsonText))
        {
            return new SirDecision(SirOutcome.None, null, confidence, rawOutput, "Sir output did not contain a JSON object.");
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(jsonText);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("kind", out JsonElement kindProp)
                || kindProp.ValueKind != JsonValueKind.String)
            {
                return new SirDecision(SirOutcome.None, null, confidence, rawOutput, "Sir JSON missing string 'kind'.");
            }

            string kind = kindProp.GetString() ?? "";
            if (string.Equals(kind, "command", StringComparison.Ordinal))
            {
                if (!root.TryGetProperty("cmds", out JsonElement cmdsProp) || cmdsProp.ValueKind != JsonValueKind.Array)
                {
                    return new SirDecision(SirOutcome.None, null, confidence, rawOutput, "Sir 'command' JSON missing 'cmds' array.");
                }

                List<string> cmds = [];
                foreach (JsonElement item in cmdsProp.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        string? s = item.GetString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(s))
                        {
                            cmds.Add(s);
                            if (cmds.Count >= 3)
                            {
                                break;
                            }
                        }
                    }
                }

                (bool valid, string? rejectReason) = ValidateSirRewrite(rawInput, cmds);
                if (!valid)
                {
                    return new SirDecision(SirOutcome.None, null, confidence, rawOutput, rejectReason);
                }

                if (confidence >= role.AutoExecuteThreshold)
                {
                    return new SirDecision(SirOutcome.AutoExecute, cmds[0], confidence, rawOutput, Commands: cmds);
                }

                if (confidence >= role.ConfirmThreshold)
                {
                    return new SirDecision(SirOutcome.Confirm, cmds[0], confidence, rawOutput, Commands: cmds);
                }

                return new SirDecision(SirOutcome.None, null, confidence, rawOutput);
            }

            if (string.Equals(kind, "clarify", StringComparison.Ordinal))
            {
                string msg = root.TryGetProperty("msg", out JsonElement msgProp) && msgProp.ValueKind == JsonValueKind.String
                    ? (msgProp.GetString() ?? "").Trim()
                    : "";
                if (string.IsNullOrWhiteSpace(msg) || confidence < role.ConfirmThreshold)
                {
                    return new SirDecision(SirOutcome.None, null, confidence, rawOutput);
                }

                return new SirDecision(SirOutcome.Clarify, null, confidence, rawOutput, ClarificationMessage: msg);
            }

            if (string.Equals(kind, "unmapped_intent", StringComparison.Ordinal))
            {
                string verb = root.TryGetProperty("verb", out JsonElement verbProp) && verbProp.ValueKind == JsonValueKind.String
                    ? (verbProp.GetString() ?? "").Trim().ToLowerInvariant()
                    : "";
                string? item = root.TryGetProperty("item", out JsonElement itemProp) && itemProp.ValueKind == JsonValueKind.String
                    ? NullIfBlank(itemProp.GetString())
                    : null;
                string? target = root.TryGetProperty("target", out JsonElement targetProp) && targetProp.ValueKind == JsonValueKind.String
                    ? NullIfBlank(targetProp.GetString())
                    : null;
                string reason = root.TryGetProperty("reason", out JsonElement reasonProp) && reasonProp.ValueKind == JsonValueKind.String
                    ? (reasonProp.GetString() ?? "").Trim()
                    : "";

                if (string.IsNullOrWhiteSpace(verb) || confidence < role.ConfirmThreshold)
                {
                    return new SirDecision(SirOutcome.None, null, confidence, rawOutput);
                }

                return new SirDecision(
                    SirOutcome.UnmappedIntent,
                    null,
                    confidence,
                    rawOutput,
                    UnmappedIntent: new SirUnmappedIntent(verb, item, target, reason));
            }

            return new SirDecision(SirOutcome.None, null, confidence, rawOutput, $"Unknown Sir JSON kind '{kind}'.");
        }
        catch (JsonException ex)
        {
            return new SirDecision(SirOutcome.None, null, confidence, rawOutput, $"Invalid Sir JSON: {ex.Message}");
        }
    }

    /// <summary>
    /// Safety guard matching <c>validateSirRewrite</c> in <c>scripts/parser-router-core.ts</c>:
    /// blocks empty/no-op rewrites, yes/no polarity inversions, and bare vertical-to-cardinal guesses.
    /// </summary>
    public static (bool Ok, string? Reason) ValidateSirRewrite(string rawInput, IReadOnlyList<string> cmds)
    {
        if (cmds.Count == 0)
        {
            return (false, "empty_cmds");
        }

        string raw = (rawInput ?? "").Trim();
        if (cmds.Count == 1 && string.Equals(cmds[0], raw, StringComparison.OrdinalIgnoreCase))
        {
            return (false, "noop_rewrite");
        }

        string joined = string.Join(" ; ", cmds);
        if (NoInputRegex().IsMatch(raw) && YesCmdRegex().IsMatch(joined))
        {
            return (false, "polarity_flip_no_to_yes");
        }

        if (YesInputRegex().IsMatch(raw) && NoCmdRegex().IsMatch(joined))
        {
            return (false, "polarity_flip_yes_to_no");
        }

        if (VerticalOnlyRegex().IsMatch(raw) && cmds.All(c => CardinalDirections.Contains(c)))
        {
            return (false, "vertical_cardinal_guess");
        }

        if (!RawWantsTransitionRegex().IsMatch(raw) && cmds.Any(c => DestructiveOrTransitionCmdRegex().IsMatch(c.Trim())))
        {
            return (false, "unsafe_transition_rewrite");
        }

        return (true, null);
    }

    public static async Task<OsirisDecision> ResolveOsirisAsync(
        LocalInferenceClient client,
        HelpersRoleConfig role,
        OsirisRequest request,
        CancellationToken ct = default)
    {
        if (!role.Enabled || request.AllowedOutcomes.Count == 0)
        {
            return new OsirisDecision(false, null, 0.0);
        }

        string model = string.IsNullOrWhiteSpace(role.Model) ? "osiris" : role.Model.Trim();
        StringBuilder sb = new();
        sb.Append("Action: ").AppendLine(request.Action);
        sb.Append("Subject: ").AppendLine(request.Subject);
        if (!string.IsNullOrWhiteSpace(request.Target))
        {
            sb.Append("Target: ").AppendLine(request.Target);
        }

        if (!string.IsNullOrWhiteSpace(request.Context))
        {
            sb.Append("Context: ").AppendLine(request.Context);
        }

        sb.Append("Allowed outcomes: ").AppendLine(string.Join(", ", request.AllowedOutcomes));

        InferenceCompletion result = await client.CompleteAsync(
            model,
            OsirisSystemPrompt,
            sb.ToString(),
            maxTokens: 32,
            stop: ["\n"],
            ct: ct).ConfigureAwait(false);

        if (!result.Ok)
        {
            return new OsirisDecision(false, null, 0.0, result.Text, result.Error);
        }

        string cleaned = CleanSingleLine(result.Text);
        if (string.IsNullOrWhiteSpace(cleaned)
            || string.Equals(cleaned, "NONE", StringComparison.OrdinalIgnoreCase)
            || result.Confidence < role.ConfirmThreshold)
        {
            return new OsirisDecision(false, null, result.Confidence, result.Text);
        }

        string? canonical = MatchClosedVocabulary(cleaned, request.AllowedOutcomes);
        return canonical is not null
            ? new OsirisDecision(true, canonical, result.Confidence, result.Text)
            : new OsirisDecision(false, null, result.Confidence, result.Text, $"Osiris output '{cleaned}' is outside the closed vocabulary.");
    }

    public static async Task<PorterDecision> SuggestPorterAsync(
        LocalInferenceClient client,
        HelpersRoleConfig role,
        PorterRequest request,
        CancellationToken ct = default)
    {
        if (!role.Enabled || request.LegalActions.Count == 0)
        {
            return new PorterDecision(false, null, 0.0);
        }

        string model = string.IsNullOrWhiteSpace(role.Model) ? "porter-speedy" : role.Model.Trim();
        StringBuilder sb = new();
        sb.Append("Actor: ").AppendLine(request.Actor);
        sb.Append("Situation: ").AppendLine(request.Situation);
        sb.AppendLine("Legal actions:");
        foreach (string action in request.LegalActions)
        {
            sb.Append("- ").AppendLine(action);
        }

        InferenceCompletion result = await client.CompleteAsync(
            model,
            PorterSystemPrompt,
            sb.ToString(),
            maxTokens: 48,
            stop: ["\n"],
            ct: ct).ConfigureAwait(false);

        if (!result.Ok)
        {
            return new PorterDecision(false, null, 0.0, result.Text, result.Error);
        }

        string cleaned = CleanSingleLine(result.Text);
        if (string.IsNullOrWhiteSpace(cleaned)
            || string.Equals(cleaned, "NONE", StringComparison.OrdinalIgnoreCase)
            || result.Confidence < role.ConfirmThreshold)
        {
            return new PorterDecision(false, null, result.Confidence, result.Text);
        }

        string? legal = MatchClosedVocabulary(cleaned, request.LegalActions);
        return legal is not null
            ? new PorterDecision(true, legal, result.Confidence, result.Text)
            : new PorterDecision(false, null, result.Confidence, result.Text, $"Porter output '{cleaned}' is not a legal action.");
    }

    /// <summary>
    /// Formats <see cref="SirContext"/> in the trained <c>[ROOM STATE]...[INPUT]</c> envelope shared with
    /// <c>scripts/parser-router-core.ts</c>.
    /// </summary>
    public static string BuildSirPrompt(string rawInput, SirContext context)
    {
        StringBuilder sb = new();
        sb.AppendLine("[ROOM STATE]");

        string screen = string.Equals(context.Mode, "combat", StringComparison.OrdinalIgnoreCase) ? "combat" : "play";
        sb.Append("SCREEN: ").Append(screen);
        if (!string.IsNullOrWhiteSpace(context.Area))
        {
            sb.Append(" | AREA: ").Append(context.Area.Trim());
        }

        if (!string.IsNullOrWhiteSpace(context.Location))
        {
            sb.Append(" | POS: ").Append(context.Location.Trim());
        }

        sb.AppendLine();

        if (context.Exits.Count > 0)
        {
            sb.Append("ADJACENT_TILES: ").AppendLine(string.Join(", ", context.Exits.Select(e => $"{e}=open")));
        }

        if (context.Targets.Count > 0)
        {
            sb.Append("NEARBY: ").AppendLine(string.Join(" | ", context.Targets));
        }

        if (context.RecentText.Count > 0)
        {
            sb.Append("RECENT: ").AppendLine(string.Join(" | ", context.RecentText.TakeLast(4)));
        }

        if (context.ValidCommands.Count > 0)
        {
            sb.Append("SYNTAX: ").AppendLine(string.Join(", ", context.ValidCommands));
        }

        sb.AppendLine("[/ROOM STATE]");
        sb.AppendLine();
        sb.AppendLine("[INPUT]");
        sb.AppendLine(rawInput.Trim());
        sb.Append("[/INPUT]");
        return sb.ToString();
    }

    private static string ExtractJsonObject(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "";
        }

        string text = ThinkBlockRegex().Replace(raw, "").Trim();
        if (text.StartsWith("```", StringComparison.Ordinal))
        {
            int firstNewline = text.IndexOf('\n');
            if (firstNewline >= 0)
            {
                text = text[(firstNewline + 1)..];
            }

            int closingFence = text.LastIndexOf("```", StringComparison.Ordinal);
            if (closingFence >= 0)
            {
                text = text[..closingFence];
            }

            text = text.Trim();
        }

        int start = text.IndexOf('{');
        int end = text.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            return "";
        }

        return text[start..(end + 1)].Trim();
    }

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string CleanSingleLine(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "";
        }

        string line = raw.Trim();
        int newline = line.IndexOfAny(['\r', '\n']);
        if (newline >= 0)
        {
            line = line[..newline].Trim();
        }

        if (line.Length >= 2 && ((line[0] == '`' && line[^1] == '`') || (line[0] == '"' && line[^1] == '"') || (line[0] == '\'' && line[^1] == '\'')))
        {
            line = line[1..^1].Trim();
        }

        return line;
    }

    private static string? MatchClosedVocabulary(string candidate, IReadOnlyList<string> vocabulary)
    {
        foreach (string allowed in vocabulary)
        {
            if (string.Equals(candidate, allowed, StringComparison.OrdinalIgnoreCase))
            {
                return allowed;
            }
        }

        return null;
    }

    [GeneratedRegex(@"<think>[\s\S]*?</think>", RegexOptions.IgnoreCase)]
    private static partial Regex ThinkBlockRegex();

    [GeneratedRegex(@"^(?:choose\s+)?(?:no|nope|nah|decline|refuse|deny)$", RegexOptions.IgnoreCase)]
    private static partial Regex NoInputRegex();

    [GeneratedRegex(@"^(?:choose\s+)?(?:yes|yep|yeah|accept|agree|confirm)$", RegexOptions.IgnoreCase)]
    private static partial Regex YesInputRegex();

    [GeneratedRegex(@"\b(?:ask\s+)?yes\b", RegexOptions.IgnoreCase)]
    private static partial Regex YesCmdRegex();

    [GeneratedRegex(@"\b(?:ask\s+)?no\b", RegexOptions.IgnoreCase)]
    private static partial Regex NoCmdRegex();

    [GeneratedRegex(@"^(?:go\s+)?(?:up|down|u|d|upstairs|downstairs)$", RegexOptions.IgnoreCase)]
    private static partial Regex VerticalOnlyRegex();

    [GeneratedRegex(@"^(?:act\s+)?(?:next[-_]call|dispatch|abandon|quit|exit|load|restart|reset|new[-_]game|surrender|retire|forfeit)\b", RegexOptions.IgnoreCase)]
    private static partial Regex DestructiveOrTransitionCmdRegex();

    [GeneratedRegex(@"\b(?:next|call|dispatch|abandon|quit|exit|load|restart|reset|new\s+game|surrender|retire|forfeit|skip\s+call|end\s+call|finish\s+call|leave\s+call)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RawWantsTransitionRegex();
}
