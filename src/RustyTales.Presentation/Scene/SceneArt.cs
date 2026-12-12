using System.Numerics;
using System.Text.Json;
using Rusty.Engine;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Modules;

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

    public SceneArt(IEngineContext engine, IModuleReader library)
    {
        _engine = engine;
        _library = library;
    }

    public IEngineContext Engine => _engine;

    public IModuleReader Library => _library;

    /// <summary>The source the module holding <paramref name="definition"/> was loaded from.</summary>
    public static ModuleSource SourceOf(ModuleSet set, Definition definition) =>
        set.LoadOrder.First(loaded => loaded.Manifest.Id == definition.Module).Manifest.Source;

    /// <summary>The product's <c>vdtm.wgsl</c> shader, opened on first use.</summary>
    public VdtmShader VdtmShader => _vdtmShader ??= VdtmShader.Load(_engine.Graphics);

    /// <summary>The image asset's texture and plain material, or null when its module is no longer there.</summary>
    public Art? ArtFor(ModuleSet set, Definition asset)
    {
        ModuleSource source = SourceOf(set, asset);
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

        Material material = _engine.Graphics.CreateMaterial(new MaterialRequest(new Color(1, 1, 1, 1), texture, 0.95f, new Color(1, 1, 1, 1), Vector3.Zero, 0, false));
        Art art = new(texture, material);
        _art[key] = art;
        return art;
    }

    /// <summary>The image asset's texture opened to repeat across a surface (a voxel face or mesh kit), or null when its module is no longer there.</summary>
    public RenderResource? RepeatingTextureFor(ModuleSet set, Definition asset) =>
        RepeatingTextureFor(set, asset, TextureColorSpace.Srgb);

    /// <summary>The image asset's texture opened linear to repeat across a surface (a normal, occlusion or ORM map), or null when its module is no longer there.</summary>
    public RenderResource? LinearRepeatingTextureFor(ModuleSet set, Definition asset) =>
        RepeatingTextureFor(set, asset, TextureColorSpace.Linear);

    private RenderResource? RepeatingTextureFor(ModuleSet set, Definition asset, TextureColorSpace colorSpace)
    {
        ModuleSource source = SourceOf(set, asset);
        string key = $"{asset.QualifiedId}@{source.CacheKey}@{colorSpace}";
        if (_repeating.TryGetValue(key, out RenderResource? cached))
        {
            return cached;
        }

        string file = asset.Json.GetProperty("file").GetString()!;
        RenderResource? texture = _library.ReadModule(source.Location, bundle =>
        {
            using ContentReference reference = bundle.OpenReference(file);
            return _engine.Graphics.OpenResourceFromContent(new RenderResourceContentRequest(reference, TextureSampling.Filter(asset), TextureWrap.Repeat, colorSpace)).Handle;
        });
        if (texture is not null)
        {
            _repeating[key] = texture;
        }

        return texture;
    }

    /// <summary>The SHA-256 of the asset's file, in lowercase hex, which the Engine's authored catalogs pin a texture by; null when its module is no longer there.</summary>
    public string? ContentHashOf(ModuleSet set, Definition asset)
    {
        string file = asset.Json.GetProperty("file").GetString()!;
        byte[]? bytes = _library.ReadModule(SourceOf(set, asset).Location, bundle => bundle.ReadBytes(file).ToArray());
        return bytes is null ? null : Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
    }

    /// <summary>The asset's texture, or null.</summary>
    public RenderResource? TextureFor(ModuleSet set, Definition asset) => ArtFor(set, asset)?.Texture;

    /// <summary>The asset as a picture over the view window (using a video's fallback still where video can't draw).</summary>
    public PictureArt? PictureOf(RuleSet rules, ModuleSet set, Definition asset)
    {
        if (rules.PictureStill(asset) is not Definition still || ArtFor(set, still) is not Art art)
        {
            return null;
        }

        art.Picture ??= PictureArt.Admit(_engine.Graphics, art.Texture, still, rules.ImageSizes[still]);
        return art.Picture;
    }

    /// <summary>A figure sheet's frames and animations, and the VDTM puppet it names.</summary>
    public SpriteArt? SpriteArtOf(RuleSet rules, ModuleSet set, Definition sprite)
    {
        if (Media.MediaOf(sprite) != "sheet" || ArtFor(set, sprite) is not Art art)
        {
            return null;
        }

        if (art.Figures is null)
        {
            art.Figures = SpriteArt.Admit(_engine.Graphics, art.Texture, sprite, rules.ImageSizes[sprite]);
            if (sprite.Json.TryGetProperty("vdtm", out JsonElement vdtm))
            {
                art.Figures.Vdtm = VdtmArt.Load(_engine, _library, SourceOf(set, sprite), VdtmShader, sprite, vdtm.GetString()!);
            }
        }

        return art.Figures;
    }

    /// <summary>
    /// Model art a figure renderer loads once per asset content and the scene
    /// keeps: <paramref name="load"/> runs the first time, and its result (null
    /// when it can't be opened) is returned from then on and disposed with the scene.
    /// </summary>
    public T? ModelFor<T>(ModuleSet set, Definition asset, Func<ModuleSource, T?> load)
        where T : class, IDisposable
    {
        ModuleSource source = SourceOf(set, asset);
        string key = $"{typeof(T).Name}:{asset.QualifiedId}@{source.CacheKey}";
        if (!_models.TryGetValue(key, out IDisposable? model))
        {
            model = load(source);
            _models[key] = model;
        }

        return (T?)model;
    }

    /// <summary>A wall set's named regions as texture rectangles.</summary>
    public static Dictionary<string, UvRect> Regions(Definition wallSet, (int Width, int Height) size)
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
            art.Picture?.Dispose();
            art.AlphaMaskMaterial?.Dispose();
            art.Material.Dispose();
            art.Texture.Dispose();
        }

        _art.Clear();
        _vdtmShader?.Dispose();
        _vdtmShader = null;
    }

    /// <summary>An opened image asset: its texture and material, and the picture or figure frames made from it once something shows it so.</summary>
    public sealed class Art(RenderResource texture, Material material)
    {
        public RenderResource Texture { get; } = texture;

        public Material Material { get; } = material;

        public Material? AlphaMaskMaterial { get; private set; }

        public PictureArt? Picture { get; set; }

        public SpriteArt? Figures { get; set; }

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
                0.5f));
            return AlphaMaskMaterial;
        }
    }
}
