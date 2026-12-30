using RustyTales.Core.Domains;
using System.Numerics;
using System.Text.Json;
using Rusty.Engine;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Modules;
using RustyTales.Presentation.Scene;

namespace RustyTales.Presentation;

/// <summary>
/// Realizes reusable, multi-state <c>prefab</c> world props in <c>SceneView</c>
/// across both first-person 3D and 2D overhead areas: base/state visuals (figure sprites
/// or static <c>.glb</c> meshes), attached looping <c>fx</c> emitters/sprites/lights/decals,
/// and per-state flickering dynamic point lights, live-reacting to campaign/area variable changes.
/// </summary>
public sealed class PrefabRenderer : IDisposable
{
    /// <summary>The floor's height under a cell of the area showing, for areas whose floors rise and fall.</summary>
    private Func<int, int, float>? _floor;
    /// <summary>Continuous ground height sampler (in cells) for smooth heightfield Z-snapping at off-center prefab offsets.</summary>
    private Func<float, float, float>? _groundAt;
    private readonly IEngineContext _engine;
    private readonly IModuleReader _library;
    private readonly EnvironmentalFx _fxHost;
    private readonly Func<RuleSet, ModuleSet, Definition, SpriteArt?> _spriteArtFor;
    private readonly Func<ModuleSet, Definition, RenderResource?> _textureFor;
    private readonly Func<ModuleSet, Definition, RenderResource?> _repeatingTextureFor;
    private readonly Func<ModuleSet, Definition, RenderResource?> _linearRepeatingTextureFor;
    private readonly Func<RenderResource>? _foliageCardsShaderFor;
    private readonly CubeObjectSurfaceCache? _cubeObjects;
    private RenderResource? _ownedFoliageCardsShader;

    private readonly Dictionary<int, LivePrefab> _live = [];
    private readonly List<(ulong ObjectId, Transform From, Transform To, double Duration, string Easing)> _pendingTweens = [];
    private readonly List<IDisposable> _retired = [];
    private readonly HashSet<(int Sx, int Sy)> _residentSectors = [];
    private readonly Dictionary<(int Sx, int Sy), List<int>> _inlineBuckets = [];
    private readonly Dictionary<(int Sx, int Sy), IReadOnlyList<SectorCellPrefab>> _sectorCellCache = [];
    private bool _inlineBucketsBuilt;
    private bool _hasInlinePrefabs;
    private string? _areaKey;
    private double _elapsedSeconds;
    private ulong _nextObjectOffset;
    private ulong _nextEmitterOffset;
    private ulong _nextLightOffset;
    private ulong _nextDecalOffset;

    private readonly IdBlock _objectIds;
    private readonly IdBlock _emitterIds;
    private readonly IdBlock _lightIds;
    private readonly IdBlock _decalIds;
    private readonly FxIds _fxIds;

    public PrefabRenderer(
        IEngineContext engine,
        SceneIds ids,
        IModuleReader library,
        EnvironmentalFx fxHost,
        Func<RuleSet, ModuleSet, Definition, SpriteArt?> spriteArtFor,
        Func<ModuleSet, Definition, RenderResource?> textureFor,
        Func<ModuleSet, Definition, RenderResource?>? repeatingTextureFor = null,
        Func<ModuleSet, Definition, RenderResource?>? linearRepeatingTextureFor = null,
        Func<RenderResource>? foliageCardsShaderFor = null,
        CubeObjectSurfaceCache? cubeObjects = null)
    {
        _engine = engine;
        // Prefab visuals and their fx go round these rings as states change.
        _objectIds = ids.Objects.Reserve(5_000);
        _emitterIds = ids.Emitters.Reserve(5_000);
        _lightIds = ids.Lights.Reserve(400);
        _decalIds = ids.Decals.Reserve(400);
        _fxIds = new FxIds(AllocObjectId, AllocEmitterId, AllocLightId, AllocDecalId);
        _library = library;
        _fxHost = fxHost;
        _spriteArtFor = spriteArtFor;
        _textureFor = textureFor;
        _repeatingTextureFor = repeatingTextureFor ?? textureFor;
        _linearRepeatingTextureFor = linearRepeatingTextureFor ?? repeatingTextureFor ?? textureFor;
        _foliageCardsShaderFor = foliageCardsShaderFor;
        _cubeObjects = cubeObjects;
    }

