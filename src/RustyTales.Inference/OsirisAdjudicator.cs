using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RustyTales.Inference;

/// <summary>Structured 3-way verdict emitted by Osiris (closed-vocabulary systemic resolver).</summary>
public enum OsirisVerdict
{
    /// <summary>Disabled, offline, malformed, out-of-vocabulary, or below confidence threshold.</summary>
    None,

    /// <summary>Interaction makes genuine physical/in-world sense and is expressed using declared closed-vocabulary ops.</summary>
    Matched,

    /// <summary>Interaction is nonsensical, inert, or physically blocked in the current state (grounded refusal).</summary>
    Invalid,

    /// <summary>Interaction should have a real consequence, but the module lacks declared vocabulary to represent it honestly.</summary>
    MissingVocabulary,
}

/// <summary>Which tier produced a systemic interaction decision.</summary>
public enum OsirisDecisionPath
{
    FastRule,
    Cache,
    Osiris,
    Fallback,
}

/// <summary>One validated closed-vocabulary operation proposed by Osiris.</summary>
public sealed record OsirisOp(
    string Op,
    string To = "target",
    string? Stimulus = null,
    decimal Amount = 1m,
    string? Condition = null,
    string? Item = null,
    int Count = 1,
    string? Key = null,
    string? Value = null,
    string? Text = null);

public sealed record OsirisVocabStimulus(string Id, string Name, string? Description = null);

public sealed record OsirisVocabCondition(string Id, string Name, string? Description = null);

public sealed record OsirisVocabMaterial(string Id, string Tag, IReadOnlyList<string> Reactions);

/// <summary>
/// Observed snapshot of a 2D board entity, inventory item, actor, or 3D continuous <c>area.interactables</c>
/// entry passed to Osiris for grounded adjudication and state-conditioned caching.
/// </summary>
public sealed record OsirisEntitySnapshot(
    string Id,
    string Name,
    string Kind,
    IReadOnlyList<string> Tags,
    IReadOnlyList<string> Conditions,
    string? Material = null,
    IReadOnlyDictionary<string, string>? State = null,
    bool? Sealed = null,
    IReadOnlyList<string>? Contents = null,
    string? Description = null);

/// <summary>Concise local 3D <c>FlowsDomain</c> summary (fire, smoke, water, oil sheen) around the target.</summary>
public sealed record OsirisFlowsContext(
    int BurningVoxels,
    double BurningKw,
    double SmokeGrams,
    double WaterCubicMetres,
    string? LocalNote = null);

/// <summary>Full closed-vocabulary adjudication request for Osiris (supports 2D board objects and 3D continuous interactables).</summary>
public sealed record OsirisAdjudicationRequest(
    string ModuleId,
    string Verb,
    string RawInput,
    OsirisEntitySnapshot? Subject,
    OsirisEntitySnapshot Target,
    IReadOnlyList<OsirisEntitySnapshot> NearbyEntities,
    IReadOnlyList<OsirisVocabStimulus> Stimuli,
    IReadOnlyList<OsirisVocabCondition> Conditions,
    IReadOnlyList<OsirisVocabMaterial> Materials,
    IReadOnlyList<string> ItemIds,
    IReadOnlyList<string>? WorldExceptionTags = null,
    OsirisFlowsContext? Flows = null);

/// <summary>Validated Osiris adjudication result with routing path, state key, and latency telemetry.</summary>
public sealed record OsirisAdjudication(
    OsirisVerdict Verdict,
    OsirisDecisionPath Path,
    string StateKey,
    double LatencyMs,
    double Confidence,
    IReadOnlyList<OsirisOp> Operations,
    bool ConsumeSubject = false,
    string? NarrationText = null,
    string? InvalidReason = null,
    string? SuggestedEffect = null,
    IReadOnlyList<string>? MissingConcepts = null,
    string BlastRadius = "none",
    string? RawOutput = null,
    string? Error = null);

