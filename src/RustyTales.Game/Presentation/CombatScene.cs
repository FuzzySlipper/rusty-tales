using System.Numerics;
using Rusty.Engine;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Presentation.Scene;
using RustyTales.Sdk.Presentation;

namespace RustyTales.Presentation;

/// <summary>
/// The combat screen's 3D scene supporting three authored presentation modes
/// over the same Core <see cref="CombatObservation"/>:
/// <list type="bullet">
/// <item><description><c>tactical</c>: Gold Box-style angled 3D floor grid with terrain and cell positions.</description></item>
/// <item><description><c>first_person</c>: Wizardry / Dragon Quest-style eye-level enemy lineup over a stage backdrop (party shown in UI cards).</description></item>
/// <item><description><c>side_view</c>: JRPG-style fixed formation stage with enemies on the left and party on the right over a backdrop.</description></item>
/// </list>
/// </summary>
public sealed class CombatScene : IDisposable
{
    /// <summary>The field of a tactical fight without positions.</summary>
    public const int Width = 6;
    public const int Depth = 5;

    private const int FirstPersonWidth = 6;
    private const int FirstPersonDepth = 4;
    private const int SideViewWidth = 5;
    private const int SideViewDepth = 3;


    // Terrain without a figure: impassable ground as a grey block, rough ground as a low brown slab.
    private static readonly Color BlockingColour = new(0.42f, 0.42f, 0.45f, 1);
    private static readonly Color RoughColour = new(0.45f, 0.33f, 0.2f, 1);

    private static readonly Color[] SideColours = [new(0.3f, 0.45f, 0.8f, 1), new(0.75f, 0.3f, 0.25f, 1)];

    private readonly IGraphicsService _graphics;
    private readonly Material _plain;
    private readonly AttachmentHost? _attachmentHost;
    private readonly CombatChoreography? _choreography;
    private readonly List<IDisposable> _retired = [];
    private readonly Dictionary<string, Figure> _figures = [];
    private readonly Dictionary<string, Vector3> _stageSpots = [];
    private readonly Dictionary<string, (int Side, bool Alive, Cell? Position)> _lastCombatantState = [];
    private readonly HashSet<string> _defeatedPlayed = new(StringComparer.Ordinal);
    private readonly List<IFigure> _terrain = [];
    private readonly HashSet<ulong> _terrainObjects = [];
    private string? _fightKey;
    private string _presentation = "tactical";
    private float _figureScale = 1f;
    private CombatAreaBackdrop? _areaBackdrop;
    private CombatInPlaceFrame? _inPlaceFrame;
    private MeshResource? _floorMesh;
    private Appearance? _floor;
    private Transform _floorPlacement = new(Vector3.Zero, Quaternion.Identity, Vector3.One);
    private MeshResource? _backdropMesh;
    private Appearance? _backdrop;
    private Transform _backdropPlacement = new(Vector3.Zero, Quaternion.Identity, Vector3.One);
    private int _acted;
    private int _width = Width;
    private int _depth = Depth;
    private readonly SceneIds _ids;
    private readonly ulong _floorObject;
    private readonly ulong _backdropObject;
    private readonly SceneRenderers? _renderers;
    private bool _hadShake;

    public CombatScene(
        IGraphicsService graphics,
        SceneIds ids,
        Material plain,
        SceneRenderers? renderers = null,
        AttachmentHost? attachmentHost = null,
        CombatChoreography? choreography = null)
    {
        _graphics = graphics;
        _ids = ids;
        _floorObject = ids.Objects.Take();
        _backdropObject = ids.Objects.Take();
        _plain = plain;
        _renderers = renderers;
        _attachmentHost = attachmentHost;
        _choreography = choreography;
    }

    /// <summary>The ID the field's floor is published under.</summary>
    internal ulong FloorObjectId => _floorObject;

    /// <summary>The ID the stage backdrop wall is published under.</summary>
    internal ulong BackdropObjectId => _backdropObject;

    /// <summary>Whether the active fight is rendering directly over the live exploration area scene (#13300, #13375).</summary>
    internal bool UsesAreaBackdrop => _areaBackdrop is not null || _inPlaceFrame is not null;

    /// <summary>Current stage world spots for active combatants (diagnostics &amp; tests).</summary>
    internal IReadOnlyDictionary<string, Vector3> StageSpots => _stageSpots;

    /// <summary>Whether <paramref name="objectId"/> is one of the field's terrain pieces.</summary>
    internal bool IsTerrainObject(ulong objectId) => _terrainObjects.Contains(objectId);

    /// <summary>The figure view currently representing <paramref name="combatantId"/>, or null when absent (diagnostics &amp; tests).</summary>
    internal IFigure? FigureOf(string combatantId) =>
        _figures.TryGetValue(combatantId, out Figure? figure) ? figure.Drawn : null;

    /// <summary>Diagnostic messages recorded when a combatant fell back to a placeholder box (#12334).</summary>
    internal List<string> Diagnostics { get; } = [];

    /// <summary>The currently active animation name for <paramref name="combatantId"/>, or null when static or absent.</summary>
    public string? ActiveAnimationOf(string combatantId) =>
        _figures.TryGetValue(combatantId, out Figure? figure) ? figure.Drawn.ActiveAnimation : null;

    /// <summary>The currently displayed atlas frame index for <paramref name="combatantId"/>, or -1 when absent.</summary>
    public int ActiveFrameOf(string combatantId) =>
        _figures.TryGetValue(combatantId, out Figure? figure) ? figure.Drawn.CurrentFrame : -1;

    /// <summary>Whether <paramref name="combatantId"/> is currently emitted as visible in the combat scene.</summary>
    public bool IsCombatantVisible(string combatantId) =>
        _figures.TryGetValue(combatantId, out Figure? figure) && figure.LastVisible;

    /// <summary>Current subtle combat impact camera shake offset (zero when idle).</summary>
    public Vector3 CameraShakeOffset => _choreography?.CameraShakeOffset ?? Vector3.Zero;

    /// <summary>Whether combat camera shake is currently active or settling back to rest.</summary>
    public bool NeedsCameraShakeUpdate
    {
        get
        {
            bool shaking = CameraShakeOffset != Vector3.Zero;
            if (shaking)
            {
                _hadShake = true;
                return true;
            }

            if (_hadShake)
            {
                _hadShake = false;
                return true;
            }

            return false;
        }
    }

    /// <summary>Whether the active combat presentation uses an orthographic top-down camera.</summary>
    public bool IsOrthographic => _inPlaceFrame is CombatInPlaceFrame ip
        ? ip.IsOrthographic
        : _presentation == "tactical";

    /// <summary>The tactical combat camera's downward pitch, in degrees (Gold Box / SKALD 3/4 top-down).</summary>
    public const double TacticalPitch = 60;

    /// <summary>The active camera vertical field of view for perspective combat presentations.</summary>
    public double ActiveFieldOfView => _inPlaceFrame is CombatInPlaceFrame ip
        ? ip.CameraFovDegrees
        : _areaBackdrop is CombatAreaBackdrop ab
            ? ab.CameraFovDegrees
            : _presentation switch
            {
                "first_person" => 36,
                "side_view" => 34,
                _ => 36,
            };

    /// <summary>How much of the viewport the tactical orthographic room fills, leaving a slim margin on every side.</summary>
    public const double Fill = 0.94;

