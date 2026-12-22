using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Random;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>
/// The temple: an event kind that opens it, serve while it is open, the open
/// temple saved in its section, and its fact.
/// </summary>
public sealed class TempleDomain : ITalesDomain
{
    /// <summary>The open temple, saved.</summary>
    public static OpenEventSection Section { get; } = new("temple", "temple");

    /// <summary>The temple event kind.</summary>
    public static DefinitionType Kind { get; } = new(
        "temple",
        "Offers priced services on a chosen party member. Waits for serve <service> <member> or leave.",
        [
            new("text", new TextKind(), true, "The greeting."),
            new("leave_text", new TextKind(), false, "Optional text said when the player leaves (defaults to \"The party leaves the temple.\")."),
            new("busy_text", new TextKind(), false, "Optional refusal when another command is used before leaving (defaults to the temple wording)."),
            new("services", new ListKind(new ObjectKind(
            [
                new("label", new TextKind(), true, "The service name."),
                new("cost", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Campaign | Roots.Area), true, "Amount charged in the named currency; may read the chosen character as self and campaign variables. Must evaluate to a nonnegative number."),
                new("currency", new ReferenceKind("currency"), true, "Currency charged for this service."),
                new("operations", new ListKind(new OperationKind(Roots.Self | Roots.Campaign | Roots.Area, ["heal", "revive", "apply_condition", "remove_condition", "identify", "uncurse", "alter_stat", "alter_level", "check", "if"])), true, "Operations on the chosen character (including check/if branches and alter_stat/alter_level); heal requires a track and to/by, if given, must be self."),
            ])), true, "Services in order, numbered from 1."),
            EventTypes.Next, EventTypes.Picture, EventTypes.Sound, EventTypes.Music,
        ],
        """{ "type": "event", "id": "temple", "kind": "temple", "text": "Welcome.", "services": [{ "label": "Healing", "cost": "10", "currency": "classic:gold", "operations": [{ "op": "heal", "track": "classic:hit_points", "amount": "1d8" }] }] }""");

    public string Id => "temple";

    public string Description => "Temples: the temple event kind, serve while one is open, and the open temple in saves.";

    /// <summary>The open temple of a running campaign.</summary>
    public static OpenEvent StateOf(DomainState state) => state.Get(Section);

    public void Register(DomainRegistration domain)
    {
        domain.Kind(new DefinitionKind("event", Kind, Open));
        domain.StateSection(Section);
        domain.Command(new ServeCommand());
        domain.Gate(new CommandGate(
            "temple",
            "Temple",
            ["serve"],
            Refusal,
            state => StateOf(state).Open,
            state => StateOf(state).Open = null,
            Leave,
            context => Show(CampaignContext.Of(context))));
        domain.Fact("temple", "An open temple's services and what each costs for each party member.");
        domain.ProjectionSlice(new ProjectionSlice(
            "temple",
            context => ProjectTemple(CampaignContext.Of(context)),
            ScriptType: "{ readonly text: string; readonly services: readonly ({ readonly number: number; readonly label: string; readonly currency: string; readonly prices: readonly number[]; })[]; } | null"));
    }

    private static JsonNode? ProjectTemple(CampaignContext campaign)
    {
        if (campaign.Runner.Temple.Snapshot() is not TempleFact temple)
        {
            return null;
        }

        return new JsonObject
        {
            ["text"] = temple.Text,
            ["services"] = new JsonArray(temple.Services.Select(service => (JsonNode)new JsonObject
            {
                ["number"] = service.Number,
                ["label"] = service.Label,
                ["currency"] = service.Currency.QualifiedId,
                ["prices"] = new JsonArray(service.Prices.Select(price => (JsonNode)JsonValue.Create(price)!).ToArray()),
            }).ToArray()),
        };
    }

    private static string Refusal(DomainContext context)
    {
        if (StateOf(context.State).Open is Definition temple
            && temple.Json.TryGetProperty("busy_text", out JsonElement busy)
            && busy.ValueKind == JsonValueKind.String)
        {
            return busy.GetString()!;
        }

        return "leave the temple first, or use serve <service> <member>.";
    }

    private static IDefinition? Open(DomainContext context, IDefinition evt)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        StateOf(context.State).Open = (Definition)evt;
        context.Emit(campaign.Runner.Temple.Snapshot()!);
        return null;
    }

    private static void Leave(DomainContext context)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        campaign.Runner.Temple.LeaveTemple(campaign.Dice, campaign.FactSink);
        campaign.EnsureEmptyPartyWipeFallback();
    }

    private static void Show(CampaignContext context)
    {
        if (context.Runner.Temple.Snapshot() is TempleFact temple)
        {
            context.Emit(temple);
        }
    }

    private sealed class ServeCommand : Command<(int Service, int Member)>
    {
        public override string Verb => "serve";

        public override IReadOnlyList<string> Syntax => ["serve <service> <member>"];

        public override string Description => "Pays the open temple for service n on a party member.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (int Service, int Member) payload)
        {
            payload = default;
            if (words.Count == 3 && int.TryParse(words[1], out int service) && CampaignRunner.TryResolveMemberToken(CampaignContext.Of(context).Campaign.Party, words[2], out int patient))
            {
                payload = (service, patient);
                return true;
            }

            return false;
        }

        public override void Run(DomainContext context, (int Service, int Member) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Temple.Serve(payload.Service, payload.Member, campaign.Dice, campaign.FactSink);
        }
    }
}

public sealed record TempleOffer(int Number, string Label, Definition Currency, IReadOnlyList<decimal> Prices);

public sealed record TempleFact(string Text, IReadOnlyList<TempleOffer> Services) : PlayFact
{
    public override string Kind => "temple";

    public override string Describe() => $"{Text} {string.Join("  ", Services.Select(service => $"[{service.Number}] {service.Label}: {string.Join(", ", service.Prices.Select((price, member) => $"member {member + 1} {N(price)} {service.Currency.Name.ToLowerInvariant()}"))}"))}. Commands: serve <service> <member>, leave.";
}
