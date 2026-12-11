using RustyTales.Core.Domains;

namespace RustyTales.Core.Campaigns;

/// <summary>Scene steps (<see cref="ScenesDomain"/>) over this runner.</summary>
public sealed partial class CampaignRunner
{
    private SceneEvents? _sceneEvents;

    /// <summary>The check and effect event kinds.</summary>
    internal SceneEvents SceneEvents => _sceneEvents ??= new(this);
}
