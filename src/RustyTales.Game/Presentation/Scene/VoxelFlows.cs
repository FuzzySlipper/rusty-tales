using System.Buffers.Binary;
using System.Diagnostics;
using System.Numerics;
using Rusty.Engine;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Flows;
using BlastCharge = RustyTales.Core.Domains.Flows.BlastCharge;
using RustyTales.Sdk;

namespace RustyTales.Presentation.Scene;

/// <summary>
/// A voxel area's smoke, water, fire and blasts, which the Engine runs through its rooms, open doors and holes. It hands
/// over what the area's <c>flows</c> and play say, draws it all, and tells the rules what is in the air, on the floor and
/// alight. What fire and blasts make of the voxels is the area's renderer's to do.
/// </summary>
internal sealed class VoxelFlows : IAreaFlows, IDisposable
{
    /// <summary>The share of a fire's heat that shines instead of warming the air: a third or so of flames'.</summary>
    private const float Radiant = 0.3f;
    private const float WattsPerKilowatt = 1000f;
    private const float JoulesPerKilojoule = 1000f;
    private const float LitresPerCubicMetre = 1000f;

    private const uint FogRegion = 1;

    /// <summary>How far the fog is drawn. An area is rarely seen across farther.</summary>
    private const float FogReach = 48f;
    private const float FogForward = 0.2f;
    private const float FogAmbient = 1f;

    /// <summary>How often it is asked what is heard, in seconds.</summary>
    private const float ListenSeconds = 0.1f;

    /// <summary>The watts of a room on fire, which is as loud as fire gets.</summary>
    private const float LoudFire = 1_000_000;

    /// <summary>The watts that 50 litres a second bring down with them from two metres up, which is as loud as falling water gets.</summary>
    private const float LoudFall = 1_000;

    /// <summary>Grams of steam a second at which the steam hiss loop plays at full volume.</summary>
    private const float LoudSteam = 500f;

    private const float WaterDensity = 1000f;

    /// <summary>At how many spots a current sparks, at the most, and how many sparks fly at each.</summary>
    private const int MostSparked = 40;
    private const uint SparksEach = 12;
    private const float SparkSpeed = 3f;

    private const int SavedCell = AreaFlowState.StandingCell;

    /// <summary>What a cubic metre of air has at the least to be saved, in grams and in kelvin over the outside: nobody sees less or feels it.</summary>
    private const float LeastSmoke = 0.005f;
    private const float LeastWarmth = 0.5f;

    /// <summary>What a cubic metre of air takes to be a kelvin warmer.</summary>
    private const float AirHeat = 1_206;

    /// <summary>The share of what was in the air under which nothing of it is put back.</summary>
    private const float LeastLeft = 0.001f;

    private const double MillisecondsPerSecond = 1000;
    private const double MicrosecondsPerMillisecond = 1000;

    private readonly IEngineContext _engine;
    private readonly CampaignRunner _runner;
    private readonly Definition _definition;
    private readonly AreaFlows _flows;
    private readonly FlowState _state;
    private readonly VoxelPlace _place;
    private readonly WaterLook? _look;
    private readonly WaterPresentation? _spray;
    private readonly SmokePresentation? _drift;
    private readonly RendererSettingsRequest? _before;
    private readonly EngineSources<SmokeEmitter> _smoking = new();
    private readonly EngineSources<WaterEmitter> _running = new();
    private readonly EngineSources<(string Name, VoxelPlaceSolid Solid)> _shut = new();
    private readonly SceneEye _eye;
    private readonly FlowNoise? _burning;
    private readonly FlowNoise? _falling;
    private readonly FlowNoise? _steaming;
    private readonly VoxelMatters _matters;
    private readonly VoxelFire? _fire;
    private readonly int _resolution;
    private readonly bool _ownRooms;
    private VoxelBlasts? _blasts;
    private uint _told;
    private VoxelBreaks? _breaks;
    private DynamicsWorld? _dynamicsWorld;
    private ulong _sparks;
    private float _sinceListened = ListenSeconds;
    private float _rain;
    private Vector3 _wind;
    private Vector3 _driftWind;
    private bool _weatherSent;
    private uint[] _clearSlots = [];
    private bool _reading = true;

