using System.Numerics;
using Rusty.Engine;
using RustyTales.Sdk.Presentation;

namespace RustyTales.Presentation.Scene;

/// <summary>Draws a sheet's VDTM puppet live on the GPU (<see cref="VdtmArt"/>).</summary>
public sealed class VdtmFigureRenderer(SceneServices services) : IFigureRenderer
{
    public string Kind => RendererKinds.Vdtm;

    public IFigure? Create(FigureRequest request)
    {
        SpriteArt? art = services.Art.SpriteArtOf(request.Resources, request.Asset);
        if (art is null)
        {
            Console.Error.WriteLine($"[tales.figure] VDTM figure '{request.Asset.QualifiedId}' could not load sheet art.");
            return null;
        }

        if (art.Vdtm is not VdtmArt vdtm)
        {
            Console.Error.WriteLine($"[tales.figure] VDTM figure '{request.Asset.QualifiedId}' has no loaded VDTM art.");
            return null;
        }

        VdtmFigure live = vdtm.CreateFigure(services.Ids.Objects.Take(), services.Ids.Objects.Take(), request.Wardrobe);
        return new VdtmFigureView(art, vdtm, live);
    }
}

/// <summary>A live VDTM puppet: its body (and split head) appearances on one animated rig.</summary>
public sealed class VdtmFigureView : IFigure
{
    private readonly SpriteArt _art;
    private readonly VdtmArt _vdtm;
    private readonly VdtmFigure _live;
    private Vector3 _ground;
    private float _height;
    private bool _faceRight = true;

    internal VdtmFigureView(SpriteArt art, VdtmArt vdtm, VdtmFigure live)
    {
        _art = art;
        _vdtm = vdtm;
        _live = live;
        _height = art.Height;
        Placement = vdtm.PlacementFor(Vector3.Zero, art.Height, 0f);
    }

    public string Kind => RendererKinds.Vdtm;

    public float Height => _art.Height;

    public bool Solid => true;

    public bool FacesRight => true;

    public Transform Placement { get; private set; }

    /// <summary>The puppet, for what only VDTM has (hand poses, sticky face mode).</summary>
    public VdtmFigure Live => _live;

    public SpriteArt Art => _art;

    public bool HasAnimation(string animation) => _vdtm.HasClip(_art.ClipOf(animation));

    public void Play(string animation, bool? loop = null)
    {
        // The puppet snaps into its first clip and cross-fades into later ones.
        _live.Play(_art.ClipOf(animation), loop ?? _art.Loops(animation));
    }

    public IReadOnlyList<ulong> Objects { get; private set; } = [];

    public void PlayTimed(string animation, float durationSeconds, float elapsedSeconds) => Play(animation, loop: false);

    public Transform Place(FigurePose pose)
    {
        _faceRight = pose.FaceRight;
        _ground = pose.Ground;
        _height = _art.Height * pose.Scale;
        Placement = _vdtm.PlacementFor(pose.Ground, _height, pose.Yaw);
        return Placement;
    }

    public void Wear(IReadOnlyDictionary<string, int> wardrobe, List<IDisposable> retired) => _live.ApplyWardrobe(wardrobe, retired);

    public void Emit(bool visible, SceneFacts facts)
    {
        int first = facts.Appearances.Count;
        _live.EmitFacts(Placement, visible, facts.Appearances);
        Objects = facts.Appearances.Skip(first).Select(fact => fact.ObjectId).ToArray();
    }

    // The Engine steps the rig's animation itself.
    public bool Tick(PlaybackFrames frames) => false;

    public FigureSocket? Socket(string name)
    {
        if (_live.ResolveSocket(name) is not var (bone, index, rest))
        {
            return null;
        }

        return new FigureSocket(_live.PrimaryObjectId, bone, index, rest, new Transform(Vector3.Zero, Quaternion.Identity, Vector3.One), _live.PrimaryInstance);
    }

    public Vector3 Anchor(string? socket)
    {
        if (!string.IsNullOrEmpty(socket) && _live.ResolveSocket(socket) is var (_, _, restPos))
        {
            return Placement.Translation + Vector3.Transform(restPos * Placement.Scale, Placement.Rotation);
        }

        return BillboardFigure.BodyAnchor(_ground, _height, _faceRight, socket);
    }

    public void Retire(List<IDisposable> retired) => retired.AddRange(_live.RetireAndReleaseInstances());
}
