using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Presentation.Scene;

namespace RustyTales.Presentation;

/// <summary>
/// Engine-backed live FX Preview Stage used by Workbench FX Studio and
/// <c>tales.fx.*</c> live-debug commands. Renders the exact Engine particle
/// emitters, dynamic flickering point lights, sprites, decals, and post-process
/// bloom inside a dedicated 3D preview room so authoring tweaks match in-game
/// rendering 1:1 (no divergent browser particle simulator).
/// </summary>
public sealed class FxPreviewStage : IDisposable
{
    private readonly SceneIds _ids;
    private readonly ulong _stageFloorObject;
    private readonly ulong _stageWallObject;
    private readonly ulong _stageLeftWallObject;
    private readonly ulong _stageRightWallObject;
    private readonly ulong _stagePedestalObject;
    private readonly ulong _stageCasterDummyObject;
    private readonly ulong _stageTargetDummyObject;
    private readonly IdBlock _gridIds;
    private readonly IdBlock _previewLightIds;
    private readonly ulong _stageHemisphereLightId;
    private readonly ulong _stageRimLightId;
    private readonly IdBlock _previewDecalIds;

    private static readonly HashSet<string> ValidStages =
        ["dungeon_cell", "first_person", "side_view", "tactical"];

    private readonly IEngineContext _engine;
    private readonly EnvironmentalFx _fx;
    private readonly List<PreviewEmitter> _emitters = [];
    private readonly List<PreviewLight> _lights = [];
    private readonly List<ulong> _activeDecals = [];
    private readonly List<(RenderResource Texture, string Image, DecalRequest Request)> _waitingDecals = [];
    private readonly List<IDisposable> _ownedResources = [];
    private readonly List<IDisposable> _retiredResources = [];

    // Lazy stage room resources (created once on first preview, disposed on shutdown).
    private Material? _floorMat;
    private Material? _wallMat;
    private Material? _pedestalMat;
    private Material? _casterMat;
    private Material? _targetMat;
    private Material? _gridMat;
    private MeshResource? _floorMesh;
    private MeshResource? _wallMesh;
    private MeshResource? _pedestalMesh;
    private MeshResource? _casterMesh;
    private MeshResource? _targetMesh;
    private MeshResource? _gridMesh;
    private Appearance? _floorApp;
    private Appearance? _wallApp;
    private Appearance? _pedestalApp;
    private Appearance? _casterApp;
    private Appearance? _targetApp;
    private Appearance? _gridApp;
    private Light? _stageHemisphere;
    private Light? _stageRimLight;

    private string? _fxJson;
    private string? _fxId;
    private string? _fxName;
    private string _stageMode = "dungeon_cell";
    private float _timeScale = 1.0f;
    private float _bloomIntensity = 0.45f;
    private float _bloomThreshold = 0.95f;
    private float _duration = 0.6f;
    private bool _hasBurstLayer;
    private bool _isProjectileLike;
    private double _elapsedSeconds;
    private double _cycleElapsed;
    private int _triggerCount;

    public FxPreviewStage(IEngineContext engine, SceneIds ids, EnvironmentalFx fx)
    {
        _engine = engine;
        _ids = ids;
        _stageFloorObject = ids.Objects.Take();
        _stageWallObject = ids.Objects.Take();
        _stageLeftWallObject = ids.Objects.Take();
        _stageRightWallObject = ids.Objects.Take();
        _stagePedestalObject = ids.Objects.Take();
        _stageCasterDummyObject = ids.Objects.Take();
        _stageTargetDummyObject = ids.Objects.Take();
        _gridIds = ids.Objects.Reserve(10);
        _stageHemisphereLightId = ids.Lights.Take();
        _stageRimLightId = ids.Lights.Take();
        _previewLightIds = ids.Lights.Reserve(32);
        _previewDecalIds = ids.Decals.Reserve(256);
        _fx = fx;
    }

    public bool IsActive { get; private set; }
    public string? FxId => _fxId;
    public string StageMode => _stageMode;
    public float TimeScale => _timeScale;
    public float BloomIntensity => _bloomIntensity;
    public float BloomThreshold => _bloomThreshold;
    public int TriggerCount => _triggerCount;
    public int ActiveEmitterCount => _emitters.Count;
    public int ActiveLightCount => _lights.Count;

