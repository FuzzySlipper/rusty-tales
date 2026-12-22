using Rusty.Engine;
using RustyTales.Kernel.Random;

namespace RustyTales.Tests;

/// <summary>Rusty Engine's own random service as an <see cref="ITalesRandom"/>. The product rolls with <see cref="DeterministicRandom.Shared"/>; tests use this to hold the two alike.</summary>
internal sealed class EngineRandom(IRandomService random) : ITalesRandom
{
    public ITalesRandomStream CreateScoped(ulong seed, string scope) =>
        new Stream(random, random.CreateScoped(new ScopedRngCreateRequest(seed, scope)));

    public uint DrawKeyed(ulong seed, string scope, string key, uint exclusiveMaximum) =>
        checked((uint)random.DrawKeyed(new KeyedRngRequest(seed, scope, key, 0, (int)exclusiveMaximum - 1)).Value);

    private sealed class Stream(IRandomService random, Rng stream) : ITalesRandomStream
    {
        public uint NextBounded(uint exclusiveMaximum) =>
            checked((uint)random.NextBoundedU32(new ScopedRngBoundedRequest(stream, exclusiveMaximum)).Value);

        public void Dispose() => stream.Dispose();
    }
}
