using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;
using RustyTales.Sdk.Presentation;

namespace RustyTales.Core.Modules;

/// <summary>Adapts a Core <see cref="RuleSet"/> and <see cref="ModuleSet"/> to <see cref="ISceneResources"/>.</summary>
public sealed class SceneResources(RuleSet rules, ModuleSet set) : ISceneResources
{
    private string? _modulesCacheKey;

    public RuleSet Rules => rules;

    public ModuleSet Set => set;

    public IDefinitionLookup Definitions => rules;

    public ModuleSource SourceOf(IDefinition definition) =>
        set.LoadOrder.First(loaded => loaded.Manifest.Id == definition.Module).Manifest.Source;

    public ModuleSource? TrySourceOfModule(string moduleId) =>
        set.LoadOrder.FirstOrDefault(loaded => loaded.Manifest.Id == moduleId)?.Manifest.Source;

    public (int Width, int Height) ImageSizeOf(IDefinition asset) =>
        rules.ImageSizes[(Definition)asset];

    public IDefinition? TryReference(IDefinition from, string localPath) =>
        rules.TryReference((Definition)from, localPath);

    public IDefinition? PictureStill(IDefinition asset) =>
        rules.PictureStill((Definition)asset);

    public string ModulesCacheKey =>
        _modulesCacheKey ??= string.Join('|', set.LoadOrder.Select(loaded => $"{loaded.Manifest.Id}={loaded.Manifest.Source.CacheKey}"));

    public static SceneResources Of(RuleSet rules, ModuleSet set) => new(rules, set);
}
