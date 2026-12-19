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
    private readonly IEngineContext _engine;
    private readonly IModuleReader _library;
    private readonly EnvironmentalFx _fxHost;
    private readonly Func<RuleSet, ModuleSet, Definition, SpriteArt?> _spriteArtFor;
    private readonly Func<ModuleSet, Definition, RenderResource?> _textureFor;
    private readonly Func<ModuleSet, Definition, RenderResource?> _repeatingTextureFor;
    private readonly Func<ModuleSet, Definition, RenderResource?> _linearRepeatingTextureFor;

    private readonly Dictionary<int, LivePrefab> _live = [];
    private readonly List<(ulong ObjectId, Transform From, Transform To, double Duration, string Easing)> _pendingTweens = [];
    private readonly List<IDisposable> _retired = [];
    private readonly HashSet<ulong> _activeDecals = [];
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

    public PrefabRenderer(
        IEngineContext engine,
        SceneIds ids,
        IModuleReader library,
        EnvironmentalFx fxHost,
        Func<RuleSet, ModuleSet, Definition, SpriteArt?> spriteArtFor,
        Func<ModuleSet, Definition, RenderResource?> textureFor,
        Func<ModuleSet, Definition, RenderResource?>? repeatingTextureFor = null,
        Func<ModuleSet, Definition, RenderResource?>? linearRepeatingTextureFor = null)
    {
        _engine = engine;
        // Prefab visuals and their fx go round these rings as states change.
        _objectIds = ids.Objects.Reserve(5_000);
        _emitterIds = ids.Emitters.Reserve(5_000);
        _lightIds = ids.Lights.Reserve(400);
        _decalIds = ids.Decals.Reserve(400);
        _library = library;
        _fxHost = fxHost;
        _spriteArtFor = spriteArtFor;
        _textureFor = textureFor;
        _repeatingTextureFor = repeatingTextureFor ?? textureFor;
        _linearRepeatingTextureFor = linearRepeatingTextureFor ?? repeatingTextureFor ?? textureFor;
    }

    public int ActiveInstanceCount => _live.Count;

    public int ResidentSectorCount => _residentSectors.Count;

    public string? ActiveStateForCell(int cellIndex) =>
        _live.TryGetValue(cellIndex, out LivePrefab? p) ? p.StateId : null;

    public int ActiveLightCount => _live.Values.Sum(p => p.Visible ? p.Lights.Count : 0);

    public int ActiveEmitterCount => _live.Values.Sum(p => p.Visible ? p.Emitters.Count : 0);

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
        (float X, float Y)? focus = null)
    {
        _floor = floor;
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
            SyncOne(rules, set, runner, resolved, cellIndex, dark, lighting, overhead, facts);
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
                    SyncOne(rules, set, runner, resolved, cellIndex, dark, lighting, overhead, facts);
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
                        SyncOne(rules, set, runner, resolved, syntheticKey, dark, lighting, overhead, facts);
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
        ResolvedCellPrefab resolved,
        int instanceKey,
        bool dark,
        AreaLighting lighting,
        bool overhead,
        List<AppearanceFact> facts)
    {
        bool visible = !dark && resolved.Visible && runner.Lighting.IsCellVisible(resolved.X, resolved.Y, lighting);
        string sig = $"{resolved.Prefab.QualifiedId}|{resolved.StateId}|{resolved.Sprite?.QualifiedId}|{resolved.MeshFile}|{resolved.Animation}|{resolved.TintHex}|{resolved.Scale:F3}|{resolved.OffsetX:F3},{resolved.OffsetY:F3},{resolved.OffsetZ:F3}|{resolved.Facing}|{overhead}";

        if (!_live.TryGetValue(instanceKey, out LivePrefab? current) || current.Signature != sig)
        {
            if (current is not null)
            {
                current.Retire(_engine, _retired, _activeDecals, _fxHost.Decals);
                _live.Remove(instanceKey);
            }

            current = BuildInstance(rules, set, resolved, overhead, sig);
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

        current.UpdateAndEmit(_engine, visible, _elapsedSeconds, facts, _activeDecals, _fxHost.Decals, trOverride, _pendingTweens);
    }

    private void EvictMissing(HashSet<int> present)
    {
        List<int> removedCells = _live.Keys.Where(k => !present.Contains(k)).ToList();
        foreach (int k in removedCells)
        {
            _live[k].Retire(_engine, _retired, _activeDecals, _fxHost.Decals);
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
            changed |= prefab.Tick(_engine, frames, _elapsedSeconds);
            prefab.PlaceWaitingDecals(_engine, _activeDecals, _fxHost.Decals);
        }

        return changed;
    }

    /// <summary>Clears all active prefabs when leaving exploration or changing areas.</summary>
    public void Clear()
    {
        foreach (LivePrefab prefab in _live.Values)
        {
            prefab.Retire(_engine, _retired, _activeDecals, _fxHost.Decals);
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
            if (_retired[i] is SpritePlayback)
            {
                _retired[i].Dispose();
            }
        }

        for (int i = _retired.Count - 1; i >= 0; i--)
        {
            if (_retired[i] is not SpritePlayback)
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
    }

    private LivePrefab BuildInstance(RuleSet rules, ModuleSet set, ResolvedCellPrefab resolved, bool overhead, string sig)
    {
        float anchorY = resolved.Anchor switch
        {
            "wall" => 0.45f,
            "ceiling" => 0.85f,
            _ => overhead ? 0.04f : 0f,
        };
        Vector3 worldPos = new(
            resolved.X + 0.5f + resolved.OffsetX,
            anchorY + (_floor?.Invoke(resolved.X, resolved.Y) ?? 0f) + resolved.OffsetY,
            resolved.Y + 0.5f + resolved.OffsetZ);
        float yaw = resolved.Facing switch
        {
            "east" => -MathF.PI / 2f,
            "south" => MathF.PI,
            "west" => MathF.PI / 2f,
            _ => 0f,
        };
        Quaternion rot = Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw);

        List<IDisposable> handles = [];
        List<EmitterSlot> emitters = [];
        List<SpriteSlot> sprites = [];
        List<LightSlot> lights = [];
        List<DecalSlot> decals = [];

        ulong visualObjId = 0;
        Appearance? visual = null;
        SpritePlayback? visualPlayback = null;
        Transform visualTransform = new(worldPos, rot, new Vector3(resolved.Scale, resolved.Scale, resolved.Scale));

        if (resolved.Sprite is Definition spriteDef && _spriteArtFor(rules, set, spriteDef) is SpriteArt art)
        {
            visualObjId = AllocObjectId();
            visual = overhead ? art.CreateFigure(BillboardMode.Spherical) : art.CreateFigure();
            handles.Add(visual);
            visualPlayback = art.Play(visual, resolved.Animation);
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

        // State-level dynamic point light.
        if (resolved.Light is ResolvedPrefabLight pl && pl.Intensity > 0f)
        {
            ulong lid = AllocLightId();
            Vector3 rgb = EnvironmentalFx.ParseRgb(pl.ColorHex);
            Vector3 lOff = new(pl.OffsetX, pl.OffsetY, pl.OffsetZ);
            Light light = _engine.Graphics.CreateLight(EnvironmentalFx.PointLightRequest(lid, false, worldPos + lOff, rgb, pl.Intensity, pl.Range, pl.Shadows));
            lights.Add(new LightSlot(light, lid, lOff, rgb, pl.Intensity, pl.Range, pl.FlickerSpeed, pl.FlickerAmount, pl.Shadows));
        }

        // State-level attached looping FX definitions (particles, sprites, lights, decals).
        foreach (Definition fxDef in resolved.Fx)
        {
            AddFxLayers(rules, set, fxDef, worldPos, emitters, sprites, lights, decals, handles);
        }

        return new LivePrefab(
            resolved.StateId,
            sig,
            worldPos,
            visualObjId,
            visual,
            visualPlayback,
            visualTransform,
            emitters,
            sprites,
            lights,
            decals,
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

            MaterialRequest request = new MaterialRequest(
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
            };

            Material mat = _engine.Graphics.CreateMaterial(request);
            handles.Add(mat);
            return (mat, normalMap.Value != 0);
        };
    }

    private void AddFxLayers(
        RuleSet rules,
        ModuleSet set,
        Definition fxDef,
        Vector3 anchor,
        List<EmitterSlot> emitters,
        List<SpriteSlot> sprites,
        List<LightSlot> lights,
        List<DecalSlot> decals,
        List<IDisposable> handles)
    {
        if (fxDef.Json.TryGetProperty("particles", out JsonElement particlesEl))
        {
            int idx = 0;
            foreach (JsonElement p in particlesEl.EnumerateArray())
            {
                string layerPath = $"$.particles[{idx++}]";
                bool cube = p.TryGetProperty("visual", out JsonElement vEl) && vEl.GetString() == "cube";
                RenderResourceReference spriteRef = default;
                ushort frameCount = (ushort)Math.Clamp(EnvironmentalFx.OptionalInt(p, "frame_count", 1), 1, ushort.MaxValue);
                if (!cube)
                {
                    if (rules.TryReference(fxDef, $"{layerPath}.sprite") is Definition sprAsset
                        && _textureFor(set, sprAsset) is RenderResource customTex)
                    {
                        spriteRef = customTex;
                        if (!p.TryGetProperty("frame_count", out _) && sprAsset.Json.TryGetProperty("frame_count", out JsonElement fc))
                        {
                            frameCount = (ushort)Math.Clamp(fc.GetInt32(), 1, ushort.MaxValue);
                        }
                    }
                    else
                    {
                        bool nearest = p.TryGetProperty("sampling", out JsonElement samp) && samp.GetString() == "nearest";
                        spriteRef = nearest ? _fxHost.GetPixelSquareTexture() : _fxHost.GetSoftDotTexture();
                    }
                }

                bool burstMode = p.TryGetProperty("mode", out JsonElement mEl) && mEl.GetString() == "burst";
                float rate = EnvironmentalFx.OptionalFloat(p, "rate", burstMode ? 0f : 10f);
                uint burst = (uint)Math.Max(0, EnvironmentalFx.OptionalInt(p, "burst", burstMode ? 12 : 0));
                uint maxParticles = (uint)Math.Clamp(EnvironmentalFx.OptionalInt(p, "max_particles", 32), 1, 1024);
                (float minLife, float maxLife) = p.TryGetProperty("lifetime", out JsonElement lt) && lt.GetArrayLength() >= 2
                    ? ((float)lt[0].GetDouble(), (float)lt[1].GetDouble())
                    : (0.6f, 1.2f);
                Vector3 velMin = EnvironmentalFx.OptionalVec3(p, "velocity_min", new Vector3(-0.15f, 0.25f, -0.15f));
                Vector3 velMax = EnvironmentalFx.OptionalVec3(p, "velocity_max", new Vector3(0.15f, 0.65f, 0.15f));
                Vector3 accel = EnvironmentalFx.OptionalVec3(p, "acceleration", Vector3.Zero);
                Vector3 localOff = EnvironmentalFx.OptionalVec3(p, "offset", Vector3.Zero);
                float flipbookFps = EnvironmentalFx.OptionalFloat(p, "flipbook_fps", 0f);
                bool screenSize = p.TryGetProperty("size_mode", out JsonElement smEl) && smEl.GetString() == "screen";
                bool additive = p.TryGetProperty("blend", out JsonElement bEl) && bEl.GetString() == "additive";
                float softness = EnvironmentalFx.OptionalFloat(p, "softness", 0f);
                bool backdrop = EnvironmentalFx.OptionalBool(p, "backdrop", false);
                PresentationParticleScalarKey[] sizeCurve = EnvironmentalFx.ParseSizeCurve(p);
                PresentationParticleColorKey[] colorCurve = EnvironmentalFx.ParseColorCurve(p);

                ulong eid = AllocEmitterId();
                PresentationParticleDescriptor desc = new(
                    eid,
                    $"tales.prefab_fx.{fxDef.Id}.{eid}",
                    new PresentationAnchor(PresentationAnchorKind.World, anchor + localOff, 0, Vector3.Zero),
                    cube ? PresentationParticleVisual.Cube : PresentationParticleVisual.Billboard,
                    spriteRef,
                    frameCount,
                    rate,
                    burst,
                    minLife,
                    maxLife,
                    velMin,
                    velMax,
                    accel,
                    sizeCurve,
                    colorCurve,
                    flipbookFps,
                    eid,
                    maxParticles,
                    Visible: false,
                    HasCollision: false,
                    new PresentationParticleCollision(),
                    ReadOnlyMemory<PresentationParticleCollisionVolume>.Empty,
                    screenSize ? PresentationParticleSizeMode.Screen : PresentationParticleSizeMode.World,
                    additive ? PresentationParticleBlendMode.Additive : PresentationParticleBlendMode.Alpha,
                    softness,
                    backdrop);
                PresentationEmitter emitter = _engine.Presentation.CreateEmitter(desc);
                emitters.Add(new EmitterSlot(emitter, desc, localOff, sizeCurve, colorCurve));
            }
        }

        if (fxDef.Json.TryGetProperty("sprites", out JsonElement spritesEl))
        {
            int idx = 0;
            foreach (JsonElement s in spritesEl.EnumerateArray())
            {
                string layerPath = $"$.sprites[{idx++}]";
                if (rules.TryReference(fxDef, $"{layerPath}.asset") is not Definition asset
                    || _textureFor(set, asset) is not RenderResource tex
                    || !rules.ImageSizes.TryGetValue(asset, out (int Width, int Height) imgSize))
                {
                    continue;
                }

                float height = EnvironmentalFx.OptionalFloat(s, "height", 0.75f);
                Vector3 localOff = EnvironmentalFx.OptionalVec3(s, "offset", Vector3.Zero);
                bool spherical = s.TryGetProperty("billboard", out JsonElement bb) && bb.GetString() == "spherical";
                bool additive = s.TryGetProperty("blend", out JsonElement bl) && bl.GetString() == "additive";
                float softness = EnvironmentalFx.OptionalFloat(s, "softness", 0f);
                Color tint = EnvironmentalFx.ParseColor(s, "tint", new Color(1f, 1f, 1f, 1f));
                Vector3 emColor = s.TryGetProperty("emission_color", out JsonElement ec) ? EnvironmentalFx.ParseRgb(ec.GetString()!) : Vector3.Zero;
                float emIntensity = EnvironmentalFx.OptionalFloat(s, "emission_intensity", 0f);
                bool isSheet = Media.MediaOf(asset) == "sheet";
                int fw = isSheet ? asset.Json.GetProperty("frame_size")[0].GetInt32() : imgSize.Width;
                int fh = isSheet ? asset.Json.GetProperty("frame_size")[1].GetInt32() : imgSize.Height;
                Vector2 worldSize = new(height * fw / Math.Max(1, fh), height);
                int cols = Math.Max(1, imgSize.Width / Math.Max(1, fw));
                int rows = Math.Max(1, imgSize.Height / Math.Max(1, fh));
                int count = isSheet && asset.Json.TryGetProperty("frame_count", out JsonElement fc) ? fc.GetInt32() : cols * rows;
                SpriteAtlasFrame[] atlasFrames = new SpriteAtlasFrame[count];
                for (int f = 0; f < count; f++)
                {
                    atlasFrames[f] = TextureSampling.Frame(asset, (uint)f, (f % cols) * fw, (f / cols) * fh, fw, fh, imgSize, worldSize);
                }

                SpriteAtlas atlas = _engine.Graphics.CreateSpriteAtlas(new SpriteAtlasCreateRequest(tex, atlasFrames));
                handles.Add(atlas);
                SpriteMaterialDescriptor mat = new(
                    SpriteLightingMode.Unlit,
                    default,
                    default,
                    0f,
                    0f,
                    SpriteAlphaMode.Blend,
                    0f,
                    SpriteShadowPolicy.None,
                    additive ? SpriteBlendMode.Additive : SpriteBlendMode.Alpha,
                    softness,
                    default,
                    emColor,
                    emIntensity,
                    default,
                    0f,
                    false);
                Appearance app = _engine.Graphics.CreateSpriteFromAtlas(new SpriteFromAtlasRequest(
                    atlas,
                    0,
                    new Vector2(0.5f, 0f),
                    Vector2.One,
                    spherical ? BillboardMode.Spherical : BillboardMode.Cylindrical,
                    SpriteSizeMode.World,
                    20,
                    SpriteDepthPolicy.Default,
                    tint,
                    mat));
                handles.Add(app);
                sprites.Add(new SpriteSlot(AllocObjectId(), app, localOff));
            }
        }

        if (fxDef.Json.TryGetProperty("lights", out JsonElement lightsEl))
        {
            foreach (JsonElement l in lightsEl.EnumerateArray())
            {
                Vector3 rgb = EnvironmentalFx.ParseRgb(l.GetProperty("color").GetString()!);
                float intensity = EnvironmentalFx.OptionalFloat(l, "intensity", 1.5f);
                float range = EnvironmentalFx.OptionalFloat(l, "range", 4.0f);
                Vector3 localOff = EnvironmentalFx.OptionalVec3(l, "offset", new Vector3(0f, 0.7f, 0f));
                float flickerSpeed = EnvironmentalFx.OptionalFloat(l, "flicker_speed", 0f);
                float flickerAmount = EnvironmentalFx.OptionalFloat(l, "flicker_amount", 0f);
                bool shadows = l.TryGetProperty("shadows", out JsonElement shadowsEl) && shadowsEl.GetBoolean();
                ulong lid = AllocLightId();
                Light light = _engine.Graphics.CreateLight(EnvironmentalFx.PointLightRequest(lid, false, anchor + localOff, rgb, intensity, range, shadows));
                lights.Add(new LightSlot(light, lid, localOff, rgb, intensity, range, flickerSpeed, flickerAmount, shadows));
            }
        }

        if (fxDef.Json.TryGetProperty("decals", out JsonElement decalsEl))
        {
            int idx = 0;
            foreach (JsonElement d in decalsEl.EnumerateArray())
            {
                string layerPath = $"$.decals[{idx++}]";
                if (rules.TryReference(fxDef, $"{layerPath}.asset") is not Definition asset
                    || _textureFor(set, asset) is not RenderResource tex)
                {
                    continue;
                }

                Vector3 size = EnvironmentalFx.OptionalVec3(d, "size", new Vector3(0.9f, 0.5f, 0.9f));
                Vector3 localOff = EnvironmentalFx.OptionalVec3(d, "offset", Vector3.Zero);
                Color color = EnvironmentalFx.ParseColor(d, "color", new Color(1f, 1f, 1f, 1f));
                Vector3 emission = d.TryGetProperty("emission", out JsonElement emEl)
                    ? EnvironmentalFx.ParseRgb(emEl.GetString()!) * EnvironmentalFx.OptionalFloat(d, "emission_intensity", 1f)
                    : Vector3.Zero;
                float yawRad = EnvironmentalFx.OptionalFloat(d, "rotation", 0f) * MathF.PI / 180f;
                decals.Add(new DecalSlot(AllocDecalId(), tex, asset.QualifiedId, size, localOff, color, emission, Quaternion.CreateFromAxisAngle(Vector3.UnitY, yawRad)));
            }
        }
    }

    private ulong AllocObjectId() => _objectIds.Cycle(_nextObjectOffset++);

    private ulong AllocEmitterId() => _emitterIds.Cycle(_nextEmitterOffset++);

    private ulong AllocLightId() => _lightIds.Cycle(_nextLightOffset++);

    private ulong AllocDecalId() => _decalIds.Cycle(_nextDecalOffset++);

    private sealed class EmitterSlot(
        PresentationEmitter emitter,
        PresentationParticleDescriptor descriptor,
        Vector3 localOffset,
        PresentationParticleScalarKey[] sizeCurve,
        PresentationParticleColorKey[] colorCurve) : IDisposable
    {
        private PresentationParticleDescriptor _desc = descriptor;
        private bool _visible;

        public void SetVisible(IEngineContext engine, Vector3 anchor, bool visible)
        {
            if (_visible == visible)
            {
                return;
            }

            _visible = visible;
            PresentationParticleDescriptor d = _desc;
            _desc = new PresentationParticleDescriptor(
                d.LogicalId, d.SignalId,
                new PresentationAnchor(PresentationAnchorKind.World, anchor + localOffset, 0, Vector3.Zero),
                d.Visual, d.Sprite, d.SpriteFrameCount,
                d.RatePerSecond, d.BurstCount,
                d.LifetimeMinSeconds, d.LifetimeMaxSeconds,
                d.VelocityMin, d.VelocityMax, d.Acceleration,
                sizeCurve, colorCurve,
                d.FlipbookFramesPerSecond, d.Seed, d.MaxParticles,
                visible, d.HasCollision, d.Collision, d.CollisionVolumes,
                d.SizeMode, d.Blend, d.SoftnessMetres, d.Backdrop);
            engine.Presentation.UpdateEmitter(emitter, _desc);
        }

        public void Dispose() => emitter.Dispose();
    }

    private sealed class SpriteSlot(ulong objectId, Appearance appearance, Vector3 localOffset)
    {
        public ulong ObjectId { get; } = objectId;

        public Appearance Appearance { get; } = appearance;

        public Vector3 LocalOffset { get; } = localOffset;
    }

    private sealed class LightSlot(
        Light light,
        ulong lightId,
        Vector3 localOffset,
        Vector3 color,
        float baseIntensity,
        float range,
        float flickerSpeed,
        float flickerAmount,
        bool shadows) : IDisposable
    {
        private bool _visible;

        public void SetVisible(IEngineContext engine, Vector3 anchor, bool visible, double elapsed)
        {
            if (_visible == visible && !visible)
            {
                return;
            }

            _visible = visible;
            float intensity = CurrentIntensity(elapsed);
            engine.Graphics.UpdateLight(new LightUpdateRequest(
                light,
                EnvironmentalFx.PointLightRequest(lightId, visible, anchor + localOffset, color, intensity, range, shadows)));
        }

        public void Tick(IEngineContext engine, Vector3 anchor, double elapsed)
        {
            if (!_visible || flickerSpeed <= 0f || flickerAmount <= 0f)
            {
                return;
            }

            float intensity = CurrentIntensity(elapsed);
            engine.Graphics.UpdateLight(new LightUpdateRequest(
                light,
                EnvironmentalFx.PointLightRequest(lightId, true, anchor + localOffset, color, intensity, range, shadows)));
        }

        private float CurrentIntensity(double elapsed)
        {
            if (flickerSpeed <= 0f || flickerAmount <= 0f)
            {
                return baseIntensity;
            }

            float wave = MathF.Sin((float)(elapsed * flickerSpeed * Math.Tau)) * 0.65f
                + MathF.Sin((float)(elapsed * flickerSpeed * 2.13 * Math.Tau)) * 0.35f;
            return MathF.Max(0f, baseIntensity * (1f + (wave * flickerAmount)));
        }

        public void Dispose() => light.Dispose();
    }

    private sealed class DecalSlot(ulong decalId, RenderResource texture, string image, Vector3 size, Vector3 localOffset, Color color, Vector3 emission, Quaternion rotation)
    {
        public ulong DecalId { get; } = decalId;

        public RenderResource Texture { get; } = texture;

        public string Image { get; } = image;

        public Vector3 Size { get; } = size;

        public Vector3 LocalOffset { get; } = localOffset;

        public Color Color { get; } = color;

        public Vector3 Emission { get; } = emission;

        public Quaternion Rotation { get; } = rotation;

        public bool Placed { get; set; }

        /// <summary>Whether the decal should show, and where, as of the last update.</summary>
        public bool Wanted { get; set; }

        public Vector3 Center { get; set; }
    }

    private sealed class LivePrefab(
        string stateId,
        string signature,
        Vector3 worldPos,
        ulong visualObjectId,
        Appearance? visual,
        SpritePlayback? visualPlayback,
        Transform visualTransform,
        List<EmitterSlot> emitters,
        List<SpriteSlot> sprites,
        List<LightSlot> lights,
        List<DecalSlot> decals,
        List<IDisposable> handles)
    {
        public string StateId { get; } = stateId;

        public string Signature { get; } = signature;

        public bool Visible { get; private set; }

        public List<EmitterSlot> Emitters { get; } = emitters;

        public List<LightSlot> Lights { get; } = lights;

        private readonly Transform _baseVisualTransform = visualTransform;
        private Transform _currentVisualTransform = visualTransform;
        private ulong _lastTransformSeq;

        public void UpdateAndEmit(
            IEngineContext engine,
            bool visible,
            double elapsed,
            List<AppearanceFact> facts,
            HashSet<ulong> activeDecals,
            DecalImage decalImage,
            WorldTransformOverride? transformOverride = null,
            List<(ulong ObjectId, Transform From, Transform To, double Duration, string Easing)>? pendingTweens = null)
        {
            Visible = visible;
            if (visual is not null)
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
                if (seq != _lastTransformSeq && transformOverride is not null && pendingTweens is not null && transformOverride.Duration > 1e-4)
                {
                    pendingTweens.Add((visualObjectId, _currentVisualTransform, target, transformOverride.Duration, transformOverride.Easing));
                }

                _lastTransformSeq = seq;
                _currentVisualTransform = target;
                facts.Add(new AppearanceFact(visualObjectId, false, 0, target, visual, visible, RenderLayer.Scene));
            }

            foreach (EmitterSlot e in Emitters)
            {
                e.SetVisible(engine, worldPos, visible);
            }

            foreach (SpriteSlot s in sprites)
            {
                facts.Add(new AppearanceFact(s.ObjectId, false, 0, new Transform(worldPos + s.LocalOffset, Quaternion.Identity, Vector3.One), s.Appearance, visible, RenderLayer.Scene));
            }

            foreach (LightSlot l in Lights)
            {
                l.SetVisible(engine, worldPos, visible, elapsed);
            }

            foreach (DecalSlot d in decals)
            {
                d.Wanted = visible;
                d.Center = worldPos + d.LocalOffset;
                if (!visible && d.Placed)
                {
                    engine.CameraView.RemoveDecal(new DecalRemoval(d.DecalId));
                    decalImage.Removed(d.DecalId);
                    d.Placed = false;
                    activeDecals.Remove(d.DecalId);
                }
            }

            PlaceWaitingDecals(engine, activeDecals, decalImage);
        }

        /// <summary>Places the decals that should show and aren't yet: at once, or once the view's decal image is free for theirs.</summary>
        public void PlaceWaitingDecals(IEngineContext engine, HashSet<ulong> activeDecals, DecalImage decalImage)
        {
            foreach (DecalSlot d in decals)
            {
                if (d.Wanted && !d.Placed && decalImage.Place(d.DecalId, d.Texture, d.Image))
                {
                    engine.CameraView.SetDecal(new DecalRequest(
                        d.DecalId,
                        d.Center,
                        d.Rotation,
                        d.Size,
                        new Vector4(0f, 0f, 1f, 1f),
                        d.Color,
                        0.85f,
                        0f,
                        d.Emission,
                        AngleFalloff: true,
                        OnVegetation: false,
                        OnAnimatedMeshes: false,
                        LifeSeconds: 0f,
                        FadeSeconds: 0f,
                        Atlas: new DecalAtlasRequest(d.Texture, default, default)));
                    d.Placed = true;
                    activeDecals.Add(d.DecalId);
                }
            }
        }

        public bool Tick(IEngineContext engine, PlaybackFrames frames, double elapsed)
        {
            bool changed = false;
            if (visualPlayback is not null)
            {
                changed |= frames.Advance(visualPlayback);
            }

            foreach (LightSlot l in Lights)
            {
                l.Tick(engine, worldPos, elapsed);
            }

            return changed;
        }

        public void Retire(IEngineContext engine, List<IDisposable> retired, HashSet<ulong> activeDecals, DecalImage decalImage)
        {
            foreach (EmitterSlot e in Emitters)
            {
                e.Dispose();
            }

            foreach (LightSlot l in Lights)
            {
                l.Dispose();
            }

            foreach (DecalSlot d in decals)
            {
                if (d.Placed)
                {
                    engine.CameraView.RemoveDecal(new DecalRemoval(d.DecalId));
                    decalImage.Removed(d.DecalId);
                    d.Placed = false;
                    activeDecals.Remove(d.DecalId);
                }
            }

            retired.AddRange(handles);
        }
    }
}
