using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Kernel.Facts;

namespace RustyTales.Kernel.Trace;

/// <summary>One canonical fact recorded in a deterministic play trace, preserving exact <see cref="TextFact"/> metadata.</summary>
public sealed record TraceFactRecord(
    string Kind,
    string Text,
    string? MessageId = null,
    bool PageWait = false,
    IReadOnlyList<string>? Rolls = null,
    JsonNode? Details = null);

/// <summary>
/// A deterministic, ruleset-agnostic snapshot of raw runtime state keyed by canonical path
/// (variables, keyed maps, bitsets, characters, module script state, and module-projected raw catalog entries).
/// </summary>
public sealed record RawStateSnapshot(SortedDictionary<string, JsonNode?> Entries)
{
    public static RawStateSnapshot Empty => new(new SortedDictionary<string, JsonNode?>(StringComparer.Ordinal));

    public JsonObject ToJsonObject()
    {
        JsonObject root = [];
        foreach (KeyValuePair<string, JsonNode?> entry in Entries)
        {
            root[entry.Key] = entry.Value?.DeepClone();
        }

        return root;
    }

    public static RawStateSnapshot FromJsonObject(JsonObject? obj)
    {
        SortedDictionary<string, JsonNode?> entries = new(StringComparer.Ordinal);
        if (obj is not null)
        {
            foreach (KeyValuePair<string, JsonNode?> pair in obj)
            {
                entries[pair.Key] = pair.Value?.DeepClone();
            }
        }

        return new RawStateSnapshot(entries);
    }
}

/// <summary>One explicit structural difference between two <see cref="RawStateSnapshot"/> trees.</summary>
public sealed record RawStateDiffEntry(string Path, string Kind, JsonNode? Expected, JsonNode? Actual);

/// <summary>One recorded step of a canonical play trace: input command, emitted facts, raw-state snapshot, and diff from the previous step.</summary>
public sealed record TraceStepRecord(
    int Index,
    string? Input,
    IReadOnlyList<TraceFactRecord> Facts,
    RawStateSnapshot RawState,
    IReadOnlyList<RawStateDiffEntry> RawStateDiff,
    string? Error = null);

/// <summary>A complete canonical trace document emitted by a seeded run, comparable against an oracle trace.</summary>
public sealed record TraceDocument(
    int Format,
    ulong Seed,
    string Campaign,
    IReadOnlyList<TraceStepRecord> Steps,
    JsonNode? Rng = null)
{
    public const int CurrentFormat = 1;
}

/// <summary>Per-step differences found when comparing an actual trace against an expected oracle trace.</summary>
public sealed record TraceStepDiff(
    int StepIndex,
    string? ExpectedInput,
    string? ActualInput,
    IReadOnlyList<string> FactDiffs,
    IReadOnlyList<RawStateDiffEntry> RawStateDiffs);

/// <summary>Structured result of comparing a trace against an expected oracle trace.</summary>
public sealed record TraceComparisonResult(
    bool Equal,
    IReadOnlyList<string> HeaderDiffs,
    IReadOnlyList<TraceStepDiff> StepDiffs);

/// <summary>Contract for emitting canonical seeded run traces with facts and structured raw-state snapshots.</summary>
public interface ITraceEmitter
{
    void BeginRun(ulong seed, string campaignId);

    void RecordStep(int index, string? input, IReadOnlyList<PlayFact> facts, RawStateSnapshot rawState, string? error = null);

    TraceDocument Complete();
}

/// <summary>Default deterministic trace emitter producing canonical JSON and JSONL traces with explicit raw-state diffs.</summary>
public sealed class CanonicalTraceEmitter : ITraceEmitter
{
    private static readonly JsonSerializerOptions CompactOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly JsonSerializerOptions IndentedOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private ulong _seed;
    private string _campaign = "";
    private JsonNode? _rng;
    private readonly List<TraceStepRecord> _steps = [];
    private RawStateSnapshot? _previousState;

    public void BeginRun(ulong seed, string campaignId) => BeginRun(seed, campaignId, null);

    public void BeginRun(ulong seed, string campaignId, JsonNode? rng)
    {
        _seed = seed;
        _campaign = campaignId;
        _rng = rng?.DeepClone();
        _steps.Clear();
        _previousState = null;
    }

