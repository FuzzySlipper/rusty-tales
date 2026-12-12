using System.Numerics;
using Rusty.Engine;
using RustyTales.Core.Definitions;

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
        if (services.Art.SpriteArtOf(request.Rules, request.Set, request.Asset) is not SpriteArt art)
        {
            return null;
        }

        int views = request.Asset.Json.GetProperty("figure").GetProperty("views").GetInt32();
        return new DirectionalStillsFigure(services.Engine.Graphics, services.Eye, art, views, services.Ids.Objects.Take());
    }
}

/// <summary>
/// A figure seen from evenly spaced sides: one sprite whose playback holds
/// pose 0's views, paused, with the view it shows chosen by where the camera
/// stands around it. View 0 is its front; view v is seen from v turns of
/// 360 / views degrees clockwise (from above) around it.
/// </summary>
public sealed class DirectionalStillsFigure : IFigure
{
    private readonly IGraphicsService _graphics;
    private readonly SceneEye _eye;
    private readonly SpriteArt _art;
    private readonly int _views;
    private readonly Appearance _appearance;
    private readonly SpritePlayback _playback;
    private readonly ulong _objectId;
    private float _yaw;
    private int _view;

    internal DirectionalStillsFigure(IGraphicsService graphics, SceneEye eye, SpriteArt art, int views, ulong objectId)
    {
        _graphics = graphics;
        _eye = eye;
        _art = art;
        _views = views;
        _objectId = objectId;
        _appearance = art.CreateFigure(BillboardMode.Cylindrical);
        SpritePlaybackFrame[] frames = Enumerable.Range(0, views).Select(view => new SpritePlaybackFrame((uint)view, 3600)).ToArray();
        _playback = graphics.CreateSpritePlayback(new SpritePlaybackCreateRequest(
            _appearance, art.Atlas, frames, ReadOnlyMemory<SpritePlaybackMarker>.Empty, SpritePlaybackLoopMode.Loop, 1));
        graphics.ControlSpritePlayback(new SpritePlaybackControlRequest(_playback, SpritePlaybackControl.Start));
        graphics.ControlSpritePlayback(new SpritePlaybackControlRequest(_playback, SpritePlaybackControl.Pause));
        Placement = new Transform(Vector3.Zero, Quaternion.Identity, Vector3.One);
    }

    public string Kind => RendererKinds.DirectionalStills;

    public float Height => _art.Height;

    /// <summary>Turned by yaw, like a model: its views show which way it faces.</summary>
    public bool Solid => true;

    public bool FacesRight => true;

    public Transform Placement { get; private set; }

    /// <summary>The view showing now.</summary>
    public int View => _view;

    public bool HasAnimation(string animation) => false;

    public void Play(string animation, bool? loop = null)
    {
    }

    public IReadOnlyList<ulong> Objects => [_objectId];

    public void PlayTimed(string animation, float durationSeconds, float elapsedSeconds) => Play(animation, loop: false);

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
        Show(ViewFrom(_eye.Position));
        facts.Appearances.Add(new AppearanceFact(_objectId, false, 0, Placement, _appearance, visible, RenderLayer.Scene));
    }

    /// <summary>Turns to the view the camera sees now; true when the picture changed.</summary>
    public bool Tick(PlaybackFrames frames)
    {
        Show(ViewFrom(_eye.Position));
        return frames.Advance(_playback);
    }

    public FigureSocket? Socket(string name) => null;

    public Vector3 Anchor(string? socket) => BillboardFigure.BodyAnchor(Placement.Translation, _art.Height * Placement.Scale.Y, true, socket);

    public void Retire(List<IDisposable> retired)
    {
        retired.Add(_playback);
        retired.Add(_appearance);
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

    private int ViewFrom(Vector3 eye) => ViewOf(eye, Placement.Translation, _yaw, _views);

    private void Show(int view)
    {
        if (view == _view)
        {
            return;
        }

        _view = view;
        _graphics.SelectSpritePlaybackFrame(new SpritePlaybackFrameSelectionRequest(_playback, (uint)view));
    }
}
