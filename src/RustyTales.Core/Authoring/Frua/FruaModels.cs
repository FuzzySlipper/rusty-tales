using RustyTales.Kernel.Modules;

namespace RustyTales.Core.Authoring.Frua;

/// <summary>Input options for converting a binary FRUA (<c>.DSN</c>) directory into Rusty Tales modules.</summary>
public sealed record FruaImportOptions
{
    public required string SourceDirectory { get; init; }

    public required string OutputDirectory { get; init; }

    /// <summary>Campaign module ID (kebab-case); derived from GAME.DAT or directory name when omitted.</summary>
    public string? ModuleId { get; init; }

    /// <summary>Campaign title; derived from GAME.DAT or directory name when omitted.</summary>
    public string? Title { get; init; }

    /// <summary>
    /// Optional existing ruleset module ID to layer modified monsters/items onto via <c>extends</c>/<c>patch</c>
    /// (for example <c>"classic"</c>). When omitted, emits a standalone <c>&lt;id&gt;-rules</c> ruleset.
    /// </summary>
    public string? BaseRuleset { get; init; }

    /// <summary>Module search directories used to resolve <see cref="BaseRuleset"/> and validate emitted modules.</summary>
    public IReadOnlyList<string> SearchDirectories { get; init; } = [];

    /// <summary>Allow writing into a non-empty output directory.</summary>
    public bool Overwrite { get; init; }
}

/// <summary>A manual follow-up item recorded in <c>conversion-report.json</c> (for example a CKIT.EXE hack or unmapped opcode).</summary>
public sealed record FruaTodoItem(
    string Kind,
    string SourceFile,
    string RecordName,
    string TargetPath,
    string Reason,
    string? Detail = null);

/// <summary>Summary counts of converted FRUA binary design definitions.</summary>
public sealed record FruaImportCounts(
    int Areas,
    int Events,
    int Encounters,
    int LootTables,
    int Items,
    int ItemOverrides,
    int Monsters,
    int MonsterOverrides,
    int Variables,
    int Npcs,
    int Assets,
    int Figures,
    int CkitHacks);

/// <summary>Full machine-readable report written to <c>conversion-report.json</c> alongside the imported FRUA modules.</summary>
public sealed record FruaConversionReport(
    string SourceDirectory,
    string OutputDirectory,
    string CampaignModuleId,
    string RulesetModuleId,
    string AssetsModuleId,
    bool UsesBaseRuleset,
    FruaImportCounts Counts,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<FruaTodoItem> Todos,
    bool Valid,
    IReadOnlyList<ModuleDiagnostic> ValidationDiagnostics,
    int GraphAreas,
    int GraphEvents,
    IReadOnlyList<string> GraphDiagnostics);
