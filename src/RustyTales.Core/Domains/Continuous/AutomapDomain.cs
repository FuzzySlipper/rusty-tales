using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Characters;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>Authored landmark entry in <c>area.automap.landmarks</c>.</summary>
public sealed record AutomapLandmarkDef(
    string Id,
    string Name,
    string Kind,
    double X,
    double Y,
    string? WhenPath,
    bool AlwaysVisible);

/// <summary>Data-driven detection rule in <c>area.automap.detect</c> revealing live entity markers.</summary>
public sealed record AutomapDetectRule(
    string WhenPath,
    string Scope,
    double? Radius,
    string? Label);

/// <summary>Compiled continuous/3D automap grid configuration for one area.</summary>
public sealed record AutomapConfig(
    int Width,
    int Height,
    double CellSize,
    double OriginX,
    double OriginY,
    double SightRadius,
    bool Los,
    IReadOnlyList<string>? Rows,
    IReadOnlyDictionary<char, string> Legend,
    IReadOnlyList<int> ZoomRungs,
    IReadOnlyList<AutomapLandmarkDef> Landmarks,
    IReadOnlyList<AutomapDetectRule> DetectRules)
{
    private static readonly Dictionary<char, string> DefaultLegend = new()
    {
        ['.'] = "floor",
        ['#'] = "wall",
        ['~'] = "water",
        ['+'] = "door",
        ['1'] = "low",
        ['2'] = "upland",
        ['3'] = "highland",
        ['4'] = "peak",
    };

    private static readonly int[] DefaultZoomRungs = [16, 32, 64, 128];

    public (int CellX, int CellY) WorldToCell(double worldX, double worldY)
    {
        int cx = (int)Math.Floor((worldX - OriginX) / CellSize);
        int cy = (int)Math.Floor((worldY - OriginY) / CellSize);
        return (Math.Clamp(cx, 0, Width - 1), Math.Clamp(cy, 0, Height - 1));
    }

    public (double WorldX, double WorldY) CellCenterWorld(int cx, int cy) =>
        (OriginX + ((cx + 0.5) * CellSize), OriginY + ((cy + 0.5) * CellSize));

    public char GlyphAt(int cx, int cy)
    {
        if (Rows is not null && cy >= 0 && cy < Rows.Count && cx >= 0 && cx < Rows[cy].Length)
        {
            return Rows[cy][cx];
        }

        return '.';
    }

    public int PickZoom()
    {
        int extent = Math.Max(Width, Height);
        foreach (int rung in ZoomRungs)
        {
            if (rung >= extent)
            {
                return rung;
            }
        }

        return ZoomRungs.Count > 0 ? ZoomRungs[^1] : 64;
    }

    public static AutomapConfig? TryRead(Definition area)
    {
        bool hasExplicit = area.Json.TryGetProperty("automap", out JsonElement amEl);
        bool isContinuous = ContinuousAreaConfig.IsContinuous(area);
        if (!hasExplicit && !isContinuous)
        {
            return null;
        }

        ContinuousAreaConfig? cont = isContinuous ? ContinuousAreaConfig.Read(area) : null;
        double originX = cont?.BoundsMin.X ?? 0.0;
        double originY = cont?.BoundsMin.Y ?? 0.0;
        double cellSize = 1.0;
        double sightRadius = 6.0;
        bool los = true;
        List<string>? rows = null;
        Dictionary<char, string> legend = new(DefaultLegend);
        List<int> zoomRungs = [.. DefaultZoomRungs];
        List<AutomapLandmarkDef> landmarks = [];
        List<AutomapDetectRule> detectRules = [];
        int? explicitWidth = null;
        int? explicitHeight = null;

        if (hasExplicit)
        {
            if (amEl.TryGetProperty("cell_size", out JsonElement csEl))
            {
                cellSize = csEl.GetDouble();
            }

            if (amEl.TryGetProperty("origin", out JsonElement orgEl))
            {
                originX = orgEl[0].GetDouble();
                originY = orgEl[1].GetDouble();
            }

            if (amEl.TryGetProperty("sight_radius", out JsonElement srEl))
            {
                sightRadius = srEl.GetDouble();
            }
            else if (area.Json.TryGetProperty("sight_radius", out JsonElement areaSr))
            {
                sightRadius = areaSr.GetInt32() * cellSize;
            }
            else
            {
                sightRadius = 6.0 * cellSize;
            }

            if (amEl.TryGetProperty("los", out JsonElement losEl))
            {
                los = losEl.GetBoolean();
            }

            if (amEl.TryGetProperty("width", out JsonElement wEl))
            {
                explicitWidth = wEl.GetInt32();
            }

            if (amEl.TryGetProperty("height", out JsonElement hEl))
            {
                explicitHeight = hEl.GetInt32();
            }

            if (amEl.TryGetProperty("rows", out JsonElement rowsEl) && rowsEl.GetArrayLength() > 0)
            {
                rows = [];
                foreach (JsonElement r in rowsEl.EnumerateArray())
                {
                    rows.Add(r.GetString()!);
                }
            }

            if (amEl.TryGetProperty("legend", out JsonElement legEl))
            {
                foreach (JsonProperty entry in legEl.EnumerateObject())
                {
                    if (entry.Name.Length == 1)
                    {
                        legend[entry.Name[0]] = entry.Value.GetString()!;
                    }
                }
            }

            if (amEl.TryGetProperty("zoom_rungs", out JsonElement zrEl) && zrEl.GetArrayLength() > 0)
            {
                zoomRungs = zrEl.EnumerateArray().Select(e => e.GetInt32()).ToList();
            }

            if (amEl.TryGetProperty("landmarks", out JsonElement lmEl))
            {
                int i = 0;
                foreach (JsonElement lm in lmEl.EnumerateArray())
                {
                    JsonElement pos = lm.GetProperty("pos");
                    landmarks.Add(new AutomapLandmarkDef(
                        Id: lm.GetProperty("id").GetString()!,
                        Name: lm.GetProperty("name").GetString()!,
                        Kind: lm.TryGetProperty("kind", out JsonElement kEl) ? kEl.GetString()! : "landmark",
                        X: pos[0].GetDouble(),
                        Y: pos[1].GetDouble(),
                        WhenPath: lm.TryGetProperty("when", out _) ? $"$.automap.landmarks[{i}].when" : null,
                        AlwaysVisible: lm.TryGetProperty("always_visible", out JsonElement avEl) && avEl.GetBoolean()));
                    i++;
                }
            }

            if (amEl.TryGetProperty("detect", out JsonElement detEl))
            {
                int i = 0;
                foreach (JsonElement d in detEl.EnumerateArray())
                {
                    detectRules.Add(new AutomapDetectRule(
                        WhenPath: $"$.automap.detect[{i}].when",
                        Scope: d.GetProperty("scope").GetString()!.ToLowerInvariant(),
                        Radius: d.TryGetProperty("radius", out JsonElement rEl) ? rEl.GetDouble() : null,
                        Label: d.TryGetProperty("label", out JsonElement lEl) ? lEl.GetString() : null));
                    i++;
                }
            }
        }
        else if (area.Json.TryGetProperty("sight_radius", out JsonElement areaSr))
        {
            sightRadius = areaSr.GetInt32() * cellSize;
        }

        int width;
        int height;
        if (rows is { Count: > 0 })
        {
            height = explicitHeight ?? rows.Count;
            width = explicitWidth ?? rows.Max(r => r.Length);
        }
        else if (explicitWidth is int ew && explicitHeight is int eh)
        {
            width = ew;
            height = eh;
        }
        else if (cont is not null)
        {
            double spanX = Math.Max(cellSize, cont.BoundsMax.X - originX);
            double spanY = Math.Max(cellSize, cont.BoundsMax.Y - originY);
            width = Math.Max(1, (int)Math.Ceiling(spanX / cellSize));
            height = Math.Max(1, (int)Math.Ceiling(spanY / cellSize));
        }
        else
        {
            width = 32;
            height = 32;
        }

        return new AutomapConfig(
            width, height, cellSize, originX, originY, sightRadius, los,
            rows, legend, zoomRungs, landmarks, detectRules);
    }
}

