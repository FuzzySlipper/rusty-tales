using RustyTales.Core.Domains;
using System.Numerics;
using System.Text.Json;
using Rusty.Engine;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;

namespace RustyTales.Presentation.Scene;

/// <summary>
/// The scene's world lights and sky, from an area's authored <c>lighting</c>,
/// <c>lights</c> and <c>sky</c>: the fill (ambient and tint), the exposure and
/// tone curve, the bounced light, the sun, the stationary lights, the light
/// the party carries, and the Engine sky (clear colour or panorama, the
/// atmosphere's haze and sun disc, the sky's light). Tales owns every light
/// (the Engine's default rig is off); without authored lighting the scene gets
/// a neutral fill and a plain warm torch.
/// </summary>
public sealed class SceneLights : IDisposable
{
    private static readonly Color DefaultBackground = new(0.004f, 0.004f, 0.008f, 1);
    private static readonly Vector3 FillSky = new(0.86f, 0.82f, 0.76f);
    private static readonly Vector3 FillGround = new(0.76f, 0.68f, 0.60f);
    private static readonly Vector3 DuskWarmth = new(1.0f, 0.55f, 0.30f);

    // The Engine's neutral world rig, which lit every Tales scene before Tales owned its lights: a white
    // hemisphere over a slate ground and a white key light from (5, 8, 6). It stays under the scene's own fill,
    // and the key gives way to an area's sun. Bounced light has neither: they would wash it out.
    private static readonly Vector3 RigSky = new(2.4f);
    private static readonly Vector3 RigGround = new Vector3(0.0194f, 0.0319f, 0.0395f) * 2.4f;
    private static readonly Vector3 KeyDirection = Vector3.Normalize(new Vector3(-5f, -8f, -6f));
    private const float KeyIntensity = 2.2f;
    private const float SkyShareUnderSun = 0.4f;

    // The party's torch where an area authors none: first person, and overhead while a member carries a light.
    private static readonly AreaCarriedLight FirstPersonTorch = new("#ffcc8a", 1.9f, 7.0f, 1.4f, false, null);

    /// <summary>
    /// The most stationary and carried lights shown where the renderer goes through every light at every pixel: without
    /// clustered lighting, which is a setting of the player's and which some adapters lack. With clusters a pixel reads
    /// only the lights that reach its part of the view, and an area shows all it has.
    /// </summary>
    public const int MaxUnclusteredLights = 40;

    private readonly IEngineContext _engine;
    private readonly SceneIds _ids;
    private readonly SceneArt _art;
    private readonly ulong _fillId;
    private readonly ulong _sunId;
    private readonly ulong _carriedId;
    private readonly ulong _keyId;
    private readonly Light _fill;
    private readonly Light _key;
    private readonly Light _sun;
    private readonly Light _carried;

    /// <summary>A stationary light that is shown: its Engine light, and what that was last sent.</summary>
    private sealed class StationaryLight(ulong id, Light handle)
    {
        public ulong Id { get; } = id;

        public Light Handle { get; } = handle;

        public required AreaLight Light { get; set; }

        public required LightDescriptor Sent { get; set; }
    }

    // The area's stationary lights, those of them last picked to be shown, and the shown ones by their own ID.
    private IReadOnlyList<AreaLight> _areaLights = [];
    private IReadOnlyList<AreaLight> _pickedLights = [];
    private readonly Dictionary<string, StationaryLight> _stationary = [];
    private AreaBouncedLight? _bounced;
    private string? _toneKey;
    private string? _fillKey;
    private string? _sunKey;
    private string? _skyKey;

    // The plain sky as last sent, and the ease a script's set_atmosphere transition runs toward a new one.
    private PlainSkyLook? _skyShown;
    private PlainSkyLook? _skyFrom;
    private PlainSkyLook? _skyTo;
    private double _skyEaseSeconds;
    private double _skyEaseElapsed;

    /// <summary>A plain (unpainted) sky: its background colour, the horizon haze and how strongly fog turns to it, and the sun disc.</summary>
    private readonly record struct PlainSkyLook(Color Background, Vector3 Haze, float HazeStrength, bool SunDisc);
    private readonly Dictionary<string, RenderResource> _plainSkies = [];
    private string? _carriedKey;
    private Definition? _campaign;

