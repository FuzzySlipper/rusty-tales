using RustyTales.Core.Rules;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Conditions;
using RustyTales.Core.Domains.Systemic;
using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Grids;

namespace RustyTales.Core.Domains;

/// <summary>Evaluated lighting and overhead visibility state for an area.</summary>
public sealed record AreaLighting(
    bool HasLighting,
    float Ambient,
    string? Tint,
    int EffectiveRadius,
    bool HasTorch,
    bool LineOfSight,
    IReadOnlySet<(int X, int Y)>? VisibleCells,
    AreaSun? Sun = null,
    AreaCarriedLight? Carried = null);

/// <summary>
/// An area's evaluated sun: the direction its light travels (x east, y up,
/// z south), its height above the horizon (0 at the horizon or below, 1
/// overhead; 1 for a fixed direction) and whether it casts shadows.
/// </summary>
public sealed record AreaSun(string Color, float Intensity, float DirectionX, float DirectionY, float DirectionZ, float Elevation, bool Shadows)
{
    public bool Up => Elevation > 0;
}

/// <summary>The light the party carries in an area; <see cref="Lit"/> is null where the scene's default rule decides.</summary>
public sealed record AreaCarriedLight(string Color, float Intensity, float Range, float Decay, bool Shadows, bool? Lit);

/// <summary>Evaluated open-sky state for a first-person outdoor area.</summary>
public sealed record AreaSky(
    bool HasSky,
    string? Color,
    string? Horizon,
    bool HasPanorama = false,
    float Light = 0,
    string? NightColor = null,
    bool HasNightPanorama = false);

/// <summary>Resolved Fog of War visibility for an area's map and minimap.</summary>
public sealed record AreaMapVisibility(
    bool Enabled,
    int Width,
    int Height,
    IReadOnlySet<(int X, int Y)> VisibleCells,
    IReadOnlySet<(int X, int Y)> ExploredCells)
{
    public bool IsVisible(int x, int y) => !Enabled || VisibleCells.Contains((x, y));

    public bool IsExplored(int x, int y) => !Enabled || ExploredCells.Contains((x, y)) || VisibleCells.Contains((x, y));
}

