using System.Numerics;
using Rusty.Engine;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Modules;

namespace RustyTales.Presentation.Scene;

/// <summary>
/// Draws an area from a modular <c>mesh_kit</c> ("prefab tilemap"): resolves
/// placed <c>.glb</c> pieces from the area's edge-wall map and/or 2D
/// auto-tiled glyph layers, combines every piece's vertices and indices into
/// one coherent <see cref="MeshResource"/> grouped by material slot (minimal
/// drawcalls), and rebuilds cleanly whenever <see cref="AreaBuildKey"/>
/// changes (such as a door opening from <c>door</c> to <c>arch</c> or a pit
/// activating).
/// </summary>
public sealed class MeshKitAreaRenderer : IAreaRenderer
{
    private static readonly Transform Placed = new(Vector3.Zero, Quaternion.Identity, Vector3.One);

    private readonly IEngineContext _engine;
    private readonly SceneArt _art;
    private readonly ulong _areaObject;
    private readonly Dictionary<string, GlbMesh?> _glbCache = new(StringComparer.Ordinal);
    private readonly List<Material> _liveMaterials = [];
    private readonly List<IDisposable> _retired = [];
    private string? _key;
    private AreaMeshKit? _meshKit;
    private MeshResource? _mesh;
    private Appearance? _appearance;

    public MeshKitAreaRenderer(SceneServices services)
    {
        _engine = services.Engine;
        _art = services.Art;
        _areaObject = services.Ids.Objects.Take();
    }

    public string Kind => MeshKitDomain.Kind;

    public AreaLayout Show(AreaScene scene, SceneFacts facts)
    {
        GameAreaContext ctx = scene.Game();
        Definition area = ctx.Area;
        string key = $"{scene.View}|{AreaBuildKey.Of(ctx.Set, ctx.Runner, area)}";
        if (key != _key)
        {
            Leave();
            _key = key;
            Build(scene);
        }

        if (_appearance is not null)
        {
            facts.Appearances.Add(new AppearanceFact(_areaObject, false, 0, Placed, _appearance, true, RenderLayer.Scene));
        }

        AreaMeshKit kit = _meshKit!;
        return new AreaLayout(1f, kit.EyeHeightInCells, kit.Width, kit.Height, null);
    }

    public bool Tick(PlaybackFrames frames) => false;

    public void Leave()
    {
        if (_appearance is not null)
        {
            _retired.Add(_appearance);
        }

        if (_mesh is not null)
        {
            _retired.Add(_mesh);
        }

        foreach (Material material in _liveMaterials)
        {
            _retired.Add(material);
        }

        _liveMaterials.Clear();
        _appearance = null;
        _mesh = null;
        _key = null;
    }

    public void ReleaseRetired() => AreaMaterials.Release(_retired);

    public void Dispose()
    {
        Leave();
        ReleaseRetired();
        _glbCache.Clear();
    }

    private void Build(AreaScene scene)
    {
        GameAreaContext ctx = scene.Game();
        RuleSet rules = ctx.Rules;
        ModuleSet set = ctx.Set;
        Definition area = ctx.Area;
        Definition kitDef = rules.Reference(area, "$.mesh_kit.kit");
        bool hasMap = area.Json.TryGetProperty("map", out _);
        AreaMap? playerMap = hasMap ? ctx.Runner.Grid.PlayerMap(area) : null;
        AreaMap? authoredMap = hasMap ? ctx.Runner.Grid.Map(area) : null;
        bool sky = area.Json.TryGetProperty("sky", out _) || scene.View is AreaViewMode.Overhead or AreaViewMode.Isometric;
        HashSet<(int X, int Y)>? pitCells = AreaMaterials.PitCells(ctx.Runner, area);

        AreaMeshKit meshKit = AreaMeshKit.Read(area, kitDef, playerMap?.Width ?? 0, playerMap?.Height ?? 0);
        _meshKit = meshKit;

        IReadOnlyList<MeshKitPlacement> placements = meshKit.Plan(
            playerMap,
            authoredMap,
            sky,
            pitCells,
            ctx.Runner.State.Seed);
        if (placements.Count == 0)
        {
            return;
        }

        ModuleSource kitSource = SceneArtExtensions.SourceOf(set, kitDef);
        CombinedAreaMesh combined = MeshKitGeometry.Build(placements, meshKit, path => LoadGlb(kitSource, path));
        if (combined.Indices.Length == 0 || combined.Groups.Count == 0)
        {
            return;
        }

        MeshMaterialBinding[] bindings = new MeshMaterialBinding[combined.Materials.Count];
        for (int i = 0; i < combined.Materials.Count; i++)
        {
            Material mat = CreateMaterial(rules, set, kitDef, meshKit, combined.Materials[i]);
            _liveMaterials.Add(mat);
            bindings[i] = new MeshMaterialBinding((uint)i, mat);
        }

        Color[] colors = new Color[combined.Colors.Length];
        for (int i = 0; i < combined.Colors.Length; i++)
        {
            Vector4 c = combined.Colors[i];
            colors[i] = new Color(c.X, c.Y, c.Z, c.W);
        }

        MeshGroup[] groups = combined.Groups
            .Select(group => new MeshGroup(group.Slot, group.Start, group.Count))
            .ToArray();

        MeshResourceCreateRequest request = combined.Tangents is { Length: > 0 } tangents
            ? new MeshResourceCreateRequest(
                combined.Positions,
                combined.Normals,
                combined.Uvs,
                colors,
                combined.Indices,
                groups,
                bindings,
                tangents)
            : new MeshResourceCreateRequest(
                combined.Positions,
                combined.Normals,
                combined.Uvs,
                colors,
                combined.Indices,
                groups,
                bindings);

        _mesh = _engine.Graphics.CreateMeshResource(request);
        _appearance = _engine.Graphics.CreateMeshAppearance(_mesh);
    }

