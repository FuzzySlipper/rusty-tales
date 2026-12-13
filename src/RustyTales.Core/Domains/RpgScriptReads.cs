using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Combat;
using RustyTales.Core.Definitions;
using RustyTales.Core.Domains.Tactics;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>
/// Built-in read-only script roots (<c>vars.*</c>, <c>area_vars.*</c>,
/// <c>campaign.*</c>) and structured queries (<c>party()</c>) registered by
/// <see cref="RpgScriptsDomain"/> so bounded TypeScript can inspect live
/// variables, active party members, tracks, conditions, equipped item tags
/// and <c>item_state</c> values, and formation/action status deterministically.
/// </summary>
internal static class RpgScriptReads
{
    public static ScriptRecord MemberTrack { get; } = new(
        "MemberTrack",
        "One track of a party member: its ID, current value and maximum.",
        [
            new("id", ExprType.Text, "Track ID (local ID, such as hit_points)."),
            new("current", ExprType.Number, "Current value."),
            new("max", ExprType.Number, "Maximum value."),
        ]);

    public static ScriptRecord ItemStateEntry { get; } = new(
        "ItemStateEntry",
        "One per-copy item_state value carried on an equipped item.",
        [
            new("key", ExprType.Text, "The state key (such as loaded, identified, cursed, charges)."),
            new("type", ExprType.Text, "Value type: \"boolean\", \"number\" or \"text\"."),
            new("flag", ExprType.Boolean, "Boolean value (false when type is not boolean)."),
            new("number", ExprType.Number, "Numeric value (0 when type is not number)."),
            new("text", ExprType.Text, "Text representation of the value."),
        ]);

    public static ScriptRecord EquippedItem { get; } = new(
        "EquippedItem",
        "One item equipped by a party member, with its tags and per-copy item_state values.",
        [
            new("id", ExprType.Text, "Item qualified ID (module:id)."),
            new("name", ExprType.Text, "Item display name."),
            new("tags", ExprType.Text, "Tags declared on the item.", List: true),
            ScriptField.RecordOf("states", ItemStateEntry, "Per-copy item_state entries carried by this copy.", list: true),
        ]);

    public static ScriptRecord PartyMember { get; } = new(
        "PartyMember",
        "One active party member's live state: vitality, active timed action, formation slot, tracks, conditions and equipped items.",
        [
            new("name", ExprType.Text, "The member's name."),
            new("alive", ExprType.Boolean, "True while the member is standing (not defeated/down)."),
            new("down", ExprType.Boolean, "True when the member is defeated/down."),
            new("busy", ExprType.Boolean, "True while the member is running a timed_action in a tactical area."),
            new("action", ExprType.Text, "Qualified ID of the active timed_action, or null.", Nullable: true),
            new("phase", ExprType.Text, "Active timed_action phase (windup, commit, effect, recovery), or null.", Nullable: true),
            new("reforming", ExprType.Boolean, "True while the party is currently reforming its formation."),
            ScriptField.RecordOf("formation_at", FormationHooks.Point, "Committed formation board coordinate [x, y], or null without a formation.", nullable: true),
            new("roles", ExprType.Text, "Roles declared on the member's formation position.", List: true),
            new("fixed", ExprType.Boolean, "True when the member's formation position is fixed."),
            ScriptField.RecordOf("tracks", MemberTrack, "The member's tracks in ID order.", list: true),
            new("conditions", ExprType.Text, "Active condition qualified IDs on the member.", List: true),
            ScriptField.RecordOf("items", EquippedItem, "Equipped item copies in slot order, with tags and item_state.", list: true),
        ]);

    public static void Register(DomainRegistration domain)
    {
        domain.ScriptRoot(new ScriptRoot(
            "vars",
            "Campaign variables by local ID (or module:id): read(\"vars.<id>\").",
            ["<id>"],
            ReadCampaignVariable));

        domain.ScriptRoot(new ScriptRoot(
            "area_vars",
            "Current area variables by local ID (or module:id): read(\"area_vars.<id>\").",
            ["<id>"],
            ReadAreaVariable));

        domain.ScriptRoot(new ScriptRoot(
            "campaign",
            "Live campaign context: current area ID, steps, days, game clock ms, pause state, clock mode, and party cell/facing.",
            ["area", "steps", "days", "now_ms", "paused", "clock_mode", "x", "y", "facing"],
            ReadCampaign));

        domain.ScriptQuery(new ScriptQuery(
            "party",
            "Returns the active party members in order, with vitality, active timed_action/phase, formation position/roles, tracks, conditions, and equipped items (tags and item_state).",
            [],
            ScriptField.RecordOf("members", PartyMember, "Active party members.", list: true),
            (context, _) => QueryParty(CampaignContext.Of(context))));
    }

