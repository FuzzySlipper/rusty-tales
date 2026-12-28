using System.Numerics;
using Rusty.Engine;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Flows;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Presentation.Scene;

/// <summary>
/// The fire in a voxel area's rooms: what play lights and puts out, how hot it is to stand somewhere, and what it makes of
/// the voxels, which the area's renderer then changes.
/// </summary>
internal sealed class VoxelFire : IDisposable
{
    /// <summary>Fuel that lies in a patch.</summary>
    /// <param name="Rows">What it covers, a row for each voxel of its depth.</param>
    internal sealed record FuelPatch(Vector3 Middle, Vector3 Half, FireCover[] Rows);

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

    /// <summary>The slot that unlit spilled oil/accelerant has, which sits inert until flame or heat ignites it.</summary>
    private const uint Oil = ushort.MaxValue - 1;

    /// <summary>
    /// What a flare or save-load relight leaves burning on the ground: catches at once, burns a second for each
    /// unit of amount, and holds enough water (0.5 kg/m²) that <c>douse</c> can wet and extinguish it (#13069),
    /// unlike waterproof <see cref="OilMatter"/>.
    /// </summary>
    private static readonly FireMatter FuelMatter = FireMatters.Oil(Fuel) with { Skin = 8, Seconds = 1, Power = 500_000, Smoke = 0.1f, Holds = 0.5f };

    /// <summary>Unlit oil cover: sits inert until flame, spark, or flare ignites it, then flashes up rapidly (waterproof Class-B oil, Holds=0).</summary>
    private static readonly FireMatter OilMatter = FireMatters.Oil(Oil);

    internal static FireMatter FuelMatterForTests => FuelMatter;

    internal static FireMatter OilMatterForTests => OilMatter;

    /// <summary>The joules in a cubic metre of the flames that light it: enough for that, and hardly any for the room.</summary>
    private const float LightJoules = 150_000;

    /// <summary>How long after a charge what it lights burns: before that its front blows every flame out.</summary>
    private const float AfterFront = 0.3f;

    /// <summary>How long what a charge throws about burns.</summary>
    private const float SplashSeconds = 7f;

    /// <summary>How many splashes a charge throws round the one under it, how far out of its reach they lie and how wide they are.</summary>
    private const int Splashes = 9;
    private static readonly (float Least, float Most) SplashAt = (0.4f, 0.9f), SplashSize = (0.1f, 0.28f);

    /// <summary>How finely chance places fuel.</summary>
    private const uint ChanceSteps = 1 << 20;

    /// <summary>How long fuel burns on what a save says burned: long enough to light boards again.</summary>
    private const float RelightSeconds = 5f;

    private readonly IEngineContext _engine;
    private readonly CampaignRunner _runner;
    private readonly string _area;
    private readonly int _resolution;
    private readonly float _voxel;
    private readonly Fire _fire;
    private readonly FirePresentation _flames;
    private readonly EngineSources<FireEmitter> _torches = new();
    private readonly List<(Vector3 At, float Watts)> _hearths = [];
    private float _sinceChange;
    private double _steppedSeconds;
    private readonly List<(Vector3 At, float Reach, ulong Seed, float Wait)> _thrown = [];
    private VoxelBodyReference[] _registeredBodies = [];

    public VoxelFire(IEngineContext engine, CampaignRunner runner, string area, SpatialSession session, VoxelPlace place, int resolution)
    {
        (_engine, _runner, _area, _resolution, _voxel) = (engine, runner, area, resolution, 1f / resolution);
        _fire = engine.Fire.Create(new FireCreateRequest(session));
        engine.Fire.SetPlaces(_fire, place);
        engine.Fire.SetMatters(_fire, FuelMatter, OilMatter);
        _flames = new FirePresentation(engine, _fire, new FireLook { Session = session, VoxelSize = 1f / resolution });
    }

    /// <summary>For who tells it what the voxels are of.</summary>
    public Fire Burning => _fire;

    /// <summary>Total positive simulation seconds delivered to <see cref="Step"/> for this area (test telemetry).</summary>
    internal double SteppedSecondsForTests => _steppedSeconds;

