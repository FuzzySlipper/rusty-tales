using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Campaigns;

/// <summary>The grid's world features (<see cref="FeaturesDomain"/>), each over this runner.</summary>
public sealed partial class CampaignRunner
{
    private StepEvents? _stepEvents;

    /// <summary>Periodic step events and floor triggers.</summary>
    internal StepEvents StepEvents => _stepEvents ??= new(this);

    private Doors? _doors;
    private Puzzles? _puzzles;
    private Prefabs? _prefabs;
    private Lighting? _lighting;

    /// <summary>The area's doors.</summary>
    public Doors Doors => _doors ??= new(this);

    /// <summary>Floor items, pressure plates, trigger-changed cells and pits.</summary>
    public Puzzles Puzzles => _puzzles ??= new(this);

    /// <summary>Cell prefabs.</summary>
    public Prefabs Prefabs => _prefabs ??= new(this);

    /// <summary>Sky, light, sight, fog of war and the player's map.</summary>
    public Lighting Lighting => _lighting ??= new(this);

    // Forwards for the on-map combat and actor partials; other code reaches
    // the features directly.
    private void SyncWeightedTriggers(Definition area, DiceRoller dice, List<PlayFact> facts) => Puzzles.SyncWeightedTriggers(area, dice, facts);

    internal bool DoesCellBlockSight(Definition area, ResolvedTilemap? tilemap, int x, int y) => Lighting.DoesCellBlockSight(area, tilemap, x, y);

    private AreaLighting EvaluateLighting(Definition? area = null) => Lighting.EvaluateLighting(area);

    private bool IsCellVisible(int x, int y, AreaLighting? lighting = null) => Lighting.IsCellVisible(x, y, lighting);

    private AreaMapVisibility EvaluateMapVisibility(Definition? area = null, AreaLighting? lighting = null) => Lighting.EvaluateMapVisibility(area, lighting);

    private void RecordExploredCells(AreaLighting? lighting = null) => Lighting.RecordExploredCells(lighting);
}
