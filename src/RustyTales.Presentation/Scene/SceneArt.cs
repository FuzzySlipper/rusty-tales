using System.Numerics;
using System.Text.Json;
using Rusty.Engine;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk.Presentation;

namespace RustyTales.Presentation.Scene;

/// <summary>
/// The scene's art, opened from module bundles once per asset content and
/// kept while the scene lives: an image's texture and materials, the picture
/// or figure frames cut from it, and the 3D figure art (VDTM puppets, rigged
/// models) a figure renderer loads. Every renderer the scene composes shares it.
/// </summary>
public sealed class SceneArt : IDisposable
{
    private readonly IEngineContext _engine;
    private readonly IModuleReader _library;
    private readonly Dictionary<string, Art> _art = [];
    private readonly Dictionary<string, IDisposable?> _models = [];
    private readonly Dictionary<string, RenderResource> _repeating = [];
    private VdtmShader? _vdtmShader;
    private RenderResource? _voxelTonesShader;
    private RenderResource? _foliageCardsShader;

    public SceneArt(IEngineContext engine, IModuleReader library)
    {
        _engine = engine;
        _library = library;
    }

    public IEngineContext Engine => _engine;

    public IModuleReader Library => _library;

    /// <summary>The product's <c>vdtm.wgsl</c> shader, opened on first use.</summary>
    public VdtmShader VdtmShader => _vdtmShader ??= VdtmShader.Load(_engine.Graphics);

    /// <summary>The product's <c>voxel_tones.wgsl</c> shader, which gives every voxel of a surface its own tone, opened on first use.</summary>
    public RenderResource VoxelTonesShader => _voxelTonesShader ??= _engine.Graphics.OpenResource(new RenderResourceRequest("voxel_tones.wgsl")).Handle;

    /// <summary>The product's <c>foliage_cards.wgsl</c> shader, which dissolves grazing edge-on foliage cards via texel-locked 4×4 Bayer dither, opened on first use.</summary>
    public RenderResource FoliageCardsShader => _foliageCardsShader ??= _engine.Graphics.OpenResource(new RenderResourceRequest("foliage_cards.wgsl")).Handle;

    /// <summary>The image asset's texture and plain material, or null when its module is no longer there.</summary>
    public Art? ArtFor(ISceneResources resources, IDefinition asset)
    {
        ModuleSource source = resources.SourceOf(asset);
        string key = $"{asset.QualifiedId}@{source.CacheKey}";
        if (_art.TryGetValue(key, out Art? cached))
        {
            return cached;
        }

        string file = asset.Json.GetProperty("file").GetString()!;
        RenderResource? texture = _library.ReadModule(source.Location, bundle =>
        {
            using ContentReference reference = bundle.OpenReference(file);
            return _engine.Graphics.OpenResourceFromContent(new RenderResourceContentRequest(reference, TextureSampling.Filter(asset), TextureWrap.Clamp)).Handle;
        });
        if (texture is null)
        {
            return null;
        }

        (MaterialAlphaMode alphaMode, float alphaCutoff) = ReadImageAlpha(asset);
        Material material = _engine.Graphics.CreateMaterial(new MaterialRequest(
            new Color(1, 1, 1, 1),
            texture,
            0.95f,
            new Color(1, 1, 1, 1),
            Vector3.Zero,
            0,
            false,
            alphaMode,
            alphaCutoff));
        Art art = new(texture, material, alphaMode, alphaCutoff);
        _art[key] = art;
        return art;
    }

    /// <summary>
    /// Reads the authored <c>alpha_mode</c> and <c>alpha_cutoff</c> on an image asset
    /// (such as a <c>wall_set</c>); defaults to <see cref="MaterialAlphaMode.Opaque"/>
    /// and cutoff <c>0.5</c> so existing opaque wall sets render unchanged.
    /// </summary>
    public static (MaterialAlphaMode Mode, float Cutoff) ReadImageAlpha(IDefinition asset)
    {
        if (AssetMedia.MediaOf(asset) != "image")
        {
            return (MaterialAlphaMode.Opaque, 0.5f);
        }

        MaterialAlphaMode mode = MaterialAlphaMode.Opaque;
        if (asset.Json.TryGetProperty("alpha_mode", out JsonElement modeEl) && modeEl.ValueKind == JsonValueKind.String)
        {
            mode = modeEl.GetString() switch
            {
                "mask" => MaterialAlphaMode.Mask,
                "blend" => MaterialAlphaMode.Blend,
                _ => MaterialAlphaMode.Opaque,
            };
        }

        float cutoff = asset.Json.TryGetProperty("alpha_cutoff", out JsonElement cutoffEl) && cutoffEl.ValueKind == JsonValueKind.Number
            ? Math.Clamp((float)cutoffEl.GetDouble(), 0f, 1f)
            : 0.5f;
        return (mode, cutoff);
    }

    /// <summary>The image asset's texture opened to repeat across a surface (a voxel face or mesh kit), or null when its module is no longer there.</summary>
    public RenderResource? RepeatingTextureFor(ISceneResources resources, IDefinition asset) =>
        RepeatingTextureFor(resources, asset, TextureColorSpace.Srgb);

