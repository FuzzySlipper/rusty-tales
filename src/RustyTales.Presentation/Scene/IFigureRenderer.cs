using System.Numerics;
using Rusty.Engine;
using RustyTales.Kernel.Definitions;
using RustyTales.Sdk.Presentation;

namespace RustyTales.Presentation.Scene;

/// <summary>
/// Makes figures of one kind: the asset a figure slot names is drawn by the
/// renderer registered for its figure kind
/// (<see cref="RendererKinds.FigureKindOf"/>): a billboard
/// sheet, a VDTM puppet, a rigged glTF model, or a kind a native domain
/// registers. Characters and classes in combat, actors and props in an area,
/// the overhead party token and the paperdoll are all made here.
/// </summary>
public interface IFigureRenderer
{
    /// <summary>The figure kind an asset names (or defaults to) to be drawn by this renderer.</summary>
    string Kind { get; }

    /// <summary>A new figure drawing <see cref="FigureRequest.Asset"/>, or null when its art can't be opened.</summary>
    IFigure? Create(FigureRequest request);
}

/// <summary>How a flat figure turns to the camera; solid figures ignore it.</summary>
public enum FigureBillboard
{
    /// <summary>Turns around the vertical axis only, for a camera at eye level.</summary>
    Upright,

    /// <summary>Faces the camera fully, so it stays upright under a camera looking down.</summary>
    Facing,
}

/// <summary>
/// What a figure is made from: the asset, the wardrobe choices it wears
/// (params of the asset's <c>wardrobe</c>), how a flat one turns, and the
/// palette colours painted over the asset's own (<see cref="IFigure.Paint"/>).
/// </summary>
public sealed record FigureRequest(
    ISceneResources Resources,
    IDefinition Asset,
    IReadOnlyDictionary<string, int> Wardrobe,
    FigureBillboard Billboard,
    IReadOnlyDictionary<string, string>? Palette = null,
    IReadOnlyDictionary<string, SheetAnimationClip>? AnimationOverrides = null);

/// <summary>
/// Where a figure stands: its <paramref name="Ground"/> point, which way it
/// faces (<paramref name="Yaw"/> in radians about +Y, 0 looking along +Z, for
/// solid figures; <paramref name="FaceRight"/> for flat ones that flip),
/// <paramref name="Scale"/> on its authored height, and an optional full 3D
/// <paramref name="Orientation"/> quaternion (when supplied, solid figures
/// orient by it rather than upright <paramref name="Yaw"/> alone).
/// </summary>
public readonly record struct FigurePose(Vector3 Ground, float Yaw, bool FaceRight, float Scale = 1f, Quaternion? Orientation = null)
{
    /// <summary>
    /// Computes the world <see cref="Transform"/> for a solid 3D figure (<see cref="RiggedGlbFigure"/> or
    /// <see cref="ParahumanFigure"/>), rotating its <c>-boundsMinY * scale</c> foot offset by the full
    /// 3D <see cref="Orientation"/> when provided (or upright <see cref="Yaw"/> otherwise) and composing
    /// authored model <paramref name="facing"/> in local space (#12001).
    /// </summary>
    internal Transform ResolveSolidPlacement(float boundsMinY, float scale, float facing, out Quaternion? customOrientation)
    {
        Quaternion baseOrient = Orientation is Quaternion q
            ? Quaternion.Normalize(q)
            : Quaternion.CreateFromAxisAngle(Vector3.UnitY, Yaw);
        customOrientation = Orientation is not null ? baseOrient : null;
        Quaternion turn = facing != 0f
            ? Quaternion.Normalize(baseOrient * Quaternion.CreateFromAxisAngle(Vector3.UnitY, facing))
            : baseOrient;
        Vector3 at = Ground + Vector3.Transform(new Vector3(0f, -boundsMinY * scale, 0f), baseOrient);
        return new Transform(at, turn, new Vector3(scale));
    }

    /// <summary>Composes a parent world/layer <see cref="Transform"/> with a child model-space <see cref="Transform"/> (#12001).</summary>
    public static Transform Compose(Transform parent, Transform child) => new(
        parent.Translation + Vector3.Transform(child.Translation * parent.Scale, parent.Rotation),
        Quaternion.Normalize(parent.Rotation * child.Rotation),
        parent.Scale * child.Scale);

    /// <summary>Fallback world anchor for a solid figure when live joint poses are not yet reported (#12001).</summary>
    internal static Vector3 ResolveSolidAnchor(Vector3 ground, float height, bool faceRight, Quaternion? customOrientation, string? socket)
    {
        if (customOrientation is Quaternion orient)
        {
            Vector3 local = BillboardFigure.BodyAnchor(Vector3.Zero, height, faceRight, socket);
            return ground + Vector3.Transform(local, orient);
        }

        return BillboardFigure.BodyAnchor(ground, height, faceRight, socket);
    }
}

