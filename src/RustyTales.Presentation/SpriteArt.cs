using System.Numerics;
using System.Text.Json;
using Rusty.Engine;
using RustyTales.Kernel.Definitions;
using RustyTales.Sdk.Presentation;

namespace RustyTales.Presentation;

/// <summary>
/// A sheet asset used as a figure, admitted to the Engine: an atlas of its frames sized in
/// world units (a cell is 1), the pivot its anchor stands on, and its
/// animations as playback frames. By default figures are unlit Engine sprites;
/// when <c>"lit": true</c> or <c>"normal"</c> is declared on the sheet asset,
/// figures draw as lit alpha-masked PBR quads with explicit tangent basis
/// oriented to the camera (handling mirrored billboards cleanly) so they shade
/// against scene ambient/fill, carried light, area point lights and FX flashes.
/// </summary>
public sealed class SpriteArt : IDisposable
{
    private readonly IGraphicsService _graphics;
    private readonly RenderResource _texture;
    private readonly float _alphaCutoff;
    private readonly Dictionary<string, (SpritePlaybackFrame[] Frames, bool Loop)> _animations = [];
    private readonly Dictionary<string, SheetAnimationClip> _animationClips = [];
    private string? _firstAnimation;
    private readonly Dictionary<string, string> _clips = [];
    private readonly Dictionary<string, bool> _directional = [];
    private readonly UvRect[] _frameRects;
    private readonly Material? _litMaterial;
    private Material? _hitFlashMaterial;
    private readonly SpriteMaterialDescriptor _unlitMaterial;
    private readonly Dictionary<(int Frame, bool Mirrored), (MeshResource Mesh, Appearance Appearance)> _litQuads = [];
    private readonly Dictionary<(int Frame, bool Mirrored), (MeshResource Mesh, Appearance Appearance)> _hitFlashQuads = [];

    private SpriteArt(
        IGraphicsService graphics,
        RenderResource texture,
        float alphaCutoff,
        SpriteAtlas atlas,
        int frameCount,
        Vector2 frameSizeWorld,
        Vector2 pivot,
        bool facesRight,
        float height,
        UvRect[] frameRects,
        bool isLit,
        float roughness,
        float normalScale,
        bool hasNormalMap,
        Material? litMaterial,
        SpriteMaterialDescriptor unlitMaterial)
    {
        _graphics = graphics;
        _texture = texture;
        _alphaCutoff = alphaCutoff;
        Atlas = atlas;
        FrameCount = frameCount;
        FrameSizeWorld = frameSizeWorld;
        Pivot = pivot;
        FacesRight = facesRight;
        Height = height;
        _frameRects = frameRects;
        IsLit = isLit;
        Roughness = roughness;
        NormalScale = normalScale;
        HasNormalMap = hasNormalMap;
        _litMaterial = litMaterial;
        _unlitMaterial = unlitMaterial;
    }

    public SpriteAtlas Atlas { get; }

    /// <summary>Total number of atlas frames admitted from the sheet (0 to FrameCount - 1).</summary>
    public int FrameCount { get; }

    /// <summary>Width and height of one frame in world cell units.</summary>
    public Vector2 FrameSizeWorld { get; }

    /// <summary>The anchor as a fraction of the frame, from its lower left.</summary>
    public Vector2 Pivot { get; }

    public bool FacesRight { get; }

    /// <summary>How tall a frame stands, in cells.</summary>
    public float Height { get; }

    /// <summary>Whether figures from this sheet use lit alpha-masked PBR quads instead of unlit sprites.</summary>
    public bool IsLit { get; }

    /// <summary>PBR roughness for lit sheets (default 0.85).</summary>
    public float Roughness { get; }

    /// <summary>Normal-map intensity multiplier for lit sheets (default 1.0).</summary>
    public float NormalScale { get; }

    /// <summary>Whether a linear normal atlas was admitted alongside the albedo atlas.</summary>
    public bool HasNormalMap { get; }

    /// <summary>The sheet's live GPU Bone-Local VDTM figure, when it names one; drawn in 3D with GPU skinning and calibrated orbit atlases.</summary>
    public VdtmArt? Vdtm { get; set; }

    public IReadOnlyCollection<string> Animations => _animations.Keys;

    /// <summary>The default animation for this sheet: <c>"idle"</c> when declared, else the first declared animation, else null.</summary>
    public string? DefaultAnimation => _animations.ContainsKey("idle") ? "idle" : _firstAnimation;

