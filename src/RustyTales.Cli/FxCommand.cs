using System.Text.Json;
using RustyTales.Core.Authoring;
using RustyTales.Kernel.Modules;

namespace RustyTales.Cli;

/// <summary>
/// <c>tales fx</c>: authoring, validation, draft selection, human review flag inspection,
/// and deterministic zero-GPU export/rebuild for <c>modules/&lt;id&gt;/source/fx/&lt;fx_id&gt;/</c> workspaces.
/// </summary>
internal static class FxCommand
{
    public static int Run(IEnumerable<string> rawArgs, Output output, string workingDirectory)
    {
        List<string> args = rawArgs.Where(a => a != "--json").ToList();
        if (args.Count == 0 || args[0] is "help" or "--help" or "-h")
        {
            PrintUsage(output);
            return args.Count == 0 ? TalesCli.Usage : TalesCli.Ok;
        }

        string sub = args[0];
        List<string> rest = args.Skip(1).ToList();
        return sub switch
        {
            "new" => RunNew(rest, output, workingDirectory),
            "list" => RunList(rest, output, workingDirectory),
            "validate" => RunValidate(rest, output, workingDirectory),
            "drafts" => RunDrafts(rest, output, workingDirectory),
            "flags" => RunFlags(rest, output, workingDirectory),
            "export" => RunExport(rest, output, workingDirectory),
            "rebuild" => RunRebuild(rest, output, workingDirectory),
            _ => output.UsageError($"Unknown fx subcommand '{sub}'. Use new, list, validate, drafts, flags, export, or rebuild."),
        };
    }

    private static int RunNew(List<string> args, Output output, string workingDirectory)
    {
        if (args.Count < 2 || args[0].StartsWith("--", StringComparison.Ordinal) || args[1].StartsWith("--", StringComparison.Ordinal))
        {
            return output.UsageError("Usage: tales fx new <module-dir> <fx-id> [--template embers|impact|projectile|aura|beam] [--target fx.json] [--name <title>] [--overwrite] [--json]");
        }

        string moduleDir = ResolvePath(args[0], workingDirectory);
        string fxId = args[1];
        string template = "embers";
        string? targetFile = null;
        string? name = null;
        bool overwrite = false;

        for (int i = 2; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--template" when i + 1 < args.Count:
                    template = args[++i];
                    break;
                case "--target" when i + 1 < args.Count:
                    targetFile = args[++i];
                    break;
                case "--name" when i + 1 < args.Count:
                    name = args[++i];
                    break;
                case "--overwrite":
                    overwrite = true;
                    break;
                default:
                    return output.UsageError($"Unknown or incomplete option '{args[i]}'.");
            }
        }

