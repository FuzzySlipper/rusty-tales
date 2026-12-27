using System.Numerics;
using Rusty.Engine;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Modules;

namespace RustyTales.Presentation.Scene;

/// <summary>
/// Small-cube 3D furniture and breakable objects (<c>.cubeobject</c> assets placed via
/// <c>area.voxels.objects</c> or spawned at runtime via <c>spawn_voxel_object</c>) in a voxel area (#12802).
/// Each object is built from its packed <c>.cubeobject</c> bytes in the module bundle, mapped to the area's
/// <c>surface_set</c> (with optional per-placement <c>materials</c> remap), drawn in the area's
/// <see cref="VoxelBodyPresentation"/> (or that look with the asset's <c>pictures</c> laid on it), simulated in <see cref="DynamicsWorld"/> (asleep until touched/hit
/// unless <c>loose</c>), broken by shots, blasts, fire, and knocks with Engine <see cref="VoxelDebris"/>,
/// and persisted across saves and area transitions.
/// </summary>
internal sealed class VoxelCubeObjects : IDisposable
{
    private const float StepSeconds = 1f / 60f;
    private const float MostSecondsAtOnce = 0.1f;
    private const float Gravity = -14f;
    private const uint SmallestPiece = 27;
    private const float WaterDensity = 1000f;
    private const float BuoyancyCheckSeconds = 0.1f;
    private const float FloatsAt = 0.35f;

    private readonly IEngineContext _engine;
    private readonly SpatialSession _session;
    private readonly SceneArt _art;
    private readonly IdBlock _lightIds;
    private readonly AreaVoxels _voxels;
    private readonly Definition _surfaceSet;
    private readonly Func<VoxelBlock, uint> _slotOf;
    private readonly Func<uint, string> _nameOf;
    private readonly VoxelMatters _matters;
    private readonly DynamicsWorld _world;
    private readonly bool _ownsWorld;
    private readonly List<LiveObject> _objects = [];
    private readonly Dictionary<string, CubeObjectData?> _modelCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CubeObjectPictures?> _pictures = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PicturedLook> _picturedLooks = new(StringComparer.Ordinal);
    private readonly List<DynamicsAction> _pendingActions = [];
    private VoxelBodyPresentation? _look;
    private VoxelBodyPresentationCreateRequest _lookRequest;
    private VoxelPlace? _water;
    private VoxelPlace? _boundWater;
    private float _sinceBuoyancyCheck;
    private bool _collisionBound;
    private float _owed;
    private ulong _nextLightOffset;

    /// <summary>The area's look with one asset's pictures laid on the slots a placement gives its surfaces, shared by all objects that have both.</summary>
    private sealed class PicturedLook(CubeObjectPictures pictures, uint[] surfaceSlots)
    {
        public CubeObjectPictures Pictures { get; } = pictures;

        public uint[] SurfaceSlots { get; } = surfaceSlots;

        public VoxelBodyPresentation? Presentation { get; set; }
    }

    private sealed class LivePart(
        uint partIndex,
        VoxelBody body,
        DynamicsBody dynamics,
        int initialSolid,
        float density,
        Vector3 initialPos,
        Quaternion initialRot,
        bool isExtraShard = false)
    {
        public uint PartIndex { get; } = partIndex;

        public VoxelBody Body { get; } = body;

        public DynamicsBody Dynamics { get; } = dynamics;

        public int InitialSolid { get; } = initialSolid;

        public float Density { get; set; } = density;

        public Vector3 InitialPos { get; } = initialPos;

        public Quaternion InitialRot { get; } = initialRot;

        public bool IsExtraShard { get; } = isExtraShard;

        public bool Modified { get; set; }
    }

    private sealed class LiveLamp(CubeObjectLampData spec, ulong lightId, Light light, LightDescriptor descriptor, LivePart part, float scale)
    {
        public CubeObjectLampData Spec { get; } = spec;

        public ulong LightId { get; } = lightId;

        public Light Light { get; } = light;

        public LightDescriptor Descriptor { get; set; } = descriptor;

        public LivePart Part { get; } = part;

        public float Scale { get; } = scale;

        public bool Lit { get; set; } = true;
    }

    private sealed class LiveObject(
        string id,
        string assetId,
        int? authoredIndex,
        string sourceList,
        bool tellsBreak,
        bool loose,
        bool breakable,
        bool dynamic,
        double cellSize,
        int initialSolid,
        PicturedLook? pictured,
        List<LivePart> parts,
        List<LiveLamp> lamps)
    {
        public string Id { get; } = id;

        public string AssetId { get; } = assetId;

        public int? AuthoredIndex { get; } = authoredIndex;

        public string SourceList { get; } = sourceList;

        public bool TellsBreak { get; } = tellsBreak;

        public bool Loose { get; } = loose;

        public bool Breakable { get; } = breakable;

        public bool Dynamic { get; } = dynamic;

        public double CellSize { get; } = cellSize;

        public int InitialSolid { get; } = initialSolid;

        public PicturedLook? Pictured { get; } = pictured;

        public List<LivePart> Parts { get; } = parts;

        public List<LiveLamp> Lamps { get; } = lamps;

        public bool BrokenReported { get; set; }
    }

    public VoxelCubeObjects(
        IEngineContext engine,
        SpatialSession session,
        DynamicsWorld? sharedWorld,
        SceneArt art,
        IdBlock lightIds,
        AreaVoxels voxels,
        Definition surfaceSet,
        Func<VoxelBlock, uint> slotOf,
        Func<uint, string> nameOf,
        VoxelMatters matters)
    {
        _engine = engine;
        _session = session;
        _art = art;
        _lightIds = lightIds;
        _voxels = voxels;
        _surfaceSet = surfaceSet;
        _slotOf = slotOf;
        _nameOf = nameOf;
        _matters = matters;
        _ownsWorld = sharedWorld is null;
        _world = sharedWorld ?? engine.Dynamics.CreateWorld(new DynamicsWorldConfig(new Vector3(0, Gravity, 0)));
    }

