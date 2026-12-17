using System.Numerics;
using System.Text.Json;
using Rusty.Engine;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Modules;

namespace RustyTales.Presentation;

/// <summary>
/// Shared product shaders (<c>vdtm.wgsl</c> unlit and <c>vdtm_lit.wgsl</c> scene-lit) and
/// hidden-slot discard material used by every live GPU Bone-Local VDTM figure in <c>SceneView</c>.
/// </summary>
public sealed class VdtmShader : IDisposable
{
    private const string ShaderPath = "vdtm.wgsl";
    private const string LitShaderPath = "vdtm_lit.wgsl";

    private VdtmShader(RenderResource shader, RenderResource? litShader, Material hidden, Material? litPrewarm)
    {
        Shader = shader;
        _ownedLitShader = litShader;
        LitShader = litShader ?? shader;
        Hidden = hidden;
        _litPrewarm = litPrewarm;
    }

    private readonly RenderResource? _ownedLitShader;
    private readonly Material? _litPrewarm;

    public RenderResource Shader { get; }

    /// <summary>Scene-lit VDTM product shader (<c>vdtm_lit.wgsl</c>) modulating sampled orbit RGB by ambient + directional + point lights.</summary>
    public RenderResource LitShader { get; }

    /// <summary>Discards every fragment (<c>bbox_span == 0</c>) to hide an overridden body or head slot during modular swaps.</summary>
    public Material Hidden { get; }

    public static VdtmShader Load(IGraphicsService graphics)
    {
        RenderResource shader = graphics.OpenResource(new RenderResourceRequest(ShaderPath)).Handle;
        RenderResource? litShader = null;
        try
        {
            litShader = graphics.OpenResource(new RenderResourceRequest(LitShaderPath)).Handle;
        }
        catch (EngineCallException)
        {
            litShader = null;
        }

        Material hidden = graphics.CreateMaterial(new MaterialRequest(
            new Color(1, 1, 1, 1),
            default,
            0.25f,
            new Color(1, 1, 1, 1),
            Vector3.Zero,
            0f,
            false,
            MaterialAlphaMode.Mask,
            0.5f)
        with
        {
            Shader = new MaterialShader(shader, Vector4.Zero, Vector4.Zero, Vector4.Zero, Vector4.Zero),
            TextureScale = Vector2.One,
            TextureOffset = Vector2.Zero,
            Unlit = true,
        });
        Material? litPrewarm = litShader is null
            ? null
            : graphics.CreateMaterial(new MaterialRequest(
                new Color(1, 1, 1, 1),
                default,
                0.25f,
                new Color(1, 1, 1, 1),
                Vector3.Zero,
                0f,
                false,
                MaterialAlphaMode.Mask,
                0.5f)
            with
            {
                Shader = new MaterialShader(litShader, Vector4.Zero, Vector4.Zero, Vector4.Zero, Vector4.Zero),
                TextureScale = Vector2.One,
                TextureOffset = Vector2.Zero,
                Unlit = false,
            });
        return new VdtmShader(shader, litShader, hidden, litPrewarm);
    }

    public void Dispose()
    {
        _litPrewarm?.Dispose();
        Hidden.Dispose();
        _ownedLitShader?.Dispose();
        Shader.Dispose();
    }
}

/// <summary>
public enum VdtmHandPose
{
    BakedOpen,
    Fist,
    SculptedOpen,
    Hidden,
}

public readonly record struct VdtmHandSlots(
    ushort? HandR,
    ushort? HandL,
    ushort? FistR,
    ushort? FistL,
    ushort? OpenR,
    ushort? OpenL)
{
    public bool HasAny => HandR.HasValue || HandL.HasValue || FistR.HasValue || FistL.HasValue || OpenR.HasValue || OpenL.HasValue;
}

/// <summary>Named 3D equipment attachment socket exported in a <c>.vdtm</c> descriptor.</summary>
public readonly record struct VdtmSocket(string Name, int BoneIndex, string BoneName, Vector3 RestPos, Vector3 RestDir);

/// <summary>
/// One admitted Engine Bone-Local VDTM variant (<c>.vdtm.json</c>): its GPU-skinned
/// 14-bone <c>.vdtm.glb</c> mesh, calibrated 2D color and 16-bit depth atlases,
/// calibrated product-shader material, and optional modular hand-slot material.
/// </summary>
public sealed class VdtmVariant : IDisposable
{
    public VdtmVariant(
        RenderResource mesh,
        RenderResource colorAtlas,
        RenderResource depthAtlas,
        RenderResource? fallbackAtlas,
        RenderResource? faceAtlas,
        Material material,
        Material? headMaterial,
        Material? stickyHeadMaterial,
        Material? handPartMaterial,
        float heightM,
        float floorY,
        ushort bodySlot,
        ushort headSlot,
        VdtmHandSlots handSlots,
        HashSet<string> clips,
        IReadOnlyDictionary<string, VdtmSocket> sockets,
        Vector3? neckPos)
    {
        Mesh = mesh;
        ColorAtlas = colorAtlas;
        DepthAtlas = depthAtlas;
        FallbackAtlas = fallbackAtlas;
        FaceAtlas = faceAtlas;
        Material = material;
        HeadMaterial = headMaterial;
        StickyHeadMaterial = stickyHeadMaterial;
        HandPartMaterial = handPartMaterial;
        HeightM = heightM;
        FloorY = floorY;
        BodySlot = bodySlot;
        HeadSlot = headSlot;
        HandSlots = handSlots;
        Clips = clips;
        Sockets = sockets;
        NeckPos = neckPos;
    }

