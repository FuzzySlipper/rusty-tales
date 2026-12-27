using System.Numerics;
using System.Text.Json;
using Rusty.Engine;

namespace RustyTales.Presentation.Scene;

/// <summary>Engine-space impulse to deliver once to a figure's active ragdoll.</summary>
public readonly record struct RagdollImpulseSpec(
    ulong Sequence,
    string? BoneName,
    Vector3? WorldPoint,
    Vector3 Impulse);

/// <summary>Desired physics ragdoll state for one rendered rigged 3D figure.</summary>
public sealed record RagdollDesiredSpec(
    string Mode,
    float Blend,
    float? Stiffness,
    float? Damping,
    float? MaxTorque,
    DynamicsRagdollRoot Root,
    string? Preset,
    Vector3? Wind,
    float WindDrag,
    JsonElement? AuthoredRagdoll,
    RagdollImpulseSpec? Impulse = null);

/// <summary>One severed physics piece to detach from a rendered rigged 3D figure.</summary>
public readonly record struct SeveredPartSpec(
    ulong Sequence,
    string BoneName,
    Vector3 LinearVelocity,
    Vector3 AngularVelocity,
    float Length,
    float Radius,
    float Mass);

/// <summary>
/// Owns a lazy Engine <see cref="DynamicsWorld"/> for physics ragdolls and severed figure limbs
/// over <c>rigged_glb</c> and <c>parahuman</c> <see cref="IFigure"/> instances.
/// Automatically binds world collision to the active area's <see cref="SpatialSession"/> (voxels,
/// <c>place_mesh</c>, terrain) or falls back to a static ground plane at <c>Y = 0</c>.
/// </summary>
public sealed class RagdollController : IDisposable
{
    private const float FixedStepSeconds = 1f / 60f;
    private const float MaxFrameSeconds = 0.1f;
    private const float DegToRad = MathF.PI / 180f;
    private const uint DefaultCollisionGroup = 1u << 2;
    private const uint DefaultCollisionMask = 0xFFFF_FFFFu;

    private readonly IEngineContext _engine;
    private DynamicsWorld? _world;
    private SpatialSession? _boundSession;
    private bool _collisionDirty;
    private DynamicsBody? _fallbackFloor;
    private float _accumulator;

    private readonly Dictionary<string, LiveRagdoll> _ragdolls = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingRagdoll> _pendingRagdolls = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<LiveSeveredPart>> _severed = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<PendingSeveredPart>> _pendingSevered = new(StringComparer.Ordinal);
    private readonly HashSet<string> _appliedSeveredKeys = new(StringComparer.Ordinal);

    private sealed class LiveRagdoll(
        AnimationInstance instance,
        DynamicsRagdoll handle,
        IReadOnlyList<uint> boneJointIndices,
        IReadOnlyList<string> boneJointNames,
        int linkCount) : IDisposable
    {
        public AnimationInstance Instance { get; } = instance;

        public DynamicsRagdoll Handle { get; } = handle;

        public IReadOnlyList<uint> BoneJointIndices { get; } = boneJointIndices;

        public IReadOnlyList<string> BoneJointNames { get; } = boneJointNames;

        public int LinkCount { get; } = linkCount;

        public string Mode { get; set; } = "";

        public float Blend { get; set; } = -1f;

        public string DriveSignature { get; set; } = "";

        public string WindSignature { get; set; } = "";

        public ulong LastImpulseSeq { get; set; }

        public void Dispose() => Handle.Dispose();
    }

    private sealed record PendingRagdoll(IFigure Figure, RagdollDesiredSpec Desired);

    private sealed class LiveSeveredPart(ulong sequence, DynamicsSeveredPart handle) : IDisposable
    {
        public ulong Sequence { get; } = sequence;

        public DynamicsSeveredPart Handle { get; } = handle;

        public void Dispose() => Handle.Dispose();
    }

    private sealed record PendingSeveredPart(IFigure Figure, SeveredPartSpec Spec);

    public RagdollController(IEngineContext engine)
    {
        _engine = engine;
    }

    /// <summary>Number of live Engine ragdolls currently simulating.</summary>
    public int ActiveRagdollCount => _ragdolls.Count;

    /// <summary>Number of live Engine severed figure pieces currently simulating.</summary>
    public int ActiveSeveredPartCount => _severed.Values.Sum(list => list.Count);

    /// <summary>Whether the ragdoll physics world has been created (diagnostics &amp; tests, #12877).</summary>
    public bool HasWorld => _world is not null;

    /// <summary>Total number of <c>BindWorldCollision</c> calls issued by this controller (diagnostics &amp; tests, #12876/#12877).</summary>
    public int CollisionBindCount { get; private set; }