    // What the game itself asks of the renderer, as it was before a campaign asked for anything.
    private RendererSettingsRequest? _ownSettings;
    private float _keyScale = 1f;
    private AreaCarriedLight? _carriedLight;
    private bool _carriedLit;
    private bool _overhead;

    public SceneLights(IEngineContext engine, SceneIds ids, SceneArt art)
    {
        _engine = engine;
        _ids = ids;
        _art = art;
        _fillId = ids.Lights.Take();
        _sunId = ids.Lights.Take();
        _carriedId = ids.Lights.Take();
        _keyId = ids.Lights.Take();
        _fill = engine.Graphics.CreateLight(Hemisphere(FillSky, FillGround, 0.65f));
        _key = engine.Graphics.CreateLight(KeyRequest(1f));
        _sun = engine.Graphics.CreateLight(SunRequest(Vector3.One, 0, -Vector3.UnitY, false, false));
        _carried = engine.Graphics.CreateLight(CarriedRequest(FirstPersonTorch, false, Vector3.Zero));
    }

    /// <summary>
    /// Asks the renderer for what the campaign's <c>rendering</c> wants
    /// (shadows, ambient occlusion, antialiasing), and for the game's own
    /// values where it says nothing or there is no campaign. The Engine
    /// applies a player's video options over these, so a player's choice wins
    /// and forgetting it returns to the campaign's.
    /// </summary>
    public void ShowCampaign(Definition? campaign)
    {
        // A campaign that was loaded again is another definition, and may ask for something else.
        if (_ownSettings is not null && ReferenceEquals(campaign, _campaign))
        {
            return;
        }

        _campaign = campaign;
        RendererSettingsRequest asked = _ownSettings ??= _engine.RendererSettings.Read().Requested;
        if (campaign is not null && campaign.Json.TryGetProperty("rendering", out JsonElement rendering))
        {
            foreach (JsonProperty option in rendering.EnumerateObject())
            {
                asked = Ask(asked, option.Name, option.Value);
            }
        }

        _engine.RendererSettings.Set(asked);
    }

    private static RendererSettingsRequest Ask(RendererSettingsRequest settings, string option, JsonElement value) => option switch
    {
        "shadows" => settings with { Shadows = value.GetBoolean() },
        "shadow_budget" => settings with { ShadowBudget = value.GetUInt32() },
        "steady_sun_shadows" => settings with { SteadySunShadows = value.GetBoolean() },
        "gpu_culling" => settings with { GpuCulling = value.GetBoolean() },
        "ambient_occlusion" => settings with { AmbientOcclusion = value.GetString() == "screen_space" ? AmbientOcclusionMode.ScreenSpace : AmbientOcclusionMode.Disabled },
        "ambient_occlusion_strength" => settings with { AmbientOcclusionStrength = value.GetSingle() },
        "ambient_occlusion_radius" => settings with { AmbientOcclusionRadius = value.GetSingle() },
        "antialiasing" => settings with
        {
            Antialiasing = value.GetString() switch
            {
                "msaa" => Antialiasing.Msaa4,
                "temporal" => Antialiasing.Temporal,
                _ => Antialiasing.Off,
            },
        },
        _ => settings,
    };

    /// <summary>Whether the shown first-person area is open to daylight, so the party needs no torch.</summary>
    public bool Daylight { get; private set; }

    /// <summary>The stationary lights that are shown.</summary>
    public IReadOnlyCollection<AreaLight> ActiveStationaryLights => [.. _stationary.Values.Select(shown => shown.Light)];

    /// <summary>Applies a global combat lighting override (for example magical darkness or eclipse).</summary>
    public void ShowCombatLighting(float ambient, string? tint, bool dark)
    {
        if (dark)
        {
            Fill(0.02f, FillSky, FillGround);
            Tone(1f);
            Key(0.08f);
        }
        else
        {
            float clamped = Math.Clamp(ambient, 0f, 1f);
            Vector3 skyColor = FillSky;
            Vector3 groundColor = FillGround;
            if (AreaMaterials.TryParseHexColor(tint, out Vector3 parsedTint))
            {
                skyColor = parsedTint;
                groundColor = parsedTint * 0.85f;
            }

            Fill(0.02f + (MathF.Pow(clamped, 1.6f) * 0.63f), skyColor, groundColor, clamped);
            Tone(ExposureUnder(clamped));
            Key(clamped);
        }

        Sun(null, dark: dark);
        LeaveArea();
    }