        try
        {
            FxWorkspaceDetail detail = FxWorkspace.Create(moduleDir, fxId, template, targetFile, name, overwrite);
            object payload = new
            {
                ok = true,
                id = detail.Summary.Id,
                name = detail.Summary.Name,
                template,
                workspaceDir = detail.Summary.WorkspaceDir,
                fxFile = detail.Summary.FxFile,
                targetFile = detail.Summary.TargetFile,
                styleApplied = detail.Style?.Id,
            };

            if (output.Json)
            {
                output.WriteJson(payload);
            }
            else
            {
                output.Line($"Created FX workspace '{detail.Summary.Id}' ({template}) at {detail.Summary.WorkspaceDir}");
                output.Line($"  Recipe: {detail.Summary.FxFile}");
                output.Line($"  Target: {detail.Summary.TargetFile}");
                if (detail.Style is not null)
                {
                    output.Line($"  Style:  {detail.Style.Id} (sampling={detail.Style.Sampling})");
                }
            }

            return TalesCli.Ok;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return output.UsageError(ex.Message);
        }
    }

    private static int RunList(List<string> args, Output output, string workingDirectory)
    {
        if (args.Count != 1 || args[0].StartsWith("--", StringComparison.Ordinal))
        {
            return output.UsageError("Usage: tales fx list <module-dir> [--json]");
        }

        string moduleDir = ResolvePath(args[0], workingDirectory);
        IReadOnlyList<FxWorkspaceSummary> items = FxWorkspace.Discover(moduleDir);

        if (output.Json)
        {
            output.WriteJson(new
            {
                ok = true,
                moduleDir,
                count = items.Count,
                workspaces = items,
            });
        }
        else if (items.Count == 0)
        {
            output.Line($"No FX workspaces found under {Path.Combine(moduleDir, "source", "fx")}.");
        }
        else
        {
            output.Line($"FX workspaces in {moduleDir} ({items.Count}):");
            foreach (FxWorkspaceSummary item in items)
            {
                string state = !item.HasExport ? "unexported" : item.IsDirty ? "dirty" : "exported";
                string flags = item.OpenFlags > 0 ? $"  flags={item.OpenFlags} open" : "";
                string drafts = item.DraftCount > 0 ? $"  drafts={item.DraftCount}" : "";
                output.Line($"  {item.Id,-24} [{state,-10}] -> {item.TargetFile,-16} layers(p={item.ParticleLayers},s={item.SpriteLayers},l={item.LightLayers},d={item.DecalLayers}){flags}{drafts}");
            }
        }

        return TalesCli.Ok;
    }

    private static int RunValidate(List<string> args, Output output, string workingDirectory)
    {
        if (args.Count is < 1 or > 2 || args[0].StartsWith("--", StringComparison.Ordinal))
        {
            return output.UsageError("Usage: tales fx validate <module-dir> [<fx-id>] [--json]");
        }

        string moduleDir = ResolvePath(args[0], workingDirectory);
        string? fxId = args.Count == 2 ? args[1] : null;
        IReadOnlyList<FxValidationResult> results = FxWorkspace.Validate(moduleDir, fxId);
        bool allValid = results.All(r => r.IsValid);

        if (output.Json)
        {
            output.WriteJson(new
            {
                ok = allValid,
                moduleDir,
                checkedCount = results.Count,
                results = results.Select(r => new
                {
                    fxId = r.FxId,
                    file = r.FilePath,
                    ok = r.IsValid,
                    diagnostics = r.Diagnostics.Select(d => new
                    {
                        module = d.Module,
                        file = d.File,
                        path = d.JsonPath,
                        rule = d.Rule,
                        message = d.Message,
                    }),
                    advisories = r.Advisories,
                }),
            });
        }
        else if (results.Count == 0)
        {
            output.Line($"No FX workspaces found to validate under {moduleDir}.");
        }
        else
        {
            foreach (FxValidationResult r in results)
            {
                string status = r.IsValid ? "OK" : "INVALID";
                output.Line($"  {r.FxId,-24} {status}  ({r.Diagnostics.Count} errors, {r.Advisories.Count} style advisories)");
                foreach (ModuleDiagnostic d in r.Diagnostics)
                {
                    output.Line($"    ERROR [{d.Rule}] {d.JsonPath}: {d.Message}");
                }

                foreach (StyleAdvisory adv in r.Advisories)
                {
                    output.Line($"    STYLE [{adv.Rule}] {adv.JsonPath}: {adv.Message}");
                }
            }
        }

        return allValid ? TalesCli.Ok : TalesCli.Invalid;
    }

    private static int RunDrafts(List<string> args, Output output, string workingDirectory)
    {
        if (args.Count < 2 || args[0].StartsWith("--", StringComparison.Ordinal) || args[1].StartsWith("--", StringComparison.Ordinal))
        {
            return output.UsageError("Usage: tales fx drafts <module-dir> <fx-id> [--pick <draft-id>] [--note <text>] [--json]");
        }

        string moduleDir = ResolvePath(args[0], workingDirectory);
        string fxId = args[1];
        string? pickId = null;
        string? note = null;

        for (int i = 2; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--pick" when i + 1 < args.Count:
                    pickId = args[++i];
                    break;
                case "--note" when i + 1 < args.Count:
                    note = args[++i];
                    break;
                default:
                    return output.UsageError($"Unknown or incomplete option '{args[i]}'.");
            }
        }

        try
        {
            FxGenerationLog? log = pickId is not null
                ? FxWorkspace.PickDraft(moduleDir, fxId, pickId, note)
                : FxWorkspace.LoadDrafts(moduleDir, fxId);

            if (output.Json)
            {
                output.WriteJson(new
                {
                    ok = true,
                    fxId,
                    found = log is not null,
                    picked = pickId is not null ? log?.Selected : null,
                    generation = log,
                });
            }
            else if (log is null)
            {
                output.Line($"FX '{fxId}' has no generation.json draft history.");
            }
            else
            {
                output.Line($"FX '{fxId}' drafts ({log.Kind}, selected={log.Selected ?? "none"}):");
                foreach (FxDraftCandidate d in log.Drafts)
                {
                    string marker = string.Equals(d.Id, log.Selected, StringComparison.Ordinal) ? "*" : " ";
                    output.Line($"  {marker} {d.Id,-18} [{d.Verdict,-8}] {d.File}  (seed={d.Seed?.ToString() ?? "-"}, round={d.Round?.ToString() ?? "-"})");
                }
            }

            return TalesCli.Ok;
        }
        catch (Exception ex) when (ex is ArgumentException or FileNotFoundException or KeyNotFoundException)
        {
            return output.UsageError(ex.Message);
        }
    }

    private static int RunFlags(List<string> args, Output output, string workingDirectory)
    {
        if (args.Count == 0 || args[0].StartsWith("--", StringComparison.Ordinal))
        {
            return output.UsageError("Usage: tales fx flags <module-dir> [<fx-id>] [--add --tag <tag> --note <text>] [--resolve <flag-id> [--resolution <text>]] [--open] [--json]");
        }

        string moduleDir = ResolvePath(args[0], workingDirectory);
        int idx = 1;
        string? fxId = null;
        if (idx < args.Count && !args[idx].StartsWith("--", StringComparison.Ordinal))
        {
            fxId = args[idx++];
        }

        bool add = false;
        bool openOnly = false;
        string? tag = null;
        string? note = null;
        string? author = null;
        string? resolveId = null;
        string? resolution = null;

        for (; idx < args.Count; idx++)
        {
            switch (args[idx])
            {
                case "--add":
                    add = true;
                    break;
                case "--open":
                    openOnly = true;
                    break;
                case "--tag" when idx + 1 < args.Count:
                    tag = args[++idx];
                    break;
                case "--note" when idx + 1 < args.Count:
                    note = args[++idx];
                    break;
                case "--author" when idx + 1 < args.Count:
                    author = args[++idx];
                    break;
                case "--resolve" when idx + 1 < args.Count:
                    resolveId = args[++idx];
                    break;
                case "--resolution" when idx + 1 < args.Count:
                    resolution = args[++idx];
                    break;
                default:
                    return output.UsageError($"Unknown or incomplete option '{args[idx]}'.");
            }
        }

        try
        {
            if (add)
            {
                if (string.IsNullOrWhiteSpace(fxId))
                {
                    return output.UsageError("Provide <fx-id> when adding a review flag.");
                }

                FxReviewFlag added = FxWorkspace.AddFlag(moduleDir, fxId, tag ?? "", note ?? "", author);
                if (output.Json)
                {
                    output.WriteJson(new { ok = true, fxId, flag = added });
                }
                else
                {
                    output.Line($"Added flag {added.Id} [{added.Tag}] to FX '{fxId}': {added.Note}");
                }

                return TalesCli.Ok;
            }

            if (resolveId is not null)
            {
                if (string.IsNullOrWhiteSpace(fxId))
                {
                    return output.UsageError("Provide <fx-id> when resolving a review flag.");
                }

                FxReviewFlag resolved = FxWorkspace.ResolveFlag(moduleDir, fxId, resolveId, resolution);
                if (output.Json)
                {
                    output.WriteJson(new { ok = true, fxId, flag = resolved });
                }
                else
                {
                    output.Line($"Resolved flag {resolved.Id} on FX '{fxId}': {resolved.Resolution}");
                }

                return TalesCli.Ok;
            }

            List<object> rows = [];
            IEnumerable<string> fxIds = fxId is not null
                ? [fxId]
                : FxWorkspace.Discover(moduleDir).Select(s => s.Id);

            foreach (string id in fxIds)
            {
                foreach (FxReviewFlag flag in FxWorkspace.ListFlags(moduleDir, id))
                {
                    if (openOnly && !string.Equals(flag.Status, "open", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    rows.Add(new
                    {
                        fxId = id,
                        flag.Id,
                        flag.Tag,
                        flag.Note,
                        flag.Status,
                        flag.Author,
                        flag.CreatedAt,
                        flag.ResolvedAt,
                        flag.Resolution,
                    });
                }
            }

            if (output.Json)
            {
                output.WriteJson(new
                {
                    ok = true,
                    moduleDir,
                    fxId,
                    openOnly,
                    count = rows.Count,
                    flags = rows,
                });
            }
            else if (rows.Count == 0)
            {
                output.Line("No matching FX review flags.");
            }
            else
            {
                output.Line($"FX review flags ({rows.Count}):");
                foreach (string id in fxIds)
                {
                    foreach (FxReviewFlag flag in FxWorkspace.ListFlags(moduleDir, id))
                    {
                        if (openOnly && !string.Equals(flag.Status, "open", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        output.Line($"  {id}/{flag.Id} [{flag.Status}] ({flag.Tag}): {flag.Note}");
                    }
                }
            }

            return TalesCli.Ok;
        }
        catch (Exception ex) when (ex is ArgumentException or DirectoryNotFoundException or KeyNotFoundException)
        {
            return output.UsageError(ex.Message);
        }
    }

    private static int RunExport(List<string> args, Output output, string workingDirectory)
    {
        if (args.Count < 2 || args[0].StartsWith("--", StringComparison.Ordinal) || args[1].StartsWith("--", StringComparison.Ordinal))
        {
            return output.UsageError("Usage: tales fx export <module-dir> <fx-id> [--target <file.json>] [--json]");
        }

        string moduleDir = ResolvePath(args[0], workingDirectory);
        string fxId = args[1];
        string? targetFile = null;

        for (int i = 2; i < args.Count; i++)
        {
            if (args[i] == "--target" && i + 1 < args.Count)
            {
                targetFile = args[++i];
            }
            else
            {
                return output.UsageError($"Unknown or incomplete option '{args[i]}'.");
            }
        }

        try
        {
            FxExportResult result = FxWorkspace.Export(moduleDir, fxId, targetFile);
            if (output.Json)
            {
                output.WriteJson(new { ok = true, result });
            }
            else
            {
                string verb = result.CreatedEntry ? "Added" : "Updated";
                output.Line($"{verb} FX '{result.FxId}' in {result.TargetFile} (hash {result.SourceHash[..12]}).");
            }

            return TalesCli.Ok;
        }
        catch (Exception ex) when (ex is ArgumentException or FileNotFoundException or InvalidOperationException)
        {
            return output.UsageError(ex.Message);
        }
    }

    private static int RunRebuild(List<string> args, Output output, string workingDirectory)
    {
        if (args.Count != 1 || args[0].StartsWith("--", StringComparison.Ordinal))
        {
            return output.UsageError("Usage: tales fx rebuild <module-dir> [--json]");
        }

        string moduleDir = ResolvePath(args[0], workingDirectory);
        try
        {
            IReadOnlyList<FxExportResult> results = FxWorkspace.RebuildAll(moduleDir);
            if (output.Json)
            {
                output.WriteJson(new
                {
                    ok = true,
                    moduleDir,
                    count = results.Count,
                    exported = results,
                });
            }
            else if (results.Count == 0)
            {
                output.Line($"No FX workspaces found under {Path.Combine(moduleDir, "source", "fx")}.");
            }
            else
            {
                output.Line($"Rebuilt {results.Count} FX workspace(s) in {moduleDir}:");
                foreach (FxExportResult r in results)
                {
                    output.Line($"  {r.FxId,-24} -> {r.TargetFile} ({r.SourceHash[..12]})");
                }
            }

            return TalesCli.Ok;
        }
        catch (Exception ex) when (ex is ArgumentException or FileNotFoundException or InvalidOperationException)
        {
            return output.UsageError(ex.Message);
        }
    }

    private static string ResolvePath(string raw, string workingDirectory) =>
        Path.IsPathRooted(raw) ? Path.GetFullPath(raw) : Path.GetFullPath(Path.Combine(workingDirectory, raw));

    private static void PrintUsage(Output output)
    {
        output.Line("""
            Usage:
              tales fx new <module-dir> <fx-id> [--template embers|impact|projectile|aura|beam] [--target fx.json] [--name <title>] [--overwrite] [--json]
              tales fx list <module-dir> [--json]
              tales fx validate <module-dir> [<fx-id>] [--json]
              tales fx drafts <module-dir> <fx-id> [--pick <draft-id>] [--note <text>] [--json]
              tales fx flags <module-dir> [<fx-id>] [--add --tag <tag> --note <text>] [--resolve <flag-id> [--resolution <text>]] [--open] [--json]
              tales fx export <module-dir> <fx-id> [--target <file.json>] [--json]
              tales fx rebuild <module-dir> [--json]
            """);
    }
}
