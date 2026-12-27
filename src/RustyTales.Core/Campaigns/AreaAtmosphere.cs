using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains;

namespace RustyTales.Core.Campaigns;

/// <summary>Resolved atmosphere sub-blocks for one area after layering <c>campaign.atmosphere</c> defaults underneath <c>area.atmosphere</c> (#11762).</summary>
public readonly record struct ResolvedAreaAtmosphere(
    bool HasAny,
    JsonElement? Fog,
    string? ResolvedFogColor,
    JsonElement? Bloom,
    JsonElement? Wind,
    JsonElement? Precipitation,
    Definition? FxOwner,
    JsonElement? Fx,
    Definition? AmbientOwner,
    JsonElement? Ambient);

/// <summary>
/// Pure-Core resolver for effective area atmosphere: inherits <c>campaign.atmosphere</c> defaults
/// when an area does not declare an explicit sub-block, skips inherited outdoor <c>fog</c>/<c>wind</c>/<c>precipitation</c>
/// for areas marked <c>continuous.indoor: true</c> (unless the area declares its own), and resolves
/// <c>fog.color: "horizon"</c> against the area's live evaluated <see cref="AreaSky"/>.
/// </summary>
public static class AreaAtmosphereResolver
{
    public const string DefaultFogHex = "#14141c";

    /// <summary>True when <paramref name="area"/> explicitly marks <c>continuous.indoor: true</c>.</summary>
    public static bool IsExplicitlyIndoor(Definition area) =>
        area.Json.TryGetProperty("continuous", out JsonElement cont)
        && cont.ValueKind == JsonValueKind.Object
        && cont.TryGetProperty("indoor", out JsonElement indoorEl)
        && indoorEl.ValueKind == JsonValueKind.True;

    /// <summary>
    /// Resolves the effective atmosphere for <paramref name="area"/> under <paramref name="campaign"/> and live
    /// <paramref name="sky"/>; a script's <c>set_atmosphere</c> <paramref name="runtime"/> override replaces each
    /// sub-block it sets.
    /// </summary>
    public static ResolvedAreaAtmosphere Resolve(Definition area, Definition? campaign, AreaSky? sky = null, AtmosphereOverride? runtime = null)
    {
        ResolvedAreaAtmosphere authored = ResolveAuthored(area, campaign, sky);
        if (runtime is null)
        {
            return authored;
        }

        JsonElement? fog = runtime.Fog ?? authored.Fog;
        JsonElement? bloom = runtime.Bloom ?? authored.Bloom;
        JsonElement? wind = runtime.Wind ?? authored.Wind;
        JsonElement? precipitation = runtime.Precipitation ?? authored.Precipitation;
        string? fogColor = fog is JsonElement fogEl ? ResolveFogColorHex(fogEl, sky) : null;
        bool hasAny = fog.HasValue || bloom.HasValue || wind.HasValue || precipitation.HasValue || authored.Fx.HasValue || authored.Ambient.HasValue;
        return authored with
        {
            HasAny = hasAny,
            Fog = fog,
            ResolvedFogColor = fogColor,
            Bloom = bloom,
            Wind = wind,
            Precipitation = precipitation,
        };
    }

    /// <summary>The rain that falls in <paramref name="area"/> now, in millimetres an hour, as the campaign, the area or a script has it.</summary>
    public static double RainIn(Definition area, CampaignState campaign) =>
        Resolve(area, campaign.Campaign, runtime: campaign.Features.AtmosphereOverrides.GetValueOrDefault(area.QualifiedId)).Precipitation?.OptionalDouble("rain") ?? 0;

