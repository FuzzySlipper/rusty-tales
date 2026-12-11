using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Kernel.Modules;

namespace RustyTales.Cli;

/// <summary>The Tales this <c>tales</c> was built from, stamped by its build (git <c>HEAD</c> and <c>origin</c>).</summary>
internal static class TalesBuild
{
    public static string? Commit => Metadata("TalesCommit") is string commit && TalesPairing.IsCommit(commit) ? commit : null;

    public static string? Repository => Metadata("TalesRepository");

    private static string? Metadata(string key)
    {
        string? value = typeof(TalesBuild).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == key)?.Value;
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}

/// <summary>Writes a workspace's pairing with Tales: the <c>tales</c> record, the driver and the ignore entry for its checkout.</summary>
internal static class WorkspacePairing
{
    public const string DriverName = "tales.mjs";

    /// <summary>The checkout of Tales the driver keeps, relative to the workspace root.</summary>
    public const string CheckoutDirectory = ".tales/rusty-tales";

    public static void Write(Workspace workspace, TalesPairing pairing)
    {
        JsonObject manifest = JsonNode.Parse(File.ReadAllText(workspace.ManifestPath))!.AsObject();
        manifest["tales"] = new JsonObject
        {
            ["repository"] = pairing.Repository,
            ["commit"] = pairing.Commit,
        };
        File.WriteAllText(workspace.ManifestPath, manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
        File.WriteAllText(Path.Combine(workspace.RootDirectory, DriverName), Driver());

        string ignore = Path.Combine(workspace.RootDirectory, ".gitignore");
        string existing = File.Exists(ignore) ? File.ReadAllText(ignore) : string.Empty;
        if (!existing.Split('\n').Any(line => line.Trim() is ".tales/" or ".tales" or "/.tales/"))
        {
            string separator = existing.Length == 0 || existing.EndsWith('\n') ? string.Empty : "\n";
            File.WriteAllText(ignore, existing + separator + ".tales/\n");
        }
    }

    /// <summary>The <c>tales.mjs</c> driver's text.</summary>
    public static string Driver()
    {
        using Stream stream = typeof(WorkspacePairing).Assembly.GetManifestResourceStream("RustyTales.Cli.Pairing.tales.mjs")!;
        using StreamReader reader = new(stream);
        return reader.ReadToEnd();
    }
}
