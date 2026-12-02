using System.Text.Json;
using RustyTales.Core.Authoring.Frua;
using RustyTales.Core.Authoring.Uaf;

namespace RustyTales.Cli;

/// <summary>Implements <c>tales import uaf|frua ...</c> to convert Dungeon Craft (UAF) or FRUA (.DSN) designs into Rusty Tales modules.</summary>
internal static class ImportCommand
{
    private const string Usage =
        "Usage: tales import <uaf|frua> <source-dir> --out <output-dir> [--id <module-id>] [--title <title>] [--base <ruleset>] [--modules <dir>]... [--overwrite] [--json]";

    public static int Run(IEnumerable<string> args, Output printer, string workingDirectory)
    {
        List<string> list = args.ToList();
        if (list.Count == 0 || list[0] is "--help" or "-h" or "help")
        {
            printer.Line(Usage);
            return list.Count == 0 ? TalesCli.Usage : TalesCli.Ok;
        }

        string format = list[0].ToLowerInvariant();
        if (format is not ("uaf" or "frua"))
        {
            return printer.UsageError($"Unknown import format '{list[0]}'. Supported formats: uaf, frua. {Usage}");
        }

        (Arguments parsed, string? error) = Arguments.Parse(
            list.Skip(1),
            ["--out", "--id", "--title", "--base", "--modules"],
            ["--overwrite"]);
        if (error is not null)
        {
            return printer.UsageError(error);
        }

        if (parsed.Positionals.Count != 1)
        {
            return printer.UsageError(Usage);
        }

        string? outArg = parsed.Single("--out");
        if (string.IsNullOrWhiteSpace(outArg))
        {
            return printer.UsageError($"Missing required --out <output-dir>. {Usage}");
        }

        string sourceDir = ResolvePath(workingDirectory, parsed.Positionals[0]);
        string outputDir = ResolvePath(workingDirectory, outArg);
        List<string> searchDirs = parsed.All("--modules").Select(d => ResolvePath(workingDirectory, d)).ToList();

        string defaultModulesDir = Path.Combine(workingDirectory, "modules");
        if (Directory.Exists(defaultModulesDir) && !searchDirs.Contains(defaultModulesDir, StringComparer.OrdinalIgnoreCase))
        {
            searchDirs.Add(defaultModulesDir);
        }

        try
        {
            if (format == "uaf")
            {
                UafConversionReport report = UafImporter.Import(new UafImportOptions
                {
                    SourceDirectory = sourceDir,
                    OutputDirectory = outputDir,
                    ModuleId = parsed.Single("--id"),
                    Title = parsed.Single("--title"),
                    BaseRuleset = parsed.Single("--base"),
                    SearchDirectories = searchDirs,
                    Overwrite = parsed.Has("--overwrite"),
                });

                if (printer.Json)
                {
                    printer.Line(JsonSerializer.Serialize(report, UafImporter.ReportJsonOptions));
                }
                else
                {
                    PrintUafTextReport(printer, report);
                }

                return report.Valid ? TalesCli.Ok : TalesCli.Invalid;
            }
            else
            {
                FruaConversionReport report = FruaImporter.Import(new FruaImportOptions
                {
                    SourceDirectory = sourceDir,
                    OutputDirectory = outputDir,
                    ModuleId = parsed.Single("--id"),
                    Title = parsed.Single("--title"),
                    BaseRuleset = parsed.Single("--base"),
                    SearchDirectories = searchDirs,
                    Overwrite = parsed.Has("--overwrite"),
                });

                if (printer.Json)
                {
                    printer.Line(JsonSerializer.Serialize(report, FruaImporter.ReportJsonOptions));
                }
                else
                {
                    PrintFruaTextReport(printer, report);
                }

                return report.Valid ? TalesCli.Ok : TalesCli.Invalid;
            }
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or IOException or ArgumentException)
        {
            return printer.UsageError(ex.Message);
        }
    }