    /// <summary>Board dimensions used for <paramref name="presentation"/>.</summary>
    public static (int Width, int Depth) FieldSizeFor(string presentation, CombatObservation observation, CombatField? field) => presentation switch
    {
        "first_person" => (FirstPersonWidth, FirstPersonDepth),
        "side_view" => (SideViewWidth, SideViewDepth),
        _ => field is not null
            ? (field.Width, field.Height)
            : FallbackSize(observation.Combatants.Select(member => member.Side).ToList()),
    };

    /// <summary>
    /// Computes the exact 3D ground position of every combatant in the given
    /// <paramref name="presentation"/> so the DOM overlay can project hitboxes
    /// and floating combat text pixel-aligned with the 3D figures.
    /// </summary>
    public static Dictionary<string, Vector3> WorldSpotsFor(string presentation, CombatObservation observation, CombatField? field)
    {
        (int width, int depth) = FieldSizeFor(presentation, observation, field);
        Dictionary<string, Vector3> spots = new(StringComparer.Ordinal);
        if (presentation == "first_person")
        {
            List<CombatantObservation> foes = observation.Combatants
                .Where(member => member.Side != 0)
                .OrderBy(member => member.Row)
                .ThenBy(member => member.Group)
                .ToList();
            bool hasBackRow = foes.Any(member => member.Row > 1);
            List<CombatantObservation> frontFoes = hasBackRow
                ? foes.Where(member => member.Row <= 1).ToList()
                : foes.Take(Math.Min(foes.Count, 4)).ToList();
            List<CombatantObservation> backFoes = hasBackRow
                ? foes.Where(member => member.Row > 1).ToList()
                : foes.Skip(frontFoes.Count).ToList();

            static void PlaceRow(List<CombatantObservation> rowMembers, int w, float z, float xOffset, Dictionary<string, Vector3> output)
            {
                if (rowMembers.Count == 0)
                {
                    return;
                }

                float spacing = rowMembers.Count <= 2 ? 1.05f : rowMembers.Count <= 4 ? 0.88f : 0.72f;
                float startX = (w / 2f) - ((rowMembers.Count - 1) * spacing / 2f);
                for (int index = 0; index < rowMembers.Count; index++)
                {
                    float x = startX + (index * spacing) + xOffset;
                    output[rowMembers[index].Id] = new Vector3(x, 0, z);
                }
            }

            PlaceRow(frontFoes, width, z: 2.65f, xOffset: 0f, spots);
            PlaceRow(backFoes, width, z: 1.95f, xOffset: 0.2f, spots);
            return spots;
        }

        if (presentation == "side_view")
        {
            static void PlaceColumn(List<CombatantObservation> members, int d, float baseX, float rankStep, float staggerX, Dictionary<string, Vector3> output)
            {
                bool hasExplicitRows = members.Any(member => member.Row > 1);
                if (hasExplicitRows)
                {
                    foreach (IGrouping<int, CombatantObservation> rankGroup in members.GroupBy(member => Math.Max(0, member.Row - 1)))
                    {
                        List<CombatantObservation> rowMembers = rankGroup.ToList();
                        int rank = rankGroup.Key;
                        float zSpan = rowMembers.Count <= 1 ? 0f : Math.Min(1.22f, (rowMembers.Count - 1) * 0.42f);
                        for (int slot = 0; slot < rowMembers.Count; slot++)
                        {
                            float z = (d * 0.55f) - (zSpan / 2f) + (rowMembers.Count <= 1 ? 0f : slot * (zSpan / (rowMembers.Count - 1)));
                            float x = baseX + (rank * rankStep) + (slot * staggerX);
                            output[rowMembers[slot].Id] = new Vector3(x, 0, z);
                        }
                    }

                    return;
                }

                int perRank = Math.Max(1, Math.Min(4, members.Count));
                for (int index = 0; index < members.Count; index++)
                {
                    CombatantObservation member = members[index];
                    int rank = index / perRank;
                    int slot = index % perRank;
                    int countInRank = Math.Min(perRank, members.Count - (rank * perRank));
                    float zSpan = countInRank <= 1 ? 0f : Math.Min(1.22f, (countInRank - 1) * 0.42f);
                    float z = (d * 0.55f) - (zSpan / 2f) + (countInRank <= 1 ? 0f : slot * (zSpan / (countInRank - 1)));
                    float x = baseX + (rank * rankStep) + (slot * staggerX);
                    output[member.Id] = new Vector3(x, 0, z);
                }
            }

            PlaceColumn(observation.Combatants.Where(member => member.Side == 0).ToList(), depth, baseX: 3.12f, rankStep: 0.56f, staggerX: 0.24f, spots);
            PlaceColumn(observation.Combatants.Where(member => member.Side != 0).ToList(), depth, baseX: 1.72f, rankStep: -0.56f, staggerX: -0.22f, spots);
            return spots;
        }

        foreach (IGrouping<int, CombatantObservation> side in observation.Combatants.GroupBy(member => member.Side))
        {
            List<CombatantObservation> members = side.ToList();
            int slots = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(members.Count)));
            int rows = Math.Max(1, depth - 2);
            slots = Math.Min(slots, rows);
            int rowOffset = Math.Max(0, (rows - slots) / 2);
            for (int index = 0; index < members.Count; index++)
            {
                CombatantObservation member = members[index];
                bool left = side.Key == 0;
                int rank = index / slots;
                int row = index % slots;
                float x = left ? 1f + rank : width - 1f - rank;
                float z = 1f + rowOffset + row;
                if (member.Position is Cell cell)
                {
                    x = cell.X + 0.5f;
                    z = cell.Y + 0.5f;
                }

                spots[member.Id] = new Vector3(x, 0, z);
            }
        }

        return spots;
    }

    /// <summary>
    /// Computes enemy world positions directly in front of the live exploration camera
    /// for <c>first_person_backdrop: "area"</c> combat (#13300).
    /// </summary>
    public static Dictionary<string, Vector3> WorldSpotsForAreaBackdrop(CombatObservation observation, CombatAreaBackdrop backdrop)
    {
        Dictionary<string, Vector3> spots = new(StringComparer.Ordinal);
        List<CombatantObservation> foes = observation.Combatants
            .Where(member => member.Side != 0)
            .OrderBy(member => member.Row)
            .ThenBy(member => member.Group)
            .ToList();
        bool hasBackRow = foes.Any(member => member.Row > 1);
        List<CombatantObservation> frontFoes = hasBackRow
            ? foes.Where(member => member.Row <= 1).ToList()
            : foes.Take(Math.Min(foes.Count, 4)).ToList();
        List<CombatantObservation> backFoes = hasBackRow
            ? foes.Where(member => member.Row > 1).ToList()
            : foes.Skip(frontFoes.Count).ToList();

        float yawRad = (float)(backdrop.CameraYawDegrees * Math.PI / 180.0);
        Vector3 forward = new(MathF.Sin(yawRad), 0f, -MathF.Cos(yawRad));
        Vector3 right = new(MathF.Cos(yawRad), 0f, MathF.Sin(yawRad));
        Vector3 origin = new(backdrop.CameraPosition.X, backdrop.GroundY, backdrop.CameraPosition.Z);

        static void PlaceRow(
            List<CombatantObservation> rowMembers,
            Vector3 origin,
            Vector3 forward,
            Vector3 right,
            float dist,
            float xOffset,
            float scale,
            float maxHalfWidth,
            Dictionary<string, Vector3> output)
        {
            if (rowMembers.Count == 0)
            {
                return;
            }

            float spacing = (rowMembers.Count <= 2 ? 1.05f : rowMembers.Count <= 4 ? 0.88f : 0.72f) * scale;
            if (rowMembers.Count > 1 && maxHalfWidth > 0f)
            {
                float maxSpacing = (maxHalfWidth * 2f) / (rowMembers.Count - 1);
                spacing = MathF.Min(spacing, maxSpacing);
            }

            float start = -((rowMembers.Count - 1) * spacing / 2f);
            for (int index = 0; index < rowMembers.Count; index++)
            {
                float lateral = start + (index * spacing) + xOffset;
                if (maxHalfWidth > 0f)
                {
                    lateral = Math.Clamp(lateral, -maxHalfWidth, maxHalfWidth);
                }

                output[rowMembers[index].Id] = origin + (forward * dist) + (right * lateral);
            }
        }

        PlaceRow(frontFoes, origin, forward, right, backdrop.FrontDistance, xOffset: 0f, backdrop.Scale, backdrop.MaxHalfWidth, spots);
        PlaceRow(backFoes, origin, forward, right, backdrop.BackDistance, xOffset: 0.2f * backdrop.Scale, backdrop.Scale, backdrop.MaxHalfWidth, spots);
        return spots;
    }

    /// <summary>
    /// Computes combatant world positions directly on the live exploration grid for Ultima VI-style
    /// in-place combat (#13375).
    /// </summary>
    public static Dictionary<string, Vector3> WorldSpotsForInPlace(
        CombatObservation observation,
        int worldOriginX,
        int worldOriginY,
        Func<float, float, float>? groundAt = null,
        Func<float, float, int, float>? groundAtFloor = null)
    {
        Dictionary<string, Vector3> spots = new(StringComparer.Ordinal);
        foreach (CombatantObservation member in observation.Combatants)
        {
            if (member.Position is Cell cell)
            {
                float wx = worldOriginX + cell.X + (Math.Max(1, member.FootprintWidth) * 0.5f);
                float wz = worldOriginY + cell.Y + (Math.Max(1, member.FootprintHeight) * 0.5f);
                float baseGround = groundAtFloor is not null
                    ? groundAtFloor(wx, wz, cell.Floor)
                    : groundAt is not null ? groundAt(wx, wz) : 0f;
                float wy = baseGround + 0.04f;
                spots[member.Id] = new Vector3(wx, wy, wz);
            }
        }

        return spots;
    }

    public static Dictionary<string, Vector3> WorldSpotsForInPlace(CombatObservation observation, CombatInPlaceFrame frame) =>
        WorldSpotsForInPlace(observation, frame.WorldOriginX, frame.WorldOriginY, frame.GroundAt, frame.GroundAtFloor);

    private Vector3 InPlaceSpot(Cell cell)
    {
        CombatInPlaceFrame frame = _inPlaceFrame!;
        float wx = frame.WorldOriginX + cell.X + 0.5f;
        float wz = frame.WorldOriginY + cell.Y + 0.5f;
        float wy = frame.FloorAt(wx, wz, cell.Floor) + 0.04f;
        return new Vector3(wx, wy, wz);
    }

    /// <summary>Where the camera stands for the current fight in a view of the given width-to-height <paramref name="aspect"/>.</summary>
    public CameraPose PoseIn(double aspect) => _inPlaceFrame is CombatInPlaceFrame ip
        ? new CameraPose(ip.CameraPosition, ip.CameraPitchDegrees, ip.CameraYawDegrees)
        : _areaBackdrop is CombatAreaBackdrop ab
            ? new CameraPose(ab.CameraPosition, ab.CameraPitchDegrees, ab.CameraYawDegrees)
            : _presentation switch
            {
                "first_person" => PoseForFirstPerson(_width, _depth, aspect),
                "side_view" => PoseForSideView(_width, _depth, aspect),
                _ => PoseFor(_width, _depth, aspect),
            };

    /// <summary>Orthographic vertical world size framing the current tactical room cleanly in <paramref name="aspect"/>.</summary>
    public double OrthographicHeightIn(double aspect) => _inPlaceFrame is CombatInPlaceFrame ip && ip.OrthoHeight > 0
        ? ip.OrthoHeight
        : OrthographicHeightFor(_width, _depth, aspect);

    /// <summary>
    /// Gold Box / SKALD-style orthographic top-down camera (60 degrees down):
    /// every tile across the room keeps uniform screen proportions with no
    /// perspective trapezoid distortion, and upright figures read identically
    /// from the back row to the front row.
    /// </summary>
    public static CameraPose PoseFor(int width, int depth, double aspect)
    {
        double pitch = TacticalPitch * Math.PI / 180;
        Vector3 forward = new(0, (float)-Math.Sin(pitch), (float)-Math.Cos(pitch));
        Vector3 up = new(0, (float)Math.Cos(pitch), (float)-Math.Sin(pitch));

        // Center vertically between the near floor edge (z = depth, y = 0) and top of the north wall (z = -0.35, y = 1.0).
        double topY = (1.0 * Math.Cos(pitch)) + (0.35 * Math.Sin(pitch));
        double botY = -depth * Math.Sin(pitch);
        double midY = (topY + botY) / 2.0;
        Vector3 centre = new(width / 2f, 0, 0);
        // Shift from (width/2, 0, 0) along `up` by midY so the projected vertical bounds sit centered.
        Vector3 target = centre + (up * (float)midY);
        const float distance = 18f;
        return new CameraPose(target - (forward * distance), -TacticalPitch, 0);
    }

    /// <summary>Orthographic vertical height that fits a <paramref name="width"/> by <paramref name="depth"/> tactical room (with perimeter walls) into <paramref name="aspect"/>.</summary>
    public static double OrthographicHeightFor(int width, int depth, double aspect)
    {
        double pitch = TacticalPitch * Math.PI / 180;
        double spanX = width + 0.7;
        double spanY = (depth * Math.Sin(pitch)) + (1.0 * Math.Cos(pitch)) + (0.35 * Math.Sin(pitch));
        double safeAspect = Math.Max(0.25, aspect);
        return Math.Max(spanY / Fill, (spanX / safeAspect) / Fill);
    }

    /// <summary>Eye-level Wizardry / Dragon Quest camera framing the enemy ranks heroically against the stage backdrop.</summary>
    public static CameraPose PoseForFirstPerson(int width, int depth, double aspect)
    {
        double pitch = 4;
        double fov = 36;
        double tanY = Math.Tan(fov * Math.PI / 360);
        double tanX = tanY * Math.Max(0.4, aspect);
        // Frame a ~3.0-cell enemy lineup closely so sprites fill ~55-65% of the viewport height.
        double halfWidth = 1.5;
        double distForWidth = halfWidth / (0.88 * tanX);
        double distForHeight = 0.54 / (0.86 * tanY);
        double distance = Math.Max(1.65, Math.Max(distForWidth, distForHeight));
        float targetZ = depth * 0.66f;
        return new CameraPose(new Vector3(width / 2f, 0.52f + (float)(distance * Math.Sin(pitch * Math.PI / 180)), targetZ + (float)distance), -pitch, 0);
    }

    /// <summary>Close theatrical JRPG side-view camera framing party on the right and enemies on the left.</summary>
    public static CameraPose PoseForSideView(int width, int depth, double aspect)
    {
        double pitch = 12;
        double fov = 34;
        double tanY = Math.Tan(fov * Math.PI / 360);
        double tanX = tanY * Math.Max(0.4, aspect);
        // Frame both opposing columns tightly so heroes and characters read large and clear.
        double halfWidth = Math.Max(1.85, width * 0.36);
        double distForWidth = halfWidth / (0.90 * tanX);
        double distForHeight = 0.72 / (0.88 * tanY);
        double distance = Math.Max(2.2, Math.Max(distForWidth, distForHeight));
        float targetZ = depth * 0.68f;
        float cameraZ = Math.Max(depth + 0.6f, targetZ + (float)distance);
        float dz = cameraZ - (depth * 0.5f);
        return new CameraPose(new Vector3(width / 2f, 0.42f + (float)(dz * Math.Sin(pitch * Math.PI / 180)), cameraZ), -pitch, 0);
    }

    /// <summary>
    /// Chooses a readable presentation floor for a fight whose ruleset does not
    /// supply a field. The floor grows with the larger side so a campaign-sized
    /// party gets distinct ranks instead of being placed on the six-by-five
    /// default floor. This is presentation geometry only; Core positions are
    /// used unchanged whenever a combat field supplies them.
    /// </summary>
    internal static (int Width, int Depth) FallbackSize(IReadOnlyList<int> sides)
    {
        int largestSide = sides
            .GroupBy(side => side)
            .Select(group => group.Count())
            .DefaultIfEmpty(1)
            .Max();
        int slots = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(largestSide)));
        int ranks = (largestSide + slots - 1) / slots;
        return (Math.Max(Width, (ranks * 2) + 4), Math.Max(Depth, slots + 2));
    }

    /// <summary>
    /// Shows a Core combat observation, live or finished. The scene is built
    /// once per fight and presentation (<paramref name="fightKey"/> + <paramref name="presentation"/>),
    /// keyed by each combatant's stable ID, and reads positions, defeated state and active state directly
    /// from the observation; it never infers an actor from its display name.
    /// </summary>
    /// <param name="presentation">Combat framing mode: <c>tactical</c>, <c>first_person</c> or <c>side_view</c>.</param>
    /// <param name="lookFor">The figure asset a combatant is drawn with and the wardrobe params it wears, or null for a plain block.</param>
    /// <param name="terrainFor">The figure asset a terrain key of the fight's field is drawn with, or null.</param>
    /// <param name="floor">The floor material and frame (the area's wall set floor), or null for plain.</param>
    /// <param name="backdrop">Optional stage backdrop material, UV frame and tiling flag for first-person and side-view modes.</param>
    /// <param name="roomWalls">Optional wall set material and wall/cap frames for framing the tactical room perimeter.</param>
    public void Show(
        string fightKey,
        string presentation,
        CombatObservation observation,
        Func<string, CombatLook?> lookFor,
        Func<char, CombatLook?> terrainFor,
        CombatField? field,
        (Material Material, UvRect Frame)? floor,
        (Material Material, UvRect Frame, bool Tile)? backdrop,
        (Material Material, UvRect Wall, UvRect? Cap)? roomWalls,
        List<AppearanceFact> facts,
        (ResolvedTilemap Tilemap, Material Material, Definition Sheet, (int Width, int Height) Size)? tiledFloor = null,
        List<MeshJointAttachment>? jointAttachments = null,
        RuleSet? rules = null,
        ModuleSet? set = null,
        CombatAreaBackdrop? areaBackdrop = null,
        CombatInPlaceFrame? inPlaceFrame = null)
    {
        CombatAreaBackdrop? effectiveBackdrop = inPlaceFrame is null && presentation == "first_person" ? areaBackdrop : null;
        string backdropSignature = inPlaceFrame is CombatInPlaceFrame ip
            ? $"in_place:{ip.WorldOriginX},{ip.WorldOriginY}"
            : effectiveBackdrop is CombatAreaBackdrop ab
                ? $"area:{ab.CameraPosition.X:F2},{ab.CameraPosition.Y:F2},{ab.CameraPosition.Z:F2},{ab.CameraYawDegrees:F1},{ab.GroundY:F2},{ab.FrontDistance:F2},{ab.Scale:F2},{ab.MaxHalfWidth:F2}"
                : "stage";
        float fieldFigureScale = field?.FigureScale ?? 1f;
        string rosterSignature = string.Join(",", observation.Combatants.Select(member => $"{member.Id}:{(member.Identified ? 1 : 0)}:{member.Row}:{member.Side}:{member.DefinitionId ?? ""}"));
        string openedSignature = string.Join(",", observation.OpenedCells.OrderBy(c => c.X).ThenBy(c => c.Y).Select(c => $"{c.X}:{c.Y}"));
        string sceneKey = $"{fightKey}@{presentation}@{backdropSignature}@{fieldFigureScale:F3}#{rosterSignature}@{openedSignature}";
        if (sceneKey != _fightKey)
        {
            Build(sceneKey, presentation, observation, lookFor, terrainFor, field, floor, backdrop, roomWalls, tiledFloor, effectiveBackdrop, inPlaceFrame);
        }
        else if (inPlaceFrame is not null)
        {
            _inPlaceFrame = inPlaceFrame;
        }

        HashSet<string> actingSubjects = [];
        HashSet<string> castingSubjects = [];
        HashSet<string> hitSubjects = [];
        int latestActionIndex = -1;
        for (int idx = observation.Facts.Count - 1; idx >= 0; idx--)
        {
            if (observation.Facts[idx].Kind is "action" or "portion" or "reaction" or "move")
            {
                latestActionIndex = idx;
                actingSubjects = observation.Facts[idx].SubjectIds.ToHashSet(StringComparer.Ordinal);
                if (observation.Facts[idx] is ActionFact { SpellDefinition: not null })
                {
                    castingSubjects = actingSubjects;
                }

                break;
            }
        }

        if (latestActionIndex >= 0)
        {
            for (int idx = latestActionIndex; idx < observation.Facts.Count; idx++)
            {
                if (observation.Facts[idx].Kind == "damage")
                {
                    foreach (string damagedId in observation.Facts[idx].SubjectIds)
                    {
                        hitSubjects.Add(damagedId);
                    }
                }
            }
        }

        Dictionary<string, CombatantObservation> current = observation.Combatants.ToDictionary(member => member.Id, StringComparer.Ordinal);
        _lastCombatantState.Clear();
        foreach ((string key, Figure figure) in _figures)
        {
            if (current.TryGetValue(key, out CombatantObservation? member))
            {
                bool alive = !member.Defeated && !member.Escaped;
                _lastCombatantState[key] = (member.Side, alive, member.Position);
                if (!alive && member.Defeated && !member.Escaped)
                {
                    if (_defeatedPlayed.Add(key))
                    {
                        PlayResolvedAnimation(figure, "death", loop: false);
                    }
                }
                else
                {
                    _defeatedPlayed.Remove(key);
                }

                if (_inPlaceFrame is not null && member.Position is Cell inPlaceCell)
                {
                    figure.StandOn(InPlaceSpot(inPlaceCell));
                }
                else if (_presentation == "tactical" && member.Position is Cell cell)
                {
                    figure.StandOn(new Vector3(cell.X + 0.5f, 0, cell.Y + 0.5f));
                }
                else if (_stageSpots.TryGetValue(key, out Vector3 spot))
                {
                    figure.StandOn(spot);
                }

                figure.SyncAttachments(lookFor(key));
            }
        }

        if (_choreography is not null)
        {
            _acted = observation.Facts.Count;
            _choreography.Observe(
                fightKey,
                _presentation,
                rules,
                set,
                observation,
                ResolveFigureAnchor,
                PoseIn(16.0 / 9.0).Position,
                _width,
                _depth);
            if (_choreography.QueuedBeats > 0 && !_choreography.HasActiveMotion)
            {
                _choreography.Tick(0f, null, PlayFigureAnimation);
            }
        }
        else if (observation.Facts.Count != _acted)
        {
            _acted = observation.Facts.Count;
            foreach ((string key, Figure figure) in _figures)
            {
                if (_defeatedPlayed.Contains(key))
                {
                    continue;
                }

                if (hitSubjects.Contains(key))
                {
                    if (!PlayResolvedAnimation(figure, "hurt"))
                    {
                        PlayResolvedAnimation(figure, "idle");
                    }
                }
                else if (castingSubjects.Contains(key))
                {
                    PlayResolvedAnimation(figure, "cast");
                }
                else if (actingSubjects.Contains(key))
                {
                    PlayResolvedAnimation(figure, "attack");
                }
                else
                {
                    PlayResolvedAnimation(figure, "idle");
                }
            }
        }

        EmitSceneFacts(facts, jointAttachments ?? [], _choreography is null ? actingSubjects : null);
    }

    /// <summary>Rebuilds the active combat scene's appearance facts (used when choreography beats advance on Tick).</summary>
    public void RebuildFacts(List<AppearanceFact> facts, List<MeshJointAttachment> jointAttachments)
    {
        if (_floor is null && _areaBackdrop is null && _inPlaceFrame is null)
        {
            return;
        }

        EmitSceneFacts(facts, jointAttachments, fallbackActing: null);
    }

    /// <summary>Advances figure animations and the combat choreography beat queue; sets <paramref name="choreographyChanged"/> when dynamic facts or lunges changed.</summary>
    public bool Tick(PlaybackFrames frames, float seconds, out bool choreographyChanged)
    {
        bool changed = false;
        choreographyChanged = false;
        if (_choreography is not null)
        {
            choreographyChanged = _choreography.Tick(seconds, frames, PlayFigureAnimation);
            changed |= choreographyChanged;
        }

        foreach (Figure figure in _figures.Values)
        {
            changed |= figure.Drawn.Tick(frames);
            changed |= figure.TickAttachments(frames, seconds);
        }

        return changed;
    }

    /// <summary>Advances the figures' animations; call in every update while the scene shows. True when a figure's frame changed.</summary>
    public bool Tick(PlaybackFrames frames, float seconds) => Tick(frames, seconds, out _);

    /// <summary>Releases what earlier fights showed, once a publish has stopped showing it.</summary>
    public void ReleaseRetired()
    {
        foreach (Figure figure in _figures.Values)
        {
            figure.ReleaseRetiredAttachments();
        }

        _choreography?.ReleaseRetired();

        // Dispose sprite playbacks before the appearances they bind to.
        foreach (IDisposable retired in _retired)
        {
            if (retired is SpritePlayback or SheetPlayback)
            {
                retired.Dispose();
            }
        }

        foreach (IDisposable retired in _retired)
        {
            if (retired is not (SpritePlayback or SheetPlayback))
            {
                retired.Dispose();
            }
        }

        _retired.Clear();
    }

    /// <summary>
    /// Takes the scene out of use when combat isn't on screen, so the next
    /// fight is built afresh even when it has the same key (the same fight
    /// replayed from a restart or a save) and its party has changed since.
    /// </summary>
    public void Leave()
    {
        _choreography?.Reset();
        if (_fightKey is not null)
        {
            Retire();
        }
    }

    public void Dispose()
    {
        _choreography?.Reset();
        Retire();
        ReleaseRetired();
    }

    private void EmitSceneFacts(List<AppearanceFact> facts, List<MeshJointAttachment> jointAttachments, HashSet<string>? fallbackActing)
    {
        if (_floor is not null)
        {
            facts.Add(new AppearanceFact(_floorObject, false, 0, _floorPlacement, _floor, true, RenderLayer.Scene));
        }

        if (_backdrop is not null)
        {
            facts.Add(new AppearanceFact(_backdropObject, false, 0, _backdropPlacement, _backdrop, true, RenderLayer.Scene));
        }

        SceneFacts scene = new(facts, jointAttachments);
        foreach (IFigure piece in _terrain)
        {
            int first = facts.Count;
            piece.Emit(true, scene);
            for (int index = first; index < facts.Count; index++)
            {
                _terrainObjects.Add(facts[index].ObjectId);
            }
        }

        foreach ((string key, Figure figure) in _figures)
        {
            if (!_lastCombatantState.TryGetValue(key, out (int Side, bool Alive, Cell? Position) state))
            {
                continue;
            }

            if (_inPlaceFrame is not null)
            {
                if (state.Position is Cell inPlaceCell)
                {
                    figure.StandOn(InPlaceSpot(inPlaceCell));
                }
            }
            else if (_presentation == "tactical")
            {
                if (state.Position is Cell cell)
                {
                    figure.StandOn(new Vector3(cell.X + 0.5f, 0, cell.Y + 0.5f));
                }
            }
            else if (_stageSpots.TryGetValue(key, out Vector3 spot))
            {
                bool lunging = _choreography is not null
                    ? _choreography.IsActorLunging(key)
                    : fallbackActing?.Contains(key) == true;
                Vector3 lunge = Vector3.Zero;
                if (lunging)
                {
                    if (_areaBackdrop is CombatAreaBackdrop ab)
                    {
                        float yawRad = (float)(ab.CameraYawDegrees * Math.PI / 180.0);
                        lunge = new Vector3(-MathF.Sin(yawRad), 0f, MathF.Cos(yawRad)) * (0.32f * ab.Scale);
                    }
                    else if (_presentation == "first_person")
                    {
                        lunge = new Vector3(0, 0, 0.32f);
                    }
                    else
                    {
                        lunge = new Vector3(state.Side == 0 ? -0.45f : 0.45f, 0, 0);
                    }
                }

                figure.StandOn(spot + lunge);
            }

            bool visible = state.Alive || (_defeatedPlayed.Contains(key) && HasDeathAnimation(figure));
            figure.EmitFacts(visible, scene);
        }

        _choreography?.EmitFacts(facts);
    }

    private static bool HasDeathAnimation(Figure figure) =>
        figure.HasAnimation("death") || figure.HasAnimation("die");

    private static bool PlayResolvedAnimation(Figure figure, string animation, bool? loop = null)
    {
        if (animation == "idle")
        {
            if (figure.HasAnimation("idle"))
            {
                figure.Play("idle", loop);
                return true;
            }

            // No authored idle clip: rest on static frame 0 instead of falling back to an attack or death sequence.
            figure.Drawn.ShowStaticFrame(0);
            return false;
        }

        string? resolved = animation switch
        {
            "hurt" or "hit" => figure.HasAnimation("hurt") ? "hurt" : (figure.HasAnimation("hit") ? "hit" : null),
            "death" or "die" => figure.HasAnimation("death") ? "death" : (figure.HasAnimation("die") ? "die" : null),
            "cast" => figure.HasAnimation("cast") ? "cast" : (figure.HasAnimation("attack") ? "attack" : null),
            _ => figure.HasAnimation(animation) ? animation : null,
        };
        if (resolved is null)
        {
            return false;
        }

        figure.Play(resolved, loop);
        return true;
    }

    private void PlayFigureAnimation(string combatantId, string animation)
    {
        if (!_figures.TryGetValue(combatantId, out Figure? figure))
        {
            return;
        }

        if (_defeatedPlayed.Contains(combatantId) && animation is not ("death" or "die"))
        {
            return;
        }

        PlayResolvedAnimation(figure, animation);
    }

    private Vector3? ResolveFigureAnchor(string combatantId, string? socket)
    {
        if (!_figures.TryGetValue(combatantId, out Figure? figure))
        {
            return null;
        }

        return figure.WorldAnchor(socket);
    }

    private void Build(
        string sceneKey,
        string presentation,
        CombatObservation observation,
        Func<string, CombatLook?> lookFor,
        Func<char, CombatLook?> terrainFor,
        CombatField? field,
        (Material Material, UvRect Frame)? floor,
        (Material Material, UvRect Frame, bool Tile)? backdrop,
        (Material Material, UvRect Wall, UvRect? Cap)? roomWalls,
        (ResolvedTilemap Tilemap, Material Material, Definition Sheet, (int Width, int Height) Size)? tiledFloor = null,
        CombatAreaBackdrop? areaBackdrop = null,
        CombatInPlaceFrame? inPlaceFrame = null)
    {
        Retire();
        _fightKey = sceneKey;
        _presentation = presentation;
        _figureScale = field?.FigureScale ?? 1f;
        _areaBackdrop = inPlaceFrame is null && presentation == "first_person" ? areaBackdrop : null;
        _inPlaceFrame = inPlaceFrame;
        _acted = 0;

        (int width, int depth) = presentation switch
        {
            "first_person" when inPlaceFrame is null => (FirstPersonWidth, FirstPersonDepth),
            "side_view" when inPlaceFrame is null => (SideViewWidth, SideViewDepth),
            _ => field is not null
                ? (field.Width, field.Height)
                : FallbackSize(observation.Combatants.Select(member => member.Side).ToList()),
        };
        _width = width;
        _depth = depth;

        HashSet<Cell> wallMeshCells = [];
        if (_areaBackdrop is null && _inPlaceFrame is null)
        {
            bool stageMode = presentation is "first_person" or "side_view";
            bool useTiledFloor = !stageMode && tiledFloor is not null;
            int floorMargin = stageMode ? 4 : 0;
            int floorDepthExtra = stageMode ? 4 : 0;
            HashSet<(int X, int Y)>? openedCoords = observation.OpenedCells.Count > 0
                ? observation.OpenedCells.Select(cell => (cell.X, cell.Y)).ToHashSet()
                : null;
            _floorPlacement = new Transform(new Vector3(-floorMargin, 0, 0), Quaternion.Identity, Vector3.One);
            AreaGeometry geometry = useTiledFloor
                ? AreaMesh.Tilemap(tiledFloor!.Value.Tilemap, tiledFloor.Value.Sheet, tiledFloor.Value.Size, openedCoords)
                : AreaMesh.Floor(_width + (floorMargin * 2), _depth + floorDepthExtra, floor?.Frame);
            Material floorMat = useTiledFloor
                ? tiledFloor!.Value.Material
                : floor is not null ? floor.Value.Material : _plain;
            _floorMesh = _graphics.CreateMeshResource(new MeshResourceCreateRequest(
                geometry.Positions,
                geometry.Normals,
                geometry.Uvs,
                geometry.Indices,
                geometry.Groups.Select(group => new MeshGroup(group.Slot, group.Start, group.Count)).ToArray(),
                geometry.Groups.Select(group => new MeshMaterialBinding(group.Slot, group.Slot == AreaMesh.TexturedSlot ? floorMat : _plain)).ToArray()));
            _floor = _graphics.CreateMeshAppearance(_floorMesh);

            if (stageMode)
            {
                // Fill the viewport edge-to-edge behind the fighters without dark side bars on widescreen layouts.
                int wallMargin = 1;
                float wallHeight = presentation == "first_person" ? 2.6f : 2.9f;
                float wallZ = presentation == "first_person" ? 0.6f : 0.0f;
                _backdropPlacement = new Transform(new Vector3(-wallMargin, 0, wallZ), Quaternion.Identity, Vector3.One);
                AreaGeometry wallGeo = AreaMesh.BackdropWall(_width + (wallMargin * 2), wallHeight, 0f, backdrop?.Frame, backdrop?.Tile ?? true);
                _backdropMesh = _graphics.CreateMeshResource(new MeshResourceCreateRequest(
                    wallGeo.Positions,
                    wallGeo.Normals,
                    wallGeo.Uvs,
                    wallGeo.Indices,
                    wallGeo.Groups.Select(group => new MeshGroup(group.Slot, group.Start, group.Count)).ToArray(),
                    wallGeo.Groups.Select(group => new MeshMaterialBinding(group.Slot, group.Slot == AreaMesh.TexturedSlot ? backdrop!.Value.Material : _plain)).ToArray()));
                _backdrop = _graphics.CreateMeshAppearance(_backdropMesh);
            }
            else if (!useTiledFloor && roomWalls is not null)
            {
                // Frame the orthographic tactical battlefield with perimeter dungeon stone walls plus any
                // interior stone wall blocks (such as Ultima IV projected dungeon corridors/doorways).
                List<Cell> interiorWalls = [];
                if (field is not null)
                {
                    foreach ((Cell cell, Terrain terrain) in field.Terrain)
                    {
                        if (!terrain.Passable && terrain.BlocksSight && !terrain.FromTilemap && terrainFor(terrain.Key) is null)
                        {
                            interiorWalls.Add(cell);
                            wallMeshCells.Add(cell);
                        }
                    }
                }

                _backdropPlacement = new Transform(Vector3.Zero, Quaternion.Identity, Vector3.One);
                AreaGeometry roomGeo = AreaMesh.TacticalRoomWalls(_width, _depth, roomWalls.Value.Wall, roomWalls.Value.Cap ?? roomWalls.Value.Wall, interiorWalls);
                _backdropMesh = _graphics.CreateMeshResource(new MeshResourceCreateRequest(
                    roomGeo.Positions,
                    roomGeo.Normals,
                    roomGeo.Uvs,
                    roomGeo.Indices,
                    roomGeo.Groups.Select(group => new MeshGroup(group.Slot, group.Start, group.Count)).ToArray(),
                    roomGeo.Groups.Select(group => new MeshMaterialBinding(group.Slot, group.Slot == AreaMesh.TexturedSlot ? roomWalls.Value.Material : _plain)).ToArray()));
                _backdrop = _graphics.CreateMeshAppearance(_backdropMesh);
            }
        }

        if (_inPlaceFrame is not null)
        {
            BuildInPlaceFigures(observation, lookFor);
        }
        else if (presentation == "first_person")
        {
            BuildFirstPersonFigures(observation, lookFor);
        }
        else if (presentation == "side_view")
        {
            BuildSideViewFigures(observation, lookFor);
        }
        else
        {
            BuildTacticalFigures(observation, lookFor, terrainFor, field, wallMeshCells);
        }

        foreach (Figure figure in _figures.Values)
        {
            PlayResolvedAnimation(figure, "idle");
        }
    }

    private void BuildInPlaceFigures(CombatObservation observation, Func<string, CombatLook?> lookFor)
    {
        foreach (CombatantObservation member in observation.Combatants)
        {
            Vector3 spot = member.Position is Cell cell
                ? InPlaceSpot(cell)
                : new Vector3(_inPlaceFrame!.WorldOriginX + 0.5f, _inPlaceFrame.GroundAt(_inPlaceFrame.WorldOriginX + 0.5f, _inPlaceFrame.WorldOriginY + 0.5f) + 0.04f, _inPlaceFrame.WorldOriginY + 0.5f);
            AddFigure(member, spot, faceRight: member.Side == 0, lookFor);
        }
    }

    private void BuildFirstPersonFigures(CombatObservation observation, Func<string, CombatLook?> lookFor)
    {
        // Only foes stand in front of the camera; the party is represented by the UI roster cards.
        if (_areaBackdrop is CombatAreaBackdrop ab)
        {
            Dictionary<string, Vector3> areaSpots = WorldSpotsForAreaBackdrop(observation, ab);
            foreach (CombatantObservation member in observation.Combatants.Where(m => m.Side != 0))
            {
                if (!areaSpots.TryGetValue(member.Id, out Vector3 spot))
                {
                    continue;
                }

                _stageSpots[member.Id] = spot;
                AddFigure(member, spot, faceRight: false, lookFor);
            }

            return;
        }

        List<CombatantObservation> foes = observation.Combatants.Where(member => member.Side != 0).ToList();
        int frontCount = Math.Min(foes.Count, 4);
        int backCount = Math.Max(0, foes.Count - frontCount);

        for (int index = 0; index < foes.Count; index++)
        {
            CombatantObservation member = foes[index];
            bool back = index >= frontCount;
            int rowIndex = back ? index - frontCount : index;
            int rowSize = back ? backCount : frontCount;
            float spacing = rowSize <= 2 ? 1.05f : 0.88f;
            float startX = (_width / 2f) - ((rowSize - 1) * spacing / 2f);
            float x = startX + (rowIndex * spacing) + (back ? 0.2f : 0f);
            float z = back ? 1.95f : 2.65f;
            Vector3 spot = new(x, 0, z);
            _stageSpots[member.Id] = spot;
            AddFigure(member, spot, faceRight: false, lookFor);
        }
    }

    private void BuildSideViewFigures(CombatObservation observation, Func<string, CombatLook?> lookFor)
    {
        // Classic JRPG staging: foes on the left facing right, party in a staggered diagonal column on the right facing left.
        List<CombatantObservation> party = observation.Combatants.Where(member => member.Side == 0).ToList();
        List<CombatantObservation> foes = observation.Combatants.Where(member => member.Side != 0).ToList();

        PlaceSideColumn(party, leftSide: false, baseX: 3.12f, rankStep: 0.56f, staggerX: 0.24f, lookFor);
        PlaceSideColumn(foes, leftSide: true, baseX: 1.72f, rankStep: -0.56f, staggerX: -0.22f, lookFor);
    }

    private void PlaceSideColumn(
        List<CombatantObservation> members,
        bool leftSide,
        float baseX,
        float rankStep,
        float staggerX,
        Func<string, CombatLook?> lookFor)
    {
        int perRank = Math.Max(1, Math.Min(4, members.Count));
        for (int index = 0; index < members.Count; index++)
        {
            CombatantObservation member = members[index];
            int rank = index / perRank;
            int slot = index % perRank;
            int countInRank = Math.Min(perRank, members.Count - (rank * perRank));
            float zSpan = countInRank <= 1 ? 0f : Math.Min(1.22f, (countInRank - 1) * 0.42f);
            float z = (_depth * 0.55f) - (zSpan / 2f) + (countInRank <= 1 ? 0f : slot * (zSpan / (countInRank - 1)));
            float x = baseX + (rank * rankStep) + (slot * staggerX);
            Vector3 spot = new(x, 0, z);
            _stageSpots[member.Id] = spot;
            AddFigure(member, spot, faceRight: leftSide, lookFor);
        }
    }

    private void BuildTacticalFigures(
        CombatObservation observation,
        Func<string, CombatLook?> lookFor,
        Func<char, CombatLook?> terrainFor,
        CombatField? field,
        HashSet<Cell> wallMeshCells)
    {
        foreach (IGrouping<int, CombatantObservation> side in observation.Combatants.GroupBy(member => member.Side))
        {
            List<CombatantObservation> members = side.ToList();
            int slots = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(members.Count)));
            int rows = Math.Max(1, _depth - 2);
            slots = Math.Min(slots, rows);
            int rowOffset = Math.Max(0, (rows - slots) / 2);
            for (int index = 0; index < members.Count; index++)
            {
                CombatantObservation member = members[index];
                bool left = side.Key == 0;
                int rank = index / slots;
                int row = index % slots;
                float x = left ? 1f + rank : _width - 1f - rank;
                float z = 1f + rowOffset + row;
                if (member.Position is Cell cell)
                {
                    x = cell.X + 0.5f;
                    z = cell.Y + 0.5f;
                }

                AddFigure(member, new Vector3(x, 0, z), faceRight: left, lookFor);
            }
        }

        foreach ((Cell cell, Terrain terrain) in field?.Terrain ?? new Dictionary<Cell, Terrain>())
        {
            if (terrain.FromTilemap || wallMeshCells.Contains(cell))
            {
                continue;
            }

            Vector3 at = new(cell.X + 0.5f, 0, cell.Y + 0.5f);
            IFigure piece = CreateFigure(terrainFor(terrain.Key))
                ?? (terrain.Passable
                    ? new BoxFigure(_graphics, _ids.Objects.Take(), RoughColour, new Vector3(0.95f, 0.06f, 0.95f))
                    : new BoxFigure(_graphics, _ids.Objects.Take(), BlockingColour, new Vector3(0.9f, 1f, 0.9f)));
            piece.Place(new FigurePose(at, 0f, FaceRight: true));
            _terrain.Add(piece);
        }
    }

    private void AddFigure(CombatantObservation member, Vector3 spot, bool faceRight, Func<string, CombatLook?> lookFor)
    {
        CombatLook? look = lookFor(member.Id);
        IFigure? drawn = CreateFigure(look);
        SocketAttachments? attachments = null;
        if (drawn is null)
        {
            string reason = look is null
                ? $"no CombatLook resolved for '{member.Id}' ({member.DefinitionId ?? "unknown"}; missing look.sprite and figure definition)"
                : _renderers is null
                    ? $"no SceneRenderers configured for '{member.Id}' (asset '{look.Asset.QualifiedId}')"
                    : $"figure renderer returned null for '{member.Id}' (asset '{look.Asset.QualifiedId}', media '{AssetMedia.MediaOf(look.Asset)}')";
            string diagnostic = $"[tales.combat] Placeholder box used for combatant '{member.Id}': {reason}.";
            Diagnostics.Add(diagnostic);
            Console.Error.WriteLine(diagnostic);
            drawn = new BoxFigure(_graphics, _ids.Objects.Take(), SideColours[Math.Min(member.Side, 1)], new Vector3(0.35f, 0.7f, 0.35f));
        }
        else if (_attachmentHost is not null)
        {
            attachments = new SocketAttachments(_attachmentHost, _ids);
            attachments.Sync(look!.Rules, look.Set, look.Attachments);
        }

        // A solid figure turns to face its foes; in the tactical view it is drawn
        // a little larger, to make up for the 60° camera foreshortening it.
        float scaleMultiplier = _figureScale * (look?.CombatScale ?? 1f) * (_areaBackdrop?.Scale ?? 1f);
        FigurePose pose = drawn.Solid
            ? new FigurePose(spot, SolidYawFor(_presentation, spot, faceRight, _width, _areaBackdrop), faceRight, (_presentation == "tactical" ? 1.35f : 1f) * scaleMultiplier)
            : new FigurePose(spot, 0f, faceRight, scaleMultiplier);
        drawn.Place(pose);
        _figures[member.Id] = new Figure(drawn, pose, attachments);
    }

    /// <summary>A figure drawing <paramref name="look"/> with the renderer for its kind, or null for none.</summary>
    private IFigure? CreateFigure(CombatLook? look)
    {
        if (look is null || _renderers is null)
        {
            return null;
        }

        return _renderers.CreateFigure(GameAreaScene.CreateFigureRequest(look.Rules, look.Set, look.Asset, look.Params, FigureBillboard.Facing, look.Palette, look.AnimationOverrides));
    }

    private static float SolidYawFor(string presentation, Vector3 spot, bool faceRight, int width, CombatAreaBackdrop? areaBackdrop)
    {
        if (areaBackdrop is not null)
        {
            // Face the live exploration camera directly in world space.
            Vector3 toCamera = new(areaBackdrop.CameraPosition.X - spot.X, 0f, areaBackdrop.CameraPosition.Z - spot.Z);
            return MathF.Atan2(toCamera.X, toCamera.Z);
        }

        if (presentation == "first_person")
        {
            // Face the player with a gentle natural turn toward the centre of the party.
            return MathF.Atan2((width / 2f) - spot.X, 2.4f) * 0.45f;
        }

        // Classic 3/4 combat stance: turned toward the opposing side while keeping torso & face legible to the camera.
        const float ThreeQuarterRadians = 68f * MathF.PI / 180f;
        return faceRight ? ThreeQuarterRadians : -ThreeQuarterRadians;
    }

    /// <summary>Takes the current fight's scene out of use; it is released after the next publish.</summary>
    private void Retire()
    {
        foreach (Figure figure in _figures.Values)
        {
            _retired.AddRange(figure.Owned());
        }

        _figures.Clear();
        Diagnostics.Clear();
        _stageSpots.Clear();
        _defeatedPlayed.Clear();
        foreach (IFigure piece in _terrain)
        {
            piece.Retire(_retired);
        }

        _terrain.Clear();
        _terrainObjects.Clear();
        if (_floor is not null)
        {
            _retired.Add(_floor);
            _retired.Add(_floorMesh!);
        }

        if (_backdrop is not null)
        {
            _retired.Add(_backdrop);
            _retired.Add(_backdropMesh!);
        }

        _floor = null;
        _floorMesh = null;
        _backdrop = null;
        _backdropMesh = null;
        _areaBackdrop = null;
        _inPlaceFrame = null;
        _figureScale = 1f;
        _fightKey = null;
    }

    /// <summary>One combatant on the field: its figure, where it stands, and what it holds.</summary>
    private sealed class Figure(IFigure drawn, FigurePose pose, SocketAttachments? attachments)
    {
        private FigurePose _pose = pose;
        private bool _lastVisible = true;

        public IFigure Drawn => drawn;

        public bool LastVisible => _lastVisible;

        /// <summary>Moves the figure to stand at <paramref name="ground"/>, keeping how it faces.</summary>
        public void StandOn(Vector3 ground)
        {
            _pose = _pose with { Ground = ground };
            drawn.Place(_pose);
        }

        /// <summary>World-space anchor for combat FX: a socket the figure has, else a point on its body.</summary>
        public Vector3 WorldAnchor(string? socket) => drawn.Anchor(socket);

        /// <summary>
        /// Brings the drawn figure up to <paramref name="look"/>'s palette and
        /// attachments: a palette set mid-fight repaints the figure, and its
        /// held meshes take the colours from it when they are next emitted.
        /// </summary>
        public void SyncAttachments(CombatLook? look)
        {
            drawn.Paint(look?.Palette ?? FigurePalette.Empty);
            attachments?.Sync(look?.Rules, look?.Set, look?.Attachments);
        }

        public void EmitFacts(bool visible, SceneFacts facts)
        {
            _lastVisible = visible;
            drawn.Emit(visible, facts);
            attachments?.EmitFacts(drawn, _pose.FaceRight, visible, facts);
        }

        public bool TickAttachments(PlaybackFrames frames, double seconds) =>
            attachments is not null && attachments.Tick(frames, seconds, drawn, _lastVisible);

        public void ReleaseRetiredAttachments() => attachments?.ReleaseRetired();

        public bool HasAnimation(string animation) => drawn.HasAnimation(animation);

        /// <summary>Switches to <paramref name="animation"/> when the figure has it.</summary>
        public void Play(string animation, bool? loop = null) => drawn.Play(animation, loop);

        /// <summary>What the figure owns: Engine animation instances end at once; appearances and playbacks are released after publish.</summary>
        public IEnumerable<IDisposable> Owned()
        {
            List<IDisposable> owned = [];
            if (attachments is not null)
            {
                attachments.Clear();
                owned.Add(attachments);
            }

            drawn.Retire(owned);
            return owned;
        }
    }
}

