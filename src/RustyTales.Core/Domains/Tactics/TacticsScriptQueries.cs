using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains.Tactics;

/// <summary>
/// Read-only script queries (<c>formation()</c> and <c>tactics()</c>) registered
/// by <see cref="TacticsDomain"/> so bounded TypeScript can inspect the party's
/// formation board and live tactical area bodies (cells, factions, distance,
/// line of sight, standing counts and who is in them).
/// </summary>
internal static class TacticsScriptQueries
{
    public static ScriptRecord FormationSlot { get; } = new(
        "FormationSlot",
        "One position on the party's formation board and its current occupant.",
        [
            ScriptField.RecordOf("at", FormationHooks.Point, "Board coordinate [x, y] (x right, y rear; 0,0 centre)."),
            new("label", ExprType.Text, "Optional display label (empty string when unnamed)."),
            new("roles", ExprType.Text, "Named roles carried by this position.", List: true),
            new("fixed", ExprType.Boolean, "True when the occupant cannot be moved by a formation draft."),
            new("vital", ExprType.Boolean, "True when the occupant falling triggers party defeat."),
            new("member", ExprType.Text, "ID of the character holding this position, or null when empty.", Nullable: true),
            new("member_name", ExprType.Text, "Display name of the occupant, or null when empty.", Nullable: true),
            new("alive", ExprType.Boolean, "True when occupied by a standing party member."),
            new("busy", ExprType.Boolean, "True when occupied by a member currently running a timed_action."),
            new("action", ExprType.Text, "Active timed_action qualified ID on the occupant, or null.", Nullable: true),
            new("phase", ExprType.Text, "Active timed_action phase on the occupant, or null.", Nullable: true),
        ]);

    public static ScriptRecord FormationInfo { get; } = new(
        "FormationInfo",
        "The party's committed formation board and whether a re-form is currently in progress.",
        [
            new("id", ExprType.Text, "Formation definition qualified ID (module:id)."),
            new("reforming", ExprType.Boolean, "True while the party is currently executing a formation change."),
            ScriptField.RecordOf("positions", FormationSlot, "Board positions in declaration order.", list: true),
        ]);

    public static ScriptRecord OpenCell { get; } = new(
        "OpenCell",
        "One open, walkable cell in the current area suitable for runtime spawning or placement.",
        [
            new("cell_x", ExprType.Number, "Integer grid column X."),
            new("cell_y", ExprType.Number, "Integer grid row Y."),
            new("x", ExprType.Number, "World X coordinate at cell center (cell_x + 0.5)."),
            new("y", ExprType.Number, "World Y coordinate at cell center (cell_y + 0.5)."),
            new("z", ExprType.Number, "Ground elevation Z at cell center."),
            new("distance", ExprType.Number, "Euclidean distance from the query origin (x, y)."),
        ]);

    public static ScriptRecord TacticalBodyInfo { get; } = new(
        "TacticalBodyInfo",
        "One active body standing in the current tactical area.",
        [
            new("id", ExprType.Text, "Body ID in the area's tactics."),
            new("name", ExprType.Text, "Display name."),
            new("faction", ExprType.Text, "Faction (party, ally, enemy, neutral)."),
            new("party", ExprType.Boolean, "True for the party's own body."),
            ScriptField.RecordOf("at", FormationHooks.Point, "Current grid cell [x, y]."),
            ScriptField.RecordOf("pos", TacticsHooks.Point3D, "Continuous 3D world position { x, y, z }, or null outside continuous areas.", nullable: true),
            new("yaw", ExprType.Number, "Continuous yaw in degrees (0 north, 90 east), or null outside continuous areas.", Nullable: true),
            new("facing", ExprType.Text, "Current facing (north, east, south, west)."),
            new("distance", ExprType.Number, "Distance from the party body (world units in continuous areas, Manhattan cells on a grid)."),
            new("visible", ExprType.Boolean, "True when unobstructed line of sight exists from the party body."),
            new("light_level", ExprType.Number, "Computed illumination level in [0, 1] at this body's position."),
            new("standing", ExprType.Number, "Count of standing (alive) members in this body."),
            new("total", ExprType.Number, "Total member count in this body."),
            new("moving", ExprType.Boolean, "True while the body is mid-step, dodge or turn."),
            new("members", ExprType.Text, "Character IDs of those in this body, in order. character(id) has their tracks, conditions and current action.", List: true),
            new("behavior_state", ExprType.Text, "Current tactical_behavior state name, or null when not running one.", Nullable: true),
            new("target", ExprType.Text, "Current target body ID tracked by this body's behavior, or null.", Nullable: true),
            new("goal", ExprType.Text, "Active scripted movement goal (stand, go, go_and_face, follow, flee, nearest), or null when automatic.", Nullable: true),
            new("crowd_state", ExprType.Text, "Engine crowd locomotion state (stands, walks, waits, no_way, leaps, afloat), or null outside crowd navigation.", Nullable: true),
            new("held_seconds", ExprType.Number, "Seconds other walkers have held up this body in the Engine crowd (0 outside crowd)."),
            new("distance_left", ExprType.Number, "Remaining path distance in metres reported by the Engine crowd (0 outside crowd)."),
            new("sideways", ExprType.Number, "Shoulder-turn squeeze fraction (0..1) in narrow crowd presses (0 outside crowd)."),
        ]);

