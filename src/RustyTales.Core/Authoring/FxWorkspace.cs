using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Modules;

namespace RustyTales.Core.Authoring;

/// <summary>One candidate generated flipbook, mask, or texture draft in <c>source/fx/&lt;id&gt;/generation.json</c>.</summary>
public sealed record FxDraftCandidate(
    string Id,
    string File,
    string? Label = null,
    int? Round = null,
    long? Seed = null,
    string? Prompt = null,
    string? Model = null,
    int? Frames = null,
    double? Fps = null,
    string Verdict = "pending",
    string? Note = null,
    string? CreatedAt = null);

/// <summary>Draft generation history stored in <c>source/fx/&lt;id&gt;/generation.json</c>.</summary>
public sealed record FxGenerationLog(
    int Format,
    string FxId,
    string Kind,
    string? Selected,
    IReadOnlyList<FxDraftCandidate> Drafts);

/// <summary>One structured human-to-agent review flag stored in <c>source/fx/&lt;id&gt;/review-flags.json</c>.</summary>
public sealed record FxReviewFlag(
    string Id,
    string Tag,
    string Note,
    string Status,
    string? Author,
    string CreatedAt,
    string? ResolvedAt = null,
    string? Resolution = null);

/// <summary>Deterministic export record stored in <c>source/fx/&lt;id&gt;/tales-export.json</c>.</summary>
public sealed record FxExportRecord(
    int Format,
    string FxId,
    string TargetFile,
    string? SourceHash,
    string? ExportedAt);

/// <summary>Summary row for one <c>source/fx/&lt;id&gt;/</c> workspace.</summary>
public sealed record FxWorkspaceSummary(
    string Id,
    string Name,
    string ModuleId,
    string ModuleDir,
    string WorkspaceDir,
    string FxFile,
    string TargetFile,
    bool HasExport,
    bool IsDirty,
    bool IsBurst,
    int ParticleLayers,
    int SpriteLayers,
    int LightLayers,
    int DecalLayers,
    int OpenFlags,
    int TotalFlags,
    int DraftCount,
    string? SelectedDraft);

/// <summary>Result of validating one FX workspace recipe.</summary>
public sealed record FxValidationResult(
    string FxId,
    string FilePath,
    IReadOnlyList<ModuleDiagnostic> Diagnostics,
    IReadOnlyList<StyleAdvisory> Advisories)
{
    public bool IsValid => Diagnostics.Count == 0;
}

/// <summary>Full detail payload for inspecting or editing one FX workspace.</summary>
public sealed record FxWorkspaceDetail(
    FxWorkspaceSummary Summary,
    JsonObject Fx,
    string FxJson,
    FxGenerationLog? Generation,
    IReadOnlyList<FxReviewFlag> Flags,
    FxExportRecord? ExportRecord,
    StyleProfile? Style,
    FxValidationResult Validation);

/// <summary>Result of exporting one FX workspace into its runtime module file.</summary>
public sealed record FxExportResult(
    string FxId,
    string SourceFile,
    string TargetFile,
    string SourceHash,
    bool CreatedEntry,
    bool UpdatedEntry);

/// <summary>
/// Manages editable FX source workspaces under <c>modules/&lt;id&gt;/source/fx/&lt;fx_id&gt;/</c>
/// (<c>fx.json</c>, optional <c>generation.json</c>, <c>review-flags.json</c>, and <c>tales-export.json</c>).
/// Everything under <c>source/</c> is excluded from runtime bundles by <c>.rusty-exclude</c>;
/// <see cref="Export"/> and <see cref="RebuildAll"/> deterministically emit runtime FX definitions
/// outside <c>source/</c> with zero GPU dependency.
/// </summary>
public static class FxWorkspace
{
    public const int CurrentFormat = 1;
    public const string RelativeRoot = "source/fx";
    public const string DefaultTargetFile = "fx.json";

    public static IReadOnlyList<string> Templates { get; } = ["embers", "impact", "projectile", "aura", "beam"];
    public static IReadOnlyList<string> StandardFlagTags { get; } =
        ["too-noisy", "style-drift", "bad-timing", "regen-flipbook", "color-off", "scale-off"];

    private static readonly Regex IdPattern = new("^[a-z0-9][a-z0-9_-]*$", RegexOptions.Compiled);
    private static readonly Regex HexColorPattern = new("^#([0-9a-fA-F]{3}|[0-9a-fA-F]{6}|[0-9a-fA-F]{8})$", RegexOptions.Compiled);
    private static readonly Regex HexRgbPattern = new("^#([0-9a-fA-F]{3}|[0-9a-fA-F]{6})$", RegexOptions.Compiled);

    private static readonly JsonSerializerOptions PrettyJson = new()
    {
        WriteIndented = true,
    };

    /// <summary>Discovers all FX workspaces under <c>&lt;moduleDir&gt;/source/fx/</c>.</summary>
    public static IReadOnlyList<FxWorkspaceSummary> Discover(string moduleDir)
    {
        string fullModuleDir = Path.GetFullPath(moduleDir);
        string moduleId = ReadModuleId(fullModuleDir);
        string fxRoot = Path.Combine(fullModuleDir, "source", "fx");
        if (!Directory.Exists(fxRoot))
        {
            return [];
        }

        List<FxWorkspaceSummary> results = [];
        foreach (string dir in Directory.GetDirectories(fxRoot).OrderBy(Path.GetFileName, StringComparer.Ordinal))
        {
            string fxFile = Path.Combine(dir, "fx.json");
            if (!File.Exists(fxFile))
            {
                continue;
            }

            string id = Path.GetFileName(dir);
            FxWorkspaceSummary? summary = TrySummarize(fullModuleDir, moduleId, dir, id);
            if (summary is not null)
            {
                results.Add(summary);
            }
        }

        return results;
    }

    /// <summary>Loads full details for one FX workspace, or null if not found.</summary>
    public static FxWorkspaceDetail? Load(string moduleDir, string fxId)
    {
        string fullModuleDir = Path.GetFullPath(moduleDir);
        string moduleId = ReadModuleId(fullModuleDir);
        string dir = WorkspaceDirectory(fullModuleDir, fxId);
        string fxFile = Path.Combine(dir, "fx.json");
        if (!File.Exists(fxFile))
        {
            return null;
        }

        string fxText = File.ReadAllText(fxFile);
        JsonObject fxObj = ParseObject(fxText, fxFile);
        FxWorkspaceSummary summary = Summarize(fullModuleDir, moduleId, dir, fxId, fxObj, fxText);
        FxGenerationLog? generation = ReadGeneration(dir, fxId);
        IReadOnlyList<FxReviewFlag> flags = ReadFlags(dir);
        FxExportRecord? exportRecord = ReadExportRecord(dir);
        StyleProfile? style = TryReadStyle(fullModuleDir);
        FxValidationResult validation = ValidateRecipe(moduleId, fxId, fxFile, fxObj, style);

        return new FxWorkspaceDetail(summary, fxObj, fxText, generation, flags, exportRecord, style, validation);
    }

