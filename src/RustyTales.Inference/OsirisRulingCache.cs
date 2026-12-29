using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RustyTales.Inference;

/// <summary>One structured audit log entry emitted per systemic adjudication (#13096 / #12275).</summary>
public sealed record OsirisAuditRecord(
    string TimestampUtc,
    string ModuleId,
    string Verb,
    string RawInput,
    OsirisDecisionPath Path,
    OsirisVerdict Verdict,
    string StateKey,
    double LatencyMs,
    double Confidence,
    string BlastRadius,
    int OperationsCount,
    IReadOnlyList<string>? MissingConcepts = null,
    string? Reason = null,
    string? Error = null);

/// <summary>Aggregated metrics over recorded Osiris audit entries for #12275 evaluation reports.</summary>
public sealed record OsirisAuditSummary(
    int TotalDecisions,
    int FastRuleHits,
    int CacheHits,
    int OsirisEscalations,
    int FallbackCount,
    int MatchedCount,
    int InvalidCount,
    int MissingVocabularyCount,
    double CacheReuseRate,
    double EscalationShare,
    double P50LatencyMs,
    double P95LatencyMs);

/// <summary>
/// State-conditioned runtime cache and structured JSONL audit log for Osiris rulings (#13096).
/// Keyed on <c>(module_id, verb, subject tags/conds/state/sealed, target kind/material/tags/conds/state/sealed/contents, world_exception_tags)</c>
/// so state changes (bare water -> oiled water -> oil burned off; sealed flask -> broken; fantasy module override)
/// automatically miss the cache and never reuse stale rulings.
/// </summary>
public sealed class OsirisRulingCache
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, OsirisAdjudication> _entries = new(StringComparer.Ordinal);
    private readonly List<OsirisAuditRecord> _audit = [];
    private string? _auditLogPath;

    public OsirisRulingCache(string? auditLogPath = null)
    {
        _auditLogPath = ResolveAuditPath(auditLogPath);
    }

    public string? AuditLogPath
    {
        get
        {
            lock (_gate)
            {
                return _auditLogPath;
            }
        }
        set
        {
            lock (_gate)
            {
                _auditLogPath = ResolveAuditPath(value);
            }
        }
    }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    /// <summary>
    /// Computes the canonical state-conditioned cache key for <paramref name="request"/>.
    /// Any change to target/subject conditions, exposure (<c>sealed</c>), state keys, contents,
    /// material/tags, or module <c>world_exception_tags</c> produces a distinct key.
    /// </summary>
    public static string ComputeStateKey(OsirisAdjudicationRequest request)
    {
        StringBuilder sb = new();
        sb.Append("mod=").Append(Norm(request.ModuleId));
        sb.Append("|verb=").Append(Norm(request.Verb));
        sb.Append("|subj=").Append(request.Subject is { } s ? EntityKey(s) : "none");
        sb.Append("|targ=").Append(EntityKey(request.Target));
        if (request.WorldExceptionTags is { Count: > 0 })
        {
            sb.Append("|wexc=").Append(JoinSorted(request.WorldExceptionTags));
        }

        return sb.ToString();
    }

    public bool TryGet(string stateKey, out OsirisAdjudication? cached)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(stateKey, out OsirisAdjudication? entry))
            {
                cached = entry with { Path = OsirisDecisionPath.Cache, LatencyMs = 0.0 };
                return true;
            }
        }

        cached = null;
        return false;
    }

    public void Store(string stateKey, OsirisAdjudication adjudication)
    {
        // Only cache validated semantic rulings (never transient network/parse errors).
        if (adjudication.Verdict == OsirisVerdict.None)
        {
            return;
        }

        lock (_gate)
        {
            _entries[stateKey] = adjudication;
        }
    }

    public bool Invalidate(string stateKey)
    {
        lock (_gate)
        {
            return _entries.Remove(stateKey);
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _entries.Clear();
            _audit.Clear();
        }
    }

    public void Record(OsirisAuditRecord record)
    {
        string? logPath;
        lock (_gate)
        {
            _audit.Add(record);
            logPath = _auditLogPath;
        }

        if (!string.IsNullOrWhiteSpace(logPath))
        {
            AppendAuditLine(logPath, record);
        }
    }

    public IReadOnlyList<OsirisAuditRecord> AuditSnapshot()
    {
        lock (_gate)
        {
            return [.. _audit];
        }
    }

    public OsirisAuditSummary GetSummary()
    {
        List<OsirisAuditRecord> snapshot;
        lock (_gate)
        {
            snapshot = [.. _audit];
        }

        int total = snapshot.Count;
        int fast = snapshot.Count(r => r.Path == OsirisDecisionPath.FastRule);
        int cache = snapshot.Count(r => r.Path == OsirisDecisionPath.Cache);
        int osiris = snapshot.Count(r => r.Path == OsirisDecisionPath.Osiris);
        int fallback = snapshot.Count(r => r.Path == OsirisDecisionPath.Fallback);
        int matched = snapshot.Count(r => r.Verdict == OsirisVerdict.Matched);
        int invalid = snapshot.Count(r => r.Verdict == OsirisVerdict.Invalid);
        int missing = snapshot.Count(r => r.Verdict == OsirisVerdict.MissingVocabulary);

        int nonFast = cache + osiris;
        double cacheReuse = nonFast > 0 ? (double)cache / nonFast : 0.0;
        double escalationShare = total > 0 ? (double)osiris / total : 0.0;

        List<double> latencies = snapshot.Select(r => r.LatencyMs).OrderBy(x => x).ToList();
        double p50 = Percentile(latencies, 0.50);
        double p95 = Percentile(latencies, 0.95);

        return new OsirisAuditSummary(
            total,
            fast,
            cache,
            osiris,
            fallback,
            matched,
            invalid,
            missing,
            Math.Round(cacheReuse, 4),
            Math.Round(escalationShare, 4),
            Math.Round(p50, 2),
            Math.Round(p95, 2));
    }

    public static string SerializeAuditRecord(OsirisAuditRecord record)
    {
        JsonObject obj = new()
        {
            ["ts"] = record.TimestampUtc,
            ["module_id"] = record.ModuleId,
            ["verb"] = record.Verb,
            ["raw_input"] = record.RawInput,
            ["path"] = FormatPath(record.Path),
            ["verdict"] = FormatVerdict(record.Verdict),
            ["state_key"] = record.StateKey,
            ["latency_ms"] = record.LatencyMs,
            ["confidence"] = Math.Round(record.Confidence, 4),
            ["blast_radius"] = record.BlastRadius,
            ["ops_count"] = record.OperationsCount,
        };
        if (record.MissingConcepts is { Count: > 0 })
        {
            obj["missing_concepts"] = new JsonArray(record.MissingConcepts.Select(c => (JsonNode)c).ToArray());
        }

        if (!string.IsNullOrWhiteSpace(record.Reason))
        {
            obj["reason"] = record.Reason;
        }

        if (!string.IsNullOrWhiteSpace(record.Error))
        {
            obj["error"] = record.Error;
        }

        return obj.ToJsonString();
    }

    private static string EntityKey(OsirisEntitySnapshot e)
    {
        StringBuilder sb = new();
        sb.Append(Norm(e.Kind)).Append(':');
        // Include both ID/material and sorted tags so distinct homonyms or material variants stay separate.
        sb.Append(Norm(OsirisAdjudicator.StripModulePrefix(e.Id)));
        if (!string.IsNullOrWhiteSpace(e.Material))
        {
            sb.Append(";mat=").Append(Norm(e.Material));
        }

        sb.Append(";tags=").Append(JoinSorted(e.Tags));
        sb.Append(";cond=").Append(JoinSorted(e.Conditions.Select(OsirisAdjudicator.StripModulePrefix)));
        sb.Append(";sealed=").Append(e.Sealed switch { true => "1", false => "0", null => "-" });
        if (e.State is { Count: > 0 })
        {
            string stateStr = string.Join(",", e.State
                .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(kv => $"{Norm(kv.Key)}={Norm(kv.Value)}"));
            sb.Append(";st=").Append(stateStr);
        }

        if (e.Contents is { Count: > 0 } && e.Sealed != true)
        {
            sb.Append(";in=").Append(JoinSorted(e.Contents));
        }

        return sb.ToString();
    }

    private static string FormatPath(OsirisDecisionPath path) => path switch
    {
        OsirisDecisionPath.FastRule => "fast_rule",
        OsirisDecisionPath.Cache => "cache",
        OsirisDecisionPath.Osiris => "osiris",
        _ => "fallback",
    };

    private static string FormatVerdict(OsirisVerdict verdict) => verdict switch
    {
        OsirisVerdict.Matched => "matched",
        OsirisVerdict.Invalid => "invalid",
        OsirisVerdict.MissingVocabulary => "missing_vocabulary",
        _ => "none",
    };

    private static string JoinSorted(IEnumerable<string> values)
    {
        List<string> list = values
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Select(Norm)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(v => v, StringComparer.Ordinal)
            .ToList();
        return list.Count == 0 ? "-" : string.Join(",", list);
    }

    private static string Norm(string? value) => (value ?? "").Trim().ToLowerInvariant();

    private static double Percentile(List<double> sorted, double q)
    {
        if (sorted.Count == 0)
        {
            return 0.0;
        }

        int idx = (int)Math.Ceiling(q * sorted.Count) - 1;
        return sorted[Math.Clamp(idx, 0, sorted.Count - 1)];
    }

    private static string? ResolveAuditPath(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured.Trim();
        }

        string? env = Environment.GetEnvironmentVariable("TALES_OSIRIS_AUDIT_LOG");
        return string.IsNullOrWhiteSpace(env) ? null : env.Trim();
    }

    private static void AppendAuditLine(string path, OsirisAuditRecord record)
    {
        try
        {
            string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.AppendAllText(path, SerializeAuditRecord(record) + "\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch
        {
            // Never crash gameplay on audit log I/O failure.
        }
    }
}