    /// <param name="size">The area's voxels across, up from <paramref name="lowest"/> and deep.</param>
    /// <param name="resolution">Voxels to a world unit.</param>
    /// <param name="ownRooms">Whether the area's renderer keeps the rooms, so that they stay when the world's own go.</param>
    public VoxelFlows(
        IEngineContext engine,
        CampaignRunner runner,
        Definition area,
        SpatialSession session,
        VoxelAddress lowest,
        (uint Width, uint Height, uint Depth) size,
        int resolution,
        VoxelMatters matters,
        SceneEye eye,
        bool ownRooms,
        uint[]? clearSlots = null)
    {
        (_engine, _runner, _definition, Session, _matters, _eye, _resolution, _ownRooms) = (engine, runner, area, session, matters, eye, resolution, ownRooms);
        _clearSlots = clearSlots is { Length: > 0 } ? [.. clearSlots] : [];
        _flows = AreaFlows.Of(area)!;
        _state = FlowsDomain.StateOf(runner.State.Domains);
        AreaFlowState kept = _state.For(area);
        _place = engine.VoxelPlace.Create(new VoxelPlaceCreateRequest(session, lowest, size.Width, size.Height, size.Depth));
        if (_flows.Water is WaterRules water)
        {
            if (kept.Standing is byte[] standing)
            {
                engine.PlaceWater.Restore(new PlaceWaterRestoreRequest(_place, Unpack(standing)));
            }
            else if (_flows.Fills.Count > 0)
            {
                engine.PlaceWater.Fill(new PlaceWaterFillRequest(_place, _flows.Fills.Select(box => new PlaceWaterBox(box.EngineMiddle(), box.EngineHalf())).ToArray()));
            }

            _look = new WaterLook(engine, water);
            engine.PlaceWater.Present(_place, _look.Surface, _look.Falls, _clearSlots);
            _spray = new WaterPresentation(engine, _place);
        }

        if (_flows.Smoke is SmokeRules smoke)
        {
            _before = engine.RendererSettings.Read().Requested;
            engine.RendererSettings.Set(_before.Value with { VolumetricFog = VolumetricFogQuality.High });
            engine.CameraView.SetVolumetricFog(new VolumetricFogRequest(0, Vector3.One, FogForward, 0, 0, FogReach, FogAmbient));
            engine.Smoke.SetPolicy(new SmokePolicyRequest(_place, (float)smoke.Settles));
            Vector3 smokeAlbedo = Linear(smoke.Color);
            engine.Smoke.Show(_place, FogRegion, new SmokeLook { Hides = (float)smoke.Hides, Albedo = smokeAlbedo });
            _drift = new SmokePresentation(engine, _place, new DriftLook { Colour = new Color(smokeAlbedo.X, smokeAlbedo.Y, smokeAlbedo.Z, 0.7f) });
            if (kept.Air is byte[] air)
            {
                // Half of it went every so many seconds that nobody was there, and its warmth with it.
                double alone = Math.Max(0, runner.State.Clock.ElapsedMs - kept.AirAtMs) / MillisecondsPerSecond;
                float left = (float)Math.Pow(0.5, alone / smoke.Settles);
                if (left >= LeastLeft)
                {
                    engine.Smoke.Puff(new SmokePuffsRequest(_place, UnpackAir(air, left)));
                }
                else
                {
                    kept.Air = null;
                }
            }
        }

        _burning = _flows.Fire?.Sound is FlowSound crackle ? new FlowNoise("fire", crackle, LoudFire) : null;
        _falling = _flows.Water?.Falls is FlowSound splash ? new FlowNoise("fall", splash, LoudFall) : null;
        _steaming = _flows.Fire?.SteamSound is FlowSound hiss ? new FlowNoise("steam", hiss, LoudSteam) : null;
        _fire = _flows.Fire is null ? null : new VoxelFire(engine, runner, Area, session, _place, resolution);
        _fire?.RestoreCovers(kept, _flows.FireCovers);
        RustyTales.Presentation.Spatial.EngineSpatialBackend.SetCrowdDangers(runner.VoxelSession(area), _place, _fire?.Burning);
        _state.Keep = Keep;
        runner.Flows = this;
        Step(0);
        _fire?.Relight(kept.Burning);
    }

