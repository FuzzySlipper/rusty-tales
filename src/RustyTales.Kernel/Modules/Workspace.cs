using System.Text.Json;

namespace RustyTales.Kernel.Modules;

/// <summary>
/// The path of one entry in <c>tales.json</c>, retaining its source JSON
/// path for actionable diagnostics.
/// </summary>
public sealed record WorkspacePath(string Entry, string FullPath, string JsonPath);

/// <summary>
/// The optional authoring part of a workspace manifest. Module entries point
/// at runtime module source directories; staging and exports are generated
/// locations and are not module search paths.
/// </summary>
public sealed record AuthoringWorkspace(
    IReadOnlyList<WorkspacePath> ModulePaths,
    WorkspacePath Staging,
    WorkspacePath Exports)
{
    public IReadOnlyList<string> ModuleDirectories => ModulePaths.Select(path => path.FullPath).ToList();

    public string StagingDirectory => Staging.FullPath;

    public string ExportsDirectory => Exports.FullPath;
}

/// <summary>
/// The Tales a workspace with native module domains builds against: the
/// repository to fetch it from and the exact commit. A consumer repository
/// records it so the pair that worked is written down; its build starts from
/// the consumer and fetches Tales at that commit.
/// </summary>
/// <param name="Repository">A git URL or local path of a <c>rusty-tales</c> repository.</param>
/// <param name="Commit">The full 40-character commit ID.</param>
public sealed record TalesPairing(string Repository, string Commit)
{
    public const string FormatDescription = "{ \"repository\": \"https://github.com/FuzzySlipper/rusty-tales.git\", \"commit\": \"<40-character commit ID>\" }";

    public static bool IsCommit(string text)
    {
        return text.Length == 40 && text.All(character => character is (>= '0' and <= '9') or (>= 'a' and <= 'f'));
    }
}

/// <summary>
/// The shared <c>tales.json</c> workspace contract. The top-level
/// <c>modules</c> list remains the dependency search path used by existing
/// module commands. <c>authoring</c> is optional so standalone modules and
/// modules-only workspace files remain valid.
/// </summary>
public sealed class Workspace
{
    public const string FileName = "tales.json";

    public static readonly IReadOnlyList<string> EditableDirectoryNames =
    [
        "canon",
        "art/references",
        "art/accepted",
        "art/rejected",
        "prompts",
        "scripts",
    ];

    private Workspace(
        string rootDirectory,
        string manifestPath,
        IReadOnlyList<WorkspacePath> modulePaths,
        AuthoringWorkspace? authoring,
        TalesPairing? tales,
        ModuleVersion? talesRelease)
    {
        RootDirectory = rootDirectory;
        ManifestPath = manifestPath;
        ModulePaths = modulePaths;
        Authoring = authoring;
        Tales = tales;
        TalesRelease = talesRelease;
    }

    public string RootDirectory { get; }

    public string ManifestPath { get; }

    /// <summary>Raw top-level entries and their resolved paths.</summary>
    public IReadOnlyList<WorkspacePath> ModulePaths { get; }

    /// <summary>The top-level module search directories.</summary>
    public IReadOnlyList<string> ModuleDirectories => ModulePaths.Select(path => path.FullPath).ToList();

    /// <summary>The optional authoring contract.</summary>
    public AuthoringWorkspace? Authoring { get; }

    /// <summary>The Tales commit the workspace builds against, when it records one (a workspace with native domains does).</summary>
    public TalesPairing? Tales { get; }

    /// <summary>
    /// The prebuilt Tales release the workspace runs on (<c>"tales": { "version" }</c>),
    /// which the installed <c>tales</c> command picks from its cache. A workspace records
    /// either this or a source <see cref="Tales"/> pairing.
    /// </summary>
    public ModuleVersion? TalesRelease { get; }