    /// <summary>Loads or hot-reloads an editable FX JSON recipe onto the live Engine preview stage.</summary>
    public void SetPreview(
        string fxJson,
        string? stageMode = null,
        float? bloomIntensity = null,
        float? bloomThreshold = null,
        ModuleSet? activeSet = null,
        Func<ModuleSet, Definition, RenderResource?>? textureFor = null)
    {
        using JsonDocument doc = JsonDocument.Parse(fxJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("FX preview payload must be a JSON object.");
        }

        JsonElement root = doc.RootElement;
        if (!string.IsNullOrWhiteSpace(stageMode))
        {
            _stageMode = NormalizeStage(stageMode);
        }

        if (bloomIntensity is float bi)
        {
            _bloomIntensity = Math.Clamp(bi, 0f, 3f);
        }

        if (bloomThreshold is float bt)
        {
            _bloomThreshold = Math.Clamp(bt, 0.05f, 4f);
        }

        _fxJson = fxJson;
        _fxId = root.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String
            ? idEl.GetString() ?? "preview_fx"
            : "preview_fx";
        _fxName = root.TryGetProperty("name", out JsonElement nameEl) && nameEl.ValueKind == JsonValueKind.String
            ? nameEl.GetString() ?? _fxId
            : _fxId;
        _duration = EnvironmentalFx.OptionalFloat(root, "duration", 0.6f);
        if (_duration <= 0.05f)
        {
            _duration = 0.6f;
        }

        IsActive = true;
        EnsureStageResources();
        RebuildPreviewObjects(root, activeSet, textureFor);
        ApplyStageEnvironment();
        _cycleElapsed = 0;
        _triggerCount++;
    }

    public void SetStage(string stageMode)
    {
        _stageMode = NormalizeStage(stageMode);
        if (IsActive && _fxJson is not null)
        {
            UpdateAnchorsForStage();
        }
    }

    public void SetTimeScale(float scale)
    {
        _timeScale = Math.Clamp(scale, 0f, 4f);
        if (IsActive && _fxJson is not null)
        {
            ApplyTimeScaleToEmitters();
        }
    }

    public void SetBloom(float intensity, float threshold)
    {
        _bloomIntensity = Math.Clamp(intensity, 0f, 3f);
        _bloomThreshold = Math.Clamp(threshold, 0.05f, 4f);
        if (IsActive)
        {
            _engine.CameraView.SetBloom(new BloomRequest(_bloomThreshold, _bloomIntensity));
        }
    }

    /// <summary>Replays burst emitters and resets projectile flight + flash envelopes immediately.</summary>
    public void Trigger(ModuleSet? activeSet = null, Func<ModuleSet, Definition, RenderResource?>? textureFor = null)
    {
        if (!IsActive || _fxJson is null)
        {
            return;
        }

        _cycleElapsed = 0;
        _triggerCount++;
        using JsonDocument doc = JsonDocument.Parse(_fxJson);
        RebuildPreviewObjects(doc.RootElement, activeSet, textureFor);
        ApplyStageEnvironment();
    }

    /// <summary>Advances the preview clock by a number of the Game's 60 Hz frames (for frame-by-frame inspection).</summary>
    public void Step(int frames = 1)
    {
        if (!IsActive)
        {
            return;
        }

        int count = Math.Clamp(frames, 1, 120);
        float effectiveScale = _timeScale > 0.001f ? _timeScale : 0.25f;
        double dt = count * (1.0 / 60.0) * effectiveScale;
        AdvanceInternal(dt);
    }

    /// <summary>Leaves FX preview mode and disposes all preview emitters/lights/decals.</summary>
    public void Clear()
    {
        if (!IsActive)
        {
            return;
        }

        IsActive = false;
        _fxJson = null;
        _fxId = null;
        _fxName = null;
        ClearPreviewObjects();
        if (_stageHemisphere is not null)
        {
            _engine.Graphics.UpdateLight(new LightUpdateRequest(_stageHemisphere, StageHemisphereRequest(enabled: false)));
        }

        if (_stageRimLight is not null)
        {
            _engine.Graphics.UpdateLight(new LightUpdateRequest(_stageRimLight, StageRimLightRequest(enabled: false)));
        }

        _engine.CameraView.SetBloom(new BloomRequest(1f, 0f));
        _engine.CameraView.SetFog(new FogRequest(FogMode.Off, new Color(0, 0, 0, 1), 0, 0, 0));
    }