    private static Value? ReadCampaignVariable(DomainContext context, string member)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Definition? variable = FindVariable(campaign.Rules.Variables, member);
        if (variable is null)
        {
            return null;
        }

        if (campaign.Campaign.Variables.TryGetValue(variable.Id, out Value value))
        {
            return value;
        }

        return InitialVariableValue(campaign, variable);
    }

    private static Value? ReadAreaVariable(DomainContext context, string member)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        Definition? variable = FindVariable(campaign.Rules.AreaVariables, member);
        if (variable is null)
        {
            return null;
        }

        Dictionary<string, Value> areaValues = campaign.Campaign.ValuesFor(campaign.Campaign.Area);
        if (areaValues.TryGetValue(variable.Id, out Value value))
        {
            return value;
        }

        return InitialVariableValue(campaign, variable);
    }

    private static Definition? FindVariable(IReadOnlyDictionary<string, Definition> map, string member)
    {
        if (map.TryGetValue(member, out Definition? byLocal))
        {
            return byLocal;
        }

        int colon = member.IndexOf(':', StringComparison.Ordinal);
        if (colon > 0 && map.TryGetValue(member[(colon + 1)..], out Definition? byQualified) && byQualified.QualifiedId == member)
        {
            return byQualified;
        }

        return null;
    }

    private static Value? InitialVariableValue(CampaignContext campaign, Definition variable)
    {
        if (!variable.Json.TryGetProperty("initial", out _))
        {
            return null;
        }

        return new Evaluator(campaign.Rules, null).Evaluate(
            campaign.Rules.Expression(variable, "$.initial"),
            campaign.Runner.Operations.Scope(null));
    }

    private static Value? ReadCampaign(DomainContext context, string member)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        CampaignState state = campaign.Campaign;
        CalendarDate now = campaign.Runner.CurrentDate;
        return member switch
        {
            "area" => Value.Of(state.Area.QualifiedId),
            "steps" => Value.Of((decimal)state.ElapsedSteps),
            "days" => Value.Of(state.ElapsedDays),
            "now_ms" => Value.Of((decimal)context.NowMs),
            "game_ms" => Value.Of((decimal)state.Time.GameMs),
            "hour" => Value.Of(now.HourOfDay),
            "minute" => Value.Of((decimal)now.Minute),
            "day" => Value.Of((decimal)now.Day),
            "month" => Value.Of((decimal)now.Month),
            "year" => Value.Of((decimal)now.Year),
            "is_day" => Value.Of(now.IsDaylight),
            "date" => Value.Of(now.Formatted),
            "paused" => Value.Of(campaign.Runner.Paused),
            "clock_mode" => Value.Of(campaign.Runner.EvaluateClock(state.Area).Mode),
            "x" => Value.Of((decimal)state.X),
            "y" => Value.Of((decimal)state.Y),
            "facing" => Value.Of(Facings.Name(state.Facing)),
            _ => null,
        };
    }

    private static ScriptArg QueryParty(CampaignContext campaign)
    {
        PartyFormation? formation = campaign.State.Find(TacticsFormations.Section) is not null
            ? PartyFormation.Of(campaign)
            : null;
        bool reforming = formation?.State.Change is not null;
        TacticalBody? partyBody = FindPartyBody(campaign);

        List<IReadOnlyList<(string Name, ScriptArg Value)>> members = [];
        foreach (Character member in campaign.Campaign.Party)
        {
            bool down = IsMemberDown(campaign, member);
            RunningAction? running = partyBody is not null && partyBody.Actors.TryGetValue(member.Name, out ActorState? actorState)
                ? actorState.Action
                : null;
            FormationPosition? pos = formation is not null && formation.Committed().TryGetValue(member.Name, out string? key)
                ? formation.Shape.Position(key)
                : null;

            List<IReadOnlyList<(string Name, ScriptArg Value)>> tracks = member.Tracks
                .OrderBy(entry => entry.Key, StringComparer.Ordinal)
                .Select(entry => (IReadOnlyList<(string Name, ScriptArg Value)>)
                [
                    ("id", ScriptArg.Of(entry.Key)),
                    ("current", ScriptArg.Of(entry.Value.Current ?? 0m)),
                    ("max", ScriptArg.Of(entry.Value.Max ?? 0m)),
                ])
                .ToList();

            List<IReadOnlyList<(string Name, ScriptArg Value)>> items = [];
            foreach (ItemCopy copy in member.Equipment.Copies)
            {
                IReadOnlyList<string> tags = campaign.Rules.Tags.TryGetValue(copy.Item, out HashSet<string>? tagSet)
                    ? tagSet.Order(StringComparer.Ordinal).ToList()
                    : [];
                List<IReadOnlyList<(string Name, ScriptArg Value)>> states = copy.State
                    .Select(entry => (IReadOnlyList<(string Name, ScriptArg Value)>)
                    [
                        ("key", ScriptArg.Of(entry.Key)),
                        ("type", ScriptArg.Of(ExprTypes.Name(entry.Value.Type))),
                        ("flag", ScriptArg.Of(entry.Value.Type == ExprType.Boolean && entry.Value.Boolean)),
                        ("number", ScriptArg.Of(entry.Value.Type == ExprType.Number ? entry.Value.Number : 0m)),
                        ("text", ScriptArg.Of(entry.Value.Type == ExprType.Text ? entry.Value.Text : entry.Value.ToString())),
                    ])
                    .ToList();

                items.Add(
                [
                    ("id", ScriptArg.Of(copy.Item.QualifiedId)),
                    ("name", ScriptArg.Of(copy.Item.Name)),
                    ("tags", ScriptArg.List(tags)),
                    ("states", ScriptArg.Records(states)),
                ]);
            }

            members.Add(
            [
                ("name", ScriptArg.Of(member.Name)),
                ("alive", ScriptArg.Of(!down)),
                ("down", ScriptArg.Of(down)),
                ("busy", ScriptArg.Of(running is not null)),
                ("action", running is not null ? ScriptArg.Of(running.Action) : ScriptArg.Null),
                ("phase", running is not null ? ScriptArg.Of(running.PhaseName) : ScriptArg.Null),
                ("reforming", ScriptArg.Of(reforming)),
                ("formation_at", pos is not null ? FormationHooks.Arg(new BoardPoint(pos.X, pos.Y)) : ScriptArg.Null),
                ("roles", ScriptArg.List(pos?.Roles ?? [])),
                ("fixed", ScriptArg.Of(pos?.Fixed ?? false)),
                ("tracks", ScriptArg.Records(tracks)),
                ("conditions", ScriptArg.List(member.Conditions.Select(condition => condition.QualifiedId))),
                ("items", ScriptArg.Records(items)),
            ]);
        }

        return ScriptArg.Records(members);
    }

    internal static TacticalBody? FindPartyBody(CampaignContext campaign)
    {
        string areaId = campaign.Campaign.Area.QualifiedId;
        if (campaign.State.Find(TacticsDomain.Section) is not TacticsState tactics
            || !tactics.Areas.TryGetValue(areaId, out SortedDictionary<string, TacticalBody>? bodies)
            || TacticsArea.Find(campaign.Definitions, areaId) is not TacticsArea areaTactics
            || areaTactics.Party is not BodyPlacement partyPlacement)
        {
            return null;
        }

        return bodies.GetValueOrDefault(partyPlacement.Id);
    }

    internal static bool IsMemberDown(CampaignContext campaign, Character member)
    {
        if (member.Durable.Defeated)
        {
            return true;
        }

        Definition? combat = campaign.Rules.OfType(DefinitionTypes.Combat).FirstOrDefault();
        if (combat is not null && combat.Json.TryGetProperty("defeated", out _))
        {
            return new Evaluator(campaign.Rules, null).Evaluate(
                campaign.Rules.Expression(combat, "$.defeated"),
                campaign.Runner.Operations.Scope(member.ToCreature())).Boolean;
        }

        return false;
    }
}
