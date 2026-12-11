using System.Text.Json;

namespace RustyTales.Kernel.Generation;

/// <summary>
/// A noise field. Coordinates are fixed point in cells (a cell's centre is
/// x + 0.5); samples are fixed point in [0, One]. Every kind is integer
/// arithmetic over <see cref="GenRandom.Hash"/>, so it gives the same bits on
/// every host.
/// </summary>
public interface INoise
{
    long Sample(long x, long y);
}

/// <summary>
/// Builds noises from their JSON (<c>tales schema noise</c>). Adding a kind is
/// its shape in <c>GenerationTypes</c> (in the RPG assembly), a class here and a
/// case in <see cref="Create"/>.
/// </summary>
public static class Noises
{
    public static INoise Create(JsonElement json, GenRandom random)
    {
        string kind = json.GetProperty("kind").GetString()!;
        return kind switch
        {
            "value" => new ValueNoise(random.HashSeed, Number(json, "scale", 8)),
            "gradient" => new GradientNoise(random.HashSeed, Number(json, "scale", 8)),
            "cellular" => new CellularNoise(
                random.HashSeed,
                Number(json, "scale", 8),
                Text(json, "metric", "euclidean"),
                Text(json, "output", "distance") == "cell",
                Number(json, "jitter", 1)),
            "white" => new WhiteNoise(random.HashSeed, Number(json, "scale", 1)),
            "fbm" => Fbm(json, random),
            "warp" => new WarpNoise(
                Create(json.GetProperty("base"), random.Child("base")),
                Create(json.GetProperty("by"), random.Child("by.x")),
                Create(json.GetProperty("by"), random.Child("by.y")),
                Number(json, "amount", 4)),
            _ => throw new ArgumentException($"'{kind}' is not a noise kind."),
        };
    }

    private static FbmNoise Fbm(JsonElement json, GenRandom random)
    {
        int octaves = json.TryGetProperty("octaves", out JsonElement count) ? count.GetInt32() : 4;
        List<INoise> layers = [];
        for (int octave = 0; octave < octaves; octave++)
        {
            layers.Add(Create(json.GetProperty("base"), random.Child($"octave{octave}")));
        }

        return new FbmNoise(layers, Number(json, "lacunarity", 2), Number(json, "gain", 0.5m), Text(json, "mode", "standard"));
    }

    private static long Number(JsonElement json, string field, decimal fallback) =>
        Fixed.From(json.TryGetProperty(field, out JsonElement value) ? value.GetDecimal() : fallback);

    private static string Text(JsonElement json, string field, string fallback) =>
        json.TryGetProperty(field, out JsonElement value) ? value.GetString()! : fallback;
}

/// <summary>Turns cell coordinates into lattice coordinates for a feature size.</summary>
internal static class Lattice
{
    public static long Scaled(long coordinate, long scale) => (coordinate << Fixed.Shift) / scale;
}

internal sealed class ValueNoise(ulong seed, long scale) : INoise
{
    public long Sample(long x, long y)
    {
        long lx = Lattice.Scaled(x, scale);
        long ly = Lattice.Scaled(y, scale);
        long ix = lx >> Fixed.Shift;
        long iy = ly >> Fixed.Shift;
        long sx = Fixed.Smooth(lx & (Fixed.One - 1));
        long sy = Fixed.Smooth(ly & (Fixed.One - 1));
        long top = Fixed.Lerp(Corner(ix, iy), Corner(ix + 1, iy), sx);
        long bottom = Fixed.Lerp(Corner(ix, iy + 1), Corner(ix + 1, iy + 1), sx);
        return Fixed.Clamp01(Fixed.Lerp(top, bottom, sy));
    }

    private long Corner(long x, long y) => GenRandom.Unit(GenRandom.Hash(seed, x, y, 0));
}

internal sealed class GradientNoise(ulong seed, long scale) : INoise
{
    // Unit gradients: the axes and the diagonals (0.7071 in fixed point).
    private const long D = 46341;
    private static readonly (long X, long Y)[] Gradients =
    [
        (Fixed.One, 0), (-Fixed.One, 0), (0, Fixed.One), (0, -Fixed.One),
        (D, D), (-D, D), (D, -D), (-D, -D),
    ];

    // √2: unit-gradient 2D noise reaches about ±√½, so this scales it to ±1.
    private const long Root2 = 92682;