/// <summary>
/// Full closed-vocabulary 3-way Osiris prompt builder, strict output validator, blast-radius classifier,
/// and OpenAI-compatible adjudication runner shared with <c>scripts/interaction-coverage-core.ts</c>.
/// </summary>
public static partial class OsirisAdjudicator
{
    public const string SystemPrompt =
        "You are the Rusty Tales Systemic Interaction Resolver (Model B).\n" +
        "Given a module's [CLOSED VOCABULARY], the entities involved (with tags, materials, conditions, state, sealed/exposure flags, world exceptions, and nearby objects), and an unauthored [INTERACTION], emit ONLY one compact JSON object with no markdown fences.\n" +
        "\n" +
        "CRITICAL DISCIPLINE:\n" +
        "- NEVER invent stimuli, conditions, items, or operations outside [CLOSED VOCABULARY].\n" +
        "- Respect physical exposure: a `sealed=true` container protects its contents from external ignition/pouring until opened or broken, whereas an exposed surface condition (e.g. `cond=oiled` on water) or `sealed=false` container IS directly reachable and ignitable even if the underlying base material is water or glass.\n" +
        "- Pouring or coating a substance onto a surface (e.g. pouring oil onto water or a rusty hinge) IS a valid `matched` state change when a matching surface condition (such as `oiled` or `lubricated`) exists in [CLOSED VOCABULARY] — emit `apply_condition` rather than refusing.\n" +
        "- Respect explicit `[WORLD EXCEPTIONS]` / `WORLD_EXCEPTIONS` when a fantasy or module rule overrides everyday physics (for example `volatile_spirit` making a liquid flammable).\n" +
        "- Be grounded and restrained: do NOT escalate mundane mistakes into cartoonish explosions or spreading fire unless heat/fuel/flammable physics genuinely justify it.\n" +
        "- Use `to: \"adjacent\"` or `to: \"cell\"` ONLY when a physical effect genuinely radiates or spills onto neighboring objects/tiles.\n" +
        "\n" +
        "Allowed output shapes:\n" +
        "1) {\"verdict\":\"matched\",\"operations\":[{\"op\":\"...\",\"to\":\"target|subject|cell|adjacent\",...}],\"consume_subject\":false,\"text\":\"<concise 1-sentence narration>\"}\n" +
        "   Use ONLY when the interaction makes genuine physical/in-world sense AND can be faithfully expressed using ONLY declared stimuli, conditions, and items from [CLOSED VOCABULARY].\n" +
        "   Allowed ops: deliver_stimulus (requires stimulus, amount, to), apply_condition (requires condition, to), remove_condition (requires condition, to), transform_item (requires item, to), spend_charge (to, amount), give_item (item, count), take_item (item, count), set_state (key, value, to), set_item_state (key, value, to), remove_object (to), text (text).\n" +
        "2) {\"verdict\":\"invalid\",\"reason\":\"<concise 1-sentence in-world reason why nothing happens>\"}\n" +
        "   Use when the combination is nonsensical, inert, blocked by a sealed barrier, or physically pointless (e.g. lighting ordinary bare water, lighting a sealed flask from outside, filling a sword at a well).\n" +
        "3) {\"verdict\":\"missing_vocabulary\",\"suggested_effect\":\"<what should happen in-world>\",\"missing_concepts\":[\"<tag/condition/stimulus/item concept>\"],\"reason\":\"<why current vocabulary cannot represent it>\"}\n" +
        "   Use when the interaction SHOULD have a real in-world consequence, but [CLOSED VOCABULARY] lacks the condition, stimulus, item, or state transition needed to represent it honestly (never fake it by misusing an unrelated condition!).";

    private static readonly HashSet<string> AllowedOps = new(StringComparer.Ordinal)
    {
        "deliver_stimulus",
        "apply_condition",
        "remove_condition",
        "transform_item",
        "spend_charge",
        "give_item",
        "take_item",
        "set_state",
        "set_item_state",
        "remove_object",
        "text",
    };

    private static readonly HashSet<string> AllowedTargets = new(StringComparer.Ordinal)
    {
        "target",
        "subject",
        "actor",
        "self",
        "contents",
        "cell",
        "adjacent",
    };

