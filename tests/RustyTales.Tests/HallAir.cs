using System.Numerics;
using System.Reflection;
using Rusty.Engine;

namespace RustyTales.Tests;

/// <summary>
/// The air of a hall as the Engine's blasts tell of it, for tests of what the host makes of that: a front runs from voxel to
/// voxel at the speed of sound, round what stands, and says whose it is.
/// </summary>
public class HallAir : DispatchProxy
{
    public const float Voxel = 0.125f;
    private const float SoundSpeed = 340f, Metre = 1 / Voxel;

    private readonly List<(float[] Came, Vector3 From, ulong Id, float Peak, float Wind, float GrowsAfter, float GrowsTo)> _fronts = [];
    private (int X, int Y, int Z) _size;
    private bool[] _solid = [];

    /// <summary>Seconds.</summary>
    public float Now { get; set; }

    /// <summary>A hall so many metres long, high and deep, with what stands in it by the middle of a voxel.</summary>
    public static (IBlastService Blasts, HallAir Air) Create(int length, int height, int depth, Func<Vector3, bool> stands)
    {
        IBlastService blasts = Create<IBlastService, HallAir>();
        HallAir air = (HallAir)(object)blasts;
        air._size = ((int)(length * Metre), (int)(height * Metre), (int)(depth * Metre));
        air._solid = [.. Enumerable.Range(0, air._size.X * air._size.Y * air._size.Z).Select(at => stands((At(at, air._size) + new Vector3(0.5f)) * Voxel))];
        return (blasts, air);
    }

    /// <summary>Lets a charge go off now, of so many pascals and metres a second wherever it comes; optionally grows to <paramref name="growsTo"/> after <paramref name="growsAfter"/> seconds.</summary>
    public void Burst(Vector3 from, ulong id, float peak, float wind, float growsAfter = 0, float growsTo = 0)
    {
        float[] came = new float[_solid.Length];
        Array.Fill(came, float.PositiveInfinity);
        Queue<int> next = new([Index(from)!.Value]);
        came[next.Peek()] = Now;
        while (next.TryDequeue(out int here))
        {
            foreach (Vector3 way in (Vector3[])[Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, -Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ])
            {
                if (Index((At(here, _size) + way + new Vector3(0.5f)) * Voxel) is int there && !_solid[there] && float.IsPositiveInfinity(came[there]))
                {
                    came[there] = came[here] + (Voxel / SoundSpeed);
                    next.Enqueue(there);
                }
            }
        }

        _fronts.Add((came, from, id, peak, wind, growsAfter, growsTo));
    }

    protected override object? Invoke(MethodInfo? method, object?[]? arguments) =>
        method?.Name == nameof(IBlastService.Sample) && arguments is [BlastSampleRequest request]
            ? new ReadOnlyMemory<BlastSample>([.. request.Points.ToArray().Select(Sample)])
            : throw new NotSupportedException(method?.Name);

    private static Vector3 At(int index, (int X, int Y, int Z) size) => new(index % size.X, index / size.X % size.Y, index / (size.X * size.Y));

    private int? Index(Vector3 point)
    {
        (int x, int y, int z) = ((int)MathF.Floor(point.X * Metre), (int)MathF.Floor(point.Y * Metre), (int)MathF.Floor(point.Z * Metre));
        return x < 0 || y < 0 || z < 0 || x >= _size.X || y >= _size.Y || z >= _size.Z ? null : x + (_size.X * (y + (_size.Y * z)));
    }

    private BlastSample Sample(Vector3 point)
    {
        if (Index(point) is not int at || _solid[at])
        {
            return default;
        }

        BlastSample sample = default(BlastSample) with { Open = true };
        foreach ((float[] came, Vector3 from, ulong id, float peak, float wind, float growsAfter, float growsTo) in _fronts.Where(front => front.Came[at] <= Now).OrderBy(front => front.Came[at]))
        {
            float since = Now - came[at];
            float activePeak = growsTo > peak && since >= growsAfter ? growsTo : peak;
            sample = sample with
            {
                Fronts = sample.Fronts + 1,
                Before = sample.Front,
                Front = default(BlastFront) with { Charge = id, Since = since, Peak = activePeak, Gust = wind },
                Heave = sample.Heave + (Vector3.Normalize((point - from) * new Vector3(1, 0, 1)) * activePeak),
            };
        }

        return sample;
    }
}