/// <summary>Player-filtered 2D terrain grid with glyph legend for tilemap areas.</summary>
public sealed record PlayerTerrainMap(
    int Width,
    int Height,
    bool Wrap,
    int PartyX,
    int PartyY,
    Facing PartyFacing,
    IReadOnlyList<string> Rows,
    IReadOnlyDictionary<string, string> Legend,
    int OriginX = 0,
    int OriginY = 0,
    int FullWidth = 0,
    int FullHeight = 0)
{
    /// <summary>Formats the terrain map with coordinate rulers and legend for console/CLI callers.</summary>
    public string FormatText()
    {
        System.Text.StringBuilder sb = new();
        sb.Append("    ");
        for (int x = 0; x < Width; x++)
        {
            sb.Append(((OriginX + x) % 10).ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        sb.AppendLine();
        for (int y = 0; y < Rows.Count; y++)
        {
            sb.Append((OriginY + y).ToString("D2", System.Globalization.CultureInfo.InvariantCulture));
            sb.Append("  ");
            sb.AppendLine(Rows[y]);
        }

        sb.Append("Legend: ");
        sb.Append(string.Join(" | ", Legend.Select(kv => $"{kv.Key}={kv.Value}")));
        if (Wrap)
        {
            sb.Append(" (wraps edges)");
        }

        return sb.ToString();
    }
}

/// <summary>Sight and light in an area: sky, lighting, line of sight, fog of war, the player's map and dynamic tiles.</summary>
public sealed class Lighting(CampaignRunner runner)
{
    private CampaignState State => runner.State;

    private RuleSet Rules => runner.Rules;

    private const int DefaultFirstPersonSightRadius = 5;
    private const int DefaultOverheadSightRadius = 6;
    private const int LargeMapWindowThreshold = 64;
    private const int LargeMapWindowSpan = 49;
    private const int LargeMapMaxUnboundedLosRadius = 32;
    private static readonly IReadOnlySet<(int X, int Y)> EmptyCells = new HashSet<(int X, int Y)>();

    /// <summary>
    /// Computes the minimap/terrain render window for an area. Areas up to 64×64 render in full;
    /// larger continuous worlds render a clamped 49×49 window centered on the party.
    /// </summary>
    public static (int OriginX, int OriginY, int Width, int Height) ComputeMapWindow(
        int mapWidth,
        int mapHeight,
        int centerX,
        int centerY,
        int maxSpan = LargeMapWindowSpan)
    {
        if (mapWidth <= LargeMapWindowThreshold && mapHeight <= LargeMapWindowThreshold)
        {
            return (0, 0, mapWidth, mapHeight);
        }

        int winW = Math.Min(mapWidth, maxSpan);
        int winH = Math.Min(mapHeight, maxSpan);
        int originX = Math.Clamp(centerX - (winW / 2), 0, Math.Max(0, mapWidth - winW));
        int originY = Math.Clamp(centerY - (winH / 2), 0, Math.Max(0, mapHeight - winH));
        return (originX, originY, winW, winH);
    }
    /// <summary>Evaluates <c>area.sky</c> (default zenith/horizon colors plus conditional <c>when</c> overrides).</summary>
    public AreaSky EvaluateSky(Definition? area = null)
    {
        Definition targetArea = area ?? State.Area;
        if (!targetArea.Json.TryGetProperty("sky", out JsonElement sky))
        {
            return new AreaSky(false, null, null);
        }

        string? color = sky.TryGetProperty("color", out JsonElement colorEl) ? colorEl.GetString() : null;
        string? horizon = sky.TryGetProperty("horizon", out JsonElement horizonEl) ? horizonEl.GetString() : null;
        if (sky.TryGetProperty("when", out JsonElement overrides))
        {
            int index = 0;
            foreach (JsonElement entry in overrides.EnumerateArray())
            {
                if (runner.IsTrue(targetArea, $"$.sky.when[{index}].when"))
                {
                    color = entry.GetProperty("color").GetString()!;
                    horizon = entry.TryGetProperty("horizon", out JsonElement overrideHorizon)
                        ? overrideHorizon.GetString()
                        : null;
                    break;
                }

                index++;
            }
        }

        bool panorama = sky.TryGetProperty("panorama", out _);
        float light = sky.TryGetProperty("light", out JsonElement lightEl) ? (float)lightEl.GetDouble() : 0f;
        string? nightColor = null;
        bool nightPanorama = false;
        if (sky.TryGetProperty("night", out JsonElement night))
        {
            nightColor = night.TryGetProperty("color", out JsonElement nightColorEl) ? nightColorEl.GetString() : null;
            nightPanorama = night.TryGetProperty("panorama", out _);
        }

        return new AreaSky(true, color, horizon, panorama, light, nightColor, nightPanorama);
    }
    /// <summary>
    /// Evaluates <c>area.lighting</c> (ambient brightness, optional conditional tint, base/torch light radius,
    /// and tile/edge line-of-sight visible cells) against the current campaign and area state.
    /// </summary>
    public AreaLighting EvaluateLighting(Definition? area = null)
    {
        Definition targetArea = area ?? State.Area;
        int conditionLightRadius = Systemic.StimulusEngine.MaxConditionLightRadius(runner);
        bool hasTorch = runner.PartyStatus.HasPartyTag("light") || conditionLightRadius > 0;
        bool hasInfravision = State.Features.HasVision("infravision", out int? infraRadius)
            || runner.PartyStatus.HasPartyTag("infravision")
            || runner.PartyStatus.HasPartyTag("darkvision");
        bool hasXray = State.Features.HasVision("xray", out int? xrayRadius);
        (int? viewOriginX, int? viewOriginY) = ActiveViewOrigin(targetArea);
        GlobalLightingOverride? globalOverride = State.Features.LightingOverride;
        if (!targetArea.Json.TryGetProperty("lighting", out JsonElement lighting))
        {
            if (globalOverride is null && !hasInfravision && !hasXray)
            {
                return new AreaLighting(
                    HasLighting: false,
                    Ambient: 1f,
                    Tint: null,
                    EffectiveRadius: 0,
                    HasTorch: hasTorch,
                    LineOfSight: false,
                    VisibleCells: null);
            }

            float ovAmbient = globalOverride?.Ambient ?? (globalOverride?.Darkness == true ? (hasInfravision ? 0.35f : 0.05f) : 1f);
            int ovRadius = globalOverride?.LightRadius ?? (hasXray ? (xrayRadius ?? SightRadiusOf(targetArea)) : hasInfravision ? (infraRadius ?? 5) : 0);
            string? ovTint = globalOverride?.Tint ?? (hasInfravision && !hasTorch && globalOverride?.Darkness == true ? "#703060" : null);
            IReadOnlySet<(int X, int Y)>? ovVisible = viewOriginX is int ox && viewOriginY is int oy && ovRadius > 0
                ? ComputeVisibleCells(targetArea, ovRadius, los: !hasXray, originX: ox, originY: oy)
                : null;
            return new AreaLighting(
                HasLighting: true,
                Ambient: ovAmbient,
                Tint: ovTint,
                EffectiveRadius: ovRadius,
                HasTorch: hasTorch,
                LineOfSight: ovRadius > 0 && !hasXray,
                VisibleCells: ovVisible);
        }

        float ambient = 1f;
        if (lighting.TryGetProperty("ambient", out _))
        {
            decimal rawAmbient = runner.Evaluate(targetArea, "$.lighting.ambient", null).Number;
            ambient = Math.Clamp((float)rawAmbient, 0f, 1f);
        }

        string? tint = null;
        if (lighting.TryGetProperty("tint", out JsonElement tints))
        {
            int index = 0;
            foreach (JsonElement entry in tints.EnumerateArray())
            {
                string path = $"$.lighting.tint[{index}]";
                if (!entry.TryGetProperty("when", out _) || runner.IsTrue(targetArea, $"{path}.when"))
                {
                    tint = entry.GetProperty("color").GetString();
                    break;
                }

                index++;
            }
        }

        int effectiveRadius = 0;
        if (hasTorch && lighting.TryGetProperty("torch_radius", out _))
        {
            decimal rawTorch = runner.Evaluate(targetArea, "$.lighting.torch_radius", null).Number;
            effectiveRadius = Math.Max(0, (int)Math.Round(rawTorch, MidpointRounding.AwayFromZero));
        }
        else if (lighting.TryGetProperty("light_radius", out _))
        {
            decimal rawLight = runner.Evaluate(targetArea, "$.lighting.light_radius", null).Number;
            effectiveRadius = Math.Max(0, (int)Math.Round(rawLight, MidpointRounding.AwayFromZero));
        }

        if (conditionLightRadius > effectiveRadius)
        {
            effectiveRadius = conditionLightRadius;
        }

        bool los = lighting.TryGetProperty("los", out JsonElement losEl) && losEl.GetBoolean();
        AreaSun? areaSun = EvaluateSun(targetArea, lighting);
        if (globalOverride is not null)
        {
            if (globalOverride.Ambient is float overrideAmbient)
            {
                ambient = overrideAmbient;
            }
            else if (globalOverride.Darkness)
            {
                ambient = Math.Min(ambient, 0.05f);
            }

            if (globalOverride.Tint is not null)
            {
                tint = globalOverride.Tint;
            }

            if (globalOverride.LightRadius is int overrideRadius)
            {
                effectiveRadius = overrideRadius;
            }

            if (globalOverride.Sun is float overrideSun)
            {
                areaSun = overrideSun <= 0f ? null : areaSun is not null ? areaSun with { Intensity = overrideSun } : null;
            }
        }

        if (hasInfravision && !hasTorch)
        {
            ambient = Math.Max(ambient, 0.35f);
            effectiveRadius = Math.Max(effectiveRadius, infraRadius ?? 5);
            tint ??= "#703060";
        }

        if (hasXray && xrayRadius is int xr)
        {
            effectiveRadius = Math.Max(effectiveRadius, xr);
        }

        IReadOnlySet<(int X, int Y)>? visibleCells = null;
        if (viewOriginX is int vx && viewOriginY is int vy && (los || effectiveRadius > 0 || hasXray))
        {
            visibleCells = ComputeVisibleCells(targetArea, effectiveRadius, los && !hasXray, originX: vx, originY: vy);
        }

        return new AreaLighting(
            HasLighting: true,
            Ambient: ambient,
            Tint: tint,
            EffectiveRadius: effectiveRadius,
            HasTorch: hasTorch,
            LineOfSight: los,
            VisibleCells: visibleCells,
            Sun: areaSun,
            Carried: EvaluateCarried(targetArea, lighting));
    }

    private AreaSun? EvaluateSun(Definition area, JsonElement lighting)
    {
        if (!lighting.TryGetProperty("sun", out JsonElement sun))
        {
            return null;
        }

        string color = sun.TryGetProperty("color", out JsonElement colorEl) ? colorEl.GetString()! : "#fff2dc";
        float intensity = sun.TryGetProperty("intensity", out _)
            ? Math.Max(0f, (float)runner.Evaluate(area, "$.lighting.sun.intensity", null).Number)
            : 2.2f;
        bool shadows = sun.TryGetProperty("shadows", out JsonElement shadowsEl) && shadowsEl.GetBoolean();
        if (sun.TryGetProperty("direction", out JsonElement direction))
        {
            float x = (float)direction[0].GetDouble();
            float y = (float)direction[1].GetDouble();
            float z = (float)direction[2].GetDouble();
            float length = MathF.Sqrt((x * x) + (y * y) + (z * z));
            return new AreaSun(color, intensity, x / length, y / length, z / length, 1f, shadows);
        }

        // By the hour: follows the ruleset calendar's sunrise/sunset window (default 6..18), rising east and setting west.
        CalendarConfig calendar = runner.Calendar;
        double dayLength = calendar.HoursPerDay;
        double hour = sun.TryGetProperty("time", out _)
            ? (double)runner.Evaluate(area, "$.lighting.sun.time", null).Number
            : (double)runner.CurrentDate.HourOfDay;
        hour = ((hour % dayLength) + dayLength) % dayLength;
        double span = Math.Max(0.5, calendar.DaylightSunset - calendar.DaylightSunrise);
        double arc = (hour - calendar.DaylightSunrise) / span;
        float elevation = arc is > 0 and < 1 ? (float)Math.Sin(arc * Math.PI) : 0f;
        double angle = Math.Clamp(arc, 0, 1) * Math.PI;
        float towardX = (float)Math.Cos(angle);
        float towardY = Math.Max(elevation, 0.05f);
        const float towardZ = 0.35f;
        float norm = MathF.Sqrt((towardX * towardX) + (towardY * towardY) + (towardZ * towardZ));
        return new AreaSun(color, intensity, -towardX / norm, -towardY / norm, -towardZ / norm, elevation, shadows);
    }

    private AreaCarriedLight? EvaluateCarried(Definition area, JsonElement lighting)
    {
        if (!lighting.TryGetProperty("carried", out JsonElement carried))
        {
            return null;
        }

        static float Number(JsonElement owner, string name, float fallback) =>
            owner.TryGetProperty(name, out JsonElement value) ? (float)value.GetDouble() : fallback;

        string color = carried.TryGetProperty("color", out JsonElement colorEl) ? colorEl.GetString()! : "#ffcc8a";
        bool shadows = carried.TryGetProperty("shadows", out JsonElement shadowsEl) && shadowsEl.GetBoolean();
        bool? lit = carried.TryGetProperty("when", out _) ? runner.IsTrue(area, "$.lighting.carried.when") : null;
        return new AreaCarriedLight(color, Number(carried, "intensity", 1.9f), Number(carried, "range", 7f), Number(carried, "decay", 1.4f), shadows, lit);
    }

    /// <summary>Whether cell (<paramref name="x"/>, <paramref name="y"/>) is currently visible under <paramref name="lighting"/>.</summary>
    public bool IsCellVisible(int x, int y, AreaLighting? lighting = null)
    {
        AreaLighting resolved = lighting ?? EvaluateLighting();
        return resolved.VisibleCells is null || resolved.VisibleCells.Contains((x, y));
    }

    /// <summary>
    /// Evaluates persistent 3-state Fog of War (<c>unseen</c> / <c>explored</c> / <c>visible</c>)
    /// for <paramref name="area"/> (defaulting to the active area).
    /// </summary>
    public AreaMapVisibility EvaluateMapVisibility(Definition? area = null, AreaLighting? lighting = null)
    {
        Definition targetArea = area ?? State.Area;
        AreaMap map = runner.Grid.Map(targetArea);
        string mode = FogOfWarMode(targetArea);
        if (string.Equals(mode, "none", StringComparison.Ordinal))
        {
            return new AreaMapVisibility(false, map.Width, map.Height, EmptyCells, EmptyCells);
        }

        IReadOnlySet<(int X, int Y)> explored = State.ExploredCellsIn(targetArea);
        (int? viewOriginX, int? viewOriginY) = ActiveViewOrigin(targetArea);
        if (viewOriginX is not int ox || viewOriginY is not int oy || (targetArea == State.Area && State.Features.RemoteView is null && runner.Grid.IsDarkAtParty()))
        {
            return new AreaMapVisibility(true, map.Width, map.Height, EmptyCells, explored);
        }

        AreaLighting resolvedLighting = lighting ?? EvaluateLighting(targetArea);
        bool hasXray = State.Features.HasVision("xray", out int? xrayRadius);
        int radius = resolvedLighting.EffectiveRadius > 0
            ? resolvedLighting.EffectiveRadius
            : SightRadiusOf(targetArea);
        if (hasXray && xrayRadius is int xr)
        {
            radius = Math.Max(radius, xr);
        }

        HashSet<(int X, int Y)> visible = ComputeVisibleCells(targetArea, radius, los: !hasXray, originX: ox, originY: oy);
        return new AreaMapVisibility(true, map.Width, map.Height, visible, explored);
    }

    internal (int? X, int? Y) ActiveViewOrigin(Definition area)
    {
        if (State.Features.RemoteView is RemoteViewState remote)
        {
            return string.Equals(area.QualifiedId, remote.AreaId, StringComparison.Ordinal)
                ? (remote.X, remote.Y)
                : (null, null);
        }

        return area == State.Area ? (State.X, State.Y) : (null, null);
    }

    /// <summary>Records currently visible cells in the active area into persistent <see cref="CampaignState.ExploredCells"/>.</summary>
    public void RecordExploredCells(AreaLighting? lighting = null)
    {
        AreaMapVisibility visibility = EvaluateMapVisibility(State.Area, lighting);
        if (!visibility.Enabled || visibility.VisibleCells.Count == 0)
        {
            return;
        }

        foreach ((int x, int y) in visibility.VisibleCells)
        {
            State.RecordExploredCell(State.Area, x, y);
        }
    }

    /// <summary>Renders the active area's player-view ASCII map honoring Fog of War visibility.</summary>
    public string RenderPlayerMap(AreaMapVisibility? visibility = null)
    {
        if (runner.Grid.IsDarkAtParty())
        {
            return "";
        }

        AreaMapVisibility resolved = visibility ?? EvaluateMapVisibility(State.Area);
        AreaMap map = runner.Grid.PlayerMap(State.Area);
        (int originX, int originY, int winW, int winH) = ComputeMapWindow(map.Width, map.Height, State.X, State.Y);
        string arrow = State.Facing switch
        {
            Facing.North => "^^",
            Facing.East => ">>",
            Facing.South => "vv",
            _ => "<<",
        };
        Dictionary<(int X, int Y), string> markers = new() { [(State.X, State.Y)] = arrow };
        if (!resolved.Enabled)
        {
            return map.RenderRegion(originX, originY, winW, winH, markers, playerView: true);
        }

        HashSet<(int X, int Y)> revealed = [];
        for (int y = originY; y < originY + winH; y++)
        {
            for (int x = originX; x < originX + winW; x++)
            {
                if (resolved.IsExplored(x, y))
                {
                    revealed.Add((x, y));
                }
            }
        }

        return map.RenderRegion(originX, originY, winW, winH, markers, playerView: true, revealed);
    }

    /// <summary>
    /// Renders the active grid area's player-view ASCII map with column/row coordinate rulers
    /// and a compact legend for human and agent text play (<c>map</c> command).
    /// </summary>
    public string RenderAnnotatedPlayerMap(AreaMapVisibility? visibility = null)
    {
        if (runner.Grid.IsDarkAtParty())
        {
            return "";
        }

        AreaMapVisibility resolved = visibility ?? EvaluateMapVisibility(State.Area);
        AreaMap map = runner.Grid.PlayerMap(State.Area);
        (int originX, int originY, int winW, int winH) = ComputeMapWindow(map.Width, map.Height, State.X, State.Y);
        string raw = RenderPlayerMap(resolved);
        if (string.IsNullOrEmpty(raw))
        {
            return "";
        }

        int rowNumWidth = Math.Max(2, (originY + winH - 1).ToString(System.Globalization.CultureInfo.InvariantCulture).Length);
        string blankGutter = new(' ', rowNumWidth + 1);
        System.Text.StringBuilder sb = new();

        sb.Append(blankGutter);
        for (int x = originX; x < originX + winW; x++)
        {
            sb.Append(' ');
            string col = (x % 100).ToString(System.Globalization.CultureInfo.InvariantCulture).PadLeft(2);
            sb.Append(col);
        }

        sb.Append('\n');

        string[] lines = raw.TrimEnd('\n').Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            if (i % 2 == 1)
            {
                int rowY = originY + (i / 2);
                sb.Append(rowY.ToString(System.Globalization.CultureInfo.InvariantCulture).PadLeft(rowNumWidth));
                sb.Append(' ');
            }
            else
            {
                sb.Append(blankGutter);
            }

            sb.Append(lines[i]);
            sb.Append('\n');
        }

        sb.Append($"Party: ({State.X}, {State.Y}) facing {Facings.Name(State.Facing)} · Legend: ^^/>>/vv/<< = you (N/E/S/W), --/| = wall, DD/D = door");
        return sb.ToString();
    }

    /// <summary>
    /// Synthesizes a player-filtered <see cref="PlayerTerrainMap"/> for classic wall-edge grid areas
    /// (non-tilemap areas) so agent tools and <c>tales.observe</c> receive structured grid terrain data
    /// alongside the edge-based ASCII <c>map</c>.
    /// </summary>
    public PlayerTerrainMap? RenderPlayerGridTerrainMap(AreaMapVisibility? visibility = null)
    {
        if (runner.Grid.IsDarkAtParty() || Rules.AreaTilemaps.ContainsKey(State.Area))
        {
            return null;
        }

        AreaMapVisibility resolved = visibility ?? EvaluateMapVisibility(State.Area);
        AreaMap map = runner.Grid.PlayerMap(State.Area);
        bool wrap = State.Area.Json.TryGetProperty("wrap", out JsonElement wrapEl) && wrapEl.GetBoolean();
        (int originX, int originY, int winW, int winH) = ComputeMapWindow(map.Width, map.Height, State.X, State.Y);
        List<string> rows = new(winH);
        bool drewFloor = false;
        bool drewWall = false;

        for (int wy = 0; wy < winH; wy++)
        {
            int y = originY + wy;
            char[] row = new char[winW];
            for (int wx = 0; wx < winW; wx++)
            {
                int x = originX + wx;
                bool revealed = !resolved.Enabled || resolved.IsExplored(x, y) || resolved.IsVisible(x, y);
                if (!revealed)
                {
                    row[wx] = ' ';
                    continue;
                }

                if (x == State.X && y == State.Y)
                {
                    row[wx] = '@';
                    continue;
                }

                bool allBlocked = true;
                foreach (Facing dir in Enum.GetValues<Facing>())
                {
                    Edge eff = AreaMap.EffectiveEdge(runner.Grid.EdgeFor(map, x, y, dir), dir);
                    if (eff is Edge.Open or Edge.Door)
                    {
                        allBlocked = false;
                        break;
                    }
                }

                if (allBlocked)
                {
                    row[wx] = '#';
                    drewWall = true;
                }
                else
                {
                    row[wx] = '.';
                    drewFloor = true;
                }
            }

            rows.Add(new string(row));
        }

        Dictionary<string, string> legend = new(StringComparer.Ordinal)
        {
            ["@"] = $"Party at [{State.X}, {State.Y}] facing {Facings.Name(State.Facing)}",
        };
        if (drewFloor)
        {
            legend["."] = "Floor (see 'map' for wall/door edges)";
        }

        if (drewWall)
        {
            legend["#"] = "Solid wall (blocked)";
        }

        return new PlayerTerrainMap(winW, winH, wrap, State.X, State.Y, State.Facing, rows, legend, originX, originY, map.Width, map.Height);
    }

    /// <summary>
    /// Player-filtered terrain map for tilemap areas (respecting fog of war and darkness),
    /// exposing revealed terrain/landmark glyphs and a human/agent-readable legend.
    /// </summary>
    public PlayerTerrainMap? RenderPlayerTerrainMap(AreaMapVisibility? visibility = null)
    {
        if (runner.Grid.IsDarkAtParty() || !Rules.AreaTilemaps.TryGetValue(State.Area, out ResolvedTilemap? tilemap))
        {
            return null;
        }

        AreaMapVisibility resolved = visibility ?? EvaluateMapVisibility(State.Area);
        bool wrap = State.Area.Json.TryGetProperty("wrap", out JsonElement wrapEl) && wrapEl.GetBoolean();
        (int originX, int originY, int winW, int winH) = ComputeMapWindow(tilemap.Width, tilemap.Height, State.X, State.Y);
        char[][] grid = new char[winH][];
        Dictionary<char, TileGlyph> seen = [];

        for (int wy = 0; wy < winH; wy++)
        {
            int y = originY + wy;
            char[] row = new char[winW];
            for (int wx = 0; wx < winW; wx++)
            {
                int x = originX + wx;
                bool revealed = !resolved.Enabled || resolved.IsExplored(x, y) || resolved.IsVisible(x, y);
                if (!revealed)
                {
                    row[wx] = ' ';
                    continue;
                }

                TileGlyph? top = TopTileGlyphAt(State.Area, tilemap, x, y);
                if (top is not null)
                {
                    seen.TryAdd(top.Glyph, top);
                }

                row[wx] = x == State.X && y == State.Y
                    ? '@'
                    : top?.Glyph ?? '.';
            }

            grid[wy] = row;
        }

        // Collect visible systemic conditions (on tiles and objects) and visible floor items in the map window.
        string areaId = State.Area.QualifiedId;
        Dictionary<(int X, int Y), List<Definition>> cellConditions = [];
        void AddCellCondition(int cx, int cy, Definition cond)
        {
            if (cx < originX || cx >= originX + winW || cy < originY || cy >= originY + winH)
            {
                return;
            }

            if (resolved.Enabled && !resolved.IsVisible(cx, cy))
            {
                return;
            }

            if (!cellConditions.TryGetValue((cx, cy), out List<Definition>? list))
            {
                list = [];
                cellConditions[(cx, cy)] = list;
            }

            if (!list.Contains(cond))
            {
                list.Add(cond);
            }
        }

        string tilePrefix = areaId + "@";
        foreach ((string key, ConditionSet conds) in State.Features.TileConditions)
        {
            if (conds.Count == 0 || !key.StartsWith(tilePrefix, StringComparison.Ordinal))
            {
                continue;
            }

            string coords = key[tilePrefix.Length..];
            int comma = coords.IndexOf(',');
            if (comma <= 0 || !int.TryParse(coords[..comma], out int cx) || !int.TryParse(coords[(comma + 1)..], out int cy))
            {
                continue;
            }

            foreach (ActiveCondition ac in conds.Entries)
            {
                AddCellCondition(cx, cy, ac.Condition);
            }
        }

        if (State.Area.Json.TryGetProperty("objects", out JsonElement objDefs) && objDefs.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement objDef in objDefs.EnumerateArray())
            {
                string objId = objDef.GetProperty("id").GetString()!;
                string objKey = StimulusEngine.ObjectKey(areaId, objId);
                if (!State.Features.ObjectStates.TryGetValue(objKey, out WorldObjectState? os)
                    || os.Removed
                    || os.ActiveConditions.Count == 0)
                {
                    continue;
                }

                int ox = os.X ?? objDef.GetProperty("at")[0].GetInt32();
                int oy = os.Y ?? objDef.GetProperty("at")[1].GetInt32();
                foreach (ActiveCondition ac in os.ActiveConditions.Entries)
                {
                    AddCellCondition(ox, oy, ac.Condition);
                }
            }
        }

        Dictionary<(int X, int Y), List<FloorItem>> floorByCell = [];
        foreach (FloorItem stack in runner.Puzzles.FloorItemsInArea(State.Area))
        {
            if (stack.X < originX || stack.X >= originX + winW || stack.Y < originY || stack.Y >= originY + winH)
            {
                continue;
            }

            if (resolved.Enabled && !resolved.IsVisible(stack.X, stack.Y))
            {
                continue;
            }

            if (!floorByCell.TryGetValue((stack.X, stack.Y), out List<FloorItem>? list))
            {
                list = [];
                floorByCell[(stack.X, stack.Y)] = list;
            }

            list.Add(stack);
        }

        HashSet<char> usedGlyphs = ['@', ' '];
        foreach (char g in seen.Keys)
        {
            usedGlyphs.Add(g);
        }

        Dictionary<Definition, char> condGlyphs = [];
        List<Definition> orderedActiveConds = cellConditions.Values
            .SelectMany(list => list)
            .Distinct()
            .OrderByDescending(SystemicDefinitions.MapPriorityOf)
            .ThenByDescending(c => SystemicDefinitions.EmitsOf(c).Count > 0 || SystemicDefinitions.LightRadiusOf(c) is > 0 ? 1 : 0)
            .ThenBy(c => c.QualifiedId, StringComparer.Ordinal)
            .ToList();

        foreach (Definition cond in orderedActiveConds)
        {
            char chosen = PickConditionMapGlyph(cond, usedGlyphs);
            condGlyphs[cond] = chosen;
            usedGlyphs.Add(chosen);
        }

        char floorItemGlyph = PickUnusedGlyph(['i', '+', '*', '?', '$', '%'], usedGlyphs);
        bool drewFloorItems = false;
        List<string> drawnFloorItemNames = [];
        Dictionary<char, Definition> drawnConditionLegend = [];

        foreach (((int cx, int cy), List<Definition> conds) in cellConditions)
        {
            if (cx == State.X && cy == State.Y)
            {
                continue;
            }

            Definition topCond = conds
                .OrderByDescending(SystemicDefinitions.MapPriorityOf)
                .ThenByDescending(c => SystemicDefinitions.EmitsOf(c).Count > 0 || SystemicDefinitions.LightRadiusOf(c) is > 0 ? 1 : 0)
                .ThenBy(c => c.QualifiedId, StringComparer.Ordinal)
                .First();
            char glyph = condGlyphs[topCond];
            grid[cy - originY][cx - originX] = glyph;
            drawnConditionLegend.TryAdd(glyph, topCond);
        }

        foreach (((int fx, int fy), List<FloorItem> items) in floorByCell.OrderBy(e => e.Key.Y).ThenBy(e => e.Key.X))
        {
            if (fx == State.X && fy == State.Y)
            {
                continue;
            }

            if (cellConditions.ContainsKey((fx, fy)))
            {
                continue;
            }

            grid[fy - originY][fx - originX] = floorItemGlyph;
            drewFloorItems = true;
            foreach (FloorItem stack in items)
            {
                if (!drawnFloorItemNames.Contains(stack.Copy.DisplayName, StringComparer.Ordinal))
                {
                    drawnFloorItemNames.Add(stack.Copy.DisplayName);
                }
            }
        }

        List<string> rows = new(winH);
        for (int wy = 0; wy < winH; wy++)
        {
            rows.Add(new string(grid[wy]));
        }

        List<string> partyNotes = [];
        if (cellConditions.TryGetValue((State.X, State.Y), out List<Definition>? hereConds) && hereConds.Count > 0)
        {
            partyNotes.Add($"conditions: {string.Join(", ", hereConds.Select(c => c.Name))}");
        }

        if (floorByCell.TryGetValue((State.X, State.Y), out List<FloorItem>? hereItems) && hereItems.Count > 0)
        {
            partyNotes.Add($"floor: {string.Join(", ", hereItems.Select(s => s.Count > 1 ? $"{s.Copy.DisplayName} x{s.Count}" : s.Copy.DisplayName))}");
        }

        string partyLegend = partyNotes.Count > 0
            ? $"Party at [{State.X}, {State.Y}] facing {Facings.Name(State.Facing)} ({string.Join("; ", partyNotes)})"
            : $"Party at [{State.X}, {State.Y}] facing {Facings.Name(State.Facing)}";

        Dictionary<string, string> legend = new(StringComparer.Ordinal)
        {
            ["@"] = partyLegend,
        };
        foreach (TileGlyph glyph in seen.Values.OrderBy(g => g.Glyph))
        {
            bool passable = glyph.PassableWhenPath is string path
                ? runner.IsTrue(tilemap.Tileset.Definition, path)
                : glyph.Passable;
            legend[glyph.Glyph.ToString()] = passable ? glyph.Name : $"{glyph.Name} (blocked)";
        }

        foreach ((char glyph, Definition cond) in drawnConditionLegend.OrderBy(e => e.Key))
        {
            legend[glyph.ToString()] = $"Condition: {cond.Name} ({cond.QualifiedId})";
        }

        if (drewFloorItems)
        {
            string sample = drawnFloorItemNames.Count <= 5
                ? string.Join(", ", drawnFloorItemNames)
                : $"{string.Join(", ", drawnFloorItemNames.Take(5))} (+{drawnFloorItemNames.Count - 5} more)";
            legend[floorItemGlyph.ToString()] = $"Floor item: {sample} (move onto cell and take)";
        }

        return new PlayerTerrainMap(winW, winH, wrap, State.X, State.Y, State.Facing, rows, legend, originX, originY, tilemap.Width, tilemap.Height);
    }

    private static char PickConditionMapGlyph(Definition cond, HashSet<char> used)
    {
        if (SystemicDefinitions.MapGlyphOf(cond) is char explicitGlyph && explicitGlyph != '@')
        {
            return explicitGlyph;
        }

        string id = cond.Id;
        if (id.Length > 0 && char.IsAsciiLetter(id[0]))
        {
            char upper = char.ToUpperInvariant(id[0]);
            if (!used.Contains(upper))
            {
                return upper;
            }
        }

        return PickUnusedGlyph(['!', '*', '~', '^', '%', '&', '?', '$', 'A', 'B', 'C', 'D', 'E', 'F', 'G', 'H', 'I', 'J', 'K', 'L', 'M', 'N', 'O', 'P', 'Q', 'R', 'S', 'T', 'U', 'V', 'W', 'X', 'Y', 'Z'], used);
    }

    private static char PickUnusedGlyph(ReadOnlySpan<char> candidates, HashSet<char> used)
    {
        foreach (char c in candidates)
        {
            if (!used.Contains(c))
            {
                return c;
            }
        }

        return '*';
    }

    internal TileGlyph? TopTileGlyphAt(Definition area, ResolvedTilemap tilemap, int x, int y)
    {
        if (State.TryGetTileOverride(area, x, y, out char overrideGlyph)
            && tilemap.Tileset.Tiles.TryGetValue(overrideGlyph, out TileGlyph? mutated))
        {
            return mutated;
        }

        return TopTileGlyphAt(tilemap, x, y);
    }

    internal static TileGlyph? TopTileGlyphAt(ResolvedTilemap tilemap, int x, int y)
    {
        for (int i = tilemap.Layers.Count - 1; i >= 0; i--)
        {
            if (tilemap.RoofLayerIndex == i)
            {
                continue;
            }

            ResolvedTile tile = tilemap.Layers[i].At(x, y);
            if (tile.Frame >= 0 && tilemap.Tileset.Tiles.TryGetValue(tile.Glyph, out TileGlyph? glyph))
            {
                return glyph;
            }
        }

        return null;
    }

    private string FogOfWarMode(Definition area)
    {
        if (area.Json.TryGetProperty("fog_of_war", out JsonElement areaFow) && areaFow.ValueKind == JsonValueKind.String)
        {
            return areaFow.GetString()!;
        }

        if (State.Campaign.Json.TryGetProperty("fog_of_war", out JsonElement campFow) && campFow.ValueKind == JsonValueKind.String)
        {
            return campFow.GetString()!;
        }

        return "explored";
    }

    private int SightRadiusOf(Definition area)
    {
        if (area.Json.TryGetProperty("sight_radius", out JsonElement areaRadius))
        {
            return areaRadius.GetInt32();
        }

        if (State.Campaign.Json.TryGetProperty("sight_radius", out JsonElement campRadius))
        {
            return campRadius.GetInt32();
        }

        return AutoTiler.IsTopDownView(area)
            ? DefaultOverheadSightRadius
            : DefaultFirstPersonSightRadius;
    }

    /// <summary>
    /// Evaluates any conditional <c>tile_when</c> frame overrides on the area's tileset.
    /// Returns <see langword="null"/> when the area has no dynamic tile overrides currently matching.
    /// </summary>
    public IReadOnlyDictionary<char, int>? ResolveDynamicTileFrames(Definition? area = null)
    {
        Definition targetArea = area ?? State.Area;
        if (!Rules.AreaTilemaps.TryGetValue(targetArea, out ResolvedTilemap? tilemap)
            || !tilemap.Tileset.HasDynamicTiles)
        {
            return null;
        }

        Dictionary<char, int>? overrides = null;
        foreach (TileGlyph glyph in tilemap.Tileset.Tiles.Values)
        {
            if (glyph.TileWhen is not { Count: > 0 } rules)
            {
                continue;
            }

            foreach (TileFrameOverride entry in rules)
            {
                if (runner.IsTrue(tilemap.Tileset.Definition, entry.WhenPath))
                {
                    overrides ??= [];
                    overrides[glyph.Glyph] = entry.Frame;
                    break;
                }
            }
        }

        return overrides;
    }

    /// <summary>
    /// Evaluates any conditional <c>passable_when</c> rules on the area's tileset.
    /// Returns <see langword="null"/> when the area's tileset has no conditional passability.
    /// </summary>
    public IReadOnlyDictionary<char, bool>? ResolveDynamicTilePassability(Definition? area = null)
    {
        Definition targetArea = area ?? State.Area;
        if (!Rules.AreaTilemaps.TryGetValue(targetArea, out ResolvedTilemap? tilemap)
            || !tilemap.Tileset.HasConditionalPassability)
        {
            return null;
        }

        Dictionary<char, bool> passability = [];
        foreach (TileGlyph glyph in tilemap.Tileset.Tiles.Values)
        {
            if (glyph.PassableWhenPath is string path)
            {
                passability[glyph.Glyph] = runner.IsTrue(tilemap.Tileset.Definition, path);
            }
        }

        return passability;
    }

    internal bool DoesCellBlockSight(Definition area, ResolvedTilemap? tilemap, int x, int y)
    {
        string cellKey = State.CellKey(area, x, y);
        if (tilemap is not null
            && State.TileOverrides.TryGetValue(cellKey, out char overrideGlyph)
            && tilemap.Tileset.Tiles.TryGetValue(overrideGlyph, out TileGlyph? mutatedGlyph))
        {
            return mutatedGlyph.BlocksSight;
        }

        if (State.OpenedCells.Contains(cellKey))
        {
            return false;
        }

        if (State.ClosedCells.Contains(cellKey))
        {
            return true;
        }

        if (tilemap is not null
            && tilemap.CellPassableWhenPaths.TryGetValue((x, y), out string? cellPassableWhenPath)
            && runner.IsTrue(area, cellPassableWhenPath))
        {
            return false;
        }

        return tilemap is not null && tilemap.TraitsAt(new GridCell(x, y)).BlocksSight;
    }

    private HashSet<(int X, int Y)> ComputeVisibleCells(Definition area, int radius, bool los, int? originX = null, int? originY = null)
    {
        AreaMap map = runner.Grid.Map(area);
        Rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? tilemap);
        bool hasExplicitEdges = area.Json.TryGetProperty("map", out _);
        VisibilityGrid grid = new(runner, area, map, tilemap, hasExplicitEdges);

        int width = map.Width;
        int height = map.Height;
        int px = originX ?? State.X;
        int py = originY ?? State.Y;
        int effectiveRadius = radius;
        if (effectiveRadius <= 0 && (width > LargeMapWindowThreshold || height > LargeMapWindowThreshold))
        {
            effectiveRadius = Math.Max(SightRadiusOf(area), LargeMapMaxUnboundedLosRadius);
        }

        int radiusSq = effectiveRadius * effectiveRadius;
        GridCell origin = new(px, py);
        HashSet<(int X, int Y)> visible = [(px, py)];

        if (effectiveRadius > 0)
        {
            int minDy = map.Wrap ? -Math.Min(effectiveRadius, height / 2) : Math.Max(-effectiveRadius, -py);
            int maxDy = map.Wrap ? Math.Min(effectiveRadius, (height - 1) / 2) : Math.Min(effectiveRadius, height - 1 - py);
            int minDx = map.Wrap ? -Math.Min(effectiveRadius, width / 2) : Math.Max(-effectiveRadius, -px);
            int maxDx = map.Wrap ? Math.Min(effectiveRadius, (width - 1) / 2) : Math.Min(effectiveRadius, width - 1 - px);

            for (int dy = minDy; dy <= maxDy; dy++)
            {
                int y = map.Wrap ? (((py + dy) % height) + height) % height : py + dy;
                for (int dx = minDx; dx <= maxDx; dx++)
                {
                    if (dx == 0 && dy == 0)
                    {
                        continue;
                    }

                    if ((dx * dx) + (dy * dy) > radiusSq)
                    {
                        continue;
                    }

                    int x = map.Wrap ? (((px + dx) % width) + width) % width : px + dx;
                    if (los)
                    {
                        GridCell target = map.Wrap ? new GridCell(px + dx, py + dy) : new GridCell(x, y);
                        if (!GridSearch.CanSee(grid, origin, target))
                        {
                            continue;
                        }
                    }

                    visible.Add((x, y));
                }
            }

            return visible;
        }

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                if (x == px && y == py)
                {
                    continue;
                }

                if (los)
                {
                    int dx = map.Wrap ? ShortestWrapDelta(px, x, width) : x - px;
                    int dy = map.Wrap ? ShortestWrapDelta(py, y, height) : y - py;
                    GridCell target = map.Wrap ? new GridCell(px + dx, py + dy) : new GridCell(x, y);
                    if (!GridSearch.CanSee(grid, origin, target))
                    {
                        continue;
                    }
                }

                visible.Add((x, y));
            }
        }

        return visible;
    }

    private static int ShortestWrapDelta(int from, int to, int size)
    {
        int delta = to - from;
        if (delta > size / 2)
        {
            delta -= size;
        }
        else if (delta < -(size / 2))
        {
            delta += size;
        }

        return delta;
    }

    private static int WrapCoord(int value, int size)
    {
        int wrapped = value % size;
        return wrapped < 0 ? wrapped + size : wrapped;
    }

    private sealed class VisibilityGrid(
        CampaignRunner runner,
        Definition area,
        AreaMap map,
        ResolvedTilemap? tilemap,
        bool hasExplicitEdges) : IGridTopology
    {
        public int Width => map.Width;

        public int Height => map.Height;

        public bool AllowsDiagonal => false;

        public bool Contains(GridCell cell) => map.Wrap || map.Contains(cell);

        public CellTraits TraitsAt(GridCell cell)
        {
            if (!Contains(cell))
            {
                return new CellTraits(Passable: false, MoveCost: 1, BlocksSight: true, IsDoor: false);
            }

            int x = map.Wrap ? WrapCoord(cell.X, map.Width) : cell.X;
            int y = map.Wrap ? WrapCoord(cell.Y, map.Height) : cell.Y;
            bool blocksSight = runner.Lighting.DoesCellBlockSight(area, tilemap, x, y);
            return new CellTraits(Passable: true, MoveCost: 1, BlocksSight: blocksSight, IsDoor: false);
        }

        public bool CanStep(GridCell from, GridCell to) => Contains(from) && Contains(to);

        public bool BlocksSightBetween(GridCell from, GridCell to)
        {
            if (!hasExplicitEdges)
            {
                return false;
            }

            if (!Contains(from) || !Contains(to))
            {
                return true;
            }

            int dx = to.X - from.X;
            int dy = to.Y - from.Y;
            Facing? facing = (dx, dy) switch
            {
                (0, -1) => Facing.North,
                (1, 0) => Facing.East,
                (0, 1) => Facing.South,
                (-1, 0) => Facing.West,
                _ => null,
            };
            if (facing is not Facing dir)
            {
                return true;
            }

            int fx = map.Wrap ? WrapCoord(from.X, map.Width) : from.X;
            int fy = map.Wrap ? WrapCoord(from.Y, map.Height) : from.Y;
            return AreaMap.EffectiveEdge(runner.Grid.EdgeFor(map, fx, fy, dir), dir) != Edge.Open;
        }
    }
}