    /// <summary>Lights a scene that isn't an area (combat, the title, the paperdoll on its own): the neutral fill, no sun, no torch, the dark background.</summary>
    public void ShowNeutral()
    {
        Fill(0.65f, FillSky, FillGround);
        Tone(1f);
        Sun(null, dark: false);
        Key(1f);
        LeaveArea();
    }

    /// <summary>Puts out what only an area has: its sky, its lamps and the light they throw back, and the party's torch.</summary>
    private void LeaveArea()
    {
        Sky(null, null, null, null, dark: true, overhead: true);
        Daylight = false;
        _carriedLight = null;
        Carry(false, Vector3.Zero);
        Bounce(null);
        _areaLights = [];
        ShowStationaryLights([], 0);
    }

    /// <summary>Lights the area the party stands in.</summary>
    public void ShowArea(RuleSet rules, ModuleSet set, Definition area, bool dark, bool overhead, AreaLighting lighting, AreaSky sky, IReadOnlyList<AreaLight>? stationaryLights = null, double skyTransition = 0)
    {
        _areaLights = dark || stationaryLights is null ? [] : [.. stationaryLights.Where(Shines)];
        if (_areaLights.Count == 0)
        {
            ShowStationaryLights([], 0);
        }

        _overhead = overhead;
        AreaBouncedLight? bounced = dark ? null : lighting.Bounced;
        Bounce(bounced);
        float keyScale = 1f;
        if (dark)
        {
            Fill(0.02f, FillSky, FillGround);
            Tone(1f);
        }
        else if (bounced is not null)
        {
            // The probes add what the lamps, the sun and the sky throw back, so all the scene gives of itself is an even
            // floor of light under that.
            Vector3 color = AreaMaterials.TryParseHexColor(lighting.Tint, out Vector3 tint) ? Linear(tint) : FillSky;
            FillEvenly(Math.Clamp(lighting.Ambient, 0f, 1f), color);
            Tone(lighting);
            keyScale = 0f;
        }
        else if (lighting.HasLighting)
        {
            float ambient = Math.Clamp(lighting.Ambient, 0f, 1f);
            Vector3 skyColor = FillSky;
            Vector3 groundColor = FillGround;
            if (AreaMaterials.TryParseHexColor(lighting.Tint, out Vector3 tint))
            {
                skyColor = tint;
                groundColor = tint * 0.85f;
            }

            // An area that authors its lighting sets the rig's share too: the fill and key follow its ambient, so a
            // dungeon goes dark and night falls; under a sun the fill is the sky's smaller share beside it.
            float rig = lighting.Sun is null ? ambient : ambient * SkyShareUnderSun;
            Fill(0.02f + (MathF.Pow(ambient, 1.6f) * 0.63f), skyColor, groundColor, rig);
            Tone(lighting);
            keyScale = ambient;
        }
        else
        {
            Fill(0.65f, FillSky, FillGround);
            Tone(1f);
        }

        Sun(lighting.Sun, dark);
        Key(lighting.Sun is null ? keyScale : 0f);
        Sky(rules, set, area, sky, dark, overhead, lighting.Sun, skyTransition);
        Daylight = !overhead && sky.HasSky && !dark && (!lighting.HasLighting || lighting.Ambient >= 0.7f);

        // The torch: what the area authors, else first person's plain torch or, overhead, a lantern that brightens as the ambient dims.
        bool defaultLit = !dark && (overhead ? lighting.HasLighting && lighting.HasTorch : !Daylight);
        if (lighting.Carried is AreaCarriedLight authored)
        {
            _carriedLight = authored;
            _carriedLit = !dark && (authored.Lit ?? (defaultLit || (!sky.HasSky && lighting.Sun is null)));
        }
        else if (overhead)
        {
            float range = lighting.EffectiveRadius > 0 ? Math.Max(3.5f, (lighting.EffectiveRadius * 1.45f) + 1.0f) : 7.5f;
            _carriedLight = new AreaCarriedLight("#ffb347", Math.Clamp(((1f - lighting.Ambient) * 14.0f) + 1.5f, 1.5f, 15.0f), range, 1.5f, false, null);
            _carriedLit = defaultLit;
        }
        else
        {
            _carriedLight = FirstPersonTorch;
            _carriedLit = defaultLit;
        }
    }

