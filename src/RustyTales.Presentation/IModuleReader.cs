using Rusty.Engine;
using RustyTales.Kernel.Modules;

namespace RustyTales.Presentation;

/// <summary>
/// Reads from the bundle or container a loaded module came from, for art the
/// renderers admit after loading. The Game's module library supplies it.
/// </summary>
public interface IModuleReader
{
    /// <summary>Runs <paramref name="read"/> on the module source at <paramref name="location"/>; null when it is no longer there.</summary>
    T? ReadModule<T>(string location, Func<ProductContentBundle, T> read)
        where T : class;
}

/// <summary>
/// Live <see cref="ModuleSource"/> backed by <see cref="IModuleReader"/> so streaming renderers
/// (<c>PlaceMeshOverlay</c>, <c>PrefabRenderer</c>, paged <c>AreaTerrain</c>) can read module
/// payloads on demand after <see cref="ModuleLoader"/> has disposed the load-time content bundle.
/// Preserves <see cref="DirectoryModuleSource"/> directly with zero reopening overhead.
/// </summary>
public sealed class ReaderModuleSource : ModuleSource
{
    private readonly IModuleReader _reader;
    private readonly ModuleSource _metadata;

    private ReaderModuleSource(IModuleReader reader, ModuleSource metadata)
    {
        _reader = reader;
        _metadata = metadata;
    }

    public static ModuleSource? Wrap(IModuleReader reader, ModuleSource? loadTimeSource) =>
        loadTimeSource switch
        {
            null => null,
            DirectoryModuleSource => loadTimeSource,
            ReaderModuleSource => loadTimeSource,
            _ => new ReaderModuleSource(reader, loadTimeSource),
        };

    public override string Location => _metadata.Location;

    public override string? Identity => _metadata.Identity;

    public override string PathOf(string relativePath) => _metadata.PathOf(relativePath);

    public override bool Contains(string relativePath) => _metadata.Contains(relativePath);

    public override IReadOnlyList<string> ListFiles(string? module, List<ModuleDiagnostic> diagnostics) =>
        _metadata.ListFiles(module, diagnostics);

    public override byte[] Read(string relativePath) =>
        _reader.ReadModule(_metadata.Location, bundle => bundle.ReadBytes(relativePath).ToArray())
        ?? throw new FileNotFoundException($"Module bundle '{_metadata.Location}' is unavailable when reading '{relativePath}'.", relativePath);
}