/// <summary>
/// Generic continuous/3D automap domain: maintains a compact per-place explored-cell
/// bitset over an authored/imported raster grid (or bounds-derived raster), updated
/// from the continuous party pose + sight radius + optional <c>CastSegment</c> LOS,
/// persisted in its own <c>automap</c> save section, and projected with party pose
/// arrow, explored landmarks, and live detection-revealed entity markers.
/// </summary>
public sealed class AutomapDomain : ITalesDomain
{
    public static AutomapSection Section { get; } = new();

    public static IReadOnlyList<string> DetectionScopes { get; } =
    [
        "creatures", "treasure", "secrets", "landmarks", "corpses", "all",
    ];

    public static ObjectKind AreaAutomapFieldKind { get; } = new(
    [
        new("width", new IntegerKind(), false, "Automap grid width in cells (>= 1; inferred from rows or continuous.bounds when omitted)."),
        new("height", new IntegerKind(), false, "Automap grid height in cells (>= 1; inferred from rows or continuous.bounds when omitted)."),
        new("cell_size", new NumberKind(), false, "World units per automap cell (> 0; default 1.0)."),
        new("origin", new ListKind(new NumberKind(), 2), false, "World [x, y] origin of cell [0, 0] (defaults to continuous.bounds.min)."),
        new("sight_radius", new NumberKind(), false, "Exploration reveal radius around the party in world units (> 0; default 6 × cell_size)."),
        new("los", new BooleanKind(), false, "Whether CastSegment line-of-sight restricts automap cell exploration (default true)."),
        new("rows", new ListKind(new TextKind()), false, "Optional authored/imported raster grid rows (one character per cell, e.g. '.' floor, '#' wall, '~' water, '1'-'4' terrain bands)."),
        new("legend", new MapKind(new TextKind(), new TextKind()), false, "Optional single-character glyph-to-cell-kind map for UI styling (e.g. { \".\": \"floor\", \"#\": \"wall\" })."),
        new("zoom_rungs", new ListKind(new IntegerKind()), false, "Optional zoom window sizes in cells (default [16, 32, 64, 128])."),
        new("landmarks", new ListKind(new ObjectKind(
        [
            new("id", new TextKind(), true, "Unique landmark ID within this area."),
            new("name", new TextKind(), true, "Player-facing landmark label."),
            new("kind", new TextKind(), false, "Landmark category (door, building, shrine, fountain, portal, character, chest, etc.)."),
            new("pos", new ListKind(new NumberKind()), true, "World position [x, y] or [x, y, z]."),
            new("when", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), false, "Optional boolean guard."),
            new("always_visible", new BooleanKind(), false, "If true, shown on the automap even before its cell is explored."),
        ])), false, "Optional static automap landmarks."),
        new("detect", new ListKind(new ObjectKind(
        [
            new("when", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), true, "Boolean guard expression activating this detection layer (for example \"campaign.var.detect_life\")."),
            new("scope", new EnumKind(DetectionScopes), true, "Entity scope revealed live on the automap: creatures, treasure, secrets, landmarks, corpses, or all."),
            new("radius", new NumberKind(), false, "Optional detection radius in world units (omit for the whole area)."),
            new("label", new TextKind(), false, "Optional human-readable detection label (for example \"Wizard Eye\")."),
        ])), false, "Optional data-driven detection rules projecting live entity markers without marking cells explored."),
    ]);

    public string Id => "automap";

    public string Description => "Continuous/3D explored-cell bitset automap with party pose arrow, landmarks, and live detection-revealed entity markers.";

    public static AutomapState StateOf(DomainState state) => state.Get(Section);

    public static AutomapState? Find(DomainState state) => state.Find(Section);

    public static bool IsActive(CampaignState state) =>
        ContinuousWorldDomain.IsActive(state) || state.Area.Json.TryGetProperty("automap", out _);

    public void Register(DomainRegistration domain)
    {
        domain.StateSection(Section);
        domain.SetCheck("area.automap", CheckAutomap);
        domain.ClockStep(new ClockStep(ClockPhase.Events, "automap.sweep", (context, _) => SweepExplored(CampaignContext.Of(context).Runner)));

        domain.Command(new AutomapCommand("automap", alwaysMatchContinuous: true));
        domain.Command(new AutomapCommand("map", alwaysMatchContinuous: false));
        domain.Fact("automap", "Continuous/3D automap summary, explored cell count, ASCII preview, landmarks, and live detected markers.");
        domain.ProjectionSlice(new ProjectionSlice("automap", Project));
    }

    /// <summary>Updates the current area's explored-cell bitset from the continuous party pose + sight radius.</summary>
    public static int SweepExplored(CampaignRunner runner)
    {
        if (!IsActive(runner.State) || Find(runner.State.Domains) is not AutomapState state)
        {
            return 0;
        }

        Definition area = runner.State.Area;
        if (AutomapConfig.TryRead(area) is not AutomapConfig config)
        {
            return 0;
        }

        (double px, double py, double pz, double eyeH) = PartyPosition(runner, area);
        AreaAutomapBits bits = state.GetOrCreate(area.QualifiedId, config.Width, config.Height);
        (int pcx, int pcy) = config.WorldToCell(px, py);

        int added = 0;
        if (bits.MarkExplored(pcx, pcy))
        {
            added++;
        }

        int cellRadius = Math.Max(1, (int)Math.Ceiling(config.SightRadius / config.CellSize));
        int minX = Math.Max(0, pcx - cellRadius);
        int maxX = Math.Min(config.Width - 1, pcx + cellRadius);
        int minY = Math.Max(0, pcy - cellRadius);
        int maxY = Math.Min(config.Height - 1, pcy + cellRadius);
        double maxDistSq = config.SightRadius * config.SightRadius;

        ISpatialSession? session = config.Los && ContinuousAreaConfig.IsContinuous(area) && runner.SpatialBackend is not null
            ? runner.Continuous.SyncPlaceCollision(area, out _)
            : null;
        SpatialVec3 eye = new(px, pz + eyeH, py);

        // Each unexplored cell in reach costs a sight line, and the clock asks every step whether or not anything moved.
        Look? look = session is null ? null : new Look(bits, bits.ExploredCount(), eye, runner.Continuous.CollisionVersion);
        if (look is not null && look == runner.Continuous.LastSweep)
        {
            return added;
        }

        for (int cy = minY; cy <= maxY; cy++)
        {
            for (int cx = minX; cx <= maxX; cx++)
            {
                if (bits.IsExplored(cx, cy))
                {
                    continue;
                }

                (double wx, double wy) = config.CellCenterWorld(cx, cy);
                double dx = wx - px;
                double dy = wy - py;
                double distSq = (dx * dx) + (dy * dy);
                if (distSq > maxDistSq)
                {
                    continue;
                }

                if (session is not null)
                {
                    double dist = Math.Sqrt(distSq);
                    SpatialVec3 target = new(wx, pz + eyeH, wy);
                    SpatialSegmentHit hit = session.CastSegment(eye, target);
                    // Allow exploring boundary wall cells whose surface stops the ray inside the cell.
                    if (hit.Hit && hit.Distance < dist - (config.CellSize * 0.65))
                    {
                        continue;
                    }
                }

                if (bits.MarkExplored(cx, cy))
                {
                    added++;
                }
            }
        }

        runner.Continuous.LastSweep = look is null ? null : look with { Explored = bits.ExploredCount() };
        return added;
    }

    /// <summary>One look around: the cells known before it, where from, and what stood in the way.</summary>
    internal sealed record Look(AreaAutomapBits Bits, int Explored, SpatialVec3 Eye, (ISpatialSession? Session, int Rebuilds, int Doors, long Place, int Voxels) Collision);

    private static (double X, double Y, double Z, double EyeHeight) PartyPosition(CampaignRunner runner, Definition area)
    {
        if (ContinuousWorldDomain.IsActive(runner.State))
        {
            ContinuousPoseState pose = ContinuousWorldDomain.StateOf(runner.State.Domains);
            ContinuousAreaConfig cont = ContinuousAreaConfig.Read(area);
            return (pose.X, pose.Y, pose.Z, cont.EyeHeight);
        }

        return (runner.State.X + 0.5, runner.State.Y + 0.5, 0.0, 1.5);
    }

    private static (double Yaw, double Pitch) PartyAngles(CampaignRunner runner)
    {
        if (ContinuousWorldDomain.IsActive(runner.State))
        {
            ContinuousPoseState pose = ContinuousWorldDomain.StateOf(runner.State.Domains);
            return (pose.Yaw, pose.Pitch);
        }

        return ((int)runner.State.Facing * 90.0, 0.0);
    }

    private static (List<AutomapMarker> Landmarks, List<AutomapMarker> Detected) CollectMarkers(
        CampaignRunner runner,
        Definition area,
        AutomapConfig config,
        AreaAutomapBits bits,
        double px,
        double py)
    {
        List<AutomapMarker> landmarks = [];
        HashSet<string> landmarkIds = new(StringComparer.OrdinalIgnoreCase);

        void TryAddLandmark(string id, string name, string kind, double x, double y, bool alwaysVisible)
        {
            if (!landmarkIds.Add(id))
            {
                return;
            }

            (int cx, int cy) = config.WorldToCell(x, y);
            if (alwaysVisible || bits.IsExplored(cx, cy))
            {
                landmarks.Add(new AutomapMarker(id, name, kind, null, x, y, cx, cy, Detected: false));
            }
        }

        // 1. Authored automap landmarks.
        foreach (AutomapLandmarkDef lm in config.Landmarks)
        {
            if (lm.WhenPath is not null && !runner.IsTrue(area, lm.WhenPath))
            {
                continue;
            }

            TryAddLandmark(lm.Id, lm.Name, lm.Kind, lm.X, lm.Y, lm.AlwaysVisible);
        }

        // 2. Discovered 3D interactables marked as automap landmarks.
        WorldInteractionState? wiState = WorldInteractionDomain.Find(runner.State.Domains);
        if (area.Json.TryGetProperty("interactables", out JsonElement listEl))
        {
            int idx = 0;
            foreach (JsonElement item in listEl.EnumerateArray())
            {
                string path = $"$.interactables[{idx}]";
                idx++;
                bool show = !item.TryGetProperty("automap_landmark", out JsonElement amFlag) || amFlag.GetBoolean();
                if (!show)
                {
                    continue;
                }

                if (item.TryGetProperty("when", out _) && !WorldInteraction.EvalInteractableWhen(runner, area, $"{path}.when"))
                {
                    continue;
                }

                string id = item.GetProperty("id").GetString()!;
                bool isSecret = item.TryGetProperty("perception", out _);
                if (isSecret && (wiState is null || !wiState.IsSecretDiscovered(area.QualifiedId, id)))
                {
                    continue;
                }

                JsonElement pos = item.GetProperty("pos");
                string name = item.GetProperty("name").GetString()!;
                string kind = item.TryGetProperty("kind", out JsonElement kEl) ? kEl.GetString()! : "fixture";
                TryAddLandmark(id, name, kind, pos[0].GetDouble(), pos[1].GetDouble(), alwaysVisible: false);
            }
        }

        // 3. Place-mesh doors on explored cells.
        if (PlaceMeshDomain.HasPlaceMesh(area))
        {
            CompiledPlaceMesh mesh = runner.Continuous.PlaceMeshOf(area);
            PlaceMeshAreaState pmArea = PlaceMeshDomain.StateOf(runner.State.Domains).Area(area.QualifiedId);
            foreach (PlaceDoorDef door in mesh.Doors.Values)
            {
                if (WorldInteraction.TryDoorBoundsTales(mesh, door, pmArea, out SpatialVec3 center, out _))
                {
                    TryAddLandmark(door.Id, $"Door ({door.Id})", "door", center.X, center.Y, alwaysVisible: false);
                }
            }
        }

        // 4. Live detection-revealed entity markers (never mutates explored bits!).
        List<AutomapMarker> detected = [];
        HashSet<string> detectedKeys = new(StringComparer.OrdinalIgnoreCase);

        bool WithinRadius(double x, double y, double? radius)
        {
            if (radius is not double r)
            {
                return true;
            }

            double dx = x - px;
            double dy = y - py;
            return ((dx * dx) + (dy * dy)) <= (r * r);
        }

        void AddDetected(string id, string name, string kind, string scope, double x, double y, double? radius)
        {
            if (!WithinRadius(x, y, radius) || !detectedKeys.Add($"{scope}:{id}"))
            {
                return;
            }

            (int cx, int cy) = config.WorldToCell(x, y);
            detected.Add(new AutomapMarker(id, name, kind, scope, x, y, cx, cy, Detected: true));
        }

        foreach (AutomapDetectRule rule in config.DetectRules)
        {
            if (!runner.IsTrue(area, rule.WhenPath))
            {
                continue;
            }

            bool all = rule.Scope == "all";
            if ((all || rule.Scope == "creatures")
                && runner.State.Domains.Find(TacticsDomain.Section) is TacticsState tactics
                && tactics.Areas.TryGetValue(area.QualifiedId, out SortedDictionary<string, TacticalBody>? bodies))
            {
                TacticsArea? setup = TacticsArea.Find(runner.Rules, area.QualifiedId);
                foreach (TacticalBody body in bodies.Values)
                {
                    BodyPlacement? placement = setup?.ResolvePlacement(body.Id, tactics, runner.State);
                    if (placement is { Party: true })
                    {
                        continue;
                    }

                    double bx = body.WorldX ?? (body.X + 0.5);
                    double by = body.WorldY ?? (body.Y + 0.5);
                    AddDetected(body.Id, placement?.Name ?? body.Id, "creature", "creatures", bx, by, rule.Radius);
                }
            }

            if ((all || rule.Scope is "treasure" or "corpses")
                && runner.State.Domains.Find(TacticsDomain.Section) is TacticsState tacticsForCorpses)
            {
                foreach ((FallenBody fallen, Character who) in tacticsForCorpses.Lying(runner.State))
                {
                    if (string.Equals(fallen.Area, area.QualifiedId, StringComparison.Ordinal))
                    {
                        AddDetected(who.Id, fallen.NameOf(who), "corpse", rule.Scope == "corpses" ? "corpses" : "treasure", fallen.Position.X, fallen.Position.Y, rule.Radius);
                    }
                }
            }

            if ((all || rule.Scope is "treasure" or "secrets" or "landmarks")
                && area.Json.TryGetProperty("interactables", out JsonElement intEl))
            {
                int idx = 0;
                foreach (JsonElement item in intEl.EnumerateArray())
                {
                    string path = $"$.interactables[{idx}]";
                    idx++;
                    if (item.TryGetProperty("when", out _) && !WorldInteraction.EvalInteractableWhen(runner, area, $"{path}.when"))
                    {
                        continue;
                    }

                    string id = item.GetProperty("id").GetString()!;
                    string name = item.GetProperty("name").GetString()!;
                    string kind = item.TryGetProperty("kind", out JsonElement kEl) ? kEl.GetString()! : "fixture";
                    JsonElement pos = item.GetProperty("pos");
                    double ix = pos[0].GetDouble();
                    double iy = pos[1].GetDouble();

                    bool isSecret = item.TryGetProperty("perception", out _);
                    bool discovered = wiState?.IsSecretDiscovered(area.QualifiedId, id) ?? false;
                    bool opened = wiState?.IsOpened(area.QualifiedId, id) ?? false;

                    if ((all || rule.Scope == "secrets") && isSecret && !discovered)
                    {
                        AddDetected(id, name, "secret", "secrets", ix, iy, rule.Radius);
                    }

                    if ((all || rule.Scope == "treasure") && kind is "chest" or "container" && !opened)
                    {
                        AddDetected(id, name, kind, "treasure", ix, iy, rule.Radius);
                    }

                    if ((all || rule.Scope == "landmarks") && (!isSecret || discovered))
                    {
                        AddDetected(id, name, kind, "landmarks", ix, iy, rule.Radius);
                    }
                }
            }

            if (all || rule.Scope == "landmarks")
            {
                foreach (AutomapLandmarkDef lm in config.Landmarks)
                {
                    if (lm.WhenPath is null || runner.IsTrue(area, lm.WhenPath))
                    {
                        AddDetected(lm.Id, lm.Name, lm.Kind, "landmarks", lm.X, lm.Y, rule.Radius);
                    }
                }
            }
        }

        return (landmarks, detected);
    }

    private static string RenderAscii(AutomapConfig config, AreaAutomapBits bits, int pcx, int pcy, double yaw, IReadOnlyList<AutomapMarker> landmarks, IReadOnlyList<AutomapMarker> detected)
    {
        char arrow = ContinuousAreaConfig.NormalizeYaw(yaw) switch
        {
            >= 315 or < 45 => '^',
            >= 45 and < 135 => '>',
            >= 135 and < 225 => 'v',
            _ => '<',
        };

        Dictionary<(int, int), char> overlays = [];
        foreach (AutomapMarker lm in landmarks)
        {
            overlays[(lm.CellX, lm.CellY)] = lm.Kind switch
            {
                "door" => '+',
                "chest" or "container" => '$',
                "character" => 'N',
                _ => '!',
            };
        }

        foreach (AutomapMarker det in detected)
        {
            overlays[(det.CellX, det.CellY)] = det.Kind switch
            {
                "creature" => 'M',
                "secret" => '?',
                "chest" or "container" or "corpse" => '$',
                _ => '*',
            };
        }

        int viewW = Math.Min(config.Width, 40);
        int viewH = Math.Min(config.Height, 24);
        int startX = Math.Clamp(pcx - (viewW / 2), 0, Math.Max(0, config.Width - viewW));
        int startY = Math.Clamp(pcy - (viewH / 2), 0, Math.Max(0, config.Height - viewH));

        StringBuilder sb = new();
        for (int y = startY; y < startY + viewH; y++)
        {
            if (y > startY)
            {
                sb.AppendLine();
            }

            for (int x = startX; x < startX + viewW; x++)
            {
                if (x == pcx && y == pcy)
                {
                    sb.Append(arrow);
                }
                else if (overlays.TryGetValue((x, y), out char mark))
                {
                    sb.Append(mark);
                }
                else if (bits.IsExplored(x, y))
                {
                    sb.Append(config.GlyphAt(x, y));
                }
                else
                {
                    sb.Append(' ');
                }
            }
        }

        return sb.ToString();
    }

    private static JsonNode? Project(DomainContext context)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        if (!IsActive(campaign.Campaign) || Find(campaign.State) is not AutomapState state)
        {
            return null;
        }

        Definition area = campaign.Campaign.Area;
        if (AutomapConfig.TryRead(area) is not AutomapConfig config)
        {
            return null;
        }

        AreaAutomapBits bits = state.GetOrCreate(area.QualifiedId, config.Width, config.Height);
        (double px, double py, double pz, _) = PartyPosition(campaign.Runner, area);
        (double yaw, double pitch) = PartyAngles(campaign.Runner);
        (int pcx, int pcy) = config.WorldToCell(px, py);
        (List<AutomapMarker> landmarks, List<AutomapMarker> detected) = CollectMarkers(campaign.Runner, area, config, bits, px, py);

        int explored = bits.ExploredCount();
        int total = bits.TotalCells;

        JsonArray rowsJson = [];
        for (int y = 0; y < config.Height; y++)
        {
            char[] row = new char[config.Width];
            for (int x = 0; x < config.Width; x++)
            {
                row[x] = bits.IsExplored(x, y) ? config.GlyphAt(x, y) : ' ';
            }

            rowsJson.Add((JsonNode?)new string(row));
        }

        JsonObject legendJson = [];
        foreach ((char ch, string kind) in config.Legend)
        {
            legendJson[ch.ToString()] = kind;
        }

        return new JsonObject
        {
            ["area"] = area.QualifiedId,
            ["width"] = config.Width,
            ["height"] = config.Height,
            ["cell_size"] = config.CellSize,
            ["origin"] = new JsonArray(config.OriginX, config.OriginY),
            ["zoom"] = config.PickZoom(),
            ["explored_count"] = explored,
            ["total_cells"] = total,
            ["explored_percent"] = total > 0 ? Math.Round(100.0 * explored / total, 1) : 0.0,
            ["party"] = new JsonObject
            {
                ["x"] = Math.Round(px, 3),
                ["y"] = Math.Round(py, 3),
                ["z"] = Math.Round(pz, 3),
                ["cell_x"] = pcx,
                ["cell_y"] = pcy,
                ["yaw"] = Math.Round(yaw, 2),
                ["pitch"] = Math.Round(pitch, 2),
            },
            ["cells"] = rowsJson,
            ["legend"] = legendJson,
            ["landmarks"] = new JsonArray(landmarks.Select(m => (JsonNode)MarkerJson(m)).ToArray()),
            ["detected"] = new JsonArray(detected.Select(m => (JsonNode)MarkerJson(m)).ToArray()),
        };
    }

    private static JsonObject MarkerJson(AutomapMarker m) => new()
    {
        ["id"] = m.Id,
        ["name"] = m.Name,
        ["kind"] = m.Kind,
        ["scope"] = m.Scope,
        ["x"] = Math.Round(m.X, 3),
        ["y"] = Math.Round(m.Y, 3),
        ["cell_x"] = m.CellX,
        ["cell_y"] = m.CellY,
        ["detected"] = m.Detected,
    };

    private static void CheckAutomap(IDefinitionLookup definitions, Action<ModuleDiagnostic> report)
    {
        RuleSet rules = CampaignContext.RulesOf(definitions);
        foreach (Definition area in rules.OfType(DefinitionTypes.Area))
        {
            if (!area.Json.TryGetProperty("automap", out JsonElement amEl))
            {
                continue;
            }

            void Error(string subPath, string message)
            {
                (string mod, string file, string full) = area.DiagnosticLocation(subPath);
                report(new ModuleDiagnostic("area.automap", message, mod, file, full));
            }

            if (amEl.TryGetProperty("width", out JsonElement wEl) && wEl.GetInt32() < 1)
            {
                Error("$.automap.width", "automap.width must be >= 1.");
            }

            if (amEl.TryGetProperty("height", out JsonElement hEl) && hEl.GetInt32() < 1)
            {
                Error("$.automap.height", "automap.height must be >= 1.");
            }

            if (amEl.TryGetProperty("cell_size", out JsonElement csEl) && csEl.GetDouble() <= 0)
            {
                Error("$.automap.cell_size", "automap.cell_size must be > 0.");
            }

            if (amEl.TryGetProperty("sight_radius", out JsonElement srEl) && srEl.GetDouble() <= 0)
            {
                Error("$.automap.sight_radius", "automap.sight_radius must be > 0.");
            }

            if (amEl.TryGetProperty("rows", out JsonElement rowsEl))
            {
                int? firstLen = null;
                int rowIdx = 0;
                foreach (JsonElement r in rowsEl.EnumerateArray())
                {
                    string rowStr = r.GetString()!;
                    if (firstLen is null)
                    {
                        firstLen = rowStr.Length;
                        if (firstLen == 0)
                        {
                            Error("$.automap.rows[0]", "automap.rows entries must be non-empty.");
                        }
                    }
                    else if (rowStr.Length != firstLen)
                    {
                        Error($"$.automap.rows[{rowIdx}]", $"Row {rowIdx} has length {rowStr.Length}, expected {firstLen}.");
                    }

                    rowIdx++;
                }
            }

            if (amEl.TryGetProperty("landmarks", out JsonElement lmEl))
            {
                int idx = 0;
                foreach (JsonElement lm in lmEl.EnumerateArray())
                {
                    JsonElement pos = lm.GetProperty("pos");
                    if (pos.GetArrayLength() < 2)
                    {
                        Error($"$.automap.landmarks[{idx}].pos", "Landmark pos needs at least [x, y].");
                    }

                    idx++;
                }
            }
        }
    }

    private sealed class AutomapCommand(string verb, bool alwaysMatchContinuous) : Command<bool>
    {
        public override string Verb => verb;

        public override bool CostsTime(IReadOnlyList<string> words) => false;

        public override IReadOnlyList<string> Syntax => [verb];

        public override string Description => "Shows the continuous/3D automap: explored cells, party pose arrow, landmarks, and live detected markers.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out bool payload)
        {
            payload = true;
            if (words.Count != 1)
            {
                return false;
            }

            CampaignState state = CampaignContext.Of(context).Campaign;
            return alwaysMatchContinuous ? IsActive(state) : IsActive(state);
        }

        public override void Run(DomainContext context, bool payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            SweepExplored(campaign.Runner);
            Definition area = campaign.Campaign.Area;
            AutomapConfig config = AutomapConfig.TryRead(area)!;
            AreaAutomapBits bits = StateOf(campaign.State).GetOrCreate(area.QualifiedId, config.Width, config.Height);
            (double px, double py, _, _) = PartyPosition(campaign.Runner, area);
            (double yaw, _) = PartyAngles(campaign.Runner);
            (int pcx, int pcy) = config.WorldToCell(px, py);
            (List<AutomapMarker> landmarks, List<AutomapMarker> detected) = CollectMarkers(campaign.Runner, area, config, bits, px, py);
            string ascii = RenderAscii(config, bits, pcx, pcy, yaw, landmarks, detected);
            context.Emit(new AutomapFact(
                area.QualifiedId, area.Name, config.Width, config.Height,
                bits.ExploredCount(), bits.TotalCells, pcx, pcy, yaw,
                landmarks, detected, ascii));
        }
    }
}
