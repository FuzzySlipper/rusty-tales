using System.Globalization;
using System.Text.Json;
using RustyTales.Core.Authoring;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Sdk;

namespace RustyTales.Cli;

/// <summary>
/// <c>tales attachment</c>: inspect, list, and directly nudge decoupled
/// equipment attachment definitions (<c>offset</c>, <c>rotation</c>,
/// <c>scale</c>, <c>pivot</c>, <c>height</c>, <c>socket</c>, <c>fx</c>, <c>fx_offset</c>).
/// </summary>
internal static class AttachmentCommand
{
    public const string Usage = """
        Usage:
          tales attachment list <module> [--modules <dir>]... [--extension <id>]... [--json]
          tales attachment inspect <module> <id> [--modules <dir>]... [--extension <id>]... [--json]
          tales attachment nudge <module> <id> [--offset x,y,z] [--rotation p,y,r] [--scale s] [--pivot u,v] [--height h] [--socket name] [--hand-pose auto|fist|open|hidden] [--fx id|none] [--fx-offset x,y,z] [--modules <dir>]... [--extension <id>]... [--json]
        """;

    public static int Run(IEnumerable<string> rawArgs, Output output, string workingDirectory, DomainRegistry domains)
    {
        List<string> args = rawArgs.ToList();
        if (args.Count == 0)
        {
            output.Line(Usage);
            return TalesCli.Usage;
        }

        string sub = args[0];
        List<string> rest = args.Skip(1).ToList();
        return sub switch
        {
            "list" => ListAttachments(rest, output, workingDirectory, domains),
            "inspect" => InspectAttachment(rest, output, workingDirectory, domains),
            "nudge" => NudgeAttachment(rest, output, workingDirectory, domains),
            _ => Unknown(sub, output),
        };
    }

    private static int Unknown(string sub, Output output)
    {
        output.UsageError($"Unknown attachment subcommand '{sub}'. Use `list`, `inspect`, or `nudge`.");
        return TalesCli.Usage;
    }

    private static int ListAttachments(List<string> args, Output output, string workingDirectory, DomainRegistry domains)
    {
        (string? moduleArg, List<string> searchDirs, List<string> extensions, List<string> extra) = ExtractCommon(args, workingDirectory);
        if (moduleArg is null || extra.Count > 0)
        {
            output.UsageError("Usage: tales attachment list <module> [--modules <dir>]... [--extension <id>]... [--json]");
            return TalesCli.Usage;
        }

        ModuleSet set = ModuleSets.Load(moduleArg, ModuleSets.WithSiblings(moduleArg, searchDirs), domains, extensions);
        if (set.Rules is not RuleSet rules)
        {
            output.WriteDiagnostics(set.Diagnostics);
            return TalesCli.Invalid;
        }

        List<object> items = rules.OfType(DefinitionTypes.Attachment)
            .OrderBy(d => d.QualifiedId, StringComparer.Ordinal)
            .Select(BuildSummary)
            .ToList();

        if (output.Json)
        {
            output.WriteJson(new { ok = set.Diagnostics.Count == 0, count = items.Count, attachments = items });
            return TalesCli.Ok;
        }

        if (items.Count == 0)
        {
            output.Line("No attachments declared in this module set.");
            return TalesCli.Ok;
        }

        foreach (Definition att in rules.OfType(DefinitionTypes.Attachment).OrderBy(d => d.QualifiedId, StringComparer.Ordinal))
        {
            string socket = att.Json.GetProperty("socket").GetString()!;
            string media = att.Json.TryGetProperty("sprite", out _) ? "sprite" : att.Json.TryGetProperty("mesh", out _) ? "mesh" : "vdtm";
            string fx = att.Json.TryGetProperty("fx", out JsonElement fxEl) ? $" fx={fxEl.GetString()}" : "";
            output.Line($"{att.QualifiedId}  socket={socket}  media={media}{fx}  ({att.File})");
        }

        return TalesCli.Ok;
    }

    private static int InspectAttachment(List<string> args, Output output, string workingDirectory, DomainRegistry domains)
    {
        (string? moduleArg, List<string> searchDirs, List<string> extensions, List<string> extra) = ExtractCommon(args, workingDirectory);
        if (moduleArg is null || extra.Count != 1)
        {
            output.UsageError("Usage: tales attachment inspect <module> <id> [--modules <dir>]... [--extension <id>]... [--json]");
            return TalesCli.Usage;
        }

        ModuleSet set = ModuleSets.Load(moduleArg, ModuleSets.WithSiblings(moduleArg, searchDirs), domains, extensions);
        if (set.Rules is not RuleSet rules)
        {
            output.WriteDiagnostics(set.Diagnostics);
            return TalesCli.Invalid;
        }

        Definition? att = FindAttachment(rules, extra[0]);
        if (att is null)
        {
            output.UsageError($"No attachment '{extra[0]}' found in module set.");
            return TalesCli.Invalid;
        }

        if (output.Json)
        {
            output.WriteJson(BuildSummary(att));
            return TalesCli.Ok;
        }

        output.Line($"{att.QualifiedId} ({att.File})");
        output.Line(JsonSerializer.Serialize(att.Json, new JsonSerializerOptions { WriteIndented = true }));
        return TalesCli.Ok;
    }