    /// <summary>Looks up the parsed <see cref="SheetAnimationClip"/> (with <c>frame_delays_ms</c> and <c>loop_from</c>) for <paramref name="animation"/>.</summary>
    public bool TryGetClip(string animation, out SheetAnimationClip clip) => _animationClips.TryGetValue(animation, out clip!);

    /// <summary>UV rectangle of <paramref name="frameIndex"/> in the sheet atlas.</summary>
    public UvRect FrameUvRect(int frameIndex) => _frameRects[Math.Clamp(frameIndex, 0, Math.Max(0, _frameRects.Length - 1))];

    /// <summary>Whether <paramref name="asset"/> requests lit PBR rendering (<c>lit: true</c> or a <c>normal</c> sheet).</summary>
    public static bool RequestsLit(IDefinition asset)
    {
        JsonElement json = asset.Json;
        if (json.TryGetProperty("normal", out JsonElement normalEl) && normalEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(normalEl.GetString()))
        {
            return true;
        }

        return json.TryGetProperty("lit", out JsonElement litEl) && litEl.ValueKind == JsonValueKind.True;
    }

    /// <summary>Admits a checked figure sheet's frames from its <paramref name="texture"/> and optional <paramref name="normalTexture"/>.</summary>
    public static SpriteArt Admit(
        IGraphicsService graphics,
        RenderResource texture,
        IDefinition asset,
        (int Width, int Height) image,
        RenderResource? normalTexture = null)
    {
        JsonElement json = asset.Json;
        int frameWidth = json.GetProperty("frame_size")[0].GetInt32();
        int frameHeight = json.GetProperty("frame_size")[1].GetInt32();
        int columns = image.Width / frameWidth;
        int count = json.TryGetProperty("frame_count", out JsonElement declared) ? declared.GetInt32() : columns * (image.Height / frameHeight);
        float height = (float)json.GetProperty("height").GetDouble();
        Vector2 size = new(height * frameWidth / frameHeight, height);

        SpriteAtlasFrame[] frames = new SpriteAtlasFrame[count];
        UvRect[] rects = new UvRect[count];
        for (int index = 0; index < count; index++)
        {
            int x = index % columns * frameWidth;
            int y = index / columns * frameHeight;
            frames[index] = TextureSampling.Frame(asset, (uint)index, x, y, frameWidth, frameHeight, image, size);
            rects[index] = TextureSampling.Region(asset, x, y, frameWidth, frameHeight, image);
        }

        // The anchor pixel's bottom edge stands on the floor, at its centre across.
        Vector2 pivot = json.TryGetProperty("anchor", out JsonElement anchor)
            ? new Vector2((anchor[0].GetInt32() + 0.5f) / frameWidth, 1 - ((anchor[1].GetInt32() + 1f) / frameHeight))
            : new Vector2(0.5f, 0);

        bool isLit = RequestsLit(asset);
        float roughness = json.TryGetProperty("roughness", out JsonElement roughEl) ? Math.Clamp((float)roughEl.GetDouble(), 0f, 1f) : 0.85f;
        float normalScale = json.TryGetProperty("normal_scale", out JsonElement nsEl) ? Math.Max(0f, (float)nsEl.GetDouble()) : 1.0f;
        bool hasNormal = normalTexture is not null;

        Material? litMaterial = null;
        if (isLit)
        {
            RenderResourceReference normalRef = normalTexture is RenderResource nrm ? (RenderResourceReference)nrm : default;
            litMaterial = graphics.CreateMaterial(new MaterialRequest(
                new Color(1, 1, 1, 1),
                texture,
                roughness,
                new Color(1, 1, 1, 1),
                Vector3.Zero,
                0f,
                true,
                MaterialAlphaMode.Mask,
                0.5f,
                0f,
                normalRef,
                normalScale));
        }

        // Default unlit world figures to alpha-cutout (Mask) so opaque sprite pixels
        // write depth cleanly and never inherit distant water/sky depth in distance fog.
        SpriteAlphaMode alphaMode = json.TryGetProperty("alpha_mode", out JsonElement alphaModeEl)
            && string.Equals(alphaModeEl.GetString(), "blend", StringComparison.OrdinalIgnoreCase)
            ? SpriteAlphaMode.Blend
            : SpriteAlphaMode.Mask;
        float alphaCutoff = json.TryGetProperty("alpha_cutoff", out JsonElement cutoffEl)
            ? Math.Clamp((float)cutoffEl.GetDouble(), 0f, 1f)
            : 0.5f;
        SpriteMaterialDescriptor unlitMaterial = new(
            SpriteLightingMode.Unlit,
            default,
            default,
            0f,
            0f,
            alphaMode,
            alphaCutoff,
            SpriteShadowPolicy.None);

        SpriteArt art = new(
            graphics,
            texture,
            alphaCutoff,
            graphics.CreateSpriteAtlas(new SpriteAtlasCreateRequest(texture, frames)),
            count,
            size,
            pivot,
            json.GetProperty("faces").GetString() == "right",
            height,
            rects,
            isLit,
            roughness,
            normalScale,
            hasNormal,
            litMaterial,
            unlitMaterial);

        if (json.TryGetProperty("animations", out JsonElement animations))
        {
            foreach (JsonProperty animation in animations.EnumerateObject())
            {
                SheetAnimationClip parsed = SheetAnimationTiming.Parse(animation.Value);
                SpritePlaybackFrame[] played = new SpritePlaybackFrame[parsed.Frames.Length];
                for (int i = 0; i < parsed.Frames.Length; i++)
                {
                    played[i] = new SpritePlaybackFrame((uint)parsed.Frames[i], parsed.FrameDelaysMs[i] / 1000.0);
                }

                bool directional = !animation.Value.TryGetProperty("directional", out JsonElement dirEl) || dirEl.GetBoolean();
                art._firstAnimation ??= animation.Name;
                art._animations[animation.Name] = (played, parsed.Loop);
                art._animationClips[animation.Name] = parsed;
                art._clips[animation.Name] = animation.Value.TryGetProperty("clip", out JsonElement clip) ? clip.GetString()! : animation.Name;
                art._directional[animation.Name] = directional;
            }
        }

        return art;
    }

