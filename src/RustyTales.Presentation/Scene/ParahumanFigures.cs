using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk.Presentation;

namespace RustyTales.Presentation.Scene;

/// <summary>
/// Draws a <c>model</c> asset whose <c>figure.kind</c> is <c>parahuman</c>: a
/// <c>parahuman/1</c> JSON recipe built live by Rusty Engine's
/// <see cref="ICharactersService"/> over a shared <c>parahuman_bundle</c> (base
/// MPFB2 manifest, optional theme overlays, and shared Mixamo/UAL1 clip pack),
/// driven by <see cref="IAnimationService"/> with Mixamo joint sockets and
/// runtime <see cref="IFigure.Wear"/> wardrobe updates.
/// </summary>
public sealed class ParahumanFigureRenderer(SceneServices services) : IFigureRenderer, IDisposable
{
    private readonly Dictionary<string, ParahumanBundleRuntime?> _bundles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ParahumanArt?> _art = new(StringComparer.Ordinal);
    private bool _disposed;

    public string Kind => RendererKinds.Parahuman;

    public IFigure? Create(FigureRequest request)
    {
        if (_disposed)
        {
            return null;
        }

        ParahumanArt? art = LoadArt(request.Resources, request.Asset);
        if (art is null)
        {
            return null;
        }

        ulong objectId = services.Ids.Objects.Take();
        ParahumanFigure figure = new(services.Engine, art, objectId);
        if (request.Wardrobe.Count > 0)
        {
            List<IDisposable> unused = [];
            figure.Wear(request.Wardrobe, unused);
            foreach (IDisposable item in unused)
            {
                item.Dispose();
            }
        }

        return figure;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (ParahumanArt? art in _art.Values)
        {
            art?.Dispose();
        }

        _art.Clear();
        foreach (ParahumanBundleRuntime? bundle in _bundles.Values)
        {
            bundle?.Dispose();
        }

        _bundles.Clear();
    }

    private ParahumanArt? LoadArt(ISceneResources resources, IDefinition asset)
    {
        ModuleSource assetSource = resources.SourceOf(asset);
        string artKey = $"{asset.QualifiedId}@{assetSource.CacheKey}";
        if (_art.TryGetValue(artKey, out ParahumanArt? cached))
        {
            return cached;
        }

        ParahumanArt? loaded = TryLoadArt(resources, asset, assetSource);
        _art[artKey] = loaded;
        return loaded;
    }

    private ParahumanArt? TryLoadArt(ISceneResources resources, IDefinition asset, ModuleSource assetSource)
    {
        JsonElement figure = asset.Json.GetProperty("figure");
        IDefinition? bundleDef = resources.TryReference(asset, "$.figure.parahuman_bundle");
        JsonElement bundleConfig;
        ModuleSource bundleSource;
        if (bundleDef is not null)
        {
            bundleConfig = bundleDef.Json;
            bundleSource = resources.SourceOf(bundleDef);
        }
        else if (figure.TryGetProperty("bundle", out JsonElement inlineBundle))
        {
            bundleConfig = inlineBundle;
            bundleSource = assetSource;
        }
        else
        {
            return null;
        }

        string bundleLabel = bundleDef?.QualifiedId ?? $"{asset.QualifiedId} (inline bundle)";
        ParahumanBundleRuntime? runtime = GetOrOpenBundle(resources, bundleLabel, bundleSource, bundleConfig);
        if (runtime is null)
        {
            return null;
        }

        string file = asset.Json.GetProperty("file").GetString()!;
        byte[]? recipeBytes = services.Art.Library.ReadModule(assetSource.Location, bundle => bundle.ReadBytes(file).ToArray());
        if (recipeBytes is null || recipeBytes.Length == 0)
        {
            ParahumanBundleRuntime.Warn($"[parahuman] Asset '{asset.QualifiedId}' could not read recipe file '{file}' from module '{assetSource.Location}'.");
            return null;
        }

        return ParahumanArt.Load(services.Engine, runtime, asset, bundleConfig, recipeBytes);
    }