    public RenderResource Mesh { get; }

    public RenderResource ColorAtlas { get; }

    public RenderResource DepthAtlas { get; }

    public RenderResource? FallbackAtlas { get; }

    public RenderResource? FaceAtlas { get; }

    public Material Material { get; }

    /// <summary>Head-slot material with straight-on Face Fusion (standard 9–17° yaw cone), when a face atlas is present.</summary>
    public Material? HeadMaterial { get; }

    /// <summary>Head-slot material with Sticky Face Mode (wider 22–36° yaw cone for dialogue/portrait turns).</summary>
    public Material? StickyHeadMaterial { get; }

    public Material? HandPartMaterial { get; }

    public float HeightM { get; }

    public float FloorY { get; }

    public ushort BodySlot { get; }

    public ushort HeadSlot { get; }

    public VdtmHandSlots HandSlots { get; }

    public HashSet<string> Clips { get; }

    public IReadOnlyDictionary<string, VdtmSocket> Sockets { get; }

    public Vector3? NeckPos { get; }

    public bool HasDistinctHeadSlot => HeadSlot != BodySlot;

    public bool HasFaceFusion => HeadMaterial is not null;

    public Material ResolveHeadMaterial(bool stickyFaceMode) =>
        stickyFaceMode ? (StickyHeadMaterial ?? HeadMaterial ?? Material) : (HeadMaterial ?? Material);

    public void Dispose()
    {
        HandPartMaterial?.Dispose();
        StickyHeadMaterial?.Dispose();
        HeadMaterial?.Dispose();
        Material.Dispose();
        FaceAtlas?.Dispose();
        FallbackAtlas?.Dispose();
        DepthAtlas.Dispose();
        ColorAtlas.Dispose();
        Mesh.Dispose();
    }
}

/// <summary>
/// A figure sheet's live GPU Bone-Local VDTM asset (<c>"vdtm"</c>, a
/// <c>.vdtm.json</c> descriptor exported by <c>tales puppet orbit vdtm-engine</c>),
/// plus any modular wardrobe variants it references. Every Engine Animation and
/// VDTM material call lives here so baked sheets stay the seamless fallback.
/// </summary>
public sealed class VdtmArt : IDisposable
{
    private readonly IAnimationService _animation;
    private readonly VdtmShader _shader;
    private readonly VdtmVariant _base;
    private readonly List<VdtmVariant> _ownedVariants;
    private readonly Dictionary<(string Param, int Index), VdtmVariant> _wardrobe;

    private VdtmArt(
        IAnimationService animation,
        VdtmShader shader,
        VdtmVariant baseVariant,
        List<VdtmVariant> ownedVariants,
        Dictionary<(string Param, int Index), VdtmVariant> wardrobe)
    {
        _animation = animation;
        _shader = shader;
        _base = baseVariant;
        _ownedVariants = ownedVariants;
        _wardrobe = wardrobe;
    }

    public bool HasClip(string clip) => _base.Clips.Contains(clip);

    /// <summary>Uniform positive world scale that sizes the figure to <paramref name="height"/> cells tall.</summary>
    public float ScaleFor(float height) => height / MathF.Max(_base.HeightM, 1e-4f);

    /// <summary>Vertical lift placing the proxy's soles flush on <c>y = 0</c>.</summary>
    public float FloorLiftFor(float height) => -_base.FloorY * ScaleFor(height);

    /// <summary>World transform for a VDTM figure standing at <paramref name="ground"/> facing <paramref name="yawRadians"/> (0 = +Z).</summary>
    public Transform PlacementFor(Vector3 ground, float height, float yawRadians)
    {
        float scale = ScaleFor(height);
        float lift = -_base.FloorY * scale;
        return new Transform(
            new Vector3(ground.X, ground.Y + lift, ground.Z),
            Quaternion.CreateFromAxisAngle(Vector3.UnitY, yawRadians),
            new Vector3(scale, scale, scale));
    }

    /// <summary>Loads a checked sheet's <c>"vdtm"</c> descriptor and its wardrobe variants from its module bundle.</summary>
    public static VdtmArt? Load(
        IEngineContext engine,
        IModuleReader library,
        ModuleSource source,
        VdtmShader shader,
        IDefinition sprite,
        string descriptorPath)
    {
        bool sheetLit = sprite.Json.TryGetProperty("lit", out JsonElement sheetLitEl) && sheetLitEl.ValueKind == JsonValueKind.True;
        float sheetRoughness = sprite.Json.TryGetProperty("roughness", out JsonElement rEl) && rEl.ValueKind == JsonValueKind.Number
            ? Math.Clamp((float)rEl.GetDouble(), 0f, 1f)
            : 0.90f;
        return library.ReadModule(source.Location, bundle =>
        {
            Dictionary<string, VdtmVariant> loaded = new(StringComparer.Ordinal);
            List<VdtmVariant> owned = [];
            try
            {
                (VdtmVariant baseVariant, Dictionary<string, Dictionary<string, string>> variantPaths) =
                    LoadVariant(engine, bundle, shader, descriptorPath, sheetLit, sheetRoughness);
                loaded[descriptorPath] = baseVariant;
                owned.Add(baseVariant);

                Dictionary<string, IReadOnlyList<string>> sheetWardrobe = ReadWardrobe(sprite);
                Dictionary<(string Param, int Index), VdtmVariant> wardrobeMap = [];
                foreach ((string param, Dictionary<string, string> choices) in variantPaths)
                {
                    if (!sheetWardrobe.TryGetValue(param, out IReadOnlyList<string>? ordered))
                    {
                        continue;
                    }

                    for (int idx = 0; idx < ordered.Count; idx++)
                    {
                        if (!choices.TryGetValue(ordered[idx], out string? variantPath))
                        {
                            continue;
                        }

                        if (!loaded.TryGetValue(variantPath, out VdtmVariant? variant))
                        {
                            (variant, _) = LoadVariant(engine, bundle, shader, variantPath, sheetLit, sheetRoughness);
                            loaded[variantPath] = variant;
                            owned.Add(variant);
                        }

                        wardrobeMap[(param, idx + 1)] = variant;
                    }
                }

                return new VdtmArt(engine.Animation, shader, baseVariant, owned, wardrobeMap);
            }
            catch
            {
                foreach (VdtmVariant variant in owned)
                {
                    variant.Dispose();
                }

                throw;
            }
        });
    }