    public string Area => _definition.QualifiedId;

    /// <summary>Once its rooms were read they are known, whatever is changed in them later.</summary>
    public bool Pending
    {
        get
        {
            if (_reading)
            {
                VoxelPlaceReadout rooms = _engine.VoxelPlace.Read(_place);
                _reading = rooms.Pending;
                VoxelAreaRenderer.Costs["rooms.read_ms"] = rooms.ReadMicroseconds / MicrosecondsPerMillisecond;
            }

            return _reading;
        }
    }

    /// <summary>The voxels it runs through.</summary>
    public SpatialSession Session { get; }

    /// <summary>The active <see cref="VoxelPlace"/> when water flows in this area, else null.</summary>
    public VoxelPlace? WaterPlace => _flows.Water is null ? null : _place;

    /// <summary>Updates the transparent/clear material slots so water behind glass draws its side surface.</summary>
    public void SetClearSlots(uint[] clearSlots)
    {
        if (_flows.Water is null || _look is null || clearSlots.AsSpan().SequenceEqual(_clearSlots))
        {
            return;
        }

        _clearSlots = [.. clearSlots];
        _engine.PlaceWater.Present(_place, _look.Surface, _look.Falls, _clearSlots);
    }

    /// <summary>Current Engine wind vector sent to <see cref="IVoxelPlaceService.SetWeather"/> (diagnostics &amp; tests).</summary>
    internal Vector3 CurrentWindForTests => _wind;

    /// <summary>Current supplemental Engine wind vector passed to <see cref="SmokePresentation.Update"/> (diagnostics &amp; tests).</summary>
    internal Vector3 CurrentDriftWindForTests => _driftWind;

    /// <summary>
    /// Goes on with what falls in the area (and any standalone cube-object Dynamics world), or null where nothing does:
    /// it floats in the water, and blasts throw it and break what stands.
    /// </summary>
    public void Follow(VoxelBreaks? breaks, DynamicsWorld? dynamicsWorld = null)
    {
        DynamicsWorld? effectiveWorld = breaks?.World ?? dynamicsWorld;
        if (_blasts is not null && _breaks == breaks && _dynamicsWorld == effectiveWorld)
        {
            return;
        }

        _breaks = breaks;
        _dynamicsWorld = effectiveWorld;
        if (breaks is not null)
        {
            breaks.Water = _flows.Water is null ? null : _place;
        }

        _blasts?.Dispose();
        _blasts = _flows.Blasts is BlastRules rules ? new VoxelBlasts(_engine, _runner, rules, _place, effectiveWorld, _matters.Table.Splinters) : null;
        _told = 0;
    }

    /// <summary>Registers eligible cube-object voxel bodies with Engine fire so fire can ignite and burn them.</summary>
    public void SetFireBodies(VoxelBodyReference[] bodies) => _fire?.SetBodies(bodies);

    internal VoxelBodyReference[] RegisteredFireBodiesForTests() => _fire?.RegisteredBodiesForTests() ?? [];

    internal double FireSteppedSecondsForTests => _fire?.SteppedSecondsForTests ?? 0.0;

    /// <summary>Whether it still runs what <paramref name="runner"/> plays: a load or a reset brings another state.</summary>
    public bool Runs(CampaignRunner runner, Definition area, SpatialSession session) =>
        _runner == runner && _definition == area && Session == session && _state == FlowsDomain.StateOf(runner.State.Domains);

    /// <summary>What is heard of it, and which share of its sound's volume each has.</summary>
    public IReadOnlyList<(FlowLoop Loop, float Loudness)> Heard { get; private set; } = [];

