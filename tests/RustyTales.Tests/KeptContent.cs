using System.Security.Cryptography;
using System.Text;
using RustyTales.Kernel.Modules;

namespace RustyTales.Tests;

/// <summary>What a module bundle would hold: each kept file's path and SHA-256, for comparing two states of a module directory.</summary>
internal static class KeptContent
{
    public static string Of(string moduleDirectory) => Of(new DirectoryModuleSource(moduleDirectory));

    public static string Of(ModuleSource source)
    {
        StringBuilder content = new();
        foreach (string file in source.ListFiles(null, []))
        {
            content.Append(file).Append(' ').Append(Convert.ToHexStringLower(SHA256.HashData(source.Read(file)))).Append('\n');
        }

        return content.ToString();
    }

    /// <summary>A save with its modules' content identities left out: a save from directories records none.</summary>
    public static string WithoutIdentities(string save) =>
        System.Text.RegularExpressions.Regex.Replace(save, ",\\s*\"identity\": \"[0-9a-f]+\"", "");
}
