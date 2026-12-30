using System.Numerics;
using Rusty.Engine;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;

namespace RustyTales.Presentation.Scene;

/// <summary>
/// Presents placed static and cutaway <c>area.cube_objects[]</c> buildings and multi-part /
/// multi-tile <c>.cubeobject</c> structures over terrain heightfields, place_mesh, continuous,
/// and tilemap areas (#13251). Shares <see cref="CubeObjectSurfaceCache"/> for zero-duplication
/// GPU material/presentation batching, supports <c>area.roofs[]</c> cutaway hiding/showing
/// (<c>roof</c>, <c>upper_story</c>, <c>front_wall</c>, <c>front_wall_stub</c>), automatic
/// terrain-anchored foundation skirts, and sector-ring streaming when a <see cref="SectorManifest"/>
/// is configured on the area.
/// </summary>
public sealed class CubeObjectStructureOverlay(CubeObjectSurfaceCache cubeObjects) : IDisposable
{
    private sealed class LivePart(
        string structureId,
        string partId,
        string signature,
        ResolvedCubeStructurePart spec,
        CubeObjectFigure figure)
    {
        public string StructureId { get; } = structureId;

        public string PartId { get; } = partId;

        public string Signature { get; } = signature;

        public ResolvedCubeStructurePart Spec { get; set; } = spec;

        public CubeObjectFigure Figure { get; } = figure;
    }

    private readonly Dictionary<(string StructureId, string PartId), LivePart> _live = [];
    private readonly List<IDisposable> _retired = [];
    private readonly HashSet<(int Sx, int Sy)> _residentSectors = [];
    private string? _areaKey;

    public int ActiveStructureCount => _live.Values.Select(p => p.StructureId).Distinct(StringComparer.Ordinal).Count();

    public int ActivePartCount => _live.Count;

    public int VisiblePartCount => _live.Values.Count(p => p.Figure.Visible);

    public int HiddenPartCount => _live.Values.Count(p => !p.Figure.Visible);

    public int ActiveBodyCount => _live.Values.Sum(p => p.Figure.BodyCount);

    public int SkirtBodyCount => _live.Values.Sum(p => p.Figure.SkirtBodyCount);

    public int ResidentSectorCount => _residentSectors.Count;

    public bool? IsPartVisible(string structureId, string partId) =>
        _live.TryGetValue((structureId, partId), out LivePart? p) ? p.Figure.Visible : null;

    public (Vector3 Origin, double CubeCellSize, int BodyCount, int SkirtBodyCount, bool Visible)? InspectPart(string structureId, string partId) =>
        _live.TryGetValue((structureId, partId), out LivePart? p)
            ? (p.Spec.WorldOriginEngine, p.Figure.CellSize, p.Figure.BodyCount, p.Figure.SkirtBodyCount, p.Figure.Visible)
            : null;

    public void Sync(
        RuleSet rules,
        ModuleSet set,
        CampaignRunner runner,
        Definition area,
        bool dark,
        (float X, float Y)? focus = null)
    {
        if (!CubeObjectStructures.HasStructures(area))
        {
            Clear();
            return;
        }

        string areaKey = AreaBuildKey.AreaIdentity(set, runner, area);
        if (areaKey != _areaKey)
        {
            Clear();
            _areaKey = areaKey;
        }

        AreaTerrain? terrain = area.Json.TryGetProperty("terrain", out _)
            ? AreaTerrain.Of(rules, runner, area)
            : null;
        IReadOnlyList<ResolvedCubeStructure> resolved = CubeObjectStructures.Resolve(area, rules, runner, terrain);
        if (resolved.Count == 0)
        {
            EvictMissing([]);
            return;
        }

        SectorManifest? manifest = PlaceMeshSectors.ManifestOf(rules, area);
        bool useSectors = manifest is not null && focus is not null;
        if (useSectors)
        {
            UpdateResidentSectors(manifest!, focus!.Value.X, focus.Value.Y, resolved);
        }

        (HashSet<string>? activeRoofs, double cameraYaw, double? partyPoseZ, double areaCellSize) = ResolveCutawayContext(runner, area);
        double storyHeightCells = 3.0 / Math.Max(0.001, areaCellSize);
        double storyToleranceCells = 0.25 / Math.Max(0.001, areaCellSize);
        HashSet<(string StructureId, string PartId)> present = [];

        foreach (ResolvedCubeStructure structure in resolved)
        {
            if (useSectors)
            {
                (int sx, int sy) = manifest!.SectorOf(structure.AnchorPosTales.X, structure.AnchorPosTales.Y);
                if (!_residentSectors.Contains((sx, sy)))
                {
                    continue;
                }
            }

            // Compute party story relative to this structure's own stable base datum (AnchorPosTales.Z)
            // rather than raycasting down from above (which hits an occupied solid upper-story floor slab).
            int partyStory = partyPoseZ is double pz
                ? Math.Max(0, (int)Math.Floor((pz - structure.AnchorPosTales.Z + storyToleranceCells) / storyHeightCells))
                : 0;

            foreach (ResolvedCubeStructurePart part in structure.Parts)
            {
                (string StructureId, string PartId) key = (structure.Id, part.PartId);
                present.Add(key);

                string sig = BuildSignature(part);
                if (!_live.TryGetValue(key, out LivePart? current) || current.Signature != sig)
                {
                    if (current is not null)
                    {
                        current.Figure.Retire(_retired);
                        _live.Remove(key);
                    }

                    CubeObjectFigure? fig = cubeObjects.CreateFigure(
                        rules,
                        set,
                        area,
                        part.Asset,
                        part.SurfaceSet,
                        part.Materials,
                        part.TotalScale,
                        part.ExtraSkirtRows,
                        part.SkirtSurface);
                    if (fig is null)
                    {
                        continue;
                    }

                    fig.Place(new FigurePose(part.WorldOriginEngine, 0f, true, 1f, Orientation: part.WorldRotation));
                    current = new LivePart(structure.Id, part.PartId, sig, part, fig);
                    _live[key] = current;
                }
                else
                {
                    current.Spec = part;
                }

                bool hidden = dark || CubeObjectStructures.IsPartHidden(part, activeRoofs, cameraYaw, partyStory);
                current.Figure.SetVisible(!hidden);
            }
        }

        EvictMissing(present);
    }

