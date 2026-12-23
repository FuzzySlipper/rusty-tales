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
            ? new BillboardFigure(art, services.Eye, mode, services.Ids.Objects.Take(), request.AnimationOverrides)
            : new BillboardFigure(art, art.CreateFigure(mode), services.Eye, mode, services.Ids.Objects.Take(), request.AnimationOverrides);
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
    private readonly IReadOnlyDictionary<string, SheetAnimationClip>? _animationOverrides;
    private SheetPlayback? _playback;
    private string? _animation;
    private bool _faceRight = true;
    private float _height;
    private float _poseScale = 1f;
    private bool _hitFlash;

    // Lit-quad animation state (used only when _art.IsLit is true).
    private SheetAnimationClip? _litClip;
    private double _litElapsedMs;
    private int _litFrameIndex;

    internal BillboardFigure(
        SpriteArt art,
        Appearance appearance,
        SceneEye eye,
        BillboardMode mode,
        ulong objectId,
        IReadOnlyDictionary<string, SheetAnimationClip>? animationOverrides = null)
    {
        _art = art;
        _appearance = appearance;
        _eye = eye;
        _billboardMode = mode;
        _objectId = objectId;
        _animationOverrides = animationOverrides;
        _faceRight = art.FacesRight;
        _height = art.Height;
        Placement = new Transform(Vector3.Zero, Quaternion.Identity, art.Scale(art.FacesRight));
    }

    internal BillboardFigure(
        SpriteArt art,
        SceneEye eye,
        BillboardMode mode,
        ulong objectId,
        IReadOnlyDictionary<string, SheetAnimationClip>? animationOverrides = null)
    {
        _art = art;
        _eye = eye;
        _billboardMode = mode;
        _objectId = objectId;
        _animationOverrides = animationOverrides;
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

    /// <summary>The currently active animation name, or null when none has been started (static frame 0).</summary>
    public string? ActiveAnimation => _animation;

    /// <summary>Default animation name (<c>"idle"</c> if declared, else the first declared animation, else null).</summary>
    public string? DefaultAnimation
    {
        get
        {
            if (HasAnimation("idle"))
            {
                return "idle";
            }

            if (_animationOverrides is { Count: > 0 })
            {
                return _animationOverrides.Keys.First();
            }

            return _art.DefaultAnimation;
        }
    }

    /// <summary>Currently displayed atlas frame index (0 when static fallback).</summary>
    public int CurrentFrame => _art.IsLit ? _litFrameIndex : (_playback?.CurrentFrame ?? 0);

    /// <summary>Whether the currently playing non-looping animation has reached its final frame.</summary>
    public bool IsAnimationComplete => _art.IsLit
        ? (_litClip is not null && SheetAnimationTiming.IsComplete(_litClip, _litElapsedMs))
        : (_playback?.IsComplete ?? false);

    public bool HasAnimation(string animation) =>
        (_animationOverrides is not null && _animationOverrides.ContainsKey(animation))
        || _art.Animations.Contains(animation);

    private bool TryResolveClip(string animation, out SheetAnimationClip clip)
    {
        if (_animationOverrides is not null && _animationOverrides.TryGetValue(animation, out SheetAnimationClip? overridden))
        {
            clip = overridden;
            return true;
        }

        return _art.TryGetClip(animation, out clip);
    }

    public float? AnimationDuration(string animation)
    {
        if (!TryResolveClip(animation, out SheetAnimationClip clip) || clip.Frames.Length == 0)
        {
            return null;
        }

        return (float)Math.Max(1e-4, clip.TotalDurationSeconds);
    }

    public void Play(string animation, bool? loop = null)
    {
        if (!TryResolveClip(animation, out SheetAnimationClip baseClip) || baseClip.Frames.Length == 0)
        {
            return;
        }

        SheetAnimationClip effective = loop is bool ov ? baseClip.WithLoop(ov) : baseClip;
        if (_art.IsLit)
        {
            if (_litClip is not null && _animation == animation && _litClip.Loop && effective.Loop)
            {
                return;
            }

            _animation = animation;
            _litClip = effective;
            _litElapsedMs = 0;
            _litFrameIndex = Math.Clamp(effective.Frames[0], 0, Math.Max(0, _art.FrameCount - 1));
            return;
        }

        if (_playback is not null && _animation == animation && _playback.Clip is { Loop: true } && effective.Loop)
        {
            return;
        }

        if (_appearance is not null)
        {
            SheetPlayback next = _art.PlaySheet(_appearance, effective);
            _playback?.Dispose();
            _playback = next;
            _animation = animation;
        }
    }

    public IReadOnlyList<ulong> Objects => [_objectId];

    public void PlayTimed(string animation, float durationSeconds, float elapsedSeconds)
    {
        if (!TryResolveClip(animation, out SheetAnimationClip clip) || clip.Frames.Length == 0)
        {
            return;
        }

        double total = Math.Max(0.0, durationSeconds);
        SheetAnimationClip timedClip = total > 0.0
            ? clip.WithLoop(false).ScaledToDuration(total)
            : clip.WithLoop(false);
        double clampedSeconds = total > 0.0
            ? Math.Clamp(elapsedSeconds, 0.0, total)
            : timedClip.TotalDurationSeconds;

        if (!_art.IsLit)
        {
            if (_appearance is not null)
            {
                SheetPlayback next = _art.PlaySheet(_appearance, timedClip);
                next.SeekToSeconds(clampedSeconds);
                _playback?.Dispose();
                _playback = next;
                _animation = animation;
            }

            return;
        }

        _animation = animation;
        _litClip = timedClip;
        _litElapsedMs = clampedSeconds * 1000.0;
        _litFrameIndex = Math.Clamp(
            SheetAnimationTiming.SampleFrame(_litClip, _litElapsedMs),
            0,
            Math.Max(0, _art.FrameCount - 1));
    }

    public void SeekAnimation(double elapsedSeconds)
    {
        double clampedMs = Math.Max(0.0, elapsedSeconds * 1000.0);
        if (_art.IsLit)
        {
            if (_litClip is null || _litClip.Frames.Length == 0)
            {
                return;
            }

            _litElapsedMs = clampedMs;
            _litFrameIndex = Math.Clamp(
                SheetAnimationTiming.SampleFrame(_litClip, _litElapsedMs),
                0,
                Math.Max(0, _art.FrameCount - 1));
            return;
        }

        _playback?.SeekToMs(clampedMs);
    }

    public void ShowStaticFrame(int frameIndex = 0)
    {
        int clamped = Math.Clamp(frameIndex, 0, Math.Max(0, _art.FrameCount - 1));
        _animation = null;
        if (_art.IsLit)
        {
            _litClip = null;
            _litElapsedMs = 0;
            _litFrameIndex = clamped;
            return;
        }

        if (_appearance is not null)
        {
            SheetPlayback next = _art.StaticFrame(_appearance, clamped);
            _playback?.Dispose();
            _playback = next;
        }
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
            Appearance flashAppearance = _art.HitFlashAppearance(CurrentFrame, mirrored);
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
            double dt = frames.DeltaSeconds > 0 ? frames.DeltaSeconds : frames.PresentDeltaSeconds;
            return AdvanceLitFrame(dt);
        }

        return _playback is SheetPlayback playback && playback.Tick(frames);
    }

    /// <summary>Deterministically advances the billboard animation by <paramref name="deltaSeconds"/>; returns true when the displayed frame changed.</summary>
    public bool Step(double deltaSeconds)
    {
        if (_art.IsLit)
        {
            return AdvanceLitFrame(deltaSeconds);
        }

        return _playback is SheetPlayback playback && playback.Step(deltaSeconds);
    }

    private bool AdvanceLitFrame(double deltaSeconds)
    {
        if (_litClip is null || _litClip.Frames.Length <= 1 || deltaSeconds <= 0)
        {
            return false;
        }

        _litElapsedMs += deltaSeconds * 1000.0;
        int nextFrame = Math.Clamp(SheetAnimationTiming.SampleFrame(_litClip, _litElapsedMs), 0, Math.Max(0, _art.FrameCount - 1));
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
