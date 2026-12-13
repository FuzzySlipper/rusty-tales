using System.Numerics;
using Rusty.Engine;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Sdk;
using RustyTales.Sdk.Presentation;

namespace RustyTales.Presentation.Scene;

/// <summary>What every renderer in one scene shares: the Engine, its ID allocator and its art.</summary>
public sealed record SceneServices(IEngineContext Engine, SceneIds Ids, SceneArt Art)
{
    /// <summary>Where the camera showing the scene stands; the scene moves it with the camera.</summary>
    public SceneEye Eye { get; } = new();
}

/// <summary>
/// Where the scene's camera stands now, in world units, for figures that look
/// different from different sides (<see cref="DirectionalStillsFigure"/>). The
/// scene that owns the camera sets it whenever it moves the camera.
/// </summary>
public sealed class SceneEye
{
    public Vector3 Position { get; set; }
}

/// <summary>
/// The area and figure renderers the Game can draw with, by kind. Tales adds
/// its built-in kinds (<see cref="BuiltIn"/>); a native domain baked into
/// Tales adds the kinds it declares, in the host's known registration order,
/// before the scene opens. A kind is registered once.
/// </summary>
public sealed class RendererRegistry
{
    private readonly Dictionary<string, Func<SceneServices, IAreaRenderer>> _areas = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Func<SceneServices, IFigureRenderer>> _figures = new(StringComparer.Ordinal);

    /// <summary>A registry holding the renderers Tales draws with itself: its built-in kinds and the kinds its built-in domains declare.</summary>
    public static RendererRegistry BuiltIn()
    {
        RendererRegistry registry = new();
        registry.AddArea(RendererKinds.EdgeWalls, services => new EdgeWallAreaRenderer(services));
        registry.AddArea(RendererKinds.Tilemap, services => new TilemapAreaRenderer(services));

        // The kinds Tales' own built-in domains declare.
        registry.AddArea(VoxelDomain.Kind, services => new VoxelAreaRenderer(services));
        registry.AddArea(TerrainDomain.Kind, services => new TerrainAreaRenderer(services));
        registry.AddArea(MeshKitDomain.Kind, services => new MeshKitAreaRenderer(services));
        registry.AddArea(PlaceMeshDomain.Kind, services => new PlaceMeshAreaRenderer(services));
        registry.AddArea(ContinuousWorldDomain.Kind, services => new ContinuousAreaRenderer(services));
        registry.AddFigure(RendererKinds.Billboard, services => new BillboardFigureRenderer(services));
        registry.AddFigure(RendererKinds.Vdtm, services => new VdtmFigureRenderer(services));
        registry.AddFigure(RendererKinds.RiggedGlb, services => new RiggedGlbFigureRenderer(services));
        registry.AddFigure(RendererKinds.DirectionalStills, services => new DirectionalStillsFigureRenderer(services));
        return registry;
    }

    public IEnumerable<string> AreaKinds => _areas.Keys;

    public IEnumerable<string> FigureKinds => _figures.Keys;

    /// <summary>Registers the area renderer for <paramref name="kind"/>; the scene makes one when an area of that kind first shows.</summary>
    public void AddArea(string kind, Func<SceneServices, IAreaRenderer> create)
    {
        if (!_areas.TryAdd(kind, create))
        {
            throw new InvalidOperationException($"An area renderer for '{kind}' is already registered.");
        }
    }

    /// <summary>Registers the figure renderer for <paramref name="kind"/>; the scene makes it when it opens.</summary>
    public void AddFigure(string kind, Func<SceneServices, IFigureRenderer> create)
    {
        if (!_figures.TryAdd(kind, create))
        {
            throw new InvalidOperationException($"A figure renderer for '{kind}' is already registered.");
        }
    }