    /// <summary>Creates a new FX workspace under <c>source/fx/&lt;fxId&gt;/</c>, inheriting defaults from <c>source/style.json</c>.</summary>
    public static FxWorkspaceDetail Create(
        string moduleDir,
        string fxId,
        string template = "embers",
        string? targetFile = null,
        string? name = null,
        bool overwrite = false)
    {
        ValidateFxId(fxId);
        string normalizedTemplate = string.IsNullOrWhiteSpace(template) ? "embers" : template.Trim().ToLowerInvariant();
        if (!Templates.Contains(normalizedTemplate, StringComparer.Ordinal))
        {
            throw new ArgumentException($"Unknown FX template '{template}'. Choose one of: {string.Join(", ", Templates)}.", nameof(template));
        }

        string fullModuleDir = Path.GetFullPath(moduleDir);
        string dir = WorkspaceDirectory(fullModuleDir, fxId);
        string fxFile = Path.Combine(dir, "fx.json");
        if (File.Exists(fxFile) && !overwrite)
        {
            throw new InvalidOperationException($"FX workspace '{fxId}' already exists at {fxFile}. Pass --overwrite to replace it.");
        }

        string resolvedTarget = NormalizeTargetFile(targetFile ?? DefaultTargetFile);
        StyleProfile? style = TryReadStyle(fullModuleDir);
        string displayName = string.IsNullOrWhiteSpace(name) ? HumanizeId(fxId) : name.Trim();

        JsonObject recipe = BuildTemplateRecipe(fxId, displayName, normalizedTemplate, style);
        Directory.CreateDirectory(dir);
        string fxJson = recipe.ToJsonString(PrettyJson) + "\n";
        File.WriteAllText(fxFile, fxJson, Encoding.UTF8);

        FxExportRecord initialRecord = new(CurrentFormat, fxId, resolvedTarget, SourceHash: null, ExportedAt: null);
        WriteExportRecord(dir, initialRecord);

        string flagsPath = Path.Combine(dir, "review-flags.json");
        if (!File.Exists(flagsPath) || overwrite)
        {
            WriteFlags(dir, fxId, []);
        }

        return Load(fullModuleDir, fxId)
            ?? throw new InvalidOperationException($"Failed to reload newly created FX workspace '{fxId}'.");
    }

