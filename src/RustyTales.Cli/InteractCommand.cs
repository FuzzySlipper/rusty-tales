using System.Text.Json;
using RustyTales.Core.Domains.Systemic;
using RustyTales.Core.Modules;
using RustyTales.Sdk;

namespace RustyTales.Cli;

/// <summary>
/// <c>tales interact explain</c> and <c>tales interact matrix</c>: static authoring
/// introspection for structured interactions (Catala override resolution, lowered inline
/// area-object verb groups, and the Stimuli × Materials/Conditions matrix with blank cells).
/// </summary>
internal static class InteractCommand
{
    public const string Usage = """
        Usage:
          tales interact explain <module-path> --verb <verb> --target <id-or-kind>
                                 [--subject <id-or-kind>] [--target-tags <t1,t2>]
                                 [--subject-tags <t1,t2>] [--target-conditions <c1,c2>]
                                 [--modules <dir>]... [--extension <id>]... [--json]
          tales interact matrix <module-path> [--modules <dir>]... [--extension <id>]... [--json]
        """;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    public static int Run(IEnumerable<string> args, Output output, string workingDirectory, DomainRegistry domains)
    {
        List<string> list = args.ToList();
        if (list.Count == 0 || list[0] is "--help" or "-h")
        {
            output.Line(Usage);
            return list.Count == 0 ? TalesCli.Usage : TalesCli.Ok;
        }

        return list[0] switch
        {
            "explain" => RunExplain(list.Skip(1), output, workingDirectory, domains),
            "matrix" => RunMatrix(list.Skip(1), output, workingDirectory, domains),
            _ => output.UsageError($"Unknown interact subcommand '{list[0]}'. Use `explain` or `matrix`."),
        };
    }

