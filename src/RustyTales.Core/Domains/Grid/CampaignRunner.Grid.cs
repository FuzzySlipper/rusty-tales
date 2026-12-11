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

    // The kernel-track files (Actors.cs, OnMapCombat.cs, Tactics.cs; 11560) reach grid exploration through these.
    private AreaMap Map(Definition area) => Grid.Map(area);

    private (JsonElement Cell, int Index)? CellOf(Definition area, int x, int y) => Grid.CellOf(area, x, y);

    private Edge EdgeFor(AreaMap map, int x, int y, Facing facing) => Grid.EdgeFor(map, x, y, facing);

    internal bool StepActors(DiceRoller dice, List<PlayFact> facts) => AdvanceActors(dice, facts);

    private bool IsDarkAtParty() => Grid.IsDarkAtParty();

    private void Move(Facing direction, DiceRoller dice, List<PlayFact> facts) => Grid.Move(direction, dice, facts);

    private static void PlaceAt(CampaignState state, Definition area, JsonElement entry) => GridExploration.PlaceAt(state, area, entry);
}
