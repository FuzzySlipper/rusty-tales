namespace RustyTales.Kernel.Modules;

/// <summary>
/// A module directory's <c>.rusty-exclude</c>: the files the Engine leaves out
/// of the module's content bundle when it stages, reloads or packs it, and so
/// out of its identity. Core applies the same rule to a module directory so a
/// directory, a staged bundle and a packed container with the same files have
/// the same identity (the rule is the Engine's: "Leaving authoring files out of
/// a bundle" in its C# product-project guide).
/// </summary>
/// <remarks>
/// One pattern per trimmed line; blank lines and <c>#</c> lines are skipped.
/// A pattern is anchored at the module root and split on <c>/</c>: a
/// <c>**</c> segment matches zero or more whole segments, any other segment
/// exactly one, with <c>*</c> matching any run of characters. The file itself
/// is always left out.
/// </remarks>
public sealed class BundleExclusions
{
    public const string FileName = ".rusty-exclude";

    /// <summary>What every module leaves out: its authoring folder, script compiler bookkeeping, and Windows thumbnail caches.</summary>
    public const string Standard = """
        # Left out of the module's content bundle, its packed container and its identity
        # (the Engine's .rusty-exclude rule): what made the module but never runs,
        # script compiler metadata, and Windows thumbnail caches.
        source/**
        scripts/out/*.d.ts
        scripts/out/tsconfig.json
        scripts/out/checked
        **/Thumbs.db

        """;

    private readonly List<string[]> _patterns;

    private BundleExclusions(List<string[]> patterns)
    {
        _patterns = patterns;
    }

    /// <summary>Reads <paramref name="directory"/>'s <c>.rusty-exclude</c>; none leaves out only the file itself.</summary>
    public static BundleExclusions Read(string directory)
    {
        string path = Path.Combine(directory, FileName);
        List<string[]> patterns = [];
        if (File.Exists(path))
        {
            foreach (string line in File.ReadAllLines(path))
            {
                string pattern = line.Trim();
                if (pattern.Length > 0 && !pattern.StartsWith('#'))
                {
                    patterns.Add(pattern.Split('/'));
                }
            }
        }

        return new BundleExclusions(patterns);
    }

    /// <summary>True when the file at module-relative <paramref name="relativePath"/> (with <c>/</c>) is left out.</summary>
    public bool Excludes(string relativePath)
    {
        if (relativePath == FileName)
        {
            return true;
        }

        string[] segments = relativePath.Split('/');
        foreach (string[] pattern in _patterns)
        {
            if (Matches(pattern, 0, segments, 0))
            {
                return true;
            }
        }

        return false;
    }

    private static bool Matches(string[] pattern, int p, string[] path, int s)
    {
        if (p == pattern.Length)
        {
            return s == path.Length;
        }

        if (pattern[p] == "**")
        {
            for (int skip = s; skip <= path.Length; skip++)
            {
                if (Matches(pattern, p + 1, path, skip))
                {
                    return true;
                }
            }

            return false;
        }

        return s < path.Length && SegmentMatches(pattern[p], 0, path[s], 0) && Matches(pattern, p + 1, path, s + 1);
    }

    private static bool SegmentMatches(string pattern, int p, string text, int t)
    {
        if (p == pattern.Length)
        {
            return t == text.Length;
        }

        if (pattern[p] == '*')
        {
            for (int skip = t; skip <= text.Length; skip++)
            {
                if (SegmentMatches(pattern, p + 1, text, skip))
                {
                    return true;
                }
            }

            return false;
        }

        return t < text.Length && pattern[p] == text[t] && SegmentMatches(pattern, p + 1, text, t + 1);
    }
}