    /// <summary>Creates a live animated figure bound to <paramref name="objectId"/> (and <paramref name="headObjectId"/> when head swaps differ from body).</summary>
    public VdtmFigure CreateFigure(ulong objectId, ulong headObjectId, IReadOnlyDictionary<string, int> held)
    {
        VdtmFigure figure = new(_animation, _shader, this, objectId, headObjectId);
        figure.ApplyWardrobe(held, retired: null);
        return figure;
    }

    internal (VdtmVariant Body, VdtmVariant Head) ResolveVariants(IReadOnlyDictionary<string, int> held)
    {
        VdtmVariant body = _base;
        VdtmVariant head = _base;
        if (held.TryGetValue("outfit", out int outfitIndex)
            && outfitIndex > 0
            && _wardrobe.TryGetValue(("outfit", outfitIndex), out VdtmVariant? outfitVariant))
        {
            body = outfitVariant;
        }

        if (held.TryGetValue("head", out int headIndex)
            && headIndex > 0
            && _wardrobe.TryGetValue(("head", headIndex), out VdtmVariant? headVariant))
        {
            head = headVariant;
        }

        return (body, head);
    }

    public void Dispose()
    {
        foreach (VdtmVariant variant in _ownedVariants)
        {
            variant.Dispose();
        }

        _ownedVariants.Clear();
    }

