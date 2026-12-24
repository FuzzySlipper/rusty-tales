using RustyTales.Core.Domains;
using System.Globalization;
using System.IO.Compression;
using System.Numerics;
using System.Text.Json;
using Rusty.Engine;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Flows;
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
    private readonly IdRun _emitterIds;
    private readonly IdRun _spriteIds;
    private readonly IdRun _lightIds;
    private readonly IdRun _decalIds;
    private readonly FxIds _ids;
    private readonly List<PlacedFx> _instances = [];
    private readonly List<IDisposable> _retiredResources = [];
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
    internal DecalImage Decals { get; } = new();

    /// <summary>Builds every fx the scene shows, the ones other renderers place included.</summary>
    internal FxBuilder Builder { get; }

    public EnvironmentalFx(IEngineContext engine, SceneIds ids)
    {
        _engine = engine;
        Builder = new FxBuilder(engine, Decals);
        // An area's fx number their emitters, sprites, lights and decals from the start of these blocks each time it is built.
        _emitterIds = new IdRun(ids.Emitters.Reserve(10_000));
        _spriteIds = new IdRun(ids.Objects.Reserve(10_000));
        _lightIds = new IdRun(ids.Lights.Reserve(700));
        _decalIds = new IdRun(ids.Decals.Reserve(10_000));
        _ids = new FxIds(_spriteIds.Take, _emitterIds.Take, _lightIds.Take, _decalIds.Take);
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
        FlowState flows = FlowsDomain.StateOf(runner.State.Domains);
        List<FlowSource> sources = [.. flows.SmokeIn(area).Concat<FlowSource>(flows.WaterIn(area)).Where(source => source.Fx is not null)];
        if (sources.Count > 0)
        {
            buildKey += $"|{string.Join(";", sources.Select(source => $"{source.Fx}@{source.Box}"))}";
        }

        if (_areaKey != buildKey)
        {
            ClearInstances();
            _areaKey = buildKey;
            BuildInstances(rules, set, area, resolved, textureFor, stamps, sources);
        }

        Vector3 partyAnchor = new(runner.State.X + 0.5f, _floor?.Invoke(runner.State.X, runner.State.Y) ?? 0f, runner.State.Y + 0.5f);

        long now = runner.State.Clock.ElapsedMs;
        foreach (PlacedFx instance in _instances)
        {
            bool visible = instance.Kind switch
            {
                InstanceKind.AreaAmbient => true,
                InstanceKind.CellFx => !dark && runner.Grid.IsCellFxVisible(area, instance.CellIndex, instance.FxIndex) && runner.Lighting.IsCellVisible(instance.CellX, instance.CellY, lighting),
                InstanceKind.PropFx => !dark && runner.Grid.IsCellPropVisible(area, instance.CellIndex) && runner.Lighting.IsCellVisible(instance.CellX, instance.CellY, lighting),
                InstanceKind.FlowFx => sources[instance.FxIndex].RunsAt(now),
                InstanceKind.ScriptDecal => !dark && runner.Lighting.IsCellVisible(instance.CellX, instance.CellY, lighting),
                _ => false,
            };

            Vector3 anchor = instance.Kind == InstanceKind.AreaAmbient
                ? partyAnchor + instance.Offset
                : instance.BasePosition + instance.Offset;

            instance.Fx.Place(anchor, visible, _elapsedSeconds);
            instance.Fx.EmitSprites(facts);
        }
    }

    /// <summary>Advances flickering lights and animated FX sprite playbacks; returns true when a sprite frame changed.</summary>
    public bool Tick(PlaybackFrames frames, double deltaSeconds)
    {
        _elapsedSeconds += deltaSeconds;
        bool changed = StepEase(deltaSeconds);
        foreach (PlacedFx instance in _instances)
        {
            changed |= instance.Fx.Tick(frames, _elapsedSeconds);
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
        Builder.Dispose();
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
        List<(string Key, ScriptDecal Decal)> stamps,
        List<FlowSource> sources)
    {
        _emitterIds.Restart();
        _spriteIds.Restart();
        _lightIds.Restart();
        _decalIds.Restart();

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
                    textureFor));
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
                        textureFor));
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
                            textureFor));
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
                decalYaw: (float)stamp.Rotation));
        }

        for (int i = 0; i < sources.Count; i++)
        {
            if (rules.Find(DefinitionTypes.Fx, sources[i].Fx!, out _, area.Module) is not Definition fxDef)
            {
                continue;
            }

            FlowBox box = sources[i].Box;
            Vector3 middle = new((float)box.X, (float)box.Z, (float)box.Y);
            _instances.Add(BuildInstance(rules, set, fxDef, InstanceKind.FlowFx, cellIndex: -1, i, (int)box.X, (int)box.Y, middle, Vector3.Zero, textureFor));
        }
    }

    private PlacedFx BuildInstance(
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
        float? decalYaw = null)
    {
        FxRecipe recipe = FxRecipe.Of(rules, fxDef);
        if (decalYaw is float yaw)
        {
            // A set_decal stamp draws only the fx's decals, turned by its own angle.
            recipe = recipe with
            {
                Particles = [],
                Sprites = [],
                Lights = [],
                Decals = [.. recipe.Decals.Select(decal => decal with { Rotation = decal.Rotation + yaw })],
            };
        }

        FxInstance fx = Builder.Build(recipe, rules, asset => textureFor(set, asset), _ids, basePos + offset, visible: false, FxBuilder.Standing, spriteOrder: 10);
        return new PlacedFx(kind, cellIndex, fxIndex, cellX, cellY, basePos, offset, fx);
    }

    private void ClearInstances()
    {
        // The sprites' handles wait for a snapshot without them.
        foreach (PlacedFx instance in _instances)
        {
            instance.Fx.Retire(_retiredResources);
        }

        _instances.Clear();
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

        /// <summary>A smoke or water source of the area's flows, while it is on.</summary>
        FlowFx,
    }

    /// <summary>An fx of the area showing, where it stands and what decides whether it shows.</summary>
    private sealed record PlacedFx(
        InstanceKind Kind,
        int CellIndex,
        int FxIndex,
        int CellX,
        int CellY,
        Vector3 BasePosition,
        Vector3 Offset,
        FxInstance Fx);
}
