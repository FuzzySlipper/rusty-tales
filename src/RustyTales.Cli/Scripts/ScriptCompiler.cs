using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Scripts;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Cli.Scripts;

/// <summary>
/// Typechecks and compiles a loose module's TypeScript at the tool boundary
/// (<c>tales module validate</c>, <c>pack</c>, <c>workspace build</c>): writes
/// the generated declarations and a tsconfig into <c>scripts/out/</c>, runs the
/// pinned native TypeScript compiler (the one a Tales release carries in
/// <c>typescript/</c>, or the same version through <c>npx</c> from a source
/// build), and maps its errors to module diagnostics. A run whose inputs
/// haven't changed since the last clean one is skipped
/// (<c>scripts/out/checked</c> holds their hash). Modules without scripts
/// never reach a compiler.
/// </summary>
internal static partial class ScriptCompiler
{
    private const string CheckedFile = "checked";

    /// <summary>Compiles the scripts of every loose module in <paramref name="set"/>; whether any compiler ran, and the problems it found.</summary>
    public static (bool Ran, List<ModuleDiagnostic> Problems) Compile(ModuleSet set, DomainRegistry domains)
    {
        List<ModuleDiagnostic> problems = [];
        bool ran = false;
        if (set.Rules is null)
        {
            return (false, problems);
        }

        IReadOnlyList<DefinitionType> allTypes = DefinitionReader.AllTypes(domains)
            .Where(type => type.Name != DefinitionType.PatchName)
            .ToList();
        foreach (LoadedModule loaded in set.LoadOrder)
        {
            if (loaded.Manifest.Scripts is not null && loaded.Manifest.Source is DirectoryModuleSource source)
            {
                HashSet<string> visible = VisibleModules(loaded.Manifest);
                List<(string, string)> definitions = set.Rules.Definitions
                    .Where(definition => visible.Contains(definition.Module))
                    .Select(definition => (definition.Type.Name, definition.QualifiedId))
                    .ToList();
                List<ScriptDataDefinition> dataDefinitions = [];
                Dictionary<string, ModuleManifest> manifests = set.LoadOrder.ToDictionary(entry => entry.Manifest.Id, entry => entry.Manifest, StringComparer.Ordinal);
                foreach (Definition data in set.Rules.OfType(DefinitionTypes.Data).Where(definition => visible.Contains(definition.Module)))
                {
                    if (data.Json.TryGetProperty("schema", out JsonElement schemaEl)
                        && ScriptSchema.Parse(schemaEl, "$.schema", (_, _, _) => { }, declarations: manifests[data.ModuleOf("schema")].SchemasOrEmpty) is ScriptSchemaType schema)
                    {
                        dataDefinitions.Add(new ScriptDataDefinition(data.QualifiedId, schema, data.Json.TryGetProperty("rows", out _)));
                    }
                }

                List<ModuleManifest> visibleManifests = set.LoadOrder
                    .Select(entry => entry.Manifest)
                    .Where(manifest => visible.Contains(manifest.Id))
                    .ToList();
                ScriptDeclarationContext context = new(allTypes, dataDefinitions, visibleManifests);
                ran |= CompileModule(loaded.Manifest, source.Directory, ScriptDeclarations.Generate(domains, definitions, loaded.Manifest, context), problems);
            }
        }

        return (ran, problems);
    }

    /// <summary>Modules directly visible to <paramref name="root"/>: itself plus its direct <c>requires</c> (matching <c>RuleSetBuilder</c> and runtime <c>def()</c>/<c>query()</c>/<c>action()</c>).</summary>
    private static HashSet<string> VisibleModules(ModuleManifest root)
    {
        HashSet<string> visible = new(StringComparer.Ordinal) { root.Id };
        foreach (ModuleRequirement required in root.Requires)
        {
            visible.Add(required.Id);
        }

        return visible;
    }