    public void RecordStep(int index, string? input, IReadOnlyList<PlayFact> facts, RawStateSnapshot rawState, string? error = null)
    {
        List<TraceFactRecord> recordedFacts = new(facts.Count);
        foreach (PlayFact fact in facts)
        {
            recordedFacts.Add(ToFactRecord(fact));
        }

        IReadOnlyList<RawStateDiffEntry> diff = _previousState is null
            ? []
            : TraceComparer.DiffRawState(_previousState, rawState);
        _steps.Add(new TraceStepRecord(index, input, recordedFacts, rawState, diff, error));
        _previousState = rawState;
    }

    public TraceDocument Complete() => new(TraceDocument.CurrentFormat, _seed, _campaign, _steps.ToList(), _rng?.DeepClone());

    public static TraceFactRecord ToFactRecord(PlayFact fact)
    {
        string? messageId = null;
        bool pageWait = false;
        if (fact is TextFact textFact)
        {
            messageId = textFact.MessageId;
            pageWait = textFact.PageWait;
        }

        IReadOnlyList<string>? rolls = fact.Rolls.Count == 0
            ? null
            : fact.Rolls.Select(r => r.ToString()).ToList();

        JsonNode? details = null;
        if (fact.Details is (string key, object value))
        {
            JsonObject detailObj = new()
            {
                [key] = JsonSerializer.SerializeToNode(value, CompactOptions),
            };
            details = detailObj;
        }

        return new TraceFactRecord(fact.Kind, fact.Describe(), messageId, pageWait, rolls, details);
    }

    public static string WriteJson(TraceDocument document, bool indented = true)
    {
        JsonObject root = new()
        {
            ["format"] = document.Format,
            ["seed"] = document.Seed.ToString(CultureInfo.InvariantCulture),
            ["campaign"] = document.Campaign,
        };
        if (document.Rng is not null)
        {
            root["rng"] = document.Rng.DeepClone();
        }

        root["steps"] = new JsonArray(document.Steps.Select(StepToJson).ToArray());
        return root.ToJsonString(indented ? IndentedOptions : CompactOptions);
    }

    public static string WriteJsonLines(TraceDocument document)
    {
        List<string> lines = new(document.Steps.Count + 1);
        JsonObject header = new()
        {
            ["record"] = "header",
            ["format"] = document.Format,
            ["seed"] = document.Seed.ToString(CultureInfo.InvariantCulture),
            ["campaign"] = document.Campaign,
        };
        if (document.Rng is not null)
        {
            header["rng"] = document.Rng.DeepClone();
        }

        lines.Add(header.ToJsonString(CompactOptions));
        foreach (TraceStepRecord step in document.Steps)
        {
            JsonObject line = StepToJson(step);
            line["record"] = "step";
            lines.Add(line.ToJsonString(CompactOptions));
        }

        return string.Join('\n', lines) + "\n";
    }

    public static TraceDocument ReadJson(string json)
    {
        JsonObject root = JsonNode.Parse(json)?.AsObject()
            ?? throw new FormatException("Trace JSON root must be an object.");
        int format = root["format"]?.GetValue<int>() ?? TraceDocument.CurrentFormat;
        ulong seed = ParseSeed(root["seed"]);
        string campaign = root["campaign"]?.GetValue<string>() ?? "";
        JsonNode? rng = root["rng"]?.DeepClone();
        List<TraceStepRecord> steps = [];
        if (root["steps"] is JsonArray arr)
        {
            foreach (JsonNode? node in arr)
            {
                if (node is JsonObject stepObj)
                {
                    steps.Add(StepFromJson(stepObj));
                }
            }
        }

        return new TraceDocument(format, seed, campaign, steps, rng);
    }

    public static TraceDocument ReadJsonLines(string jsonl)
    {
        int format = TraceDocument.CurrentFormat;
        ulong seed = 0;
        string campaign = "";
        JsonNode? rng = null;
        List<TraceStepRecord> steps = [];
        foreach (string rawLine in jsonl.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            JsonObject obj = JsonNode.Parse(line)?.AsObject()
                ?? throw new FormatException("Each trace JSONL line must be a JSON object.");
            string? kind = obj["record"]?.GetValue<string>();
            if (string.Equals(kind, "header", StringComparison.Ordinal))
            {
                format = obj["format"]?.GetValue<int>() ?? TraceDocument.CurrentFormat;
                seed = ParseSeed(obj["seed"]);
                campaign = obj["campaign"]?.GetValue<string>() ?? "";
                rng = obj["rng"]?.DeepClone();
            }
            else
            {
                steps.Add(StepFromJson(obj));
            }
        }

        return new TraceDocument(format, seed, campaign, steps, rng);
    }

