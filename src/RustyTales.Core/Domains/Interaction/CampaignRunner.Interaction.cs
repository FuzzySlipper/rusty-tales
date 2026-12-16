using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Campaigns;

/// <summary>Interacting with the area (<see cref="InteractionDomain"/>) over this runner.</summary>
public sealed partial class CampaignRunner
{
    private Asking? _asking;
    private Interactions? _interactions;
    private AreaObjects? _areaObjects;
    private BoardObjects? _board;

    /// <summary>The ask event kind and its conversation.</summary>
    public Asking Asking => _asking ??= new(this);

    /// <summary>interact and sector exits.</summary>
    public Interactions Interactions => _interactions ??= new(this);

    /// <summary>The area's objects and the verb-noun parser.</summary>
    public AreaObjects AreaObjects => _areaObjects ??= new(this);

    /// <summary>Grid board occupancy, runtime-spawned objects, attachments, and slide/move lifecycle.</summary>
    public BoardObjects Board => _board ??= new(this);
}