    public static ScriptRecord TacticalAreaInfo { get; } = new(
        "TacticalAreaInfo",
        "Live snapshot of the current tactical area: party position/facing and all active bodies.",
        [
            new("area", ExprType.Text, "Current area qualified ID (module:id)."),
            new("now_ms", ExprType.Number, "Current game clock time in milliseconds."),
            ScriptField.RecordOf("party_at", FormationHooks.Point, "Party body's current grid cell [x, y]."),
            ScriptField.RecordOf("party_pos", TacticsHooks.Point3D, "Party body's continuous 3D world position { x, y, z }, or null outside continuous areas.", nullable: true),
            new("party_yaw", ExprType.Number, "Party body's continuous yaw in degrees, or null outside continuous areas.", Nullable: true),
            new("party_facing", ExprType.Text, "Party body's current facing (north, east, south, west)."),
            new("party_moving", ExprType.Boolean, "True while the party body is mid-step, dodge or turn."),
            ScriptField.RecordOf("bodies", TacticalBodyInfo, "Active bodies in the area, in ID order.", list: true),
        ]);

    public static void Register(DomainRegistration domain)
    {
        domain.ScriptQuery(new ScriptQuery(
            "formation",
            "Returns the party's formation board (positions, roles, occupants, busy/reforming state), or null when the campaign has no formation.",
            [],
            ScriptField.RecordOf("formation", FormationInfo, "Current party formation, or null.", nullable: true),
            (context, _) => QueryFormation(CampaignContext.Of(context))));

        domain.ScriptQuery(new ScriptQuery(
            "tactics",
            "Returns the current tactical area's party pose and active bodies (faction, cell/pos/yaw, distance, LOS visibility, light_level, standing counts, member character IDs), or null outside a tactical area.",
            [],
            ScriptField.RecordOf("tactics", TacticalAreaInfo, "Current tactical area state, or null.", nullable: true),
            (context, _) => QueryTactics(CampaignContext.Of(context))));

        domain.ScriptQuery(new ScriptQuery(
            "light_at",
            "Returns the computed illumination level in [0, 1] at world/grid position (x, y) in the current area (combining ambient light, the area's lamps that are on, and party torches/lighting spells).",
            [
                ("x", ExprType.Number),
                ("y", ExprType.Number),
            ],
            new ScriptField("light", ExprType.Number, "Illumination level in [0, 1]."),
            (context, args) => ScriptArg.Of((decimal)Math.Round(ComputeLightAt(CampaignContext.Of(context), (double)args[0].Number, (double)args[1].Number), 4))));

        domain.ScriptQuery(new ScriptQuery(
            "find_open_cells",
            "Returns walkable, open cells in the current area whose centers fall within [min_dist, max_dist] of (x, y), sorted deterministically by (distance, cell_y, cell_x). Optionally require out-of-LOS from (x, y) (default false) and exclude cells occupied by standing bodies/actors/blocking objects (default true).",
            [
                ("x", ExprType.Number),
                ("y", ExprType.Number),
                ("min_dist", ExprType.Number),
                ("max_dist", ExprType.Number),
                ("require_out_of_los", ExprType.Boolean),
                ("exclude_occupied", ExprType.Boolean),
            ],
            ScriptField.RecordOf("cells", OpenCell, "Matching open cells, sorted deterministically.", list: true),
            (context, args) => QueryOpenCells(CampaignContext.Of(context), args),
            OptionalCount: 2));

        domain.ScriptQuery(new ScriptQuery(
            "nav_points",
            "Returns the 3D world points [x, y, z] registered under a named navigation point set in the current area (combining runtime set_nav_points overrides and authored/generated tactics.nav_points), or an empty list when absent.",
            [
                ("id", ExprType.Text),
            ],
            ScriptField.RecordOf("points", TacticsHooks.Point3D, "Named navigation points in Tales 3D coordinates.", list: true),
            (context, args) => QueryNavPoints(CampaignContext.Of(context), args[0].Text)));
    }

