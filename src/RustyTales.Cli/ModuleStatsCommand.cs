using System.Diagnostics;
using System.Text;
using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;

namespace RustyTales.Cli;

/// <summary>
/// <c>tales module stats</c>: inspects module disk footprint, JSON line counts,
/// <c>.rusty-exclude</c> hygiene, definition counts, largest areas/parts, and load/validation timing.
/// </summary>
internal static class ModuleStatsCommand
{
    public static readonly CommandOptions Options = new(["--top", "--modules", "--extension"], []);

    public const string Usage = "Usage: tales module stats <path> [--top <n>] [--modules <dir>]... [--extension <id>]... [--json]";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    private static readonly HashSet<string> LineCountExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".json", ".ts", ".js", ".mjs", ".md", ".txt", ".rtmap", ".yaml", ".yml", ".css", ".html",
    };

    private sealed record FileStat(string RelativePath, long Bytes, int? Lines, string Extension);

    private sealed record ExtensionStat(string Extension, int Files, long Bytes, int Lines);

    private sealed record AreaStat(
        string Id,
        string File,
        long JsonBytes,
        int? TilemapWidth,
        int? TilemapHeight,
        int TilemapLayers,
        bool TilemapFileBacked,
        int InlineMeshParts,
        int InlineMeshPrimitives,
        bool BinaryMesh,
        int Actors,
        int Objects,
        int Cells);

    public static int Run(IEnumerable<string> args, Output output, string workingDirectory, DomainRegistry domains)
    {
        (Arguments parsed, string? error) = Arguments.Parse(args, Options);
        if (error is null && parsed.Positionals.Count != 1)
        {
            error = Usage;
        }

        int top = 10;
        if (error is null && parsed.Single("--top") is string topRaw)
        {
            if (!int.TryParse(topRaw, out top) || top < 1 || top > 100)
            {
                error = "--top must be an integer between 1 and 100.";
            }
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        string path = Path.GetFullPath(parsed.Positionals[0], workingDirectory);
        bool isDirectory = Directory.Exists(path);
        bool isFile = File.Exists(path);
        if (!isDirectory && !isFile)
        {
            return output.UsageError($"Module path '{path}' does not exist.");
        }

        // 1. Disk footprint scan (directory or .rpak container).
        Stopwatch scanWatch = Stopwatch.StartNew();
        bool hasRustyExclude = isDirectory && File.Exists(Path.Combine(path, BundleExclusions.FileName));
        bool hasSourceDir = isDirectory && Directory.Exists(Path.Combine(path, "source"));
        List<FileStat> runtimeFiles = [];
        int excludedFileCount = 0;
        long excludedBytes = 0;
        long containerBytes = isFile ? new FileInfo(path).Length : 0;

        if (isDirectory)
        {
            BundleExclusions exclusions = BundleExclusions.Read(path);
            foreach (string file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(path, file).Replace(Path.DirectorySeparatorChar, '/');
                long size = new FileInfo(file).Length;
                if (exclusions.Excludes(rel))
                {
                    excludedFileCount++;
                    excludedBytes += size;
                    continue;
                }

                string ext = Path.GetExtension(file);
                if (string.IsNullOrEmpty(ext))
                {
                    ext = "(none)";
                }
                else
                {
                    ext = ext.ToLowerInvariant();
                }

                int? lines = LineCountExtensions.Contains(ext) && ext != ".rtmap"
                    ? CountLines(file)
                    : null;
                runtimeFiles.Add(new FileStat(rel, size, lines, ext));
            }
        }

        scanWatch.Stop();

        // 2. Module load & validation timing.
        List<string> searchDirs = parsed.All("--modules").Select(d => Path.GetFullPath(d, workingDirectory)).ToList();
        Stopwatch loadWatch = Stopwatch.StartNew();
        ModuleSet set = ModuleSets.Load(path, searchDirs, domains, ModuleSets.Extensions(parsed));
        loadWatch.Stop();

        string moduleId = set.Root?.Id ?? Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
        string moduleKind = set.Root is not null ? ModuleKinds.Name(set.Root.Kind) : "unknown";
        string moduleVersion = set.Root?.Version.ToString() ?? "unknown";

        long runtimeBytes = runtimeFiles.Sum(f => f.Bytes);
        int jsonFiles = runtimeFiles.Count(f => f.Extension == ".json");
        int jsonLines = runtimeFiles.Where(f => f.Extension == ".json").Sum(f => f.Lines ?? 0);

        List<ExtensionStat> byExtension = runtimeFiles
            .GroupBy(f => f.Extension, StringComparer.OrdinalIgnoreCase)
            .Select(g => new ExtensionStat(g.Key, g.Count(), g.Sum(x => x.Bytes), g.Sum(x => x.Lines ?? 0)))
            .OrderByDescending(e => e.Bytes)
            .ToList();

        List<FileStat> largestFiles = runtimeFiles
            .OrderByDescending(f => f.Bytes)
            .Take(top)
            .ToList();

        // 3. Definition counts & largest areas (when rules loaded).
        Dictionary<string, int> rootDefinitionsByType = new(StringComparer.Ordinal);
        Dictionary<string, int> setDefinitionsByType = new(StringComparer.Ordinal);
        List<AreaStat> largestAreas = [];

        if (set.Rules is RuleSet rules)
        {
            foreach (Definition def in rules.Definitions)
            {
                string typeName = def.Type.Name;
                setDefinitionsByType[typeName] = setDefinitionsByType.GetValueOrDefault(typeName) + 1;
                if (def.Module == moduleId)
                {
                    rootDefinitionsByType[typeName] = rootDefinitionsByType.GetValueOrDefault(typeName) + 1;
                }
            }

            foreach (Definition area in rules.OfType(DefinitionTypes.Area).Where(a => a.Module == moduleId))
            {
                largestAreas.Add(MeasureArea(area, rules));
            }

            largestAreas = largestAreas
                .OrderByDescending(a => a.JsonBytes)
                .Take(top)
                .ToList();
        }

        List<string> hints = [];
        if (isDirectory && !hasRustyExclude)
        {
            hints.Add(hasSourceDir
                ? "Missing .rusty-exclude while source/ directory exists: staging and .rpak packing will bundle source/ files. Add `source/**` to .rusty-exclude."
                : "Missing .rusty-exclude: add one with `source/**` and `**/Thumbs.db` to keep non-runtime artifacts out of bundles.");
        }

        int inlineMeshAreas = largestAreas.Count(a => a.InlineMeshParts > 0 && a.InlineMeshPrimitives >= 100);
        if (inlineMeshAreas > 0)
        {
            hints.Add($"{inlineMeshAreas} area(s) carry large inline place_mesh.parts JSON; consider `tales place-mesh compile <module> --write` to pack PRMESH02 binaries.");
        }

        int inlineLargeTilemaps = largestAreas.Count(a => !a.TilemapFileBacked && (a.TilemapWidth ?? 0) * (a.TilemapHeight ?? 0) >= 2048);
        if (inlineLargeTilemaps > 0)
        {
            hints.Add($"{inlineLargeTilemaps} area(s) carry large inline tilemap.layers JSON; consider `tales tilemap pack <module> --write` to pack .rtmap files.");
        }

        int megaJsonFiles = runtimeFiles.Count(f => f.Extension == ".json" && f.Bytes >= 512 * 1024);
        if (megaJsonFiles > 0)
        {
            hints.Add($"{megaJsonFiles} runtime JSON file(s) exceed 512 KB; split monolithic definitions into sharded directories (e.g. areas/<id>.json, events/<topic>.json) for cleaner diffs.");
        }

        if (output.Json)
        {
            output.Line(JsonSerializer.Serialize(new
            {
                ok = set.IsValid,
                module = new
                {
                    id = moduleId,
                    kind = moduleKind,
                    version = moduleVersion,
                    path,
                    source_kind = isDirectory ? "directory" : "container",
                    requires = set.Root?.Requires.Select(r => $"{r.Id}@{r.Range.Text}").ToArray() ?? [],
                    module_set_count = set.LoadOrder.Count,
                },
                timing = new
                {
                    scan_ms = Math.Round(scanWatch.Elapsed.TotalMilliseconds, 1),
                    load_validate_ms = Math.Round(loadWatch.Elapsed.TotalMilliseconds, 1),
                },
                hygiene = new
                {
                    has_rusty_exclude = hasRustyExclude,
                    has_source_dir = hasSourceDir,
                    excluded_files = excludedFileCount,
                    excluded_bytes = excludedBytes,
                },
                disk = new
                {
                    runtime_files = runtimeFiles.Count,
                    runtime_bytes = isDirectory ? runtimeBytes : containerBytes,
                    json_files = jsonFiles,
                    json_lines = jsonLines,
                    by_extension = byExtension.Select(e => new { e.Extension, e.Files, e.Bytes, e.Lines }),
                    largest_files = largestFiles.Select(f => new { path = f.RelativePath, f.Bytes, f.Lines }),
                },
                definitions = new
                {
                    root_total = rootDefinitionsByType.Values.Sum(),
                    root_by_type = rootDefinitionsByType.OrderByDescending(kv => kv.Value).ToDictionary(kv => kv.Key, kv => kv.Value),
                    set_total = setDefinitionsByType.Values.Sum(),
                    set_by_type = setDefinitionsByType.OrderByDescending(kv => kv.Value).ToDictionary(kv => kv.Key, kv => kv.Value),
                },
                largest_areas = largestAreas.Select(a => new
                {
                    a.Id,
                    a.File,
                    a.JsonBytes,
                    tilemap_size = a.TilemapWidth is int w && a.TilemapHeight is int h ? new[] { w, h } : null,
                    a.TilemapLayers,
                    a.TilemapFileBacked,
                    a.InlineMeshParts,
                    a.InlineMeshPrimitives,
                    a.BinaryMesh,
                    a.Actors,
                    a.Objects,
                    a.Cells,
                }),
                diagnostics_count = set.Diagnostics.Count,
                hints,
            }, JsonOptions));
            return TalesCli.Ok;
        }

        output.Line($"Module: {moduleId} ({moduleKind} {moduleVersion}) — {(set.IsValid ? "VALID" : $"INVALID ({set.Diagnostics.Count} diagnostic(s))")}");
        output.Line($"Timing: load+validate {loadWatch.Elapsed.TotalMilliseconds:F0} ms, disk scan {scanWatch.Elapsed.TotalMilliseconds:F0} ms ({set.LoadOrder.Count} module(s) in set)");
        if (isDirectory)
        {
            output.Line($"Disk:   {runtimeFiles.Count} runtime files ({PackAssetsCommand.FormatBytes(runtimeBytes)}), {jsonFiles} JSON files ({jsonLines:N0} lines), {excludedFileCount} excluded ({PackAssetsCommand.FormatBytes(excludedBytes)})");
            output.Line($"Exclude: {(hasRustyExclude ? ".rusty-exclude present" : "MISSING .rusty-exclude")}");
        }
        else
        {
            output.Line($"Disk:   packed container ({PackAssetsCommand.FormatBytes(containerBytes)})");
        }

        if (rootDefinitionsByType.Count > 0)
        {
            string summary = string.Join(", ", rootDefinitionsByType
                .OrderByDescending(kv => kv.Value)
                .Select(kv => $"{kv.Key}={kv.Value}"));
            output.Line($"Defs ({rootDefinitionsByType.Values.Sum()} root / {setDefinitionsByType.Values.Sum()} set): {summary}");
        }

        if (largestFiles.Count > 0)
        {
            output.Line($"Largest runtime files (top {largestFiles.Count}):");
            foreach (FileStat f in largestFiles)
            {
                string linePart = f.Lines is int l ? $", {l:N0} lines" : "";
                output.Line($"  {PackAssetsCommand.FormatBytes(f.Bytes),10}  {f.RelativePath}{linePart}");
            }
        }

        if (largestAreas.Count > 0)
        {
            output.Line($"Largest areas (top {largestAreas.Count}):");
            foreach (AreaStat a in largestAreas)
            {
                string tm = a.TilemapWidth is int w && a.TilemapHeight is int h
                    ? $"{w}x{h}x{a.TilemapLayers}{(a.TilemapFileBacked ? " [file]" : "")}"
                    : "-";
                string pm = a.BinaryMesh
                    ? "prmesh"
                    : a.InlineMeshParts > 0
                        ? $"inline {a.InlineMeshParts}p/{a.InlineMeshPrimitives}prim"
                        : "-";
                output.Line($"  {a.Id,-24} {PackAssetsCommand.FormatBytes(a.JsonBytes),9}  tilemap={tm,-18} mesh={pm,-20} actors={a.Actors} objs={a.Objects} cells={a.Cells}");
            }
        }

        if (hints.Count > 0)
        {
            output.Line("Hints:");
            foreach (string hint in hints)
            {
                output.Line($"  - {hint}");
            }
        }

        return TalesCli.Ok;
    }

    private static AreaStat MeasureArea(Definition area, RuleSet rules)
    {
        long jsonBytes = Encoding.UTF8.GetByteCount(area.Json.GetRawText());
        int? tw = null;
        int? th = null;
        int tLayers = 0;
        bool tFile = false;
        if (rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? resolved))
        {
            tw = resolved.Width;
            th = resolved.Height;
            tLayers = resolved.Layers.Count;
        }

        if (area.Json.TryGetProperty("tilemap", out JsonElement tmEl) && tmEl.ValueKind == JsonValueKind.Object)
        {
            tFile = tmEl.TryGetProperty("layers_file", out _);
        }

        int inlineParts = 0;
        int inlinePrims = 0;
        bool binaryMesh = false;
        if (area.Json.TryGetProperty("place_mesh", out JsonElement pmEl) && pmEl.ValueKind == JsonValueKind.Object)
        {
            binaryMesh = pmEl.TryGetProperty("mesh", out _);
            if (pmEl.TryGetProperty("parts", out JsonElement partsEl) && partsEl.ValueKind == JsonValueKind.Array)
            {
                CountInlineParts(partsEl, ref inlineParts, ref inlinePrims);
            }

            if (pmEl.TryGetProperty("objects", out JsonElement objsEl) && objsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement obj in objsEl.EnumerateArray())
                {
                    if (obj.TryGetProperty("mesh", out _))
                    {
                        binaryMesh = true;
                    }

                    if (obj.TryGetProperty("parts", out JsonElement objParts) && objParts.ValueKind == JsonValueKind.Array)
                    {
                        CountInlineParts(objParts, ref inlineParts, ref inlinePrims);
                    }
                }
            }
        }

        int actors = area.Json.TryGetProperty("characters", out JsonElement aEl) && aEl.ValueKind == JsonValueKind.Array ? aEl.GetArrayLength() : 0;
        int objects = area.Json.TryGetProperty("objects", out JsonElement oEl) && oEl.ValueKind == JsonValueKind.Array ? oEl.GetArrayLength() : 0;
        int cells = area.Json.TryGetProperty("cells", out JsonElement cEl) && cEl.ValueKind == JsonValueKind.Array ? cEl.GetArrayLength() : 0;

        return new AreaStat(area.Id, area.File, jsonBytes, tw, th, tLayers, tFile, inlineParts, inlinePrims, binaryMesh, actors, objects, cells);
    }

    private static void CountInlineParts(JsonElement partsEl, ref int parts, ref int prims)
    {
        foreach (JsonElement part in partsEl.EnumerateArray())
        {
            parts++;
            if (part.TryGetProperty("boxes", out JsonElement b) && b.ValueKind == JsonValueKind.Array)
            {
                prims += b.GetArrayLength();
            }

            if (part.TryGetProperty("quads", out JsonElement q) && q.ValueKind == JsonValueKind.Array)
            {
                prims += q.GetArrayLength();
            }

            if (part.TryGetProperty("ramps", out JsonElement r) && r.ValueKind == JsonValueKind.Array)
            {
                prims += r.GetArrayLength();
            }

            if (part.TryGetProperty("indices", out JsonElement idx) && idx.ValueKind == JsonValueKind.Array)
            {
                prims += idx.GetArrayLength() / 3;
            }
        }
    }

    private static int CountLines(string filePath)
    {
        int lines = 0;
        using StreamReader reader = new(filePath, Encoding.UTF8);
        while (reader.ReadLine() is not null)
        {
            lines++;
        }

        return lines;
    }
}
