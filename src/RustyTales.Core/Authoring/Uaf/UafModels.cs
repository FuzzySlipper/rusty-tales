using RustyTales.Kernel.Modules;

namespace RustyTales.Core.Authoring.Uaf;

/// <summary>Input options for converting a Dungeon Craft (UAF) design directory into Rusty Tales modules.</summary>
public sealed record UafImportOptions
{
    public required string SourceDirectory { get; init; }

    public required string OutputDirectory { get; init; }

    /// <summary>Campaign module ID (kebab-case); derived from source directory name when omitted.</summary>
    public string? ModuleId { get; init; }

    /// <summary>Campaign title; derived from design.txt or source directory name when omitted.</summary>
    public string? Title { get; init; }

    /// <summary>
    /// Optional existing ruleset module ID to build on (for example <c>"classic"</c>).
    /// When omitted, the importer emits a standalone <c>&lt;id&gt;-rules</c> ruleset module.
    /// </summary>
    public string? BaseRuleset { get; init; }

    /// <summary>Module search directories used when validating the emitted modules (for example containing <c>classic</c>).</summary>
    public IReadOnlyList<string> SearchDirectories { get; init; } = [];

    /// <summary>Allow writing into a non-empty output directory.</summary>
    public bool Overwrite { get; init; }
}

/// <summary>A manual follow-up item recorded in <c>conversion-report.json</c> (for example a bespoke GPDL script).</summary>
public sealed record UafTodoItem(
    string Kind,
    string SourceFile,
    string RecordName,
    string TargetPath,
    string Reason,
    string? Snippet = null);

/// <summary>Summary counts of converted Dungeon Craft definitions.</summary>
public sealed record UafImportCounts(
    int Races,
    int Classes,
    int Items,
    int Monsters,
    int Spells,
    int SpecialAbilitiesMapped,
    int Areas,
    int Events,
    int Encounters,
    int LootTables,
    int Variables,
    int Npcs,
    int Assets,
    int Figures);

/// <summary>Full machine-readable report written to <c>conversion-report.json</c> alongside the imported modules.</summary>
public sealed record UafConversionReport(
    string SourceDirectory,
    string OutputDirectory,
    string CampaignModuleId,
    string RulesetModuleId,
    string AssetsModuleId,
    bool UsesBaseRuleset,
    UafImportCounts Counts,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<UafTodoItem> Todos,
    bool Valid,
    IReadOnlyList<ModuleDiagnostic> ValidationDiagnostics,
    int GraphAreas,
    int GraphEvents,
    IReadOnlyList<string> GraphDiagnostics);
