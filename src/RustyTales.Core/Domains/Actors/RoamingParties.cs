using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Grids;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Grids;
using RustyTales.Kernel.Random;
using RustyTales.Kernel.Scripts;
using RustyTales.Sdk;
using RustyTales.Sdk.Simulations;

namespace RustyTales.Core.Domains;

/// <summary>
/// Where a roaming party stands on its route and what it means to do next: the record of its group in
/// <c>actors:roaming</c>, and the only place the plan is kept.
/// </summary>
/// <param name="Stop">The route stop it is at, from 0.</param>
/// <param name="Wait">The turns until it leaves, the one it leaves on included.</param>
/// <param name="NextStop">The stop it goes to then, or the first after it whose <c>when</c> holds.</param>
public sealed record RoamingPlan(int Stop, int Wait, int NextStop)
{
    internal static ScriptRecordType Shape { get; } = new(
    [
        new("stop", ScriptPrimitiveType.Number),
        new("wait", ScriptPrimitiveType.Number),
        new("next_stop", ScriptPrimitiveType.Number),
    ]);

    /// <summary>What a party can be told: a new next stop, a new wait, or both; null leaves one as it is.</summary>
    internal static ScriptRecordType Message { get; } = new(
    [
        new("next_stop", new ScriptPrimitiveType(ScriptPrimitive.Number, Nullable: true)),
        new("wait", new ScriptPrimitiveType(ScriptPrimitive.Number, Nullable: true)),
    ]);

    internal static RoamingPlan Of(JsonElement record) =>
        new((int)record.GetProperty("stop").GetDecimal(), (int)record.GetProperty("wait").GetDecimal(), (int)record.GetProperty("next_stop").GetDecimal());

    internal JsonElement ToRecord() =>
        JsonSerializer.SerializeToElement(new JsonObject { ["stop"] = Stop, ["wait"] = Wait, ["next_stop"] = NextStop });

    /// <summary>The plan after a message, on a route of <paramref name="stops"/> stops.</summary>
    /// <exception cref="GroupFailedException">The message names a stop the route hasn't, or no whole number of turns.</exception>
    internal RoamingPlan Told(JsonElement message, int stops) => this with
    {
        NextStop = Whole(message, "next_stop", 0, stops - 1, $"a stop of its route, 0 to {stops - 1}") ?? NextStop,
        Wait = Whole(message, "wait", 1, int.MaxValue, "a whole number of turns, 1 or more") ?? Wait,
    };