    private static (VdtmVariant Variant, Dictionary<string, Dictionary<string, string>> Wardrobe) LoadVariant(
        IEngineContext engine,
        ProductContentBundle bundle,
        VdtmShader shader,
        string descriptorPath,
        bool sheetLit,
        float sheetRoughness)
    {
        using JsonDocument doc = JsonDocument.Parse(bundle.ReadBytes(descriptorPath));
        JsonElement root = doc.RootElement;
        string dir = descriptorPath.Contains('/', StringComparison.Ordinal)
            ? descriptorPath[..(descriptorPath.LastIndexOf('/') + 1)]
            : string.Empty;

        string meshPath = ResolveSibling(dir, root.GetProperty("mesh").GetString()!);
        string colorPath = ResolveSibling(dir, root.GetProperty("color").GetString()!);
        string depthPath = ResolveSibling(dir, root.GetProperty("depth").GetString()!);
        string? fallbackPath = root.TryGetProperty("fallback", out JsonElement fbEl) && fbEl.ValueKind == JsonValueKind.String
            ? ResolveSibling(dir, fbEl.GetString()!)
            : null;
        string? facePath = null;
        Vector3 faceCenter = Vector3.Zero;
        float faceOrtho = 0f;
        float faceSplitV = 0.47f;
        if (root.TryGetProperty("face", out JsonElement faceEl) && faceEl.ValueKind == JsonValueKind.Object &&
            faceEl.TryGetProperty("atlas", out JsonElement faceAtlasEl) && faceAtlasEl.ValueKind == JsonValueKind.String &&
            faceAtlasEl.GetString() is string faceRel)
        {
            facePath = ResolveSibling(dir, faceRel);
            faceCenter = ReadVec3(faceEl.GetProperty("center"));
            faceOrtho = (float)faceEl.GetProperty("ortho_scale").GetDouble();
            faceSplitV = faceEl.TryGetProperty("split_v", out JsonElement svEl) ? (float)svEl.GetDouble() : 0.47f;
        }

        RenderResource? mesh = null;
        RenderResource? colorAtlas = null;
        RenderResource? depthAtlas = null;
        RenderResource? fallbackAtlas = null;
        RenderResource? faceAtlas = null;
        Material? material = null;
        Material? headMaterial = null;
        Material? stickyHeadMaterial = null;
        Material? handPartMaterial = null;
        try
        {
            using (ContentReference meshRef = bundle.OpenReference(meshPath))
            {
                mesh = engine.Animation.OpenAnimatedMeshFromContent(new(meshRef));
            }

            using (ContentReference colorRef = bundle.OpenReference(colorPath))
            {
                colorAtlas = engine.Graphics.OpenResourceFromContent(
                    new RenderResourceContentRequest(colorRef, TextureFilter.Linear, TextureWrap.Clamp, TextureColorSpace.Srgb)).Handle;
            }

            using (ContentReference depthRef = bundle.OpenReference(depthPath))
            {
                depthAtlas = engine.Graphics.OpenResourceFromContent(
                    new RenderResourceContentRequest(depthRef, TextureFilter.Nearest, TextureWrap.Clamp, TextureColorSpace.Linear)).Handle;
            }

            if (fallbackPath is not null)
            {
                using ContentReference fallbackRef = bundle.OpenReference(fallbackPath);
                fallbackAtlas = engine.Graphics.OpenResourceFromContent(
                    new RenderResourceContentRequest(fallbackRef, TextureFilter.Linear, TextureWrap.Clamp, TextureColorSpace.Srgb)).Handle;
            }

            if (facePath is not null && faceOrtho > 1e-4f)
            {
                using ContentReference faceRef = bundle.OpenReference(facePath);
                faceAtlas = engine.Graphics.OpenResourceFromContent(
                    new RenderResourceContentRequest(faceRef, TextureFilter.Linear, TextureWrap.Clamp, TextureColorSpace.Srgb)).Handle;
            }

            Vector3 target = ReadVec3(root.GetProperty("target"));
            float orthoScale = (float)root.GetProperty("ortho_scale").GetDouble();
            float pitchRad = (float)(root.GetProperty("pitch_deg").GetDouble() * Math.PI / 180.0);
            Vector2 uvMin = ReadVec2(root.GetProperty("uv_min"));
            Vector2 uvMax = ReadVec2(root.GetProperty("uv_max"));
            float invUSpan = 1f / MathF.Max(uvMax.X - uvMin.X, 1e-4f);
            float invVSpan = 1f / MathF.Max(uvMax.Y - uvMin.Y, 1e-4f);
            float zMin = (float)root.GetProperty("z_min").GetDouble();
            float zMax = (float)root.GetProperty("z_max").GetDouble();
            float sharpness = root.TryGetProperty("sharpness", out JsonElement sharpEl) ? (float)sharpEl.GetDouble() : 10f;
            Vector3 bboxMin = ReadVec3(root.GetProperty("bbox_min"));
            float bboxSpan = (float)root.GetProperty("bbox_span").GetDouble();
            Vector3 relSpan = fallbackAtlas is not null && root.TryGetProperty("bbox_max", out JsonElement bmaxEl)
                ? Vector3.Clamp((ReadVec3(bmaxEl) - bboxMin) / MathF.Max(bboxSpan, 1e-4f), new Vector3(1e-4f), Vector3.One)
                : (fallbackAtlas is not null ? Vector3.One : Vector3.Zero);

            int views = root.GetProperty("views").GetInt32();
            JsonElement grid = root.GetProperty("grid");
            float cols = grid[0].GetInt32();
            float rows = grid[1].GetInt32();
            float yaw0Rad = (float)(root.GetProperty("yaw0_deg").GetDouble() * Math.PI / 180.0);
            float yawStepRad = (float)(root.GetProperty("yaw_step_deg").GetDouble() * Math.PI / 180.0);

            Vector4 p0 = new(target.X, target.Y, target.Z, orthoScale);
            Vector4 p1 = new(pitchRad, uvMin.X, uvMin.Y, invUSpan);
            Vector4 p2 = new(invVSpan, zMin, zMax, sharpness);
            Vector4 p3 = new(bboxMin.X, bboxMin.Y, bboxMin.Z, bboxSpan);
            Vector4 p4 = new(relSpan.X, relSpan.Y, relSpan.Z, views);
            RenderResourceReference fallbackRefHandle = fallbackAtlas is { } fb ? fb : default(RenderResourceReference);

            bool lit = sheetLit || (root.TryGetProperty("lit", out JsonElement litEl) && litEl.ValueKind == JsonValueKind.True);
            RenderResource chosenShader = lit ? shader.LitShader : shader.Shader;
            float roughness = lit
                ? (root.TryGetProperty("roughness", out JsonElement descRoughEl) && descRoughEl.ValueKind == JsonValueKind.Number
                    ? Math.Clamp((float)descRoughEl.GetDouble(), 0f, 1f)
                    : sheetRoughness)
                : 0f;

            MaterialRequest baseRequest = new MaterialRequest(
                new Color(1, 1, 1, 1),
                colorAtlas,
                roughness,
                new Color(1, 1, 1, 1),
                Vector3.Zero,
                0f,
                false,
                MaterialAlphaMode.Mask,
                0.5f)
            with
            {
                Shader = new MaterialShader(chosenShader, p0, p1, p2, p3, depthAtlas, fallbackRefHandle) with
                {
                    Parameter4 = p4,
                    Skinned = true,
                },
                TextureScale = new Vector2(cols, rows),
                TextureOffset = new Vector2(yaw0Rad, yawStepRad),
                Unlit = !lit,
            };
            material = engine.Graphics.CreateMaterial(baseRequest);

            if (faceAtlas is { } fAtlas)
            {
                Vector4 p5 = new(faceCenter.X, faceCenter.Y, faceCenter.Z, faceOrtho);
                Vector4 p6 = new(0f, 0f, faceSplitV, 1f);
                // Normal orbit cone (9..17 deg yaw, 0.42..0.72 normal) vs Sticky Face Mode (22..36 deg yaw, 0.24..0.56 normal)
                Vector4 p7Normal = new(MathF.Cos(17f * MathF.PI / 180f), MathF.Cos(9f * MathF.PI / 180f), 0.42f, 0.72f);
                Vector4 p7Sticky = new(MathF.Cos(36f * MathF.PI / 180f), MathF.Cos(22f * MathF.PI / 180f), 0.24f, 0.56f);

                headMaterial = engine.Graphics.CreateMaterial(baseRequest with
                {
                    EmissionMap = fAtlas,
                    Shader = baseRequest.Shader with
                    {
                        Parameter5 = p5,
                        Parameter6 = p6,
                        Parameter7 = p7Normal,
                    },
                });

                stickyHeadMaterial = engine.Graphics.CreateMaterial(baseRequest with
                {
                    EmissionMap = fAtlas,
                    Shader = baseRequest.Shader with
                    {
                        Parameter5 = p5,
                        Parameter6 = p6,
                        Parameter7 = p7Sticky,
                    },
                });
            }

            float heightM = (float)root.GetProperty("height_m").GetDouble();
            float floorY = root.TryGetProperty("floor_y", out JsonElement floorEl) ? (float)floorEl.GetDouble() : 0f;
            ushort bodySlot = 0;
            ushort headSlot = 1;
            ushort? handRSlot = null;
            ushort? handLSlot = null;
            ushort? fistRSlot = null;
            ushort? fistLSlot = null;
            ushort? openRSlot = null;
            ushort? openLSlot = null;
            if (root.TryGetProperty("slots", out JsonElement slotsEl))
            {
                if (slotsEl.TryGetProperty("body", out JsonElement bEl))
                {
                    bodySlot = (ushort)bEl.GetInt32();
                }

                if (slotsEl.TryGetProperty("head", out JsonElement hEl))
                {
                    headSlot = (ushort)hEl.GetInt32();
                }

                if (slotsEl.TryGetProperty("hand_r", out JsonElement hrEl))
                {
                    handRSlot = (ushort)hrEl.GetInt32();
                }

                if (slotsEl.TryGetProperty("hand_l", out JsonElement hlEl))
                {
                    handLSlot = (ushort)hlEl.GetInt32();
                }

                if (slotsEl.TryGetProperty("fist_r", out JsonElement frEl))
                {
                    fistRSlot = (ushort)frEl.GetInt32();
                }

                if (slotsEl.TryGetProperty("fist_l", out JsonElement flEl))
                {
                    fistLSlot = (ushort)flEl.GetInt32();
                }

                if (slotsEl.TryGetProperty("open_r", out JsonElement orEl))
                {
                    openRSlot = (ushort)orEl.GetInt32();
                }

                if (slotsEl.TryGetProperty("open_l", out JsonElement olEl))
                {
                    openLSlot = (ushort)olEl.GetInt32();
                }
            }

            VdtmHandSlots handSlots = new(handRSlot, handLSlot, fistRSlot, fistLSlot, openRSlot, openLSlot);
            if (fistRSlot.HasValue || fistLSlot.HasValue || openRSlot.HasValue || openLSlot.HasValue)
            {
                Color skinColor = new(0.68f, 0.48f, 0.38f, 1f);
                if (root.TryGetProperty("skin_tint", out JsonElement tintEl) && tintEl.ValueKind == JsonValueKind.Array && tintEl.GetArrayLength() >= 3)
                {
                    skinColor = new Color(
                        (float)tintEl[0].GetDouble(),
                        (float)tintEl[1].GetDouble(),
                        (float)tintEl[2].GetDouble(),
                        1f);
                }

                handPartMaterial = engine.Graphics.CreateMaterial(new MaterialRequest(
                    skinColor,
                    default,
                    0.92f,
                    new Color(1, 1, 1, 1),
                    Vector3.Zero,
                    0f,
                    false,
                    MaterialAlphaMode.Opaque,
                    0f));
            }

            HashSet<string> clips = engine.Animation.ReadClips(mesh).ToArray()
                .Select(clip => clip.Id)
                .ToHashSet(StringComparer.Ordinal);

            Dictionary<string, Dictionary<string, string>> wardrobe = new(StringComparer.Ordinal);
            if (root.TryGetProperty("wardrobe", out JsonElement wardEl) && wardEl.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty param in wardEl.EnumerateObject())
                {
                    if (param.Value.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    Dictionary<string, string> choices = new(StringComparer.Ordinal);
                    foreach (JsonProperty choice in param.Value.EnumerateObject())
                    {
                        if (choice.Value.ValueKind == JsonValueKind.String && choice.Value.GetString() is string rel)
                        {
                            choices[choice.Name] = ResolveSibling(dir, rel);
                        }
                    }

                    wardrobe[param.Name] = choices;
                }
            }

            Dictionary<string, VdtmSocket> sockets = new(StringComparer.Ordinal);
            if (root.TryGetProperty("sockets", out JsonElement socksEl) && socksEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement sEl in socksEl.EnumerateArray())
                {
                    if (sEl.ValueKind != JsonValueKind.Object || !sEl.TryGetProperty("name", out JsonElement nEl))
                    {
                        continue;
                    }

                    string? sName = nEl.GetString();
                    if (string.IsNullOrWhiteSpace(sName))
                    {
                        continue;
                    }

                    int boneIdx = sEl.TryGetProperty("bone_index", out JsonElement biEl) ? biEl.GetInt32() : 0;
                    string boneName = sEl.TryGetProperty("bone", out JsonElement bnEl) ? (bnEl.GetString() ?? "") : "";
                    Vector3 restPos = sEl.TryGetProperty("rest_pos", out JsonElement rpEl) && rpEl.ValueKind == JsonValueKind.Array
                        ? ReadVec3(rpEl)
                        : Vector3.Zero;
                    Vector3 restDir = sEl.TryGetProperty("rest_dir", out JsonElement rdEl) && rdEl.ValueKind == JsonValueKind.Array
                        ? ReadVec3(rdEl)
                        : Vector3.UnitY;
                    sockets[sName] = new VdtmSocket(sName, boneIdx, boneName, restPos, restDir);
                }
            }

            Vector3? neckPos = root.TryGetProperty("neck_pos", out JsonElement neckEl) && neckEl.ValueKind == JsonValueKind.Array
                ? ReadVec3(neckEl)
                : null;

            return (new VdtmVariant(mesh, colorAtlas, depthAtlas, fallbackAtlas, faceAtlas, material, headMaterial, stickyHeadMaterial, handPartMaterial, heightM, floorY, bodySlot, headSlot, handSlots, clips, sockets, neckPos), wardrobe);
        }
        catch
        {
            handPartMaterial?.Dispose();
            stickyHeadMaterial?.Dispose();
            headMaterial?.Dispose();
            material?.Dispose();
            faceAtlas?.Dispose();
            fallbackAtlas?.Dispose();
            depthAtlas?.Dispose();
            colorAtlas?.Dispose();
            mesh?.Dispose();
            throw;
        }
    }

    private static string ResolveSibling(string dir, string path)
    {
        return path.Contains('/', StringComparison.Ordinal) || dir.Length == 0 ? path : dir + path;
    }

    private static Vector2 ReadVec2(JsonElement array) => new((float)array[0].GetDouble(), (float)array[1].GetDouble());

    private static Vector3 ReadVec3(JsonElement array) => new((float)array[0].GetDouble(), (float)array[1].GetDouble(), (float)array[2].GetDouble());

    private static Dictionary<string, IReadOnlyList<string>> ReadWardrobe(IDefinition sheet)
    {
        Dictionary<string, IReadOnlyList<string>> wardrobe = [];
        if (sheet.Json.TryGetProperty("wardrobe", out JsonElement declared))
        {
            foreach (JsonProperty param in declared.EnumerateObject())
            {
                wardrobe[param.Name] = param.Value.EnumerateArray().Select(choice => choice.GetString()!).ToList();
            }
        }

        return wardrobe;
    }
}

