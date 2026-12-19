using System.Numerics;
using System.Text.Json;
using Rusty.Engine;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk.Presentation;

namespace RustyTales.Presentation.Scene;

/// <summary>
/// Draws a <c>model</c> asset whose <c>figure.kind</c> is <c>rigged_glb</c>: a
/// skinned glTF mesh with its own materials, animated by the Engine, sized to
/// the figure's height and turned by yaw, with named sockets on its joints.
/// </summary>
public sealed class RiggedGlbFigureRenderer(SceneServices services) : IFigureRenderer
{
    public string Kind => RendererKinds.RiggedGlb;

    public IFigure? Create(FigureRequest request)
    {
        RiggedGlbArt? art = services.Art.ModelFor(request.Resources, request.Asset, source => RiggedGlbArt.Load(services.Engine, services.Art.Library, source, request.Asset));
        if (art is null)
        {
            return null;
        }

        IAnimationService animation = services.Engine.Animation;
        ulong objectId = services.Ids.Objects.Take();
        Appearance appearance = animation.CreateAnimatedMeshAppearance(new AnimatedMeshAppearanceRequest(art.Mesh));
        AnimationInstance instance = animation.CreateInstance(new AnimationInstanceRequest(appearance, objectId));
        RiggedGlbFigure figure = new(animation, art, objectId, appearance, instance);
        figure.Paint(request.Palette ?? FigurePalette.Empty);
        return figure;
    }
}

/// <summary>
/// A rigged model figure's art, opened once per asset content: the Engine's
/// animated mesh, what the Engine read from it (bounds, clips, joints), the
/// asset's <c>figure</c> block (height, facing, clip map, sockets, palette)
/// and, once a palette paints it, the model's glTF material slots.
/// </summary>
public sealed class RiggedGlbArt : IDisposable
{
    private const float ToRadians = MathF.PI / 180f;

    private readonly Lazy<IReadOnlyList<GlbMaterialSlot>> _slots;

    private RiggedGlbArt(
        RenderResource mesh,
        AnimatedMeshInfo info,
        IReadOnlyDictionary<string, string> clips,
        IReadOnlyList<string> joints,
        float height,
        float facing,
        IReadOnlyDictionary<string, (string Clip, bool Loop)> clipMap,
        IReadOnlyDictionary<string, (string Joint, Transform Grip)> sockets,
        IReadOnlyDictionary<string, string> palette,
        Func<IReadOnlyList<GlbMaterialSlot>> readSlots)
    {
        Palette = palette;
        _slots = new Lazy<IReadOnlyList<GlbMaterialSlot>>(readSlots);
        Mesh = mesh;
        Info = info;
        Clips = clips;
        Joints = joints;
        Height = height;
        Facing = facing;
        ClipMap = clipMap;
        Sockets = sockets;
    }

    public RenderResource Mesh { get; }

    public AnimatedMeshInfo Info { get; }

    /// <summary>How tall the model is in its own units, from its lowest point to its highest.</summary>
    public float ModelHeight => MathF.Max(Info.BoundsMax.Y - Info.BoundsMin.Y, 1e-4f);

    /// <summary>The Engine's clip ID for each of the model's glTF animations, by animation name.</summary>
    public IReadOnlyDictionary<string, string> Clips { get; }

    /// <summary>Each clip's length in seconds, by clip ID, where the glTF gives one.</summary>
    public IReadOnlyDictionary<string, float> Lengths { get; init; } = new Dictionary<string, float>();

    /// <summary>The joint names of the model's skin, in the Engine's joint order.</summary>
    public IReadOnlyList<string> Joints { get; }

    /// <summary>How tall the figure stands, in cells.</summary>
    public float Height { get; }

    /// <summary>The yaw, in radians, that turns the model to face +Z.</summary>
    public float Facing { get; }

    public IReadOnlyDictionary<string, (string Clip, bool Loop)> ClipMap { get; }

    public IReadOnlyDictionary<string, (string Joint, Transform Grip)> Sockets { get; }