    private static int NudgeAttachment(List<string> args, Output output, string workingDirectory, DomainRegistry domains)
    {
        string? moduleArg = null;
        string? idArg = null;
        List<string> searchDirs = [];
        List<string> extensions = [];
        string? socket = null;
        double[]? offset = null;
        double[]? rotation = null;
        double? scale = null;
        double[]? pivot = null;
        double? height = null;
        string? handPose = null;
        string? fx = null;
        bool clearFx = false;
        double[]? fxOffset = null;

        for (int i = 0; i < args.Count; i++)
        {
            string a = args[i];
            if (a == "--modules" && i + 1 < args.Count)
            {
                searchDirs.Add(Path.GetFullPath(args[++i], workingDirectory));
            }
            else if (args[i] == "--extension" && i + 1 < args.Count)
            {
                extensions.AddRange(ModuleSets.Extensions(args[++i]));
            }
            else if (a == "--socket" && i + 1 < args.Count)
            {
                socket = args[++i];
            }
            else if (a == "--offset" && i + 1 < args.Count)
            {
                if (!TryParseVector(args[++i], 3, out offset))
                {
                    output.UsageError("--offset expects three comma-separated numbers: x,y,z");
                    return TalesCli.Usage;
                }
            }
            else if (a == "--rotation" && i + 1 < args.Count)
            {
                if (!TryParseVector(args[++i], 3, out rotation))
                {
                    output.UsageError("--rotation expects three comma-separated degrees: pitch,yaw,roll");
                    return TalesCli.Usage;
                }
            }
            else if (a == "--pivot" && i + 1 < args.Count)
            {
                if (!TryParseVector(args[++i], 2, out pivot))
                {
                    output.UsageError("--pivot expects two comma-separated numbers in 0..1: u,v");
                    return TalesCli.Usage;
                }
            }
            else if (a == "--fx-offset" && i + 1 < args.Count)
            {
                if (!TryParseVector(args[++i], 3, out fxOffset))
                {
                    output.UsageError("--fx-offset expects three comma-separated numbers: x,y,z");
                    return TalesCli.Usage;
                }
            }
            else if (a == "--scale" && i + 1 < args.Count)
            {
                if (!double.TryParse(args[++i], NumberStyles.Float, CultureInfo.InvariantCulture, out double sc))
                {
                    output.UsageError("--scale expects a positive number.");
                    return TalesCli.Usage;
                }

                scale = sc;
            }
            else if (a == "--height" && i + 1 < args.Count)
            {
                if (!double.TryParse(args[++i], NumberStyles.Float, CultureInfo.InvariantCulture, out double h))
                {
                    output.UsageError("--height expects a positive number.");
                    return TalesCli.Usage;
                }

                height = h;
            }
            else if (a == "--hand-pose" && i + 1 < args.Count)
            {
                handPose = args[++i];
            }
            else if (a == "--fx" && i + 1 < args.Count)
            {
                string val = args[++i];
                if (val.Equals("none", StringComparison.OrdinalIgnoreCase) || val.Length == 0)
                {
                    clearFx = true;
                }
                else
                {
                    fx = val;
                }
            }
            else if (a == "--json")
            {
                continue;
            }
            else if (a.StartsWith('-'))
            {
                output.UsageError($"Unknown option '{a}'.");
                return TalesCli.Usage;
            }
            else if (moduleArg is null)
            {
                moduleArg = Path.GetFullPath(a, workingDirectory);
            }
            else if (idArg is null)
            {
                idArg = a;
            }
            else
            {
                output.UsageError($"Unexpected argument '{a}'.");
                return TalesCli.Usage;
            }
        }

        if (moduleArg is null || idArg is null)
        {
            output.UsageError("Usage: tales attachment nudge <module> <id> [--offset x,y,z] [--rotation p,y,r] [--scale s] ...");
            return TalesCli.Usage;
        }

        ModuleSet set = ModuleSets.Load(moduleArg, ModuleSets.WithSiblings(moduleArg, searchDirs), domains, extensions);
        if (set.Rules is not RuleSet rules)
        {
            output.WriteDiagnostics(set.Diagnostics);
            return TalesCli.Invalid;
        }

        Definition? att = FindAttachment(rules, idArg);
        if (att is null)
        {
            output.UsageError($"No attachment '{idArg}' found in module set.");
            return TalesCli.Invalid;
        }

        string? problem = AttachmentEditor.Nudge(att.File, att.Id, new AttachmentNudge(socket, offset, rotation, scale, pivot, height, handPose, fx, clearFx, fxOffset));
        if (problem is not null)
        {
            output.UsageError(problem);
            return TalesCli.Invalid;
        }

        ModuleSet reloaded = ModuleSets.Load(moduleArg, ModuleSets.WithSiblings(moduleArg, searchDirs), domains, extensions);
        Definition? updated = reloaded.Rules is RuleSet r ? FindAttachment(r, att.QualifiedId) : null;
        if (output.Json)
        {
            output.WriteJson(new
            {
                ok = reloaded.Diagnostics.Count == 0,
                attachment = updated is not null ? BuildSummary(updated) : null,
                diagnostics = reloaded.Diagnostics,
            });
            return reloaded.Diagnostics.Count == 0 ? TalesCli.Ok : TalesCli.Invalid;
        }

        if (reloaded.Diagnostics.Count > 0)
        {
            output.WriteDiagnostics(reloaded.Diagnostics);
            return TalesCli.Invalid;
        }

        output.Line($"Updated {att.QualifiedId} in {att.File}.");
        return TalesCli.Ok;
    }

