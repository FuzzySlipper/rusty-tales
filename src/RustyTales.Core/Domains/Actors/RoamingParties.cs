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
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>Persistent runtime state of one campaign-level roaming NPC party.</summary>
public sealed class RoamingPartyState
{
    public required string AreaId { get; set; }

    public int X { get; set; }

    public int Y { get; set; }

    public int RouteIndex { get; set; }

    public int WaitRemaining { get; set; } = 1;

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
            int wait = firstStop.TryGetProperty("wait", out JsonElement wEl) ? Math.Max(1, wEl.GetInt32()) : 1;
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
                RouteIndex = 0,
                WaitRemaining = wait,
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
                Index: -1 - i,
                HomeX: rp.X,
                HomeY: rp.Y,
                OnContact: onContact,
                RoamingPartyId: id,
                Faction: rp.Faction,
                IsHostile: rp.Hostile,
                Passable: rp.Passable);
        }
    }

    /// <summary>Advances all active roaming parties along their cross-area routes deterministically.</summary>
    internal void AdvanceRoamingParties(int ticks, DiceRoller dice, List<PlayFact> facts)
    {
        if (ticks <= 0 || !State.Campaign.Json.TryGetProperty("roaming_parties", out JsonElement partiesEl))
        {
            return;
        }

        EnsureRoamingPartiesInitialized();
        Definition campaign = State.Campaign;
        for (int t = 0; t < ticks; t++)
        {
            if (State.Ended || runner.IsAwaitingInput())
            {
                break;
            }

            for (int i = 0; i < partiesEl.GetArrayLength(); i++)
            {
                if (State.Ended || runner.IsAwaitingInput())
                {
                    break;
                }

                JsonElement party = partiesEl[i];
                string id = party.GetProperty("id").GetString()!;
                if (!Places.RoamingParties.TryGetValue(id, out RoamingPartyState? rp)
                    || rp.Status is "defeated" or "departed" or "joined")
                {
                    continue;
                }

                // Ask roaming.turn hook before default fixed-route movement so rulesets can drive
                // autonomous graph simulation, activities, meetings, and trades without duplicating parties.
                string displayName = party.GetProperty("name").GetString()!;
                bool turnClaimed = runner.Rules.Domains.TryAsk(
                    RpgHooks.RoamingTurn,
                    new CampaignContext(runner, dice, facts),
                    new RoamingTurnQuery(
                        id,
                        displayName,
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
                        rp.RouteIndex,
                        rp.WaitRemaining,
                        rp.CarriedItems.ToList(),
                        rp.Log.ToList(),
                        new Dictionary<string, Value>(rp.Data, StringComparer.Ordinal),
                        State.Area.QualifiedId,
                        State.X,
                        State.Y,
                        string.Equals(rp.AreaId, State.Area.QualifiedId, StringComparison.Ordinal)),
                    out RoamingTurnAnswer? turnAnswer);
                if (State.Ended || runner.IsAwaitingInput())
                {
                    break;
                }

                // A hook that failed has spent the party's turn: it stays where it is.
                if (turnAnswer is null ? turnClaimed : turnAnswer.Handled == true)
                {
                    continue;
                }

                if (rp.Status != "roaming")
                {
                    continue;
                }

                string partyPath = $"$.roaming_parties[{i}]";
                JsonElement route = party.GetProperty("route");
                int routeCount = route.GetArrayLength();
                if (routeCount == 0)
                {
                    continue;
                }

                rp.WaitRemaining--;
                if (rp.WaitRemaining > 0)
                {
                    continue;
                }

                int currentStopIdx = Math.Clamp(rp.RouteIndex, 0, routeCount - 1);
                int nextIdx = FindNextEligibleStop(campaign, partyPath, route, currentStopIdx);
                if (nextIdx < 0)
                {
                    rp.WaitRemaining = 1;
                    continue;
                }

                string departPath = $"{partyPath}.route[{currentStopIdx}].depart";
                if (string.Equals(rp.AreaId, State.Area.QualifiedId, StringComparison.Ordinal)
                    && runner.Rules.References.TryGetValue((campaign, departPath), out Definition? departEvt))
                {
                    runner.Chain.Run(departEvt, dice, facts);
                    if (State.Ended || runner.IsAwaitingInput())
                    {
                        break;
                    }
                }

                JsonElement nextStop = route[nextIdx];
                Definition destArea = runner.Rules.Reference(campaign, $"{partyPath}.route[{nextIdx}].area");
                JsonElement at = nextStop.GetProperty("at");
                int destX = at[0].GetInt32();
                int destY = at[1].GetInt32();
                int nextWait = nextStop.TryGetProperty("wait", out JsonElement wEl) ? Math.Max(1, wEl.GetInt32()) : 1;

                bool collidedWithPlayer = string.Equals(destArea.QualifiedId, State.Area.QualifiedId, StringComparison.Ordinal)
                    && destX == State.X
                    && destY == State.Y;
                if (collidedWithPlayer && FindAdjacentFreeCell(destArea, destX, destY) is (int adjX, int adjY))
                {
                    destX = adjX;
                    destY = adjY;
                }

                rp.AreaId = destArea.QualifiedId;
                rp.X = destX;
                rp.Y = destY;
                rp.RouteIndex = nextIdx;
                rp.WaitRemaining = nextWait;

                string arrivePath = $"{partyPath}.route[{nextIdx}].arrive";
                if (string.Equals(destArea.QualifiedId, State.Area.QualifiedId, StringComparison.Ordinal)
                    && runner.Rules.References.TryGetValue((campaign, arrivePath), out Definition? arriveEvt))
                {
                    runner.Chain.Run(arriveEvt, dice, facts);
                }

                if (collidedWithPlayer && !State.Ended && !runner.IsAwaitingInput())
                {
                    ActiveActor? actor = ActiveRoamingActorsInArea(State.Area).FirstOrDefault(a => a.Id == id);
                    if (actor is not null && actor.OnContact)
                    {
                        EngageRoamingActor(actor, dice, facts);
                    }
                }
            }
        }
    }

    private int FindNextEligibleStop(Definition campaign, string partyPath, JsonElement route, int currentIdx)
    {
        int count = route.GetArrayLength();
        for (int offset = 1; offset <= count; offset++)
        {
            int candidate = (currentIdx + offset) % count;
            JsonElement stop = route[candidate];
            if (!stop.TryGetProperty("when", out _) || runner.IsTrue(campaign, $"{partyPath}.route[{candidate}].when"))
            {
                return candidate;
            }
        }

        return -1;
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
        if (routeIndex is int ri && ri >= 0)
        {
            rp.RouteIndex = ri;
        }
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

        if (routeIndex is int ri && ri >= 0)
        {
            rp.RouteIndex = ri;
        }

        if (waitRemaining is int wr && wr >= 0)
        {
            rp.WaitRemaining = wr;
        }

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
        runner.Asking.SetActiveSpeaker(partyId, name, rp.Faction, partyId, State.Area, State.ElapsedSteps);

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
        runner.Asking.SetActiveSpeaker(actor.Id, actor.Name, actor.Faction, actor.RoamingPartyId, State.Area, State.ElapsedSteps);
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
            List<string> monsterIds = [];
            for (int m = 0; m < membersEl.GetArrayLength(); m++)
            {
                monsterIds.Add(runner.Rules.Reference(campaign, $"{partyPath}.members[{m}]").QualifiedId);
            }

            string monstersJson = string.Join(",", monsterIds.GroupBy(id => id).Select(g => $"{{\"monster\":\"{g.Key}\",\"count\":{g.Count()}}}"));
            string name = party.GetProperty("name").GetString()!;
            string encJson = $"{{\"type\":\"encounter\",\"id\":\"roaming_{partyId}\",\"name\":{JsonSerializer.Serialize(name, CoreJsonContext.Default.String)},\"monsters\":[{monstersJson}]}}";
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
                ["route_index"] = rp.RouteIndex,
                ["wait_remaining"] = rp.WaitRemaining,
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
