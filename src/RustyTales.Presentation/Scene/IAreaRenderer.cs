using System.Runtime.CompilerServices;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;

namespace RustyTales.Presentation.Scene;

/// <summary>
/// Draws the world an area is made of (its walls, floors, tiles, terrain or
/// voxels; not the figures standing in it), chosen by the area's renderer
/// kind (<see cref="Core.Definitions.RendererKinds.AreaKindOf"/>). The scene
/// keeps one renderer of each kind it has shown and asks the area's own each
/// step.
/// <para>
/// A renderer builds what it draws when what it is drawn from changes and
/// reuses it otherwise. It publishes appearances through the
/// <see cref="SceneFacts"/> it is given, and may also keep retained Engine
/// presentations of its own (a voxel scene, a heightfield, vegetation),
/// which it updates and releases itself. Handles it stops using go into its
/// retired list and are released in <see cref="ReleaseRetired"/>, after the
/// step's appearances no longer name them.
/// </para>
/// </summary>
public interface IAreaRenderer : IDisposable
{
    /// <summary>The renderer kind an area names (or defaults to) to be drawn by this renderer.</summary>
    string Kind { get; }

    /// <summary>Draws <paramref name="scene"/>'s area, adding what it publishes to <paramref name="facts"/>, and says how the area lies in the world.</summary>
    AreaLayout Show(AreaScene scene, SceneFacts facts);

    /// <summary>Advances anything the area animates between steps; true when the step's published appearances changed.</summary>
    bool Tick(PlaybackFrames frames);

    /// <summary>Takes everything it shows out of use: another kind draws the area now, or no area shows.</summary>
    void Leave();

    /// <summary>Releases handles retired since the last publish.</summary>
    void ReleaseRetired();
}

/// <summary>How the area is looked at: from the party's eyes, or from above.</summary>
public enum AreaViewMode
{
    FirstPerson,
    Overhead,
}

/// <summary>The area an <see cref="IAreaRenderer"/> draws this step and the state it is drawn in.</summary>
public sealed record AreaScene(
    RuleSet Rules,
    ModuleSet Set,
    CampaignRunner Runner,
    Definition Area,
    AreaViewMode View,
    bool Dark,
    AreaLighting Lighting);

/// <summary>
/// How a renderer laid its area out in the world, for the camera and the
/// figures standing in it. A logical cell (x, y) spans world x in
/// [x, x + 1] * <see cref="CellSize"/> and z likewise; y is up.
/// </summary>
/// <param name="CellSize">World units per logical cell.</param>
/// <param name="EyeHeight">Height of the first-person camera above the floor, in world units.</param>
/// <param name="Width">Width of the area in cells.</param>
/// <param name="Height">Depth of the area in cells.</param>
/// <param name="OverheadZoom">Cells tall the overhead camera shows, when the area chooses it.</param>
/// <param name="SmoothGround">
/// Whether the ground rolls smoothly between points (a terrain), so the
/// first-person eye follows it as it moves; otherwise the eye eases straight
/// from one cell's height to the next, over steps and ramps. The ground's
/// height itself is the spatial world's (<see cref="CampaignRunner.GroundAt"/>):
/// the renderer draws it but doesn't decide it.
/// </param>
public readonly record struct AreaLayout(float CellSize, float EyeHeight, int Width, int Height, double? OverheadZoom, bool SmoothGround = false)
{
    /// <summary>The classic grid: one world unit a cell, eyes half a cell up.</summary>
    public static AreaLayout Grid(int width, int height, double? overheadZoom = null) => new(1f, 0.5f, width, height, overheadZoom);
}

/// <summary>The key an area's built geometry is cached under; it changes whenever anything the built-in renderers build from changes.</summary>
public static class AreaBuildKey
{
    /// <summary>
    /// Identifies an area's immutable source content for caching: its ID, the
    /// campaign seed (so generated areas with the same ID don't alias across
    /// seeds), the <see cref="Definition"/> instance identity, and every loaded
    /// module's source cache key (so hot-reloading an asset module invalidates
    /// renderers built from it).
    /// </summary>
    public static string AreaIdentity(ModuleSet set, CampaignRunner runner, Definition area)
    {
        string modules = string.Join('|', set.LoadOrder.Select(loaded => $"{loaded.Manifest.Id}={loaded.Manifest.Source.CacheKey}"));
        return $"{area.QualifiedId}@{runner.State.Seed}@{RuntimeHelpers.GetHashCode(area)}@{modules}";
    }

    /// <summary>
    /// Everything an area's built mesh depends on: the area identity, found
    /// secrets and illusions, opened doors and cells, active pits, and dynamic
    /// tile frames and passability.
    /// </summary>
    public static string Of(ModuleSet set, CampaignRunner runner, Definition area)
    {
        IReadOnlyDictionary<char, int>? frameOverrides = runner.Lighting.ResolveDynamicTileFrames(area);
        IReadOnlyDictionary<char, bool>? passabilityOverrides = runner.Lighting.ResolveDynamicTilePassability(area);
        string overridesKey = frameOverrides is { Count: > 0 }
            ? string.Join(',', frameOverrides.OrderBy(entry => entry.Key).Select(entry => $"{entry.Key}:{entry.Value}"))
            : "";
        string passabilityKey = passabilityOverrides is { Count: > 0 }
            ? string.Join(',', passabilityOverrides.OrderBy(entry => entry.Key).Select(entry => $"{entry.Key}:{(entry.Value ? '1' : '0')}"))
            : "";
        string pitsKey = string.Join(',', runner.Puzzles.ActivePitsInArea(area).OrderBy(p => p.Y).ThenBy(p => p.X).Select(p => $"{p.X}:{p.Y}"));
        CampaignState state = runner.State;
        return $"{AreaIdentity(set, runner, area)}@{string.Join(',', state.FoundSecrets.Order(StringComparer.Ordinal))}@{string.Join(',', state.FoundIllusions.Order(StringComparer.Ordinal))}@{string.Join(',', state.OpenedDoors.Order(StringComparer.Ordinal))}@{string.Join(',', state.OpenedCells.Order(StringComparer.Ordinal))}@{string.Join(',', state.ClosedCells.Order(StringComparer.Ordinal))}@{pitsKey}@{overridesKey}@{passabilityKey}";
    }
}
