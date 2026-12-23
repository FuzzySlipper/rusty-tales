using System.Text.Json;
using System.Text.Json.Nodes;

namespace RustyTales.Kernel.Random;

/// <summary>Thrown when a forced RNG sequence runs out under <c>exhausted: "error"</c> or encounters an incompatible draw.</summary>
public sealed class ForcedRandomException(string message) : InvalidOperationException(message);

/// <summary>One forced draw entry supplied to <see cref="ForcedSequenceRandom"/>.</summary>
/// <param name="Value">The forced value (1-based die face when <paramref name="ZeroBased"/> is false, else 0-based bounded draw).</param>
/// <param name="Sides">Optional expected <c>exclusiveMaximum</c> (number of die sides); verified on consumption when set.</param>
/// <param name="ZeroBased">When true, <paramref name="Value"/> is already in <c>[0, exclusiveMaximum)</c>; when false, in <c>[1, exclusiveMaximum]</c>.</param>
public sealed record ForcedRandomDraw(int Value, int? Sides = null, bool ZeroBased = false);

/// <summary>Metadata describing a forced RNG configuration recorded into canonical trace headers (#12202).</summary>
public sealed record ForcedRandomMetadata(
    string Mode,
    IReadOnlyList<int>? Seeds = null,
    int SequenceLength = 0,
    string Indexing = "one_based",
    string Exhausted = "fallback")
{
    public JsonObject ToJsonObject()
    {
        JsonObject obj = new()
        {
            ["mode"] = Mode,
        };
        if (Seeds is { Count: > 0 })
        {
            obj["seeds"] = new JsonArray(Seeds.Select(seed => (JsonNode)seed).ToArray());
        }

        if (SequenceLength > 0)
        {
            obj["sequence_length"] = SequenceLength;
            obj["indexing"] = Indexing;
            obj["exhausted"] = Exhausted;
        }

        return obj;
    }
}

/// <summary>
/// Standard Wichmann-Hill (1982, Algorithm AS 183) 3-seed deterministic PRNG implementing <see cref="ITalesRandom"/>.
/// Useful for parity testing against external traces seeded with three Wichmann-Hill integers.
/// </summary>
public sealed class WichmannHillRandom : ITalesRandom
{
    private int _s1;
    private int _s2;
    private int _s3;

    public WichmannHillRandom(int s1, int s2, int s3)
    {
        if (s1 is < 1 or >= 30269)
        {
            throw new ArgumentOutOfRangeException(nameof(s1), "Wichmann-Hill seed 1 must be in 1..30268.");
        }

        if (s2 is < 1 or >= 30307)
        {
            throw new ArgumentOutOfRangeException(nameof(s2), "Wichmann-Hill seed 2 must be in 1..30306.");
        }

        if (s3 is < 1 or >= 30323)
        {
            throw new ArgumentOutOfRangeException(nameof(s3), "Wichmann-Hill seed 3 must be in 1..30322.");
        }

        InitialSeeds = [s1, s2, s3];
        _s1 = s1;
        _s2 = s2;
        _s3 = s3;
    }

    public IReadOnlyList<int> InitialSeeds { get; }

    public (int S1, int S2, int S3) CurrentSeeds => (_s1, _s2, _s3);

    public int DrawCount { get; private set; }

    public uint NextBounded(uint exclusiveMaximum)
    {
        if (exclusiveMaximum == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(exclusiveMaximum), "Exclusive maximum must be positive.");
        }

        _s1 = (171 * _s1) % 30269;
        _s2 = (172 * _s2) % 30307;
        _s3 = (170 * _s3) % 30323;
        DrawCount++;
        double u = (_s1 / 30269.0 + _s2 / 30307.0 + _s3 / 30323.0) % 1.0;
        uint draw = (uint)Math.Floor(u * exclusiveMaximum);
        return draw >= exclusiveMaximum ? exclusiveMaximum - 1 : draw;
    }

    public ITalesRandomStream CreateScoped(ulong seed, string scope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        return new SharedStream(this);
    }

    public uint DrawKeyed(ulong seed, string scope, string key, uint exclusiveMaximum)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return NextBounded(exclusiveMaximum);
    }

    private sealed class SharedStream(WichmannHillRandom owner) : ITalesRandomStream
    {
        public uint NextBounded(uint exclusiveMaximum) => owner.NextBounded(exclusiveMaximum);

        public void Dispose()
        {
        }
    }
}

