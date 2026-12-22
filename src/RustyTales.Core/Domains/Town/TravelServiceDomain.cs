using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>
/// Costed, scheduled fare-route travel services (stables, docks, carriages, airships):
/// opens a travel service event offering one or more fare routes gated by optional
/// weekday schedules, campaign guards, and opening hours; <c>board &lt;n|id&gt;</c>
/// pays the fare and sets out on a <see cref="Journey"/>, which passes the route's travel days
/// and then moves the party to the destination area and entry.
/// </summary>
public sealed class TravelServiceDomain : ITalesDomain
{
    public static OpenEventSection Section { get; } = new("travel_service", "travel_service");

    public static DefinitionType Kind { get; } = new(
        "travel_service",
        "A town travel service (stables, docks, coach, airship) offering scheduled, costed fare routes to other areas. Waits for board <n|id> or leave.",
        [
            new("text", new TextKind(), true, "The stablemaster or captain's greeting."),
            new("routes", new ListKind(new ObjectKind(
            [
                new("id", new TextKind(), true, "Short route ID used by `board <id>`."),
                new("label", new TextKind(), true, "Human-readable destination label."),
                new("area", new ReferenceKind("area"), true, "Destination area (module:id)."),
                new("entry", new TextKind(), true, "Destination entry name in that area."),
                new("cost", new NumberKind(), true, "Fare cost (nonnegative number)."),
                new("currency", new ReferenceKind("currency"), true, "Currency the fare is paid in."),
                new("days", new NumberKind(), true, "Travel time in fictional campaign days (jumps the unified game clock)."),
                new("days_of_week", new ListKind(new TextKind()), false, "Optional weekday names (matching calendar.weekdays, e.g. [\"Monday\", \"Wednesday\", \"Friday\"]) on which this route departs; omit for daily service."),
                new("when", EventTypes.Guard, false, "Optional campaign condition; route is only offered while it holds."),
                new("text", new TextKind(), false, "Optional departure narration."),
                .. Journeys.OnTheWay,
            ])), true, "Scheduled fare routes offered by this travel service."),
            EventTypes.Next,
            EventTypes.Picture,
            EventTypes.Sound,
            EventTypes.Music,
        ],
        """{ "type": "event", "id": "harbor_docks", "kind": "travel_service", "text": "Ships sail on the tide.", "opening_hours": { "open": 6, "close": 20 }, "routes": [ { "id": "mist", "label": "Mist Isle", "area": "mist_isle", "entry": "dock", "cost": 250, "currency": "gold", "days": 2, "days_of_week": ["Monday", "Wednesday", "Friday"] } ] }""");

    public string Id => "travel_service";

    public string Description => "Scheduled, costed fare-route travel services (stables, docks, carriages) with board <n|id> and unified clock jumps.";

    public static OpenEvent StateOf(DomainState state) => state.Get(Section);

    public void Register(DomainRegistration domain)
    {
        domain.Kind(new DefinitionKind("event", Kind, Open));
        domain.StateSection(Section);
        domain.SetCheck("event.travel_service", Check);
        domain.Command(new BoardCommand());
        domain.Gate(new CommandGate(
            "travel_service",
            "Travel Service",
            ["board"],
            _ => "leave the travel service first, or use board <n|id>.",
            state => StateOf(state).Open,
            state => StateOf(state).Open = null,
            Leave,
            context => Show(CampaignContext.Of(context))));
        domain.Fact("travel_service", "Available fare routes, prices, schedules, and travel days at an open travel service.");
        domain.Fact("fare_traveled", "The party paid a fare and traveled a scheduled route to another area.");
        domain.ProjectionSlice(new ProjectionSlice("travel_service", context => Snapshot(CampaignContext.Of(context))?.Project()));
    }

