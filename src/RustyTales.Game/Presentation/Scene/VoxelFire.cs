using System.Numerics;
using Rusty.Engine;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Flows;
using RustyTales.Sdk;

namespace RustyTales.Presentation.Scene;

/// <summary>
/// The fire in a voxel area's rooms: what play lights and puts out, how hot it is to stand somewhere, and what it makes of
/// the voxels, which the area's renderer then changes.
/// </summary>
internal sealed class VoxelFire : IDisposable
{
    private const float WattsPerKilowatt = 1000f;
    private const float JoulesPerKilojoule = 1000f;

    /// <summary>How often the voxels are changed to what the fire left of them: each change draws their chunks anew.</summary>
    private const float ChangeSeconds = 0.25f;

    /// <summary>What burns within so many units of each other is one hearth, for who is in sight of it.</summary>
    private const float HearthSize = 1.5f;

    /// <summary>How many hearths are looked for from one place. Those that shine less there hardly add to them.</summary>
    private const int MostHearths = 4;

    /// <summary>Watts a square metre under which nothing in the rules looks at a fire, and no sight line is worth it.</summary>
    private const float LeastGlare = 200f;

    private readonly IEngineContext _engine;
    private readonly CampaignRunner _runner;
    private readonly string _area;
    private readonly int _resolution;
    private readonly Fire _fire;
    private readonly FirePresentation _flames;
    private readonly EngineSources<FireEmitter> _torches = new();
    private readonly List<(Vector3 At, float Watts)> _hearths = [];
    private int _toldMatters;
    private float _sinceChange;

    public VoxelFire(IEngineContext engine, CampaignRunner runner, string area, SpatialSession session, VoxelPlace place, int resolution)
    {
        (_engine, _runner, _area, _resolution) = (engine, runner, area, resolution);
        _fire = engine.Fire.Create(new FireCreateRequest(session));
        engine.Fire.SetPlaces(_fire, place);
        _flames = new FirePresentation(engine, _fire, new FireLook { Session = session, VoxelSize = 1f / resolution });
    }

    /// <summary>Lights again what a save says burned.</summary>
    public void Relight(IReadOnlyList<VoxelBox> burning)
    {
        if (burning.Count == 0)
        {
            return;
        }

        // Flames stand in the air beside what burns, so each box reaches a voxel farther than its voxels.
        FireFlare[] flares = [.. burning.Select(box =>
        {
            Vector3 size = new Vector3(box.Width + 2, box.Height + 2, box.Depth + 2) / _resolution;
            Vector3 middle = (new Vector3(box.X, box.Y, box.Z) + (new Vector3(box.Width, box.Height, box.Depth) / 2)) / _resolution;
            return new FireFlare(middle, size / 2, (float)FireBurst.DefaultHeat * JoulesPerKilojoule * size.X * size.Y * size.Z);
        })];
        _engine.Fire.Flare(new FireFlaresRequest(_fire, flares));
    }

    /// <summary>Hands over what play lit and put out since, and draws what burns.</summary>
    public void Step(FlowState state, Definition area, VoxelMatters matters, float seconds)
    {
        if (_toldMatters < matters.Fires.Count)
        {
            _engine.Fire.SetMatters(_fire, [.. matters.Fires.Skip(_toldMatters)]);
            _toldMatters = matters.Fires.Count;
        }

        long now = _runner.State.Clock.ElapsedMs;
        _torches.Match(state.FireIn(area).Where(source => source.RunsAt(now)), source => source.Id,
            (source, id) => _engine.Fire.SetTorch(_fire, id, source.Box.EngineMiddle(), (float)source.Heat * WattsPerKilowatt),
            id => _engine.Fire.RemoveTorch(_fire, id));
        AreaFlowState kept = state.For(area);
        foreach (FireBurst flare in kept.Flares)
        {
            _engine.Fire.Flare(_fire, flare.Box.EngineMiddle(), flare.Box.EngineHalf(), (float)flare.Heat * JoulesPerKilojoule);
        }

        foreach (WaterPour douse in kept.Douses)
        {
            // A litre on a square metre is a millimetre deep.
            _engine.Fire.Wet(_fire, douse.Box.EngineMiddle(), douse.Box.EngineHalf(), (float)(douse.Litres / (douse.Box.Width * douse.Box.Depth)));
        }

        kept.Flares.Clear();
        kept.Douses.Clear();
        _flames.Update(seconds);
        FireReadout read = _engine.Fire.Read(_fire);
        VoxelAreaRenderer.Costs["fire.burning"] = read.Burning;
        VoxelAreaRenderer.Costs["fire.kw"] = read.Watts / WattsPerKilowatt;
        VoxelAreaRenderer.Costs["fire.load"] = read.Load;
    }

