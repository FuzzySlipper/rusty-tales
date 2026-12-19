using RustyTales.Core.Domains;
using System.Globalization;
using System.IO.Compression;
using System.Numerics;
using System.Text.Json;
using Rusty.Engine;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Presentation.Scene;

namespace RustyTales.Presentation;

/// <summary>
/// Realizes declarative environmental FX and area atmospheres in <c>SceneView</c>:
/// distance fog, bloom, wind, weather precipitation, looping particle emitters
/// (<see cref="IPresentationService.CreateEmitter"/>), emissive/additive/wind-swaying FX sprites
/// (<see cref="SpriteMaterialDescriptor"/>), dynamic flickering point lights, and projected decals.
/// </summary>
public sealed class EnvironmentalFx : IDisposable
{
    /// <summary>The floor's height under a cell of the area showing, for areas whose floors rise and fall.</summary>
    private Func<int, int, float>? _floor;
    private readonly IEngineContext _engine;
    private readonly IdBlock _emitterIds;
    private readonly IdBlock _spriteIds;
    private readonly IdBlock _lightIds;
    private readonly IdBlock _decalIds;
    private readonly List<FxInstance> _instances = [];
    private readonly List<ulong> _activeDecals = [];
    private readonly List<IDisposable> _ownedResources = [];
    private readonly List<IDisposable> _retiredResources = [];
    private RenderResource? _softDotTexture;
    private RenderResource? _pixelSquareTexture;
    private string? _areaKey;
    private string? _atmosphereKey;
    private bool _atmosphereApplied;
    private string? _atmosphereArea;
    private double _elapsedSeconds;

    // Fog and bloom as last sent, and the ease a script's set_atmosphere transition runs toward new values.
    private FogRequest? _fogShown;
    private BloomRequest? _bloomShown;
    private FogRequest? _fogFrom;
    private FogRequest? _fogTo;
    private BloomRequest? _bloomFrom;
    private BloomRequest? _bloomTo;
    private double _easeSeconds;
    private double _easeElapsed;

    /// <summary>The camera's one decal image, which every decal the scene places goes through.</summary>
    internal DecalImage Decals { get; }

    public EnvironmentalFx(IEngineContext engine, SceneIds ids)
    {
        _engine = engine;
        Decals = new DecalImage(engine);
        // An area's fx number their emitters, sprites, lights and decals from the start of these blocks each time it is built.
        _emitterIds = ids.Emitters.Reserve(10_000);
        _spriteIds = ids.Objects.Reserve(10_000);
        _lightIds = ids.Lights.Reserve(700);
        _decalIds = ids.Decals.Reserve(10_000);
    }

    /// <summary>
    /// Applies the area's atmosphere (fog, bloom, wind, precipitation) and builds/updates
    /// all area, cell, and prop environmental FX instances for the current exploration frame.
    /// </summary>
    public void Show(
        RuleSet rules,
        ModuleSet set,
        CampaignRunner runner,
        Definition area,
        string areaKey,
        Func<ModuleSet, Definition, RenderResource?> textureFor,
        bool dark,
        AreaLighting lighting,
        List<AppearanceFact> facts,
        Func<int, int, float>? floor = null,
        bool suppressFog = false,
        AreaSky? sky = null,
        double transition = 0)
    {
        _floor = floor;
        AtmosphereOverride? runtime = runner.State.Features.AtmosphereOverrides.GetValueOrDefault(area.QualifiedId);
        ResolvedAreaAtmosphere resolved = AreaAtmosphereResolver.Resolve(area, runner.State.Campaign, sky, runtime);
        if (_atmosphereArea != area.QualifiedId)
        {
            // Another area: its atmosphere shows at once, and a fade the last one started ends here.
            _atmosphereArea = area.QualifiedId;
            transition = 0;
            FinishEase();
        }

        ApplyAtmosphere(resolved, areaKey, suppressFog, transition);

        // A script's set_decal stamps are built with the area's own fx, so they share its decal atlas.
        List<(string Key, ScriptDecal Decal)> stamps = ScriptDecalsIn(runner, area);
        string buildKey = stamps.Count == 0
            ? areaKey
            : $"{areaKey}|{string.Join(";", stamps.Select(stamp => $"{stamp.Key}={stamp.Decal}"))}";
        if (_areaKey != buildKey)
        {
            ClearInstances();
            _areaKey = buildKey;
            BuildInstances(rules, set, area, resolved, textureFor, stamps);
        }

        Vector3 partyAnchor = new(runner.State.X + 0.5f, _floor?.Invoke(runner.State.X, runner.State.Y) ?? 0f, runner.State.Y + 0.5f);
        ulong spriteObjectId = _spriteIds.First;

        foreach (FxInstance instance in _instances)
        {
            bool visible = instance.Kind switch
            {
                InstanceKind.AreaAmbient => true,
                InstanceKind.CellFx => !dark && runner.Grid.IsCellFxVisible(area, instance.CellIndex, instance.FxIndex) && runner.Lighting.IsCellVisible(instance.CellX, instance.CellY, lighting),
                InstanceKind.PropFx => !dark && runner.Grid.IsCellPropVisible(area, instance.CellIndex) && runner.Lighting.IsCellVisible(instance.CellX, instance.CellY, lighting),
                InstanceKind.ScriptDecal => !dark && runner.Lighting.IsCellVisible(instance.CellX, instance.CellY, lighting),
                _ => false,
            };

            Vector3 anchor = instance.Kind == InstanceKind.AreaAmbient
                ? partyAnchor + instance.Offset
                : instance.BasePosition + instance.Offset;

            instance.UpdateState(_engine, anchor, visible, _elapsedSeconds, ref spriteObjectId, facts);
        }

        _spriteIds.CheckUsedTo(spriteObjectId);
    }

    /// <summary>Advances flickering lights and animated FX sprite playbacks; returns true when a sprite frame changed.</summary>
    public bool Tick(PlaybackFrames frames, double deltaSeconds)
    {
        _elapsedSeconds += deltaSeconds;
        bool changed = StepEase(deltaSeconds);
        foreach (FxInstance instance in _instances)
        {
            changed |= instance.Tick(_engine, frames, _elapsedSeconds);
            instance.PlaceWaitingDecals(_engine);
        }

        return changed;
    }

    /// <summary>Clears all environmental FX emitters, lights, decals, sprites, and resets area atmosphere.</summary>
    public void Clear()
    {
        ClearInstances();
        _areaKey = null;
        _atmosphereArea = null;
        if (_atmosphereApplied || _easeSeconds > 0)
        {
            // Includes a fade out to clear air still running: the next scene starts clear.
            ResetAtmosphere();
        }
    }

