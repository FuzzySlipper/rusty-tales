using System.Text.Json;

namespace RustyTales.Kernel.Definitions;

/// <summary>
/// One definition a module declared, as a domain sees it: its type, where it
/// came from and its checked JSON. The RPG's <c>Definition</c> is the one
/// implementation today; the contract is what registered domains read.
/// </summary>
public interface IDefinition
{
    DefinitionType Type { get; }

    string Id { get; }

    string Module { get; }

    string File { get; }

    /// <summary><c>module:id</c>.</summary>
    string QualifiedId { get; }

    /// <summary>The definition's JSON, already checked against <see cref="Type"/>.</summary>
    JsonElement Json { get; }

    /// <summary>The module, file and JSON path that a problem at <paramref name="localPath"/> should name.</summary>
    (string Module, string File, string JsonPath) DiagnosticLocation(string localPath);
}