    /// <summary>The figure's own colours by zone (<c>figure.palette</c>); empty when it has none.</summary>
    public IReadOnlyDictionary<string, string> Palette { get; }

    /// <summary>The model's glTF materials, read from the file the first time a palette paints it.</summary>
    public IReadOnlyList<GlbMaterialSlot> Slots => _slots.Value;

    /// <summary>
    /// The Engine clip an animation plays, and whether it loops: the glTF
    /// animation its entry in <c>figure.clips</c> names, else the glTF
    /// animation of the same name, looping.
    /// </summary>
    public (string Clip, bool Loop)? ClipFor(string animation)
    {
        (string name, bool loop) = ClipMap.TryGetValue(animation, out (string Clip, bool Loop) mapped) ? mapped : (animation, true);
        return Clips.TryGetValue(name, out string? id) ? (id, loop) : null;
    }

    /// <summary>Opens the asset's model through the Engine; null when its module is no longer there.</summary>
    public static RiggedGlbArt? Load(IEngineContext engine, IModuleReader library, ModuleSource source, IDefinition asset)
    {
        string file = asset.Json.GetProperty("file").GetString()!;
        RenderResource? mesh = library.ReadModule(source.Location, bundle =>
        {
            using ContentReference reference = bundle.OpenReference(file);
            return engine.Animation.OpenAnimatedMeshFromContent(new AnimationContentRequest(reference));
        });
        if (mesh is null)
        {
            return null;
        }

        JsonElement figure = asset.Json.GetProperty("figure");
        float height = (float)figure.GetProperty("height").GetDouble();
        float facing = figure.TryGetProperty("facing", out JsonElement facingEl) ? (float)facingEl.GetDouble() * ToRadians : 0f;

        Dictionary<string, (string Clip, bool Loop)> clipMap = new(StringComparer.Ordinal);
        if (figure.TryGetProperty("clips", out JsonElement clipsEl))
        {
            foreach (JsonProperty entry in clipsEl.EnumerateObject())
            {
                string clip = entry.Value.GetProperty("clip").GetString()!;
                bool loop = !entry.Value.TryGetProperty("loop", out JsonElement loopEl) || loopEl.GetBoolean();
                clipMap[entry.Name] = (clip, loop);
            }
        }

        Dictionary<string, (string Joint, Transform Grip)> sockets = new(StringComparer.Ordinal);
        if (figure.TryGetProperty("sockets", out JsonElement socketsEl))
        {
            foreach (JsonProperty entry in socketsEl.EnumerateObject())
            {
                JsonElement socket = entry.Value;
                Vector3 offset = OptionalVec3(socket, "offset", Vector3.Zero);
                Vector3 rotation = OptionalVec3(socket, "rotation", Vector3.Zero);
                float scale = OptionalFloat(socket, "scale", 1f);
                Transform grip = new(offset, EulerDegreesToQuaternion(rotation), new Vector3(scale));
                sockets[entry.Name] = (socket.GetProperty("joint").GetString()!, grip);
            }
        }

        Dictionary<string, string> clips = new(StringComparer.Ordinal);
        Dictionary<string, float> lengths = new(StringComparer.Ordinal);
        foreach (AnimationClipInfo clip in engine.Animation.ReadClips(mesh).ToArray())
        {
            clips.TryAdd(string.IsNullOrEmpty(clip.Name) ? clip.Id : clip.Name, clip.Id);
            if (clip.HasDuration)
            {
                lengths[clip.Id] = clip.DurationSeconds;
            }
        }

        Dictionary<string, string> palette = new(StringComparer.Ordinal);
        if (figure.TryGetProperty("palette", out JsonElement paletteEl))
        {
            foreach (JsonProperty zone in paletteEl.EnumerateObject())
            {
                palette[zone.Name] = zone.Value.GetString()!;
            }
        }

        IReadOnlyList<GlbMaterialSlot> ReadSlots() =>
            library.ReadModule(source.Location, bundle => GlbMaterialSlot.Read(bundle.ReadBytes(file).Span)) ?? [];

        string[] joints = engine.Animation.ReadJoints(mesh).ToArray().Select(joint => joint.Id).ToArray();
        return new RiggedGlbArt(mesh, engine.Animation.ReadMeshInfo(mesh), clips, joints, height, facing, clipMap, sockets, palette, ReadSlots) { Lengths = lengths };
    }