/// <summary>
/// Test-harness <see cref="ITalesRandom"/> that feeds an explicit sequence of forced rolls (and/or a Wichmann-Hill
/// seed triple) into seeded play runs without altering normal production randomness (#12202).
/// </summary>
public sealed class ForcedSequenceRandom : ITalesRandom
{
    private readonly IReadOnlyList<ForcedRandomDraw> _draws;
    private readonly ITalesRandom _fallback;
    private readonly bool _failOnExhausted;
    private int _cursor;

    public ForcedSequenceRandom(
        IReadOnlyList<ForcedRandomDraw> draws,
        ITalesRandom? fallback = null,
        bool failOnExhausted = false,
        ForcedRandomMetadata? metadata = null)
    {
        _draws = draws;
        _fallback = fallback ?? DeterministicRandom.Shared;
        _failOnExhausted = failOnExhausted;
        Metadata = metadata ?? new ForcedRandomMetadata(
            Mode: "forced",
            Seeds: fallback is WichmannHillRandom wh ? wh.InitialSeeds : null,
            SequenceLength: draws.Count,
            Indexing: draws.Count > 0 && draws.All(d => d.ZeroBased) ? "zero_based" : "one_based",
            Exhausted: failOnExhausted ? "error" : "fallback");
    }

    public ForcedRandomMetadata Metadata { get; }

    public int ConsumedCount => _cursor;

    public int RemainingCount => Math.Max(0, _draws.Count - _cursor);

    public int TotalDraws { get; private set; }

    public ITalesRandomStream CreateScoped(ulong seed, string scope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        return new SequenceStream(this, _fallback.CreateScoped(seed, scope));
    }

