using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rusty.Engine;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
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
    private readonly ulong _stageFloorObject;
    private readonly ulong _stageWallObject;
    private readonly ulong _stageLeftWallObject;
    private readonly ulong _stageRightWallObject;
    private readonly ulong _stagePedestalObject;
    private readonly ulong _stageCasterDummyObject;
    private readonly ulong _stageTargetDummyObject;
    private readonly IdBlock _gridIds;
    private readonly IdRun _previewObjectIds;
    private readonly IdRun _previewLightIds;
    private readonly ulong _stageHemisphereLightId;
    private readonly ulong _stageRimLightId;
    private readonly IdRun _previewDecalIds;
    private readonly FxIds _previewIds;

    private static readonly HashSet<string> ValidStages =
        ["dungeon_cell", "first_person", "side_view", "tactical"];

    private readonly IEngineContext _engine;
    private readonly EnvironmentalFx _fx;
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

    private FxRecipe? _recipe;
    private List<string> _missing = [];
    private RuleSet? _rules;
    private Func<Definition, RenderResource?> _textureFor = _ => null;
    private FxInstance? _shown;
    private List<FxDecal> _decals = [];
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
        _previewObjectIds = new IdRun(ids.Objects.Reserve(64));
        _previewLightIds = new IdRun(ids.Lights.Reserve(32));
        _previewDecalIds = new IdRun(ids.Decals.Reserve(256));
        // Each reload's emitters get new IDs, so the Engine never mistakes one for the emitter it replaces.
        _previewIds = new FxIds(_previewObjectIds.Take, ids.Emitters.Take, _previewLightIds.Take, _previewDecalIds.Take);
        _fx = fx;
    }

    public bool IsActive { get; private set; }
    public string? FxId => _recipe?.Id;
    public string StageMode => _stageMode;
    public float TimeScale => _timeScale;
    public float BloomIntensity => _bloomIntensity;
    public float BloomThreshold => _bloomThreshold;
    public int TriggerCount => _triggerCount;
    public int ActiveEmitterCount => _shown?.Emitters.Count ?? 0;
    public int ActiveLightCount => _shown?.Lights.Count ?? 0;
    public int ActiveSpriteCount => _shown?.Sprites.Count ?? 0;
    public int ActiveDecalCount => _decals.Count;

    /// <summary>
    /// Loads or hot-reloads an editable FX JSON recipe onto the live Engine preview stage. Its pictures come
    /// from <paramref name="activeSet"/>; an ID without a module is one of <paramref name="module"/>'s, when given.
    /// </summary>
    public void SetPreview(
        string fxJson,
        string? stageMode = null,
        float? bloomIntensity = null,
        float? bloomThreshold = null,
        ModuleSet? activeSet = null,
        Func<ModuleSet, Definition, RenderResource?>? textureFor = null,
        string? module = null)
    {
        using JsonDocument doc = JsonDocument.Parse(fxJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException("FX preview payload must be a JSON object.");
        }

        JsonElement root = doc.RootElement;
        string id = root.TryGetProperty("id", out JsonElement idEl) ? idEl.GetString()! : "preview_fx";
        RuleSet? rules = activeSet?.Rules;
        List<string> missing = [];
        FxRecipe recipe = FxRecipe.Parse(
            id,
            root,
            rules,
            (path, text) =>
            {
                // A picture is an asset or, when there is none by that ID, a vignette, as a loaded recipe's references are.
                string qualified = module is null || text.Contains(':') ? text : $"{module}:{text}";
                Definition? named = rules?.Find(DefinitionTypes.Asset, qualified, out _) ?? rules?.Find(DefinitionTypes.Vignette, qualified, out _);
                Definition? picture = named is null ? null : rules!.PictureStill(named);
                if (picture is null)
                {
                    missing.Add(text);
                }

                return picture;
            });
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

        _recipe = recipe;
        _missing = missing;
        _rules = rules;
        _textureFor = activeSet is not null && textureFor is not null ? asset => textureFor(activeSet, asset) : _ => null;
        _fxName = root.TryGetProperty("name", out JsonElement nameEl) ? nameEl.GetString() : id;
        _duration = recipe.DurationSeconds is > 0.05f ? recipe.DurationSeconds.Value : 0.6f;
        _hasBurstLayer = recipe.Particles.Any(layer => layer.Burst);
        _isProjectileLike = id.Contains("trail", StringComparison.OrdinalIgnoreCase)
            || id.Contains("bolt", StringComparison.OrdinalIgnoreCase)
            || id.Contains("projectile", StringComparison.OrdinalIgnoreCase);

        IsActive = true;
        EnsureStageResources();
        _cycleElapsed = 0;
        Rebuild(recipe);
        ApplyStageEnvironment();
        _triggerCount++;
    }

    public void SetStage(string stageMode)
    {
        _stageMode = NormalizeStage(stageMode);
        if (IsActive && _recipe is FxRecipe recipe)
        {
            // Another stage puts the fx elsewhere, its floor decals and its sprites' footing included.
            Rebuild(recipe);
        }
    }

    public void SetTimeScale(float scale)
    {
        _timeScale = Math.Clamp(scale, 0f, 4f);
        if (_shown is FxInstance shown && _recipe is FxRecipe recipe)
        {
            for (int index = 0; index < shown.Emitters.Count; index++)
            {
                shown.Emitters[index].Play(AtSpeed(recipe.Particles[index], _timeScale));
            }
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
    public void Trigger()
    {
        if (!IsActive || _recipe is null)
        {
            return;
        }

        _cycleElapsed = 0;
        _triggerCount++;
        Rebuild(_recipe);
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

    /// <summary>The place in its animation each animated sprite shows now.</summary>
    internal IReadOnlyList<int> SpriteFrames =>
        _shown?.Sprites.Select(sprite => sprite.Animation?.Chosen).OfType<int>().ToList() ?? [];

    /// <summary>The recipe on show, with its pictures and frame counts resolved.</summary>
    internal FxRecipe? Recipe => _recipe;

    /// <summary>Leaves FX preview mode and disposes all preview emitters/lights/decals.</summary>
    public void Clear()
    {
        if (!IsActive)
        {
            return;
        }

        IsActive = false;
        _recipe = null;
        _missing = [];
        _rules = null;
        _textureFor = _ => null;
        _fxName = null;
        ClearShown();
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

        PlaceShown();
        _shown?.EmitSprites(facts);
    }

    /// <summary>Advances lights, sprites, burst auto-replay and projectile motion; true when the scene must be shown again.</summary>
    public bool Tick(double deltaSeconds) =>
        IsActive && _timeScale > 0.001f && AdvanceInternal(deltaSeconds * _timeScale);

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
            ["fxId"] = FxId,
            ["fxName"] = _fxName,
            ["stage"] = _stageMode,
            ["timeScale"] = Math.Round(_timeScale, 3),
            ["bloomIntensity"] = Math.Round(_bloomIntensity, 3),
            ["bloomThreshold"] = Math.Round(_bloomThreshold, 3),
            ["triggerCount"] = _triggerCount,
            ["emitters"] = ActiveEmitterCount,
            ["sprites"] = ActiveSpriteCount,
            ["lights"] = ActiveLightCount,
            ["decals"] = ActiveDecalCount,
            ["isBurst"] = _hasBurstLayer,
            ["missing"] = new JsonArray(_missing.Select(text => (JsonNode)text).ToArray()),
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

    /// <summary>Moves the preview on; true when its sprites were replaced, moved or turned to another frame.</summary>
    private bool AdvanceInternal(double dt)
    {
        _elapsedSeconds += dt;
        _cycleElapsed += dt;

        // Auto-replay burst FX smoothly on the preview stage so artists can watch repeated bursts hands-free.
        double replayInterval = Math.Max(_duration + 0.95, 1.65);
        bool replayed = _hasBurstLayer && _cycleElapsed >= replayInterval && _recipe is not null;
        if (replayed)
        {
            _cycleElapsed = 0;
            _triggerCount++;
            Rebuild(_recipe!);
        }

        PlaceShown();
        bool turned = _shown?.ShowSpritesAt(_cycleElapsed) ?? false;
        return turned || (ActiveSpriteCount > 0 && (replayed || Flies));
    }

    /// <summary>Whether the fx flies from the caster to the target on this stage.</summary>
    private bool Flies => _isProjectileLike && (_stageMode is "side_view" or "tactical");

    private void PlaceShown() =>
        _shown?.Place(CurrentFxAnchor(), visible: true, _elapsedSeconds, _hasBurstLayer ? FlashStrength() : 1f);

    /// <summary>A burst's lights flash on impact and ease off over its duration.</summary>
    private float FlashStrength()
    {
        float t = (float)Math.Clamp(_cycleElapsed / Math.Max(_duration, 0.2f), 0.0, 1.0);
        return 0.2f + (0.8f * MathF.Pow(1f - t, 1.4f));
    }

    private Vector3 CurrentFxAnchor()
    {
        if (Flies)
        {
            // Fly smoothly from caster (-0.95) to target (+0.95) over 0.85s with a subtle ballistic arc.
            float cycle = (float)((_cycleElapsed % 1.15) / 0.85);
            float t = Math.Clamp(cycle, 0f, 1f);
            float x = -0.95f + (1.90f * t);
            float arc = 4f * t * (1f - t) * 0.28f;
            return new Vector3(x, 0.52f + arc, 0f);
        }

        // A burst hits the target dummy on the side facing the camera.
        return _stageMode switch
        {
            "first_person" => new Vector3(0f, 0.42f, -0.35f),
            "side_view" => _hasBurstLayer ? new Vector3(1.02f, 0.45f, 0.55f) : new Vector3(0f, 0.35f, 0f),
            "tactical" => _hasBurstLayer ? new Vector3(1.02f, 0.42f, 0.55f) : new Vector3(0f, 0.22f, 0f),
            _ => new Vector3(0f, 0.22f, 0f), // dungeon_cell above pedestal
        };
    }

    private void Rebuild(FxRecipe recipe)
    {
        ClearShown();
        _previewObjectIds.Restart();
        _previewLightIds.Restart();
        _previewDecalIds.Restart();

        // The dungeon cell shows an area's or prefab's fx, which stands on the floor; the other stages show a combatant's.
        Vector2 pivot = _stageMode == "dungeon_cell" ? FxBuilder.Standing : FxBuilder.Centred;
        Vector3 anchor = CurrentFxAnchor();
        FxRecipe played = recipe with { Particles = [.. recipe.Particles.Select(layer => AtSpeed(layer, _timeScale))] };
        _shown = _fx.Builder.Build(played, _rules, _textureFor, _previewIds, anchor, visible: true, pivot, spriteOrder: 10);
        _shown.ShowSpritesAt(_cycleElapsed);
        _decals = _shown.TakeDecals();
        foreach (FxDecal decal in _decals)
        {
            decal.Place(new Vector3(anchor.X, 0.02f, anchor.Z) + decal.Offset);
        }
    }

    /// <summary>The layer in slow motion, or holding still at 0.</summary>
    private static FxParticleLayer AtSpeed(FxParticleLayer layer, float speed)
    {
        bool paused = speed <= 0.001f;
        float scale = paused ? 0.05f : speed;
        float lifetimeMin = Math.Clamp(layer.LifetimeMin / scale, 0.05f, 20f);
        return layer with
        {
            Rate = paused ? 0f : layer.Rate * scale,
            BurstCount = paused ? 0u : layer.BurstCount,
            LifetimeMin = lifetimeMin,
            LifetimeMax = Math.Clamp(layer.LifetimeMax / scale, lifetimeMin, 25f),
            VelocityMin = layer.VelocityMin * scale,
            VelocityMax = layer.VelocityMax * scale,
            Acceleration = layer.Acceleration * (scale * scale),
            FlipbookFps = layer.FlipbookFps * scale,
        };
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

    private void ClearShown()
    {
        _shown?.Retire(_retiredResources);
        _shown = null;
        foreach (FxDecal decal in _decals)
        {
            decal.Remove();
        }

        _decals.Clear();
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
}
