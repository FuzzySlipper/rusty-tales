using System.Globalization;
using System.Text.Json;
using RustyTales.Core.Authoring;
using RustyTales.Kernel.Modules;

namespace RustyTales.Cli;

/// <summary>
/// <c>tales icon</c>: coherent icon authoring, deterministic export, and display-size
/// readability checking (24px–48px silhouette, contrast, sharpness, margin) driven by
/// a module's <c>source/style.json</c> and <c>source/icons/icons.json</c>.
/// </summary>
internal static class IconCommand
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
            "init" => RunInit(rest, output, workingDirectory),
            "export" => RunExport(rest, output, workingDirectory),
            "check" => RunCheck(rest, output, workingDirectory),
            _ => output.UsageError($"Unknown icon subcommand '{sub}'. Use init, export, or check."),
        };
    }

    private static int RunInit(List<string> args, Output output, string workingDirectory)
    {
        if (args.Count == 0 || args[0].StartsWith("--", StringComparison.Ordinal))
        {
            return output.UsageError("Usage: tales icon init <module-dir> [--size 48] [--overwrite] [--json]");
        }

        string moduleDir = ResolvePath(args[0], workingDirectory);
        int? explicitSize = null;
        bool overwrite = false;
        for (int i = 1; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--size" when i + 1 < args.Count && int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int sz) && sz >= 8:
                    explicitSize = sz;
                    break;
                case "--overwrite":
                    overwrite = true;
                    break;
                default:
                    return output.UsageError($"Unknown or incomplete option '{args[i]}'.");
            }
        }

        StyleProfileResult styleResult = StyleProfileReader.Load(moduleDir);
        StyleProfile? style = styleResult.Profile;
        int exportSize = explicitSize ?? style?.TexelDensity?.IconPx ?? 48;
        string sampling = style?.Sampling ?? "nearest";

        string specDir = Path.Combine(moduleDir, "source", "icons");
        string specPath = Path.Combine(specDir, "icons.json");
        if (File.Exists(specPath) && !overwrite)
        {
            return output.UsageError($"'{specPath}' already exists. Pass --overwrite to replace it.");
        }

        Directory.CreateDirectory(Path.Combine(specDir, "paintings"));
        object spec = new
        {
            format = 1,
            style_profile = styleResult.Found ? StyleProfileReader.RelativePath : null,
            export = exportSize,
            display_check_px = Math.Min(32, exportSize),
            sampling,
            margin_ratio = 0.08,
            seeds = new[] { 5101, 5102 },
            prompt_defaults = new
            {
                prefix = style?.Generation?.Prefix ?? "crisp RPG icon, single centered emblem",
                suffix = style?.Generation?.Suffix ?? "transparent background, clear silhouette, no text, no frame",
                unet = style?.Generation?.Unet,
            },
            icons = new Dictionary<string, object>
            {
                ["example_spell"] = new
                {
                    kind = "spell",
                    describe = "glowing arcane rune orb with clean dark outline",
                    source = "paintings/example_spell.png",
                },
            },
            picks = new Dictionary<string, int>(),
        };

        string json = JsonSerializer.Serialize(spec, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(specPath, json + Environment.NewLine);

        if (output.Json)
        {
            output.WriteJson(new { ok = true, file = specPath, exportSize, sampling, styleFound = styleResult.Found });
        }
        else
        {
            output.Line($"Initialized icon spec at {specPath} (export={exportSize}px, sampling={sampling}, style={(styleResult.Found ? style!.Id : "default")})");
        }

        return TalesCli.Ok;
    }

    private static int RunExport(List<string> args, Output output, string workingDirectory)
    {
        if (args.Count == 0 || args[0].StartsWith("--", StringComparison.Ordinal))
        {
            return output.UsageError("Usage: tales icon export <module-dir> [--spec <path>] [--out-dir <dir>] [--size <px>] [--only id1,id2] [--display-size 24] [--nearest|--linear] [--dry-run] [--json]");
        }

        string moduleDir = ResolvePath(args[0], workingDirectory);
        string? specPath = null;
        string? outDir = null;
        int? sizeOverride = null;
        int displaySize = 24;
        bool? nearestOverride = null;
        bool dryRun = false;
        HashSet<string>? only = null;

        for (int i = 1; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--spec" when i + 1 < args.Count:
                    specPath = ResolvePath(args[++i], workingDirectory);
                    break;
                case "--out-dir" when i + 1 < args.Count:
                    outDir = ResolvePath(args[++i], workingDirectory);
                    break;
                case "--size" when i + 1 < args.Count && int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int sz) && sz >= 8:
                    sizeOverride = sz;
                    break;
                case "--display-size" when i + 1 < args.Count && int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int ds) && ds >= 8:
                    displaySize = ds;
                    break;
                case "--only" when i + 1 < args.Count:
                    only = args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
                    break;
                case "--nearest":
                    nearestOverride = true;
                    break;
                case "--linear":
                    nearestOverride = false;
                    break;
                case "--dry-run":
                    dryRun = true;
                    break;
                default:
                    return output.UsageError($"Unknown or incomplete option '{args[i]}'.");
            }
        }

        specPath ??= Path.Combine(moduleDir, "source", "icons", "icons.json");
        outDir ??= Path.Combine(moduleDir, "icons");
        if (!File.Exists(specPath))
        {
            return output.UsageError($"Icon spec not found at '{specPath}'. Run `tales icon init <module-dir>` first.");
        }

        StyleProfileResult styleResult = StyleProfileReader.Load(moduleDir);
        StyleProfile? style = styleResult.Profile;

        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(specPath));
        JsonElement root = doc.RootElement;
        int exportSize = sizeOverride
            ?? (root.TryGetProperty("export", out JsonElement expEl) && expEl.ValueKind == JsonValueKind.Number ? expEl.GetInt32() : (int?)null)
            ?? style?.TexelDensity?.IconPx
            ?? 48;
        string sampling = nearestOverride is true ? "nearest"
            : nearestOverride is false ? "linear"
            : root.TryGetProperty("sampling", out JsonElement sampEl) && sampEl.ValueKind == JsonValueKind.String ? sampEl.GetString()!
            : style?.Sampling ?? "linear";
        bool nearest = string.Equals(sampling, "nearest", StringComparison.OrdinalIgnoreCase);
        double marginRatio = root.TryGetProperty("margin_ratio", out JsonElement margEl) && margEl.ValueKind == JsonValueKind.Number
            ? Math.Clamp(margEl.GetDouble(), 0.0, 0.35)
            : 0.06;

        Dictionary<string, int> picks = new(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("picks", out JsonElement picksEl) && picksEl.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty p in picksEl.EnumerateObject())
            {
                if (p.Value.ValueKind == JsonValueKind.Number)
                {
                    picks[p.Name] = p.Value.GetInt32();
                }
            }
        }

        string specDir = Path.GetDirectoryName(specPath) ?? moduleDir;
        List<object> exported = [];
        List<string> missing = [];

        void ProcessMap(JsonElement mapEl)
        {
            foreach (JsonProperty entry in mapEl.EnumerateObject())
            {
                string id = entry.Name;
                if (only is not null && !only.Contains(id))
                {
                    continue;
                }

                JsonElement obj = entry.Value;
                string? sourceFile = ResolveSourcePainting(specDir, id, obj, picks);
                if (sourceFile is null || !File.Exists(sourceFile))
                {
                    missing.Add(id);
                    continue;
                }

                int targetSize = obj.TryGetProperty("size", out JsonElement itemSz) && itemSz.ValueKind == JsonValueKind.Number
                    ? itemSz.GetInt32()
                    : exportSize;

                PngRgba src = PngRgba.Load(sourceFile);
                PngRgba trimmed = FitCenteredSquare(src, targetSize, marginRatio, nearest);
                IconReadability report = AnalyzeIcon(id, Path.Combine(outDir, $"{id}.png"), trimmed, displaySize);

                if (!dryRun)
                {
                    trimmed.Save(Path.Combine(outDir, $"{id}.png"));
                }

                exported.Add(new
                {
                    id,
                    source = sourceFile,
                    output = Path.Combine(outDir, $"{id}.png"),
                    size = targetSize,
                    sampling,
                    report.DisplaySize,
                    report.OpaqueRatio,
                    report.Contrast,
                    report.Sharpness,
                    report.BorderTouch,
                    report.Flags,
                    ok = report.IsOk,
                });
            }
        }

        if (root.TryGetProperty("icons", out JsonElement iconsMap) && iconsMap.ValueKind == JsonValueKind.Object)
        {
            ProcessMap(iconsMap);
        }

        if (root.TryGetProperty("items", out JsonElement itemsMap) && itemsMap.ValueKind == JsonValueKind.Object)
        {
            ProcessMap(itemsMap);
        }

        if (output.Json)
        {
            output.WriteJson(new
            {
                ok = missing.Count == 0,
                spec = specPath,
                outputDir = outDir,
                exportSize,
                sampling,
                dryRun,
                exportedCount = exported.Count,
                missing,
                icons = exported,
            });
        }
        else
        {
            output.Line($"{(dryRun ? "Dry-run" : "Exported")} {exported.Count} icon(s) -> {outDir} ({exportSize}px, {sampling})");
            if (missing.Count > 0)
            {
                output.Line($"  Missing source paintings: {string.Join(", ", missing)}");
            }
        }

        return missing.Count == 0 ? TalesCli.Ok : TalesCli.Invalid;
    }

    private static int RunCheck(List<string> args, Output output, string workingDirectory)
    {
        if (args.Count == 0 || args[0].StartsWith("--", StringComparison.Ordinal))
        {
            return output.UsageError("Usage: tales icon check <module-dir> [--dir icons] [--display-size 24] [--strict] [--json]");
        }

        string moduleDir = ResolvePath(args[0], workingDirectory);
        string subDir = "icons";
        int displaySize = 24;
        bool strict = false;

        for (int i = 1; i < args.Count; i++)
        {
            switch (args[i])
            {
                case "--dir" when i + 1 < args.Count:
                    subDir = args[++i];
                    break;
                case "--display-size" when i + 1 < args.Count && int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int ds) && ds >= 8:
                    displaySize = ds;
                    break;
                case "--strict":
                    strict = true;
                    break;
                default:
                    return output.UsageError($"Unknown or incomplete option '{args[i]}'.");
            }
        }

        string dir = Path.IsPathRooted(subDir) ? subDir : Path.Combine(moduleDir, subDir);
        if (!Directory.Exists(dir))
        {
            return output.UsageError($"Icon directory not found: {dir}");
        }

        string[] files = Directory.GetFiles(dir, "*.png", SearchOption.TopDirectoryOnly)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        List<IconReadability> results = [];
        foreach (string file in files)
        {
            string id = Path.GetFileNameWithoutExtension(file);
            PngRgba img = PngRgba.Load(file);
            results.Add(AnalyzeIcon(id, file, img, displaySize));
        }

        int flagged = results.Count(r => !r.IsOk);
        if (output.Json)
        {
            output.WriteJson(new
            {
                ok = !strict || flagged == 0,
                directory = dir,
                displaySize,
                total = results.Count,
                passed = results.Count - flagged,
                flagged,
                icons = results.Select(r => new
                {
                    r.Id,
                    r.File,
                    r.Width,
                    r.Height,
                    r.DisplaySize,
                    r.OpaqueRatio,
                    r.Contrast,
                    r.Sharpness,
                    r.BorderTouch,
                    r.Flags,
                    ok = r.IsOk,
                }).ToArray(),
            });
        }
        else
        {
            output.Line($"Checked {results.Count} icon(s) in {dir} at {displaySize}x{displaySize} display scale ({results.Count - flagged} ok, {flagged} flagged):");
            foreach (IconReadability r in results)
            {
                string status = r.IsOk ? "OK" : string.Join(",", r.Flags);
                output.Line($"  {r.Id,-24} {r.Width}x{r.Height}  fill={r.OpaqueRatio:P0}  contrast={r.Contrast:F1}  sharp={r.Sharpness:F1}  [{status}]");
            }
        }

        return strict && flagged > 0 ? TalesCli.Invalid : TalesCli.Ok;
    }

    internal static PngRgba FitCenteredSquare(PngRgba src, int targetSize, double marginRatio, bool nearest)
    {
        int minX = src.Width;
        int maxX = -1;
        int minY = src.Height;
        int maxY = -1;
        for (int y = 0; y < src.Height; y++)
        {
            for (int x = 0; x < src.Width; x++)
            {
                if (src.Pixels[(((y * src.Width) + x) * 4) + 3] > 16)
                {
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
        }

        if (maxX < minX || maxY < minY)
        {
            return src.Resize(targetSize, targetSize, nearest);
        }

        int bw = maxX - minX + 1;
        int bh = maxY - minY + 1;
        // If already full-bleed opaque tile/emblem, resize directly without adding transparent margins.
        if (bw >= src.Width - 2 && bh >= src.Height - 2)
        {
            return src.Resize(targetSize, targetSize, nearest);
        }

        int pad = Math.Max(1, (int)Math.Round(Math.Max(bw, bh) * marginRatio));
        int side = Math.Max(bw, bh) + (pad * 2);
        PngRgba square = new(side, side);
        int ox = (side - bw) / 2;
        int oy = (side - bh) / 2;
        for (int y = 0; y < bh; y++)
        {
            Buffer.BlockCopy(src.Pixels, ((((minY + y) * src.Width) + minX) * 4), square.Pixels, ((((oy + y) * side) + ox) * 4), bw * 4);
        }

        return square.Resize(targetSize, targetSize, nearest);
    }

    internal static IconReadability AnalyzeIcon(string id, string file, PngRgba img, int displaySize)
    {
        PngRgba sample = img.Width == displaySize && img.Height == displaySize
            ? img
            : img.Resize(displaySize, displaySize, nearest: false);
        int w = sample.Width;
        int h = sample.Height;
        int total = w * h;
        int opaqueCount = 0;
        double sumLum = 0;
        double sumLumSq = 0;
        double edgeGradSum = 0;
        int edgeCount = 0;
        int borderTotal = 0;
        int borderOpaque = 0;

        double[] lumGrid = new double[total];
        byte[] alphaGrid = new byte[total];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                int p = (y * w) + x;
                int i = p * 4;
                byte a = sample.Pixels[i + 3];
                alphaGrid[p] = a;
                double lum = (0.299 * sample.Pixels[i]) + (0.587 * sample.Pixels[i + 1]) + (0.114 * sample.Pixels[i + 2]);
                lumGrid[p] = lum;
                if (a > 24)
                {
                    opaqueCount++;
                    sumLum += lum;
                    sumLumSq += lum * lum;
                }

                if (x == 0 || y == 0 || x == w - 1 || y == h - 1)
                {
                    borderTotal++;
                    if (a > 24)
                    {
                        borderOpaque++;
                    }
                }
            }
        }

        for (int y = 1; y < h - 1; y++)
        {
            for (int x = 1; x < w - 1; x++)
            {
                int p = (y * w) + x;
                double dx = Math.Abs(lumGrid[p + 1] - lumGrid[p - 1]) + Math.Abs(alphaGrid[p + 1] - alphaGrid[p - 1]) * 0.5;
                double dy = Math.Abs(lumGrid[p + w] - lumGrid[p - w]) + Math.Abs(alphaGrid[p + w] - alphaGrid[p - w]) * 0.5;
                double g = Math.Sqrt((dx * dx) + (dy * dy));
                if (g > 12.0)
                {
                    edgeGradSum += g;
                    edgeCount++;
                }
            }
        }

        double opaqueRatio = total > 0 ? (double)opaqueCount / total : 0;
        double meanLum = opaqueCount > 0 ? sumLum / opaqueCount : 0;
        double variance = opaqueCount > 0 ? Math.Max(0, (sumLumSq / opaqueCount) - (meanLum * meanLum)) : 0;
        double contrast = Math.Sqrt(variance);
        double sharpness = edgeCount > 0 ? edgeGradSum / edgeCount : 0;
        double borderTouch = borderTotal > 0 ? (double)borderOpaque / borderTotal : 0;

        List<string> flags = [];
        if (opaqueCount == 0)
        {
            flags.Add("empty");
        }
        else
        {
            if (opaqueRatio < 0.08)
            {
                flags.Add("too-sparse");
            }

            if (contrast < 16.0)
            {
                flags.Add("low-contrast");
            }

            if (sharpness < 14.0)
            {
                flags.Add("soft-silhouette");
            }

            if (borderTouch > 0.65 && opaqueRatio < 0.92)
            {
                flags.Add("clipped-edge");
            }
        }

        return new IconReadability(
            id,
            file,
            img.Width,
            img.Height,
            displaySize,
            Math.Round(opaqueRatio, 3),
            Math.Round(contrast, 1),
            Math.Round(sharpness, 1),
            Math.Round(borderTouch, 3),
            flags);
    }

    private static string? ResolveSourcePainting(string specDir, string id, JsonElement obj, Dictionary<string, int> picks)
    {
        if (obj.TryGetProperty("source", out JsonElement srcEl) && srcEl.ValueKind == JsonValueKind.String)
        {
            string rel = srcEl.GetString()!;
            return Path.IsPathRooted(rel) ? rel : Path.GetFullPath(Path.Combine(specDir, rel));
        }

        string paintingsDir = Path.Combine(specDir, "paintings");
        if (picks.TryGetValue(id, out int seed))
        {
            string seeded = Path.Combine(paintingsDir, $"{id}_{seed}.png");
            if (File.Exists(seeded))
            {
                return seeded;
            }
        }

        string plain = Path.Combine(paintingsDir, $"{id}.png");
        if (File.Exists(plain))
        {
            return plain;
        }

        if (Directory.Exists(paintingsDir))
        {
            return Directory.GetFiles(paintingsDir, $"{id}_*.png")
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
        }

        return null;
    }

    private static string ResolvePath(string path, string workingDirectory) =>
        Path.IsPathRooted(path) ? path : Path.GetFullPath(Path.Combine(workingDirectory, path));

    private static void PrintUsage(Output output)
    {
        output.Line("""
            Usage:
              tales icon init <module-dir> [--size 48] [--overwrite] [--json]
                  Scaffolds source/icons/icons.json using defaults from source/style.json.
              tales icon export <module-dir> [--spec <path>] [--out-dir <dir>] [--size <px>]
                                [--only id1,id2] [--display-size 24] [--nearest|--linear] [--dry-run] [--json]
                  Deterministically trims, centers, downscales, and exports icons from source paintings,
                  running display-size silhouette and contrast checks on each exported PNG.
              tales icon check <module-dir> [--dir icons] [--display-size 24] [--strict] [--json]
                  Checks exported icons at display size (24px-48px) for silhouette fill, contrast,
                  edge sharpness, and clipping.
            """);
    }

    internal sealed record IconReadability(
        string Id,
        string File,
        int Width,
        int Height,
        int DisplaySize,
        double OpaqueRatio,
        double Contrast,
        double Sharpness,
        double BorderTouch,
        IReadOnlyList<string> Flags)
    {
        public bool IsOk => Flags.Count == 0;
    }
}