    private static bool CompileModule(ModuleManifest manifest, string directory, string declarations, List<ModuleDiagnostic> problems)
    {
        ModuleScripts scripts = manifest.Scripts!;
        string outDirectory = Path.Combine(directory, ModuleScripts.OutDirectory);
        string tsconfig = TsConfig(scripts);
        string key = Key(directory, scripts, declarations, tsconfig);
        string checkedPath = Path.Combine(outDirectory, CheckedFile);
        string compiledMetaPath = Path.Combine(directory, ModuleScripts.CompiledMetadataPath);
        if (File.Exists(checkedPath) && File.ReadAllText(checkedPath) == key
            && File.Exists(compiledMetaPath)
            && scripts.Files.All(file => File.Exists(Path.Combine(directory, ModuleScripts.CompiledPath(file)))))
        {
            return false;
        }

        int missingBefore = problems.Count;
        foreach (string file in scripts.Files.Where(file => !File.Exists(Path.Combine(directory, file))))
        {
            problems.Add(new ModuleDiagnostic("script.missing", $"The script {file} listed in \"scripts.files\" isn't in the module.", manifest.Id, manifest.ManifestPath, "$.scripts.files"));
        }

        if (problems.Count > missingBefore)
        {
            return true;
        }

        if (Directory.Exists(outDirectory))
        {
            Directory.Delete(outDirectory, recursive: true);
        }

        Directory.CreateDirectory(outDirectory);
        File.WriteAllText(Path.Combine(outDirectory, "tales-lib.d.ts"), ScriptDeclarations.Library + "\n");
        File.WriteAllText(Path.Combine(outDirectory, "tales.d.ts"), declarations);
        File.WriteAllText(Path.Combine(outDirectory, "tsconfig.json"), tsconfig);
        int before = problems.Count;
        if (Run(manifest, directory, outDirectory, problems) && problems.Count == before)
        {
            File.WriteAllText(compiledMetaPath, ModuleScripts.FormatCompiledMetadata(TalesVersion.Current));
            File.WriteAllText(checkedPath, key);
        }

        return true;
    }

    private static bool Run(ModuleManifest manifest, string directory, string outDirectory, List<ModuleDiagnostic> problems)
    {
        int before = problems.Count;
        string? bundled = TalesRelease.TypeScriptCompiler;
        ProcessStartInfo start;
        if (bundled is not null)
        {
            start = new ProcessStartInfo(bundled) { ArgumentList = { "-p", "tsconfig.json", "--pretty", "false" } };
        }
        else
        {
            // One npx invocation on every OS: cmd.exe resolves npx.cmd on Windows.
            string[] npx = ["npx", "--yes", "--package", ScriptDeclarations.TypeScriptPackage, "--", "tsc", "-p", "tsconfig.json", "--pretty", "false"];
            start = OperatingSystem.IsWindows()
                ? new ProcessStartInfo("cmd.exe") { ArgumentList = { "/d", "/c" } }
                : new ProcessStartInfo(npx[0]);
            foreach (string argument in OperatingSystem.IsWindows() ? npx : npx[1..])
            {
                start.ArgumentList.Add(argument);
            }
        }

        start.WorkingDirectory = outDirectory;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        start.UseShellExecute = false;
        string output;
        string errors;
        int exitCode;
        try
        {
            using Process process = Process.Start(start)!;
            Task<string> stderr = process.StandardError.ReadToEndAsync();
            output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            errors = stderr.Result;
            exitCode = process.ExitCode;
        }
        catch (Win32Exception exception) when (bundled is not null)
        {
            problems.Add(new ModuleDiagnostic("script.compiler", $"The release's TypeScript compiler ({bundled}) couldn't start: {exception.Message}. Reinstall this Tales release.", manifest.Id, directory));
            return false;
        }
        catch (Win32Exception)
        {
            problems.Add(NodeMissing(manifest));
            return false;
        }

        if (bundled is null && OperatingSystem.IsWindows() && exitCode != 0 && output.Length == 0 && errors.Contains("'npx' is not recognized", StringComparison.Ordinal))
        {
            problems.Add(NodeMissing(manifest));
            return false;
        }

        ModuleDiagnostic? last = null;
        foreach (string line in output.Split('\n').Select(line => line.TrimEnd('\r')))
        {
            Match match = DiagnosticLine().Match(line);
            if (match.Success)
            {
                string file = Path.GetRelativePath(directory, Path.GetFullPath(match.Groups["file"].Value, outDirectory)).Replace('\\', '/');
                string message = match.Groups["message"].Value;
                if (message.StartsWith("Cannot find name 'emit'.", StringComparison.Ordinal))
                {
                    message = "emit() is gone: declare the event in scripts.exports.events and send it with emitEvent(); see docs/migrations/signals-to-events.md.";
                }

                last = new ModuleDiagnostic(
                    $"script.{match.Groups["code"].Value.ToLowerInvariant()}",
                    $"{file}({match.Groups["line"].Value},{match.Groups["column"].Value}): {message}",
                    manifest.Id,
                    Path.Combine(directory, file),
                    $"{match.Groups["line"].Value}:{match.Groups["column"].Value}");
                problems.Add(last);
            }
            else if (last is not null && line.StartsWith(' '))
            {
                string message = last.Message + " " + line.Trim();
                // on() has several overloads, so a signal it no longer takes is named only in the error's detail lines.
                if (line.Contains("\"signal:", StringComparison.Ordinal))
                {
                    message = $"{last.File}({last.JsonPath}): signals are gone: declare the event in the sending module's scripts.exports.events, send it with emitEvent(), and listen with on(\"<module>:<event>\", ...); see docs/migrations/signals-to-events.md.";
                }

                problems[^1] = last = last with { Message = message };
            }
        }

        if (exitCode != 0 && problems.Count == before)
        {
            string compiler = bundled ?? $"{ScriptDeclarations.TypeScriptPackage} through npx";
            problems.Add(new ModuleDiagnostic("script.compiler", $"The TypeScript compiler ({compiler}) failed: {(output + errors).Trim()}", manifest.Id, directory));
        }

        return exitCode == 0;
    }