    /// <summary>Releases retired FX sprite resources in reverse creation order once a snapshot without them has published.</summary>
    public void ReleaseRetired()
    {
        for (int index = _retiredResources.Count - 1; index >= 0; index--)
        {
            if (_retiredResources[index] is SpritePlayback)
            {
                _retiredResources[index].Dispose();
            }
        }

        for (int index = _retiredResources.Count - 1; index >= 0; index--)
        {
            if (_retiredResources[index] is not SpritePlayback)
            {
                _retiredResources[index].Dispose();
            }
        }

        _retiredResources.Clear();
    }

    public void Dispose()
    {
        Clear();
        ReleaseRetired();
        _softDotTexture?.Dispose();
        _softDotTexture = null;
        _pixelSquareTexture?.Dispose();
        _pixelSquareTexture = null;
    }

    private void ApplyAtmosphere(ResolvedAreaAtmosphere resolved, string areaKey, bool suppressFog, double transition)
    {
        string key = resolved.HasAny
            ? $"{areaKey}|{suppressFog}|{resolved.ResolvedFogColor ?? ""}|{resolved.Fog?.GetRawText()}|{resolved.Bloom?.GetRawText()}|{resolved.Wind?.GetRawText()}|{resolved.Precipitation?.GetRawText()}"
            : string.Empty;
        if (key == _atmosphereKey)
        {
            return;
        }

        _atmosphereKey = key;
        if (!resolved.HasAny)
        {
            if (_atmosphereApplied && transition > 0)
            {
                // A script cleared the last of the atmosphere over time: fog and bloom ease out to clear air.
                _atmosphereApplied = false;
                StartEase(NoFog, NoBloom, transition);
                _engine.CameraView.SetWind(new WindRequest(Vector2.UnitX, 0f, 0f));
                _engine.CameraView.SetPrecipitation(new PrecipitationRequest(0, PrecipitationShape.Flake, Vector3.Zero, 0.01f, 0f, new Color(1, 1, 1, 0), false, 1f, 1f, 0f));
            }
            else if (_atmosphereApplied)
            {
                ResetAtmosphere();
                _atmosphereKey = key;
            }

            return;
        }

        _atmosphereApplied = true;

        FogRequest fogTarget;
        if (!suppressFog && resolved.Fog is JsonElement fog)
        {
            FogMode mode = fog.GetProperty("mode").GetString() switch
            {
                "linear" => FogMode.Linear,
                "exponential" => FogMode.Exponential,
                "exponential_squared" => FogMode.ExponentialSquared,
                _ => FogMode.Off,
            };
            Color color = !string.IsNullOrWhiteSpace(resolved.ResolvedFogColor)
                ? ParseHexColor(resolved.ResolvedFogColor)
                : new Color(0.08f, 0.08f, 0.11f, 1f);
            float start = OptionalFloat(fog, "start", 2f);
            float end = OptionalFloat(fog, "end", 10f);
            float density = OptionalFloat(fog, "density", 0.12f);
            fogTarget = new FogRequest(mode, color, start, end, density);
        }
        else
        {
            fogTarget = NoFog;
        }

        BloomRequest bloomTarget = resolved.Bloom is JsonElement bloom
            ? new BloomRequest(OptionalFloat(bloom, "threshold", 1.05f), OptionalFloat(bloom, "intensity", 0.35f))
            : NoBloom;
        StartEase(fogTarget, bloomTarget, transition);

        if (resolved.Wind is JsonElement wind)
        {
            Vector2 dir = wind.TryGetProperty("direction", out JsonElement d)
                ? new Vector2((float)d[0].GetDouble(), (float)d[1].GetDouble())
                : Vector2.UnitX;
            if (dir.LengthSquared() < 1e-6f)
            {
                dir = Vector2.UnitX;
            }

            float strength = OptionalFloat(wind, "strength", 0f);
            float gust = OptionalFloat(wind, "gust", 0f);
            _engine.CameraView.SetWind(new WindRequest(dir, strength, gust));
        }
        else
        {
            _engine.CameraView.SetWind(new WindRequest(Vector2.UnitX, 0f, 0f));
        }

        if (resolved.Precipitation is JsonElement precip)
        {
            uint drops = (uint)Math.Max(0, precip.GetProperty("drops").GetInt32());
            PrecipitationShape shape = precip.TryGetProperty("shape", out JsonElement sh) && sh.GetString() == "streak"
                ? PrecipitationShape.Streak
                : PrecipitationShape.Flake;
            Vector3 vel = OptionalVec3(precip, "velocity", new Vector3(0f, -1.2f, 0f));
            float size = OptionalFloat(precip, "size", 0.03f);
            float streak = OptionalFloat(precip, "streak_seconds", 0f);
            Color color = ParseColor(precip, "color", new Color(0.86f, 0.9f, 1f, 0.55f));
            bool additive = OptionalBool(precip, "additive", false);
            float radius = OptionalFloat(precip, "radius", 6f);
            float height = OptionalFloat(precip, "height", 4f);
            float pixelSize = OptionalFloat(precip, "pixel_size", 0f);
            _engine.CameraView.SetPrecipitation(new PrecipitationRequest(drops, shape, vel, size, streak, color, additive, radius, height, pixelSize));
        }
        else
        {
            _engine.CameraView.SetPrecipitation(new PrecipitationRequest(0, PrecipitationShape.Flake, Vector3.Zero, 0.01f, 0f, new Color(1, 1, 1, 0), false, 1f, 1f, 0f));
        }
    }

    private void ResetAtmosphere()
    {
        _atmosphereApplied = false;
        _atmosphereKey = null;
        _easeSeconds = 0;
        SendFog(NoFog);
        SendBloom(NoBloom);
        _engine.CameraView.SetWind(new WindRequest(Vector2.UnitX, 0f, 0f));
        _engine.CameraView.SetPrecipitation(new PrecipitationRequest(0, PrecipitationShape.Flake, Vector3.Zero, 0.01f, 0f, new Color(1, 1, 1, 0), false, 1f, 1f, 0f));
    }

    private static readonly FogRequest NoFog = new(FogMode.Off, new Color(0, 0, 0, 1), 0, 0, 0);

    private static readonly BloomRequest NoBloom = new(1f, 0f);