    private static ScriptArg QueryFormation(CampaignContext campaign)
    {
        if (campaign.State.Find(TacticsFormations.Section) is null
            || PartyFormation.Of(campaign) is not PartyFormation formation)
        {
            return ScriptArg.Null;
        }

        IReadOnlyDictionary<string, string> committed = formation.Committed();
        Dictionary<string, string> holderByPosition = new(StringComparer.Ordinal);
        foreach ((string memberId, string posKey) in committed)
        {
            holderByPosition[posKey] = memberId;
        }

        TacticalBody? partyBody = RpgScriptReads.FindPartyBody(campaign);
        List<IReadOnlyList<(string Name, ScriptArg Value)>> positions = [];
        foreach (FormationPosition pos in formation.Shape.Positions)
        {
            string? memberId = holderByPosition.GetValueOrDefault(pos.Key);
            Character? member = memberId is not null
                ? campaign.Campaign.Characters.AllCharacters.Find(memberId)
                : null;
            bool alive = member is not null && !RpgScriptReads.IsMemberDown(campaign, member);
            RunningAction? running = memberId is not null && partyBody is not null && partyBody.Actors.TryGetValue(memberId, out ActorState? actorState)
                ? actorState.Action
                : null;

            positions.Add(
            [
                ("at", FormationHooks.Arg(new BoardPoint(pos.X, pos.Y))),
                ("label", ScriptArg.Of(pos.Label ?? "")),
                ("roles", ScriptArg.List(pos.Roles)),
                ("fixed", ScriptArg.Of(pos.Fixed)),
                ("vital", ScriptArg.Of(pos.Vital)),
                ("member", memberId is not null ? ScriptArg.Of(memberId) : ScriptArg.Null),
                ("member_name", member is not null ? ScriptArg.Of(member.Name) : ScriptArg.Null),
                ("alive", ScriptArg.Of(alive)),
                ("busy", ScriptArg.Of(running is not null)),
                ("action", running is not null ? ScriptArg.Of(running.Action) : ScriptArg.Null),
                ("phase", running is not null ? ScriptArg.Of(running.PhaseName) : ScriptArg.Null),
            ]);
        }

        return ScriptArg.Record(
            ("id", ScriptArg.Of(formation.Shape.Id)),
            ("reforming", ScriptArg.Of(formation.State.Change is not null)),
            ("positions", ScriptArg.Records(positions)));
    }