    /// <summary>Number of live cube objects currently placed in this area.</summary>
    public int Count => _objects.Count;

    /// <summary>Total number of live voxel bodies belonging to placed cube objects.</summary>
    public int BodyCount => _objects.Sum(o => o.Parts.Count);

    /// <summary>Looks with pictures laid on them that placed cube objects are drawn in.</summary>
    public int PicturedLookCount => _picturedLooks.Values.Count(look => look.Presentation is not null);

    /// <summary>Active cube-object lamps currently lit.</summary>
    public int LitLampCount => _objects.Sum(o => o.Lamps.Count(l => l.Lit));

    /// <summary>The Dynamics world cube objects live in (shared with <see cref="VoxelBreaks.World"/> when breakable, else owned).</summary>
    public DynamicsWorld World => _world;

    /// <summary>Active voxel place water for buoyancy and wake-on-flood, or null when the area has no flows.water.</summary>
    public VoxelPlace? Water
    {
        get => _water;
        set => _water = value;
    }

    /// <summary>Drains queued physics actions when sharing <see cref="VoxelBreaks.World"/> so they run on the shared step.</summary>
    public IReadOnlyList<DynamicsAction> TakePendingActions()
    {
        if (_pendingActions.Count == 0)
        {
            return [];
        }

        DynamicsAction[] copy = _pendingActions.ToArray();
        _pendingActions.Clear();
        return copy;
    }

    /// <summary>Wakes and applies a directional impulse to overlapping cube-object bodies within <paramref name="radius"/> of <paramref name="engineAt"/>.</summary>
    public int Push(Vector3 engineAt, float radius, Vector3 engineImpulse)
    {
        if (_objects.Count == 0 || radius <= 0 || engineImpulse.LengthSquared() < 1e-8f)
        {
            return 0;
        }

        int pushed = 0;
        foreach (LiveObject obj in _objects)
        {
            foreach (LivePart part in obj.Parts)
            {
                VoxelBodyReadout read = _engine.VoxelBodies.Read(part.Body);
                if (!read.State.Present)
                {
                    continue;
                }

                DynamicsReadout dyn = _engine.Dynamics.Read(new DynamicsReadRequest(part.Dynamics));
                Vector3 size = new Vector3(read.Size.X, read.Size.Y, read.Size.Z) * (float)read.CellSize;
                Vector3 center = dyn.Transform.Translation + Vector3.Transform(size * 0.5f, dyn.Transform.Rotation);
                float bodyRadius = size.Length() * 0.5f;
                float dist = Vector3.Distance(engineAt, center);
                if (dist > radius + bodyRadius)
                {
                    continue;
                }

                float falloff = radius > 1e-4f ? Math.Clamp(1f - (Math.Max(0f, dist - bodyRadius) / radius), 0.25f, 1f) : 1f;
                Vector3 scaled = engineImpulse * falloff;
                Vector3 lever = engineAt - center;
                float leverLen = lever.Length();
                if (leverLen > bodyRadius && leverLen > 1e-4f)
                {
                    lever *= bodyRadius / leverLen;
                }

                Vector3 torque = Vector3.Cross(lever, scaled) * 0.35f;
                _pendingActions.Add(new DynamicsAction(part.Dynamics, Vector3.Zero, Vector3.Zero, scaled, torque, Wake: true));
                pushed++;
            }
        }

        return pushed;
    }

    /// <summary>Gently pushes loose cube-object bodies that overlap a moving continuous walker.</summary>
    public void PushByWalker(Vector3 engineFeet, Vector3 engineMoveDelta, float walkerRadius, float walkerHeight)
    {
        if (_objects.Count == 0)
        {
            return;
        }

        Vector3 horizMove = new(engineMoveDelta.X, 0f, engineMoveDelta.Z);
        float moveLen = horizMove.Length();
        if (moveLen < 1e-4f)
        {
            return;
        }

        Vector3 dir = horizMove / moveLen;
        float pushStrength = Math.Clamp(moveLen * 35f, 1.5f, 12f);
        float walkerTop = engineFeet.Y + walkerHeight;
        foreach (LiveObject obj in _objects)
        {
            if (!obj.Loose)
            {
                continue;
            }

            foreach (LivePart part in obj.Parts)
            {
                VoxelBodyReadout read = _engine.VoxelBodies.Read(part.Body);
                if (!read.State.Present)
                {
                    continue;
                }

                DynamicsReadout dyn = _engine.Dynamics.Read(new DynamicsReadRequest(part.Dynamics));
                Vector3 size = new Vector3(read.Size.X, read.Size.Y, read.Size.Z) * (float)read.CellSize;
                Vector3 center = dyn.Transform.Translation + Vector3.Transform(size * 0.5f, dyn.Transform.Rotation);
                float halfY = size.Y * 0.5f;
                if (center.Y + halfY < engineFeet.Y - 0.05f || center.Y - halfY > walkerTop)
                {
                    continue;
                }

                float horizRadius = MathF.Max(size.X, size.Z) * 0.5f;
                Vector2 diff = new(center.X - engineFeet.X, center.Z - engineFeet.Z);
                float reach = walkerRadius + horizRadius + 0.08f;
                float diffLenSq = diff.LengthSquared();
                if (diffLenSq > reach * reach)
                {
                    continue;
                }

                // Skip separating contacts (walking away from the object) so backing away never shoves it or produces NaN (#12995).
                Vector2 dir2 = new(dir.X, dir.Z);
                if (diffLenSq > 1e-6f && Vector2.Dot(dir2, diff) <= 0f)
                {
                    continue;
                }

                Vector3 combined = diffLenSq > 1e-6f
                    ? dir + (new Vector3(diff.X, 0f, diff.Y) / MathF.Sqrt(diffLenSq))
                    : dir;
                Vector3 pushDir = combined.LengthSquared() > 1e-6f ? Vector3.Normalize(combined) : dir;
                Vector3 impulse = (pushDir * pushStrength) + new Vector3(0f, pushStrength * 0.08f, 0f);
                _pendingActions.Add(new DynamicsAction(part.Dynamics, Vector3.Zero, Vector3.Zero, impulse, Vector3.Zero, Wake: true));
            }
        }
    }