    /// <summary>
    /// Sends <paramref name="fog"/> and <paramref name="bloom"/> at once, or eases toward them over
    /// <paramref name="seconds"/> from what is shown: clear air and no bloom when nothing has been sent yet.
    /// </summary>
    private void StartEase(FogRequest fog, BloomRequest bloom, double seconds)
    {
        if (seconds <= 0)
        {
            _easeSeconds = 0;
            SendFog(fog);
            SendBloom(bloom);
            return;
        }

        _fogFrom = _fogShown ?? NoFog;
        _bloomFrom = _bloomShown ?? NoBloom;
        _fogTo = fog;
        _bloomTo = bloom;
        _easeSeconds = seconds;
        _easeElapsed = 0;
    }

    /// <summary>Ends a running ease at its target.</summary>
    private void FinishEase()
    {
        if (_easeSeconds > 0 && _fogTo is FogRequest fog && _bloomTo is BloomRequest bloom)
        {
            _easeSeconds = 0;
            SendFog(fog);
            SendBloom(bloom);
        }
    }

    /// <summary>Moves a running ease on by <paramref name="deltaSeconds"/>; true when it sent new values.</summary>
    private bool StepEase(double deltaSeconds)
    {
        if (_easeSeconds <= 0 || _fogFrom is not FogRequest fogFrom || _fogTo is not FogRequest fogTo
            || _bloomFrom is not BloomRequest bloomFrom || _bloomTo is not BloomRequest bloomTo)
        {
            return false;
        }

        _easeElapsed = Math.Min(_easeSeconds, _easeElapsed + deltaSeconds);
        float t = (float)(_easeElapsed / _easeSeconds);
        t = t * t * (3f - (2f * t));
        SendFog(LerpFog(fogFrom, fogTo, t));
        SendBloom(new BloomRequest(
            float.Lerp(bloomFrom.Threshold, bloomTo.Threshold, t),
            float.Lerp(bloomFrom.Intensity, bloomTo.Intensity, t)));
        if (_easeElapsed >= _easeSeconds)
        {
            _easeSeconds = 0;
        }

        return true;
    }

    /// <summary>
    /// Fog part way from <paramref name="from"/> to <paramref name="to"/>. Falloff modes don't blend, so fog
    /// changing mode (or coming in from none) thickens from clear air in the new mode, and fog going away
    /// thins out in the old one.
    /// </summary>
    internal static FogRequest LerpFog(FogRequest from, FogRequest to, float t)
    {
        if (from.Mode != to.Mode)
        {
            from = to.Mode == FogMode.Off ? from : Clear(to);
            to = to.Mode == FogMode.Off ? Clear(from) : to;
        }

        Color color = new(
            float.Lerp(from.Color.R, to.Color.R, t),
            float.Lerp(from.Color.G, to.Color.G, t),
            float.Lerp(from.Color.B, to.Color.B, t),
            1f);
        FogMode mode = t >= 1f ? to.Mode : (from.Mode == FogMode.Off ? to.Mode : from.Mode);
        return new FogRequest(mode, color, float.Lerp(from.Start, to.Start, t), float.Lerp(from.End, to.End, t), float.Lerp(from.Density, to.Density, t));

        // The same fog with nothing in the air: no density, and a linear wall pushed out of sight.
        static FogRequest Clear(FogRequest fog) => fog with { Start = 400f, End = 500f, Density = 0f };
    }

    /// <summary>The fog and bloom last sent to the camera (none before the first), for checks.</summary>
    internal (FogRequest? Fog, BloomRequest? Bloom) Shown => (_fogShown, _bloomShown);

    private void SendFog(FogRequest fog)
    {
        _fogShown = fog;
        _engine.CameraView.SetFog(fog);
    }

    private void SendBloom(BloomRequest bloom)
    {
        _bloomShown = bloom;
        _engine.CameraView.SetBloom(bloom);
    }

    private static List<(string Key, ScriptDecal Decal)> ScriptDecalsIn(CampaignRunner runner, Definition area)
    {
        string prefix = area.QualifiedId + "@";
        return runner.State.Features.ScriptDecals
            .Where(entry => entry.Key.StartsWith(prefix, StringComparison.Ordinal))
            .OrderBy(entry => entry.Key, StringComparer.Ordinal)
            .Select(entry => (entry.Key, entry.Value))
            .ToList();
    }

    private void BuildInstances(
        RuleSet rules,
        ModuleSet set,
        Definition area,
        ResolvedAreaAtmosphere resolved,
        Func<ModuleSet, Definition, RenderResource?> textureFor,
        List<(string Key, ScriptDecal Decal)> stamps)
    {
        ulong nextEmitterId = _emitterIds.First;
        ulong nextLightId = _lightIds.First;
        ulong nextDecalId = _decalIds.First;

        if (resolved.FxOwner is Definition fxOwner && resolved.Fx is JsonElement areaFxList)
        {
            int fxIdx = 0;
            foreach (JsonElement _ in areaFxList.EnumerateArray())
            {
                Definition fxDef = rules.Reference(fxOwner, $"$.atmosphere.fx[{fxIdx}]");
                _instances.Add(BuildInstance(
                    rules,
                    set,
                    fxDef,
                    InstanceKind.AreaAmbient,
                    cellIndex: -1,
                    fxIndex: fxIdx,
                    cellX: 0,
                    cellY: 0,
                    basePos: Vector3.Zero,
                    offset: Vector3.Zero,
                    textureFor,
                    ref nextEmitterId,
                    ref nextLightId,
                    ref nextDecalId));
                fxIdx++;
            }
        }

        if (area.Json.TryGetProperty("cells", out JsonElement cells))
        {
            int cellIdx = 0;
            foreach (JsonElement cell in cells.EnumerateArray())
            {
                int cx = cell.GetProperty("at")[0].GetInt32();
                int cy = cell.GetProperty("at")[1].GetInt32();
                Vector3 cellPos = new(cx + 0.5f, _floor?.Invoke(cx, cy) ?? 0f, cy + 0.5f);

                if (cell.TryGetProperty("prop", out JsonElement prop) && prop.TryGetProperty("fx", out _))
                {
                    Definition fxDef = rules.Reference(area, $"$.cells[{cellIdx}].prop.fx");
                    _instances.Add(BuildInstance(
                        rules,
                        set,
                        fxDef,
                        InstanceKind.PropFx,
                        cellIdx,
                        fxIndex: 0,
                        cx,
                        cy,
                        cellPos,
                        Vector3.Zero,
                        textureFor,
                        ref nextEmitterId,
                        ref nextLightId,
                        ref nextDecalId));
                }

                if (cell.TryGetProperty("fx", out JsonElement fxList))
                {
                    int fxIdx = 0;
                    foreach (JsonElement entry in fxList.EnumerateArray())
                    {
                        Definition fxDef = rules.Reference(area, $"$.cells[{cellIdx}].fx[{fxIdx}].fx");
                        Vector3 offset = OptionalVec3(entry, "offset", Vector3.Zero);
                        _instances.Add(BuildInstance(
                            rules,
                            set,
                            fxDef,
                            InstanceKind.CellFx,
                            cellIdx,
                            fxIdx,
                            cx,
                            cy,
                            cellPos,
                            offset,
                            textureFor,
                            ref nextEmitterId,
                            ref nextLightId,
                            ref nextDecalId));
                        fxIdx++;
                    }
                }

                cellIdx++;
            }
        }

        foreach ((string _, ScriptDecal stamp) in stamps)
        {
            if (rules.Find(DefinitionTypes.Fx, stamp.Fx, out _) is not Definition fxDef)
            {
                continue;
            }

            Vector3 cellPos = new(stamp.X + 0.5f, _floor?.Invoke(stamp.X, stamp.Y) ?? 0f, stamp.Y + 0.5f);
            _instances.Add(BuildInstance(
                rules,
                set,
                fxDef,
                InstanceKind.ScriptDecal,
                cellIndex: -1,
                fxIndex: 0,
                stamp.X,
                stamp.Y,
                cellPos,
                Vector3.Zero,
                textureFor,
                ref nextEmitterId,
                ref nextLightId,
                ref nextDecalId,
                decalYaw: (float)stamp.Rotation));
        }

        _emitterIds.CheckUsedTo(nextEmitterId);
        _lightIds.CheckUsedTo(nextLightId);
        _decalIds.CheckUsedTo(nextDecalId);
    }