    private ParahumanBundleRuntime? GetOrOpenBundle(ISceneResources resources, string bundleLabel, ModuleSource bundleSource, JsonElement config)
    {
        string basePath = config.GetProperty("base").GetString()!;
        string clipsPath = config.GetProperty("clips").GetString()!;
        List<string> overlays = [];
        if (config.TryGetProperty("overlay", out JsonElement overlayEl) && overlayEl.ValueKind == JsonValueKind.String)
        {
            overlays.Add(overlayEl.GetString()!);
        }

        if (config.TryGetProperty("overlays", out JsonElement overlaysEl) && overlaysEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in overlaysEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is string path && !overlays.Contains(path, StringComparer.Ordinal))
                {
                    overlays.Add(path);
                }
            }
        }

        (ModuleSource baseSource, string baseRel) = ParahumanBundleRuntime.ResolveModulePath(resources, bundleSource, basePath);
        (ModuleSource clipsSource, string clipsRel) = ParahumanBundleRuntime.ResolveModulePath(resources, bundleSource, clipsPath);
        List<(ModuleSource Source, string Path)> resolvedOverlays = overlays
            .Select(ov => ParahumanBundleRuntime.ResolveModulePath(resources, bundleSource, ov))
            .ToList();

        string overlayKey = string.Join(",", resolvedOverlays.Select(ov => $"{ov.Source.CacheKey}:{ov.Path}"));
        string cacheKey = $"{baseSource.CacheKey}:{baseRel}|{overlayKey}|{clipsSource.CacheKey}:{clipsRel}";
        if (_bundles.TryGetValue(cacheKey, out ParahumanBundleRuntime? cached))
        {
            return cached;
        }

        ParahumanBundleRuntime? opened = ParahumanBundleRuntime.TryOpen(
            services.Engine,
            services.Art.Library,
            bundleLabel,
            baseSource,
            baseRel,
            resolvedOverlays,
            clipsSource,
            clipsRel);
        _bundles[cacheKey] = opened;
        return opened;
    }
}

/// <summary>
/// One opened Engine Parahuman bundle (<see cref="CharacterBundleHandle"/> plus
/// optional overlays) and its shared Mixamo/UAL1 animation clip pack, shared by
/// every <see cref="ParahumanArt"/> referencing the same bundle.
/// </summary>
internal sealed class ParahumanBundleRuntime : IDisposable
{
    private readonly IEngineContext _engine;
    private bool _disposed;

    /// <summary>Optional hook for capturing warnings in tests; defaults to <see cref="Console.Error"/>.</summary>
    internal static Action<string>? DiagnosticSink { get; set; }

    private ParahumanBundleRuntime(IEngineContext engine, CharacterBundleHandle bundle, RenderResource clipPack)
    {
        _engine = engine;
        Bundle = bundle;
        ClipPack = clipPack;
    }

    public CharacterBundleHandle Bundle { get; }

    public RenderResource ClipPack { get; }

    internal static void Warn(string message)
    {
        if (DiagnosticSink is Action<string> sink)
        {
            sink(message);
            return;
        }

        Console.Error.WriteLine(message);
    }

    internal static (ModuleSource Source, string RelativePath) ResolveModulePath(
        ISceneResources resources,
        ModuleSource defaultSource,
        string path)
    {
        int colon = path.IndexOf(':', StringComparison.Ordinal);
        if (colon > 0)
        {
            string moduleId = path[..colon];
            string relative = path[(colon + 1)..];
            if (resources.TrySourceOfModule(moduleId) is ModuleSource target)
            {
                return (target, relative);
            }
        }

        return (defaultSource, path);
    }

    public static ParahumanBundleRuntime? TryOpen(
        IEngineContext engine,
        IModuleReader library,
        string bundleLabel,
        ModuleSource bundleSource,
        string basePath,
        IReadOnlyList<string> overlays,
        string clipsPath) =>
        TryOpen(
            engine,
            library,
            bundleLabel,
            bundleSource,
            basePath,
            overlays.Select(ov => (bundleSource, ov)).ToList(),
            bundleSource,
            clipsPath);