    private static ScriptArg QueryTactics(CampaignContext campaign)
    {
        if (campaign.State.Find(TacticsDomain.Section) is not TacticsState tactics
            || TacticalWorld.OpenReadOnly(campaign, tactics.Now(campaign.Campaign.Clock)) is not TacticalWorld world)
        {
            return ScriptArg.Null;
        }

        TacticalBody? partyBody = world.Setup.Party is BodyPlacement partyPlacement
            ? world.Body(partyPlacement.Id)
            : null;
        if (partyBody is null)
        {
            return ScriptArg.Null;
        }

        bool continuous = world.IsContinuous;
        SpatialVec3 partyPos = world.WorldPosOf(partyBody);
        double partyYaw = world.YawOf(partyBody);

        // Compute area lighting and active lamps once for the whole snapshot instead of once per body (#12774).
        Definition area = campaign.Campaign.Area;
        AreaLighting areaLighting = campaign.Runner.Lighting.EvaluateLighting(area);
        double ambientLevel = Math.Clamp((double)areaLighting.Ambient, 0.0, 1.0);
        bool hasTorch = areaLighting.HasTorch || campaign.Runner.PartyStatus.HasPartyTag("torch");
        double torchX = continuous ? partyPos.X : campaign.Campaign.X + 0.5;
        double torchY = continuous ? partyPos.Y : campaign.Campaign.Y + 0.5;
        double torchRadius = areaLighting.EffectiveRadius > 0 ? areaLighting.EffectiveRadius : 8.0;
        List<AreaLightSnapshot> activeLights = [];
        foreach (AreaLightSnapshot light in PlaceMeshDomain.InspectLights(campaign.Runner, area))
        {
            if (light.On)
            {
                activeLights.Add(light);
            }
        }

        CharacterCollection allCharacters = campaign.Campaign.Characters.AllCharacters;
        List<IReadOnlyList<(string Name, ScriptArg Value)>> bodies = [];
        foreach (TacticalBody body in world.Bodies)
        {
            BodyPlacement placement = world.PlacementOf(body);
            SpatialVec3 bodyPos = world.WorldPosOf(body);
            double bodyYaw = world.YawOf(body);
            decimal distance = continuous
                ? (decimal)Math.Round(Math.Sqrt(
                    ((bodyPos.X - partyPos.X) * (bodyPos.X - partyPos.X))
                    + ((bodyPos.Y - partyPos.Y) * (bodyPos.Y - partyPos.Y))
                    + ((bodyPos.Z - partyPos.Z) * (bodyPos.Z - partyPos.Z))), 3)
                : Math.Abs(body.X - partyBody.X) + Math.Abs(body.Y - partyBody.Y);
            bool visible = body == partyBody || world.CanSeePartyTargetCached(partyBody, body);
            double lightLevel = ComputeLightAtPrepared(
                campaign,
                area,
                ambientLevel,
                hasTorch,
                torchX,
                torchY,
                torchRadius,
                activeLights,
                continuous ? bodyPos.X : body.X + 0.5,
                continuous ? bodyPos.Y : body.Y + 0.5);

            int standingCount = 0;
            int totalCount = 0;
            List<string> memberIds;
            if (placement.Party)
            {
                IReadOnlyList<Character> partyMembers = campaign.Campaign.Party;
                totalCount = partyMembers.Count;
                memberIds = new List<string>(totalCount);
                for (int i = 0; i < totalCount; i++)
                {
                    Character member = partyMembers[i];
                    memberIds.Add(member.Id);
                    if (!RpgScriptReads.IsMemberDown(campaign, member))
                    {
                        standingCount++;
                    }
                }
            }
            else
            {
                memberIds = new List<string>(body.Members.Count);
                foreach (string memberId in body.Members.Values)
                {
                    if (allCharacters.Find(memberId) is Character member)
                    {
                        totalCount++;
                        memberIds.Add(member.Id);
                        if (!RpgScriptReads.IsMemberDown(campaign, member))
                        {
                            standingCount++;
                        }
                    }
                }
            }

            string? crowdStateName = body.LastCrowdState switch
            {
                SpatialCrowdState.Stands => "stands",
                SpatialCrowdState.Walks => "walks",
                SpatialCrowdState.Waits => "waits",
                SpatialCrowdState.NoWay => "no_way",
                SpatialCrowdState.Leaps => "leaps",
                SpatialCrowdState.Afloat => "afloat",
                _ => null,
            };

            bodies.Add(
            [
                ("id", ScriptArg.Of(body.Id)),
                ("name", ScriptArg.Of(placement.Name)),
                ("faction", ScriptArg.Of(placement.Faction)),
                ("party", ScriptArg.Of(placement.Party)),
                ("at", FormationHooks.Arg(new BoardPoint(body.X, body.Y))),
                ("pos", continuous ? Point3DArg(bodyPos) : ScriptArg.Null),
                ("yaw", continuous ? ScriptArg.Of((decimal)Math.Round(bodyYaw, 2)) : ScriptArg.Null),
                ("facing", ScriptArg.Of(Facings.Name(body.Facing))),
                ("distance", ScriptArg.Of(distance)),
                ("visible", ScriptArg.Of(visible)),
                ("light_level", ScriptArg.Of((decimal)Math.Round(lightLevel, 4))),
                ("standing", ScriptArg.Of(standingCount)),
                ("total", ScriptArg.Of(totalCount)),
                ("moving", ScriptArg.Of(body.Motion is not null || body.LastCrowdState == SpatialCrowdState.Walks)),
                ("members", ScriptArg.List(memberIds)),
                ("behavior_state", body.Mind?.State is string bState ? ScriptArg.Of(bState) : ScriptArg.Null),
                ("target", body.Mind?.Target is string bTarget ? ScriptArg.Of(bTarget) : ScriptArg.Null),
                ("goal", body.ScriptGoal?.Kind is string gKind ? ScriptArg.Of(gKind) : ScriptArg.Null),
                ("crowd_state", crowdStateName is not null ? ScriptArg.Of(crowdStateName) : ScriptArg.Null),
                ("held_seconds", ScriptArg.Of((decimal)Math.Round(body.LastCrowdHeldSeconds, 3))),
                ("distance_left", ScriptArg.Of((decimal)Math.Round(body.LastCrowdDistanceLeft, 3))),
                ("sideways", ScriptArg.Of((decimal)Math.Round(body.LastCrowdSideways, 3))),
            ]);
        }

        return ScriptArg.Record(
            ("area", ScriptArg.Of(campaign.Campaign.Area.QualifiedId)),
            ("now_ms", ScriptArg.Of(world.NowMs)),
            ("party_at", FormationHooks.Arg(new BoardPoint(partyBody.X, partyBody.Y))),
            ("party_pos", continuous ? Point3DArg(partyPos) : ScriptArg.Null),
            ("party_yaw", continuous ? ScriptArg.Of((decimal)Math.Round(partyYaw, 2)) : ScriptArg.Null),
            ("party_facing", ScriptArg.Of(Facings.Name(partyBody.Facing))),
            ("party_moving", ScriptArg.Of(partyBody.Motion is not null)),
            ("bodies", ScriptArg.Records(bodies)));
    }

