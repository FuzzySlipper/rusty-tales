using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Core.Domains;

/// <summary>What <c>set_service</c> has changed of one service of a character, where its definition said otherwise.</summary>
public sealed record ServiceChange(bool? On = null, string? Stock = null, string? Till = null);

/// <summary>One thing a character does for others, as it is now.</summary>
/// <param name="Stock">Where its goods are kept (see <see cref="Goods"/>), or null when it has only what its event lists.</param>
/// <param name="Till">Where its money is kept, or null when nobody counts it.</param>
internal sealed record Service(string Id, string Name, Definition Event, bool On, string? Stock, string? Till);

/// <summary>The services of characters: their definitions' <c>services</c> with what play has changed.</summary>
internal static class Services
{
    /// <summary>The service that talking to someone gives.</summary>
    public const string Talk = "talk";

    private const string Offers = "$.services.offers";

    /// <summary>The definition's <c>services</c> block.</summary>
    public static ObjectKind Kind { get; } = new(
    [
        new("talk", new ReferenceKind("event"), false, "The event or scene that talking to it runs. Without it, talking runs the first of its offers that is on."),
        new("offers", new MapKind(new TextKind(), new ObjectKind(
        [
            new("event", new ReferenceKind("event"), true, "The event or scene the service is, such as a shop. Its conversation can lead there too: a shop opened while talking to it is this service."),
            new("name", new TextKind(), false, "What the player sees it called; without it, its ID here."),
            new("on", new BooleanKind(), false, "false: it doesn't offer this until set_service turns it on (default true)."),
            new("stock", new TextKind(), false, "For a shop: where its goods are kept. The shop sells what is there, and puts what it buys there. " + Goods.Forms + " Without it, the shop has what its event lists."),
            new("till", new TextKind(), false, "For a shop: where its money is kept, in the same forms; without it, where its stock is. What it earns goes there, and it can't pay more than there is."),
        ])), false, "What else it does for others, by an ID of your own, for example { \"trade\": { \"event\": \"forge_shop\", \"stock\": \"object:counter\" } }. Two people can keep one counter: what is sold there is gone for both."),
    ]);

    /// <summary>What <paramref name="who"/> offers besides talking, on or off, in the order written.</summary>
    public static List<Service> OffersOf(RuleSet rules, Character who)
    {
        List<Service> services = [];
        if (who.Template is not Definition definition || !definition.TryGet("services.offers", out JsonElement offers))
        {
            return services;
        }

        foreach (JsonProperty offer in offers.EnumerateObject())
        {
            ServiceChange? change = who.Services.GetValueOrDefault(offer.Name);
            string? stock = change?.Stock ?? Kept("stock");
            services.Add(new Service(
                offer.Name,
                offer.Value.TryGetProperty("name", out JsonElement name) ? name.GetString()! : offer.Name,
                rules.Reference(definition, $"{Offers}.{offer.Name}.event"),
                change?.On ?? !(offer.Value.TryGetProperty("on", out JsonElement on) && !on.GetBoolean()),
                stock,
                change?.Till ?? Kept("till") ?? stock));

            string? Kept(string field) => offer.Value.TryGetProperty(field, out JsonElement place)
                ? Goods.PlaceOf(rules, place.GetString()!, definition.Module, rules.TryReference(definition, "$.position.area"), who.Id, out _)
                : null;
        }

        return services;
    }

    /// <summary>Whether talking to <paramref name="who"/> hasn't been turned off.</summary>
    public static bool Talks(Character who) => who.Services.GetValueOrDefault(Talk)?.On != false;

    /// <summary>What talking to <paramref name="who"/> runs, or null.</summary>
    public static Definition? TalkOf(RuleSet rules, Character who) =>
        Talks(who) && who.Template is Definition definition && rules.TryReference(definition, "$.services.talk") is Definition talk
            ? talk
            : OffersOf(rules, who).Find(service => service.On)?.Event;

    /// <summary>The service of <paramref name="who"/> that <paramref name="opened"/> is, one that is on before one that isn't, or null.</summary>
    public static Service? Opening(RuleSet rules, Character who, Definition opened) =>
        OffersOf(rules, who).Where(service => service.Event == opened).OrderBy(service => service.On ? 0 : 1).FirstOrDefault();

