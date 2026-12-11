namespace RustyTales.Kernel.Generation;

/// <summary>
/// Q16.16 fixed point, the number format of generation: <see cref="One"/> is
/// 1.0. Integer arithmetic gives the same bits on every host, which
/// floating-point transcendentals need not; noise only needs coarse precision.
/// </summary>
public static class Fixed
{
    public const int Shift = 16;

    public const long One = 1L << Shift;

    public const long Half = One / 2;

    public static long From(decimal value) => (long)decimal.Round(value * One, MidpointRounding.AwayFromZero);

    public static decimal ToDecimal(long value) => value / (decimal)One;

    public static long FromInt(long value) => value << Shift;

    public static long Mul(long a, long b) => (a * b) >> Shift;

    public static long Div(long a, long b) => (a << Shift) / b;

    public static long Lerp(long a, long b, long t) => a + Mul(b - a, t);

    public static long Clamp01(long value) => Math.Clamp(value, 0, One);

    /// <summary>The cubic fade 3t² − 2t³ for t in [0, One].</summary>
    public static long Smooth(long t) => Mul(Mul(t, t), (3 * One) - (2 * t));

    /// <summary>The quintic fade 6t⁵ − 15t⁴ + 10t³ for t in [0, One].</summary>
    public static long Quintic(long t)
    {
        long t3 = Mul(Mul(t, t), t);
        long inner = Mul(t, Mul(t, 6 * One) - (15 * One)) + (10 * One);
        return Mul(t3, inner);
    }

    /// <summary>The square root of a non-negative fixed-point value.</summary>
    public static long Sqrt(long value)
    {
        if (value <= 0)
        {
            return 0;
        }

        // sqrt(v / One) * One = sqrt(v * One).
        ulong n = (ulong)value << Shift;
        ulong root = 0;
        ulong bit = 1UL << 62;
        while (bit > n)
        {
            bit >>= 2;
        }

        while (bit != 0)
        {
            if (n >= root + bit)
            {
                n -= root + bit;
                root = (root >> 1) + bit;
            }
            else
            {
                root >>= 1;
            }

            bit >>= 2;
        }

        return (long)root;
    }
}