    public int ActiveInstanceCount => _live.Count;

    public int ActiveCubeObjectCount => _live.Values.Count(p => p.HasCubeVisual);

    public int VisibleCubeObjectCount => _live.Values.Count(p => p.HasCubeVisual && p.Visible);

    public int ResidentSectorCount => _residentSectors.Count;

    public string? ActiveStateForCell(int cellIndex) =>
        _live.TryGetValue(cellIndex, out LivePrefab? p) ? p.StateId : null;

    internal (Vector3 Position, double CubeCellSize, bool Visible)? CubeObjectForCell(int cellIndex) =>
        _live.TryGetValue(cellIndex, out LivePrefab? p) && p.HasCubeVisual
            ? (p.CurrentVisualTransform.Translation, p.CubeCellSize, p.Visible)
            : null;

    public int ActiveLightCount => _live.Values.Sum(p => p.Visible ? p.Fx.Sum(fx => fx.Lights.Count) : 0);

    public int ActiveEmitterCount => _live.Values.Sum(p => p.Visible ? p.Fx.Sum(fx => fx.Emitters.Count) : 0);

    /// <summary>Starts any Engine <see cref="ITweenService"/> animations queued by <c>tween_object</c> for cell prefabs.</summary>
    public void StartTweens()
    {
        if (_pendingTweens.Count == 0)
        {
            return;
        }

        foreach ((ulong objectId, Transform from, Transform to, double duration, string easing) in _pendingTweens)
        {
            SceneTweens.StartTransformTween(_engine, objectId, from, to, duration, easing);
        }

        _pendingTweens.Clear();
    }

    /// <summary>Evaluates every cell prefab in <paramref name="area"/> and emits its active state's appearance facts.</summary>
    public void Sync(
        RuleSet rules,
        ModuleSet set,
        CampaignRunner runner,
        Definition area,
        bool dark,
        AreaLighting lighting,
        bool overhead,
        List<AppearanceFact> facts,
        Func<int, int, float>? floor = null,
        (float X, float Y)? focus = null,
        Func<float, float, float>? groundAt = null)
    {
        _floor = floor;
        _groundAt = groundAt;
        string areaId = area.QualifiedId;
        if (_areaKey != areaId)
        {
            Clear();
            _areaKey = areaId;
        }

        SectorManifest? manifest = PlaceMeshSectors.ManifestOf(rules, area);
        if (manifest is not null && focus is (float fx, float fy))
        {
            SyncSectored(rules, set, runner, area, manifest, fx, fy, dark, lighting, overhead, facts);
            return;
        }

        if (!area.Json.TryGetProperty("cells", out JsonElement cells))
        {
            return;
        }

        HashSet<int> present = [];
        int count = cells.GetArrayLength();
        for (int cellIndex = 0; cellIndex < count; cellIndex++)
        {
            ResolvedCellPrefab? resolved = runner.Prefabs.ResolveCellPrefab(area, cellIndex);
            if (resolved is null)
            {
                continue;
            }

            present.Add(cellIndex);
            SyncOne(rules, set, runner, area, resolved, cellIndex, dark, lighting, overhead, facts);
        }

        EvictMissing(present);
    }