    /// <summary>Whether its rooms went, as they do when the party leaves the area: nothing in it can be asked or told any more.</summary>
    public bool Gone => !_ownRooms && _state.Keep is null;

    /// <summary>Hands over what began, changed or stopped since.</summary>
    public void Step(float seconds)
    {
        _state.Keep ??= Keep;
        _matters.Follow();
        if (_told != _matters.Count)
        {
            _told = _matters.Count;
            _matters.Table.Tell(_engine, _place, _fire?.Burning, _blasts?.Blast);
        }

        float rain = (float)AreaAtmosphereResolver.RainIn(_definition, _runner.State);
        (double we, double ws, double wu) = AreaAtmosphereResolver.WindIn(_definition, _runner.State);
        Vector3 wind = new((float)we, (float)wu, (float)ws);
        if ((_weatherSent && (rain != _rain || wind != _wind)) || (!_weatherSent && (rain != 0 || wind != Vector3.Zero)))
        {
            // A place that was never told of any weather is indoors all over.
            _rain = rain;
            _wind = wind;
            _weatherSent = true;
            _engine.VoxelPlace.SetWeather(_place, _wind, rain: _rain);
        }

        long now = _runner.State.Clock.ElapsedMs;
        _smoking.Match(_state.SmokeIn(_definition).Where(source => source.RunsAt(now)), source => source.Id,
            (source, id) => _engine.Smoke.SetSource(_place, new SmokeSource(id, source.Box.EngineMiddle(), source.Box.EngineHalf(), (float)source.Heat * WattsPerKilowatt, (float)source.Smoke, source.Heat > 0 ? Radiant : 0)),
            id => _engine.Smoke.RemoveSource(_place, id));
        _running.Match(_state.WaterIn(_definition).Where(source => source.RunsAt(now)), source => source.Id,
            (source, id) => _engine.PlaceWater.SetSource(_place, new PlaceWaterSource(id, source.Box.EngineMiddle(), source.Box.EngineHalf(), (float)source.Rate / LitresPerCubicMetre)),
            id => _engine.PlaceWater.RemoveSource(_place, id));
        AreaFlowState kept = _state.For(_definition);
        foreach (SmokeBurst puff in kept.Puffs)
        {
            _engine.Smoke.Puff(_place, new SmokePuff(puff.Box.EngineMiddle(), puff.Box.EngineHalf(), (float)puff.Smoke, (float)puff.Heat * JoulesPerKilojoule));
        }

        foreach (WaterPour pour in kept.Pours)
        {
            _engine.PlaceWater.Pour(_place, pour.Box.EngineMiddle(), pour.Box.EngineHalf(), (float)pour.Litres / LitresPerCubicMetre);
        }

        kept.Puffs.Clear();
        kept.Pours.Clear();
        if (_spray is not null)
        {
            _spray.Update(seconds);
            PlaceWaterReadout water = _engine.PlaceWater.Read(_place);
            VoxelAreaRenderer.Costs["water.m3"] = water.Volume;
            VoxelAreaRenderer.Costs["water.moving_cells"] = water.Moving;
            VoxelAreaRenderer.Costs["water.load"] = water.Load;
            VoxelAreaRenderer.Costs["water.surface_us"] = water.SurfaceMicroseconds;
        }

        if (_flows.Smoke is not null)
        {
            (double de, double ds, double du) = AreaAtmosphereResolver.SmokeDriftWindIn(_definition, _runner.State);
            _driftWind = new Vector3((float)de, (float)du, (float)ds);
            _drift?.Update(seconds, _driftWind);
            SmokeReadout smoke = _engine.Smoke.Read(_place);
            VoxelAreaRenderer.Costs["smoke.grams"] = smoke.Smoke;
            VoxelAreaRenderer.Costs["smoke.load"] = smoke.Load;
        }

        // What a charge lights is lit in the same step.
        _blasts?.Step(kept, _definition, seconds, WentOff);
        _fire?.Step(_state, _definition, seconds);
        _sinceListened += seconds;
        if (_sinceListened >= ListenSeconds)
        {
            _sinceListened = 0;
            Heard = Listen(now);
        }
    }