    /// <summary>Builds the trained <c>[CLOSED VOCABULARY]...[INTERACTION]</c> prompt for Osiris.</summary>
    public static string BuildPrompt(OsirisAdjudicationRequest request)
    {
        StringBuilder sb = new();
        sb.Append("[CLOSED VOCABULARY: ").Append(request.ModuleId).AppendLine("]");

        sb.Append("STIMULI: ");
        if (request.Stimuli.Count == 0)
        {
            sb.AppendLine("none");
        }
        else
        {
            sb.AppendLine(string.Join(" | ", request.Stimuli.Select(s =>
                string.IsNullOrWhiteSpace(s.Description) ? s.Id : $"{s.Id}({s.Description})")));
        }

        sb.Append("CONDITIONS: ");
        if (request.Conditions.Count == 0)
        {
            sb.AppendLine("none");
        }
        else
        {
            sb.AppendLine(string.Join(" | ", request.Conditions.Select(c =>
                string.IsNullOrWhiteSpace(c.Description) ? c.Id : $"{c.Id}({c.Description})")));
        }

        if (request.Materials.Count > 0)
        {
            sb.Append("MATERIALS: ");
            sb.AppendLine(string.Join(" | ", request.Materials.Select(m => $"{m.Tag}[{string.Join(",", m.Reactions)}]")));
        }

        sb.Append("ITEMS: ");
        sb.AppendLine(request.ItemIds.Count > 0 ? string.Join(", ", request.ItemIds) : "none");

        if (request.WorldExceptionTags is { Count: > 0 })
        {
            sb.Append("WORLD_EXCEPTIONS: ").AppendLine(string.Join(", ", request.WorldExceptionTags));
        }

        sb.AppendLine("[/CLOSED VOCABULARY]");
        sb.AppendLine();
        sb.AppendLine("[INTERACTION]");
        sb.Append("VERB: ").AppendLine(request.Verb.Trim().ToLowerInvariant());

        if (request.Subject is { } subj)
        {
            sb.Append("SUBJECT: ").AppendLine(FormatEntity(subj));
            string? subjMat = FormatEntityReactions(request.Materials, subj);
            if (!string.IsNullOrWhiteSpace(subjMat))
            {
                sb.Append("SUBJECT_MATERIAL_REACTIONS: ").AppendLine(subjMat);
            }
        }
        else
        {
            sb.AppendLine("SUBJECT: none (bare-handed / unary)");
        }

        sb.Append("TARGET: ").AppendLine(FormatEntity(request.Target));
        string? targMat = FormatEntityReactions(request.Materials, request.Target);
        if (!string.IsNullOrWhiteSpace(targMat))
        {
            sb.Append("TARGET_MATERIAL_REACTIONS: ").AppendLine(targMat);
        }

        if (request.NearbyEntities.Count > 0)
        {
            sb.Append("NEARBY_ENTITIES: ");
            sb.AppendLine(string.Join(" | ", request.NearbyEntities.Take(6).Select(n =>
                $"{n.Kind}:{n.Id}\"{n.Name}\"[{string.Join(",", n.Tags)}]")));
        }

        if (request.Flows is { } flows)
        {
            sb.Append("LOCAL_FLOWS: ")
                .Append(CultureInfo.InvariantCulture, $"burning={flows.BurningVoxels}vox ({flows.BurningKw:0.0}kW), smoke={flows.SmokeGrams:0.0}g, water={flows.WaterCubicMetres:0.00}m3");
            if (!string.IsNullOrWhiteSpace(flows.LocalNote))
            {
                sb.Append("; ").Append(flows.LocalNote.Trim());
            }

            sb.AppendLine();
        }

        sb.Append("[/INTERACTION]");
        return sb.ToString();
    }

    public static async Task<OsirisAdjudication> AdjudicateAsync(
        LocalInferenceClient client,
        HelpersRoleConfig role,
        OsirisAdjudicationRequest request,
        string stateKey,
        CancellationToken ct = default)
    {
        if (!role.Enabled)
        {
            return new OsirisAdjudication(OsirisVerdict.None, OsirisDecisionPath.Fallback, stateKey, 0.0, 0.0, []);
        }

        string model = string.IsNullOrWhiteSpace(role.Model) ? "osiris" : role.Model.Trim();
        string userPrompt = BuildPrompt(request);
        Stopwatch sw = Stopwatch.StartNew();
        InferenceCompletion result = await client.CompleteAsync(
            model,
            SystemPrompt,
            userPrompt,
            maxTokens: 220,
            stop: null,
            ct: ct).ConfigureAwait(false);
        sw.Stop();
        double latencyMs = Math.Round(sw.Elapsed.TotalMilliseconds, 2);

        if (!result.Ok)
        {
            return new OsirisAdjudication(
                OsirisVerdict.None,
                OsirisDecisionPath.Fallback,
                stateKey,
                latencyMs,
                0.0,
                [],
                RawOutput: result.Text,
                Error: result.Error);
        }

        bool hasLogprobs = result.MeanLogprob.HasValue;
        double confidence = hasLogprobs ? result.Confidence : 1.0;
        if (hasLogprobs && confidence < role.ConfirmThreshold)
        {
            return new OsirisAdjudication(
                OsirisVerdict.None,
                OsirisDecisionPath.Osiris,
                stateKey,
                latencyMs,
                confidence,
                [],
                RawOutput: result.Text,
                Error: $"Confidence {confidence:0.00} below confirm threshold {role.ConfirmThreshold:0.00}.");
        }

        return ValidateOutput(result.Text, request, OsirisDecisionPath.Osiris, stateKey, latencyMs, confidence);
    }

