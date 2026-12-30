using System.Text;
using RustyTales.Cli;
using RustyTales.Sdk;

namespace RustyTales.Tests;

/// <summary>Runs tales commands and records each with its output, for golden transcripts.</summary>
internal static class CliTranscript
{
    /// <summary>Runs the commands in a fresh scratch directory.</summary>
    public static string Run(params string[][] commands)
    {
        using TempModules scratch = new();
        return Run(scratch.Root, commands);
    }

    /// <summary>Runs the commands with <paramref name="workingDirectory"/> as the working directory; paths under it and the repository print relative.</summary>
    public static string Run(string workingDirectory, params string[][] commands)
    {
        return RunUnder(null, workingDirectory, commands);
    }

    /// <summary>As <see cref="Run(string, string[][])"/>, with <paramref name="domains"/> registered (the built-in ones when null).</summary>
    public static string RunUnder(DomainRegistry? domains, string workingDirectory, params string[][] commands)
    {
        StringBuilder transcript = new();
        foreach (string[] command in commands)
        {
            using StringWriter output = new();
            int code = TalesCli.Run(command, output, workingDirectory, domains);
            transcript.AppendLine($"$ tales {Relative(string.Join(' ', command), workingDirectory)}");
            transcript.Append(Relative(output.ToString(), workingDirectory));
            transcript.AppendLine($"[exit {code}]");
            transcript.AppendLine();
        }

        return transcript.ToString();
    }

    private static string Relative(string text, string workingDirectory)
    {
        return text
            .Replace(workingDirectory + Path.DirectorySeparatorChar, "", StringComparison.Ordinal)
            .Replace(Rules.RepositoryRoot + Path.DirectorySeparatorChar, "", StringComparison.Ordinal)
            .Replace(Rules.TalesShortsRoot + Path.DirectorySeparatorChar, "", StringComparison.Ordinal);
    }
}