    private FxInstance BuildInstance(
        RuleSet rules,
        ModuleSet set,
        Definition fxDef,
        InstanceKind kind,
        int cellIndex,
        int fxIndex,
        int cellX,
        int cellY,
        Vector3 basePos,
        Vector3 offset,
        Func<ModuleSet, Definition, RenderResource?> textureFor,
        ref ulong nextEmitterId,
        ref ulong nextLightId,
        ref ulong nextDecalId,
        float? decalYaw = null)
    {
        // A set_decal stamp (decalYaw given) draws only the fx's decals, turned by decalYaw degrees.
        bool decalsOnly = decalYaw is not null;
        List<EmitterSlot> emitters = [];
        List<SpriteSlot> sprites = [];
        List<LightSlot> lights = [];
        List<DecalSlot> decals = [];

        JsonElement json = fxDef.Json;

        if (!decalsOnly && json.TryGetProperty("particles", out JsonElement particleList))
        {
            int pIdx = 0;
            foreach (JsonElement p in particleList.EnumerateArray())
            {
                string pPath = $"$.particles[{pIdx}]";
                PresentationParticleVisual visual = p.TryGetProperty("visual", out JsonElement v) && v.GetString() == "cube"
                    ? PresentationParticleVisual.Cube
                    : PresentationParticleVisual.Billboard;

                RenderResourceReference spriteRef = default;
                ushort frameCount = (ushort)Math.Clamp(OptionalInt(p, "frame_count", 1), 1, ushort.MaxValue);
                if (visual == PresentationParticleVisual.Billboard)
                {
                    if (p.TryGetProperty("sprite", out _) && rules.Reference(fxDef, $"{pPath}.sprite") is Definition spriteAsset
                        && textureFor(set, spriteAsset) is RenderResource customTex)
                    {
                        spriteRef = customTex;
                        if (!p.TryGetProperty("frame_count", out _) && Media.MediaOf(spriteAsset) == "sheet"
                            && spriteAsset.Json.TryGetProperty("frame_count", out JsonElement fc))
                        {
                            frameCount = (ushort)Math.Clamp(fc.GetInt32(), 1, ushort.MaxValue);
                        }
                    }
                    else
                    {
                        bool nearest = p.TryGetProperty("sampling", out JsonElement sm) && sm.GetString() == "nearest";
                        spriteRef = nearest ? GetPixelSquareTexture() : GetSoftDotTexture();
                    }
                }

                bool burstMode = p.TryGetProperty("mode", out JsonElement modeEl) && modeEl.GetString() == "burst";
                float rate = OptionalFloat(p, "rate", burstMode ? 0f : 10f);
                uint burst = (uint)Math.Max(0, OptionalInt(p, "burst", burstMode ? 12 : 0));
                uint maxParticles = (uint)Math.Clamp(OptionalInt(p, "max_particles", 32), 1, 1024);
                (float lifeMin, float lifeMax) = p.TryGetProperty("lifetime", out JsonElement life)
                    ? ((float)life[0].GetDouble(), (float)life[1].GetDouble())
                    : (0.6f, 1.2f);
                Vector3 velMin = OptionalVec3(p, "velocity_min", new Vector3(-0.15f, 0.25f, -0.15f));
                Vector3 velMax = OptionalVec3(p, "velocity_max", new Vector3(0.15f, 0.65f, 0.15f));
                Vector3 accel = OptionalVec3(p, "acceleration", Vector3.Zero);
                Vector3 localOffset = OptionalVec3(p, "offset", Vector3.Zero);
                float flipbookFps = OptionalFloat(p, "flipbook_fps", 0f);
                PresentationParticleSizeMode sizeMode = p.TryGetProperty("size_mode", out JsonElement smEl) && smEl.GetString() == "screen"
                    ? PresentationParticleSizeMode.Screen
                    : PresentationParticleSizeMode.World;
                PresentationParticleBlendMode blend = p.TryGetProperty("blend", out JsonElement bEl) && bEl.GetString() == "additive"
                    ? PresentationParticleBlendMode.Additive
                    : PresentationParticleBlendMode.Alpha;
                float softness = OptionalFloat(p, "softness", 0f);
                bool backdrop = OptionalBool(p, "backdrop", false);

                PresentationParticleScalarKey[] sizeCurve = ParseSizeCurve(p);
                PresentationParticleColorKey[] colorCurve = ParseColorCurve(p);

                ulong logicalId = nextEmitterId++;
                string signalId = $"tales.fx.{fxDef.Id}.{logicalId}";
                PresentationParticleDescriptor desc = new(
                    logicalId,
                    signalId,
                    new PresentationAnchor(PresentationAnchorKind.World, basePos + offset + localOffset, 0, Vector3.Zero),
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
                    sizeCurve,
                    colorCurve,
                    flipbookFps,
                    logicalId,
                    maxParticles,
                    Visible: false,
                    HasCollision: false,
                    new PresentationParticleCollision(),
                    ReadOnlyMemory<PresentationParticleCollisionVolume>.Empty,
                    sizeMode,
                    blend,
                    softness,
                    backdrop);
                PresentationEmitter emitter = _engine.Presentation.CreateEmitter(desc);
                emitters.Add(new EmitterSlot(emitter, desc, localOffset, sizeCurve, colorCurve));
                pIdx++;
            }
        }

        if (!decalsOnly && json.TryGetProperty("sprites", out JsonElement spriteList))
        {
            int sIdx = 0;
            foreach (JsonElement s in spriteList.EnumerateArray())
            {
                Definition asset = rules.Reference(fxDef, $"$.sprites[{sIdx}].asset");
                if (rules.PictureStill(asset) is Definition still
                    && textureFor(set, still) is RenderResource tex
                    && rules.ImageSizes.TryGetValue(still, out (int Width, int Height) imageSize))
                {
                    SpriteSlot? slot = CreateSpriteSlot(still, tex, imageSize, s);
                    if (slot is not null)
                    {
                        sprites.Add(slot);
                    }
                }

                sIdx++;
            }
        }

        if (!decalsOnly && json.TryGetProperty("lights", out JsonElement lightList))
        {
            int lIdx = 0;
            foreach (JsonElement l in lightList.EnumerateArray())
            {
                Vector3 color = ParseRgb(l.GetProperty("color").GetString()!);
                float intensity = OptionalFloat(l, "intensity", 1.5f);
                float range = OptionalFloat(l, "range", 4.0f);
                Vector3 localOffset = OptionalVec3(l, "offset", new Vector3(0f, 0.7f, 0f));
                float flickerSpeed = OptionalFloat(l, "flicker_speed", 0f);
                float flickerAmount = OptionalFloat(l, "flicker_amount", 0f);
                bool shadows = l.TryGetProperty("shadows", out JsonElement shadowsEl) && shadowsEl.GetBoolean();
                ulong lightId = nextLightId++;
                LightRequest req = PointLightRequest(lightId, enabled: false, basePos + offset + localOffset, color, intensity, range, shadows);
                Light light = _engine.Graphics.CreateLight(req);
                lights.Add(new LightSlot(light, lightId, color, intensity, range, localOffset, flickerSpeed, flickerAmount, phase: (float)(lightId * 1.37), shadows));
                lIdx++;
            }
        }

        if (json.TryGetProperty("decals", out JsonElement decalList))
        {
            int dIdx = 0;
            foreach (JsonElement d in decalList.EnumerateArray())
            {
                Definition asset = rules.Reference(fxDef, $"$.decals[{dIdx}].asset");
                if (textureFor(set, asset) is RenderResource tex)
                {
                    Vector3 size = OptionalVec3(d, "size", new Vector3(0.9f, 0.5f, 0.9f));
                    Vector3 localOffset = OptionalVec3(d, "offset", Vector3.Zero);
                    Color color = ParseColor(d, "color", new Color(1f, 1f, 1f, 1f));
                    Vector3 emission = d.TryGetProperty("emission", out JsonElement emEl)
                        ? ParseRgb(emEl.GetString()!) * OptionalFloat(d, "emission_intensity", 1f)
                        : Vector3.Zero;
                    float yawRad = (OptionalFloat(d, "rotation", 0f) + (decalYaw ?? 0f)) * MathF.PI / 180f;
                    decals.Add(new DecalSlot(nextDecalId++, tex, asset.QualifiedId, size, localOffset, color, emission, Quaternion.CreateFromAxisAngle(Vector3.UnitY, yawRad)));
                }

                dIdx++;
            }
        }

        return new FxInstance(kind, cellIndex, fxIndex, cellX, cellY, basePos, offset, emitters, sprites, lights, decals, _activeDecals, Decals);
    }