    /// <summary>Publishes stage room geometry, dummies, and camera pose when preview mode is active.</summary>
    public void Show(Camera camera, List<AppearanceFact> facts)
    {
        if (!IsActive)
        {
            return;
        }

        EnsureStageResources();
        ApplyStageCamera(camera);
        ApplyStageEnvironment();
        PlaceWaitingDecals();

        // Floor slab
        facts.Add(new AppearanceFact(
            _stageFloorObject,
            false,
            0,
            new Transform(new Vector3(0f, -0.05f, 0f), Quaternion.Identity, new Vector3(4.6f, 0.1f, 4.6f)),
            _floorApp!,
            true,
            RenderLayer.Scene));

        // Subtle stone grid tile strips on the floor for spatial scale reference
        ulong gridObj = _gridIds.First;
        for (int i = -2; i <= 2; i++)
        {
            facts.Add(new AppearanceFact(
                gridObj++,
                false,
                0,
                new Transform(new Vector3(i * 0.75f, 0.002f, 0f), Quaternion.Identity, new Vector3(0.025f, 0.004f, 4.2f)),
                _gridApp!,
                true,
                RenderLayer.Scene));
            facts.Add(new AppearanceFact(
                gridObj++,
                false,
                0,
                new Transform(new Vector3(0f, 0.002f, i * 0.75f), Quaternion.Identity, new Vector3(4.2f, 0.004f, 0.025f)),
                _gridApp!,
                true,
                RenderLayer.Scene));
        }

        _gridIds.CheckUsedTo(gridObj);

        // Back wall + subtle side alcove walls (dungeon cell backdrop)
        if (_stageMode != "tactical")
        {
            facts.Add(new AppearanceFact(
                _stageWallObject,
                false,
                0,
                new Transform(new Vector3(0f, 1.2f, -1.65f), Quaternion.Identity, new Vector3(4.6f, 2.4f, 0.12f)),
                _wallApp!,
                true,
                RenderLayer.Scene));
            facts.Add(new AppearanceFact(
                _stageLeftWallObject,
                false,
                0,
                new Transform(new Vector3(-2.3f, 1.2f, 0f), Quaternion.Identity, new Vector3(0.12f, 2.4f, 3.4f)),
                _wallApp!,
                true,
                RenderLayer.Scene));
            facts.Add(new AppearanceFact(
                _stageRightWallObject,
                false,
                0,
                new Transform(new Vector3(2.3f, 1.2f, 0f), Quaternion.Identity, new Vector3(0.12f, 2.4f, 3.4f)),
                _wallApp!,
                true,
                RenderLayer.Scene));
        }

        // Stage-specific reference props: pedestal or caster/target silhouettes
        if (_stageMode == "dungeon_cell")
        {
            facts.Add(new AppearanceFact(
                _stagePedestalObject,
                false,
                0,
                new Transform(new Vector3(0f, 0.09f, 0f), Quaternion.Identity, new Vector3(0.56f, 0.18f, 0.56f)),
                _pedestalApp!,
                true,
                RenderLayer.Scene));
        }
        else if (_stageMode == "first_person")
        {
            facts.Add(new AppearanceFact(
                _stageTargetDummyObject,
                false,
                0,
                new Transform(new Vector3(0f, 0.45f, -0.45f), Quaternion.Identity, new Vector3(0.42f, 0.90f, 0.30f)),
                _targetApp!,
                true,
                RenderLayer.Scene));
        }
        else
        {
            // side_view and tactical show both caster (left) and target (right) dummies for projectile/combat choreography.
            facts.Add(new AppearanceFact(
                _stageCasterDummyObject,
                false,
                0,
                new Transform(new Vector3(-1.05f, 0.44f, 0f), Quaternion.Identity, new Vector3(0.36f, 0.88f, 0.30f)),
                _casterApp!,
                true,
                RenderLayer.Scene));
            facts.Add(new AppearanceFact(
                _stageTargetDummyObject,
                false,
                0,
                new Transform(new Vector3(1.05f, 0.44f, 0f), Quaternion.Identity, new Vector3(0.38f, 0.88f, 0.30f)),
                _targetApp!,
                true,
                RenderLayer.Scene));
        }

        UpdateAnchorsForStage();
    }

    /// <summary>Advances lights, burst auto-replay, and projectile preview motion.</summary>
    public bool Tick(PlaybackFrames frames, double deltaSeconds)
    {
        if (!IsActive)
        {
            return false;
        }

        PlaceWaitingDecals();
        if (_timeScale <= 0.001f)
        {
            return false;
        }

        AdvanceInternal(deltaSeconds * _timeScale);
        return false;
    }

    public void ReleaseRetired()
    {
        for (int i = _retiredResources.Count - 1; i >= 0; i--)
        {
            _retiredResources[i].Dispose();
        }

        _retiredResources.Clear();
    }

    public JsonObject Readout()
    {
        return new JsonObject
        {
            ["active"] = IsActive,
            ["fxId"] = _fxId,
            ["fxName"] = _fxName,
            ["stage"] = _stageMode,
            ["timeScale"] = Math.Round(_timeScale, 3),
            ["bloomIntensity"] = Math.Round(_bloomIntensity, 3),
            ["bloomThreshold"] = Math.Round(_bloomThreshold, 3),
            ["triggerCount"] = _triggerCount,
            ["emitters"] = _emitters.Count,
            ["lights"] = _lights.Count,
            ["isBurst"] = _hasBurstLayer,
        };
    }

    public void Dispose()
    {
        Clear();
        ReleaseRetired();
        _stageRimLight?.Dispose();
        _stageHemisphere?.Dispose();
        _floorApp?.Dispose();
        _wallApp?.Dispose();
        _pedestalApp?.Dispose();
        _casterApp?.Dispose();
        _targetApp?.Dispose();
        _gridApp?.Dispose();
        _floorMesh?.Dispose();
        _wallMesh?.Dispose();
        _pedestalMesh?.Dispose();
        _casterMesh?.Dispose();
        _targetMesh?.Dispose();
        _gridMesh?.Dispose();
        _floorMat?.Dispose();
        _wallMat?.Dispose();
        _pedestalMat?.Dispose();
        _casterMat?.Dispose();
        _targetMat?.Dispose();
        _gridMat?.Dispose();
    }

