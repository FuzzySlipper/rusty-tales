using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>
/// Where an event chain waits for the player to choose: a menu's option, or
/// the member who makes a check or pays. At most one waits.
/// </summary>
public sealed class ChainChoice
{
    /// <summary>A menu event waiting for its option.</summary>
    public Definition? Menu { get; set; }

    /// <summary>A member-chosen check event waiting for the member who makes it.</summary>
    public Definition? Check { get; set; }

    /// <summary>A member-chosen pay event waiting for the member who pays.</summary>
    public Definition? Pay { get; set; }

    /// <summary>Whether any choice waits.</summary>
    public bool Waiting => Menu is not null || Check is not null || Pay is not null;
}

/// <summary>
/// An event chain's choices: the menu and pay event kinds, a member-chosen
/// check's wait, and the <c>choose</c> command that answers them.
/// </summary>
public sealed class ChoicesDomain : ITalesDomain
{
    /// <summary>The waiting choice, saved.</summary>
    public static ChoiceSection Section { get; } = new();

    public string Id => "choices";

    public string Description => "An event chain's choices: menus, a check or payment whose member the player picks, and choose.";

    /// <summary>The waiting choice.</summary>
    public static ChainChoice StateOf(DomainState state) => state.Get(Section);

    /// <summary>The waiting choice, or null when the module set leaves this domain out.</summary>
    public static ChainChoice? Find(DomainState state) => state.Find(Section);

    /// <summary>Whether <paramref name="domains"/> has this domain.</summary>
    public static bool IsIn(DomainRegistry domains) => domains.Sections.Contains(Section);

    public void Register(DomainRegistration domain)
    {
        domain.StateSection(Section);
    }
}

/// <summary>
/// <c>{ "menu"?: event, "check"?: event, "pay"?: event }</c>, at most one of
/// them. An event the modules no longer have, or that is no longer of its
/// kind, is dropped with a warning and the chain no longer waits there.
/// </summary>
public sealed class ChoiceSection : StateSection<ChainChoice>
{
    private static readonly string[] Fields = ["menu", "check", "pay"];

    public override string Id => "choice";

    public override int Version => 1;

    public override ChainChoice Create() => new();

    public override void Write(Utf8JsonWriter writer, ChainChoice state)
    {
        if (state.Menu is Definition menu)
        {
            writer.WriteString("menu", menu.QualifiedId);
        }

        if (state.Check is Definition check)
        {
            writer.WriteString("check", check.QualifiedId);
        }

        if (state.Pay is Definition pay)
        {
            writer.WriteString("pay", pay.QualifiedId);
        }
    }

    public override ChainChoice Read(JsonElement json, StateReadContext context)
    {
        ChainChoice choice = new();
        if (json.ValueKind != JsonValueKind.Object)
        {
            context.Error("$", "The choice state must be an object { \"menu\"?, \"check\"?, \"pay\"? }.");
            return choice;
        }

        foreach (JsonProperty property in json.EnumerateObject().Where(property => !Fields.Contains(property.Name)))
        {
            context.Error($"$.{property.Name}", $"'{property.Name}' is not a choice field. Fields: {string.Join(", ", Fields)}.");
        }

        if (json.EnumerateObject().Count(property => Fields.Contains(property.Name)) > 1)
        {
            context.Error("$", "A save can wait at only one interactive event.");
            return choice;
        }

        RuleSet rules = CampaignContext.RulesOf(context.Definitions);
        choice.Menu = Event(json, "menu", rules, context);
        choice.Check = Event(json, "check", rules, context);
        choice.Pay = Event(json, "pay", rules, context);
        return choice;
    }

    /// <summary>The event of kind <paramref name="kind"/> named at <paramref name="kind"/>, or null, dropped with a warning when it is gone or of another kind.</summary>
    private static Definition? Event(JsonElement json, string kind, RuleSet rules, StateReadContext context)
    {
        if (!json.TryGetProperty(kind, out JsonElement id))
        {
            return null;
        }

        if (id.ValueKind != JsonValueKind.String)
        {
            context.Error($"$.{kind}", $"{kind} must be a {kind} event ID.");
            return null;
        }

        if (rules.Find(DefinitionTypes.Event, id.GetString()!, out string? problem) is not Definition found)
        {
            context.Dropped($"$.{kind}", problem!);
            return null;
        }

        if (found.Json.GetProperty("kind").GetString() != kind)
        {
            context.Dropped($"$.{kind}", $"{found.QualifiedId} is no longer a {kind} event.");
            return null;
        }

        return found;
    }
}
