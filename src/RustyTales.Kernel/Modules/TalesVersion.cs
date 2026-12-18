using System.Reflection;

namespace RustyTales.Kernel.Modules;

/// <summary>
/// Canonical Rusty Tales release version stamped from <c>Directory.Build.props</c>
/// (<c>&lt;TalesVersion&gt;</c>). Release tags use <c>tales-vMAJOR.MINOR.PATCH</c>,
/// distinct from module release tags (<c>&lt;id&gt;-vMAJOR.MINOR.PATCH</c>).
/// </summary>
public static class TalesVersion
{
    /// <summary>The prefix for Rusty Tales release tags on GitHub Releases.</summary>
    public const string ReleaseTagPrefix = "tales-v";

    /// <summary>This build's Rusty Tales version.</summary>
    public static ModuleVersion Current { get; } = ReadCurrent();

    /// <summary>This build's version as <c>MAJOR.MINOR.PATCH</c>.</summary>
    public static string Text => Current.ToString();

    /// <summary>The canonical GitHub Release tag for this build (<c>tales-vMAJOR.MINOR.PATCH</c>).</summary>
    public static string ReleaseTag => $"{ReleaseTagPrefix}{Text}";

    /// <summary>The pinned Rusty Engine package version stamped at build time, or empty if unavailable.</summary>
    public static string EngineVersion { get; } = ReadMetadata("RustyEngineVersion") ?? "";

    /// <summary>True when <paramref name="current"/> (defaults to <see cref="Current"/>) satisfies minimum version <paramref name="required"/>.</summary>
    public static bool IsSupported(ModuleVersion required, ModuleVersion? current = null) =>
        (current ?? Current) >= required;

    /// <summary>Formats the GitHub Release tag for a given Tales version.</summary>
    public static string ReleaseTagFor(ModuleVersion version) => $"{ReleaseTagPrefix}{version}";

    private static ModuleVersion ReadCurrent()
    {
        string? raw = ReadMetadata("TalesVersion");
        if (raw is not null && ModuleVersion.TryParse(raw, out ModuleVersion parsed))
        {
            return parsed;
        }

        throw new InvalidOperationException($"Assembly metadata 'TalesVersion' is missing or invalid ('{raw ?? ""}'). Set <TalesVersion> in Directory.Build.props.");
    }

    private static string? ReadMetadata(string key) =>
        typeof(TalesVersion).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == key)?.Value;
}