    private void AdvanceInternal(double dt)
    {
        _elapsedSeconds += dt;
        _cycleElapsed += dt;

        // Auto-replay burst FX smoothly on the preview stage so artists can watch repeated bursts hands-free.
        double replayInterval = Math.Max(_duration + 0.95, 1.65);
        if (_hasBurstLayer && _cycleElapsed >= replayInterval && _fxJson is not null)
        {
            _cycleElapsed = 0;
            _triggerCount++;
            using JsonDocument doc = JsonDocument.Parse(_fxJson);
            RebuildPreviewObjects(doc.RootElement, null, null);
        }

        Vector3 anchor = CurrentFxAnchor();

        // Update animated projectile/trail emitter anchor when previewing trails in side_view or tactical.
        if (_isProjectileLike && (_stageMode is "side_view" or "tactical"))
        {
            foreach (PreviewEmitter slot in _emitters)
            {
                Vector3 pos = anchor + slot.LocalOffset;
                PresentationParticleDescriptor d = BuildScaledDescriptor(slot, pos);
                slot.Descriptor = d;
                _engine.Presentation.UpdateEmitter(slot.Emitter, d);
            }
        }

        // Update flickering or burst-envelope dynamic point lights.
        foreach (PreviewLight light in _lights)
        {
            Vector3 pos = anchor + light.LocalOffset;
            float intensity = ComputeLightIntensity(light);
            _engine.Graphics.UpdateLight(new LightUpdateRequest(
                light.Handle,
                EnvironmentalFx.PointLightRequest(light.LightId, enabled: true, pos, light.Color, intensity, light.Range)));
        }
    }

    private float ComputeLightIntensity(PreviewLight light)
    {
        float baseIntensity = light.BaseIntensity;
        if (_hasBurstLayer)
        {
            // Crisp impact flash that eases off over duration.
            float t = (float)Math.Clamp(_cycleElapsed / Math.Max(_duration, 0.2f), 0.0, 1.0);
            float envelope = MathF.Pow(1f - t, 1.4f);
            baseIntensity *= 0.2f + (0.8f * envelope);
        }

        if (light.FlickerSpeed > 0f && light.FlickerAmount > 0f)
        {
            double phase = (_elapsedSeconds * light.FlickerSpeed * Math.PI * 2.0) + light.Phase;
            float wave = (float)((0.65 * Math.Sin(phase)) + (0.35 * Math.Sin((phase * 1.73) + 1.1)));
            baseIntensity = Math.Max(0f, baseIntensity * (1f + (wave * light.FlickerAmount)));
        }

        return baseIntensity;
    }

    private Vector3 CurrentFxAnchor()
    {
        if (_isProjectileLike && (_stageMode is "side_view" or "tactical"))
        {
            // Fly smoothly from caster (-0.95) to target (+0.95) over 0.85s with a subtle ballistic arc.
            float cycle = (float)((_cycleElapsed % 1.15) / 0.85);
            float t = Math.Clamp(cycle, 0f, 1f);
            float x = -0.95f + (1.90f * t);
            float arc = 4f * t * (1f - t) * 0.28f;
            return new Vector3(x, 0.52f + arc, 0f);
        }

        return _stageMode switch
        {
            "first_person" => new Vector3(0f, 0.42f, -0.35f),
            "side_view" => _hasBurstLayer ? new Vector3(1.02f, 0.45f, 0.08f) : new Vector3(0f, 0.35f, 0f),
            "tactical" => _hasBurstLayer ? new Vector3(1.02f, 0.42f, 0f) : new Vector3(0f, 0.22f, 0f),
            _ => new Vector3(0f, 0.22f, 0f), // dungeon_cell above pedestal
        };
    }