    /// <summary>Saves an updated <c>fx.json</c> recipe for an existing workspace.</summary>
    public static FxWorkspaceDetail SaveFx(string moduleDir, string fxId, string fxJsonText)
    {
        ValidateFxId(fxId);
        string fullModuleDir = Path.GetFullPath(moduleDir);
        string dir = WorkspaceDirectory(fullModuleDir, fxId);
        string fxFile = Path.Combine(dir, "fx.json");
        if (!Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        JsonObject obj = ParseObject(fxJsonText, fxFile);
        obj["type"] = "fx";
        obj["id"] = fxId;

        string formatted = obj.ToJsonString(PrettyJson) + "\n";
        File.WriteAllText(fxFile, formatted, Encoding.UTF8);

        return Load(fullModuleDir, fxId)
            ?? throw new InvalidOperationException($"Failed to reload FX workspace '{fxId}' after save.");
    }

    /// <summary>Validates one FX workspace (or all workspaces in <paramref name="moduleDir"/> when <paramref name="fxId"/> is null).</summary>
    public static IReadOnlyList<FxValidationResult> Validate(string moduleDir, string? fxId = null)
    {
        string fullModuleDir = Path.GetFullPath(moduleDir);
        string moduleId = ReadModuleId(fullModuleDir);
        StyleProfile? style = TryReadStyle(fullModuleDir);

        List<string> targets = [];
        if (!string.IsNullOrWhiteSpace(fxId))
        {
            targets.Add(fxId.Trim());
        }
        else
        {
            foreach (FxWorkspaceSummary summary in Discover(fullModuleDir))
            {
                targets.Add(summary.Id);
            }
        }

        List<FxValidationResult> results = [];
        foreach (string id in targets)
        {
            string dir = WorkspaceDirectory(fullModuleDir, id);
            string fxFile = Path.Combine(dir, "fx.json");
            if (!File.Exists(fxFile))
            {
                results.Add(new FxValidationResult(
                    id,
                    fxFile,
                    [new ModuleDiagnostic(moduleId, fxFile, "$", "fx.missing", $"FX workspace '{id}' has no fx.json file.")],
                    []));
                continue;
            }

            try
            {
                JsonObject obj = ParseObject(File.ReadAllText(fxFile), fxFile);
                results.Add(ValidateRecipe(moduleId, id, fxFile, obj, style));
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                results.Add(new FxValidationResult(
                    id,
                    fxFile,
                    [new ModuleDiagnostic(moduleId, fxFile, "$", "fx.json", $"Could not parse fx.json: {ex.Message}")],
                    []));
            }
        }

        return results;
    }

    /// <summary>Reads review flags for one workspace.</summary>
    public static IReadOnlyList<FxReviewFlag> ListFlags(string moduleDir, string fxId)
    {
        string dir = WorkspaceDirectory(Path.GetFullPath(moduleDir), fxId);
        return ReadFlags(dir);
    }

    /// <summary>Appends a new open human-to-agent review flag to <c>review-flags.json</c>.</summary>
    public static FxReviewFlag AddFlag(string moduleDir, string fxId, string tag, string note, string? author = null)
    {
        ValidateFxId(fxId);
        if (string.IsNullOrWhiteSpace(tag))
        {
            throw new ArgumentException("Flag tag is required (for example: too-noisy, style-drift, bad-timing, regen-flipbook).", nameof(tag));
        }

        if (string.IsNullOrWhiteSpace(note))
        {
            throw new ArgumentException("Flag note is required so an agent knows what to change.", nameof(note));
        }

        string fullModuleDir = Path.GetFullPath(moduleDir);
        string dir = WorkspaceDirectory(fullModuleDir, fxId);
        if (!Directory.Exists(dir))
        {
            throw new DirectoryNotFoundException($"FX workspace '{fxId}' does not exist under {fullModuleDir}.");
        }

        List<FxReviewFlag> flags = [.. ReadFlags(dir)];
        int nextNumber = 1;
        foreach (FxReviewFlag existing in flags)
        {
            if (existing.Id.StartsWith("flag-", StringComparison.Ordinal)
                && int.TryParse(existing.Id[5..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int n))
            {
                nextNumber = Math.Max(nextNumber, n + 1);
            }
        }

        FxReviewFlag added = new(
            Id: $"flag-{nextNumber:000}",
            Tag: tag.Trim().ToLowerInvariant(),
            Note: note.Trim(),
            Status: "open",
            Author: string.IsNullOrWhiteSpace(author) ? "human" : author.Trim(),
            CreatedAt: DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        flags.Add(added);
        WriteFlags(dir, fxId, flags);
        return added;
    }

    /// <summary>Marks a review flag as resolved.</summary>
    public static FxReviewFlag ResolveFlag(string moduleDir, string fxId, string flagId, string? resolution = null)
    {
        ValidateFxId(fxId);
        string fullModuleDir = Path.GetFullPath(moduleDir);
        string dir = WorkspaceDirectory(fullModuleDir, fxId);
        List<FxReviewFlag> flags = [.. ReadFlags(dir)];
        int index = flags.FindIndex(f => string.Equals(f.Id, flagId, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
        {
            throw new KeyNotFoundException($"Review flag '{flagId}' was not found in FX workspace '{fxId}'.");
        }

        FxReviewFlag current = flags[index];
        FxReviewFlag resolved = current with
        {
            Status = "resolved",
            ResolvedAt = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            Resolution = string.IsNullOrWhiteSpace(resolution) ? "Resolved" : resolution.Trim(),
        };
        flags[index] = resolved;
        WriteFlags(dir, fxId, flags);
        return resolved;
    }

    /// <summary>Loads draft generation history from <c>generation.json</c> (returns null when absent).</summary>
    public static FxGenerationLog? LoadDrafts(string moduleDir, string fxId)
    {
        string dir = WorkspaceDirectory(Path.GetFullPath(moduleDir), fxId);
        return ReadGeneration(dir, fxId);
    }

    /// <summary>Selects one candidate draft in <c>generation.json</c> (marks it picked and updates <c>selected</c>).</summary>
    public static FxGenerationLog PickDraft(string moduleDir, string fxId, string draftId, string? note = null)
    {
        ValidateFxId(fxId);
        string dir = WorkspaceDirectory(Path.GetFullPath(moduleDir), fxId);
        FxGenerationLog log = ReadGeneration(dir, fxId)
            ?? throw new FileNotFoundException($"FX workspace '{fxId}' has no generation.json draft history.");

        if (!log.Drafts.Any(d => string.Equals(d.Id, draftId, StringComparison.OrdinalIgnoreCase)))
        {
            throw new KeyNotFoundException($"Draft '{draftId}' was not found in {Path.Combine(dir, "generation.json")}.");
        }

        List<FxDraftCandidate> updated = [];
        string canonicalPickedId = draftId;
        foreach (FxDraftCandidate draft in log.Drafts)
        {
            if (string.Equals(draft.Id, draftId, StringComparison.OrdinalIgnoreCase))
            {
                canonicalPickedId = draft.Id;
                updated.Add(draft with
                {
                    Verdict = "picked",
                    Note = string.IsNullOrWhiteSpace(note) ? draft.Note : note.Trim(),
                });
            }
            else if (string.Equals(draft.Verdict, "picked", StringComparison.OrdinalIgnoreCase))
            {
                updated.Add(draft with { Verdict = "pending" });
            }
            else
            {
                updated.Add(draft);
            }
        }

        FxGenerationLog next = log with { Selected = canonicalPickedId, Drafts = updated };
        WriteGeneration(dir, next);
        return next;
    }

    /// <summary>
    /// Deterministically exports <c>source/fx/&lt;fxId&gt;/fx.json</c> into the module's runtime JSON file
    /// (default <c>fx.json</c> or the <c>target_file</c> recorded in <c>tales-export.json</c>),
    /// preserving all other definitions in exact order. Zero GPU required.
    /// </summary>
    public static FxExportResult Export(string moduleDir, string fxId, string? targetFile = null)
    {
        ValidateFxId(fxId);
        string fullModuleDir = Path.GetFullPath(moduleDir);
        string dir = WorkspaceDirectory(fullModuleDir, fxId);
        string fxFile = Path.Combine(dir, "fx.json");
        if (!File.Exists(fxFile))
        {
            throw new FileNotFoundException($"FX workspace '{fxId}' does not contain {fxFile}.");
        }

        string moduleId = ReadModuleId(fullModuleDir);
        string rawText = File.ReadAllText(fxFile);
        JsonObject recipe = ParseObject(rawText, fxFile);
        recipe["type"] = "fx";
        recipe["id"] = fxId;

        StyleProfile? style = TryReadStyle(fullModuleDir);
        FxValidationResult validation = ValidateRecipe(moduleId, fxId, fxFile, recipe, style);
        if (!validation.IsValid)
        {
            ModuleDiagnostic first = validation.Diagnostics[0];
            throw new InvalidOperationException(
                $"Cannot export FX '{fxId}': {first.Rule} at {first.JsonPath} — {first.Message}");
        }

        FxExportRecord? existingRecord = ReadExportRecord(dir);
        string resolvedTarget = NormalizeTargetFile(targetFile ?? existingRecord?.TargetFile ?? DefaultTargetFile);
        string targetPath = Path.Combine(fullModuleDir, resolvedTarget);
        string? targetParent = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(targetParent))
        {
            Directory.CreateDirectory(targetParent);
        }

        JsonArray targetArray;
        if (File.Exists(targetPath))
        {
            JsonNode? existingNode = JsonNode.Parse(File.ReadAllText(targetPath));
            targetArray = existingNode switch
            {
                JsonArray arr => arr,
                JsonObject singleObj => new JsonArray(singleObj.DeepClone()),
                _ => throw new InvalidOperationException($"Target runtime file '{resolvedTarget}' must contain a JSON array or definition object."),
            };
        }
        else
        {
            targetArray = new JsonArray();
        }

        int matchIndex = -1;
        for (int i = 0; i < targetArray.Count; i++)
        {
            if (targetArray[i] is JsonObject entry
                && string.Equals(entry["type"]?.GetValue<string>(), "fx", StringComparison.Ordinal)
                && string.Equals(entry["id"]?.GetValue<string>(), fxId, StringComparison.Ordinal))
            {
                matchIndex = i;
                break;
            }
        }

        bool created = false;
        bool updated = false;
        if (matchIndex >= 0)
        {
            targetArray[matchIndex] = recipe.DeepClone();
            updated = true;
        }
        else
        {
            targetArray.Add(recipe.DeepClone());
            created = true;
        }

        File.WriteAllText(targetPath, targetArray.ToJsonString(PrettyJson) + "\n", Encoding.UTF8);

        string sourceHash = HashRecipe(recipe);
        FxExportRecord nextRecord = new(
            CurrentFormat,
            fxId,
            resolvedTarget,
            sourceHash,
            DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        WriteExportRecord(dir, nextRecord);

        return new FxExportResult(fxId, fxFile, resolvedTarget, sourceHash, created, updated);
    }

    /// <summary>Deterministically rebuilds (exports) every <c>source/fx/*</c> workspace in the module with zero GPU.</summary>
    public static IReadOnlyList<FxExportResult> RebuildAll(string moduleDir)
    {
        string fullModuleDir = Path.GetFullPath(moduleDir);
        List<FxExportResult> results = [];
        foreach (FxWorkspaceSummary summary in Discover(fullModuleDir))
        {
            results.Add(Export(fullModuleDir, summary.Id));
        }

        return results;
    }

    /// <summary>Computes a stable SHA-256 hash of a canonicalized FX JSON object for staleness tracking.</summary>
    public static string HashRecipe(JsonObject recipe)
    {
        string canonical = recipe.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
        byte[] bytes = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static string WorkspaceDirectory(string fullModuleDir, string fxId) =>
        Path.Combine(fullModuleDir, "source", "fx", fxId);

    private static void ValidateFxId(string fxId)
    {
        if (string.IsNullOrWhiteSpace(fxId) || !IdPattern.IsMatch(fxId))
        {
            throw new ArgumentException(
                $"FX id '{fxId}' must match ^[a-z0-9][a-z0-9_-]*$ (lowercase letters, digits, underscores, or hyphens).",
                nameof(fxId));
        }
    }

    private static string NormalizeTargetFile(string targetFile)
    {
        string normalized = targetFile.Trim().Replace('\\', '/');
        if (string.IsNullOrEmpty(normalized) || normalized.StartsWith('/') || normalized.Contains("..", StringComparison.Ordinal))
        {
            throw new ArgumentException($"Target runtime file '{targetFile}' must be a relative path inside the module.", nameof(targetFile));
        }

        if (normalized.StartsWith("source/", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Target runtime file '{targetFile}' must live outside source/ so it ships in runtime bundles.", nameof(targetFile));
        }

        if (!normalized.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Target runtime file '{targetFile}' must be a .json definition file.", nameof(targetFile));
        }

        return normalized;
    }

    private static string ReadModuleId(string fullModuleDir)
    {
        string manifestPath = Path.Combine(fullModuleDir, "module.json");
        if (File.Exists(manifestPath))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
                if (doc.RootElement.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String)
                {
                    return idEl.GetString() ?? Path.GetFileName(fullModuleDir);
                }
            }
            catch
            {
            }
        }

        return Path.GetFileName(fullModuleDir);
    }

    private static StyleProfile? TryReadStyle(string fullModuleDir)
    {
        StyleProfileResult res = StyleProfileReader.Load(fullModuleDir);
        return res.Found ? res.Profile : null;
    }

    private static JsonObject ParseObject(string json, string path)
    {
        JsonNode? node = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip });
        return node as JsonObject
            ?? throw new InvalidOperationException($"Expected a JSON object in {path}.");
    }

    private static FxWorkspaceSummary? TrySummarize(string fullModuleDir, string moduleId, string dir, string id)
    {
        string fxFile = Path.Combine(dir, "fx.json");
        try
        {
            string fxText = File.ReadAllText(fxFile);
            JsonObject fxObj = ParseObject(fxText, fxFile);
            return Summarize(fullModuleDir, moduleId, dir, id, fxObj, fxText);
        }
        catch
        {
            return null;
        }
    }

    private static FxWorkspaceSummary Summarize(
        string fullModuleDir,
        string moduleId,
        string dir,
        string id,
        JsonObject fxObj,
        string fxText)
    {
        string fxFile = Path.Combine(dir, "fx.json");
        string name = fxObj["name"]?.GetValue<string>() ?? HumanizeId(id);
        int particles = (fxObj["particles"] as JsonArray)?.Count ?? 0;
        int sprites = (fxObj["sprites"] as JsonArray)?.Count ?? 0;
        int lights = (fxObj["lights"] as JsonArray)?.Count ?? 0;
        int decals = (fxObj["decals"] as JsonArray)?.Count ?? 0;

        bool isBurst = false;
        if (fxObj["particles"] is JsonArray pArr)
        {
            foreach (JsonNode? n in pArr)
            {
                if (n is JsonObject po && string.Equals(po["mode"]?.GetValue<string>(), "burst", StringComparison.OrdinalIgnoreCase))
                {
                    isBurst = true;
                    break;
                }
            }
        }

        FxExportRecord? exportRecord = ReadExportRecord(dir);
        string targetFile = exportRecord?.TargetFile ?? DefaultTargetFile;
        string currentHash = HashRecipe(fxObj);
        bool hasExport = exportRecord is not null && !string.IsNullOrEmpty(exportRecord.SourceHash)
            && File.Exists(Path.Combine(fullModuleDir, targetFile));
        bool isDirty = !hasExport || !string.Equals(exportRecord!.SourceHash, currentHash, StringComparison.Ordinal);

        IReadOnlyList<FxReviewFlag> flags = ReadFlags(dir);
        int openFlags = flags.Count(f => string.Equals(f.Status, "open", StringComparison.OrdinalIgnoreCase));

        FxGenerationLog? gen = ReadGeneration(dir, id);

        return new FxWorkspaceSummary(
            Id: id,
            Name: name,
            ModuleId: moduleId,
            ModuleDir: fullModuleDir,
            WorkspaceDir: dir,
            FxFile: fxFile,
            TargetFile: targetFile,
            HasExport: hasExport,
            IsDirty: isDirty,
            IsBurst: isBurst,
            ParticleLayers: particles,
            SpriteLayers: sprites,
            LightLayers: lights,
            DecalLayers: decals,
            OpenFlags: openFlags,
            TotalFlags: flags.Count,
            DraftCount: gen?.Drafts.Count ?? 0,
            SelectedDraft: gen?.Selected);
    }

    private static FxValidationResult ValidateRecipe(
        string moduleId,
        string fxId,
        string fxFile,
        JsonObject fxObj,
        StyleProfile? style)
    {
        List<ModuleDiagnostic> diags = [];
        List<StyleAdvisory> advisories = [];

        void Error(string path, string rule, string message) =>
            diags.Add(new ModuleDiagnostic(moduleId, fxFile, path, rule, message));

        string? type = fxObj["type"]?.GetValue<string>();
        if (!string.Equals(type, "fx", StringComparison.Ordinal))
        {
            Error("$.type", "fx.type", $"FX recipe must declare \"type\": \"fx\" (found '{type ?? "<missing>"}').");
        }

        string? declaredId = fxObj["id"]?.GetValue<string>();
        if (!string.Equals(declaredId, fxId, StringComparison.Ordinal))
        {
            Error("$.id", "fx.id", $"FX recipe \"id\" ('{declaredId ?? "<missing>"}') must match workspace directory name '{fxId}'.");
        }

        HashSet<string> allowedRoot = ["type", "id", "name", "duration", "particles", "sprites", "lights", "decals", "shader", "sound"];
        foreach (KeyValuePair<string, JsonNode?> kv in fxObj)
        {
            if (!allowedRoot.Contains(kv.Key))
            {
                Error($"$.{kv.Key}", "fx.unknown_field", $"Unknown field '{kv.Key}' on FX definition. Allowed fields: {string.Join(", ", allowedRoot)}.");
            }
        }

        if (fxObj["duration"] is JsonNode durNode)
        {
            if (!TryGetDouble(durNode, out double dur) || dur <= 0)
            {
                Error("$.duration", "fx.duration", "duration must be a number greater than 0.");
            }
        }

        bool hasVisual = false;

        if (fxObj["particles"] is JsonNode pNode)
        {
            if (pNode is not JsonArray pArr)
            {
                Error("$.particles", "fx.particles", "particles must be an array.");
            }
            else
            {
                hasVisual |= pArr.Count > 0;
                for (int i = 0; i < pArr.Count; i++)
                {
                    string pPath = $"$.particles[{i}]";
                    if (pArr[i] is not JsonObject po)
                    {
                        Error(pPath, "fx.particle.object", "Each particle layer must be a JSON object.");
                        continue;
                    }

                    ValidateParticleLayer(po, pPath, Error, fxId, fxFile, style, advisories);
                }
            }
        }

        if (fxObj["sprites"] is JsonNode sNode)
        {
            if (sNode is not JsonArray sArr)
            {
                Error("$.sprites", "fx.sprites", "sprites must be an array.");
            }
            else
            {
                hasVisual |= sArr.Count > 0;
                for (int i = 0; i < sArr.Count; i++)
                {
                    string sPath = $"$.sprites[{i}]";
                    if (sArr[i] is not JsonObject so)
                    {
                        Error(sPath, "fx.sprite.object", "Each sprite layer must be a JSON object.");
                        continue;
                    }

                    if (string.IsNullOrWhiteSpace(so["asset"]?.GetValue<string>()))
                    {
                        Error($"{sPath}.asset", "fx.sprite.asset", "Sprite layer requires a logical picture asset reference in \"asset\".");
                    }

                    if (so["tint"] is JsonNode tintNode && !IsHexColor(tintNode))
                    {
                        Error($"{sPath}.tint", "fx.color", "Sprite tint must be a hex color (#rgb, #rrggbb, or #rrggbbaa).");
                    }

                    if (so["emission_color"] is JsonNode emNode && !IsHexRgb(emNode))
                    {
                        Error($"{sPath}.emission_color", "fx.color", "Sprite emission_color must be a hex RGB color (#rgb or #rrggbb).");
                    }

                    if (so["emission_intensity"] is JsonNode eiNode && (!TryGetDouble(eiNode, out double ei) || ei < 0))
                    {
                        Error($"{sPath}.emission_intensity", "fx.sprite.emission_intensity", "emission_intensity must be >= 0.");
                    }
                }
            }
        }

        if (fxObj["lights"] is JsonNode lNode)
        {
            if (lNode is not JsonArray lArr)
            {
                Error("$.lights", "fx.lights", "lights must be an array.");
            }
            else
            {
                hasVisual |= lArr.Count > 0;
                for (int i = 0; i < lArr.Count; i++)
                {
                    string lPath = $"$.lights[{i}]";
                    if (lArr[i] is not JsonObject lo)
                    {
                        Error(lPath, "fx.light.object", "Each light layer must be a JSON object.");
                        continue;
                    }

                    if (lo["color"] is null || !IsHexRgb(lo["color"]!))
                    {
                        Error($"{lPath}.color", "fx.light.color", "Light layer requires a hex RGB \"color\" (#rgb or #rrggbb).");
                    }

                    if (lo["intensity"] is JsonNode inNode && (!TryGetDouble(inNode, out double intensity) || intensity < 0))
                    {
                        Error($"{lPath}.intensity", "fx.light.intensity", "Light intensity must be >= 0.");
                    }

                    if (lo["range"] is JsonNode rNode && (!TryGetDouble(rNode, out double range) || range <= 0))
                    {
                        Error($"{lPath}.range", "fx.light.range", "Light range must be > 0.");
                    }

                    if (lo["flicker_amount"] is JsonNode faNode && (!TryGetDouble(faNode, out double fa) || fa < 0 || fa > 1))
                    {
                        Error($"{lPath}.flicker_amount", "fx.light.flicker_amount", "flicker_amount must be between 0 and 1.");
                    }
                }
            }
        }

        if (fxObj["decals"] is JsonNode dNode)
        {
            if (dNode is not JsonArray dArr)
            {
                Error("$.decals", "fx.decals", "decals must be an array.");
            }
            else
            {
                hasVisual |= dArr.Count > 0;
                for (int i = 0; i < dArr.Count; i++)
                {
                    string dPath = $"$.decals[{i}]";
                    if (dArr[i] is not JsonObject dec)
                    {
                        Error(dPath, "fx.decal.object", "Each decal layer must be a JSON object.");
                        continue;
                    }

                    if (string.IsNullOrWhiteSpace(dec["asset"]?.GetValue<string>()))
                    {
                        Error($"{dPath}.asset", "fx.decal.asset", "Decal layer requires a logical picture asset reference in \"asset\".");
                    }

                    if (dec["color"] is JsonNode colNode && !IsHexColor(colNode))
                    {
                        Error($"{dPath}.color", "fx.color", "Decal color must be a hex color (#rgb, #rrggbb, or #rrggbbaa).");
                    }

                    if (dec["emission"] is JsonNode emNode && !IsHexRgb(emNode))
                    {
                        Error($"{dPath}.emission", "fx.color", "Decal emission must be a hex RGB color (#rgb or #rrggbb).");
                    }
                }
            }
        }

        if (!hasVisual && fxObj["sound"] is null && fxObj["shader"] is null)
        {
            Error("$", "fx.empty", "FX definition should declare at least one particle, sprite, light, decal, shader, or sound layer.");
        }

        return new FxValidationResult(fxId, fxFile, diags, advisories);
    }

    private static void ValidateParticleLayer(
        JsonObject po,
        string pPath,
        Action<string, string, string> error,
        string fxId,
        string fxFile,
        StyleProfile? style,
        List<StyleAdvisory> advisories)
    {
        if (po["mode"] is JsonNode modeNode)
        {
            string? m = modeNode.GetValue<string>();
            if (m is not ("loop" or "burst"))
            {
                error($"{pPath}.mode", "fx.particle.mode", "Particle mode must be \"loop\" or \"burst\".");
            }
        }

        if (po["blend"] is JsonNode blendNode)
        {
            string? b = blendNode.GetValue<string>();
            if (b is not ("alpha" or "additive"))
            {
                error($"{pPath}.blend", "fx.particle.blend", "Particle blend must be \"alpha\" or \"additive\".");
            }
        }

        if (po["sampling"] is JsonNode sampNode)
        {
            string? s = sampNode.GetValue<string>();
            if (s is not ("nearest" or "linear"))
            {
                error($"{pPath}.sampling", "fx.particle.sampling", "Particle sampling must be \"nearest\" or \"linear\".");
            }
            else if (style is not null && style.Pixelation?.SnapFxTexels == true && s != "nearest")
            {
                advisories.Add(new StyleAdvisory(
                    "style.fx.sampling",
                    fxId,
                    $"Style profile sets pixelation.snap_fx_texels=true, but particle layer uses sampling=\"{s}\" instead of \"nearest\".",
                    fxFile,
                    $"{pPath}.sampling"));
            }
        }

        if (po["rate"] is JsonNode rateNode && (!TryGetDouble(rateNode, out double rate) || rate < 0))
        {
            error($"{pPath}.rate", "fx.particle.rate", "Particle rate must be >= 0.");
        }

        if (po["burst"] is JsonNode burstNode && (!TryGetInt(burstNode, out int burst) || burst < 0))
        {
            error($"{pPath}.burst", "fx.particle.burst", "Particle burst must be an integer >= 0.");
        }

        if (po["max_particles"] is JsonNode maxNode && (!TryGetInt(maxNode, out int maxP) || maxP < 1 || maxP > 1024))
        {
            error($"{pPath}.max_particles", "fx.particle.max_particles", "max_particles must be an integer between 1 and 1024.");
        }

        if (po["softness"] is JsonNode softNode && (!TryGetDouble(softNode, out double soft) || soft < 0))
        {
            error($"{pPath}.softness", "fx.particle.softness", "softness must be >= 0.");
        }

        if (po["lifetime"] is JsonNode lifeNode)
        {
            if (lifeNode is not JsonArray lifeArr || lifeArr.Count != 2
                || !TryGetDouble(lifeArr[0], out double lMin) || !TryGetDouble(lifeArr[1], out double lMax)
                || lMin <= 0 || lMax < lMin)
            {
                error($"{pPath}.lifetime", "fx.particle.lifetime", "lifetime must be [min, max] with 0 < min <= max.");
            }
        }

        ValidateVec3(po, "velocity_min", pPath, error);
        ValidateVec3(po, "velocity_max", pPath, error);
        ValidateVec3(po, "acceleration", pPath, error);
        ValidateVec3(po, "offset", pPath, error);

        if (po["size_curve"] is JsonNode scNode)
        {
            if (scNode is not JsonArray scArr || scArr.Count == 0)
            {
                error($"{pPath}.size_curve", "fx.particle.size_curve", "size_curve must be a non-empty array of {age, value} keys.");
            }
            else
            {
                double prevAge = -1;
                for (int k = 0; k < scArr.Count; k++)
                {
                    if (scArr[k] is not JsonObject key
                        || !TryGetDouble(key["age"], out double age) || age < 0 || age > 1
                        || !TryGetDouble(key["value"], out double val) || val < 0)
                    {
                        error($"{pPath}.size_curve[{k}]", "fx.particle.size_curve", "size_curve key requires age in [0,1] and value >= 0.");
                    }
                    else if (age < prevAge)
                    {
                        error($"{pPath}.size_curve[{k}].age", "fx.particle.size_curve", "size_curve ages must be non-decreasing.");
                    }
                    else
                    {
                        prevAge = age;
                    }
                }
            }
        }

        if (po["color_curve"] is JsonNode ccNode)
        {
            if (ccNode is not JsonArray ccArr || ccArr.Count == 0)
            {
                error($"{pPath}.color_curve", "fx.particle.color_curve", "color_curve must be a non-empty array of {age, color} keys.");
            }
            else
            {
                double prevAge = -1;
                for (int k = 0; k < ccArr.Count; k++)
                {
                    if (ccArr[k] is not JsonObject key
                        || !TryGetDouble(key["age"], out double age) || age < 0 || age > 1
                        || key["color"] is null || !IsHexColor(key["color"]!))
                    {
                        error($"{pPath}.color_curve[{k}]", "fx.particle.color_curve", "color_curve key requires age in [0,1] and hex color (#rgb/#rrggbb/#rrggbbaa).");
                    }
                    else if (age < prevAge)
                    {
                        error($"{pPath}.color_curve[{k}].age", "fx.particle.color_curve", "color_curve ages must be non-decreasing.");
                    }
                    else
                    {
                        prevAge = age;
                    }
                }
            }
        }
    }

    private static void ValidateVec3(JsonObject po, string field, string pPath, Action<string, string, string> error)
    {
        if (po[field] is not JsonNode node)
        {
            return;
        }

        if (node is not JsonArray arr || arr.Count != 3
            || !TryGetDouble(arr[0], out _) || !TryGetDouble(arr[1], out _) || !TryGetDouble(arr[2], out _))
        {
            error($"{pPath}.{field}", "fx.vec3", $"{field} must be a 3-number [x, y, z] vector.");
        }
    }

    private static JsonObject BuildTemplateRecipe(string fxId, string displayName, string template, StyleProfile? style)
    {
        string sampling = style?.Pixelation?.SnapFxTexels == true
            ? "nearest"
            : (style?.Sampling is "nearest" or "linear" ? style.Sampling : "linear");

        (string c0, string c1, string c2, string lightHex) = PickPaletteColors(template, style);

        return template switch
        {
            "impact" => new JsonObject
            {
                ["type"] = "fx",
                ["id"] = fxId,
                ["name"] = displayName,
                ["duration"] = 0.55,
                ["particles"] = new JsonArray(new JsonObject
                {
                    ["mode"] = "burst",
                    ["burst"] = 32,
                    ["max_particles"] = 48,
                    ["blend"] = "additive",
                    ["sampling"] = sampling,
                    ["lifetime"] = new JsonArray(0.25, 0.65),
                    ["velocity_min"] = new JsonArray(-1.1, 0.2, -1.1),
                    ["velocity_max"] = new JsonArray(1.1, 1.7, 1.1),
                    ["acceleration"] = new JsonArray(0.0, -1.8, 0.0),
                    ["softness"] = 0.12,
                    ["size_curve"] = new JsonArray(
                        new JsonObject { ["age"] = 0.0, ["value"] = 0.14 },
                        new JsonObject { ["age"] = 0.5, ["value"] = 0.08 },
                        new JsonObject { ["age"] = 1.0, ["value"] = 0.01 }),
                    ["color_curve"] = new JsonArray(
                        new JsonObject { ["age"] = 0.0, ["color"] = WithAlpha(c0, "ff") },
                        new JsonObject { ["age"] = 0.45, ["color"] = WithAlpha(c1, "ee") },
                        new JsonObject { ["age"] = 1.0, ["color"] = WithAlpha(c2, "00") }),
                }),
                ["lights"] = new JsonArray(new JsonObject
                {
                    ["color"] = lightHex,
                    ["intensity"] = 2.8,
                    ["range"] = 4.6,
                    ["offset"] = new JsonArray(0.0, 0.45, 0.0),
                }),
            },
            "projectile" => new JsonObject
            {
                ["type"] = "fx",
                ["id"] = fxId,
                ["name"] = displayName,
                ["particles"] = new JsonArray(new JsonObject
                {
                    ["mode"] = "loop",
                    ["rate"] = 38,
                    ["max_particles"] = 48,
                    ["blend"] = "additive",
                    ["sampling"] = sampling,
                    ["lifetime"] = new JsonArray(0.18, 0.36),
                    ["velocity_min"] = new JsonArray(-0.22, 0.04, -0.22),
                    ["velocity_max"] = new JsonArray(0.22, 0.38, 0.22),
                    ["acceleration"] = new JsonArray(0.0, 0.12, 0.0),
                    ["softness"] = 0.10,
                    ["size_curve"] = new JsonArray(
                        new JsonObject { ["age"] = 0.0, ["value"] = 0.11 },
                        new JsonObject { ["age"] = 0.6, ["value"] = 0.06 },
                        new JsonObject { ["age"] = 1.0, ["value"] = 0.01 }),
                    ["color_curve"] = new JsonArray(
                        new JsonObject { ["age"] = 0.0, ["color"] = WithAlpha(c0, "ff") },
                        new JsonObject { ["age"] = 0.5, ["color"] = WithAlpha(c1, "dd") },
                        new JsonObject { ["age"] = 1.0, ["color"] = WithAlpha(c2, "00") }),
                }),
                ["lights"] = new JsonArray(new JsonObject
                {
                    ["color"] = lightHex,
                    ["intensity"] = 2.2,
                    ["range"] = 4.0,
                    ["offset"] = new JsonArray(0.0, 0.35, 0.0),
                    ["flicker_speed"] = 8.0,
                    ["flicker_amount"] = 0.14,
                }),
            },
            "aura" => new JsonObject
            {
                ["type"] = "fx",
                ["id"] = fxId,
                ["name"] = displayName,
                ["particles"] = new JsonArray(new JsonObject
                {
                    ["mode"] = "loop",
                    ["rate"] = 12,
                    ["max_particles"] = 32,
                    ["blend"] = "additive",
                    ["sampling"] = sampling,
                    ["lifetime"] = new JsonArray(0.85, 1.75),
                    ["offset"] = new JsonArray(0.0, 0.15, 0.0),
                    ["velocity_min"] = new JsonArray(-0.22, 0.14, -0.22),
                    ["velocity_max"] = new JsonArray(0.22, 0.44, 0.22),
                    ["acceleration"] = new JsonArray(0.0, 0.05, 0.0),
                    ["softness"] = 0.18,
                    ["size_curve"] = new JsonArray(
                        new JsonObject { ["age"] = 0.0, ["value"] = 0.02 },
                        new JsonObject { ["age"] = 0.45, ["value"] = 0.08 },
                        new JsonObject { ["age"] = 1.0, ["value"] = 0.01 }),
                    ["color_curve"] = new JsonArray(
                        new JsonObject { ["age"] = 0.0, ["color"] = WithAlpha(c0, "00") },
                        new JsonObject { ["age"] = 0.35, ["color"] = WithAlpha(c0, "cc") },
                        new JsonObject { ["age"] = 0.75, ["color"] = WithAlpha(c1, "aa") },
                        new JsonObject { ["age"] = 1.0, ["color"] = WithAlpha(c2, "00") }),
                }),
                ["lights"] = new JsonArray(new JsonObject
                {
                    ["color"] = lightHex,
                    ["intensity"] = 1.25,
                    ["range"] = 3.4,
                    ["offset"] = new JsonArray(0.0, 0.55, 0.0),
                    ["flicker_speed"] = 1.8,
                    ["flicker_amount"] = 0.12,
                }),
            },
            "beam" => new JsonObject
            {
                ["type"] = "fx",
                ["id"] = fxId,
                ["name"] = displayName,
                ["duration"] = 0.45,
                ["particles"] = new JsonArray(new JsonObject
                {
                    ["mode"] = "burst",
                    ["burst"] = 40,
                    ["max_particles"] = 56,
                    ["blend"] = "additive",
                    ["sampling"] = sampling,
                    ["lifetime"] = new JsonArray(0.20, 0.42),
                    ["velocity_min"] = new JsonArray(1.6, -0.18, -0.18),
                    ["velocity_max"] = new JsonArray(3.4, 0.18, 0.18),
                    ["acceleration"] = new JsonArray(0.0, 0.0, 0.0),
                    ["softness"] = 0.08,
                    ["size_curve"] = new JsonArray(
                        new JsonObject { ["age"] = 0.0, ["value"] = 0.12 },
                        new JsonObject { ["age"] = 0.7, ["value"] = 0.07 },
                        new JsonObject { ["age"] = 1.0, ["value"] = 0.01 }),
                    ["color_curve"] = new JsonArray(
                        new JsonObject { ["age"] = 0.0, ["color"] = WithAlpha(c0, "ff") },
                        new JsonObject { ["age"] = 0.5, ["color"] = WithAlpha(c1, "ee") },
                        new JsonObject { ["age"] = 1.0, ["color"] = WithAlpha(c2, "00") }),
                }),
                ["lights"] = new JsonArray(new JsonObject
                {
                    ["color"] = lightHex,
                    ["intensity"] = 2.6,
                    ["range"] = 4.5,
                    ["offset"] = new JsonArray(0.0, 0.55, 0.0),
                }),
            },
            _ => new JsonObject // embers
            {
                ["type"] = "fx",
                ["id"] = fxId,
                ["name"] = displayName,
                ["particles"] = new JsonArray(new JsonObject
                {
                    ["mode"] = "loop",
                    ["rate"] = 14,
                    ["max_particles"] = 36,
                    ["blend"] = "additive",
                    ["sampling"] = sampling,
                    ["lifetime"] = new JsonArray(0.55, 1.35),
                    ["offset"] = new JsonArray(0.0, 0.08, 0.0),
                    ["velocity_min"] = new JsonArray(-0.14, 0.24, -0.14),
                    ["velocity_max"] = new JsonArray(0.14, 0.62, 0.14),
                    ["acceleration"] = new JsonArray(0.0, 0.09, 0.0),
                    ["softness"] = 0.12,
                    ["size_curve"] = new JsonArray(
                        new JsonObject { ["age"] = 0.0, ["value"] = 0.075 },
                        new JsonObject { ["age"] = 0.45, ["value"] = 0.05 },
                        new JsonObject { ["age"] = 1.0, ["value"] = 0.01 }),
                    ["color_curve"] = new JsonArray(
                        new JsonObject { ["age"] = 0.0, ["color"] = WithAlpha(c0, "f0") },
                        new JsonObject { ["age"] = 0.4, ["color"] = WithAlpha(c1, "dd") },
                        new JsonObject { ["age"] = 1.0, ["color"] = WithAlpha(c2, "00") }),
                }),
                ["lights"] = new JsonArray(new JsonObject
                {
                    ["color"] = lightHex,
                    ["intensity"] = 1.55,
                    ["range"] = 3.9,
                    ["offset"] = new JsonArray(0.0, 0.12, 0.0),
                    ["flicker_speed"] = 5.5,
                    ["flicker_amount"] = 0.18,
                }),
            },
        };
    }

    private static (string C0, string C1, string C2, string LightHex) PickPaletteColors(string template, StyleProfile? style)
    {
        if (style?.Palette?.Ramps is { Count: > 0 } ramps)
        {
            string preferredRamp = template is "aura" or "beam" ? "arcane" : "fire";
            if (!ramps.TryGetValue(preferredRamp, out IReadOnlyList<string>? ramp))
            {
                ramp = ramps.Values.FirstOrDefault(r => r.Count >= 2);
            }

            if (ramp is { Count: >= 3 })
            {
                string bright = NormalizeRgb(ramp[^1]);
                string mid = NormalizeRgb(ramp[ramp.Count / 2]);
                string deep = NormalizeRgb(ramp[0]);
                return (bright, mid, deep, mid);
            }
        }

        if (style?.Palette?.Colors is { Count: > 0 } colors)
        {
            string? accent = colors.TryGetValue("accent", out string? a) ? a
                : colors.TryGetValue("gold", out string? g) ? g
                : colors.TryGetValue("torch", out string? t) ? t
                : colors.Values.FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(accent))
            {
                string rgb = NormalizeRgb(accent);
                return ("#fff4c8", rgb, "#2a0e08", rgb);
            }
        }

        return template is "aura" or "beam"
            ? ("#e8f4ff", "#88c4ff", "#203868", "#9ec6f2")
            : ("#fff0b8", "#f29438", "#3a1006", "#ff9e42");
    }

    private static string NormalizeRgb(string hex)
    {
        string raw = hex.Trim().TrimStart('#');
        if (raw.Length == 3)
        {
            return $"#{raw[0]}{raw[0]}{raw[1]}{raw[1]}{raw[2]}{raw[2]}".ToLowerInvariant();
        }

        if (raw.Length >= 6)
        {
            return $"#{raw[..6]}".ToLowerInvariant();
        }

        return "#ffaa44";
    }

    private static string WithAlpha(string rgbHex, string alphaHex) =>
        $"{NormalizeRgb(rgbHex)}{alphaHex.ToLowerInvariant()}";

    private static FxExportRecord? ReadExportRecord(string dir)
    {
        string path = Path.Combine(dir, "tales-export.json");
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
            JsonElement root = doc.RootElement;
            int format = root.TryGetProperty("format", out JsonElement f) && f.TryGetInt32(out int fv) ? fv : CurrentFormat;
            string fxId = root.TryGetProperty("fx_id", out JsonElement id) ? id.GetString() ?? Path.GetFileName(dir) : Path.GetFileName(dir);
            string targetFile = root.TryGetProperty("target_file", out JsonElement tf) ? tf.GetString() ?? DefaultTargetFile : DefaultTargetFile;
            string? sourceHash = root.TryGetProperty("source_hash", out JsonElement sh) && sh.ValueKind == JsonValueKind.String ? sh.GetString() : null;
            string? exportedAt = root.TryGetProperty("exported_at", out JsonElement ea) && ea.ValueKind == JsonValueKind.String ? ea.GetString() : null;
            return new FxExportRecord(format, fxId, targetFile, sourceHash, exportedAt);
        }
        catch
        {
            return null;
        }
    }

    private static void WriteExportRecord(string dir, FxExportRecord record)
    {
        JsonObject obj = new()
        {
            ["format"] = record.Format,
            ["fx_id"] = record.FxId,
            ["target_file"] = record.TargetFile,
        };
        if (!string.IsNullOrEmpty(record.SourceHash))
        {
            obj["source_hash"] = record.SourceHash;
        }

        if (!string.IsNullOrEmpty(record.ExportedAt))
        {
            obj["exported_at"] = record.ExportedAt;
        }

        File.WriteAllText(Path.Combine(dir, "tales-export.json"), obj.ToJsonString(PrettyJson) + "\n", Encoding.UTF8);
    }

    private static IReadOnlyList<FxReviewFlag> ReadFlags(string dir)
    {
        string path = Path.Combine(dir, "review-flags.json");
        if (!File.Exists(path))
        {
            return [];
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
            if (!doc.RootElement.TryGetProperty("flags", out JsonElement arr) || arr.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            List<FxReviewFlag> flags = [];
            foreach (JsonElement el in arr.EnumerateArray())
            {
                flags.Add(new FxReviewFlag(
                    Id: el.TryGetProperty("id", out JsonElement id) ? id.GetString() ?? "flag" : "flag",
                    Tag: el.TryGetProperty("tag", out JsonElement tag) ? tag.GetString() ?? "note" : "note",
                    Note: el.TryGetProperty("note", out JsonElement note) ? note.GetString() ?? "" : "",
                    Status: el.TryGetProperty("status", out JsonElement st) ? st.GetString() ?? "open" : "open",
                    Author: el.TryGetProperty("author", out JsonElement au) && au.ValueKind == JsonValueKind.String ? au.GetString() : null,
                    CreatedAt: el.TryGetProperty("created_at", out JsonElement cr) ? cr.GetString() ?? "" : "",
                    ResolvedAt: el.TryGetProperty("resolved_at", out JsonElement ra) && ra.ValueKind == JsonValueKind.String ? ra.GetString() : null,
                    Resolution: el.TryGetProperty("resolution", out JsonElement res) && res.ValueKind == JsonValueKind.String ? res.GetString() : null));
            }

            return flags;
        }
        catch
        {
            return [];
        }
    }

    private static void WriteFlags(string dir, string fxId, IReadOnlyList<FxReviewFlag> flags)
    {
        JsonArray arr = new();
        foreach (FxReviewFlag flag in flags)
        {
            JsonObject o = new()
            {
                ["id"] = flag.Id,
                ["tag"] = flag.Tag,
                ["note"] = flag.Note,
                ["status"] = flag.Status,
                ["created_at"] = flag.CreatedAt,
            };
            if (!string.IsNullOrEmpty(flag.Author))
            {
                o["author"] = flag.Author;
            }

            if (!string.IsNullOrEmpty(flag.ResolvedAt))
            {
                o["resolved_at"] = flag.ResolvedAt;
            }

            if (!string.IsNullOrEmpty(flag.Resolution))
            {
                o["resolution"] = flag.Resolution;
            }

            arr.Add((JsonNode?)o);
        }

        JsonObject root = new()
        {
            ["format"] = CurrentFormat,
            ["fx_id"] = fxId,
            ["flags"] = arr,
        };
        File.WriteAllText(Path.Combine(dir, "review-flags.json"), root.ToJsonString(PrettyJson) + "\n", Encoding.UTF8);
    }

    private static FxGenerationLog? ReadGeneration(string dir, string fxId)
    {
        string path = Path.Combine(dir, "generation.json");
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
            JsonElement root = doc.RootElement;
            int format = root.TryGetProperty("format", out JsonElement f) && f.TryGetInt32(out int fv) ? fv : CurrentFormat;
            string kind = root.TryGetProperty("kind", out JsonElement k) && k.ValueKind == JsonValueKind.String ? k.GetString() ?? "flipbook" : "flipbook";
            string? selected = root.TryGetProperty("selected", out JsonElement sel) && sel.ValueKind == JsonValueKind.String ? sel.GetString() : null;
            List<FxDraftCandidate> drafts = [];
            if (root.TryGetProperty("drafts", out JsonElement arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement el in arr.EnumerateArray())
                {
                    drafts.Add(new FxDraftCandidate(
                        Id: el.TryGetProperty("id", out JsonElement id) ? id.GetString() ?? "" : "",
                        File: el.TryGetProperty("file", out JsonElement file) ? file.GetString() ?? "" : "",
                        Label: el.TryGetProperty("label", out JsonElement lbl) && lbl.ValueKind == JsonValueKind.String ? lbl.GetString() : null,
                        Round: el.TryGetProperty("round", out JsonElement rnd) && rnd.TryGetInt32(out int rv) ? rv : null,
                        Seed: el.TryGetProperty("seed", out JsonElement seed) && seed.TryGetInt64(out long sv) ? sv : null,
                        Prompt: el.TryGetProperty("prompt", out JsonElement pr) && pr.ValueKind == JsonValueKind.String ? pr.GetString() : null,
                        Model: el.TryGetProperty("model", out JsonElement md) && md.ValueKind == JsonValueKind.String ? md.GetString() : null,
                        Frames: el.TryGetProperty("frames", out JsonElement fr) && fr.TryGetInt32(out int frv) ? frv : null,
                        Fps: el.TryGetProperty("fps", out JsonElement fps) && fps.TryGetDouble(out double fpsv) ? fpsv : null,
                        Verdict: el.TryGetProperty("verdict", out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "pending" : "pending",
                        Note: el.TryGetProperty("note", out JsonElement n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null,
                        CreatedAt: el.TryGetProperty("created_at", out JsonElement ca) && ca.ValueKind == JsonValueKind.String ? ca.GetString() : null));
                }
            }

            return new FxGenerationLog(format, fxId, kind, selected, drafts);
        }
        catch
        {
            return null;
        }
    }

    private static void WriteGeneration(string dir, FxGenerationLog log)
    {
        JsonArray arr = new();
        foreach (FxDraftCandidate d in log.Drafts)
        {
            JsonObject o = new()
            {
                ["id"] = d.Id,
                ["file"] = d.File,
                ["verdict"] = d.Verdict,
            };
            if (!string.IsNullOrEmpty(d.Label)) o["label"] = d.Label;
            if (d.Round is int r) o["round"] = r;
            if (d.Seed is long s) o["seed"] = s;
            if (!string.IsNullOrEmpty(d.Prompt)) o["prompt"] = d.Prompt;
            if (!string.IsNullOrEmpty(d.Model)) o["model"] = d.Model;
            if (d.Frames is int fr) o["frames"] = fr;
            if (d.Fps is double fps) o["fps"] = fps;
            if (!string.IsNullOrEmpty(d.Note)) o["note"] = d.Note;
            if (!string.IsNullOrEmpty(d.CreatedAt)) o["created_at"] = d.CreatedAt;
            arr.Add((JsonNode?)o);
        }

        JsonObject root = new()
        {
            ["format"] = log.Format,
            ["fx_id"] = log.FxId,
            ["kind"] = log.Kind,
            ["selected"] = log.Selected,
            ["drafts"] = arr,
        };
        File.WriteAllText(Path.Combine(dir, "generation.json"), root.ToJsonString(PrettyJson) + "\n", Encoding.UTF8);
    }

    private static bool TryGetDouble(JsonNode? node, out double value)
    {
        value = 0;
        if (node is not JsonValue jv)
        {
            return false;
        }

        if (jv.TryGetValue(out double d))
        {
            value = d;
            return !double.IsNaN(d) && !double.IsInfinity(d);
        }

        if (jv.TryGetValue(out int i))
        {
            value = i;
            return true;
        }

        return false;
    }

    private static bool TryGetInt(JsonNode? node, out int value)
    {
        value = 0;
        return node is JsonValue jv && jv.TryGetValue(out value);
    }

    private static bool IsHexColor(JsonNode node) =>
        node is JsonValue jv && jv.TryGetValue(out string? s) && s is not null && HexColorPattern.IsMatch(s);

    private static bool IsHexRgb(JsonNode node) =>
        node is JsonValue jv && jv.TryGetValue(out string? s) && s is not null && HexRgbPattern.IsMatch(s);

    private static string HumanizeId(string id)
    {
        string[] parts = id.Split(['_', '-'], StringSplitOptions.RemoveEmptyEntries);
        return string.Join(' ', parts.Select(p => char.ToUpperInvariant(p[0]) + p[1..]));
    }
}
