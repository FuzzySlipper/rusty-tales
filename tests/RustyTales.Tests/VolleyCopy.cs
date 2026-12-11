namespace RustyTales.Tests;

/// <summary>
/// A copy of the volley fixture workspace's modules in a test's scratch
/// directory, without compiled scripts, so a test that plays volley-tale
/// compiles its TypeScript itself (with <c>tales module validate</c>, through
/// Node) and never writes into the repository.
/// </summary>
internal static class VolleyCopy
{
    public static readonly string Workspace = Path.Combine(Rules.RepositoryRoot, "tests", "Fixtures", "volley-workspace");

    /// <summary>Copies the modules into <c>&lt;scratch&gt;/modules</c>; returns the copied volley-tale directory.</summary>
    public static string Into(TempModules scratch)
    {
        string from = Path.Combine(Workspace, "modules");
        string to = Path.Combine(scratch.Root, "modules");
        foreach (string file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(from, file).Replace('\\', '/');
            if (relative.Contains("/scripts/out/", StringComparison.Ordinal) || relative.Contains("/bin/", StringComparison.Ordinal) || relative.Contains("/obj/", StringComparison.Ordinal))
            {
                continue;
            }

            string target = Path.Combine(to, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }

        return Path.Combine(to, "volley-tale");
    }
}
