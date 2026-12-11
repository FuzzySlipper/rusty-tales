using Rusty.Engine;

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