    /// <summary>Does a <c>set_service</c> operation. Returns what is wrong, or null.</summary>
    public static string? Set(CampaignRunner runner, JsonElement operation, List<PlayFact> facts)
    {
        string id = operation.GetProperty("character").GetString()!;
        if (runner.State.Characters.AllCharacters.Find(id) is not Character who)
        {
            return $"no character has the ID '{id}'.";
        }

        string service = operation.GetProperty("service").GetString()!;
        bool talk = service == Talk && who.Template is Definition definition && definition.TryGet("services.talk", out _);
        List<Service> offers = OffersOf(runner.Rules, who);
        if (!talk && !offers.Exists(offer => offer.Id == service))
        {
            return offers.Count == 0
                ? $"{who.Name} has no services in its definition."
                : $"{who.Name} has no service '{service}'; it has {string.Join(", ", offers.Select(offer => offer.Id))}.";
        }

        ServiceChange change = who.Services.GetValueOrDefault(service) ?? new ServiceChange();
        if (operation.TryGetProperty("on", out JsonElement on))
        {
            change = change with { On = on.GetBoolean() };
        }

        foreach (string field in (string[])["stock", "till"])
        {
            if (!operation.TryGetProperty(field, out JsonElement given))
            {
                continue;
            }

            string? place = Goods.PlaceOf(runner.Rules, given.GetString()!, runner.State.Campaign.Module, runner.State.Area, who.Id, out string? problem);
            if (place is null || Goods.At(runner, place) is null)
            {
                return problem ?? $"{field}: nothing is kept at \"{given.GetString()}\".";
            }

            change = field == "stock" ? change with { Stock = place } : change with { Till = place };
        }

        who.Services[service] = change;
        bool offered = talk ? change.On != false : OffersOf(runner.Rules, who).Exists(offer => offer.Id == service && offer.On);
        facts.Add(new ServiceSetFact(who.Id, who.Name, service, offered, change.Stock, change.Till));
        return null;
    }

    /// <summary>Checks that services keep their goods where goods can be kept.</summary>
    public static void Check(IDefinitionLookup definitions, Action<ModuleDiagnostic> report)
    {
        RuleSet rules = CampaignContext.RulesOf(definitions);
        foreach (Definition definition in rules.OfType(DefinitionTypes.Character))
        {
            if (!definition.TryGet("services.offers", out JsonElement offers))
            {
                continue;
            }

            foreach (JsonProperty offer in offers.EnumerateObject())
            {
                string path = $"{Offers}.{offer.Name}";
                if (offer.Name == Talk)
                {
                    Error(definition, path, "talk is services.talk; give this service an ID of its own.");
                }

                foreach (string field in (string[])["stock", "till"])
                {
                    if (!offer.Value.TryGetProperty(field, out JsonElement place))
                    {
                        continue;
                    }

                    if (rules.TryReference(definition, $"{path}.event") is Definition opened && opened.Json.GetProperty("kind").GetString() != ShopDomain.Kind.Name)
                    {
                        Error(definition, $"{path}.{field}", $"Only a shop event has a {field}, and {opened.QualifiedId} isn't one.");
                    }
                    else if (Goods.PlaceOf(rules, place.GetString()!, definition.Module, rules.TryReference(definition, "$.position.area"), "someone", out string? problem) is null)
                    {
                        Error(definition, $"{path}.{field}", problem!);
                    }
                }
            }
        }

        void Error(Definition definition, string path, string message)
        {
            (string module, string file, string at) = definition.DiagnosticLocation(path);
            report(new ModuleDiagnostic("character.services", message, module, file, at));
        }
    }

    public static ScriptRecord OfferInfo { get; } = new(
        "CharacterService",
        "Something a character does for others.",
        [
            new("id", ExprType.Text, "Its ID in the character's services: \"talk\", or one of its offers."),
            new("name", ExprType.Text, "What the player sees it called."),
            new("event", ExprType.Text, "The event or scene it runs."),
            new("on", ExprType.Boolean, "Whether the character offers it now."),
            new("stock", ExprType.Text, "Where a shop's goods are kept, as items_in() takes it; null when it has only what its event lists.", Nullable: true),
            new("till", ExprType.Text, "Where a shop's money is kept, as balance_at() takes it, or null.", Nullable: true),
        ]);

    public static CharacterView View { get; } = new(
        "services",
        "CharacterServices",
        "What it does for others.",
        [
            new(ScriptField.RecordOf("all", OfferInfo, "Its services, whether it offers them now or not.", list: true), (context, id) =>
            {
                CampaignContext campaign = CampaignContext.Of(context);
                Character who = campaign.Campaign.Characters.AllCharacters.Find(id)!;
                List<Service> all = OffersOf(campaign.Rules, who);
                if (who.Template is Definition definition && campaign.Rules.TryReference(definition, "$.services.talk") is Definition talk)
                {
                    all.Insert(0, new Service(Talk, Talk, talk, Talks(who), null, null));
                }

                return ScriptArg.Records(all.Select(service => (IReadOnlyList<(string, ScriptArg)>)
                [
                    ("id", ScriptArg.Of(service.Id)),
                    ("name", ScriptArg.Of(service.Name)),
                    ("event", ScriptArg.Of(service.Event.QualifiedId)),
                    ("on", ScriptArg.Of(service.On)),
                    ("stock", service.Stock is string stock ? ScriptArg.Of(stock) : ScriptArg.Null),
                    ("till", service.Till is string till ? ScriptArg.Of(till) : ScriptArg.Null),
                ]));
            }),
        ],
        (context, id) => CampaignContext.Of(context).Campaign.Characters.AllCharacters.Find(id)?.Template?.TryGet("services", out _) == true);
}

/// <summary>A character's service was turned on or off, or its goods or money are kept somewhere else.</summary>
public sealed record ServiceSetFact(string Character, string Name, string Service, bool On, string? Stock, string? Till) : PlayFact
{
    public override string Kind => "service_set";

    public override string Describe() => $"{Name} {(On ? "offers" : "no longer offers")} {Service}.";
}
