using System.Numerics;
using Rusty.Engine;
using RustyTales.Sdk.Presentation;

namespace RustyTales.Presentation.Scene;

/// <summary>
/// Draws a sheet of still views (<c>figure.kind: "directional_stills"</c>) as
/// an upright picture turned to the camera, showing the view that matches the
/// side the camera sees the figure from.
/// </summary>
public sealed class DirectionalStillsFigureRenderer(SceneServices services) : IFigureRenderer
{
    public string Kind => RendererKinds.DirectionalStills;

    public IFigure? Create(FigureRequest request)
    {
        if (services.Art.SpriteArtOf(request.Resources, request.Asset) is not SpriteArt art)
        {
            return null;
        }

        int views = request.Asset.Json.GetProperty("figure").GetProperty("views").GetInt32();
        return new DirectionalStillsFigure(services.Engine.Graphics, services.Eye, art, views, services.Ids.Objects.Take());
    }
}

/// <summary>
/// A figure seen from evenly spaced sides: one sprite whose playback holds all
/// <c>pose * views + view</c> atlas frames, paused, with the displayed frame
/// steered by both the active animation's pose and where the camera stands
/// around it. View 0 is its front; view v is seen from v turns of 360 / views
/// degrees clockwise (from above) around it. Sheets without <c>animations</c>
/// stay on pose 0.
/// </summary>
public sealed class DirectionalStillsFigure : IFigure
{
    private readonly IGraphicsService _graphics;
    private readonly SceneEye _eye;
    private readonly SpriteArt _art;
    private readonly int _views;
    private readonly int _frameCount;
    private readonly Appearance? _appearance;
    private readonly SpritePlayback? _playback;
    private readonly ulong _objectId;
    private float _yaw;
    private int _view;
    private int _pose;
    private int _frame;

    private string? _animation;
    private int[]? _poses;
    private double _frameSeconds;
    private bool _loop;
    private bool _timed;
    private double _elapsed;

    internal DirectionalStillsFigure(IGraphicsService graphics, SceneEye eye, SpriteArt art, int views, ulong objectId)
    {
        _graphics = graphics;
        _eye = eye;
        _art = art;
        _views = views;
        _frameCount = Math.Max(views, art.FrameCount);
        _objectId = objectId;
        if (!art.IsLit)
        {
            _appearance = art.CreateFigure(BillboardMode.Cylindrical);
            SpritePlaybackFrame[] frames = Enumerable.Range(0, _frameCount).Select(index => new SpritePlaybackFrame((uint)index, 3600)).ToArray();
            _playback = graphics.CreateSpritePlayback(new SpritePlaybackCreateRequest(
                _appearance, art.Atlas, frames, ReadOnlyMemory<SpritePlaybackMarker>.Empty, SpritePlaybackLoopMode.Loop, 1));
            graphics.ControlSpritePlayback(new SpritePlaybackControlRequest(_playback, SpritePlaybackControl.Start));
            graphics.ControlSpritePlayback(new SpritePlaybackControlRequest(_playback, SpritePlaybackControl.Pause));
        }

        Placement = new Transform(Vector3.Zero, Quaternion.Identity, Vector3.One);
    }

    public string Kind => RendererKinds.DirectionalStills;

    public float Height => _art.Height;

    /// <summary>Turned by yaw, like a model: its views show which way it faces.</summary>
    public bool Solid => true;

    public bool FacesRight => true;

    public Transform Placement { get; private set; }

    /// <summary>The view showing now (0 .. views - 1).</summary>
    public int View => _view;

    /// <summary>The pose index showing now (0 when no animation is active).</summary>
    public int Pose => _pose;

    /// <summary>The atlas frame index showing now (<c>Pose * views + View</c>).</summary>
    public int Frame => _frame;

    /// <summary>The currently active animation name, or null when static on pose 0.</summary>
    public string? ActiveAnimation => _animation;

    public bool HasAnimation(string animation) => _art.Animations.Contains(animation);

    public void Play(string animation, bool? loop = null)
    {
        if (!_art.TryGetAnimation(animation, out SpritePlaybackFrame[] frames, out bool defaultLoop) || frames.Length == 0)
        {
            return;
        }

        bool shouldLoop = loop ?? defaultLoop;
        if (_animation == animation && _loop && shouldLoop && !_timed)
        {
            return;
        }

        _animation = animation;
        _poses = frames.Select(frame => (int)frame.FrameId).ToArray();
        _frameSeconds = frames[0].DurationSeconds > 0 ? frames[0].DurationSeconds : 1.0 / 6.0;
        _loop = shouldLoop;
        _timed = false;
        _elapsed = 0;
        Show(_poses[0], _view);
    }

    public IReadOnlyList<ulong> Objects => [_objectId];

    public void PlayTimed(string animation, float durationSeconds, float elapsedSeconds)
    {
        if (!_art.TryGetAnimation(animation, out SpritePlaybackFrame[] frames, out _) || frames.Length == 0)
        {
            return;
        }

        _animation = animation;
        _poses = frames.Select(frame => (int)frame.FrameId).ToArray();
        _loop = false;
        _timed = true;
        if (durationSeconds <= 0f)
        {
            _frameSeconds = 0;
            _elapsed = 0;
            Show(_poses[^1], _view);
            return;
        }

        _frameSeconds = durationSeconds / (double)_poses.Length;
        _elapsed = Math.Clamp(elapsedSeconds, 0f, durationSeconds);
        int pose = PoseAt(_poses, _frameSeconds, loop: false, _elapsed);
        Show(pose, _view);
    }

