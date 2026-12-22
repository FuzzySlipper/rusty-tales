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

        RiggedGlbFigure figure = new(services.Engine.Animation, art, services.Ids.Objects.Take());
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
    private readonly Lazy<IReadOnlyList<GlbMaterialSlot>> _slots;
    private readonly Lazy<IReadOnlyDictionary<string, string>> _parabotPartBones;

    private RiggedGlbArt(
        SkinnedMesh body,
        SkinnedModel model,
        IReadOnlyDictionary<string, string> palette,
        IReadOnlyDictionary<string, string> authoredParts,
        Func<IReadOnlyList<GlbMaterialSlot>> readSlots,
        Func<IReadOnlyDictionary<string, string>> readParabotPartBones)
    {
        Body = body;
        Model = model;
        Palette = palette;
        AuthoredParts = authoredParts;
        _slots = new Lazy<IReadOnlyList<GlbMaterialSlot>>(readSlots);
        _parabotPartBones = new Lazy<IReadOnlyDictionary<string, string>>(readParabotPartBones);
    }

    public SkinnedMesh Body { get; }

    public SkinnedModel Model { get; }

    /// <summary>The figure's own colours by zone (<c>figure.palette</c>); empty when it has none.</summary>
    public IReadOnlyDictionary<string, string> Palette { get; }

    /// <summary>Explicit logical part -> joint name mappings authored in <c>figure.parts</c>.</summary>
    public IReadOnlyDictionary<string, string> AuthoredParts { get; }

    /// <summary>Embedded Parabot part -> bone mappings read lazily from <c>asset.extras.parabot.parts</c>.</summary>
    public IReadOnlyDictionary<string, string> ParabotPartBones => _parabotPartBones.Value;

    /// <summary>The model's glTF materials, read from the file the first time a palette paints it.</summary>
    public IReadOnlyList<GlbMaterialSlot> Slots => _slots.Value;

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
        Dictionary<string, (string Clip, bool Loop)> clipMap = new(StringComparer.Ordinal);
        SkinnedModel.ReadClipMap(figure, "clips", clipMap);
        Dictionary<string, (string Joint, Transform Grip)> sockets = new(StringComparer.Ordinal);
        SkinnedModel.ReadSockets(figure, "sockets", sockets);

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

        Dictionary<string, string> authoredParts = new(StringComparer.OrdinalIgnoreCase);
        if (figure.TryGetProperty("parts", out JsonElement partsEl) && partsEl.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty entry in partsEl.EnumerateObject())
            {
                if (entry.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(entry.Value.GetString()))
                {
                    authoredParts[entry.Name] = entry.Value.GetString()!;
                }
            }
        }

        IReadOnlyList<GlbMaterialSlot> ReadSlots() =>
            library.ReadModule(source.Location, bundle => GlbMaterialSlot.Read(bundle.ReadBytes(file).Span)) ?? [];

        IReadOnlyDictionary<string, string> ReadParabotPartBones() =>
            library.ReadModule(source.Location, bundle => FigurePartMask.ReadParabotPartBones(bundle.ReadBytes(file).Span))
            ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        SkinnedModel model = new((float)figure.GetProperty("height").GetDouble(), SkinnedModel.ReadFacing(figure), clips, lengths, clipMap, sockets);
        return new RiggedGlbArt(SkinnedMesh.Read(engine.Animation, mesh), model, palette, authoredParts, ReadSlots, ReadParabotPartBones);
    }

    public void Dispose() => Body.Mesh.Dispose();
}

/// <summary>One rigged model on screen, painted by a palette through its glTF materials.</summary>
public sealed class RiggedGlbFigure : SkinnedFigure
{
    private readonly RiggedGlbArt _art;
    private IReadOnlyDictionary<string, string> _palette = FigurePalette.Empty;
    private string _paintedSignature = "";

    internal RiggedGlbFigure(IAnimationService animation, RiggedGlbArt art, ulong objectId)
        : base(animation, art.Model, art.Body, objectId)
    {
        _art = art;
    }

    public override string Kind => RendererKinds.RiggedGlb;

    public override IReadOnlyDictionary<string, string> PartJointAliases =>
        _art.AuthoredParts.Count > 0 ? _art.AuthoredParts : _art.ParabotPartBones;

    public override IReadOnlyDictionary<string, string> Palette => _palette;

    /// <summary>
    /// Paints the model's materials with its own palette and
    /// <paramref name="palette"/> over it, through the Engine's per-appearance
    /// material factors (the textures still multiply them). A figure no
    /// palette has painted makes no call, and an unchanged palette none again.
    /// </summary>
    public override void Paint(IReadOnlyDictionary<string, string> palette)
    {
        IReadOnlyDictionary<string, string> merged = FigurePalette.Merge(_art.Palette, palette);
        string signature = FigurePalette.Signature(merged);
        if (signature == _paintedSignature)
        {
            return;
        }

        _paintedSignature = signature;
        _palette = merged;
        ApplyMaterialFactors();
    }

    private protected override IReadOnlyList<MeshMaterialFactors> PaintedFactors() =>
        _palette.Count == 0 ? [] : GlbMaterialSlot.PaintAll(_art.Slots, _palette);

    private protected override JointOverride[] HiddenPartPose(IReadOnlySet<string> hidden) =>
        FigurePartMask.BuildCollapseOverrides(Body.Joints, _art.AuthoredParts, _art.ParabotPartBones, hidden);
}