    /// <summary>Fills a ball about a point with flames.</summary>
    public void Flare(Vector3 at, float reach) =>
        _engine.Fire.Flare(_fire, at, new Vector3(reach), (float)FireBurst.DefaultHeat * JoulesPerKilojoule * MathF.Pow(2 * reach, 3));

    /// <summary>What it made of the voxels and of what fell since the last time, a few times a second.</summary>
    public ReadOnlyMemory<FireChange> Changes(float seconds)
    {
        _sinceChange += seconds;
        if (_sinceChange < ChangeSeconds)
        {
            return default;
        }

        _sinceChange = 0;
        GatherHearths();
        return _engine.Fire.ReadChanges(_fire);
    }

    /// <summary>How hot it is to stand at a point: in the flames, or in sight of them.</summary>
    public FireAt At(WorldPoint point)
    {
        Vector3 at = point.InEngine();
        FireSample sample = _engine.Fire.Sample(_fire, at);
        float glare = sample.Glare < LeastGlare ? 0 : sample.Glare * InSight(point, at);
        return new FireAt(sample.Burning, Math.Max(sample.Flames, glare) / WattsPerKilowatt);
    }

    /// <summary>The voxels that burn, for a save, neighbours of one row, layer or block as one box.</summary>
    public IReadOnlyList<VoxelBox> Burning()
    {
        HashSet<(int X, int Y, int Z)> left = [];
        foreach (FireSpot spot in _engine.Fire.ReadBurning(_fire).Span)
        {
            Vector3 voxel = spot.Position * _resolution;
            left.Add(((int)MathF.Floor(voxel.X), (int)MathF.Floor(voxel.Y), (int)MathF.Floor(voxel.Z)));
        }

        List<VoxelBox> boxes = [];
        foreach ((int x, int y, int z) in left.OrderBy(at => at.Y).ThenBy(at => at.Z).ThenBy(at => at.X).ToList())
        {
            if (!left.Contains((x, y, z)))
            {
                continue;
            }

            (int width, int depth, int height) = (1, 1, 1);
            while (left.Contains((x + width, y, z)))
            {
                width++;
            }

            while (Enumerable.Range(x, width).All(at => left.Contains((at, y, z + depth))))
            {
                depth++;
            }

            while (Enumerable.Range(x, width).All(at => Enumerable.Range(z, depth).All(deep => left.Contains((at, y + height, deep)))))
            {
                height++;
            }

            left.RemoveWhere(at => at.X >= x && at.X < x + width && at.Y >= y && at.Y < y + height && at.Z >= z && at.Z < z + depth);
            boxes.Add(new VoxelBox(x, y, z, width, height, depth));
        }

        return boxes;
    }

    public void Dispose()
    {
        _flames.Dispose();
        _fire.Dispose();
    }

    private void GatherHearths()
    {
        Dictionary<(int, int, int), (Vector3 Sum, float Watts)> cells = [];
        foreach (FireSpot spot in _engine.Fire.ReadBurning(_fire).Span)
        {
            Vector3 cell = spot.Position / HearthSize;
            (int, int, int) key = ((int)MathF.Floor(cell.X), (int)MathF.Floor(cell.Y), (int)MathF.Floor(cell.Z));
            (Vector3 sum, float watts) = cells.GetValueOrDefault(key);
            cells[key] = (sum + (spot.Position * spot.Watts), watts + spot.Watts);
        }

        _hearths.Clear();
        _hearths.AddRange(cells.Values.Where(cell => cell.Watts > 0).Select(cell => (cell.Sum / cell.Watts, cell.Watts)));
    }

    /// <summary>The share of the light of what burns that no wall keeps from a point. The Engine adds it all up as if there were none.</summary>
    private float InSight(WorldPoint point, Vector3 at)
    {
        (Vector3 At, float Shine)[] brightest = [.. _hearths
            .Select(hearth => (hearth.At, Shine: hearth.Watts / Math.Max(Vector3.DistanceSquared(hearth.At, at), 1f)))
            .OrderByDescending(hearth => hearth.Shine)
            .Take(MostHearths)];
        float all = brightest.Sum(hearth => hearth.Shine);
        if (all <= 0)
        {
            return 1;
        }

        float seen = 0;
        foreach ((Vector3 hearth, float shine) in brightest)
        {
            // The light comes off the front of what burns, not from inside it.
            Vector3 away = at - hearth;
            float far = away.Length(), front = Math.Min(HearthSize / 2, far);
            Vector3 lit = far > 0 ? hearth + (away * (front / far)) : hearth;
            if (front >= far || !_runner.World.Trace(point, new WorldPoint(_area, lit.X, lit.Z, lit.Y)).Blocked)
            {
                seen += shine;
            }
        }

        return seen / all;
    }
}