    public static ParahumanBundleRuntime? TryOpen(
        IEngineContext engine,
        IModuleReader library,
        string bundleLabel,
        ModuleSource baseSource,
        string basePath,
        IReadOnlyList<(ModuleSource Source, string Path)> overlays,
        ModuleSource clipsSource,
        string clipsPath)
    {
        RenderResource? clipPack = TryOpenClipPack(engine, library, bundleLabel, clipsSource, clipsPath);
        if (clipPack is null)
        {
            return null;
        }

        CharacterBundleHandle? opened = TryOpenCharacterBundle(engine, library, bundleLabel, baseSource, basePath);
        if (opened is not CharacterBundleHandle handle)
        {
            clipPack.Dispose();
            return null;
        }

        foreach ((ModuleSource overlaySource, string overlayPath) in overlays)
        {
            TryExtendCharacterBundle(engine, library, handle, bundleLabel, overlaySource, overlayPath);
        }

        return new ParahumanBundleRuntime(engine, handle, clipPack);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ClipPack.Dispose();
        _engine.Characters.CloseBundle(Bundle);
    }

    private static RenderResource? TryOpenClipPack(
        IEngineContext engine,
        IModuleReader library,
        string bundleLabel,
        ModuleSource bundleSource,
        string clipsPath)
    {
        EngineCallException? lastError = null;
        try
        {
            RenderResource? fromModule = library.ReadModule(bundleSource.Location, bundle =>
            {
                using ContentReference reference = bundle.OpenReference(clipsPath);
                return engine.Animation.OpenAnimationClipPackFromContent(new AnimationContentRequest(reference));
            });
            if (fromModule is not null)
            {
                return fromModule;
            }
        }
        catch (EngineCallException ex)
        {
            lastError = ex;
        }

        string[] candidates = CandidateContentPaths(bundleSource.Location, clipsPath).ToArray();
        foreach (string candidate in candidates)
        {
            try
            {
                using ContentReference reference = engine.Content.OpenReference(new(candidate));
                return engine.Animation.OpenAnimationClipPackFromContent(new AnimationContentRequest(reference));
            }
            catch (EngineCallException ex)
            {
                lastError = ex;
            }
        }

        Warn($"[parahuman] Failed to open clip pack '{clipsPath}' for bundle '{bundleLabel}' (module '{bundleSource.Location}'; tried {string.Join(", ", candidates)}): {lastError?.Message ?? "not found"}");
        return null;
    }

    internal static CharacterBundleHandle? TryOpenCharacterBundle(
        IEngineContext engine,
        IModuleReader library,
        string bundleLabel,
        ModuleSource bundleSource,
        string basePath)
    {
        EngineCallException? moduleError = null;
        try
        {
            object? fromModule = library.ReadModule<object>(bundleSource.Location, bundle =>
            {
                using ContentReference reference = bundle.OpenReference(basePath);
                return engine.Characters.OpenBundleFromContent(new CharacterBundleFromContentRequest(reference));
            });
            if (fromModule is CharacterBundleHandle handle)
            {
                return handle;
            }
        }
        catch (EngineCallException ex)
        {
            moduleError = ex;
        }

        EngineCallException? fallbackError = null;
        string[] candidates = CandidateContentPaths(bundleSource.Location, basePath).ToArray();
        foreach (string candidate in candidates)
        {
            try
            {
                return engine.Characters.OpenBundle(new CharacterBundleRequest(candidate));
            }
            catch (EngineCallException ex)
            {
                fallbackError = ex;
            }
        }

        string detail = moduleError is not null
            ? $"module content error: {moduleError.Message}; fallback error: {fallbackError?.Message ?? "none"}"
            : fallbackError?.Message ?? "not found";
        Warn($"[parahuman] Failed to open base character bundle '{basePath}' for '{bundleLabel}' (module '{bundleSource.Location}'; tried module content and {string.Join(", ", candidates)}): {detail}");
        return null;
    }

