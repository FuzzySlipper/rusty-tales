using RustyTales.Kernel.Modules;

namespace RustyTales.Cli;

/// <summary>
/// Which workspace's <c>"tales": { "version" }</c> pin a command runs under,
/// found the way the command itself reads its arguments:
/// <list type="bullet">
///   <item><c>workspace</c> commands: the path operand after the subcommand,
///   parsed with <see cref="WorkspaceCommand.Options"/> (options may come
///   before or after the subcommand);</item>
///   <item><c>module</c> commands that take a module (validate, deps,
///   inspect, graph, stats, pack, release): their first operand, parsed with
///   each command's own options; <c>module new</c>: its <c>--dir</c>;</item>
///   <item>any other command: the last value of <c>--campaign</c> or
///   <c>--module</c>, as <see cref="Arguments.Single"/> reads it;</item>
///   <item>else the working directory.</item>
/// </list>
/// The pin is that of the nearest <c>tales.json</c> at or above the target
/// (a file's directory; a path that doesn't exist yet counts from its
/// nearest existing parent), so a packed container in a workspace's
/// <c>exports/</c> answers to that workspace; a dependency directory
/// (<c>--modules</c>) never decides.
///
/// The <c>tales</c> launchers don't repeat this: they run a release, and when
/// its CLI finds the command's workspace pins another one, it names that
/// release in the launcher's hand-off file (<c>TALES_HANDOFF</c>) and the
/// launcher runs it instead. Run directly, a release refuses such a command.
/// </summary>
internal static class ReleasePin
{
    /// <summary>The exit code with which a release hands a command to the release its workspace pins.</summary>
    public const int HandoffExitCode = 3;

    /// <summary>The path a command acts on, or the working directory.</summary>
    public static string Target(IReadOnlyList<string> args, string workingDirectory)
    {
        string? path = null;
        if (args.Count >= 1 && args[0] == "workspace")
        {
            (Arguments parsed, string? error) = Arguments.Parse(args.Skip(1), WorkspaceCommand.Options);
            if (error is null && parsed.Positionals.Count >= 2)
            {
                path = parsed.Positionals[1];
            }
        }
        else if (args.Count >= 2 && args[0] == "module")
        {
            CommandOptions? options = args[1] switch
            {
                "validate" or "deps" => TalesCli.ModuleLoadOptions,
                "inspect" => InspectCommand.Options,
                "graph" => GraphCommand.Options,
                "stats" => ModuleStatsCommand.Options,
                "pack" => PackCommand.Options,
                "release" => DistributionCommand.ReleaseOptions,
                "new" => TalesCli.ModuleNewOptions,
                _ => null,
            };
            if (options is not null)
            {
                (Arguments parsed, string? error) = Arguments.Parse(args.Skip(2), options);
                if (error is null)
                {
                    path = args[1] == "new" ? parsed.Single("--dir") : parsed.Positionals.FirstOrDefault();
                }
            }
        }
        else
        {
            path = Last(args, ["--campaign", "--module"]);
        }

        return path is null ? workingDirectory : Path.GetFullPath(path, workingDirectory);
    }

    /// <summary>The last value given to any of <paramref name="options"/>, as <see cref="Arguments.Single"/> reads a repeated option.</summary>
    private static string? Last(IReadOnlyList<string> args, string[] options)
    {
        string? value = null;
        for (int index = 0; index + 1 < args.Count; index++)
        {
            if (options.Contains(args[index]))
            {
                value = args[index + 1];
                index++;
            }
        }

        return value;
    }

    /// <summary>The <c>tales.json</c> whose pin applies to <paramref name="args"/>, or null outside any workspace.</summary>
    public static string? Manifest(IReadOnlyList<string> args, string workingDirectory)
    {
        string target = Target(args, workingDirectory);
        while (!File.Exists(target) && !Directory.Exists(target) && Path.GetDirectoryName(target) is string parent)
        {
            target = parent;
        }

        return Workspace.FindManifest(target);
    }

    /// <summary>
    /// The release the command's workspace pins, when that isn't this one; null when it is,
    /// or when there's no workspace or no pin.
    /// </summary>
    public static (ModuleVersion Pinned, ModuleDiagnostic Refusal)? Other(IReadOnlyList<string> args, string workingDirectory)
    {
        if (Manifest(args, workingDirectory) is not string manifest)
        {
            return null;
        }

        // A tales.json that doesn't read is the command's own problem to report.
        Workspace? workspace = Workspace.Read(manifest, []);
        if (workspace?.TalesRelease is not ModuleVersion pinned || pinned == TalesVersion.Current)
        {
            return null;
        }

        return (pinned, new ModuleDiagnostic(
            "workspace.tales.release",
            $"{workspace.RootDirectory} pins Tales {pinned}, but this is Tales {TalesVersion.Text}. Run it with the `tales` launcher, which uses the release a workspace pins (`tales --install-release {pinned}` fetches it), or change \"tales\": {{ \"version\" }} in tales.json to {TalesVersion.Text} to move the workspace to this release.",
            File: manifest,
            JsonPath: "$.tales.version"));
    }

    /// <summary>
    /// For a release (<paramref name="fromRelease"/>), a command whose workspace pins another
    /// release: with the launcher's <paramref name="handoff"/> file, writes that release's version
    /// there and returns <see cref="HandoffExitCode"/>, so the launcher runs it; run directly,
    /// refuses it. Help and <c>--version</c> go the same way through the launcher, so they describe
    /// the release the workspace uses; run directly, a release describes itself. Null when the
    /// command runs here: from a source build, outside a workspace, or on a workspace pinned to
    /// this release or to none.
    /// </summary>
    public static int? Route(IReadOnlyList<string> args, string workingDirectory, bool fromRelease, string? handoff, Output printer)
    {
        bool describesItself = args.Count == 0 || args[0] is "help" or "--help" or "-h" or "--version" or "-V" or "version";
        if (!fromRelease || (describesItself && string.IsNullOrEmpty(handoff)))
        {
            return null;
        }

        if (Other(args, workingDirectory) is not (ModuleVersion pinned, ModuleDiagnostic refusal))
        {
            return null;
        }

        if (string.IsNullOrEmpty(handoff))
        {
            return printer.Problems([refusal]);
        }

        File.WriteAllText(handoff, pinned + "\n");
        return HandoffExitCode;
    }
}
