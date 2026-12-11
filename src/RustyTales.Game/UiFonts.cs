using Rusty.Engine;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Modules;

namespace RustyTales.Game;

/// <summary>
/// Custom module fonts (<c>media: "font"</c>) granted to the DOM companion via
/// pinned Engine <see cref="IUiService.OpenFont"/> (<see cref="UiFontRequest"/>):
/// each font file is opened once from its module bundle and exposed as a URL for
/// CSS <c>@font-face</c> rules in <c>src/ui/look.js</c>.
/// </summary>
internal sealed class UiFonts(IEngineContext engine, ModuleLibrary library) : IDisposable
{
    private readonly Dictionary<string, UiFont?> _fonts = [];

    /// <summary>The URL the DOM loads this font asset from, or null when unavailable.</summary>
    public string? Url(ModuleSet set, Definition asset)
    {
        if (asset.Type != DefinitionTypes.Asset || Media.MediaOf(asset) != "font")
        {
            return null;
        }

        ModuleSource source = set.LoadOrder.First(loaded => loaded.Manifest.Id == asset.Module).Manifest.Source;
        string key = $"{asset.QualifiedId}@{source.Identity}";
        if (!_fonts.TryGetValue(key, out UiFont? font))
        {
            string file = asset.Json.GetProperty("file").GetString()!;
            font = library.ReadModule(source.Location, bundle =>
            {
                using ContentReference reference = bundle.OpenReference(file);
                return engine.Ui.OpenFont(new UiFontRequest(reference));
            });
            _fonts[key] = font;
        }

        return font?.Url();
    }

    public void Dispose()
    {
        foreach (UiFont? font in _fonts.Values)
        {
            font?.Dispose();
        }

        _fonts.Clear();
    }
}
