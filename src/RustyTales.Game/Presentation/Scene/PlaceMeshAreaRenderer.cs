using System.Numerics;
using Rusty.Engine;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;

namespace RustyTales.Presentation.Scene;

/// <summary>
/// Reusable multi-part 3D place-mesh presenter shared by <see cref="PlaceMeshAreaRenderer"/>
/// (indoor dungeons &amp; interiors) and <see cref="TerrainAreaRenderer"/> (outdoor heightfields
/// composed with placed buildings, bridges, docks, doors, and switches).
/// </summary>
public sealed class PlaceMeshOverlay : IDisposable
{
    private static readonly Transform Identity = new(Vector3.Zero, Quaternion.Identity, Vector3.One);

    private readonly IEngineContext _engine;
    private readonly SceneArt _art;
    private readonly SceneEye _eye;
    private readonly IdBlock _partIds;
    private readonly List<IDisposable> _retired = [];
    private string? _areaKey;
    private CompiledPlaceMesh? _compiled;
    private SectorManifest? _sectorManifest;
    private readonly List<Material> _materials = [];
    private readonly List<DrawnPart> _parts = [];
    private readonly Dictionary<(int Sx, int Sy), LoadedSector> _sectors = [];
    private ulong _nextSectorObjectOffset;

    public PlaceMeshOverlay(SceneServices services)
    {
        _engine = services.Engine;
        _art = services.Art;
        _eye = services.Eye;
        _partIds = services.Ids.Objects.Reserve(16_384);
    }

    public int DrawnPartCount => _parts.Count + _sectors.Values.Sum(s => s.Parts.Count);

    public int VisiblePartCount => _parts.Count(p => !p.Hidden) + _sectors.Values.Sum(s => s.Parts.Count(p => !p.Hidden));

    public int MaterialCount => _materials.Count;

    public int ResidentSectorCount => _sectors.Count;

    public int TotalSectorCount => _sectorManifest?.Sectors.Count ?? 0;

    public void Show(AreaScene scene, SceneFacts facts)
    {
        GameAreaContext ctx = scene.Game();
        if (!PlaceMeshDomain.HasPlaceMesh(ctx.Area))
        {
            Leave();
            return;
        }

        string areaKey = AreaBuildKey.AreaIdentity(ctx.Set, ctx.Runner, ctx.Area);
        if (areaKey != _areaKey)
        {
            Leave();
            _areaKey = areaKey;
            Open(ctx);
        }

        if (_compiled is null)
        {
            return;
        }

        PlaceMeshAreaState? areaState = PlaceMeshDomain.Find(ctx.Runner.State.Domains)?.FindArea(ctx.Area.QualifiedId);
        (HashSet<string>? activeRoofs, double cameraYaw, int partyStory) = ResolveCutawayContext(ctx);

        if (_sectorManifest is SectorManifest manifest)
        {
            UpdateSectorRing(ctx, manifest, areaState, activeRoofs, cameraYaw, partyStory);
            foreach (LoadedSector sector in _sectors.Values)
            {
                SyncPartList(_compiled, sector.Parts, areaState, activeRoofs, cameraYaw, partyStory);
                foreach (DrawnPart part in sector.Parts)
                {
                    facts.Appearances.Add(new AppearanceFact(part.ObjectId, false, 0, Identity, part.Appearance, Visible: !part.Hidden, RenderLayer.Scene));
                }
            }
        }

        SyncPartList(_compiled, _parts, areaState, activeRoofs, cameraYaw, partyStory);
        for (int i = 0; i < _parts.Count; i++)
        {
            DrawnPart part = _parts[i];
            facts.Appearances.Add(new AppearanceFact(part.ObjectId, false, 0, Identity, part.Appearance, Visible: !part.Hidden, RenderLayer.Scene));
        }
    }

