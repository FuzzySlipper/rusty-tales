using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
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

    /// <summary>The ask event kind: a conversation that waits for topics.</summary>
    public static DefinitionType Ask { get; } = new(
        "ask",
        "Opens a keyword/topic conversation; play waits for `ask <keyword>` or `bye` / `leave`.",
        [
            new("text", new TextKind(), true, "Prompt shown when the conversation opens."),
            new("speaker", new TextKind(), false, "Optional speaker name shown on the dialogue panel."),
            new("suggested", new ListKind(new TextKind()), false, "Starter topic chips offered immediately (for example [\"name\", \"job\", \"health\"])."),
            new("topics", new ListKind(new ObjectKind(
            [
                new("keywords", new ListKind(new TextKind()), true, "Primary keyword (first) and optional aliases matched case-insensitively."),
                new("when", EventTypes.Guard, false, "Matched only while this holds."),
                new("text", new TextKind(), false, "Reply text; bracketed words or mentioned topic keywords automatically unlock as clickable topic chips."),
                new("unlocks", new ListKind(new TextKind()), false, "Optional explicit topic keywords unlocked as clickable chips when this topic is asked."),
                new("next", new ReferenceKind("event"), false, "Optional event to run when this topic is asked."),
                new("exit", new BooleanKind(), false, "If true, leaves the conversation after running this topic instead of staying at the ask prompt."),
            ])), true, "Keyword topics the player may ask about."),
            new("default_text", new TextKind(), false, "Fallback reply when an unknown keyword is asked."),
            new("default_next", new ReferenceKind("event"), false, "Optional fallback event when an unknown keyword is asked."),
            new("bye_text", new TextKind(), false, "Optional farewell line emitted on `bye` or `leave`."),
            new("bye_next", new ReferenceKind("event"), false, "Optional event that follows `bye` or `leave`."),
            EventTypes.Picture,
            EventTypes.Sound,
            EventTypes.Music,
        ],
        """{ "type": "event", "id": "ask_bard", "kind": "ask", "speaker": "Iolo", "text": "What wouldst thou ask?", "suggested": ["name", "job"], "topics": [{ "keywords": ["name"], "text": "Iolo: I am Iolo, keeper of the [mantra]." }, { "keywords": ["mantra"], "text": "Iolo: The mantra is MU." }], "bye_text": "Iolo: Farewell!" }""");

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
        domain.Kind(new DefinitionKind("event", Ask, RunAsk));
        domain.Command(new AskCommand("ask"));
        domain.Command(new AskCommand("tell"));
        domain.Command(new ByeCommand());
        foreach (string verb in new[] { "interact", "read", "press", "pull", "examine" })
        {
            domain.Command(new InteractCommand(verb));
        }

        domain.Command(new AimedCommand("use", ["on", "with", "at"], "use <member> <item> on <target>", "Uses a member's item on an object or actor here.", "there is nothing matching that target to use an item on here."));
        domain.Command(new AimedCommand("cast", ["at", "on"], "cast <member> <spell> at <target>", "Casts a member's spell at an object or actor here.", "there is nothing matching that target to cast a spell at here."));
        domain.Command(new GiveCommand());
        domain.Command(new LookAtCommand());
        domain.Fact("ask", "An open conversation: its speaker, prompt and the topics the player can ask about.");
    }

    private static IDefinition? RunAsk(DomainContext context, IDefinition evt)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        campaign.Runner.Asking.OpenAsk((Definition)evt, campaign.FactSink);
        return null;
    }

    /// <summary>Runs <paramref name="command"/> on the area's objects and actors, then the empty-party fallback; false when nothing here matches.</summary>
    private static bool VerbNoun(DomainContext context, string command)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        if (!campaign.Runner.AreaObjects.TryExecuteVerbNoun(command, context.Dice, campaign.FactSink, reportNearMiss: true))
        {
            return false;
        }

        campaign.Runner.PartyStatus.EnsureEmptyPartyWipeFallback(campaign.Campaign.Area, context.Dice, campaign.FactSink);
        return true;
    }

    /// <summary><c>ask</c>/<c>tell</c>: asks the open conversation, or an NPC here, about a topic.</summary>
    private sealed class AskCommand(string verb) : Command<string>
    {
        public override string Verb => verb;

        public override IReadOnlyList<string> Syntax => [$"{verb} <topic>", $"{verb} <npc> about <topic>"];

        public override string Description => "Asks the open conversation about a topic, or an NPC beside the party about one.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out string payload)
        {
            payload = string.Join(" ", words.Skip(1));
            return true;
        }

        public override void Run(DomainContext context, string payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            if (!campaign.Runner.AreaObjects.TryAskNpcAbout(payload, context.Dice, campaign.FactSink))
            {
                campaign.Runner.Asking.AskTopic(payload, context.Dice, campaign.FactSink);
            }

            campaign.Runner.PartyStatus.EnsureEmptyPartyWipeFallback(campaign.Campaign.Area, context.Dice, campaign.FactSink);
        }
    }

    /// <summary><c>bye</c>: leaves the open conversation.</summary>
    private sealed class ByeCommand : Command<bool>
    {
        public override string Verb => "bye";

        public override IReadOnlyList<string> Syntax => ["bye"];

        public override string Description => "Leaves the open conversation.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out bool payload)
        {
            payload = true;
            return words.Count == 1;
        }

        public override void Run(DomainContext context, bool payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Asking.LeaveAsk(context.Dice, campaign.FactSink);
            campaign.Runner.PartyStatus.EnsureEmptyPartyWipeFallback(campaign.Campaign.Area, context.Dice, campaign.FactSink);
        }
    }

    /// <summary>
    /// <c>interact</c>, <c>read</c>, <c>press</c>, <c>pull</c>, <c>examine</c>: an
    /// object named after the verb, or else the cell ahead or in a direction.
    /// </summary>
    private sealed class InteractCommand(string verb) : Command<IReadOnlyList<string>>
    {
        public override string Verb => verb;

        public override IReadOnlyList<string> Syntax => [verb, $"{verb} <direction>", $"{verb} <object>"];

        public override string Description => "Interacts with an object here by name, or with the cell ahead or in a direction.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out IReadOnlyList<string> payload)
        {
            payload = words;
            return true;
        }

        public override void Run(DomainContext context, IReadOnlyList<string> words)
        {
            if (words.Count >= 2 && !Facings.TryParse(words[1], out _) && VerbNoun(context, string.Join(" ", words)))
            {
                return;
            }

            CampaignContext campaign = CampaignContext.Of(context);
            if (words.Count is 1 or 2)
            {
                campaign.Runner.Interactions.Interact(words.Count == 2 ? words[1] : null, context.Dice, campaign.FactSink);
                campaign.Runner.PartyStatus.EnsureEmptyPartyWipeFallback(campaign.Campaign.Area, context.Dice, campaign.FactSink);
                return;
            }

            campaign.FactSink.Add(new RefusedFact($"there is nothing matching '{string.Join(" ", words.Skip(1))}' to {verb} here."));
        }
    }

    /// <summary><c>look at</c> an object or actor here.</summary>
    private sealed class LookAtCommand : Command<string>
    {
        public override string Verb => "look";

        public override IReadOnlyList<string> Syntax => ["look at <object>"];

        public override string Description => "Looks at an object or actor here.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out string payload)
        {
            payload = string.Join(" ", words);
            return words.Count >= 2;
        }

        public override void Run(DomainContext context, string payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            if (!campaign.Runner.AreaObjects.TryExecuteVerbNoun(payload, context.Dice, campaign.FactSink, reportNearMiss: true))
            {
                campaign.FactSink.Add(new RefusedFact($"there is nothing matching '{payload[(payload.IndexOf(' ') + 1)..]}' to look at here."));
            }
        }
    }

    /// <summary><c>use … on</c> and <c>cast … at</c>: an item or spell aimed at an object or actor here.</summary>
    private sealed class AimedCommand(string verb, string[] aims, string syntax, string description, string refusal) : Command<string>
    {
        public override string Verb => verb;

        public override IReadOnlyList<string> Syntax => [syntax];

        public override string Description => description;

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out string payload)
        {
            payload = string.Join(" ", words);
            return words.Skip(1).Any(word => aims.Contains(word, StringComparer.OrdinalIgnoreCase));
        }

        public override void Run(DomainContext context, string payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            if (verb == "cast" && !campaign.Runner.AreaObjects.HasExplicitCastRule(payload)
                && TryCastAimedFieldSpell(campaign, context, payload))
            {
                return;
            }

            if (VerbNoun(context, payload))
            {
                return;
            }

            campaign.FactSink.Add(new RefusedFact(refusal));
            campaign.Runner.PartyStatus.EnsureEmptyPartyWipeFallback(campaign.Campaign.Area, context.Dice, campaign.FactSink);
        }

        private static bool TryCastAimedFieldSpell(CampaignContext campaign, DomainContext context, string payload)
        {
            if (campaign.Runner.AreaObjects.ParseVerbCommand(payload) is not { Verb: "cast", SpellToken: string spellToken } parsed)
            {
                return false;
            }

            RuleSet rules = campaign.Rules;
            Definition? spell = rules.Find(DefinitionTypes.Spell, spellToken, out _)
                ?? rules.OfType(DefinitionTypes.Spell).FirstOrDefault(s => s.Name.Equals(spellToken, StringComparison.OrdinalIgnoreCase));
            if (spell is null
                || !spell.Json.TryGetProperty("field", out System.Text.Json.JsonElement field)
                || !field.TryGetProperty("target", out System.Text.Json.JsonElement targetEl)
                || !WorldSpellOperations.IsWorldTargetKind(targetEl.GetString()!))
            {
                return false;
            }

            int member;
            if (parsed.Member is int explicitMember)
            {
                member = explicitMember;
            }
            else
            {
                int found = -1;
                for (int i = 0; i < campaign.Campaign.Party.Count; i++)
                {
                    Characters.Character ch = campaign.Campaign.Party[i];
                    if (ch.Spells.Contains(spell))
                    {
                        found = i + 1;
                        break;
                    }
                }

                member = found > 0 ? found : 1;
            }

            campaign.Runner.Spells.Cast(member, spell.QualifiedId, null, context.Dice, campaign.FactSink, parsed.ObjectToken);
            campaign.Runner.PartyStatus.EnsureEmptyPartyWipeFallback(campaign.Campaign.Area, context.Dice, campaign.FactSink);
            return true;
        }
    }

    /// <summary><c>give &lt;item&gt; to &lt;target&gt;</c>: hands an item to an actor or object here.</summary>
    private sealed class GiveCommand : Command<string>
    {
        public override string Verb => "give";

        public override IReadOnlyList<string> Syntax => ["give <item> to <target>"];

        public override string Description => "Gives an item to an actor or object here.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out string payload)
        {
            payload = string.Join(" ", words);
            return words.Count >= 3;
        }

        public override void Run(DomainContext context, string payload)
        {
            if (VerbNoun(context, payload))
            {
                return;
            }

            CampaignContext campaign = CampaignContext.Of(context);
            campaign.FactSink.Add(new RefusedFact("give what to whom? Use `give <item> to <target>`."));
            campaign.Runner.PartyStatus.EnsureEmptyPartyWipeFallback(campaign.Campaign.Area, context.Dice, campaign.FactSink);
        }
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
