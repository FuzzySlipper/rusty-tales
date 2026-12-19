using RustyTales.Kernel.Modules;

namespace RustyTales.Cli;

/// <summary>
/// Which workspace's <c>"tales": { "version" }</c> pin a command runs under,
/// decided the way the <c>tales</c> launchers (<c>scripts/release/tales.sh</c>
/// and <c>tales.ps1</c>) decide which release to run: the first argument
/// naming an existing directory inside a workspace, else the first naming an
/// existing file inside one, else the working directory's workspace. Argument
/// order and option names don't matter, so <c>module pack --output x.rpak
/// ../game/modules/camp</c> and <c>play --campaign ../game/modules/camp</c>
/// both answer to <c>../game</c>.
/// </summary>
internal static class ReleasePin
{
    /// <summary>The <c>tales.json</c> whose pin applies to <paramref name="args"/>, or null outside any workspace.</summary>
    public static string? Manifest(IReadOnlyList<string> args, string workingDirectory)
    {
        foreach (bool directories in new[] { true, false })
        {
            foreach (string arg in args)
            {
                if (arg.Length == 0 || arg.StartsWith('-'))
                {
                    continue;
                }

                string full;
                try
                {
                    full = Path.GetFullPath(arg, workingDirectory);
                }
                catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    continue;
                }

                bool named = directories ? Directory.Exists(full) : File.Exists(full);
                if (named && Workspace.FindManifest(full) is string manifest)
                {
                    return manifest;
                }
            }
        }

        return Workspace.FindManifest(workingDirectory);
    }

    /// <summary>
    /// Refuses, when <paramref name="fromRelease"/>, a command whose workspace
    /// pins another Tales release than this one.
    /// </summary>
    public static ModuleDiagnostic? Check(IReadOnlyList<string> args, string workingDirectory, bool fromRelease)
    {
        if (!fromRelease || Manifest(args, workingDirectory) is not string manifest)
        {
            return null;
        }

        // A tales.json that doesn't read is the command's own problem to report.
        Workspace? workspace = Workspace.Read(manifest, []);
        if (workspace?.TalesRelease is not ModuleVersion pinned || pinned == TalesVersion.Current)
        {
            return null;
        }

        return new ModuleDiagnostic(
            "workspace.tales.release",
            $"{workspace.RootDirectory} pins Tales {pinned}, but this is Tales {TalesVersion.Text}. Run it with the `tales` launcher, which uses the release a workspace pins (`tales --install-release {pinned}` fetches it), or change \"tales\": {{ \"version\" }} in tales.json to {TalesVersion.Text} to move the workspace to this release.",
            File: manifest,
            JsonPath: "$.tales.version");
    }
}