    public void Leave()
    {
        foreach (DrawnPart part in _parts)
        {
            _retired.Add(part.Appearance);
            _retired.Add(part.Mesh);
        }

        _parts.Clear();
        foreach (LoadedSector sector in _sectors.Values)
        {
            RetireSector(sector);
        }

        _sectors.Clear();
        foreach (Material mat in _materials)
        {
            _retired.Add(mat);
        }

        _materials.Clear();
        _compiled = null;
        _sectorManifest = null;
        _areaKey = null;
        _nextSectorObjectOffset = 0;
    }

    public void ReleaseRetired() => AreaMaterials.Release(_retired);

    public void Dispose()
    {
        Leave();
        ReleaseRetired();
    }

    private void Open(GameAreaContext ctx)
    {
        CompiledPlaceMesh mesh = PlaceMeshDomain.MeshOf(ctx.Runner, ctx.Area);
        _compiled = mesh;
        _sectorManifest = PlaceMeshSectors.ManifestOf(ctx.Rules, ctx.Area);

        foreach (PlaceMeshMaterialDef matDef in mesh.Materials)
        {
            _materials.Add(BuildMaterial(ctx, matDef));
        }

        // When a sector manifest is configured for place_mesh streaming, sector .prmesh slices
        // supersede any monolithic root mesh so geometry is loaded on demand around the focus ring.
        bool streamFromSectors = _sectorManifest is not null
            && ctx.Area.Json.TryGetProperty("place_mesh", out System.Text.Json.JsonElement pmEl)
            && pmEl.TryGetProperty("sectors_manifest", out _);
        if (streamFromSectors)
        {
            return;
        }

        PlaceMeshAreaState? areaState = PlaceMeshDomain.Find(ctx.Runner.State.Domains)?.FindArea(ctx.Area.QualifiedId);
        (HashSet<string>? activeRoofs, double cameraYaw, int partyStory) = ResolveCutawayContext(ctx);
        for (int i = 0; i < mesh.Parts.Count; i++)
        {
            CompiledPlaceMeshPart part = mesh.Parts[i];
            double offset = mesh.DoorOffsetFactor(part, areaState);
            bool hidden = mesh.IsPartHidden(part, areaState, activeRoofs, cameraYaw, partyStory);
            int? matOverride = mesh.SwitchMaterialOverride(part, areaState);
            _parts.Add(BuildPart(part, offset, hidden, matOverride, _partIds[(ulong)i]));
        }
    }

    private void UpdateSectorRing(
        GameAreaContext ctx,
        SectorManifest manifest,
        PlaceMeshAreaState? areaState,
        IReadOnlySet<string>? activeRoofs,
        double cameraYaw,
        int partyStory)
    {
        if (_compiled is null)
        {
            return;
        }

        (int focusSx, int focusSy) = ResolveFocusSector(ctx, manifest);

        // 1. Evict any resident sectors outside the hysteresis ring to prevent boundary thrashing.
        List<(int Sx, int Sy)> toEvict = [];
        foreach ((int sx, int sy) in _sectors.Keys)
        {
            if (SectorManifest.RingDistance(sx, sy, focusSx, focusSy) > manifest.HysteresisRadius)
            {
                toEvict.Add((sx, sy));
            }
        }

        foreach ((int sx, int sy) key in toEvict)
        {
            RetireSector(_sectors[key]);
            _sectors.Remove(key);
        }

        // 2. Load any manifest sectors inside the active ring that are not yet resident.
        ModuleSource? loadTimeSource = ctx.Set.LoadOrder.FirstOrDefault(m => m.Manifest.Id == ctx.Area.Module)?.Manifest.Source
            ?? (ctx.Rules.ModuleRules.ModuleSources.TryGetValue(ctx.Area.Module, out ModuleSource? fallbackSrc) ? fallbackSrc : null);
        ModuleSource? source = ReaderModuleSource.Wrap(_art.Library, loadTimeSource);
        if (source is null)
        {
            return;
        }

        foreach (SectorEntry entry in manifest.InActiveRing(focusSx, focusSy))
        {
            (int Sx, int Sy) key = (entry.Sx, entry.Sy);
            if (_sectors.ContainsKey(key))
            {
                continue;
            }

            IReadOnlyList<CompiledPlaceMeshPart> sectorParts = PlaceMeshSectors.LoadSectorParts(_compiled, source, ctx.Area, entry);
            List<DrawnPart> drawnParts = new(sectorParts.Count);
            foreach (CompiledPlaceMeshPart part in sectorParts)
            {
                double offset = _compiled.DoorOffsetFactor(part, areaState);
                bool hidden = _compiled.IsPartHidden(part, areaState, activeRoofs, cameraYaw, partyStory);
                int? matOverride = _compiled.SwitchMaterialOverride(part, areaState);
                ulong objectId = AllocateSectorObjectId();
                drawnParts.Add(BuildPart(part, offset, hidden, matOverride, objectId));
            }

            _sectors[key] = new LoadedSector(entry, drawnParts);
        }
    }

