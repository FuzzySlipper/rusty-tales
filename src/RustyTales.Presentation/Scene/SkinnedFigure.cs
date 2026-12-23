using System.Numerics;
using System.Text.Json;
using Rusty.Engine;
using RustyTales.Sdk.Presentation;

namespace RustyTales.Presentation.Scene;

/// <summary>
/// What a <c>figure</c> block and its mesh say about playing a skinned
/// figure, whichever way its mesh was made: how tall it stands, which way it
/// faces, its clips and its sockets.
/// </summary>
/// <param name="Height">How tall the figure stands, in cells.</param>
/// <param name="Facing">The yaw, in radians, that turns the model to face +Z.</param>
/// <param name="Clips">The Engine's clip ID by clip name.</param>
/// <param name="Lengths">Each clip's length in seconds, by clip ID, where the model gives one.</param>
/// <param name="ClipMap">The authored clip for an animation, and whether it loops.</param>
/// <param name="Sockets">The authored joint and grip for a socket name.</param>
public sealed record SkinnedModel(
    float Height,
    float Facing,
    IReadOnlyDictionary<string, string> Clips,
    IReadOnlyDictionary<string, float> Lengths,
    IReadOnlyDictionary<string, (string Clip, bool Loop)> ClipMap,
    IReadOnlyDictionary<string, (string Joint, Transform Grip)> Sockets)
{
    private const float ToRadians = MathF.PI / 180f;

    /// <summary>
    /// The Engine clip an animation plays, and whether it loops: the clip its
    /// entry in <c>figure.clips</c> names, else the model's clip of the same
    /// name, looping.
    /// </summary>
    public (string Clip, bool Loop)? ClipFor(string animation)
    {
        (string name, bool loop) = ClipMap.TryGetValue(animation, out (string Clip, bool Loop) mapped) ? mapped : (animation, true);
        return Clips.TryGetValue(name, out string? id) ? (id, loop) : null;
    }

    public static float ReadFacing(JsonElement figure) =>
        figure.TryGetProperty("facing", out JsonElement facing) ? (float)facing.GetDouble() * ToRadians : 0f;

    /// <summary>Reads a block of <c>{ animation: { clip, loop } }</c> into <paramref name="target"/>, over what is there.</summary>
    public static void ReadClipMap(JsonElement block, string property, Dictionary<string, (string Clip, bool Loop)> target)
    {
        if (!block.TryGetProperty(property, out JsonElement clips))
        {
            return;
        }

        foreach (JsonProperty entry in clips.EnumerateObject())
        {
            bool loop = !entry.Value.TryGetProperty("loop", out JsonElement loopEl) || loopEl.GetBoolean();
            target[entry.Name] = (entry.Value.GetProperty("clip").GetString()!, loop);
        }
    }

    /// <summary>Reads a block of <c>{ socket: { joint, offset, rotation, scale } }</c> into <paramref name="target"/>, over what is there.</summary>
    public static void ReadSockets(JsonElement block, string property, Dictionary<string, (string Joint, Transform Grip)> target)
    {
        if (!block.TryGetProperty(property, out JsonElement sockets))
        {
            return;
        }

        foreach (JsonProperty entry in sockets.EnumerateObject())
        {
            JsonElement socket = entry.Value;
            Vector3 degrees = Vector(socket, "rotation");
            Quaternion rotation = Quaternion.CreateFromYawPitchRoll(degrees.Y * ToRadians, degrees.X * ToRadians, degrees.Z * ToRadians);
            float scale = socket.TryGetProperty("scale", out JsonElement scaleEl) ? (float)scaleEl.GetDouble() : 1f;
            target[entry.Name] = (socket.GetProperty("joint").GetString()!, new Transform(Vector(socket, "offset"), rotation, new Vector3(scale)));
        }
    }

    private static Vector3 Vector(JsonElement block, string name) =>
        block.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.Array && el.GetArrayLength() >= 3
            ? new Vector3((float)el[0].GetDouble(), (float)el[1].GetDouble(), (float)el[2].GetDouble())
            : Vector3.Zero;
}