/// <summary>
/// One live GPU-skinned VDTM character instance on screen: its primary body
/// appearance/animation and, when modular head gear uses a different mesh, a
/// frame-locked head appearance/animation sharing the exact same rig and clips.
/// </summary>
public sealed class VdtmFigure
{
    private const float DefaultBlendSeconds = 0.12f;

    private readonly IAnimationService _animation;
    private readonly VdtmShader _shader;
    private readonly VdtmArt _art;
    private readonly ulong _objectId;
    private readonly ulong _headObjectId;
    private VdtmVariant? _bodyVariant;
    private VdtmVariant? _headVariant;
    private Appearance? _primary;
    private AnimationInstance? _primaryInstance;
    private Appearance? _head;
    private AnimationInstance? _headInstance;
    private string? _clip;
    private bool _loop;
    private VdtmHandPose _rightHand = VdtmHandPose.BakedOpen;
    private VdtmHandPose _leftHand = VdtmHandPose.BakedOpen;
    private bool _stickyFaceMode;

    public ulong PrimaryObjectId => _objectId;

    public AnimationInstance? PrimaryInstance => _primaryInstance;

    public VdtmVariant? BodyVariant => _bodyVariant;

    /// <summary>
    /// Resolves a logical socket name (for example <c>hand_r</c>, <c>hand_l</c>, <c>back</c>)
    /// to a concrete joint on this VDTM figure's skeleton, checking authored <c>sockets</c> first
    /// and falling back to the standard humanoid rig bone names.
    /// </summary>
    public (string BoneName, int BoneIndex, Vector3 RestPos)? ResolveSocket(string socketName)
    {
        if (_bodyVariant is null)
        {
            return null;
        }

        string normalized = socketName.Trim().ToLowerInvariant();
        string[] aliases = normalized switch
        {
            "hand_r" => ["hand_r", "weapon_r"],
            "weapon_r" => ["weapon_r", "hand_r"],
            "hand_l" or "offhand" => ["hand_l", "weapon_l", "offhand"],
            "weapon_l" => ["weapon_l", "hand_l"],
            _ => [normalized],
        };

        ReadOnlySpan<AnimationJointInfo> joints = _animation.ReadJoints(_bodyVariant.Mesh).Span;
        foreach (string alias in aliases)
        {
            if (_bodyVariant.Sockets.TryGetValue(alias, out VdtmSocket sock))
            {
                string bone = sock.BoneName;
                int index = sock.BoneIndex;
                if (string.IsNullOrEmpty(bone) && index >= 0 && index < joints.Length)
                {
                    bone = joints[index].Id;
                }

                if (!string.IsNullOrEmpty(bone))
                {
                    return (bone, index, sock.RestPos);
                }
            }
        }

        string? fallbackBone = normalized switch
        {
            "hand_r" or "weapon_r" => "forearm_r",
            "hand_l" or "weapon_l" or "offhand" => "forearm_l",
            "back" => "spine2",
            "head" => "head",
            "waist" => "pelvis",
            _ => null,
        };
        if (fallbackBone is not null)
        {
            for (int i = 0; i < joints.Length; i++)
            {
                if (string.Equals(joints[i].Id, fallbackBone, StringComparison.OrdinalIgnoreCase))
                {
                    return (joints[i].Id, i, Vector3.Zero);
                }
            }
        }

        return null;
    }