    /// <summary>True when <paramref name="body"/> belongs to any live cube object (breakable or protected).</summary>
    public bool OwnsBody(VoxelBodyReference body) => body.Value != 0 && FindPart(body) is not null;

    /// <summary>True when <paramref name="body"/> belongs to a live cube object whose <c>breakable</c> flag is true.</summary>
    public bool OwnsBreakableBody(VoxelBodyReference body) =>
        body.Value != 0 && FindPart(body) is (LiveObject obj, _) && obj.Breakable;

    /// <summary>All live voxel bodies belonging to breakable cube objects, for registering with Engine fire.</summary>
    public VoxelBodyReference[] BurnableBodies()
    {
        List<VoxelBodyReference> bodies = [];
        foreach (LiveObject obj in _objects)
        {
            if (!obj.Breakable)
            {
                continue;
            }

            foreach (LivePart part in obj.Parts)
            {
                bodies.Add(part.Body);
            }
        }

        return [.. bodies];
    }

    internal (Vector3 Position, Vector3 LinearVelocity, bool Sleeping, int SolidCount)? InspectForTests(string objectId)
    {
        LiveObject? obj = _objects.FirstOrDefault(o => string.Equals(o.Id, objectId, StringComparison.Ordinal));
        if (obj is null || obj.Parts.Count == 0)
        {
            return null;
        }

        int solid = 0;
        foreach (LivePart part in obj.Parts)
        {
            VoxelBodyReadout read = _engine.VoxelBodies.Read(part.Body);
            if (read.State.Present)
            {
                solid += (int)read.State.SolidCount;
            }
        }

        DynamicsReadout dyn = _engine.Dynamics.Read(new DynamicsReadRequest(obj.Parts[0].Dynamics));
        return (dyn.Transform.Translation, dyn.LinearVelocity, dyn.Sleeping, solid);
    }

    internal VoxelBodyReference[] BodiesForTests(string objectId)
    {
        LiveObject? obj = _objects.FirstOrDefault(o => string.Equals(o.Id, objectId, StringComparison.Ordinal));
        return obj is null ? [] : [.. obj.Parts.Select(p => (VoxelBodyReference)p.Body)];
    }

    /// <summary>Marks world collision as dirty so the next physics step rebinds it when owning the dynamics world.</summary>
    public void SceneChanged() => _collisionBound = false;

    /// <summary>Binds owned world collision during area load and runs one empty broadphase step before bodies are added (#12877).</summary>
    public void WarmCollision()
    {
        if (!_ownsWorld || _collisionBound)
        {
            return;
        }

        _engine.Dynamics.BindWorldCollision(new DynamicsWorldCollisionBindingRequest(_world, _session));
        _collisionBound = true;
        if (_objects.Count == 0)
        {
            _engine.Dynamics.Step(new DynamicsStepRequest(_world, StepSeconds, 1, ReadOnlyMemory<DynamicsAction>.Empty));
        }
    }

    /// <summary>Draws all live cube object bodies in <paramref name="look"/>, made or last updated with <paramref name="request"/>.</summary>
    public void Show(VoxelBodyPresentation look, VoxelBodyPresentationCreateRequest request)
    {
        if (!_lookRequest.Equals(request))
        {
            _lookRequest = request;
            foreach (PicturedLook pictured in _picturedLooks.Values)
            {
                if (pictured.Presentation is VoxelBodyPresentation presentation)
                {
                    _engine.VoxelBodies.UpdatePresentation(new VoxelBodyPresentationUpdateRequest(presentation, pictured.Pictures.On(request, pictured.SurfaceSlots)));
                }
            }
        }

        if (ReferenceEquals(_look, look))
        {
            return;
        }

        _look = look;
        foreach (LiveObject obj in _objects)
        {
            foreach (LivePart part in obj.Parts)
            {
                ShowBody(part.Body, obj.Pictured);
            }
        }
    }

    /// <summary>Synchronizes authored <c>area.voxels.objects</c> and runtime-spawned/removed objects with the area state.</summary>
    public void Sync(RuleSet rules, ModuleSet set, CampaignRunner runner, Definition area, bool initialLoad)
    {
        FeatureState features = runner.State.Features;
        string areaId = area.QualifiedId;
        HashSet<string>? removed = features.RemovedVoxelObjects.GetValueOrDefault(areaId);
        List<DynamicVoxelObject>? dynamicList = features.DynamicVoxelObjects.GetValueOrDefault(areaId);
        Dictionary<string, SavedVoxelObject> savedById = initialLoad
            ? (features.SavedVoxelObjects.GetValueOrDefault(areaId) ?? []).ToDictionary(s => s.Id, StringComparer.Ordinal)
            : [];

        HashSet<string> wanted = new(StringComparer.Ordinal);
        foreach (VoxelPlacedObject obj in _voxels.Objects)
        {
            if (removed?.Contains(obj.Id) == true)
            {
                continue;
            }

            wanted.Add(obj.Id);
            if (_objects.Any(existing => string.Equals(existing.Id, obj.Id, StringComparison.Ordinal)))
            {
                continue;
            }

            (double x, double y, double z) pos = obj.Pos is { } p
                ? (p.X + obj.Offset.X, p.Y + obj.Offset.Y, p.Z + obj.Offset.Z)
                : (obj.CellX!.Value + 0.5 + obj.Offset.X, obj.CellY!.Value + 0.5 + obj.Offset.Y, _voxels.GroundAt((float)(obj.CellX.Value + 0.5 + obj.Offset.X), (float)(obj.CellY.Value + 0.5 + obj.Offset.Y)) + obj.Offset.Z);
            PlaceObject(
                rules,
                set,
                obj.Id,
                obj.AssetId,
                obj.Index,
                obj.SourceList,
                obj.TellsBreak,
                pos,
                obj.YawDegrees,
                obj.Scale,
                obj.Loose,
                obj.Breakable,
                dynamic: false,
                obj.Materials,
                savedById.GetValueOrDefault(obj.Id),
                features.BrokenProps.Contains(BoardObjects.KeyOf(areaId, obj.Id)));
        }

        if (dynamicList is not null)
        {
            foreach (DynamicVoxelObject obj in dynamicList)
            {
                wanted.Add(obj.Id);
                if (_objects.Any(existing => string.Equals(existing.Id, obj.Id, StringComparison.Ordinal)))
                {
                    continue;
                }

                PlaceObject(
                    rules,
                    set,
                    obj.Id,
                    obj.AssetId,
                    authoredIndex: null,
                    sourceList: "objects",
                    tellsBreak: false,
                    obj.Pos,
                    obj.YawDegrees,
                    obj.Scale,
                    obj.Loose,
                    obj.Breakable,
                    dynamic: true,
                    obj.Materials,
                    savedById.GetValueOrDefault(obj.Id),
                    alreadyBroken: false);
            }
        }

        for (int i = _objects.Count - 1; i >= 0; i--)
        {
            if (!wanted.Contains(_objects[i].Id))
            {
                DisposeObject(_objects[i]);
                _objects.RemoveAt(i);
            }
        }
    }

