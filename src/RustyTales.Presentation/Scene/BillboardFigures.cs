using System.Numerics;
using Rusty.Engine;
using RustyTales.Sdk.Presentation;

namespace RustyTales.Presentation.Scene;

/// <summary>Draws a sheet as a flat figure turned to the camera (<see cref="SpriteArt"/>).</summary>
public sealed class BillboardFigureRenderer(SceneServices services) : IFigureRenderer
{
    public string Kind => RendererKinds.Billboard;

    public IFigure? Create(FigureRequest request)
    {
        if (services.Art.SpriteArtOf(request.Resources, request.Asset) is not SpriteArt art)
        {
            return null;
        }

        BillboardMode mode = request.Billboard == FigureBillboard.Facing ? BillboardMode.Spherical : BillboardMode.Cylindrical;
        return art.IsLit
            ? new BillboardFigure(art, services.Eye, mode, services.Ids.Objects.Take())
            : new BillboardFigure(art, art.CreateFigure(mode), services.Eye, mode, services.Ids.Objects.Take());
    }
}

/// <summary>
/// A sheet figure: an unlit Engine sprite appearance + playback when unlit,
/// or a camera-oriented lit PBR quad selecting frames from <see cref="SpriteArt.LitFrameAppearance"/>
/// when the sheet enables <c>lit</c> or <c>normal</c>.
/// </summary>
public sealed class BillboardFigure : IFigure
{
    private readonly SpriteArt _art;
    private readonly Appearance? _appearance;
    private readonly SceneEye? _eye;
    private readonly BillboardMode _billboardMode;
    private readonly ulong _objectId;
    private SpritePlayback? _playback;
    private string? _animation;
    private bool _faceRight = true;
    private float _height;
    private float _poseScale = 1f;
    private bool _hitFlash;

    // Lit-quad animation state (used only when _art.IsLit is true).
    private SpritePlaybackFrame[]? _litFrames;
    private bool _litLoop = true;
    private double _litElapsed;
    private int _litFrameIndex;

    internal BillboardFigure(SpriteArt art, Appearance appearance, SceneEye eye, BillboardMode mode, ulong objectId)
    {
        _art = art;
        _appearance = appearance;
        _eye = eye;
        _billboardMode = mode;
        _objectId = objectId;
        _faceRight = art.FacesRight;
        _height = art.Height;
        Placement = new Transform(Vector3.Zero, Quaternion.Identity, art.Scale(art.FacesRight));
    }

    internal BillboardFigure(SpriteArt art, SceneEye eye, BillboardMode mode, ulong objectId)
    {
        _art = art;
        _eye = eye;
        _billboardMode = mode;
        _objectId = objectId;
        _faceRight = art.FacesRight;
        _height = art.Height;
        Placement = new Transform(Vector3.Zero, Quaternion.Identity, Vector3.One);
    }

    public string Kind => RendererKinds.Billboard;

    public float Height => _art.Height;

    public bool Solid => false;

    public bool FacesRight => _art.FacesRight;

    public Transform Placement { get; private set; }

    public SpriteArt Art => _art;

    /// <summary>The currently active animation name, or null when none has been started.</summary>
    public string? ActiveAnimation => _animation;

    public bool HasAnimation(string animation) => _art.Animations.Contains(animation);

    public float? AnimationDuration(string animation)
    {
        if (!_art.TryGetAnimation(animation, out SpritePlaybackFrame[] frames, out _) || frames.Length == 0)
        {
            return null;
        }

        double total = 0;
        for (int i = 0; i < frames.Length; i++)
        {
            total += Math.Max(1e-4, frames[i].DurationSeconds);
        }

        return (float)total;
    }

    public void Play(string animation, bool? loop = null)
    {
        if (!HasAnimation(animation))
        {
            return;
        }

        if (_art.IsLit)
        {
            if (!_art.TryGetAnimation(animation, out SpritePlaybackFrame[] frames, out bool defaultLoop) || frames.Length == 0)
            {
                return;
            }

            bool shouldLoop = loop ?? defaultLoop;
            if (_litFrames is not null && _animation == animation && _litLoop && shouldLoop)
            {
                return;
            }

            _animation = animation;
            _litFrames = frames;
            _litLoop = shouldLoop;
            _litElapsed = 0;
            _litFrameIndex = (int)frames[0].FrameId;
            return;
        }

        if (_playback is not null && _animation == animation && _art.Loops(animation))
        {
            return;
        }

        // A sheet's animation says whether it loops; the frames are its own.
        if (_appearance is not null && _art.Play(_appearance, animation) is SpritePlayback next)
        {
            _playback?.Dispose();
            _playback = next;
            _animation = animation;
        }
    }

    public IReadOnlyList<ulong> Objects => [_objectId];

