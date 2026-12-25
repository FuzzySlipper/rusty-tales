using System.Numerics;
using Rusty.Engine;
using RustyTales.Core.Domains.Flows;
using BlastCharge = RustyTales.Core.Domains.Flows.BlastCharge;

namespace RustyTales.Presentation.Scene;

/// <summary>
/// Whom the fronts of an area's charges come to, and which charge each is of. The Engine runs the air and tells when a front
/// comes to a place, but not whose it is. So with more than one about, each is followed back the way it came: every cell of
/// air knows when the front was there. What a front does to someone is for the rules to say, which are told of all.
/// </summary>
/// <param name="throws">How many times as hard as it would the air drives people.</param>
/// <param name="voxel">A voxel's edge, in world units.</param>
internal sealed class BlastArrivals(IBlastService blasts, Blast blast, float throws, float voxel)
{
    /// <summary>What a person is to a blast: cubic metres it presses on, square metres the wind takes hold of, kilograms.</summary>
    private const float PersonVolume = 0.07f;
    private const float PersonFront = 0.6f;
    private const float PersonMass = 80f;

    /// <summary>World units a second of a change that is worth telling the rules.</summary>
    private const float LeastPush = 0.01f;

    /// <summary>World units a second a front runs at the least.</summary>
    private const float SoundSpeed = 340f;

    /// <summary>Seconds that a front may seem to come sooner to a cell than to the one it came from, and those it takes across one at the most.</summary>
    private const float Slack = 0.005f;
    private const float Crosses = 0.02f;

    /// <summary>The cells a front is followed back through before its trail counts as lost.</summary>
    private const int MostCells = 160;

    /// <summary>Seconds for which a charge may still come to someone, though the air be at rest before it starts and long after.</summary>
    private const float Starts = 0.5f;
    private const float Forgotten = 8f;

    private const float PascalsPerKilopascal = 1000f;

    private static readonly (int X, int Y, int Z)[] Ways = [(1, 0, 0), (-1, 0, 0), (0, 0, 1), (0, 0, -1), (0, 1, 0), (0, -1, 0)];

    private readonly List<Charge> _charges = [];
    private readonly Dictionary<string, Person> _people = new(StringComparer.Ordinal);

    /// <summary>A charge that went off, how long ago, and whom its front has come to.</summary>
    private sealed class Charge(BlastCharge what, Vector3 at)
    {
        public BlastCharge What { get; } = what;
        public Vector3 At { get; } = at;
        public HashSet<string> CameTo { get; } = new(StringComparer.Ordinal);
        public float Age { get; set; }
    }

    private sealed class Person
    {
        public BlastExposure Exposure { get; } = new();

        /// <summary>The charge whose front came last.</summary>
        public Charge? From { get; set; }

        /// <summary>Whether the last front is none that could be followed to a charge.</summary>
        public bool Lost { get; set; }
    }

    /// <summary>Whether a charge may still come to someone.</summary>
    public bool Any => _charges.Count > 0;

    public void Add(BlastCharge charge, Vector3 at) => _charges.Add(new Charge(charge, at));

    public void Step(float seconds)
    {
        foreach (Charge charge in _charges)
        {
            charge.Age += seconds;
        }
    }

    /// <summary>Tells the state's fronts and pushes what comes to someone whose chest is at a point.</summary>
    /// <param name="cell">How wide the Engine's cells of air are.</param>
    public void Feel(AreaFlowState state, string who, Vector3 chest, float cell)
    {
        if (!_people.TryGetValue(who, out Person? person))
        {
            _people[who] = person = new Person();
        }

        BlastSample was = person.Exposure.Here;
        person.Exposure.Step(blasts, blast, chest);
        BlastSample here = person.Exposure.Here;
        if (!here.Came)
        {
            return;
        }

        if (!was.Came || here.Since < was.Since)
        {
            Charge? from = _charges.Count == 1 ? _charges[0] : Whence(who, chest, here.Since, cell);
            person.Lost = from is null;
            person.From = from ?? person.From ?? _charges[^1];
        }

        BlastCharge charge = person.From!.What;
        Vector3 push = person.Exposure.Push(PersonVolume, PersonFront) * (throws / PersonMass);
        if (new Vector2(push.X, push.Z).Length() > LeastPush)
        {
            state.Pushes.Add(new BlastPush(who, charge, push.X, push.Z));
        }

        if (person.Exposure.TryTake(out BlastHit hit) && !person.Lost)
        {
            person.From.CameTo.Add(who);
            state.Fronts.Add(new BlastFront(who, charge, hit.Peak / PascalsPerKilopascal, hit.Gust));
        }
    }

