using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Grids;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Core.Domains;

namespace RustyTales.Core.Campaigns;

/// <summary>Grid exploration (<see cref="GridWorldDomain"/>) over this runner.</summary>
public sealed partial class CampaignRunner
{
    private GridExploration? _grid;

    /// <summary>Moving, cell events, look and inspect, passability and the area maps.</summary>
    public GridExploration Grid => _grid ??= new(this);
}