    private static ulong ParseSeed(JsonNode? node)
    {
        if (node is null)
        {
            return 0;
        }

        if (node is JsonValue val)
        {
            if (val.TryGetValue(out ulong u))
            {
                return u;
            }

            if (val.TryGetValue(out long l) && l >= 0)
            {
                return (ulong)l;
            }

            if (val.TryGetValue(out string? s) && ulong.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out ulong parsed))
            {
                return parsed;
            }
        }

        return 0;
    }

    private static JsonObject StepToJson(TraceStepRecord step)
    {
        JsonArray facts = new(step.Facts.Select(fact =>
        {
            JsonObject f = new()
            {
                ["kind"] = fact.Kind,
                ["text"] = fact.Text,
            };
            if (fact.MessageId is not null)
            {
                f["message_id"] = fact.MessageId;
            }

            if (fact.PageWait)
            {
                f["page_wait"] = true;
            }

            if (fact.Rolls is { Count: > 0 })
            {
                f["rolls"] = new JsonArray(fact.Rolls.Select(r => (JsonNode)r).ToArray());
            }

            if (fact.Details is not null)
            {
                f["details"] = fact.Details.DeepClone();
            }

            return (JsonNode)f;
        }).ToArray());

        JsonArray diffs = new(step.RawStateDiff.Select(d => (JsonNode)new JsonObject
        {
            ["path"] = d.Path,
            ["kind"] = d.Kind,
            ["expected"] = d.Expected?.DeepClone(),
            ["actual"] = d.Actual?.DeepClone(),
        }).ToArray());

        JsonObject obj = new()
        {
            ["index"] = step.Index,
            ["input"] = step.Input,
            ["facts"] = facts,
            ["raw_state"] = step.RawState.ToJsonObject(),
            ["raw_state_diff"] = diffs,
        };
        if (step.Error is not null)
        {
            obj["error"] = step.Error;
        }

        return obj;
    }

    private static TraceStepRecord StepFromJson(JsonObject obj)
    {
        int index = obj["index"]?.GetValue<int>() ?? 0;
        string? input = obj["input"]?.GetValue<string>();
        string? error = obj["error"]?.GetValue<string>();
        List<TraceFactRecord> facts = [];
        if (obj["facts"] is JsonArray factArr)
        {
            foreach (JsonNode? fn in factArr)
            {
                if (fn is not JsonObject fo)
                {
                    continue;
                }

                List<string>? rolls = fo["rolls"] is JsonArray ra
                    ? ra.Select(r => r?.GetValue<string>() ?? "").ToList()
                    : null;
                facts.Add(new TraceFactRecord(
                    fo["kind"]?.GetValue<string>() ?? "",
                    fo["text"]?.GetValue<string>() ?? "",
                    fo["message_id"]?.GetValue<string>(),
                    fo["page_wait"]?.GetValue<bool>() ?? false,
                    rolls,
                    fo["details"]?.DeepClone()));
            }
        }

        RawStateSnapshot rawState = RawStateSnapshot.FromJsonObject(obj["raw_state"] as JsonObject);
        List<RawStateDiffEntry> diffs = [];
        if (obj["raw_state_diff"] is JsonArray diffArr)
        {
            foreach (JsonNode? dn in diffArr)
            {
                if (dn is JsonObject diffObj)
                {
                    diffs.Add(new RawStateDiffEntry(
                        diffObj["path"]?.GetValue<string>() ?? "",
                        diffObj["kind"]?.GetValue<string>() ?? "changed",
                        diffObj["expected"]?.DeepClone(),
                        diffObj["actual"]?.DeepClone()));
                }
            }
        }

        return new TraceStepRecord(index, input, facts, rawState, diffs, error);
    }
}

