using Rusty.Engine;
using RustyTales.Kernel.Definitions;
using RustyTales.Sdk.Presentation;

namespace RustyTales.Presentation.Scene;

/// <summary>
/// Draws the world an area is made of (its walls, floors, tiles, terrain or
/// voxels; not the figures standing in it), chosen by the area's renderer
/// kind (<see cref="RendererKinds.AreaKindOf"/>). The scene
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

    /// <summary>Moves what the area simulates by <paramref name="seconds"/> of game time.</summary>
    void Step(float seconds)
    {
    }

    /// <summary>Starts any Engine tweens queued during <see cref="Show"/> once appearances have been published.</summary>
    void StartTweens()
    {
    }

    /// <summary>Optional Engine <see cref="SpatialSession"/> holding this area's static collision geometry (for example voxels), bound to physics ragdolls when present.</summary>
    SpatialSession? CollisionSession => null;

    /// <summary>Monotonic revision incremented whenever <see cref="CollisionSession"/> geometry changes (edits, blasts, falls, sculpts) so consumers can rebind physics collision incrementally (#12876).</summary>
    ulong CollisionRevision => 0;

    /// <summary>Takes everything it shows out of use: another kind draws the area now, or no area shows.</summary>
    void Leave();

    /// <summary>Releases handles retired since the last publish.</summary>
    void ReleaseRetired();
}

/// <summary>How the area is looked at: from the party's eyes, classic top-down overhead, or axonometric isometric.</summary>
public enum AreaViewMode
{
    FirstPerson,
    Overhead,
    Isometric,
}

/// <summary>
/// The area an <see cref="IAreaRenderer"/> draws this step and the state it is drawn in.
/// Product-specific area renderers carry their host context in <see cref="HostContext"/>.
/// </summary>
public sealed record AreaScene(
    ISceneResources Resources,
    IDefinition Area,
    AreaViewMode View,
    bool Dark,
    string BuildKey,
    object? HostContext = null);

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
/// height itself is the spatial world's: the renderer draws it but doesn't decide it.
/// </param>
public readonly record struct AreaLayout(float CellSize, float EyeHeight, int Width, int Height, double? OverheadZoom, bool SmoothGround = false)
{
    /// <summary>The classic grid: one world unit a cell, eyes half a cell up.</summary>
    public static AreaLayout Grid(int width, int height, double? overheadZoom = null) => new(1f, 0.5f, width, height, overheadZoom);
}
