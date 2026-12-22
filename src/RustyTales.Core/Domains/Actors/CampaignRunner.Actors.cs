using RustyTales.Core.Domains;

namespace RustyTales.Core.Campaigns;

/// <summary>The people standing on its maps by themselves (<see cref="ActorsDomain"/>) over this runner.</summary>
public sealed partial class CampaignRunner
{
    private AreaActors? _actors;

    /// <summary>The area's character actors: who is present and where, their steps, talk and move_actor.</summary>
    public AreaActors Actors => _actors ??= new(this);

    private Domains.TemporaryCharacters? _temporaries;

    /// <summary>Characters who came for a while or for someone, and how anyone leaves the campaign.</summary>
    internal Domains.TemporaryCharacters Temporaries => _temporaries ??= new(this);
}