    private static int RunExplain(IEnumerable<string> args, Output output, string workingDirectory, DomainRegistry domains)
    {
        (Arguments parsed, string? error) = Arguments.Parse(
            args,
            ["--verb", "--target", "--subject", "--target-tags", "--subject-tags", "--target-conditions", "--modules", "--extension"],
            []);
        if (error is null && parsed.Positionals.Count != 1)
        {
            error = "Usage: tales interact explain <module-path> --verb <verb> --target <id-or-kind> [--subject <id-or-kind>] [--target-tags a,b] [--subject-tags a,b] [--target-conditions c1,c2] [--modules <dir>]... [--json]";
        }

        string? verb = parsed.Single("--verb");
        string? target = parsed.Single("--target");
        if (error is null && (string.IsNullOrWhiteSpace(verb) || string.IsNullOrWhiteSpace(target)))
        {
            error = "tales interact explain requires --verb <verb> and --target <id-or-kind>.";
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        string path = Path.GetFullPath(parsed.Positionals[0], workingDirectory);
        List<string> searchDirs = parsed.All("--modules").Select(d => Path.GetFullPath(d, workingDirectory)).ToList();
        ModuleSet set = ModuleSets.Load(path, searchDirs, domains, ModuleSets.Extensions(parsed));
        if (set.Rules is null)
        {
            return output.Validated(set);
        }

        string? subject = parsed.Single("--subject");
        HashSet<string>? targetTags = SplitCsv(parsed.Single("--target-tags"));
        HashSet<string>? subjectTags = SplitCsv(parsed.Single("--subject-tags"));
        HashSet<string>? targetConditions = SplitCsv(parsed.Single("--target-conditions"));

        ExplainResult result = InteractionEngine.Explain(set.Rules, verb!, subject, subjectTags, target!, targetTags, targetConditions);

        if (output.Json)
        {
            output.Line(JsonSerializer.Serialize(new
            {
                ok = set.IsValid && result.AmbiguousRuleIds.Count == 0,
                verb = result.Verb,
                subject = result.SubjectSummary,
                target = result.TargetSummary,
                winner = result.WinnerRuleId,
                ambiguous_winners = result.AmbiguousRuleIds,
                candidates = result.Candidates.Select(c => new
                {
                    rule_id = c.RuleId,
                    inline = c.IsLoweredInline,
                    matched = c.Matched,
                    overridden = c.OverriddenByWinner,
                    reason = c.Reason,
                    overrides = c.Overrides,
                }),
                diagnostics = set.Diagnostics.Select(d => new { d.Rule, d.Message, d.Module, d.File, d.JsonPath }),
            }, JsonOptions));
            return set.IsValid && result.AmbiguousRuleIds.Count == 0 ? TalesCli.Ok : TalesCli.Invalid;
        }

        string call = subject is null ? $"{result.Verb} {result.TargetSummary}" : $"{result.Verb} {result.SubjectSummary} -> {result.TargetSummary}";
        output.Line($"Explain: {call}");
        if (result.WinnerRuleId is string winner)
        {
            output.Line($"  Winner: {winner}");
        }
        else if (result.AmbiguousRuleIds.Count > 1)
        {
            output.Line($"  AMBIGUOUS: {string.Join(", ", result.AmbiguousRuleIds)} (declare \"overrides\" to disambiguate)");
        }
        else
        {
            output.Line("  Winner: (none)");
        }

        if (result.Candidates.Count > 0)
        {
            output.Line("  Candidates:");
            foreach (ExplainCandidate c in result.Candidates)
            {
                string status = c.RuleId == result.WinnerRuleId ? "WINNER"
                    : c.OverriddenByWinner ? "OVERRIDDEN"
                    : c.Matched ? "MATCHED"
                    : "SKIP";
                string kindTag = c.IsLoweredInline ? " [inline]" : "";
                string ovTag = c.Overrides.Count > 0 ? $" (overrides: {string.Join(", ", c.Overrides)})" : "";
                output.Line($"    [{status}] {c.RuleId}{kindTag}{ovTag} — {c.Reason}");
            }
        }

        return set.IsValid && result.AmbiguousRuleIds.Count == 0 ? TalesCli.Ok : TalesCli.Invalid;
    }

    private static int RunMatrix(IEnumerable<string> args, Output output, string workingDirectory, DomainRegistry domains)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--modules", "--extension"], []);
        if (error is null && parsed.Positionals.Count != 1)
        {
            error = "Usage: tales interact matrix <module-path> [--modules <dir>]... [--extension <id>]... [--json]";
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        string path = Path.GetFullPath(parsed.Positionals[0], workingDirectory);
        List<string> searchDirs = parsed.All("--modules").Select(d => Path.GetFullPath(d, workingDirectory)).ToList();
        ModuleSet set = ModuleSets.Load(path, searchDirs, domains, ModuleSets.Extensions(parsed));
        if (set.Rules is null)
        {
            return output.Validated(set);
        }

        InteractionMatrix matrix = InteractionEngine.BuildMatrix(set.Rules);
        if (output.Json)
        {
            output.Line(JsonSerializer.Serialize(new
            {
                ok = set.IsValid,
                stimuli = matrix.Stimuli,
                blank_cells = matrix.BlankCells,
                total_cells = matrix.TotalCells,
                rows = matrix.Rows.Select(r => new
                {
                    kind = r.RowKind,
                    id = r.Id,
                    label = r.Label,
                    slot = r.Slot,
                    cells = r.Cells,
                }),
            }, JsonOptions));
            return set.IsValid ? TalesCli.Ok : TalesCli.Invalid;
        }

        output.Line($"Interaction Matrix: {matrix.Stimuli.Count} stimuli x {matrix.Rows.Count} rows ({matrix.BlankCells}/{matrix.TotalCells} blank cells)");
        if (matrix.Stimuli.Count == 0 || matrix.Rows.Count == 0)
        {
            output.Line("  (no declared stimuli or materials/systemic conditions)");
            return set.IsValid ? TalesCli.Ok : TalesCli.Invalid;
        }

        int labelWidth = Math.Max(22, matrix.Rows.Max(r => $"{r.RowKind}:{r.Id}".Length) + 2);
        List<int> colWidths = matrix.Stimuli.Select(stim =>
            Math.Max(stim.Length, matrix.Rows.Max(r => Math.Max(1, r.Cells.TryGetValue(stim, out string? v) && v.Length > 0 ? v.Length : 1))) + 2).ToList();

        string header = "Holder".PadRight(labelWidth) + string.Concat(matrix.Stimuli.Select((s, i) => s.PadRight(colWidths[i])));
        output.Line(header);
        output.Line(new string('-', header.Length));
        foreach (MatrixRow row in matrix.Rows)
        {
            string rowHeader = $"{row.RowKind}:{row.Id}";
            if (row.Slot is not null)
            {
                rowHeader += $"[{row.Slot}]";
            }

            string line = rowHeader.PadRight(labelWidth);
            for (int i = 0; i < matrix.Stimuli.Count; i++)
            {
                string stim = matrix.Stimuli[i];
                string cell = row.Cells.TryGetValue(stim, out string? v) && v.Length > 0 ? v : ".";
                line += cell.PadRight(colWidths[i]);
            }

            output.Line(line);
        }

        return set.IsValid ? TalesCli.Ok : TalesCli.Invalid;
    }

    private static HashSet<string>? SplitCsv(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
}