    private void SyncSectored(
        RuleSet rules,
        ModuleSet set,
        CampaignRunner runner,
        Definition area,
        SectorManifest manifest,
        float focusX,
        float focusY,
        bool dark,
        AreaLighting lighting,
        bool overhead,
        List<AppearanceFact> facts)
    {
        if (!_inlineBucketsBuilt)
        {
            _inlineBucketsBuilt = true;
            _hasInlinePrefabs = false;
            if (area.Json.TryGetProperty("cells", out JsonElement cells))
            {
                int count = cells.GetArrayLength();
                for (int i = 0; i < count; i++)
                {
                    JsonElement cell = cells[i];
                    if (!cell.TryGetProperty("prefab", out _) || !cell.TryGetProperty("at", out JsonElement atEl) || atEl.GetArrayLength() < 2)
                    {
                        continue;
                    }

                    _hasInlinePrefabs = true;
                    (int sx, int sy) = manifest.SectorOf(atEl[0].GetInt32() + 0.5, atEl[1].GetInt32() + 0.5);
                    if (!_inlineBuckets.TryGetValue((sx, sy), out List<int>? bucket))
                    {
                        bucket = [];
                        _inlineBuckets[(sx, sy)] = bucket;
                    }

                    bucket.Add(i);
                }
            }
        }

        (int focusSx, int focusSy) = manifest.SectorOf(focusX, focusY);

        // Evict sectors outside hysteresis radius.
        List<(int Sx, int Sy)> toEvict = [];
        foreach ((int sx, int sy) in _residentSectors)
        {
            if (SectorManifest.RingDistance(sx, sy, focusSx, focusSy) > manifest.HysteresisRadius)
            {
                toEvict.Add((sx, sy));
            }
        }

        foreach ((int sx, int sy) key in toEvict)
        {
            _residentSectors.Remove(key);
            _sectorCellCache.Remove(key);
        }

        // Admit sectors inside active radius.
        for (int dy = -manifest.ActiveRadius; dy <= manifest.ActiveRadius; dy++)
        {
            for (int dx = -manifest.ActiveRadius; dx <= manifest.ActiveRadius; dx++)
            {
                (int Sx, int Sy) key = (focusSx + dx, focusSy + dy);
                if (_hasInlinePrefabs)
                {
                    if (_inlineBuckets.ContainsKey(key))
                    {
                        _residentSectors.Add(key);
                    }
                }
                else if (manifest.Find(key.Sx, key.Sy) is SectorEntry entry && !string.IsNullOrWhiteSpace(entry.Cells))
                {
                    _residentSectors.Add(key);
                }
            }
        }

        HashSet<int> present = [];
        if (_hasInlinePrefabs)
        {
            foreach ((int sx, int sy) key in _residentSectors)
            {
                if (!_inlineBuckets.TryGetValue(key, out List<int>? indices))
                {
                    continue;
                }

                foreach (int cellIndex in indices)
                {
                    ResolvedCellPrefab? resolved = runner.Prefabs.ResolveCellPrefab(area, cellIndex);
                    if (resolved is null)
                    {
                        continue;
                    }

                    present.Add(cellIndex);
                    SyncOne(rules, set, runner, area, resolved, cellIndex, dark, lighting, overhead, facts);
                }
            }
        }
        else
        {
            ModuleSource? loadTimeSource = set.LoadOrder.FirstOrDefault(m => m.Manifest.Id == area.Module)?.Manifest.Source
                ?? (rules.ModuleRules.ModuleSources.TryGetValue(area.Module, out ModuleSource? fallbackSrc) ? fallbackSrc : null);
            ModuleSource? source = ReaderModuleSource.Wrap(_library, loadTimeSource);
            if (source is not null)
            {
                foreach ((int sx, int sy) key in _residentSectors)
                {
                    if (!_sectorCellCache.TryGetValue(key, out IReadOnlyList<SectorCellPrefab>? sectorCells))
                    {
                        SectorEntry? entry = manifest.Find(key.sx, key.sy);
                        sectorCells = entry is not null ? PlaceMeshSectors.ReadSectorCells(source, entry) : [];
                        _sectorCellCache[key] = sectorCells;
                    }

                    int sectorBase = ((key.sy & 0x3FF) << 20) | ((key.sx & 0x3FF) << 10);
                    for (int i = 0; i < sectorCells.Count; i++)
                    {
                        int syntheticKey = sectorBase | (i & 0x3FF);
                        ResolvedCellPrefab? resolved = runner.Prefabs.ResolveSectorPrefab(area, sectorCells[i], syntheticKey);
                        if (resolved is null)
                        {
                            continue;
                        }

                        present.Add(syntheticKey);
                        SyncOne(rules, set, runner, area, resolved, syntheticKey, dark, lighting, overhead, facts);
                    }
                }
            }
        }

        EvictMissing(present);
    }

