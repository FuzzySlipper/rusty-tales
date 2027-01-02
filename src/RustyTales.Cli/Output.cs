using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Tactics;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Authoring;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Kernel.Scripts;

namespace RustyTales.Cli;

/// <summary>Prints command results as text or, with --json, as one JSON object.</summary>
internal sealed class Output(TextWriter writer, string workingDirectory, bool json)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public bool Json => json;

    public void Line(string text = "")
    {
        writer.WriteLine(text);
    }

    public int UsageError(string message)
    {
        if (json)
        {
            WriteJson(new { ok = false, diagnostics = new[] { new { rule = "usage", message } } });
        }
        else
        {
            writer.WriteLine($"error[usage] {message}");
        }

        return TalesCli.Usage;
    }

    public int Created(string? directory, string id, ModuleKind kind, List<ModuleDiagnostic> diagnostics)
    {
        bool ok = directory is not null;
        if (json)
        {
            WriteJson(new
            {
                ok,
                module = ok ? new { id, kind = ModuleKinds.Name(kind), path = Display(directory!) } : null,
                diagnostics = diagnostics.Select(ToJson),
            });
        }
        else if (ok)
        {
            writer.WriteLine($"Created {ModuleKinds.Name(kind)} module '{id}' at {Display(directory!)}.");
            writer.WriteLine($"Check it with: tales module validate {Display(directory!)}");
        }
        else
        {
            WriteDiagnostics(diagnostics);
        }

        return ok ? TalesCli.Ok : TalesCli.Invalid;
    }

    public int WorkspaceCreated(Workspace? workspace, IReadOnlyList<ModuleDiagnostic> diagnostics, GenreKit? kit = null)
    {
        bool ok = workspace is not null && diagnostics.Count == 0;
        if (json)
        {
            WriteJson(new
            {
                ok,
                kit = kit?.Id,
                workspace = workspace is null ? null : new
                {
                    root = Display(workspace.RootDirectory),
                    manifest = Display(workspace.ManifestPath),
                    modules = workspace.ModulePaths.Select(path => Display(path.FullPath)),
                    authoring = workspace.Authoring is null ? null : new
                    {
                        modules = workspace.Authoring.ModulePaths.Select(path => Display(path.FullPath)),
                        staging = Display(workspace.Authoring.StagingDirectory),
                        exports = Display(workspace.Authoring.ExportsDirectory),
                    },
                },
                diagnostics = diagnostics.Select(ToJson),
            });
        }
        else if (ok)
        {
            string fromKit = kit is null ? "" : $" from genre kit '{kit.Id}' ({kit.Title})";
            writer.WriteLine($"Created authoring workspace{fromKit} at {Display(workspace!.RootDirectory)}.");
            writer.WriteLine($"  inspect it with: tales workspace inspect {Display(workspace.RootDirectory)}");
            if (kit is null)
            {
                writer.WriteLine($"  add runtime module paths to {Display(workspace.ManifestPath)} under authoring.modules.");
            }
            else
            {
                string campaignPath = Display(workspace.Authoring!.ModuleDirectories.Last());
                writer.WriteLine($"  scoped schema:   tales schema --module {campaignPath}");
                writer.WriteLine($"  build it with:   tales workspace build {Display(workspace.RootDirectory)}");
                writer.WriteLine($"  smoke test with: tales play --campaign {campaignPath} --modules {Display(workspace.ModuleDirectories[0])} --script {Display(Path.Combine(workspace.RootDirectory, "scripts/smoke.txt"))} --seed 1 --fail-on-refusal");
            }
        }
        else
        {
            WriteDiagnostics(diagnostics);
        }

        return ok ? TalesCli.Ok : TalesCli.Invalid;
    }

    public int WorkspacePaired(Workspace? workspace, TalesPairing? pairing, IReadOnlyList<ModuleDiagnostic> diagnostics)
    {
        bool ok = workspace is not null && pairing is not null && diagnostics.Count == 0;
        if (json)
        {
            WriteJson(new
            {
                ok,
                workspace = workspace is null ? null : Display(workspace.RootDirectory),
                tales = pairing is null ? null : new { repository = pairing.Repository, commit = pairing.Commit },
                driver = workspace is null ? null : Display(Path.Combine(workspace.RootDirectory, WorkspacePairing.DriverName)),
                diagnostics = diagnostics.Select(ToJson),
            });
        }
        else if (ok)
        {
            writer.WriteLine($"{Display(workspace!.ManifestPath)} now builds against Tales {pairing!.Commit} ({pairing.Repository}).");
            writer.WriteLine($"  {Display(Path.Combine(workspace.RootDirectory, WorkspacePairing.DriverName))} builds and runs it from the workspace:");
            writer.WriteLine("    node tales.mjs dev        the Game, serving the workspace's modules");
            writer.WriteLine("    node tales.mjs tales ...  the tales CLI at that commit");
            writer.WriteLine($"  Tales is fetched into {WorkspacePairing.CheckoutDirectory} (ignored by git); TALES_SOURCE=<checkout> uses one of yours instead.");
        }
        else
        {
            WriteDiagnostics(diagnostics);
        }

        return ok ? TalesCli.Ok : TalesCli.Invalid;
    }

    public int WorkspaceInspected(WorkspaceInspection? inspection, IReadOnlyList<ModuleDiagnostic> diagnostics)
    {
        bool ok = inspection is not null && diagnostics.Count == 0;
        if (json)
        {
            WriteJson(new
            {
                ok,
                workspace = inspection is null ? null : WorkspaceJson(inspection),
                diagnostics = diagnostics.Select(ToJson),
            });
        }
        else if (inspection is not null)
        {
            Workspace workspace = inspection.Workspace;
            writer.WriteLine($"Workspace: {Display(workspace.RootDirectory)}");
            writer.WriteLine($"Manifest: {Display(workspace.ManifestPath)}");
            writer.WriteLine("Module search directories:");
            foreach (WorkspacePath path in workspace.ModulePaths)
            {
                writer.WriteLine($"  {Display(path.FullPath)}");
            }

            if (workspace.Authoring is AuthoringWorkspace authoring)
            {
                writer.WriteLine("Authored runtime modules:");
                if (inspection.AuthoredModules.Count == 0)
                {
                    writer.WriteLine("  (none listed)");
                }

                foreach (WorkspaceModule module in inspection.AuthoredModules)
                {
                    string identity = module.Manifest is null
                        ? "(manifest unavailable)"
                        : $"{module.Manifest.Id} {module.Manifest.Version} ({ModuleKinds.Name(module.Manifest.Kind)})";
                    string native = module.Manifest?.Native is ModuleNative domain ? $"  native {domain.Domain}" : string.Empty;
                    writer.WriteLine($"  {identity}  {Display(module.Path)}{native}");
                }

                writer.WriteLine($"Staging: {Display(authoring.StagingDirectory)}");
                writer.WriteLine($"Exports: {Display(authoring.ExportsDirectory)}");
            }
            else
            {
                writer.WriteLine("Authoring: not configured (modules-only workspace).");
            }

            writer.WriteLine(workspace.Tales is TalesPairing tales
                ? $"Tales: {tales.Commit} ({tales.Repository}); `node tales.mjs dev` builds and runs on it."
                : workspace.TalesRelease is ModuleVersion release
                    ? $"Tales: release {release}; the installed `tales` command runs this workspace on it."
                    : "Tales: not pinned (a workspace records its Tales release with \"tales\": { \"version\" }, or a source pairing with `tales workspace pair`).");
            writer.WriteLine($"Documentation: {Display(Path.Combine(workspace.RootDirectory, "README.md"))} and {Display(Path.Combine(workspace.RootDirectory, "docs"))}.");

            writer.WriteLine("Editable roots:");
            foreach (WorkspaceDirectory directory in inspection.EditableDirectories)
            {
                writer.WriteLine($"  {directory.Name} {(directory.Exists ? "present" : "absent")}");
            }

            if (diagnostics.Count > 0)
            {
                WriteDiagnostics(diagnostics);
            }
        }
        else
        {
            WriteDiagnostics(diagnostics);
        }

        return ok ? TalesCli.Ok : TalesCli.Invalid;
    }

    public int WorkspacePacked(Workspace workspace, string directory, IReadOnlyList<string> containers, IReadOnlyList<string> dependencies, IReadOnlyList<string> notes)
    {
        if (json)
        {
            WriteJson(new
            {
                ok = notes.Count == 0,
                workspace = Display(workspace.RootDirectory),
                directory = Display(directory),
                list = Display(Path.Combine(directory, PageWorkspace.FileName)),
                containers,
                dependencies,
                notes,
            });
        }
        else
        {
            writer.WriteLine($"Packed {Display(workspace.RootDirectory)} for a browser page into {Display(directory)} ({containers.Count} containers, listed in {PageWorkspace.FileName}).");
            foreach (string container in containers)
            {
                writer.WriteLine($"  {container}");
            }

            foreach (string dependency in dependencies)
            {
                writer.WriteLine($"  {dependency} (required, from the workspace's module folders)");
            }

            foreach (string note in notes)
            {
                writer.WriteLine($"note: {note}");
            }

            writer.WriteLine("  In the page, talesWorkspace.reload('<that folder's URL>/') installs them and refreshes the module list.");
        }

        return notes.Count == 0 ? TalesCli.Ok : TalesCli.Invalid;
    }

    public int WorkspaceBuilt(WorkspaceBuildResult? result, IReadOnlyList<ModuleDiagnostic> diagnostics)
    {
        List<ModuleDiagnostic> allDiagnostics = [.. diagnostics];
        if (result is not null)
        {
            allDiagnostics.AddRange(result.Diagnostics);
        }

        bool ok = result is not null && result.IsValid && diagnostics.Count == 0;
        if (json)
        {
            WriteJson(new
            {
                ok,
                workspace = result is null ? null : WorkspaceJson(result.Workspace),
                modules = result?.Modules.Select(BuildModuleJson) ?? [],
                unresolvedDependencies = result?.UnresolvedDependencies.Select(DependencyJson) ?? [],
                diagnostics = allDiagnostics.Select(ToJson),
            });
        }
        else if (result is not null)
        {
            writer.WriteLine($"Workspace build {(ok ? "succeeded" : "failed")}: {Display(result.Workspace.RootDirectory)}");
            foreach (WorkspaceBuiltModule module in result.Modules)
            {
                writer.WriteLine($"  {module.Manifest.Id} {module.Manifest.Version} ({ModuleKinds.Name(module.Manifest.Kind)})");
                writer.WriteLine($"    source:  {Display(module.SourceDirectory)}");
                writer.WriteLine($"    staging: {Display(module.StagedDirectory)}");
                writer.WriteLine($"    included runtime files: {module.IncludedFiles.Count}");
                foreach (WorkspaceDependency dependency in module.Dependencies)
                {
                    writer.WriteLine($"    requires {dependency.Id} {dependency.Range} -> {dependency.ResolvedVersion}");
                }
            }

            WriteUnresolved(result.UnresolvedDependencies);
            if (allDiagnostics.Count > 0)
            {
                WriteDiagnostics(allDiagnostics);
            }
        }
        else
        {
            WriteDiagnostics(allDiagnostics);
        }

        return ok ? TalesCli.Ok : TalesCli.Invalid;
    }

    /// <param name="step">What the containers were packed for: "export" or "install".</param>
    public int WorkspaceExported(
        WorkspaceBuildResult? result,
        IReadOnlyList<WorkspaceExport> exports,
        IReadOnlyList<ModuleDiagnostic> diagnostics,
        string step = "export",
        WebExported? web = null)
    {
        List<ModuleDiagnostic> allDiagnostics = [.. diagnostics];
        if (result is not null)
        {
            allDiagnostics.AddRange(result.Diagnostics);
        }

        bool ok = result is not null && result.IsValid && diagnostics.Count == 0;
        if (json)
        {
            WriteJson(new
            {
                ok,
                workspace = result is null ? null : WorkspaceJson(result.Workspace),
                modules = result?.Modules.Select(BuildModuleJson) ?? [],
                exports = exports.Select(export => new
                {
                    id = export.Module.Id,
                    version = export.Module.Version.ToString(),
                    kind = ModuleKinds.Name(export.Module.Kind),
                    container = Display(export.Container),
                }),
                web = web is null ? null : new
                {
                    directory = Display(web.Directory),
                    page = Display(web.Page),
                    containers = web.Containers,
                    start = web.Start,
                },
                unresolvedDependencies = result?.UnresolvedDependencies.Select(DependencyJson) ?? [],
                diagnostics = allDiagnostics.Select(ToJson),
            });
        }
        else if (result is not null)
        {
            writer.WriteLine($"Workspace {step} {(ok ? "succeeded" : "failed")}: {Display(result.Workspace.RootDirectory)}");
            foreach (WorkspaceExport export in exports)
            {
                writer.WriteLine($"  {export.Module.Id} {export.Module.Version} ({ModuleKinds.Name(export.Module.Kind)}) -> {Display(export.Container)}");
            }

            if (web is not null)
            {
                string opens = web.Start is null ? "on its list of campaigns" : $"on {web.Start}";
                writer.WriteLine($"Browser page: {Display(web.Directory)} (from {Display(web.Page)}), with {string.Join(", ", web.Containers)} in modules/; it opens {opens}. Serve the folder from any static web server and open it in a Chromium-family browser with WebGPU.");
            }

            WriteUnresolved(result.UnresolvedDependencies);
            if (allDiagnostics.Count > 0)
            {
                WriteDiagnostics(allDiagnostics);
            }
        }
        else
        {
            WriteDiagnostics(allDiagnostics);
        }

        return ok ? TalesCli.Ok : TalesCli.Invalid;
    }

    public int Validated(ModuleSet set)
    {
        if (json)
        {
            WriteJson(new
            {
                ok = set.IsValid,
                module = set.Root is null ? null : ModuleJson(set.Root),
                modules = set.LoadOrder.Select(loaded => $"{loaded.Manifest.Id}@{loaded.Manifest.Version}"),
                patches = set.Patches.Select(patch => new
                {
                    id = patch.PatchId,
                    module = patch.Module,
                    file = Display(patch.File),
                    jsonPath = patch.RootPath,
                    targetType = patch.TargetType,
                    target = patch.TargetId,
                    fields = patch.Fields,
                }),
                diagnostics = set.Diagnostics.Select(ToJson),
            });
        }
        else if (set.IsValid)
        {
            ModuleManifest root = set.Root!;
            int others = set.LoadOrder.Count - 1;
            string with = others == 0 ? "" : $" with {others} required module{(others == 1 ? "" : "s")}";
            writer.WriteLine($"ok: {root.Id} {root.Version} ({ModuleKinds.Name(root.Kind)}){with} is valid.");
            if (set.Patches.Count > 0)
            {
                writer.WriteLine($"patches applied ({set.Patches.Count}):");
                foreach (AppliedPatch patch in set.Patches)
                {
                    writer.WriteLine($"  {patch.PatchId} -> {patch.TargetType} {patch.TargetId} ({string.Join(", ", patch.Fields)})");
                }
            }
        }
        else
        {
            WriteDiagnostics(set.Diagnostics);
        }

        return set.IsValid ? TalesCli.Ok : TalesCli.Invalid;
    }

    public int Packed(ModuleManifest module, string container, string? identity)
    {
        if (json)
        {
            WriteJson(new { ok = true, module = ModuleJson(module), container = Display(container), identity });
        }
        else
        {
            writer.WriteLine($"ok: packed {module.Id} {module.Version} ({ModuleKinds.Name(module.Kind)}) into {Display(container)}.");
            if (identity is not null)
            {
                writer.WriteLine($"  identity {identity}");
            }
        }

        return TalesCli.Ok;
    }

    /// <param name="files">Release files written locally, when not published.</param>
    /// <param name="url">The published GitHub release, when there is one.</param>
    public int Released(ReleasedModule module, IReadOnlyList<string> files, string? url)
    {
        if (json)
        {
            WriteJson(new { ok = true, id = module.Id, version = module.Version.ToString(), identity = module.Identity, sha256 = module.Sha256, files = files.Select(Display), url });
        }
        else
        {
            writer.WriteLine(url is not null
                ? $"ok: released {module.Id} {module.Version} at {url}"
                : $"ok: wrote the {module.Id} {module.Version} release files:");
            foreach (string file in files)
            {
                writer.WriteLine($"  {Display(file)}");
            }

            writer.WriteLine($"  identity {module.Identity}");
            writer.WriteLine($"  sha256 {module.Sha256}");
        }

        return TalesCli.Ok;
    }

    public int Updates(IReadOnlyList<ModuleUpdate> updates, IReadOnlyList<FetchedModule> installed, IReadOnlyList<string> problems, string library)
    {
        if (json)
        {
            WriteJson(new
            {
                ok = problems.Count == 0,
                updates = updates.Select(update => new { id = update.Id, installed = update.Installed.ToString(), available = update.Available.ToString(), from = update.From.Text }),
                installed = installed.Select(fetched => new { id = fetched.Module.Id, version = fetched.Module.Version.ToString(), container = Display(fetched.Container) }),
                problems,
            });
        }
        else
        {
            foreach (ModuleUpdate update in updates)
            {
                writer.WriteLine($"{update.Id}: {update.Installed} installed, {update.Available} available from {update.From}");
            }

            foreach (FetchedModule fetched in installed)
            {
                writer.WriteLine($"installed {fetched.Module.Id} {fetched.Module.Version} beside the earlier version(s)");
            }

            foreach (string problem in problems)
            {
                writer.WriteLine($"error: {problem}");
            }

            if (updates.Count == 0 && problems.Count == 0)
            {
                writer.WriteLine($"ok: every fetched module in {Display(library)} is up to date.");
            }
        }

        return problems.Count == 0 ? TalesCli.Ok : TalesCli.Invalid;
    }

    public int Removed(string id, ModuleVersion version, string container)
    {
        if (json)
        {
            WriteJson(new { ok = true, id, version = version.ToString(), container = Display(container) });
        }
        else
        {
            writer.WriteLine($"ok: removed {id} {version} ({Display(container)}). A save made with it now names it as missing when loaded.");
        }

        return TalesCli.Ok;
    }

    public int Fetched(FetchResult result, string library)
    {
        if (json)
        {
            WriteJson(new
            {
                ok = result.Succeeded,
                library = Display(library),
                installed = result.Installed.Select(fetched => new
                {
                    id = fetched.Module.Id,
                    version = fetched.Module.Version.ToString(),
                    kind = ModuleKinds.Name(fetched.Module.Kind),
                    title = fetched.Module.Title,
                    provenance = fetched.Module.Provenance,
                    from = fetched.From.Text,
                    container = Display(fetched.Container),
                }),
                present = result.Present,
                problems = result.Problems,
            });
        }
        else
        {
            foreach (FetchedModule fetched in result.Installed)
            {
                writer.WriteLine($"installed {fetched.Module.Id} {fetched.Module.Version} ({ModuleKinds.Name(fetched.Module.Kind)}) from {fetched.From}");
                writer.WriteLine($"  {fetched.Module.Title}: {fetched.Module.Provenance}");
            }

            foreach (string present in result.Present)
            {
                writer.WriteLine($"already here: {present}");
            }

            foreach (string problem in result.Problems)
            {
                writer.WriteLine($"error: {problem}");
            }

            writer.WriteLine(result.Succeeded
                ? $"ok: {result.Installed.Count} module(s) installed into {Display(library)}."
                : $"{result.Problems.Count} problem(s); {result.Installed.Count} module(s) installed into {Display(library)}.");
        }

        return result.Succeeded ? TalesCli.Ok : TalesCli.Invalid;
    }

    public int Dependencies(ModuleSet set)
    {
        if (json)
        {
            WriteJson(new
            {
                ok = set.IsValid,
                searchDirectories = set.Searched.Select(Display),
                loadOrder = set.LoadOrder.Select(loaded => new
                {
                    id = loaded.Manifest.Id,
                    version = loaded.Manifest.Version.ToString(),
                    kind = ModuleKinds.Name(loaded.Manifest.Kind),
                    path = Display(loaded.Manifest.Source.Location),
                    requires = loaded.Requires.Select(requirement => new
                    {
                        id = requirement.Id,
                        range = requirement.Range.Text,
                        version = requirement.Version.ToString(),
                    }),
                }),
                diagnostics = set.Diagnostics.Select(ToJson),
            });
            return set.IsValid ? TalesCli.Ok : TalesCli.Invalid;
        }

        if (set.LoadOrder.Count > 0)
        {
            writer.WriteLine("Load order (each module after what it requires):");
            int number = 1;
            foreach (LoadedModule loaded in set.LoadOrder)
            {
                ModuleManifest manifest = loaded.Manifest;
                writer.WriteLine($"  {number}. {manifest.Id} {manifest.Version} ({ModuleKinds.Name(manifest.Kind)})  {Display(manifest.Source.Location)}");
                foreach (ResolvedRequirement requirement in loaded.Requires)
                {
                    writer.WriteLine($"       requires {requirement.Id} {requirement.Range} -> {requirement.Version}");
                }

                number++;
            }

            string directories = set.Searched.Count == 0 ? "(none)" : string.Join(", ", set.Searched.Select(Display));
            writer.WriteLine($"Search directories: {directories}");
        }

        if (!set.IsValid)
        {
            WriteDiagnostics(set.Diagnostics);
        }

        return set.IsValid ? TalesCli.Ok : TalesCli.Invalid;
    }

    /// <summary>Warnings from loading a save: printed before the transcript, or listed in its JSON as <c>warnings</c>.</summary>
    public List<ModuleDiagnostic> LoadWarnings { get; } = [];

    public void WriteDiagnostics(IReadOnlyList<ModuleDiagnostic> diagnostics, string level = "error")
    {
        foreach (ModuleDiagnostic diagnostic in diagnostics)
        {
            List<string> where = [];
            if (diagnostic.Module is not null)
            {
                where.Add(diagnostic.Module);
            }

            if (diagnostic.File is not null)
            {
                where.Add(Display(diagnostic.File));
            }

            if (diagnostic.JsonPath is not null)
            {
                where.Add(diagnostic.JsonPath);
            }

            writer.WriteLine($"{level}[{diagnostic.Rule}] {string.Join(" ", where)}");
            writer.WriteLine($"  {diagnostic.Message}");
        }

        int count = diagnostics.Count;
        writer.WriteLine($"{count} {level}{(count == 1 ? "" : "s")}.");
    }

    private object ModuleJson(ModuleManifest manifest)
    {
        return new
        {
            id = manifest.Id,
            version = manifest.Version.ToString(),
            kind = ModuleKinds.Name(manifest.Kind),
            title = manifest.Title,
            path = Display(manifest.Source.Location),
        };
    }

    private object WorkspaceJson(WorkspaceInspection inspection)
    {
        Workspace workspace = inspection.Workspace;
        return new
        {
            root = Display(workspace.RootDirectory),
            manifest = Display(workspace.ManifestPath),
            modules = workspace.ModulePaths.Select(path => new { entry = path.Entry, path = Display(path.FullPath), jsonPath = path.JsonPath }),
            searchDirectories = workspace.ModuleDirectories.Select(Display),
            authoring = workspace.Authoring is AuthoringWorkspace authoring
                ? new
                {
                    modules = inspection.AuthoredModules.Select(module => new
                    {
                        entry = module.Entry,
                        path = Display(module.Path),
                        id = module.Id,
                        kind = module.Kind,
                        version = module.Version,
                        native = module.Manifest?.Native?.Domain,
                    }),
                    modulePaths = authoring.ModulePaths.Select(path => new { entry = path.Entry, path = Display(path.FullPath), jsonPath = path.JsonPath }),
                    staging = Display(authoring.StagingDirectory),
                    exports = Display(authoring.ExportsDirectory),
                }
                : null,
            tales = workspace.Tales is TalesPairing tales ? new { repository = tales.Repository, commit = tales.Commit } : null,
            talesRelease = workspace.TalesRelease?.ToString(),
            editable = inspection.EditableDirectories.Select(directory => new { name = directory.Name, path = Display(directory.Path), exists = directory.Exists }),
            documentation = new[]
            {
                new { name = "README.md", path = Display(Path.Combine(workspace.RootDirectory, "README.md")), exists = File.Exists(Path.Combine(workspace.RootDirectory, "README.md")) },
                new { name = "docs", path = Display(Path.Combine(workspace.RootDirectory, "docs")), exists = Directory.Exists(Path.Combine(workspace.RootDirectory, "docs")) },
            },
        };
    }

    private object WorkspaceJson(Workspace workspace)
    {
        return new
        {
            root = Display(workspace.RootDirectory),
            manifest = Display(workspace.ManifestPath),
            searchDirectories = workspace.ModuleDirectories.Select(Display),
            authoring = workspace.Authoring is AuthoringWorkspace authoring
                ? new
                {
                    modules = authoring.ModulePaths.Select(path => new { entry = path.Entry, path = Display(path.FullPath), jsonPath = path.JsonPath }),
                    staging = Display(authoring.StagingDirectory),
                    exports = Display(authoring.ExportsDirectory),
                }
                : null,
        };
    }

    private object BuildModuleJson(WorkspaceBuiltModule module)
    {
        return new
        {
            id = module.Manifest.Id,
            version = module.Manifest.Version.ToString(),
            kind = ModuleKinds.Name(module.Manifest.Kind),
            source = Display(module.SourceDirectory),
            staging = Display(module.StagedDirectory),
            includedFiles = module.IncludedFiles,
            requires = module.Dependencies.Select(DependencyJson),
        };
    }

    private static object DependencyJson(WorkspaceDependency dependency)
    {
        return new
        {
            module = dependency.RequiredBy,
            id = dependency.Id,
            range = dependency.Range,
            resolvedVersion = dependency.ResolvedVersion,
            rule = dependency.Rule,
            jsonPath = dependency.JsonPath,
            message = dependency.Message,
        };
    }

    private void WriteUnresolved(IReadOnlyList<WorkspaceDependency> dependencies)
    {
        if (dependencies.Count == 0)
        {
            return;
        }

        writer.WriteLine("Unresolved module dependencies:");
        foreach (WorkspaceDependency dependency in dependencies)
        {
            writer.WriteLine($"  {dependency.RequiredBy} requires {dependency.Id ?? "(unknown)"} {dependency.Range ?? "(unknown range)"}");
            writer.WriteLine($"    {dependency.Message}");
        }
    }

    public object ToJson(ModuleDiagnostic diagnostic)
    {
        return new
        {
            rule = diagnostic.Rule,
            module = diagnostic.Module,
            file = diagnostic.File is null ? null : Display(diagnostic.File),
            jsonPath = diagnostic.JsonPath,
            message = diagnostic.Message,
        };
    }

    private string Display(string path)
    {
        string relative = Path.GetRelativePath(workingDirectory, path);
        return relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative) ? path : relative;
    }

    /// <summary>Reports a module set that failed to load.</summary>
    public int ModuleErrors(ModuleSet set)
    {
        if (json)
        {
            WriteJson(new { ok = false, diagnostics = set.Diagnostics.Select(ToJson) });
        }
        else
        {
            WriteDiagnostics(set.Diagnostics);
        }

        return TalesCli.Invalid;
    }

    /// <summary>An expression given on the command line that doesn't parse or type-check.</summary>
    public int ExpressionError(string text, ExpressionException exception)
    {
        if (json)
        {
            WriteJson(new { ok = false, diagnostics = new[] { new { rule = "expression", message = exception.Message, expression = text, column = exception.Column } } });
        }
        else
        {
            writer.WriteLine($"error[expression] column {exception.Column}");
            writer.WriteLine($"  {text}");
            writer.WriteLine($"  {new string(' ', Math.Max(0, exception.Column - 1))}^");
            writer.WriteLine($"  {exception.Message}");
        }

        return TalesCli.Usage;
    }

    public int EvaluationError(string what, ExpressionException exception, ulong seed, IReadOnlyList<DiceRoll> rolls)
    {
        if (json)
        {
            WriteJson(new { ok = false, seed, rolls = rolls.Select(RollJson), diagnostics = new[] { new { rule = "evaluate", message = exception.Message, expression = what } } });
        }
        else
        {
            writer.WriteLine($"error[evaluate] {what}");
            writer.WriteLine($"  {exception.Message}");
        }

        return TalesCli.Invalid;
    }

    public void Evaluated(string text, Value value, ulong seed, IReadOnlyList<DiceRoll> rolls)
    {
        if (json)
        {
            WriteJson(new { ok = true, expression = text, type = ExprTypes.Name(value.Type), value = ValueJson(value), seed, rolls = rolls.Select(RollJson) });
            return;
        }

        writer.WriteLine($"{text} = {value} ({ExprTypes.Name(value.Type)})");
        WriteRolls(seed, rolls);
    }

    public void Checked(Definition check, CheckResult result, ulong seed, IReadOnlyList<DiceRoll> rolls)
    {
        string comparison = check.Json.GetProperty("succeeds").GetString()!;
        if (json)
        {
            WriteJson(new
            {
                ok = true,
                check = check.QualifiedId,
                roll = result.Roll,
                bonus = result.Bonus,
                modifier = result.Modifier,
                total = result.Total,
                target = result.Target,
                margin = result.Margin,
                succeeds = comparison,
                tier = result.Tier,
                seed,
                rolls = rolls.Select(RollJson),
            });
            return;
        }

        string bonus = result.Bonus == 0 ? "" : $" {(result.Bonus > 0 ? "+" : "-")} {Math.Abs(result.Bonus)}";
        string modifier = result.Modifier == 0 ? "" : $" {(result.Modifier > 0 ? "+" : "-")} modifier {Math.Abs(result.Modifier)}";
        string total = bonus.Length + modifier.Length == 0 ? "" : $" = {result.Total}";
        string needs = comparison == "at-least" ? $"{result.Target} or more" : $"{result.Target} or less";
        writer.WriteLine($"{check.QualifiedId} ({check.Name}): roll {result.Roll}{bonus}{modifier}{total}, needs {needs}: {result.Tier} (margin {result.Margin})");
        WriteRolls(seed, rolls);
    }

    public void DefinitionList(RuleSet rules, IReadOnlyList<Definition> definitions, bool includeStats, IReadOnlyList<LoadedModule>? modules = null)
    {
        List<ModuleManifest> exportModules = modules?
            .Select(loaded => loaded.Manifest)
            .Where(manifest => manifest.Scripts is not null && !manifest.Scripts.ExportsOrEmpty.IsEmpty)
            .ToList() ?? [];
        List<ModuleManifest> behaviorModules = modules?
            .Select(loaded => loaded.Manifest)
            .Where(manifest => manifest.Scripts?.BehaviorsOrEmpty.Count > 0)
            .ToList() ?? [];

        List<ModuleManifest> simulationModules = modules?
            .Select(loaded => loaded.Manifest)
            .Where(manifest => manifest.Scripts?.SimulationsOrEmpty.Count > 0)
            .ToList() ?? [];

        if (json)
        {
            WriteJson(new
            {
                ok = true,
                definitions = definitions.Select(definition => new { id = definition.QualifiedId, type = definition.Type.Name, name = definition.Name, file = Display(definition.File) }),
                stats = includeStats
                    ? rules.Stats.Values.OrderBy(stat => stat.Id, StringComparer.Ordinal).Select(stat => new { id = stat.Id, kind = stat.Definition.Type.Name, type = ExprTypes.Name(stat.Type) })
                    : null,
                exports = exportModules.Count > 0 ? exportModules.Select(ModuleExportsJson) : null,
                behaviors = behaviorModules.Count > 0 ? behaviorModules.SelectMany(ModuleBehaviorsJson) : null,
                simulations = simulationModules.Count > 0 ? simulationModules.SelectMany(ModuleSimulationsJson) : null,
            });
            return;
        }

        foreach (IGrouping<string, Definition> group in definitions.GroupBy(definition => definition.Type.Name))
        {
            writer.WriteLine($"{group.Key} ({group.Count()}):");
            foreach (Definition definition in group)
            {
                writer.WriteLine($"  {definition.QualifiedId,-32} {Display(definition.File)}");
            }
        }

        if (includeStats && rules.Stats.Count > 0)
        {
            writer.WriteLine("stats (read as self.<id> or target.<id>; built in: level, class, race):");
            foreach (Stat stat in rules.Stats.Values.OrderBy(stat => stat.Id, StringComparer.Ordinal))
            {
                writer.WriteLine($"  {stat.Id,-16} {stat.Definition.Type.Name,-10} {ExprTypes.Name(stat.Type)}");
            }
        }

        if (exportModules.Count > 0)
        {
            WriteScriptExportsText(exportModules);
        }

        if (behaviorModules.Count > 0)
        {
            WriteScriptBehaviorsText(behaviorModules);
        }

        if (simulationModules.Count > 0)
        {
            WriteScriptSimulationsText(simulationModules);
        }
    }

    /// <summary>Prints the simulations loaded modules declare in <c>scripts.simulations</c>, from module.json alone.</summary>
    public void ScriptSimulations(IReadOnlyList<LoadedModule> modules)
    {
        List<ModuleManifest> declaring = modules
            .Select(loaded => loaded.Manifest)
            .Where(manifest => manifest.Scripts?.SimulationsOrEmpty.Count > 0)
            .ToList();
        if (json)
        {
            WriteJson(new { ok = true, simulations = declaring.SelectMany(ModuleSimulationsJson) });
        }
        else if (declaring.Count == 0)
        {
            writer.WriteLine("No loaded module declares scripts.simulations.");
        }
        else
        {
            WriteScriptSimulationsText(declaring);
        }
    }

    private void WriteScriptSimulationsText(IReadOnlyList<ModuleManifest> declaring)
    {
        writer.WriteLine("simulations (declared in module.json; start a group with start_group, and run them alone with `tales sim world`):");
        foreach (ModuleManifest manifest in declaring)
        {
            foreach (ScriptSimulation simulation in manifest.Scripts!.SimulationsOrEmpty)
            {
                writer.WriteLine($"  {manifest.Id}:{simulation.Name}{(string.IsNullOrWhiteSpace(simulation.Description) ? "" : $"  — {simulation.Description}")}");
                writer.WriteLine($"    state:   {simulation.State.ToTypeScript()}");
                writer.WriteLine($"    message: {simulation.Message?.ToTypeScript() ?? "none"}");
            }
        }
    }

    private static IEnumerable<object> ModuleSimulationsJson(ModuleManifest manifest)
    {
        return manifest.Scripts!.SimulationsOrEmpty.Select(simulation => (object)new
        {
            id = $"{manifest.Id}:{simulation.Name}",
            description = simulation.Description,
            state = simulation.State.ToSchemaJson(),
            state_ts = simulation.State.ToTypeScript(),
            message = simulation.Message?.ToSchemaJson(),
            message_ts = simulation.Message?.ToTypeScript(),
        });
    }

    /// <summary>Prints the behaviors loaded modules declare in <c>scripts.behaviors</c>, with config, state and an attachment example, from module.json alone (a packed module without TypeScript still shows them).</summary>
    public void ScriptBehaviors(IReadOnlyList<LoadedModule> modules)
    {
        List<ModuleManifest> behaviorModules = modules
            .Select(loaded => loaded.Manifest)
            .Where(manifest => manifest.Scripts?.BehaviorsOrEmpty.Count > 0)
            .ToList();
        if (json)
        {
            WriteJson(new
            {
                ok = true,
                behaviors = behaviorModules.SelectMany(ModuleBehaviorsJson),
            });
            return;
        }

        if (behaviorModules.Count == 0)
        {
            writer.WriteLine("No loaded module declares scripts.behaviors.");
            return;
        }

        WriteScriptBehaviorsText(behaviorModules);
    }

    private void WriteScriptBehaviorsText(IReadOnlyList<ModuleManifest> behaviorModules)
    {
        writer.WriteLine("behaviors (declared in module.json; attach in area.objects[].behaviors or spawn_object's behaviors):");
        foreach (ModuleManifest manifest in behaviorModules)
        {
            writer.WriteLine($"  {manifest.Id} {manifest.Version}:");
            foreach (ScriptBehavior behavior in manifest.Scripts!.BehaviorsOrEmpty)
            {
                string desc = string.IsNullOrWhiteSpace(behavior.Description) ? "" : $"  — {behavior.Description}";
                writer.WriteLine($"    {manifest.Id}:{behavior.Name} (owners: {string.Join(", ", behavior.Owners)}){desc}");
                writer.WriteLine($"      config: {behavior.Config.ToTypeScript(optionalNullableFields: true)}");
                if (behavior.State.Count > 0)
                {
                    writer.WriteLine($"      state:  {{ {string.Join(", ", behavior.State.Select(field => $"{field.Name}: {field.Type.ToTypeScript()} = {ScriptSchema.FormatValue(field.Default)}"))} }}");
                }

                writer.WriteLine($"      attach: {behavior.AttachmentExample(manifest.Id)}");
            }
        }
    }

    private static IEnumerable<object> ModuleBehaviorsJson(ModuleManifest manifest)
    {
        return manifest.Scripts!.BehaviorsOrEmpty.Select(behavior => (object)new
        {
            module = manifest.Id,
            version = manifest.Version.ToString(),
            name = behavior.Name,
            qualified = $"{manifest.Id}:{behavior.Name}",
            description = behavior.Description,
            owners = behavior.Owners,
            config = behavior.Config.ToSchemaJson(),
            config_ts = behavior.Config.ToTypeScript(optionalNullableFields: true),
            state = behavior.State.Select(field => new
            {
                name = field.Name,
                type = field.Type.ToSchemaJson(),
                type_ts = field.Type.ToTypeScript(),
                @default = ScriptSchema.ToJsonNode(field.Default),
            }),
            example = behavior.AttachmentExample(manifest.Id),
        });
    }

    /// <summary>Prints the declared <c>scripts.exports</c> contracts (queries, actions, events) for loaded modules, including packed <c>.rpak</c> modules with zero <c>.ts</c> sources.</summary>
    public void ScriptExports(IReadOnlyList<LoadedModule> modules)
    {
        List<ModuleManifest> exportModules = modules
            .Select(loaded => loaded.Manifest)
            .Where(manifest => manifest.Scripts is not null && !manifest.Scripts.ExportsOrEmpty.IsEmpty)
            .ToList();
        if (json)
        {
            WriteJson(new
            {
                ok = true,
                exports = exportModules.Select(ModuleExportsJson),
            });
            return;
        }

        if (exportModules.Count == 0)
        {
            writer.WriteLine("No loaded module declares scripts.exports.");
            return;
        }

        WriteScriptExportsText(exportModules);
    }

    private void WriteScriptExportsText(IReadOnlyList<ModuleManifest> exportModules)
    {
        writer.WriteLine("script exports (queries, actions and events declared in module.json):");
        foreach (ModuleManifest manifest in exportModules)
        {
            ModuleScriptExports exports = manifest.Scripts!.ExportsOrEmpty;
            writer.WriteLine($"  {manifest.Id} {manifest.Version}:");
            foreach (ScriptExportQuery q in exports.Queries)
            {
                string desc = string.IsNullOrWhiteSpace(q.Description) ? "" : $"  — {q.Description}";
                writer.WriteLine($"    query  {manifest.Id}:{q.Name}({q.Params.ToTypeScript(optionalNullableFields: true)}) => {q.Returns.ToTypeScript()}{desc}");
            }

            foreach (ScriptExportAction a in exports.Actions)
            {
                string desc = string.IsNullOrWhiteSpace(a.Description) ? "" : $"  — {a.Description}";
                writer.WriteLine($"    action {manifest.Id}:{a.Name}({a.Params.ToTypeScript(optionalNullableFields: true)}) => string | void{desc}");
            }

            foreach (ScriptExportEvent ev in exports.Events)
            {
                string desc = string.IsNullOrWhiteSpace(ev.Description) ? "" : $"  — {ev.Description}";
                writer.WriteLine($"    event  {manifest.Id}:{ev.Name} {ev.Payload.ToTypeScript()}{desc}");
            }
        }
    }

    private static object ModuleExportsJson(ModuleManifest manifest)
    {
        ModuleScriptExports exports = manifest.Scripts!.ExportsOrEmpty;
        return new
        {
            module = manifest.Id,
            version = manifest.Version.ToString(),
            queries = exports.Queries.Select(q => new
            {
                name = q.Name,
                qualified = $"{manifest.Id}:{q.Name}",
                description = q.Description,
                @params = q.Params.ToSchemaJson(),
                params_ts = q.Params.ToTypeScript(optionalNullableFields: true),
                returns = q.Returns.ToSchemaJson(),
                returns_ts = q.Returns.ToTypeScript(),
            }),
            actions = exports.Actions.Select(a => new
            {
                name = a.Name,
                qualified = $"{manifest.Id}:{a.Name}",
                description = a.Description,
                @params = a.Params.ToSchemaJson(),
                params_ts = a.Params.ToTypeScript(optionalNullableFields: true),
            }),
            events = exports.Events.Select(ev => new
            {
                name = ev.Name,
                qualified = $"{manifest.Id}:{ev.Name}",
                description = ev.Description,
                payload = ev.Payload.ToSchemaJson(),
                payload_ts = ev.Payload.ToTypeScript(),
            }),
        };
    }

    public void Definitions(RuleSet rules, IReadOnlyList<Definition> definitions)
    {
        if (json)
        {
            WriteJson(new
            {
                ok = true,
                definitions = definitions.Select(definition => new
                {
                    id = definition.QualifiedId,
                    type = definition.Type.Name,
                    file = Display(definition.File),
                    definition = definition.Json,
                    expressions = InspectCommand.Expressions(rules, definition).Select(entry => new { path = entry.Path, expression = entry.Text, type = entry.Type }),
                    image = rules.ImageSizes.TryGetValue(definition, out (int Width, int Height) size) ? new { width = size.Width, height = size.Height } : null,
                }),
            });
            return;
        }

        foreach (Definition definition in definitions)
        {
            writer.WriteLine($"{definition.QualifiedId} ({definition.Type.Name})  {Display(definition.File)}");
            writer.WriteLine(JsonSerializer.Serialize(definition.Json, JsonOptions));
            if (rules.ImageSizes.TryGetValue(definition, out (int Width, int Height) image))
            {
                writer.WriteLine($"Image: {image.Width} x {image.Height} RGBA PNG");
            }

            List<(string Path, string Text, string Type)> expressions = InspectCommand.Expressions(rules, definition).ToList();
            if (expressions.Count > 0)
            {
                writer.WriteLine("Expression types:");
                foreach ((string path, string text, string type) in expressions)
                {
                    writer.WriteLine($"  {path}: {text}  -> {type}");
                }
            }

            writer.WriteLine();
        }
    }

    /// <summary>
    /// Shows authored behavior decisions structurally. This reads expressions
    /// and source locations only; evaluating a policy against a combat snapshot
    /// belongs to Core's live trace and is exposed by play/sim when available.
    /// </summary>
    public void BehaviorDiagnostics(RuleSet rules, IReadOnlyList<Definition> definitions)
    {
        IReadOnlyList<Definition> behaviors = definitions.Where(definition => definition.Type == DefinitionTypes.CombatBehavior).ToList();
        if (json)
        {
            WriteJson(new
            {
                ok = true,
                mode = "authored",
                sideEffectFree = true,
                definitions = behaviors.Select(BehaviorJson),
            });
            return;
        }

        if (behaviors.Count == 0)
        {
            writer.WriteLine("No combat-behavior definitions were selected.");
            return;
        }

        writer.WriteLine("Authored combat behavior diagnostics (source only; no combat state or dice):");
        foreach (Definition behavior in behaviors)
        {
            writer.WriteLine($"{behavior.QualifiedId}  {Display(behavior.File)}");
            string name = StringProperty(behavior.Json, "name") ?? behavior.Name;
            string defaultFallback = StringProperty(behavior.Json, "fallback") ?? "end-turn";
            writer.WriteLine($"  name {name}; fallback {defaultFallback}");
            if (!behavior.Json.TryGetProperty("rules", out JsonElement rulesElement) || rulesElement.ValueKind != JsonValueKind.Array)
            {
                writer.WriteLine("  rules: none");
                continue;
            }

            int index = 0;
            foreach (JsonElement rule in rulesElement.EnumerateArray())
            {
                string path = $"$.rules[{index}]";
                string when = ExpressionProperty(rule, "when") ?? "(always)";
                string score = ExpressionProperty(rule, "score") ?? ExpressionProperty(rule, "priority") ?? "(none)";
                string commitment = StringProperty(rule, "commit") ?? "step";
                string fallback = StringProperty(rule, "fallback") ?? "end_turn";
                writer.WriteLine($"  {path} guard {when}; score {score}; commit {commitment}; fallback {fallback}");
                if (rule.TryGetProperty("steps", out JsonElement steps) && steps.ValueKind == JsonValueKind.Array)
                {
                    int stepIndex = 0;
                    foreach (JsonElement step in steps.EnumerateArray())
                    {
                        string action = StepProperty(step, "action") ?? StepProperty(step, "spell") ?? StepProperty(step, "name") ?? "(movement/fallback)";
                        string target = StringProperty(step, "target") ?? "(default)";
                        writer.WriteLine($"    {path}.steps[{stepIndex}] action {action}; target {target}");
                        stepIndex++;
                    }
                }

                index++;
            }
        }
    }

    private object BehaviorJson(Definition definition)
    {
        List<object> rules = [];
        if (definition.Json.TryGetProperty("rules", out JsonElement rulesElement) && rulesElement.ValueKind == JsonValueKind.Array)
        {
            int index = 0;
            foreach (JsonElement rule in rulesElement.EnumerateArray())
            {
                List<object> steps = [];
                if (rule.TryGetProperty("steps", out JsonElement stepElement) && stepElement.ValueKind == JsonValueKind.Array)
                {
                    int stepIndex = 0;
                    foreach (JsonElement step in stepElement.EnumerateArray())
                    {
                        steps.Add(new
                        {
                            source = new { module = definition.Module, file = Display(definition.File), jsonPath = $"$.rules[{index}].steps[{stepIndex}]" },
                            action = StepProperty(step, "action"),
                            spell = StepProperty(step, "spell"),
                            name = StepProperty(step, "name"),
                            target = StringProperty(step, "target"),
                            targetScore = ExpressionProperty(step, "target_score"),
                            destination = step.TryGetProperty("destination", out JsonElement destination) ? destination : (JsonElement?)null,
                        });
                        stepIndex++;
                    }
                }

                rules.Add(new
                {
                    source = new { module = definition.Module, file = Display(definition.File), jsonPath = $"$.rules[{index}]" },
                    guard = ExpressionProperty(rule, "when"),
                    priority = ExpressionProperty(rule, "priority"),
                    score = ExpressionProperty(rule, "score"),
                    commitment = StringProperty(rule, "commit"),
                    fallback = StringProperty(rule, "fallback"),
                    steps,
                });
                index++;
            }
        }

        return new
        {
            id = definition.QualifiedId,
            type = definition.Type.Name,
            name = StringProperty(definition.Json, "name") ?? definition.Name,
            parameters = definition.Json.TryGetProperty("parameters", out JsonElement parameters) ? parameters : (JsonElement?)null,
            fallback = StringProperty(definition.Json, "fallback"),
            source = new { module = definition.Module, file = Display(definition.File), jsonPath = "$" },
            rules,
        };
    }

    private static string? StringProperty(JsonElement value, string name)
    {
        return value.TryGetProperty(name, out JsonElement property) && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;
    }

    private static string? ExpressionProperty(JsonElement value, string name)
    {
        if (!value.TryGetProperty(name, out JsonElement property))
        {
            return null;
        }

        return property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : property.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False
                ? property.GetRawText()
                : null;
    }

    private static string? StepProperty(JsonElement step, string name)
    {
        if (!step.TryGetProperty(name, out JsonElement property))
        {
            return null;
        }

        if (property.ValueKind == JsonValueKind.String)
        {
            return property.GetString();
        }

        if (property.ValueKind == JsonValueKind.Object)
        {
            return StringProperty(property, name);
        }

        return null;
    }

    /// <summary>Rule problems that stop a command, such as a class requirement the character misses.</summary>
    public int Problems(IReadOnlyList<ModuleDiagnostic> problems)
    {
        if (json)
        {
            WriteJson(new { ok = false, diagnostics = problems.Select(ToJson) });
        }
        else
        {
            WriteDiagnostics(problems);
        }

        return TalesCli.Invalid;
    }

    /// <param name="path">The file the character was just saved to, if any.</param>
    /// <summary>Spell names with repeats counted: "Sleep, Magic missile x2".</summary>
    private static string Names(IEnumerable<Definition> spells)
    {
        return spells.Any()
            ? string.Join(", ", spells.GroupBy(spell => spell).Select(group => group.Count() == 1 ? group.Key.Name : $"{group.Key.Name} x{group.Count()}"))
            : "none";
    }

    public void CharacterSheet(RuleSet rules, Character character, string? path, ulong? seed, IReadOnlyList<DiceRoll> rolls, IReadOnlyList<LevelGain> gains)
    {
        List<SheetStat> stats = Core.Characters.CharacterSheet.Stats(rules, character);
        List<SheetTrack> tracks = Core.Characters.CharacterSheet.Tracks(rules, character);
        string levelTrack = rules.LevelTrack?.Name.ToLowerInvariant() ?? "level track";
        if (json)
        {
            JsonObject payload = JsonSerializer.SerializeToNode(new
            {
                ok = true,
                saved_to = path is null ? null : Display(path),
                character = JsonDocument.Parse(CharacterFile.ToJson(character)).RootElement,
                next_level_experience = character.NextLevelExperience(rules),
                level_waiting = character.LevelWaiting(rules),
                class_progress = !rules.ExperienceSplit ? null : character.ClassProgress(rules).Select(progress => new { @class = progress.Class.QualifiedId, experience = progress.Experience, next_level_experience = progress.Next }),
                spell_slots = character.SpellSlots().Select(entry => new { @class = entry.Class.QualifiedId, slots = entry.Slots }),
                stats = stats.Select(stat => new { id = stat.Id, name = stat.Name, kind = stat.Kind, value = stat.Value is Value value ? ValueJson(value) : null, problem = stat.Problem }),
                tracks = tracks.Select(track => new { id = track.Track.Id, name = track.Track.Name, current = track.Current, max = track.Max, problem = track.Problem }),
                levels_gained = gains.Select(gain => new { level = gain.Level, @class = gain.Class.QualifiedId, gained = gain.Amount }),
                seed,
                rolls = rolls.Select(RollJson),
            }, JsonOptions)!.AsObject();
            if (character.Pools.Count > 0)
            {
                payload["pools"] = JsonSerializer.SerializeToNode(
                    character.Pools.Select(pool => new { id = pool.Key, current = pool.Value.Current, max = pool.Value.Max }),
                    JsonOptions);
            }

            WriteJson(payload);
            return;
        }

        // A character with one class reads as before; with several, each line says which class.
        bool multiclass = character.ClassLevels().Count > 1;
        string left = character.LeftClasses.Count > 0 ? $", left {string.Join(" and ", character.LeftClasses.Select(each => each.Name))}" : "";
        foreach (LevelGain gain in gains)
        {
            string taken = multiclass ? $" ({gain.Class.Name} {character.Levels.Take(gain.Level).Count(level => level.Class == gain.Class)})" : "";
            writer.WriteLine($"Reached level {gain.Level}{taken}: +{gain.Amount} {levelTrack}.");
        }

        string next = rules.ExperienceSplit
            ? string.Join(", ", character.ClassProgress(rules).Select(progress => $"{progress.Class.Name} {N(progress.Experience)}" + (progress.Next is decimal needed ? $" of {N(needed)}" : " (highest level)")))
            : character.NextLevelExperience(rules) is decimal needed ? $"next level at {needed}" : "highest level";
        string total = multiclass ? $"level {character.Level}, " : "";
        // A ruleset without races or classes leaves them out; without classes there are no levels to count either.
        string who = string.Join(" ", new[] { character.Race?.Name, character.ClassText }.Where(part => !string.IsNullOrEmpty(part)));
        string progress = character.Class is null && !rules.ExperienceByCharacter ? "" : $" ({total}{character.Experience} xp, {next}{left})";
        writer.WriteLine($"{character.Name}{(who.Length > 0 ? ": " + who : "")}{progress}");
        if (character.Age > 0)
        {
            writer.WriteLine($"  age {character.Age}");
        }
        if (character.HasDormantClasses())
        {
            string former = string.Join(" and ", character.LeftClasses.Select(left => left.Name));
            writer.WriteLine(character.UsesFormerClasses
                ? $"  calling on its former class ({former}), forfeiting experience"
                : $"  former class ({former}) waits for the new class to pass it (character former <file> on to call on it)");
        }

        if (character.LevelWaiting(rules))
        {
            writer.WriteLine($"  level {character.Level + 1} is waiting: {character.LatestClass?.Name} has no more levels, so take it in another class (character level --xp 0 --class <id>).");
        }

        foreach (SheetTrack track in tracks)
        {
            string max = track.Max is decimal known ? N(known) : $"(can't compute: {track.Problem})";
            writer.WriteLine($"  {track.Track.Name.ToLowerInvariant()} {N(track.Current ?? 0)}/{max}");
        }

        foreach ((string poolId, Core.Combat.ResourcePoolValue pool) in character.Pools)
        {
            writer.WriteLine($"  pool {poolId} {N(pool.Current)}/{N(pool.Max)}");
        }

        foreach (Definition currency in rules.Currencies.Values)
        {
            writer.WriteLine($"  {currency.Name.ToLowerInvariant()} {N(character.Balances.GetValueOrDefault(currency.Id))}");
        }
        if (character.Spells.Count > 0)
        {
            writer.WriteLine($"  spells: {string.Join(", ", character.Spells.Select(spell => spell.Name))}");
            List<Definition> plan = CharacterRules.MemorisedPlan(rules, character);
            if (plan.Count > 0)
            {
                string unspent = character.Prepared is null ? "all left" : $"left: {Names(character.Prepared)}";
                writer.WriteLine($"  memorised: {Names(plan)} ({(character.Memorised.Count > 0 ? "chosen" : "known spells in order")}; {unspent})");
            }
        }

        if (character.Features.Any())
        {
            writer.WriteLine($"  features: {string.Join(", ", character.Features.Select(feature => $"{feature.Name} ({feature.Json.GetProperty("kind").GetString()})"))}");
        }

        if (character.Portrait is Core.Definitions.Definition portrait)
        {
            writer.WriteLine($"  portrait {portrait.QualifiedId}");
        }

        if (Core.Characters.CharacterFigure.Dress(rules, character) is { } dress && (character.Look is not null || dress.Worn.Count > 0))
        {
            string worn = dress.Worn.Count == 0
                ? ""
                : " wearing " + string.Join(", ", dress.Worn.Select(choice => $"{choice.Param} {choice.Choice}{(choice.Item is null ? "" : $" ({choice.Item.Name})")}"));
            writer.WriteLine($"  figure {dress.Sheet.QualifiedId}{worn}");
        }
        foreach ((Core.Definitions.Definition spellClass, IReadOnlyList<int> slots) in character.SpellSlots())
        {
            string whose = multiclass ? $"{spellClass.Name} " : "";
            writer.WriteLine($"  {whose}spells per day by spell level: {string.Join(" / ", slots)}");
        }

        int width = Math.Max(14, stats.Select(stat => stat.Id.Length).DefaultIfEmpty(0).Max());
        foreach (SheetStat stat in stats)
        {
            string value = stat.Value is Value shown ? shown.ToString() : $"(can't compute: {stat.Problem})";
            writer.WriteLine($"  {stat.Id.PadRight(width)} {value,-6} {stat.Name}");
        }

        if (path is not null)
        {
            writer.WriteLine($"Saved to {Display(path)}.");
        }

        if (seed is ulong used)
        {
            WriteRolls(used, rolls);
        }
    }

    public void CombatTranscript(RuleSet rules, CombatResult result, ulong seed, bool trace = false)
    {
        Evaluator evaluator = new(rules, null);
        if (json)
        {
            object summary = new
            {
                ok = true,
                seed,
                winner = result.Winner is int summarySide ? result.Sides[summarySide].Name : null,
                rounds = result.Rounds,
                facts = result.Facts.Where(fact => !fact.TraceOnly).Select(fact => new { kind = fact.Kind, text = fact.Describe(), rolls = fact.Rolls.Select(RollJson) }),
                combatants = Combatants(rules, result, evaluator),
            };
            if (trace)
            {
                WriteJson(new
                {
                    ok = true,
                    seed,
                    winner = result.Winner is int winnerSide ? result.Sides[winnerSide].Name : null,
                    rounds = result.Rounds,
                    facts = result.Facts.Select(fact => new { kind = fact.Kind, text = fact.Describe(), rolls = fact.Rolls.Select(RollJson) }),
                    combatants = Combatants(rules, result, evaluator),
                    trace = SimulationTrace(rules, result),
                });
            }
            else
            {
                WriteJson(summary);
            }

            return;
        }

        writer.WriteLine($"seed {seed}");
        foreach (CombatFact fact in result.Facts)
        {
            if (!trace && fact.TraceOnly)
            {
                continue;
            }

            string indent = fact is RoundFact or EndFact or SurprisedFact ? "" : "  ";
            string rolls = fact.Rolls.Count == 0 ? "" : $"  [{string.Join("; ", fact.Rolls)}]";
            writer.WriteLine($"{indent}{fact.Describe()}{rolls}");
        }

        foreach (CombatSide side in result.Sides)
        {
            string members = string.Join(", ", side.Members.Select(member =>
                $"{member.Name} {TrackText(member, result.Track, evaluator)}{(member.Escaped ? " (fled)" : member.Defeated ? " (out)" : "")}"));
            writer.WriteLine($"{side.Name}: {members}");
        }

        if (trace)
        {
            writer.WriteLine(result.BehaviorTraces is { Count: > 0 }
                ? "trace (side-effect-free authored AI decisions):"
                : "trace (side-effect-free resolved actions; Core behavior trace unavailable):");
            foreach (object entry in SimulationTrace(rules, result))
            {
                writer.WriteLine($"  {JsonSerializer.Serialize(entry, JsonOptions)}");
            }
        }
    }

    public void CombatSummary(IReadOnlyList<CombatResult> results, ulong seed, bool trace = false)
    {
        List<string> sideNames = results[0].Sides.Select(side => side.Name).ToList();
        Dictionary<string, int> wins = sideNames.Select((name, index) => (name, index)).ToDictionary(entry => entry.name, entry => results.Count(result => result.Winner == entry.index));
        int undecided = results.Count(result => result.Winner is null);
        List<int> rounds = results.Select(result => result.Rounds).ToList();
        List<string> partyNames = results[0].Sides[0].Members.Select(member => member.Name).ToList();
        Dictionary<string, int> survived = partyNames.Select((name, index) => (name, index)).ToDictionary(entry => entry.name, entry => results.Count(result => !result.Sides[0].Members[entry.index].Defeated));
        if (json)
        {
            if (trace)
            {
                WriteJson(new
                {
                    ok = true,
                    seed,
                    runs = results.Count,
                    wins,
                    undecided,
                    rounds = new { min = rounds.Min(), mean = rounds.Average(), max = rounds.Max() },
                    party_survival = survived,
                    trace = results.Select(result => SimulationTrace(result)).ToList(),
                });
            }
            else
            {
                WriteJson(new
                {
                    ok = true,
                    seed,
                    runs = results.Count,
                    wins,
                    undecided,
                    rounds = new { min = rounds.Min(), mean = rounds.Average(), max = rounds.Max() },
                    party_survival = survived,
                });
            }
            return;
        }

        int count = results.Count;
        writer.WriteLine($"{count} runs from seed {seed}");
        foreach ((string name, int won) in wins)
        {
            writer.WriteLine($"  {name} wins {won} ({Percent(won, count)})");
        }

        if (undecided > 0)
        {
            writer.WriteLine($"  undecided {undecided} ({Percent(undecided, count)})");
        }

        writer.WriteLine($"  rounds: min {rounds.Min()}, mean {rounds.Average().ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}, max {rounds.Max()}");
        foreach ((string name, int alive) in survived)
        {
            writer.WriteLine($"  {name} still fighting at the end: {alive} ({Percent(alive, count)})");
        }

        if (trace)
        {
            writer.WriteLine("trace (side-effect-free authored AI decisions):");
            for (int index = 0; index < results.Count; index++)
            {
                writer.WriteLine($"  run {index + 1}:");
                foreach (object entry in SimulationTrace(results[index]))
                {
                    writer.WriteLine($"    {JsonSerializer.Serialize(entry, JsonOptions)}");
                }
            }
        }
    }

    private IEnumerable<object> SimulationTrace(RuleSet rules, CombatResult result)
    {
        if (result.BehaviorTraces is { Count: > 0 } behaviorTraces)
        {
            foreach (CombatBehaviorTrace behaviorTrace in behaviorTraces)
            {
                yield return TraceJson(behaviorTrace);
            }

            yield break;
        }

        List<Definition> actions = rules.OfType(DefinitionTypes.Action).ToList();
        foreach (ActionFact fact in result.Facts.OfType<ActionFact>())
        {
            Definition? source = actions.FirstOrDefault(action => action.Id == fact.Action || action.Name.Equals(fact.Action, StringComparison.OrdinalIgnoreCase));
            yield return new
            {
                actorId = fact.Who,
                selected = new { action = fact.Action, target = fact.Target },
                source = source is null ? null : new { module = source.Module, file = Display(source.File), jsonPath = "$" },
                guard = (object?)null,
                score = (decimal?)null,
                alternatives = Array.Empty<object>(),
                plan = new { status = "resolved", abandonment = (string?)null },
                note = "Resolved combat facts do not expose an authored policy proposal; behavior traces are supplied by Core when available.",
            };
        }
    }

    private IEnumerable<object> SimulationTrace(CombatResult result)
    {
        if (result.BehaviorTraces is { Count: > 0 } behaviorTraces)
        {
            foreach (CombatBehaviorTrace behaviorTrace in behaviorTraces)
            {
                yield return TraceJson(behaviorTrace);
            }

            yield break;
        }

        foreach (ActionFact fact in result.Facts.OfType<ActionFact>())
        {
            yield return new
            {
                actorId = fact.Who,
                selected = new { action = fact.Action, target = fact.Target },
                source = (object?)null,
                guard = (object?)null,
                score = (decimal?)null,
                alternatives = Array.Empty<object>(),
                plan = new { status = "resolved", abandonment = (string?)null },
            };
        }
    }

    private static bool IsInternalScriptTrace(PlayFact fact) => fact.TraceOnly;

    private static bool IsUnseenTacticalMotion(PlayFact fact) =>
        fact is BodyMotionFact { VisibleToParty: false }
        or BodyArrivedFact { VisibleToParty: false }
        or BodyCancelledFact { VisibleToParty: false }
        or BodyBlockedFact { VisibleToParty: false };

    public void PlayTranscript(CampaignState state, IReadOnlyList<PlayStep> transcript, bool includeScriptTraces = false)
    {
        if (json)
        {
            WriteJson(PlayJson(state, transcript, null, includeScriptTraces));
            return;
        }

        if (LoadWarnings.Count > 0)
        {
            WriteDiagnostics(LoadWarnings, "warning");
        }

        writer.WriteLine($"seed {state.Seed}");
        foreach (PlayStep step in transcript)
        {
            if (step.Command is not null)
            {
                writer.WriteLine($"> {step.Command}");
            }

            foreach (PlayFact fact in step.Facts)
            {
                if (!includeScriptTraces && (IsInternalScriptTrace(fact) || IsUnseenTacticalMotion(fact)))
                {
                    continue;
                }

                if (fact is FightFact fight)
                {
                    foreach (CombatFact combatFact in fight.Facts)
                    {
                        if (!includeScriptTraces && combatFact.TraceOnly)
                        {
                            continue;
                        }

                        string rolls = combatFact.Rolls.Count == 0 ? "" : $"  [{string.Join("; ", combatFact.Rolls)}]";
                        writer.WriteLine($"    {combatFact.Describe()}{rolls}");
                    }
                }

                string factRolls = fact.Rolls.Count == 0 ? "" : $"  [{string.Join("; ", fact.Rolls)}]";
                writer.WriteLine($"  {fact.Describe()}{factRolls}");
            }

            if (step.Error is string error)
            {
                writer.WriteLine($"  error[combat.script] {error}");
            }

            if (step.Combat is CampaignCombatCommandResult combat)
            {
                WriteCombat(combat, step.Trace, step.BehaviorTrace, includeScriptTraces);
            }
        }
    }

    public int PlayFailure(CampaignState state, IReadOnlyList<PlayStep> transcript, IReadOnlyList<ModuleDiagnostic> diagnostics, bool includeScriptTraces = false)
    {
        if (json)
        {
            WriteJson(PlayJson(state, transcript, diagnostics, includeScriptTraces));
        }
        else
        {
            PlayTranscript(state, transcript, includeScriptTraces);
            WriteDiagnostics(diagnostics);
        }

        return TalesCli.Invalid;
    }

    private object PlayJson(
        CampaignState state,
        IReadOnlyList<PlayStep> transcript,
        IReadOnlyList<ModuleDiagnostic>? diagnostics,
        bool includeScriptTraces)
    {
        Dictionary<string, object?> result = new(StringComparer.Ordinal)
        {
            ["ok"] = diagnostics is null,
            ["seed"] = state.Seed.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["transcript"] = transcript.Select(step => StepJson(step, includeScriptTraces)),
            ["position"] = new { area = state.Area.QualifiedId, x = state.X, y = state.Y, facing = Facings.Name(state.Facing) },
            ["ended"] = state.Ended,
        };
        if (diagnostics is not null)
        {
            result["diagnostics"] = diagnostics.Select(ToJson);
        }

        if (LoadWarnings.Count > 0)
        {
            result["warnings"] = LoadWarnings.Select(ToJson);
        }

        return result;
    }

    private object StepJson(PlayStep step, bool includeScriptTraces)
    {
        Dictionary<string, object?> result = new(StringComparer.Ordinal)
        {
            ["command"] = step.Command,
            ["facts"] = (includeScriptTraces ? step.Facts : step.Facts.Where(f => !IsInternalScriptTrace(f))).Select(fact => FactJson(fact, includeScriptTraces)),
        };
        if (step.Error is string error)
        {
            result["error"] = error;
        }

        if (step.Combat is CampaignCombatCommandResult combat)
        {
            result["combat"] = CombatJson(combat, includeScriptTraces || step.Trace);
            if (step.Trace)
            {
                result["trace"] = step.BehaviorTrace is CombatBehaviorTrace behavior
                    ? TraceJson(behavior)
                    : TraceJson(combat.Observation);
                result["behaviorTraces"] = combat.Observation.BehaviorTraces.Select(TraceJson);
            }
        }

        return result;
    }

    /// <summary>A fact as JSON: its kind, text and rolls, the RPG's own fields, and a registered domain fact's details under its key.</summary>
    private static object FactJson(PlayFact fact, bool includeScriptTraces = false)
    {
        object json = new
        {
            kind = fact.Kind,
            text = fact.Describe(),
            rolls = fact.Rolls.Select(RollJson),
            combat = fact is FightFact fight
                ? fight.Facts
                    .Where(combatFact => includeScriptTraces || !combatFact.TraceOnly)
                    .Select(combatFact => new { kind = combatFact.Kind, text = combatFact.Describe(), rolls = combatFact.Rolls.Select(RollJson) })
                : null,
            media = fact is MediaFact shown
                ? (shown.ClearPicture
                    ? (object)new { picture = shown.Picture?.QualifiedId, clear_picture = true, sound = shown.Sound?.QualifiedId, music = shown.Music?.QualifiedId }
                    : new { picture = shown.Picture?.QualifiedId, sound = shown.Sound?.QualifiedId, music = shown.Music?.QualifiedId })
                : null,
            perception = fact is PerceptionFact perception ? new
            {
                member = perception.Member,
                who = perception.Who,
                scope = perception.Scope,
                mode = perception.Mode,
                roll = perception.Result.Roll,
                bonus = perception.Result.Bonus,
                modifier = perception.Result.Modifier,
                total = perception.Result.Total,
                target = perception.Result.Target,
                success = perception.Result.Success,
                tier = perception.Result.Tier,
            } : null,
            check = fact is SceneCheckFact sceneCheck ? new
            {
                member = sceneCheck.Member,
                who = sceneCheck.Who,
                check = sceneCheck.Check,
                roll = sceneCheck.Result.Roll,
                bonus = sceneCheck.Result.Bonus,
                modifier = sceneCheck.Result.Modifier,
                total = sceneCheck.Result.Total,
                target = sceneCheck.Result.Target,
                margin = sceneCheck.Result.Margin,
                success = sceneCheck.Result.Success,
                tier = sceneCheck.Result.Tier,
            } : null,
            damage = fact is SceneDamageFact sceneDamage ? new
            {
                member = sceneDamage.Member,
                who = sceneDamage.Who,
                track = sceneDamage.Track.QualifiedId,
                amount = sceneDamage.Amount,
                left = sceneDamage.Left,
                damageType = sceneDamage.DamageType,
            } : null,
            heal = fact is SceneHealFact sceneHeal ? new
            {
                member = sceneHeal.Member,
                who = sceneHeal.Who,
                track = sceneHeal.Track.QualifiedId,
                amount = sceneHeal.Amount,
                now = sceneHeal.Now,
            } : null,
            condition = fact is SceneConditionFact sceneCondition ? new
            {
                member = sceneCondition.Member,
                who = sceneCondition.Who,
                name = sceneCondition.Condition,
                applied = sceneCondition.Applied,
            } : null,
            view = fact is ViewFact view ? new { member = view.Member, who = view.Who, mode = view.Mode, text = view.Text, picture = view.Picture?.QualifiedId } : null,
            search = fact is SearchFact search ? new { direction = Facings.Name(search.Direction), found = search.Found } : null,
            door = fact is DoorFact door ? new { direction = Facings.Name(door.Direction), method = door.Method, opened = door.Opened } : null,
            party = fact is PartyFact change ? new { id = change.Party, character = change.Character, definition = change.Definition?.QualifiedId, joined = change.Joined, members = change.Members } : null,
            partyOrder = fact is PartyOrderFact order ? order.Order : null,
            items = fact is ItemsFact transfer ? new { given = transfer.Given, item = transfer.Item.QualifiedId, count = transfer.Count } : null,
            used = fact is ItemUseFact usedItem ? new { member = usedItem.Member, who = usedItem.Who, item = usedItem.Item.QualifiedId } : null,
            identified = fact is ItemIdentifiedFact identifiedItem ? new { who = identifiedItem.Who, item = identifiedItem.Item.QualifiedId, unknownName = identifiedItem.UnknownName } : null,
            uncursed = fact is ItemUncursedFact uncursedItem ? new { who = uncursedItem.Who, item = uncursedItem.Item.QualifiedId } : null,
            itemDecay = fact is ItemDecayFact decayedItem ? new { who = decayedItem.Who, from = decayedItem.From.QualifiedId, to = decayedItem.To?.QualifiedId } : null,
            cast = fact is SpellCastFact castSpell ? new
            {
                member = castSpell.Member,
                who = castSpell.Who,
                spell = castSpell.Spell.QualifiedId,
                targetMember = castSpell.TargetMember,
                targetName = castSpell.TargetName,
                spent = castSpell.Spent.Select(entry => new { track = entry.Track.QualifiedId, amount = entry.Amount, left = entry.Left }),
            } : null,
            spellReward = fact is SpellRewardFact reward ? new
            {
                member = reward.Member,
                who = reward.Who,
                spell = reward.Spell?.QualifiedId,
                level = reward.Level,
                granted = reward.Granted,
                reason = reward.Reason,
            } : null,
            temple = fact is TempleFact temple ? new { text = temple.Text, services = temple.Services.Select(service => new { number = service.Number, label = service.Label, currency = service.Currency.QualifiedId, prices = service.Prices }) } : null,
            tavern = fact is TavernFact tavern ? new { text = tavern.Text, party = tavern.Party, roster = tavern.Roster, stranded = tavern.Stranded } : null,
            pay = fact is PayFact pay ? new { who = pay.Who, paid = pay.Paid, summary = pay.Summary } : null,
            roster = fact is RosterFact rosterChange ? new { action = rosterChange.Action, who = rosterChange.Who } : null,
            currencyTransfer = fact is CurrencyTransferFact transferCurrency ? new { action = transferCurrency.Action, currency = transferCurrency.Currency, total = transferCurrency.Total, recipient = transferCurrency.Recipient } : null,
            stranded = fact is StrandedFact strandedFact ? new { area = strandedFact.Area, x = strandedFact.X, y = strandedFact.Y, names = strandedFact.Names } : null,
            recovered = fact is RecoveredFact recoveredFact ? new { who = recoveredFact.Who, area = recoveredFact.Area, x = recoveredFact.X, y = recoveredFact.Y } : null,
            statAltered = fact is SceneStatAlteredFact statAltered ? new { member = statAltered.Member, who = statAltered.Who, stat = statAltered.Stat, delta = statAltered.Delta, after = statAltered.After } : null,
            paletteSet = fact is ScenePaletteSetFact paletteSet ? new { member = paletteSet.Member, who = paletteSet.Who, palette = paletteSet.Palette } : null,
            levelAltered = fact is SceneLevelAlteredFact levelAltered ? new { member = levelAltered.Member, who = levelAltered.Who, delta = levelAltered.Delta, newLevel = levelAltered.NewLevel } : null,
            reclass = fact is ReclassFact reclassFact ? new { member = reclassFact.Member, who = reclassFact.Who, previousClass = reclassFact.PreviousClass.QualifiedId, newClass = reclassFact.NewClass.QualifiedId, previousLevel = reclassFact.PreviousLevel, ageAdded = reclassFact.AgeAdded, newAge = reclassFact.NewAge, unequipped = reclassFact.Unequipped.Select(item => item.QualifiedId) } : null,
            shop = fact is ShopFact shop ? new
            {
                text = shop.Text,
                balances = shop.Balances.ToDictionary(entry => entry.Key.QualifiedId, entry => entry.Value),
                buying = shop.BuyingCurrency is Definition buyingCurrency ? new { currency = buyingCurrency.QualifiedId, max_value = shop.MaxBuyValue } : null,
                canIdentify = shop.CanIdentify,
                canUncurse = shop.CanUncurse,
                stock = shop.Stock.Select(offer => new { number = offer.Number, item = offer.Item.QualifiedId, name = offer.Item.Name, price = offer.Price, currency = offer.Currency.QualifiedId, remaining = offer.Remaining }),
                carried = shop.Carried.Select(offer => new
                {
                    number = offer.Number,
                    item = offer.Item.QualifiedId,
                    name = offer.DisplayName ?? offer.Item.Name,
                    price = offer.Price,
                    currency = offer.Currency.QualifiedId,
                    holder = offer.Holder,
                    sellable = offer.Sellable,
                    refusalReason = offer.RefusalReason,
                    identified = offer.Identified,
                    cursed = offer.Cursed,
                    charges = offer.Charges,
                }),
            } : null,
        };
        if (fact.Details is not (string key, object details))
        {
            return json;
        }

        JsonObject withDetails = JsonSerializer.SerializeToNode(json, JsonOptions)!.AsObject();
        withDetails[key] = JsonSerializer.SerializeToNode(details, JsonOptions);
        return withDetails;
    }

    private static object CombatJson(CampaignCombatCommandResult result, bool includeScriptTraces = false)
    {
        CombatObservation observation = result.Observation;
        return new
        {
            accepted = result.Accepted,
            reason = result.Reason,
            phase = observation.Phase.ToString(),
            round = observation.Round,
            activeActorId = observation.ActiveActorId,
            winner = observation.Winner,
            fledSide = observation.FledSide,
            inPlace = observation.InPlace,
            worldOrigin = observation.WorldOrigin is Cell origin ? new { x = origin.X, y = origin.Y } : null,
            cellSize = observation.CellSize,
            canDisengage = observation.CanDisengage,
            field = observation.Field is CombatFieldObservation field ? new
            {
                width = field.Width,
                height = field.Height,
                zones = field.Zones,
                diagonal = field.Diagonal,
                movementUnit = field.MovementUnit,
                stride = field.Stride,
                strideCells = field.StrideCells,
                terrain = field.Terrain.Select(t => new
                {
                    x = t.Cell.X,
                    y = t.Cell.Y,
                    floor = t.Cell.Floor,
                    key = t.Key.ToString(),
                    name = t.Name,
                    passable = t.Passable,
                    cost = t.Cost,
                    blocksSight = t.BlocksSight,
                }),
                blockedEdges = field.BlockedEdges.Select(e => new
                {
                    from = new { x = e.From.X, y = e.From.Y, floor = e.From.Floor },
                    to = new { x = e.To.X, y = e.To.Y, floor = e.To.Floor },
                    blocksMovement = e.BlocksMovement,
                    blocksSight = e.BlocksSight,
                }),
                floorLevels = field.FloorLevels?.Select(fl => new
                {
                    x = fl.Cell.X,
                    y = fl.Cell.Y,
                    floor = fl.Cell.Floor,
                    height = Math.Round(fl.Height, 4),
                }),
                verticalLinks = field.VerticalLinks?.Select(vl => new
                {
                    from = new { x = vl.From.X, y = vl.From.Y, floor = vl.From.Floor },
                    to = new { x = vl.To.X, y = vl.To.Y, floor = vl.To.Floor },
                }),
            } : null,
            pendingDecision = observation.PendingDecision is CombatDecision decision ? DecisionJson(decision) : null,
            plan = observation.Plan is RoundPlanObservation plan ? PlanJson(plan) : null,
            combatants = observation.Combatants.Select(CombatantJson),
            facts = observation.Facts
                .Where(fact => includeScriptTraces || !fact.TraceOnly)
                .Select(fact => new { kind = fact.Kind, text = fact.Describe(), rolls = fact.Rolls.Select(RollJson) }),
        };
    }

    private static object TraceJson(CombatObservation observation)
    {
        CombatDecision? decision = observation.PendingDecision;
        return new
        {
            sideEffectFree = true,
            source = (object?)null,
            guard = (object?)null,
            score = (decimal?)null,
            plan = (object?)null,
            selected = decision is null ? null : new
            {
                decisionId = decision.Id,
                actorId = decision.ActorId,
                actionId = decision.ActionId,
            },
            alternatives = decision?.Actions.Select(action => new
            {
                id = action.Id,
                actionId = action.ActionId,
                name = action.Name,
                reason = (string?)null,
                score = (decimal?)null,
            }),
            note = "Core behavior trace is unavailable for this observation.",
        };
    }

    private static object DecisionJson(CombatDecision decision)
    {
        return new
        {
            id = decision.Id,
            kind = decision.Kind.ToString(),
            actorId = decision.ActorId,
            round = decision.Round,
            canEndTurn = decision.CanEndTurn,
            actionId = decision.ActionId,
            maximumTargets = decision.MaximumTargets,
            targetBudget = decision.TargetBudget,
            operationOwner = decision.OperationOwner,
            operationPath = decision.OperationPath,
            actions = decision.Actions.Select(action => new
            {
                id = action.Id,
                actionId = action.ActionId,
                name = action.Name,
                spellId = action.SpellId,
                cost = action.Cost,
                targetKind = action.TargetKind,
                targetMode = action.TargetMode,
                portionCount = action.PortionCount,
                isMove = action.IsMoveAction,
                targets = action.Targets.Select(target => new
                {
                    id = target.Id,
                    name = target.Name,
                    side = target.Side,
                    group = target.Group,
                    row = target.Row,
                    depth = target.Depth,
                    identified = target.Identified,
                    defeated = target.Defeated && !target.Escaped,
                    escaped = target.Escaped,
                    status = target.Escaped ? "fled" : target.Defeated ? "defeated" : "standing",
                    position = CellJson(target.Position),
                    track = target.Track,
                    maximumTrack = target.MaximumTrack,
                }),
                moves = action.Moves.Select(move => new { destination = CellJson(move.Destination), path = move.Path.Select(point => CellJson(point)), cost = move.Cost }),
                freeMoves = action.FreeMoves?.Select(move => new { destination = CellJson(move.Destination), path = move.Path.Select(point => CellJson(point)), cost = move.Cost }),
            }),
            moves = decision.Moves.Select(move => new { destination = CellJson(move.Destination), path = move.Path.Select(point => CellJson(point)), cost = move.Cost }),
            options = decision.Options?.Select(option => new
            {
                id = option.Id,
                name = option.Name,
                kind = option.Kind,
                qualifiedId = option.QualifiedId,
                targetId = option.TargetId,
                trackId = option.TrackId,
                cost = option.Cost,
                bonus = option.Bonus,
                reroll = option.Reroll,
                score = option.Score,
            }),
            interrupt = decision.Interrupt,
            check = decision.Check,
        };
    }

    private static object PlanJson(RoundPlanObservation plan) => new
    {
        stage = plan.Stage.ToString(),
        waitingIds = plan.WaitingIds,
        orders = plan.Orders.Select(OrderJson),
    };

    private static object OrderJson(PlannedOrder order) => new
    {
        actorId = order.ActorId,
        name = order.Name,
        actionId = order.Use?.ActionId,
        targetIds = order.TargetIds,
        path = order.Path?.Select(point => CellJson(point)),
        power = order.Power,
        landsAtMs = order.LandsAtMs,
        otherwise = order.Otherwise is PlannedOrder otherwise ? OrderJson(otherwise) : null,
    };

    private static object CombatantJson(CombatantObservation combatant)
    {
        return new
        {
            id = combatant.Id,
            name = combatant.Name,
            side = combatant.Side,
            group = combatant.Group,
            row = combatant.Row,
            depth = combatant.Depth,
            board = combatant.Board is (int boardX, int boardY) ? new[] { boardX, boardY } : null,
            identified = combatant.Identified,
            summoned = combatant.Summoned,
            controller = combatant.Controller.ToString(),
            defeated = combatant.Defeated && !combatant.Escaped,
            escaped = combatant.Escaped,
            status = combatant.Escaped ? "fled" : combatant.Defeated ? "defeated" : "standing",
            surprisedRounds = combatant.SurprisedRounds,
            position = CellJson(combatant.Position),
            footprint = new { width = combatant.FootprintWidth, height = combatant.FootprintHeight },
            budget = combatant.Budget,
            tracks = combatant.Tracks,
            conditions = combatant.ConditionNames ?? combatant.Conditions,
            conditionIds = combatant.Conditions,
        };
    }

    private static object? CellJson(Cell? cell) => cell is Cell point
        ? point.Floor != 0
            ? new { x = point.X, y = point.Y, floor = point.Floor }
            : (object)new { x = point.X, y = point.Y }
        : null;

    /// <summary>How many of the current fight's facts a combat step has printed, so each step prints only what it added; the fight is known by its first fact.</summary>
    private int _combatFactsShown;

    private CombatFact? _combatFirstFact;

    private void WriteCombat(CampaignCombatCommandResult result, bool trace, CombatBehaviorTrace? behaviorTrace, bool includeScriptTraces = false)
    {
        CombatObservation observation = result.Observation;
        if (observation.Facts.Count < _combatFactsShown || (observation.Facts.Count > 0 && !ReferenceEquals(observation.Facts[0], _combatFirstFact)))
        {
            _combatFactsShown = 0;
            _combatFirstFact = observation.Facts.Count > 0 ? observation.Facts[0] : null;
        }

        foreach (CombatFact added in observation.Facts.Skip(_combatFactsShown))
        {
            if (!includeScriptTraces && !trace && added.TraceOnly)
            {
                continue;
            }

            writer.WriteLine($"  {added.Describe()}");
        }

        _combatFactsShown = observation.Facts.Count;
        string state = $"combat {observation.Phase} round {observation.Round}";
        if (observation.InPlace && observation.WorldOrigin is Cell originCell)
        {
            state += $" in-place origin {originCell.X},{originCell.Y}";
        }
        if (observation.ActiveActorId is string actor)
        {
            state += $" active {actor}";
        }

        writer.WriteLine($"  {state}.");
        if (result.Reason is string reason)
        {
            writer.WriteLine($"  combat {(result.Accepted ? "accepted" : "refused")}: {reason}");
        }

        // A fight on boards: where each side stands (local x to its right, y toward its rear),
        // its row (line counted back from the leading one) and depth (standing straight ahead).
        foreach (IGrouping<int, CombatantObservation> side in observation.Combatants.Where(member => member.Board is not null).GroupBy(member => member.Side))
        {
            IEnumerable<string> places = side
                .OrderBy(member => member.Board!.Value.Y)
                .ThenBy(member => member.Board!.Value.X)
                .Select(member => $"{member.Name} ({member.Id}) at {member.Board!.Value.X},{member.Board!.Value.Y} row {member.Row} depth {member.Depth}{(member.Escaped ? " fled" : member.Defeated ? " down" : "")}");
            writer.WriteLine($"    board side {side.Key}: {string.Join("; ", places)}");
        }

        foreach (PlannedOrder order in observation.Plan?.Orders ?? [])
        {
            writer.WriteLine($"    order {order.ActorId}: {order.Describe(id => id)}");
        }

        if (observation.PendingDecision is CombatDecision decision)
        {
            writer.WriteLine($"  decision {decision.Id} ({decision.Kind}) for {decision.ActorId}");
            if (decision.Actions.Count > 0)
            {
                writer.WriteLine($"    actions: {string.Join(", ", decision.Actions.Select(action => $"{action.Id} [{action.Name}]"))}");
            }

            if (decision.Moves.Count > 0)
            {
                writer.WriteLine($"    moves: {string.Join(", ", decision.Moves.Select(move => $"{move.Destination.X},{move.Destination.Y} ({move.Cost})"))}");
            }
        }

        if (trace && observation.BehaviorTraces.Count > 0)
        {
            foreach (CombatBehaviorTrace decisionTrace in observation.BehaviorTraces)
            {
                WriteBehaviorTrace(decisionTrace);
            }
        }
        else if (trace && behaviorTrace is CombatBehaviorTrace decisionTrace)
        {
            WriteBehaviorTrace(decisionTrace);
        }
        else if (trace)
        {
            writer.WriteLine("  trace: observation-only; Core behavior trace is unavailable for this observation.");
        }
    }

    private void WriteBehaviorTrace(CombatBehaviorTrace decisionTrace)
    {
        string sourcePath = decisionTrace.StepPath is null ? "" : $" {decisionTrace.StepPath}";
        string source = decisionTrace.BehaviorFile is null
            ? "(source unavailable)"
            : $"{Display(decisionTrace.BehaviorFile)}{sourcePath}";
        writer.WriteLine($"  trace: {decisionTrace.ActorId} {decisionTrace.BehaviorId ?? "(no behavior)"} source {source}");
        writer.WriteLine($"    selected action {decisionTrace.ActionId ?? "(fallback)"}, target {decisionTrace.TargetId ?? "(none)"}, rank {decisionTrace.Rank?.ToString(CultureInfo.InvariantCulture) ?? "(none)"}");
        foreach (CombatBehaviorAlternativeTrace alternative in decisionTrace.Alternatives)
        {
            writer.WriteLine($"    alternative {alternative.RulePath}/{alternative.StepPath}: {alternative.Status} {alternative.Reason ?? ""}".TrimEnd());
        }
    }

    private object TraceJson(CombatBehaviorTrace trace)
    {
        CombatBehaviorAlternativeTrace? selectedAlternative = trace.Alternatives.FirstOrDefault(alternative => alternative.Status == "selected");
        return new
        {
            sideEffectFree = true,
            actorId = trace.ActorId,
            round = trace.Round,
            behaviorId = trace.BehaviorId,
            source = trace.BehaviorModule is null && trace.BehaviorFile is null
                ? null
                : new
                {
                    module = trace.BehaviorModule,
                    file = trace.BehaviorFile is null ? null : Display(trace.BehaviorFile),
                    jsonPath = selectedAlternative?.StepPath ?? trace.StepPath ?? "$",
                },
            guard = selectedAlternative?.Guard,
            guardResult = selectedAlternative?.GuardResult,
            rulePath = selectedAlternative?.RulePath,
            priority = selectedAlternative?.Priority,
            priorityValue = selectedAlternative?.PriorityValue,
            score = selectedAlternative?.Score ?? selectedAlternative?.Priority,
            scoreValue = selectedAlternative?.ScoreValue ?? selectedAlternative?.PriorityValue,
            selected = trace.RuleIndex is not null || trace.StepIndex is not null
                ? new
                {
                    ruleIndex = trace.RuleIndex,
                    stepIndex = trace.StepIndex,
                    stepPath = trace.StepPath,
                    actionId = trace.ActionId,
                    targetId = trace.TargetId,
                    destinationKind = trace.DestinationKind,
                    destinationDistance = trace.DestinationDistance,
                    rank = trace.Rank,
                    movementOnly = trace.MovementOnly,
                }
                : null,
            fallback = FallbackText(trace.Fallback),
            reason = trace.Reason,
            abandoned = trace.Abandoned,
            plan = new
            {
                status = trace.Abandoned ? "abandoned" : trace.Fallback is not null ? "fallback" : "selected",
                ruleIndex = trace.RuleIndex,
                stepIndex = trace.StepIndex,
                stepPath = trace.StepPath,
                fallback = FallbackText(trace.Fallback),
                abandonment = trace.Abandoned ? trace.Reason : null,
            },
            alternatives = trace.Alternatives.Select(alternative => new
            {
                ruleIndex = alternative.RuleIndex,
                stepIndex = alternative.StepIndex,
                rulePath = alternative.RulePath,
                stepPath = alternative.StepPath,
                guard = alternative.Guard,
                guardResult = alternative.GuardResult,
                priority = alternative.Priority,
                priorityValue = alternative.PriorityValue,
                score = alternative.Score,
                scoreValue = alternative.ScoreValue,
                status = alternative.Status,
                reason = alternative.Reason,
                script = alternative.Script,
                actionId = alternative.ActionId,
                targetId = alternative.TargetId,
                destinationKind = alternative.DestinationKind,
                destinationDistance = alternative.DestinationDistance,
            }),
        };
    }

    private static string? FallbackText(CombatBehaviorFallback? fallback)
    {
        return fallback switch
        {
            CombatBehaviorFallback.EndTurn => "end-turn",
            CombatBehaviorFallback.Flee => "flee",
            CombatBehaviorFallback.Next => "next",
            _ => null,
        };
    }

    private static string Percent(int part, int whole) => (100.0 * part / whole).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + "%";

    private static string N(decimal value) => value.ToString("0.############", System.Globalization.CultureInfo.InvariantCulture);

    private static string TrackText(Combatant member, Definition track, Evaluator evaluator)
    {
        string max = evaluator.KnownTrackMax(member.Creature, track) is decimal known ? $"/{N(known)}" : "";
        return $"{N(member.Creature.Track(track.Id).Current ?? 0)}{max}";
    }

    private static IEnumerable<object> Combatants(RuleSet rules, CombatResult result, Evaluator evaluator)
    {
        return result.Sides.SelectMany(side => side.Members.Select(member => (object)new
        {
            name = member.Name,
            side = side.Name,
            tracks = member.Creature.Tracks.ToDictionary(
                entry => entry.Key,
                entry => new { current = entry.Value.Current, max = evaluator.KnownTrackMax(member.Creature, rules.Tracks[entry.Key]) }),
            defeated = member.Defeated && !member.Escaped,
            escaped = member.Escaped,
            status = member.Escaped ? "fled" : member.Defeated ? "defeated" : "standing",
        }));
    }

    private void WriteRolls(ulong seed, IReadOnlyList<DiceRoll> rolls)
    {
        string shown = rolls.Count == 0 ? "no dice rolled" : string.Join("; ", rolls);
        writer.WriteLine($"  seed {seed}: {shown}");
    }

    private static object RollJson(DiceRoll roll) => new { dice = $"{roll.Count}d{roll.Sides}", faces = roll.Faces, kept = roll.Kept, total = roll.Total };

    private static object ValueJson(Value value)
    {
        return value.Type switch
        {
            ExprType.Number => value.Number,
            ExprType.Boolean => value.Boolean,
            _ => value.Text,
        };
    }

    public void WriteJson(object value)
    {
        writer.WriteLine(JsonSerializer.Serialize(value, JsonOptions));
    }
}
