namespace RustyTales.Cli;

/// <summary>
/// The prebuilt Tales release this <c>tales</c> runs from, when it runs from
/// one. <c>rusty build --release</c> publishes the CLI into
/// <c>tools/RustyTales.Cli/</c> beside the player's <c>product.rpak</c>, and
/// the release scripts add the TypeScript compiler (<c>typescript/</c>) and
/// the pinned packer (<c>bin/rusty</c>). A CLI run from a build or
/// <c>dotnet run</c> has no release and uses the pair's tools and <c>npx</c>.
/// </summary>
internal static class TalesRelease
{
    /// <summary>The release directory, or null when this CLI isn't in one.</summary>
    public static string? Root { get; } = FindRoot();

    /// <summary>The release's native TypeScript compiler, when it carries one.</summary>
    public static string? TypeScriptCompiler => Existing("typescript", Executable("tsc"));

    /// <summary>The release's own pinned <c>rusty</c> (the content packer), when it carries one.</summary>
    public static string? Rusty => Existing("bin", Executable("rusty"));

    /// <summary>The release's <c>rusty-product-host</c>, when it carries one.</summary>
    public static string? ProductHost => Existing("bin", Executable("rusty-product-host"));

    /// <summary>
    /// The release's prebuilt browser page (<c>web/</c>, <c>rusty build --web</c>
    /// without live debug), which <c>tales workspace export --web</c> copies.
    /// </summary>
    public static string? Web => Root is not null && File.Exists(Path.Combine(Root, "web", "product-bootstrap.json")) ? Path.Combine(Root, "web") : null;

    /// <summary>The release's player launcher, when it carries one.</summary>
    public static string? Launcher => Existing(Executable("rusty-tales"));

    private static string Executable(string name) => OperatingSystem.IsWindows() ? name + ".exe" : name;

    private static string? Existing(params string[] parts)
    {
        if (Root is null)
        {
            return null;
        }

        string path = Path.Combine([Root, .. parts]);
        return File.Exists(path) ? path : null;
    }

    private static string? FindRoot()
    {
        // <release>/tools/RustyTales.Cli/ is where the CLI's assemblies are.
        DirectoryInfo? release = Directory.GetParent(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory))?.Parent;
        return release is not null && File.Exists(Path.Combine(release.FullName, "product.rpak")) ? release.FullName : null;
    }
}