    /// <summary>Registers non-detached voxel bodies (such as breakable cube-object furniture) that fire may burn.</summary>
    public void SetBodies(VoxelBodyReference[] bodies)
    {
        if (bodies.AsSpan().SequenceEqual(_registeredBodies))
        {
            return;
        }

        _registeredBodies = [.. bodies];
        _engine.Fire.SetBodies(_fire, _registeredBodies);
    }

    internal VoxelBodyReference[] RegisteredBodiesForTests() => [.. _registeredBodies];

    /// <summary>Converts authored burn seconds to Engine <see cref="FireCover.Amount"/> for <see cref="OilMatter"/>.</summary>
    internal static float OilCoverAmount(double seconds) => (float)(seconds / Math.Max(1e-3f, OilMatter.Seconds));

    /// <summary>Restores saved unlit oil covers and seeds authored <c>area.flows.fire.covers</c> once without igniting them.</summary>
    public void RestoreCovers(AreaFlowState kept, IReadOnlyList<FuelCover> authored)
    {
        if (!kept.CoversSeeded && authored.Count > 0)
        {
            kept.Covers.AddRange(authored);
            kept.CoversSeeded = true;
        }

        if (kept.UnlitCovers.Count > 0)
        {
            FireCover[] restored = [.. kept.UnlitCovers.Select(cover => new FireCover(cover.Box.EngineMiddle(), cover.Box.EngineHalf(), Oil, OilCoverAmount(cover.Seconds)))];
            _engine.Fire.Cover(new FireCoversRequest(_fire, restored));
        }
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
    public void Step(FlowState state, Definition area, float seconds)
    {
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
                Spill([Pool(flare, _voxel)]);
            }
        }

        foreach (WaterPour douse in kept.Douses)
        {
            // A litre on a square metre is a millimetre deep.
            _engine.Fire.Wet(_fire, douse.Box.EngineMiddle(), douse.Box.EngineHalf(), (float)(douse.Litres / (douse.Box.Width * douse.Box.Depth)));
        }

        if (kept.Covers.Count > 0)
        {
            FireCover[] covers = [.. kept.Covers.Select(cover => new FireCover(cover.Box.EngineMiddle(), cover.Box.EngineHalf(), Oil, OilCoverAmount(cover.Seconds)))];
            _engine.Fire.Cover(new FireCoversRequest(_fire, covers));
            kept.UnlitCovers.AddRange(kept.Covers);
            kept.Covers.Clear();
        }

        kept.Flares.Clear();
        kept.Douses.Clear();
        for (int i = _thrown.Count - 1; i >= 0; i--)
        {
            (Vector3 at, float reach, ulong seed, float wait) = _thrown[i];
            _thrown[i] = (at, reach, seed, wait - seconds);
            if (wait <= seconds)
            {
                _thrown.RemoveAt(i);
                Spill(Splash(at, reach, _voxel, seed));
            }
        }

        _flames.Update(seconds);
        if (seconds > 0f)
        {
            _steppedSeconds += seconds;
        }