    private static void PrintUafTextReport(Output printer, UafConversionReport report)
    {
        printer.Line($"Imported Dungeon Craft (UAF) design into {report.OutputDirectory}");
        printer.Line($"  Campaign: {report.CampaignModuleId}");
        printer.Line($"  Ruleset:  {report.RulesetModuleId}{(report.UsesBaseRuleset ? " (base ruleset + extension)" : " (standalone)")}");
        printer.Line($"  Assets:   {report.AssetsModuleId}");
        printer.Line($"  Converted: {report.Counts.Races} races, {report.Counts.Classes} classes, {report.Counts.Items} items, {report.Counts.Monsters} monsters, {report.Counts.Spells} spells");
        printer.Line($"             {report.Counts.Areas} areas, {report.Counts.Events} events, {report.Counts.Encounters} encounters, {report.Counts.LootTables} loot tables, {report.Counts.Variables} variables, {report.Counts.Npcs} NPCs, {report.Counts.Assets} assets, {report.Counts.Figures} figures");
        printer.Line($"  Validation: {(report.Valid ? "OK" : $"FAILED ({report.ValidationDiagnostics.Count} diagnostics)")}");
        if (report.Valid)
        {
            printer.Line($"  Graph:      {report.GraphAreas} areas, {report.GraphEvents} events, {report.GraphDiagnostics.Count} diagnostics");
        }

        if (report.Warnings.Count > 0)
        {
            printer.Line($"  Warnings ({report.Warnings.Count}):");
            foreach (string w in report.Warnings)
            {
                printer.Line($"    - {w}");
            }
        }

        if (report.Todos.Count > 0)
        {
            printer.Line($"  TODOs ({report.Todos.Count}) written to conversion-report.json:");
            foreach (UafTodoItem todo in report.Todos.Take(10))
            {
                printer.Line($"    - [{todo.Kind}] {todo.SourceFile} ({todo.RecordName}): {todo.Reason}");
            }

            if (report.Todos.Count > 10)
            {
                printer.Line($"    ... and {report.Todos.Count - 10} more in conversion-report.json");
            }
        }

        if (!report.Valid)
        {
            foreach (var diag in report.ValidationDiagnostics)
            {
                printer.Line($"  error[{diag.Rule}] {diag.Module} {diag.File} {diag.JsonPath}: {diag.Message}");
            }
        }
    }

    private static void PrintFruaTextReport(Output printer, FruaConversionReport report)
    {
        printer.Line($"Imported FRUA (.DSN) binary design into {report.OutputDirectory}");
        printer.Line($"  Campaign: {report.CampaignModuleId}");
        printer.Line($"  Ruleset:  {report.RulesetModuleId}{(report.UsesBaseRuleset ? " (base ruleset + extension)" : " (standalone)")}");
        printer.Line($"  Assets:   {report.AssetsModuleId}");
        printer.Line($"  Converted: {report.Counts.Areas} areas, {report.Counts.Events} events, {report.Counts.Encounters} encounters, {report.Counts.LootTables} loot tables");
        printer.Line($"             {report.Counts.Items} items ({report.Counts.ItemOverrides} overrides), {report.Counts.Monsters} monsters ({report.Counts.MonsterOverrides} overrides), {report.Counts.Variables} variables, {report.Counts.Npcs} NPCs, {report.Counts.Assets} assets, {report.Counts.Figures} figures");
        printer.Line($"  Validation: {(report.Valid ? "OK" : $"FAILED ({report.ValidationDiagnostics.Count} diagnostics)")}");
        if (report.Valid)
        {
            printer.Line($"  Graph:      {report.GraphAreas} areas, {report.GraphEvents} events, {report.GraphDiagnostics.Count} diagnostics");
        }

        if (report.Warnings.Count > 0)
        {
            printer.Line($"  Warnings ({report.Warnings.Count}):");
            foreach (string w in report.Warnings)
            {
                printer.Line($"    - {w}");
            }
        }

        if (report.Todos.Count > 0)
        {
            printer.Line($"  TODOs ({report.Todos.Count}) written to conversion-report.json:");
            foreach (FruaTodoItem todo in report.Todos.Take(10))
            {
                printer.Line($"    - [{todo.Kind}] {todo.SourceFile} ({todo.RecordName}): {todo.Reason}");
            }

            if (report.Todos.Count > 10)
            {
                printer.Line($"    ... and {report.Todos.Count - 10} more in conversion-report.json");
            }
        }

        if (!report.Valid)
        {
            foreach (var diag in report.ValidationDiagnostics)
            {
                printer.Line($"  error[{diag.Rule}] {diag.Module} {diag.File} {diag.JsonPath}: {diag.Message}");
            }
        }
    }

    private static string ResolvePath(string workingDirectory, string path) =>
        Path.IsPathRooted(path) ? Path.GetFullPath(path) : Path.GetFullPath(Path.Combine(workingDirectory, path));
}