    public static TravelServiceFact? Snapshot(CampaignContext context)
    {
        if (StateOf(context.State).Open is not Definition service)
        {
            return null;
        }

        RuleSet rules = context.Rules;
        CampaignState state = context.Campaign;
        CalendarConfig calendar = CalendarConfig.Of(rules);
        CalendarDate today = calendar.DateAt(state.Time.GameMs);
        string todayWeekday = today.WeekdayName;

        List<TravelRouteOffer> offers = [];
        JsonElement routes = service.Json.GetProperty("routes");
        for (int i = 0; i < routes.GetArrayLength(); i++)
        {
            JsonElement route = routes[i];
            if (route.TryGetProperty("when", out _) && !context.Runner.Evaluate(service, $"$.routes[{i}].when", null).Boolean)
            {
                continue;
            }

            string routeId = route.GetProperty("id").GetString()!;
            string label = route.GetProperty("label").GetString()!;
            Definition destArea = rules.Reference(service, $"$.routes[{i}].area");
            string entry = route.GetProperty("entry").GetString()!;
            decimal cost = route.GetProperty("cost").GetDecimal();
            Definition currency = rules.Reference(service, $"$.routes[{i}].currency");
            decimal days = route.GetProperty("days").GetDecimal();
            List<string> schedule = ReadSchedule(route);
            bool departsToday = schedule.Count == 0
                || schedule.Any(day => string.Equals(day, todayWeekday, StringComparison.OrdinalIgnoreCase));
            string? narration = route.TryGetProperty("text", out JsonElement textEl) ? textEl.GetString() : null;

            offers.Add(new TravelRouteOffer(
                offers.Count + 1,
                routeId,
                label,
                destArea,
                entry,
                cost,
                currency,
                days,
                schedule,
                departsToday,
                narration,
                i));
        }

        IReadOnlyDictionary<Definition, decimal> balances = CampaignRunner.Located(service, "$", () => CurrencyLedger.Snapshot(state.Party, rules));
        return new TravelServiceFact(
            service.Json.GetProperty("text").GetString()!,
            todayWeekday,
            today.Formatted,
            balances,
            offers);
    }