    private static ScriptArg Point3DArg(SpatialVec3 p) => TacticsHooks.Point3DArg(p.X, p.Y, p.Z);

    private static ScriptArg QueryNavPoints(CampaignContext campaign, string setId)
    {
        if (string.IsNullOrWhiteSpace(setId))
        {
            return ScriptArg.Records([]);
        }

        string areaId = campaign.Campaign.Area.QualifiedId;
        IReadOnlyList<SpatialVec3>? pts = null;
        if (TacticsDomain.Find(campaign.State) is TacticsState tactics
            && tactics.NavPoints.TryGetValue(areaId, out SortedDictionary<string, List<SpatialVec3>>? runtimeSets)
            && runtimeSets.TryGetValue(setId, out List<SpatialVec3>? runtimePts))
        {
            pts = runtimePts;
        }
        else if (TacticsArea.Find(campaign.Definitions, areaId) is TacticsArea setup
            && setup.NavPoints.TryGetValue(setId, out IReadOnlyList<SpatialVec3>? authoredPts))
        {
            pts = authoredPts;
        }

        if (pts is null || pts.Count == 0)
        {
            return ScriptArg.Records([]);
        }

        List<IReadOnlyList<(string Name, ScriptArg Value)>> records = new(pts.Count);
        foreach (SpatialVec3 pt in pts)
        {
            records.Add(
            [
                ("x", ScriptArg.Of((decimal)Math.Round(pt.X, 4))),
                ("y", ScriptArg.Of((decimal)Math.Round(pt.Y, 4))),
                ("z", ScriptArg.Of((decimal)Math.Round(pt.Z, 4))),
            ]);
        }

        return ScriptArg.Records(records);
    }