/// <summary>Canonical structural comparer for raw-state snapshots and full seeded traces against expected oracle traces.</summary>
public static class TraceComparer
{
    public static IReadOnlyList<RawStateDiffEntry> DiffRawState(RawStateSnapshot expected, RawStateSnapshot actual)
    {
        List<RawStateDiffEntry> diffs = [];
        SortedSet<string> keys = new(expected.Entries.Keys, StringComparer.Ordinal);
        keys.UnionWith(actual.Entries.Keys);
        foreach (string key in keys)
        {
            bool inExp = expected.Entries.TryGetValue(key, out JsonNode? expVal);
            bool inAct = actual.Entries.TryGetValue(key, out JsonNode? actVal);
            if (!inExp)
            {
                diffs.Add(new RawStateDiffEntry(key, "added", null, actVal?.DeepClone()));
            }
            else if (!inAct)
            {
                diffs.Add(new RawStateDiffEntry(key, "removed", expVal?.DeepClone(), null));
            }
            else
            {
                DiffNode(key, expVal, actVal, diffs);
            }
        }

        return diffs;
    }

    public static TraceComparisonResult Compare(TraceDocument expected, TraceDocument actual)
    {
        List<string> headerDiffs = [];
        if (expected.Seed != actual.Seed)
        {
            headerDiffs.Add($"seed: expected {expected.Seed}, actual {actual.Seed}");
        }

        if (!string.Equals(expected.Campaign, actual.Campaign, StringComparison.Ordinal))
        {
            headerDiffs.Add($"campaign: expected '{expected.Campaign}', actual '{actual.Campaign}'");
        }

        if (!JsonNode.DeepEquals(expected.Rng, actual.Rng))
        {
            headerDiffs.Add($"rng: expected {expected.Rng?.ToJsonString() ?? "null"}, actual {actual.Rng?.ToJsonString() ?? "null"}");
        }

        if (expected.Steps.Count != actual.Steps.Count)
        {
            headerDiffs.Add($"steps.count: expected {expected.Steps.Count}, actual {actual.Steps.Count}");
        }

        List<TraceStepDiff> stepDiffs = [];
        int count = Math.Max(expected.Steps.Count, actual.Steps.Count);
        for (int i = 0; i < count; i++)
        {
            TraceStepRecord? exp = i < expected.Steps.Count ? expected.Steps[i] : null;
            TraceStepRecord? act = i < actual.Steps.Count ? actual.Steps[i] : null;
            List<string> factDiffs = [];
            IReadOnlyList<RawStateDiffEntry> rawDiffs;

            if (exp is null || act is null)
            {
                factDiffs.Add(exp is null ? $"unexpected extra step {i}" : $"missing expected step {i}");
                rawDiffs = DiffRawState(exp?.RawState ?? RawStateSnapshot.Empty, act?.RawState ?? RawStateSnapshot.Empty);
                stepDiffs.Add(new TraceStepDiff(i, exp?.Input, act?.Input, factDiffs, rawDiffs));
                continue;
            }

            if (!string.Equals(exp.Input, act.Input, StringComparison.Ordinal))
            {
                factDiffs.Add($"input: expected '{exp.Input}', actual '{act.Input}'");
            }

            if (!string.Equals(exp.Error, act.Error, StringComparison.Ordinal))
            {
                factDiffs.Add($"error: expected '{exp.Error}', actual '{act.Error}'");
            }

            int factCount = Math.Max(exp.Facts.Count, act.Facts.Count);
            for (int fi = 0; fi < factCount; fi++)
            {
                if (fi >= exp.Facts.Count)
                {
                    factDiffs.Add($"fact[{fi}]: unexpected {act.Facts[fi].Kind} \"{act.Facts[fi].Text}\"");
                    continue;
                }

                if (fi >= act.Facts.Count)
                {
                    factDiffs.Add($"fact[{fi}]: missing {exp.Facts[fi].Kind} \"{exp.Facts[fi].Text}\"");
                    continue;
                }

                TraceFactRecord ef = exp.Facts[fi];
                TraceFactRecord af = act.Facts[fi];
                if (!string.Equals(ef.Kind, af.Kind, StringComparison.Ordinal))
                {
                    factDiffs.Add($"fact[{fi}].kind: expected '{ef.Kind}', actual '{af.Kind}'");
                }

                if (!string.Equals(ef.Text, af.Text, StringComparison.Ordinal))
                {
                    factDiffs.Add($"fact[{fi}].text: expected '{ef.Text}', actual '{af.Text}'");
                }

                if (!string.Equals(ef.MessageId, af.MessageId, StringComparison.Ordinal))
                {
                    factDiffs.Add($"fact[{fi}].message_id: expected '{ef.MessageId ?? "null"}', actual '{af.MessageId ?? "null"}'");
                }

                if (ef.PageWait != af.PageWait)
                {
                    factDiffs.Add($"fact[{fi}].page_wait: expected {ef.PageWait}, actual {af.PageWait}");
                }

                IReadOnlyList<string> expRolls = ef.Rolls ?? [];
                IReadOnlyList<string> actRolls = af.Rolls ?? [];
                int rollCount = Math.Max(expRolls.Count, actRolls.Count);
                for (int ri = 0; ri < rollCount; ri++)
                {
                    if (ri >= expRolls.Count)
                    {
                        factDiffs.Add($"fact[{fi}].rolls[{ri}]: unexpected '{actRolls[ri]}'");
                    }
                    else if (ri >= actRolls.Count)
                    {
                        factDiffs.Add($"fact[{fi}].rolls[{ri}]: missing '{expRolls[ri]}'");
                    }
                    else if (!string.Equals(expRolls[ri], actRolls[ri], StringComparison.Ordinal))
                    {
                        factDiffs.Add($"fact[{fi}].rolls[{ri}]: expected '{expRolls[ri]}', actual '{actRolls[ri]}'");
                    }
                }

                List<RawStateDiffEntry> detailDiffs = [];
                DiffNode($"fact[{fi}].details", ef.Details, af.Details, detailDiffs);
                foreach (RawStateDiffEntry detailDiff in detailDiffs)
                {
                    factDiffs.Add($"{detailDiff.Path}: expected {detailDiff.Expected?.ToJsonString() ?? "null"}, actual {detailDiff.Actual?.ToJsonString() ?? "null"}");
                }
            }

            rawDiffs = DiffRawState(exp.RawState, act.RawState);
            if (factDiffs.Count > 0 || rawDiffs.Count > 0)
            {
                stepDiffs.Add(new TraceStepDiff(i, exp.Input, act.Input, factDiffs, rawDiffs));
            }
        }

        return new TraceComparisonResult(headerDiffs.Count == 0 && stepDiffs.Count == 0, headerDiffs, stepDiffs);
    }