    private GlbMesh? LoadGlb(ModuleSource source, string path)
    {
        string cacheKey = $"{source.Location}@{source.CacheKey}@{path}";
        if (_glbCache.TryGetValue(cacheKey, out GlbMesh? cached))
        {
            return cached;
        }

        byte[]? bytes = _art.Library.ReadModule(source.Location, bundle => bundle.ReadBytes(path).ToArray());
        GlbMesh? decoded = bytes is not null ? GlbMesh.Read(bytes, out _) : null;
        _glbCache[cacheKey] = decoded;
        return decoded;
    }

    private Material CreateMaterial(
        RuleSet rules,
        ModuleSet set,
        Definition kitDef,
        AreaMeshKit meshKit,
        MeshKitMaterialKey key)
    {
        if (key.KitMaterialName is string name && meshKit.Materials.TryGetValue(name, out MeshKitMaterial? spec))
        {
            RenderResourceReference texture = default;
            if (spec.TextureId is not null)
            {
                Definition texDef = rules.Reference(kitDef, $"$.materials.{name}.texture");
                if (_art.RepeatingTextureFor(set, texDef) is RenderResource tex)
                {
                    texture = tex;
                }
            }

            RenderResourceReference normalMap = default;
            if (spec.NormalId is not null)
            {
                Definition normDef = rules.Reference(kitDef, $"$.materials.{name}.normal");
                if (_art.LinearRepeatingTextureFor(set, normDef) is RenderResource norm)
                {
                    normalMap = norm;
                }
            }

            Vector3 rgb = AreaMaterials.TryParseHexColor(spec.Color, out Vector3 parsedColor) ? parsedColor : Vector3.One;
            Vector3 glow = AreaMaterials.TryParseHexColor(spec.Glow, out Vector3 parsedGlow) ? parsedGlow : Vector3.Zero;
            float emissionIntensity = glow == Vector3.Zero ? 0f : 1f;
            RenderResourceReference emissionMap = default;
            if (spec.AmbientLift > 0f)
            {
                if (glow == Vector3.Zero)
                {
                    glow = rgb;
                    emissionIntensity = spec.AmbientLift;
                    emissionMap = texture;
                }
                else
                {
                    glow += rgb * spec.AmbientLift;
                    emissionIntensity = 1f;
                }
            }

            MaterialAlphaMode alphaMode = ParseAlphaMode(spec.AlphaMode);
            Color tint = new(rgb.X, rgb.Y, rgb.Z, 1f);
            Color baseColor = texture.Value != 0 ? new Color(1, 1, 1, 1) : tint;
            MaterialShader shader = spec.GrazingFadeHigh > 0f
                ? new MaterialShader(_art.FoliageCardsShader, new Vector4(spec.GrazingFadeLow, spec.GrazingFadeHigh, spec.GrazingTexels, spec.AlphaCutoff))
                : default;

            return _engine.Graphics.CreateMaterial(new MaterialRequest(
                baseColor,
                texture,
                spec.Roughness,
                tint,
                glow,
                emissionIntensity,
                spec.DoubleSided,
                alphaMode,
                spec.AlphaCutoff,
                spec.Metalness,
                normalMap,
                spec.NormalScale) with
            {
                EmissionMap = emissionMap,
                WindBend = spec.WindBend,
                WindFlutter = spec.WindFlutter,
                Shader = shader,
            });
        }

        GlbMaterialInfo fallback = key.FallbackMaterial ?? GlbMaterialInfo.Default;
        float fallbackEmission = fallback.Emissive == Vector3.Zero ? 0f : 1f;
        return _engine.Graphics.CreateMaterial(new MaterialRequest(
            new Color(fallback.BaseColor.X, fallback.BaseColor.Y, fallback.BaseColor.Z, fallback.BaseColor.W),
            default,
            fallback.Roughness,
            new Color(1, 1, 1, 1),
            fallback.Emissive,
            fallbackEmission,
            false,
            ParseAlphaMode(fallback.AlphaMode),
            fallback.AlphaCutoff,
            fallback.Metalness));
    }

    private static MaterialAlphaMode ParseAlphaMode(string mode) => mode switch
    {
        "mask" => MaterialAlphaMode.Mask,
        "blend" => MaterialAlphaMode.Blend,
        _ => MaterialAlphaMode.Opaque,
    };
}