    private static ScriptArg QueryOpenCells(CampaignContext campaign, IReadOnlyList<Value> args)
    {
        double originX = (double)args[0].Number;
        double originY = (double)args[1].Number;
        double minDist = Math.Max(0.0, (double)args[2].Number);
        double maxDist = Math.Max(minDist, (double)args[3].Number);
        bool requireOutOfLos = args.Count >= 5 && args[4].Boolean;
        bool excludeOccupied = args.Count < 6 || args[5].Boolean;

        Definition area = campaign.Campaign.Area;
        AreaMap map = campaign.Runner.Grid.Map(area);
        ResolvedTilemap? tilemap = campaign.Rules.AreaTilemaps.GetValueOrDefault(area);
        AreaVoxels? voxels = null;
        if (area.Json.TryGetProperty("voxels", out _) && VoxelAreaResolver.SurfaceSetOf(campaign.Rules, area) is not null)
        {
            voxels = AreaVoxels.Read(campaign.Rules, area, map.Width, map.Height);
        }

        HashSet<(int X, int Y)> occupied = [];
        List<(double X, double Y)> occupiedWorld = [];
        if (excludeOccupied)
        {
            occupied.Add((campaign.Campaign.X, campaign.Campaign.Y));
            if (campaign.State.Find(TacticsDomain.Section) is TacticsState tactics
                && TacticalWorld.OpenReadOnly(campaign, tactics.Now(campaign.Campaign.Clock)) is TacticalWorld world)
            {
                foreach (TacticalBody body in world.Bodies)
                {
                    occupied.Add((body.X, body.Y));
                    SpatialVec3 bp = world.WorldPosOf(body);
                    occupiedWorld.Add((bp.X, bp.Y));
                }
            }

            foreach (ActiveActor actor in campaign.Runner.Actors.InArea(area))
            {
                if (!actor.Passable)
                {
                    occupied.Add((actor.X, actor.Y));
                }
            }

            foreach (BoardObject obj in campaign.Runner.Board.AllInArea(area))
            {
                if (obj.Blocking)
                {
                    for (int oy = 0; oy < obj.Height; oy++)
                    {
                        for (int ox = 0; ox < obj.Width; ox++)
                        {
                            occupied.Add((obj.X + ox, obj.Y + oy));
                        }
                    }
                }
            }
        }

        int minCx = Math.Max(0, (int)Math.Floor(originX - maxDist) - 1);
        int maxCx = Math.Min(map.Width - 1, (int)Math.Ceiling(originX + maxDist) + 1);
        int minCy = Math.Max(0, (int)Math.Floor(originY - maxDist) - 1);
        int maxCy = Math.Min(map.Height - 1, (int)Math.Ceiling(originY + maxDist) + 1);

        double originGround = campaign.Runner.Grid.GroundAt(
            area,
            Math.Clamp((int)Math.Floor(originX), 0, Math.Max(0, map.Width - 1)),
            Math.Clamp((int)Math.Floor(originY), 0, Math.Max(0, map.Height - 1)));
        WorldPoint fromPoint = new(area.QualifiedId, originX, originY, originGround + 0.65);

        List<(double Dist, int X, int Y, double Ground)> matches = [];
        for (int cy = minCy; cy <= maxCy; cy++)
        {
            for (int cx = minCx; cx <= maxCx; cx++)
            {
                double wx = cx + 0.5;
                double wy = cy + 0.5;
                double dist = Math.Sqrt(((wx - originX) * (wx - originX)) + ((wy - originY) * (wy - originY)));
                if (dist < minDist || dist > maxDist)
                {
                    continue;
                }

                if (voxels is not null && voxels.At(cx, cy).Shape == VoxelShape.Solid)
                {
                    continue;
                }

                if (tilemap is not null)
                {
                    if (!campaign.Runner.Grid.IsTilemapCellPassable(area, tilemap, cx, cy, out _))
                    {
                        continue;
                    }
                }
                else
                {
                    // On an edge-wall map, solid/walled-off cells have all 4 edges walled (unless it's the party's own cell).
                    bool hasOpenEdge = false;
                    foreach (Facing f in Enum.GetValues<Facing>())
                    {
                        if (AreaMap.EffectiveEdge(campaign.Runner.Grid.EdgeFor(map, cx, cy, f), f) != Edge.Wall)
                        {
                            hasOpenEdge = true;
                            break;
                        }
                    }

                    if (!hasOpenEdge && !(cx == campaign.Campaign.X && cy == campaign.Campaign.Y))
                    {
                        continue;
                    }
                }

                if (excludeOccupied)
                {
                    if (occupied.Contains((cx, cy)))
                    {
                        continue;
                    }

                    bool nearBody = false;
                    foreach ((double bx, double by) in occupiedWorld)
                    {
                        double dx = wx - bx;
                        double dy = wy - by;
                        if ((dx * dx) + (dy * dy) < 0.25)
                        {
                            nearBody = true;
                            break;
                        }
                    }

                    if (nearBody)
                    {
                        continue;
                    }
                }

                double ground = voxels is not null
                    ? voxels.GroundAt((float)wx, (float)wy)
                    : campaign.Runner.Grid.GroundAt(area, cx, cy);

                if (requireOutOfLos)
                {
                    WorldPoint toPoint = new(area.QualifiedId, wx, wy, ground + 0.65);
                    if (campaign.Runner.World.InSight(fromPoint, toPoint))
                    {
                        continue;
                    }
                }

                matches.Add((dist, cx, cy, ground));
            }
        }

        matches.Sort((a, b) =>
        {
            int cmp = a.Dist.CompareTo(b.Dist);
            if (cmp != 0)
            {
                return cmp;
            }

            cmp = a.Y.CompareTo(b.Y);
            return cmp != 0 ? cmp : a.X.CompareTo(b.X);
        });

        List<IReadOnlyList<(string Name, ScriptArg Value)>> records = new(matches.Count);
        foreach ((double dist, int cx, int cy, double ground) in matches)
        {
            records.Add(
            [
                ("cell_x", ScriptArg.Of(cx)),
                ("cell_y", ScriptArg.Of(cy)),
                ("x", ScriptArg.Of((decimal)(cx + 0.5))),
                ("y", ScriptArg.Of((decimal)(cy + 0.5))),
                ("z", ScriptArg.Of((decimal)Math.Round(ground, 4))),
                ("distance", ScriptArg.Of((decimal)Math.Round(dist, 3))),
            ]);
        }

        return ScriptArg.Records(records);
    }