    /// <summary>Cuts/carves breakable cube objects overlapping any of <paramref name="cuts"/>.</summary>
    public bool Hit(IReadOnlyList<VoxelCarve> cuts, CampaignRunner runner, Definition area)
    {
        if (cuts.Count == 0 || _objects.Count == 0)
        {
            return false;
        }

        bool changed = false;
        foreach (VoxelCarve cut in cuts)
        {
            Vector3 at = new((float)cut.X, (float)cut.Z, (float)cut.Y);
            float radius = (float)cut.Radius;
            foreach (LiveObject obj in _objects)
            {
                if (!obj.Breakable)
                {
                    continue;
                }

                foreach (LivePart part in obj.Parts.ToArray())
                {
                    VoxelBodyEditResult result = _engine.VoxelBodies.Edit(new VoxelBodyEditRequest(part.Body, VoxelBodyBrush.Sphere(at, radius)) with
                    {
                        RubbleBelow = SmallestPiece,
                        Debris = new VoxelDebris(VoxelBreaks.MostDebris),
                        DebrisMatters = _matters.Table.Debris,
                    });
                    if (result.Changed)
                    {
                        ApplyEditResult(obj, part, result);
                        changed = true;
                    }
                }
            }
        }

        if (changed)
        {
            CheckBroken(runner, area);
        }

        return changed;
    }

    /// <summary>Applies filtered blast breaks and fire changes to breakable cube object bodies in a single pass with Engine voxel debris.</summary>
    public bool ApplyBodyDamage(
        ReadOnlyMemory<BlastBreak> breaks,
        ReadOnlyMemory<FireChange> fireChanges,
        CampaignRunner runner,
        Definition area)
    {
        if ((breaks.IsEmpty && fireChanges.IsEmpty) || _objects.Count == 0)
        {
            return false;
        }

        BlastBreak[] ownedBreaks = breaks.IsEmpty
            ? []
            : [.. breaks.ToArray().Where(b => b.Kind == BlastBreakKind.Body && OwnsBreakableBody(new VoxelBodyReference(b.Id)))];
        FireChange[] ownedFire = fireChanges.IsEmpty
            ? []
            : [.. fireChanges.ToArray().Where(c => OwnsBreakableBody(c.Body))];
        if (ownedBreaks.Length == 0 && ownedFire.Length == 0)
        {
            return false;
        }

        bool changed = false;
        new ReadOnlyMemory<BlastBreak>(ownedBreaks).BreakBodies(
            _engine.VoxelBodies,
            new ReadOnlyMemory<FireChange>(ownedFire),
            result =>
            {
                if (result.Changed && FindPart(result.Body) is (LiveObject obj, LivePart part) && obj.Breakable)
                {
                    ApplyEditResult(obj, part, result);
                    changed = true;
                }
            },
            SmallestPiece,
            debris: new VoxelDebris(VoxelBreaks.MostDebris),
            debrisMatters: _matters.Table.Debris);
        if (changed)
        {
            CheckBroken(runner, area);
        }

        return changed;
    }

    /// <summary>Applies fire changes to breakable cube object bodies with Engine voxel debris.</summary>
    public bool Burn(ReadOnlyMemory<FireChange> changes, CampaignRunner runner, Definition area) =>
        ApplyBodyDamage(ReadOnlyMemory<BlastBreak>.Empty, changes, runner, area);

    /// <summary>Applies blast breaks to breakable cube object bodies with Engine voxel debris.</summary>
    public bool Break(ReadOnlyMemory<BlastBreak> breaks, CampaignRunner runner, Definition area) =>
        ApplyBodyDamage(breaks, ReadOnlyMemory<FireChange>.Empty, runner, area);

    /// <summary>Advances standalone physics (when not sharing <see cref="VoxelBreaks.World"/>), checks water buoyancy wake-on-flood, updates lamps, and reports newly broken objects.</summary>
    public void Step(float seconds, CampaignRunner runner, Definition area)
    {
        if (_objects.Count == 0)
        {
            return;
        }

        LiftBuoyant(seconds);

        if (_ownsWorld)
        {
            if (!ReferenceEquals(_water, _boundWater))
            {
                _boundWater = _water;
                _engine.Dynamics.SetWater(_water is not null
                    ? new DynamicsWaterRequest(_world, _water)
                    : new DynamicsWaterRequest(_world, ReadOnlyMemory<DynamicsWaterPlane>.Empty));
            }

            _owed += Math.Min(seconds, MostSecondsAtOnce);
            uint steps = (uint)(_owed / StepSeconds);
            if (steps > 0)
            {
                _owed -= steps * StepSeconds;
                if (!_collisionBound)
                {
                    _engine.Dynamics.BindWorldCollision(new DynamicsWorldCollisionBindingRequest(_world, _session));
                    _collisionBound = true;
                }

                ReadOnlyMemory<DynamicsAction> actions = _pendingActions.Count > 0 ? _pendingActions.ToArray() : ReadOnlyMemory<DynamicsAction>.Empty;
                _pendingActions.Clear();
                _engine.Dynamics.Step(new DynamicsStepRequest(_world, StepSeconds, steps, actions));
            }
        }

        UpdateLamps();
        CheckBroken(runner, area);
    }