    /// <summary>
    /// Evaluates the deterministic client-side intensity of a stationary light at <paramref name="elapsedSeconds"/>.
    /// Zero impact on Core determinism or headless transcripts (#11896).
    /// </summary>
    public static float EvaluateLightIntensity(AreaLight light, double elapsedSeconds)
    {
        if (light.Intensity <= 0f || !float.IsFinite(light.Intensity))
        {
            return 0f;
        }

        string mode = string.IsNullOrEmpty(light.Mode) ? "steady" : light.Mode;
        if (string.Equals(mode, "steady", StringComparison.OrdinalIgnoreCase))
        {
            return light.Intensity;
        }

        float minFrac = Math.Clamp(float.IsFinite(light.MinIntensity) ? light.MinIntensity : 0.35f, 0f, 1f);
        float speed = float.IsFinite(light.Speed) && light.Speed > 0f ? light.Speed : 1.0f;
        double t = double.IsFinite(elapsedSeconds) ? elapsedSeconds * speed : 0.0;
        double phaseNorm = LightPhaseOffset(light.Id);

        double factor;
        if (string.Equals(mode, "pulse", StringComparison.OrdinalIgnoreCase))
        {
            // Smooth sine breathing / alarm beacon in [minFrac, 1.0].
            double wave = 0.5 + (0.5 * Math.Sin(((t + phaseNorm) * Math.PI * 2.0)));
            factor = minFrac + ((1.0 - minFrac) * wave);
        }
        else if (string.Equals(mode, "strobe", StringComparison.OrdinalIgnoreCase))
        {
            // Crisp periodic blink: bright for 35% of each cycle, dim to minFrac otherwise.
            double cycle = (t + phaseNorm) - Math.Floor(t + phaseNorm);
            factor = cycle < 0.35 ? 1.0 : minFrac;
        }
        else if (string.Equals(mode, "flicker", StringComparison.OrdinalIgnoreCase))
        {
            // Multi-harmonic deterministic torch / faulty-fluorescent noise in [minFrac, 1.0].
            double p = phaseNorm * Math.PI * 2.0;
            double h1 = Math.Sin((t * 11.3) + p);
            double h2 = Math.Sin((t * 23.7) + (p * 1.7)) * 0.55;
            double h3 = Math.Sin((t * 47.1) + (p * 2.9)) * 0.25;
            double raw = 0.5 + (((h1 + h2 + h3) / 1.8) * 0.5);
            // Occasional brief fluorescent dip when the high-frequency beat dips sharply.
            double dipGate = Math.Sin((t * 3.1) + (p * 0.6));
            if (dipGate < -0.82 && h2 < -0.15)
            {
                raw *= 0.25;
            }

            double clamped = Math.Clamp(raw, 0.0, 1.0);
            factor = minFrac + ((1.0 - minFrac) * clamped);
        }
        else
        {
            return light.Intensity;
        }

        return (float)(light.Intensity * Math.Clamp(factor, 0.0, 1.0));
    }

    private static bool IsAnimatedMode(string? mode) =>
        !string.IsNullOrEmpty(mode)
        && !string.Equals(mode, "steady", StringComparison.OrdinalIgnoreCase);

    private static double LightPhaseOffset(string? id)
    {
        if (string.IsNullOrEmpty(id))
        {
            return 0.0;
        }

        uint hash = 2166136261u;
        foreach (char c in id)
        {
            hash ^= c;
            hash *= 16777619u;
        }

        return (hash & 0xFFFFu) / 65536.0;
    }

    /// <summary>Places the party's light at <paramref name="eye"/>, and brings the area's stationary lights up to date.</summary>
    public void Carry(Vector3 eye, double elapsedSeconds = 0.0)
    {
        Carry(_carriedLit, _overhead ? new Vector3(eye.X, eye.Y + 1.9f, eye.Z) : eye + new Vector3(0, 0.1f, 0));
        UpdateStationaryLights(eye, elapsedSeconds);
    }