    private void RebuildPreviewObjects(
        JsonElement root,
        ModuleSet? activeSet,
        Func<ModuleSet, Definition, RenderResource?>? textureFor)
    {
        ClearPreviewObjects();
        _hasBurstLayer = false;
        _isProjectileLike = _fxId is not null
            && (_fxId.Contains("trail", StringComparison.OrdinalIgnoreCase)
                || _fxId.Contains("bolt", StringComparison.OrdinalIgnoreCase)
                || _fxId.Contains("projectile", StringComparison.OrdinalIgnoreCase));

        Vector3 baseAnchor = CurrentFxAnchor();

        if (root.TryGetProperty("particles", out JsonElement pList) && pList.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement p in pList.EnumerateArray())
            {
                PresentationParticleVisual visual = p.TryGetProperty("visual", out JsonElement v) && v.GetString() == "cube"
                    ? PresentationParticleVisual.Cube
                    : PresentationParticleVisual.Billboard;

                bool nearest = p.TryGetProperty("sampling", out JsonElement sm) && sm.GetString() == "nearest";
                RenderResourceReference spriteRef = default;
                if (visual == PresentationParticleVisual.Billboard)
                {
                    spriteRef = nearest ? _fx.GetPixelSquareTexture() : _fx.GetSoftDotTexture();
                }
                ushort frameCount = (ushort)Math.Clamp(EnvironmentalFx.OptionalInt(p, "frame_count", 1), 1, ushort.MaxValue);

                bool burstMode = p.TryGetProperty("mode", out JsonElement modeEl) && modeEl.GetString() == "burst";
                if (burstMode)
                {
                    _hasBurstLayer = true;
                }

                float rate = EnvironmentalFx.OptionalFloat(p, "rate", burstMode ? 0f : 10f);
                uint burst = (uint)Math.Max(0, EnvironmentalFx.OptionalInt(p, "burst", burstMode ? 12 : 0));
                uint maxParticles = (uint)Math.Clamp(EnvironmentalFx.OptionalInt(p, "max_particles", 32), 1, 1024);
                (float lifeMin, float lifeMax) = p.TryGetProperty("lifetime", out JsonElement life) && life.GetArrayLength() == 2
                    ? ((float)life[0].GetDouble(), (float)life[1].GetDouble())
                    : (0.6f, 1.2f);
                Vector3 velMin = EnvironmentalFx.OptionalVec3(p, "velocity_min", new Vector3(-0.15f, 0.25f, -0.15f));
                Vector3 velMax = EnvironmentalFx.OptionalVec3(p, "velocity_max", new Vector3(0.15f, 0.65f, 0.15f));
                Vector3 accel = EnvironmentalFx.OptionalVec3(p, "acceleration", Vector3.Zero);
                Vector3 localOffset = EnvironmentalFx.OptionalVec3(p, "offset", Vector3.Zero);
                float flipbookFps = EnvironmentalFx.OptionalFloat(p, "flipbook_fps", 0f);
                PresentationParticleSizeMode sizeMode = p.TryGetProperty("size_mode", out JsonElement smEl) && smEl.GetString() == "screen"
                    ? PresentationParticleSizeMode.Screen
                    : PresentationParticleSizeMode.World;
                PresentationParticleBlendMode blend = p.TryGetProperty("blend", out JsonElement bEl) && bEl.GetString() == "additive"
                    ? PresentationParticleBlendMode.Additive
                    : PresentationParticleBlendMode.Alpha;
                float softness = EnvironmentalFx.OptionalFloat(p, "softness", 0f);
                bool backdrop = EnvironmentalFx.OptionalBool(p, "backdrop", false);

                PresentationParticleScalarKey[] sizeCurve = EnvironmentalFx.ParseSizeCurve(p);
                PresentationParticleColorKey[] colorCurve = EnvironmentalFx.ParseColorCurve(p);

                // Each reload's emitters get new IDs, so the Engine never mistakes one for the emitter it replaces.
                ulong logicalId = _ids.Emitters.Take();
                string signalId = $"tales.fx.preview.{_fxId}.{logicalId}";

                PreviewEmitter slot = new(
                    logicalId,
                    signalId,
                    visual,
                    spriteRef,
                    frameCount,
                    rate,
                    burst,
                    lifeMin,
                    lifeMax,
                    velMin,
                    velMax,
                    accel,
                    localOffset,
                    sizeCurve,
                    colorCurve,
                    flipbookFps,
                    maxParticles,
                    sizeMode,
                    blend,
                    softness,
                    backdrop);

                PresentationParticleDescriptor desc = BuildScaledDescriptor(slot, baseAnchor + localOffset);
                slot.Descriptor = desc;
                slot.Emitter = _engine.Presentation.CreateEmitter(desc);
                _emitters.Add(slot);
            }
        }

        if (root.TryGetProperty("lights", out JsonElement lList) && lList.ValueKind == JsonValueKind.Array)
        {
            ulong nextLightId = _previewLightIds.First;
            foreach (JsonElement l in lList.EnumerateArray())
            {
                string colorHex = l.TryGetProperty("color", out JsonElement cEl) && cEl.ValueKind == JsonValueKind.String
                    ? cEl.GetString() ?? "#ffaa44"
                    : "#ffaa44";
                Vector3 color = EnvironmentalFx.ParseRgb(colorHex);
                float intensity = EnvironmentalFx.OptionalFloat(l, "intensity", 1.5f);
                float range = EnvironmentalFx.OptionalFloat(l, "range", 4.0f);
                Vector3 localOffset = EnvironmentalFx.OptionalVec3(l, "offset", new Vector3(0f, 0.5f, 0f));
                float flickerSpeed = EnvironmentalFx.OptionalFloat(l, "flicker_speed", 0f);
                float flickerAmount = EnvironmentalFx.OptionalFloat(l, "flicker_amount", 0f);

                ulong lightId = nextLightId++;
                _previewLightIds.CheckUsedTo(nextLightId);
                Light handle = _engine.Graphics.CreateLight(
                    EnvironmentalFx.PointLightRequest(lightId, enabled: true, baseAnchor + localOffset, color, intensity, range));
                _lights.Add(new PreviewLight(handle, lightId, color, intensity, range, localOffset, flickerSpeed, flickerAmount, (float)((lightId - _previewLightIds.First + 1) * 1.17)));
            }
        }

