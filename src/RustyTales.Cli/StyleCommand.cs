using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Authoring;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;

namespace RustyTales.Cli;

/// <summary>
/// <c>tales style show|validate|init</c>: reads, checks, and scaffolds a module's
/// shared style profile (<c>source/style.json</c>).
/// </summary>
internal static class StyleCommand
{
    public const string Usage = """
        tales style: inspect, validate, or scaffold a module's source/style.json profile.

        Usage:
          tales style show <module-dir> [--json]
              Prints the module's source/style.json (or exits 1 if missing or invalid).
          tales style validate <module-dir> [--modules <dir>]... [--extension <id>]... [--json]
              Validates source/style.json and reports non-fatal asset drift advisories
              (such as assets whose sampling differs from the style default).
          tales style init <module-dir> [--id <id>] [--title <title>] [--sampling nearest|linear] [--overwrite] [--json]
              Writes a starter source/style.json (stays excluded from runtime bundles via .rusty-exclude).
        """;

    public static int Run(IEnumerable<string> args, Output output, string workingDirectory, DomainRegistry domains)
    {
        List<string> list = args.ToList();
        if (list.Count == 0)
        {
            output.Line(Usage);
            return TalesCli.Usage;
        }

        string sub = list[0];
        IEnumerable<string> rest = list.Skip(1);
        return sub switch
        {
            "show" => Show(rest, output, workingDirectory),
            "validate" => Validate(rest, output, workingDirectory, domains),
            "init" => Init(rest, output, workingDirectory),
            _ => output.UsageError($"Unknown style command '{sub}'. Use show, validate or init."),
        };
    }