    /// <summary>The image asset's texture opened linear to repeat across a surface (a normal, occlusion or ORM map), or null when its module is no longer there.</summary>
    public RenderResource? LinearRepeatingTextureFor(ISceneResources resources, IDefinition asset) =>
        RepeatingTextureFor(resources, asset, TextureColorSpace.Linear);

    /// <summary>The image asset's texture opened to repeat, each of its pixels a crisp square near by and melted into its neighbours far away.</summary>
    public RenderResource? PixelTextureFor(ISceneResources resources, IDefinition asset) =>
        RepeatingTextureFor(resources, asset, TextureColorSpace.Srgb, TextureFilter.NearestMipmapped);

    private RenderResource? RepeatingTextureFor(ISceneResources resources, IDefinition asset, TextureColorSpace colorSpace, TextureFilter? filter = null)
    {
        ModuleSource source = resources.SourceOf(asset);
        string key = $"{asset.QualifiedId}@{source.CacheKey}@{colorSpace}@{filter}";
        if (_repeating.TryGetValue(key, out RenderResource? cached))
        {
            return cached;
        }

        string file = asset.Json.GetProperty("file").GetString()!;
        RenderResource? texture = _library.ReadModule(source.Location, bundle =>
        {
            using ContentReference reference = bundle.OpenReference(file);
            return _engine.Graphics.OpenResourceFromContent(new RenderResourceContentRequest(reference, filter ?? TextureSampling.Filter(asset), TextureWrap.Repeat, colorSpace)).Handle;
        });
        if (texture is not null)
        {
            _repeating[key] = texture;
        }

        return texture;
    }

    /// <summary>The SHA-256 of the asset's file, in lowercase hex, which the Engine's authored catalogs pin a texture by; null when its module is no longer there.</summary>
    public string? ContentHashOf(ISceneResources resources, IDefinition asset)
    {
        string file = asset.Json.GetProperty("file").GetString()!;
        byte[]? bytes = _library.ReadModule(resources.SourceOf(asset).Location, bundle => bundle.ReadBytes(file).ToArray());
        return bytes is null ? null : Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
    }

    /// <summary>The asset's texture, or null.</summary>
    public RenderResource? TextureFor(ISceneResources resources, IDefinition asset) => ArtFor(resources, asset)?.Texture;

    /// <summary>The asset as a picture over the view window (using a video's fallback still where video can't draw).</summary>
    public PictureArt? PictureOf(ISceneResources resources, IDefinition asset)
    {
        if (resources.PictureStill(asset) is not IDefinition still || ArtFor(resources, still) is not Art art)
        {
            return null;
        }

        art.Picture ??= PictureArt.Admit(_engine.Graphics, art.Texture, still, resources.ImageSizeOf(still));
        return art.Picture;
    }

    /// <summary>A figure sheet's frames and animations, and the VDTM puppet it names.</summary>
    public SpriteArt? SpriteArtOf(ISceneResources resources, IDefinition sprite)
    {
        if (AssetMedia.MediaOf(sprite) != "sheet")
        {
            Console.Error.WriteLine($"[tales.art] SpriteArtOf('{sprite.QualifiedId}') rejected: media is '{AssetMedia.MediaOf(sprite)}', expected 'sheet'.");
            return null;
        }

        if (ArtFor(resources, sprite) is not Art art)
        {
            Console.Error.WriteLine($"[tales.art] SpriteArtOf('{sprite.QualifiedId}') failed to open base texture from module '{resources.SourceOf(sprite).Location}'.");
            return null;
        }

        if (art.Figures is null)
        {
            RenderResource? normalTexture = null;
            if (sprite.Json.TryGetProperty("normal", out JsonElement normalEl)
                && normalEl.ValueKind == JsonValueKind.String
                && normalEl.GetString() is string normalFile)
            {
                ModuleSource source = resources.SourceOf(sprite);
                normalTexture = _library.ReadModule(source.Location, bundle =>
                {
                    using ContentReference reference = bundle.OpenReference(normalFile);
                    return _engine.Graphics.OpenResourceFromContent(new RenderResourceContentRequest(
                        reference,
                        TextureSampling.Filter(sprite),
                        TextureWrap.Clamp,
                        TextureColorSpace.Linear)).Handle;
                });
                art.NormalTexture = normalTexture;
            }

            art.Figures = SpriteArt.Admit(_engine.Graphics, art.Texture, sprite, resources.ImageSizeOf(sprite), normalTexture);
            if (sprite.Json.TryGetProperty("vdtm", out JsonElement vdtm))
            {
                string vdtmPath = vdtm.GetString()!;
                art.Figures.Vdtm = VdtmArt.Load(_engine, _library, resources.SourceOf(sprite), VdtmShader, sprite, vdtmPath);
                if (art.Figures.Vdtm is null)
                {
                    Console.Error.WriteLine($"[tales.art] VdtmArt.Load failed for '{sprite.QualifiedId}' (vdtm='{vdtmPath}', module='{resources.SourceOf(sprite).Location}').");
                }
            }
        }

        return art.Figures;
    }