    /// <summary>
    /// Returns the cached lit PBR quad <see cref="Appearance"/> for <paramref name="frameIndex"/>
    /// and horizontal mirror state <paramref name="mirrored"/>.
    /// </summary>
    public Appearance LitFrameAppearance(int frameIndex, bool mirrored)
    {
        if (_litMaterial is null)
        {
            throw new InvalidOperationException("LitFrameAppearance requires a lit or normal-mapped SpriteArt.");
        }

        int clamped = Math.Clamp(frameIndex, 0, Math.Max(0, FrameCount - 1));
        (int, bool) key = (clamped, mirrored);
        if (_litQuads.TryGetValue(key, out (MeshResource Mesh, Appearance Appearance) cached))
        {
            return cached.Appearance;
        }

        LitQuadGeometry quad = BuildLitQuad(FrameSizeWorld, Pivot, FrameUvRect(clamped), mirrored);
        MeshResource mesh = _graphics.CreateMeshResource(new MeshResourceCreateRequest(
            quad.Positions,
            quad.Normals,
            quad.Uvs,
            quad.Colors,
            quad.Indices,
            new[] { new MeshGroup(0, 0, (uint)quad.Indices.Length) },
            new[] { new MeshMaterialBinding(0, _litMaterial) },
            quad.Tangents));
        Appearance appearance = _graphics.CreateMeshAppearance(mesh);
        _litQuads[key] = (mesh, appearance);
        return appearance;
    }

    /// <summary>
    /// Returns a cached additive white emissive alpha-masked billboard quad appearance for
    /// <paramref name="frameIndex"/> (used for brief struck-actor hit-flashes on both lit and unlit sprites, #11882).
    /// </summary>
    public Appearance HitFlashAppearance(int frameIndex, bool mirrored)
    {
        int clamped = Math.Clamp(frameIndex, 0, Math.Max(0, FrameCount - 1));
        (int, bool) key = (clamped, mirrored);
        if (_hitFlashQuads.TryGetValue(key, out (MeshResource Mesh, Appearance Appearance) cached))
        {
            return cached.Appearance;
        }

        _hitFlashMaterial ??= _graphics.CreateMaterial(new MaterialRequest(
            new Color(1f, 1f, 1f, 1f),
            _texture,
            1f,
            new Color(1f, 1f, 1f, 1f),
            new Vector3(1f, 1f, 1f),
            2.4f,
            true,
            MaterialAlphaMode.Mask,
            _alphaCutoff));

        LitQuadGeometry quad = BuildLitQuad(FrameSizeWorld, Pivot, FrameUvRect(clamped), mirrored);
        MeshResource mesh = _graphics.CreateMeshResource(new MeshResourceCreateRequest(
            quad.Positions,
            quad.Normals,
            quad.Uvs,
            quad.Colors,
            quad.Indices,
            new[] { new MeshGroup(0, 0, (uint)quad.Indices.Length) },
            new[] { new MeshMaterialBinding(0, _hitFlashMaterial) },
            quad.Tangents));
        Appearance appearance = _graphics.CreateMeshAppearance(mesh);
        _hitFlashQuads[key] = (mesh, appearance);
        return appearance;
    }