    /// <summary>Forgets the charges that are over.</summary>
    public void Forget(bool atRest)
    {
        _charges.RemoveAll(charge => charge.Age > Forgotten || (atRest && charge.Age > Starts));
        if (_charges.Count == 0)
        {
            _people.Clear();
        }
    }

    /// <summary>
    /// The charge of the front that came to a place so many seconds ago, or null for an echo. It is followed from cell to cell
    /// to where it was before, never through what is solid. Where another front has gone over its trail since, it is of the
    /// next charge that nothing stands before.
    /// </summary>
    private Charge? Whence(string who, Vector3 place, float since, float cell)
    {
        int steps = Math.Max(1, (int)MathF.Ceiling(cell / voxel));
        HashSet<(int, int, int)> seen = [(0, 0, 0)];
        PriorityQueue<((int X, int Y, int Z) At, float Since), float> trail = new();
        trail.Enqueue(((0, 0, 0), since), -since);
        Vector3[] points = new Vector3[Ways.Length * steps];
        for (int looked = 0; looked < MostCells && trail.TryDequeue(out var here, out _); looked++)
        {
            Vector3 at = Place(here.At);
            if (Next(who, _charges.Where(charge => Beside(charge.At - at, cell)), at) is Charge found)
            {
                return found;
            }

            for (int way = 0; way < Ways.Length; way++)
            {
                for (int step = 0; step < steps; step++)
                {
                    points[(way * steps) + step] = Vector3.Lerp(at, Place(Beyond(here.At, way)), (step + 1f) / steps);
                }
            }

            ReadOnlySpan<BlastSample> samples = blasts.Sample(new BlastSampleRequest(blast, points)).Span;
            for (int way = 0; way < Ways.Length; way++)
            {
                BlastSample there = samples[(way * steps) + steps - 1];
                if (there.Came && there.Since > here.Since - Slack && there.Since < here.Since + Crosses
                    && Open(samples.Slice(way * steps, steps)) && seen.Add(Beyond(here.At, way)))
                {
                    trail.Enqueue((Beyond(here.At, way), there.Since), -there.Since);
                }
            }
        }

        return Next(who, _charges.Where(charge => !charge.CameTo.Contains(who)), place);

        Vector3 Place((int X, int Y, int Z) at) => place + (new Vector3(at.X, at.Y, at.Z) * cell);
        static (int X, int Y, int Z) Beyond((int X, int Y, int Z) at, int way) => (at.X + Ways[way].X, at.Y + Ways[way].Y, at.Z + Ways[way].Z);
        static bool Beside(Vector3 off, float cell) => Math.Max(Math.Abs(off.X), Math.Max(Math.Abs(off.Y), Math.Abs(off.Z))) <= cell;
    }

    /// <summary>Of some charges the one that comes next to someone and has nothing solid between it and a place.</summary>
    private Charge? Next(string who, IEnumerable<Charge> charges, Vector3 place) => charges
        .OrderBy(charge => charge.CameTo.Contains(who))
        .ThenBy(charge => (Vector3.Distance(charge.At, place) / SoundSpeed) - charge.Age)
        .FirstOrDefault(charge =>
        {
            int steps = Math.Max(1, (int)MathF.Ceiling(Vector3.Distance(charge.At, place) / voxel));
            Vector3[] line = [.. Enumerable.Range(1, steps).Select(step => Vector3.Lerp(place, charge.At, (float)step / steps))];
            return Open(blasts.Sample(new BlastSampleRequest(blast, line)).Span);
        });

    private static bool Open(ReadOnlySpan<BlastSample> samples)
    {
        foreach (BlastSample sample in samples)
        {
            if (!sample.Open)
            {
                return false;
            }
        }

        return true;
    }
}
