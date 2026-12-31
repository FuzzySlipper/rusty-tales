using System.Numerics;
using Rusty.Engine;

namespace RustyTales.Presentation.Scene;

/// <summary>A plain coloured block standing in for something with no art: a combatant without a figure, or bare terrain.</summary>
public sealed class BoxFigure : IFigure
{
    private readonly Appearance _appearance;
    private readonly ulong _objectId;
    private readonly Vector3 _size;
    private Vector3 _ground;
    private bool _faceRight = true;
    private float _scale = 1f;

    public BoxFigure(IGraphicsService graphics, ulong objectId, Color colour, Vector3 size)
    {
        _appearance = graphics.CreatePrimitive(new PrimitiveAppearanceRequest(PrimitiveGeometry.Cube, false, colour));
        _objectId = objectId;
        _size = size;
        Placement = new Transform(new Vector3(0, size.Y / 2, 0), Quaternion.Identity, size);
    }

    public string Kind => "box";

    public float Height => _size.Y * _scale;

    public bool Solid => false;

    public bool FacesRight => true;

    public Transform Placement { get; private set; }

    public bool HasAnimation(string animation) => false;

    public void Play(string animation, bool? loop = null)
    {
    }

    public IReadOnlyList<ulong> Objects => [_objectId];

    public void PlayTimed(string animation, float durationSeconds, float elapsedSeconds) => Play(animation, loop: false);

    public Transform Place(FigurePose pose)
    {
        // A cube stands on its centre, raised to half its height.
        _faceRight = pose.FaceRight;
        _ground = pose.Ground;
        _scale = pose.Scale;
        Vector3 scaled = _size * pose.Scale;
        Placement = new Transform(pose.Ground + new Vector3(0, scaled.Y / 2, 0), Quaternion.Identity, scaled);
        return Placement;
    }

    public void Wear(IReadOnlyDictionary<string, int> wardrobe, List<IDisposable> retired)
    {
    }

    public void Emit(bool visible, SceneFacts facts)
    {
        facts.Appearances.Add(new AppearanceFact(_objectId, false, 0, Placement, _appearance, visible, RenderLayer.Scene));
    }

    public bool Tick(PlaybackFrames frames) => false;

    public FigureSocket? Socket(string name) => null;

    public Vector3 Anchor(string? socket) => BillboardFigure.BodyAnchor(_ground, _size.Y * _scale, _faceRight, socket);

    public void Retire(List<IDisposable> retired) => retired.Add(_appearance);
}
