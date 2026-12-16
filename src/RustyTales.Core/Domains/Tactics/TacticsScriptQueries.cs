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
/// line of sight, standing counts, and active timed actions).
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
            new("member", ExprType.Text, "Name of the party member holding this position, or null when empty.", Nullable: true),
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

    public static ScriptRecord Point3D { get; } = new(
        "Point3D",
        "Continuous 3D world position [x, y, z] in Tales coordinates (X east, Y south, Z up).",
        [
            new("x", ExprType.Number, "World X coordinate (east)."),
            new("y", ExprType.Number, "World Y coordinate (south)."),
            new("z", ExprType.Number, "World Z coordinate (elevation)."),
        ]);

    public static ScriptRecord TacticalTrack { get; } = new(
        "TacticalTrack",
        "One vitality/resource track value on a tactical body member.",
        [
            new("id", ExprType.Text, "Track definition ID."),
            new("name", ExprType.Text, "Track display name."),
            new("current", ExprType.Number, "Current track value."),
            new("max", ExprType.Number, "Maximum track value."),
        ]);

    public static ScriptRecord TacticalMember { get; } = new(
        "TacticalMember",
        "One member of a tactical body and its current vitality, tracks, conditions, and action status.",
        [
            new("id", ExprType.Text, "Member ID (party member name for the party body, monster member ID otherwise)."),
            new("name", ExprType.Text, "Display name."),
            new("alive", ExprType.Boolean, "True while standing (not defeated/down)."),
            new("busy", ExprType.Boolean, "True while running a timed_action."),
            new("action", ExprType.Text, "Active timed_action qualified ID, or null.", Nullable: true),
            new("phase", ExprType.Text, "Active timed_action phase, or null.", Nullable: true),
            ScriptField.RecordOf("tracks", TacticalTrack, "Current/max vitality and resource tracks.", list: true),
            new("conditions", ExprType.Text, "Active condition IDs on this member.", List: true),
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
            ScriptField.RecordOf("pos", Point3D, "Continuous 3D world position { x, y, z }, or null outside continuous areas.", nullable: true),
            new("yaw", ExprType.Number, "Continuous yaw in degrees (0 north, 90 east), or null outside continuous areas.", Nullable: true),
            new("facing", ExprType.Text, "Current facing (north, east, south, west)."),
            new("distance", ExprType.Number, "Distance from the party body (world units in continuous areas, Manhattan cells on a grid)."),
            new("visible", ExprType.Boolean, "True when unobstructed line of sight exists from the party body."),
            new("light_level", ExprType.Number, "Computed illumination level in [0, 1] at this body's position."),
            new("standing", ExprType.Number, "Count of standing (alive) members in this body."),
            new("total", ExprType.Number, "Total member count in this body."),
            new("moving", ExprType.Boolean, "True while the body is mid-step, dodge or turn."),
            ScriptField.RecordOf("members", TacticalMember, "Members of this body.", list: true),
        ]);

    public static ScriptRecord TacticalAreaInfo { get; } = new(
        "TacticalAreaInfo",
        "Live snapshot of the current tactical area: party position/facing and all active bodies.",
        [
            new("area", ExprType.Text, "Current area qualified ID (module:id)."),
            new("now_ms", ExprType.Number, "Current game clock time in milliseconds."),
            ScriptField.RecordOf("party_at", FormationHooks.Point, "Party body's current grid cell [x, y]."),
            ScriptField.RecordOf("party_pos", Point3D, "Party body's continuous 3D world position { x, y, z }, or null outside continuous areas.", nullable: true),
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
            "Returns the current tactical area's party pose and active bodies (faction, cell/pos/yaw, distance, LOS visibility, light_level, standing counts, member tracks/conditions, active actions), or null outside a tactical area.",
            [],
            ScriptField.RecordOf("tactics", TacticalAreaInfo, "Current tactical area state, or null.", nullable: true),
            (context, _) => QueryTactics(CampaignContext.Of(context))));

        domain.ScriptQuery(new ScriptQuery(
            "light_at",
            "Returns the computed illumination level in [0, 1] at world/grid position (x, y) in the current area (combining ambient light, active place_mesh lights, and party torches/lighting spells).",
            [
                ("x", ExprType.Number),
                ("y", ExprType.Number),
            ],
            new ScriptField("light", ExprType.Number, "Illumination level in [0, 1]."),
            (context, args) => ScriptArg.Of((decimal)Math.Round(ComputeLightAt(CampaignContext.Of(context), (double)args[0].Number, (double)args[1].Number), 4))));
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
        foreach ((string memberName, string posKey) in committed)
        {
            holderByPosition[posKey] = memberName;
        }

        TacticalBody? partyBody = RpgScriptReads.FindPartyBody(campaign);
        List<IReadOnlyList<(string Name, ScriptArg Value)>> positions = [];
        foreach (FormationPosition pos in formation.Shape.Positions)
        {
            string? memberName = holderByPosition.GetValueOrDefault(pos.Key);
            Character? member = memberName is not null
                ? campaign.Campaign.Party.FirstOrDefault(m => m.Name == memberName)
                : null;
            bool alive = member is not null && !RpgScriptReads.IsMemberDown(campaign, member);
            RunningAction? running = memberName is not null && partyBody is not null && partyBody.Actors.TryGetValue(memberName, out ActorState? actorState)
                ? actorState.Action
                : null;

            positions.Add(
            [
                ("at", FormationHooks.Arg(new BoardPoint(pos.X, pos.Y))),
                ("label", ScriptArg.Of(pos.Label ?? "")),
                ("roles", ScriptArg.List(pos.Roles)),
                ("fixed", ScriptArg.Of(pos.Fixed)),
                ("vital", ScriptArg.Of(pos.Vital)),
                ("member", memberName is not null ? ScriptArg.Of(memberName) : ScriptArg.Null),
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
        Evaluator evaluator = new(campaign.Rules, null);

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
            bool visible = body == partyBody || world.Sight(partyBody, body).Seen;
            double lightLevel = ComputeLightAt(campaign, continuous ? bodyPos.X : body.X + 0.5, continuous ? bodyPos.Y : body.Y + 0.5);

            List<IReadOnlyList<(string Name, ScriptArg Value)>> members = [];
            int standing = 0;
            if (placement.Party)
            {
                foreach (Character member in campaign.Campaign.Party)
                {
                    bool alive = !RpgScriptReads.IsMemberDown(campaign, member);
                    if (alive)
                    {
                        standing++;
                    }

                    RunningAction? running = body.Actors.TryGetValue(member.Name, out ActorState? actorState)
                        ? actorState.Action
                        : null;
                    Creature creature = member.ToCreature();
                    List<IReadOnlyList<(string Name, ScriptArg Value)>> tracks = ReadTracks(campaign.Rules, evaluator, creature);
                    List<string> conditions = member.Conditions.Select(c => c.Id).ToList();
                    members.Add(
                    [
                        ("id", ScriptArg.Of(member.Name)),
                        ("name", ScriptArg.Of(member.Name)),
                        ("alive", ScriptArg.Of(alive)),
                        ("busy", ScriptArg.Of(running is not null)),
                        ("action", running is not null ? ScriptArg.Of(running.Action) : ScriptArg.Null),
                        ("phase", running is not null ? ScriptArg.Of(running.PhaseName) : ScriptArg.Null),
                        ("tracks", ScriptArg.Records(tracks)),
                        ("conditions", ScriptArg.List(conditions)),
                    ]);
                }
            }
            else
            {
                foreach ((string memberId, BodyMember member) in body.Members)
                {
                    bool alive = !member.Defeated;
                    if (alive)
                    {
                        standing++;
                    }

                    RunningAction? running = body.Actors.TryGetValue(memberId, out ActorState? actorState)
                        ? actorState.Action
                        : null;
                    MemberPlacement? mp = placement.Members.FirstOrDefault(m => m.Id == memberId);
                    List<IReadOnlyList<(string Name, ScriptArg Value)>> tracks = ReadBodyMemberTracks(campaign.Rules, evaluator, member, mp);
                    List<string> conditions = member.State.Conditions.Select(c => c.Id).ToList();
                    members.Add(
                    [
                        ("id", ScriptArg.Of(memberId)),
                        ("name", ScriptArg.Of(member.Name)),
                        ("alive", ScriptArg.Of(alive)),
                        ("busy", ScriptArg.Of(running is not null)),
                        ("action", running is not null ? ScriptArg.Of(running.Action) : ScriptArg.Null),
                        ("phase", running is not null ? ScriptArg.Of(running.PhaseName) : ScriptArg.Null),
                        ("tracks", ScriptArg.Records(tracks)),
                        ("conditions", ScriptArg.List(conditions)),
                    ]);
                }
            }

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
                ("standing", ScriptArg.Of(standing)),
                ("total", ScriptArg.Of(members.Count)),
                ("moving", ScriptArg.Of(body.Motion is not null)),
                ("members", ScriptArg.Records(members)),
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

    private static ScriptArg Point3DArg(SpatialVec3 p) => ScriptArg.Record(
        ("x", ScriptArg.Of((decimal)Math.Round(p.X, 4))),
        ("y", ScriptArg.Of((decimal)Math.Round(p.Y, 4))),
        ("z", ScriptArg.Of((decimal)Math.Round(p.Z, 4))));

    private static List<IReadOnlyList<(string Name, ScriptArg Value)>> ReadTracks(RuleSet rules, Evaluator evaluator, Creature creature)
    {
        List<IReadOnlyList<(string Name, ScriptArg Value)>> list = [];
        foreach (Definition track in rules.Tracks.Values)
        {
            TrackValue tv = creature.Track(track.Id);
            decimal max = tv.Max ?? evaluator.KnownTrackMax(creature, track) ?? 0m;
            decimal current = tv.Current ?? max;
            list.Add(
            [
                ("id", ScriptArg.Of(track.Id)),
                ("name", ScriptArg.Of(track.Name)),
                ("current", ScriptArg.Of(current)),
                ("max", ScriptArg.Of(max)),
            ]);
        }

        return list;
    }

    private static List<IReadOnlyList<(string Name, ScriptArg Value)>> ReadBodyMemberTracks(
        RuleSet rules,
        Evaluator evaluator,
        BodyMember member,
        MemberPlacement? placement)
    {
        Creature? creature = null;
        if (placement is not null)
        {
            creature = new Creature(member.Name, member.State);
            creature.Become(rules, (Definition)placement.Monster);
        }

        List<IReadOnlyList<(string Name, ScriptArg Value)>> list = [];
        foreach (Definition track in rules.Tracks.Values)
        {
            if (member.State.Tracks.TryGetValue(track.Id, out TrackValue? tv))
            {
                decimal max = tv.Max ?? (creature is not null ? evaluator.KnownTrackMax(creature, track) ?? 0m : 0m);
                decimal current = tv.Current ?? max;
                list.Add(
                [
                    ("id", ScriptArg.Of(track.Id)),
                    ("name", ScriptArg.Of(track.Name)),
                    ("current", ScriptArg.Of(current)),
                    ("max", ScriptArg.Of(max)),
                ]);
            }
            else if (creature is not null && evaluator.KnownTrackMax(creature, track) is decimal knownMax)
            {
                list.Add(
                [
                    ("id", ScriptArg.Of(track.Id)),
                    ("name", ScriptArg.Of(track.Name)),
                    ("current", ScriptArg.Of(knownMax)),
                    ("max", ScriptArg.Of(knownMax)),
                ]);
            }
        }

        return list;
    }

    internal static double ComputeLightAt(CampaignContext campaign, double x, double y)
    {
        Definition area = campaign.Campaign.Area;
        AreaLighting areaLighting = campaign.Runner.Lighting.EvaluateLighting(area);
        double level = Math.Clamp((double)areaLighting.Ambient, 0.0, 1.0);

        // Party torch/lantern radius contribution when any member carries an item/condition tagged "light" or "torch".
        if (areaLighting.HasTorch || campaign.Runner.PartyStatus.HasPartyTag("torch"))
        {
            double px = ContinuousWorldDomain.ActivePose(campaign.Campaign) is WorldPose pose ? pose.Point.X : campaign.Campaign.X + 0.5;
            double py = ContinuousWorldDomain.ActivePose(campaign.Campaign) is WorldPose pose2 ? pose2.Point.Y : campaign.Campaign.Y + 0.5;
            double dist = Math.Sqrt(((x - px) * (x - px)) + ((y - py) * (y - py)));
            double torchRadius = areaLighting.EffectiveRadius > 0 ? areaLighting.EffectiveRadius : 8.0;
            if (dist < torchRadius)
            {
                level += (1.0 - (dist / torchRadius)) * 0.7;
            }
        }

        // Active stationary place_mesh.lights (distance-attenuated).
        if (PlaceMeshDomain.Find(campaign.State) is PlaceMeshState pmState && CompiledPlaceMesh.HasPlaceMesh(area))
        {
            CompiledPlaceMesh mesh = PlaceMeshDomain.MeshOf(campaign.Runner, area);
            pmState.Areas.TryGetValue(area.QualifiedId, out PlaceMeshAreaState? areaState);
            foreach (PlaceLightDef light in mesh.Lights)
            {
                bool on = areaState is not null && areaState.Lights.TryGetValue(light.Id, out bool liveOn)
                    ? liveOn
                    : light.StartsOn;
                if (!on) continue;
                if (light.WhenPath is not null && !campaign.Runner.IsTrue(area, light.WhenPath)) continue;

                double range = Math.Max(0.5, light.Range);
                double dx = x - light.PositionTales.X;
                double dy = y - light.PositionTales.Y;
                double dist = Math.Sqrt((dx * dx) + (dy * dy));
                if (dist < range)
                {
                    double atten = 1.0 - (dist / range);
                    level += atten * atten * Math.Clamp(light.Intensity * 0.45, 0.1, 1.0);
                }
            }
        }

        return Math.Clamp(level, 0.0, 1.0);
    }
}