    private void SyncOne(
        RuleSet rules,
        ModuleSet set,
        CampaignRunner runner,
        Definition area,
        ResolvedCellPrefab resolved,
        int instanceKey,
        bool dark,
        AreaLighting lighting,
        bool overhead,
        List<AppearanceFact> facts)
    {
        bool visible = !dark && resolved.Visible && runner.Lighting.IsCellVisible(resolved.X, resolved.Y, lighting);
        string cubeMatsKey = resolved.CubeMaterials is { Count: > 0 }
            ? string.Join(',', resolved.CubeMaterials.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={kv.Value}"))
            : "";
        string sig = $"{resolved.Prefab.QualifiedId}|{resolved.StateId}|{resolved.Sprite?.QualifiedId}|{resolved.MeshFile}|{resolved.CubeObject?.QualifiedId}|{resolved.CubeSurfaces?.QualifiedId}|{cubeMatsKey}|{resolved.Animation}|{resolved.TintHex}|{resolved.Scale:F3}|{resolved.OffsetX:F3},{resolved.OffsetY:F3},{resolved.OffsetZ:F3}|{resolved.Facing}|{overhead}";

        if (!_live.TryGetValue(instanceKey, out LivePrefab? current) || current.Signature != sig)
        {
            if (current is not null)
            {
                current.Retire(_retired);
                _live.Remove(instanceKey);
            }

            current = BuildInstance(rules, set, area, resolved, overhead, sig);
            _live[instanceKey] = current;
        }

        WorldTransformOverride? trOverride = null;
        Dictionary<string, WorldTransformOverride> transforms = runner.State.Features.ObjectTransforms;
        if (transforms.Count > 0 && _areaKey is string areaId)
        {
            transforms.TryGetValue(BoardObjects.KeyOf(areaId, $"cell:{resolved.X},{resolved.Y}"), out trOverride);
            if (trOverride is null)
            {
                transforms.TryGetValue(BoardObjects.KeyOf(areaId, resolved.Prefab.Id), out trOverride);
            }

            if (trOverride is null)
            {
                transforms.TryGetValue(BoardObjects.KeyOf(areaId, resolved.Prefab.QualifiedId), out trOverride);
            }
        }

        current.UpdateAndEmit(visible, _elapsedSeconds, facts, trOverride, _pendingTweens);
    }

    private void EvictMissing(HashSet<int> present)
    {
        List<int> removedCells = _live.Keys.Where(k => !present.Contains(k)).ToList();
        foreach (int k in removedCells)
        {
            _live[k].Retire(_retired);
            _live.Remove(k);
        }
    }

    /// <summary>Advances prefab sprite animations and flickering lights by <paramref name="seconds"/> of world time.</summary>
    public bool Tick(PlaybackFrames frames, double seconds)
    {
        _elapsedSeconds += seconds;
        bool changed = false;
        foreach (LivePrefab prefab in _live.Values)
        {
            changed |= prefab.Tick(frames, _elapsedSeconds);
        }

        return changed;
    }

    /// <summary>Clears all active prefabs when leaving exploration or changing areas.</summary>
    public void Clear()
    {
        foreach (LivePrefab prefab in _live.Values)
        {
            prefab.Retire(_retired);
        }

        _live.Clear();
        _residentSectors.Clear();
        _inlineBuckets.Clear();
        _sectorCellCache.Clear();
        _inlineBucketsBuilt = false;
        _hasInlinePrefabs = false;
        _areaKey = null;
    }

    /// <summary>Disposes retired Engine handles in reverse creation order once no published snapshot references them.</summary>
    public void ReleaseRetired()
    {
        for (int i = _retired.Count - 1; i >= 0; i--)
        {
            if (_retired[i] is SpritePlayback or SheetPlayback)
            {
                _retired[i].Dispose();
            }
        }

        for (int i = _retired.Count - 1; i >= 0; i--)
        {
            if (_retired[i] is not (SpritePlayback or SheetPlayback))
            {
                _retired[i].Dispose();
            }
        }

        _retired.Clear();
    }

    public void Dispose()
    {
        Clear();
        ReleaseRetired();
        _ownedFoliageCardsShader?.Dispose();
        _ownedFoliageCardsShader = null;
    }

    private LivePrefab BuildInstance(RuleSet rules, ModuleSet set, Definition area, ResolvedCellPrefab resolved, bool overhead, string sig)
    {
        float anchorY = resolved.Anchor switch
        {
            "wall" => 0.45f,
            "ceiling" => 0.85f,
            _ => overhead ? 0.04f : 0f,
        };
        float wx = resolved.X + 0.5f + resolved.OffsetX;
        float wz = resolved.Y + 0.5f + resolved.OffsetZ;
        float groundY = _groundAt?.Invoke(wx, wz) ?? _floor?.Invoke(resolved.X, resolved.Y) ?? 0f;
        Vector3 worldPos = new(wx, anchorY + groundY + resolved.OffsetY, wz);
        float yaw = resolved.Facing switch
        {
            "east" => -MathF.PI / 2f,
            "south" => MathF.PI,
            "west" => MathF.PI / 2f,
            _ => 0f,
        };
        Quaternion rot = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw);

        List<IDisposable> handles = [];
        List<FxInstance> fx = [];

        ulong visualObjId = 0;
        Appearance? visual = null;
        CubeObjectFigure? cubeVisual = null;
        SheetPlayback? visualPlayback = null;
        Transform visualTransform = new(worldPos, rot, new Vector3(resolved.Scale, resolved.Scale, resolved.Scale));

        if (resolved.Sprite is Definition spriteDef && _spriteArtFor(rules, set, spriteDef) is SpriteArt art)
        {
            visualObjId = AllocObjectId();
            visual = overhead ? art.CreateFigure(BillboardMode.Spherical) : art.CreateFigure();
            handles.Add(visual);
            string? animName = !string.IsNullOrEmpty(resolved.Animation) && art.Animations.Contains(resolved.Animation)
                ? resolved.Animation
                : art.DefaultAnimation;
            visualPlayback = animName is not null ? art.PlaySheet(visual, animName) : null;
            if (visualPlayback is not null)
            {
                handles.Add(visualPlayback);
            }

            Vector3 baseScale = art.Scale(art.FacesRight) * resolved.Scale;
            visualTransform = new Transform(worldPos, Quaternion.Identity, baseScale);
        }
        else if (!string.IsNullOrEmpty(resolved.MeshFile))
        {
            Color tint = resolved.TintHex is string hex ? EnvironmentalFx.ParseHexColor(hex) : new Color(1f, 1f, 1f, 1f);
            ModuleSource source = set.LoadOrder.First(loaded => loaded.Manifest.Id == resolved.Prefab.Module).Manifest.Source;
            byte[]? bytes = _library.ReadModule(source.Location, bundle => bundle.ReadBytes(resolved.MeshFile).ToArray());
            if (bytes is not null)
            {
                Func<string?, (Material Material, bool HasNormalMap)?>? materialOverride = BuildPrefabMaterialOverride(rules, set, resolved.Prefab, tint, handles);
                visual = SocketAttachments.LoadGlbStaticMesh(_engine, bytes, tint, handles, materialOverride);
                if (visual is not null)
                {
                    visualObjId = AllocObjectId();
                }
            }
        }
        else if (resolved.CubeObject is Definition cubeAsset && _cubeObjects is not null)
        {
            cubeVisual = _cubeObjects.CreateFigure(
                rules,
                set,
                area,
                cubeAsset,
                resolved.CubeSurfaces,
                resolved.CubeMaterials,
                resolved.Scale);
            if (cubeVisual is not null)
            {
                // Scale is already baked into the VoxelBody CellSize by CubeObjectSurfaceCache.CreateFigure.
                visualTransform = new Transform(worldPos, rot, Vector3.One);
            }
        }

        // State-level dynamic point light.
        if (resolved.Light is ResolvedPrefabLight pl && pl.Intensity > 0f)
        {
            FxLightLayer layer = new(
                EnvironmentalFx.ParseRgb(pl.ColorHex),
                pl.Intensity,
                pl.Range,
                new Vector3(pl.OffsetX, pl.OffsetY, pl.OffsetZ),
                pl.FlickerSpeed,
                pl.FlickerAmount,
                pl.Shadows);
            FxInstance light = new(worldPos, visible: false);
            light.Lights.Add(new FxLight(_engine, AllocLightId(), layer, worldPos, visible: false));
            fx.Add(light);
        }

        // State-level attached looping FX definitions (particles, sprites, lights, decals).
        foreach (Definition fxDef in resolved.Fx)
        {
            fx.Add(_fxHost.Builder.Build(
                FxRecipe.Of(rules, fxDef),
                rules,
                asset => _textureFor(set, asset),
                _fxIds,
                worldPos,
                visible: false,
                FxBuilder.Standing,
                spriteOrder: 20));
        }

        return new LivePrefab(
            resolved.StateId,
            sig,
            worldPos,
            visualObjId,
            visual,
            cubeVisual,
            visualPlayback,
            visualTransform,
            fx,
            handles);
    }