    private (int Sx, int Sy) ResolveFocusSector(GameAreaContext ctx, SectorManifest manifest)
    {
        if (ContinuousWorldDomain.ActivePose(ctx.Runner.State) is WorldPose pose)
        {
            return manifest.SectorOf(pose.Point.X, pose.Point.Y);
        }

        Vector3 eye = _eye.Position;
        if (!float.IsNaN(eye.X) && !float.IsNaN(eye.Z) && (eye.X != 0f || eye.Z != 0f))
        {
            return manifest.SectorOf(eye.X, eye.Z);
        }

        return manifest.SectorOf(ctx.Runner.State.X + 0.5, ctx.Runner.State.Y + 0.5);
    }

    private ulong AllocateSectorObjectId()
    {
        // Reserve the upper 12,288 IDs of _partIds for streamed sector parts, cycling cleanly.
        const ulong BaseOffset = 4096;
        const ulong PoolSize = 12_288;
        ulong id = _partIds[BaseOffset + (_nextSectorObjectOffset % PoolSize)];
        _nextSectorObjectOffset++;
        return id;
    }

    private void RetireSector(LoadedSector sector)
    {
        foreach (DrawnPart part in sector.Parts)
        {
            _retired.Add(part.Appearance);
            _retired.Add(part.Mesh);
        }

        sector.Parts.Clear();
    }

    private static (HashSet<string>? ActiveRoofs, double CameraYaw, int PartyStory) ResolveCutawayContext(GameAreaContext ctx)
    {
        IReadOnlyList<string> roofIds = ctx.Runner.Grid.ActiveCutawayRoofs(ctx.Area);
        HashSet<string>? activeRoofs = roofIds.Count > 0 ? new HashSet<string>(roofIds, StringComparer.Ordinal) : null;
        WorldCameraSpec cam = WorldCameraDomain.ResolveFor(ctx.Runner);
        int partyStory = 0;
        if (ContinuousWorldDomain.Find(ctx.Runner.State.Domains) is { Active: true } pose && pose.Area == ctx.Area)
        {
            double groundZ = ctx.Runner.Grid.GroundAt(ctx.Area, pose.X, pose.Y);
            partyStory = Math.Max(0, (int)Math.Floor((pose.Z - groundZ + 0.25) / 3.0));
        }

        return (activeRoofs, cam.Yaw, partyStory);
    }