    /// <summary>Whether any severed-part sequence for <paramref name="key"/> has not yet been spawned (#12001).</summary>
    public bool HasUnappliedSeveredParts(string key, IEnumerable<ulong> sequences)
    {
        foreach (ulong seq in sequences)
        {
            if (!_appliedSeveredKeys.Contains($"{key}#{seq}"))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Reads the live Engine ragdoll pose/resting state for <paramref name="key"/> (diagnostics &amp; tests).</summary>
    public bool TryReadRagdoll(string key, out DynamicsRagdollResult result)
    {
        if (_ragdolls.TryGetValue(key, out LiveRagdoll? live))
        {
            result = _engine.Dynamics.ReadRagdoll(live.Handle);
            return true;
        }

        result = default;
        return false;
    }

    /// <summary>Reads the latest live Engine severed part readout for <paramref name="key"/> (diagnostics &amp; tests).</summary>
    public bool TryReadSeveredPart(string key, out DynamicsSeveredPartReadout readout)
    {
        if (_severed.TryGetValue(key, out List<LiveSeveredPart>? list) && list.Count > 0)
        {
            readout = _engine.Dynamics.ReadSeveredPart(list[^1].Handle);
            return true;
        }

        readout = default;
        return false;
    }

    /// <summary>Binds the physics world's static environment collision to <paramref name="session"/> (or a static ground plane when null).</summary>
    public void BindCollision(SpatialSession? session)
    {
        if (_world is null)
        {
            if (!ReferenceEquals(session, _boundSession))
            {
                _boundSession = session;
                _collisionDirty = true;
            }

            return;
        }

        if (!ReferenceEquals(session, _boundSession))
        {
            _boundSession = session;
            _collisionDirty = true;
            ApplyCollisionBinding();
            return;
        }

        if (_collisionDirty && (_ragdolls.Count > 0 || _severed.Count > 0))
        {
            ApplyCollisionBinding();
            return;
        }

        if (session is null && _fallbackFloor is null)
        {
            ApplyCollisionBinding();
        }
    }

    /// <summary>
    /// Pre-creates the ragdoll physics world on level load, binds <paramref name="session"/>, and runs one empty
    /// broadphase step so the first death/blast only pays incremental diff cost (#12877).
    /// </summary>
    public void WarmCollision(SpatialSession? session)
    {
        if (session is null)
        {
            BindCollision(null);
            return;
        }

        bool sameSession = ReferenceEquals(session, _boundSession);
        _boundSession = session;
        if (_world is null)
        {
            _collisionDirty = true;
            DynamicsWorld world = EnsureWorld();
            if (_ragdolls.Count == 0 && _severed.Count == 0)
            {
                _engine.Dynamics.Step(new DynamicsStepRequest(world, FixedStepSeconds, 1, ReadOnlyMemory<DynamicsAction>.Empty));
            }

            return;
        }

        if (!sameSession || _collisionDirty)
        {
            _collisionDirty = true;
            ApplyCollisionBinding();
            if (_ragdolls.Count == 0 && _severed.Count == 0)
            {
                _engine.Dynamics.Step(new DynamicsStepRequest(_world, FixedStepSeconds, 1, ReadOnlyMemory<DynamicsAction>.Empty));
            }
        }
    }

    /// <summary>
    /// Marks the currently bound <see cref="SpatialSession"/> collision as changed (for example after voxel edits,
    /// blasts, or falling rubble) so the ragdoll world incrementally rebinds before the next spawn or step (#12876).
    /// </summary>
    public void MarkCollisionDirty() => _collisionDirty = true;

    /// <summary>Ensures <paramref name="key"/>'s figure matches <paramref name="desired"/> (or ends its ragdoll when null).</summary>
    public void SyncRagdoll(string key, IFigure figure, RagdollDesiredSpec? desired)
    {
        if (desired is null)
        {
            RemoveRagdoll(key);
            return;
        }

        AnimationInstance? instance = figure.AnimationInstance;
        if (instance is null || figure.RigJoints.Count == 0)
        {
            return;
        }

        if (_ragdolls.TryGetValue(key, out LiveRagdoll? live))
        {
            if (!ReferenceEquals(live.Instance, instance))
            {
                RemoveRagdoll(key);
            }
            else
            {
                ApplyRagdollParameters(live, figure, desired);
                return;
            }
        }

        if (!TrySpawnRagdoll(key, figure, desired))
        {
            _pendingRagdolls[key] = new PendingRagdoll(figure, desired);
        }
        else
        {
            _pendingRagdolls.Remove(key);
        }
    }

    /// <summary>Applies any newly recorded severed parts for <paramref name="key"/> (each sequence is detached at most once).</summary>
    public void SyncSeveredParts(string key, IFigure figure, IReadOnlyList<SeveredPartSpec>? parts)
    {
        if (parts is null || parts.Count == 0)
        {
            return;
        }

        AnimationInstance? instance = figure.AnimationInstance;
        if (instance is null || figure.RigJoints.Count == 0)
        {
            return;
        }

        foreach (SeveredPartSpec spec in parts)
        {
            string appliedKey = $"{key}#{spec.Sequence}";
            if (_appliedSeveredKeys.Contains(appliedKey))
            {
                continue;
            }

            if (TrySpawnSeveredPart(key, figure, spec))
            {
                _appliedSeveredKeys.Add(appliedKey);
            }
            else
            {
                if (!_pendingSevered.TryGetValue(key, out List<PendingSeveredPart>? pendingList))
                {
                    pendingList = [];
                    _pendingSevered[key] = pendingList;
                }

                if (!pendingList.Any(p => p.Spec.Sequence == spec.Sequence))
                {
                    pendingList.Add(new PendingSeveredPart(figure, spec));
                }
            }
        }
    }

    /// <summary>Retries deferred ragdoll/sever spawns once figures have been published at least once.</summary>
    public void FlushPending()
    {
        if (_pendingRagdolls.Count > 0)
        {
            foreach ((string key, PendingRagdoll pending) in _pendingRagdolls.ToList())
            {
                if (TrySpawnRagdoll(key, pending.Figure, pending.Desired))
                {
                    _pendingRagdolls.Remove(key);
                }
            }
        }

        if (_pendingSevered.Count > 0)
        {
            foreach ((string key, List<PendingSeveredPart> list) in _pendingSevered.ToList())
            {
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    PendingSeveredPart pending = list[i];
                    string appliedKey = $"{key}#{pending.Spec.Sequence}";
                    if (_appliedSeveredKeys.Contains(appliedKey) || TrySpawnSeveredPart(key, pending.Figure, pending.Spec))
                    {
                        _appliedSeveredKeys.Add(appliedKey);
                        list.RemoveAt(i);
                    }
                }

                if (list.Count == 0)
                {
                    _pendingSevered.Remove(key);
                }
            }
        }
    }

    /// <summary>Advances the dynamics simulation by <paramref name="deltaSeconds"/> of admitted world time.</summary>
    public void Step(float deltaSeconds)
    {
        FlushPending();
        if (_world is null || (_ragdolls.Count == 0 && _severed.Count == 0) || deltaSeconds <= 0f)
        {
            return;
        }

        if (_collisionDirty)
        {
            ApplyCollisionBinding();
        }

        float clamped = MathF.Min(deltaSeconds, MaxFrameSeconds);
        _accumulator += clamped;
        uint steps = (uint)MathF.Floor(_accumulator / FixedStepSeconds);
        if (steps == 0)
        {
            return;
        }

        steps = Math.Min(steps, 6u);
        _accumulator -= steps * FixedStepSeconds;
        _engine.Dynamics.Step(new DynamicsStepRequest(_world, FixedStepSeconds, steps, ReadOnlyMemory<DynamicsAction>.Empty));
    }

    /// <summary>Disposes any ragdoll associated with <paramref name="key"/> (call before retiring its figure).</summary>
    public void RemoveRagdoll(string key)
    {
        _pendingRagdolls.Remove(key);
        if (_ragdolls.Remove(key, out LiveRagdoll? live))
        {
            live.Dispose();
        }
    }

    /// <summary>Removes both ragdoll and pending severed requests for a retiring figure.</summary>
    public void RemoveFigure(string key)
    {
        RemoveRagdoll(key);
        _pendingSevered.Remove(key);
    }

    /// <summary>Clears every live ragdoll, severed piece, and resets the physics world (on area leave).</summary>
    public void Clear()
    {
        _pendingRagdolls.Clear();
        _pendingSevered.Clear();
        _appliedSeveredKeys.Clear();
        foreach (LiveRagdoll live in _ragdolls.Values)
        {
            live.Dispose();
        }

        _ragdolls.Clear();
        foreach (List<LiveSeveredPart> list in _severed.Values)
        {
            foreach (LiveSeveredPart part in list)
            {
                part.Dispose();
            }
        }

        _severed.Clear();
        _fallbackFloor?.Dispose();
        _fallbackFloor = null;
        _world?.Dispose();
        _world = null;
        _boundSession = null;
        _collisionDirty = false;
        _accumulator = 0f;
    }

    public void Dispose() => Clear();

    private DynamicsWorld EnsureWorld()
    {
        if (_world is not null)
        {
            if (_collisionDirty)
            {
                ApplyCollisionBinding();
            }

            return _world;
        }

        _world = _engine.Dynamics.CreateWorld(new DynamicsWorldConfig(new Vector3(0f, -9.81f, 0f)));
        _collisionDirty = true;
        ApplyCollisionBinding();
        return _world;
    }

    private void ApplyCollisionBinding()
    {
        if (_world is null)
        {
            return;
        }

        _collisionDirty = false;
        if (_boundSession is not null)
        {
            _fallbackFloor?.Dispose();
            _fallbackFloor = null;
            _engine.Dynamics.BindWorldCollision(new DynamicsWorldCollisionBindingRequest(_world, _boundSession));
            CollisionBindCount++;
            return;
        }

        if (_fallbackFloor is null)
        {
            DynamicsBodyProperties floorProps = new(
                Mass: 0f,
                MassPolicy: default,
                LinearVelocity: Vector3.Zero,
                AngularVelocity: Vector3.Zero,
                AxisLocks: new AxisLocks(true, true, true, true, true, true),
                LinearDamping: 0f,
                AngularDamping: 0f,
                GravityScale: 0f,
                Friction: 0.8f,
                Restitution: 0.05f,
                CollisionGroups: 0xFFFF_FFFFu,
                CollisionMask: 0xFFFF_FFFFu,
                Enabled: true,
                Sleeping: false,
                ContinuousCollision: false);
            _fallbackFloor = _engine.Dynamics.CreateCuboidBody(new DynamicsCreateCuboidBodyRequest(
                _world,
                new DynamicsCuboidBodyConfig(
                    new Transform(new Vector3(0f, -0.5f, 0f), Quaternion.Identity, Vector3.One),
                    new Vector3(500f, 0.5f, 500f),
                    floorProps)));
        }
    }

    private bool TrySpawnRagdoll(string key, IFigure figure, RagdollDesiredSpec desired)
    {
        AnimationInstance? instance = figure.AnimationInstance;
        IReadOnlyList<AnimationJointInfo> joints = figure.RigJoints;
        if (instance is null || joints.Count == 0)
        {
            return false;
        }

        BuiltRagdollSpec spec = BuildSpec(joints, figure.PartJointAliases, desired.AuthoredRagdoll, desired.Preset);
        if (spec.Bones.Length == 0)
        {
            return false;
        }

        DynamicsWorld world = EnsureWorld();
        DynamicsRagdoll handle;
        try
        {
            handle = _engine.Dynamics.CreateRagdoll(new DynamicsRagdollRequest(
                world,
                instance,
                spec.Bones,
                spec.Links,
                DefaultCollisionGroup,
                DefaultCollisionMask,
                spec.Friction,
                spec.Restitution,
                spec.LinearDamping,
                spec.AngularDamping,
                Math.Clamp(desired.Blend, 0f, 1f)));
        }
        catch (EngineCallException)
        {
            // Instance has not yet completed its first pose publish; caller keeps it pending for next frame.
            return false;
        }

        LiveRagdoll live = new(instance, handle, spec.BoneJointIndices, spec.BoneJointNames, spec.Links.Length)
        {
            Blend = Math.Clamp(desired.Blend, 0f, 1f),
        };
        _ragdolls[key] = live;
        ApplyRagdollParameters(live, figure, desired);
        return true;
    }

    private void ApplyRagdollParameters(LiveRagdoll live, IFigure figure, RagdollDesiredSpec desired)
    {
        float blend = Math.Clamp(desired.Blend, 0f, 1f);
        if (MathF.Abs(live.Blend - blend) > 1e-4f)
        {
            _engine.Dynamics.SetRagdollBlend(new DynamicsRagdollBlendRequest(live.Handle, blend));
            live.Blend = blend;
        }

        bool isActive = string.Equals(desired.Mode, "active", StringComparison.OrdinalIgnoreCase);
        float stiffness = isActive ? MathF.Max(0f, desired.Stiffness ?? 120f) : 0f;
        float damping = isActive ? MathF.Max(0f, desired.Damping ?? 18f) : 0f;
        float maxTorque = isActive ? MathF.Max(0f, desired.MaxTorque ?? 45f) : 0f;
        string driveSig = isActive
            ? $"active:{stiffness:F2}:{damping:F2}:{maxTorque:F2}:{(int)desired.Root}"
            : "limp";
        if (!string.Equals(live.DriveSignature, driveSig, StringComparison.Ordinal))
        {
            if (isActive && live.LinkCount > 0)
            {
                DynamicsRagdollLinkDrive[] drives = new DynamicsRagdollLinkDrive[live.LinkCount];
                Array.Fill(drives, new DynamicsRagdollLinkDrive(stiffness, damping, maxTorque));
                _engine.Dynamics.SetRagdollDrive(new DynamicsRagdollDriveRequest(live.Handle, drives, desired.Root));
            }
            else if (live.DriveSignature.Length > 0)
            {
                _engine.Dynamics.SetRagdollDrive(new DynamicsRagdollDriveRequest(live.Handle, ReadOnlyMemory<DynamicsRagdollLinkDrive>.Empty, DynamicsRagdollRoot.Simulated));
            }

            live.DriveSignature = driveSig;
            live.Mode = desired.Mode;
        }

        string windSig = desired.Wind is Vector3 w
            ? $"{w.X:F2},{w.Y:F2},{w.Z:F2}:{desired.WindDrag:F3}"
            : "";
        if (!string.Equals(live.WindSignature, windSig, StringComparison.Ordinal))
        {
            if (desired.Wind is Vector3 windVec)
            {
                _engine.Dynamics.SetRagdollWind(new DynamicsRagdollWindRequest(live.Handle, windVec, MathF.Max(0f, desired.WindDrag)));
            }
            else if (live.WindSignature.Length > 0)
            {
                _engine.Dynamics.SetRagdollWind(new DynamicsRagdollWindRequest(live.Handle, Vector3.Zero, 0f));
            }

            live.WindSignature = windSig;
        }

        if (desired.Impulse is RagdollImpulseSpec imp && imp.Sequence > live.LastImpulseSeq)
        {
            uint boneIdx = ResolveRagdollBoneIndex(live, figure.PartJointAliases, imp.BoneName);
            Vector3 point = imp.WorldPoint ?? figure.Placement.Translation + new Vector3(0f, figure.Height * 0.55f, 0f);
            _engine.Dynamics.ApplyRagdollImpulse(new DynamicsRagdollImpulseRequest(live.Handle, boneIdx, point, imp.Impulse));
            live.LastImpulseSeq = imp.Sequence;
        }
    }

    private bool TrySpawnSeveredPart(string key, IFigure figure, SeveredPartSpec spec)
    {
        AnimationInstance? instance = figure.AnimationInstance;
        IReadOnlyList<AnimationJointInfo> joints = figure.RigJoints;
        if (instance is null || joints.Count == 0)
        {
            return false;
        }

        int jointIdx = ResolveJointIndex(joints, figure.PartJointAliases, spec.BoneName);
        if (jointIdx < 0)
        {
            return true; // Joint not present on this rig; don't retry forever.
        }

        DynamicsRagdollBone bone = DynamicsRagdollBone.CapsuleAlong(
            (uint)jointIdx,
            MathF.Max(0.05f, spec.Length),
            MathF.Max(0.02f, spec.Radius),
            MathF.Max(0.1f, spec.Mass));
        DynamicsWorld world = EnsureWorld();
        DynamicsSeveredPart handle;
        try
        {
            handle = _engine.Dynamics.CreateSeveredPart(new DynamicsSeveredPartRequest(
                world,
                instance,
                bone,
                spec.LinearVelocity,
                spec.AngularVelocity,
                DefaultCollisionGroup,
                DefaultCollisionMask,
                0.6f,
                0.1f,
                0.2f,
                0.35f));
        }
        catch (EngineCallException)
        {
            return false;
        }

        if (!_severed.TryGetValue(key, out List<LiveSeveredPart>? list))
        {
            list = [];
            _severed[key] = list;
        }

        list.Add(new LiveSeveredPart(spec.Sequence, handle));
        return true;
    }

    private static uint ResolveRagdollBoneIndex(LiveRagdoll live, IReadOnlyDictionary<string, string> aliases, string? boneName)
    {
        if (string.IsNullOrWhiteSpace(boneName) || live.BoneJointNames.Count == 0)
        {
            return 0u;
        }

        string lookup = aliases.TryGetValue(boneName.Trim(), out string? mapped) ? mapped : boneName.Trim();
        for (int i = 0; i < live.BoneJointNames.Count; i++)
        {
            if (string.Equals(live.BoneJointNames[i], lookup, StringComparison.OrdinalIgnoreCase))
            {
                return (uint)i;
            }
        }

        string norm = NormalizeBoneToken(lookup);
        for (int i = 0; i < live.BoneJointNames.Count; i++)
        {
            if (NormalizeBoneToken(live.BoneJointNames[i]).Contains(norm, StringComparison.OrdinalIgnoreCase))
            {
                return (uint)i;
            }
        }

        return 0u;
    }

    private static int ResolveJointIndex(IReadOnlyList<AnimationJointInfo> joints, IReadOnlyDictionary<string, string> aliases, string name)
    {
        string trimmed = name.Trim();
        if (trimmed.Length == 0)
        {
            return -1;
        }

        if (aliases.TryGetValue(trimmed, out string? mapped))
        {
            trimmed = mapped;
        }

        for (int i = 0; i < joints.Count; i++)
        {
            if (string.Equals(joints[i].Id, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        string norm = NormalizeBoneToken(trimmed);
        for (int i = 0; i < joints.Count; i++)
        {
            if (string.Equals(NormalizeBoneToken(joints[i].Id), norm, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        // Common logical aliases (e.g. "right_arm" -> "RightArm", "head" -> "Head").
        string[] candidates = norm switch
        {
            "head" => ["head"],
            "neck" => ["neck"],
            "chest" or "torso" => ["spine2", "chest", "spine1", "spine"],
            "hips" or "pelvis" => ["hips", "pelvis"],
            "leftarm" or "leftupperarm" => ["leftarm", "leftupperarm", "upperarml", "arm_l"],
            "rightarm" or "rightupperarm" => ["rightarm", "rightupperarm", "upperarmr", "arm_r"],
            "leftforearm" => ["leftforearm", "lowerarml", "forearml"],
            "rightforearm" => ["rightforearm", "lowerarmr", "forearmr"],
            "lefthand" => ["lefthand", "handl"],
            "righthand" => ["righthand", "handr"],
            "leftleg" or "leftthigh" => ["leftupleg", "leftthigh", "thighl"],
            "rightleg" or "rightthigh" => ["rightupleg", "rightthigh", "thighr"],
            "leftshin" or "leftcalf" => ["leftleg", "leftshin", "shinl", "calfl"],
            "rightshin" or "rightcalf" => ["rightleg", "rightshin", "shinr", "calfr"],
            _ => [norm],
        };
        foreach (string cand in candidates)
        {
            for (int i = 0; i < joints.Count; i++)
            {
                string jNorm = NormalizeBoneToken(joints[i].Id);
                if (string.Equals(jNorm, cand, StringComparison.OrdinalIgnoreCase)
                    || jNorm.EndsWith(cand, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
        }

        return -1;
    }

    private static string NormalizeBoneToken(string raw)
    {
        string s = raw.Trim();
        int colon = s.LastIndexOf(':');
        if (colon >= 0 && colon + 1 < s.Length)
        {
            s = s[(colon + 1)..];
        }

        Span<char> buf = stackalloc char[s.Length];
        int len = 0;
        foreach (char c in s)
        {
            if (char.IsLetterOrDigit(c))
            {
                buf[len++] = char.ToLowerInvariant(c);
            }
        }

        return new string(buf[..len]);
    }

    private sealed record BuiltRagdollSpec(
        DynamicsRagdollBone[] Bones,
        DynamicsRagdollLink[] Links,
        uint[] BoneJointIndices,
        string[] BoneJointNames,
        float Friction,
        float Restitution,
        float LinearDamping,
        float AngularDamping);

    private static BuiltRagdollSpec BuildSpec(
        IReadOnlyList<AnimationJointInfo> joints,
        IReadOnlyDictionary<string, string> aliases,
        JsonElement? authored,
        string? presetOverride)
    {
        float friction = 0.6f;
        float restitution = 0.05f;
        float linearDamping = 0.25f;
        float angularDamping = 0.4f;
        string preset = presetOverride ?? "humanoid";

        if (authored is JsonElement json && json.ValueKind == JsonValueKind.Object)
        {
            if (json.TryGetProperty("friction", out JsonElement fEl)) friction = MathF.Max(0f, fEl.GetSingle());
            if (json.TryGetProperty("restitution", out JsonElement rEl)) restitution = Math.Clamp(rEl.GetSingle(), 0f, 1f);
            if (json.TryGetProperty("linear_damping", out JsonElement ldEl)) linearDamping = MathF.Max(0f, ldEl.GetSingle());
            if (json.TryGetProperty("angular_damping", out JsonElement adEl)) angularDamping = MathF.Max(0f, adEl.GetSingle());
            if (presetOverride is null && json.TryGetProperty("preset", out JsonElement pEl)) preset = pEl.GetString()!;

            if (json.TryGetProperty("bones", out JsonElement bonesEl) && bonesEl.ValueKind == JsonValueKind.Array && bonesEl.GetArrayLength() > 0)
            {
                return BuildAuthoredSpec(joints, aliases, bonesEl, json, friction, restitution, linearDamping, angularDamping);
            }
        }

        if (string.Equals(preset, "humanoid", StringComparison.OrdinalIgnoreCase)
            && TryBuildHumanoidSpec(joints, aliases, friction, restitution, linearDamping, angularDamping) is BuiltRagdollSpec humanoid)
        {
            return humanoid;
        }

        return BuildAutoHierarchySpec(joints, friction, restitution, linearDamping, angularDamping);
    }

    private static BuiltRagdollSpec BuildAuthoredSpec(
        IReadOnlyList<AnimationJointInfo> joints,
        IReadOnlyDictionary<string, string> aliases,
        JsonElement bonesEl,
        JsonElement rootJson,
        float friction,
        float restitution,
        float linearDamping,
        float angularDamping)
    {
        List<DynamicsRagdollBone> bones = [];
        List<uint> boneJoints = [];
        List<string> boneNames = [];
        foreach (JsonElement bEl in bonesEl.EnumerateArray())
        {
            int jIdx = ResolveJointIndex(joints, aliases, bEl.GetProperty("joint").GetString()!);
            if (jIdx < 0)
            {
                continue;
            }

            uint endJoint = DynamicsRagdollBone.NoEndJoint;
            if (bEl.TryGetProperty("end_joint", out JsonElement ejEl) && ejEl.ValueKind == JsonValueKind.String)
            {
                int resolvedEnd = ResolveJointIndex(joints, aliases, ejEl.GetString()!);
                if (resolvedEnd >= 0)
                {
                    endJoint = (uint)resolvedEnd;
                }
            }

            float length = bEl.TryGetProperty("length", out JsonElement lenEl) ? MathF.Max(0.05f, lenEl.GetSingle()) : 0.25f;
            float radius = bEl.TryGetProperty("radius", out JsonElement radEl) ? MathF.Max(0.02f, radEl.GetSingle()) : 0.08f;
            float halfDepth = bEl.TryGetProperty("half_depth", out JsonElement hdEl) ? MathF.Max(0.02f, hdEl.GetSingle()) : radius;
            float mass = bEl.TryGetProperty("mass", out JsonElement massEl) ? MathF.Max(0.1f, massEl.GetSingle()) : 4f;
            bool animated = bEl.TryGetProperty("animated", out JsonElement animEl) && animEl.GetBoolean();
            bool isBox = bEl.TryGetProperty("shape", out JsonElement shEl) && string.Equals(shEl.GetString(), "box", StringComparison.OrdinalIgnoreCase);

            DynamicsRagdollBone bone = isBox
                ? new DynamicsRagdollBone((uint)jIdx, endJoint, length, DynamicsRagdollShape.Box, radius, halfDepth, mass, animated)
                : endJoint != DynamicsRagdollBone.NoEndJoint
                    ? new DynamicsRagdollBone((uint)jIdx, endJoint, 0f, DynamicsRagdollShape.Capsule, radius, radius, mass, animated)
                    : new DynamicsRagdollBone((uint)jIdx, DynamicsRagdollBone.NoEndJoint, length, DynamicsRagdollShape.Capsule, radius, radius, mass, animated);
            bones.Add(bone);
            boneJoints.Add((uint)jIdx);
            boneNames.Add(joints[jIdx].Id);
        }

        List<DynamicsRagdollLink> links = [];
        if (rootJson.TryGetProperty("links", out JsonElement linksEl) && linksEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement lEl in linksEl.EnumerateArray())
            {
                int parent = lEl.GetProperty("parent").GetInt32();
                int child = lEl.GetProperty("child").GetInt32();
                if (parent < 0 || parent >= bones.Count || child < 0 || child >= bones.Count || parent == child)
                {
                    continue;
                }

                Vector3 axis = Vector3.UnitX;
                if (lEl.TryGetProperty("axis", out JsonElement axEl) && axEl.ValueKind == JsonValueKind.Array && axEl.GetArrayLength() == 3)
                {
                    Vector3 v = new(axEl[0].GetSingle(), axEl[1].GetSingle(), axEl[2].GetSingle());
                    if (v.LengthSquared() > 1e-6f)
                    {
                        axis = Vector3.Normalize(v);
                    }
                }

                float damping = lEl.TryGetProperty("damping", out JsonElement dEl) ? MathF.Max(0f, dEl.GetSingle()) : 1.5f;
                float minDeg = lEl.TryGetProperty("min_angle", out JsonElement minEl) ? minEl.GetSingle() : -30f;
                float maxDeg = lEl.TryGetProperty("max_angle", out JsonElement maxEl) ? maxEl.GetSingle() : 30f;
                bool isHinge = lEl.TryGetProperty("kind", out JsonElement kEl) && string.Equals(kEl.GetString(), "hinge", StringComparison.OrdinalIgnoreCase);
                DynamicsJointLimits limits = isHinge
                    ? DynamicsJointLimits.Hinge(minDeg * DegToRad, maxDeg * DegToRad, damping)
                    : DynamicsJointLimits.Cone(
                        (lEl.TryGetProperty("swing", out JsonElement swEl) ? Math.Clamp(swEl.GetSingle(), 1f, 175f) : 45f) * DegToRad,
                        minDeg * DegToRad,
                        maxDeg * DegToRad,
                        damping);
                links.Add(new DynamicsRagdollLink((uint)parent, (uint)child, axis, limits));
            }
        }
        else
        {
            InferLinksFromHierarchy(joints, boneJoints, links);
        }

        return new BuiltRagdollSpec(bones.ToArray(), links.ToArray(), boneJoints.ToArray(), boneNames.ToArray(), friction, restitution, linearDamping, angularDamping);
    }

    private static BuiltRagdollSpec? TryBuildHumanoidSpec(
        IReadOnlyList<AnimationJointInfo> joints,
        IReadOnlyDictionary<string, string> aliases,
        float friction,
        float restitution,
        float linearDamping,
        float angularDamping)
    {
        int hips = ResolveJointIndex(joints, aliases, "hips");
        int chest = ResolveJointIndex(joints, aliases, "chest");
        int head = ResolveJointIndex(joints, aliases, "head");
        if (hips < 0 || (chest < 0 && head < 0))
        {
            return null;
        }

        List<DynamicsRagdollBone> bones = [];
        List<uint> boneJoints = [];
        List<string> boneNames = [];
        List<DynamicsRagdollLink> links = [];
        Dictionary<int, int> jointToBone = [];

        int AddBone(int jIdx, int endIdx, float fallbackLen, float radius, float mass)
        {
            if (jIdx < 0 || jointToBone.ContainsKey(jIdx))
            {
                return jIdx >= 0 && jointToBone.TryGetValue(jIdx, out int existing) ? existing : -1;
            }

            DynamicsRagdollBone b = endIdx >= 0 && endIdx != jIdx
                ? DynamicsRagdollBone.Capsule((uint)jIdx, (uint)endIdx, radius, mass)
                : DynamicsRagdollBone.CapsuleAlong((uint)jIdx, fallbackLen, radius, mass);
            int idx = bones.Count;
            bones.Add(b);
            boneJoints.Add((uint)jIdx);
            boneNames.Add(joints[jIdx].Id);
            jointToBone[jIdx] = idx;
            return idx;
        }

        void LinkCone(int parentBone, int childBone, float swingDeg, float twistDeg, float damp = 1.5f)
        {
            if (parentBone >= 0 && childBone >= 0 && parentBone != childBone)
            {
                links.Add(new DynamicsRagdollLink(
                    (uint)parentBone,
                    (uint)childBone,
                    Vector3.UnitY,
                    DynamicsJointLimits.Cone(swingDeg * DegToRad, -twistDeg * DegToRad, twistDeg * DegToRad, damp)));
            }
        }

        void LinkHinge(int parentBone, int childBone, float minDeg, float maxDeg, float damp = 1.2f)
        {
            if (parentBone >= 0 && childBone >= 0 && parentBone != childBone)
            {
                links.Add(new DynamicsRagdollLink(
                    (uint)parentBone,
                    (uint)childBone,
                    Vector3.UnitX,
                    DynamicsJointLimits.Hinge(minDeg * DegToRad, maxDeg * DegToRad, damp)));
            }
        }

        int lArm = ResolveJointIndex(joints, aliases, "left_arm");
        int lFore = ResolveJointIndex(joints, aliases, "left_forearm");
        int lHand = ResolveJointIndex(joints, aliases, "left_hand");
        int rArm = ResolveJointIndex(joints, aliases, "right_arm");
        int rFore = ResolveJointIndex(joints, aliases, "right_forearm");
        int rHand = ResolveJointIndex(joints, aliases, "right_hand");
        int lThigh = ResolveJointIndex(joints, aliases, "left_thigh");
        int lShin = ResolveJointIndex(joints, aliases, "left_shin");
        int rThigh = ResolveJointIndex(joints, aliases, "right_thigh");
        int rShin = ResolveJointIndex(joints, aliases, "right_shin");

        int hipsBone = AddBone(hips, chest >= 0 ? chest : head, 0.25f, 0.14f, 14f);
        int chestBone = AddBone(chest, head, 0.30f, 0.14f, 16f);
        int headBone = AddBone(head, -1, 0.22f, 0.11f, 5f);
        LinkCone(hipsBone, chestBone, 30f, 25f, 2.0f);
        LinkCone(chestBone >= 0 ? chestBone : hipsBone, headBone, 40f, 35f, 1.5f);

        int torsoParent = chestBone >= 0 ? chestBone : hipsBone;
        int lArmBone = AddBone(lArm, lFore, 0.28f, 0.065f, 3.5f);
        int lForeBone = AddBone(lFore, lHand, 0.25f, 0.055f, 2.5f);
        LinkCone(torsoParent, lArmBone, 75f, 45f, 1.2f);
        LinkHinge(lArmBone, lForeBone, 0f, 130f, 1.0f);

        int rArmBone = AddBone(rArm, rFore, 0.28f, 0.065f, 3.5f);
        int rForeBone = AddBone(rFore, rHand, 0.25f, 0.055f, 2.5f);
        LinkCone(torsoParent, rArmBone, 75f, 45f, 1.2f);
        LinkHinge(rArmBone, rForeBone, 0f, 130f, 1.0f);

        int lThighBone = AddBone(lThigh, lShin, 0.40f, 0.09f, 8f);
        int lShinBone = AddBone(lShin, -1, 0.40f, 0.07f, 5f);
        LinkCone(hipsBone, lThighBone, 65f, 30f, 1.8f);
        LinkHinge(lThighBone, lShinBone, -135f, 0f, 1.2f);

        int rThighBone = AddBone(rThigh, rShin, 0.40f, 0.09f, 8f);
        int rShinBone = AddBone(rShin, -1, 0.40f, 0.07f, 5f);
        LinkCone(hipsBone, rThighBone, 65f, 30f, 1.8f);
        LinkHinge(rThighBone, rShinBone, -135f, 0f, 1.2f);

        return bones.Count >= 2
            ? new BuiltRagdollSpec(bones.ToArray(), links.ToArray(), boneJoints.ToArray(), boneNames.ToArray(), friction, restitution, linearDamping, angularDamping)
            : null;
    }

    private static BuiltRagdollSpec BuildAutoHierarchySpec(
        IReadOnlyList<AnimationJointInfo> joints,
        float friction,
        float restitution,
        float linearDamping,
        float angularDamping)
    {
        int count = Math.Min(joints.Count, 16);
        List<DynamicsRagdollBone> bones = new(count);
        List<uint> boneJoints = new(count);
        List<string> boneNames = new(count);

        for (int i = 0; i < count; i++)
        {
            // Find first direct child joint so capsules span naturally along the skeleton.
            uint endJoint = DynamicsRagdollBone.NoEndJoint;
            for (int c = 0; c < joints.Count; c++)
            {
                if (joints[c].Parent == (uint)i)
                {
                    endJoint = (uint)c;
                    break;
                }
            }

            float radius = i == 0 ? 0.12f : 0.07f;
            float mass = i == 0 ? 10f : 3.5f;
            DynamicsRagdollBone bone = endJoint != DynamicsRagdollBone.NoEndJoint
                ? DynamicsRagdollBone.Capsule((uint)i, endJoint, radius, mass)
                : DynamicsRagdollBone.CapsuleAlong((uint)i, 0.25f, radius, mass);
            bones.Add(bone);
            boneJoints.Add((uint)i);
            boneNames.Add(joints[i].Id);
        }

        List<DynamicsRagdollLink> links = [];
        InferLinksFromHierarchy(joints, boneJoints, links);
        return new BuiltRagdollSpec(bones.ToArray(), links.ToArray(), boneJoints.ToArray(), boneNames.ToArray(), friction, restitution, linearDamping, angularDamping);
    }

    private static void InferLinksFromHierarchy(
        IReadOnlyList<AnimationJointInfo> joints,
        IReadOnlyList<uint> boneJoints,
        List<DynamicsRagdollLink> links)
    {
        Dictionary<uint, uint> jointToBone = [];
        for (int i = 0; i < boneJoints.Count; i++)
        {
            jointToBone[boneJoints[i]] = (uint)i;
        }

        for (int b = 0; b < boneJoints.Count; b++)
        {
            uint cur = boneJoints[b];
            if (cur >= (uint)joints.Count)
            {
                continue;
            }

            uint parent = joints[(int)cur].Parent;
            int guard = 0;
            while (parent < (uint)joints.Count && guard++ < joints.Count)
            {
                if (jointToBone.TryGetValue(parent, out uint parentBone) && parentBone != (uint)b)
                {
                    links.Add(new DynamicsRagdollLink(
                        parentBone,
                        (uint)b,
                        Vector3.UnitY,
                        DynamicsJointLimits.Cone(50f * DegToRad, -30f * DegToRad, 30f * DegToRad, 1.5f)));
                    break;
                }

                parent = joints[(int)parent].Parent;
            }
        }
    }
}
