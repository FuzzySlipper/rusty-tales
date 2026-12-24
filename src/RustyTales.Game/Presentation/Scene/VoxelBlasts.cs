using System.Numerics;
using Rusty.Engine;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Flows;
using BlastCharge = RustyTales.Core.Domains.Flows.BlastCharge;

namespace RustyTales.Presentation.Scene;

/// <summary>
/// The charges that go off in a voxel area. The Engine runs their fronts through the rooms; this tells the rules whom they
/// come to and how they drive them, and the area's renderer what they broke.
/// </summary>
internal sealed class VoxelBlasts : IDisposable
{
    /// <summary>What a person is to a blast: cubic metres it presses on, square metres the wind takes hold of, kilograms.</summary>
    private const float PersonVolume = 0.07f;
    private const float PersonFront = 0.6f;
    private const float PersonMass = 80f;

    /// <summary>World units a second of a change that is worth telling the rules.</summary>
    private const float LeastPush = 0.01f;

    /// <summary>World units a second the front of a charge runs at the least.</summary>
    private const float SoundSpeed = 340f;

    /// <summary>Seconds for which a charge may still come to someone, though the air be at rest before it starts and long after.</summary>
    private const float Starts = 0.5f;
    private const float Forgotten = 8f;

    private const float PascalsPerKilopascal = 1000f;

    private readonly IEngineContext _engine;
    private readonly CampaignRunner _runner;
    private readonly BlastRules _rules;
    private readonly Blast _blast;
    private readonly DynamicsWorld? _ownWorld;
    private readonly BlastEffects _effects;
    private readonly List<Charge> _charges = [];
    private readonly Dictionary<string, BlastExposure> _exposures = new(StringComparer.Ordinal);
    private int _toldMatters;

    /// <summary>A charge that went off, how long ago, and whom its front has come to.</summary>
    private sealed class Charge(BlastCharge what, Vector3 at)
    {
        public BlastCharge What { get; } = what;
        public Vector3 At { get; } = at;
        public HashSet<string> Struck { get; } = new(StringComparer.Ordinal);
        public float Age { get; set; }
    }

    /// <param name="world">What lies and falls in the area, which it throws; null where nothing does.</param>
    public VoxelBlasts(IEngineContext engine, CampaignRunner runner, BlastRules rules, VoxelPlace place, DynamicsWorld? world, ulong lightId)
    {
        (_engine, _runner, _rules) = (engine, runner, rules);
        _ownWorld = world is null ? engine.Dynamics.CreateWorld(new DynamicsWorldConfig(Vector3.Zero)) : null;
        _blast = engine.Blast.Create(new BlastCreateRequest(place, world ?? _ownWorld!) with { Throws = (float)rules.Throws });
        _effects = new BlastEffects(engine, lightId);
    }

    /// <summary>Sets off what play let go off since, and tells the state's fronts and pushes whom the air comes to.</summary>
    /// <param name="wentOff">Told of each charge as it goes off.</param>
    public void Step(AreaFlowState state, Definition area, VoxelMatters matters, float seconds, Action<BlastCharge, Vector3> wentOff)
    {
        if (_toldMatters < matters.Blasts.Count)
        {
            _engine.Blast.SetMatters(_blast, [.. matters.Blasts.Skip(_toldMatters)]);
            _toldMatters = matters.Blasts.Count;
        }

        _effects.Step(seconds);
        foreach (Charge charge in _charges)
        {
            charge.Age += seconds;
        }

        foreach (BlastCharge charge in state.Charges)
        {
            Vector3 at = charge.At.InEngine();
            _engine.Blast.Detonate(_blast, at, (float)charge.Kilograms, (float)charge.Smoke);
            _effects.Flash(at, (float)charge.Kilograms);
            _charges.Add(new Charge(charge, at));
            wentOff(charge, at);
        }

        state.Charges.Clear();
        if (_charges.Count == 0)
        {
            return;
        }

        BlastReadout read = _engine.Blast.Read(_blast);
        VoxelAreaRenderer.Costs["blast.cells"] = read.Cells;
        VoxelAreaRenderer.Costs["blast.work_ms"] = read.WorkMicroseconds / 1000.0;
        VoxelAreaRenderer.Costs["blast.behind_ms"] = read.PendingSeconds * 1000;
        VoxelAreaRenderer.Costs["blast.duds"] = read.Duds;
        VoxelAreaRenderer.Costs["blast.broken"] = read.Broken;
        foreach ((string who, Sdk.WorldPoint feet) in FlowsDomain.Everyone(_runner, area))
        {
            Feel(state, who, (feet with { Z = feet.Z + FlowsDomain.ChestHeight }).InEngine());
        }

        _charges.RemoveAll(charge => charge.Age > Forgotten || (read.AtRest && charge.Age > Starts));
        if (_charges.Count == 0)
        {
            _exposures.Clear();
        }
    }

    /// <summary>What broke since the last call.</summary>
    public ReadOnlyMemory<BlastBreak> Breaks() => _charges.Count == 0 ? default : _engine.Blast.ReadBreaks(_blast);

    /// <summary>Shows the splinters of what broke.</summary>
    public void Shatter(IReadOnlyList<VoxelLump> lumps) => _effects.Shatter(lumps);

    public void Dispose()
    {
        _effects.Dispose();
        _blast.Dispose();
        _ownWorld?.Dispose();
    }

    private void Feel(AreaFlowState state, string who, Vector3 chest)
    {
        if (!_exposures.TryGetValue(who, out BlastExposure? exposure))
        {
            _exposures[who] = exposure = new BlastExposure();
        }

        exposure.Step(_engine.Blast, _blast, chest);
        if (!exposure.Here.Came)
        {
            return;
        }

        // The next to come is the one that had the shortest way since it went off. What comes after all have is their echo.
        Charge? next = _charges.Where(charge => !charge.Struck.Contains(who)).MinBy(charge => (Vector3.Distance(charge.At, chest) / SoundSpeed) - charge.Age);
        Vector3 push = exposure.Push(PersonVolume, PersonFront) * ((float)_rules.Throws / PersonMass);
        if (new Vector2(push.X, push.Z).Length() > LeastPush && (next ?? _charges[^1]) is Charge from)
        {
            state.Pushes.Add(new BlastPush(who, from.What, push.X, push.Z));
        }

        if (exposure.TryTake(out BlastHit hit) && next is not null && hit.Peak >= _rules.From * PascalsPerKilopascal)
        {
            next.Struck.Add(who);
            state.Fronts.Add(new BlastFront(who, next.What, hit.Peak / PascalsPerKilopascal, hit.Gust));
        }
    }
}
