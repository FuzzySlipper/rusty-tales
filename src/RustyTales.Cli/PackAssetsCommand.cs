using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Grids;
using RustyTales.Sdk;

namespace RustyTales.Cli;

/// <summary>
/// <c>tales place-mesh compile</c> and <c>tales tilemap pack</c>: compile inline JSON geometry
/// and tilemap layers into compact binary <c>PRMESH02</c> / <c>RTMAP01</c> (or plain UTF-8 text)
/// runtime assets so large areas stay small and fast to parse.
/// </summary>
internal static class PackAssetsCommand
{
    public const string PlaceMeshUsage = """
        Usage:
          tales place-mesh compile <module-path> [--area <id>] [--out-dir <rel>]
                                   [--sector-size <cells>] [--active-radius <n>] [--hysteresis-radius <n>]
                                   [--write] [--modules <dir>]... [--extension <id>]... [--json]
        """;

    public const string TilemapUsage = """
        Usage:
          tales tilemap pack <module-path> [--area <id>] [--out-dir <rel>] [--uncompressed | --text]
                             [--write] [--modules <dir>]... [--extension <id>]... [--json]
        """;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    private sealed record CompiledAreaResult(
        string Area,
        string File,
        long InlineBytes,
        long ExistingBinaryBytes,
        long BinaryBytes,
        long SavingsBytes,
        int Parts,
        int Vertices,
        int Triangles,
        int Doors,
        int Switches,
        int Cutaways,
        bool Written,
        IReadOnlyList<string> Warnings,
        JsonObject Binding);

    private sealed record PackedTilemapResult(
        string Area,
        string File,
        string Format,
        int Width,
        int Height,
        int Layers,
        long InlineBytes,
        long PackedBytes,
        long SavingsBytes,
        bool Written,
        object Binding);

    public static int RunPlaceMesh(IEnumerable<string> args, Output output, string workingDirectory, DomainRegistry domains)
    {
        List<string> list = args.ToList();
        if (list.Count == 0)
        {
            output.Line(PlaceMeshUsage);
            return TalesCli.Usage;
        }

        return list[0] switch
        {
            "compile" => RunPlaceMeshCompile(list.Skip(1), output, workingDirectory, domains),
            _ => output.UsageError($"Unknown place-mesh subcommand '{list[0]}'. Use `compile`."),
        };
    }

    public static int RunTilemap(IEnumerable<string> args, Output output, string workingDirectory, DomainRegistry domains)
    {
        List<string> list = args.ToList();
        if (list.Count == 0)
        {
            output.Line(TilemapUsage);
            return TalesCli.Usage;
        }

        return list[0] switch
        {
            "pack" => RunTilemapPack(list.Skip(1), output, workingDirectory, domains),
            _ => output.UsageError($"Unknown tilemap subcommand '{list[0]}'. Use `pack`."),
        };
    }