    public void PlayTimed(string animation, float durationSeconds, float elapsedSeconds)
    {
        if (!_art.IsLit)
        {
            Play(animation, loop: false);
            return;
        }

        if (!_art.TryGetAnimation(animation, out SpritePlaybackFrame[] frames, out _) || frames.Length == 0)
        {
            return;
        }

        _animation = animation;
        _litFrames = frames;
        _litLoop = false;
        double total = Math.Max(0, durationSeconds);
        double clamped = Math.Clamp(elapsedSeconds, 0, total);
        if (total <= 0)
        {
            _litFrameIndex = (int)frames[^1].FrameId;
            _litElapsed = 0;
            return;
        }

        int step = Math.Clamp((int)Math.Floor((clamped / total) * frames.Length), 0, frames.Length - 1);
        _litFrameIndex = (int)frames[step].FrameId;
        _litElapsed = clamped;
    }

    public Transform Place(FigurePose pose)
    {
        _faceRight = pose.FaceRight;
        _poseScale = pose.Scale;
        _height = _art.Height * pose.Scale;
        Placement = _art.IsLit
            ? new Transform(pose.Ground, Quaternion.Identity, new Vector3(pose.Scale))
            : new Transform(pose.Ground, Quaternion.Identity, _art.Scale(pose.FaceRight) * pose.Scale);
        return Placement;
    }

    public void Wear(IReadOnlyDictionary<string, int> wardrobe, List<IDisposable> retired)
    {
    }

    public bool IsHitFlashing => _hitFlash;

    public void SetHitFlash(bool active) => _hitFlash = active;

    public void Emit(bool visible, SceneFacts facts)
    {
        if (_hitFlash)
        {
            Quaternion rot = SpriteArt.BillboardRotation(Placement.Translation, _height, _eye!.Position, _billboardMode);
            Transform world = new(Placement.Translation, rot, new Vector3(_poseScale));
            bool mirrored = _faceRight != _art.FacesRight;
            Appearance flashAppearance = _art.HitFlashAppearance(_litFrameIndex, mirrored);
            facts.Appearances.Add(new AppearanceFact(_objectId, false, 0, world, flashAppearance, visible, RenderLayer.Scene));
            return;
        }

        if (_art.IsLit)
        {
            Quaternion rot = SpriteArt.BillboardRotation(Placement.Translation, _height, _eye!.Position, _billboardMode);
            Transform world = new(Placement.Translation, rot, new Vector3(_poseScale));
            bool mirrored = _faceRight != _art.FacesRight;
            Appearance litAppearance = _art.LitFrameAppearance(_litFrameIndex, mirrored);
            facts.Appearances.Add(new AppearanceFact(_objectId, false, 0, world, litAppearance, visible, RenderLayer.Scene));
            return;
        }

        facts.Appearances.Add(new AppearanceFact(_objectId, false, 0, Placement, _appearance!, visible, RenderLayer.Scene));
    }

    public bool Tick(PlaybackFrames frames)
    {
        if (_art.IsLit)
        {
            return AdvanceLitFrame(frames.DeltaSeconds);
        }

        return _playback is SpritePlayback playback && frames.Advance(playback);
    }

    private bool AdvanceLitFrame(double deltaSeconds)
    {
        if (_litFrames is null || _litFrames.Length <= 1 || deltaSeconds <= 0)
        {
            return false;
        }

        _litElapsed += deltaSeconds;
        double total = 0;
        for (int i = 0; i < _litFrames.Length; i++)
        {
            total += Math.Max(1e-4, _litFrames[i].DurationSeconds);
        }

        double t = _litLoop ? (_litElapsed % total) : Math.Min(_litElapsed, total);
        double accum = 0;
        int nextFrame = (int)_litFrames[^1].FrameId;
        for (int i = 0; i < _litFrames.Length; i++)
        {
            accum += Math.Max(1e-4, _litFrames[i].DurationSeconds);
            if (t < accum)
            {
                nextFrame = (int)_litFrames[i].FrameId;
                break;
            }
        }

        if (nextFrame == _litFrameIndex)
        {
            return false;
        }

        _litFrameIndex = nextFrame;
        return true;
    }

    public FigureSocket? Socket(string name) => null;

    public Vector3 Anchor(string? socket) => BodyAnchor(Placement.Translation, _height, _faceRight, socket);

    /// <summary>A point on a figure standing on <paramref name="ground"/>, <paramref name="h"/> cells tall, for a socket it has no joint for.</summary>
    internal static Vector3 BodyAnchor(Vector3 ground, float h, bool faceRight, string? socket)
    {
        float sign = faceRight ? 1f : -1f;
        Vector3 local = (socket?.Trim().ToLowerInvariant()) switch
        {
            "hand_r" or "weapon_r" => new Vector3(sign * h * 0.24f, h * 0.56f, 0.04f),
            "hand_l" or "weapon_l" or "offhand" => new Vector3(-sign * h * 0.22f, h * 0.54f, 0.04f),
            "head" => new Vector3(0f, h * 0.86f, 0.02f),
            _ => new Vector3(0f, h * 0.55f, 0.02f),
        };
        return ground + local;
    }

    public void Retire(List<IDisposable> retired)
    {
        // Creation order: appearance before playback, so reverse-order release tears down playbacks before appearances.
        if (_appearance is not null)
        {
            retired.Add(_appearance);
        }

        if (_playback is not null)
        {
            retired.Add(_playback);
            _playback = null;
        }
    }
}