    private void LiftBuoyant(float seconds)
    {
        if (_water is null)
        {
            _sinceBuoyancyCheck = 0;
            return;
        }

        _sinceBuoyancyCheck += seconds;
        if (_sinceBuoyancyCheck < BuoyancyCheckSeconds)
        {
            return;
        }

        _sinceBuoyancyCheck = 0;
        foreach (LiveObject obj in _objects)
        {
            foreach (LivePart part in obj.Parts)
            {
                if (part.Density >= WaterDensity)
                {
                    continue;
                }

                DynamicsReadout dyn = _engine.Dynamics.Read(new DynamicsReadRequest(part.Dynamics));
                if (!dyn.Sleeping)
                {
                    continue;
                }

                VoxelBodyReadout read = _engine.VoxelBodies.Read(part.Body);
                if (!read.State.Present)
                {
                    continue;
                }

                Vector3 size = new Vector3(read.Size.X, read.Size.Y, read.Size.Z) * (float)read.CellSize;
                Vector3 low = dyn.Transform.Translation + Vector3.Transform(size * 0.5f, dyn.Transform.Rotation);
                low.Y -= MathF.Min(size.X, MathF.Min(size.Y, size.Z)) * FloatsAt;
                if (_engine.PlaceWater.Sample(_water, low).Wet)
                {
                    _pendingActions.Add(new DynamicsAction(part.Dynamics, Vector3.Zero, Vector3.Zero, Vector3.Zero, Vector3.Zero, Wake: true));
                }
            }
        }
    }

    /// <summary>Captures the runtime pose and modified cell runs of every live cube object for saving.</summary>
    public List<SavedVoxelObject> Save()
    {
        List<SavedVoxelObject> saved = [];
        foreach (LiveObject obj in _objects)
        {
            List<SavedVoxelObjectPart> parts = [];
            bool anyMovedOrChanged = obj.BrokenReported;
            foreach (LivePart part in obj.Parts)
            {
                VoxelBodyReadout read = _engine.VoxelBodies.Read(part.Body);
                if (!read.State.Present)
                {
                    anyMovedOrChanged = true;
                    continue;
                }

                DynamicsReadout dyn = _engine.Dynamics.Read(new DynamicsReadRequest(part.Dynamics));
                Vector3 pos = dyn.Transform.Translation;
                Quaternion rot = dyn.Transform.Rotation;
                bool moved = part.Modified
                    || part.IsExtraShard
                    || !dyn.Sleeping
                    || Vector3.DistanceSquared(pos, part.InitialPos) > 1e-6f
                    || MathF.Abs(Quaternion.Dot(rot, part.InitialRot)) < 0.9999f;
                if (moved)
                {
                    anyMovedOrChanged = true;
                }

                int w = 0, h = 0, d = 0;
                List<string> surfaces = [];
                ushort[]? voxels = null;
                ushort[]? states = null;
                if (part.Modified || part.IsExtraShard)
                {
                    (w, h, d) = ((int)read.Size.X, (int)read.Size.Y, (int)read.Size.Z);
                    ReadOnlySpan<VoxelBodyCellValue> cells = _engine.VoxelBodies.ReadCells(part.Body).Span;
                    Dictionary<uint, ushort> surfaceIds = new() { [0] = 0 };
                    voxels = new ushort[cells.Length];
                    states = new ushort[cells.Length];
                    for (int i = 0; i < cells.Length; i++)
                    {
                        uint slot = cells[i].MaterialSlot;
                        if (slot != 0 && !surfaceIds.TryGetValue(slot, out ushort num))
                        {
                            surfaces.Add(_nameOf(slot));
                            surfaceIds[slot] = num = (ushort)surfaces.Count;
                        }

                        voxels[i] = slot == 0 ? (ushort)0 : surfaceIds[slot];
                        states[i] = (ushort)cells[i].State;
                    }
                }

                parts.Add(new SavedVoxelObjectPart(
                    part.PartIndex,
                    (pos.X, pos.Y, pos.Z),
                    (rot.X, rot.Y, rot.Z, rot.W),
                    dyn.Sleeping,
                    (dyn.LinearVelocity.X, dyn.LinearVelocity.Y, dyn.LinearVelocity.Z),
                    (dyn.AngularVelocity.X, dyn.AngularVelocity.Y, dyn.AngularVelocity.Z),
                    w,
                    h,
                    d,
                    surfaces,
                    voxels,
                    states)
                {
                    Origin = voxels is null ? default : ((int)read.TextureOrigin.X, (int)read.TextureOrigin.Y, (int)read.TextureOrigin.Z),
                });
            }

            if (anyMovedOrChanged || parts.Count == 0)
            {
                saved.Add(new SavedVoxelObject(obj.Id, obj.BrokenReported, parts));
            }
        }

        return saved;
    }

    public void Dispose()
    {
        foreach (LiveObject obj in _objects)
        {
            DisposeObject(obj);
        }

        _objects.Clear();
        foreach (PicturedLook pictured in _picturedLooks.Values)
        {
            pictured.Presentation?.Dispose();
        }

        _picturedLooks.Clear();
        foreach (CubeObjectPictures? pictures in _pictures.Values)
        {
            pictures?.Dispose();
        }

        _pictures.Clear();
        if (_ownsWorld)
        {
            _world.Dispose();
        }
    }

