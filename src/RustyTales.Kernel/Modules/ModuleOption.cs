using RustyTales.Kernel.Expressions;

namespace RustyTales.Kernel.Modules;

/// <summary>One selectable choice for a <c>select</c>-kind <see cref="ModuleOption"/>.</summary>
public sealed record ModuleOptionChoice(string Value, string Label);

/// <summary>
/// A declarative player-facing setting contributed by a module (via <c>module.json</c>
/// or <c>campaign.options</c>) and surfaced automatically under the Options menu's
/// <c>Modules</c> tab.
/// </summary>
public sealed record ModuleOption(
    string Id,
    string Label,
    string Kind,
    Value Default,
    string? Description = null,
    double? Min = null,
    double? Max = null,
    double? Step = null,
    IReadOnlyList<ModuleOptionChoice>? Choices = null,
    string? Command = null,
    string? ScriptState = null,
    string? Variable = null)
{
    public const string ToggleKind = "toggle";
    public const string SelectKind = "select";
    public const string RangeKind = "range";

    public static IReadOnlyList<string> Kinds { get; } = [ToggleKind, SelectKind, RangeKind];
}
