using RustyTales.Kernel.Modules;

namespace RustyTales.Cli;

/// <summary>
/// Which workspace's <c>"tales": { "version" }</c> pin a command runs under.
/// The <c>tales</c> launchers (<c>scripts/release/tales.sh</c> and
/// <c>tales.ps1</c>) pick the release by the same rule, and a test runs
/// <c>tales.sh</c> against it. The command's target decides, never a
/// dependency directory (<c>--modules</c>):
/// <list type="number">
///   <item>for <c>module new</c>, its <c>--dir</c> destination, else the
///   working directory;</item>
///   <item>the value of <c>--campaign</c> or <c>--module</c> (<c>play</c>,
///   <c>sim</c>, <c>character</c>, <c>eval</c>, <c>schema</c>, <c>map</c>,
///   <c>workbench</c>), the last one when repeated, as the commands read
///   it;</item>
///   <item>for <c>workspace</c> commands and the <c>module</c> commands in
///   <see cref="ModuleOperandCommands"/>, the first operand after the
///   subcommand, every option but <see cref="Flags"/> taking a value;</item>
///   <item>else the working directory.</item>
/// </list>
/// The pin is that of the nearest <c>tales.json</c> at or above the target
/// (a file's directory; a path that doesn't exist yet counts from its
/// nearest existing parent), so a packed container in a workspace's
/// <c>exports/</c> answers to that workspace.
/// </summary>
internal static class ReleasePin
{
    /// <summary>
    /// The options of <c>workspace</c> and <c>module</c> commands that take no
    /// value. Keep in step with those commands and with the launchers.
    /// </summary>
    public static readonly string[] Flags = ["--json", "--install", "--trace"];

    /// <summary>The <c>module</c> subcommands whose first operand is a module directory or container.</summary>
    public static readonly string[] ModuleOperandCommands = ["validate", "deps", "inspect", "graph", "stats", "pack", "release"];

    /// <summary>The path a command acts on, or the working directory.</summary>
    public static string Target(IReadOnlyList<string> args, string workingDirectory)
    {
        // `module new <kind> <id>` writes into --dir (its last value, as Arguments.Single reads it).
        if (args.Count >= 2 && args[0] == "module" && args[1] == "new")
        {
            return Last(args, ["--dir"]) is string destination ? Path.GetFullPath(destination, workingDirectory) : workingDirectory;
        }

        if (Last(args, ["--campaign", "--module"]) is string target)
        {
            return Path.GetFullPath(target, workingDirectory);
        }

        if (args.Count >= 2 && (args[0] == "workspace" || (args[0] == "module" && ModuleOperandCommands.Contains(args[1]))))
        {
            for (int index = 2; index < args.Count; index++)
            {
                string arg = args[index];
                if (!arg.StartsWith('-'))
                {
                    return Path.GetFullPath(arg, workingDirectory);
                }

                if (!Flags.Contains(arg))
                {
                    index++;
                }
            }
        }

        return workingDirectory;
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
