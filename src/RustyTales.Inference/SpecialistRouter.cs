using System.Text;

namespace RustyTales.Inference;

/// <summary>Compact state snapshot sent to Sir so it can map natural language to one canonical command.</summary>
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
    /// <summary>No safe canonical mapping (disabled, offline, NONE, or below confirm threshold).</summary>
    None,

    /// <summary>Medium confidence (confirm_threshold .. auto_execute_threshold): ask the player to confirm.</summary>
    Confirm,

    /// <summary>High confidence (&gt;= auto_execute_threshold): execute canonical command directly.</summary>
    AutoExecute,
}

public sealed record SirDecision(
    SirOutcome Outcome,
    string? CanonicalCommand,
    double Confidence,
    string? RawOutput = null,
    string? Error = null);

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
public static class SpecialistRouter
{
    private const string SirSystemPrompt =
        "You are Sir, a deterministic command router for Rusty Tales. " +
        "Map the player's freeform text to ONE exact canonical command from the provided context, or output NONE if no valid command matches. " +
        "Output ONLY the single command line (or NONE). No prose, no quotes, no markdown.";

    private const string OsirisSystemPrompt =
        "You are Osiris, a closed-vocabulary systemic resolver for Rusty Tales. " +
        "Choose ONE exact entry from the allowed outcomes list, or output NONE if none applies. " +
        "Output ONLY the exact allowed string (or NONE). No prose, no quotes, no markdown.";

    private const string PorterSystemPrompt =
        "You are Porter, a tactical helper for Rusty Tales. " +
        "Choose ONE exact action from the legal actions list. " +
        "Output ONLY the exact legal action string (or NONE). No prose, no quotes, no markdown.";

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
            maxTokens: 48,
            stop: ["\n"],
            ct: ct).ConfigureAwait(false);

        if (!result.Ok)
        {
            return new SirDecision(SirOutcome.None, null, 0.0, result.Text, result.Error);
        }

        string cleaned = CleanSingleLine(result.Text);
        if (string.IsNullOrWhiteSpace(cleaned) || string.Equals(cleaned, "NONE", StringComparison.OrdinalIgnoreCase))
        {
            return new SirDecision(SirOutcome.None, null, result.Confidence, result.Text);
        }

        if (result.Confidence >= role.AutoExecuteThreshold)
        {
            return new SirDecision(SirOutcome.AutoExecute, cleaned, result.Confidence, result.Text);
        }

        if (result.Confidence >= role.ConfirmThreshold)
        {
            return new SirDecision(SirOutcome.Confirm, cleaned, result.Confidence, result.Text);
        }

        return new SirDecision(SirOutcome.None, null, result.Confidence, result.Text);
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

    private static string BuildSirPrompt(string rawInput, SirContext context)
    {
        StringBuilder sb = new();
        sb.Append("Mode: ").AppendLine(context.Mode);
        if (!string.IsNullOrWhiteSpace(context.Area))
        {
            sb.Append("Area: ").AppendLine(context.Area);
        }

        if (!string.IsNullOrWhiteSpace(context.Location))
        {
            sb.Append("Location: ").AppendLine(context.Location);
        }

        if (context.Exits.Count > 0)
        {
            sb.Append("Exits: ").AppendLine(string.Join(", ", context.Exits));
        }

        if (context.Targets.Count > 0)
        {
            sb.Append("Nearby: ").AppendLine(string.Join(", ", context.Targets));
        }

        if (context.ValidCommands.Count > 0)
        {
            sb.Append("Commands: ").AppendLine(string.Join(", ", context.ValidCommands));
        }

        if (context.RecentText.Count > 0)
        {
            sb.Append("Recent: ").AppendLine(string.Join(" | ", context.RecentText.TakeLast(4)));
        }

        sb.Append("Player input: ").Append(rawInput.Trim());
        return sb.ToString();
    }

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
}