    public VdtmFigure(IAnimationService animation, VdtmShader shader, VdtmArt art, ulong objectId, ulong headObjectId)
    {
        _animation = animation;
        _shader = shader;
        _art = art;
        _objectId = objectId;
        _headObjectId = headObjectId;
    }

    /// <summary>Updates modular outfit/head composition for <paramref name="held"/>, retiring replaced handles into <paramref name="retired"/>.</summary>
    public void ApplyWardrobe(IReadOnlyDictionary<string, int> held, List<IDisposable>? retired)
    {
        (VdtmVariant nextBody, VdtmVariant nextHead) = _art.ResolveVariants(held);
        if (_primary is not null && ReferenceEquals(nextBody, _bodyVariant) && ReferenceEquals(nextHead, _headVariant))
        {
            return;
        }

        bool splitHead = !ReferenceEquals(nextBody, nextHead) && nextBody.HasDistinctHeadSlot && nextHead.HasDistinctHeadSlot;
        bool bodyChanged = _primary is null || !ReferenceEquals(nextBody, _bodyVariant);
        if (bodyChanged)
        {
            RetirePart(ref _primaryInstance, ref _primary, retired);
            _primary = _animation.CreateAnimatedMeshAppearance(new(nextBody.Mesh));
            _primaryInstance = _animation.CreateInstance(new(_primary, _objectId));
        }

        _bodyVariant = nextBody;
        Material? headHandMat = splitHead ? nextHead.HandPartMaterial : null;
        _animation.UpdateAnimatedMeshMaterials(new(_primary!, Bindings(nextBody, showBody: true, showHead: !splitHead, _rightHand, _leftHand, headHandMat)));

        if (splitHead)
        {
            if (_head is null || !ReferenceEquals(nextHead, _headVariant))
            {
                RetirePart(ref _headInstance, ref _head, retired);
                _head = _animation.CreateAnimatedMeshAppearance(new(nextHead.Mesh));
                _headInstance = _animation.CreateInstance(new(_head, _headObjectId));
            }

            _animation.UpdateAnimatedMeshMaterials(new(_head!, Bindings(nextHead, showBody: false, showHead: true, VdtmHandPose.Hidden, VdtmHandPose.Hidden)));
        }
        else
        {
            RetirePart(ref _headInstance, ref _head, retired);
        }

        _headVariant = nextHead;
        if (_clip is string activeClip)
        {
            ApplyPlayback(activeClip, _loop, fadeSeconds: 0f);
        }
    }