/// <summary>Live exploration camera frame used when first-person combat renders over the live area scene instead of a boxed stage (#13300).</summary>
public sealed record CombatAreaBackdrop(
    Vector3 CameraPosition,
    double CameraYawDegrees,
    double CameraPitchDegrees,
    double CameraFovDegrees,
    float GroundY,
    float FrontDistance,
    float BackDistance,
    float Scale,
    float MaxHalfWidth);

/// <summary>Live world grid &amp; camera frame used when Ultima VI-style in-place combat renders directly on the live exploration world (#13375).</summary>
public sealed record CombatInPlaceFrame(
    int WorldOriginX,
    int WorldOriginY,
    float CellSize,
    Func<float, float, float> GroundAt,
    bool IsOrthographic,
    Vector3 CameraTarget,
    Vector3 CameraPosition,
    double CameraYawDegrees,
    double CameraPitchDegrees,
    double CameraFovDegrees,
    double OrthoHeight,
    Func<float, float, int, float>? GroundAtFloor = null)
{
    public float FloorAt(float wx, float wz, int floor = 0) =>
        GroundAtFloor is not null ? GroundAtFloor(wx, wz, floor) : GroundAt(wx, wz);
}

/// <summary>What a combatant or terrain piece is drawn with: its figure asset, the wardrobe params it wears, what it holds on its sockets, the palette colours it paints over the asset's own, and optional combat scale.</summary>
public sealed record CombatLook(
    RuleSet Rules,
    ModuleSet Set,
    Definition Asset,
    IReadOnlyDictionary<string, int> Params,
    IReadOnlyList<EquippedAttachment>? Attachments = null,
    IReadOnlyDictionary<string, string>? Palette = null,
    IReadOnlyDictionary<string, SheetAnimationClip>? AnimationOverrides = null,
    float CombatScale = 1f);