    internal static bool TryExtendCharacterBundle(
        IEngineContext engine,
        IModuleReader library,
        CharacterBundleHandle handle,
        string bundleLabel,
        ModuleSource bundleSource,
        string overlayPath)
    {
        EngineCallException? moduleError = null;
        try
        {
            object? fromModule = library.ReadModule<object>(bundleSource.Location, bundle =>
            {
                using ContentReference reference = bundle.OpenReference(overlayPath);
                engine.Characters.ExtendBundleFromContent(new CharacterBundleOverlayFromContentRequest(handle, reference));
                return bundle;
            });
            if (fromModule is not null)
            {
                return true;
            }
        }
        catch (EngineCallException ex)
        {
            moduleError = ex;
        }

        EngineCallException? fallbackError = null;
        string[] candidates = CandidateContentPaths(bundleSource.Location, overlayPath).ToArray();
        foreach (string candidate in candidates)
        {
            try
            {
                engine.Characters.ExtendBundle(new CharacterBundleOverlayRequest(handle, candidate));
                return true;
            }
            catch (EngineCallException ex)
            {
                fallbackError = ex;
            }
        }

        string detail = moduleError is not null
            ? $"module content error: {moduleError.Message}; fallback error: {fallbackError?.Message ?? "none"}"
            : fallbackError?.Message ?? "not found";
        Warn($"[parahuman] Failed to apply character bundle overlay '{overlayPath}' for '{bundleLabel}' (module '{bundleSource.Location}'; tried module content and {string.Join(", ", candidates)}): {detail}");
        return false;
    }

    internal static IReadOnlyList<string> CandidateContentPaths(string moduleLocation, string path)
    {
        List<string> candidates = [];
        bool isSimpleModuleDir = !string.IsNullOrEmpty(moduleLocation)
            && !moduleLocation.Contains('/', StringComparison.Ordinal)
            && !moduleLocation.Contains('\\', StringComparison.Ordinal)
            && !moduleLocation.Contains(':', StringComparison.Ordinal);
        if (isSimpleModuleDir && !path.StartsWith(moduleLocation + "/", StringComparison.Ordinal))
        {
            candidates.Add($"{moduleLocation}/{path}");
        }

        candidates.Add(path);
        return candidates;
    }
}

/// <summary>
/// A Parahuman figure's base art, opened once per asset content: its base
/// <c>parahuman/1</c> recipe bytes, baked default <see cref="CharacterBody"/>,
/// clip/socket maps, and wardrobe patch rules.
/// </summary>
internal sealed class ParahumanArt : IDisposable
{
    private const string DefaultHipsJoint = "mixamorig:Hips";
    private const string DefaultClipProducer = "RustyTales Parahuman";
    private const string DefaultClipLicense = "Module";