        // Optional floor decals if an active ModuleSet can resolve the decal asset texture.
        if (activeSet?.Rules is { } rules && textureFor is not null && root.TryGetProperty("decals", out JsonElement dList) && dList.ValueKind == JsonValueKind.Array)
        {
            ulong nextDecalId = _previewDecalIds.First;
            foreach (JsonElement d in dList.EnumerateArray())
            {
                if (!d.TryGetProperty("asset", out JsonElement assetEl) || assetEl.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                string assetId = assetEl.GetString()!;
                Definition? assetDef = rules.Find(DefinitionTypes.Asset, assetId, out _);
                if (assetDef is null || textureFor(activeSet, assetDef) is not RenderResource tex)
                {
                    continue;
                }

                Vector3 size = EnvironmentalFx.OptionalVec3(d, "size", new Vector3(0.9f, 0.5f, 0.9f));
                Vector3 localOffset = EnvironmentalFx.OptionalVec3(d, "offset", Vector3.Zero);
                Color color = EnvironmentalFx.ParseColor(d, "color", new Color(1f, 1f, 1f, 1f));
                Vector3 emission = d.TryGetProperty("emission", out JsonElement emEl) && emEl.ValueKind == JsonValueKind.String
                    ? EnvironmentalFx.ParseRgb(emEl.GetString()!) * EnvironmentalFx.OptionalFloat(d, "emission_intensity", 1f)
                    : Vector3.Zero;
                float yawRad = EnvironmentalFx.OptionalFloat(d, "rotation", 0f) * MathF.PI / 180f;
                ulong decalId = nextDecalId++;
                _previewDecalIds.CheckUsedTo(nextDecalId);
                // Placed when the stage shows, once the scene it replaces has let go of the decal image.
                _waitingDecals.Add((tex, assetDef.QualifiedId, new DecalRequest(
                    decalId,
                    new Vector3(baseAnchor.X, 0.02f, baseAnchor.Z) + localOffset,
                    Quaternion.CreateFromAxisAngle(Vector3.UnitY, yawRad),
                    size,
                    new Vector4(0f, 0f, 1f, 1f),
                    color,
                    0.85f,
                    0f,
                    emission,
                    AngleFalloff: true,
                    OnVegetation: false,
                    OnAnimatedMeshes: false,
                    LifeSeconds: 0f,
                    FadeSeconds: 0f,
                    Atlas: new DecalAtlasRequest(tex, default, default))));
            }
        }
    }

    /// <summary>Places the preview's decals that wait on the view's decal image.</summary>
    private void PlaceWaitingDecals()
    {
        for (int index = 0; index < _waitingDecals.Count; index++)
        {
            (RenderResource texture, string image, DecalRequest request) = _waitingDecals[index];
            if (_fx.Decals.Place(request.Id, texture, image))
            {
                _engine.CameraView.SetDecal(request);
                _activeDecals.Add(request.Id);
                _waitingDecals.RemoveAt(index--);
            }
        }
    }

    private PresentationParticleDescriptor BuildScaledDescriptor(PreviewEmitter slot, Vector3 worldPos)
    {
        float scale = _timeScale;
        bool paused = scale <= 0.001f;
        float effScale = paused ? 0.05f : scale;
        float rate = paused ? 0f : slot.BaseRate * effScale;
        uint burst = paused ? 0u : slot.BaseBurst;
        float lifeMin = Math.Clamp(slot.BaseLifeMin / effScale, 0.05f, 20f);
        float lifeMax = Math.Clamp(slot.BaseLifeMax / effScale, lifeMin, 25f);
        Vector3 velMin = slot.BaseVelMin * effScale;
        Vector3 velMax = slot.BaseVelMax * effScale;
        Vector3 accel = slot.BaseAccel * (effScale * effScale);
        float flipbookFps = slot.BaseFlipbookFps * effScale;

        return new PresentationParticleDescriptor(
            slot.LogicalId,
            slot.SignalId,
            new PresentationAnchor(PresentationAnchorKind.World, worldPos, 0, Vector3.Zero),
            slot.Visual,
            slot.SpriteRef,
            slot.FrameCount,
            rate,
            burst,
            lifeMin,
            lifeMax,
            velMin,
            velMax,
            accel,
            slot.SizeCurve,
            slot.ColorCurve,
            flipbookFps,
            slot.LogicalId,
            slot.MaxParticles,
            Visible: true,
            HasCollision: false,
            new PresentationParticleCollision(),
            ReadOnlyMemory<PresentationParticleCollisionVolume>.Empty,
            slot.SizeMode,
            slot.Blend,
            slot.Softness,
            slot.Backdrop);
    }

