using System.Numerics;
using Rusty.Engine;
using RustyTales.Core.Definitions;
using RustyTales.Presentation.Scene;
using RustyTales.Sdk.Presentation;

namespace RustyTales.Presentation;

/// <summary>
/// The inventory panel's paperdoll: one party member's figure, dressed as
/// their equipment and look say (<see cref="CombatLook"/>), playing its idle
/// animation. A camera of its own draws it into the panel's
/// <see cref="Anchor"/> element; it stands far below the world so that camera
/// sees nothing else. Changing what the member wears sets the puppet's params
/// on the same figure, so the idle keeps playing through a swap.
/// </summary>
public sealed class Paperdoll : IDisposable
{
    /// <summary>The UI anchor the paperdoll camera follows: the inventory panel's figure box.</summary>
    public const string Anchor = "paperdoll";


    // Below the world, out of every other camera's sight, and the world out of this one's.
    private static readonly Vector3 Stage = new(0, -500, 0);

    private readonly IEngineContext _engine;
    private readonly SceneRenderers _renderers;
    private readonly SocketAttachments _attachments;
    private readonly List<IDisposable> _retired = [];
    private Definition? _asset;
    private IFigure? _figure;
    private IReadOnlyDictionary<string, int> _held = new Dictionary<string, int>();
    private ulong? _fitted;

    public Paperdoll(IEngineContext engine, SceneRenderers renderers, AttachmentHost attachmentHost)
    {
        _engine = engine;
        _renderers = renderers;
        _attachments = new SocketAttachments(attachmentHost, renderers.Services.Ids);
        Camera = engine.CameraView.CreateCamera(Descriptor(1, 1));
        engine.CameraView.SetViewportAnchor(new CameraViewportAnchorRequest(Camera, Anchor));
    }

    public Camera Camera { get; }

    /// <summary>Draws <paramref name="look"/> (nothing for null: the panel shows the portrait) and adds it to <paramref name="facts"/>.</summary>
    public void Show(CombatLook? look, List<AppearanceFact> facts, List<MeshJointAttachment> jointAttachments)
    {
        if (look?.Asset != _asset)
        {
            Retire();
            _asset = look?.Asset;
            _held = look?.Params ?? new Dictionary<string, int>();
            if (look is not null)
            {
                _figure = _renderers.CreateFigure(GameAreaScene.CreateFigureRequest(look.Rules, look.Set, look.Asset, _held, FigureBillboard.Facing, look.Palette));
                _figure?.Play("idle", loop: true);
            }
        }
        else if (look is not null && !Same(look.Params, _held))
        {
            _held = look.Params;
            _figure?.Wear(_held, _retired);
        }

        if (look is not null)
        {
            _figure?.Paint(look.Palette ?? FigurePalette.Empty);
        }

        _attachments.Sync(look?.Rules, look?.Set, look?.Attachments);

        if (_figure is IFigure shown)
        {
            // A solid figure turns a little off square, to read as a body rather than a cut-out.
            shown.Place(new FigurePose(Stage, shown.Solid ? -0.25f : 0f, FaceRight: true));
            SceneFacts scene = new(facts, jointAttachments);
            shown.Emit(true, scene);
            _attachments.EmitFacts(shown, faceRight: true, visible: true, scene);
        }

        Fit(force: true);
    }

    /// <summary>Fits the camera to the panel's box and advances the idle; true when what it shows changed.</summary>
    public bool Tick(PlaybackFrames frames, double seconds)
    {
        bool changed = Fit();
        if (_figure is IFigure shown)
        {
            changed |= shown.Tick(frames);
        }

        changed |= _attachments.Tick(frames, seconds, _figure, visible: _figure is not null);
        return changed;
    }

    /// <summary>Lets go of the figure; call when the inventory closes.</summary>
    public void Hide()
    {
        _attachments.Clear();
        Retire();
        _asset = null;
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
        _engine.CameraView.UpdateCamera(new CameraUpdateRequest(Camera, Descriptor(_figure?.Height ?? 1, aspect)));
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
        _figure?.Retire(_retired);
        _figure = null;
    }

    public void Dispose()
    {
        _attachments.Dispose();
        Retire();
        ReleaseRetired();
        Camera.Dispose();
    }
}