    /// <summary>
    /// Checks this registry against the renderer kinds module data may name
    /// under <paramref name="domains"/>: every kind a domain declares needs a
    /// renderer here, and every renderer here needs a kind that is built in or
    /// declared, or no module could name it.
    /// </summary>
    /// <exception cref="InvalidOperationException">A declared kind has no renderer, or a renderer has no declared kind.</exception>
    public void CheckAgainst(DomainRegistry domains)
    {
        List<string> problems = [];
        foreach (RendererKind kind in domains.RendererKinds)
        {
            bool drawn = kind.Subject == RendererSubject.Area ? _areas.ContainsKey(kind.Name) : _figures.ContainsKey(kind.Name);
            if (!drawn)
            {
                problems.Add($"a domain declares the {kind.Subject.ToString().ToLowerInvariant()} renderer kind '{kind.Name}', but no renderer for it is registered");
            }
        }

        foreach ((RendererSubject subject, string name) in _areas.Keys.Select(name => (RendererSubject.Area, name)).Concat(_figures.Keys.Select(name => (RendererSubject.Figure, name))))
        {
            if (RendererKinds.Find(subject, name, domains) is null)
            {
                problems.Add($"a {subject.ToString().ToLowerInvariant()} renderer is registered for '{name}', which is neither built in nor declared by a domain");
            }
        }

        if (problems.Count > 0)
        {
            throw new InvalidOperationException($"The scene's renderers don't match the registered domains: {string.Join("; ", problems)}.");
        }
    }

    /// <summary>The renderers one scene draws with, sharing <paramref name="services"/>.</summary>
    public SceneRenderers Open(SceneServices services) => new(services, _areas, _figures.ToDictionary(entry => entry.Key, entry => entry.Value(services), StringComparer.Ordinal));
}

/// <summary>One scene's renderers: an area renderer made per kind as areas of it show, and every figure renderer.</summary>
public sealed class SceneRenderers : IDisposable
{
    private readonly SceneServices _services;
    private readonly IReadOnlyDictionary<string, Func<SceneServices, IAreaRenderer>> _areaFactories;
    private readonly Dictionary<string, IAreaRenderer> _areas = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IFigureRenderer> _figures;

    internal SceneRenderers(
        SceneServices services,
        IReadOnlyDictionary<string, Func<SceneServices, IAreaRenderer>> areaFactories,
        Dictionary<string, IFigureRenderer> figures)
    {
        _services = services;
        _areaFactories = areaFactories;
        _figures = figures;
    }

    public SceneServices Services => _services;

    /// <summary>The area renderers made so far.</summary>
    public IEnumerable<IAreaRenderer> Areas => _areas.Values;

    /// <summary>The renderer that draws <paramref name="area"/>.</summary>
    public IAreaRenderer AreaFor(Definition area)
    {
        string kind = RendererKinds.AreaKindOf(area);
        if (_areas.TryGetValue(kind, out IAreaRenderer? renderer))
        {
            return renderer;
        }

        if (!_areaFactories.TryGetValue(kind, out Func<SceneServices, IAreaRenderer>? create))
        {
            throw new InvalidOperationException($"{area.QualifiedId} is drawn by area renderer '{kind}', which this host doesn't register (it has {string.Join(", ", _areaFactories.Keys)}).");
        }

        renderer = create(_services);
        _areas[kind] = renderer;
        return renderer;
    }

    /// <summary>A new figure drawing the request's asset with the renderer for its figure kind, or null when its art can't be opened.</summary>
    public IFigure? CreateFigure(FigureRequest request)
    {
        string kind = RendererKinds.FigureKindOf(request.Asset);
        if (!_figures.TryGetValue(kind, out IFigureRenderer? renderer))
        {
            throw new InvalidOperationException($"{request.Asset.QualifiedId} is drawn by figure renderer '{kind}', which this host doesn't register (it has {string.Join(", ", _figures.Keys)}).");
        }

        return renderer.Create(request);
    }

    public void Dispose()
    {
        foreach (IAreaRenderer area in _areas.Values)
        {
            area.Dispose();
        }

        _areas.Clear();
        foreach (IFigureRenderer figure in _figures.Values)
        {
            (figure as IDisposable)?.Dispose();
        }
    }
}