    private void SyncPartList(
        CompiledPlaceMesh mesh,
        List<DrawnPart> parts,
        PlaceMeshAreaState? areaState,
        IReadOnlySet<string>? activeRoofs,
        double cameraYaw,
        int partyStory)
    {
        for (int i = 0; i < parts.Count; i++)
        {
            DrawnPart drawn = parts[i];
            CompiledPlaceMeshPart part = drawn.Part;
            if (part.DoorId is null && part.SwitchId is null && part.CutawayRoofId is null)
            {
                continue;
            }

            double nextOffset = mesh.DoorOffsetFactor(part, areaState);
            bool nextHidden = mesh.IsPartHidden(part, areaState, activeRoofs, cameraYaw, partyStory);
            int? nextMat = mesh.SwitchMaterialOverride(part, areaState);

            bool geomChanged = Math.Abs(nextOffset - drawn.OffsetFactor) > 1e-5 || nextMat != drawn.MaterialOverride;
            if (!geomChanged)
            {
                if (nextHidden != drawn.Hidden)
                {
                    parts[i] = drawn with { Hidden = nextHidden };
                }

                continue;
            }

            DrawnPart replaced = BuildPart(part, nextOffset, nextHidden, nextMat, drawn.ObjectId);
            _retired.Add(drawn.Appearance);
            _retired.Add(drawn.Mesh);
            parts[i] = replaced;
        }
    }

    private Material BuildMaterial(GameAreaContext ctx, PlaceMeshMaterialDef def)
    {
        RenderResource? texture = null;
        if (def.TexturePath is not null)
        {
            Definition asset = ctx.Rules.Reference(ctx.Area, def.TexturePath);
            texture = _art.RepeatingTextureFor(ctx.Set, asset);
        }

        Color baseColor = new(1f, 1f, 1f, 1f);
        if (!string.IsNullOrEmpty(def.Color) && AreaMaterials.TryParseHexColor(def.Color, out Vector3 parsedColor))
        {
            baseColor = new Color(parsedColor.X, parsedColor.Y, parsedColor.Z, 1f);
        }
        else if (texture is null)
        {
            baseColor = new Color(0.55f, 0.55f, 0.55f, 1f);
        }

        Vector3 emissionColor = Vector3.Zero;
        float emissionIntensity = 0f;
        RenderResourceReference emissionMap = default;
        if (def.Emissive)
        {
            emissionColor = !string.IsNullOrEmpty(def.EmissiveColor) && AreaMaterials.TryParseHexColor(def.EmissiveColor, out Vector3 parsedEm)
                ? parsedEm
                : Vector3.One;
            emissionIntensity = def.EmissiveIntensity > 0f ? def.EmissiveIntensity : 1f;
        }
        else if (def.AmbientLift > 0f)
        {
            emissionColor = new Vector3(baseColor.R, baseColor.G, baseColor.B);
            emissionIntensity = def.AmbientLift;
            emissionMap = texture is null ? default : new RenderResourceReference(texture);
        }

        MaterialAlphaMode alphaMode = def.AlphaMode.ToLowerInvariant() switch
        {
            "cutout" or "mask" => MaterialAlphaMode.Mask,
            "blend" => MaterialAlphaMode.Blend,
            _ => MaterialAlphaMode.Opaque,
        };

        float alphaCutoff = Math.Clamp(def.AlphaCutoff, 0f, 1f);
        MaterialShader shader = def.GrazingFadeHigh > 0f
            ? new MaterialShader(_art.FoliageCardsShader, new Vector4(def.GrazingFadeLow, def.GrazingFadeHigh, def.GrazingTexels, alphaCutoff))
            : default;

        return _engine.Graphics.CreateMaterial(new MaterialRequest(
            baseColor,
            texture is null ? default : new RenderResourceReference(texture),
            Math.Clamp(def.Roughness, 0f, 1f),
            new Color(1f, 1f, 1f, 1f),
            emissionColor,
            emissionIntensity,
            def.DoubleSided,
            alphaMode,
            alphaCutoff) with
        {
            EmissionMap = emissionMap,
            Shader = shader,
        });
    }