    public void Dispose() => Mesh.Dispose();

    private static float OptionalFloat(JsonElement obj, string name, float fallback) =>
        obj.TryGetProperty(name, out JsonElement el) ? (float)el.GetDouble() : fallback;

    private static Vector3 OptionalVec3(JsonElement obj, string name, Vector3 fallback) =>
        obj.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.Array && el.GetArrayLength() >= 3
            ? new Vector3((float)el[0].GetDouble(), (float)el[1].GetDouble(), (float)el[2].GetDouble())
            : fallback;

    private static Quaternion EulerDegreesToQuaternion(Vector3 deg) =>
        Quaternion.CreateFromYawPitchRoll(deg.Y * ToRadians, deg.X * ToRadians, deg.Z * ToRadians);
}

/// <summary>One rigged model on screen: its animated appearance and the Engine animation instance posing it.</summary>
public sealed class RiggedGlbFigure : IFigure
{
    private const float FadeSeconds = 0.15f;

    private readonly IAnimationService _animation;
    private readonly RiggedGlbArt _art;
    private readonly ulong _objectId;
    private readonly Appearance _appearance;
    private AnimationInstance? _instance;
    private string? _clip;
    private bool _loop;
    private Vector3 _ground;
    private bool _faceRight = true;
    private string _paintedSignature = "";
    private bool _paintedAny;

    internal RiggedGlbFigure(IAnimationService animation, RiggedGlbArt art, ulong objectId, Appearance appearance, AnimationInstance instance)
    {
        _animation = animation;
        _art = art;
        _objectId = objectId;
        _appearance = appearance;
        _instance = instance;
        Placement = Place(new FigurePose(Vector3.Zero, 0f, true));
    }

    public string Kind => RendererKinds.RiggedGlb;

    public float Height => _art.Height;

    public bool Solid => true;

    public bool FacesRight => true;

    public Transform Placement { get; private set; }

    /// <summary>The clip it is playing, if any.</summary>
    public string? Clip => _clip;

    public bool HasAnimation(string animation) => _art.ClipFor(animation) is not null;

    public void Play(string animation, bool? loop = null)
    {
        if (_instance is null || _art.ClipFor(animation) is not var (clip, authoredLoop))
        {
            return;
        }

        bool repeat = loop ?? authoredLoop;
        if (repeat && _loop && _clip == clip)
        {
            return;
        }

        // The first clip snaps in; later ones cross-fade from the pose before.
        float fade = _clip is null ? 0f : FadeSeconds;
        _clip = clip;
        _loop = repeat;
        _animation.SetPlayback(new AnimationPlaybackRequest(
            _instance,
            AnimationPlaybackKind.Play,
            clip,
            repeat ? AnimationLoopMode.Repeat : AnimationLoopMode.Once,
            1f,
            1f,
            true,
            fade,
            fade > 0f,
            0f));
    }

    public IReadOnlyList<ulong> Objects => [_objectId];

    public void PlayTimed(string animation, float durationSeconds, float elapsedSeconds)
    {
        if (_instance is null || _art.ClipFor(animation) is not var (clip, _))
        {
            return;
        }

        // The clip plays once over the phase: sped up or slowed to its length, and joined where the phase already is.
        float length = _art.Lengths.GetValueOrDefault(clip);
        float speed = length > 0f && durationSeconds > 0f ? length / durationSeconds : 1f;
        float joined = durationSeconds > 0f ? Math.Clamp(elapsedSeconds / durationSeconds, 0f, 1f) : 1f;
        float fade = _clip is null ? 0f : MathF.Min(FadeSeconds, durationSeconds * 0.5f);
        _clip = clip;
        _loop = false;
        _animation.SetPlayback(new AnimationPlaybackRequest(
            _instance,
            AnimationPlaybackKind.Play,
            clip,
            AnimationLoopMode.Once,
            speed,
            1f,
            true,
            fade,
            fade > 0f,
            joined));
    }