    /// <summary>
    /// Shows the area's stationary lights: all of them, or the nearest <see cref="MaxUnclusteredLights"/> to
    /// <paramref name="observer"/> where the renderer goes through every light at every pixel. A light keeps its Engine
    /// light for as long as it is shown and is sent only when it changes, so that a walk past a row of lamps redraws no
    /// shadow and bakes no bounced light again.
    /// </summary>
    private void UpdateStationaryLights(Vector3 observer, double elapsedSeconds)
    {
        IReadOnlyList<AreaLight> wanted = _areaLights;
        if (wanted.Count > MaxUnclusteredLights && !_engine.RendererSettings.Read().Effective.ClusteredLighting)
        {
            int carried = _carriedLit && _carriedLight is not null ? 1 : 0;
            wanted = [.. wanted
                .OrderBy(light => Vector3.DistanceSquared(light.Position, observer))
                .ThenBy(light => light.Id, StringComparer.Ordinal)
                .Take(MaxUnclusteredLights - carried)];
        }

        if (!ReferenceEquals(wanted, _pickedLights))
        {
            _pickedLights = wanted;
            ShowStationaryLights(wanted, elapsedSeconds);
        }

        foreach (StationaryLight shown in _stationary.Values)
        {
            if (IsAnimatedMode(shown.Light.Mode))
            {
                Send(shown, shown.Sent with { Intensity = EvaluateLightIntensity(shown.Light, elapsedSeconds) });
            }
        }
    }

    private void ShowStationaryLights(IReadOnlyList<AreaLight> wanted, double elapsedSeconds)
    {
        HashSet<string> leaving = [.. _stationary.Keys];
        foreach (AreaLight light in wanted)
        {
            leaving.Remove(light.Id);
            LightDescriptor descriptor = Describe(light, elapsedSeconds);
            if (_stationary.TryGetValue(light.Id, out StationaryLight? shown))
            {
                shown.Light = light;
                Send(shown, descriptor);
            }
            else
            {
                ulong id = _ids.Lights.Take();
                Light handle = _engine.Graphics.CreateLight(new LightRequest(id, false, 0, descriptor));
                _stationary[light.Id] = new StationaryLight(id, handle) { Light = light, Sent = descriptor };
            }
        }

        foreach (string id in leaving)
        {
            _stationary.Remove(id, out StationaryLight? gone);
            gone!.Handle.Dispose();
        }
    }

    private void Send(StationaryLight shown, LightDescriptor descriptor)
    {
        if (descriptor != shown.Sent)
        {
            shown.Sent = descriptor;
            _engine.Graphics.UpdateLight(new LightUpdateRequest(shown.Handle, new LightRequest(shown.Id, false, 0, descriptor)));
        }
    }

    private static bool Shines(AreaLight light) =>
        light.Range > 0f && float.IsFinite(light.Range)
        && light.Intensity > 0f && float.IsFinite(light.Intensity)
        && float.IsFinite(light.Position.X) && float.IsFinite(light.Position.Y) && float.IsFinite(light.Position.Z);

    private static LightDescriptor Describe(AreaLight light, double elapsedSeconds)
    {
        LightBeam beam = light.Beam;
        Vector3 color = AreaMaterials.TryParseHexColor(light.Color, out Vector3 parsed) ? parsed : Vector3.One;
        return new LightDescriptor(
            beam.IsSpot ? LightKind.Spot : LightKind.Point,
            color,
            EvaluateLightIntensity(light, elapsedSeconds),
            true,
            light.Position,
            Vector3.Normalize(light.Aim),
            true,
            light.Range,
            beam.Falloff,
            beam.IsSpot ? float.DegreesToRadians(beam.ConeAngle) / 2 : 0f,
            beam.IsSpot ? beam.ConeSoftness : 0f,
            beam.CastsShadows ? LightShadowIntent.Requested : LightShadowIntent.Disabled)
        {
            ShadowResolution = (uint)(beam.ShadowSize ?? 0),
        };
    }

    private void Carry(bool lit, Vector3 position)
    {
        AreaCarriedLight light = _carriedLight ?? FirstPersonTorch;
        bool on = lit && _carriedLight is not null;
        Vector3 at = on ? position : Vector3.Zero;
        string key = $"{on}|{light}|{at.X:F3},{at.Y:F3},{at.Z:F3}";
        if (key == _carriedKey)
        {
            return;
        }

        _carriedKey = key;
        _engine.Graphics.UpdateLight(new LightUpdateRequest(_carried, CarriedRequest(light, on, at)));
    }

    private void Fill(float intensity, Vector3 skyColor, Vector3 groundColor, float rig = 1f) =>
        Fill($"{intensity:F3}|{skyColor}|{groundColor}|{rig:F3}", Hemisphere(skyColor, groundColor, intensity, rig));

