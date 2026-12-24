using System.Runtime.CompilerServices;
using Rusty.Engine;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;
using RustyTales.Sdk.Presentation;

namespace RustyTales.Presentation.Scene;

/// <summary>
/// The RPG/Core host context carried on an <see cref="AreaScene"/> for the
/// Game's built-in area renderers.
/// </summary>
public sealed record GameAreaContext(
    RuleSet Rules,
    ModuleSet Set,
    CampaignRunner Runner,
    Definition Area,
    AreaLighting Lighting);

/// <summary>Factories and helpers bridging RPG/Core state onto Core-free <see cref="AreaScene"/> and <see cref="FigureRequest"/> contracts.</summary>
public static class GameAreaScene
{
    public static AreaScene Create(
        RuleSet rules,
        ModuleSet set,
        CampaignRunner runner,
        Definition area,
        AreaViewMode view,
        bool dark,
        AreaLighting lighting)
    {
        return new AreaScene(
            SceneResources.Of(rules, set),
            area,
            view,
            dark,
            AreaBuildKey.Of(set, runner, area),
            new GameAreaContext(rules, set, runner, area, lighting));
    }

    public static GameAreaContext Game(this AreaScene scene)
    {
        if (scene.HostContext is GameAreaContext context)
        {
            return context;
        }

        throw new InvalidOperationException($"AreaScene for '{scene.Area.QualifiedId}' does not carry a {nameof(GameAreaContext)}.");
    }

    public static FigureRequest CreateFigureRequest(
        RuleSet rules,
        ModuleSet set,
        Definition asset,
        IReadOnlyDictionary<string, int> wardrobe,
        FigureBillboard billboard,
        IReadOnlyDictionary<string, string>? palette = null,
        IReadOnlyDictionary<string, SheetAnimationClip>? animationOverrides = null)
    {
        return new FigureRequest(SceneResources.Of(rules, set), asset, wardrobe, billboard, palette, animationOverrides);
    }
}

/// <summary>Builds the full Tales <see cref="RendererRegistry"/>: Core-free figure renderers plus all built-in RPG area renderers.</summary>
public static class GameRenderers
{
    public static RendererRegistry BuiltIn()
    {
        RendererRegistry registry = RendererRegistry.BuiltInFigures();
        registry.AddArea(RendererKinds.EdgeWalls, services => new EdgeWallAreaRenderer(services));
        registry.AddArea(RendererKinds.Tilemap, services => new TilemapAreaRenderer(services));
        registry.AddArea(VoxelDomain.Kind, services => new VoxelAreaRenderer(services));
        registry.AddArea(TerrainDomain.Kind, services => new TerrainAreaRenderer(services));
        registry.AddArea(MeshKitDomain.Kind, services => new MeshKitAreaRenderer(services));
        registry.AddArea(PlaceMeshDomain.Kind, services => new PlaceMeshAreaRenderer(services));
        registry.AddArea(ContinuousWorldDomain.Kind, services => new ContinuousAreaRenderer(services));
        return registry;
    }
}

/// <summary>The key an area's built geometry is cached under; it changes whenever anything the built-in renderers build from changes.</summary>
public static class AreaBuildKey
{
    /// <summary>
    /// Identifies an area's immutable source content for caching: its ID, the
    /// campaign seed (so generated areas with the same ID don't alias across
    /// seeds), the <see cref="Definition"/> instance identity, and every loaded
    /// module's source cache key (so hot-reloading an asset module invalidates
    /// renderers built from it).
    /// </summary>
    public static string AreaIdentity(ModuleSet set, CampaignRunner runner, Definition area)
    {
        string modules = string.Join('|', set.LoadOrder.Select(loaded => $"{loaded.Manifest.Id}={loaded.Manifest.Source.CacheKey}"));
        return $"{area.QualifiedId}@{runner.State.Seed}@{RuntimeHelpers.GetHashCode(area)}@{modules}";
    }