        FireReadout read = _engine.Fire.Read(_fire);
        VoxelAreaRenderer.Costs["fire.burning"] = read.Burning;
        VoxelAreaRenderer.Costs["fire.kw"] = Math.Max(0, read.Watts) / WattsPerKilowatt;
        VoxelAreaRenderer.Costs["fire.load"] = read.Load;
        VoxelAreaRenderer.Costs["fire.stepped_s"] = _steppedSeconds;
    }

    /// <summary>Lets a charge throw fire as far as <paramref name="reach"/> once its front has gone by.</summary>
    /// <param name="seed">Of the campaign's dice: what lies where of the fuel decides what burns.</param>
    public void Throw(Vector3 at, float reach, ulong seed) => _thrown.Add((at, reach, seed, AfterFront));

    private static ITalesRandomStream ChanceOf(ulong seed) => DeterministicRandom.Shared.CreateScoped(seed, "flows.fuel");

    private static float Next(ITalesRandomStream chance) => chance.NextBounded(ChanceSteps) / (float)ChanceSteps;

    /// <summary>The patches of fuel a charge throws as far as <paramref name="reach"/>.</summary>
    internal static FuelPatch[] Splash(Vector3 at, float reach, float voxel, ulong seed)
    {
        using ITalesRandomStream chance = ChanceOf(seed);
        List<FuelPatch> patches = [Patch(at, new Vector3(reach * SplashAt.Least, reach, reach * SplashAt.Least), SplashSeconds, voxel, chance)];
        for (int i = 0; i < Splashes; i++)
        {
            float round = (i + Next(chance)) * MathF.Tau / Splashes, away = reach * Between(SplashAt), size = reach * Between(SplashSize);
            patches.Add(Patch(at + new Vector3(MathF.Cos(round) * away, 0, MathF.Sin(round) * away), new Vector3(size, reach, size), SplashSeconds * (0.5f + Next(chance)), voxel, chance));
        }

        return [.. patches];

        float Between((float Least, float Most) range) => float.Lerp(range.Least, range.Most, Next(chance));
    }

    /// <summary>The patch of fuel that a flare leaves in its box.</summary>
    internal static FuelPatch Pool(FireBurst flare, float voxel)
    {
        using ITalesRandomStream chance = ChanceOf(flare.Seed);
        return Patch(flare.Box.EngineMiddle(), flare.Box.EngineHalf(), (float)flare.Seconds, voxel, chance);
    }

    /// <summary>A round patch with ragged edges.</summary>
    private static FuelPatch Patch(Vector3 middle, Vector3 reach, float seconds, float voxel, ITalesRandomStream chance)
    {
        const float ragged = 0.25f;
        List<FireCover> rows = [];
        float half = voxel / 2;
        for (float z = half - reach.Z; z < reach.Z; z += voxel)
        {
            float across = reach.X * MathF.Sqrt(1 - (z * z / (reach.Z * reach.Z))) * (1 - (ragged * Next(chance)));
            rows.Add(new FireCover(middle + new Vector3(0, 0, z), new Vector3(across, reach.Y, half * 0.5f), Fuel, seconds));
        }

        return new FuelPatch(middle, reach, [.. rows]);
    }

    /// <summary>Lays burning fuel on all that is solid under the open air of some patches.</summary>
    private void Spill(FuelPatch[] patches)
    {
        _engine.Fire.Cover(new FireCoversRequest(_fire, patches.SelectMany(patch => patch.Rows).ToArray()));
        _engine.Fire.Flare(new FireFlaresRequest(_fire, patches.Select(patch => Light(patch.Middle, patch.Half)).ToArray()));
    }

    /// <summary>What it made of the voxels and of what fell since the last time, a few times a second.</summary>
    public ReadOnlyMemory<FireChange> Changes(float seconds, AreaFlowState? kept = null)
    {
        _sinceChange += seconds;
        if (_sinceChange < ChangeSeconds)
        {
            return default;
        }

        _sinceChange = 0;
        _hearths.Clear();
        _hearths.AddRange(CollectHearths());
        ReadOnlyMemory<FireChange> changes = _engine.Fire.ReadChanges(_fire);
        if (kept is not null && kept.UnlitCovers.Count > 0 && !changes.IsEmpty)
        {
            ConsumeSpentOilCovers(kept.UnlitCovers, changes.Span, _voxel);
        }

        return changes;
    }

    /// <summary>
    /// Removes only the spent oil cells reported by <see cref="FireEvent.Bared"/> on <see cref="Oil"/> from
    /// <paramref name="covers"/>, splitting partially burnt trails so untouched oil survives save/reload (#12993).
    /// </summary>
    internal static void ConsumeSpentOilCovers(List<FuelCover> covers, ReadOnlySpan<FireChange> changes, float voxel)
    {
        double minSide = voxel * 0.5;
        foreach (FireChange change in changes)
        {
            if (change.Event != FireEvent.Bared || change.MaterialSlot != Oil)
            {
                continue;
            }

            // Engine (X east, Y up, Z south) -> Tales (X east, Y south, Z up).
            double half = Math.Max(voxel, change.Size) * 0.5;
            double sx0 = change.Position.X - half;
            double sx1 = change.Position.X + half;
            double sy0 = change.Position.Z - half;
            double sy1 = change.Position.Z + half;
            double sz0 = change.Position.Y - half;
            double sz1 = change.Position.Y + half;

            for (int i = covers.Count - 1; i >= 0; i--)
            {
                FuelCover cover = covers[i];
                FlowBox b = cover.Box;
                double bx0 = b.X - (b.Width * 0.5);
                double bx1 = b.X + (b.Width * 0.5);
                double by0 = b.Y - (b.Depth * 0.5);
                double by1 = b.Y + (b.Depth * 0.5);
                double bz0 = b.Z - (b.Height * 0.5);
                double bz1 = b.Z + (b.Height * 0.5);

                if (sz1 < bz0 - voxel || sz0 > bz1 + voxel
                    || sx1 <= bx0 || sx0 >= bx1
                    || sy1 <= by0 || sy0 >= by1)
                {
                    continue;
                }

                covers.RemoveAt(i);
                double ix0 = Math.Max(bx0, sx0);
                double ix1 = Math.Min(bx1, sx1);
                AddIfSized(bx0, ix0, by0, by1);
                AddIfSized(ix1, bx1, by0, by1);
                AddIfSized(ix0, ix1, by0, Math.Max(by0, sy0));
                AddIfSized(ix0, ix1, Math.Min(by1, sy1), by1);

                void AddIfSized(double x0, double x1, double y0, double y1)
                {
                    double w = x1 - x0;
                    double d = y1 - y0;
                    if (w >= minSide && d >= minSide)
                    {
                        covers.Add(new FuelCover(new FlowBox((x0 + x1) * 0.5, (y0 + y1) * 0.5, b.Z, w, d, b.Height), cover.Seconds));
                    }
                }
            }
        }
    }

    /// <summary>Reads current burning voxel count, total fire power in kilowatts, and active hearths without mutating simulation state.</summary>
    public (int BurningVoxels, double BurningKilowatts, IReadOnlyList<(Vector3 At, float Watts)> Hearths) ReadSummary()
    {
        FireReadout read = _engine.Fire.Read(_fire);
        IReadOnlyList<(Vector3 At, float Watts)> hearths = read.Burning > 0 ? CollectHearths() : [];
        return ((int)read.Burning, Math.Max(0, read.Watts) / WattsPerKilowatt, hearths);
    }

    /// <summary>Reads spots where water or rain is currently boiling off hot surfaces into steam.</summary>
    public ReadOnlyMemory<FireSteam> Steaming() => _engine.Fire.ReadSteaming(_fire);

    /// <summary>How hot it is to stand at a point: in the flames, or in sight of them.</summary>
    public FireAt At(WorldPoint point)
    {
        Vector3 at = point.InEngine();
        FireSample sample = _engine.Fire.Sample(_fire, at);
        float glare = sample.Glare < LeastGlare ? 0 : sample.Glare * InSight(point, at);
        return new FireAt(sample.Burning, Math.Max(sample.Flames, glare) / WattsPerKilowatt);
    }

    /// <summary>The voxels that burn, for a save, neighbours of one row, layer or block as one box.</summary>
    public IReadOnlyList<VoxelBox> Alight()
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

    private List<(Vector3 At, float Watts)> CollectHearths()
    {
        Dictionary<(int, int, int), (Vector3 Sum, float Watts)> cells = [];
        foreach (FireSpot spot in _engine.Fire.ReadBurning(_fire).Span)
        {
            Vector3 cell = spot.Position / HearthSize;
            (int, int, int) key = ((int)MathF.Floor(cell.X), (int)MathF.Floor(cell.Y), (int)MathF.Floor(cell.Z));
            (Vector3 sum, float watts) = cells.GetValueOrDefault(key);
            cells[key] = (sum + (spot.Position * spot.Watts), watts + spot.Watts);
        }

        return [.. cells.Values.Where(cell => cell.Watts > 0).Select(cell => (cell.Sum / cell.Watts, cell.Watts))];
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