    private Func<string?, (Material Material, bool HasNormalMap)?>? BuildPrefabMaterialOverride(
        RuleSet rules,
        ModuleSet set,
        Definition prefab,
        Color prefabTint,
        List<IDisposable> handles)
    {
        if (!prefab.Json.TryGetProperty("materials", out JsonElement matsEl) || matsEl.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        Dictionary<string, JsonElement> byName = new(StringComparer.Ordinal);
        foreach (JsonProperty prop in matsEl.EnumerateObject())
        {
            byName[prop.Name] = prop.Value;
        }

        if (byName.Count == 0)
        {
            return null;
        }

        return matName =>
        {
            string? key = matName is not null && byName.ContainsKey(matName) ? matName
                : byName.ContainsKey("*") ? "*"
                : null;
            if (key is null)
            {
                return null;
            }

            JsonElement spec = byName[key];
            RenderResourceReference texture = default;
            if (spec.TryGetProperty("texture", out _)
                && rules.TryReference(prefab, $"$.materials.{key}.texture") is Definition texDef
                && _repeatingTextureFor(set, texDef) is RenderResource tex)
            {
                texture = tex;
            }

            RenderResourceReference normalMap = default;
            if (spec.TryGetProperty("normal", out _)
                && rules.TryReference(prefab, $"$.materials.{key}.normal") is Definition normDef
                && _linearRepeatingTextureFor(set, normDef) is RenderResource norm)
            {
                normalMap = norm;
            }

            MaterialRequest request = BuildPrefabMaterialRequest(spec, prefabTint, texture, normalMap, GetFoliageCardsShader);

            Material mat = _engine.Graphics.CreateMaterial(request);
            handles.Add(mat);
            return (mat, normalMap.Value != 0);
        };
    }

    private RenderResource GetFoliageCardsShader() =>
        _foliageCardsShaderFor is not null
            ? _foliageCardsShaderFor()
            : (_ownedFoliageCardsShader ??= _engine.Graphics.OpenResource(new RenderResourceRequest("foliage_cards.wgsl")).Handle);

    internal static MaterialRequest BuildPrefabMaterialRequest(
        JsonElement spec,
        Color prefabTint,
        RenderResourceReference texture,
        RenderResourceReference normalMap,
        Func<RenderResource>? foliageCardsShader)
    {
        Vector3 rgb = spec.TryGetProperty("color", out JsonElement colorEl) && AreaMaterials.TryParseHexColor(colorEl.GetString(), out Vector3 parsedColor)
            ? parsedColor
            : Vector3.One;
        Vector3 glow = spec.TryGetProperty("glow", out JsonElement glowEl) && AreaMaterials.TryParseHexColor(glowEl.GetString(), out Vector3 parsedGlow)
            ? parsedGlow
            : Vector3.Zero;
        float roughness = spec.TryGetProperty("roughness", out JsonElement rEl) ? Math.Clamp((float)rEl.GetDouble(), 0f, 1f) : 0.9f;
        float metalness = spec.TryGetProperty("metalness", out JsonElement mEl) ? Math.Clamp((float)mEl.GetDouble(), 0f, 1f) : 0f;
        float normalScale = spec.TryGetProperty("normal_scale", out JsonElement nsEl) ? Math.Max(0f, (float)nsEl.GetDouble()) : 1f;
        float alphaCutoff = spec.TryGetProperty("alpha_cutoff", out JsonElement acEl) ? Math.Clamp((float)acEl.GetDouble(), 0f, 1f) : 0.5f;
        string alphaModeStr = spec.TryGetProperty("alpha_mode", out JsonElement amEl) ? amEl.GetString() ?? "opaque" : "opaque";
        MaterialAlphaMode alphaMode = alphaModeStr switch
        {
            "mask" => MaterialAlphaMode.Mask,
            "blend" => MaterialAlphaMode.Blend,
            _ => MaterialAlphaMode.Opaque,
        };
        bool foliageLighting = spec.TryGetProperty("foliage_lighting", out JsonElement flEl) && flEl.GetBoolean();
        bool doubleSided = spec.TryGetProperty("double_sided", out JsonElement dsEl) ? dsEl.GetBoolean() : foliageLighting;
        float ambientLift = spec.TryGetProperty("ambient_lift", out JsonElement alEl)
            ? Math.Clamp((float)alEl.GetDouble(), 0f, 1f)
            : (foliageLighting ? 0.28f : 0f);
        float windBend = spec.TryGetProperty("wind_bend", out JsonElement wbEl) ? Math.Max(0f, (float)wbEl.GetDouble()) : 0f;
        float windFlutter = spec.TryGetProperty("wind_flutter", out JsonElement wfEl) ? Math.Max(0f, (float)wfEl.GetDouble()) : 0f;
        (float grazingLo, float grazingHi, float grazingTexels) = MeshKitDomain.ReadGrazingDissolve(spec, foliageLighting);

        Color factor = new(rgb.X * prefabTint.R, rgb.Y * prefabTint.G, rgb.Z * prefabTint.B, prefabTint.A);
        Color baseColor = texture.Value != 0 ? new Color(1f, 1f, 1f, 1f) : factor;
        Color matTint = texture.Value != 0 ? factor : new Color(1f, 1f, 1f, 1f);

        // Albedo-modulated ambient lift uses the base texture as EmissionMap so shaded foliage undersides
        // retain crisp VGA leaf stippling instead of crushing to black or washing out with flat glow.
        Vector3 emissionColor = glow;
        float emissionIntensity = glow == Vector3.Zero ? 0f : 1f;
        RenderResourceReference emissionMap = default;
        if (ambientLift > 0f)
        {
            Vector3 liftColor = new(factor.R, factor.G, factor.B);
            if (glow == Vector3.Zero)
            {
                emissionColor = liftColor;
                emissionIntensity = ambientLift;
                emissionMap = texture;
            }
            else
            {
                emissionColor = glow + (liftColor * ambientLift);
                emissionIntensity = 1f;
            }
        }

        MaterialShader shader = grazingHi > 0f && foliageCardsShader is not null
            ? new MaterialShader(foliageCardsShader(), new Vector4(grazingLo, grazingHi, grazingTexels, 0f))
            : default;

        return new MaterialRequest(
            baseColor,
            texture,
            roughness,
            matTint,
            emissionColor,
            emissionIntensity,
            doubleSided,
            alphaMode,
            alphaCutoff,
            metalness,
            normalMap,
            normalScale) with
        {
            EmissionMap = emissionMap,
            WindBend = windBend,
            WindFlutter = windFlutter,
            Shader = shader,
        };
    }

    private ulong AllocObjectId() => _objectIds.Cycle(_nextObjectOffset++);

    private ulong AllocEmitterId() => _emitterIds.Cycle(_nextEmitterOffset++);

    private ulong AllocLightId() => _lightIds.Cycle(_nextLightOffset++);

    private ulong AllocDecalId() => _decalIds.Cycle(_nextDecalOffset++);

    private sealed class LivePrefab(
        string stateId,
        string signature,
        Vector3 worldPos,
        ulong visualObjectId,
        Appearance? visual,
        CubeObjectFigure? cubeVisual,
        SheetPlayback? visualPlayback,
        Transform visualTransform,
        List<FxInstance> fx,
        List<IDisposable> handles)
    {
        public string StateId { get; } = stateId;

        public string Signature { get; } = signature;

        public bool Visible { get; private set; }

        public bool HasCubeVisual => cubeVisual is not null;

        public double CubeCellSize => cubeVisual?.CellSize ?? 0.0;

        public Transform CurrentVisualTransform => _currentVisualTransform;

        public List<FxInstance> Fx { get; } = fx;

        private readonly Transform _baseVisualTransform = visualTransform;
        private Transform _currentVisualTransform = visualTransform;
        private ulong _lastTransformSeq;
        private bool _cubePlaced;

        public void UpdateAndEmit(
            bool visible,
            double elapsed,
            List<AppearanceFact> facts,
            WorldTransformOverride? transformOverride = null,
            List<(ulong ObjectId, Transform From, Transform To, double Duration, string Easing)>? pendingTweens = null)
        {
            Visible = visible;
            if (visual is not null || cubeVisual is not null)
            {
                Transform target = transformOverride is not null
                    ? SceneTweens.ComposeOverride(
                        _baseVisualTransform,
                        transformOverride.PosX is double px && transformOverride.PosY is double py && transformOverride.PosZ is double pz ? (px, py, pz) : null,
                        transformOverride.RotPitch is double rp && transformOverride.RotYaw is double ry && transformOverride.RotRoll is double rr ? (rp, ry, rr) : null,
                        transformOverride.ScaleX is double sx && transformOverride.ScaleY is double sy && transformOverride.ScaleZ is double sz ? (sx, sy, sz) : null,
                        transformOverride.Relative)
                    : _baseVisualTransform;
                ulong seq = transformOverride?.Sequence ?? 0;
                if (visual is not null)
                {
                    if (seq != _lastTransformSeq && transformOverride is not null && pendingTweens is not null && transformOverride.Duration > 1e-4)
                    {
                        pendingTweens.Add((visualObjectId, _currentVisualTransform, target, transformOverride.Duration, transformOverride.Easing));
                    }

                    _lastTransformSeq = seq;
                    _currentVisualTransform = target;
                    facts.Add(new AppearanceFact(visualObjectId, false, 0, target, visual, visible, RenderLayer.Scene));
                }
                else if (cubeVisual is not null)
                {
                    if (!_cubePlaced || seq != _lastTransformSeq)
                    {
                        _cubePlaced = true;
                        _lastTransformSeq = seq;
                        _currentVisualTransform = target;
                        cubeVisual.Place(new FigurePose(target.Translation, 0f, true, 1f, Orientation: target.Rotation));
                    }

                    cubeVisual.SetVisible(visible);
                }
            }

            foreach (FxInstance part in Fx)
            {
                part.Place(worldPos, visible, elapsed);
                part.EmitSprites(facts);
            }
        }

        public bool Tick(PlaybackFrames frames, double elapsed)
        {
            bool changed = false;
            if (visualPlayback is not null)
            {
                changed |= visualPlayback.Tick(frames);
            }

            foreach (FxInstance part in Fx)
            {
                changed |= part.Tick(frames, elapsed);
            }

            return changed;
        }

        public void Retire(List<IDisposable> retired)
        {
            cubeVisual?.Retire(retired);
            retired.AddRange(handles);
            foreach (FxInstance part in Fx)
            {
                part.Retire(retired);
            }
        }
    }
}