    /// <summary>
    /// Everything an area's built mesh depends on: the area identity, found
    /// secrets and illusions, opened doors and cells, active pits, and dynamic
    /// tile frames and passability.
    /// </summary>
    public static string Of(ModuleSet set, CampaignRunner runner, Definition area)
    {
        IReadOnlyDictionary<char, int>? frameOverrides = runner.Lighting.ResolveDynamicTileFrames(area);
        IReadOnlyDictionary<char, bool>? passabilityOverrides = runner.Lighting.ResolveDynamicTilePassability(area);
        string overridesKey = frameOverrides is { Count: > 0 }
            ? string.Join(',', frameOverrides.OrderBy(entry => entry.Key).Select(entry => $"{entry.Key}:{entry.Value}"))
            : "";
        string passabilityKey = passabilityOverrides is { Count: > 0 }
            ? string.Join(',', passabilityOverrides.OrderBy(entry => entry.Key).Select(entry => $"{entry.Key}:{(entry.Value ? '1' : '0')}"))
            : "";
        string pitsKey = string.Join(',', runner.Puzzles.ActivePitsInArea(area).OrderBy(p => p.Y).ThenBy(p => p.X).Select(p => $"{p.X}:{p.Y}"));
        CampaignState state = runner.State;
        string edgeOverridesKey = state.EdgeOverrides.Count > 0
            ? string.Join(',', state.EdgeOverrides.OrderBy(entry => entry.Key, StringComparer.Ordinal).Select(entry => $"{entry.Key}={EdgeNames.Name(entry.Value)}"))
            : "";
        string tileOverridesKey = state.TileOverrides.Count > 0
            ? string.Join(',', state.TileOverrides.OrderBy(entry => entry.Key, StringComparer.Ordinal).Select(entry => $"{entry.Key}={entry.Value}"))
            : "";
        IReadOnlyList<string> cutawayRoofs = runner.Grid.ActiveCutawayRoofs(area);
        string roofsKey = cutawayRoofs.Count > 0 ? string.Join(',', cutawayRoofs) : "";
        string presKey = AreaPresentation.CacheKey(state, area);
        return $"{AreaIdentity(set, runner, area)}@{string.Join(',', state.FoundSecrets.Order(StringComparer.Ordinal))}@{string.Join(',', state.FoundIllusions.Order(StringComparer.Ordinal))}@{string.Join(',', state.OpenedDoors.Order(StringComparer.Ordinal))}@{edgeOverridesKey}@{tileOverridesKey}@{string.Join(',', state.OpenedCells.Order(StringComparer.Ordinal))}@{string.Join(',', state.ClosedCells.Order(StringComparer.Ordinal))}@{pitsKey}@{overridesKey}@{passabilityKey}@{roofsKey}@{presKey}";
    }

    /// <summary>
    /// Static voxel build key for <see cref="VoxelAreaRenderer"/>: omits <see cref="CampaignState.OpenedDoors"/>
    /// because map doors are rendered as dedicated animated 3D slabs rather than baked static voxels (#11874).
    /// </summary>
    public static string OfStaticVoxels(ModuleSet set, CampaignRunner runner, Definition area)
    {
        CampaignState state = runner.State;
        string edgeOverridesKey = state.EdgeOverrides.Count > 0
            ? string.Join(',', state.EdgeOverrides.OrderBy(entry => entry.Key, StringComparer.Ordinal).Select(entry => $"{entry.Key}={EdgeNames.Name(entry.Value)}"))
            : "";
        string jambOverridesKey = state.Features.DoorSurfaceOverrides.Count > 0
            ? string.Join(',', state.Features.DoorSurfaceOverrides
                .Where(entry => entry.Value.JambSurface is not null)
                .OrderBy(entry => entry.Key, StringComparer.Ordinal)
                .Select(entry => $"{entry.Key}={entry.Value.JambSurface}"))
            : "";
        string piecesKey = state.Features.VoxelPieces.TryGetValue(area.QualifiedId, out Dictionary<string, string?>? pieces)
            ? string.Join(',', pieces.OrderBy(entry => entry.Key, StringComparer.Ordinal).Select(entry => $"{entry.Key}={entry.Value}"))
            : "";
        string presKey = AreaPresentation.CacheKey(state, area);
        return $"{AreaIdentity(set, runner, area)}@{piecesKey}@{string.Join(',', state.FoundSecrets.Order(StringComparer.Ordinal))}@{string.Join(',', state.FoundIllusions.Order(StringComparer.Ordinal))}@{edgeOverridesKey}@{string.Join(',', state.OpenedCells.Order(StringComparer.Ordinal))}@{string.Join(',', state.ClosedCells.Order(StringComparer.Ordinal))}@{jambOverridesKey}@{presKey}";
    }
}

