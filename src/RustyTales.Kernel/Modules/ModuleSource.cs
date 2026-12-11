namespace RustyTales.Kernel.Modules;

/// <summary>
/// Where a module's files come from: a directory (the CLI, authoring) or an
/// Engine content bundle or container (the Game). Paths are module-relative
/// with <c>/</c> separators.
/// </summary>
public abstract class ModuleSource
{
    /// <summary>Where the module is, as a person would look for it: a directory or a bundle name.</summary>
    public abstract string Location { get; }

    private static long s_nextKey;

    private string? _key;

    /// <summary>
    /// A packed module's content identity, read from its Engine bundle or
    /// container: the same for the same container on any machine, so saves
    /// pin it and hosted play matches it. Tales only compares it. Null for a
    /// module read from a directory, which has no packed identity.
    /// </summary>
    public abstract string? Identity { get; }

    /// <summary>
    /// A key for caching what was read from this source: its identity, or for
    /// a directory one unique to this source object (a reload makes a new one).
    /// </summary>
    public string CacheKey => _key ??= Identity ?? $"{Location}#{Interlocked.Increment(ref s_nextKey)}";

    /// <summary>
    /// Every file's relative path in ordinal order. Parts that can't be listed
    /// are left out and reported in <paramref name="diagnostics"/>.
    /// </summary>
    public abstract IReadOnlyList<string> ListFiles(string? module, List<ModuleDiagnostic> diagnostics);

    public abstract bool Contains(string relativePath);

    /// <summary>
    /// True when the module's <c>.rusty-exclude</c> leaves the file out of its
    /// bundle (<see cref="BundleExclusions"/>). Only a directory has excluded
    /// files: a bundle or container never had them.
    /// </summary>
    public virtual bool Excludes(string relativePath) => false;

    /// <exception cref="IOException">The file can't be read.</exception>
    /// <exception cref="UnauthorizedAccessException">The file can't be read.</exception>
    public abstract byte[] Read(string relativePath);

    /// <summary>A file's location for diagnostics.</summary>
    public abstract string PathOf(string relativePath);

    public string ManifestPath => PathOf(ManifestReader.FileName);

    /// <summary>
    /// Whether two sources hold the same module files: equal identities when
    /// both have one, otherwise the same kept files with the same bytes. Only
    /// two copies of one module version are ever compared, so reading them is
    /// rare.
    /// </summary>
    public static bool SameContent(ModuleSource left, ModuleSource right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        if (left.Identity is string leftIdentity && right.Identity is string rightIdentity)
        {
            return leftIdentity == rightIdentity;
        }

        IReadOnlyList<string> files = left.ListFiles(null, []);
        if (!files.SequenceEqual(right.ListFiles(null, []), StringComparer.Ordinal))
        {
            return false;
        }

        foreach (string file in files)
        {
            try
            {
                if (!left.Read(file).AsSpan().SequenceEqual(right.Read(file)))
                {
                    return false;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>A module directory on disk.</summary>
public sealed class DirectoryModuleSource : ModuleSource
{
    private readonly BundleExclusions _exclusions;

    public DirectoryModuleSource(string directory)
    {
        Directory = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(directory));
        _exclusions = BundleExclusions.Read(Directory);
    }

    public string Directory { get; }

    public override string Location => Directory;

    /// <summary>None: a directory isn't packed.</summary>
    public override string? Identity => null;

    /// <summary>The files the bundle keeps: <c>.rusty-exclude</c> leaves the rest out.</summary>
    public override IReadOnlyList<string> ListFiles(string? module, List<ModuleDiagnostic> diagnostics)
    {
        List<string> files = [];
        List(Directory, files, module, diagnostics);
        return files.Where(file => !_exclusions.Excludes(file)).Order(StringComparer.Ordinal).ToList();
    }

    public override bool Contains(string relativePath) => !Excludes(relativePath) && File.Exists(PathOf(relativePath));

    public override bool Excludes(string relativePath) => _exclusions.Excludes(relativePath);

    public override byte[] Read(string relativePath) => File.ReadAllBytes(PathOf(relativePath));

    public override string PathOf(string relativePath) => System.IO.Path.Combine(Directory, relativePath);

    private void List(string directory, List<string> files, string? module, List<ModuleDiagnostic> diagnostics)
    {
        List<string>? here = DirectoryListing.List(directory, directories: false, module, diagnostics);
        List<string>? children = here is null ? null : DirectoryListing.List(directory, directories: true, module, diagnostics);
        if (here is null || children is null)
        {
            return;
        }

        files.AddRange(here.Select(Relative));
        foreach (string child in children)
        {
            List(child, files, module, diagnostics);
        }
    }

    private string Relative(string path) => System.IO.Path.GetRelativePath(Directory, path).Replace('\\', '/');
}
