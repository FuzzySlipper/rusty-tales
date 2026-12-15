using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Grids;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Grids;
using RustyTales.Kernel.Random;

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

    public List<string> CarriedItems { get; set; } = [];

    public string? CurrencyId { get; set; }

    public decimal CurrencyAmount { get; set; }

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
                if (!Places.RoamingParties.TryGetValue(id, out RoamingPartyState? rp) || rp.Status != "roaming")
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

    internal bool EngageRoamingActor(ActiveActor actor, DiceRoller dice, List<PlayFact> facts)
    {
        runner.Asking.SetActiveSpeaker(actor.Id, actor.Name, actor.Faction, actor.RoamingPartyId, State.Area, State.ElapsedSteps);
        if (actor.Event is not null)
        {
            runner.Chain.Run(actor.Event, dice, facts);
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
            });
        }

        return list;
    }
}
