using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Campaigns;

/// <summary>The party and its characters (<see cref="PartyDomain"/>) over this runner.</summary>
public sealed partial class CampaignRunner
{
    private PartyStatus? _partyStatus;

    /// <summary>Party tags, checks, skill practice, status and the wipe fallback.</summary>
    internal PartyStatus PartyStatus => _partyStatus ??= new(this);

    private Parties? _parties;

    /// <summary>Every party of the campaign: its members, its place and its stash.</summary>
    internal Parties Parties => _parties ??= new(this);

    private Claims? _claims;

    /// <summary>Which group of a simulation directs whom, and who is there when the player arrives.</summary>
    internal Claims Claims => _claims ??= new(this);

    private PartyMembers? _partyMembers;
    private Advancement? _advancement;

    /// <summary>Who is in the party and in what order.</summary>
    internal PartyMembers PartyMembers => _partyMembers ??= new(this);

    /// <summary>Characters' advancement: experience, levels, milestones, improvement.</summary>
    internal Advancement Advancement => _advancement ??= new(this);
}