    private static List<string> ReadSchedule(JsonElement route)
    {
        List<string> schedule = [];
        if (route.TryGetProperty("days_of_week", out JsonElement dowEl) && dowEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in dowEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is string name && !string.IsNullOrWhiteSpace(name))
                {
                    schedule.Add(name.Trim());
                }
            }
        }

        return schedule;
    }

    private static void Check(IDefinitionLookup definitions, Action<ModuleDiagnostic> report)
    {
        RuleSet rules = CampaignContext.RulesOf(definitions);
        CalendarConfig calendar = CalendarConfig.Of(rules);
        HashSet<string> validWeekdays = new(calendar.Weekdays, StringComparer.OrdinalIgnoreCase);

        void Error(Definition definition, string rule, string path, string message)
        {
            (string module, string file, string jsonPath) = definition.DiagnosticLocation(path);
            report(new ModuleDiagnostic(rule, message, module, file, jsonPath));
        }

        foreach (Definition evt in rules.OfType(DefinitionTypes.Event).Where(e => e.Json.GetProperty("kind").GetString() == Kind.Name))
        {
            JsonElement routes = evt.Json.GetProperty("routes");
            if (routes.GetArrayLength() == 0)
            {
                Error(evt, "event.travel_service.routes", "$.routes", "A travel_service event needs at least one route.");
                continue;
            }

            HashSet<string> seenIds = new(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < routes.GetArrayLength(); i++)
            {
                JsonElement route = routes[i];
                string routePath = $"$.routes[{i}]";
                string routeId = route.GetProperty("id").GetString()!;
                if (!seenIds.Add(routeId))
                {
                    Error(evt, "event.travel_service.duplicate-route", $"{routePath}.id", $"Duplicate travel route id '{routeId}'.");
                }

                if (!route.GetProperty("cost").TryGetDecimal(out decimal cost) || cost < 0)
                {
                    Error(evt, "event.travel_service.cost", $"{routePath}.cost", "Route cost must be a nonnegative number.");
                }

                if (!route.GetProperty("days").TryGetDecimal(out decimal days) || days < 0)
                {
                    Error(evt, "event.travel_service.days", $"{routePath}.days", "Route travel days must be a nonnegative number.");
                }

                if (rules.References.TryGetValue((evt, $"{routePath}.area"), out Definition? destArea))
                {
                    string entry = route.GetProperty("entry").GetString()!;
                    if (!destArea.Json.TryGetProperty("entries", out JsonElement entries) || !entries.TryGetProperty(entry, out _))
                    {
                        Error(evt, "event.travel_service.entry", $"{routePath}.entry", $"Destination area '{destArea.QualifiedId}' has no entry '{entry}'.");
                    }
                }

                Journeys.CheckStop(rules, evt, routePath, route, (path, message) => Error(evt, "event.travel_service.entry", path, message));

                if (route.TryGetProperty("days_of_week", out JsonElement dowEl) && dowEl.ValueKind == JsonValueKind.Array)
                {
                    for (int d = 0; d < dowEl.GetArrayLength(); d++)
                    {
                        string dayName = dowEl[d].GetString() ?? "";
                        if (!validWeekdays.Contains(dayName))
                        {
                            Error(evt, "event.travel_service.weekday", $"{routePath}.days_of_week[{d}]",
                                $"'{dayName}' is not a weekday in the campaign calendar ({string.Join(", ", calendar.Weekdays)}).");
                        }
                    }
                }
            }
        }
    }

    private static IDefinition? Open(DomainContext context, IDefinition evt)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        StateOf(context.State).Open = (Definition)evt;
        Show(campaign);
        return null;
    }

    private static void Show(CampaignContext context)
    {
        if (Snapshot(context) is TravelServiceFact fact)
        {
            context.Emit(fact);
        }
    }

    private static void Leave(DomainContext context)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        OpenEvent state = StateOf(context.State);
        Definition service = state.Open!;
        state.Open = null;
        context.Emit(new TextFact("The party leaves the travel service."));
        if (campaign.Next(service, "$.next") is Definition next)
        {
            campaign.RunChain(next);
        }

        campaign.EnsureEmptyPartyWipeFallback();
    }

    private sealed class BoardCommand : Command<string>
    {
        public override string Verb => "board";

        public override IReadOnlyList<string> Syntax => ["board <n|id>"];

        public override string Description => "Pays the fare and boards a scheduled route offered by the open travel service.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out string payload)
        {
            payload = "";
            if (words.Count != 2)
            {
                return false;
            }

            payload = words[1];
            return true;
        }

        public override string? Refusal(DomainContext context, string payload) =>
            StateOf(context.State).Open is null ? "board can only be used at an open travel service." : null;

        public override void Run(DomainContext context, string payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            OpenEvent openState = StateOf(context.State);
            if (openState.Open is not Definition service)
            {
                context.Emit(new RefusedFact("there is no travel service open."));
                return;
            }

            TravelServiceFact snapshot = Snapshot(campaign)!;
            TravelRouteOffer? chosen = int.TryParse(payload, NumberStyles.Integer, CultureInfo.InvariantCulture, out int num)
                ? snapshot.Routes.FirstOrDefault(r => r.Number == num)
                : snapshot.Routes.FirstOrDefault(r =>
                    string.Equals(r.Id, payload, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(r.Label, payload, StringComparison.OrdinalIgnoreCase));

            if (chosen is null)
            {
                context.Emit(new RefusedFact($"'{payload}' is not an offered route; use status to see available routes."));
                return;
            }

            if (!chosen.DepartsToday)
            {
                context.Emit(new RefusedFact($"{chosen.Label} only departs on {string.Join(", ", chosen.DaysOfWeek)} (today is {snapshot.Weekday})."));
                return;
            }

            string routePath = $"$.routes[{chosen.Index}]";
            (JourneyStop? stop, JourneyGuard? arriveWhen, Definition? closed) = campaign.Runner.Journeys.ReadOnTheWay(
                service,
                routePath,
                service.Json.GetProperty("routes")[chosen.Index]);
            Journey journey = new(
                campaign.Campaign.Area,
                chosen.DestinationArea,
                chosen.Entry,
                chosen.Days,
                chosen.Currency.QualifiedId,
                chosen.Cost,
                Route: (chosen.Id, chosen.Label),
                Stop: stop,
                ArriveWhen: arriveWhen,
                Closed: closed);
            if (campaign.Runner.Journeys.Refusal(journey) is string refusal)
            {
                context.Emit(new RefusedFact(refusal));
                return;
            }

            if (chosen.Cost > 0 && !campaign.Runner.Temple.CanPay(service, $"Travel to {chosen.Label}", chosen.Currency, chosen.Cost, campaign.FactSink))
            {
                return;
            }

            if (chosen.Cost > 0)
            {
                CurrencyLedger.Pay(campaign.Campaign.Party, chosen.Currency.Id, chosen.Cost, campaign.Rules.CurrencyExchange);
            }

            openState.Open = null;
            if (!string.IsNullOrWhiteSpace(chosen.Narration))
            {
                context.Emit(new TextFact(chosen.Narration));
            }

            campaign.Runner.UndertakeCommand(journey, campaign.Runner.Calendar.DaysToGameMs(chosen.Days), campaign.Dice, campaign.FactSink);
        }
    }
}