    private List<(FlowLoop Loop, float Loudness)> Listen(long now)
    {
        List<(FlowLoop Loop, float Loudness)> heard = [];
        foreach (FlowSource source in _state.SourcesIn(_definition).Where(source => source.RunsAt(now)))
        {
            Vector3 at = source.Box.EngineMiddle();
            if (source.Sound is FlowSound sound && (source is WaterEmitter || _flows.Water is null || !_engine.PlaceWater.Sample(_place, at).Wet))
            {
                heard.Add((new FlowLoop($"{source.GetType().Name}.{source.Id}", sound, at), 1));
            }
        }

        if (_burning is not null)
        {
            heard.AddRange(_burning.Gather(_fire!.Hearths, _eye.Position));
        }

        if (_falling is not null)
        {
            heard.AddRange(_falling.Gather(
                _engine.PlaceWater.ReadStreams(_place).ToArray().Where(stream => stream.Strikes).Select(stream => (stream.To, stream.Flow * WaterDensity * stream.Speed * stream.Speed / 2)),
                _eye.Position));
        }

        if (_steaming is not null && _fire is not null)
        {
            heard.AddRange(_steaming.Gather(
                _fire.Steaming().ToArray().Select(steam => (steam.Position, steam.Steam)),
                _eye.Position));
        }

        return heard;
    }

    /// <summary>Which doors stand shut now, by name, with the slab each fills and the slot of what it is of, 0 where nothing breaks it.</summary>
    public void ShutDoors(IEnumerable<(string Name, Vector3 Min, Vector3 Max, uint Slot)> doors) =>
        _shut.Match(doors.Select(door => (door.Name, new VoxelPlaceSolid(0, (door.Min + door.Max) / 2, Quaternion.Identity, (door.Max - door.Min) / 2, door.Slot))), door => door.Name,
            (door, id) => _engine.VoxelPlace.SetSolid(_place, door.Solid with { Id = id }),
            id => _engine.VoxelPlace.RemoveSolid(_place, id));

    /// <summary>The door that a blast broke as the solid <paramref name="id"/>.</summary>
    public string? DoorOf(ulong id) => _shut.NameOf(id);

    /// <summary>What the fire made of the voxels and of what fell since the last time.</summary>
    public ReadOnlyMemory<FireChange> Burnt(float seconds) => _fire?.Changes(seconds, _state.For(_definition)) ?? default;

    /// <summary>What blasts or hydrostatic water pressure broke since the last time.</summary>
    public ReadOnlyMemory<BlastBreak> Broken()
    {
        ReadOnlyMemory<BlastBreak> blastBreaks = _blasts?.Breaks() ?? default;
        ReadOnlyMemory<BlastBreak> waterBreaks = _flows.Water is null ? default : _engine.PlaceWater.ReadBreaks(_place);
        if (!waterBreaks.IsEmpty)
        {
            _matters.Table.Crack(_engine.Impacts, waterBreaks);
        }

        if (blastBreaks.IsEmpty)
        {
            return waterBreaks;
        }

        if (waterBreaks.IsEmpty)
        {
            return blastBreaks;
        }

        BlastBreak[] combined = new BlastBreak[blastBreaks.Length + waterBreaks.Length];
        blastBreaks.Span.CopyTo(combined);
        waterBreaks.Span.CopyTo(combined.AsSpan(blastBreaks.Length));
        return combined;
    }

    /// <summary>What blasts are drawn and break with, or null in an area without any.</summary>
    public VoxelBlasts? Blasts => _blasts;

    public AirAt Air(WorldPoint at)
    {
        if (_flows.Smoke is null)
        {
            return default;
        }

        SmokeSample sample = _engine.Smoke.Sample(_place, at.InEngine());
        return new AirAt(sample.Smoke, sample.Warmth);
    }