    private SpriteSlot? CreateSpriteSlot(Definition asset, RenderResource tex, (int Width, int Height) imageSize, JsonElement layer)
    {
        JsonElement assetJson = asset.Json;
        int frameWidth = imageSize.Width;
        int frameHeight = imageSize.Height;
        int count = 1;
        if (Media.MediaOf(asset) == "sheet")
        {
            frameWidth = assetJson.GetProperty("frame_size")[0].GetInt32();
            frameHeight = assetJson.GetProperty("frame_size")[1].GetInt32();
            int cells = (imageSize.Width / frameWidth) * (imageSize.Height / frameHeight);
            count = assetJson.TryGetProperty("frame_count", out JsonElement declared) ? declared.GetInt32() : cells;
        }

        float height = OptionalFloat(layer, "height", 0.75f);
        Vector2 worldSize = new(height * frameWidth / frameHeight, height);
        int columns = Math.Max(1, imageSize.Width / frameWidth);
        SpriteAtlasFrame[] frames = new SpriteAtlasFrame[count];
        for (int index = 0; index < count; index++)
        {
            int x = index % columns * frameWidth;
            int y = index / columns * frameHeight;
            frames[index] = TextureSampling.Frame(asset, (uint)index, x, y, frameWidth, frameHeight, imageSize, worldSize);
        }

        SpriteAtlas atlas = _engine.Graphics.CreateSpriteAtlas(new SpriteAtlasCreateRequest(tex, frames));
        _ownedResources.Add(atlas);

        SpriteBlendMode blend = layer.TryGetProperty("blend", out JsonElement bEl) && bEl.GetString() == "additive"
            ? SpriteBlendMode.Additive
            : SpriteBlendMode.Alpha;
        float softness = OptionalFloat(layer, "softness", 0f);
        Color tint = ParseColor(layer, "tint", new Color(1f, 1f, 1f, 1f));
        Vector3 emissionColor = layer.TryGetProperty("emission_color", out JsonElement ec) ? ParseRgb(ec.GetString()!) : Vector3.Zero;
        float emissionIntensity = OptionalFloat(layer, "emission_intensity", 0f);
        float windBend = OptionalFloat(layer, "wind_bend", 0f);
        bool windWholeTexels = OptionalBool(layer, "wind_whole_texels", false);
        BillboardMode billboard = layer.TryGetProperty("billboard", out JsonElement bb) && bb.GetString() == "spherical"
            ? BillboardMode.Spherical
            : BillboardMode.Cylindrical;

        SpriteMaterialDescriptor mat = new(
            SpriteLightingMode.Unlit,
            default,
            default,
            0f,
            0f,
            SpriteAlphaMode.Blend,
            0f,
            SpriteShadowPolicy.None,
            blend,
            softness,
            default,
            emissionColor,
            emissionIntensity,
            default,
            windBend,
            windWholeTexels);

        Appearance appearance = _engine.Graphics.CreateSpriteFromAtlas(new SpriteFromAtlasRequest(
            atlas, 0, new Vector2(0.5f, 0f), Vector2.One, billboard, SpriteSizeMode.World, 10, SpriteDepthPolicy.Default, tint, mat));
        _ownedResources.Add(appearance);

        SpritePlayback? playback = null;
        if (assetJson.TryGetProperty("animations", out JsonElement anims))
        {
            JsonElement? chosen = null;
            if (layer.TryGetProperty("animation", out JsonElement wanted) && anims.TryGetProperty(wanted.GetString()!, out JsonElement match))
            {
                chosen = match;
            }
            else if (anims.EnumerateObject().FirstOrDefault() is { Value.ValueKind: JsonValueKind.Object } first)
            {
                chosen = first.Value;
            }

            if (chosen is JsonElement anim)
            {
                double seconds = 1.0 / anim.GetProperty("fps").GetDouble();
                SpritePlaybackFrame[] played = anim.GetProperty("frames").EnumerateArray()
                    .Select(f => new SpritePlaybackFrame((uint)f.GetInt32(), seconds))
                    .ToArray();
                bool loop = !anim.TryGetProperty("loop", out JsonElement rep) || rep.GetBoolean();
                playback = _engine.Graphics.CreateSpritePlayback(new SpritePlaybackCreateRequest(
                    appearance, atlas, played, ReadOnlyMemory<SpritePlaybackMarker>.Empty,
                    loop ? SpritePlaybackLoopMode.Loop : SpritePlaybackLoopMode.OneShot, 1));
                _engine.Graphics.ControlSpritePlayback(new SpritePlaybackControlRequest(playback, SpritePlaybackControl.Start));
                _ownedResources.Add(playback);
            }
        }

        Vector3 localOffset = OptionalVec3(layer, "offset", Vector3.Zero);
        return new SpriteSlot(appearance, playback, localOffset);
    }

