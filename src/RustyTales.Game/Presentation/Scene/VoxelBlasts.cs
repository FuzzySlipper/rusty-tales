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
    private readonly IEngineContext _engine;
    private readonly CampaignRunner _runner;
    private readonly Blast _blast;
    private readonly DynamicsWorld? _ownWorld;
    private readonly BlastEffects _effects;
    private readonly BlastArrivals _arrivals;
    private int _toldMatters;

    /// <param name="world">What lies and falls in the area, which it throws; null where nothing does.</param>
    /// <param name="resolution">Voxels to a world unit.</param>
    public VoxelBlasts(IEngineContext engine, CampaignRunner runner, BlastRules rules, VoxelPlace place, DynamicsWorld? world, int resolution, ulong lightId)
    {
        (_engine, _runner) = (engine, runner);
        _ownWorld = world is null ? engine.Dynamics.CreateWorld(new DynamicsWorldConfig(Vector3.Zero)) : null;
        _blast = engine.Blast.Create(new BlastCreateRequest(place, world ?? _ownWorld!) with { Throws = (float)rules.Throws });
        _arrivals = new BlastArrivals(engine.Blast, _blast, (float)rules.Throws, 1f / resolution);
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
        if (state.Charges.Count == 0 && !_arrivals.Any)
        {
            return;
        }

        BlastReadout read = _engine.Blast.Read(_blast);
        _arrivals.Step(seconds, read.Time, read.DroppedSeconds);
        foreach (BlastCharge charge in state.Charges)
        {
            Vector3 at = charge.At.InEngine();
            _engine.Blast.Detonate(_blast, at, (float)charge.Kilograms, (float)charge.Smoke);
            _effects.Flash(at, (float)charge.Kilograms);
            _arrivals.Add(charge, at, read.Time + read.PendingSeconds);
            wentOff(charge, at);
        }

        state.Charges.Clear();
        VoxelAreaRenderer.Costs["blast.cells"] = read.Cells;
        VoxelAreaRenderer.Costs["blast.work_ms"] = read.WorkMicroseconds / 1000.0;
        VoxelAreaRenderer.Costs["blast.behind_ms"] = read.PendingSeconds * 1000;
        VoxelAreaRenderer.Costs["blast.duds"] = read.Duds;
        VoxelAreaRenderer.Costs["blast.broken"] = read.Broken;
        foreach ((string who, Sdk.WorldPoint feet) in FlowsDomain.Everyone(_runner, area))
        {
            _arrivals.Feel(state, who, (feet with { Z = feet.Z + FlowsDomain.ChestHeight }).InEngine(), read.CellSize);
        }

        _arrivals.Forget(read.AtRest);
    }

    /// <summary>What broke since the last call.</summary>
    public ReadOnlyMemory<BlastBreak> Breaks() => !_arrivals.Any ? default : _engine.Blast.ReadBreaks(_blast);

    /// <summary>Shows the splinters of what broke.</summary>
    public void Shatter(IReadOnlyList<VoxelLump> lumps) => _effects.Shatter(lumps);

    public void Dispose()
    {
        _effects.Dispose();
        _blast.Dispose();
        _ownWorld?.Dispose();
    }
}