    WaterAt IAreaFlows.Water(WorldPoint at)
    {
        if (_flows.Water is null)
        {
            return default;
        }

        PlaceWaterSample sample = _engine.PlaceWater.Sample(_place, at.InEngine());
        return sample.Wet ? new WaterAt(sample.Depth, sample.Velocity.X, sample.Velocity.Z, sample.Velocity.Y) : default;
    }

    FireAt IAreaFlows.Fire(WorldPoint at) => _fire?.At(at) ?? default;

    public FlowSummary Summary()
    {
        if (Gone)
        {
            return FlowSummary.Empty;
        }

        int burningVoxels = 0;
        double burningKw = 0;
        FlowHearth[] hearths = [];
        if (_fire is not null)
        {
            (burningVoxels, burningKw, IReadOnlyList<(Vector3 At, float Watts)> liveHearths) = _fire.ReadSummary();
            hearths = [.. liveHearths.Select(h => new FlowHearth(h.At.X, h.At.Z, h.At.Y, h.Watts / WattsPerKilowatt))];
        }

        double smokeGrams = _flows.Smoke is null ? 0 : _engine.Smoke.Read(_place).Smoke;
        double waterM3 = 0;
        int waterMoving = 0;
        if (_flows.Water is not null)
        {
            PlaceWaterReadout water = _engine.PlaceWater.Read(_place);
            waterM3 = water.Volume;
            waterMoving = (int)water.Moving;
        }

        return new FlowSummary(burningVoxels, burningKw, smokeGrams, waterM3, waterMoving, hearths);
    }

    public IReadOnlyList<double?> Shock(WorldPoint from, double reach, IReadOnlyList<WorldPoint> feet)
    {
        VoxelPlaceShockResult shock = _engine.VoxelPlace.TraceShock(
            new VoxelPlaceShockRequest(_place, from.InEngine(), (float)reach, _matters.Table.Conducting) with { Points = feet.Select(EnginePlaces.InEngine).ToArray() });
        Spark(shock.Shocked.Span);
        return [.. shock.Points.ToArray().Select(point => point.Reached ? point.Distance : (double?)null)];
    }

    public double SeenThrough(WorldPoint from, WorldPoint to) =>
        _flows.Smoke is null ? 1 : _engine.Smoke.ReadAlong(new SmokeLineRequest(_place, from.InEngine(), to.InEngine())).Seen;

    public void Dispose()
    {
        // Leaving keeps the water and the fire as they are, unless a load has already brought another state.
        if (_state == FlowsDomain.StateOf(_runner.State.Domains))
        {
            _state.LetGo();
        }

        _state.Keep = null;
        if (_runner.Flows == this)
        {
            _runner.Flows = null;
        }

        if (_before is RendererSettingsRequest before)
        {
            _engine.RendererSettings.Set(_engine.RendererSettings.Read().Requested with { VolumetricFog = before.VolumetricFog });
        }

        RustyTales.Presentation.Spatial.EngineSpatialBackend.ClearCrowdDangers(_runner.VoxelSession(_definition));
        _drift?.Dispose();
        _spray?.Dispose();
        _blasts?.Dispose();
        _fire?.Dispose();
        _place.Dispose();
        _look?.Dispose();
    }

    /// <summary>Sparks where a current ran, over as much of it as is worth drawing.</summary>
    private void Spark(ReadOnlySpan<VoxelPlaceShocked> reached)
    {
        int every = 1 + (reached.Length / MostSparked);
        for (int i = 0; i < reached.Length; i += every)
        {
            _engine.Presentation.EmitParticles(ParticleEffects.Sparks(reached[i].At, Vector3.UnitY, ++_sparks, SparksEach, SparkSpeed));
        }
    }

    private void WentOff(BlastCharge charge, Vector3 at)
    {
        _breaks?.Wake(at, (float)charge.Event.Json.GetProperty("radius").GetDouble());
        if (charge.Lights > 0)
        {
            _fire?.Throw(at, (float)charge.Lights, charge.Seed);
        }
    }