    private DrawnPart BuildPart(CompiledPlaceMeshPart part, double offsetFactor, bool hidden, int? materialOverride, ulong objectId)
    {
        Vector3[] positions = part.DisplacedPositions(offsetFactor);
        int matLimit = Math.Max(0, _materials.Count - 1);

        MeshGroup[] groups = new MeshGroup[part.Groups.Count];
        HashSet<int> usedMats = [];
        for (int i = 0; i < part.Groups.Count; i++)
        {
            CompiledPlaceMeshGroup g = part.Groups[i];
            int matIdx = Math.Clamp(materialOverride ?? g.MaterialIndex, 0, matLimit);
            groups[i] = new MeshGroup((uint)matIdx, g.Start, g.Count);
            usedMats.Add(matIdx);
        }

        MeshMaterialBinding[] bindings = usedMats
            .OrderBy(idx => idx)
            .Select(idx => new MeshMaterialBinding((uint)idx, _materials[idx]))
            .ToArray();

        MeshResource resource = _engine.Graphics.CreateMeshResource(new MeshResourceCreateRequest(
            positions,
            part.Normals,
            part.Uvs,
            part.Indices,
            groups,
            bindings));
        try
        {
            Appearance appearance = _engine.Graphics.CreateMeshAppearance(resource);
            return new DrawnPart(part, offsetFactor, hidden, materialOverride, resource, appearance, objectId);
        }
        catch
        {
            resource.Dispose();
            throw;
        }
    }

    private sealed record DrawnPart(
        CompiledPlaceMeshPart Part,
        double OffsetFactor,
        bool Hidden,
        int? MaterialOverride,
        MeshResource Mesh,
        Appearance Appearance,
        ulong ObjectId);

    private sealed record LoadedSector(
        SectorEntry Entry,
        List<DrawnPart> Parts);
}

/// <summary>
/// Built-in <c>place_mesh</c> area renderer: draws multi-part 3D indoor dungeons/interiors
/// (and optionally composes a <see cref="TerrainAreaRenderer"/> heightfield underneath when
/// <c>area.terrain</c> is also present).
/// </summary>
public sealed class PlaceMeshAreaRenderer : IAreaRenderer
{
    private readonly SceneServices _services;
    private readonly PlaceMeshOverlay _overlay;
    private TerrainAreaRenderer? _terrain;

    public PlaceMeshAreaRenderer(SceneServices services)
    {
        _services = services;
        _overlay = new PlaceMeshOverlay(services);
    }

    public string Kind => PlaceMeshDomain.Kind;

    public PlaceMeshOverlay Overlay => _overlay;

    public TerrainAreaRenderer? Terrain => _terrain;

    public AreaLayout Show(AreaScene scene, SceneFacts facts)
    {
        AreaLayout? terrainLayout = null;
        if (scene.Area.Json.TryGetProperty("terrain", out _))
        {
            _terrain ??= new TerrainAreaRenderer(_services, composePlaceMesh: false);
            terrainLayout = _terrain.Show(scene, facts);
        }
        else if (_terrain is not null)
        {
            _terrain.Leave();
        }

        _overlay.Show(scene, facts);

        if (terrainLayout is AreaLayout tl)
        {
            return tl;
        }

        GameAreaContext ctx = scene.Game();
        CompiledPlaceMesh mesh = PlaceMeshDomain.MeshOf(ctx.Runner, ctx.Area);
        int width = Math.Max(1, (int)Math.Ceiling(mesh.BoundsMax.X - mesh.BoundsMin.X));
        int height = Math.Max(1, (int)Math.Ceiling(mesh.BoundsMax.Y - mesh.BoundsMin.Y));
        return new AreaLayout(1f, (float)mesh.EyeHeight, width, height, null, SmoothGround: true);
    }

    public bool Tick(PlaybackFrames frames) => _terrain?.Tick(frames) == true;

    public void Leave()
    {
        _overlay.Leave();
        _terrain?.Leave();
    }

    public void ReleaseRetired()
    {
        _overlay.ReleaseRetired();
        _terrain?.ReleaseRetired();
    }

    public void Dispose()
    {
        _overlay.Dispose();
        _terrain?.Dispose();
        _terrain = null;
    }
}