    /// <summary>
    /// The scene wind applied to <c>CameraView.SetWind</c> from resolved <c>atmosphere.wind</c>:
    /// unit direction (<c>DirEast</c>, <c>DirSouth</c>), <c>Strength</c>, <c>Gust</c>, and resulting horizontal velocity (<c>East</c>, <c>South</c>).
    /// </summary>
    public static (double DirEast, double DirSouth, double Strength, double Gust, double East, double South) SceneWindOf(JsonElement? windJson)
    {
        if (windJson is not JsonElement wind)
        {
            return (1, 0, 0, 0, 0, 0);
        }

        double dx = 1;
        double dz = 0;
        double vectorSpeed = 0;
        if (wind.TryGetProperty("vector", out JsonElement vec) && vec.ValueKind == JsonValueKind.Array && vec.GetArrayLength() >= 2)
        {
            double vx = vec[0].GetDouble();
            double vz = vec[1].GetDouble();
            vectorSpeed = Math.Sqrt((vx * vx) + (vz * vz));
            if (!wind.TryGetProperty("direction", out _))
            {
                dx = vx;
                dz = vz;
            }
        }

        if (wind.TryGetProperty("direction", out JsonElement dir) && dir.ValueKind == JsonValueKind.Array && dir.GetArrayLength() >= 2)
        {
            dx = dir[0].GetDouble();
            dz = dir[1].GetDouble();
        }

        double len = Math.Sqrt((dx * dx) + (dz * dz));
        if (len > 1e-6)
        {
            dx /= len;
            dz /= len;
        }
        else
        {
            dx = 1;
            dz = 0;
        }

        double strength = wind.OptionalDouble("strength")
            ?? wind.OptionalDouble("speed")
            ?? vectorSpeed;
        double gust = wind.OptionalDouble("gust") ?? 0;
        return (dx, dz, strength, gust, dx * strength, dz * strength);
    }

    /// <summary>
    /// Supplemental wind vector [east, south, up] in m/s passed to Engine <c>SmokePresentation.Update</c> so exterior smoke
    /// plumes follow <see cref="WindIn"/> once without double-counting the scene wind already sent to <c>CameraView.SetWind</c> (#12994).
    /// </summary>
    public static (double East, double South, double Up) SmokeDriftWindIn(Definition area, CampaignState campaign)
    {
        (double east, double south, double up) = WindIn(area, campaign);
        JsonElement? atmoWind = Resolve(area, campaign.Campaign, runtime: campaign.Features.AtmosphereOverrides.GetValueOrDefault(area.QualifiedId)).Wind;
        (_, _, _, _, double sceneEast, double sceneSouth) = SceneWindOf(atmoWind);
        return (east - sceneEast, south - sceneSouth, up);
    }

    /// <summary>
    /// The outside wind in <paramref name="area"/> now, in metres a second [east, south, up], combining runtime
    /// <c>set_wind</c>/<c>set_flows</c>, authored <c>area.flows.wind</c>, and <c>atmosphere.wind</c> (including <c>set_atmosphere</c>).
    /// </summary>
    public static (double East, double South, double Up) WindIn(Definition area, CampaignState campaign)
    {
        if (Domains.Flows.FlowsDomain.StateOf(campaign.Domains).Areas.GetValueOrDefault(area.QualifiedId)?.Wind is (double fx, double fy, double fz))
        {
            return (fx, fy, fz);
        }

        if (Domains.Flows.AreaFlows.Of(area)?.Wind is (double ax, double ay, double az))
        {
            return (ax, ay, az);
        }

        if (Resolve(area, campaign.Campaign, runtime: campaign.Features.AtmosphereOverrides.GetValueOrDefault(area.QualifiedId)).Wind is JsonElement wind)
        {
            if (wind.TryGetProperty("vector", out JsonElement vec) && vec.ValueKind == JsonValueKind.Array && vec.GetArrayLength() == 3)
            {
                return (vec[0].GetDouble(), vec[1].GetDouble(), vec[2].GetDouble());
            }

            double speed = wind.OptionalDouble("speed") ?? wind.OptionalDouble("strength") ?? 0;
            if (speed > 0)
            {
                double dx = 1;
                double dz = 0;
                if (wind.TryGetProperty("direction", out JsonElement dir) && dir.ValueKind == JsonValueKind.Array && dir.GetArrayLength() >= 2)
                {
                    dx = dir[0].GetDouble();
                    dz = dir[1].GetDouble();
                }

                double len = Math.Sqrt((dx * dx) + (dz * dz));
                if (len > 1e-6)
                {
                    return (dx / len * speed, dz / len * speed, 0);
                }
            }
        }

        return (0, 0, 0);
    }