/// <summary>A skinned mesh and what the Engine read from it. A figure whose wardrobe rebuilds its mesh has a new one.</summary>
public sealed record SkinnedMesh(RenderResource Mesh, AnimatedMeshInfo Info, IReadOnlyList<AnimationJointInfo> JointInfos)
{
    /// <summary>The joint names of the mesh's skin, in the Engine's joint order.</summary>
    public IReadOnlyList<string> Joints { get; } = JointInfos.Select(joint => joint.Id).ToArray();

    /// <summary>How tall the mesh is in its own units, from its lowest point to its highest.</summary>
    public float ModelHeight => MathF.Max(Info.BoundsMax.Y - Info.BoundsMin.Y, 1e-4f);

    public static SkinnedMesh Read(IAnimationService animation, RenderResource mesh) =>
        new(mesh, animation.ReadMeshInfo(mesh), animation.ReadJoints(mesh).ToArray());
}

/// <summary>
/// A skinned mesh on screen: its animated appearance and the Engine animation
/// instance posing it, with clips, timed action phases, hidden parts, sockets,
/// placement and the hit flash. The kinds differ only in where the mesh comes
/// from and what may change it (<see cref="RiggedGlbFigure"/> is painted,
/// <see cref="ParahumanFigure"/> changes clothes).
/// </summary>
public abstract class SkinnedFigure : IFigure
{
    private const float FadeSeconds = 0.15f;
    private const float HitFlashStrength = 2.4f;

    private readonly SkinnedModel _model;
    private readonly ulong _objectId;
    private Appearance _appearance;
    private AnimationInstance? _instance;
    private string? _clip;
    private string? _requestedAnimation;
    private bool _loop;
    private bool _paused;
    private Vector3 _ground;
    private Quaternion? _orientation;
    private bool _faceRight = true;
    private bool _factorsSet;
    private HashSet<string> _hiddenParts = new(StringComparer.OrdinalIgnoreCase);
    private bool _poseOverridden;
    private Dictionary<string, string> _clipOverrides = new(StringComparer.Ordinal);

    private protected SkinnedFigure(IAnimationService animation, SkinnedModel model, SkinnedMesh body, ulong objectId)
    {
        Animation = animation;
        _model = model;
        _objectId = objectId;
        Body = body;
        _appearance = animation.CreateAnimatedMeshAppearance(new AnimatedMeshAppearanceRequest(body.Mesh));
        _instance = animation.CreateInstance(new AnimationInstanceRequest(_appearance, objectId));
        Placement = Place(new FigurePose(Vector3.Zero, 0f, true));
    }

    public abstract string Kind { get; }

    private protected IAnimationService Animation { get; }

    private protected SkinnedMesh Body { get; private set; }

    public float Height => _model.Height;

    public bool Solid => true;

    public bool FacesRight => true;

    public Transform Placement { get; private set; }

    public IReadOnlyList<ulong> Objects => [_objectId];

    /// <summary>The clip it is playing, if any.</summary>
    public string? Clip => _clip;

    public IReadOnlySet<string> HiddenParts => _hiddenParts;

    public IReadOnlyDictionary<string, string> ClipOverrides => _clipOverrides;

    public AnimationInstance? AnimationInstance => _instance;

    public IReadOnlyList<AnimationJointInfo> RigJoints => Body.JointInfos;

    public virtual IReadOnlyDictionary<string, string> PartJointAliases => FigurePalette.Empty;

    public virtual IReadOnlyDictionary<string, string> Palette => FigurePalette.Empty;

    public bool IsHitFlashing { get; private set; }

    public bool HasAnimation(string animation) => _model.ClipFor(ResolveAnimationName(animation)) is not null;

    public void SetHiddenParts(IEnumerable<string> parts)
    {
        HashSet<string> next = new(parts.Where(part => !string.IsNullOrWhiteSpace(part)).Select(part => part.Trim()), StringComparer.OrdinalIgnoreCase);
        if (next.SetEquals(_hiddenParts))
        {
            return;
        }

        _hiddenParts = next;
        ApplyHiddenParts();
    }

    public void SetClipOverrides(IReadOnlyDictionary<string, string> overrides)
    {
        if (overrides.Count == _clipOverrides.Count
            && overrides.All(entry => _clipOverrides.TryGetValue(entry.Key, out string? current) && string.Equals(current, entry.Value, StringComparison.Ordinal)))
        {
            return;
        }

        _clipOverrides = new Dictionary<string, string>(overrides, StringComparer.Ordinal);
        if (_loop && _requestedAnimation is string animation)
        {
            Play(animation, loop: true);
        }
    }

