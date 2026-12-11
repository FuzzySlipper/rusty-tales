using System.Text;
using RustyTales.Kernel.Modules;

namespace RustyTales.Bake;

/// <summary>One module whose native domain a build bakes in.</summary>
/// <param name="Manifest">Its manifest, read from its source directory.</param>
/// <param name="Native">Its <c>native</c> section.</param>
/// <param name="Directory">Its source directory.</param>
internal sealed record BakedModule(ModuleManifest Manifest, ModuleNative Native, string Directory)
{
    public string NativeDirectory => Path.Combine(Directory, ModuleNative.Directory);

    public string GameDirectory => Path.Combine(Directory, ModuleNative.GameDirectory);
}

/// <summary>Which of the two baked assemblies a bake writes for.</summary>
internal enum BakeHalf
{
    /// <summary><c>RustyTales.Baked</c>: every domain's sources outside <c>native/game/</c>, against the Sdk; the CLI and the Game reference it.</summary>
    Domains,

    /// <summary><c>RustyTales.Baked.Game</c>: the sources in <c>native/game/</c>, against the Engine and the Game's renderer contracts; only the Game references it.</summary>
    Game,
}

/// <summary>
/// Finds the modules to bake in a list of workspaces and writes what the
/// baked assemblies compile. The modules are each workspace's authored
/// modules (<c>authoring.modules</c> in its <c>tales.json</c>) that declare
/// <c>native</c>: the same workspaces <c>TALES_WORKSPACES</c> gives the Game
/// their content from.
/// </summary>
internal static class Baking
{
    /// <summary>Reads the workspaces' authored module manifests and keeps those declaring a native domain.</summary>
    public static List<BakedModule> Find(IReadOnlyList<string> workspaces, List<ModuleDiagnostic> diagnostics)
    {
        List<BakedModule> modules = [];
        foreach (string path in workspaces)
        {
            Workspace? workspace = Workspace.Read(path, diagnostics);
            if (workspace is null)
            {
                continue;
            }

            if (workspace.Authoring is null)
            {
                diagnostics.Add(new ModuleDiagnostic(
                    "bake.no-authoring",
                    $"The workspace {workspace.RootDirectory} has no \"authoring\" section, so it names no modules to bake. List the module directories it owns in \"authoring\": {{ \"modules\": [...] }}.",
                    File: workspace.ManifestPath,
                    JsonPath: "$"));
                continue;
            }

            foreach (WorkspacePath modulePath in workspace.Authoring.ModulePaths)
            {
                ModuleManifest? manifest = ManifestReader.Read(modulePath.FullPath, diagnostics);
                if (manifest?.Native is not ModuleNative native)
                {
                    continue;
                }

                BakedModule? earlier = modules.FirstOrDefault(module => module.Manifest.Id == manifest.Id || module.Native.Domain == native.Domain);
                if (earlier is not null)
                {
                    diagnostics.Add(new ModuleDiagnostic(
                        "bake.duplicate",
                        $"Module '{manifest.Id}' ({native.Domain}) is baked already from {earlier.Directory} as '{earlier.Manifest.Id}' ({earlier.Native.Domain}). Name each module and domain once across TalesWorkspaces.",
                        manifest.Id,
                        manifest.ManifestPath,
                        "$.native.domain"));
                    continue;
                }

                BakedModule baked = new(manifest, native, modulePath.FullPath);
                if (!System.IO.Directory.Exists(baked.NativeDirectory))
                {
                    diagnostics.Add(new ModuleDiagnostic(
                        "bake.no-sources",
                        $"Module '{manifest.Id}' declares the native domain {native.Domain}, but it has no {ModuleNative.Directory}/ folder. Put the domain's C# sources in {baked.NativeDirectory}.",
                        manifest.Id,
                        manifest.ManifestPath,
                        "$.native"));
                    continue;
                }

                if (native.Game is not null && !System.IO.Directory.Exists(baked.GameDirectory))
                {
                    diagnostics.Add(new ModuleDiagnostic(
                        "bake.no-sources",
                        $"Module '{manifest.Id}' names the Game renderers {native.Game}, but it has no {ModuleNative.GameDirectory}/ folder. Put them in {baked.GameDirectory}, or remove \"game\".",
                        manifest.Id,
                        manifest.ManifestPath,
                        "$.native.game"));
                    continue;
                }

                modules.Add(baked);
            }
        }

        return modules;
    }

    /// <summary>The C# files one half compiles from <paramref name="module"/>, in ordinal path order.</summary>
    public static List<string> Sources(BakedModule module, BakeHalf half)
    {
        string root = half == BakeHalf.Domains ? module.NativeDirectory : module.GameDirectory;
        if (!System.IO.Directory.Exists(root))
        {
            return [];
        }

        string game = Path.TrimEndingDirectorySeparator(Path.GetFullPath(module.GameDirectory)) + Path.DirectorySeparatorChar;
        return System.IO.Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Select(Path.GetFullPath)
            .Where(file => !IsBuildOutput(Path.GetRelativePath(root, file)))
            .Where(file => half == BakeHalf.Game || !file.StartsWith(game, StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>The generated registration file for one half.</summary>
    public static string Generated(IReadOnlyList<BakedModule> modules, BakeHalf half)
    {
        StringBuilder text = new();
        text.AppendLine("// <auto-generated>");
        text.AppendLine("// Written by RustyTales.Bake from the module manifests of the workspaces TalesWorkspaces names.");
        text.AppendLine("// </auto-generated>");
        if (half == BakeHalf.Domains)
        {
            text.AppendLine("namespace RustyTales.Baked;");
            text.AppendLine();
            text.AppendLine("/// <summary>The native module domains this build bakes in, in workspace and module order.</summary>");
            text.AppendLine("public static class BakedDomains");
            text.AppendLine("{");
            text.AppendLine("    public static IReadOnlyList<global::RustyTales.Sdk.ITalesDomain> All { get; } =");
            text.AppendLine("    [");
            foreach (BakedModule module in modules)
            {
                text.AppendLine($"        new global::{module.Native.Domain}(),");
            }

            text.AppendLine("    ];");
            text.AppendLine();
            text.AppendLine("    /// <summary>Each baked module's ID and version, and the domain it bakes.</summary>");
            text.AppendLine("    public static IReadOnlyList<BakedModule> Modules { get; } =");
            text.AppendLine("    [");
            foreach (BakedModule module in modules)
            {
                text.AppendLine($"        new(\"{module.Manifest.Id}\", \"{module.Manifest.Version}\", \"{module.Native.Domain}\"),");
            }

            text.AppendLine("    ];");
            text.AppendLine("}");
        }
        else
        {
            text.AppendLine("namespace RustyTales.Baked.Game;");
            text.AppendLine();
            text.AppendLine("/// <summary>The Game renderers of the native module domains this build bakes in.</summary>");
            text.AppendLine("public static class BakedRenderers");
            text.AppendLine("{");
            text.AppendLine("    public static void Register(global::RustyTales.Presentation.Scene.RendererRegistry renderers)");
            text.AppendLine("    {");
            foreach (BakedModule module in modules.Where(module => module.Native.Game is not null))
            {
                text.AppendLine($"        global::{module.Native.Game}.Register(renderers);");
            }

            text.AppendLine("    }");
            text.AppendLine("}");
        }

        return text.ToString();
    }

    private static bool IsBuildOutput(string relativePath)
    {
        string[] parts = relativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return parts.Any(part => part is "bin" or "obj");
    }
}