/// <summary>Convenience adapters allowing RPG/Game renderers to call <see cref="SceneArt"/> with <see cref="RuleSet"/> and <see cref="ModuleSet"/>.</summary>
public static class SceneArtExtensions
{
    public static ModuleSource SourceOf(ModuleSet set, IDefinition definition) =>
        set.LoadOrder.First(loaded => loaded.Manifest.Id == definition.Module).Manifest.Source;

    public static SceneArt.Art? ArtFor(this SceneArt art, ModuleSet set, Definition asset) =>
        art.ArtFor(new ModuleSetResources(set), asset);

    public static RenderResource? RepeatingTextureFor(this SceneArt art, ModuleSet set, Definition asset) =>
        art.RepeatingTextureFor(new ModuleSetResources(set), asset);

    public static RenderResource? LinearRepeatingTextureFor(this SceneArt art, ModuleSet set, Definition asset) =>
        art.LinearRepeatingTextureFor(new ModuleSetResources(set), asset);

    public static RenderResource? PixelTextureFor(this SceneArt art, ModuleSet set, Definition asset) =>
        art.PixelTextureFor(new ModuleSetResources(set), asset);

    public static string? ContentHashOf(this SceneArt art, ModuleSet set, Definition asset) =>
        art.ContentHashOf(new ModuleSetResources(set), asset);

    public static RenderResource? TextureFor(this SceneArt art, ModuleSet set, Definition asset) =>
        art.TextureFor(new ModuleSetResources(set), asset);

    public static PictureArt? PictureOf(this SceneArt art, RuleSet rules, ModuleSet set, Definition asset) =>
        art.PictureOf(SceneResources.Of(rules, set), asset);

    public static SpriteArt? SpriteArtOf(this SceneArt art, RuleSet rules, ModuleSet set, Definition sprite) =>
        art.SpriteArtOf(SceneResources.Of(rules, set), sprite);

    public static T? ModelFor<T>(this SceneArt art, ModuleSet set, Definition asset, Func<ModuleSource, T?> load)
        where T : class, IDisposable =>
        art.ModelFor(new ModuleSetResources(set), asset, load);

    private sealed class ModuleSetResources(ModuleSet set) : ISceneResources
    {
        public IDefinitionLookup Definitions => throw new NotSupportedException("ModuleSetResources only resolves module sources.");

        public ModuleSource SourceOf(IDefinition definition) => SceneArtExtensions.SourceOf(set, definition);

        public ModuleSource? TrySourceOfModule(string moduleId) =>
            set.LoadOrder.FirstOrDefault(loaded => loaded.Manifest.Id == moduleId)?.Manifest.Source;

        public (int Width, int Height) ImageSizeOf(IDefinition asset) =>
            throw new NotSupportedException("ModuleSetResources does not carry image dimensions.");

        public IDefinition? TryReference(IDefinition owner, string path) =>
            throw new NotSupportedException("ModuleSetResources does not resolve definition references.");

        public IDefinition? PictureStill(IDefinition asset) =>
            throw new NotSupportedException("ModuleSetResources does not resolve picture stills.");

        public string ModulesCacheKey =>
            string.Join('|', set.LoadOrder.Select(loaded => $"{loaded.Manifest.Id}={loaded.Manifest.Source.CacheKey}"));
    }
}