    private void ApplyTimeScaleToEmitters()
    {
        Vector3 anchor = CurrentFxAnchor();
        foreach (PreviewEmitter slot in _emitters)
        {
            PresentationParticleDescriptor desc = BuildScaledDescriptor(slot, anchor + slot.LocalOffset);
            slot.Descriptor = desc;
            _engine.Presentation.UpdateEmitter(slot.Emitter, desc);
        }
    }

    private void UpdateAnchorsForStage()
    {
        Vector3 anchor = CurrentFxAnchor();
        foreach (PreviewEmitter slot in _emitters)
        {
            PresentationParticleDescriptor desc = BuildScaledDescriptor(slot, anchor + slot.LocalOffset);
            slot.Descriptor = desc;
            _engine.Presentation.UpdateEmitter(slot.Emitter, desc);
        }

        foreach (PreviewLight light in _lights)
        {
            Vector3 pos = anchor + light.LocalOffset;
            float intensity = ComputeLightIntensity(light);
            _engine.Graphics.UpdateLight(new LightUpdateRequest(
                light.Handle,
                EnvironmentalFx.PointLightRequest(light.LightId, enabled: true, pos, light.Color, intensity, light.Range)));
        }
    }

    private void ApplyStageCamera(Camera camera)
    {
        (CameraPose pose, double fov) = _stageMode switch
        {
            "first_person" => (new CameraPose(new Vector3(0f, 0.78f, 1.85f), -8, 0), 58.0),
            "side_view" => (new CameraPose(new Vector3(0f, 0.92f, 2.75f), -10, 0), 52.0),
            "tactical" => (new CameraPose(new Vector3(0f, 2.65f, 2.15f), -48, 0), 50.0),
            _ => (new CameraPose(new Vector3(0f, 1.02f, 2.15f), -18, 0), 56.0),
        };

        CameraDescriptor desc = new(
            pose,
            CameraBasisMode.Derived,
            default,
            new CameraProjection(CameraProjectionKind.Perspective, fov, 0, 0.05, 48),
            CameraViewports.Full);
        _engine.CameraView.UpdateCamera(new CameraUpdateRequest(camera, desc));
    }

    private void ApplyStageEnvironment()
    {
        _engine.CameraView.SetBackgroundColor(new SetBackgroundColorRequest(new Color(0.014f, 0.016f, 0.024f, 1f)));
        _engine.CameraView.SetFog(new FogRequest(FogMode.Linear, new Color(0.018f, 0.02f, 0.03f, 1f), 3.8f, 10.5f, 0f));
        _engine.CameraView.SetBloom(new BloomRequest(_bloomThreshold, _bloomIntensity));
        _engine.CameraView.SetWind(new WindRequest(Vector2.UnitX, 0.35f, 0.15f));
        if (_stageHemisphere is not null)
        {
            _engine.Graphics.UpdateLight(new LightUpdateRequest(_stageHemisphere, StageHemisphereRequest(enabled: true)));
        }

        if (_stageRimLight is not null)
        {
            _engine.Graphics.UpdateLight(new LightUpdateRequest(_stageRimLight, StageRimLightRequest(enabled: true)));
        }
    }

    private void ClearPreviewObjects()
    {
        foreach (PreviewEmitter slot in _emitters)
        {
            slot.Emitter?.Dispose();
        }

        _emitters.Clear();

        foreach (PreviewLight light in _lights)
        {
            light.Handle.Dispose();
        }

        _lights.Clear();

        foreach (ulong decalId in _activeDecals)
        {
            _engine.CameraView.RemoveDecal(new DecalRemoval(decalId));
            _fx.Decals.Removed(decalId);
        }

        _activeDecals.Clear();
        _waitingDecals.Clear();

        _retiredResources.AddRange(_ownedResources);
        _ownedResources.Clear();
    }

