using System.Buffers.Binary;
using System.Diagnostics;
using System.Numerics;
using Rusty.Engine;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Flows;
using RustyTales.Sdk;

namespace RustyTales.Presentation.Scene;

/// <summary>
/// A voxel area's smoke and water, which the Engine moves through its rooms, open doors and holes. It hands over what
/// the area's <c>flows</c> and play say gives them, draws both, and tells the rules what is in the air and on the floor.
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

    /// <summary>Bytes a wet cell takes in a save: its number, its voxel's and its cubic metres.</summary>
    private const int SavedCell = sizeof(uint) + sizeof(uint) + sizeof(double);

    private readonly IEngineContext _engine;
    private readonly CampaignRunner _runner;
    private readonly Definition _definition;
    private readonly AreaFlows _flows;
    private readonly FlowState _state;
    private readonly VoxelPlace _place;
    private readonly WaterLook? _look;
    private readonly RendererSettingsRequest? _before;
    private readonly Dictionary<string, (SmokeEmitter Source, ulong Id)> _smoking = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (WaterEmitter Source, ulong Id)> _running = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (VoxelPlaceSolid Solid, ulong Id)> _shut = new(StringComparer.Ordinal);
    private ulong _nextId = 1;

    /// <param name="size">The area's voxels across, up from <paramref name="lowest"/> and deep.</param>
    public VoxelFlows(IEngineContext engine, CampaignRunner runner, Definition area, SpatialSession session, VoxelAddress lowest, (uint Width, uint Height, uint Depth) size)
    {
        (_engine, _runner, _definition, Session) = (engine, runner, area, session);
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
                engine.PlaceWater.Fill(new PlaceWaterFillRequest(_place, _flows.Fills.Select(box => new PlaceWaterBox(MiddleOf(box), HalfOf(box))).ToArray()));
            }

            _look = new WaterLook(engine, water);
            engine.PlaceWater.Present(_place, _look.Surface, _look.Falls);
        }

        if (_flows.Smoke is SmokeRules smoke)
        {
            _before = engine.RendererSettings.Read().Requested;
            engine.RendererSettings.Set(_before.Value with { VolumetricFog = VolumetricFogQuality.High });
            engine.CameraView.SetVolumetricFog(new VolumetricFogRequest(0, Vector3.One, FogForward, 0, 0, FogReach, FogAmbient));
            engine.Smoke.SetPolicy(new SmokePolicyRequest(_place, (float)smoke.Settles));
            engine.Smoke.Show(_place, FogRegion, new SmokeLook { Hides = (float)smoke.Hides, Albedo = Linear(smoke.Color) });
        }

        _state.KeepStanding = KeepStanding;
        runner.Flows = this;
        Step();
    }

    public string Area => _definition.QualifiedId;

    /// <summary>The voxels it runs through.</summary>
    public SpatialSession Session { get; }

    /// <summary>What rubble floats in, or null where no water comes.</summary>
    public VoxelPlace? Water => _flows.Water is null ? null : _place;

    /// <summary>Whether it still runs what <paramref name="runner"/> plays: a load or a reset brings another state.</summary>
    public bool Runs(CampaignRunner runner, Definition area, SpatialSession session) =>
        _runner == runner && _definition == area && Session == session && _state == FlowsDomain.StateOf(runner.State.Domains);

    /// <summary>Hands over what began, changed or stopped since.</summary>
    public void Step()
    {
        long now = _runner.State.Clock.ElapsedMs;
        Match(_smoking, _state.SmokeIn(_definition).Where(source => source.RunsAt(now)), source => source.Id,
            (source, id) => _engine.Smoke.SetSource(_place, new SmokeSource(id, MiddleOf(source.Box), HalfOf(source.Box), (float)source.Heat * WattsPerKilowatt, (float)source.Smoke, source.Heat > 0 ? Radiant : 0)),
            id => _engine.Smoke.RemoveSource(_place, id));
        Match(_running, _state.WaterIn(_definition).Where(source => source.RunsAt(now)), source => source.Id,
            (source, id) => _engine.PlaceWater.SetSource(_place, new PlaceWaterSource(id, MiddleOf(source.Box), HalfOf(source.Box), (float)source.Rate / LitresPerCubicMetre)),
            id => _engine.PlaceWater.RemoveSource(_place, id));
        AreaFlowState kept = _state.For(_definition);
        foreach (SmokeBurst puff in kept.Puffs)
        {
            _engine.Smoke.Puff(_place, new SmokePuff(MiddleOf(puff.Box), HalfOf(puff.Box), (float)puff.Smoke, (float)puff.Heat * JoulesPerKilojoule));
        }

        foreach (WaterPour pour in kept.Pours)
        {
            _engine.PlaceWater.Pour(_place, MiddleOf(pour.Box), HalfOf(pour.Box), (float)pour.Litres / LitresPerCubicMetre);
        }

        kept.Puffs.Clear();
        kept.Pours.Clear();
        if (_look is not null)
        {
            _look.Spray(_place, now);
            PlaceWaterReadout water = _engine.PlaceWater.Read(_place);
            VoxelAreaRenderer.Costs["water.m3"] = water.Volume;
            VoxelAreaRenderer.Costs["water.moving_cells"] = water.Moving;
            VoxelAreaRenderer.Costs["water.load"] = water.Load;
            VoxelAreaRenderer.Costs["water.surface_us"] = water.SurfaceMicroseconds;
        }

        if (_flows.Smoke is not null)
        {
            SmokeReadout smoke = _engine.Smoke.Read(_place);
            VoxelAreaRenderer.Costs["smoke.grams"] = smoke.Smoke;
            VoxelAreaRenderer.Costs["smoke.load"] = smoke.Load;
        }
    }

    /// <summary>Which doors stand shut now, by name, with the slab each fills.</summary>
    public void ShutDoors(IEnumerable<(string Name, Vector3 Min, Vector3 Max)> doors) =>
        Match(_shut, doors.Select(door => (door.Name, Solid: new VoxelPlaceSolid(0, (door.Min + door.Max) / 2, Quaternion.Identity, (door.Max - door.Min) / 2, 0))), door => door.Name,
            (door, id) => _engine.VoxelPlace.SetSolid(_place, door.Solid with { Id = id }),
            id => _engine.VoxelPlace.RemoveSolid(_place, id),
            door => door.Solid);

    public AirAt Air(WorldPoint at)
    {
        if (_flows.Smoke is null)
        {
            return default;
        }

        SmokeSample sample = _engine.Smoke.Sample(_place, EnginePoint(at));
        return new AirAt(sample.Smoke, sample.Warmth);
    }

    WaterAt IAreaFlows.Water(WorldPoint at)
    {
        if (_flows.Water is null)
        {
            return default;
        }

        PlaceWaterSample sample = _engine.PlaceWater.Sample(_place, EnginePoint(at));
        return sample.Wet ? new WaterAt(sample.Depth, sample.Velocity.X, sample.Velocity.Z, sample.Velocity.Y) : default;
    }

    public double SeenThrough(WorldPoint from, WorldPoint to) =>
        _flows.Smoke is null ? 1 : _engine.Smoke.ReadAlong(new SmokeLineRequest(_place, EnginePoint(from), EnginePoint(to))).Seen;

    public void Dispose()
    {
        // Leaving keeps the water as it stands, unless a load has already brought another state.
        if (_state == FlowsDomain.StateOf(_runner.State.Domains))
        {
            KeepStanding();
        }

        _state.KeepStanding = null;
        if (_runner.Flows == this)
        {
            _runner.Flows = null;
        }

        if (_before is RendererSettingsRequest before)
        {
            _engine.RendererSettings.Set(_engine.RendererSettings.Read().Requested with { VolumetricFog = before.VolumetricFog });
        }

        _place.Dispose();
        _look?.Dispose();
    }

    private void KeepStanding()
    {
        if (_flows.Water is null)
        {
            return;
        }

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

    private void Match<T>(Dictionary<string, (T Value, ulong Id)> has, IEnumerable<T> wanted, Func<T, string> nameOf, Action<T, ulong> set, Action<ulong> remove) =>
        Match(has, wanted, nameOf, set, remove, value => value);

    /// <summary>Makes what the Engine has the same as what is wanted, touching only what differs.</summary>
    private void Match<T, TKept>(Dictionary<string, (TKept Value, ulong Id)> has, IEnumerable<T> wanted, Func<T, string> nameOf, Action<T, ulong> set, Action<ulong> remove, Func<T, TKept> keep)
    {
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (T value in wanted)
        {
            string name = nameOf(value);
            TKept kept = keep(value);
            seen.Add(name);
            bool known = has.TryGetValue(name, out (TKept Value, ulong Id) was);
            if (known && EqualityComparer<TKept>.Default.Equals(was.Value, kept))
            {
                continue;
            }

            ulong id = known ? was.Id : _nextId++;
            set(value, id);
            has[name] = (kept, id);
        }

        if (seen.Count == has.Count)
        {
            return;
        }

        foreach (string gone in has.Keys.Where(name => !seen.Contains(name)).ToList())
        {
            remove(has[gone].Id);
            has.Remove(gone);
        }
    }

    private static Vector3 EnginePoint(WorldPoint at) => new((float)at.X, (float)at.Z, (float)at.Y);

    private static Vector3 MiddleOf(FlowBox box) => new((float)box.X, (float)box.Z, (float)box.Y);

    private static Vector3 HalfOf(FlowBox box) => new((float)box.Width / 2, (float)box.Height / 2, (float)box.Depth / 2);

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

        private const long SprayEveryMs = 66;
        private const float LeastFlow = 0.01f, DropsPerFlow = 14f, MostDrops = 9f, Bounce = 0.22f, SprayLife = 0.7f, DropSmall = 0.05f, DropGrown = 0.34f, OverFloor = 0.05f, DropFall = -4f;
        private static readonly Color Drops = new(0.75f, 0.85f, 0.88f, 0.4f);

        private readonly IEngineContext _engine;
        private readonly RenderResource _ripples;
        private readonly RenderResource _foam;
        private readonly RenderResource _drop;
        private long _sprayed;
        private ulong _seed;

        public WaterLook(IEngineContext engine, WaterRules rules)
        {
            _engine = engine;
            _ripples = Picture("flows-ripples.png", WaterPictures.Ripples(), WaterPictures.Size, TextureColorSpace.Linear);
            _foam = Picture("flows-foam.png", WaterPictures.Foam(), WaterPictures.Size, TextureColorSpace.Linear);
            _drop = Picture("flows-drop.png", WaterPictures.Drop(), WaterPictures.DropSize, TextureColorSpace.Srgb);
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

        /// <summary>Drops where falling water strikes, as many as there is of it and as fast as it comes.</summary>
        public void Spray(VoxelPlace place, long nowMs)
        {
            if (nowMs - _sprayed < SprayEveryMs)
            {
                return;
            }

            _sprayed = nowMs;
            foreach (PlaceWaterStream stream in _engine.PlaceWater.ReadStreams(place).Span)
            {
                if (!stream.Strikes || stream.Flow < LeastFlow)
                {
                    continue;
                }

                uint drops = (uint)Math.Clamp(1 + (stream.Flow * DropsPerFlow), 1, MostDrops);
                float up = stream.Speed * Bounce;
                _engine.Presentation.EmitParticles(new PresentationParticleDescriptor
                {
                    SignalId = "tales.flows.spray",
                    Visible = true,
                    Anchor = new() { Kind = PresentationAnchorKind.World, Position = stream.To + new Vector3(0, OverFloor, 0) },
                    Visual = PresentationParticleVisual.Billboard,
                    Sprite = _drop,
                    SpriteFrameCount = 1,
                    SizeMode = PresentationParticleSizeMode.World,
                    BurstCount = drops,
                    MaxParticles = drops,
                    LifetimeMinSeconds = SprayLife / 2,
                    LifetimeMaxSeconds = SprayLife,
                    VelocityMin = new(-up, up / 2, -up),
                    VelocityMax = new(up, up * 1.5f, up),
                    Acceleration = new(0, DropFall, 0),
                    SoftnessMetres = DropGrown / 2,
                    Lit = true,
                    Seed = _seed++,
                    SizeCurve = new PresentationParticleScalarKey[] { new(0, DropSmall), new(1, DropGrown) },
                    ColorCurve = new PresentationParticleColorKey[] { new(0, Drops), new(1, Drops with { A = 0 }) },
                });
            }
        }

        public void Dispose()
        {
            Surface.Dispose();
            Falls.Dispose();
            _ripples.Dispose();
            _foam.Dispose();
            _drop.Dispose();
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