/// <summary>
/// One figure in the scene. It keeps its own Engine IDs from creation to
/// retirement. The scene places it (<see cref="Place"/>), asks it to play
/// named animations, and has it add its appearances each step.
/// Timed motion (a move with a start time and duration) is the scene's: it
/// places the figure where it really is and has the Engine tween its
/// <see cref="Objects"/> from where it was shown; a figure only stands where it is put.
/// </summary>
public interface IFigure
{
    /// <summary>The figure kind that made it.</summary>
    string Kind { get; }

    /// <summary>How tall it stands at scale 1, in cells.</summary>
    float Height { get; }

    /// <summary>Drawn as a solid model turned by yaw, rather than a flat picture flipped to face left or right.</summary>
    bool Solid { get; }

    /// <summary>Which way a flat figure faces as drawn; placing it with this <see cref="FigurePose.FaceRight"/> leaves it unflipped. Solid figures say true.</summary>
    bool FacesRight { get; }

    /// <summary>The transform it was last placed at (its root, standing on the ground point).</summary>
    Transform Placement { get; }

    /// <summary>Whether it has the named animation (<c>idle</c>, <c>walk</c>, <c>attack</c>, <c>cast</c>, <c>hurt</c>, <c>hit</c>, <c>death</c>, <c>die</c>, or any the asset names).</summary>
    bool HasAnimation(string animation);

    /// <summary>The default animation name for this figure (<c>"idle"</c> if present, else the first declared animation, else null).</summary>
    string? DefaultAnimation => HasAnimation("idle") ? "idle" : null;

    /// <summary>Currently active animation name, or <see langword="null"/> when showing static frame 0.</summary>
    string? ActiveAnimation => null;

    /// <summary>Currently displayed atlas frame index for sheet-backed figures (0 for static fallback or 3D models).</summary>
    int CurrentFrame => 0;

    /// <summary>Whether the currently playing non-looping animation has reached its final frame.</summary>
    bool IsAnimationComplete => false;

    /// <summary>Total playback duration in seconds of <paramref name="animation"/> when known (for example sprite sheet clips), else <see langword="null"/>.</summary>
    float? AnimationDuration(string animation) => null;

    /// <summary>
    /// Plays the named animation, looping it unless <paramref name="loop"/> says
    /// otherwise or the asset declares it once-only. An animation it doesn't
    /// have leaves the current one playing. Playing the looping animation
    /// already playing doesn't restart it.
    /// </summary>
    void Play(string animation, bool? loop = null);

    /// <summary>
    /// Plays the named animation once, stretched over <paramref name="durationSeconds"/>
    /// and joined <paramref name="elapsedSeconds"/> in: the clip of an action's phase,
    /// which lasts as long as the phase does. A figure that can't time its clips plays
    /// it once from its start; one without it leaves the current animation playing.
    /// </summary>
    void PlayTimed(string animation, float durationSeconds, float elapsedSeconds);

    /// <summary>Seeks the active animation clock to <paramref name="elapsedSeconds"/> (for deterministic save/load restoration).</summary>
    void SeekAnimation(double elapsedSeconds)
    {
    }

    /// <summary>Shows a static resting atlas frame and clears any active animation clip (used when combat idle is absent).</summary>
    void ShowStaticFrame(int frameIndex = 0)
    {
    }

    /// <summary>The objects it adds at <see cref="Emit"/>, its root first: a timed move tweens them together.</summary>
    IReadOnlyList<ulong> Objects { get; }

    /// <summary>Puts the figure at <paramref name="pose"/>; its appearances use this placement until it is placed again.</summary>
    Transform Place(FigurePose pose);

    /// <summary>Changes the wardrobe choices it wears; a figure without a wardrobe ignores it.</summary>
    void Wear(IReadOnlyDictionary<string, int> wardrobe, List<IDisposable> retired);

