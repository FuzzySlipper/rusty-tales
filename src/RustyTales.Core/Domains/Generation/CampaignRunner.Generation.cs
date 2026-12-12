using RustyTales.Core.Domains;
using RustyTales.Core.Generation;

namespace RustyTales.Core.Campaigns;

/// <summary>The areas this campaign generates (<see cref="GenerationDomain"/>) over this runner.</summary>
public sealed partial class CampaignRunner
{
    private AreaGeneration? _areaGeneration;

    /// <summary>The areas a teleport generates.</summary>
    internal AreaGeneration AreaGeneration => _areaGeneration ??= new(this);

    /// <summary>Takes up the areas the campaign has generated so far into the rules play reads.</summary>
    internal void UseGeneratedAreas() => _rules = _rules.ModuleRules.With(GeneratedAreas.DefinitionsOf(_state.Generated));
}