    public Transform Place(FigurePose pose)
    {
        _faceRight = pose.FaceRight;
        _ground = pose.Ground;
        float scale = _art.Height * pose.Scale / _art.ModelHeight;

        // Stand the model's lowest point on the ground, turned so its front faces the pose's yaw.
        Vector3 at = pose.Ground + new Vector3(0f, -_art.Info.BoundsMin.Y * scale, 0f);
        Quaternion turn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, pose.Yaw + _art.Facing);
        Placement = new Transform(at, turn, new Vector3(scale));
        return Placement;
    }

    public void Wear(IReadOnlyDictionary<string, int> wardrobe, List<IDisposable> retired)
    {
    }

    public IReadOnlyDictionary<string, string> Palette { get; private set; } = FigurePalette.Empty;

    /// <summary>
    /// Paints the model's materials with its own palette and
    /// <paramref name="palette"/> over it, through the Engine's per-appearance
    /// material factors (the textures still multiply them). A figure no
    /// palette has painted makes no call, and an unchanged palette none again.
    /// </summary>
    public void Paint(IReadOnlyDictionary<string, string> palette)
    {
        IReadOnlyDictionary<string, string> merged = FigurePalette.Merge(_art.Palette, palette);
        string signature = FigurePalette.Signature(merged);
        if (signature == _paintedSignature)
        {
            return;
        }

        _paintedSignature = signature;
        Palette = merged;
        MeshMaterialFactors[] factors = merged.Count == 0 ? [] : GlbMaterialSlot.PaintAll(_art.Slots, merged);
        if (factors.Length == 0 && !_paintedAny)
        {
            return;
        }

        _animation.UpdateAnimatedMeshMaterialFactors(new AnimatedMeshMaterialFactorsRequest(_appearance, factors));
        _paintedAny = factors.Length > 0;
    }

    public void Emit(bool visible, SceneFacts facts)
    {
        facts.Appearances.Add(new AppearanceFact(_objectId, false, 0, Placement, _appearance, visible, RenderLayer.Scene));
    }

    // The Engine steps the skeleton itself.
    public bool Tick(PlaybackFrames frames) => false;

    public FigureSocket? Socket(string name)
    {
        string joint;
        Transform grip;
        if (_art.Sockets.TryGetValue(name, out (string Joint, Transform Grip) authored))
        {
            (joint, grip) = authored;
        }
        else
        {
            joint = name;
            grip = new Transform(Vector3.Zero, Quaternion.Identity, Vector3.One);
        }

        int index = IndexOf(joint);
        return index < 0 ? null : new FigureSocket(_objectId, joint, index, Vector3.Zero, grip, _instance);
    }

    public Vector3 Anchor(string? socket)
    {
        if (!string.IsNullOrEmpty(socket)
            && Socket(socket) is FigureSocket held
            && _instance is not null
            && _animation.ReadJointPose(_instance) is { Reported: true } pose
            && held.JointIndex < pose.Joints.Length)
        {
            Transform joint = pose.Joints.Span[held.JointIndex].World;
            return joint.Translation + Vector3.Transform(held.Grip.Translation * joint.Scale, joint.Rotation);
        }

        return BillboardFigure.BodyAnchor(_ground, Placement.Scale.Y * _art.ModelHeight, _faceRight, socket);
    }

    public void Retire(List<IDisposable> retired)
    {
        // The instance ends at once, letting go of its object ID; the appearance waits for the next publish.
        _instance?.Dispose();
        _instance = null;
        retired.Add(_appearance);
    }

    private int IndexOf(string joint)
    {
        for (int i = 0; i < _art.Joints.Count; i++)
        {
            if (string.Equals(_art.Joints[i], joint, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }
}