    public long Sample(long x, long y)
    {
        long lx = Lattice.Scaled(x, scale);
        long ly = Lattice.Scaled(y, scale);
        long ix = lx >> Fixed.Shift;
        long iy = ly >> Fixed.Shift;
        long fx = lx & (Fixed.One - 1);
        long fy = ly & (Fixed.One - 1);
        long u = Fixed.Quintic(fx);
        long v = Fixed.Quintic(fy);
        long top = Fixed.Lerp(Dot(ix, iy, fx, fy), Dot(ix + 1, iy, fx - Fixed.One, fy), u);
        long bottom = Fixed.Lerp(Dot(ix, iy + 1, fx, fy - Fixed.One), Dot(ix + 1, iy + 1, fx - Fixed.One, fy - Fixed.One), u);
        long n = Fixed.Mul(Fixed.Lerp(top, bottom, v), Root2);
        return Fixed.Clamp01((n + Fixed.One) / 2);
    }

    private long Dot(long cx, long cy, long dx, long dy)
    {
        (long gx, long gy) = Gradients[GenRandom.Hash(seed, cx, cy, 1) >> 61];
        return Fixed.Mul(gx, dx) + Fixed.Mul(gy, dy);
    }
}

internal sealed class CellularNoise(ulong seed, long scale, string metric, bool cellOutput, long jitter) : INoise
{
    public long Sample(long x, long y)
    {
        long lx = Lattice.Scaled(x, scale);
        long ly = Lattice.Scaled(y, scale);
        long ix = lx >> Fixed.Shift;
        long iy = ly >> Fixed.Shift;
        long best = long.MaxValue;
        (long X, long Y) nearest = (ix, iy);
        for (long cy = iy - 1; cy <= iy + 1; cy++)
        {
            for (long cx = ix - 1; cx <= ix + 1; cx++)
            {
                long px = (cx << Fixed.Shift) + Fixed.Half + Fixed.Mul(GenRandom.Unit(GenRandom.Hash(seed, cx, cy, 2)) - Fixed.Half, jitter);
                long py = (cy << Fixed.Shift) + Fixed.Half + Fixed.Mul(GenRandom.Unit(GenRandom.Hash(seed, cx, cy, 3)) - Fixed.Half, jitter);
                long dx = Math.Abs(px - lx);
                long dy = Math.Abs(py - ly);
                long distance = metric switch
                {
                    "manhattan" => dx + dy,
                    "chebyshev" => Math.Max(dx, dy),
                    _ => Fixed.Sqrt(Fixed.Mul(dx, dx) + Fixed.Mul(dy, dy)),
                };
                if (distance < best)
                {
                    best = distance;
                    nearest = (cx, cy);
                }
            }
        }

        return cellOutput
            ? GenRandom.Unit(GenRandom.Hash(seed, nearest.X, nearest.Y, 4))
            : Fixed.Clamp01(best);
    }
}

internal sealed class WhiteNoise(ulong seed, long scale) : INoise
{
    public long Sample(long x, long y) =>
        GenRandom.Unit(GenRandom.Hash(seed, Lattice.Scaled(x, scale) >> Fixed.Shift, Lattice.Scaled(y, scale) >> Fixed.Shift, 5));
}

internal sealed class FbmNoise(IReadOnlyList<INoise> octaves, long lacunarity, long gain, string mode) : INoise
{
    public long Sample(long x, long y)
    {
        long amplitude = Fixed.One;
        long frequency = Fixed.One;
        long sum = 0;
        long total = 0;
        foreach (INoise octave in octaves)
        {
            long value = octave.Sample(Fixed.Mul(x, frequency), Fixed.Mul(y, frequency));
            value = mode switch
            {
                "ridged" => Fixed.One - Math.Abs((2 * value) - Fixed.One),
                "billow" => Math.Abs((2 * value) - Fixed.One),
                _ => value,
            };
            sum += Fixed.Mul(value, amplitude);
            total += amplitude;
            amplitude = Fixed.Mul(amplitude, gain);
            frequency = Fixed.Mul(frequency, lacunarity);
        }

        return total <= 0 ? 0 : Fixed.Clamp01(Fixed.Div(sum, total));
    }
}

internal sealed class WarpNoise(INoise source, INoise byX, INoise byY, long amount) : INoise
{
    public long Sample(long x, long y)
    {
        long dx = Fixed.Mul((2 * byX.Sample(x, y)) - Fixed.One, amount);
        long dy = Fixed.Mul((2 * byY.Sample(x, y)) - Fixed.One, amount);
        return source.Sample(x + dx, y + dy);
    }
}
