using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Modules;

namespace RustyTales.Sdk.Presentation;

/// <summary>
/// Read-only view over a loaded module set and rule set needed by <c>RustyTales.Presentation</c>
/// renderers without referencing <c>RustyTales.Core</c>: resolving module sources, checked image
/// dimensions, picture fallback stills, and referenced definitions.
/// </summary>
public interface ISceneResources
{
    /// <summary>Definition lookup for resolving cross-references (such as surface textures or vignette layers).</summary>
    IDefinitionLookup Definitions { get; }

    /// <summary>The module source that loaded <paramref name="definition"/>.</summary>
    ModuleSource SourceOf(IDefinition definition);

    /// <summary>The module source for loaded module <paramref name="moduleId"/>, or null if not loaded.</summary>
    ModuleSource? TrySourceOfModule(string moduleId) => null;

    /// <summary>Checked pixel dimensions of an image or sheet asset.</summary>
    (int Width, int Height) ImageSizeOf(IDefinition asset);

    /// <summary>Resolves an optional reference at <paramref name="localPath"/> in <paramref name="from"/>, or null.</summary>
    IDefinition? TryReference(IDefinition from, string localPath);

    /// <summary>The still image/sheet asset to display for a picture/video/vignette asset, or null.</summary>
    IDefinition? PictureStill(IDefinition asset);

    /// <summary>Cache key summarizing every loaded module's source revision.</summary>
    string ModulesCacheKey { get; }
}
