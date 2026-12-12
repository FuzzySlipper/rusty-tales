using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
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

    public static ScriptRecord TacticalMember { get; } = new(
        "TacticalMember",
        "One member of a tactical body and its current vitality and action status.",
        [
            new("id", ExprType.Text, "Member ID (party member name for the party body, monster member ID otherwise)."),
            new("name", ExprType.Text, "Display name."),
            new("alive", ExprType.Boolean, "True while standing (not defeated/down)."),
            new("busy", ExprType.Boolean, "True while running a timed_action."),
            new("action", ExprType.Text, "Active timed_action qualified ID, or null.", Nullable: true),
            new("phase", ExprType.Text, "Active timed_action phase, or null.", Nullable: true),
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
            new("facing", ExprType.Text, "Current facing (north, east, south, west)."),
            new("distance", ExprType.Number, "Manhattan distance in cells from the party body."),
            new("visible", ExprType.Boolean, "True when unobstructed line of sight exists from the party body."),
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
            "Returns the current tactical area's party pose and active bodies (faction, cell, distance, LOS visibility, standing counts, active actions), or null outside a tactical area.",
            [],
            ScriptField.RecordOf("tactics", TacticalAreaInfo, "Current tactical area state, or null.", nullable: true),
            (context, _) => QueryTactics(CampaignContext.Of(context))));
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

        List<IReadOnlyList<(string Name, ScriptArg Value)>> bodies = [];
        foreach (TacticalBody body in world.Bodies)
        {
            BodyPlacement placement = world.PlacementOf(body);
            int distance = Math.Abs(body.X - partyBody.X) + Math.Abs(body.Y - partyBody.Y);
            bool visible = body == partyBody || world.Sight(partyBody, body).Seen;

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
                    members.Add(
                    [
                        ("id", ScriptArg.Of(member.Name)),
                        ("name", ScriptArg.Of(member.Name)),
                        ("alive", ScriptArg.Of(alive)),
                        ("busy", ScriptArg.Of(running is not null)),
                        ("action", running is not null ? ScriptArg.Of(running.Action) : ScriptArg.Null),
                        ("phase", running is not null ? ScriptArg.Of(running.PhaseName) : ScriptArg.Null),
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
                    members.Add(
                    [
                        ("id", ScriptArg.Of(memberId)),
                        ("name", ScriptArg.Of(member.Name)),
                        ("alive", ScriptArg.Of(alive)),
                        ("busy", ScriptArg.Of(running is not null)),
                        ("action", running is not null ? ScriptArg.Of(running.Action) : ScriptArg.Null),
                        ("phase", running is not null ? ScriptArg.Of(running.PhaseName) : ScriptArg.Null),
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
                ("facing", ScriptArg.Of(Facings.Name(body.Facing))),
                ("distance", ScriptArg.Of(distance)),
                ("visible", ScriptArg.Of(visible)),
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
            ("party_facing", ScriptArg.Of(Facings.Name(partyBody.Facing))),
            ("party_moving", ScriptArg.Of(partyBody.Motion is not null)),
            ("bodies", ScriptArg.Records(bodies)));
    }
}
