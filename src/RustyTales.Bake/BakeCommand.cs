using RustyTales.Kernel.Modules;

namespace RustyTales.Bake;

/// <summary>
/// <c>RustyTales.Bake &lt;domains|game&gt; &lt;output-dir&gt; &lt;workspaces&gt;</c>:
/// writes <c>Baked.g.cs</c>, <c>sources.txt</c> (one C# file per line) and
/// <c>watch.txt</c> (each module's <c>native/</c> folder, for <c>rusty dev</c> to watch) into the output
/// directory, rewriting only files whose text changed so builds stay
/// incremental. The workspaces are separated like <c>PATH</c>. Problems are
/// printed in MSBuild's error format and exit 1.
/// </summary>
internal static class BakeCommand
{
    public static int Run(IReadOnlyList<string> args, TextWriter output)
    {
        if (args.Count != 3 || !Enum.TryParse(args[0], ignoreCase: true, out BakeHalf half))
        {
            output.WriteLine("RustyTales.Bake: error bake.usage: usage: RustyTales.Bake <domains|game> <output-dir> <workspaces separated like PATH>");
            return 2;
        }

        List<string> workspaces = args[2]
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        List<ModuleDiagnostic> diagnostics = [];
        List<BakedModule> modules = Baking.Find(workspaces, diagnostics);
        if (diagnostics.Count > 0)
        {
            foreach (ModuleDiagnostic problem in diagnostics)
            {
                string at = problem.JsonPath is null ? string.Empty : $" (at {problem.JsonPath})";
                output.WriteLine($"{problem.File ?? "RustyTales.Bake"}: error {problem.Rule}: {problem.Message}{at}");
            }

            return 1;
        }

        string directory = args[1];
        Directory.CreateDirectory(directory);
        WriteIfChanged(Path.Combine(directory, "Baked.g.cs"), Baking.Generated(modules, half));
        WriteIfChanged(Path.Combine(directory, "sources.txt"), Lines(modules.SelectMany(module => Baking.Sources(module, half))));
        WriteIfChanged(Path.Combine(directory, "watch.txt"), Lines(modules.Select(module => Path.GetFullPath(module.NativeDirectory))));
        foreach (BakedModule module in modules)
        {
            output.WriteLine($"Baking {module.Manifest.Id} {module.Manifest.Version} ({module.Native.Domain}) from {module.Directory}");
        }

        return 0;
    }

    private static string Lines(IEnumerable<string> lines)
    {
        return string.Concat(lines.Select(line => line + "\n"));
    }

    private static void WriteIfChanged(string path, string text)
    {
        if (File.Exists(path) && File.ReadAllText(path) == text)
        {
            return;
        }

        File.WriteAllText(path, text);
    }
}