    public void Play(string animation, bool? loop = null)
    {
        _requestedAnimation = animation;
        if (_model.ClipFor(ResolveAnimationName(animation)) is not var (clip, authoredLoop))
        {
            return;
        }

        bool repeat = loop ?? authoredLoop;
        if (repeat && _loop && _clip == clip)
        {
            return;
        }

        // The first clip snaps in; later ones cross-fade from the pose before.
        StartClip(clip, repeat, speed: 1f, fade: _clip is null ? 0f : FadeSeconds, joined: 0f);
    }

    public void PlayTimed(string animation, float durationSeconds, float elapsedSeconds)
    {
        _requestedAnimation = animation;
        if (_model.ClipFor(ResolveAnimationName(animation)) is not var (clip, _))
        {
            return;
        }

        // The clip plays once over the phase: sped up or slowed to its length, and joined where the phase already is.
        float length = _model.Lengths.GetValueOrDefault(clip);
        float speed = length > 0f && durationSeconds > 0f ? length / durationSeconds : 1f;
        float joined = durationSeconds > 0f ? Math.Clamp(elapsedSeconds / durationSeconds, 0f, 1f) : 1f;
        StartClip(clip, repeat: false, speed, fade: _clip is null ? 0f : MathF.Min(FadeSeconds, durationSeconds * 0.5f), joined);
    }

    public Transform Place(FigurePose pose)
    {
        _faceRight = pose.FaceRight;
        _ground = pose.Ground;
        float scale = _model.Height * pose.Scale / Body.ModelHeight;
        Placement = pose.ResolveSolidPlacement(Body.Info.BoundsMin.Y, scale, _model.Facing, out _orientation);
        return Placement;
    }

    public virtual void Wear(IReadOnlyDictionary<string, int> wardrobe, List<IDisposable> retired)
    {
    }

    public virtual void Paint(IReadOnlyDictionary<string, string> palette)
    {
    }

    /// <summary>Glows white in every material while <paramref name="active"/>, then shows the figure's own colours again (#11956).</summary>
    public void SetHitFlash(bool active)
    {
        if (IsHitFlashing == active)
        {
            return;
        }

        IsHitFlashing = active;
        ApplyMaterialFactors();
    }

    public bool IsPaused => _paused;

    public void SetPaused(bool paused)
    {
        if (_paused == paused)
        {
            return;
        }

        _paused = paused;
        if (_instance is null || _clip is null)
        {
            return;
        }

        Animation.SetPlayback(new AnimationPlaybackRequest(
            _instance,
            paused ? AnimationPlaybackKind.Pause : AnimationPlaybackKind.Resume,
            _clip,
            _loop ? AnimationLoopMode.Repeat : AnimationLoopMode.Once,
            1f,
            1f,
            false,
            0f,
            false,
            0f));
    }

    public void Emit(bool visible, SceneFacts facts)
    {
        facts.Appearances.Add(new AppearanceFact(_objectId, false, 0, Placement, _appearance, visible, facts.Layer));
    }

    // The Engine steps the skeleton itself.
    public bool Tick(PlaybackFrames frames) => false;

    public FigureSocket? Socket(string name)
    {
        (string joint, Transform grip) = _model.Sockets.TryGetValue(name, out (string Joint, Transform Grip) authored)
            ? authored
            : (DefaultJoint(name) ?? name, new Transform(Vector3.Zero, Quaternion.Identity, Vector3.One));
        for (int index = 0; index < Body.Joints.Count; index++)
        {
            if (string.Equals(Body.Joints[index], joint, StringComparison.Ordinal))
            {
                return new FigureSocket(_objectId, joint, index, Vector3.Zero, grip, _instance);
            }
        }

        return null;
    }

    public Vector3 Anchor(string? socket)
    {
        if (!string.IsNullOrEmpty(socket)
            && Socket(socket) is FigureSocket held
            && _instance is not null
            && Animation.ReadJointPose(_instance) is { Reported: true } pose
            && held.JointIndex < pose.Joints.Length)
        {
            // Compose live model-space joint pose against current Placement so same-frame moves/pitches never lag (#12001).
            Transform joint = FigurePose.Compose(Placement, pose.Joints.Span[held.JointIndex].Model);
            return joint.Translation + Vector3.Transform(held.Grip.Translation * joint.Scale, joint.Rotation);
        }

        return FigurePose.ResolveSolidAnchor(_ground, Placement.Scale.Y * Body.ModelHeight, _faceRight, _orientation, socket);
    }

