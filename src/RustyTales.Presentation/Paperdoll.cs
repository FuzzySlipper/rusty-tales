using System.Numerics;
using Rusty.Engine;

namespace RustyTales.Game.Presentation;

/// <summary>
/// The inventory panel's paperdoll: one party member's figure, dressed as
/// their equipment and look say (<see cref="CombatLook"/>), playing its idle
/// animation. A camera of its own draws it into the panel's
/// <see cref="Anchor"/> element; it stands far below the world so that camera
/// sees nothing else. Changing what the member wears sets the puppet's params
/// on the same figure, so the idle keeps playing through a swap.
/// </summary>
internal sealed class Paperdoll : IDisposable
{
    /// <summary>The UI anchor the paperdoll camera follows: the inventory panel's figure box.</summary>
    public const string Anchor = "paperdoll";

    private const ulong FigureObject = 4;
    private const ulong VdtmFigureObject = 14;
    private const ulong HeadFigureObject = 15;
    private const ulong AttachmentObjectBase = 800_000;
    private const ulong AttachmentEmitterBase = 810_000;
    private const ulong AttachmentLightBase = 800;

    // Below the world, out of every other camera's sight, and the world out of this one's.
    private static readonly Vector3 Stage = new(0, -500, 0);

    private readonly IEngineContext _engine;
    private readonly SocketAttachments _attachments;
    private readonly List<IDisposable> _retired = [];
    private SpriteArt? _art;
    private Appearance? _figure;
    private VdtmFigure? _vdtmFigure;
    private SpritePlayback? _playback;
    private Transform _lastPlacement = new(Stage, Quaternion.Identity, Vector3.One);
    private IReadOnlyDictionary<string, int> _held = new Dictionary<string, int>();
    private ulong? _fitted;

    public Paperdoll(IEngineContext engine, AttachmentHost attachmentHost)
    {
        _engine = engine;
        _attachments = new SocketAttachments(attachmentHost, AttachmentObjectBase, AttachmentEmitterBase, AttachmentLightBase);
        Camera = engine.CameraView.CreateCamera(Descriptor(1, 1));
        engine.CameraView.SetViewportAnchor(new CameraViewportAnchorRequest(Camera, Anchor));
    }

    public Camera Camera { get; }

    /// <summary>Draws <paramref name="look"/> (nothing for null: the panel shows the portrait) and adds it to <paramref name="facts"/>.</summary>
    public void Show(CombatLook? look, List<AppearanceFact> facts, List<MeshJointAttachment> jointAttachments)
    {
        if (look?.Art != _art)
        {
            Retire();
            _art = look?.Art;
            _held = look?.Params ?? new Dictionary<string, int>();
            if (_art is SpriteArt art)
            {
                if (art.Vdtm is VdtmArt vdtm)
                {
                    _vdtmFigure = vdtm.CreateFigure(VdtmFigureObject, HeadFigureObject, _held);
                    _vdtmFigure.Play(art.ClipOf("idle"), loop: true, fadeSeconds: 0f);
                }
                else
                {
                    _figure = art.CreateFigure(BillboardMode.Spherical);
                    _playback = art.Play(_figure, "idle");
                }
            }
        }
        else if (look is not null && !Same(look.Params, _held))
        {
            _held = look.Params;
            if (_vdtmFigure is not null)
            {
                _vdtmFigure.ApplyWardrobe(_held, _retired);
            }
        }

        _attachments.Sync(look?.Rules, look?.Set, look?.Attachments);

        if (_art is SpriteArt shown)
        {
            if (_vdtmFigure is not null && shown.Vdtm is VdtmArt vdtm)
            {
                _lastPlacement = vdtm.PlacementFor(Stage, shown.Height, yawRadians: -0.25f);
                _vdtmFigure.EmitFacts(_lastPlacement, true, facts);
                _attachments.EmitFacts(_vdtmFigure, shown, _lastPlacement, faceRight: true, visible: true, facts, jointAttachments);
            }
            else if (_figure is Appearance drawn)
            {
                _lastPlacement = new Transform(Stage, Quaternion.Identity, shown.Scale(faceRight: true));
                facts.Add(new AppearanceFact(FigureObject, false, 0, _lastPlacement, drawn, true, RenderLayer.Scene));
                _attachments.EmitFacts(null, shown, new Transform(Stage, Quaternion.Identity, Vector3.One), faceRight: true, visible: true, facts, jointAttachments);
            }
        }

        Fit(force: true);
    }

    /// <summary>Fits the camera to the panel's box and advances the idle; true when what it shows changed.</summary>
    public bool Tick(PlaybackFrames frames)
    {
        bool changed = Fit();
        if (_playback is SpritePlayback sprite)
        {
            changed |= frames.Advance(sprite);
        }

        changed |= _attachments.Tick(frames, _vdtmFigure, _lastPlacement, visible: _art is not null);
        return changed;
    }

    /// <summary>Lets go of the figure; call when the inventory closes.</summary>
    public void Hide()
    {
        _attachments.Clear();
        Retire();
        _art = null;
        _fitted = null;
    }

    /// <summary>Disposes figures retired since the last call, once nothing published shows them.</summary>
    public void ReleaseRetired()
    {
        _attachments.ReleaseRetired();
        foreach (IDisposable retired in _retired)
        {
            retired.Dispose();
        }

        _retired.Clear();
    }

    private bool Fit(bool force = false)
    {
        CameraViewportAnchorReadout anchor = _engine.CameraView.ReadViewportAnchor(new(Anchor));
        if (!force && _fitted == anchor.Revision)
        {
            return false;
        }

        _fitted = anchor.Revision;
        CameraSurfaceReadout surface = _engine.CameraView.ReadSurface();
        double width = (anchor.Reported ? anchor.Width : 1) * surface.CssWidth;
        double height = (anchor.Reported ? anchor.Height : 1) * surface.CssHeight;
        double aspect = width > 0 && height > 0 ? width / height : 0.6;
        _engine.CameraView.UpdateCamera(new CameraUpdateRequest(Camera, Descriptor(_art?.Height ?? 1, aspect)));
        return true;
    }

    /// <summary>An orthographic camera framing a figure <paramref name="tall"/> cells high, with room around it, in a box of <paramref name="aspect"/>.</summary>
    private static CameraDescriptor Descriptor(float tall, double aspect)
    {
        // A figure's frame is about as wide as it is tall (room for a swing); keep all of it in the box.
        double size = Math.Max(tall * 1.08, tall * 1.02 / aspect);
        CameraPose pose = new(Stage + new Vector3(0, tall * 0.5f, 10), 0, 0);
        return new CameraDescriptor(
            pose,
            CameraBasisMode.Derived,
            default,
            new CameraProjection(CameraProjectionKind.Orthographic, 0, size, 0.05, 20),
            CameraViewports.Full);
    }

    private static bool Same(IReadOnlyDictionary<string, int> one, IReadOnlyDictionary<string, int> other)
    {
        return one.Count == other.Count && one.All(entry => other.TryGetValue(entry.Key, out int value) && value == entry.Value);
    }

    private void Retire()
    {
        if (_vdtmFigure is not null)
        {
            _retired.AddRange(_vdtmFigure.RetireAndReleaseInstances());
            _vdtmFigure = null;
        }

        if (_playback is not null)
        {
            _retired.Add(_playback);
            _playback = null;
        }

        if (_figure is not null)
        {
            _retired.Add(_figure);
            _figure = null;
        }
    }

    public void Dispose()
    {
        _attachments.Dispose();
        Retire();
        ReleaseRetired();
        Camera.Dispose();
    }
}