    /// <summary>
    /// Builds a front-facing (+Z) quad standing on <paramref name="pivot"/> with explicit glTF-convention
    /// tangents so normal maps transform accurately into camera space both unmirrored and horizontally mirrored.
    /// </summary>
    public static LitQuadGeometry BuildLitQuad(Vector2 frameSize, Vector2 pivot, UvRect uv, bool mirrored)
    {
        float left = -pivot.X * frameSize.X;
        float right = (1f - pivot.X) * frameSize.X;
        float bottom = -pivot.Y * frameSize.Y;
        float top = (1f - pivot.Y) * frameSize.Y;

        float uLeft = mirrored ? uv.U1 : uv.U0;
        float uRight = mirrored ? uv.U0 : uv.U1;
        float vTop = uv.V0;
        float vBottom = uv.V1;

        // Positive CCW winding facing +Z. Tangent points along +U, bitangent B = cross(N, T) * w points along +V (-Y).
        // Unmirrored: +U is +X, so T = (+1, 0, 0), w = -1 => B = (0, -1, 0).
        // Mirrored:   +U is -X, so T = (-1, 0, 0), w = +1 => B = (0, -1, 0) (flips X normal component while keeping Y upright).
        Vector4 tangent = mirrored ? new Vector4(-1f, 0f, 0f, 1f) : new Vector4(1f, 0f, 0f, -1f);

        Vector3[] positions =
        [
            new(left, bottom, 0f),
            new(right, bottom, 0f),
            new(right, top, 0f),
            new(left, top, 0f),
        ];
        Vector3[] normals = [Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ, Vector3.UnitZ];
        Vector2[] uvs =
        [
            new(uLeft, vBottom),
            new(uRight, vBottom),
            new(uRight, vTop),
            new(uLeft, vTop),
        ];
        Color[] colors = [new(1, 1, 1, 1), new(1, 1, 1, 1), new(1, 1, 1, 1), new(1, 1, 1, 1)];
        Vector4[] tangents = [tangent, tangent, tangent, tangent];
        uint[] indices = [0, 1, 2, 0, 2, 3];
        return new LitQuadGeometry(positions, normals, uvs, colors, tangents, indices);
    }

    /// <summary>
    /// Computes the billboard rotation that turns local +Z toward <paramref name="eye"/>
    /// (around +Y for cylindrical billboards, or full 3D look-at for spherical billboards).
    /// </summary>
    public static Quaternion BillboardRotation(Vector3 ground, float height, Vector3 eye, BillboardMode mode)
    {
        if (mode == BillboardMode.Cylindrical)
        {
            float dx = eye.X - ground.X;
            float dz = eye.Z - ground.Z;
            if ((dx * dx) + (dz * dz) < 1e-8f)
            {
                return Quaternion.Identity;
            }

            float yaw = MathF.Atan2(dx, dz);
            return Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw);
        }

        Vector3 center = ground + new Vector3(0f, height * 0.5f, 0f);
        Vector3 forward = eye - center;
        if (forward.LengthSquared() < 1e-8f)
        {
            return Quaternion.Identity;
        }