    private static ModuleDiagnostic NodeMissing(ModuleManifest manifest) => new(
        "script.node-missing",
        $"Checking and compiling the module's scripts runs the TypeScript compiler. A Tales release carries it; this tales is a source build, which runs {ScriptDeclarations.TypeScriptPackage} through Node.js's npx, and npx isn't installed or isn't on PATH. Install a Tales release (README: \"Installing Tales\"), or Node.js 20 or later (https://nodejs.org), whose first run fetches the compiler. Modules without scripts need neither, and a packed module carries its compiled scripts.",
        manifest.Id,
        manifest.ManifestPath,
        "$.scripts");

    private static string TsConfig(ModuleScripts scripts)
    {
        using MemoryStream buffer = new();
        using (Utf8JsonWriter writer = new(buffer, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteStartObject("compilerOptions");
            writer.WriteString("target", "ES2022");
            // TypeScript 7 has no "none"; files without import or export stay classic scripts.
            writer.WriteString("module", "preserve");
            writer.WriteBoolean("noLib", true);
            writer.WriteBoolean("strict", true);
            writer.WriteBoolean("noUncheckedIndexedAccess", true);
            writer.WriteBoolean("noImplicitReturns", true);
            writer.WriteBoolean("noFallthroughCasesInSwitch", true);
            writer.WriteBoolean("noEmitOnError", true);
            writer.WriteString("newLine", "lf");
            writer.WriteString("rootDir", "..");
            writer.WriteString("outDir", ".");
            writer.WriteStartArray("types");
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.WriteStartArray("files");
            writer.WriteStringValue("tales-lib.d.ts");
            writer.WriteStringValue("tales.d.ts");
            foreach (string file in scripts.Files)
            {
                writer.WriteStringValue("../" + file[(ModuleScripts.Directory.Length + 1)..]);
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray()) + "\n";
    }

    private static string Key(string directory, ModuleScripts scripts, string declarations, string tsconfig)
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (string part in new[] { TalesVersion.Text, ScriptDeclarations.TypeScriptPackage, ScriptDeclarations.Library, declarations, tsconfig })
        {
            hash.AppendData(Encoding.UTF8.GetBytes(part + "\0"));
        }

        foreach (string file in scripts.Files)
        {
            string path = Path.Combine(directory, file);
            hash.AppendData(Encoding.UTF8.GetBytes(file + "\0"));
            hash.AppendData(File.Exists(path) ? File.ReadAllBytes(path) : []);
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    [GeneratedRegex(@"^(?<file>.+?)\((?<line>\d+),(?<column>\d+)\): error (?<code>TS\d+): (?<message>.*)$")]
    private static partial Regex DiagnosticLine();
}
