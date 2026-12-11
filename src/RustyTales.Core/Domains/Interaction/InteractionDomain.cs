using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>A conversation waiting for <c>ask &lt;topic&gt;</c> or <c>bye</c>.</summary>
public sealed class AskWait
{
    /// <summary>The ask event the party is in, or null when no conversation is open.</summary>
    public Definition? Event { get; set; }

    /// <summary>Topic keywords unlocked in this conversation, in the order they were found.</summary>
    public List<string> Keywords { get; } = [];
}

/// <summary>
/// Interacting with the area: its objects and their verbs, the verb-noun
/// parser, <c>interact</c> and sector exits, and asking NPCs about topics.
/// </summary>
public sealed class InteractionDomain : ITalesDomain
{
    /// <summary>The open conversation, saved.</summary>
    public static AskSection Section { get; } = new();

    public string Id => "interaction";

    public string Description => "Interacting with the area: objects and their verbs, the verb-noun parser, interact and sector exits, and asking NPCs about topics.";

    /// <summary>The open conversation in <paramref name="state"/>.</summary>
    public static AskWait StateOf(DomainState state) => state.Get(Section);

    /// <summary>The open conversation, or null when the module set leaves this domain out.</summary>
    public static AskWait? Find(DomainState state) => state.Find(Section);

    /// <summary>Whether <paramref name="domains"/> has this domain.</summary>
    public static bool IsIn(DomainRegistry domains) => domains.Sections.Contains(Section);

    public void Register(DomainRegistration domain)
    {
        domain.StateSection(Section);
    }
}

/// <summary>
/// The <c>ask</c> save section (version 1): <c>{ "event"?, "keywords"? }</c>,
/// the open conversation and the topics found in it. An event the modules no
/// longer have, or that is no longer an ask, is dropped with a warning, and
/// its keywords with it.
/// </summary>
public sealed class AskSection : StateSection<AskWait>
{
    private static readonly string[] Fields = ["event", "keywords"];

    public override string Id => "ask";

    public override int Version => 1;

    public override AskWait Create() => new();

    public override void Write(Utf8JsonWriter writer, AskWait state)
    {
        if (state.Event is not Definition ask)
        {
            return;
        }

        writer.WriteString("event", ask.QualifiedId);
        if (state.Keywords.Count > 0)
        {
            writer.WriteStartArray("keywords");
            foreach (string keyword in state.Keywords)
            {
                writer.WriteStringValue(keyword);
            }

            writer.WriteEndArray();
        }
    }

    public override AskWait Read(JsonElement json, StateReadContext context)
    {
        AskWait wait = new();
        if (json.ValueKind != JsonValueKind.Object)
        {
            context.Error("$", "The ask state must be an object { \"event\"?, \"keywords\"? }.");
            return wait;
        }

        foreach (JsonProperty property in json.EnumerateObject().Where(property => !Fields.Contains(property.Name)))
        {
            context.Error($"$.{property.Name}", $"'{property.Name}' is not an ask field. Fields: {string.Join(", ", Fields)}.");
        }

        if (!json.TryGetProperty("event", out JsonElement id))
        {
            if (json.TryGetProperty("keywords", out _))
            {
                context.Error("$.keywords", "keywords belong to an open conversation; give its event.");
            }

            return wait;
        }

        if (id.ValueKind != JsonValueKind.String)
        {
            context.Error("$.event", "event must be an ask event ID.");
            return wait;
        }

        RuleSet rules = CampaignContext.RulesOf(context.Definitions);
        if (rules.Find(DefinitionTypes.Event, id.GetString()!, out string? missing) is not Definition ask)
        {
            context.Dropped("$.event", missing!);
            return wait;
        }

        if (ask.Json.GetProperty("kind").GetString() != "ask")
        {
            context.Dropped("$.event", $"{ask.QualifiedId} is no longer an ask event.");
            return wait;
        }

        wait.Event = ask;
        if (!json.TryGetProperty("keywords", out JsonElement keywords))
        {
            return wait;
        }

        if (keywords.ValueKind != JsonValueKind.Array)
        {
            context.Error("$.keywords", "keywords must be an array of keyword strings.");
            return wait;
        }

        int index = 0;
        foreach (JsonElement keyword in keywords.EnumerateArray())
        {
            if (keyword.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(keyword.GetString()))
            {
                context.Error($"$.keywords[{index}]", "Each ask keyword must be a non-empty string.");
            }
            else
            {
                wait.Keywords.Add(keyword.GetString()!.Trim());
            }

            index++;
        }

        return wait;
    }
}
