using RustyTales.Kernel.Modules;
using RustyTales.Sdk;

namespace RustyTales.Core.Modules;

/// <summary>
/// Checks that every loaded module declaring a <c>native</c> domain has it
/// baked into this build: a module's definitions read only under its domain.
/// </summary>
public static class NativeDomains
{
    /// <summary>Whether <paramref name="domains"/> holds the domain <paramref name="native"/> names.</summary>
    public static bool IsBaked(ModuleNative native, DomainRegistry domains)
    {
        return domains.Domains.Any(domain => domain.GetType().FullName == native.Domain);
    }

    /// <summary>A <c>native.not-baked</c> diagnostic for each module in <paramref name="modules"/> whose domain isn't registered.</summary>
    public static List<ModuleDiagnostic> Check(IEnumerable<LoadedModule> modules, DomainRegistry domains)
    {
        List<ModuleDiagnostic> problems = [];
        foreach (LoadedModule module in modules)
        {
            if (module.Manifest.Native is ModuleNative native && !IsBaked(native, domains))
            {
                problems.Add(new ModuleDiagnostic(
                    "native.not-baked",
                    $"Module '{module.Manifest.Id}' needs its native domain {native.Domain}, which isn't baked into this build of Tales. {HowToBake(module.Manifest)}",
                    module.Manifest.Id,
                    module.Manifest.ManifestPath,
                    "$.native.domain"));
            }
        }

        return problems;
    }

    private static string HowToBake(ModuleManifest manifest)
    {
        string? workspaceFile = manifest.Source is DirectoryModuleSource directory ? Workspace.FindManifest(directory.Directory) : null;
        string workspace = workspaceFile is null ? "<workspace>" : Path.GetDirectoryName(workspaceFile)!;
        return $"Baking is shelved and off unless asked for. To bake it, build Tales with the workspace that authors it: in {workspace} run `TALES_BAKE=1 node tales.mjs build` (Tales at the commit its tales.json records; `TALES_BAKE=1 node tales.mjs tales ...` runs this command baked), "
            + $"or in a Tales checkout run `dotnet build src/RustyTales.Cli -p:TalesWorkspaces={workspace}` for `tales` and `TALES_BAKE=1 TALES_WORKSPACES={workspace} rusty dev` for the Game. `tales schema native` explains baking.";
    }
}
