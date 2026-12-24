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

    /// <summary>The slot that burning fuel on the ground has, which no voxel is of.</summary>
    private const uint Fuel = ushort.MaxValue;

    /// <summary>What a flare leaves burning on the ground: it catches at once and burns a second for each of its amount.</summary>
    private static readonly FireMatter FuelMatter = FireMatters.Oil(Fuel) with { Skin = 8, Seconds = 1, Power = 500_000, Smoke = 0.1f };

    /// <summary>The joules in a cubic metre of the flames that light it: enough for that, and hardly any for the room.</summary>
    private const float LightJoules = 150_000;

    /// <summary>How long after a charge what it lights burns: before that its front blows every flame out.</summary>
    private const float AfterFront = 0.3f;

    /// <summary>How long what a charge throws about burns.</summary>
    private const float SplashSeconds = 7f;

    /// <summary>How many splashes a charge throws round the one under it, how far out of its reach they lie and how wide they are.</summary>
    private const int Splashes = 9;
    private static readonly (float Least, float Most) SplashAt = (0.4f, 0.9f), SplashSize = (0.1f, 0.28f);

    /// <summary>How long fuel burns on what a save says burned: long enough to light boards again.</summary>
    private const float RelightSeconds = 5f;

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
    private readonly List<(Vector3 At, float Reach, float Wait)> _thrown = [];
    private readonly Random _chance = new(1);

    public VoxelFire(IEngineContext engine, CampaignRunner runner, string area, SpatialSession session, VoxelPlace place, int resolution)
    {
        (_engine, _runner, _area, _resolution) = (engine, runner, area, resolution);
        _fire = engine.Fire.Create(new FireCreateRequest(session));
        engine.Fire.SetPlaces(_fire, place);
        engine.Fire.SetMatters(_fire, FuelMatter);
        _flames = new FirePresentation(engine, _fire, new FireLook { Session = session, VoxelSize = 1f / resolution });
    }

    /// <summary>Lights again what a save says burned, from above.</summary>
    public void Relight(IReadOnlyList<VoxelBox> burning)
    {
        FireCover[] covers = [.. burning.Select(box => new FireCover(MiddleOf(box), new Vector3(box.Width, box.Height, box.Depth) / (2 * _resolution), Fuel, RelightSeconds))];
        if (covers.Length > 0)
        {
            // Flames stand in the air beside what burns, so they reach a voxel farther.
            _engine.Fire.Cover(new FireCoversRequest(_fire, covers));
            _engine.Fire.Flare(new FireFlaresRequest(_fire, covers.Select(cover => Light(cover.Center, cover.HalfExtents + new Vector3(1f / _resolution))).ToArray()));
        }

        Vector3 MiddleOf(VoxelBox box) => new Vector3(box.X + (box.Width / 2f), box.Y + (box.Height / 2f), box.Z + (box.Depth / 2f)) / _resolution;
    }

    private static FireFlare Light(Vector3 middle, Vector3 reach) => new(middle, reach, LightJoules * 8 * reach.X * reach.Y * reach.Z);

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
            if (flare.Seconds > 0)
            {
                Spill([(flare.Box.EngineMiddle(), flare.Box.EngineHalf(), (float)flare.Seconds)]);
            }
        }

        foreach (WaterPour douse in kept.Douses)
        {
            // A litre on a square metre is a millimetre deep.
            _engine.Fire.Wet(_fire, douse.Box.EngineMiddle(), douse.Box.EngineHalf(), (float)(douse.Litres / (douse.Box.Width * douse.Box.Depth)));
        }

        kept.Flares.Clear();
        kept.Douses.Clear();
        for (int i = _thrown.Count - 1; i >= 0; i--)
        {
            (Vector3 at, float reach, float wait) = _thrown[i];
            _thrown[i] = (at, reach, wait - seconds);
            if (wait <= seconds)
            {
                _thrown.RemoveAt(i);
                Splash(at, reach);
            }
        }

        _flames.Update(seconds);
        FireReadout read = _engine.Fire.Read(_fire);
        VoxelAreaRenderer.Costs["fire.burning"] = read.Burning;
        VoxelAreaRenderer.Costs["fire.kw"] = Math.Max(0, read.Watts) / WattsPerKilowatt;
        VoxelAreaRenderer.Costs["fire.load"] = read.Load;
    }

    /// <summary>Lets a charge throw fire as far as <paramref name="reach"/> once its front has gone by.</summary>
    public void Throw(Vector3 at, float reach) => _thrown.Add((at, reach, AfterFront));

    private void Splash(Vector3 at, float reach)
    {
        List<(Vector3 Middle, Vector3 Half, float Seconds)> spills = [(at, new Vector3(reach * SplashAt.Least, reach, reach * SplashAt.Least), SplashSeconds)];
        for (int i = 0; i < Splashes; i++)
        {
            float round = (i + _chance.NextSingle()) * MathF.Tau / Splashes, away = reach * Between(SplashAt), size = reach * Between(SplashSize);
            spills.Add((at + new Vector3(MathF.Cos(round) * away, 0, MathF.Sin(round) * away), new Vector3(size, reach, size), SplashSeconds * (0.5f + _chance.NextSingle())));
        }

        Spill(spills);

        float Between((float Least, float Most) range) => float.Lerp(range.Least, range.Most, _chance.NextSingle());
    }

    /// <summary>Lays burning fuel on all that is solid under the open air in round patches with ragged edges.</summary>
    private void Spill(IReadOnlyList<(Vector3 Middle, Vector3 Half, float Seconds)> patches)
    {
        const float ragged = 0.25f;
        List<FireCover> rows = [];
        List<FireFlare> flames = [];
        float half = 0.5f / _resolution;
        foreach ((Vector3 middle, Vector3 reach, float seconds) in patches)
        {
            flames.Add(Light(middle, reach));
            for (float z = half - reach.Z; z < reach.Z; z += 2 * half)
            {
                float across = reach.X * MathF.Sqrt(1 - (z * z / (reach.Z * reach.Z))) * (1 - (ragged * _chance.NextSingle()));
                rows.Add(new FireCover(middle + new Vector3(0, 0, z), new Vector3(across, reach.Y, half * 0.5f), Fuel, seconds));
            }
        }

        _engine.Fire.Cover(new FireCoversRequest(_fire, rows.ToArray()));
        _engine.Fire.Flare(new FireFlaresRequest(_fire, flames.ToArray()));
    }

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

    /// <summary>What burns, a few places of a room together, and with how many watts.</summary>
    public IReadOnlyList<(Vector3 At, float Watts)> Hearths => _hearths;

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