    internal static double ComputeLightAt(CampaignContext campaign, double x, double y)
    {
        Definition area = campaign.Campaign.Area;
        AreaLighting areaLighting = campaign.Runner.Lighting.EvaluateLighting(area);
        double ambientLevel = Math.Clamp((double)areaLighting.Ambient, 0.0, 1.0);
        bool hasTorch = areaLighting.HasTorch || campaign.Runner.PartyStatus.HasPartyTag("torch");
        double torchX = ContinuousWorldDomain.ActivePose(campaign.Campaign) is WorldPose pose ? pose.Point.X : campaign.Campaign.X + 0.5;
        double torchY = ContinuousWorldDomain.ActivePose(campaign.Campaign) is WorldPose pose2 ? pose2.Point.Y : campaign.Campaign.Y + 0.5;
        double torchRadius = areaLighting.EffectiveRadius > 0 ? areaLighting.EffectiveRadius : 8.0;
        List<AreaLightSnapshot> activeLights = [];
        foreach (AreaLightSnapshot light in PlaceMeshDomain.InspectLights(campaign.Runner, area))
        {
            if (light.On)
            {
                activeLights.Add(light);
            }
        }

        return ComputeLightAtPrepared(campaign, area, ambientLevel, hasTorch, torchX, torchY, torchRadius, activeLights, x, y);
    }

    private static double ComputeLightAtPrepared(
        CampaignContext campaign,
        Definition area,
        double ambientLevel,
        bool hasTorch,
        double torchX,
        double torchY,
        double torchRadius,
        List<AreaLightSnapshot> activeLights,
        double x,
        double y)
    {
        double level = ambientLevel;

        // Party torch/lantern radius contribution when any member carries an item/condition tagged "light" or "torch".
        if (hasTorch)
        {
            double dx = x - torchX;
            double dy = y - torchY;
            double dist = Math.Sqrt((dx * dx) + (dy * dy));
            if (dist < torchRadius)
            {
                level += (1.0 - (dist / torchRadius)) * 0.7;
            }
        }

        // The area's lamps that are on, wherever they come from (weaker with distance; of a spot, what falls on the ground there).
        for (int i = 0; i < activeLights.Count; i++)
        {
            AreaLightSnapshot light = activeLights[i];
            double range = Math.Max(0.5, light.Range);
            double dx = x - light.X;
            double dy = y - light.Y;
            double distSq = (dx * dx) + (dy * dy);
            if (distSq < range * range)
            {
                double dist = Math.Sqrt(distSq);
                double atten = 1.0 - (dist / range);
                level += atten * atten * Math.Clamp(light.Intensity * 0.45, 0.1, 1.0) * ShareOnGround(campaign, area, light, x, y);
            }
        }

        return Math.Clamp(level, 0.0, 1.0);
    }

    /// <summary>
    /// How much of <paramref name="light"/>'s light goes toward the ground at (<paramref name="x"/>, <paramref name="y"/>).
    /// Indoors in place_mesh geometry the ground found is the roof over the light, and says nothing of the floor: there a
    /// spot counts as a point light.
    /// </summary>
    private static double ShareOnGround(CampaignContext campaign, Definition area, AreaLightSnapshot light, double x, double y)
    {
        if (!light.Beam.IsSpot)
        {
            return 1.0;
        }

        double ground = campaign.Runner.World.Ground(new WorldPoint(area.QualifiedId, x, y));
        return ground < light.Z ? light.Beam.ShareToward(x - light.X, y - light.Y, ground - light.Z) : 1.0;
    }
}