    /// <summary>
    /// Model art a figure renderer loads once per asset content and the scene
    /// keeps: <paramref name="load"/> runs the first time, and its result (null
    /// when it can't be opened) is returned from then on and disposed with the scene.
    /// </summary>
    public T? ModelFor<T>(ISceneResources resources, IDefinition asset, Func<ModuleSource, T?> load)
        where T : class, IDisposable
    {
        ModuleSource source = resources.SourceOf(asset);
        string key = $"{typeof(T).Name}:{asset.QualifiedId}@{source.CacheKey}";
        if (!_models.TryGetValue(key, out IDisposable? model))
        {
            model = load(source);
            _models[key] = model;
        }

        return (T?)model;
    }

    /// <summary>A wall set's named regions as texture rectangles.</summary>
    public static Dictionary<string, UvRect> Regions(IDefinition wallSet, (int Width, int Height) size)
    {
        Dictionary<string, UvRect> frames = [];
        foreach (JsonProperty frame in wallSet.Json.GetProperty("regions").EnumerateObject())
        {
            int[] rect = frame.Value.EnumerateArray().Select(value => value.GetInt32()).ToArray();
            frames[frame.Name] = TextureSampling.Region(wallSet, rect[0], rect[1], rect[2], rect[3], size);
        }

        return frames;
    }

    public void Dispose()
    {
        foreach (IDisposable? model in _models.Values)
        {
            model?.Dispose();
        }

        _models.Clear();
        foreach (RenderResource texture in _repeating.Values)
        {
            texture.Dispose();
        }

        _repeating.Clear();
        foreach (Art art in _art.Values)
        {
            art.Figures?.Dispose();
            art.NormalTexture?.Dispose();
            art.Picture?.Dispose();
            art.AlphaMaskMaterial?.Dispose();
            art.OpaqueMaterial?.Dispose();
            art.DoubleSidedMaterial?.Dispose();
            art.Material.Dispose();
            art.Texture.Dispose();
        }

        _art.Clear();
        _vdtmShader?.Dispose();
        _vdtmShader = null;
        _voxelTonesShader?.Dispose();
        _voxelTonesShader = null;
        _foliageCardsShader?.Dispose();
        _foliageCardsShader = null;
    }

    /// <summary>An opened image asset: its texture and material, and the picture or figure frames made from it once something shows it so.</summary>
    public sealed class Art(
        RenderResource texture,
        Material material,
        MaterialAlphaMode alphaMode = MaterialAlphaMode.Opaque,
        float alphaCutoff = 0.5f)
    {
        public RenderResource Texture { get; } = texture;

        public RenderResource? NormalTexture { get; set; }

        public Material Material { get; } = material;

        public MaterialAlphaMode AlphaMode { get; } = alphaMode;

        public float AlphaCutoff { get; } = alphaCutoff;

        public Material? AlphaMaskMaterial { get; private set; }

        public Material? OpaqueMaterial { get; private set; }

        public Material? DoubleSidedMaterial { get; private set; }

        public PictureArt? Picture { get; set; }

        public SpriteArt? Figures { get; set; }

        /// <summary>Returns an opaque material for this texture (reusing <see cref="Material"/> when already opaque), used for opaque floor/ceiling regions of alpha-masked wall sets.</summary>
        public Material GetOpaqueMaterial(IGraphicsService graphics)
        {
            if (AlphaMode == MaterialAlphaMode.Opaque)
            {
                return Material;
            }

            OpaqueMaterial ??= graphics.CreateMaterial(new MaterialRequest(
                new Color(1, 1, 1, 1),
                Texture,
                0.95f,
                new Color(1, 1, 1, 1),
                Vector3.Zero,
                0,
                false,
                MaterialAlphaMode.Opaque,
                0.5f));
            return OpaqueMaterial;
        }

        /// <summary>Returns a wall material honoring this asset's <see cref="AlphaMode"/> and <see cref="AlphaCutoff"/>, optionally double-sided for thin <c>sprite_quads</c> walls.</summary>
        public Material GetWallMaterial(IGraphicsService graphics, bool doubleSided)
        {
            if (!doubleSided)
            {
                return Material;
            }

            DoubleSidedMaterial ??= graphics.CreateMaterial(new MaterialRequest(
                new Color(1, 1, 1, 1),
                Texture,
                0.95f,
                new Color(1, 1, 1, 1),
                Vector3.Zero,
                0,
                true,
                AlphaMode,
                AlphaCutoff));
            return DoubleSidedMaterial;
        }

        public Material GetAlphaMaskMaterial(IGraphicsService graphics)
        {
            AlphaMaskMaterial ??= graphics.CreateMaterial(new MaterialRequest(
                new Color(1, 1, 1, 1),
                Texture,
                0.95f,
                new Color(1, 1, 1, 1),
                Vector3.Zero,
                0,
                false,
                MaterialAlphaMode.Mask,
                AlphaCutoff));
            return AlphaMaskMaterial;
        }
    }
}
