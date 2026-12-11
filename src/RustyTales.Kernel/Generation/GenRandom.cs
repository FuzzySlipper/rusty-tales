using RustyTales.Kernel.Random;

namespace RustyTales.Kernel.Generation;

/// <summary>
/// The draws of one generation scope: a run, an attempt, a layer or a noise
/// inside one. Every draw comes from <see cref="ITalesRandom"/> on the scope's
/// seed and name. Per-cell draws and noise lattices hash coordinates with a
/// fixed integer function of a 64-bit seed drawn once from that scope, so a
/// cell's draw never depends on any other cell's or on the order cells are
/// visited.
/// </summary>
public sealed class GenRandom
{
    private readonly ITalesRandom _random;
    private ulong? _hashSeed;

    public GenRandom(ITalesRandom random, ulong seed, string scope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        _random = random;
        Seed = seed;
        Scope = scope;
    }

    public ulong Seed { get; }

    public string Scope { get; }

    /// <summary>The seed of this scope's coordinate hashes.</summary>
    public ulong HashSeed => _hashSeed ??=
        ((ulong)_random.DrawKeyed(Seed, Scope, "hash.high", uint.MaxValue) << 32)
        | _random.DrawKeyed(Seed, Scope, "hash.low", uint.MaxValue);

    public GenRandom Child(string name) => new(_random, Seed, $"{Scope}.{name}");

    /// <summary>A sequential stream on this scope, for decisions made one after another.</summary>
    public ITalesRandomStream Stream() => _random.CreateScoped(Seed, Scope);

    /// <summary>A keyed dice roller on this scope (or a named part of it) for dice in rules.</summary>
    public DiceRoller Dice(string? key = null) => new(_random, Seed, key is null ? $"{Scope}.dice" : $"{Scope}.dice.{key}");

    /// <summary>A uniform draw in [0, <paramref name="exclusiveMaximum"/>) named by <paramref name="key"/>.</summary>
    public uint Draw(string key, uint exclusiveMaximum) => _random.DrawKeyed(Seed, Scope, key, exclusiveMaximum);

    /// <summary>A uniform draw in [0, <paramref name="exclusiveMaximum"/>) over the whole 64-bit range.</summary>
    public ulong DrawWide(string key, ulong exclusiveMaximum)
    {
        if (exclusiveMaximum <= uint.MaxValue)
        {
            return Draw(key, (uint)exclusiveMaximum);
        }

        ulong wide = ((ulong)Draw($"{key}.high", uint.MaxValue) << 32) | Draw($"{key}.low", uint.MaxValue);
        return wide % exclusiveMaximum;
    }

    /// <summary>A fixed-point value in [0, One) for one cell.</summary>
    public long CellUnit(int x, int y, int salt = 0) => (long)(Hash(HashSeed, x, y, salt) >> (64 - Fixed.Shift));

    /// <summary>The coordinate hash every generation lattice uses.</summary>
    public static ulong Hash(ulong seed, long x, long y, long salt)
    {
        unchecked
        {
            ulong h = Mix(seed ^ ((ulong)x * 0x9E3779B97F4A7C15UL));
            h = Mix(h ^ ((ulong)y * 0xC2B2AE3D27D4EB4FUL));
            return Mix(h ^ ((ulong)salt * 0x165667B19E3779F9UL));
        }
    }

    /// <summary>A fixed-point value in [0, One) from a hash.</summary>
    public static long Unit(ulong hash) => (long)(hash >> (64 - Fixed.Shift));

    private static ulong Mix(ulong z)
    {
        unchecked
        {
            z += 0x9E3779B97F4A7C15UL;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return z ^ (z >> 31);
        }
    }
}