    public uint DrawKeyed(ulong seed, string scope, string key, uint exclusiveMaximum)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (exclusiveMaximum == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(exclusiveMaximum), "Exclusive maximum must be positive.");
        }

        if (TryTakeForced(exclusiveMaximum, out uint forced))
        {
            return forced;
        }

        TotalDraws++;
        return _fallback.DrawKeyed(seed, scope, key, exclusiveMaximum);
    }

    private bool TryTakeForced(uint exclusiveMaximum, out uint result)
    {
        if (_cursor < _draws.Count)
        {
            int index = _cursor++;
            ForcedRandomDraw entry = _draws[index];
            if (entry.Sides is int expectedSides && (uint)expectedSides != exclusiveMaximum)
            {
                throw new ForcedRandomException($"Forced RNG draw[{index}] expected {expectedSides} sides, but play requested {exclusiveMaximum}.");
            }

            long raw = entry.ZeroBased ? entry.Value : (long)entry.Value - 1;
            if (raw < 0 || raw >= exclusiveMaximum)
            {
                string range = entry.ZeroBased ? $"0..{exclusiveMaximum - 1}" : $"1..{exclusiveMaximum}";
                throw new ForcedRandomException($"Forced RNG draw[{index}] value {entry.Value} is out of range for {range}.");
            }

            TotalDraws++;
            result = (uint)raw;
            return true;
        }

        if (_failOnExhausted)
        {
            throw new ForcedRandomException($"Forced RNG sequence exhausted after {_draws.Count} draw(s).");
        }

        result = 0;
        return false;
    }

    /// <summary>
    /// Parses a forced RNG sequence JSON document. Accepts either:
    /// <list type="bullet">
    /// <item>A bare JSON array of 1-based integers or draw objects (<c>{"value": 4, "sides": 6}</c> / <c>{"raw": 0, "sides": 100}</c>);</item>
    /// <item>A JSON object with optional <c>mode</c> (<c>forced</c>, <c>sequence</c>, <c>wichmann_hill</c>), <c>indexing</c> (<c>one_based</c> or <c>zero_based</c>), <c>exhausted</c> (<c>fallback</c> or <c>error</c>), <c>rolls</c>/<c>values</c> array, and/or <c>seeds</c> (<c>[s1, s2, s3]</c> Wichmann-Hill seeds).</item>
    /// </list>
    /// </summary>
    public static ForcedSequenceRandom ParseJson(string json, ITalesRandom? fallback = null)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Array)
        {
            List<ForcedRandomDraw> arrayDraws = ParseDraws(root, "$", defaultZeroBased: false);
            return new ForcedSequenceRandom(
                arrayDraws,
                fallback,
                failOnExhausted: false,
                new ForcedRandomMetadata("forced", null, arrayDraws.Count, "one_based", "fallback"));
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException("Forced RNG JSON must be a JSON array or object.");
        }

        // Also unwrap `{ "rng": { ... } }` if a caller passes a config snippet directly.
        if (!root.TryGetProperty("rolls", out _)
            && !root.TryGetProperty("values", out _)
            && !root.TryGetProperty("seeds", out _)
            && root.TryGetProperty("rng", out JsonElement nestedRng)
            && nestedRng.ValueKind == JsonValueKind.Object)
        {
            root = nestedRng;
        }

        string mode = root.TryGetProperty("mode", out JsonElement modeEl) && modeEl.ValueKind == JsonValueKind.String
            ? modeEl.GetString()!.Trim().ToLowerInvariant()
            : "forced";
        if (mode is not ("forced" or "sequence" or "wichmann_hill"))
        {
            throw new FormatException($"$.mode must be 'forced', 'sequence', or 'wichmann_hill', not '{mode}'.");
        }

        string indexing = root.TryGetProperty("indexing", out JsonElement idxEl) && idxEl.ValueKind == JsonValueKind.String
            ? idxEl.GetString()!.Trim().ToLowerInvariant()
            : "one_based";
        if (indexing is not ("one_based" or "zero_based"))
        {
            throw new FormatException($"$.indexing must be 'one_based' or 'zero_based', not '{indexing}'.");
        }

        string exhausted = root.TryGetProperty("exhausted", out JsonElement exhEl) && exhEl.ValueKind == JsonValueKind.String
            ? exhEl.GetString()!.Trim().ToLowerInvariant()
            : "fallback";
        if (exhausted is not ("fallback" or "error"))
        {
            throw new FormatException($"$.exhausted must be 'fallback' or 'error', not '{exhausted}'.");
        }

        IReadOnlyList<int>? seeds = null;
        ITalesRandom effectiveFallback = fallback ?? DeterministicRandom.Shared;
        if (root.TryGetProperty("seeds", out JsonElement seedsEl))
        {
            if (seedsEl.ValueKind != JsonValueKind.Array || seedsEl.GetArrayLength() != 3)
            {
                throw new FormatException("$.seeds must be an array of three positive Wichmann-Hill integers [s1, s2, s3].");
            }

            int[] parsedSeeds = new int[3];
            for (int i = 0; i < 3; i++)
            {
                if (seedsEl[i].ValueKind != JsonValueKind.Number || !seedsEl[i].TryGetInt32(out parsedSeeds[i]))
                {
                    throw new FormatException($"$.seeds[{i}] must be an integer.");
                }
            }

            WichmannHillRandom wh;
            try
            {
                wh = new WichmannHillRandom(parsedSeeds[0], parsedSeeds[1], parsedSeeds[2]);
            }
            catch (ArgumentOutOfRangeException ex)
            {
                throw new FormatException($"$.seeds: {ex.Message}", ex);
            }

            seeds = wh.InitialSeeds;
            effectiveFallback = wh;
        }
        else if (mode == "wichmann_hill")
        {
            throw new FormatException("$.seeds is required when $.mode is 'wichmann_hill'.");
        }

        List<ForcedRandomDraw> draws = [];
        bool hasRolls = root.TryGetProperty("rolls", out JsonElement rollsEl);
        bool hasValues = root.TryGetProperty("values", out JsonElement valuesEl);
        if (hasRolls && hasValues)
        {
            throw new FormatException("Provide either $.rolls or $.values, not both.");
        }

        if (hasRolls)
        {
            draws = ParseDraws(rollsEl, "$.rolls", indexing == "zero_based");
        }
        else if (hasValues)
        {
            draws = ParseDraws(valuesEl, "$.values", indexing == "zero_based");
        }

        if (draws.Count == 0 && seeds is null)
        {
            throw new FormatException("Forced RNG JSON must provide a 'rolls'/'values' array and/or a Wichmann-Hill 'seeds' triple.");
        }

        string traceMode = mode == "sequence" ? "forced" : mode;
        ForcedRandomMetadata metadata = new(traceMode, seeds, draws.Count, indexing, exhausted);
        return new ForcedSequenceRandom(draws, effectiveFallback, failOnExhausted: exhausted == "error", metadata);
    }

    private static List<ForcedRandomDraw> ParseDraws(JsonElement array, string path, bool defaultZeroBased)
    {
        if (array.ValueKind != JsonValueKind.Array)
        {
            throw new FormatException($"{path} must be a JSON array.");
        }

        List<ForcedRandomDraw> result = new(array.GetArrayLength());
        for (int i = 0; i < array.GetArrayLength(); i++)
        {
            JsonElement item = array[i];
            if (item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out int num))
            {
                result.Add(new ForcedRandomDraw(num, null, defaultZeroBased));
                continue;
            }

            if (item.ValueKind == JsonValueKind.Object)
            {
                bool hasRaw = item.TryGetProperty("raw", out JsonElement rawEl);
                bool hasValue = item.TryGetProperty("value", out JsonElement valEl);
                if (hasRaw == hasValue)
                {
                    throw new FormatException($"{path}[{i}] must specify either 'value' or 'raw'.");
                }

                int val;
                bool zeroBased;
                if (hasRaw)
                {
                    if (rawEl.ValueKind != JsonValueKind.Number || !rawEl.TryGetInt32(out val))
                    {
                        throw new FormatException($"{path}[{i}].raw must be an integer.");
                    }

                    zeroBased = true;
                }
                else
                {
                    if (valEl.ValueKind != JsonValueKind.Number || !valEl.TryGetInt32(out val))
                    {
                        throw new FormatException($"{path}[{i}].value must be an integer.");
                    }

                    zeroBased = defaultZeroBased;
                }

                int? sides = null;
                if (item.TryGetProperty("sides", out JsonElement sidesEl) && sidesEl.ValueKind != JsonValueKind.Null)
                {
                    if (sidesEl.ValueKind != JsonValueKind.Number || !sidesEl.TryGetInt32(out int parsedSides) || parsedSides < 1)
                    {
                        throw new FormatException($"{path}[{i}].sides must be a positive integer.");
                    }

                    sides = parsedSides;
                }

                result.Add(new ForcedRandomDraw(val, sides, zeroBased));
                continue;
            }

            throw new FormatException($"{path}[{i}] must be an integer or a draw object.");
        }

        return result;
    }

    private sealed class SequenceStream(ForcedSequenceRandom owner, ITalesRandomStream fallback) : ITalesRandomStream
    {
        public uint NextBounded(uint exclusiveMaximum)
        {
            if (exclusiveMaximum == 0)
            {
                throw new ArgumentOutOfRangeException(nameof(exclusiveMaximum), "Exclusive maximum must be positive.");
            }

            if (owner.TryTakeForced(exclusiveMaximum, out uint forced))
            {
                return forced;
            }

            owner.TotalDraws++;
            return fallback.NextBounded(exclusiveMaximum);
        }

        public void Dispose() => fallback.Dispose();
    }
}
