namespace RustyTales.Presentation.Scene;

/// <summary>The pictures water is drawn with, made of waves that repeat across them: ripples as a normal map, foam, and a drop.</summary>
internal static class WaterPictures
{
    public const int Size = 128;
    public const int DropSize = 32;

    private const int Waves = 26;
    private const int LongestWave = 2;
    private const int ShortestWave = 11;
    private const float Steepness = 0.55f;
    private const int Seed = 4711;
    private const float FoamFrom = 0.35f;

    /// <summary>The slope of the waves at each pixel.</summary>
    public static byte[] Ripples()
    {
        float[] heights = Heights();
        float steepest = 0;
        (float X, float Y)[] slopes = new (float, float)[Size * Size];
        for (int y = 0; y < Size; y++)
        {
            for (int x = 0; x < Size; x++)
            {
                float dx = At(heights, x + 1, y) - At(heights, x - 1, y);
                float dy = At(heights, x, y + 1) - At(heights, x, y - 1);
                slopes[(y * Size) + x] = (dx, dy);
                steepest = MathF.Max(steepest, MathF.Max(MathF.Abs(dx), MathF.Abs(dy)));
            }
        }

        byte[] rgba = new byte[Size * Size * 4];
        for (int i = 0; i < slopes.Length; i++)
        {
            float nx = -slopes[i].X / steepest * Steepness;
            float ny = -slopes[i].Y / steepest * Steepness;
            float nz = MathF.Sqrt(MathF.Max(0, 1 - (nx * nx) - (ny * ny)));
            (rgba[i * 4], rgba[(i * 4) + 1], rgba[(i * 4) + 2], rgba[(i * 4) + 3]) = (Signed(nx), Signed(ny), Signed(nz), 255);
        }

        return rgba;
    }

    /// <summary>White where the waves are highest.</summary>
    public static byte[] Foam()
    {
        float[] heights = Heights();
        float highest = heights.Max();
        byte[] rgba = new byte[Size * Size * 4];
        for (int i = 0; i < heights.Length; i++)
        {
            byte white = (byte)(255 * Math.Clamp(((heights[i] / highest) - FoamFrom) / (1 - FoamFrom), 0, 1));
            (rgba[i * 4], rgba[(i * 4) + 1], rgba[(i * 4) + 2], rgba[(i * 4) + 3]) = (white, white, white, white);
        }

        return rgba;
    }

    /// <summary>A soft round drop.</summary>
    public static byte[] Drop()
    {
        byte[] rgba = new byte[DropSize * DropSize * 4];
        const float middle = (DropSize - 1) / 2f;
        for (int y = 0; y < DropSize; y++)
        {
            for (int x = 0; x < DropSize; x++)
            {
                float off = MathF.Sqrt(((x - middle) * (x - middle)) + ((y - middle) * (y - middle))) / (DropSize / 2f);
                float inside = Math.Clamp(1 - off, 0, 1);
                int i = ((y * DropSize) + x) * 4;
                (rgba[i], rgba[i + 1], rgba[i + 2], rgba[i + 3]) = (255, 255, 255, (byte)(255 * inside * inside));
            }
        }

        return rgba;
    }

    /// <summary>Waves of many lengths and ways, each a whole number of times across the picture.</summary>
    private static float[] Heights()
    {
        Random random = new(Seed);
        float[] heights = new float[Size * Size];
        for (int wave = 0; wave < Waves; wave++)
        {
            double way = random.NextDouble() * Math.Tau;
            double times = LongestWave + (random.NextDouble() * (ShortestWave - LongestWave));
            (int across, int down) = ((int)Math.Round(Math.Cos(way) * times), (int)Math.Round(Math.Sin(way) * times));
            double phase = random.NextDouble() * Math.Tau;
            double high = 1 / Math.Max(1, Math.Sqrt((across * across) + (down * down)));
            for (int y = 0; y < Size; y++)
            {
                for (int x = 0; x < Size; x++)
                {
                    heights[(y * Size) + x] += (float)(high * Math.Sin((Math.Tau * ((across * x) + (down * y)) / Size) + phase));
                }
            }
        }

        return heights;
    }

    private static float At(float[] heights, int x, int y) => heights[(((y + Size) % Size) * Size) + ((x + Size) % Size)];

    private static byte Signed(float value) => (byte)Math.Clamp((int)MathF.Round((value + 1) * 127.5f), 0, 255);
}