    private static int RunPlaceMeshCompile(IEnumerable<string> args, Output output, string workingDirectory, DomainRegistry domains)
    {
        (Arguments parsed, string? error) = Arguments.Parse(
            args,
            ["--area", "--out-dir", "--sector-size", "--active-radius", "--hysteresis-radius", "--modules", "--extension"],
            ["--write"]);
        if (error is null && parsed.Positionals.Count != 1)
        {
            error = PlaceMeshUsage.Trim();
        }

        int? sectorSize = null;
        if (error is null && parsed.Single("--sector-size") is string rawSectorSize)
        {
            if (!int.TryParse(rawSectorSize, out int ss) || ss <= 0)
            {
                error = $"--sector-size must be a positive integer (got '{rawSectorSize}').";
            }
            else
            {
                sectorSize = ss;
            }
        }

        int activeRadius = 2;
        if (error is null && parsed.Single("--active-radius") is string rawActiveRadius)
        {
            if (!int.TryParse(rawActiveRadius, out int ar) || ar < 0)
            {
                error = $"--active-radius must be an integer >= 0 (got '{rawActiveRadius}').";
            }
            else
            {
                activeRadius = ar;
            }
        }

        int hysteresisRadius = activeRadius + 1;
        if (error is null && parsed.Single("--hysteresis-radius") is string rawHystRadius)
        {
            if (!int.TryParse(rawHystRadius, out int hr) || hr < activeRadius + 1)
            {
                error = $"--hysteresis-radius must be an integer >= active_radius + 1 ({activeRadius + 1}, got '{rawHystRadius}').";
            }
            else
            {
                hysteresisRadius = hr;
            }
        }

        string defaultOutDir = sectorSize.HasValue ? "sectors" : "meshes";
        string outDir = NormalizeRelativeDir(parsed.Single("--out-dir") ?? defaultOutDir);
        if (error is null && !IsSafeRuntimeRelativeDir(outDir, out string? dirError))
        {
            error = dirError;
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        string modulePath = Path.GetFullPath(parsed.Positionals[0], workingDirectory);
        bool write = parsed.Has("--write");
        if (write && !Directory.Exists(modulePath))
        {
            return output.UsageError("--write requires <module-path> to be a module directory, not a packed .rpak.");
        }

        List<string> searchDirs = parsed.All("--modules").Select(d => Path.GetFullPath(d, workingDirectory)).ToList();
        ModuleSet set = ModuleSets.Load(modulePath, searchDirs, domains, ModuleSets.Extensions(parsed));
        if (set.Rules is null || !set.IsValid)
        {
            return output.ModuleErrors(set);
        }

        if (sectorSize is int sliceSize)
        {
            return RunPlaceMeshSectorCompile(set, modulePath, parsed.Single("--area"), outDir, sliceSize, activeRadius, hysteresisRadius, write, output);
        }

        RuleSet rules = set.Rules;
        string rootId = set.Root!.Id;
        string? areaFilter = parsed.Single("--area");

        List<Definition> candidates = rules.OfType(DefinitionTypes.Area)
            .Where(a => a.Module == rootId
                && a.Json.TryGetProperty("place_mesh", out JsonElement pm)
                && HasInlinePlaceMeshParts(pm)
                && (areaFilter is null || a.Id == areaFilter || a.QualifiedId == areaFilter))
            .OrderBy(a => a.Id, StringComparer.Ordinal)
            .ToList();

        if (areaFilter is not null && candidates.Count == 0)
        {
            return output.UsageError($"No area matching '{areaFilter}' with inline place_mesh.parts was found in module '{rootId}'.");
        }

        List<CompiledAreaResult> areaResults = [];
        long totalSourceBytes = 0;
        long totalInlineBytes = 0;
        long totalBinaryBytes = 0;

        foreach (Definition area in candidates)
        {
            JsonElement pm = area.Json.GetProperty("place_mesh");
            long inlineBytes = MeasureInlinePlaceMeshBytes(pm);
            long existingBinaryBytes = MeasureExistingBinaryBytes(rules, area, pm);
            long sourceBytes = inlineBytes + existingBinaryBytes;
            CompiledPlaceMesh compiled = CompiledPlaceMesh.Build(area, rules);
            PackedPlaceMeshBinary packed = compiled.PackToBinary();
            byte[] binaryBytes = packed.Binary.Write();

            string relFile = string.IsNullOrEmpty(outDir)
                ? $"{area.Id}.prmesh"
                : $"{outDir}/{area.Id}.prmesh";

            if (write)
            {
                string dest = Path.Combine(modulePath, relFile.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.WriteAllBytes(dest, binaryBytes);
            }

            JsonObject binding = BuildPlaceMeshBinding(relFile, compiled, packed);

            totalInlineBytes += inlineBytes;
            totalSourceBytes += sourceBytes;
            totalBinaryBytes += binaryBytes.Length;

            areaResults.Add(new CompiledAreaResult(
                Area: area.Id,
                File: relFile,
                InlineBytes: inlineBytes,
                ExistingBinaryBytes: existingBinaryBytes,
                BinaryBytes: binaryBytes.Length,
                SavingsBytes: sourceBytes - binaryBytes.Length,
                Parts: packed.Binary.Parts.Count,
                Vertices: packed.Binary.Positions.Length,
                Triangles: packed.Binary.Triangles,
                Doors: packed.DoorPartIndices.Count,
                Switches: packed.SwitchPartIndices.Count,
                Cutaways: packed.Cutaways.Count,
                Written: write,
                Warnings: packed.Warnings,
                Binding: binding));
        }

        if (output.Json)
        {
            output.Line(JsonSerializer.Serialize(new
            {
                ok = true,
                module = rootId,
                written = write,
                area_count = areaResults.Count,
                total_inline_bytes = totalInlineBytes,
                total_source_bytes = totalSourceBytes,
                total_binary_bytes = totalBinaryBytes,
                total_savings_bytes = totalSourceBytes - totalBinaryBytes,
                areas = areaResults,
            }, JsonOptions));
            return TalesCli.Ok;
        }

        if (areaResults.Count == 0)
        {
            output.Line($"No areas with inline place_mesh.parts found in module '{rootId}'.");
            return TalesCli.Ok;
        }

        output.Line($"place-mesh compile ({rootId}): {areaResults.Count} area(s) {(write ? "written" : "analyzed (pass --write to emit .prmesh files)")}");
        foreach (CompiledAreaResult item in areaResults)
        {
            long sourceBytes = item.InlineBytes + item.ExistingBinaryBytes;
            string delta = FormatPercentDelta(sourceBytes, item.BinaryBytes);
            output.Line($"  {item.Area,-28} -> {item.File}  ({FormatBytes(sourceBytes)} -> {FormatBytes(item.BinaryBytes)}, {delta}, {item.Parts} parts, {item.Triangles} tris, {item.Cutaways} cutaways)");
            foreach (string warn in item.Warnings)
            {
                output.Line($"    warning: {warn}");
            }
        }

        output.Line($"Total: {FormatBytes(totalSourceBytes)} source -> {FormatBytes(totalBinaryBytes)} PRMESH02 ({FormatPercentDelta(totalSourceBytes, totalBinaryBytes)})");
        return TalesCli.Ok;
    }

    private static int RunPlaceMeshSectorCompile(
        ModuleSet set,
        string modulePath,
        string? areaFilter,
        string outDir,
        int sectorSize,
        int activeRadius,
        int hysteresisRadius,
        bool write,
        Output output)
    {
        RuleSet rules = set.Rules!;
        string rootId = set.Root!.Id;
        List<Definition> candidates = rules.OfType(DefinitionTypes.Area)
            .Where(a => a.Module == rootId
                && a.Json.TryGetProperty("place_mesh", out _)
                && (areaFilter is null || a.Id == areaFilter || a.QualifiedId == areaFilter))
            .OrderBy(a => a.Id, StringComparer.Ordinal)
            .ToList();

        if (areaFilter is not null && candidates.Count == 0)
        {
            return output.UsageError($"No area matching '{areaFilter}' with place_mesh was found in module '{rootId}'.");
        }

        List<object> areaSummaries = [];
        long grandBytes = 0;

        foreach (Definition area in candidates)
        {
            string areaDir = candidates.Count == 1 ? outDir : (string.IsNullOrEmpty(outDir) ? area.Id : $"{outDir}/{area.Id}");
            CompiledPlaceMeshSectors compiled = PlaceMeshSectorWriter.Compile(rules, area, areaDir, sectorSize, activeRadius, hysteresisRadius);
            if (write)
            {
                foreach ((string file, byte[] bytes) in compiled.Files)
                {
                    string dest = Path.Combine(modulePath, file.Replace('/', Path.DirectorySeparatorChar));
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    File.WriteAllBytes(dest, bytes);
                }
            }

            grandBytes += compiled.MeshBytes;
            areaSummaries.Add(new
            {
                area = area.Id,
                manifest = compiled.Manifest,
                sector_size = sectorSize,
                active_radius = activeRadius,
                hysteresis_radius = hysteresisRadius,
                grid = new[] { compiled.GridX, compiled.GridY },
                sectors = compiled.Sectors,
                mesh_sectors = compiled.MeshSectors,
                cell_sectors = compiled.CellSectors,
                total_prmesh_bytes = compiled.MeshBytes,
                written = write,
            });
        }

        if (output.Json)
        {
            output.Line(JsonSerializer.Serialize(new
            {
                ok = true,
                module = rootId,
                written = write,
                sector_size = sectorSize,
                total_prmesh_bytes = grandBytes,
                areas = areaSummaries,
            }, JsonOptions));
            return TalesCli.Ok;
        }

        output.Line($"place-mesh compile --sector-size {sectorSize} ({rootId}): {areaSummaries.Count} area(s) {(write ? "written" : "analyzed (pass --write to emit sector files)")}");
        output.Line($"Total sector PRMESH02: {FormatBytes(grandBytes)}");
        return TalesCli.Ok;
    }

    private static int RunTilemapPack(IEnumerable<string> args, Output output, string workingDirectory, DomainRegistry domains)
    {
        (Arguments parsed, string? error) = Arguments.Parse(
            args,
            ["--area", "--out-dir", "--modules", "--extension"],
            ["--write", "--uncompressed", "--text"]);
        if (error is null && parsed.Positionals.Count != 1)
        {
            error = TilemapUsage.Trim();
        }

        if (error is null && parsed.Has("--uncompressed") && parsed.Has("--text"))
        {
            error = "Pass at most one of --uncompressed or --text.";
        }

        string outDir = NormalizeRelativeDir(parsed.Single("--out-dir") ?? "tilemaps");
        if (error is null && !IsSafeRuntimeRelativeDir(outDir, out string? dirError))
        {
            error = dirError;
        }

        if (error is not null)
        {
            return output.UsageError(error);
        }

        string modulePath = Path.GetFullPath(parsed.Positionals[0], workingDirectory);
        bool write = parsed.Has("--write");
        bool plainText = parsed.Has("--text");
        bool gzip = !parsed.Has("--uncompressed") && !plainText;

        if (write && !Directory.Exists(modulePath))
        {
            return output.UsageError("--write requires <module-path> to be a module directory, not a packed .rpak.");
        }

        List<string> searchDirs = parsed.All("--modules").Select(d => Path.GetFullPath(d, workingDirectory)).ToList();
        ModuleSet set = ModuleSets.Load(modulePath, searchDirs, domains, ModuleSets.Extensions(parsed));
        if (set.Rules is null || !set.IsValid)
        {
            return output.ModuleErrors(set);
        }

        RuleSet rules = set.Rules;
        string rootId = set.Root!.Id;
        string? areaFilter = parsed.Single("--area");

        List<Definition> candidates = rules.OfType(DefinitionTypes.Area)
            .Where(a => a.Module == rootId
                && a.Json.TryGetProperty("tilemap", out JsonElement tm)
                && tm.TryGetProperty("layers", out JsonElement layersEl)
                && layersEl.ValueKind == JsonValueKind.Array
                && (areaFilter is null || a.Id == areaFilter || a.QualifiedId == areaFilter))
            .OrderBy(a => a.Id, StringComparer.Ordinal)
            .ToList();

        if (areaFilter is not null && candidates.Count == 0)
        {
            return output.UsageError($"No area matching '{areaFilter}' with inline tilemap.layers was found in module '{rootId}'.");
        }

        List<PackedTilemapResult> areaResults = [];
        long totalInlineBytes = 0;
        long totalPackedBytes = 0;

        foreach (Definition area in candidates)
        {
            JsonElement tm = area.Json.GetProperty("tilemap");
            JsonElement layersEl = tm.GetProperty("layers");
            long inlineBytes = Encoding.UTF8.GetByteCount(layersEl.GetRawText());

            List<string[]> rawLayers = [];
            foreach (JsonElement layerEl in layersEl.EnumerateArray())
            {
                List<string> rows = [];
                foreach (JsonElement rowEl in layerEl.EnumerateArray())
                {
                    rows.Add(rowEl.GetString()!);
                }

                rawLayers.Add(rows.ToArray());
            }

            int height = rawLayers.Count > 0 ? rawLayers[0].Length : 0;
            int width = height > 0 ? rawLayers[0][0].Length : 0;

            byte[] packedBytes = plainText
                ? Encoding.UTF8.GetBytes(string.Join("\n---\n", rawLayers.Select(rows => string.Join('\n', rows))) + "\n")
                : TilemapBinary.Write(rawLayers, gzip);

            string ext = plainText ? ".txt" : ".rtmap";
            string relFile = string.IsNullOrEmpty(outDir)
                ? $"{area.Id}{ext}"
                : $"{outDir}/{area.Id}{ext}";

            if (write)
            {
                string dest = Path.Combine(modulePath, relFile.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.WriteAllBytes(dest, packedBytes);
            }

            totalInlineBytes += inlineBytes;
            totalPackedBytes += packedBytes.Length;

            areaResults.Add(new PackedTilemapResult(
                Area: area.Id,
                File: relFile,
                Format: plainText ? "text" : (gzip ? "rtmap01-gzip" : "rtmap01"),
                Width: width,
                Height: height,
                Layers: rawLayers.Count,
                InlineBytes: inlineBytes,
                PackedBytes: packedBytes.Length,
                SavingsBytes: inlineBytes - packedBytes.Length,
                Written: write,
                Binding: new
                {
                    layers_file = relFile,
                    size = new[] { width, height },
                }));
        }

        if (output.Json)
        {
            output.Line(JsonSerializer.Serialize(new
            {
                ok = true,
                module = rootId,
                written = write,
                area_count = areaResults.Count,
                total_inline_bytes = totalInlineBytes,
                total_packed_bytes = totalPackedBytes,
                total_savings_bytes = totalInlineBytes - totalPackedBytes,
                areas = areaResults,
            }, JsonOptions));
            return TalesCli.Ok;
        }

        if (areaResults.Count == 0)
        {
            output.Line($"No areas with inline tilemap.layers found in module '{rootId}'.");
            return TalesCli.Ok;
        }

        output.Line($"tilemap pack ({rootId}): {areaResults.Count} area(s) {(write ? "written" : "analyzed (pass --write to emit files)")}");
        foreach (PackedTilemapResult item in areaResults)
        {
            double pct = item.InlineBytes > 0 ? 100.0 * (1.0 - ((double)item.PackedBytes / item.InlineBytes)) : 0;
            output.Line($"  {item.Area,-28} -> {item.File}  ({item.Width}x{item.Height}x{item.Layers}, {FormatBytes(item.InlineBytes)} -> {FormatBytes(item.PackedBytes)}, -{pct:F1}%)");
        }

        double totalPct = totalInlineBytes > 0 ? 100.0 * (1.0 - ((double)totalPackedBytes / totalInlineBytes)) : 0;
        output.Line($"Total: {FormatBytes(totalInlineBytes)} inline JSON -> {FormatBytes(totalPackedBytes)} packed (-{totalPct:F1}%)");
        return TalesCli.Ok;
    }

    private static bool HasInlinePlaceMeshParts(JsonElement pm)
    {
        if (pm.TryGetProperty("parts", out JsonElement partsEl) && partsEl.ValueKind == JsonValueKind.Array && partsEl.GetArrayLength() > 0)
        {
            return true;
        }

        if (pm.TryGetProperty("objects", out JsonElement objectsEl) && objectsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement obj in objectsEl.EnumerateArray())
            {
                if (obj.TryGetProperty("parts", out JsonElement objParts) && objParts.ValueKind == JsonValueKind.Array && objParts.GetArrayLength() > 0)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static long MeasureInlinePlaceMeshBytes(JsonElement pm)
    {
        long bytes = 0;
        if (pm.TryGetProperty("parts", out JsonElement partsEl) && partsEl.ValueKind == JsonValueKind.Array)
        {
            bytes += Encoding.UTF8.GetByteCount(partsEl.GetRawText());
        }

        if (pm.TryGetProperty("objects", out JsonElement objectsEl) && objectsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement obj in objectsEl.EnumerateArray())
            {
                if (obj.TryGetProperty("parts", out JsonElement objParts) && objParts.ValueKind == JsonValueKind.Array)
                {
                    bytes += Encoding.UTF8.GetByteCount(objParts.GetRawText());
                }
            }
        }

        return bytes;
    }

    private static long MeasureExistingBinaryBytes(RuleSet rules, Definition area, JsonElement pm)
    {
        long bytes = 0;
        if (rules.ModuleRules.PlaceMeshes.TryGetValue((area, "$.place_mesh.mesh"), out PlaceMeshBinary? rootBin))
        {
            bytes += EstimateBinarySize(rootBin);
        }

        if (pm.TryGetProperty("objects", out JsonElement objectsEl) && objectsEl.ValueKind == JsonValueKind.Array)
        {
            int count = objectsEl.GetArrayLength();
            for (int i = 0; i < count; i++)
            {
                if (rules.ModuleRules.PlaceMeshes.TryGetValue((area, $"$.place_mesh.objects[{i}].mesh"), out PlaceMeshBinary? objBin))
                {
                    bytes += EstimateBinarySize(objBin);
                }
            }
        }

        return bytes;
    }

    private static long EstimateBinarySize(PlaceMeshBinary bin) =>
        24L + (bin.Positions.Length * 44L) + (bin.Indices.Length * 4L) + (bin.Parts.Count * 36L) + (bin.Parts.Sum(p => p.Groups.Count) * 12L);

    private static string FormatPercentDelta(long before, long after)
    {
        if (before <= 0)
        {
            return "0.0%";
        }

        double pct = 100.0 * ((double)(after - before) / before);
        return pct <= 0 ? $"{pct:F1}%" : $"+{pct:F1}%";
    }

    private static JsonObject BuildPlaceMeshBinding(string relFile, CompiledPlaceMesh compiled, PackedPlaceMeshBinary packed)
    {
        JsonObject binding = new()
        {
            ["mesh"] = relFile,
            ["axes"] = "engine",
        };

        if (packed.DoorPartIndices.Count > 0)
        {
            JsonArray doorsArr = [];
            foreach ((string doorId, int partIndex) in packed.DoorPartIndices.OrderBy(kv => kv.Value))
            {
                JsonObject dObj = new()
                {
                    ["id"] = doorId,
                    ["part_index"] = partIndex,
                };
                if (compiled.Doors.TryGetValue(doorId, out PlaceDoorDef? def) && !def.RestOpen)
                {
                    dObj["rest_state"] = "closed";
                }

                doorsArr.Add(dObj);
            }

            binding["door_bindings"] = doorsArr;
        }

        if (packed.SwitchPartIndices.Count > 0)
        {
            JsonArray swArr = [];
            foreach ((string switchId, int partIndex) in packed.SwitchPartIndices.OrderBy(kv => kv.Value))
            {
                swArr.Add(new JsonObject
                {
                    ["id"] = switchId,
                    ["part_index"] = partIndex,
                });
            }

            binding["switch_bindings"] = swArr;
        }

        if (packed.Cutaways.Count > 0)
        {
            JsonArray cutArr = [];
            foreach (PlaceBinaryCutawayDef c in packed.Cutaways)
            {
                JsonObject cObj = new()
                {
                    ["part_index"] = c.PartIndex,
                    ["roof"] = c.RoofId,
                    ["role"] = c.Role,
                };
                if (c.Story is int story)
                {
                    cObj["story"] = story;
                }

                if (c.Facing is Facing facing)
                {
                    cObj["facing"] = Facings.Name(facing);
                }

                if (c.Solid is bool solid)
                {
                    cObj["solid"] = solid;
                }

                cutArr.Add(cObj);
            }

            binding["cutaways"] = cutArr;
        }

        return binding;
    }

    private static string NormalizeRelativeDir(string raw)
    {
        return raw.Trim().Replace('\\', '/').Trim('/');
    }

    private static bool IsSafeRuntimeRelativeDir(string dir, out string? error)
    {
        if (Path.IsPathRooted(dir) || dir.Split('/').Any(seg => seg is ".." or "."))
        {
            error = $"--out-dir '{dir}' must be a relative path inside the module.";
            return false;
        }

        if (string.Equals(dir, "source", StringComparison.OrdinalIgnoreCase)
            || dir.StartsWith("source/", StringComparison.OrdinalIgnoreCase))
        {
            error = $"--out-dir '{dir}' must be outside source/ so runtime builds include the emitted assets.";
            return false;
        }

        error = null;
        return true;
    }

    internal static string FormatBytes(long bytes)
    {
        if (bytes < 1024)
        {
            return $"{bytes} B";
        }

        double kb = bytes / 1024.0;
        if (kb < 1024)
        {
            return $"{kb:F1} KB";
        }

        return $"{kb / 1024.0:F2} MB";
    }
}
