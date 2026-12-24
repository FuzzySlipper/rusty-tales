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
/// Where a party stands on its route and what it means to do next: the record of its group in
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

/// <summary>How parties with a route go round it, turn by turn.</summary>
public sealed partial class AreaActors
{
    /// <summary>Whether the player was already busy when the roaming turn being taken came round.</summary>
    private bool _playerBusyAtRoamingTurn;

    /// <summary>
    /// One group for each party with a route. It keeps the party's plan, which messages change, and wakes when the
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
            foreach (CharacterParty party in actors.State.Characters.AllCharacters.Parties)
            {
                actors.ScheduleRoute(party);
            }
        },
        "The parties that have a route, each a group under its party ID. Tales starts, stops and wakes them. The state is a party's plan: the route stop it is at, the turns until it leaves, and the stop it goes to then (the first from there whose `when` holds). A message changes next_stop, wait or both, null leaving one as it is, and gives the party no extra turn.");

    /// <summary>The stops of a party's route, or null when it has none.</summary>
    private static JsonElement? RouteOf(CharacterParty party) =>
        party.Definition is Definition definition && definition.Json.TryGetProperty("route", out JsonElement route) ? route : null;

    private int StopsOf(string id) => RouteOf(State.Characters.AllCharacters.FindParty(id)!)!.Value.GetArrayLength();

    private GroupState? RoamingGroup(string id) => State.Domains.Get(SimulationsSection.Instance).Find(Roaming.Id, id);

    /// <summary>The plan of a party with a route, or null for any other.</summary>
    internal RoamingPlan? PlanOf(CharacterParty party) => RouteOf(party) is not null && RoamingGroup(party.Id) is GroupState group ? RoamingPlan.Of(group.State) : null;

    /// <summary>Changes a party's plan at once, for what its own turn does.</summary>
    private void SetPlan(string id, RoamingPlan plan)
    {
        GroupState group = RoamingGroup(id)!;
        Groups.Revise(new CampaignContext(runner, null, []), group, plan.ToRecord(), group.NextMs);
    }

    /// <summary>The calendar time between one roaming turn and the next: <c>roaming_turn_minutes</c>, else an hour.</summary>
    private long RoamingTurnMs =>
        State.Campaign.Json.TryGetProperty("roaming_turn_minutes", out JsonElement minutes)
            ? Math.Max(1L, (long)Math.Round(minutes.GetDecimal() * runner.Calendar.MsPerMinute))
            : runner.Calendar.MsPerHour;

    /// <summary>
    /// Gives a party with a route its group if it has none, and starts or stops its turns, after anything that may have
    /// put it on the map, taken it off, or changed who is in it. A party that takes no turns keeps its plan.
    /// </summary>
    internal void ScheduleRoute(CharacterParty party)
    {
        CampaignContext context = new(runner, null, []);
        if (RouteOf(party) is not JsonElement route || runner.Parties.Find(party.Id) is null)
        {
            Groups.Stop(context, Roaming.Id, party.Id);
            return;
        }

        bool takesTurns = party.Together
            && runner.Claims.DirectorOf(party) is null
            && (party.Position is not null || party.Location is not null)
            && runner.Parties.Stands(party)
            && !(State.Campaign.Json.TryGetProperty("roaming_auto_advance", out JsonElement auto) && auto.ValueKind == JsonValueKind.False);
        long firstTurn = Groups.NextMark(context.CalendarMs, RoamingTurnMs);
        if (RoamingGroup(party.Id) is not GroupState group)
        {
            RoamingPlan plan = new(0, WaitAt(route[0]), 1 % route.GetArrayLength());
            Groups.Start(context, Roaming, party.Id, plan.ToRecord(), takesTurns ? firstTurn : null);
        }
        else if (takesTurns != group.NextMs is not null)
        {
            Groups.Revise(context, group, group.State, takesTurns ? firstTurn : null);
        }
    }

    private static int WaitAt(JsonElement stop) => stop.TryGetProperty("wait", out JsonElement wait) ? Math.Max(1, wait.GetInt32()) : 1;

    /// <summary>Gives every party with a route <paramref name="ticks"/> turns now, whatever the time is, until something needs the player.</summary>
    internal void AdvanceRoamingParties(int ticks, DiceRoller dice, List<PlayFact> facts)
    {
        for (int t = 0; t < ticks; t++)
        {
            foreach (CharacterParty party in State.Characters.AllCharacters.Parties.Where(party => RouteOf(party) is not null).ToList())
            {
                if (State.Ended || runner.IsAwaitingInput())
                {
                    return;
                }

                TakeRoamingTurn(party.Id, dice, facts);
            }
        }
    }

    /// <summary>
    /// One turn of one party with a route: the <c>roaming.turn</c> hook's, or else its next step along the route.
    /// The player may be busy already, in a fight that plays on or with what another party due at this
    /// moment brought; then this one still moves, its events wait, and it can't engage the player.
    /// </summary>
    private void TakeRoamingTurn(string id, DiceRoller dice, List<PlayFact> facts)
    {
        if (State.Ended
            || runner.Parties.Find(id) is not CharacterParty { Together: true } party
            || !runner.Parties.Stands(party)
            || runner.Claims.DirectorOf(party) is not null
            || RouteOf(party) is not JsonElement route
            || RoamingGroup(id) is not { SetAside: false })
        {
            return;
        }

        _playerBusyAtRoamingTurn = runner.IsAwaitingInput() || runner.PartyAway;
        try
        {
            if (!HookTakesRoamingTurn(party, dice, facts)
                && !State.Ended
                && party.OnRoute
                && party.Position is not null
                && (_playerBusyAtRoamingTurn || !runner.IsAwaitingInput()))
            {
                FollowRoute(party, route, dice, facts);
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
    private bool HookTakesRoamingTurn(CharacterParty party, DiceRoller dice, List<PlayFact> facts)
    {
        RoamingPlan plan = PlanOf(party)!;
        bool claimed = runner.Rules.Domains.TryAsk(
            RpgHooks.RoamingTurn,
            new CampaignContext(runner, dice, facts),
            new RoamingTurnQuery(
                party.Id,
                party.Name,
                [.. party.Members.Ids],
                runner.Parties.ActingLeader(party)?.Id ?? "",
                party.Position?.Area.QualifiedId ?? "",
                party.Position?.X ?? 0,
                party.Position?.Y ?? 0,
                party.Location ?? "",
                party.TargetLocation ?? "",
                party.OnRoute,
                plan.Stop,
                plan.Wait,
                plan.NextStop,
                State.Area.QualifiedId,
                State.X,
                State.Y,
                party.Position is CharacterPosition at && PlayerIsIn(at.Area.QualifiedId)),
            out RoamingTurnAnswer? answer);
        return answer is null ? claimed : answer.Handled == true;
    }

    /// <summary>Waits one more turn at this stop, or leaves it for the next one.</summary>
    private void FollowRoute(CharacterParty party, JsonElement route, DiceRoller dice, List<PlayFact> facts)
    {
        Definition definition = party.Definition!;
        RoamingPlan plan = PlanOf(party)!;
        if (plan.Wait > 1)
        {
            SetPlan(party.Id, plan with { Wait = plan.Wait - 1 });
            return;
        }

        int stop = Math.Clamp(plan.Stop, 0, route.GetArrayLength() - 1);
        if (FindEligibleStop(definition, route, plan.NextStop) is not int next)
        {
            return;
        }

        RunStopEvent(party, $"$.route[{stop}].depart", dice, facts);
        if (State.Ended || !party.OnRoute || party.Position is null || runner.Parties.Find(party.Id) is null)
        {
            return;
        }

        JsonElement nextStop = route[next];
        Definition destination = runner.Rules.Reference(definition, $"$.route[{next}].area");
        JsonElement at = nextStop.GetProperty("at");
        int x = at[0].GetInt32();
        int y = at[1].GetInt32();
        bool meetsPlayer = PlayerIsIn(destination.QualifiedId) && x == State.X && y == State.Y;
        if (meetsPlayer && FindAdjacentFreeCell(destination, x, y) is (int besideX, int besideY))
        {
            (x, y) = (besideX, besideY);
        }

        SetPlan(party.Id, new RoamingPlan(next, WaitAt(nextStop), (next + 1) % route.GetArrayLength()));
        runner.Parties.Place(party, new CharacterPosition(destination, x, y));
        RunStopEvent(party, $"$.route[{next}].arrive", dice, facts);
        if (meetsPlayer
            && !State.Ended
            && !runner.IsAwaitingInput()
            && Find(party.Id) is { OnContact: true } met)
        {
            Engage(met, dice, facts);
        }
    }

    /// <summary>Whether the player's party is in the area: on a journey it is in none.</summary>
    private bool PlayerIsIn(string areaId) => !runner.PartyAway && string.Equals(areaId, State.Area.QualifiedId, StringComparison.Ordinal);

    /// <summary>Runs a route stop's <c>depart</c> or <c>arrive</c> event if the player is there to see it, once they are free.</summary>
    private void RunStopEvent(CharacterParty party, string path, DiceRoller dice, List<PlayFact> facts)
    {
        if (party.Position is not CharacterPosition at || !PlayerIsIn(at.Area.QualifiedId) || runner.Rules.TryReference(party.Definition!, path) is not Definition evt)
        {
            return;
        }

        if (runner.IsWorldHeld())
        {
            State.PendingEvents.Add(new PendingEvent(evt));
        }
        else
        {
            runner.Chain.Run(evt, dice, facts);
        }
    }

    /// <summary>Keeps parties with a route still through a rest that lasts until <paramref name="untilMs"/>.</summary>
    internal void HoldRoamingTurnsUntil(long untilMs) => Places.RoamingHeldUntilMs = untilMs;

    /// <summary>The first stop from <paramref name="first"/> on, round the route, whose <c>when</c> holds.</summary>
    private int? FindEligibleStop(Definition party, JsonElement route, int first)
    {
        int count = route.GetArrayLength();
        for (int offset = 0; offset < count; offset++)
        {
            int candidate = (first + offset) % count;
            JsonElement stop = route[candidate];
            if (!stop.TryGetProperty("when", out _) || runner.IsTrue(party, $"$.route[{candidate}].when"))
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

    /// <summary>
    /// Has <paramref name="actor"/> speak to the player's party, running what talking to it runs. One who is hostile and
    /// has nothing to say fights instead. Returns whether either happened.
    /// </summary>
    internal bool Engage(ActiveActor actor, DiceRoller dice, List<PlayFact> facts)
    {
        runner.Asking.SetActiveSpeaker(actor.Character.Id, actor.Character.Name, actor.Character.Id, actor.Faction, actor.Party?.Id, State.Area, State.ElapsedSteps);
        if (actor.Event is not null)
        {
            runner.Asking.RunInSpeakerInteraction(() => runner.Chain.Run(actor.Event, dice, facts));
            runner.PartyStatus.EnsureEmptyPartyWipeFallback(State.Area, dice, facts);
            return true;
        }

        if (!actor.IsHostile)
        {
            return false;
        }

        Definition? combat = actor.Party?.Definition is Definition party ? runner.Rules.TryReference(party, "$.combat") : null;
        if ((combat ?? runner.Rules.OfType(DefinitionTypes.Combat).FirstOrDefault()) is not Definition fought)
        {
            return false;
        }

        if (runner.Fights.Opponents([actor.Id], out _) is not List<Character> opponents)
        {
            return false;
        }

        if (runner.Fights.StartFightWith(null, null, opponents, fought, dice, facts) is Definition next)
        {
            runner.Chain.Run(next, dice, facts);
        }

        return true;
    }

    /// <summary>Has the character or party with this ID start talking to the player's party, wherever it is. Returns why not, or null.</summary>
    internal string? Engage(string id, Definition? evt, DiceRoller dice, List<PlayFact> facts)
    {
        CharacterCollection characters = State.Characters.AllCharacters;
        Character? speaker = characters.Find(id);
        CharacterParty? party = speaker?.Party ?? characters.FindParty(id);
        speaker ??= party is null ? null : runner.Parties.ActingLeader(party);
        if (speaker is null)
        {
            return $"no character or party has the ID '{id}'.";
        }

        if (State.Party.Contains(speaker))
        {
            return $"{speaker.Name} is one of the player's own.";
        }

        if (_playerBusyAtRoamingTurn || runner.IsAwaitingInput())
        {
            return $"{speaker.Name} finds the party busy.";
        }

        Definition? opened = evt
            ?? (party?.Definition is Definition definition ? runner.Rules.TryReference(definition, "$.talk") : null)
            ?? Services.TalkOf(runner.Rules, speaker);
        if (opened is null)
        {
            return $"{speaker.Name} has nothing to say; give an event.";
        }

        runner.Asking.SetActiveSpeaker(speaker.Id, speaker.Name, speaker.Id, speaker.Faction, party?.Id, State.Area, State.ElapsedSteps);
        runner.Asking.RunInSpeakerInteraction(() => runner.Chain.Run(opened, dice, facts));
        runner.PartyStatus.EnsureEmptyPartyWipeFallback(State.Area, dice, facts);
        return null;
    }
}
