using System.Numerics;
using Rusty.Engine;
using RustyTales.Core.Domains.Flows;
using BlastCharge = RustyTales.Core.Domains.Flows.BlastCharge;
using BlastFront = RustyTales.Core.Domains.Flows.BlastFront;

namespace RustyTales.Presentation.Scene;

/// <summary>
/// Whom the fronts of an area's charges come to, and how the air drives them. The Engine says which charge each front is of.
/// What a front does to someone is for the rules to say, which are told of all.
/// </summary>
/// <param name="throws">How many times as hard as it would the air drives people.</param>
internal sealed class BlastArrivals(IBlastService blasts, Blast blast, float throws)
{
    /// <summary>What a person is to a blast: cubic metres it presses on, square metres the wind takes hold of, kilograms.</summary>
    private const float PersonVolume = 0.07f;
    private const float PersonFront = 0.6f;
    private const float PersonMass = 80f;

    /// <summary>World units a second of a change that is worth telling the rules.</summary>
    private const float LeastPush = 0.01f;

    /// <summary>Seconds for which a charge may still come to someone, though the air be at rest before it starts and long after.</summary>
    private const float Starts = 0.5f;
    private const float Forgotten = 8f;

    /// <summary>Seconds a front settles before it is told; a front that grows past it is told again with <see cref="BlastHit.Before"/>.</summary>
    private const float FrontTellsSeconds = 0.01f;

    private const float PascalsPerKilopascal = 1000f;

    private readonly Dictionary<ulong, Charge> _charges = [];
    private readonly Dictionary<string, BlastExposure> _people = new(StringComparer.Ordinal);
    private ulong _last;

    private sealed class Charge(BlastCharge what)
    {
        public BlastCharge What { get; } = what;
        public float Age { get; set; }
    }

    /// <summary>Whether a charge may still come to someone.</summary>
    public bool Any => _charges.Count > 0;

    /// <summary>Awaits a charge's fronts, and gives the number they are to say.</summary>
    public ulong Add(BlastCharge charge)
    {
        _charges[++_last] = new Charge(charge);
        return _last;
    }

    public void Step(float seconds)
    {
        foreach (Charge charge in _charges.Values)
        {
            charge.Age += seconds;
        }
    }

    /// <summary>Tells the state's fronts and pushes what comes to someone whose chest is at a point.</summary>
    public void Feel(AreaFlowState state, string who, Vector3 chest)
    {
        if (!_people.TryGetValue(who, out BlastExposure? exposure))
        {
            _people[who] = exposure = new BlastExposure(tells: FrontTellsSeconds);
        }

        exposure.Step(blasts, blast, chest);
        Vector3 push = exposure.Push(PersonVolume, PersonFront) * (throws / PersonMass);
        if (new Vector2(push.X, push.Z).Length() > LeastPush && _charges.TryGetValue(exposure.Here.Front.Charge, out Charge? driving))
        {
            state.Pushes.Add(new BlastPush(who, driving.What, push.X, push.Z));
        }

        while (exposure.TryTake(out BlastHit hit))
        {
            if (_charges.TryGetValue(hit.Charge, out Charge? from))
            {
                state.Fronts.Add(new BlastFront(who, from.What, hit.Peak / PascalsPerKilopascal, hit.Gust, hit.Before / PascalsPerKilopascal));
            }
        }
    }

    /// <summary>Forgets the charges that are over.</summary>
    public void Forget(bool atRest)
    {
        foreach ((ulong id, Charge charge) in _charges)
        {
            if (charge.Age > Forgotten || (atRest && charge.Age > Starts))
            {
                _charges.Remove(id);
            }
        }

        if (_charges.Count == 0)
        {
            _people.Clear();
        }
    }
}