    private void PlaceObject(
        RuleSet rules,
        ModuleSet set,
        string id,
        string assetId,
        int? authoredIndex,
        string sourceList,
        bool tellsBreak,
        (double X, double Y, double Z) talesPos,
        double yawDegrees,
        double scale,
        bool loose,
        bool breakable,
        bool dynamic,
        IReadOnlyDictionary<string, string>? materials,
        SavedVoxelObject? saved,
        bool alreadyBroken)
    {
        CubeObjectData? model = LoadModel(rules, set, assetId);
        if (model is null)
        {
            return;
        }

        uint[] surfaceSlots = ResolveSurfaceSlots(model, materials, breakable);
        PicturedLook? pictured = PicturedLookOf(rules, set, assetId, model, surfaceSlots);
        double cellSize = model.CellSize / Math.Max(0.001, _voxels.CellSize) * Math.Max(0.01, scale);
        Vector3 origin = new((float)talesPos.X, (float)talesPos.Z, (float)talesPos.Y);
        Quaternion rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, (float)(-yawDegrees * Math.PI / 180.0));

        List<LivePart> parts = [];
        int initialSolid = 0;

        if (saved is not null)
        {
            // Restore saved parts (may be empty if the entire object was obliterated).
            foreach (CubeObjectBodyData bodyDef in model.Bodies)
            {
                (_, _, int s) = model.ExpandCells(bodyDef, surfaceSlots);
                initialSolid += s;
            }

            foreach (SavedVoxelObjectPart savedPart in saved.Parts)
            {
                VoxelBody body;
                int solid;
                float density;
                bool modified;
                if (savedPart.Voxels is ushort[] vox && savedPart.Width > 0 && savedPart.Height > 0 && savedPart.Depth > 0)
                {
                    uint[] slotMap = [0, .. savedPart.Surfaces.Select(name => _slotOf(VoxelBlock.ForBody(name, breakable)))];
                    uint[] slots = Array.ConvertAll(vox, n => n < slotMap.Length ? slotMap[n] : 0u);
                    uint[] states = savedPart.States is ushort[] st
                        ? Array.ConvertAll(st, v => (uint)v)
                        : new uint[slots.Length];
                    solid = slots.Count(s => s != 0);
                    if (solid == 0)
                    {
                        continue;
                    }

                    density = ComputeDensity(slots);
                    body = CreateBody(
                        new VoxelBodyCell((uint)savedPart.Width, (uint)savedPart.Height, (uint)savedPart.Depth),
                        cellSize,
                        new Transform(
                            new Vector3(savedPart.Position.X, savedPart.Position.Y, savedPart.Position.Z),
                            new Quaternion(savedPart.Rotation.X, savedPart.Rotation.Y, savedPart.Rotation.Z, savedPart.Rotation.W),
                            Vector3.One),
                        new VoxelAddress(savedPart.Origin.X, savedPart.Origin.Y, savedPart.Origin.Z),
                        slots,
                        states,
                        pictured);
                    modified = true;
                }
                else if (savedPart.PartIndex < model.Bodies.Count)
                {
                    CubeObjectBodyData bodyDef = model.Bodies[(int)savedPart.PartIndex];
                    (uint[] slots, uint[] states, int s) = model.ExpandCells(bodyDef, surfaceSlots);
                    if (s == 0)
                    {
                        continue;
                    }

                    solid = s;
                    density = ComputeDensity(slots);
                    body = CreateBody(
                        new VoxelBodyCell(bodyDef.SizeX, bodyDef.SizeY, bodyDef.SizeZ),
                        cellSize,
                        new Transform(
                            new Vector3(savedPart.Position.X, savedPart.Position.Y, savedPart.Position.Z),
                            new Quaternion(savedPart.Rotation.X, savedPart.Rotation.Y, savedPart.Rotation.Z, savedPart.Rotation.W),
                            Vector3.One),
                        new VoxelAddress(bodyDef.CornerX, bodyDef.CornerY, bodyDef.CornerZ),
                        slots,
                        states,
                        pictured);
                    modified = false;
                }
                else
                {
                    continue;
                }

                Vector3 linVel = new(savedPart.Velocity.X, savedPart.Velocity.Y, savedPart.Velocity.Z);
                Vector3 angVel = new(savedPart.Spin.X, savedPart.Spin.Y, savedPart.Spin.Z);
                bool moving = linVel.LengthSquared() > 1e-6f || angVel.LengthSquared() > 1e-6f;
                DynamicsBody dyn = BindBody(body, asleep: savedPart.Asleep && !moving, linVel, angVel);
                Vector3 p = new(savedPart.Position.X, savedPart.Position.Y, savedPart.Position.Z);
                Quaternion r = new(savedPart.Rotation.X, savedPart.Rotation.Y, savedPart.Rotation.Z, savedPart.Rotation.W);
                bool isExtraShard = savedPart.PartIndex >= model.Bodies.Count;
                Vector3 baselinePos;
                Quaternion baselineRot;
                if (!isExtraShard)
                {
                    CubeObjectBodyData baselineBody = model.Bodies[(int)savedPart.PartIndex];
                    Vector3 cornerOffset = new Vector3(baselineBody.CornerX, baselineBody.CornerY, baselineBody.CornerZ) * (float)cellSize;
                    baselinePos = origin + Vector3.Transform(cornerOffset, rotation);
                    baselineRot = rotation;
                }
                else
                {
                    baselinePos = p;
                    baselineRot = r;
                }

                parts.Add(new LivePart(savedPart.PartIndex, body, dyn, solid, density, baselinePos, baselineRot, isExtraShard) { Modified = modified });
            }
        }
        else
        {
            for (uint i = 0; i < model.Bodies.Count; i++)
            {
                CubeObjectBodyData bodyDef = model.Bodies[(int)i];
                (uint[] slots, uint[] states, int solid) = model.ExpandCells(bodyDef, surfaceSlots);
                if (solid == 0)
                {
                    continue;
                }

                initialSolid += solid;
                float density = ComputeDensity(slots);
                Vector3 cornerOffset = new Vector3(bodyDef.CornerX, bodyDef.CornerY, bodyDef.CornerZ) * (float)cellSize;
                Vector3 bodyPos = origin + Vector3.Transform(cornerOffset, rotation);
                VoxelBody body = CreateBody(
                    new VoxelBodyCell(bodyDef.SizeX, bodyDef.SizeY, bodyDef.SizeZ),
                    cellSize,
                    new Transform(bodyPos, rotation, Vector3.One),
                    new VoxelAddress(bodyDef.CornerX, bodyDef.CornerY, bodyDef.CornerZ),
                    slots,
                    states,
                    pictured);
                DynamicsBody dyn = BindBody(body, asleep: !loose);
                parts.Add(new LivePart(i, body, dyn, solid, density, bodyPos, rotation));
            }
        }