    internal static readonly IReadOnlyDictionary<string, string> DefaultMixamoSockets = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["hand_r"] = "mixamorig:RightHand",
        ["hand_l"] = "mixamorig:LeftHand",
        ["right_hand"] = "mixamorig:RightHand",
        ["left_hand"] = "mixamorig:LeftHand",
        ["back"] = "mixamorig:Spine2",
        ["spine"] = "mixamorig:Spine2",
        ["head"] = "mixamorig:Head",
        ["hips"] = "mixamorig:Hips",
    };

    private ParahumanArt(
        ParahumanBundleRuntime runtime,
        byte[] baseRecipeBytes,
        SkinnedMesh baseBody,
        SkinnedModel model,
        CharacterLod lod,
        uint skinTextureSize,
        bool nearest,
        string hipsJoint,
        string clipProducer,
        string clipLicense,
        IReadOnlyDictionary<string, IReadOnlyList<string>> wardrobeChoices,
        IReadOnlyDictionary<string, WardrobeRecipePatch> wardrobeOverrides)
    {
        Runtime = runtime;
        BaseRecipeBytes = baseRecipeBytes;
        BaseBody = baseBody;
        Model = model;
        Lod = lod;
        SkinTextureSize = skinTextureSize;
        Nearest = nearest;
        HipsJoint = hipsJoint;
        ClipProducer = clipProducer;
        ClipLicense = clipLicense;
        WardrobeChoices = wardrobeChoices;
        WardrobeOverrides = wardrobeOverrides;
    }

    public ParahumanBundleRuntime Runtime { get; }

    public byte[] BaseRecipeBytes { get; }

    /// <summary>The body in its own clothes, which every figure of this art shares.</summary>
    public SkinnedMesh BaseBody { get; }

    public SkinnedModel Model { get; }

    public CharacterLod Lod { get; }

    public uint SkinTextureSize { get; }

    public bool Nearest { get; }

    public string HipsJoint { get; }

    public string ClipProducer { get; }

    public string ClipLicense { get; }

    public IReadOnlyDictionary<string, IReadOnlyList<string>> WardrobeChoices { get; }

    public IReadOnlyDictionary<string, WardrobeRecipePatch> WardrobeOverrides { get; }

    public static ParahumanArt? Load(
        IEngineContext engine,
        ParahumanBundleRuntime runtime,
        IDefinition asset,
        JsonElement bundleConfig,
        byte[] recipeBytes)
    {
        JsonElement figure = asset.Json.GetProperty("figure");

        CharacterLod lod = ParseLod(figure, bundleConfig);
        uint skinTextureSize = ParseSkinTextureSize(figure, bundleConfig);
        bool nearest = ParseNearest(figure, bundleConfig);
        string hipsJoint = OptionalString(bundleConfig, "hips_joint", DefaultHipsJoint);
        string clipProducer = OptionalString(bundleConfig, "clip_producer", DefaultClipProducer);
        string clipLicense = OptionalString(bundleConfig, "clip_license", DefaultClipLicense);

        CharacterBody body;
        try
        {
            body = BuildAndAssociateBody(engine, runtime, recipeBytes, lod, skinTextureSize, nearest, hipsJoint, clipProducer, clipLicense);
        }
        catch (EngineCallException ex)
        {
            ParahumanBundleRuntime.Warn($"[parahuman] Failed to build Parahuman body for asset '{asset.QualifiedId}': {ex.Message}");
            return null;
        }

        SkinnedMesh baseBody = SkinnedMesh.Read(engine.Animation, body.Mesh);
        float height = figure.TryGetProperty("height", out JsonElement heightEl)
            ? (float)heightEl.GetDouble()
            : body.Height > 0.05f ? body.Height : MathF.Max(baseBody.ModelHeight, 1f);

        Dictionary<string, (string Clip, bool Loop)> clipMap = new(StringComparer.Ordinal);
        SkinnedModel.ReadClipMap(bundleConfig, "default_clips", clipMap);
        SkinnedModel.ReadClipMap(figure, "clips", clipMap);

        Dictionary<string, (string Joint, Transform Grip)> sockets = new(StringComparer.Ordinal);
        SkinnedModel.ReadSockets(bundleConfig, "default_sockets", sockets);
        SkinnedModel.ReadSockets(figure, "sockets", sockets);

        Dictionary<string, IReadOnlyList<string>> wardrobeChoices = new(StringComparer.Ordinal);
        if (asset.Json.TryGetProperty("wardrobe", out JsonElement wardEl) && wardEl.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty entry in wardEl.EnumerateObject())
            {
                List<string> names = [];
                foreach (JsonElement choice in entry.Value.EnumerateArray())
                {
                    if (choice.GetString() is string name)
                    {
                        names.Add(name);
                    }
                }

                wardrobeChoices[entry.Name] = names;
            }
        }

        Dictionary<string, WardrobeRecipePatch> wardrobeOverrides = ReadWardrobeOverrides(figure);

        Dictionary<string, string> clips = new(StringComparer.Ordinal);
        Dictionary<string, float> lengths = new(StringComparer.Ordinal);
        foreach (AnimationClipInfo clip in engine.Animation.ReadClips(body.Mesh).ToArray())
        {
            if (!string.IsNullOrEmpty(clip.Name))
            {
                clips.TryAdd(clip.Name, clip.Id);
            }

            clips.TryAdd(clip.Id, clip.Id);
            if (clip.HasDuration)
            {
                lengths[clip.Id] = clip.DurationSeconds;
            }
        }

        return new ParahumanArt(
            runtime,
            recipeBytes,
            baseBody,
            new SkinnedModel(height, SkinnedModel.ReadFacing(figure), clips, lengths, clipMap, sockets),
            lod,
            skinTextureSize,
            nearest,
            hipsJoint,
            clipProducer,
            clipLicense,
            wardrobeChoices,
            wardrobeOverrides);
    }

    public CharacterBody BuildCustomizedBody(IEngineContext engine, byte[] patchedRecipeBytes) =>
        BuildAndAssociateBody(engine, Runtime, patchedRecipeBytes, Lod, SkinTextureSize, Nearest, HipsJoint, ClipProducer, ClipLicense);

    public byte[]? BuildPatchedRecipe(IReadOnlyDictionary<string, int> wardrobe)
    {
        if (wardrobe.Count == 0 || WardrobeChoices.Count == 0)
        {
            return null;
        }

        List<(string Param, string Choice)> active = [];
        foreach ((string param, int index) in wardrobe)
        {
            if (index <= 0 || !WardrobeChoices.TryGetValue(param, out IReadOnlyList<string>? choices) || index > choices.Count)
            {
                continue;
            }

            active.Add((param, choices[index - 1]));
        }

        if (active.Count == 0)
        {
            return null;
        }

        if (JsonNode.Parse(BaseRecipeBytes) is not JsonObject root)
        {
            return null;
        }

        foreach ((string param, string choice) in active)
        {
            string key = $"{param}={choice}";
            if (WardrobeOverrides.TryGetValue(key, out WardrobeRecipePatch? patch))
            {
                ApplyPatch(root, patch);
            }
            else if (param.Contains('.', StringComparison.Ordinal))
            {
                JsonObject paramsObj = EnsureObject(root, "params");
                paramsObj[param] = choice;
            }
            else
            {
                JsonObject wardObj = EnsureObject(root, "wardrobe");
                if (string.IsNullOrEmpty(choice) || string.Equals(choice, "none", StringComparison.OrdinalIgnoreCase))
                {
                    wardObj.Remove(param);
                }
                else
                {
                    wardObj[param] = choice;
                }
            }
        }

        using MemoryStream ms = new(BaseRecipeBytes.Length + 128);
        using (Utf8JsonWriter writer = new(ms, new JsonWriterOptions { Indented = false }))
        {
            root.WriteTo(writer);
        }

        return ms.ToArray();
    }

    public void Dispose() => BaseBody.Mesh.Dispose();

    private static CharacterBody BuildAndAssociateBody(
        IEngineContext engine,
        ParahumanBundleRuntime runtime,
        byte[] recipeBytes,
        CharacterLod lod,
        uint skinTextureSize,
        bool nearest,
        string hipsJoint,
        string clipProducer,
        string clipLicense)
    {
        CharacterBody body = engine.Characters.CreateBody(new CharacterBodyRequest(
            runtime.Bundle,
            recipeBytes,
            lod,
            runtime.ClipPack,
            skinTextureSize,
            Nearest: nearest,
            Deferred: false,
            SoftSlots: ""));

        try
        {
            engine.Animation.AssociateAnimationClipPackByJointNames(new(body.Mesh, runtime.ClipPack, clipProducer, clipLicense));
            if (body.HipsScale > 0f && !string.IsNullOrEmpty(hipsJoint))
            {
                Vector3 hipsScale = new(body.HipsScale, body.HipsScale, body.HipsScale);
                foreach (AnimationClipInfo clip in engine.Animation.ReadClips(body.Mesh).ToArray())
                {
                    string clipName = string.IsNullOrEmpty(clip.Name) ? clip.Id : clip.Name;
                    try
                    {
                        engine.Animation.FitAnimationClipTranslation(new(body.Mesh, runtime.ClipPack, clipName, hipsJoint, hipsScale, Vector3.Zero));
                    }
                    catch (EngineCallException)
                    {
                    }
                }
            }

            return body;
        }
        catch
        {
            body.Mesh.Dispose();
            throw;
        }
    }

    private static void ApplyPatch(JsonObject root, WardrobeRecipePatch patch)
    {
        if (patch.Wardrobe.Count > 0)
        {
            JsonObject wardObj = EnsureObject(root, "wardrobe");
            foreach ((string slot, string piece) in patch.Wardrobe)
            {
                if (string.IsNullOrEmpty(piece) || string.Equals(piece, "none", StringComparison.OrdinalIgnoreCase))
                {
                    wardObj.Remove(slot);
                }
                else
                {
                    wardObj[slot] = piece;
                }
            }
        }

        if (patch.WardrobeTints.Count > 0)
        {
            JsonObject tintsObj = EnsureObject(root, "wardrobeTints");
            foreach ((string slot, string tint) in patch.WardrobeTints)
            {
                tintsObj[slot] = tint;
            }
        }

        if (patch.Params.Count > 0)
        {
            JsonObject paramsObj = EnsureObject(root, "params");
            foreach ((string key, string value) in patch.Params)
            {
                paramsObj[key] = value;
            }
        }
    }

    private static JsonObject EnsureObject(JsonObject root, string property)
    {
        if (root[property] is JsonObject existing)
        {
            return existing;
        }

        JsonObject created = new();
        root[property] = created;
        return created;
    }

    private static CharacterLod ParseLod(JsonElement figure, JsonElement bundleConfig)
    {
        string? raw = figure.TryGetProperty("lod", out JsonElement figLod) && figLod.ValueKind == JsonValueKind.String
            ? figLod.GetString()
            : bundleConfig.TryGetProperty("lod", out JsonElement bundleLod) && bundleLod.ValueKind == JsonValueKind.String
                ? bundleLod.GetString()
                : null;
        return string.Equals(raw, "medium", StringComparison.OrdinalIgnoreCase) ? CharacterLod.Medium : CharacterLod.Low;
    }

    private static uint ParseSkinTextureSize(JsonElement figure, JsonElement bundleConfig)
    {
        if (figure.TryGetProperty("skin_texture_size", out JsonElement figEl) && figEl.ValueKind == JsonValueKind.Number)
        {
            return (uint)Math.Max(0, figEl.GetInt32());
        }

        if (bundleConfig.TryGetProperty("skin_texture_size", out JsonElement bundleEl) && bundleEl.ValueKind == JsonValueKind.Number)
        {
            return (uint)Math.Max(0, bundleEl.GetInt32());
        }

        return 256U;
    }

    private static bool ParseNearest(JsonElement figure, JsonElement bundleConfig)
    {
        if (figure.TryGetProperty("nearest", out JsonElement figEl) && figEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return figEl.GetBoolean();
        }

        if (bundleConfig.TryGetProperty("nearest", out JsonElement bundleEl) && bundleEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return bundleEl.GetBoolean();
        }

        return true;
    }

    private static Dictionary<string, WardrobeRecipePatch> ReadWardrobeOverrides(JsonElement figure)
    {
        Dictionary<string, WardrobeRecipePatch> map = new(StringComparer.Ordinal);
        if (!figure.TryGetProperty("wardrobe_overrides", out JsonElement el) || el.ValueKind != JsonValueKind.Object)
        {
            return map;
        }

        foreach (JsonProperty entry in el.EnumerateObject())
        {
            Dictionary<string, string> wardrobe = ReadStringMap(entry.Value, "wardrobe");
            Dictionary<string, string> tints = ReadStringMap(entry.Value, "wardrobeTints");
            Dictionary<string, string> parameters = ReadStringMap(entry.Value, "params");
            map[entry.Name] = new WardrobeRecipePatch(wardrobe, tints, parameters);
        }

        return map;
    }

    private static Dictionary<string, string> ReadStringMap(JsonElement obj, string property)
    {
        Dictionary<string, string> result = new(StringComparer.Ordinal);
        if (!obj.TryGetProperty(property, out JsonElement mapEl) || mapEl.ValueKind != JsonValueKind.Object)
        {
            return result;
        }

        foreach (JsonProperty entry in mapEl.EnumerateObject())
        {
            if (entry.Value.ValueKind == JsonValueKind.String && entry.Value.GetString() is string val)
            {
                result[entry.Name] = val;
            }
        }

        return result;
    }

    private static string OptionalString(JsonElement obj, string name, string fallback) =>
        obj.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.String && el.GetString() is string value && value.Length > 0
            ? value
            : fallback;

    internal sealed record WardrobeRecipePatch(
        IReadOnlyDictionary<string, string> Wardrobe,
        IReadOnlyDictionary<string, string> WardrobeTints,
        IReadOnlyDictionary<string, string> Params);
}

