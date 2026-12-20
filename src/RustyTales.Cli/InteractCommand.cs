using System.Globalization;
using System.Text.Json;
using Rusty.Engine.Testing;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Domains.Systemic;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Modules;
using RustyTales.Kernel.Random;
using RustyTales.Presentation.Spatial;
using RustyTales.Sdk;

namespace RustyTales.Cli;

/// <summary>
/// <c>tales interact explain</c> and <c>tales interact matrix</c>: dry-run authoring and live-world
/// introspection for structured interactions (target selection, reach/obstruction/transmission exclusions,
/// Catala override resolution, material outcomes, and the Stimuli × Materials/Conditions matrix).
/// Never mutates saved state or draws gameplay RNG.
/// </summary>
internal static class InteractCommand
{
    public const string Usage = """
        Usage:
          tales interact explain <module-path> --verb <verb> --target <id-place-or-kind>
                                 [--subject <id-place-or-kind>] [--target-tags <t1,t2>]
                                 [--subject-tags <t1,t2>] [--target-conditions <c1,c2>]
                                 [--load <save.json>] [--area <area-id>] [--at <x,y>] [--pos <x,y,z>]
                                 [--stimulus <id>] [--amount <n>] [--seed <n>]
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
            [
                "--verb", "--target", "--subject",
                "--target-tags", "--subject-tags", "--target-conditions",
                "--load", "--area", "--at", "--pos", "--stimulus", "--amount", "--seed",
                "--modules", "--extension",
            ],
            []);
        if (error is null && parsed.Positionals.Count != 1)
        {
            error = "Usage: tales interact explain <module-path> --verb <verb> --target <id-place-or-kind> [--subject <id-place-or-kind>] [--load <save.json>] [--area <id>] [--at <x,y>] [--pos <x,y,z>] [--stimulus <id>] [--amount <n>] [--target-tags a,b] [--subject-tags a,b] [--target-conditions c1,c2] [--modules <dir>]... [--json]";
        }

        string? verb = parsed.Single("--verb");
        string? target = parsed.Single("--target");
        if (error is null && (string.IsNullOrWhiteSpace(verb) || string.IsNullOrWhiteSpace(target)))
        {
            error = "tales interact explain requires --verb <verb> and --target <id-place-or-kind>.";
        }

        decimal? amountOverride = null;
        if (error is null && parsed.Single("--amount") is string rawAmount)
        {
            if (!decimal.TryParse(rawAmount, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal parsedAmt) || parsedAmt <= 0m)
            {
                error = $"Invalid --amount '{rawAmount}': expected a positive number.";
            }
            else
            {
                amountOverride = parsedAmt;
            }
        }

        ulong seed = 1;
        if (error is null && parsed.Single("--seed") is string rawSeed)
        {
            if (!ulong.TryParse(rawSeed, NumberStyles.Integer, CultureInfo.InvariantCulture, out seed))
            {
                error = $"Invalid --seed '{rawSeed}': expected a non-negative integer.";
            }
        }

        (int X, int Y)? atOverride = null;
        if (error is null && parsed.Single("--at") is string rawAt)
        {
            string[] parts = rawAt.Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length != 2 || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int ax) || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int ay))
            {
                error = $"Invalid --at '{rawAt}': expected x,y integers.";
            }
            else
            {
                atOverride = (ax, ay);
            }
        }

        (double X, double Y, double Z)? posOverride = null;
        if (error is null && parsed.Single("--pos") is string rawPos)
        {
            string[] parts = rawPos.Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length is < 2 or > 3
                || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double px)
                || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double py))
            {
                error = $"Invalid --pos '{rawPos}': expected x,y[,z] numbers.";
            }
            else
            {
                double pz = 0.0;
                if (parts.Length == 3 && !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out pz))
                {
                    error = $"Invalid --pos '{rawPos}': expected x,y[,z] numbers.";
                }
                else
                {
                    posOverride = (px, py, pz);
                }
            }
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
        string? loadPath = parsed.Single("--load");
        string? areaOverride = parsed.Single("--area");
        string? stimulusOverride = parsed.Single("--stimulus");
        HashSet<string>? targetTags = SplitCsv(parsed.Single("--target-tags"));
        HashSet<string>? subjectTags = SplitCsv(parsed.Single("--subject-tags"));
        HashSet<string>? targetConditions = SplitCsv(parsed.Single("--target-conditions"));

        bool useLiveMode = loadPath is not null
            || areaOverride is not null
            || atOverride is not null
            || posOverride is not null;

        ExplainResult result;
        if (useLiveMode)
        {
            ExplainResult? liveResult = RunLiveExplain(
                set,
                workingDirectory,
                loadPath,
                areaOverride,
                atOverride,
                posOverride,
                seed,
                verb!,
                subject,
                target!,
                stimulusOverride,
                amountOverride,
                out string? liveError);
            if (liveError is not null || liveResult is null)
            {
                return output.UsageError(liveError ?? "Could not initialize campaign for live explain.");
            }

            result = liveResult;
        }
        else
        {
            result = InteractionEngine.Explain(
                set.Rules,
                verb!,
                subject,
                subjectTags,
                target!,
                targetTags,
                targetConditions,
                stimulusOverride,
                amountOverride);
        }

        if (output.Json)
        {
            output.Line(JsonSerializer.Serialize(new
            {
                ok = set.IsValid && result.AmbiguousRuleIds.Count == 0,
                dry_run = true,
                mode = useLiveMode ? "live" : "static",
                verb = result.Verb,
                subject = result.SubjectSummary,
                target = result.TargetSummary,
                selected_place = result.SelectedPlace,
                selected_area = result.SelectedArea,
                target_kind = result.TargetKind,
                winner = result.WinnerRuleId,
                ambiguous_winners = result.AmbiguousRuleIds,
                exclusion_reason = result.ExclusionReason,
                exclusion_detail = result.ExclusionDetail,
                distance = result.Distance,
                obstructed = result.Obstructed,
                transmission = result.Transmission,
                material_outcomes = (result.MaterialOutcomes ?? []).Select(m => new
                {
                    stimulus = m.StimulusId,
                    raw_amount = m.RawAmount,
                    effective_amount = m.EffectiveAmount,
                    materials = m.Materials,
                    applied_conditions = m.AppliedConditions,
                    removed_conditions = m.RemovedConditions,
                    transform_to = m.TransformTo,
                    effects = m.Effects,
                    transmissions = m.Transmissions.Select(t => new
                    {
                        direction = t.Direction,
                        boundary_place = t.BoundaryPlace,
                        target_place = t.TargetPlace,
                        allowed = t.Allowed,
                        status = t.Status,
                        reason = t.Reason,
                    }),
                }),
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
        output.Line($"Explain ({(useLiveMode ? "live dry-run" : "static dry-run")}): {call}");
        if (result.SelectedPlace is not null || result.SelectedArea is not null)
        {
            output.Line($"  Place: {result.SelectedPlace ?? "(none)"}  Area: {result.SelectedArea ?? "(none)"}  Kind: {result.TargetKind ?? "(unknown)"}");
        }

        if (result.Distance is double dist)
        {
            string sightNote = result.Obstructed is bool obs ? (obs ? " [OBSTRUCTED]" : " [clear LOS]") : "";
            output.Line($"  Spatial: distance={dist:0.##}{sightNote}");
        }

        if (result.Transmission is not null)
        {
            output.Line($"  Transmission: {result.Transmission}");
        }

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

        if (result.ExclusionReason is not null)
        {
            output.Line($"  Excluded [{result.ExclusionReason}]: {result.ExclusionDetail ?? result.ExclusionReason}");
        }

        if (result.MaterialOutcomes is { Count: > 0 } outcomes)
        {
            output.Line("  Material outcomes:");
            foreach (StimulusEngine.ExplainMaterialOutcome m in outcomes)
            {
                string mats = m.Materials.Count > 0 ? $" materials=[{string.Join(", ", m.Materials)}]" : "";
                output.Line($"    {m.StimulusId} raw={m.RawAmount:0.##} -> effective={m.EffectiveAmount:0.##}{mats} => {string.Join(", ", m.Effects)}");
                foreach (StimulusEngine.ExplainTransmissionDecision tr in m.Transmissions)
                {
                    output.Line($"      [{tr.Status}] {tr.Direction} {tr.BoundaryPlace} -> {tr.TargetPlace}: {tr.Reason}");
                }
            }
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

    private static ExplainResult? RunLiveExplain(
        ModuleSet set,
        string workingDirectory,
        string? loadPath,
        string? areaOverride,
        (int X, int Y)? atOverride,
        (double X, double Y, double Z)? posOverride,
        ulong seed,
        string verb,
        string? subject,
        string target,
        string? stimulusOverride,
        decimal? amountOverride,
        out string? error)
    {
        error = null;
        RuleSet rules = set.Rules!;
        CampaignState state;

        if (!string.IsNullOrWhiteSpace(loadPath))
        {
            string fullSave = Path.GetFullPath(loadPath, workingDirectory);
            if (!File.Exists(fullSave))
            {
                error = $"Save file not found: {fullSave}";
                return null;
            }

            List<ModuleDiagnostic> loadProblems = [];
            CampaignState? loaded = SaveFile.Read(File.ReadAllBytes(fullSave), fullSave, set, loadProblems);
            if (loaded is null || loadProblems.Count > 0)
            {
                error = $"Failed to load save '{fullSave}': {string.Join("; ", loadProblems.Select(p => p.Message))}";
                return null;
            }

            state = loaded;
        }
        else
        {
            Definition? campaign = rules.OfType(DefinitionTypes.Campaign).FirstOrDefault();
            if (campaign is null)
            {
                error = "Live dry-run explain requires a campaign module (or pass --load <save.json>).";
                return null;
            }

            List<Core.Characters.Character>? party = CampaignRunner.StartingParty(rules, campaign);
            if (party is null || party.Count == 0)
            {
                error = $"Campaign '{campaign.QualifiedId}' has no starting_party; pass --load <save.json> to inspect a saved party.";
                return null;
            }

            state = CampaignRunner.NewState(rules, campaign, party, seed);
        }

        if (!string.IsNullOrWhiteSpace(areaOverride))
        {
            Definition? targetArea = rules.Find(DefinitionTypes.Area, areaOverride, out _);
            if (targetArea is null)
            {
                error = $"Unknown area '{areaOverride}'.";
                return null;
            }

            state.Area = targetArea;
            if (ContinuousAreaConfig.IsContinuous(targetArea))
            {
                ContinuousPoseState pose = ContinuousWorldDomain.StateOf(state.Domains);
                ContinuousAreaConfig cfg = ContinuousAreaConfig.Read(targetArea);
                if (targetArea.Json.TryGetProperty("entries", out JsonElement entries) && entries.EnumerateObject().FirstOrDefault() is JsonProperty firstEntry)
                {
                    pose.Place(targetArea, cfg.EntryPose(targetArea, firstEntry.Value));
                }
                else
                {
                    pose.Place(targetArea, new WorldPose(new WorldPoint(targetArea.QualifiedId, state.X + 0.5, state.Y + 0.5, cfg.Geometry?.FloorZ ?? 0.0), 0.0));
                }

                state.X = (int)Math.Floor(pose.X);
                state.Y = (int)Math.Floor(pose.Y);
                state.Facing = ContinuousAreaConfig.NearestFacing(pose.Yaw);
            }
        }

        if (atOverride is (int ax, int ay))
        {
            state.X = ax;
            state.Y = ay;
            if (ContinuousAreaConfig.IsContinuous(state.Area))
            {
                ContinuousPoseState pose = ContinuousWorldDomain.StateOf(state.Domains);
                pose.X = ax + 0.5;
                pose.Y = ay + 0.5;
                pose.Area = state.Area;
                pose.Active = true;
            }
        }

        if (posOverride is (double px, double py, double pz))
        {
            state.X = (int)Math.Floor(px);
            state.Y = (int)Math.Floor(py);
            if (ContinuousAreaConfig.IsContinuous(state.Area))
            {
                ContinuousPoseState pose = ContinuousWorldDomain.StateOf(state.Domains);
                pose.X = px;
                pose.Y = py;
                pose.Z = pz;
                pose.Area = state.Area;
                pose.Active = true;
            }
        }

        CampaignRunner runner = new(rules, state);
        bool needsSpatial = ContinuousAreaConfig.IsContinuous(state.Area);
        if (needsSpatial)
        {
            using EngineTestHost host = EngineTestHost.Create();
            return host.Call(engine =>
            {
                runner.SpatialBackend = new EngineSpatialBackend(engine.Spatial);
                if (string.IsNullOrWhiteSpace(loadPath))
                {
                    // Ensure continuous pose & initial area conditions are active without mutating any save file.
                    if (ContinuousWorldDomain.Find(state.Domains) is not { Active: true } p || p.Area != state.Area)
                    {
                        ContinuousAreaConfig cfg = ContinuousAreaConfig.Read(state.Area);
                        ContinuousWorldDomain.StateOf(state.Domains).Place(state.Area, new WorldPose(new WorldPoint(state.Area.QualifiedId, state.X + 0.5, state.Y + 0.5, cfg.Geometry?.FloorZ ?? 0.0), (int)state.Facing * 90.0));
                    }

                    SystemicDomain.InitializeCurrentArea(runner);
                }

                return InteractionEngine.ExplainLive(runner, verb, subject, target, stimulusOverride, amountOverride);
            });
        }

        if (string.IsNullOrWhiteSpace(loadPath))
        {
            SystemicDomain.InitializeCurrentArea(runner);
        }

        return InteractionEngine.ExplainLive(runner, verb, subject, target, stimulusOverride, amountOverride);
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
