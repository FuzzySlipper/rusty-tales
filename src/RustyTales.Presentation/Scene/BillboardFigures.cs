using System.Numerics;
using Rusty.Engine;
using RustyTales.Core.Definitions;

namespace RustyTales.Presentation.Scene;

/// <summary>Draws a sheet as a flat figure turned to the camera (<see cref="SpriteArt"/>).</summary>
public sealed class BillboardFigureRenderer(SceneServices services) : IFigureRenderer
{
    public string Kind => RendererKinds.Billboard;

    public IFigure? Create(FigureRequest request)
    {
        if (services.Art.SpriteArtOf(request.Rules, request.Set, request.Asset) is not SpriteArt art)
        {
            return null;
        }

        BillboardMode mode = request.Billboard == FigureBillboard.Facing ? BillboardMode.Spherical : BillboardMode.Cylindrical;
        return new BillboardFigure(art, art.CreateFigure(mode), services.Ids.Objects.Take());
    }
}

/// <summary>A sheet figure: one sprite appearance and the frame playback of its current animation.</summary>
public sealed class BillboardFigure : IFigure
{
    private readonly SpriteArt _art;
    private readonly Appearance _appearance;
    private readonly ulong _objectId;
    private SpritePlayback? _playback;
    private string? _animation;
    private bool _faceRight = true;
    private float _height;

    internal BillboardFigure(SpriteArt art, Appearance appearance, ulong objectId)
    {
        _art = art;
        _appearance = appearance;
        _objectId = objectId;
        _faceRight = art.FacesRight;
        _height = art.Height;
        Placement = new Transform(Vector3.Zero, Quaternion.Identity, art.Scale(art.FacesRight));
    }

    public string Kind => RendererKinds.Billboard;

    public float Height => _art.Height;

    public bool Solid => false;

    public bool FacesRight => _art.FacesRight;

    public Transform Placement { get; private set; }

    public SpriteArt Art => _art;

    public bool HasAnimation(string animation) => _art.Animations.Contains(animation);

    public void Play(string animation, bool? loop = null)
    {
        if (!HasAnimation(animation))
        {
            return;
        }

        if (_playback is not null && _animation == animation && _art.Loops(animation))
        {
            return;
        }

        // A sheet's animation says whether it loops; the frames are its own.
        if (_art.Play(_appearance, animation) is SpritePlayback next)
        {
            _playback?.Dispose();
            _playback = next;
            _animation = animation;
        }
    }

    public IReadOnlyList<ulong> Objects => [_objectId];

    public void PlayTimed(string animation, float durationSeconds, float elapsedSeconds) => Play(animation, loop: false);

    public Transform Place(FigurePose pose)
    {
        _faceRight = pose.FaceRight;
        _height = _art.Height * pose.Scale;
        Placement = new Transform(pose.Ground, Quaternion.Identity, _art.Scale(pose.FaceRight) * pose.Scale);
        return Placement;
    }

    public void Wear(IReadOnlyDictionary<string, int> wardrobe, List<IDisposable> retired)
    {
    }

    public void Emit(bool visible, SceneFacts facts)
    {
        facts.Appearances.Add(new AppearanceFact(_objectId, false, 0, Placement, _appearance, visible, RenderLayer.Scene));
    }

    public bool Tick(PlaybackFrames frames) => _playback is SpritePlayback playback && frames.Advance(playback);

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
        if (_playback is not null)
        {
            retired.Add(_playback);
            _playback = null;
        }

        retired.Add(_appearance);
    }
}