/// <summary>One live Parahuman character on screen, whose wardrobe rebuilds its body.</summary>
internal sealed class ParahumanFigure : SkinnedFigure
{
    private readonly IEngineContext _engine;
    private readonly ParahumanArt _art;
    private RenderResource? _ownedMesh;
    private string _wardrobeKey = string.Empty;

    internal ParahumanFigure(IEngineContext engine, ParahumanArt art, ulong objectId)
        : base(engine.Animation, art.Model, art.BaseBody, objectId)
    {
        _engine = engine;
        _art = art;
    }

    public override string Kind => RendererKinds.Parahuman;

    public override void Wear(IReadOnlyDictionary<string, int> wardrobe, List<IDisposable> retired)
    {
        string nextKey = CanonicalWardrobeKey(wardrobe);
        if (Retired || string.Equals(nextKey, _wardrobeKey, StringComparison.Ordinal))
        {
            return;
        }

        RenderResource? rebuilt = null;
        SkinnedMesh next = _art.BaseBody;
        if (_art.BuildPatchedRecipe(wardrobe) is byte[] patched)
        {
            try
            {
                rebuilt = _art.BuildCustomizedBody(_engine, patched).Mesh;
                next = SkinnedMesh.Read(_engine.Animation, rebuilt);
            }
            catch (EngineCallException ex)
            {
                ParahumanBundleRuntime.Warn($"[parahuman] Failed to rebuild wardrobe mesh: {ex.Message}");
                return;
            }
        }

        ChangeBody(next, retired);
        RetireOwnedMesh(retired);
        _ownedMesh = rebuilt;
        _wardrobeKey = nextKey;
    }

    public override void Retire(List<IDisposable> retired)
    {
        base.Retire(retired);
        RetireOwnedMesh(retired);
    }

    private protected override string? DefaultJoint(string socket) => ParahumanArt.DefaultMixamoSockets.GetValueOrDefault(socket);

    private void RetireOwnedMesh(List<IDisposable> retired)
    {
        if (_ownedMesh is not null)
        {
            retired.Add(_ownedMesh);
            _ownedMesh = null;
        }
    }

    private static string CanonicalWardrobeKey(IReadOnlyDictionary<string, int> wardrobe)
    {
        if (wardrobe.Count == 0)
        {
            return string.Empty;
        }

        StringBuilder sb = new();
        foreach (KeyValuePair<string, int> kv in wardrobe.Where(pair => pair.Value > 0).OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (sb.Length > 0)
            {
                sb.Append(';');
            }

            sb.Append(kv.Key).Append('=').Append(kv.Value);
        }

        return sb.ToString();
    }
}