    private static int Show(IEnumerable<string> args, Output output, string workingDirectory)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, [], []);
        if (error is null && parsed.Positionals.Count != 1)
        {
            error = "Usage: tales style show <module-dir> [--json]";
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        string moduleDir = Path.GetFullPath(parsed.Positionals[0], workingDirectory);
        StyleProfileResult result = StyleProfileReader.Load(moduleDir);
        if (!result.Found)
        {
            if (output.Json)
            {
                output.WriteJson(new { ok = false, found = false, file = result.FilePath, error = "No source/style.json found in module directory." });
            }
            else
            {
                output.Line($"No {StyleProfileReader.RelativePath} found in {moduleDir}. Create one with `tales style init {parsed.Positionals[0]}`.");
            }

            return TalesCli.Invalid;
        }

        if (!result.IsValid)
        {
            output.WriteDiagnostics(result.Diagnostics);
            return TalesCli.Invalid;
        }

        StyleProfile profile = result.Profile!;
        if (output.Json)
        {
            output.WriteJson(new { ok = true, found = true, file = result.FilePath, style = profile });
            return TalesCli.Ok;
        }

        output.Line($"Style: {profile.Title} ({profile.Id})");
        output.Line($"  file: {StyleProfileReader.RelativePath}");
        output.Line($"  sampling: {profile.Sampling}");
        if (!string.IsNullOrWhiteSpace(profile.Description))
        {
            output.Line($"  description: {profile.Description}");
        }

        if (profile.Pixelation is StylePixelation px)
        {
            output.Line($"  pixelation: pixel_art={px.PixelArt.ToString().ToLowerInvariant()}, dither={px.Dither ?? "none"}, outline={px.Outline ?? "none"}, snap_fx_texels={px.SnapFxTexels.ToString().ToLowerInvariant()}");
        }

        if (profile.TexelDensity is StyleTexelDensity td)
        {
            List<string> parts = [];
            if (td.WallPx is int w) parts.Add($"wall={w}px");
            if (td.FigurePx is int f) parts.Add($"figure={f}px");
            if (td.PortraitPx is int p) parts.Add($"portrait={p}px");
            if (td.IconPx is int i) parts.Add($"icon={i}px");
            if (td.TilePx is int t) parts.Add($"tile={t}px");
            if (td.FxPx is int x) parts.Add($"fx={x}px");
            if (parts.Count > 0)
            {
                output.Line($"  texel_density: {string.Join(", ", parts)}");
            }
        }

        if (profile.Lighting is StyleLighting lighting)
        {
            string bloom = lighting.Bloom is StyleBloom b
                ? b.Enabled ? $"bloom=on (threshold={b.Threshold}, intensity={b.Intensity})" : "bloom=off"
                : "bloom=unset";
            output.Line($"  lighting: mood={lighting.Mood ?? "unset"}, temperature={lighting.Temperature ?? "unset"}, {bloom}");
        }

        if (profile.Palette is StylePalette pal)
        {
            int colors = pal.Colors?.Count ?? 0;
            int ramps = pal.Ramps?.Count ?? 0;
            output.Line($"  palette: {colors} color(s), {ramps} ramp(s)");
        }

        if (profile.Generation is StyleGeneration gen)
        {
            output.Line($"  generation: puppet_style={gen.PuppetStyle ?? "none"}, unet={gen.Unet ?? "none"}, loras={gen.Loras?.Count ?? 0}");
        }

        return TalesCli.Ok;
    }

    private static int Validate(IEnumerable<string> args, Output output, string workingDirectory, DomainRegistry domains)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--modules", "--extension"], []);
        if (error is null && parsed.Positionals.Count != 1)
        {
            error = "Usage: tales style validate <module-dir> [--modules <dir>]... [--extension <id>]... [--json]";
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        string moduleDir = Path.GetFullPath(parsed.Positionals[0], workingDirectory);
        StyleProfileResult result = StyleProfileReader.Load(moduleDir);
        if (!result.Found)
        {
            if (output.Json)
            {
                output.WriteJson(new { ok = false, found = false, file = result.FilePath, diagnostics = Array.Empty<object>(), advisories = Array.Empty<object>() });
            }
            else
            {
                output.Line($"error: {moduleDir} has no {StyleProfileReader.RelativePath}.");
            }

            return TalesCli.Invalid;
        }

        if (!result.IsValid)
        {
            output.WriteDiagnostics(result.Diagnostics);
            return TalesCli.Invalid;
        }

        List<StyleAdvisory> advisories = [];
        if (File.Exists(Path.Combine(moduleDir, "module.json")))
        {
            List<string> explicitDirs = parsed.All("--modules").Select(dir => Path.GetFullPath(dir, workingDirectory)).ToList();
            ModuleSet set = ModuleSets.Load(moduleDir, explicitDirs, domains, ModuleSets.Extensions(parsed));
            if (set.Rules is null || !set.IsValid)
            {
                // The assets can't be checked against the style without the module.
                return output.ModuleErrors(set);
            }

            advisories = StyleProfileReader.CheckAssets(result.Profile!, set, set.Root!.Id);
        }

        if (output.Json)
        {
            output.WriteJson(new
            {
                ok = true,
                found = true,
                file = result.FilePath,
                style = result.Profile,
                diagnostics = Array.Empty<object>(),
                advisories,
            });
            return TalesCli.Ok;
        }

        output.Line($"ok: {result.Profile!.Id} ({StyleProfileReader.RelativePath}) is valid.");
        if (advisories.Count > 0)
        {
            output.Line($"Advisories ({advisories.Count}):");
            foreach (StyleAdvisory adv in advisories)
            {
                output.Line($"  [{adv.Rule}] {adv.Message}");
            }
        }

        return TalesCli.Ok;
    }

    private static int Init(IEnumerable<string> args, Output output, string workingDirectory)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, ["--id", "--title", "--sampling"], ["--overwrite"]);
        if (error is null && parsed.Positionals.Count != 1)
        {
            error = "Usage: tales style init <module-dir> [--id <id>] [--title <title>] [--sampling nearest|linear] [--overwrite] [--json]";
        }

        string sampling = parsed.Single("--sampling") ?? Media.SamplingModes[0];
        if (error is null && !Media.SamplingModes.Contains(sampling))
        {
            error = $"--sampling '{sampling}' must be one of: {string.Join(", ", Media.SamplingModes)}.";
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        string moduleDir = Path.GetFullPath(parsed.Positionals[0], workingDirectory);
        string filePath = StyleProfileReader.PathFor(moduleDir);
        if (File.Exists(filePath) && !parsed.Has("--overwrite"))
        {
            return output.UsageError($"{filePath} already exists. Pass --overwrite to replace it.");
        }

        string fallbackId = Path.GetFileName(moduleDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)).ToLowerInvariant();
        string fallbackTitle = $"{fallbackId} style";
        if (File.Exists(Path.Combine(moduleDir, "module.json")) && ManifestReader.Read(moduleDir, []) is ModuleManifest manifest)
        {
            fallbackId = $"{manifest.Id}-style";
            fallbackTitle = $"{manifest.Title} style";
        }

        string id = parsed.Single("--id") ?? fallbackId;
        string title = parsed.Single("--title") ?? fallbackTitle;
        bool pixelArt = sampling == "nearest";

        JsonObject doc = new()
        {
            ["format"] = StyleProfileReader.CurrentFormat,
            ["id"] = id,
            ["title"] = title,
            ["sampling"] = sampling,
            ["texel_density"] = new JsonObject
            {
                ["wall_px"] = 128,
                ["figure_px"] = pixelArt ? 96 : 192,
                ["portrait_px"] = 96,
                ["icon_px"] = pixelArt ? 32 : 96,
                ["tile_px"] = 16,
            },
            ["pixelation"] = new JsonObject
            {
                ["pixel_art"] = pixelArt,
                ["dither"] = pixelArt ? "ordered" : "none",
                ["outline"] = pixelArt ? "black" : "dark-ink",
                ["snap_fx_texels"] = pixelArt,
            },
            ["palette"] = new JsonObject
            {
                ["colors"] = new JsonObject
                {
                    ["ink"] = "#141216",
                    ["highlight"] = "#f0e6d2",
                    ["accent"] = "#d95b2b",
                },
                ["ramps"] = new JsonObject
                {
                    ["fire"] = new JsonArray("#3a120a", "#c94a1f", "#f2a944", "#fff0b8"),
                },
            },
            ["lighting"] = new JsonObject
            {
                ["mood"] = "balanced",
                ["temperature"] = "warm",
                ["ambient_range"] = new JsonArray(0.25, 0.85),
                ["bloom"] = new JsonObject
                {
                    ["enabled"] = !pixelArt,
                    ["threshold"] = 1.05,
                    ["intensity"] = pixelArt ? 0.0 : 0.3,
                },
            },
        };

        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        File.WriteAllText(filePath, doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine);

        StyleProfileResult check = StyleProfileReader.Load(moduleDir);
        if (!check.IsValid)
        {
            output.WriteDiagnostics(check.Diagnostics);
            return TalesCli.Invalid;
        }

        if (output.Json)
        {
            output.WriteJson(new { ok = true, file = filePath, style = check.Profile });
            return TalesCli.Ok;
        }

        output.Line($"Wrote {filePath} ({id}, sampling: {sampling}).");
        return TalesCli.Ok;
    }
}