    private static int? Whole(JsonElement message, string field, int min, int max, string wanted)
    {
        if (!message.TryGetProperty(field, out JsonElement value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return value.TryGetInt32(out int number) && number >= min && number <= max
            ? number
            : throw new GroupFailedException($"its message's {field} must be {wanted}, not {value}");
    }
}

/// <summary>Persistent runtime state of one campaign-level roaming character party. Its plan is its group's (<see cref="RoamingPlan"/>).</summary>
public sealed class RoamingPartyState
{
    public required string AreaId { get; set; }

    public int X { get; set; }

    public int Y { get; set; }

    /// <summary>Lifecycle state: "roaming", "waiting", "departed", "defeated", or "joined".</summary>
    public string Status { get; set; } = "roaming";

    public bool Hostile { get; set; }

    public bool Passable { get; set; }

    public string? Faction { get; set; }

    /// <summary>Optional abstract world-graph location node ID for offscreen/graph simulation.</summary>
    public string? Location { get; set; }

    /// <summary>Optional abstract world-graph destination node ID.</summary>
    public string? TargetLocation { get; set; }

    /// <summary>Optional rule-defined activity tag (for example "patrol", "seeking", "trading", "hiding").</summary>
    public string Activity { get; set; } = string.Empty;

    /// <summary>Optional numeric health/strength metric for offscreen simulation.</summary>
    public decimal Health { get; set; }

    public List<string> CarriedItems { get; set; } = [];

    public string? CurrencyId { get; set; }

    public decimal CurrencyAmount { get; set; }

    /// <summary>Persisted per-party event log entries.</summary>
    public List<string> Log { get; set; } = [];

    /// <summary>Arbitrary persisted key-value simulation state (quest maps, flags, counters).</summary>
    public Dictionary<string, Value> Data { get; set; } = new(StringComparer.Ordinal);

    public bool IsOnMap => Status is "roaming" or "waiting";
}

public sealed partial class AreaActors
{
    /// <summary>Whether the player was already busy when the roaming turn being taken came round.</summary>
    private bool _playerBusyAtRoamingTurn;

    internal void EnsureRoamingPartiesInitialized()
    {
        Definition campaign = State.Campaign;
        if (!campaign.Json.TryGetProperty("roaming_parties", out JsonElement partiesEl))
        {
            return;
        }

        for (int i = 0; i < partiesEl.GetArrayLength(); i++)
        {
            JsonElement party = partiesEl[i];
            string id = party.GetProperty("id").GetString()!;
            if (Places.RoamingParties.ContainsKey(id))
            {
                continue;
            }

            string partyPath = $"$.roaming_parties[{i}]";
            JsonElement route = party.GetProperty("route");
            JsonElement firstStop = route[0];
            Definition startArea = runner.Rules.Reference(campaign, $"{partyPath}.route[0].area");
            JsonElement startAt = firstStop.GetProperty("at");
            string status = party.TryGetProperty("state", out JsonElement sEl) && sEl.ValueKind == JsonValueKind.String
                ? sEl.GetString()!
                : "roaming";
            bool hostile = party.TryGetProperty("hostile", out JsonElement hEl) && hEl.ValueKind == JsonValueKind.True;
            bool passable = party.TryGetProperty("passable", out JsonElement pEl) && pEl.ValueKind == JsonValueKind.True;
            string? faction = party.TryGetProperty("faction", out JsonElement fEl) && fEl.ValueKind == JsonValueKind.String
                ? fEl.GetString()
                : null;
            List<string> items = [];
            if (party.TryGetProperty("items", out JsonElement itemsEl))
            {
                for (int k = 0; k < itemsEl.GetArrayLength(); k++)
                {
                    items.Add(runner.Rules.Reference(campaign, $"{partyPath}.items[{k}]").QualifiedId);
                }
            }

            string? currencyId = party.TryGetProperty("currency", out _)
                ? runner.Rules.Reference(campaign, $"{partyPath}.currency").QualifiedId
                : null;
            decimal currencyAmount = party.TryGetProperty("currency_amount", out JsonElement caEl) ? caEl.GetDecimal() : 0m;

            string? location = party.TryGetProperty("location", out JsonElement locEl) && locEl.ValueKind == JsonValueKind.String
                ? locEl.GetString()
                : null;
            string activity = party.TryGetProperty("activity", out JsonElement actEl) && actEl.ValueKind == JsonValueKind.String
                ? actEl.GetString()!
                : string.Empty;
            decimal health = party.TryGetProperty("health", out JsonElement hlthEl) && hlthEl.TryGetDecimal(out decimal hv)
                ? hv
                : 0m;

            Places.RoamingParties[id] = new RoamingPartyState
            {
                AreaId = startArea.QualifiedId,
                X = startAt[0].GetInt32(),
                Y = startAt[1].GetInt32(),
                Status = status,
                Hostile = hostile,
                Passable = passable,
                Faction = faction,
                Location = location,
                Activity = activity,
                Health = health,
                CarriedItems = items,
                CurrencyId = currencyId,
                CurrencyAmount = currencyAmount,
            };
            ScheduleRoamingTurns(id);

            if (party.TryGetProperty("attitude", out JsonElement attEl) && attEl.TryGetInt32(out int initAtt) && initAtt != 0)
            {
                runner.Asking.InitializeSpeakerAttitudeIfUnset(id, initAtt);
            }
        }
    }

    private (JsonElement Party, int Index)? FindRoamingPartyDef(string id)
    {
        Definition campaign = State.Campaign;
        if (!campaign.Json.TryGetProperty("roaming_parties", out JsonElement partiesEl))
        {
            return null;
        }

        for (int i = 0; i < partiesEl.GetArrayLength(); i++)
        {
            JsonElement party = partiesEl[i];
            if (string.Equals(party.GetProperty("id").GetString(), id, StringComparison.Ordinal))
            {
                return (party, i);
            }
        }

        return null;
    }

    internal IEnumerable<ActiveActor> ActiveRoamingActorsInArea(Definition targetArea)
    {
        Definition campaign = State.Campaign;
        if (!campaign.Json.TryGetProperty("roaming_parties", out JsonElement partiesEl))
        {
            yield break;
        }

        EnsureRoamingPartiesInitialized();
        for (int i = 0; i < partiesEl.GetArrayLength(); i++)
        {
            JsonElement party = partiesEl[i];
            string id = party.GetProperty("id").GetString()!;
            if (!Places.RoamingParties.TryGetValue(id, out RoamingPartyState? rp)
                || !rp.IsOnMap
                || !string.Equals(rp.AreaId, targetArea.QualifiedId, StringComparison.Ordinal))
            {
                continue;
            }

            string partyPath = $"$.roaming_parties[{i}]";
            string name = party.GetProperty("name").GetString()!;
            Definition sprite = runner.Rules.Reference(campaign, $"{partyPath}.sprite");
            Definition? talkEvent = runner.Rules.References.GetValueOrDefault((campaign, $"{partyPath}.event"))
                ?? runner.Rules.References.GetValueOrDefault((campaign, $"{partyPath}.scene"));
            bool onContact = (party.TryGetProperty("on_contact", out JsonElement ocEl) && ocEl.ValueKind == JsonValueKind.True)
                || rp.Hostile;

            yield return new ActiveActor(
                Id: id,
                Name: name,
                X: rp.X,
                Y: rp.Y,
                Sprite: sprite,
                Movement: "still",
                Event: talkEvent,
                HomeX: rp.X,
                HomeY: rp.Y,
                OnContact: onContact,
                RoamingPartyId: id,
                Faction: rp.Faction,
                IsHostile: rp.Hostile,
                Passable: rp.Passable);
        }
    }

    /// <summary>
    /// One group for each roaming party. It keeps the party's plan, which messages change, and wakes when the
    /// party's next turn is due; a message by itself is no turn.
    /// </summary>
    internal static Simulation Roaming { get; } = new(
        "actors:roaming",
        RoamingPlan.Shape,
        RoamingPlan.Message,
        static wake =>
        {
            CampaignContext campaign = CampaignContext.Of(wake.Context);
            AreaActors actors = campaign.Runner.Actors;
            RoamingPlan plan = wake.Messages.Aggregate(RoamingPlan.Of(wake.State), (told, message) => told.Told(message.Body, actors.StopsOf(wake.Id)));
            if (!(wake.PlannedMs <= wake.NowMs))
            {
                return new GroupResult(plan.ToRecord(), wake.PlannedMs);
            }

            if (!(actors.Places.RoamingHeldUntilMs >= wake.NowMs))
            {
                wake.Then(() => actors.TakeRoamingTurn(wake.Id, campaign.Dice, campaign.FactSink));
            }

            return new GroupResult(plan.ToRecord(), Groups.NextMark(wake.NowMs, actors.RoamingTurnMs));
        },
        static context =>
        {
            AreaActors actors = CampaignContext.Of(context).Runner.Actors;
            actors.EnsureRoamingPartiesInitialized();
            foreach (string id in actors.Places.RoamingParties.Keys.Order(StringComparer.Ordinal))
            {
                actors.ScheduleRoamingTurns(id);
            }
        },
        "A campaign's roaming parties, each a group under its roaming party ID. Tales starts, stops and wakes them. The state is a party's plan: the route stop it is at, the turns until it leaves, and the stop it goes to then (the first from there whose `when` holds). A message changes next_stop, wait or both, null leaving one as it is, and gives the party no extra turn.");

    private int StopsOf(string id) => FindRoamingPartyDef(id)!.Value.Party.GetProperty("route").GetArrayLength();

    private GroupState? RoamingGroup(string id) => State.Domains.Get(SimulationsSection.Instance).Find(Roaming.Id, id);

    /// <summary>The plan of a roaming party that the campaign defines.</summary>
    internal RoamingPlan PlanOf(string id) => RoamingPlan.Of(RoamingGroup(id)!.State);

    /// <summary>Changes a party's plan at once, for what a command, a script or its own turn does.</summary>
    private void SetPlan(string id, RoamingPlan plan)
    {
        GroupState group = RoamingGroup(id)!;
        Groups.Revise(new CampaignContext(runner, null, []), group, plan.ToRecord(), group.NextMs);
    }

    /// <summary>Changes only what is given: the stop a party is at, which its next one follows, and its wait.</summary>
    private void SetPlan(string id, int? stop, int? wait)
    {
        if (FindRoamingPartyDef(id) is null)
        {
            return;
        }

        RoamingPlan plan = PlanOf(id);
        if (stop is int at && at >= 0)
        {
            plan = plan with { Stop = at, NextStop = (at + 1) % StopsOf(id) };
        }

        SetPlan(id, wait is int turns && turns >= 0 ? plan with { Wait = turns } : plan);
    }

    /// <summary>The calendar time between one roaming turn and the next: <c>roaming_turn_minutes</c>, else an hour.</summary>
    private long RoamingTurnMs =>
        State.Campaign.Json.TryGetProperty("roaming_turn_minutes", out JsonElement minutes)
            ? Math.Max(1L, (long)Math.Round(minutes.GetDecimal() * runner.Calendar.MsPerMinute))
            : runner.Calendar.MsPerHour;

    /// <summary>
    /// Gives a roaming party its group if it has none, and starts or stops its turns, after anything that may
    /// have put it on the map or taken it off. A party that takes no turns keeps its plan.
    /// </summary>
    private void ScheduleRoamingTurns(string id)
    {
        CampaignContext context = new(runner, null, []);
        if (FindRoamingPartyDef(id) is not (JsonElement party, _))
        {
            Groups.Stop(context, Roaming.Id, id);
            return;
        }

        bool takesTurns = Places.RoamingParties[id].IsOnMap
            && !(State.Campaign.Json.TryGetProperty("roaming_auto_advance", out JsonElement auto) && auto.ValueKind == JsonValueKind.False);
        long firstTurn = Groups.NextMark(context.CalendarMs, RoamingTurnMs);
        if (RoamingGroup(id) is not GroupState group)
        {
            JsonElement route = party.GetProperty("route");
            RoamingPlan plan = new(0, WaitAt(route[0]), 1 % route.GetArrayLength());
            Groups.Start(context, Roaming, id, plan.ToRecord(), takesTurns ? firstTurn : null);
        }
        else if (takesTurns != group.NextMs is not null)
        {
            Groups.Revise(context, group, group.State, takesTurns ? firstTurn : null);
        }
    }

    private static int WaitAt(JsonElement stop) => stop.TryGetProperty("wait", out JsonElement wait) ? Math.Max(1, wait.GetInt32()) : 1;

    /// <summary>Gives every roaming party <paramref name="ticks"/> turns now, whatever the time is, until something needs the player.</summary>
    internal void AdvanceRoamingParties(int ticks, DiceRoller dice, List<PlayFact> facts)
    {
        if (!State.Campaign.Json.TryGetProperty("roaming_parties", out JsonElement partiesEl))
        {
            return;
        }

        EnsureRoamingPartiesInitialized();
        for (int t = 0; t < ticks; t++)
        {
            for (int i = 0; i < partiesEl.GetArrayLength(); i++)
            {
                if (State.Ended || runner.IsAwaitingInput())
                {
                    return;
                }

                TakeRoamingTurn(partiesEl[i].GetProperty("id").GetString()!, dice, facts);
            }
        }
    }

    /// <summary>
    /// One turn of one roaming party: the <c>roaming.turn</c> hook's, or else its next step along its route.
    /// The player may be busy already, in a fight that plays on or with what another party due at this
    /// moment brought; then this one still moves, its events wait, and it can't engage the player.
    /// </summary>
    private void TakeRoamingTurn(string id, DiceRoller dice, List<PlayFact> facts)
    {
        if (State.Ended
            || !Places.RoamingParties.TryGetValue(id, out RoamingPartyState? rp)
            || !rp.IsOnMap
            || FindRoamingPartyDef(id) is not (JsonElement party, int index)
            || RoamingGroup(id) is not { SetAside: false })
        {
            return;
        }

        _playerBusyAtRoamingTurn = runner.IsAwaitingInput() || runner.PartyAway;
        try
        {
            if (!HookTakesRoamingTurn(id, party.GetProperty("name").GetString()!, rp, dice, facts)
                && !State.Ended
                && rp.Status == "roaming"
                && (_playerBusyAtRoamingTurn || !runner.IsAwaitingInput()))
            {
                FollowRoute(id, party, $"$.roaming_parties[{index}]", rp, dice, facts);
            }
        }
        finally
        {
            _playerBusyAtRoamingTurn = false;
        }
    }

    /// <summary>
    /// Asks <c>roaming.turn</c> before the route is followed, so rulesets can drive simulation, activities,
    /// meetings and trades. A hook that fails has spent the turn: the party stays where it is.
    /// </summary>
    private bool HookTakesRoamingTurn(string id, string name, RoamingPartyState rp, DiceRoller dice, List<PlayFact> facts)
    {
        RoamingPlan plan = PlanOf(id);
        bool claimed = runner.Rules.Domains.TryAsk(
            RpgHooks.RoamingTurn,
            new CampaignContext(runner, dice, facts),
            new RoamingTurnQuery(
                id,
                name,
                rp.AreaId,
                rp.X,
                rp.Y,
                rp.Location ?? string.Empty,
                rp.TargetLocation ?? string.Empty,
                rp.Activity,
                rp.Status,
                rp.Hostile,
                rp.Faction ?? string.Empty,
                rp.Health,
                plan.Stop,
                plan.Wait,
                plan.NextStop,
                rp.CarriedItems.ToList(),
                rp.Log.ToList(),
                new Dictionary<string, Value>(rp.Data, StringComparer.Ordinal),
                State.Area.QualifiedId,
                State.X,
                State.Y,
                PlayerIsIn(rp.AreaId)),
            out RoamingTurnAnswer? answer);
        return answer is null ? claimed : answer.Handled == true;
    }

    /// <summary>Waits one more turn at this stop, or leaves it for the next one.</summary>
    private void FollowRoute(string id, JsonElement party, string partyPath, RoamingPartyState rp, DiceRoller dice, List<PlayFact> facts)
    {
        Definition campaign = State.Campaign;
        JsonElement route = party.GetProperty("route");
        RoamingPlan plan = PlanOf(id);
        if (plan.Wait > 1)
        {
            SetPlan(id, plan with { Wait = plan.Wait - 1 });
            return;
        }

        int stop = Math.Clamp(plan.Stop, 0, route.GetArrayLength() - 1);
        if (FindEligibleStop(campaign, partyPath, route, plan.NextStop) is not int next)
        {
            return;
        }

        RunStopEvent($"{partyPath}.route[{stop}].depart", rp, dice, facts);
        if (State.Ended || rp.Status != "roaming")
        {
            return;
        }

        JsonElement nextStop = route[next];
        Definition destination = runner.Rules.Reference(campaign, $"{partyPath}.route[{next}].area");
        JsonElement at = nextStop.GetProperty("at");
        int x = at[0].GetInt32();
        int y = at[1].GetInt32();
        bool meetsPlayer = PlayerIsIn(destination.QualifiedId) && x == State.X && y == State.Y;
        if (meetsPlayer && FindAdjacentFreeCell(destination, x, y) is (int besideX, int besideY))
        {
            (x, y) = (besideX, besideY);
        }

        (rp.AreaId, rp.X, rp.Y) = (destination.QualifiedId, x, y);
        SetPlan(id, new RoamingPlan(next, WaitAt(nextStop), (next + 1) % route.GetArrayLength()));
        RunStopEvent($"{partyPath}.route[{next}].arrive", rp, dice, facts);
        if (meetsPlayer
            && !State.Ended
            && !runner.IsAwaitingInput()
            && ActiveRoamingActorsInArea(State.Area).FirstOrDefault(actor => actor.Id == id) is { OnContact: true } met)
        {
            EngageRoamingActor(met, dice, facts);
        }
    }

    /// <summary>Whether the player's party is in the area: on a journey it is in none.</summary>
    private bool PlayerIsIn(string areaId) => !runner.PartyAway && string.Equals(areaId, State.Area.QualifiedId, StringComparison.Ordinal);

    /// <summary>Runs a route stop's <c>depart</c> or <c>arrive</c> event if the player is there to see it, once they are free.</summary>
    private void RunStopEvent(string path, RoamingPartyState rp, DiceRoller dice, List<PlayFact> facts)
    {
        if (!PlayerIsIn(rp.AreaId) || !runner.Rules.References.TryGetValue((State.Campaign, path), out Definition? evt))
        {
            return;
        }

        if (runner.IsWorldHeld())
        {
            State.PendingEvents.Add(evt);
        }
        else
        {
            runner.Chain.Run(evt, dice, facts);
        }
    }

    /// <summary>Keeps roaming parties still through a rest that lasts until <paramref name="untilMs"/>.</summary>
    internal void HoldRoamingTurnsUntil(long untilMs) => Places.RoamingHeldUntilMs = untilMs;

    /// <summary>The first stop from <paramref name="first"/> on, round the route, whose <c>when</c> holds.</summary>
    private int? FindEligibleStop(Definition campaign, string partyPath, JsonElement route, int first)
    {
        int count = route.GetArrayLength();
        for (int offset = 0; offset < count; offset++)
        {
            int candidate = (first + offset) % count;
            JsonElement stop = route[candidate];
            if (!stop.TryGetProperty("when", out _) || runner.IsTrue(campaign, $"{partyPath}.route[{candidate}].when"))
            {
                return candidate;
            }
        }

        return null;
    }

    private (int X, int Y)? FindAdjacentFreeCell(Definition area, int x, int y)
    {
        AreaGrid grid = new(runner, area);
        foreach (Facing dir in new[] { Facing.North, Facing.East, Facing.South, Facing.West })
        {
            (int nx, int ny) = runner.Grid.Map(area).StepFrom(x, y, dir);
            if (grid.CanStep(new GridCell(x, y), new GridCell(nx, ny))
                && (nx != State.X || ny != State.Y)
                && At(area, nx, ny).Count == 0)
            {
                return (nx, ny);
            }
        }

        return null;
    }

    public void MoveRoamingParty(string partyId, Definition targetArea, int x, int y, int? routeIndex, List<PlayFact> facts)
    {
        EnsureRoamingPartiesInitialized();
        if (!Places.RoamingParties.TryGetValue(partyId, out RoamingPartyState? rp))
        {
            facts.Add(new RefusedFact($"Unknown roaming party '{partyId}'."));
            return;
        }

        AreaMap map = runner.Grid.Map(targetArea);
        if (!map.Contains(x, y))
        {
            facts.Add(new RefusedFact($"Cell [{x}, {y}] is outside area '{targetArea.QualifiedId}'."));
            return;
        }

        if (targetArea == State.Area && x == State.X && y == State.Y && FindAdjacentFreeCell(targetArea, x, y) is (int adjX, int adjY))
        {
            x = adjX;
            y = adjY;
        }

        rp.AreaId = targetArea.QualifiedId;
        rp.X = x;
        rp.Y = y;
        SetPlan(partyId, routeIndex, null);
    }

    public void SetRoamingPartyState(string partyId, string? status, bool? hostile, string? faction, List<PlayFact> facts, bool? passable = null)
    {
        EnsureRoamingPartiesInitialized();
        if (!Places.RoamingParties.TryGetValue(partyId, out RoamingPartyState? rp))
        {
            facts.Add(new RefusedFact($"Unknown roaming party '{partyId}'."));
            return;
        }

        if (!string.IsNullOrWhiteSpace(status))
        {
            rp.Status = status;
        }

        if (hostile is bool h)
        {
            rp.Hostile = h;
        }

        if (passable is bool p)
        {
            rp.Passable = p;
        }

        if (faction is not null)
        {
            rp.Faction = faction;
        }

        ScheduleRoamingTurns(partyId);
    }

    internal bool UpdateRoamingParty(
        string partyId,
        Definition? targetArea,
        (int X, int Y)? cell,
        string? location,
        string? targetLocation,
        string? activity,
        string? status,
        bool? hostile,
        bool? passable,
        string? faction,
        decimal? health,
        int? routeIndex,
        int? waitRemaining,
        string? addItem,
        string? removeItem,
        decimal? currencyAmount,
        IReadOnlyDictionary<string, Value>? dataUpdates,
        string? appendLog,
        int? maxLog,
        List<PlayFact> facts)
    {
        EnsureRoamingPartiesInitialized();
        if (!Places.RoamingParties.TryGetValue(partyId, out RoamingPartyState? rp))
        {
            facts.Add(new RefusedFact($"Unknown roaming party '{partyId}'."));
            return false;
        }

        if (targetArea is not null)
        {
            int x = cell?.X ?? rp.X;
            int y = cell?.Y ?? rp.Y;
            AreaMap map = runner.Grid.Map(targetArea);
            if (!map.Contains(x, y))
            {
                facts.Add(new RefusedFact($"Cell [{x}, {y}] is outside area '{targetArea.QualifiedId}'."));
                return false;
            }

            if (targetArea == State.Area && x == State.X && y == State.Y && FindAdjacentFreeCell(targetArea, x, y) is (int adjX, int adjY))
            {
                x = adjX;
                y = adjY;
            }

            rp.AreaId = targetArea.QualifiedId;
            rp.X = x;
            rp.Y = y;
        }
        else if (cell is (int cx, int cy))
        {
            rp.X = cx;
            rp.Y = cy;
        }

        if (location is not null)
        {
            rp.Location = location.Length == 0 ? null : location;
        }

        if (targetLocation is not null)
        {
            rp.TargetLocation = targetLocation.Length == 0 ? null : targetLocation;
        }

        if (activity is not null)
        {
            rp.Activity = activity;
        }

        if (!string.IsNullOrWhiteSpace(status))
        {
            rp.Status = status;
        }

        if (hostile is bool h)
        {
            rp.Hostile = h;
        }

        if (passable is bool p)
        {
            rp.Passable = p;
        }

        if (faction is not null)
        {
            rp.Faction = faction.Length == 0 ? null : faction;
        }

        if (health is decimal hlth)
        {
            rp.Health = hlth;
        }

        SetPlan(partyId, routeIndex, waitRemaining);

        if (!string.IsNullOrWhiteSpace(addItem))
        {
            string itemQid = runner.Rules.Find(DefinitionTypes.Item, addItem, out _) is Definition itemDef
                ? itemDef.QualifiedId
                : addItem.Trim();
            rp.CarriedItems.Add(itemQid);
        }

        if (!string.IsNullOrWhiteSpace(removeItem))
        {
            string itemQid = runner.Rules.Find(DefinitionTypes.Item, removeItem, out _) is Definition itemDef
                ? itemDef.QualifiedId
                : removeItem.Trim();
            int idx = rp.CarriedItems.FindIndex(entry => string.Equals(entry, itemQid, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                rp.CarriedItems.RemoveAt(idx);
            }
        }

        if (currencyAmount is decimal ca)
        {
            rp.CurrencyAmount = Math.Max(0m, ca);
        }

        if (dataUpdates is not null)
        {
            foreach ((string key, Value val) in dataUpdates)
            {
                rp.Data[key] = val;
            }
        }

        if (!string.IsNullOrWhiteSpace(appendLog))
        {
            rp.Log.Add(appendLog);
            if (maxLog is int cap && cap > 0)
            {
                while (rp.Log.Count > cap)
                {
                    rp.Log.RemoveAt(0);
                }
            }
        }

        ScheduleRoamingTurns(partyId);
        return true;
    }

    internal bool EngageRoamingParty(
        string partyId,
        string mode,
        Definition? customEvent,
        Definition? customEncounter,
        DiceRoller dice,
        List<PlayFact> facts)
    {
        EnsureRoamingPartiesInitialized();
        if (!Places.RoamingParties.TryGetValue(partyId, out RoamingPartyState? rp)
            || FindRoamingPartyDef(partyId) is not (JsonElement party, int index))
        {
            facts.Add(new RefusedFact($"Unknown roaming party '{partyId}'."));
            return false;
        }

        string name = party.GetProperty("name").GetString()!;
        if (_playerBusyAtRoamingTurn)
        {
            facts.Add(new RefusedFact($"{name} finds the party busy."));
            return false;
        }

        runner.Asking.SetActiveSpeaker(partyId, name, character: null, rp.Faction, partyId, State.Area, State.ElapsedSteps);

        if (string.Equals(mode, "fight", StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(rp.Status, "defeated", StringComparison.OrdinalIgnoreCase))
            {
                facts.Add(new RefusedFact($"Roaming party '{partyId}' has already been defeated."));
                return false;
            }

            if (customEncounter is not null)
            {
                string partyPath = $"$.roaming_parties[{index}]";
                Definition combat = runner.Rules.References.GetValueOrDefault((State.Campaign, $"{partyPath}.combat"))
                    ?? runner.Rules.OfType(DefinitionTypes.Combat).FirstOrDefault()
                    ?? throw new InvalidOperationException("No combat definition is loaded for roaming party combat.");
                Places.ActiveRoamingCombatId = partyId;
                runner.Fights.StartFight(null, customEncounter, combat, dice, facts);
                return true;
            }

            return StartRoamingCombat(partyId, dice, facts);
        }

        Definition? targetEvent = customEvent;
        if (targetEvent is null)
        {
            string partyPath = $"$.roaming_parties[{index}]";
            targetEvent = runner.Rules.References.GetValueOrDefault((State.Campaign, $"{partyPath}.event"))
                ?? runner.Rules.References.GetValueOrDefault((State.Campaign, $"{partyPath}.scene"));
        }

        if (targetEvent is not null)
        {
            runner.Asking.RunInSpeakerInteraction(() => runner.Chain.Run(targetEvent, dice, facts));
            runner.PartyStatus.EnsureEmptyPartyWipeFallback(State.Area, dice, facts);
            return true;
        }

        facts.Add(new RefusedFact($"Roaming party '{partyId}' has no event/scene for mode '{mode}'."));
        return false;
    }

    internal IReadOnlyList<(string Id, string Name, RoamingPartyState State)> AllRoamingParties()
    {
        Definition campaign = State.Campaign;
        if (!campaign.Json.TryGetProperty("roaming_parties", out JsonElement partiesEl))
        {
            return [];
        }

        EnsureRoamingPartiesInitialized();
        List<(string Id, string Name, RoamingPartyState State)> results = [];
        for (int i = 0; i < partiesEl.GetArrayLength(); i++)
        {
            JsonElement party = partiesEl[i];
            string id = party.GetProperty("id").GetString()!;
            if (Places.RoamingParties.TryGetValue(id, out RoamingPartyState? rp))
            {
                results.Add((id, party.GetProperty("name").GetString()!, rp));
            }
        }

        return results;
    }

    internal bool EngageRoamingActor(ActiveActor actor, DiceRoller dice, List<PlayFact> facts)
    {
        runner.Asking.SetActiveSpeaker(actor.Id, actor.Name, actor.Character?.Id, actor.Faction, actor.RoamingPartyId, State.Area, State.ElapsedSteps);
        if (actor.Event is not null)
        {
            runner.Asking.RunInSpeakerInteraction(() => runner.Chain.Run(actor.Event, dice, facts));
            runner.PartyStatus.EnsureEmptyPartyWipeFallback(State.Area, dice, facts);
            return true;
        }

        if (actor.IsHostile && actor.RoamingPartyId is string rpId)
        {
            return StartRoamingCombat(rpId, dice, facts);
        }

        return false;
    }

    internal bool StartRoamingCombat(string partyId, DiceRoller dice, List<PlayFact> facts)
    {
        EnsureRoamingPartiesInitialized();
        if (!Places.RoamingParties.TryGetValue(partyId, out RoamingPartyState? rp)
            || FindRoamingPartyDef(partyId) is not (JsonElement party, int index))
        {
            return false;
        }

        if (string.Equals(rp.Status, "defeated", StringComparison.OrdinalIgnoreCase))
        {
            facts.Add(new RefusedFact($"Roaming party '{partyId}' has already been defeated."));
            return false;
        }

        Definition campaign = State.Campaign;
        string partyPath = $"$.roaming_parties[{index}]";
        Definition combat = runner.Rules.References.GetValueOrDefault((campaign, $"{partyPath}.combat"))
            ?? runner.Rules.OfType(DefinitionTypes.Combat).FirstOrDefault()
            ?? throw new InvalidOperationException("No combat definition is loaded for roaming party combat.");

        Definition? encounter = runner.Rules.References.GetValueOrDefault((campaign, $"{partyPath}.encounter"));
        if (encounter is null && party.TryGetProperty("members", out JsonElement membersEl) && membersEl.GetArrayLength() > 0)
        {
            List<string> definitionIds = [];
            for (int m = 0; m < membersEl.GetArrayLength(); m++)
            {
                definitionIds.Add(runner.Rules.Reference(campaign, $"{partyPath}.members[{m}]").QualifiedId);
            }

            string membersJson = string.Join(",", definitionIds.GroupBy(id => id).Select(g => $"{{\"character\":\"{g.Key}\",\"count\":{g.Count()}}}"));
            string name = party.GetProperty("name").GetString()!;
            string encJson = $"{{\"type\":\"encounter\",\"id\":\"roaming_{partyId}\",\"name\":{JsonSerializer.Serialize(name, CoreJsonContext.Default.String)},\"members\":[{membersJson}]}}";
            encounter = runner.Rules.CompileInlineDefinition("encounter", encJson, out string? error);
            if (error is not null || encounter is null)
            {
                facts.Add(new RefusedFact($"Could not build encounter for roaming party '{partyId}': {error}"));
                return false;
            }
        }

        if (encounter is null)
        {
            facts.Add(new RefusedFact($"Roaming party '{partyId}' has no encounter or members to fight."));
            return false;
        }

        Places.ActiveRoamingCombatId = partyId;
        runner.Fights.StartFight(null, encounter, combat, dice, facts);
        return true;
    }

    internal void OnRoamingCombatCompleted(FightOutcome outcome, DiceRoller dice, List<PlayFact> facts)
    {
        if (Places.ActiveRoamingCombatId is not string partyId)
        {
            return;
        }

        Places.ActiveRoamingCombatId = null;
        if (outcome != FightOutcome.Won || !Places.RoamingParties.TryGetValue(partyId, out RoamingPartyState? rp))
        {
            return;
        }

        rp.Status = "defeated";
        ScheduleRoamingTurns(partyId);
        if (State.Party.Count == 0)
        {
            return;
        }

        List<string> itemNames = [];
        foreach (string itemId in rp.CarriedItems)
        {
            if (runner.Rules.Find(DefinitionTypes.Item, itemId, out _) is Definition itemDef)
            {
                ItemCopy copy = ItemCopy.Default(itemDef);
                runner.Packs.Stow(State, copy);
                itemNames.Add(copy.DisplayName);
            }
        }

        rp.CarriedItems.Clear();

        Definition? currencyDef = rp.CurrencyId is not null
            ? runner.Rules.Find(DefinitionTypes.Currency, rp.CurrencyId, out _)
            : null;
        decimal amount = currencyDef is not null && rp.CurrencyAmount > 0m
            ? runner.Loot.ScaleCurrency("treasure", currencyDef, rp.CurrencyAmount, dice, facts)
            : 0m;
        rp.CurrencyAmount = 0m;
        if (currencyDef is not null && amount > 0m)
        {
            CurrencyLedger.CreditSplit(State.Party, currencyDef.Id, amount);
        }

        if (amount > 0m || itemNames.Count > 0)
        {
            facts.Add(new TreasureFact(currencyDef, amount, itemNames));
        }
    }

    internal JsonNode ProjectRoamingParties()
    {
        JsonArray list = [];
        Definition campaign = State.Campaign;
        if (!campaign.Json.TryGetProperty("roaming_parties", out JsonElement partiesEl))
        {
            return list;
        }

        EnsureRoamingPartiesInitialized();
        List<(string Id, JsonElement Def, int Index)> ordered = [];
        for (int i = 0; i < partiesEl.GetArrayLength(); i++)
        {
            JsonElement p = partiesEl[i];
            ordered.Add((p.GetProperty("id").GetString()!, p, i));
        }

        foreach ((string id, JsonElement party, int i) in ordered.OrderBy(e => e.Id, StringComparer.Ordinal))
        {
            if (!Places.RoamingParties.TryGetValue(id, out RoamingPartyState? rp))
            {
                continue;
            }

            string partyPath = $"$.roaming_parties[{i}]";
            RoamingPlan plan = PlanOf(id);
            JsonArray members = [];
            if (party.TryGetProperty("members", out JsonElement mEl))
            {
                for (int m = 0; m < mEl.GetArrayLength(); m++)
                {
                    members.Add((JsonNode?)runner.Rules.Reference(campaign, $"{partyPath}.members[{m}]").QualifiedId);
                }
            }

            list.Add((JsonNode?)new JsonObject
            {
                ["id"] = id,
                ["name"] = party.GetProperty("name").GetString()!,
                ["area"] = rp.AreaId,
                ["x"] = rp.X,
                ["y"] = rp.Y,
                ["location"] = rp.Location,
                ["target_location"] = rp.TargetLocation,
                ["activity"] = rp.Activity,
                ["health"] = rp.Health,
                ["route_index"] = plan.Stop,
                ["wait_remaining"] = plan.Wait,
                ["next_stop"] = plan.NextStop,
                ["state"] = rp.Status,
                ["faction"] = rp.Faction,
                ["hostile"] = rp.Hostile,
                ["passable"] = rp.Passable,
                ["members"] = members,
                ["items"] = new JsonArray(rp.CarriedItems.Select(x => (JsonNode)x).ToArray()),
                ["currency"] = rp.CurrencyId,
                ["currency_amount"] = rp.CurrencyAmount,
                ["log"] = new JsonArray(rp.Log.Select(x => (JsonNode)x).ToArray()),
            });
        }

        return list;
    }
}
