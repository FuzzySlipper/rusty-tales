using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>An event queued while something waited, paired with an optional subroutine return frame to activate when it starts (#12266).</summary>
public sealed record PendingEvent(Definition Event, Definition? ReturnNext = null, bool IsCall = false);

/// <summary>What an event chain keeps between commands.</summary>
public sealed class ChainState
{
    /// <summary>Once-only triggers and object verbs that have run, by key (such as "module:area@x,y").</summary>
    public HashSet<string> Fired { get; } = [];

    /// <summary>Events queued while something waited, run in order once nothing does.</summary>
    public List<PendingEvent> Pending { get; } = [];

    /// <summary>LIFO stack of saved caller continuation events pushed by <c>call</c>/<c>call_event</c> (#12266).</summary>
    public List<Definition> CallStack { get; } = [];

    /// <summary>The picture the latest event showed, until the party moves or another replaces it.</summary>
    public Definition? Picture { get; set; }

    /// <summary>The music playing: the latest event's that named some.</summary>
    public Definition? Music { get; set; }

    /// <summary>The text event whose member-specific views are open.</summary>
    public Definition? ViewEvent { get; set; }
}

/// <summary>
/// The event chain's saved state: what has fired, what is queued, and the
/// picture, music and views the latest events left. <see cref="EventChain"/>
/// runs the chain itself.
/// </summary>
public sealed class EventsDomain : ITalesDomain
{
    /// <summary>The chain's state, saved.</summary>
    public static EventsSection Section { get; } = new();

    public string Id => "events";

    public string Description => "The event chain's saved state: once-only triggers that have fired, queued events, and the picture, music and views the latest events left.";

    /// <summary>The chain's state in <paramref name="state"/>.</summary>
    public static ChainState StateOf(DomainState state) => state.Get(Section);

    /// <summary>The chain's state, or null when the module set leaves this domain out.</summary>
    public static ChainState? Find(DomainState state) => state.Find(Section);

    public void Register(DomainRegistration domain)
    {
        domain.StateSection(Section);
        domain.Command(new CampaignActionCommand());
    }

    private sealed class CampaignActionCommand : Command<string>
    {
        public override string Verb => "act";

        public override IReadOnlyList<string> Syntax => ["act <id>"];

        public override string Description => "Runs a declared campaign action by ID.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out string payload)
        {
            payload = "";
            if (words.Count != 2 || !words[0].Equals(Verb, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            CampaignContext campaign = CampaignContext.Of(context);
            if (!campaign.Runner.HasCampaignAction(words[1]))
            {
                return false;
            }

            // In a tactical area, let TacticsCommands' `act` own tactical timed actions with the same ID.
            if (Tactics.TacticsArea.Find(context.Definitions, campaign.Campaign.Area.QualifiedId) is Tactics.TacticsArea setup
                && Tactics.TacticalWorld.FindAction(context.Definitions, setup.Placements.Select(p => p.Body), words[1]) is not null)
            {
                return false;
            }

            payload = words[1];
            return true;
        }

        public override void Run(DomainContext context, string actionId)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.TryRunCampaignAction(actionId, campaign.Dice, campaign.FactSink);
        }
    }
}

/// <summary>
/// The <c>events</c> save section (version 1):
/// <c>{ "fired": [key...], "pending"?: [event...], "picture"?, "music"?, "view_event"? }</c>.
/// A queued event, asset or view event the modules no longer have, or that
/// no longer fits, is dropped with a warning.
/// </summary>
public sealed class EventsSection : StateSection<ChainState>
{
    private static readonly string[] Fields = ["fired", "pending", "call_stack", "picture", "music", "view_event"];

    public override string Id => "events";

    public override int Version => 1;

    public override ChainState Create() => new();

    public override void Write(Utf8JsonWriter writer, ChainState state)
    {
        writer.WriteStartArray("fired");
        foreach (string fired in state.Fired.Order(StringComparer.Ordinal))
        {
            writer.WriteStringValue(fired);
        }

        writer.WriteEndArray();
        if (state.Pending.Count > 0)
        {
            writer.WriteStartArray("pending");
            foreach (PendingEvent queued in state.Pending)
            {
                if (queued.ReturnNext is not null || queued.IsCall)
                {
                    writer.WriteStartObject();
                    writer.WriteString("event", queued.Event.QualifiedId);
                    if (queued.ReturnNext is Definition returnNext)
                    {
                        writer.WriteString("next", returnNext.QualifiedId);
                    }

                    if (queued.IsCall)
                    {
                        writer.WriteBoolean("call", true);
                    }

                    writer.WriteEndObject();
                }
                else
                {
                    writer.WriteStringValue(queued.Event.QualifiedId);
                }
            }

            writer.WriteEndArray();
        }

        if (state.CallStack.Count > 0)
        {
            writer.WriteStartArray("call_stack");
            foreach (Definition caller in state.CallStack)
            {
                writer.WriteStringValue(caller.QualifiedId);
            }

            writer.WriteEndArray();
        }

        if (state.Picture is Definition picture)
        {
            writer.WriteString("picture", picture.QualifiedId);
        }

        if (state.Music is Definition music)
        {
            writer.WriteString("music", music.QualifiedId);
        }

        if (state.ViewEvent is Definition viewEvent)
        {
            writer.WriteString("view_event", viewEvent.QualifiedId);
        }
    }

    public override ChainState Read(JsonElement json, StateReadContext context)
    {
        ChainState chain = new();
        if (json.ValueKind != JsonValueKind.Object)
        {
            context.Error("$", "The events state must be an object { \"fired\", \"pending\"?, \"picture\"?, \"music\"?, \"view_event\"? }.");
            return chain;
        }

        foreach (JsonProperty property in json.EnumerateObject().Where(property => !Fields.Contains(property.Name)))
        {
            context.Error($"$.{property.Name}", $"'{property.Name}' is not an events field. Fields: {string.Join(", ", Fields)}.");
        }

        if (!json.TryGetProperty("fired", out JsonElement fired) || fired.ValueKind != JsonValueKind.Array)
        {
            context.Error("$.fired", "fired must be an array of the once-only trigger keys that have run.");
        }
        else
        {
            int index = 0;
            foreach (JsonElement entry in fired.EnumerateArray())
            {
                if (entry.ValueKind == JsonValueKind.String)
                {
                    chain.Fired.Add(entry.GetString()!);
                }
                else
                {
                    context.Error($"$.fired[{index}]", "Each fired entry must be text.");
                }

                index++;
            }
        }

        RuleSet rules = CampaignContext.RulesOf(context.Definitions);
        if (json.TryGetProperty("pending", out JsonElement pending))
        {
            if (pending.ValueKind != JsonValueKind.Array)
            {
                context.Error("$.pending", "pending must be an array of event IDs.");
            }
            else
            {
                int index = 0;
                foreach (JsonElement entry in pending.EnumerateArray())
                {
                    if (entry.ValueKind == JsonValueKind.String)
                    {
                        if (rules.Find(DefinitionTypes.Event, entry.GetString()!, out string? problem) is not Definition queued)
                        {
                            context.Dropped($"$.pending[{index}]", problem!);
                        }
                        else
                        {
                            chain.Pending.Add(new PendingEvent(queued));
                        }
                    }
                    else if (entry.ValueKind == JsonValueKind.Object)
                    {
                        if (!entry.TryGetProperty("event", out JsonElement eventEl) || eventEl.ValueKind != JsonValueKind.String)
                        {
                            context.Error($"$.pending[{index}].event", "A queued call entry needs a string event ID.");
                        }
                        else if (rules.Find(DefinitionTypes.Event, eventEl.GetString()!, out string? problem) is not Definition callee)
                        {
                            context.Dropped($"$.pending[{index}].event", problem!);
                        }
                        else
                        {
                            Definition? returnNext = null;
                            bool validNext = true;
                            if (entry.TryGetProperty("next", out JsonElement nextEl) && nextEl.ValueKind != JsonValueKind.Null)
                            {
                                if (nextEl.ValueKind != JsonValueKind.String)
                                {
                                    context.Error($"$.pending[{index}].next", "A queued call's next must be an event ID.");
                                    validNext = false;
                                }
                                else if (rules.Find(DefinitionTypes.Event, nextEl.GetString()!, out string? nextProblem) is not Definition foundNext)
                                {
                                    context.Dropped($"$.pending[{index}].next", nextProblem!);
                                    validNext = false;
                                }
                                else
                                {
                                    returnNext = foundNext;
                                }
                            }

                            if (validNext)
                            {
                                bool isCall = returnNext is not null
                                    || (entry.TryGetProperty("call", out JsonElement callEl) && callEl.ValueKind == JsonValueKind.True);
                                chain.Pending.Add(new PendingEvent(callee, returnNext, isCall));
                            }
                        }
                    }
                    else
                    {
                        context.Error($"$.pending[{index}]", "Each pending entry must be an event ID or a queued call object { \"event\", \"next\"? }.");
                    }

                    index++;
                }
            }
        }

        if (json.TryGetProperty("call_stack", out JsonElement callStack))
        {
            if (callStack.ValueKind != JsonValueKind.Array)
            {
                context.Error("$.call_stack", "call_stack must be an array of event IDs.");
            }
            else
            {
                int index = 0;
                foreach (JsonElement entry in callStack.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.String)
                    {
                        context.Error($"$.call_stack[{index}]", "Each call_stack entry must be an event ID.");
                    }
                    else if (rules.Find(DefinitionTypes.Event, entry.GetString()!, out string? problem) is not Definition caller)
                    {
                        context.Dropped($"$.call_stack[{index}]", problem!);
                    }
                    else
                    {
                        chain.CallStack.Add(caller);
                    }

                    index++;
                }
            }
        }

        chain.Picture = Media(json, "picture", rules, context);
        chain.Music = Media(json, "music", rules, context);
        chain.ViewEvent = ViewEvent(json, rules, context);
        return chain;
    }

    /// <summary>The asset saved as <paramref name="name"/>, dropped with a warning when it is gone or no longer fits that slot.</summary>
    private static Definition? Media(JsonElement json, string name, RuleSet rules, StateReadContext context)
    {
        if (!json.TryGetProperty(name, out JsonElement id))
        {
            return null;
        }

        if (id.ValueKind != JsonValueKind.String)
        {
            context.Error($"$.{name}", $"{name} must be an asset ID.");
            return null;
        }

        if (rules.Find(DefinitionTypes.Asset, id.GetString()!, out string? missing) is not Definition asset)
        {
            context.Dropped($"$.{name}", missing!);
            return null;
        }

        if (Definitions.Media.Problem(name, asset) is string problem)
        {
            context.Dropped($"$.{name}", problem);
            return null;
        }

        return asset;
    }

    /// <summary>The text event whose views were open, dropped with a warning when it is gone or no longer has views.</summary>
    private static Definition? ViewEvent(JsonElement json, RuleSet rules, StateReadContext context)
    {
        if (!json.TryGetProperty("view_event", out JsonElement id))
        {
            return null;
        }

        if (id.ValueKind != JsonValueKind.String)
        {
            context.Error("$.view_event", "view_event must be a text event ID.");
            return null;
        }

        if (rules.Find(DefinitionTypes.Event, id.GetString()!, out string? missing) is not Definition found)
        {
            context.Dropped("$.view_event", missing!);
            return null;
        }

        if (found.Json.GetProperty("kind").GetString() != "text"
            || !found.Json.TryGetProperty("views", out JsonElement views)
            || views.ValueKind != JsonValueKind.Array
            || views.GetArrayLength() == 0)
        {
            context.Dropped("$.view_event", $"{found.QualifiedId} is no longer a text event with authored views.");
            return null;
        }

        return found;
    }
}