    private void Keep()
    {
        if (_fire is not null)
        {
            _state.For(_definition).Burning = _fire.Alight();
        }

        if (_flows.Water is not null)
        {
            KeepWater();
        }

        // After the water, which waits until all is done that was asked of the rooms.
        if (_flows.Smoke is not null)
        {
            KeepAir();
        }
    }

    /// <summary>Leaves what a load brought as it is until the rooms were read and it has come in.</summary>
    private void KeepAir()
    {
        if (Pending)
        {
            return;
        }

        ReadOnlySpan<SmokeCell> cells = _engine.Smoke.ReadCells(_place).Span;
        byte[] packed = new byte[cells.Length * AreaFlowState.AirCell];
        int written = 0;
        for (int i = 0; i < cells.Length; i++)
        {
            if (cells[i].Smoke < LeastSmoke && MathF.Abs(cells[i].Warmth) < LeastWarmth)
            {
                continue;
            }

            Span<byte> at = packed.AsSpan(written, AreaFlowState.AirCell);
            BinaryPrimitives.WriteUInt32LittleEndian(at, (uint)i);
            BinaryPrimitives.WriteSingleLittleEndian(at[sizeof(uint)..], cells[i].Smoke * cells[i].Air);
            BinaryPrimitives.WriteSingleLittleEndian(at[(sizeof(uint) + sizeof(float))..], cells[i].Warmth * cells[i].Air * AirHeat);
            written += AreaFlowState.AirCell;
        }

        AreaFlowState kept = _state.For(_definition);
        kept.Air = written == 0 ? null : packed[..written];
        kept.AirAtMs = _runner.State.Clock.ElapsedMs;
    }

    /// <param name="left">How much of it there still is.</param>
    private SmokePuff[] UnpackAir(byte[] packed, float left)
    {
        VoxelPlaceReadout place = _engine.VoxelPlace.Read(_place);
        Vector3 corner = new Vector3(place.Min.X, place.Min.Y, place.Min.Z) / _resolution, half = new(place.CellSize / 2);
        SmokePuff[] puffs = new SmokePuff[packed.Length / AreaFlowState.AirCell];
        for (int i = 0; i < puffs.Length; i++)
        {
            ReadOnlySpan<byte> at = packed.AsSpan(i * AreaFlowState.AirCell, AreaFlowState.AirCell);
            uint cell = BinaryPrimitives.ReadUInt32LittleEndian(at);
            Vector3 cells = new(cell % place.CellsX, cell / place.CellsX % place.CellsY, cell / place.CellsX / place.CellsY);
            puffs[i] = new SmokePuff(
                corner + (cells * place.CellSize) + half,
                half,
                BinaryPrimitives.ReadSingleLittleEndian(at[sizeof(uint)..]) * left,
                BinaryPrimitives.ReadSingleLittleEndian(at[(sizeof(uint) + sizeof(float))..]) * left);
        }

        return puffs;
    }

    private void KeepWater()
    {
        ReadOnlySpan<PlaceWaterSaved> cells = _engine.PlaceWater.Save(_place).Span;
        byte[] packed = new byte[cells.Length * SavedCell];
        for (int i = 0; i < cells.Length; i++)
        {
            Span<byte> at = packed.AsSpan(i * SavedCell, SavedCell);
            BinaryPrimitives.WriteUInt32LittleEndian(at, cells[i].Cell);
            BinaryPrimitives.WriteUInt32LittleEndian(at[sizeof(uint)..], cells[i].Voxel);
            BinaryPrimitives.WriteDoubleLittleEndian(at[(2 * sizeof(uint))..], cells[i].Volume);
        }

        _state.For(_definition).Standing = packed;
    }

    private static PlaceWaterSaved[] Unpack(byte[] packed)
    {
        PlaceWaterSaved[] cells = new PlaceWaterSaved[packed.Length / SavedCell];
        for (int i = 0; i < cells.Length; i++)
        {
            ReadOnlySpan<byte> at = packed.AsSpan(i * SavedCell, SavedCell);
            cells[i] = new PlaceWaterSaved(
                BinaryPrimitives.ReadUInt32LittleEndian(at),
                BinaryPrimitives.ReadUInt32LittleEndian(at[sizeof(uint)..]),
                BinaryPrimitives.ReadDoubleLittleEndian(at[(2 * sizeof(uint))..]));
        }

        return cells;
    }

