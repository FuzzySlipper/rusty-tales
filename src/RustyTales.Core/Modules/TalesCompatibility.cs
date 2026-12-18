using RustyTales.Kernel.Modules;

namespace RustyTales.Core.Modules;

/// <summary>
/// Checks that every loaded module declaring a minimum <c>tales</c> version in
/// <c>module.json</c> is supported by the running build of Rusty Tales.
/// </summary>
public static class TalesCompatibility
{
    /// <summary>
    /// Returns a <c>manifest.tales-version</c> diagnostic for each module whose
    /// declared minimum <c>tales</c> version is newer than <paramref name="currentTales"/>
    /// (defaulting to <see cref="TalesVersion.Current"/>).
    /// </summary>
    public static List<ModuleDiagnostic> Check(ModuleManifest root, IEnumerable<LoadedModule> modules, ModuleVersion? currentTales = null)
    {
        ModuleVersion running = currentTales ?? TalesVersion.Current;
        List<ModuleDiagnostic> problems = [];
        HashSet<string> checkedIds = new(StringComparer.Ordinal);

        void Inspect(ModuleManifest manifest)
        {
            if (!checkedIds.Add(manifest.Id))
            {
                return;
            }

            if (manifest.Tales is ModuleVersion required && !TalesVersion.IsSupported(required, running))
            {
                problems.Add(new ModuleDiagnostic(
                    "manifest.tales-version",
                    $"Module '{manifest.Id}' requires Rusty Tales {required} or newer, but this build is Rusty Tales {running}. Upgrade Rusty Tales to {required} ({TalesVersion.ReleaseTagFor(required)}) or newer.",
                    manifest.Id,
                    manifest.ManifestPath,
                    "$.tales"));
            }
        }

        Inspect(root);
        foreach (LoadedModule module in modules)
        {
            Inspect(module.Manifest);
        }

        return problems;
    }
}
