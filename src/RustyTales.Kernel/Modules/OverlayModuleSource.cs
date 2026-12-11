using System.Security.Cryptography;

namespace RustyTales.Kernel.Modules;

/// <summary>
/// A module source with some files added or replaced in memory, at the
/// paths they would be written to. It lets a tool check content it made (a
/// generated area) through the ordinary loader before writing it.
/// </summary>
public sealed class OverlayModuleSource(ModuleSource inner, IReadOnlyDictionary<string, byte[]> files) : ModuleSource
{
    private string? _identity;

    public override string Location => inner.Location;

    public override string Identity => _identity ??= IdentityOf(
        inner.ListFiles(null, [])
            .Where(file => !files.ContainsKey(file))
            .Select(file => (file, SHA256.HashData(inner.Read(file))))
            .Concat(files.Select(file => (file.Key, SHA256.HashData(file.Value)))));

    public override IReadOnlyList<string> ListFiles(string? module, List<ModuleDiagnostic> diagnostics) =>
        inner.ListFiles(module, diagnostics).Union(files.Keys).Order(StringComparer.Ordinal).ToList();

    public override bool Contains(string relativePath) => files.ContainsKey(relativePath) || inner.Contains(relativePath);

    public override bool Excludes(string relativePath) => inner.Excludes(relativePath);

    public override byte[] Read(string relativePath) => files.TryGetValue(relativePath, out byte[]? bytes) ? bytes : inner.Read(relativePath);

    public override string PathOf(string relativePath) => inner.PathOf(relativePath);
}