    private void ClearInstances()
    {
        foreach (FxInstance instance in _instances)
        {
            instance.Dispose(_engine);
        }

        _instances.Clear();
        foreach (ulong decalId in _activeDecals)
        {
            _engine.CameraView.RemoveDecal(new DecalRemoval(decalId));
            Decals.Removed(decalId);
        }

        _activeDecals.Clear();
        // Queue owned sprite playbacks/appearances/atlases for reverse-order release after the next snapshot publishes.
        _retiredResources.AddRange(_ownedResources);
        _ownedResources.Clear();
    }

    internal RenderResource GetSoftDotTexture()
    {
        if (_softDotTexture is not null)
        {
            return _softDotTexture;
        }

        byte[] png = BuildRadialGlowPng(16);
        using ContentReference content = _engine.Content.AdmitReference(new ContentAdmissionRequest("fx-soft-dot.png", png, Array.Empty<ContentSourceFile>()));
        _softDotTexture = _engine.Graphics.OpenResourceFromContent(new RenderResourceContentRequest(content, TextureFilter.Linear, TextureWrap.Clamp)).Handle;
        return _softDotTexture;
    }

    internal RenderResource GetPixelSquareTexture()
    {
        if (_pixelSquareTexture is not null)
        {
            return _pixelSquareTexture;
        }

        byte[] png = BuildSolidSquarePng(4);
        using ContentReference content = _engine.Content.AdmitReference(new ContentAdmissionRequest("fx-pixel-dot.png", png, Array.Empty<ContentSourceFile>()));
        _pixelSquareTexture = _engine.Graphics.OpenResourceFromContent(new RenderResourceContentRequest(content, TextureFilter.Nearest, TextureWrap.Clamp)).Handle;
        return _pixelSquareTexture;
    }

    internal static PresentationParticleScalarKey[] ParseSizeCurve(JsonElement p)
    {
        if (p.TryGetProperty("size_curve", out JsonElement curve) && curve.GetArrayLength() > 0)
        {
            return curve.EnumerateArray()
                .Select(k => new PresentationParticleScalarKey((float)k.GetProperty("age").GetDouble(), (float)k.GetProperty("value").GetDouble()))
                .ToArray();
        }

        return [new PresentationParticleScalarKey(0f, 0.08f), new PresentationParticleScalarKey(1f, 0.01f)];
    }

    internal static PresentationParticleColorKey[] ParseColorCurve(JsonElement p)
    {
        if (p.TryGetProperty("color_curve", out JsonElement curve) && curve.GetArrayLength() > 0)
        {
            return curve.EnumerateArray()
                .Select(k => new PresentationParticleColorKey((float)k.GetProperty("age").GetDouble(), ParseHexColor(k.GetProperty("color").GetString()!)))
                .ToArray();
        }

        return [new PresentationParticleColorKey(0f, new Color(1f, 1f, 1f, 0.9f)), new PresentationParticleColorKey(1f, new Color(1f, 1f, 1f, 0f))];
    }

    // A shadowed light's flicker changes only its intensity, which re-renders no shadow layer.
    internal static LightRequest PointLightRequest(ulong id, bool enabled, Vector3 position, Vector3 color, float intensity, float range, bool shadows = false) =>
        new(id, false, 0, new LightDescriptor(
            LightKind.Point,
            color,
            intensity,
            enabled,
            position,
            -Vector3.UnitY,
            true,
            range,
            2f,
            0f,
            0f,
            shadows ? LightShadowIntent.Requested : LightShadowIntent.Disabled));

    internal static float OptionalFloat(JsonElement obj, string name, float fallback) =>
        obj.TryGetProperty(name, out JsonElement el) ? (float)el.GetDouble() : fallback;

    internal static int OptionalInt(JsonElement obj, string name, int fallback) =>
        obj.TryGetProperty(name, out JsonElement el) ? el.GetInt32() : fallback;

    internal static bool OptionalBool(JsonElement obj, string name, bool fallback) =>
        obj.TryGetProperty(name, out JsonElement el) ? el.GetBoolean() : fallback;

    internal static Vector3 OptionalVec3(JsonElement obj, string name, Vector3 fallback) =>
        obj.TryGetProperty(name, out JsonElement el)
            ? new Vector3((float)el[0].GetDouble(), (float)el[1].GetDouble(), (float)el[2].GetDouble())
            : fallback;