    /// <summary>Plays <paramref name="clip"/> with smooth skeletal cross-fading; skips redundant restarts on an active loop.</summary>
    public void Play(string clip, bool loop, float fadeSeconds = DefaultBlendSeconds)
    {
        if (!_art.HasClip(clip))
        {
            return;
        }

        if (loop && _loop && _clip == clip)
        {
            return;
        }

        bool hadClip = _clip is not null;
        _clip = clip;
        _loop = loop;
        ApplyPlayback(clip, loop, hadClip ? fadeSeconds : 0f);
    }

    /// <summary>Publishes the figure's active appearance fact(s) into <paramref name="facts"/>.</summary>
    public void EmitFacts(Transform placement, bool visible, List<AppearanceFact> facts)
    {
        if (_primary is not null)
        {
            facts.Add(new AppearanceFact(_objectId, false, 0, placement, _primary, visible, RenderLayer.Scene));
        }

        if (_head is not null)
        {
            Transform headPlacement = placement;
            if (_bodyVariant?.NeckPos is Vector3 bNeck && _headVariant?.NeckPos is Vector3 hNeck)
            {
                Vector3 delta = (bNeck - hNeck - new Vector3(0f, 0.008f, 0f)) * placement.Scale;
                headPlacement = new Transform(placement.Translation + Vector3.Transform(delta, placement.Rotation), placement.Rotation, placement.Scale);
            }

            facts.Add(new AppearanceFact(_headObjectId, false, 0, headPlacement, _head, visible, RenderLayer.Scene));
        }
    }

    /// <summary>Disposes retained animation instances immediately (releasing their object-ID leases), and returns appearances to retire after the next snapshot.</summary>
    public IEnumerable<IDisposable> RetireAndReleaseInstances()
    {
        _primaryInstance?.Dispose();
        _primaryInstance = null;
        _headInstance?.Dispose();
        _headInstance = null;

        if (_primary is not null)
        {
            Appearance primary = _primary;
            _primary = null;
            yield return primary;
        }

        if (_head is not null)
        {
            Appearance head = _head;
            _head = null;
            yield return head;
        }
    }

    /// <summary>Hard-switches either hand slot between baked open, closed fist, sculpted open, or hidden in 0 ms.</summary>
    public void SetHands(VdtmHandPose right, VdtmHandPose left)
    {
        if (_rightHand == right && _leftHand == left)
        {
            return;
        }

        _rightHand = right;
        _leftHand = left;
        if (_primary is not null && _bodyVariant is not null)
        {
            bool splitHead = _head is not null;
            Material? headHandMat = splitHead ? _headVariant?.HandPartMaterial : null;
            _animation.UpdateAnimatedMeshMaterials(new(_primary, Bindings(_bodyVariant, showBody: true, showHead: !splitHead, _rightHand, _leftHand, headHandMat)));
        }
    }

