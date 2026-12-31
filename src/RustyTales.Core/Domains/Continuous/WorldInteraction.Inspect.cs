using System.Globalization;
using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Conditions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Flows;
using RustyTales.Core.Domains.Systemic;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>Snapshot of one active 3D <c>area.interactables</c> entry measured from the party's live pose.</summary>
public sealed record ActiveInteractableInfo(
    string Id,
    string Name,
    string Kind,
    string Place,
    double X,
    double Y,
    double Z,
    double Distance,
    double Reach,
    bool InReach,
    bool InSight,
    string? Bearing,
    string Label,
    string? Description,
    bool Locked,
    bool Trapped,
    bool Opened,
    bool Prompt,
    bool AutoCollect,
    IReadOnlyList<string> Tags,
    IReadOnlyList<ActiveCondition> Conditions,
    IReadOnlyDictionary<string, string> StateValues,
    bool? Lit,
    string? TransformedTo,
    string? Material,
    bool? Sealed,
    IReadOnlyList<string> Contents);

/// <summary>Continuous 3D pose, reach, visibility, and tag measurement for an <c>area.objects</c> entry.</summary>
public sealed record ContinuousObjectMeasurement(
    string Place,
    double X,
    double Y,
    double Z,
    double Distance,
    double Reach,
    bool InReach,
    bool InSight,
    string? Bearing,
    IReadOnlyList<string> Tags);

public static partial class WorldInteraction
{
    private sealed record InspectTarget(
        string Id,
        string Name,
        string Kind,
        double Reach,
        string? Label,
        string? Description,
        WorldTarget Target,
        bool RequiresSight = true,
        string? DoorId = null,
        string? SwitchId = null,
        bool Locked = false,
        bool Trapped = false,
        bool Opened = false,
        string? AreaObjectId = null,
        string? TacticalBodyId = null);