    private void FillEvenly(float intensity, Vector3 color) =>
        Fill($"{intensity:F3}|{color}", new LightRequest(_fillId, false, 0, new LightDescriptor(
            LightKind.Ambient, color, intensity, true, Vector3.Zero, -Vector3.UnitY, false, 0, 0, 0, 0, LightShadowIntent.Disabled)));

    private void Fill(string key, LightRequest light)
    {
        if (key == _fillKey)
        {
            return;
        }

        _fillKey = key;
        _engine.Graphics.UpdateLight(new LightUpdateRequest(_fill, light));
    }

    // The picture's brightness where an area doesn't say: it darkens with the ambient.
    private static float ExposureUnder(float ambient) => 0.14f + (ambient * 0.86f);

    private void Tone(AreaLighting lighting) =>
        Tone(lighting.Exposure ?? ExposureUnder(Math.Clamp(lighting.Ambient, 0f, 1f)), lighting.ToneMapping);

    private void Tone(float exposure, string? curve = null)
    {
        string key = $"{exposure:F3}|{curve}";
        if (key == _toneKey)
        {
            return;
        }

        _toneKey = key;
        ToneMappingOperator mapping = curve switch
        {
            "neutral" => ToneMappingOperator.Neutral,
            "aces" => ToneMappingOperator.AcesFilmic,
            "rolloff" => ToneMappingOperator.Rolloff,
            _ => ToneMappingOperator.None,
        };
        _engine.CameraView.SetToneMapping(new ToneMappingRequest(mapping, exposure));
    }

    private void Bounce(AreaBouncedLight? light)
    {
        if (light == _bounced)
        {
            return;
        }

        _bounced = light;
        _engine.CameraView.SetIndirectLight(light is null ? default : ProbesOf(light));
    }

    private static IndirectLightRequest ProbesOf(AreaBouncedLight light)
    {
        Vector3 min = new((float)light.Min.X, (float)light.Min.Z, (float)light.Min.Y);
        Vector3 max = new((float)light.Max.X, (float)light.Max.Z, (float)light.Max.Y);
        return new IndirectLightRequest
        {
            Center = (min + max) / 2,
            Extent = (max - min) / 2,
            Spacing = (float)light.Spacing,
            Bounces = (uint)light.Bounces,

            // The even fill stays where the probes are too, and they add to it.
            Ambient = IndirectAmbient.Floor,
        };
    }

    private void Key(float scale)
    {
        if (scale == _keyScale)
        {
            return;
        }

        _keyScale = scale;
        _engine.Graphics.UpdateLight(new LightUpdateRequest(_key, KeyRequest(scale)));
    }

    private void Sun(AreaSun? sun, bool dark)
    {
        bool on = sun is { Up: true } && !dark;
        Vector3 color = Vector3.One;
        float intensity = 0;
        Vector3 direction = -Vector3.UnitY;
        if (on)
        {
            AreaMaterials.TryParseHexColor(sun!.Color, out color);

            // Low suns are weaker and warmer: dawn and dusk.
            float height = Math.Clamp(sun.Elevation, 0f, 1f);
            color = Vector3.Lerp(color * DuskWarmth, color, MathF.Sqrt(height));
            intensity = sun.Intensity * MathF.Min(1f, height * 2.5f);
            direction = Vector3.Normalize(new Vector3(sun.DirectionX, sun.DirectionY, sun.DirectionZ));
        }

        string key = $"{on}|{color}|{intensity:F3}|{direction}|{sun?.Shadows}";
        if (key == _sunKey)
        {
            return;
        }

        _sunKey = key;
        _engine.Graphics.UpdateLight(new LightUpdateRequest(_sun, SunRequest(color, intensity, direction, on, sun?.Shadows == true)));
    }

