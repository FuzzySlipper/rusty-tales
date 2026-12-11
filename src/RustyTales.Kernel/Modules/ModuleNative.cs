namespace RustyTales.Kernel.Modules;

/// <summary>
/// A module's <c>native</c> section: the C# domain in its <c>native/</c>
/// folder that a Tales build bakes in. The module's definitions need that
/// domain registered to load.
/// </summary>
/// <param name="Domain">The full name of the class in <c>native/</c> implementing <c>ITalesDomain</c>, for example <c>Volley.Native.VolleyDomain</c>.</param>
/// <param name="Game">
/// The full name of the static class in <c>native/game/</c> whose
/// <c>Register(RendererRegistry)</c> adds the Engine renderers for the
/// renderer kinds the domain declares; only the Game compiles it. Null when
/// the domain declares no renderer kinds.
/// </param>
/// <param name="Sdk">The <c>RustyTales.Sdk</c> versions the domain is written for. Recorded now; nothing checks it while domains are baked, since a mismatch fails the build.</param>
public sealed record ModuleNative(string Domain, string? Game, VersionRange? Sdk)
{
    /// <summary>The folder holding a module's native sources.</summary>
    public const string Directory = "native";

    /// <summary>The folder under <see cref="Directory"/> whose sources only the Game compiles, against the Engine and the Game's renderer contracts.</summary>
    public const string GameDirectory = "native/game";

    public const string FormatDescription =
        "{ \"domain\": \"<C# class in native/ implementing ITalesDomain>\", \"game\": \"<optional static class in native/game/ with Register(RendererRegistry)>\", \"sdk\": \"<optional RustyTales.Sdk version range>\" }";

    /// <summary>Whether <paramref name="name"/> is a namespace-qualified C# type name: identifiers joined by dots, at least two.</summary>
    public static bool IsTypeName(string name)
    {
        string[] parts = name.Split('.');
        return parts.Length >= 2 && parts.All(IsIdentifier);
    }

    private static bool IsIdentifier(string part)
    {
        return part.Length > 0
            && (char.IsLetter(part[0]) || part[0] == '_')
            && part.All(character => char.IsLetterOrDigit(character) || character == '_');
    }
}