    /// <summary>
    /// Returns every active, non-removed, non-spent, non-concealed 3D <c>area.interactables</c>
    /// entry in the current continuous area, measured from the party's live 3D eye pose against
    /// the Engine spatial session and ordered by distance then ID.
    /// </summary>
    public static IReadOnlyList<ActiveInteractableInfo> ActiveInteractables(CampaignRunner runner)
    {
        if (!ContinuousWorldDomain.IsActive(runner.State))
        {
            return [];
        }

        Definition area = runner.State.Area;
        if (!area.Json.TryGetProperty("interactables", out JsonElement listEl) || listEl.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        ContinuousPoseState pose = ContinuousWorldDomain.StateOf(runner.State.Domains);
        ContinuousAreaConfig config = runner.Continuous.ConfigOf(area);
        ContinuousReticleConfig reticle = config.Reticle ?? ContinuousReticleConfig.Default;
        WorldInteractionState state = WorldInteractionDomain.StateOf(runner.State.Domains);
        ISpatialSession? session = runner.SpatialBackend is not null ? runner.Continuous.SyncPlaceCollision(area, out _) : null;
        SpatialVec3 eye = new(pose.X, pose.Y, pose.Z + config.EyeHeight);

        List<ActiveInteractableInfo> result = [];
        int idx = 0;
        foreach (JsonElement item in listEl.EnumerateArray())
        {
            string path = $"$.interactables[{idx}]";
            idx++;
            string id = item.GetProperty("id").GetString()!;
            string kind = TextOf(item, "kind") ?? "fixture";
            bool autoCollect = item.TryGetProperty("auto_collect", out JsonElement acEl) && acEl.ValueKind == JsonValueKind.True;
            bool once = item.TryGetProperty("once", out JsonElement onceEl) && onceEl.ValueKind == JsonValueKind.True;
            bool opened = state.IsOpened(area.QualifiedId, id);
            if (opened && (autoCollect || once || string.Equals(kind, "pickup", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            string stateKey = WorldInteractionState.Key(area.QualifiedId, id);
            if (runner.State.Features.ObjectStates.TryGetValue(stateKey, out WorldObjectState? existingObjState)
                && existingObjState.Removed)
            {
                continue;
            }

            if (item.TryGetProperty("perception", out _) && !state.IsSecretDiscovered(area.QualifiedId, id))
            {
                continue;
            }

            if (!autoCollect && item.TryGetProperty("when", out _) && !EvalInteractableWhen(runner, area, $"{path}.when"))
            {
                continue;
            }

            WorldTarget target = WorldInteractionTargetProvider.InteractableTarget(runner, area, state, item, path);
            ContinuousSpatialTargeting.TargetBounds bounds = ContinuousSpatialTargeting.BoundsOf(target);
            double effDist = ContinuousSpatialTargeting.DistanceToTarget(eye, target);
            double reach = item.TryGetProperty("reach", out JsonElement reachEl) && reachEl.ValueKind == JsonValueKind.Number
                ? reachEl.GetDouble()
                : reticle.Reach;
            bool inReach = effDist <= reach + 1e-6;
            bool requiresSight = !item.TryGetProperty("sight", out JsonElement sEl) || sEl.ValueKind != JsonValueKind.False;
            bool inSight = !requiresSight || ContinuousSpatialTargeting.HasSight(runner, area, eye, target, session);
            string? bearing = BearingFrom(pose.X, pose.Y, bounds.Center.X, bounds.Center.Y);

            string name = item.GetProperty("name").GetString()!;
            string? rawLabel = TextOf(item, "label");
            string label = string.IsNullOrWhiteSpace(rawLabel) ? DefaultLabel(kind, name) : rawLabel;
            string? description = TextOf(item, "description");
            bool locked = item.TryGetProperty("locked", out JsonElement lEl) && lEl.ValueKind == JsonValueKind.True
                && !state.IsUnlocked(area.QualifiedId, id);
            bool trapped = item.TryGetProperty("trap", out _) && !state.IsTrapDisarmed(area.QualifiedId, id);
            bool prompt = item.TryGetProperty("prompt", out JsonElement pEl)
                ? pEl.ValueKind != JsonValueKind.False
                : !autoCollect;

            ResolvedEntity? ent = target.OwnerPayload as ResolvedEntity;
            string[] tags = ent is not null && ent.Tags.Count > 0
                ? ent.Tags.OrderBy(t => t, StringComparer.Ordinal).ToArray()
                : [];
            ActiveCondition[] conditions = ent is not null && ent.Conditions.Count > 0
                ? ent.Conditions.Entries.ToArray()
                : [];
            IReadOnlyDictionary<string, string> stateValues = ent?.ObjectState is { Values.Count: > 0 } os
                ? new Dictionary<string, string>(os.Values, StringComparer.Ordinal)
                : new Dictionary<string, string>(StringComparer.Ordinal);
            bool? lit = ent?.ObjectState?.Lit;
            string? transformedTo = ent?.ObjectState?.TransformedTo;
            string? material = ent is not null ? OsirisSystemicBridge.ReadMaterial(ent) : null;
            bool? sealedFlag = ent is not null ? OsirisSystemicBridge.ReadSealed(ent) : null;
            string[] contents = ReadContents(item);

            result.Add(new ActiveInteractableInfo(
                id,
                name,
                kind,
                target.Place,
                bounds.Center.X,
                bounds.Center.Y,
                bounds.Center.Z,
                effDist,
                reach,
                inReach,
                inSight,
                bearing,
                label,
                description,
                locked,
                trapped,
                opened,
                prompt,
                autoCollect,
                tags,
                conditions,
                stateValues,
                lit,
                transformedTo,
                material,
                sealedFlag,
                contents));
        }

        result.Sort((a, b) =>
        {
            int d = a.Distance.CompareTo(b.Distance);
            return d != 0 ? d : StringComparer.Ordinal.Compare(a.Id, b.Id);
        });
        return result;
    }

    /// <summary>
    /// Measures an active <c>area.objects</c> entry's 3D world pose, distance, reach, LOS, and tags
    /// from the party's live continuous pose.
    /// </summary>
    public static ContinuousObjectMeasurement? MeasureContinuousObject(CampaignRunner runner, string objectId)
    {
        if (!ContinuousWorldDomain.IsActive(runner.State))
        {
            return null;
        }

        Definition area = runner.State.Area;
        string place = EntityPlace.AreaObject(area.QualifiedId, objectId).Key;
        CampaignContext ctx = new(runner, null, []);
        if (runner.Rules.Domains.ResolveTarget(ctx, place) is not WorldTarget target)
        {
            return null;
        }

        ContinuousPoseState pose = ContinuousWorldDomain.StateOf(runner.State.Domains);
        ContinuousAreaConfig config = runner.Continuous.ConfigOf(area);
        ContinuousReticleConfig reticle = config.Reticle ?? ContinuousReticleConfig.Default;
        ISpatialSession? session = runner.SpatialBackend is not null ? runner.Continuous.SyncPlaceCollision(area, out _) : null;
        SpatialVec3 eye = new(pose.X, pose.Y, pose.Z + config.EyeHeight);

        ContinuousSpatialTargeting.TargetBounds bounds = ContinuousSpatialTargeting.BoundsOf(target);
        double effDist = ContinuousSpatialTargeting.DistanceToTarget(eye, target);
        bool inReach = effDist <= reticle.Reach + 1e-6;
        bool inSight = ContinuousSpatialTargeting.HasSight(runner, area, eye, target, session);
        string? bearing = BearingFrom(pose.X, pose.Y, bounds.Center.X, bounds.Center.Y);
        string[] tags = target.OwnerPayload is ResolvedEntity ent && ent.Tags.Count > 0
            ? ent.Tags.OrderBy(t => t, StringComparer.Ordinal).ToArray()
            : [];
        return new ContinuousObjectMeasurement(
            place,
            bounds.Center.X,
            bounds.Center.Y,
            bounds.Center.Z,
            effDist,
            reticle.Reach,
            inReach,
            inSight,
            bearing,
            tags);
    }

    /// <summary>
    /// Continuous 3D <c>inspect</c>: inspects the focused reticle target or point ahead,
    /// a direction or <c>here</c>, continuous float coordinates (<c>x y</c> or <c>x y z</c>),
    /// or any active object / 3D interactable / door / actor / tactical body by ID, alias, or name.
    /// </summary>
    internal static void Inspect(CampaignRunner runner, IReadOnlyList<string> words, List<PlayFact> facts)
    {
        Definition area = runner.State.Area;
        ContinuousPoseState pose = ContinuousWorldDomain.StateOf(runner.State.Domains);
        ContinuousAreaConfig config = runner.Continuous.ConfigOf(area);
        ContinuousReticleConfig reticle = config.Reticle ?? ContinuousReticleConfig.Default;
        WorldInteractionState state = WorldInteractionDomain.StateOf(runner.State.Domains);
        ISpatialSession? session = runner.SpatialBackend is not null ? runner.Continuous.SyncPlaceCollision(area, out _) : null;
        SpatialVec3 eye = new(pose.X, pose.Y, pose.Z + config.EyeHeight);

        if (words.Count == 1)
        {
            if (runner.Grid.IsDarkAtParty())
            {
                facts.Add(new TextFact("It is too dark to inspect anything here."));
                return;
            }

            Evaluation eval = Evaluate(runner);
            if (eval.Focused is WorldTargetSummary focused)
            {
                List<InspectTarget> allFocused = CollectInspectables(runner, area, reticle, state);
                InspectTarget? found = allFocused.FirstOrDefault(t =>
                    (!string.IsNullOrWhiteSpace(focused.Place)
                        && string.Equals(t.Target.Place, focused.Place, StringComparison.OrdinalIgnoreCase))
                    || string.Equals(t.Id, focused.Id, StringComparison.OrdinalIgnoreCase));
                if (found is not null)
                {
                    EmitTargetInspection(runner, area, state, pose, eye, found, session, facts);
                    return;
                }
            }

            double aheadRad = pose.Yaw * Math.PI / 180.0;
            double aheadX = Math.Clamp(pose.X + Math.Sin(aheadRad), config.BoundsMin.X, config.BoundsMax.X);
            double aheadY = Math.Clamp(pose.Y - Math.Cos(aheadRad), config.BoundsMin.Y, config.BoundsMax.Y);
            InspectPoint(runner, area, state, pose, config, reticle, eye, aheadX, aheadY, explicitZ: null, session, isHere: false, facts);
            return;
        }

        if (TryParseContinuousCoords(words, out double px, out double py, out double? pz))
        {
            InspectPoint(runner, area, state, pose, config, reticle, eye, px, py, pz, session, isHere: false, facts);
            return;
        }

        if (words.Count == 2 && TryParseContinuousDirection(words[1], pose.Yaw, out double? dirYaw))
        {
            if (dirYaw is null)
            {
                InspectPoint(runner, area, state, pose, config, reticle, eye, pose.X, pose.Y, pose.Z, session, isHere: true, facts);
                return;
            }

            double rad = dirYaw.Value * Math.PI / 180.0;
            double tx = pose.X + Math.Sin(rad);
            double ty = pose.Y - Math.Cos(rad);
            InspectPoint(runner, area, state, pose, config, reticle, eye, tx, ty, explicitZ: null, session, isHere: false, facts);
            return;
        }

        int queryStart = words.Count >= 3 && words[1].Equals("at", StringComparison.OrdinalIgnoreCase) ? 2 : 1;
        string query = string.Join(" ", words.Skip(queryStart)).Trim();
        if (query.Length == 0)
        {
            facts.Add(new RefusedFact("Usage: inspect [north|east|south|west|forward|back|left|right|here | <x> <y> [z] | <id>]."));
            return;
        }

        if (runner.Grid.IsDarkAtParty())
        {
            facts.Add(new TextFact("It is too dark to inspect anything here."));
            return;
        }

        List<InspectTarget> inspectables = CollectInspectables(runner, area, reticle, state);
        InspectTarget? matched = MatchInspectTarget(runner, area, inspectables, query, eye, session);
        if (matched is null)
        {
            facts.Add(new RefusedFact($"Nothing named '{query}' found to inspect. Usage: inspect [dir|here | <x> <y> [z] | <id>]."));
            return;
        }

        EmitTargetInspection(runner, area, state, pose, eye, matched, session, facts);
    }

    private static void InspectPoint(
        CampaignRunner runner,
        Definition area,
        WorldInteractionState state,
        ContinuousPoseState pose,
        ContinuousAreaConfig config,
        ContinuousReticleConfig reticle,
        SpatialVec3 eye,
        double x,
        double y,
        double? explicitZ,
        ISpatialSession? session,
        bool isHere,
        List<PlayFact> facts)
    {
        if (x < config.BoundsMin.X - 1e-6 || x > config.BoundsMax.X + 1e-6
            || y < config.BoundsMin.Y - 1e-6 || y > config.BoundsMax.Y + 1e-6
            || (explicitZ is double ez && (ez < config.BoundsMin.Z - 1e-6 || ez > config.BoundsMax.Z + 1e-6)))
        {
            facts.Add(new RefusedFact(string.Create(
                CultureInfo.InvariantCulture,
                $"[{x:F2}, {y:F2}] is outside {area.Name} ({config.BoundsMin.X:F1}..{config.BoundsMax.X:F1}, {config.BoundsMin.Y:F1}..{config.BoundsMax.Y:F1}).")));
            return;
        }

        if (runner.Grid.IsDarkAtParty())
        {
            facts.Add(new TextFact("It is too dark to inspect that point."));
            return;
        }

        double z = explicitZ ?? runner.World.Ground(new WorldPoint(area.QualifiedId, x, y));
        SpatialVec3 point = new(x, y, z);
        double distFromParty = Distance3D(new SpatialVec3(pose.X, pose.Y, pose.Z), point);
        string? bearing = BearingFrom(pose.X, pose.Y, x, y);
        bool partyHere = isHere || (distFromParty <= 0.6 && (explicitZ is null || Math.Abs(z - pose.Z) <= 1.0));

        List<InspectTarget> all = CollectInspectables(runner, area, reticle, state);
        List<(InspectTarget Target, double PointDist, bool InSight, double EyeDist, bool InReach)> matchedAtPoint = [];
        List<(InspectTarget Target, double PointDist, bool InSight, double EyeDist, bool InReach)> nearbyTargets = [];

        foreach (InspectTarget item in all)
        {
            ContinuousSpatialTargeting.TargetBounds bounds = ContinuousSpatialTargeting.BoundsOf(item.Target);
            double pointDist = explicitZ is double ezVal
                ? DistanceToBounds3D(new SpatialVec3(x, y, ezVal), bounds)
                : DistanceToBoundsXY(x, y, bounds);
            if (pointDist > 2.0)
            {
                continue;
            }

            double eyeDist = ContinuousSpatialTargeting.DistanceToTarget(eye, item.Target);
            bool targetSight = !item.RequiresSight || ContinuousSpatialTargeting.HasSight(runner, area, eye, item.Target, session);
            bool targetReach = eyeDist <= item.Reach + 1e-6;
            if (pointDist <= 0.65)
            {
                matchedAtPoint.Add((item, pointDist, targetSight, eyeDist, targetReach));
            }
            else if (targetSight)
            {
                nearbyTargets.Add((item, pointDist, targetSight, eyeDist, targetReach));
            }
        }

        matchedAtPoint.Sort((a, b) =>
        {
            int d = a.PointDist.CompareTo(b.PointDist);
            return d != 0 ? d : StringComparer.Ordinal.Compare(a.Target.Id, b.Target.Id);
        });
        nearbyTargets.Sort((a, b) =>
        {
            int d = a.PointDist.CompareTo(b.PointDist);
            return d != 0 ? d : StringComparer.Ordinal.Compare(a.Target.Id, b.Target.Id);
        });

        bool pointInSight = partyHere
            || matchedAtPoint.Any(m => m.InSight)
            || HasPointLineOfSight(session, eye, point, explicitZ.HasValue);

        string coordText = explicitZ is double ezOut
            ? string.Create(CultureInfo.InvariantCulture, $"[{x:F2}, {y:F2}, {ezOut:F2}]")
            : string.Create(CultureInfo.InvariantCulture, $"[{x:F2}, {y:F2}, {z:F2}]");
        string distText = partyHere
            ? string.Create(CultureInfo.InvariantCulture, $"party, yaw {pose.Yaw:F1}°, {(pose.Flying ? "flying" : pose.Grounded ? "grounded" : "airborne")}")
            : string.Create(CultureInfo.InvariantCulture, $"{distFromParty:F2}u{(bearing is not null ? $" {bearing}" : "")}");

        if (!pointInSight)
        {
            facts.Add(new TextFact($"{coordText} ({distText}): blocked from view."));
            return;
        }

        List<string> details = [];

        string? hitSurfaceId = ContinuousWorldDomain.FindGeometrySurfaceId(config, x, y, z);
        if (string.IsNullOrEmpty(hitSurfaceId) && session is not null)
        {
            SpatialSegmentHit downHit = session.CastSegment(
                new SpatialVec3(x, z + 0.35, y),
                new SpatialVec3(x, z - 0.65, y));
            if (downHit.Hit && !string.IsNullOrEmpty(downHit.SurfaceId))
            {
                hitSurfaceId = downHit.SurfaceId;
            }
        }

        ContinuousSurfaceRule? surface = config.ClassifySurface(x, y, z, hitSurfaceId, rule => ContinuousWorldDomain.SurfaceMatches(runner, area, rule));
        if (surface is not null)
        {
            bool passable = ContinuousWorldDomain.IsSurfacePassable(runner, area, surface);
            details.Add(passable
                ? $"surface: {surface.Id} ({surface.Kind})"
                : $"surface: {surface.Id} ({surface.Kind}, impassable)");
        }
        else if (!string.IsNullOrEmpty(hitSurfaceId))
        {
            details.Add($"surface: {hitSurfaceId}");
        }

        if (FlowsDomain.In(runner, area) is IAreaFlows flows && !flows.Pending)
        {
            WorldPoint probe = new(area.QualifiedId, x, y, z + 0.25);
            FireAt fire = flows.Fire(probe);
            if (fire.Burning || fire.Heat >= 0.5)
            {
                details.Add(fire.Burning
                    ? string.Create(CultureInfo.InvariantCulture, $"fire: burning ({fire.Heat:F1} kW/m²)")
                    : string.Create(CultureInfo.InvariantCulture, $"heat: {fire.Heat:F1} kW/m²"));
            }

            AirAt air = flows.Air(probe);
            if (air.Smoke >= 0.01)
            {
                details.Add(string.Create(CultureInfo.InvariantCulture, $"smoke: {air.Smoke:F2} g/m³"));
            }

            WaterAt water = flows.Water(new WorldPoint(area.QualifiedId, x, y, z));
            if (water.Depth >= 0.02)
            {
                details.Add(string.Create(CultureInfo.InvariantCulture, $"water: {water.Depth:F2}u deep"));
            }
        }

        int cellX = (int)Math.Floor(x);
        int cellY = (int)Math.Floor(y);
        string tileKey = $"{area.QualifiedId}@{cellX},{cellY}";
        if (runner.State.Features.TileConditions.TryGetValue(tileKey, out ConditionSet? tileConds) && tileConds.Count > 0)
        {
            details.Add($"tile conditions: {FormatConditions(tileConds.Entries)}");
        }

        if (runner.Puzzles.ActivePitAt(area, cellX, cellY) is ActivePitInfo pitHere)
        {
            details.Add($"open pit to {pitHere.TargetArea.Name}");
        }

        WeightedPlateInfo? plateHere = runner.Puzzles.ActiveWeightedPlates(area).FirstOrDefault(p => p.X == cellX && p.Y == cellY);
        if (plateHere is not null)
        {
            details.Add(plateHere.Pressed ? "pressure plate (depressed)" : "pressure plate");
        }

        if (runner.Rules.AreaTilemaps.TryGetValue(area, out ResolvedTilemap? inspectTilemap)
            && cellX >= 0 && cellY >= 0 && cellX < inspectTilemap.Width && cellY < inspectTilemap.Height)
        {
            bool passable = runner.Grid.IsTilemapCellPassable(area, inspectTilemap, cellX, cellY, out TileGlyph? blocker);
            TileGlyph? topGlyph = runner.Lighting.TopTileGlyphAt(area, inspectTilemap, cellX, cellY);
            if (!passable)
            {
                details.Add($"tile: {blocker?.Name ?? topGlyph?.Name ?? "blocked"} (impassable)");
            }
            else if (topGlyph is not null)
            {
                details.Add($"tile: {topGlyph.Name}");
            }
        }

        List<(InspectTarget Target, double PointDist, bool InSight, double EyeDist, bool InReach)> visibleAtPoint =
            matchedAtPoint.Where(m => m.InSight).ToList();
        if (visibleAtPoint.Count > 0)
        {
            foreach (var match in visibleAtPoint)
            {
                details.Add(FormatCompactTargetDetail(runner, area, state, match.Target, match.EyeDist, match.InReach));
            }
        }
        else if (nearbyTargets.Count > 0)
        {
            var nearest = nearbyTargets[0];
            details.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"nearest: {nearest.Target.Name} [{nearest.Target.Id}] ({nearest.Target.Kind}, {nearest.PointDist:F2}u from point)"));
        }

        string sightNote = partyHere ? "" : ", in sight";
        if (details.Count == 0)
        {
            facts.Add(new TextFact($"{coordText} ({distText}{sightNote}) is clear."));
        }
        else
        {
            facts.Add(new TextFact($"{coordText} ({distText}{sightNote}): {string.Join("; ", details)}."));
        }
    }

    private static void EmitTargetInspection(
        CampaignRunner runner,
        Definition area,
        WorldInteractionState state,
        ContinuousPoseState pose,
        SpatialVec3 eye,
        InspectTarget item,
        ISpatialSession? session,
        List<PlayFact> facts)
    {
        ContinuousSpatialTargeting.TargetBounds bounds = ContinuousSpatialTargeting.BoundsOf(item.Target);
        double effDist = ContinuousSpatialTargeting.DistanceToTarget(eye, item.Target);
        bool inReach = effDist <= item.Reach + 1e-6;
        bool inSight = !item.RequiresSight || ContinuousSpatialTargeting.HasSight(runner, area, eye, item.Target, session);
        string? bearing = BearingFrom(pose.X, pose.Y, bounds.Center.X, bounds.Center.Y);
        string bearingText = bearing is not null ? $" {bearing}" : "";

        if (!inSight)
        {
            facts.Add(new TextFact(string.Create(
                CultureInfo.InvariantCulture,
                $"{item.Name} [{item.Id}] ({item.Kind}) — {effDist:F2}u{bearingText}, blocked from view.")));
            return;
        }

        string reachText = inReach
            ? string.Create(CultureInfo.InvariantCulture, $"in reach ({item.Reach:F1}u)")
            : string.Create(CultureInfo.InvariantCulture, $"out of reach (reach {item.Reach:F1}u)");
        string header = string.Create(
            CultureInfo.InvariantCulture,
            $"{item.Name} [{item.Id}] ({item.Kind}) at [{bounds.Center.X:F2}, {bounds.Center.Y:F2}, {bounds.Center.Z:F2}] ({effDist:F2}u{bearingText}, in sight, {reachText})");

        List<string> details = CollectTargetDetails(runner, area, state, item);
        facts.Add(new TextFact(details.Count > 0
            ? $"{header}: {string.Join("; ", details)}."
            : $"{header}."));
    }

    private static string FormatCompactTargetDetail(
        CampaignRunner runner,
        Definition area,
        WorldInteractionState state,
        InspectTarget item,
        double effDist,
        bool inReach)
    {
        List<string> details = CollectTargetDetails(runner, area, state, item);
        string reachTag = inReach ? "in reach" : string.Create(CultureInfo.InvariantCulture, $"{effDist:F2}u");
        return details.Count > 0
            ? $"{item.Name} [{item.Id}] ({item.Kind}, {reachTag}) — {string.Join("; ", details)}"
            : $"{item.Name} [{item.Id}] ({item.Kind}, {reachTag})";
    }

    private static List<string> CollectTargetDetails(
        CampaignRunner runner,
        Definition area,
        WorldInteractionState state,
        InspectTarget item)
    {
        List<string> parts = [];
        string? description = item.Description;
        if (string.IsNullOrWhiteSpace(description)
            && item.Target.OwnerPayload is ResolvedEntity { ObjectJson: JsonElement objJson }
            && objJson.ValueKind == JsonValueKind.Object)
        {
            description = TextOf(objJson, "description");
            if (string.IsNullOrWhiteSpace(description)
                && objJson.TryGetProperty("verbs", out JsonElement verbsEl)
                && verbsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement verbEl in verbsEl.EnumerateArray())
                {
                    if (verbEl.TryGetProperty("verb", out JsonElement vEl)
                        && string.Equals(vEl.GetString(), "look", StringComparison.OrdinalIgnoreCase)
                        && !verbEl.TryGetProperty("when", out _)
                        && TextOf(verbEl, "text") is string lookText
                        && !string.IsNullOrWhiteSpace(lookText))
                    {
                        description = lookText;
                        break;
                    }
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(description))
        {
            parts.Add(description.Trim());
        }

        if (!string.IsNullOrWhiteSpace(item.Label)
            && !string.Equals(item.Label, item.Name, StringComparison.OrdinalIgnoreCase))
        {
            parts.Add($"action: {item.Label}");
        }

        if (item.Target.OwnerPayload is ResolvedEntity ent)
        {
            if (ent.Tags.Count > 0)
            {
                parts.Add($"tags: {string.Join(", ", ent.Tags.OrderBy(t => t, StringComparer.Ordinal))}");
            }

            if (OsirisSystemicBridge.ReadMaterial(ent) is string mat)
            {
                parts.Add($"material: {mat}");
            }

            bool? sealedFlag = OsirisSystemicBridge.ReadSealed(ent);
            if (sealedFlag == true)
            {
                parts.Add("sealed");
            }

            if (ent.ObjectJson is JsonElement json && sealedFlag != true)
            {
                string[] contents = ReadContents(json);
                if (contents.Length > 0)
                {
                    parts.Add($"contents: {string.Join(", ", contents)}");
                }
            }

            if (ent.Conditions.Count > 0)
            {
                parts.Add($"conditions: {FormatConditions(ent.Conditions.Entries)}");
            }

            List<string> stateParts = [];
            if (!string.IsNullOrWhiteSpace(item.AreaObjectId))
            {
                if (EffectiveAreaObjectLocked(ent.ObjectJson ?? default, ent.ObjectState) is bool objLocked)
                {
                    stateParts.Add(objLocked ? "locked" : "unlocked");
                }
            }
            else if (item.Locked)
            {
                stateParts.Add("locked");
            }

            if (item.Trapped)
            {
                stateParts.Add("trapped");
            }

            if (item.Opened)
            {
                stateParts.Add("opened");
            }

            if (!string.IsNullOrWhiteSpace(item.DoorId) && PlaceMeshDomain.HasPlaceMesh(area))
            {
                CompiledPlaceMesh pmMesh = runner.Continuous.PlaceMeshOf(area);
                PlaceMeshAreaState pmArea = PlaceMeshDomain.StateOf(runner.State.Domains).Area(area.QualifiedId);
                double progress = pmArea.Doors.TryGetValue(item.DoorId, out PlaceDoorState? ds)
                    ? ds.Progress
                    : (pmMesh.Doors.TryGetValue(item.DoorId, out PlaceDoorDef? dDef) && dDef.StartsOpen ? 1.0 : 0.0);
                stateParts.Add(progress >= 0.5 ? "door=open" : "door=closed");
            }

            if (!string.IsNullOrWhiteSpace(item.SwitchId) && PlaceMeshDomain.HasPlaceMesh(area))
            {
                CompiledPlaceMesh pmMesh = runner.Continuous.PlaceMeshOf(area);
                PlaceMeshAreaState pmArea = PlaceMeshDomain.StateOf(runner.State.Domains).Area(area.QualifiedId);
                bool defaultHidden = pmMesh.Switches.TryGetValue(item.SwitchId, out PlaceSwitchDef? swDef) && swDef.StartsHidden;
                bool hidden = pmArea.Switches.TryGetValue(item.SwitchId, out PlaceSwitchState? sw) && sw.Hidden.HasValue
                    ? sw.Hidden.Value
                    : defaultHidden;
                stateParts.Add(hidden ? "switch=off" : "switch=on");
            }

            bool? effectiveLit = !string.IsNullOrWhiteSpace(item.AreaObjectId)
                ? EffectiveAreaObjectLit(ent.ObjectJson ?? default, ent.ObjectState)
                : ent.ObjectState?.Lit;
            if (effectiveLit is bool lit)
            {
                stateParts.Add(lit ? "lit=true" : "lit=false");
            }

            if (ent.ObjectState is WorldObjectState os)
            {
                if (!string.IsNullOrWhiteSpace(os.TransformedTo))
                {
                    stateParts.Add($"transformed_to={os.TransformedTo}");
                }

                foreach ((string k, string v) in os.Values.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                {
                    stateParts.Add($"{k}={v}");
                }
            }

            if (stateParts.Count > 0)
            {
                parts.Add($"state: {string.Join(", ", stateParts)}");
            }
        }
        else
        {
            List<string> flagParts = [];
            if (item.Locked) flagParts.Add("locked");
            if (item.Trapped) flagParts.Add("trapped");
            if (item.Opened) flagParts.Add("opened");
            if (flagParts.Count > 0)
            {
                parts.Add($"state: {string.Join(", ", flagParts)}");
            }
        }

        if (!string.IsNullOrWhiteSpace(item.AreaObjectId))
        {
            ActiveAreaObject? activeObj = runner.AreaObjects.VisibleObjects()
                .FirstOrDefault(o => string.Equals(o.Id, item.AreaObjectId, StringComparison.OrdinalIgnoreCase));
            if (activeObj is not null && activeObj.Verbs.Count > 0)
            {
                string[] verbs = activeObj.Verbs
                    .Where(v => v.Available)
                    .Select(v => v.Verb)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                if (verbs.Length > 0)
                {
                    parts.Add($"verbs: {string.Join(", ", verbs)}");
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(item.TacticalBodyId)
            && TacticsArea.Find(runner.Rules, area.QualifiedId) is TacticsArea tacticsSetup
            && runner.State.Domains.Find(TacticsDomain.Section) is TacticsState tacticsState
            && tacticsState.Areas.TryGetValue(area.QualifiedId, out SortedDictionary<string, TacticalBody>? bodies)
            && bodies.TryGetValue(item.TacticalBodyId, out TacticalBody? body)
            && tacticsSetup.ResolvePlacement(body.Id, tacticsState, runner.State) is BodyPlacement placement)
        {
            string disposition = Attitudes.Name(tacticsSetup.TowardParty(body, placement, runner.State));
            List<string> bodyParts = [disposition];
            if (!string.IsNullOrWhiteSpace(placement.Faction))
            {
                bodyParts.Add($"faction={placement.Faction}");
            }

            if (!string.IsNullOrWhiteSpace(body.Mind?.State))
            {
                bodyParts.Add($"behavior={body.Mind.State}");
            }

            parts.Add($"status: {string.Join(", ", bodyParts)}");
        }

        return parts;
    }

    private static List<InspectTarget> CollectInspectables(
        CampaignRunner runner,
        Definition area,
        ContinuousReticleConfig reticle,
        WorldInteractionState state)
    {
        CampaignContext context = new(runner, null, []);
        IReadOnlyList<WorldTarget> targets = runner.Rules.Domains.EnumerateSpatialTargets(context, area.QualifiedId);
        ILookup<string, WorldTarget> byPrefix = targets.ToLookup(target => WorldPlace.PrefixOf(target.Place) ?? "", StringComparer.OrdinalIgnoreCase);
        List<InspectTarget> result = [];
        HashSet<string> seenPlaces = new(StringComparer.OrdinalIgnoreCase);

        // 1. All active non-concealed area.interactables (including prompt: false and uncollected auto_collect: true).
        if (area.Json.TryGetProperty("interactables", out JsonElement interactables) && interactables.ValueKind == JsonValueKind.Array)
        {
            Dictionary<string, WorldTarget> byPlace = byPrefix["interactable"].ToDictionary(t => t.Place, StringComparer.Ordinal);
            int idx = 0;
            foreach (JsonElement item in interactables.EnumerateArray())
            {
                string path = $"$.interactables[{idx}]";
                idx++;
                string id = item.GetProperty("id").GetString()!;
                string kind = TextOf(item, "kind") ?? "fixture";
                bool autoCollect = item.TryGetProperty("auto_collect", out JsonElement acEl) && acEl.ValueKind == JsonValueKind.True;
                bool once = item.TryGetProperty("once", out JsonElement onceEl) && onceEl.ValueKind == JsonValueKind.True;
                bool opened = state.IsOpened(area.QualifiedId, id);
                if (opened && (autoCollect || once || string.Equals(kind, "pickup", StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                string stateKey = WorldInteractionState.Key(area.QualifiedId, id);
                if (runner.State.Features.ObjectStates.TryGetValue(stateKey, out WorldObjectState? existingObjState)
                    && existingObjState.Removed)
                {
                    continue;
                }

                if (item.TryGetProperty("perception", out _) && !state.IsSecretDiscovered(area.QualifiedId, id))
                {
                    continue;
                }

                if (!autoCollect && item.TryGetProperty("when", out _) && !EvalInteractableWhen(runner, area, $"{path}.when"))
                {
                    continue;
                }

                string name = item.GetProperty("name").GetString()!;
                string? label = TextOf(item, "label");
                double reach = item.TryGetProperty("reach", out JsonElement rEl) && rEl.ValueKind == JsonValueKind.Number
                    ? rEl.GetDouble()
                    : reticle.Reach;
                string place = WorldInteractionTargetProvider.InteractablePlace(area.QualifiedId, id);
                WorldTarget worldTarget = byPlace.GetValueOrDefault(place)
                    ?? WorldInteractionTargetProvider.InteractableTarget(runner, area, state, item, path);
                if (seenPlaces.Add(worldTarget.Place))
                {
                    result.Add(new InspectTarget(
                        id,
                        name,
                        kind,
                        reach,
                        string.IsNullOrWhiteSpace(label) ? DefaultLabel(kind, name) : label,
                        TextOf(item, "description"),
                        worldTarget,
                        RequiresSight: !item.TryGetProperty("sight", out JsonElement sEl) || sEl.ValueKind != JsonValueKind.False,
                        DoorId: TextOf(item, "door"),
                        SwitchId: TextOf(item, "switch"),
                        Locked: item.TryGetProperty("locked", out JsonElement lEl) && lEl.ValueKind == JsonValueKind.True && !state.IsUnlocked(area.QualifiedId, id),
                        Trapped: item.TryGetProperty("trap", out _) && !state.IsTrapDisarmed(area.QualifiedId, id),
                        Opened: opened));
                }
            }
        }

        // 2. Doors (place_mesh doors & closed map doors).
        foreach (WorldTarget door in byPrefix["door"])
        {
            if (door.Concealed || !seenPlaces.Add(door.Place))
            {
                continue;
            }

            string local = door.LocalId!;
            if (!AreaEdge.TryParse(local, out AreaEdge edge))
            {
                result.Add(new InspectTarget(local, door.Name, "door", reticle.Reach, $"Open {local}", null, door, DoorId: local));
            }
            else
            {
                (string? doorId, bool locked, bool trapped, _) = runner.Doors.DescribeEdge(area, edge);
                string id = doorId ?? $"map_door_{edge.X}_{edge.Y}_{Facings.Name(edge.Facing)}";
                result.Add(new InspectTarget(id, door.Name, "door", reticle.Reach, locked ? "Locked" : "Open Door", null, door, DoorId: doorId, Locked: locked, Trapped: trapped));
            }
        }

        // 3. Active area.objects (authored and dynamic).
        foreach (WorldTarget objTarget in byPrefix["object"])
        {
            if (objTarget.Concealed || !seenPlaces.Add(objTarget.Place))
            {
                continue;
            }

            string id = objTarget.LocalId!;
            ResolvedEntity? objEnt = objTarget.OwnerPayload as ResolvedEntity;
            JsonElement json = objEnt?.ObjectJson ?? default;
            string kind = runner.State.Features.DynamicObjects.TryGetValue(StimulusEngine.ObjectKey(area.QualifiedId, id), out DynamicWorldObject? spawned)
                ? spawned.Kind
                : TextOf(json, "kind") ?? "object";
            bool objLocked = EffectiveAreaObjectLocked(json, objEnt?.ObjectState) == true;
            result.Add(new InspectTarget(id, objTarget.Name, kind, reticle.Reach, null, TextOf(json, "description"), objTarget, Locked: objLocked, AreaObjectId: id));
        }

        // 4. All active non-party tactical bodies and lootable corpses.
        if (runner.State.Domains.Find(TacticsDomain.Section) is TacticsState tactics)
        {
            foreach (WorldTarget corpse in byPrefix["character"].Where(t => t.Kind == TacticsTargetProvider.CorpseKind))
            {
                if (!corpse.Concealed && seenPlaces.Add(corpse.Place))
                {
                    result.Add(new InspectTarget(corpse.LocalId!, corpse.Name, "corpse", reticle.Reach, $"Loot {corpse.Name}", null, corpse));
                }
            }

            if (TacticsArea.Find(runner.Rules, area.QualifiedId) is TacticsArea setup
                && tactics.Areas.TryGetValue(area.QualifiedId, out SortedDictionary<string, TacticalBody>? bodies))
            {
                foreach (WorldTarget bodyTarget in byPrefix["body"])
                {
                    if (bodyTarget.Concealed || !seenPlaces.Add(bodyTarget.Place))
                    {
                        continue;
                    }

                    string id = bodyTarget.LocalId!;
                    if (!bodies.TryGetValue(id, out TacticalBody? body)
                        || setup.ResolvePlacement(id, tactics, runner.State) is not BodyPlacement placement
                        || placement.Party)
                    {
                        continue;
                    }

                    double reach = placement.InteractReach ?? reticle.Reach;
                    result.Add(new InspectTarget(id, placement.Name, bodyTarget.Kind, reach, placement.InteractLabel, null, bodyTarget, TacticalBodyId: id));
                }
            }
        }

        // 5. Area actors, dropped pickups, floor items, and custom SDK WorldTargets.
        HashSet<string> existingIds = new(result.Select(r => r.Id), StringComparer.OrdinalIgnoreCase);
        double actorReach = Math.Max(reticle.Reach, 2.75);
        Dictionary<string, ActiveActor> actors = byPrefix["character"].Any() ? ById(runner.Actors.InArea(area), a => a.Id) : [];
        foreach (WorldTarget ch in byPrefix["character"])
        {
            if (!ch.Concealed && actors.TryGetValue(ch.LocalId ?? "", out ActiveActor? actor) && seenPlaces.Add(ch.Place) && existingIds.Add(actor.Id))
            {
                result.Add(new InspectTarget(actor.Id, actor.Name, "character", actorReach, actor.Event is not null ? $"Talk to {actor.Name}" : null, null, ch));
            }
        }

        Dictionary<string, DroppedPickup> drops = ById(state.DroppedPickups.Where(p => p.AreaId == area.QualifiedId), p => p.Id);
        foreach (WorldTarget pickup in byPrefix["pickup"])
        {
            if (!pickup.Concealed && drops.TryGetValue(pickup.LocalId ?? "", out DroppedPickup? dropped) && seenPlaces.Add(pickup.Place))
            {
                result.Add(new InspectTarget(dropped.Id, dropped.Name, "pickup", reticle.Reach, $"Take {dropped.Name}", null, pickup));
            }
        }

        foreach ((FloorItem stack, WorldTarget target, int index) in runner.Puzzles.FloorItemsInArea(area).Zip(byPrefix["floor"], Enumerable.Range(0, int.MaxValue)))
        {
            if (!target.Concealed && seenPlaces.Add(target.Place))
            {
                string name = stack.Copy.DisplayName;
                string label = stack.Count > 1 ? $"Take {name} x{stack.Count}" : $"Take {name}";
                result.Add(new InspectTarget($"floor_item_{index}", name, "pickup", reticle.Reach, label, null, target));
            }
        }

        foreach (WorldTarget target in targets)
        {
            string id = string.IsNullOrWhiteSpace(target.LocalId) ? target.Place : target.LocalId;
            if (!target.Concealed && target.Position is not null && !KnownPrefixes.Contains(WorldPlace.PrefixOf(target.Place) ?? "") && seenPlaces.Add(target.Place))
            {
                result.Add(new InspectTarget(id, target.Name, target.Kind, reticle.Reach, DefaultLabel(target.Kind, target.Name), null, target));
            }
        }

        return result;
    }

    private static InspectTarget? MatchInspectTarget(
        CampaignRunner runner,
        Definition area,
        List<InspectTarget> all,
        string query,
        SpatialVec3 eye,
        ISpatialSession? session)
    {
        string trimmed = query.Trim();
        if (trimmed.Length == 0)
        {
            return null;
        }

        InspectTarget? PickBest(List<InspectTarget> matches)
        {
            if (matches.Count == 0)
            {
                return null;
            }

            if (matches.Count == 1)
            {
                return matches[0];
            }

            return matches
                .Select(t => (
                    Target: t,
                    InSight: !t.RequiresSight || ContinuousSpatialTargeting.HasSight(runner, area, eye, t.Target, session),
                    Dist: ContinuousSpatialTargeting.DistanceToTarget(eye, t.Target)))
                .OrderByDescending(e => e.InSight)
                .ThenBy(e => e.Dist)
                .ThenBy(e => e.Target.Id, StringComparer.Ordinal)
                .First()
                .Target;
        }

        CampaignContext resolveCtx = new(runner, null, []);
        if (runner.Rules.Domains.ResolveTarget(resolveCtx, trimmed) is WorldTarget resolved
            && all.FirstOrDefault(t => string.Equals(t.Target.Place, resolved.Place, StringComparison.OrdinalIgnoreCase)) is InspectTarget exactResolved)
        {
            return exactResolved;
        }

        if (all.FirstOrDefault(t => string.Equals(t.Target.Place, trimmed, StringComparison.OrdinalIgnoreCase)) is InspectTarget exactPlace)
        {
            return exactPlace;
        }

        if (PickBest(all.Where(t => t.Id.Equals(trimmed, StringComparison.OrdinalIgnoreCase)).ToList()) is InspectTarget exactId)
        {
            return exactId;
        }

        if (PickBest(all.Where(t => t.Target.Aliases.Any(a => a.Equals(trimmed, StringComparison.OrdinalIgnoreCase))).ToList()) is InspectTarget exactAlias)
        {
            return exactAlias;
        }

        if (PickBest(all.Where(t => t.Name.Equals(trimmed, StringComparison.OrdinalIgnoreCase)).ToList()) is InspectTarget exactName)
        {
            return exactName;
        }

        string stripped = AreaObjects.StripLeadingArticles(trimmed);
        string normQuery = AreaObjects.NormalizeNoun(trimmed);
        string normStripped = AreaObjects.NormalizeNoun(stripped);
        if (normQuery.Length == 0 && normStripped.Length == 0)
        {
            return null;
        }

        List<InspectTarget> exactNorm = all.Where(t =>
        {
            string nId = AreaObjects.NormalizeNoun(t.Id);
            string nName = AreaObjects.NormalizeNoun(t.Name);
            string nStrippedName = AreaObjects.NormalizeNoun(AreaObjects.StripLeadingArticles(t.Name));
            bool aliasMatch = t.Target.Aliases.Any(a =>
            {
                string nAlias = AreaObjects.NormalizeNoun(a);
                return (normQuery.Length > 0 && nAlias.Equals(normQuery, StringComparison.OrdinalIgnoreCase))
                    || (normStripped.Length > 0 && nAlias.Equals(normStripped, StringComparison.OrdinalIgnoreCase));
            });
            return aliasMatch
                || (normQuery.Length > 0 && (nId.Equals(normQuery, StringComparison.OrdinalIgnoreCase)
                    || nName.Equals(normQuery, StringComparison.OrdinalIgnoreCase)))
                || (normStripped.Length > 0 && (nId.Equals(normStripped, StringComparison.OrdinalIgnoreCase)
                    || nName.Equals(normStripped, StringComparison.OrdinalIgnoreCase)
                    || nStrippedName.Equals(normStripped, StringComparison.OrdinalIgnoreCase)));
        }).ToList();
        if (PickBest(exactNorm) is InspectTarget matchedExact)
        {
            return matchedExact;
        }

        string needle = normStripped.Length > 0 ? normStripped : normQuery;
        List<InspectTarget> partial = all.Where(t =>
            AreaObjects.NormalizeNoun(t.Name).Contains(needle, StringComparison.OrdinalIgnoreCase)
            || AreaObjects.NormalizeNoun(t.Id).Contains(needle, StringComparison.OrdinalIgnoreCase)
            || t.Target.Aliases.Any(a => AreaObjects.NormalizeNoun(a).Contains(needle, StringComparison.OrdinalIgnoreCase))).ToList();
        return PickBest(partial);
    }

    private static bool TryParseContinuousCoords(IReadOnlyList<string> words, out double x, out double y, out double? z)
    {
        x = 0;
        y = 0;
        z = null;
        if (words.Count < 2 || words.Count > 4)
        {
            return false;
        }

        List<string> tokens = [];
        for (int i = 1; i < words.Count; i++)
        {
            string[] split = words[i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (string s in split)
            {
                tokens.Add(s);
            }
        }

        if (tokens.Count is < 2 or > 3)
        {
            return false;
        }

        if (!double.TryParse(tokens[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double px) || !double.IsFinite(px)
            || !double.TryParse(tokens[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double py) || !double.IsFinite(py))
        {
            return false;
        }

        if (tokens.Count == 3)
        {
            if (!double.TryParse(tokens[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double pz) || !double.IsFinite(pz))
            {
                return false;
            }

            z = pz;
        }

        x = px;
        y = py;
        return true;
    }

    private static bool TryParseContinuousDirection(string raw, double currentYaw, out double? yawDegrees)
    {
        string token = raw.Trim().ToLowerInvariant();
        if (Facings.TryParse(token, out Facing cardinal))
        {
            yawDegrees = cardinal switch
            {
                Facing.North => 0.0,
                Facing.East => 90.0,
                Facing.South => 180.0,
                _ => 270.0,
            };
            return true;
        }

        switch (token)
        {
            case "forward" or "ahead":
                yawDegrees = ContinuousAreaConfig.NormalizeYaw(currentYaw);
                return true;
            case "back" or "behind":
                yawDegrees = ContinuousAreaConfig.NormalizeYaw(currentYaw + 180.0);
                return true;
            case "left":
                yawDegrees = ContinuousAreaConfig.NormalizeYaw(currentYaw - 90.0);
                return true;
            case "right":
                yawDegrees = ContinuousAreaConfig.NormalizeYaw(currentYaw + 90.0);
                return true;
            case "here" or "self":
                yawDegrees = null;
                return true;
            default:
                yawDegrees = null;
                return false;
        }
    }

    private static bool HasPointLineOfSight(ISpatialSession? session, SpatialVec3 eye, SpatialVec3 point, bool explicitZ)
    {
        if (session is null)
        {
            return true;
        }

        if (explicitZ && HasLineOfSight(session, eye, point, 0.25, 0.25))
        {
            return true;
        }

        return HasLineOfSight(session, eye, new SpatialVec3(point.X, point.Y, point.Z + 0.35), 0.25, 0.25)
            || HasLineOfSight(session, eye, new SpatialVec3(point.X, point.Y, point.Z + 0.9), 0.25, 0.25);
    }

    private static double DistanceToBounds3D(SpatialVec3 pt, ContinuousSpatialTargeting.TargetBounds b)
    {
        double dx = pt.X < b.Min.X ? b.Min.X - pt.X : pt.X > b.Max.X ? pt.X - b.Max.X : 0.0;
        double dy = pt.Y < b.Min.Y ? b.Min.Y - pt.Y : pt.Y > b.Max.Y ? pt.Y - b.Max.Y : 0.0;
        double dz = pt.Z < b.Min.Z ? b.Min.Z - pt.Z : pt.Z > b.Max.Z ? pt.Z - b.Max.Z : 0.0;
        return Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
    }

    private static double DistanceToBoundsXY(double x, double y, ContinuousSpatialTargeting.TargetBounds b)
    {
        double dx = x < b.Min.X ? b.Min.X - x : x > b.Max.X ? x - b.Max.X : 0.0;
        double dy = y < b.Min.Y ? b.Min.Y - y : y > b.Max.Y ? y - b.Max.Y : 0.0;
        return Math.Sqrt((dx * dx) + (dy * dy));
    }

    internal static string? BearingFrom(double fromX, double fromY, double toX, double toY)
    {
        double dx = toX - fromX;
        double dy = toY - fromY;
        if ((dx * dx) + (dy * dy) <= 0.0025)
        {
            return null;
        }

        double yawDeg = ContinuousAreaConfig.NormalizeYaw(Math.Atan2(dx, -dy) * (180.0 / Math.PI));
        return Facings.Name(ContinuousAreaConfig.NearestFacing(yawDeg));
    }

    internal static string FormatConditions(IEnumerable<ActiveCondition> conditions)
    {
        List<string> items = [];
        foreach (ActiveCondition ac in conditions)
        {
            if (ac.Values.Count > 0)
            {
                string vals = string.Join(", ", ac.Values
                    .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                    .Select(kv => string.Create(CultureInfo.InvariantCulture, $"{kv.Key}={kv.Value}")));
                items.Add($"{ac.Condition.Name} [{ac.Condition.Id}] ({vals})");
            }
            else
            {
                items.Add($"{ac.Condition.Name} [{ac.Condition.Id}]");
            }
        }

        return string.Join(", ", items);
    }

    internal static bool? EffectiveAreaObjectLocked(JsonElement objJson, WorldObjectState? os)
    {
        if (os?.Locked is bool liveLocked)
        {
            return liveLocked;
        }

        if (objJson.ValueKind == JsonValueKind.Object
            && objJson.TryGetProperty("locked", out JsonElement lockedEl)
            && lockedEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return lockedEl.GetBoolean();
        }

        return null;
    }

    internal static bool? EffectiveAreaObjectLit(JsonElement objJson, WorldObjectState? os)
    {
        if (os?.Lit is bool liveLit)
        {
            return liveLit;
        }

        if (objJson.ValueKind == JsonValueKind.Object
            && objJson.TryGetProperty("lit", out JsonElement litEl)
            && litEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return litEl.GetBoolean();
        }

        return null;
    }

    private static string[] ReadContents(JsonElement json)
    {
        if (json.ValueKind != JsonValueKind.Object
            || !json.TryGetProperty("contents", out JsonElement contentsEl)
            || contentsEl.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        List<string> list = [];
        foreach (JsonElement c in contentsEl.EnumerateArray())
        {
            if (c.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(c.GetString()))
            {
                list.Add(c.GetString()!.Trim());
            }
        }

        return list.ToArray();
    }
}
