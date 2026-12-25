using System.Numerics;
using RustyTales.Core.Domains.Flows;

namespace RustyTales.Presentation.Scene;

/// <summary>A sound that loops at one place.</summary>
/// <param name="Name">What makes it: two sources may stand in one place.</param>
internal sealed record FlowLoop(string Name, FlowSound Sound, Vector3 At);

/// <summary>
/// Gathers what makes one noise in many places, as a fire does in every voxel that burns, into the few loops that are heard
/// best. A loop keeps its place while the noise about it stays, because one that moved would start again.
/// </summary>
/// <param name="full">The power from which one place is as loud as the sound says.</param>
internal sealed class FlowNoise(string name, FlowSound sound, float full)
{
    /// <summary>How many loops of one noise there are at the most.</summary>
    public const int Most = 4;

    /// <summary>What is this near is one place, in world units.</summary>
    private const float Apart = 3f;

    /// <summary>How far its middle may go from the loop before that is let go and another begins.</summary>
    private const float Strays = 1.5f;

    /// <summary>Within this many units of it, or half its range if that is less, the Engine plays a loop as loud as it is.</summary>
    private const float Near = 1f;

    /// <summary>The decades by which one with the "linear_db" rolloff is quieter just within its range.</summary>
    private const float Decades = 3f;

    private List<FlowLoop> _loops = [];

    /// <summary>Where it is heard from <paramref name="ear"/>, and which share of the sound's volume each place has.</summary>
    public IEnumerable<(FlowLoop Loop, float Loudness)> Gather(IEnumerable<(Vector3 At, float Power)> noises, Vector3 ear)
    {
        List<(Vector3 At, float Power)> left = [.. noises.Where(noise => noise.Power > 0).OrderByDescending(Heard)];
        List<(FlowLoop Loop, float Power)> places = [];
        foreach (FlowLoop loop in _loops)
        {
            if (Take(loop.At) is (Vector3 middle, float power))
            {
                places.Add((Vector3.Distance(middle, loop.At) <= Strays ? loop : loop with { At = middle }, power));
            }
        }

        while (left.Count > 0)
        {
            (Vector3 middle, float power) = Take(left[0].At)!.Value;
            places.Add((new FlowLoop(name, sound, middle), power));
        }

        // One out of range is silent, however loud it is there, and must not take a loop from one that is not.
        places = [.. places.Where(place => Heard((place.Loop.At, place.Power)) > 0).OrderByDescending(place => Heard((place.Loop.At, place.Power))).Take(Most)];
        _loops = [.. places.Select(place => place.Loop)];
        return places.Select(place => (place.Loop, Loudness(place.Power)));

        float Loudness(float power) => MathF.Sqrt(Math.Min(1, power / full));

        // As the Engine plays it from there.
        float Heard((Vector3 At, float Power) noise)
        {
            float range = Math.Max(1, (float)sound.Range), near = Math.Min(Near, range / 2);
            float share = Math.Max(0, (Vector3.Distance(noise.At, ear) - near) / (range - near));
            return share >= 1 ? 0 : Loudness(noise.Power) * (sound.Rolloff == "linear_db" ? MathF.Pow(10, -Decades * share) : 1 - share);
        }

        (Vector3 Middle, float Power)? Take(Vector3 at)
        {
            Vector3 sum = Vector3.Zero;
            float power = 0;
            foreach ((Vector3 from, float share) in left.Where(noise => Vector3.Distance(noise.At, at) <= Apart))
            {
                sum += from * share;
                power += share;
            }

            left.RemoveAll(noise => Vector3.Distance(noise.At, at) <= Apart);
            return power > 0 ? (sum / power, power) : null;
        }
    }
}