        if (parts.Count == 0 && saved is null)
        {
            return;
        }

        List<LiveLamp> lamps = [];
        float scaleFactor = (float)(Math.Max(0.01, scale) / Math.Max(0.001, _voxels.CellSize));
        foreach (CubeObjectLampData lampDef in model.Lamps)
        {
            LivePart? host = parts.FirstOrDefault(p => p.PartIndex == lampDef.BodyIndex);
            if (host is null)
            {
                continue;
            }

            Vector3 localPos = new Vector3(lampDef.At.X, lampDef.At.Y, lampDef.At.Z) * scaleFactor;
            Vector3 worldPos = origin + Vector3.Transform(localPos, rotation);
            Vector3 dir = lampDef.Aim is { } aim
                ? Vector3.Transform(Vector3.Normalize(new Vector3(aim.X, aim.Y, aim.Z)), rotation)
                : -Vector3.UnitY;
            float outerAngle = lampDef.AngleDegrees > 0
                ? lampDef.AngleDegrees * 0.5f * MathF.PI / 180f
                : 0.7f;
            LightDescriptor descriptor = new(
                lampDef.Aim is not null ? LightKind.Spot : LightKind.Point,
                new Vector3(lampDef.Color.R, lampDef.Color.G, lampDef.Color.B),
                Math.Max(0.1f, lampDef.Candela / 25f),
                true,
                worldPos,
                dir,
                true,
                Math.Max(0.5f, lampDef.Reach * scaleFactor),
                2f,
                outerAngle,
                0.2f,
                LightShadowIntent.Disabled);
            ulong lightId = _lightIds[_nextLightOffset++ % 1024];
            Light light = _engine.Graphics.CreateLight(new LightRequest(lightId, false, 0, descriptor));
            lamps.Add(new LiveLamp(lampDef, lightId, light, descriptor, host, scaleFactor));
        }

