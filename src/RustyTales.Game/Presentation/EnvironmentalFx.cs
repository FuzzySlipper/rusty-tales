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
    private readonly FxIds _passingIds;

    /// <summary>The fx the area declares, built once for it.</summary>
    private readonly List<PlacedFx> _instances = [];

    /// <summary>The fx of what comes and goes while it shows, by <see cref="PassingFx.What"/>.</summary>
    private readonly Dictionary<object, FxInstance> _passing = [];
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
        _passingIds = new FxIds(ids.Objects.Take, ids.Emitters.Take, ids.Lights.Take, ids.Decals.Take);
    }

    /// <summary>
    /// Applies the area's atmosphere (fog, bloom, wind, precipitation) and builds/updates
    /// all area, cell, and prop environmental FX instances for the current exploration frame.
    /// </summary>
    /// <param name="areaKey">The area as its modules have it. Its own fx are built again when this changes, and by nothing that happens in play.</param>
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

        if (_areaKey != areaKey)
        {
            ClearInstances();
            _areaKey = areaKey;
            BuildInstances(rules, set, area, resolved, textureFor);
        }

        Vector3 partyAnchor = FloorAt(runner.State.X, runner.State.Y);
        foreach (PlacedFx instance in _instances)
        {
            bool visible = instance.Kind switch
            {
                InstanceKind.AreaAmbient => true,
                InstanceKind.CellFx => !dark && runner.Grid.IsCellFxVisible(area, instance.CellIndex, instance.FxIndex) && runner.Lighting.IsCellVisible(instance.CellX, instance.CellY, lighting),
                InstanceKind.PropFx => !dark && runner.Grid.IsCellPropVisible(area, instance.CellIndex) && runner.Lighting.IsCellVisible(instance.CellX, instance.CellY, lighting),
                _ => false,
            };

            Vector3 anchor = instance.Kind == InstanceKind.AreaAmbient ? partyAnchor : FloorAt(instance.CellX, instance.CellY);
            instance.Fx.Place(anchor + instance.Offset, visible, _elapsedSeconds);
            instance.Fx.EmitSprites(facts);
        }

        ShowPassing(
            [
                .. ScriptDecalsIn(runner, area).Select(stamp => new PassingFx(
                    stamp,
                    rules.Find(DefinitionTypes.Fx, stamp.Decal.Fx, out _),
                    FloorAt(stamp.Decal.X, stamp.Decal.Y),
                    !dark && runner.Lighting.IsCellVisible(stamp.Decal.X, stamp.Decal.Y, lighting),
                    (float)stamp.Decal.Rotation)),
                .. FlowsDomain.StateOf(runner.State.Domains).SourcesIn(area).Where(source => source.Fx is not null).Select(source => new PassingFx(
                    (source.GetType(), source.Id, source.Fx),
                    rules.Find(DefinitionTypes.Fx, source.Fx!, out _, area.Module),
                    new Vector3((float)source.Box.X, (float)source.Box.Z, (float)source.Box.Y),
                    source.RunsAt(runner.State.Clock.ElapsedMs))),
            ],
            rules,
            asset => textureFor(set, asset),
            facts);
    }

    /// <summary>Shows what is there now of what comes and goes. Each keeps its fx while it is there, and so do all the others.</summary>
    private void ShowPassing(List<PassingFx> passing, RuleSet rules, Func<Definition, RenderResource?> textureFor, List<AppearanceFact> facts)
    {
        HashSet<object> there = [.. passing.Select(one => one.What)];
        foreach (object gone in _passing.Keys.Where(what => !there.Contains(what)).ToList())
        {
            _passing.Remove(gone, out FxInstance? fx);
            fx!.Retire(_retiredResources);
        }

        foreach (PassingFx one in passing)
        {
            if (one.Fx is not Definition definition)
            {
                continue;
            }

            if (!_passing.TryGetValue(one.What, out FxInstance? fx))
            {
                FxRecipe recipe = FxRecipe.Of(rules, definition);
                if (one.DecalYaw is float yaw)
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

                _passing[one.What] = fx = Build(recipe, rules, textureFor, _passingIds, one.At);
            }

            fx.Place(one.At, one.Visible, _elapsedSeconds);
            fx.EmitSprites(facts);
        }
    }

    /// <summary>The middle of a cell's floor.</summary>
    private Vector3 FloorAt(int x, int y) => new(x + 0.5f, _floor?.Invoke(x, y) ?? 0f, y + 0.5f);

    /// <summary>Advances flickering lights and animated FX sprite playbacks; returns true when a sprite frame changed.</summary>
    public bool Tick(PlaybackFrames frames, double deltaSeconds)
    {
        _elapsedSeconds += deltaSeconds;
        bool changed = StepEase(deltaSeconds);
        foreach (FxInstance fx in _instances.Select(instance => instance.Fx).Concat(_passing.Values))
        {
            changed |= fx.Tick(frames, _elapsedSeconds);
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
                : wind.TryGetProperty("vector", out JsonElement vecDir) && vecDir.GetArrayLength() >= 2
                    ? new Vector2((float)vecDir[0].GetDouble(), (float)vecDir[1].GetDouble())
                    : Vector2.UnitX;
            float vectorSpeed = wind.TryGetProperty("vector", out JsonElement vecSpd) && vecSpd.GetArrayLength() >= 2
                ? new Vector2((float)vecSpd[0].GetDouble(), (float)vecSpd[1].GetDouble()).Length()
                : 0f;
            if (dir.LengthSquared() < 1e-6f)
            {
                dir = Vector2.UnitX;
            }

            float strength = wind.TryGetProperty("strength", out JsonElement sEl)
                ? (float)sEl.GetDouble()
                : wind.TryGetProperty("speed", out JsonElement spEl)
                    ? (float)spEl.GetDouble()
                    : vectorSpeed;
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
        Func<ModuleSet, Definition, RenderResource?> textureFor)
    {
        _emitterIds.Restart();
        _spriteIds.Restart();
        _lightIds.Restart();
        _decalIds.Restart();

        if (resolved.FxOwner is Definition fxOwner && resolved.Fx is JsonElement areaFxList)
        {
            for (int fxIdx = 0; fxIdx < areaFxList.GetArrayLength(); fxIdx++)
            {
                Add(rules.Reference(fxOwner, $"$.atmosphere.fx[{fxIdx}]"), InstanceKind.AreaAmbient, cellIndex: -1, fxIdx, cellX: 0, cellY: 0, Vector3.Zero);
            }
        }

        if (area.Json.TryGetProperty("cells", out JsonElement cells))
        {
            int cellIdx = 0;
            foreach (JsonElement cell in cells.EnumerateArray())
            {
                int cx = cell.GetProperty("at")[0].GetInt32();
                int cy = cell.GetProperty("at")[1].GetInt32();
                if (cell.TryGetProperty("prop", out JsonElement prop) && prop.TryGetProperty("fx", out _))
                {
                    Add(rules.Reference(area, $"$.cells[{cellIdx}].prop.fx"), InstanceKind.PropFx, cellIdx, fxIndex: 0, cx, cy, Vector3.Zero);
                }

                if (cell.TryGetProperty("fx", out JsonElement fxList))
                {
                    int fxIdx = 0;
                    foreach (JsonElement entry in fxList.EnumerateArray())
                    {
                        Add(rules.Reference(area, $"$.cells[{cellIdx}].fx[{fxIdx}].fx"), InstanceKind.CellFx, cellIdx, fxIdx, cx, cy, OptionalVec3(entry, "offset", Vector3.Zero));
                        fxIdx++;
                    }
                }

                cellIdx++;
            }
        }

        void Add(Definition fx, InstanceKind kind, int cellIndex, int fxIndex, int cellX, int cellY, Vector3 offset)
        {
            Vector3 at = (kind == InstanceKind.AreaAmbient ? Vector3.Zero : FloorAt(cellX, cellY)) + offset;
            _instances.Add(new PlacedFx(kind, cellIndex, fxIndex, cellX, cellY, offset, Build(FxRecipe.Of(rules, fx), rules, asset => textureFor(set, asset), _ids, at)));
        }
    }

    private FxInstance Build(FxRecipe recipe, RuleSet rules, Func<Definition, RenderResource?> textureFor, FxIds ids, Vector3 at) =>
        Builder.Build(recipe, rules, textureFor, ids, at, visible: false, FxBuilder.Standing, spriteOrder: 10);

    private void ClearInstances()
    {
        // The sprites' handles wait for a snapshot without them.
        foreach (FxInstance fx in _instances.Select(instance => instance.Fx).Concat(_passing.Values))
        {
            fx.Retire(_retiredResources);
        }

        _instances.Clear();
        _passing.Clear();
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
    }

    /// <summary>An fx of the area showing, where it stands and what decides whether it shows.</summary>
    private sealed record PlacedFx(
        InstanceKind Kind,
        int CellIndex,
        int FxIndex,
        int CellX,
        int CellY,
        Vector3 Offset,
        FxInstance Fx);

    /// <summary>An fx that comes and goes while the area shows: a script's set_decal, or a smoke, water or fire source.</summary>
    /// <param name="What">Which of them it is.</param>
    /// <param name="DecalYaw">The angle of a set_decal stamp, null for a source.</param>
    private sealed record PassingFx(object What, Definition? Fx, Vector3 At, bool Visible, float? DecalYaw = null);
}