    private static void DiffNode(string path, JsonNode? expected, JsonNode? actual, List<RawStateDiffEntry> diffs)
    {
        if (expected is null && actual is null)
        {
            return;
        }

        if (expected is null || actual is null)
        {
            diffs.Add(new RawStateDiffEntry(path, "changed", expected?.DeepClone(), actual?.DeepClone()));
            return;
        }

        if (expected is JsonObject expObj && actual is JsonObject actObj)
        {
            SortedSet<string> keys = new(expObj.Select(kv => kv.Key), StringComparer.Ordinal);
            foreach (KeyValuePair<string, JsonNode?> kv in actObj)
            {
                keys.Add(kv.Key);
            }

            foreach (string key in keys)
            {
                bool inExp = expObj.TryGetPropertyValue(key, out JsonNode? ev);
                bool inAct = actObj.TryGetPropertyValue(key, out JsonNode? av);
                string childPath = $"{path}.{key}";
                if (!inExp)
                {
                    diffs.Add(new RawStateDiffEntry(childPath, "added", null, av?.DeepClone()));
                }
                else if (!inAct)
                {
                    diffs.Add(new RawStateDiffEntry(childPath, "removed", ev?.DeepClone(), null));
                }
                else
                {
                    DiffNode(childPath, ev, av, diffs);
                }
            }

            return;
        }

        if (expected is JsonArray expArr && actual is JsonArray actArr)
        {
            int max = Math.Max(expArr.Count, actArr.Count);
            for (int i = 0; i < max; i++)
            {
                string childPath = $"{path}[{i}]";
                if (i >= expArr.Count)
                {
                    diffs.Add(new RawStateDiffEntry(childPath, "added", null, actArr[i]?.DeepClone()));
                }
                else if (i >= actArr.Count)
                {
                    diffs.Add(new RawStateDiffEntry(childPath, "removed", expArr[i]?.DeepClone(), null));
                }
                else
                {
                    DiffNode(childPath, expArr[i], actArr[i], diffs);
                }
            }

            return;
        }

        if (!JsonNode.DeepEquals(expected, actual))
        {
            diffs.Add(new RawStateDiffEntry(path, "changed", expected.DeepClone(), actual.DeepClone()));
        }
    }
}