    internal static Color ParseColor(JsonElement obj, string name, Color fallback) =>
        obj.TryGetProperty(name, out JsonElement el) ? ParseHexColor(el.GetString()!) : fallback;

    internal static Color ParseHexColor(string hex)
    {
        string raw = hex.TrimStart('#');
        if (raw.Length == 3)
        {
            float r = Convert.ToInt32(new string(raw[0], 2), 16) / 255f;
            float g = Convert.ToInt32(new string(raw[1], 2), 16) / 255f;
            float b = Convert.ToInt32(new string(raw[2], 2), 16) / 255f;
            return new Color(ToLinear(r), ToLinear(g), ToLinear(b), 1f);
        }

        float cr = int.Parse(raw[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255f;
        float cg = int.Parse(raw[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255f;
        float cb = int.Parse(raw[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255f;
        float ca = raw.Length == 8
            ? int.Parse(raw[6..8], NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255f
            : 1f;
        return new Color(ToLinear(cr), ToLinear(cg), ToLinear(cb), ca);
    }

    internal static Vector3 ParseRgb(string hex)
    {
        Color c = ParseHexColor(hex);
        return new Vector3(c.R, c.G, c.B);
    }

    private static float ToLinear(float srgb) => srgb <= 0.04045f ? srgb / 12.92f : MathF.Pow((srgb + 0.055f) / 1.055f, 2.4f);

    private static byte[] BuildRadialGlowPng(int size)
    {
        byte[] pixels = new byte[size * size * 4];
        float center = (size - 1) * 0.5f;
        float radius = size * 0.5f;
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float dx = (x - center) / radius;
                float dy = (y - center) / radius;
                float dist = MathF.Sqrt((dx * dx) + (dy * dy));
                float alpha = Math.Clamp(1f - dist, 0f, 1f);
                alpha *= alpha;
                int idx = ((y * size) + x) * 4;
                pixels[idx] = 255;
                pixels[idx + 1] = 255;
                pixels[idx + 2] = 255;
                pixels[idx + 3] = (byte)Math.Clamp((int)MathF.Round(alpha * 255f), 0, 255);
            }
        }

        return EncodeRgbaPng(size, size, pixels);
    }

    private static byte[] BuildSolidSquarePng(int size)
    {
        byte[] pixels = new byte[size * size * 4];
        Array.Fill(pixels, (byte)255);
        return EncodeRgbaPng(size, size, pixels);
    }

    internal static byte[] EncodeRgbaPng(int width, int height, byte[] rgba)
    {
        using MemoryStream output = new();
        output.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);

        byte[] ihdr = new byte[13];
        WriteBigEndian(ihdr, 0, (uint)width);
        WriteBigEndian(ihdr, 4, (uint)height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 6; // RGBA
        WriteChunk(output, "IHDR"u8, ihdr);

        using MemoryStream compressed = new();
        using (ZLibStream zlib = new(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            int stride = width * 4;
            for (int y = 0; y < height; y++)
            {
                zlib.WriteByte(0);
                zlib.Write(rgba, y * stride, stride);
            }
        }

        WriteChunk(output, "IDAT"u8, compressed.ToArray());
        WriteChunk(output, "IEND"u8, []);
        return output.ToArray();
    }

    private static void WriteChunk(Stream output, ReadOnlySpan<byte> type, byte[] data)
    {
        byte[] len = new byte[4];
        WriteBigEndian(len, 0, (uint)data.Length);
        output.Write(len);
        output.Write(type);
        output.Write(data);

        uint crc = Crc32(type, data);
        byte[] crcBytes = new byte[4];
        WriteBigEndian(crcBytes, 0, crc);
        output.Write(crcBytes);
    }

    private static void WriteBigEndian(byte[] buffer, int offset, uint value)
    {
        buffer[offset] = (byte)(value >> 24);
        buffer[offset + 1] = (byte)(value >> 16);
        buffer[offset + 2] = (byte)(value >> 8);
        buffer[offset + 3] = (byte)value;
    }

    private static uint Crc32(ReadOnlySpan<byte> type, byte[] data)
    {
        uint crc = 0xFFFF_FFFFu;
        foreach (byte b in type)
        {
            crc = StepCrc(crc, b);
        }

        foreach (byte b in data)
        {
            crc = StepCrc(crc, b);
        }

        return ~crc;
    }

    private static uint StepCrc(uint crc, byte b)
    {
        crc ^= b;
        for (int bit = 0; bit < 8; bit++)
        {
            crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB8_8320u : crc >> 1;
        }

        return crc;
    }

    private enum InstanceKind
    {
        AreaAmbient,
        CellFx,
        PropFx,
        ScriptDecal,
    }

    private sealed class EmitterSlot(
        PresentationEmitter emitter,
        PresentationParticleDescriptor descriptor,
        Vector3 localOffset,
        PresentationParticleScalarKey[] sizeCurve,
        PresentationParticleColorKey[] colorCurve)
    {
        public PresentationEmitter Emitter { get; } = emitter;
        public PresentationParticleDescriptor Descriptor { get; set; } = descriptor;
        public Vector3 LocalOffset { get; } = localOffset;
        public PresentationParticleScalarKey[] SizeCurve { get; } = sizeCurve;
        public PresentationParticleColorKey[] ColorCurve { get; } = colorCurve;
        public bool LastVisible { get; set; }
        public Vector3 LastAnchor { get; set; } = new(float.NaN, float.NaN, float.NaN);
    }

    private sealed record SpriteSlot(Appearance Appearance, SpritePlayback? Playback, Vector3 LocalOffset);

    private sealed class LightSlot(
        Light light,
        ulong lightId,
        Vector3 color,
        float baseIntensity,
        float range,
        Vector3 localOffset,
        float flickerSpeed,
        float flickerAmount,
        float phase,
        bool shadows)
    {
        public bool Shadows { get; } = shadows;
        public Light Light { get; } = light;
        public ulong LightId { get; } = lightId;
        public Vector3 Color { get; } = color;
        public float BaseIntensity { get; } = baseIntensity;
        public float Range { get; } = range;
        public Vector3 LocalOffset { get; } = localOffset;
        public float FlickerSpeed { get; } = flickerSpeed;
        public float FlickerAmount { get; } = flickerAmount;
        public float Phase { get; } = phase;
        public bool Visible { get; set; }
        public Vector3 WorldPosition { get; set; }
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

    private sealed class FxInstance(
        InstanceKind kind,
        int cellIndex,
        int fxIndex,
        int cellX,
        int cellY,
        Vector3 basePosition,
        Vector3 offset,
        List<EmitterSlot> emitters,
        List<SpriteSlot> sprites,
        List<LightSlot> lights,
        List<DecalSlot> decals,
        List<ulong> activeDecals,
        DecalImage decalImage)
    {
        public InstanceKind Kind { get; } = kind;
        public int CellIndex { get; } = cellIndex;
        public int FxIndex { get; } = fxIndex;
        public int CellX { get; } = cellX;
        public int CellY { get; } = cellY;
        public Vector3 BasePosition { get; } = basePosition;
        public Vector3 Offset { get; } = offset;

        public void UpdateState(IEngineContext engine, Vector3 anchor, bool visible, double elapsed, ref ulong spriteObjectId, List<AppearanceFact> facts)
        {
            foreach (EmitterSlot slot in emitters)
            {
                Vector3 pos = anchor + slot.LocalOffset;
                if (slot.LastVisible != visible || slot.LastAnchor != pos)
                {
                    slot.LastVisible = visible;
                    slot.LastAnchor = pos;
                    PresentationParticleDescriptor d = slot.Descriptor;
                    slot.Descriptor = new PresentationParticleDescriptor(
                        d.LogicalId, d.SignalId,
                        new PresentationAnchor(PresentationAnchorKind.World, pos, 0, Vector3.Zero),
                        d.Visual, d.Sprite, d.SpriteFrameCount,
                        d.RatePerSecond, d.BurstCount,
                        d.LifetimeMinSeconds, d.LifetimeMaxSeconds,
                        d.VelocityMin, d.VelocityMax, d.Acceleration,
                        slot.SizeCurve, slot.ColorCurve,
                        d.FlipbookFramesPerSecond, d.Seed, d.MaxParticles,
                        visible, d.HasCollision, d.Collision, d.CollisionVolumes,
                        d.SizeMode, d.Blend, d.SoftnessMetres, d.Backdrop);
                    engine.Presentation.UpdateEmitter(slot.Emitter, slot.Descriptor);
                }
            }

            foreach (SpriteSlot slot in sprites)
            {
                Transform placement = new(anchor + slot.LocalOffset, Quaternion.Identity, Vector3.One);
                facts.Add(new AppearanceFact(spriteObjectId++, false, 0, placement, slot.Appearance, visible, RenderLayer.Scene));
            }

            foreach (LightSlot slot in lights)
            {
                Vector3 pos = anchor + slot.LocalOffset;
                bool changed = slot.Visible != visible || slot.WorldPosition != pos;
                slot.Visible = visible;
                slot.WorldPosition = pos;
                if (changed)
                {
                    float intensity = CurrentIntensity(slot, elapsed);
                    engine.Graphics.UpdateLight(new LightUpdateRequest(slot.Light, PointLightRequest(slot.LightId, visible, pos, slot.Color, intensity, slot.Range, slot.Shadows)));
                }
            }

            foreach (DecalSlot slot in decals)
            {
                slot.Wanted = visible;
                slot.Center = anchor + slot.LocalOffset;
                if (!visible && slot.Placed)
                {
                    engine.CameraView.RemoveDecal(new DecalRemoval(slot.DecalId));
                    decalImage.Removed(slot.DecalId);
                    slot.Placed = false;
                    activeDecals.Remove(slot.DecalId);
                }
            }

            PlaceWaitingDecals(engine);
        }

        /// <summary>Places the decals that should show and aren't yet: at once, or once the view's decal image is free for theirs.</summary>
        public void PlaceWaitingDecals(IEngineContext engine)
        {
            foreach (DecalSlot slot in decals)
            {
                if (slot.Wanted && !slot.Placed && decalImage.Place(slot.DecalId, slot.Texture, slot.Image))
                {
                    engine.CameraView.SetDecal(new DecalRequest(
                        slot.DecalId,
                        slot.Center,
                        slot.Rotation,
                        slot.Size,
                        new Vector4(0f, 0f, 1f, 1f),
                        slot.Color,
                        0.85f,
                        0f,
                        slot.Emission,
                        AngleFalloff: true,
                        OnVegetation: false,
                        OnAnimatedMeshes: false,
                        LifeSeconds: 0f,
                        FadeSeconds: 0f,
                        Atlas: new DecalAtlasRequest(slot.Texture, default, default)));
                    slot.Placed = true;
                    activeDecals.Add(slot.DecalId);
                }
            }
        }

        public bool Tick(IEngineContext engine, PlaybackFrames frames, double elapsed)
        {
            bool changed = false;
            foreach (SpriteSlot slot in sprites)
            {
                if (slot.Playback is SpritePlayback pb)
                {
                    changed |= frames.Advance(pb);
                }
            }

            foreach (LightSlot slot in lights)
            {
                if (slot.Visible && slot.FlickerSpeed > 0f && slot.FlickerAmount > 0f)
                {
                    float intensity = CurrentIntensity(slot, elapsed);
                    engine.Graphics.UpdateLight(new LightUpdateRequest(slot.Light, PointLightRequest(slot.LightId, true, slot.WorldPosition, slot.Color, intensity, slot.Range, slot.Shadows)));
                }
            }

            return changed;
        }

        public void Dispose(IEngineContext engine)
        {
            foreach (EmitterSlot slot in emitters)
            {
                slot.Emitter.Dispose();
            }

            foreach (LightSlot slot in lights)
            {
                slot.Light.Dispose();
            }

            foreach (DecalSlot slot in decals)
            {
                if (slot.Placed)
                {
                    engine.CameraView.RemoveDecal(new DecalRemoval(slot.DecalId));
                    decalImage.Removed(slot.DecalId);
                    slot.Placed = false;
                }
            }
        }

        private static float CurrentIntensity(LightSlot slot, double elapsed)
        {
            if (slot.FlickerSpeed <= 0f || slot.FlickerAmount <= 0f)
            {
                return slot.BaseIntensity;
            }

            // Combine two incommensurate waves so torch flicker feels organic without RNG churn.
            double t = (elapsed * slot.FlickerSpeed * Math.PI * 2.0) + slot.Phase;
            float wave = (float)((0.65 * Math.Sin(t)) + (0.35 * Math.Sin((t * 1.73) + 1.1)));
            return Math.Max(0f, slot.BaseIntensity * (1f + (wave * slot.FlickerAmount)));
        }
    }
}