    public void Clear()
    {
        foreach (LivePart part in _live.Values)
        {
            part.Figure.Retire(_retired);
        }

        _live.Clear();
        _residentSectors.Clear();
        _areaKey = null;
    }

    public void ReleaseRetired() => AreaMaterials.Release(_retired);

    public void Dispose()
    {
        Clear();
        ReleaseRetired();
    }

    private void UpdateResidentSectors(
        SectorManifest manifest,
        float focusX,
        float focusY,
        IReadOnlyList<ResolvedCubeStructure> structures)
    {
        (int focusSx, int focusSy) = manifest.SectorOf(focusX, focusY);

        List<(int Sx, int Sy)> toEvict = [];
        foreach ((int sx, int sy) in _residentSectors)
        {
            if (SectorManifest.RingDistance(sx, sy, focusSx, focusSy) > manifest.HysteresisRadius)
            {
                toEvict.Add((sx, sy));
            }
        }

        foreach ((int Sx, int Sy) key in toEvict)
        {
            _residentSectors.Remove(key);
        }

        foreach (ResolvedCubeStructure structure in structures)
        {
            (int sx, int sy) = manifest.SectorOf(structure.AnchorPosTales.X, structure.AnchorPosTales.Y);
            if (SectorManifest.RingDistance(sx, sy, focusSx, focusSy) <= manifest.ActiveRadius)
            {
                _residentSectors.Add((sx, sy));
            }
        }
    }

    private static (HashSet<string>? ActiveRoofs, double CameraYaw, double? PartyPoseZ, double AreaCellSize) ResolveCutawayContext(
        CampaignRunner runner,
        Definition area)
    {
        IReadOnlyList<string> roofIds = runner.Grid.ActiveCutawayRoofs(area);
        HashSet<string>? activeRoofs = roofIds.Count > 0 ? new HashSet<string>(roofIds, StringComparer.Ordinal) : null;
        WorldCameraSpec cam = WorldCameraDomain.ResolveFor(runner);
        double? partyPoseZ = ContinuousWorldDomain.Find(runner.State.Domains) is { Active: true } pose && pose.Area == area
            ? pose.Z
            : null;
        double areaCellSize = CubeObjectStructures.AreaCellSizeOf(area);

        return (activeRoofs, cam.Yaw, partyPoseZ, areaCellSize);
    }

    private void EvictMissing(HashSet<(string StructureId, string PartId)> present)
    {
        List<(string StructureId, string PartId)> stale = _live.Keys.Where(k => !present.Contains(k)).ToList();
        foreach ((string StructureId, string PartId) key in stale)
        {
            _live[key].Figure.Retire(_retired);
            _live.Remove(key);
        }
    }

    private static string BuildSignature(ResolvedCubeStructurePart part)
    {
        string matsKey = part.Materials is { Count: > 0 }
            ? string.Join(',', part.Materials.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={kv.Value}"))
            : "";
        return $"{part.Asset.QualifiedId}|{part.SurfaceSet?.QualifiedId}|{matsKey}|{part.WorldOriginEngine.X:F4},{part.WorldOriginEngine.Y:F4},{part.WorldOriginEngine.Z:F4}|{part.TotalYawDegrees:F3}|{part.TotalScale:F4}|{part.ExtraSkirtRows}|{part.SkirtSurface}";
    }
}