    /// <summary>
    /// Paints <paramref name="palette"/>'s colours, by zone, over the figure's
    /// own palette; an empty one leaves its own. A figure without glTF
    /// materials to paint ignores it.
    /// </summary>
    void Paint(IReadOnlyDictionary<string, string> palette)
    {
    }

    /// <summary>The colours it paints, by zone (its own palette with <see cref="Paint"/>'s over it), for the meshes it holds to take; empty when it paints none.</summary>
    IReadOnlyDictionary<string, string> Palette => FigurePalette.Empty;

    /// <summary>Adds its appearances at its placement.</summary>
    void Emit(bool visible, SceneFacts facts);

    /// <summary>Advances what the product steps itself (sprite frames); true when its appearances changed. Engine-animated figures return false.</summary>
    bool Tick(PlaybackFrames frames);

    /// <summary>The named socket on this figure (<c>hand_r</c>, <c>hand_l</c>, <c>back</c>, ...), when it has joints to hold things on.</summary>
    FigureSocket? Socket(string name);

    /// <summary>A world point on the figure for effects: the named socket where it has one, else a point on its body scaled by its height.</summary>
    Vector3 Anchor(string? socket);

    /// <summary>Takes it out of use: Engine animation instances end at once, and appearances go into <paramref name="retired"/> for release after the next publish.</summary>
    void Retire(List<IDisposable> retired);

    /// <summary>Toggles a brief additive white emissive hit-flash on struck 3D figures (#11882, #11956).</summary>
    void SetHitFlash(bool active) { }

    /// <summary>Whether this figure is currently displaying a hit-flash (#11882, #11956).</summary>
    bool IsHitFlashing => false;

    /// <summary>Holds the figure's current animation pose while <paramref name="paused"/> is true, then resumes where it left off (#12153).</summary>
    void SetPaused(bool paused) { }

    /// <summary>Whether this figure's animation playback is currently held paused (for tests, #12153).</summary>
    bool IsPaused => false;

    /// <summary>Sets the logical part/slot/joint names currently collapsed on this rigged figure (#11961, #11962).</summary>
    void SetHiddenParts(IEnumerable<string> parts) { }

    /// <summary>Logical part/slot/joint names currently hidden on this figure (#11961, #11962).</summary>
    IReadOnlySet<string> HiddenParts => EmptyHiddenParts;

    /// <summary>Sets runtime logical animation clip overrides (for example "walk" -&gt; "limp") on this figure (#11962).</summary>
    void SetClipOverrides(IReadOnlyDictionary<string, string> overrides) { }

    /// <summary>Active logical animation clip overrides on this figure (#11962).</summary>
    IReadOnlyDictionary<string, string> ClipOverrides => EmptyClipOverrides;

    /// <summary>Engine animation instance posing this figure when it is a rigged 3D model, else <see langword="null"/>.</summary>
    AnimationInstance? AnimationInstance => null;

    /// <summary>Rig joint info in Engine joint order for rigged 3D figures (used by ragdolls and severed physics parts).</summary>
    IReadOnlyList<AnimationJointInfo> RigJoints => EmptyRigJoints;

    /// <summary>Optional logical part-name -&gt; skeleton joint-name aliases (from <c>figure.parts</c> or Parabot extras).</summary>
    IReadOnlyDictionary<string, string> PartJointAliases => EmptyClipOverrides;

    private static readonly HashSet<string> EmptyHiddenParts = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, string> EmptyClipOverrides = new(StringComparer.Ordinal);
    private static readonly AnimationJointInfo[] EmptyRigJoints = [];
}

/// <summary>
/// A joint something can be held on: published as a child of
/// <paramref name="ParentObjectId"/> riding <paramref name="Joint"/>, offset by
/// <paramref name="Grip"/> in the joint's space. <paramref name="Instance"/>
/// reads the joint's live pose (<paramref name="JointIndex"/> in it), and
/// <paramref name="RestPosition"/> stands in, in the figure's model space,
/// before the Engine has posed it.
/// </summary>
public sealed record FigureSocket(
    ulong ParentObjectId,
    string Joint,
    int JointIndex,
    Vector3 RestPosition,
    Transform Grip,
    AnimationInstance? Instance);