    private static (string? ModulePath, List<string> SearchDirs, List<string> Extensions, List<string> Positionals) ExtractCommon(List<string> args, string workingDirectory)
    {
        string? modulePath = null;
        List<string> searchDirs = [];
        List<string> extensions = [];
        List<string> positionals = [];
        for (int i = 0; i < args.Count; i++)
        {
            if (args[i] == "--json")
            {
                continue;
            }
            else if (args[i] == "--modules" && i + 1 < args.Count)
            {
                searchDirs.Add(Path.GetFullPath(args[++i], workingDirectory));
            }
            else if (args[i] == "--extension" && i + 1 < args.Count)
            {
                extensions.AddRange(ModuleSets.Extensions(args[++i]));
            }
            else if (modulePath is null)
            {
                modulePath = Path.GetFullPath(args[i], workingDirectory);
            }
            else
            {
                positionals.Add(args[i]);
            }
        }

        return (modulePath, searchDirs, extensions, positionals);
    }

    private static Definition? FindAttachment(RuleSet rules, string query) =>
        rules.OfType(DefinitionTypes.Attachment)
            .FirstOrDefault(d => string.Equals(d.QualifiedId, query, StringComparison.Ordinal) || string.Equals(d.Id, query, StringComparison.Ordinal));

    private static object BuildSummary(Definition att)
    {
        JsonElement j = att.Json;
        return new
        {
            id = att.QualifiedId,
            localId = att.Id,
            module = att.Module,
            file = att.File,
            name = j.TryGetProperty("name", out JsonElement n) ? n.GetString() : att.Id,
            socket = j.GetProperty("socket").GetString(),
            media = j.TryGetProperty("sprite", out _) ? "sprite" : j.TryGetProperty("mesh", out _) ? "mesh" : "vdtm",
            sprite = j.TryGetProperty("sprite", out JsonElement sp) ? sp.GetString() : null,
            mesh = j.TryGetProperty("mesh", out JsonElement m) ? m.GetString() : null,
            vdtm = j.TryGetProperty("vdtm", out JsonElement v) ? v.GetString() : null,
            height = j.TryGetProperty("height", out JsonElement h) ? h.GetDouble() : 0.45,
            scale = j.TryGetProperty("scale", out JsonElement sc) ? sc.GetDouble() : 1.0,
            pivot = j.TryGetProperty("pivot", out JsonElement p) ? new[] { p[0].GetDouble(), p[1].GetDouble() } : new[] { 0.5, 0.25 },
            offset = j.TryGetProperty("offset", out JsonElement o) ? new[] { o[0].GetDouble(), o[1].GetDouble(), o[2].GetDouble() } : new[] { 0.0, 0.0, 0.0 },
            rotation = j.TryGetProperty("rotation", out JsonElement r) ? new[] { r[0].GetDouble(), r[1].GetDouble(), r[2].GetDouble() } : new[] { 0.0, 0.0, 0.0 },
            handPose = j.TryGetProperty("hand_pose", out JsonElement hp) ? hp.GetString() : "auto",
            fx = j.TryGetProperty("fx", out JsonElement fxEl) ? fxEl.GetString() : null,
            fxOffset = j.TryGetProperty("fx_offset", out JsonElement fo) ? new[] { fo[0].GetDouble(), fo[1].GetDouble(), fo[2].GetDouble() } : new[] { 0.0, 0.18, 0.0 },
        };
    }

    private static bool TryParseVector(string raw, int expectedLength, out double[]? values)
    {
        string[] parts = raw.Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length != expectedLength)
        {
            values = null;
            return false;
        }

        double[] parsed = new double[expectedLength];
        for (int i = 0; i < expectedLength; i++)
        {
            if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out parsed[i]) || double.IsNaN(parsed[i]))
            {
                values = null;
                return false;
            }
        }

        values = parsed;
        return true;
    }
}