    private static Vector3 Linear(string color)
    {
        AreaMaterials.TryParseHexColor(color, out Vector3 srgb);
        return new Vector3(Channel(srgb.X), Channel(srgb.Y), Channel(srgb.Z));

        static float Channel(float value) => value <= 0.04045f ? value / 12.92f : MathF.Pow((value + 0.055f) / 1.055f, 2.4f);
    }

    /// <summary>The water's materials and the spray where it strikes.</summary>
    private sealed class WaterLook : IDisposable
    {
        private const float Roughness = 0.25f, Alpha = 0.5f, FallRoughness = 0.38f, FallAlpha = 0.55f;
        private const float RippleScale = 0.35f, FallRippleScale = 0.9f, Bends = 0.35f, DepthScale = 2f, FoamScale = 0.7f, RippleRepeat = 2f, Shoreline = 0.08f;
        private const float ShallowOver = 2.4f, FallOver = 1.5f;

        private readonly IEngineContext _engine;
        private readonly RenderResource _ripples;
        private readonly RenderResource _foam;

        public WaterLook(IEngineContext engine, WaterRules rules)
        {
            _engine = engine;
            _ripples = Picture("flows-ripples.png", WaterPictures.Ripples(), WaterPictures.Size, TextureColorSpace.Linear);
            _foam = Picture("flows-foam.png", WaterPictures.Foam(), WaterPictures.Size, TextureColorSpace.Linear);
            Vector3 deep = Linear(rules.Color) / ShallowOver;
            Color Of(Vector3 color) => new(Math.Min(1, color.X), Math.Min(1, color.Y), Math.Min(1, color.Z), 1);
            Vector3 through = Vector3.Normalize(deep + new Vector3(1e-3f)) * 0.5f + new Vector3(0.25f);
            Surface = Make(Roughness, Alpha, RippleScale, both: true, new MaterialWater(
                Of(deep * ShallowOver), Of(deep), DepthScale, Shoreline, FoamScale, new(0.03f, 0.02f), new(0.05f, 0.03f), new(-0.02f, 0.04f), RippleRepeat,
                _foam, _ripples, Of(through), (float)rules.Clear, Bends));

            // A fall is closed all round: drawn from both sides its back would show through its front.
            Falls = Make(FallRoughness, FallAlpha, FallRippleScale, both: false, new MaterialWater(
                Of(deep * ShallowOver * FallOver), Of(deep * ShallowOver), DepthScale, 0, 1, default, new(0, 0.9f), new(0, 0.6f), RippleRepeat,
                default, _ripples, Of(through), (float)rules.Clear, Bends));
        }

        public Material Surface { get; }

        public Material Falls { get; }

        public void Dispose()
        {
            Surface.Dispose();
            Falls.Dispose();
            _ripples.Dispose();
            _foam.Dispose();
        }

        private Material Make(float roughness, float alpha, float ripples, bool both, MaterialWater water) =>
            _engine.Graphics.CreateMaterial(new MaterialRequest(new Color(1, 1, 1, alpha), default(RenderResourceReference), roughness, new Color(1, 1, 1, 1), Vector3.Zero, 0, both, MaterialAlphaMode.Blend, 0) with
            {
                NormalMap = _ripples,
                NormalScale = ripples,
                Water = water,
            });

        private RenderResource Picture(string name, byte[] rgba, int size, TextureColorSpace space)
        {
            using ContentReference content = _engine.Content.AdmitReference(new ContentAdmissionRequest(name, EnvironmentalFx.EncodeRgbaPng(size, size, rgba), Array.Empty<ContentSourceFile>()));
            return _engine.Graphics.OpenResourceFromContent(new RenderResourceContentRequest(content, TextureFilter.Linear, TextureWrap.Repeat, space)).Handle;
        }
    }
}