    /// <summary>Parses and strictly validates one Osiris JSON response against the active module's closed vocabulary.</summary>
    public static OsirisAdjudication ValidateOutput(
        string rawOutput,
        OsirisAdjudicationRequest request,
        OsirisDecisionPath path,
        string stateKey,
        double latencyMs,
        double confidence)
    {
        string jsonText = ExtractJsonObject(rawOutput);
        if (string.IsNullOrWhiteSpace(jsonText))
        {
            return new OsirisAdjudication(
                OsirisVerdict.None,
                path,
                stateKey,
                latencyMs,
                confidence,
                [],
                RawOutput: rawOutput,
                Error: "Osiris returned non-JSON output.");
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(jsonText);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return Reject(path, stateKey, latencyMs, confidence, rawOutput, "Osiris output must be a JSON object.");
            }

            string verdict = root.TryGetProperty("verdict", out JsonElement vProp) && vProp.ValueKind == JsonValueKind.String
                ? (vProp.GetString() ?? "").Trim().ToLowerInvariant()
                : "";

            if (verdict == "invalid")
            {
                string reason = root.TryGetProperty("reason", out JsonElement rProp) && rProp.ValueKind == JsonValueKind.String
                    ? (rProp.GetString() ?? "").Trim()
                    : "";
                if (string.IsNullOrWhiteSpace(reason))
                {
                    return Reject(path, stateKey, latencyMs, confidence, rawOutput, "invalid verdict requires a non-empty reason.");
                }

                return new OsirisAdjudication(
                    OsirisVerdict.Invalid,
                    path,
                    stateKey,
                    latencyMs,
                    confidence,
                    [],
                    InvalidReason: Truncate(reason, 220),
                    BlastRadius: "none",
                    RawOutput: rawOutput);
            }

            if (verdict == "missing_vocabulary")
            {
                string suggested = root.TryGetProperty("suggested_effect", out JsonElement sProp) && sProp.ValueKind == JsonValueKind.String
                    ? (sProp.GetString() ?? "").Trim()
                    : "";
                if (string.IsNullOrWhiteSpace(suggested))
                {
                    return Reject(path, stateKey, latencyMs, confidence, rawOutput, "missing_vocabulary requires suggested_effect.");
                }

                List<string> concepts = [];
                if (root.TryGetProperty("missing_concepts", out JsonElement cProp) && cProp.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in cProp.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                        {
                            string token = (item.GetString() ?? "").Trim();
                            if (!string.IsNullOrWhiteSpace(token))
                            {
                                concepts.Add(token);
                            }
                        }
                    }
                }

                if (concepts.Count == 0)
                {
                    return Reject(path, stateKey, latencyMs, confidence, rawOutput, "missing_vocabulary requires missing_concepts.");
                }

                string reason = root.TryGetProperty("reason", out JsonElement rProp) && rProp.ValueKind == JsonValueKind.String
                    ? (rProp.GetString() ?? "").Trim()
                    : "module lacks declared vocabulary for this effect";

                return new OsirisAdjudication(
                    OsirisVerdict.MissingVocabulary,
                    path,
                    stateKey,
                    latencyMs,
                    confidence,
                    [],
                    InvalidReason: Truncate(reason, 220),
                    SuggestedEffect: Truncate(suggested, 220),
                    MissingConcepts: concepts.Take(6).ToList(),
                    BlastRadius: "none",
                    RawOutput: rawOutput);
            }