    public virtual void Retire(List<IDisposable> retired)
    {
        // The instance ends at once, letting go of its object ID; the appearance waits for the next publish.
        _instance?.Dispose();
        _instance = null;
        retired.Add(_appearance);
    }

    private protected bool Retired => _instance is null;

    /// <summary>The joint a socket name stands for when the figure block doesn't author it, or null for the joint of that name.</summary>
    private protected virtual string? DefaultJoint(string socket) => null;

    /// <summary>The factors that paint the figure's own colours, by material slot; none when it isn't painted.</summary>
    private protected virtual IReadOnlyList<MeshMaterialFactors> PaintedFactors() => [];

    private protected virtual JointOverride[] HiddenPartPose(IReadOnlySet<string> hidden) =>
        FigurePartMask.BuildCollapseOverrides(Body.Joints, null, null, hidden);

    /// <summary>Sets the painted factors, with the hit flash over them while it lasts.</summary>
    private protected void ApplyMaterialFactors()
    {
        IReadOnlyList<MeshMaterialFactors> factors = PaintedFactors();
        if (IsHitFlashing)
        {
            Dictionary<uint, MeshMaterialFactors> painted = factors.ToDictionary(factor => factor.MaterialSlot);
            factors = Enumerable.Range(0, (int)Body.Info.MaterialCount)
                .Select(slot => painted.GetValueOrDefault((uint)slot) with
                {
                    MaterialSlot = (uint)slot,
                    OverrideEmission = true,
                    EmissiveFactor = Vector3.One,
                    EmissiveStrength = HitFlashStrength,
                })
                .ToArray();
        }

        if (factors.Count == 0 && !_factorsSet)
        {
            return;
        }

        Animation.UpdateAnimatedMeshMaterialFactors(new AnimatedMeshMaterialFactorsRequest(_appearance, factors.ToArray()));
        _factorsSet = factors.Count > 0;
    }

    /// <summary>
    /// Puts the figure on another mesh of the same rig, still playing its
    /// clip, with its hidden parts and colours. The old instance ends at once
    /// so the object ID is free; the old appearance waits for the next publish.
    /// </summary>
    private protected void ChangeBody(SkinnedMesh body, List<IDisposable> retired)
    {
        Appearance appearance = Animation.CreateAnimatedMeshAppearance(new AnimatedMeshAppearanceRequest(body.Mesh));
        _instance?.Dispose();
        retired.Add(_appearance);
        Body = body;
        _appearance = appearance;
        _instance = Animation.CreateInstance(new AnimationInstanceRequest(appearance, _objectId));
        _poseOverridden = false;
        _factorsSet = false;
        if (_clip is string clip)
        {
            StartClip(clip, _loop, speed: 1f, fade: 0f, joined: 0f);
        }

        ApplyHiddenParts();
        ApplyMaterialFactors();
    }

    private string ResolveAnimationName(string animation) =>
        _clipOverrides.TryGetValue(animation, out string? replacement) && _model.ClipFor(replacement) is not null
            ? replacement
            : animation;

    private void StartClip(string clip, bool repeat, float speed, float fade, float joined)
    {
        if (_instance is null)
        {
            return;
        }

        _clip = clip;
        _loop = repeat;
        _paused = false;
        Animation.SetPlayback(new AnimationPlaybackRequest(
            _instance,
            AnimationPlaybackKind.Play,
            clip,
            repeat ? AnimationLoopMode.Repeat : AnimationLoopMode.Once,
            speed,
            1f,
            true,
            fade,
            fade > 0f,
            joined));
    }

    private void ApplyHiddenParts()
    {
        if (_instance is null)
        {
            return;
        }

        JointOverride[] overrides = HiddenPartPose(_hiddenParts);
        if (overrides.Length == 0 && !_poseOverridden)
        {
            return;
        }

        Animation.SetPose(new AnimationPoseRequest(_instance, ReadOnlyMemory<TwoBoneIk>.Empty, overrides));
        _poseOverridden = overrides.Length > 0;
    }
}