        Vector3 z = Vector3.Normalize(forward);
        Vector3 upHint = MathF.Abs(Vector3.Dot(z, Vector3.UnitY)) > 0.995f ? -Vector3.UnitZ : Vector3.UnitY;
        Vector3 x = Vector3.Normalize(Vector3.Cross(upHint, z));
        Vector3 y = Vector3.Cross(z, x);
        Matrix4x4 basis = new(
            x.X, x.Y, x.Z, 0f,
            y.X, y.Y, y.Z, 0f,
            z.X, z.Y, z.Z, 0f,
            0f, 0f, 0f, 1f);
        return Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(basis));
    }

    public SpriteAlphaMode UnlitAlphaMode => _unlitMaterial.AlphaMode;

    /// <summary>
    /// A new unlit figure showing frame 0, standing on its anchor. Cylindrical
    /// figures turn to the camera around the vertical axis (for the level
    /// camera); spherical ones face it fully, so they stay upright under a
    /// camera looking down (combat).
    /// </summary>
    public Appearance CreateFigure(BillboardMode billboard = BillboardMode.Cylindrical)
    {
        return _graphics.CreateSpriteFromAtlas(new SpriteFromAtlasRequest(
            Atlas, 0, Pivot, Vector2.One, billboard, SpriteSizeMode.World, 0, SpriteDepthPolicy.Default, new Color(1, 1, 1, 1), _unlitMaterial));
    }

    /// <summary>
    /// Starts <paramref name="animation"/> on a figure, or returns null when
    /// the sprite has no such animation. The product advances it in its
    /// updates (<c>AdvanceSpritePlayback</c>) and disposes it.
    /// </summary>
    public SpritePlayback? Play(Appearance figure, string animation)
    {
        if (!_animations.TryGetValue(animation, out (SpritePlaybackFrame[] Frames, bool Loop) played))
        {
            return null;
        }

        SpritePlayback playback = _graphics.CreateSpritePlayback(new SpritePlaybackCreateRequest(
            figure, Atlas, played.Frames, ReadOnlyMemory<SpritePlaybackMarker>.Empty,
            played.Loop ? SpritePlaybackLoopMode.Loop : SpritePlaybackLoopMode.OneShot, 1));
        _graphics.ControlSpritePlayback(new SpritePlaybackControlRequest(playback, SpritePlaybackControl.Start));
        return playback;
    }

    /// <summary>
    /// Starts a steered <see cref="SheetPlayback"/> honoring <c>frame_delays_ms</c>,
    /// <c>loop_from</c>, and an optional <paramref name="loop"/> override, or returns null
    /// when the sheet does not declare <paramref name="animation"/>.
    /// </summary>
    public SheetPlayback? PlaySheet(Appearance figure, string animation, bool? loop = null)
    {
        if (!_animationClips.TryGetValue(animation, out SheetAnimationClip? clip))
        {
            return null;
        }

        return PlaySheet(figure, loop is bool ov ? clip.WithLoop(ov) : clip);
    }

    /// <summary>Starts a steered <see cref="SheetPlayback"/> for an explicit <see cref="SheetAnimationClip"/>.</summary>
    public SheetPlayback PlaySheet(Appearance figure, SheetAnimationClip clip) =>
        SheetPlayback.Start(_graphics, figure, Atlas, FrameCount, clip);

    /// <summary>Locks <paramref name="figure"/> onto a static atlas <paramref name="frameIndex"/>.</summary>
    public SheetPlayback StaticFrame(Appearance figure, int frameIndex = 0) =>
        SheetPlayback.StaticFrame(_graphics, figure, Atlas, FrameCount, frameIndex);

    /// <summary>Looks up a declared animation's frame sequence and loop flag.</summary>
    public bool TryGetAnimation(string animation, out SpritePlaybackFrame[] frames, out bool loop)
    {
        if (_animations.TryGetValue(animation, out (SpritePlaybackFrame[] Frames, bool Loop) entry))
        {
            frames = entry.Frames;
            loop = entry.Loop;
            return true;
        }

        frames = [];
        loop = true;
        return false;
    }

    /// <summary>The puppet clip <paramref name="animation"/> plays: its "clip", or a clip of the same name.</summary>
    public string ClipOf(string animation) => _clips.GetValueOrDefault(animation, animation);

    /// <summary>Whether <paramref name="animation"/> expands pose indices across directional views (true by default; false for view-invariant clips such as death).</summary>
    public bool IsDirectional(string animation) => _directional.GetValueOrDefault(animation, true);

    /// <summary>Whether <paramref name="animation"/> repeats; an animation the sheet doesn't have loops.</summary>
    public bool Loops(string animation) => !_animations.TryGetValue(animation, out (SpritePlaybackFrame[] Frames, bool Loop) played) || played.Loop;

    /// <summary>The transform scale that faces a figure right or left: a negative X scale mirrors it.</summary>
    public Vector3 Scale(bool faceRight) => new(faceRight == FacesRight ? 1 : -1, 1, 1);

    public void Dispose()
    {
        foreach ((MeshResource mesh, Appearance appearance) in _litQuads.Values)
        {
            appearance.Dispose();
            mesh.Dispose();
        }

        _litQuads.Clear();
        foreach ((MeshResource mesh, Appearance appearance) in _hitFlashQuads.Values)
        {
            appearance.Dispose();
            mesh.Dispose();
        }

        _hitFlashQuads.Clear();
        _hitFlashMaterial?.Dispose();
        _litMaterial?.Dispose();
        Vdtm?.Dispose();
        Atlas.Dispose();
    }
}

/// <summary>CPU-side geometry of one lit normal-mapped billboard quad frame.</summary>
public sealed record LitQuadGeometry(
    Vector3[] Positions,
    Vector3[] Normals,
    Vector2[] Uvs,
    Color[] Colors,
    Vector4[] Tangents,
    uint[] Indices);