    private void Sky(RuleSet? rules, ModuleSet? set, Definition? area, AreaSky? sky, bool dark, bool overhead, AreaSun? sun = null, double transition = 0)
    {
        // Only a first-person area opens to the sky; overhead maps and dungeons keep the dark background.
        bool open = sky is { HasSky: true } && !dark && !overhead;
        Definition? dayAsset = open && sky!.HasPanorama ? rules!.Reference(area!, "$.sky.panorama") : null;
        Definition? nightAsset = open && sky!.HasNightPanorama ? rules!.Reference(area!, "$.sky.night.panorama") : null;
        RenderResource? day = dayAsset is null ? null : _art.TextureFor(set!, dayAsset);
        RenderResource? night = nightAsset is null ? null : _art.TextureFor(set!, nightAsset);

        // A panorama blends only with another image, so a panorama sky with a night colour blends with a plain
        // image of that colour.
        string? plainNight = null;
        if (open && sun is not null && day is not null && night is null && sky!.NightColor is string nightColor)
        {
            plainNight = nightColor;
            night = PlainSky(nightColor);
        }

        // Night comes on as a timed sun sinks to the horizon: a quarter of its height above it is full day.
        float nightAmount = 0f;
        if (open && sun is not null && (sky!.NightColor is not null || night is not null))
        {
            float t = Math.Clamp(sun.Elevation / 0.25f, 0f, 1f);
            nightAmount = 1f - (t * t * (3f - (2f * t)));
        }

        Color background = DefaultBackground;
        if (open && AreaMaterials.TryParseHexColor(sky!.Color, out Vector3 srgb))
        {
            Vector3 linear = Linear(srgb);
            if (AreaMaterials.TryParseHexColor(sky.NightColor, out Vector3 nightSrgb))
            {
                linear = Vector3.Lerp(linear, Linear(nightSrgb), nightAmount);
            }

            background = new Color(linear.X, linear.Y, linear.Z, 1f);
        }

        Vector3 haze = default;
        bool hasHaze = open && AreaMaterials.TryParseHexColor(sky!.Horizon, out haze);
        bool sunDisc = open && sun is { Up: true };
        float skyLight = open ? sky!.Light : 0f;
        string key = $"{open}|{dayAsset?.QualifiedId}|{nightAsset?.QualifiedId ?? plainNight}|{nightAmount:F2}|{background.R:F4},{background.G:F4},{background.B:F4}|{hasHaze}:{haze}|{sunDisc}|{skyLight:F3}";
        if (key == _skyKey)
        {
            return;
        }

        _skyKey = key;
        _skyEaseSeconds = 0;
        PlainSkyLook look = new(background, hasHaze ? Linear(haze) : Vector3.Zero, hasHaze ? 6f : 0f, sunDisc);
        if (day is not null && night is not null)
        {
            _engine.CameraView.SetSkyBackgroundBlend(new SkyBackgroundBlendRequest(day, night, nightAmount));
            SendAtmosphere(look);
            _skyShown = null;
        }
        else if (day is not null)
        {
            _engine.CameraView.SetSkyBackground(day);
            SendAtmosphere(look);
            _skyShown = null;
        }
        else if (transition > 0 && _skyShown is PlainSkyLook shown)
        {
            // A painted sky changes at once; a plain one eases over the script's transition, stepped by TickSky.
            _skyFrom = shown;
            _skyTo = look;
            _skyEaseSeconds = transition;
            _skyEaseElapsed = 0;
        }
        else
        {
            SendPlainSky(look);
        }

        _engine.CameraView.SetSkyLight(new SkyLightRequest(skyLight));
    }

    /// <summary>Moves a running sky ease on by <paramref name="deltaSeconds"/>; true when it sent a new sky.</summary>
    public bool TickSky(double deltaSeconds)
    {
        if (_skyEaseSeconds <= 0 || _skyFrom is not PlainSkyLook from || _skyTo is not PlainSkyLook to)
        {
            return false;
        }

        _skyEaseElapsed = Math.Min(_skyEaseSeconds, _skyEaseElapsed + deltaSeconds);
        float t = (float)(_skyEaseElapsed / _skyEaseSeconds);
        t = t * t * (3f - (2f * t));
        Color background = new(
            float.Lerp(from.Background.R, to.Background.R, t),
            float.Lerp(from.Background.G, to.Background.G, t),
            float.Lerp(from.Background.B, to.Background.B, t),
            1f);
        Vector3 haze = from.HazeStrength > 0 && to.HazeStrength > 0
            ? Vector3.Lerp(from.Haze, to.Haze, t)
            : (to.HazeStrength > 0 ? to.Haze : from.Haze);
        SendPlainSky(new PlainSkyLook(background, haze, float.Lerp(from.HazeStrength, to.HazeStrength, t), t < 0.5f ? from.SunDisc : to.SunDisc));
        if (_skyEaseElapsed >= _skyEaseSeconds)
        {
            _skyEaseSeconds = 0;
        }

        return true;
    }

    private void SendPlainSky(PlainSkyLook look)
    {
        _engine.CameraView.SetBackgroundColor(new SetBackgroundColorRequest(look.Background));
        SendAtmosphere(look);
        _skyShown = look;
    }

