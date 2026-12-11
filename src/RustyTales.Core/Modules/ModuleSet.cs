using RustyTales.Core.Rules;
using RustyTales.Kernel.Modules;

namespace RustyTales.Core.Modules;

/// <summary>The result of loading a module and everything it requires.</summary>
public sealed class ModuleSet
{
    internal ModuleSet(
        ModuleManifest? root,
        IReadOnlyList<string> searched,
        IReadOnlyList<LoadedModule> loadOrder,
        RuleSet? rules,
        IReadOnlyList<ModuleDiagnostic> diagnostics)
    {
        Root = root;
        Searched = searched;
        LoadOrder = loadOrder;
        Rules = rules;
        Diagnostics = diagnostics;
    }

    /// <summary>The module that was asked for, when its manifest is valid.</summary>
    public ModuleManifest? Root { get; }

    /// <summary>Where requirements were looked for: search directories, or the bundles a product offered.</summary>
    public IReadOnlyList<string> Searched { get; }

    /// <summary>Resolved modules, each after everything it requires: the root after its requirements, then the added extensions after theirs.</summary>
    public IReadOnlyList<LoadedModule> LoadOrder { get; }

    /// <summary>IDs of the extensions added to the set though nothing in it requires them (a user's own class book), in the order given.</summary>
    public IReadOnlyList<string> Extensions { get; init; } = [];

    /// <summary>Patches applied to definitions while loading this module set, in load order.</summary>
    public IReadOnlyList<AppliedPatch> Patches { get; init; } = [];

    /// <summary>Every definition of the set, checked; null when earlier problems stopped the checks.</summary>
    public RuleSet? Rules { get; }

    public IReadOnlyList<ModuleDiagnostic> Diagnostics { get; }

    public bool IsValid => Diagnostics.Count == 0;

    /// <summary>This set with <paramref name="diagnostics"/> in place of its own, for a tool that checked more than loading does.</summary>
    public ModuleSet WithDiagnostics(IReadOnlyList<ModuleDiagnostic> diagnostics) =>
        new(Root, Searched, LoadOrder, Rules, diagnostics) { Extensions = Extensions, Patches = Patches };
}