    /// <summary>
    /// Returns this workspace if it already declares <c>authoring</c>; otherwise infers an authoring
    /// layout from module subdirectories inside <see cref="RootDirectory"/> listed under <see cref="ModulePaths"/>
    /// (with default <c>.tales/staged</c> and <c>exports</c>), or <c>null</c> if none are found.
    /// </summary>
    public Workspace? WithInferredAuthoring()
    {
        if (Authoring is not null)
        {
            return this;
        }

        string rootWithSep = Path.TrimEndingDirectorySeparator(Path.GetFullPath(RootDirectory)) + Path.DirectorySeparatorChar;
        List<WorkspacePath> inferred = [];
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (WorkspacePath search in ModulePaths)
        {
            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(search.FullPath));
            if (!full.StartsWith(rootWithSep, StringComparison.Ordinal) && !string.Equals(full, Path.TrimEndingDirectorySeparator(Path.GetFullPath(RootDirectory)), StringComparison.Ordinal))
            {
                continue;
            }

            if (!Directory.Exists(full))
            {
                continue;
            }

            if (File.Exists(Path.Combine(full, "module.json")))
            {
                if (seen.Add(full))
                {
                    string rel = Path.GetRelativePath(RootDirectory, full).Replace('\\', '/');
                    inferred.Add(new WorkspacePath(rel, full, search.JsonPath));
                }

                continue;
            }

            foreach (string sub in Directory.GetDirectories(full).Order(StringComparer.Ordinal))
            {
                string fullSub = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sub));
                if (File.Exists(Path.Combine(fullSub, "module.json")) && seen.Add(fullSub))
                {
                    string rel = Path.GetRelativePath(RootDirectory, fullSub).Replace('\\', '/');
                    inferred.Add(new WorkspacePath(rel, fullSub, search.JsonPath));
                }
            }
        }

        if (inferred.Count == 0)
        {
            return null;
        }

        AuthoringWorkspace authoring = new(
            inferred,
            new WorkspacePath(".tales/staged", Path.Combine(RootDirectory, ".tales", "staged"), "$.authoring.staging"),
            new WorkspacePath("exports", Path.Combine(RootDirectory, "exports"), "$.authoring.exports"));
        return new Workspace(RootDirectory, ManifestPath, ModulePaths, authoring, Tales, TalesRelease);
    }

    /// <summary>Finds the nearest workspace manifest from a file or directory path.</summary>
    public static string? FindManifest(string start)
    {
        string fullStart = Path.GetFullPath(start);
        DirectoryInfo directory = File.Exists(fullStart)
            ? new FileInfo(fullStart).Directory!
            : new DirectoryInfo(fullStart);
        for (DirectoryInfo? current = directory; current is not null; current = current.Parent)
        {
            string candidate = Path.Combine(current.FullName, FileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>Reads a workspace directory or its <c>tales.json</c>.</summary>
    public static Workspace? Read(string path, List<ModuleDiagnostic> diagnostics)
    {
        string manifestPath = GetManifestPath(path);
        if (!File.Exists(manifestPath))
        {
            diagnostics.Add(new ModuleDiagnostic(
                "workspace.not-found",
                $"No {FileName} was found at {manifestPath}. Run `tales workspace new <dir>` or pass a path inside an existing workspace.",
                File: manifestPath,
                JsonPath: "$"));
            return null;
        }

        using JsonDocument? document = JsonFiles.Parse(manifestPath, null, diagnostics);
        if (document is null)
        {
            return null;
        }

        JsonElement root = document.RootElement;
        const string Shape = "{ \"modules\": [\"modules\"], \"authoring\": { \"modules\": [\"modules/my-campaign\"], \"staging\": \".tales/staged\", \"exports\": \"exports\" } }";
        if (root.ValueKind != JsonValueKind.Object)
        {
            diagnostics.Add(new ModuleDiagnostic(
                "workspace.type",
                $"{FileName} must be an object like {Shape}.",
                File: manifestPath,
                JsonPath: "$"));
            return null;
        }

        foreach (JsonProperty property in root.EnumerateObject())
        {
            if (property.Name is not ("modules" or "authoring" or "tales"))
            {
                diagnostics.Add(new ModuleDiagnostic(
                    "workspace.unknown-field",
                    $"'{property.Name}' is not a {FileName} field. Use \"modules\", optional \"authoring\": {Shape}, and optional \"tales\": {TalesReleaseShape} or {TalesPairing.FormatDescription}.",
                    File: manifestPath,
                    JsonPath: $"$.{property.Name}"));
            }
        }

        string rootDirectory = Path.GetDirectoryName(manifestPath)!;
        List<WorkspacePath> modulePaths = ReadPaths(
            root,
            "modules",
            manifestPath,
            rootDirectory,
            required: true,
            "workspace.modules",
            diagnostics);

        AuthoringWorkspace? authoring = null;
        if (root.TryGetProperty("authoring", out JsonElement authoringElement))
        {
            authoring = ReadAuthoring(authoringElement, manifestPath, rootDirectory, diagnostics);
        }

        TalesPairing? tales = null;
        ModuleVersion? talesRelease = null;
        if (root.TryGetProperty("tales", out JsonElement talesElement))
        {
            if (talesElement.ValueKind == JsonValueKind.Object && talesElement.TryGetProperty("version", out JsonElement versionElement))
            {
                talesRelease = ReadTalesRelease(talesElement, versionElement, manifestPath, diagnostics);
            }
            else
            {
                tales = ReadTales(talesElement, manifestPath, diagnostics);
            }
        }

        return new Workspace(rootDirectory, manifestPath, modulePaths, authoring, tales, talesRelease);
    }

    /// <summary>Reads the nearest workspace from a file or directory path.</summary>
    public static Workspace? Find(string start, List<ModuleDiagnostic> diagnostics)
    {
        string? manifest = FindManifest(start);
        if (manifest is null)
        {
            string fullStart = Path.GetFullPath(start);
            string searchRoot = File.Exists(fullStart)
                ? Path.GetDirectoryName(fullStart)!
                : fullStart;
            diagnostics.Add(new ModuleDiagnostic(
                "workspace.not-found",
                $"No {FileName} was found at or above {fullStart}. Run `tales workspace new <dir>` to create one.",
                File: Path.Combine(searchRoot, FileName),
                JsonPath: "$"));
            return null;
        }

        return Read(manifest, diagnostics);
    }

    public IReadOnlyList<WorkspaceDirectory> EditableDirectories()
    {
        return EditableDirectoryNames
            .Select(name => new WorkspaceDirectory(name, Path.GetFullPath(Path.Combine(RootDirectory, name)), Directory.Exists(Path.Combine(RootDirectory, name))))
            .ToList();
    }

    private const string TalesReleaseShape = "{ \"version\": \"0.1.0\" }";

    private static ModuleVersion? ReadTalesRelease(JsonElement tales, JsonElement version, string manifestPath, List<ModuleDiagnostic> diagnostics)
    {
        int errorsBefore = diagnostics.Count;
        foreach (JsonProperty property in tales.EnumerateObject().Where(property => property.Name != "version"))
        {
            diagnostics.Add(new ModuleDiagnostic("workspace.tales.unknown-field", $"'{property.Name}' is not a field of a Tales release pin. A workspace records either the release it runs on, {TalesReleaseShape}, or a source pairing, {TalesPairing.FormatDescription}.", File: manifestPath, JsonPath: $"$.tales.{property.Name}"));
        }

        if (version.ValueKind != JsonValueKind.String || !ModuleVersion.TryParse(version.GetString()!, out ModuleVersion parsed))
        {
            diagnostics.Add(new ModuleDiagnostic("workspace.tales.version", $"'tales.version' must be the MAJOR.MINOR.PATCH version of a Tales release (`tales --version`), like {TalesReleaseShape}.", File: manifestPath, JsonPath: "$.tales.version"));
            return null;
        }

        return diagnostics.Count > errorsBefore ? null : parsed;
    }

    private static TalesPairing? ReadTales(JsonElement tales, string manifestPath, List<ModuleDiagnostic> diagnostics)
    {
        string shape = TalesPairing.FormatDescription;
        if (tales.ValueKind != JsonValueKind.Object)
        {
            diagnostics.Add(new ModuleDiagnostic("workspace.tales.type", $"'tales' must be an object like {shape}.", File: manifestPath, JsonPath: "$.tales"));
            return null;
        }

        int errorsBefore = diagnostics.Count;
        foreach (JsonProperty property in tales.EnumerateObject())
        {
            if (property.Name is not ("repository" or "commit"))
            {
                diagnostics.Add(new ModuleDiagnostic("workspace.tales.unknown-field", $"'{property.Name}' is not a tales field. Use \"repository\" and \"commit\": {shape}.", File: manifestPath, JsonPath: $"$.tales.{property.Name}"));
            }
        }

        string? repository = tales.TryGetProperty("repository", out JsonElement repositoryValue) && repositoryValue.ValueKind == JsonValueKind.String
            ? repositoryValue.GetString()
            : null;
        if (string.IsNullOrWhiteSpace(repository))
        {
            diagnostics.Add(new ModuleDiagnostic("workspace.tales.repository", $"'tales' needs \"repository\": the git URL or local path of the rusty-tales repository, like {shape}.", File: manifestPath, JsonPath: "$.tales.repository"));
        }

        string? commit = tales.TryGetProperty("commit", out JsonElement commitValue) && commitValue.ValueKind == JsonValueKind.String
            ? commitValue.GetString()
            : null;
        if (commit is null || !TalesPairing.IsCommit(commit))
        {
            diagnostics.Add(new ModuleDiagnostic("workspace.tales.commit", "'tales' needs \"commit\": the full 40-character lowercase commit ID of Tales this workspace builds against (`git rev-parse HEAD` in that Tales checkout, or `tales workspace pair`).", File: manifestPath, JsonPath: "$.tales.commit"));
        }

        return diagnostics.Count > errorsBefore ? null : new TalesPairing(repository!, commit!);
    }

    private static AuthoringWorkspace? ReadAuthoring(
        JsonElement authoring,
        string manifestPath,
        string rootDirectory,
        List<ModuleDiagnostic> diagnostics)
    {
        const string Shape = "{ \"modules\": [\"modules/my-campaign\"], \"staging\": \".tales/staged\", \"exports\": \"exports\" }";
        if (authoring.ValueKind != JsonValueKind.Object)
        {
            diagnostics.Add(new ModuleDiagnostic(
                "workspace.authoring.type",
                $"'authoring' must be an object like {Shape}.",
                File: manifestPath,
                JsonPath: "$.authoring"));
            return null;
        }

        foreach (JsonProperty property in authoring.EnumerateObject())
        {
            if (property.Name is not ("modules" or "staging" or "exports"))
            {
                diagnostics.Add(new ModuleDiagnostic(
                    "workspace.authoring.unknown-field",
                    $"'{property.Name}' is not an authoring field. Use \"modules\", \"staging\" and \"exports\": {Shape}.",
                    File: manifestPath,
                    JsonPath: $"$.authoring.{property.Name}"));
            }
        }

        List<WorkspacePath> modulePaths = ReadPaths(
            authoring,
            "modules",
            manifestPath,
            rootDirectory,
            required: true,
            "workspace.authoring.modules",
            diagnostics,
            prefix: "$.authoring");
        WorkspacePath staging = ReadPath(
            authoring,
            "staging",
            manifestPath,
            rootDirectory,
            required: true,
            "workspace.authoring.staging",
            diagnostics,
            prefix: "$.authoring")
            ?? new WorkspacePath(".tales/staged", Path.GetFullPath(Path.Combine(rootDirectory, ".tales/staged")), "$.authoring.staging");
        WorkspacePath exports = ReadPath(
            authoring,
            "exports",
            manifestPath,
            rootDirectory,
            required: true,
            "workspace.authoring.exports",
            diagnostics,
            prefix: "$.authoring")
            ?? new WorkspacePath("exports", Path.GetFullPath(Path.Combine(rootDirectory, "exports")), "$.authoring.exports");
        return new AuthoringWorkspace(modulePaths, staging, exports);
    }

    private static List<WorkspacePath> ReadPaths(
        JsonElement parent,
        string propertyName,
        string manifestPath,
        string rootDirectory,
        bool required,
        string rule,
        List<ModuleDiagnostic> diagnostics,
        string prefix = "$")
    {
        string jsonPath = $"{prefix}.{propertyName}";
        if (!parent.TryGetProperty(propertyName, out JsonElement value))
        {
            if (required)
            {
                diagnostics.Add(new ModuleDiagnostic(
                    rule,
                    $"{FileName} needs a \"{propertyName}\" array of directory path strings.",
                    File: manifestPath,
                    JsonPath: jsonPath));
            }

            return [];
        }

        if (value.ValueKind != JsonValueKind.Array)
        {
            diagnostics.Add(new ModuleDiagnostic(
                rule,
                $"\"{propertyName}\" must be an array of directory path strings.",
                File: manifestPath,
                JsonPath: jsonPath));
            return [];
        }

        List<WorkspacePath> paths = [];
        int index = 0;
        foreach (JsonElement entry in value.EnumerateArray())
        {
            string at = $"{jsonPath}[{index}]";
            WorkspacePath? path = ReadPathValue(entry, at, manifestPath, rootDirectory, rule, diagnostics);
            if (path is not null)
            {
                paths.Add(path);
            }

            index++;
        }

        return paths;
    }

    private static WorkspacePath? ReadPath(
        JsonElement parent,
        string propertyName,
        string manifestPath,
        string rootDirectory,
        bool required,
        string rule,
        List<ModuleDiagnostic> diagnostics,
        string prefix)
    {
        string jsonPath = $"{prefix}.{propertyName}";
        if (!parent.TryGetProperty(propertyName, out JsonElement value))
        {
            if (required)
            {
                diagnostics.Add(new ModuleDiagnostic(
                    rule,
                    $"{FileName} needs \"{propertyName}\" as a non-empty directory path string.",
                    File: manifestPath,
                    JsonPath: jsonPath));
            }

            return null;
        }

        return ReadPathValue(value, jsonPath, manifestPath, rootDirectory, rule, diagnostics);
    }

    private static WorkspacePath? ReadPathValue(
        JsonElement value,
        string jsonPath,
        string manifestPath,
        string rootDirectory,
        string rule,
        List<ModuleDiagnostic> diagnostics)
    {
        if (value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(value.GetString()))
        {
            diagnostics.Add(new ModuleDiagnostic(
                rule,
                "The value must be a non-empty directory path string relative to tales.json (or an absolute path).",
                File: manifestPath,
                JsonPath: jsonPath));
            return null;
        }

        string entry = value.GetString()!;
        try
        {
            string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(rootDirectory, entry)));
            return new WorkspacePath(entry, fullPath, jsonPath);
        }
        catch (ArgumentException exception)
        {
            diagnostics.Add(new ModuleDiagnostic(
                rule,
                $"'{entry}' is not a valid directory path: {exception.Message}",
                File: manifestPath,
                JsonPath: jsonPath));
            return null;
        }
    }

    private static string GetManifestPath(string path)
    {
        string fullPath = Path.GetFullPath(path);
        return File.Exists(fullPath) || string.Equals(Path.GetFileName(fullPath), FileName, StringComparison.Ordinal)
            ? fullPath
            : Path.Combine(fullPath, FileName);
    }
}

/// <summary>A conventional editable workspace directory and its presence.</summary>
public sealed record WorkspaceDirectory(string Name, string Path, bool Exists);
