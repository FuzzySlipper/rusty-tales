using RustyTales.Core.Domains;

namespace RustyTales.Core.Campaigns;

/// <summary>Area actors (<see cref="ActorsDomain"/>) over this runner.</summary>
public sealed partial class CampaignRunner
{
    private AreaActors? _actors;

    /// <summary>The area's character actors: who is present and where, their steps, talk and move_actor.</summary>
    public AreaActors Actors => _actors ??= new(this);
}