            if (verdict == "matched")
            {
                if (!root.TryGetProperty("operations", out JsonElement opsProp)
                    || opsProp.ValueKind != JsonValueKind.Array)
                {
                    return Reject(path, stateKey, latencyMs, confidence, rawOutput, "matched verdict requires operations array.");
                }

                int opCount = opsProp.GetArrayLength();
                if (opCount is < 1 or > 5)
                {
                    return Reject(path, stateKey, latencyMs, confidence, rawOutput, "matched.operations must contain 1..5 operations.");
                }

                string text = root.TryGetProperty("text", out JsonElement tProp) && tProp.ValueKind == JsonValueKind.String
                    ? (tProp.GetString() ?? "").Trim()
                    : "";
                if (string.IsNullOrWhiteSpace(text))
                {
                    return Reject(path, stateKey, latencyMs, confidence, rawOutput, "matched.text is required.");
                }

                Dictionary<string, string> validStimuli = BuildVocabLookup(request.Stimuli.Select(s => s.Id));
                Dictionary<string, string> validConditions = BuildVocabLookup(request.Conditions.Select(c => c.Id));
                Dictionary<string, string> validItems = BuildVocabLookup(request.ItemIds);

                List<OsirisOp> validatedOps = [];
                foreach (JsonElement rawOp in opsProp.EnumerateArray())
                {
                    if (rawOp.ValueKind != JsonValueKind.Object)
                    {
                        return Reject(path, stateKey, latencyMs, confidence, rawOutput, "operation entry must be a JSON object.");
                    }

                    string opName = rawOp.TryGetProperty("op", out JsonElement opEl) && opEl.ValueKind == JsonValueKind.String
                        ? (opEl.GetString() ?? "").Trim()
                        : "";
                    if (!AllowedOps.Contains(opName))
                    {
                        return Reject(path, stateKey, latencyMs, confidence, rawOutput, $"unsupported op '{opName}'.");
                    }

                    string to = NormalizeRecipient(
                        rawOp.TryGetProperty("to", out JsonElement toEl) && toEl.ValueKind == JsonValueKind.String
                            ? toEl.GetString()
                            : null,
                        request);

                    if (!AllowedTargets.Contains(to))
                    {
                        return Reject(path, stateKey, latencyMs, confidence, rawOutput, $"unsupported op.to '{to}'.");
                    }

                    switch (opName)
                    {
                        case "deliver_stimulus":
                        {
                            string rawStim = rawOp.TryGetProperty("stimulus", out JsonElement sEl) && sEl.ValueKind == JsonValueKind.String
                                ? (sEl.GetString() ?? "").Trim()
                                : "";
                            if (!TryLookupVocab(validStimuli, rawStim, out string canonicalStim))
                            {
                                return Reject(path, stateKey, latencyMs, confidence, rawOutput, $"unknown stimulus '{rawStim}'.");
                            }

                            decimal amount = 1m;
                            if (rawOp.TryGetProperty("amount", out JsonElement aEl) && aEl.ValueKind == JsonValueKind.Number)
                            {
                                amount = aEl.GetDecimal();
                            }

                            if (amount <= 0m || amount > 10m)
                            {
                                return Reject(path, stateKey, latencyMs, confidence, rawOutput, $"invalid stimulus amount '{amount}'.");
                            }

                            validatedOps.Add(new OsirisOp(opName, to, Stimulus: canonicalStim, Amount: amount));
                            break;
                        }

                        case "apply_condition" or "remove_condition":
                        {
                            string rawCond = rawOp.TryGetProperty("condition", out JsonElement cEl) && cEl.ValueKind == JsonValueKind.String
                                ? (cEl.GetString() ?? "").Trim()
                                : "";
                            if (!TryLookupVocab(validConditions, rawCond, out string canonicalCond))
                            {
                                return Reject(path, stateKey, latencyMs, confidence, rawOutput, $"unknown condition '{rawCond}'.");
                            }

                            validatedOps.Add(new OsirisOp(opName, to, Condition: canonicalCond));
                            break;
                        }

                        case "transform_item" or "give_item" or "take_item":
                        {
                            string rawItem = rawOp.TryGetProperty("item", out JsonElement iEl) && iEl.ValueKind == JsonValueKind.String
                                ? (iEl.GetString() ?? "").Trim()
                                : "";
                            if (!TryLookupVocab(validItems, rawItem, out string canonicalItem))
                            {
                                return Reject(path, stateKey, latencyMs, confidence, rawOutput, $"unknown item '{rawItem}'.");
                            }

                            int count = 1;
                            if (opName != "transform_item" && rawOp.TryGetProperty("count", out JsonElement cntEl) && cntEl.ValueKind == JsonValueKind.Number)
                            {
                                count = Math.Clamp(cntEl.GetInt32(), 1, 10);
                            }

                            validatedOps.Add(new OsirisOp(opName, to, Item: canonicalItem, Count: count));
                            break;
                        }

                        case "spend_charge":
                        {
                            decimal amount = 1m;
                            if (rawOp.TryGetProperty("amount", out JsonElement aEl) && aEl.ValueKind == JsonValueKind.Number)
                            {
                                amount = Math.Clamp(aEl.GetDecimal(), 1m, 5m);
                            }

                            validatedOps.Add(new OsirisOp(opName, to, Amount: amount));
                            break;
                        }

                        case "set_state" or "set_item_state":
                        {
                            string key = rawOp.TryGetProperty("key", out JsonElement kEl) && kEl.ValueKind == JsonValueKind.String
                                ? (kEl.GetString() ?? "").Trim()
                                : "";
                            if (string.IsNullOrWhiteSpace(key))
                            {
                                return Reject(path, stateKey, latencyMs, confidence, rawOutput, $"{opName} requires non-empty key.");
                            }

                            string val = "true";
                            if (rawOp.TryGetProperty("value", out JsonElement valEl))
                            {
                                val = valEl.ValueKind switch
                                {
                                    JsonValueKind.String => valEl.GetString() ?? "",
                                    JsonValueKind.True => "true",
                                    JsonValueKind.False => "false",
                                    JsonValueKind.Number => valEl.GetRawText(),
                                    _ => "true",
                                };
                            }

                            validatedOps.Add(new OsirisOp(opName, to, Key: key, Value: val));
                            break;
                        }

                        case "remove_object":
                        {
                            validatedOps.Add(new OsirisOp(opName, to));
                            break;
                        }

                        case "text":
                        {
                            string opText = rawOp.TryGetProperty("text", out JsonElement txEl) && txEl.ValueKind == JsonValueKind.String
                                ? (txEl.GetString() ?? "").Trim()
                                : "";
                            if (string.IsNullOrWhiteSpace(opText))
                            {
                                return Reject(path, stateKey, latencyMs, confidence, rawOutput, "text op requires non-empty text.");
                            }

                            validatedOps.Add(new OsirisOp(opName, to, Text: Truncate(opText, 200)));
                            break;
                        }
                    }
                }

                bool consumeSubject = root.TryGetProperty("consume_subject", out JsonElement csEl) && csEl.ValueKind == JsonValueKind.True;
                string blast = ClassifyBlastRadius(validatedOps);
                return new OsirisAdjudication(
                    OsirisVerdict.Matched,
                    path,
                    stateKey,
                    latencyMs,
                    confidence,
                    validatedOps,
                    ConsumeSubject: consumeSubject,
                    NarrationText: Truncate(text, 220),
                    BlastRadius: blast,
                    RawOutput: rawOutput);
            }