    // The atmosphere draws the sun's disc where the sun light shines from, and turns fog toward the horizon haze looking into it.
    private void SendAtmosphere(PlainSkyLook look)
    {
        bool hasHaze = look.HazeStrength > 0;
        _engine.CameraView.SetAtmosphere(look.SunDisc || hasHaze
            ? new AtmosphereRequest(0, 0, hasHaze ? new Color(look.Haze.X, look.Haze.Y, look.Haze.Z, 1f) : new Color(0, 0, 0, 1), look.HazeStrength, look.SunDisc ? 1.4f : 0f, look.SunDisc ? 0.3f : 0f)
            : default);
    }

    // The scene's fill over the rig's hemisphere, as one light.
    private LightRequest Hemisphere(Vector3 skyColor, Vector3 groundColor, float intensity, float rig = 1f) =>
        new(_fillId, false, 0, new LightDescriptor(
            LightKind.Hemisphere, (RigSky * rig) + (skyColor * intensity), 1f, true, Vector3.Zero, -Vector3.UnitY, false, 0, 0, 0, 0,
            LightShadowIntent.Disabled, 0, 0, false, (RigGround * rig) + (groundColor * intensity)));

    private LightRequest KeyRequest(float scale) =>
        new(_keyId, false, 0, new LightDescriptor(
            LightKind.Directional, Vector3.One, KeyIntensity * scale, scale > 0, Vector3.Zero, KeyDirection, false, 0, 0, 0, 0,
            LightShadowIntent.Disabled));

    private LightRequest SunRequest(Vector3 color, float intensity, Vector3 direction, bool enabled, bool shadows) =>
        new(_sunId, false, 0, new LightDescriptor(
            LightKind.Directional, color, intensity, enabled, Vector3.Zero, direction, true, 48f, 0, 0, 0,
            shadows ? LightShadowIntent.Requested : LightShadowIntent.Disabled, 0, 0, true));

    private LightRequest CarriedRequest(AreaCarriedLight light, bool enabled, Vector3 position)
    {
        AreaMaterials.TryParseHexColor(light.Color, out Vector3 color);
        return new(_carriedId, false, 0, new LightDescriptor(
            LightKind.Point, color, light.Intensity, enabled, position, -Vector3.UnitY, true, light.Range, light.Decay, 0, 0,
            light.Shadows ? LightShadowIntent.Requested : LightShadowIntent.Disabled, 0, 0, true));
    }

    private static Vector3 Linear(Vector3 srgb) => new(SrgbToLinear(srgb.X), SrgbToLinear(srgb.Y), SrgbToLinear(srgb.Z));

    private static float SrgbToLinear(float c) => c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);

    // A small image of one sky colour, for blending with a panorama; the texture holds sRGB like the panoramas.
    private RenderResource PlainSky(string color)
    {
        if (_plainSkies.TryGetValue(color, out RenderResource? texture))
        {
            return texture;
        }

        AreaMaterials.TryParseHexColor(color, out Vector3 srgb);
        byte[] rgba = new byte[4 * 4 * 4];
        for (int i = 0; i < rgba.Length; i += 4)
        {
            rgba[i] = (byte)Math.Round(Math.Clamp(srgb.X, 0f, 1f) * 255f);
            rgba[i + 1] = (byte)Math.Round(Math.Clamp(srgb.Y, 0f, 1f) * 255f);
            rgba[i + 2] = (byte)Math.Round(Math.Clamp(srgb.Z, 0f, 1f) * 255f);
            rgba[i + 3] = 255;
        }

        using ContentReference content = _engine.Content.AdmitReference(new ContentAdmissionRequest(
            $"sky-{color.TrimStart('#')}.png", EnvironmentalFx.EncodeRgbaPng(4, 4, rgba), Array.Empty<ContentSourceFile>()));
        texture = _engine.Graphics.OpenResourceFromContent(new RenderResourceContentRequest(content, TextureFilter.Linear, TextureWrap.Clamp)).Handle;
        _plainSkies[color] = texture;
        return texture;
    }

    public void Dispose()
    {
        foreach (RenderResource texture in _plainSkies.Values)
        {
            texture.Dispose();
        }

        _plainSkies.Clear();
        ShowStationaryLights([], 0);
        _carried.Dispose();
        _sun.Dispose();
        _key.Dispose();
        _fill.Dispose();
    }
}