    public Transform Place(FigurePose pose)
    {
        _yaw = pose.Yaw;
        Placement = new Transform(pose.Ground, Quaternion.Identity, new Vector3(pose.Scale));
        return Placement;
    }

    public void Wear(IReadOnlyDictionary<string, int> wardrobe, List<IDisposable> retired)
    {
    }

    public void Emit(bool visible, SceneFacts facts)
    {
        Show(_pose, ViewFrom(_eye.Position));
        if (_art.IsLit)
        {
            Quaternion rot = SpriteArt.BillboardRotation(Placement.Translation, _art.Height * Placement.Scale.Y, _eye.Position, BillboardMode.Cylindrical);
            Transform world = new(Placement.Translation, rot, Placement.Scale);
            facts.Appearances.Add(new AppearanceFact(_objectId, false, 0, world, _art.LitFrameAppearance(_frame, mirrored: false), visible, RenderLayer.Scene));
            return;
        }

        facts.Appearances.Add(new AppearanceFact(_objectId, false, 0, Placement, _appearance!, visible, RenderLayer.Scene));
    }

    /// <summary>Advances the active pose animation and turns to the view the camera sees now; true when the picture changed.</summary>
    public bool Tick(PlaybackFrames frames)
    {
        bool changed = Step(frames.DeltaSeconds);
        return (_playback is SpritePlayback playback && frames.Advance(playback)) || changed;
    }

    /// <summary>Advances the pose clock by <paramref name="deltaSeconds"/> and updates the displayed <c>pose * views + view</c> frame; true when the displayed frame changed.</summary>
    public bool Step(double deltaSeconds)
    {
        int pose = AdvancePose(deltaSeconds);
        return Show(pose, ViewFrom(_eye.Position));
    }

    public FigureSocket? Socket(string name) => null;

    public Vector3 Anchor(string? socket) => BillboardFigure.BodyAnchor(Placement.Translation, _art.Height * Placement.Scale.Y, true, socket);

    public void Retire(List<IDisposable> retired)
    {
        if (_playback is not null)
        {
            retired.Add(_playback);
        }

        if (_appearance is not null)
        {
            retired.Add(_appearance);
        }
    }

    /// <summary>The atlas frame index for <paramref name="pose"/> seen from <paramref name="view"/>.</summary>
    public static int AtlasFrame(int pose, int view, int views) => (pose * views) + view;

    /// <summary>The pose index active at <paramref name="elapsedSeconds"/> along <paramref name="poses"/>.</summary>
    public static int PoseAt(IReadOnlyList<int> poses, double frameSeconds, bool loop, double elapsedSeconds)
    {
        if (poses.Count == 0)
        {
            return 0;
        }

        if (poses.Count == 1 || frameSeconds <= 0)
        {
            return loop ? poses[0] : poses[^1];
        }

        double elapsed = Math.Max(0, elapsedSeconds);
        long step = (long)Math.Floor(elapsed / frameSeconds);
        int index = loop
            ? (int)(step % poses.Count)
            : (int)Math.Min(step, poses.Count - 1);
        return poses[index];
    }

    /// <summary>
    /// The view seen from <paramref name="eye"/> of a figure standing at
    /// <paramref name="ground"/> facing <paramref name="yaw"/> (radians about
    /// +Y, 0 along +Z): the camera's bearing around the figure, clockwise from
    /// above, from its front, in steps of 360 / <paramref name="views"/>
    /// degrees, rounded to the nearest.
    /// </summary>
    public static int ViewOf(Vector3 eye, Vector3 ground, float yaw, int views)
    {
        if (views <= 1)
        {
            return 0;
        }

        Vector3 toEye = eye - ground;
        if (toEye.X * toEye.X + toEye.Z * toEye.Z < 1e-8f)
        {
            return 0;
        }

        // Compass bearings, clockwise from north (-Z) as seen from above (+Y), with east +X.
        double eyeBearing = Math.Atan2(toEye.X, -toEye.Z);
        double facingBearing = Math.Atan2(Math.Sin(yaw), -Math.Cos(yaw));
        double turn = eyeBearing - facingBearing;
        double step = 2 * Math.PI / views;
        int view = (int)Math.Floor((turn + (step / 2)) / step) % views;
        return view < 0 ? view + views : view;
    }

    private int AdvancePose(double deltaSeconds)
    {
        if (_poses is null || _poses.Length == 0)
        {
            return 0;
        }

        if (deltaSeconds > 0 && _frameSeconds > 0)
        {
            _elapsed += deltaSeconds;
            if (_loop)
            {
                double cycle = _frameSeconds * _poses.Length;
                if (cycle > 0 && _elapsed >= cycle)
                {
                    _elapsed %= cycle;
                }
            }
        }

        return PoseAt(_poses, _frameSeconds, _loop, _elapsed);
    }

    private int ViewFrom(Vector3 eye) => ViewOf(eye, Placement.Translation, _yaw, _views);

    private bool Show(int pose, int view)
    {
        int frame = Math.Clamp(AtlasFrame(pose, view, _views), 0, _frameCount - 1);
        if (pose == _pose && view == _view && frame == _frame)
        {
            return false;
        }

        _pose = pose;
        _view = view;
        _frame = frame;
        if (_playback is not null)
        {
            _graphics.SelectSpritePlaybackFrame(new SpritePlaybackFrameSelectionRequest(_playback, (uint)frame));
        }

        return true;
    }
}