    private static ResolvedAreaAtmosphere ResolveAuthored(Definition area, Definition? campaign, AreaSky? sky)
    {
        bool hasArea = area.Json.TryGetProperty("atmosphere", out JsonElement areaAtmo) && areaAtmo.ValueKind == JsonValueKind.Object;
        bool hasCampaign = campaign is not null
            && campaign.Json.TryGetProperty("atmosphere", out JsonElement campAtmo)
            && campAtmo.ValueKind == JsonValueKind.Object;
        if (!hasArea && !hasCampaign)
        {
            return default;
        }

        JsonElement campObj = hasCampaign ? campaign!.Json.GetProperty("atmosphere") : default;
        bool inheritOutdoor = !IsExplicitlyIndoor(area);

        JsonElement? fog = PickSubBlock(hasArea, areaAtmo, hasCampaign && inheritOutdoor, campObj, "fog");
        JsonElement? bloom = PickSubBlock(hasArea, areaAtmo, hasCampaign, campObj, "bloom");
        JsonElement? wind = PickSubBlock(hasArea, areaAtmo, hasCampaign && inheritOutdoor, campObj, "wind");
        JsonElement? precipitation = PickSubBlock(hasArea, areaAtmo, hasCampaign && inheritOutdoor, campObj, "precipitation");

        Definition? fxOwner = null;
        JsonElement? fx = null;
        if (hasArea && areaAtmo.TryGetProperty("fx", out JsonElement areaFx))
        {
            fxOwner = area;
            fx = areaFx;
        }
        else if (hasCampaign && campObj.TryGetProperty("fx", out JsonElement campFx))
        {
            fxOwner = campaign;
            fx = campFx;
        }

        Definition? ambientOwner = null;
        JsonElement? ambient = null;
        if (hasArea && areaAtmo.TryGetProperty("ambient", out JsonElement areaAmb))
        {
            ambientOwner = area;
            ambient = areaAmb;
        }
        else if (hasCampaign && campObj.TryGetProperty("ambient", out JsonElement campAmb))
        {
            ambientOwner = campaign;
            ambient = campAmb;
        }

        string? resolvedFogColor = fog is JsonElement fogEl ? ResolveFogColorHex(fogEl, sky) : null;
        bool hasAny = fog.HasValue || bloom.HasValue || wind.HasValue || precipitation.HasValue || fx.HasValue || ambient.HasValue;
        return new ResolvedAreaAtmosphere(hasAny, fog, resolvedFogColor, bloom, wind, precipitation, fxOwner, fx, ambientOwner, ambient);
    }

    /// <summary>
    /// Resolves <c>fog.color</c>: when <c>"horizon"</c>, matches <paramref name="sky"/>'s live
    /// <see cref="AreaSky.Horizon"/> (falling back to <see cref="AreaSky.Color"/>, then <see cref="DefaultFogHex"/>).
    /// </summary>
    public static string ResolveFogColorHex(JsonElement fog, AreaSky? sky)
    {
        if (fog.TryGetProperty("color", out JsonElement colorEl) && colorEl.ValueKind == JsonValueKind.String)
        {
            string raw = colorEl.GetString()!.Trim();
            if (string.Equals(raw, "horizon", StringComparison.OrdinalIgnoreCase))
            {
                return !string.IsNullOrWhiteSpace(sky?.Horizon)
                    ? sky.Horizon!
                    : !string.IsNullOrWhiteSpace(sky?.Color)
                        ? sky.Color!
                        : DefaultFogHex;
            }

            return raw;
        }

        return DefaultFogHex;
    }

    private static JsonElement? PickSubBlock(bool hasArea, JsonElement areaAtmo, bool allowCampaign, JsonElement campAtmo, string name)
    {
        if (hasArea && areaAtmo.TryGetProperty(name, out JsonElement a))
        {
            return a;
        }

        if (allowCampaign && campAtmo.TryGetProperty(name, out JsonElement c))
        {
            return c;
        }

        return null;
    }
}
