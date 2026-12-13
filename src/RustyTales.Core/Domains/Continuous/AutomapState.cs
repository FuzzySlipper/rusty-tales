using System.Globalization;
using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>Compact per-area explored-cell bitset over a continuous/3D automap raster grid.</summary>
public sealed class AreaAutomapBits
{
    public int Width { get; }

    public int Height { get; }

    public byte[] Bits { get; }

    public AreaAutomapBits(int width, int height, byte[]? bits = null)
    {
        if (width < 1 || height < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "Automap dimensions must be >= 1.");
        }

        Width = width;
        Height = height;
        int byteLen = ByteLength(width, height);
        if (bits is null)
        {
            Bits = new byte[byteLen];
        }
        else if (bits.Length == byteLen)
        {
            Bits = (byte[])bits.Clone();
        }
        else
        {
            Bits = new byte[byteLen];
            Buffer.BlockCopy(bits, 0, Bits, 0, Math.Min(bits.Length, byteLen));
        }
    }

    public static int ByteLength(int width, int height) => ((width * height) + 7) / 8;

    public int TotalCells => Width * Height;

    public bool InBounds(int x, int y) => x >= 0 && y >= 0 && x < Width && y < Height;

    public bool IsExplored(int x, int y)
    {
        if (!InBounds(x, y))
        {
            return false;
        }

        int bit = (y * Width) + x;
        return (Bits[bit >> 3] & (1 << (bit & 7))) != 0;
    }

    public bool MarkExplored(int x, int y)
    {
        if (!InBounds(x, y))
        {
            return false;
        }

        int bit = (y * Width) + x;
        int byteIdx = bit >> 3;
        byte mask = (byte)(1 << (bit & 7));
        if ((Bits[byteIdx] & mask) != 0)
        {
            return false;
        }

        Bits[byteIdx] |= mask;
        return true;
    }

    public int ExploredCount()
    {
        int count = 0;
        for (int i = 0; i < Bits.Length; i++)
        {
            count += int.PopCount(Bits[i]);
        }

        return Math.Min(count, TotalCells);
    }

    public string ToBase64() => Convert.ToBase64String(Bits);
}

/// <summary>Per-campaign continuous/3D automap state keyed by area qualified ID.</summary>
public sealed class AutomapState
{
    public Dictionary<string, AreaAutomapBits> Areas { get; } = new(StringComparer.Ordinal);

    public AreaAutomapBits GetOrCreate(string areaId, int width, int height)
    {
        if (Areas.TryGetValue(areaId, out AreaAutomapBits? existing)
            && existing.Width == width
            && existing.Height == height)
        {
            return existing;
        }

        AreaAutomapBits fresh = new(width, height);
        Areas[areaId] = fresh;
        return fresh;
    }
}

/// <summary>
/// Persists per-place explored-cell bitsets for continuous/3D automaps in the
/// <c>automap</c> save section as compact base64 strings. Empty on grid-only saves.
/// </summary>
public sealed class AutomapSection : StateSection<AutomapState>
{
    public override string Id => "automap";

    public override int Version => 1;

    public override AutomapState Create() => new();

    public override void Write(Utf8JsonWriter writer, AutomapState state)
    {
        foreach (string areaId in state.Areas.Keys.Order(StringComparer.Ordinal))
        {
            AreaAutomapBits bits = state.Areas[areaId];
            if (bits.ExploredCount() == 0)
            {
                continue;
            }

            writer.WriteStartObject(areaId);
            writer.WriteNumber("width", bits.Width);
            writer.WriteNumber("height", bits.Height);
            writer.WriteString("bits", bits.ToBase64());
            writer.WriteEndObject();
        }
    }

    public override AutomapState Read(JsonElement json, StateReadContext context)
    {
        AutomapState state = new();
        if (json.ValueKind != JsonValueKind.Object)
        {
            context.Dropped("$", "The automap state must be an object keyed by area ID.");
            return state;
        }

        RuleSet rules = CampaignContext.RulesOf(context.Definitions);
        foreach (JsonProperty areaProp in json.EnumerateObject())
        {
            string path = $"$.{areaProp.Name}";
            if (rules.Find(DefinitionTypes.Area, areaProp.Name, out string? problem) is null)
            {
                context.Dropped(path, problem!);
                continue;
            }

            JsonElement entry = areaProp.Value;
            if (entry.ValueKind != JsonValueKind.Object
                || !entry.TryGetProperty("width", out JsonElement wEl) || wEl.ValueKind != JsonValueKind.Number
                || !entry.TryGetProperty("height", out JsonElement hEl) || hEl.ValueKind != JsonValueKind.Number
                || !entry.TryGetProperty("bits", out JsonElement bEl) || bEl.ValueKind != JsonValueKind.String)
            {
                context.Dropped(path, "An automap entry needs numeric width/height and base64 bits.");
                continue;
            }

            int width = wEl.GetInt32();
            int height = hEl.GetInt32();
            if (width < 1 || height < 1)
            {
                context.Dropped(path, "Automap dimensions must be >= 1.");
                continue;
            }

            try
            {
                byte[] decoded = Convert.FromBase64String(bEl.GetString()!);
                state.Areas[areaProp.Name] = new AreaAutomapBits(width, height, decoded);
            }
            catch (FormatException)
            {
                context.Dropped($"{path}.bits", "Invalid base64 automap bitset.");
            }
        }

        return state;
    }
}

/// <summary>One landmark or detection-revealed marker on the continuous automap.</summary>
public sealed record AutomapMarker(
    string Id,
    string Name,
    string Kind,
    string? Scope,
    double X,
    double Y,
    int CellX,
    int CellY,
    bool Detected);

/// <summary>Play fact emitted by <c>automap</c> / <c>map</c> in continuous 3D areas.</summary>
public sealed record AutomapFact(
    string AreaId,
    string AreaName,
    int Width,
    int Height,
    int ExploredCount,
    int TotalCells,
    int PartyCellX,
    int PartyCellY,
    double PartyYaw,
    IReadOnlyList<AutomapMarker> Landmarks,
    IReadOnlyList<AutomapMarker> Detected,
    string AsciiPreview) : PlayFact
{
    public override string Kind => "automap";

    public override string Describe()
    {
        int pct = TotalCells > 0 ? (int)Math.Round(100.0 * ExploredCount / TotalCells) : 0;
        List<string> lines =
        [
            string.Create(CultureInfo.InvariantCulture, $"{AreaName} automap: {ExploredCount}/{TotalCells} cells explored ({pct}%), party @ [{PartyCellX},{PartyCellY}] yaw {PartyYaw:F0}°."),
        ];
        if (!string.IsNullOrEmpty(AsciiPreview))
        {
            lines.Add(AsciiPreview);
        }

        if (Landmarks.Count > 0)
        {
            lines.Add("Landmarks: " + string.Join(", ", Landmarks.Select(l => $"{l.Name} ({l.Kind} @ [{l.CellX},{l.CellY}])")));
        }

        if (Detected.Count > 0)
        {
            lines.Add("Detected: " + string.Join(", ", Detected.Select(d => $"{d.Name} ({d.Scope ?? d.Kind} @ [{d.CellX},{d.CellY}])")));
        }

        return string.Join(Environment.NewLine, lines);
    }
}