            return Reject(path, stateKey, latencyMs, confidence, rawOutput, $"unknown Osiris verdict '{verdict}'.");
        }
        catch (JsonException ex)
        {
            return Reject(path, stateKey, latencyMs, confidence, rawOutput, $"Invalid Osiris JSON: {ex.Message}");
        }
    }

    public static string ClassifyBlastRadius(IReadOnlyList<OsirisOp> ops)
    {
        if (ops.Count == 0)
        {
            return "none";
        }

        if (ops.Any(o => o.Op == "remove_object"))
        {
            return "destructive";
        }

        if (ops.Any(o => o.To is "adjacent" or "cell"))
        {
            return "adjacent_spread";
        }

        return "local";
    }

    private static string FormatEntity(OsirisEntitySnapshot entity)
    {
        StringBuilder sb = new();
        sb.Append(entity.Kind).Append(' ').Append(entity.Id).Append(" \"").Append(entity.Name).Append('"');
        if (!string.IsNullOrWhiteSpace(entity.Material))
        {
            sb.Append(" material=").Append(entity.Material);
        }

        IEnumerable<string> effectiveTags = entity.Sealed == false
            ? entity.Tags.Where(t => !string.Equals(t, "sealed", StringComparison.OrdinalIgnoreCase))
            : entity.Tags;
        sb.Append(" tags=[").Append(string.Join(",", effectiveTags)).Append(']');
        sb.Append(" cond=").Append(entity.Conditions.Count > 0 ? string.Join(",", entity.Conditions) : "none");
        if (entity.Sealed is bool sealedFlag)
        {
            sb.Append(" sealed=").Append(sealedFlag ? "true" : "false");
        }

        if (entity.State is { Count: > 0 })
        {
            sb.Append(" state={")
                .Append(string.Join(",", entity.State.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={kv.Value}")))
                .Append('}');
        }

        if (entity.Contents is { Count: > 0 } && entity.Sealed != true)
        {
            sb.Append(" contents=[").Append(string.Join(",", entity.Contents)).Append(']');
        }

        if (!string.IsNullOrWhiteSpace(entity.Description))
        {
            sb.Append(" desc=\"").Append(entity.Description.Trim()).Append('"');
        }

        return sb.ToString();
    }

    private static string? FormatEntityReactions(IReadOnlyList<OsirisVocabMaterial> materials, OsirisEntitySnapshot entity)
    {
        if (materials.Count == 0)
        {
            return null;
        }

        HashSet<string> lookup = new(entity.Tags, StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(entity.Material))
        {
            lookup.Add(entity.Material);
        }

        foreach (string cond in entity.Conditions)
        {
            lookup.Add(StripModulePrefix(cond));
        }

        List<string> matched = [];
        foreach (OsirisVocabMaterial mat in materials)
        {
            if (lookup.Contains(mat.Tag) && mat.Reactions.Count > 0)
            {
                matched.Add($"{mat.Tag}[{string.Join(",", mat.Reactions)}]");
            }
        }

        return matched.Count > 0 ? string.Join(" | ", matched) : null;
    }

    private static string NormalizeRecipient(string? rawTo, OsirisAdjudicationRequest request)
    {
        if (string.IsNullOrWhiteSpace(rawTo))
        {
            return "target";
        }

        string trimmed = rawTo.Trim().ToLowerInvariant();
        if (AllowedTargets.Contains(trimmed))
        {
            return trimmed;
        }

        string stripped = StripEntityKindPrefix(trimmed);
        if (MatchesEntity(stripped, request.Target))
        {
            return "target";
        }

        if (request.Subject is { } subj && MatchesEntity(stripped, subj))
        {
            return "subject";
        }

        return trimmed;
    }

    private static string StripEntityKindPrefix(string value)
    {
        string[] prefixes = ["object ", "item ", "actor ", "fixture ", "container ", "object:", "item:", "actor:"];
        foreach (string p in prefixes)
        {
            if (value.StartsWith(p, StringComparison.Ordinal))
            {
                return value[p.Length..].Trim();
            }
        }

        return value;
    }

    private static bool MatchesEntity(string token, OsirisEntitySnapshot entity) =>
        string.Equals(token, entity.Id, StringComparison.OrdinalIgnoreCase)
        || string.Equals(token, StripModulePrefix(entity.Id), StringComparison.OrdinalIgnoreCase)
        || string.Equals(token, entity.Name, StringComparison.OrdinalIgnoreCase);

    private static Dictionary<string, string> BuildVocabLookup(IEnumerable<string> ids)
    {
        Dictionary<string, string> map = new(StringComparer.OrdinalIgnoreCase);
        foreach (string id in ids)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                continue;
            }

            string trimmed = id.Trim();
            map[trimmed] = trimmed;
            string bare = StripModulePrefix(trimmed);
            map.TryAdd(bare, trimmed);
        }

        return map;
    }

    private static bool TryLookupVocab(Dictionary<string, string> map, string raw, out string canonical)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            canonical = "";
            return false;
        }

        string trimmed = raw.Trim();
        if (map.TryGetValue(trimmed, out string? found))
        {
            canonical = found;
            return true;
        }

        string bare = StripModulePrefix(trimmed);
        if (map.TryGetValue(bare, out found))
        {
            canonical = found;
            return true;
        }

        canonical = "";
        return false;
    }

    public static string StripModulePrefix(string id)
    {
        int colon = id.IndexOf(':');
        return colon >= 0 && colon + 1 < id.Length ? id[(colon + 1)..] : id;
    }

    private static OsirisAdjudication Reject(
        OsirisDecisionPath path,
        string stateKey,
        double latencyMs,
        double confidence,
        string rawOutput,
        string error) =>
        new(OsirisVerdict.None, path, stateKey, latencyMs, confidence, [], RawOutput: rawOutput, Error: error);

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max];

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

    [GeneratedRegex(@"<think>[\s\S]*?</think>", RegexOptions.IgnoreCase)]
    private static partial Regex ThinkBlockRegex();
}