    /// <summary>Toggles Sticky Face Mode (wider 22–36° yaw hold for close-up dialogue/portrait turns) in 0 ms.</summary>
    public void SetFaceMode(bool sticky)
    {
        if (_stickyFaceMode == sticky)
        {
            return;
        }

        _stickyFaceMode = sticky;
        if (_primary is not null && _bodyVariant is not null)
        {
            bool splitHead = _head is not null;
            Material? headHandMat = splitHead ? _headVariant?.HandPartMaterial : null;
            _animation.UpdateAnimatedMeshMaterials(new(_primary, Bindings(_bodyVariant, showBody: true, showHead: !splitHead, _rightHand, _leftHand, headHandMat)));
        }

        if (_head is not null && _headVariant is not null)
        {
            _animation.UpdateAnimatedMeshMaterials(new(_head, Bindings(_headVariant, showBody: false, showHead: true, VdtmHandPose.Hidden, VdtmHandPose.Hidden)));
        }
    }

    private MeshMaterialBinding[] Bindings(VdtmVariant variant, bool showBody, bool showHead, VdtmHandPose rightHand, VdtmHandPose leftHand, Material? handPartOverride = null)
    {
        List<MeshMaterialBinding> bindings = [];
        if (!variant.HasDistinctHeadSlot)
        {
            bindings.Add(new MeshMaterialBinding(variant.BodySlot, showBody || showHead ? variant.Material : _shader.Hidden));
        }
        else
        {
            bindings.Add(new MeshMaterialBinding(variant.BodySlot, showBody ? variant.Material : _shader.Hidden));
            bindings.Add(new MeshMaterialBinding(variant.HeadSlot, showHead ? variant.ResolveHeadMaterial(_stickyFaceMode) : _shader.Hidden));
        }

        VdtmHandSlots hs = variant.HandSlots;
        // When a modular head variant supplies a bare-hand skin material, promote BakedOpen hands
        // to SculptedOpen so the character's hands match their face skin tone on any shared outfit.
        VdtmHandPose effRight = handPartOverride is not null && rightHand == VdtmHandPose.BakedOpen && hs.OpenR is not null ? VdtmHandPose.SculptedOpen : rightHand;
        VdtmHandPose effLeft = handPartOverride is not null && leftHand == VdtmHandPose.BakedOpen && hs.OpenL is not null ? VdtmHandPose.SculptedOpen : leftHand;
        Material partMat = handPartOverride ?? variant.HandPartMaterial ?? variant.Material;
        if (hs.HandR is ushort hr)
        {
            bindings.Add(new MeshMaterialBinding(hr, showBody && effRight == VdtmHandPose.BakedOpen ? variant.Material : _shader.Hidden));
        }

        if (hs.HandL is ushort hl)
        {
            bindings.Add(new MeshMaterialBinding(hl, showBody && effLeft == VdtmHandPose.BakedOpen ? variant.Material : _shader.Hidden));
        }

        if (hs.FistR is ushort fr)
        {
            bindings.Add(new MeshMaterialBinding(fr, showBody && effRight == VdtmHandPose.Fist ? partMat : _shader.Hidden));
        }

        if (hs.FistL is ushort fl)
        {
            bindings.Add(new MeshMaterialBinding(fl, showBody && effLeft == VdtmHandPose.Fist ? partMat : _shader.Hidden));
        }

        if (hs.OpenR is ushort orSlot)
        {
            bindings.Add(new MeshMaterialBinding(orSlot, showBody && effRight == VdtmHandPose.SculptedOpen ? partMat : _shader.Hidden));
        }

        if (hs.OpenL is ushort olSlot)
        {
            bindings.Add(new MeshMaterialBinding(olSlot, showBody && effLeft == VdtmHandPose.SculptedOpen ? partMat : _shader.Hidden));
        }

        return [.. bindings];
    }

    private void ApplyPlayback(string clip, bool loop, float fadeSeconds)
    {
        AnimationLoopMode mode = loop ? AnimationLoopMode.Repeat : AnimationLoopMode.Once;
        bool hasFade = fadeSeconds > 0f;
        if (_primaryInstance is not null)
        {
            _animation.SetPlayback(new AnimationPlaybackRequest(
                _primaryInstance,
                AnimationPlaybackKind.Play,
                clip,
                mode,
                1f,
                1f,
                !loop,
                fadeSeconds,
                hasFade,
                0f));
        }

        if (_headInstance is not null)
        {
            _animation.SetPlayback(new AnimationPlaybackRequest(
                _headInstance,
                AnimationPlaybackKind.Play,
                clip,
                mode,
                1f,
                1f,
                !loop,
                fadeSeconds,
                hasFade,
                0f));
        }
    }

    private static void RetirePart(ref AnimationInstance? instance, ref Appearance? appearance, List<IDisposable>? retired)
    {
        // Dispose the animation instance immediately so the object ID is free for a replacement instance right away;
        // the appearance stays alive until retired after the next snapshot publish.
        if (instance is not null)
        {
            instance.Dispose();
            instance = null;
        }

        if (appearance is not null)
        {
            if (retired is not null)
            {
                retired.Add(appearance);
            }
            else
            {
                appearance.Dispose();
            }

            appearance = null;
        }
    }
}