public sealed record TravelRouteOffer(
    int Number,
    string Id,
    string Label,
    Definition DestinationArea,
    string Entry,
    decimal Cost,
    Definition Currency,
    decimal Days,
    IReadOnlyList<string> DaysOfWeek,
    bool DepartsToday,
    string? Narration = null,
    int Index = 0);

public sealed record TravelServiceFact(
    string Text,
    string Weekday,
    string Date,
    IReadOnlyDictionary<Definition, decimal> Balances,
    IReadOnlyList<TravelRouteOffer> Routes) : PlayFact
{
    public override string Kind => "travel_service";

    public override string Describe()
    {
        string list = Routes.Count == 0
            ? "none"
            : string.Join("  ", Routes.Select(r =>
            {
                string sched = r.DaysOfWeek.Count == 0 ? "daily" : string.Join("/", r.DaysOfWeek);
                string avail = r.DepartsToday ? "" : " (not today)";
                return $"[{r.Number}] {r.Label} ({r.Id}): {N(r.Cost)} {r.Currency.Name.ToLowerInvariant()}, {N(r.Days)}d, {sched}{avail}";
            }));
        return $"{Text} ({Weekday}, {Date}). Routes: {list}. Commands: board <n|id>, leave.";
    }

    public JsonObject Project() => new()
    {
        ["text"] = Text,
        ["weekday"] = Weekday,
        ["date"] = Date,
        ["routes"] = new JsonArray(Routes.Select(r => (JsonNode)new JsonObject
        {
            ["number"] = r.Number,
            ["id"] = r.Id,
            ["label"] = r.Label,
            ["area"] = r.DestinationArea.QualifiedId,
            ["entry"] = r.Entry,
            ["cost"] = r.Cost,
            ["currency"] = r.Currency.Name.ToLowerInvariant(),
            ["days"] = r.Days,
            ["days_of_week"] = new JsonArray(r.DaysOfWeek.Select(d => (JsonNode)JsonValue.Create(d)!).ToArray()),
            ["schedule"] = r.DaysOfWeek.Count == 0 ? "Daily" : string.Join(", ", r.DaysOfWeek),
            ["departs_today"] = r.DepartsToday,
        }).ToArray()),
    };
}

public sealed record FareTraveledFact(
    string RouteId,
    string Label,
    string DestinationArea,
    string Entry,
    decimal Days,
    decimal Cost,
    Definition Currency) : PlayFact
{
    public override string Kind => "fare_traveled";

    public override (string Key, object Value)? Details => ("fareTraveled", new
    {
        routeId = RouteId,
        label = Label,
        area = DestinationArea,
        entry = Entry,
        days = Days,
        cost = Cost,
        currency = Currency.Id,
    });

    public override string Describe() =>
        $"Traveled to {Label} in {N(Days)} day(s) for {N(Cost)} {Currency.Name.ToLowerInvariant()}.";
}
