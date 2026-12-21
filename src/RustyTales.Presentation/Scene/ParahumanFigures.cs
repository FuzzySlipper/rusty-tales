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
    private const float ToRadians = MathF.PI / 180f;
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
        CharacterBody baseBody,
        AnimatedMeshInfo baseInfo,
        IReadOnlyDictionary<string, string> clips,
        IReadOnlyDictionary<string, float> lengths,
        IReadOnlyList<string> joints,
        float height,
        float facing,
        CharacterLod lod,
        uint skinTextureSize,
        bool nearest,
        string hipsJoint,
        string clipProducer,
        string clipLicense,
        IReadOnlyDictionary<string, (string Clip, bool Loop)> clipMap,
        IReadOnlyDictionary<string, (string Joint, Transform Grip)> sockets,
        IReadOnlyDictionary<string, IReadOnlyList<string>> wardrobeChoices,
        IReadOnlyDictionary<string, WardrobeRecipePatch> wardrobeOverrides)
    {
        Runtime = runtime;
        BaseRecipeBytes = baseRecipeBytes;
        BaseBody = baseBody;
        BaseInfo = baseInfo;
        Clips = clips;
        Lengths = lengths;
        Joints = joints;
        Height = height;
        Facing = facing;
        Lod = lod;
        SkinTextureSize = skinTextureSize;
        Nearest = nearest;
        HipsJoint = hipsJoint;
        ClipProducer = clipProducer;
        ClipLicense = clipLicense;
        ClipMap = clipMap;
        Sockets = sockets;
        WardrobeChoices = wardrobeChoices;
        WardrobeOverrides = wardrobeOverrides;
    }

    public ParahumanBundleRuntime Runtime { get; }

    public byte[] BaseRecipeBytes { get; }

    public CharacterBody BaseBody { get; }

    public AnimatedMeshInfo BaseInfo { get; }

    public float ModelHeight => MathF.Max(BaseInfo.BoundsMax.Y - BaseInfo.BoundsMin.Y, 1e-4f);

    public IReadOnlyDictionary<string, string> Clips { get; }

    public IReadOnlyDictionary<string, float> Lengths { get; }

    public IReadOnlyList<string> Joints { get; }

    public IReadOnlyList<AnimationJointInfo> JointInfos { get; init; } = [];

    public float Height { get; }

    public float Facing { get; }

    public CharacterLod Lod { get; }

    public uint SkinTextureSize { get; }

    public bool Nearest { get; }

    public string HipsJoint { get; }

    public string ClipProducer { get; }

    public string ClipLicense { get; }

    public IReadOnlyDictionary<string, (string Clip, bool Loop)> ClipMap { get; }

    public IReadOnlyDictionary<string, (string Joint, Transform Grip)> Sockets { get; }

    public IReadOnlyDictionary<string, IReadOnlyList<string>> WardrobeChoices { get; }

    public IReadOnlyDictionary<string, WardrobeRecipePatch> WardrobeOverrides { get; }

    public (string Clip, bool Loop)? ClipFor(string animation)
    {
        (string name, bool loop) = ClipMap.TryGetValue(animation, out (string Clip, bool Loop) mapped) ? mapped : (animation, true);
        return Clips.TryGetValue(name, out string? id) ? (id, loop) : null;
    }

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

        AnimatedMeshInfo info = engine.Animation.ReadMeshInfo(body.Mesh);
        float height = figure.TryGetProperty("height", out JsonElement heightEl)
            ? (float)heightEl.GetDouble()
            : body.Height > 0.05f ? body.Height : MathF.Max(info.BoundsMax.Y - info.BoundsMin.Y, 1f);
        float facing = figure.TryGetProperty("facing", out JsonElement facingEl) ? (float)facingEl.GetDouble() * ToRadians : 0f;

        Dictionary<string, (string Clip, bool Loop)> clipMap = new(StringComparer.Ordinal);
        ReadClipMap(bundleConfig, "default_clips", clipMap);
        ReadClipMap(figure, "clips", clipMap);

        Dictionary<string, (string Joint, Transform Grip)> sockets = new(StringComparer.Ordinal);
        ReadSockets(bundleConfig, "default_sockets", sockets);
        ReadSockets(figure, "sockets", sockets);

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

        AnimationJointInfo[] jointInfos = engine.Animation.ReadJoints(body.Mesh).ToArray();
        string[] joints = jointInfos.Select(joint => joint.Id).ToArray();
        return new ParahumanArt(
            runtime,
            recipeBytes,
            body,
            info,
            clips,
            lengths,
            joints,
            height,
            facing,
            lod,
            skinTextureSize,
            nearest,
            hipsJoint,
            clipProducer,
            clipLicense,
            clipMap,
            sockets,
            wardrobeChoices,
            wardrobeOverrides) { JointInfos = jointInfos };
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

    private static void ReadClipMap(JsonElement obj, string property, Dictionary<string, (string Clip, bool Loop)> target)
    {
        if (!obj.TryGetProperty(property, out JsonElement clipsEl) || clipsEl.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (JsonProperty entry in clipsEl.EnumerateObject())
        {
            string clip = entry.Value.GetProperty("clip").GetString()!;
            bool loop = !entry.Value.TryGetProperty("loop", out JsonElement loopEl) || loopEl.GetBoolean();
            target[entry.Name] = (clip, loop);
        }
    }

    private static void ReadSockets(JsonElement obj, string property, Dictionary<string, (string Joint, Transform Grip)> target)
    {
        if (!obj.TryGetProperty(property, out JsonElement socketsEl) || socketsEl.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (JsonProperty entry in socketsEl.EnumerateObject())
        {
            JsonElement socket = entry.Value;
            Vector3 offset = OptionalVec3(socket, "offset", Vector3.Zero);
            Vector3 rotation = OptionalVec3(socket, "rotation", Vector3.Zero);
            float scale = OptionalFloat(socket, "scale", 1f);
            Transform grip = new(offset, EulerDegreesToQuaternion(rotation), new Vector3(scale));
            target[entry.Name] = (socket.GetProperty("joint").GetString()!, grip);
        }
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

    private static float OptionalFloat(JsonElement obj, string name, float fallback) =>
        obj.TryGetProperty(name, out JsonElement el) ? (float)el.GetDouble() : fallback;

    private static Vector3 OptionalVec3(JsonElement obj, string name, Vector3 fallback) =>
        obj.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.Array && el.GetArrayLength() >= 3
            ? new Vector3((float)el[0].GetDouble(), (float)el[1].GetDouble(), (float)el[2].GetDouble())
            : fallback;

    private static Quaternion EulerDegreesToQuaternion(Vector3 deg) =>
        Quaternion.CreateFromYawPitchRoll(deg.Y * ToRadians, deg.X * ToRadians, deg.Z * ToRadians);

    internal sealed record WardrobeRecipePatch(
        IReadOnlyDictionary<string, string> Wardrobe,
        IReadOnlyDictionary<string, string> WardrobeTints,
        IReadOnlyDictionary<string, string> Params);
}

/// <summary>One live Parahuman character on screen: its animated appearance, Engine animation instance, Mixamo sockets, and dynamic wardrobe state.</summary>
internal sealed class ParahumanFigure : IFigure
{
    private const float FadeSeconds = 0.15f;

    private readonly IEngineContext _engine;
    private readonly ParahumanArt _art;
    private readonly ulong _objectId;
    private RenderResource? _ownedMesh;
    private AnimatedMeshInfo _meshInfo;
    private IReadOnlyList<string> _joints;
    private IReadOnlyList<AnimationJointInfo> _jointInfos;
    private Appearance _appearance;
    private AnimationInstance? _instance;
    private string? _clip;
    private string? _requestedAnimation;
    private bool _loop;
    private string _wardrobeKey = string.Empty;
    private Vector3 _ground;
    private Quaternion? _orientation;
    private bool _faceRight = true;
    private HashSet<string> _hiddenParts = new(StringComparer.OrdinalIgnoreCase);
    private bool _poseOverridden;
    private Dictionary<string, string> _clipOverrides = new(StringComparer.Ordinal);

    internal ParahumanFigure(IEngineContext engine, ParahumanArt art, ulong objectId)
    {
        _engine = engine;
        _art = art;
        _objectId = objectId;
        _meshInfo = art.BaseInfo;
        _joints = art.Joints;
        _jointInfos = art.JointInfos;
        _appearance = engine.Animation.CreateAnimatedMeshAppearance(new AnimatedMeshAppearanceRequest(art.BaseBody.Mesh));
        _instance = engine.Animation.CreateInstance(new AnimationInstanceRequest(_appearance, objectId));
        Placement = Place(new FigurePose(Vector3.Zero, 0f, true));
    }

    public string Kind => RendererKinds.Parahuman;

    public float Height => _art.Height;

    public bool Solid => true;

    public bool FacesRight => true;

    public Transform Placement { get; private set; }

    public IReadOnlyList<ulong> Objects => [_objectId];

    public IReadOnlySet<string> HiddenParts => _hiddenParts;

    public IReadOnlyDictionary<string, string> ClipOverrides => _clipOverrides;

    public AnimationInstance? AnimationInstance => _instance;

    public IReadOnlyList<AnimationJointInfo> RigJoints => _jointInfos;

    private string ResolveAnimationName(string animation) =>
        _clipOverrides.TryGetValue(animation, out string? replacement) && _art.ClipFor(replacement) is not null
            ? replacement
            : animation;

    public bool HasAnimation(string animation) => _art.ClipFor(ResolveAnimationName(animation)) is not null;

    public void SetHiddenParts(IEnumerable<string> parts)
    {
        HashSet<string> next = new(parts.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()), StringComparer.OrdinalIgnoreCase);
        if (next.SetEquals(_hiddenParts))
        {
            return;
        }

        _hiddenParts = next;
        ApplyHiddenPartsPose();
    }

    public void SetClipOverrides(IReadOnlyDictionary<string, string> overrides)
    {
        if (overrides.Count == _clipOverrides.Count
            && overrides.All(kv => _clipOverrides.TryGetValue(kv.Key, out string? cur) && string.Equals(cur, kv.Value, StringComparison.Ordinal)))
        {
            return;
        }

        _clipOverrides = new Dictionary<string, string>(overrides, StringComparer.Ordinal);
        if (_loop && _requestedAnimation is string currentAnim)
        {
            Play(currentAnim, loop: true);
        }
    }

    private void ApplyHiddenPartsPose()
    {
        if (_instance is null)
        {
            return;
        }

        JointOverride[] overrides = FigurePartMask.BuildCollapseOverrides(_joints, null, null, _hiddenParts);
        if (overrides.Length == 0 && !_poseOverridden)
        {
            return;
        }

        _engine.Animation.SetPose(new AnimationPoseRequest(_instance, ReadOnlyMemory<TwoBoneIk>.Empty, overrides));
        _poseOverridden = overrides.Length > 0;
    }

    public void Play(string animation, bool? loop = null)
    {
        _requestedAnimation = animation;
        string effective = ResolveAnimationName(animation);
        if (_instance is null || _art.ClipFor(effective) is not var (clip, authoredLoop))
        {
            return;
        }

        bool repeat = loop ?? authoredLoop;
        if (repeat && _loop && _clip == clip)
        {
            return;
        }

        float fade = _clip is null ? 0f : FadeSeconds;
        _clip = clip;
        _loop = repeat;
        _engine.Animation.SetPlayback(new AnimationPlaybackRequest(
            _instance,
            AnimationPlaybackKind.Play,
            clip,
            repeat ? AnimationLoopMode.Repeat : AnimationLoopMode.Once,
            1f,
            1f,
            true,
            fade,
            fade > 0f,
            0f));
    }

    public void PlayTimed(string animation, float durationSeconds, float elapsedSeconds)
    {
        _requestedAnimation = animation;
        string effective = ResolveAnimationName(animation);
        if (_instance is null || _art.ClipFor(effective) is not var (clip, _))
        {
            return;
        }

        float length = _art.Lengths.GetValueOrDefault(clip);
        float speed = length > 0f && durationSeconds > 0f ? length / durationSeconds : 1f;
        float joined = durationSeconds > 0f ? Math.Clamp(elapsedSeconds / durationSeconds, 0f, 1f) : 1f;
        float fade = _clip is null ? 0f : MathF.Min(FadeSeconds, durationSeconds * 0.5f);
        _clip = clip;
        _loop = false;
        _engine.Animation.SetPlayback(new AnimationPlaybackRequest(
            _instance,
            AnimationPlaybackKind.Play,
            clip,
            AnimationLoopMode.Once,
            speed,
            1f,
            true,
            fade,
            fade > 0f,
            joined));
    }

    public Transform Place(FigurePose pose)
    {
        _faceRight = pose.FaceRight;
        _ground = pose.Ground;
        float modelHeight = MathF.Max(_meshInfo.BoundsMax.Y - _meshInfo.BoundsMin.Y, 1e-4f);
        float scale = _art.Height * pose.Scale / modelHeight;
        Placement = pose.ResolveSolidPlacement(_meshInfo.BoundsMin.Y, scale, _art.Facing, out _orientation);
        return Placement;
    }

    public void Wear(IReadOnlyDictionary<string, int> wardrobe, List<IDisposable> retired)
    {
        if (_instance is null)
        {
            return;
        }

        string nextKey = CanonicalWardrobeKey(wardrobe);
        if (string.Equals(nextKey, _wardrobeKey, StringComparison.Ordinal))
        {
            return;
        }

        byte[]? patched = _art.BuildPatchedRecipe(wardrobe);
        RenderResource targetMesh;
        RenderResource? nextOwnedMesh = null;
        AnimatedMeshInfo nextInfo;
        IReadOnlyList<string> nextJoints;
        IReadOnlyList<AnimationJointInfo> nextJointInfos;

        if (patched is null)
        {
            targetMesh = _art.BaseBody.Mesh;
            nextInfo = _art.BaseInfo;
            nextJoints = _art.Joints;
            nextJointInfos = _art.JointInfos;
        }
        else
        {
            try
            {
                CharacterBody rebuilt = _art.BuildCustomizedBody(_engine, patched);
                nextOwnedMesh = rebuilt.Mesh;
                targetMesh = rebuilt.Mesh;
                nextInfo = _engine.Animation.ReadMeshInfo(targetMesh);
                nextJointInfos = _engine.Animation.ReadJoints(targetMesh).ToArray();
                nextJoints = nextJointInfos.Select(j => j.Id).ToArray();
            }
            catch (EngineCallException ex)
            {
                ParahumanBundleRuntime.Warn($"[parahuman] Failed to rebuild wardrobe mesh: {ex.Message}");
                return;
            }
        }

        Appearance nextAppearance = _engine.Animation.CreateAnimatedMeshAppearance(new AnimatedMeshAppearanceRequest(targetMesh));

        // Release old instance immediately so the object ID is free for the new animation instance;
        // defer disposal of the old appearance and custom mesh until after the next published snapshot.
        _instance.Dispose();
        retired.Add(_appearance);
        if (_ownedMesh is not null)
        {
            retired.Add(_ownedMesh);
        }

        _ownedMesh = nextOwnedMesh;
        _meshInfo = nextInfo;
        _joints = nextJoints;
        _jointInfos = nextJointInfos;
        _appearance = nextAppearance;
        _instance = _engine.Animation.CreateInstance(new AnimationInstanceRequest(_appearance, _objectId));
        _wardrobeKey = nextKey;

        // Resume active animation cleanly on the swapped body.
        string? resumeClip = _clip;
        bool resumeLoop = _loop;
        _clip = null;
        if (resumeClip is not null)
        {
            _clip = resumeClip;
            _loop = resumeLoop;
            _engine.Animation.SetPlayback(new AnimationPlaybackRequest(
                _instance,
                AnimationPlaybackKind.Play,
                resumeClip,
                resumeLoop ? AnimationLoopMode.Repeat : AnimationLoopMode.Once,
                1f,
                1f,
                true,
                0f,
                false,
                0f));
        }
        else if (_requestedAnimation is not null)
        {
            Play(_requestedAnimation, _loop);
        }
    }

    public void Emit(bool visible, SceneFacts facts)
    {
        facts.Appearances.Add(new AppearanceFact(_objectId, false, 0, Placement, _appearance, visible, facts.Layer));
    }

    public bool Tick(PlaybackFrames frames) => false;

    public FigureSocket? Socket(string name)
    {
        string joint;
        Transform grip;
        if (_art.Sockets.TryGetValue(name, out (string Joint, Transform Grip) authored))
        {
            (joint, grip) = authored;
        }
        else if (ParahumanArt.DefaultMixamoSockets.TryGetValue(name, out string? mixamoJoint))
        {
            joint = mixamoJoint;
            grip = new Transform(Vector3.Zero, Quaternion.Identity, Vector3.One);
        }
        else
        {
            joint = name;
            grip = new Transform(Vector3.Zero, Quaternion.Identity, Vector3.One);
        }

        int index = IndexOf(joint);
        return index < 0 ? null : new FigureSocket(_objectId, joint, index, Vector3.Zero, grip, _instance);
    }

    public Vector3 Anchor(string? socket)
    {
        if (!string.IsNullOrEmpty(socket)
            && Socket(socket) is FigureSocket held
            && _instance is not null
            && _engine.Animation.ReadJointPose(_instance) is { Reported: true } pose
            && held.JointIndex < pose.Joints.Length)
        {
            // Compose live model-space joint pose against current Placement so same-frame moves/pitches never lag (#12001).
            Transform joint = FigurePose.Compose(Placement, pose.Joints.Span[held.JointIndex].Model);
            return joint.Translation + Vector3.Transform(held.Grip.Translation * joint.Scale, joint.Rotation);
        }

        float modelHeight = MathF.Max(_meshInfo.BoundsMax.Y - _meshInfo.BoundsMin.Y, 1e-4f);
        return FigurePose.ResolveSolidAnchor(_ground, Placement.Scale.Y * modelHeight, _faceRight, _orientation, socket);
    }

    public void Retire(List<IDisposable> retired)
    {
        _instance?.Dispose();
        _instance = null;
        retired.Add(_appearance);
        if (_ownedMesh is not null)
        {
            retired.Add(_ownedMesh);
            _ownedMesh = null;
        }
    }

    private int IndexOf(string joint)
    {
        for (int i = 0; i < _joints.Count; i++)
        {
            if (string.Equals(_joints[i], joint, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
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
