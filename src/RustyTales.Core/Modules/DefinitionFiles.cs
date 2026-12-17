using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;

namespace RustyTales.Core.Modules;

/// <summary>One raw definition entry parsed from a module's JSON file before patches or inheritance apply.</summary>
internal sealed record RawDefinition(DefinitionType Type, string Module, string File, string RootPath, JsonElement Json);

/// <summary>
/// Reads a module's definition files: every <c>.json</c> file other than
/// <c>module.json</c>, outside hidden directories, the module's
/// <c>source/</c> authoring folder and its <c>native/</c> C# domain, each holding either one
/// definition object or a JSON array of definition objects whose <c>type</c>
/// field names their definition type.
/// </summary>
internal static class DefinitionFiles
{
    public static List<RawDefinition> ReadRaw(ModuleManifest module, List<ModuleDiagnostic> diagnostics, DomainRegistry domains)
    {
        List<RawDefinition> definitions = [];
        IReadOnlyList<string> files = module.Source.ListFiles(module.Id, diagnostics);
        foreach (string file in files)
        {
            CheckPortableName(module, file, diagnostics);
        }

        foreach (string file in files.Where(IsDefinitionFile))
        {
            using JsonDocument? document = JsonFiles.Parse(module.Source, file, module.Id, diagnostics);
            if (document is null)
            {
                continue;
            }

            string path = module.Source.PathOf(file);
            if (document.RootElement.ValueKind == JsonValueKind.Array)
            {
                int index = 0;
                foreach (JsonElement element in document.RootElement.EnumerateArray())
                {
                    string rootPath = $"$[{index}]";
                    DefinitionType? entryType = DefinitionReader.ReadType(element, module.Id, path, rootPath, diagnostics, domains);
                    if (entryType is not null)
                    {
                        definitions.Add(new RawDefinition(entryType, module.Id, path, rootPath, element.Clone()));
                    }

                    index++;
                }

                continue;
            }

            DefinitionType? type = DefinitionReader.ReadType(document.RootElement, module.Id, path, "$", diagnostics, domains);
            if (type is not null)
            {
                definitions.Add(new RawDefinition(type, module.Id, path, "$", document.RootElement.Clone()));
            }
        }

        return definitions;
    }

    /// <summary>
    /// Windows can't create a file or directory named after a device, whatever
    /// its extension, so a module holding one loses that file when it's checked
    /// out or unpacked there.
    /// </summary>
    private static void CheckPortableName(ModuleManifest module, string file, List<ModuleDiagnostic> diagnostics)
    {
        foreach (string part in file.Split('/'))
        {
            string stem = part.Split('.')[0].TrimEnd(' ');
            if (ReservedOnWindows.Contains(stem))
            {
                diagnostics.Add(new ModuleDiagnostic(
                    "module.file-name",
                    $"'{part}' is a device name on Windows, so the file can't exist there and the module loses it. Rename it, for example to '{part.Insert(stem.Length, "_")}'; a definition's id comes from its \"id\" field, not the file name.",
                    module.Id,
                    module.Source.PathOf(file)));
                return;
            }
        }
    }

    private static readonly HashSet<string> ReservedOnWindows = new(
        ["con", "prn", "aux", "nul", "com1", "com2", "com3", "com4", "com5", "com6", "com7", "com8", "com9", "lpt1", "lpt2", "lpt3", "lpt4", "lpt5", "lpt6", "lpt7", "lpt8", "lpt9"],
        StringComparer.OrdinalIgnoreCase);

    private static bool IsDefinitionFile(string file)
    {
        string[] parts = file.Split('/');
        return file.EndsWith(".json", StringComparison.Ordinal)
            && !file.EndsWith(".parahuman.json", StringComparison.OrdinalIgnoreCase)
            && file != ManifestReader.FileName
            && parts[0] != ManifestReader.SourceDirectory
            && parts[0] != ModuleNative.Directory
            && parts[0] != ModuleScripts.Directory
            && !string.Equals(parts[0], "sectors", StringComparison.OrdinalIgnoreCase)
            && !parts[..^1].Any(part => part.StartsWith('.') || string.Equals(part, "parahuman", StringComparison.OrdinalIgnoreCase));
    }
}