        LiveObject live = new(id, assetId, authoredIndex, sourceList, tellsBreak, loose, breakable, dynamic, cellSize, Math.Max(1, initialSolid), pictured, parts, lamps)
        {
            BrokenReported = alreadyBroken || (saved?.Broken == true),
        };
        _objects.Add(live);
    }

    /// <summary>A body whose textures count from <paramref name="textureOrigin"/>, the cube of the model its first cell is.</summary>
    private VoxelBody CreateBody(VoxelBodyCell size, double cellSize, Transform transform, VoxelAddress textureOrigin, uint[] slots, uint[] states, PicturedLook? pictured)
    {
        VoxelBody body = _engine.VoxelBodies.Create(new VoxelBodyCreateRequest(size, cellSize, Vector3.Zero, slots) with
        {
            Transform = transform,
            States = states.Any(s => s != 0) ? states : default(ReadOnlyMemory<uint>),
            TextureOrigin = textureOrigin,
        });
        ShowBody(body, pictured);
        return body;
    }

    /// <summary>Draws a body in the area's look, with its object's pictures on it if it has any.</summary>
    private void ShowBody(VoxelBody body, PicturedLook? pictured)
    {
        if (_look is null)
        {
            return;
        }

        VoxelBodyPresentation look = _look;
        if (pictured is not null)
        {
            pictured.Presentation ??= _engine.VoxelBodies.CreatePresentation(pictured.Pictures.On(_lookRequest, pictured.SurfaceSlots));
            look = pictured.Presentation;
        }

        _engine.VoxelBodies.Show(new VoxelBodyShowRequest(look, body));
    }

    private PicturedLook? PicturedLookOf(RuleSet rules, ModuleSet set, string assetId, CubeObjectData model, uint[] surfaceSlots)
    {
        if (!_pictures.TryGetValue(assetId, out CubeObjectPictures? pictures))
        {
            pictures = rules.Find(DefinitionTypes.Asset, assetId, out _) is Definition asset
                ? CubeObjectPictures.Create(_engine, _art, rules, set, asset, model)
                : null;
            _pictures[assetId] = pictures;
        }

        if (pictures is null)
        {
            return null;
        }

        string key = $"{assetId}@{string.Join(',', surfaceSlots)}";
        if (!_picturedLooks.TryGetValue(key, out PicturedLook? look))
        {
            _picturedLooks[key] = look = new PicturedLook(pictures, surfaceSlots);
        }

        return look;
    }

    private DynamicsBody BindBody(VoxelBody body, bool asleep, Vector3 linearVelocity = default, Vector3 angularVelocity = default)
    {
        VoxelBodyBindRequest req = new(body, _world, VoxelDomain.DefaultDensity);
        req = req with
        {
            Properties = req.Properties with
            {
                Sleeping = asleep,
                LinearVelocity = linearVelocity,
                AngularVelocity = angularVelocity,
            },
            Weights = _matters.Table.Weights,
        };
        return _engine.VoxelBodies.Bind(req);
    }

    private void ApplyEditResult(LiveObject obj, LivePart part, VoxelBodyEditResult result)
    {
        part.Modified = true;
        if (!result.After.Present)
        {
            obj.Parts.Remove(part);
            part.Dynamics.Dispose();
            part.Body.Dispose();
        }
        else
        {
            part.Density = ComputeDensity(part.Body);
        }

        foreach (VoxelBodyPiece piece in result.Pieces.Span)
        {
            VoxelBody shardBody = _engine.VoxelBodies.Take(piece.Body);
            DynamicsBody shardDyn = _engine.VoxelBodies.TakeDynamicsBody(piece.Body);
            ShowBody(shardBody, obj.Pictured);
            VoxelBodyReadout read = _engine.VoxelBodies.Read(shardBody);
            obj.Parts.Add(new LivePart(
                part.PartIndex,
                shardBody,
                shardDyn,
                (int)read.State.SolidCount,
                ComputeDensity(shardBody),
                read.Transform.Translation,
                read.Transform.Rotation,
                isExtraShard: true)
            {
                Modified = true,
            });
        }
    }

    private float ComputeDensity(ReadOnlySpan<uint> slots)
    {
        double total = 0;
        int solid = 0;
        foreach (uint slot in slots)
        {
            if (slot != 0)
            {
                total += _matters.DensityOf(slot);
                solid++;
            }
        }

        return solid > 0 ? (float)(total / solid) : VoxelDomain.DefaultDensity;
    }

    private float ComputeDensity(VoxelBody body)
    {
        double total = 0;
        int solid = 0;
        foreach (VoxelBodyCellValue cell in _engine.VoxelBodies.ReadCells(body).Span)
        {
            if (cell.MaterialSlot != 0)
            {
                total += _matters.DensityOf(cell.MaterialSlot);
                solid++;
            }
        }

        return solid > 0 ? (float)(total / solid) : VoxelDomain.DefaultDensity;
    }

    private (LiveObject Object, LivePart Part)? FindPart(VoxelBodyReference body)
    {
        foreach (LiveObject obj in _objects)
        {
            foreach (LivePart part in obj.Parts)
            {
                if (part.Body == body)
                {
                    return (obj, part);
                }
            }
        }

        return null;
    }

    private void CheckBroken(CampaignRunner runner, Definition area)
    {
        foreach (LiveObject obj in _objects)
        {
            if (obj.BrokenReported || !obj.Breakable)
            {
                continue;
            }

            int remaining = 0;
            foreach (LivePart part in obj.Parts)
            {
                VoxelBodyReadout read = _engine.VoxelBodies.Read(part.Body);
                if (read.State.Present)
                {
                    remaining += (int)read.State.SolidCount;
                }
            }

            if (remaining * 2 < obj.InitialSolid)
            {
                obj.BrokenReported = true;
                if (obj.TellsBreak && obj.AuthoredIndex is int idx)
                {
                    runner.State.Features.PropsToBreak.Add((area, obj.SourceList, idx));
                }
                else
                {
                    runner.State.Features.BrokenProps.Add(BoardObjects.KeyOf(area.QualifiedId, obj.Id));
                }
            }
        }
    }

    private void UpdateLamps()
    {
        foreach (LiveObject obj in _objects)
        {
            foreach (LiveLamp lamp in obj.Lamps)
            {
                if (!lamp.Lit)
                {
                    continue;
                }

                if (!obj.Parts.Contains(lamp.Part))
                {
                    lamp.Lit = false;
                    lamp.Descriptor = lamp.Descriptor with { Enabled = false };
                    _engine.Graphics.UpdateLight(new LightUpdateRequest(lamp.Light, new LightRequest(lamp.LightId, false, 0, lamp.Descriptor)));
                    continue;
                }

                VoxelBodyReadout read = _engine.VoxelBodies.Read(lamp.Part.Body);
                if (!read.State.Present || (int)read.State.SolidCount * 2 < lamp.Part.InitialSolid)
                {
                    lamp.Lit = false;
                    lamp.Descriptor = lamp.Descriptor with { Enabled = false };
                    _engine.Graphics.UpdateLight(new LightUpdateRequest(lamp.Light, new LightRequest(lamp.LightId, false, 0, lamp.Descriptor)));
                    continue;
                }

                DynamicsReadout dyn = _engine.Dynamics.Read(new DynamicsReadRequest(lamp.Part.Dynamics));
                Vector3 pos = dyn.Transform.Translation + Vector3.Transform(new Vector3(lamp.Spec.At.X, lamp.Spec.At.Y, lamp.Spec.At.Z) * lamp.Scale * 0.5f, dyn.Transform.Rotation);
                if (Vector3.DistanceSquared(pos, lamp.Descriptor.Position) > 1e-4f)
                {
                    lamp.Descriptor = lamp.Descriptor with { Position = pos };
                    _engine.Graphics.UpdateLight(new LightUpdateRequest(lamp.Light, new LightRequest(lamp.LightId, false, 0, lamp.Descriptor)));
                }
            }
        }
    }

    private uint[] ResolveSurfaceSlots(CubeObjectData model, IReadOnlyDictionary<string, string>? materials, bool breakable)
    {
        System.Text.Json.JsonElement surfacesEl = _surfaceSet.Json.GetProperty("surfaces");
        uint[] slots = new uint[model.Surfaces.Count];
        for (int i = 0; i < model.Surfaces.Count; i++)
        {
            string name = model.Surfaces[i];
            if (materials is not null && materials.TryGetValue(name, out string? mapped))
            {
                name = mapped;
            }

            slots[i] = surfacesEl.TryGetProperty(name, out _)
                ? _slotOf(VoxelBlock.ForBody(name, breakable))
                : 0u;
        }

        return slots;
    }

    private CubeObjectData? LoadModel(RuleSet rules, ModuleSet set, string assetId)
    {
        if (_modelCache.TryGetValue(assetId, out CubeObjectData? cached))
        {
            return cached;
        }

        Definition? asset = rules.Find(DefinitionTypes.Asset, assetId, out _);
        if (asset is null)
        {
            _modelCache[assetId] = null;
            return null;
        }

        ModuleSource source = SceneArtExtensions.SourceOf(set, asset);
        string file = asset.Json.GetProperty("file").GetString()!;
        byte[]? bytes = _art.Library.ReadModule(source.Location, bundle => bundle.ReadBytes(file).ToArray());
        CubeObjectData? parsed = bytes is not null ? CubeObjectFile.Read(bytes, out _) : null;
        _modelCache[assetId] = parsed;
        return parsed;
    }

    private static void DisposeObject(LiveObject obj)
    {
        foreach (LiveLamp lamp in obj.Lamps)
        {
            lamp.Light.Dispose();
        }

        foreach (LivePart part in obj.Parts)
        {
            part.Dynamics.Dispose();
            part.Body.Dispose();
        }

        obj.Lamps.Clear();
        obj.Parts.Clear();
    }
}