    private void EnsureStageResources()
    {
        if (_floorApp is not null)
        {
            return;
        }

        IGraphicsService g = _engine.Graphics;
        _floorMat = g.CreateMaterial(new MaterialRequest(new Color(0.11f, 0.11f, 0.14f, 1f), default, 0.88f, new Color(1, 1, 1, 1), Vector3.Zero, 0, false));
        _wallMat = g.CreateMaterial(new MaterialRequest(new Color(0.08f, 0.085f, 0.11f, 1f), default, 0.94f, new Color(1, 1, 1, 1), Vector3.Zero, 0, false));
        _pedestalMat = g.CreateMaterial(new MaterialRequest(new Color(0.19f, 0.18f, 0.21f, 1f), default, 0.78f, new Color(1, 1, 1, 1), Vector3.Zero, 0, false));
        _casterMat = g.CreateMaterial(new MaterialRequest(new Color(0.22f, 0.34f, 0.50f, 1f), default, 0.65f, new Color(1, 1, 1, 1), new Vector3(0.12f, 0.22f, 0.35f), 0.15f, false));
        _targetMat = g.CreateMaterial(new MaterialRequest(new Color(0.46f, 0.20f, 0.20f, 1f), default, 0.65f, new Color(1, 1, 1, 1), new Vector3(0.32f, 0.10f, 0.10f), 0.15f, false));
        _gridMat = g.CreateMaterial(new MaterialRequest(new Color(0.20f, 0.22f, 0.28f, 1f), default, 0.9f, new Color(1, 1, 1, 1), Vector3.Zero, 0, false) with { Unlit = true });

        _floorMesh = BoxMesh.Create(g, _floorMat);
        _wallMesh = BoxMesh.Create(g, _wallMat);
        _pedestalMesh = BoxMesh.Create(g, _pedestalMat);
        _casterMesh = BoxMesh.Create(g, _casterMat);
        _targetMesh = BoxMesh.Create(g, _targetMat);
        _gridMesh = BoxMesh.Create(g, _gridMat);

        _floorApp = g.CreateMeshAppearance(_floorMesh);
        _wallApp = g.CreateMeshAppearance(_wallMesh);
        _pedestalApp = g.CreateMeshAppearance(_pedestalMesh);
        _casterApp = g.CreateMeshAppearance(_casterMesh);
        _targetApp = g.CreateMeshAppearance(_targetMesh);
        _gridApp = g.CreateMeshAppearance(_gridMesh);

        _stageHemisphere = g.CreateLight(StageHemisphereRequest(enabled: false));
        _stageRimLight = g.CreateLight(StageRimLightRequest(enabled: false));
    }

    private LightRequest StageHemisphereRequest(bool enabled) =>
        new(
            _stageHemisphereLightId,
            false,
            0,
            new LightDescriptor(
                LightKind.Hemisphere,
                new Vector3(0.42f, 0.46f, 0.58f),
                0.32f,
                enabled,
                Vector3.Zero,
                -Vector3.UnitY,
                false,
                0,
                0,
                0,
                0,
                LightShadowIntent.Disabled,
                0,
                0,
                false,
                new Vector3(0.18f, 0.16f, 0.20f)));

    private LightRequest StageRimLightRequest(bool enabled) =>
        EnvironmentalFx.PointLightRequest(
            _stageRimLightId,
            enabled,
            new Vector3(0f, 1.95f, 1.45f),
            new Vector3(0.68f, 0.74f, 0.88f),
            0.55f,
            6.5f);

    private static string NormalizeStage(string stage)
    {
        string normalized = stage.Trim().ToLowerInvariant().Replace('-', '_');
        return ValidStages.Contains(normalized) ? normalized : "dungeon_cell";
    }

    private sealed class PreviewEmitter(
        ulong logicalId,
        string signalId,
        PresentationParticleVisual visual,
        RenderResourceReference spriteRef,
        ushort frameCount,
        float baseRate,
        uint baseBurst,
        float baseLifeMin,
        float baseLifeMax,
        Vector3 baseVelMin,
        Vector3 baseVelMax,
        Vector3 baseAccel,
        Vector3 localOffset,
        PresentationParticleScalarKey[] sizeCurve,
        PresentationParticleColorKey[] colorCurve,
        float baseFlipbookFps,
        uint maxParticles,
        PresentationParticleSizeMode sizeMode,
        PresentationParticleBlendMode blend,
        float softness,
        bool backdrop)
    {
        public ulong LogicalId { get; } = logicalId;
        public string SignalId { get; } = signalId;
        public PresentationParticleVisual Visual { get; } = visual;
        public RenderResourceReference SpriteRef { get; } = spriteRef;
        public ushort FrameCount { get; } = frameCount;
        public float BaseRate { get; } = baseRate;
        public uint BaseBurst { get; } = baseBurst;
        public float BaseLifeMin { get; } = baseLifeMin;
        public float BaseLifeMax { get; } = baseLifeMax;
        public Vector3 BaseVelMin { get; } = baseVelMin;
        public Vector3 BaseVelMax { get; } = baseVelMax;
        public Vector3 BaseAccel { get; } = baseAccel;
        public Vector3 LocalOffset { get; } = localOffset;
        public PresentationParticleScalarKey[] SizeCurve { get; } = sizeCurve;
        public PresentationParticleColorKey[] ColorCurve { get; } = colorCurve;
        public float BaseFlipbookFps { get; } = baseFlipbookFps;
        public uint MaxParticles { get; } = maxParticles;
        public PresentationParticleSizeMode SizeMode { get; } = sizeMode;
        public PresentationParticleBlendMode Blend { get; } = blend;
        public float Softness { get; } = softness;
        public bool Backdrop { get; } = backdrop;
        public PresentationEmitter Emitter { get; set; } = null!;
        public PresentationParticleDescriptor Descriptor { get; set; }
    }

    private sealed record PreviewLight(
        Light Handle,
        ulong LightId,
        Vector3 Color,
        float BaseIntensity,
        float Range,
        Vector3 LocalOffset,
        float FlickerSpeed,
        float FlickerAmount,
        float Phase);
}
