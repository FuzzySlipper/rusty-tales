using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>Persistent per-speaker dialogue memory surviving across areas and saves.</summary>
public sealed class SpeakerMemory
{
    public int Attitude { get; set; }

    public int Meetings { get; set; }

    public string? LastArea { get; set; }

    public long LastStep { get; set; }

    public HashSet<string> AskedTopics { get; } = new(StringComparer.OrdinalIgnoreCase);

    public HashSet<string> OnceTopics { get; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>A conversation waiting for <c>ask &lt;topic&gt;</c> or <c>bye</c>, plus persistent per-speaker dialogue memory.</summary>
public sealed class AskWait
{
    /// <summary>The ask event the party is in, or null when no conversation is open.</summary>
    public Definition? Event { get; set; }

    /// <summary>Topic keywords unlocked in this conversation, in the order they were found.</summary>
    public List<string> Keywords { get; } = [];

    /// <summary>Persistent speaker ID for the active conversation (actor ID or roaming party ID).</summary>
    public string? ActiveSpeakerId { get; set; }

    /// <summary>Display name of the active speaker.</summary>
    public string? ActiveSpeakerName { get; set; }

    /// <summary>Faction of the active speaker (if any).</summary>
    public string? ActiveSpeakerFaction { get; set; }

    /// <summary>Roaming party ID of the active speaker (if any).</summary>
    public string? ActiveRoamingPartyId { get; set; }

    /// <summary>True when a currently pending menu/prompt was opened directly from an active speaker interaction (so choosing an option that opens a shop retains merchant speaker context).</summary>
    internal bool SpeakerBoundWait { get; set; }

    /// <summary>Campaign-wide known topics unlocked across conversations.</summary>
    public HashSet<string> KnownTopics { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Per-speaker persistent memory keyed by speaker/party ID.</summary>
    public Dictionary<string, SpeakerMemory> Speakers { get; } = new(StringComparer.Ordinal);

    public SpeakerMemory GetOrCreateSpeaker(string speakerId)
    {
        if (!Speakers.TryGetValue(speakerId, out SpeakerMemory? memory))
        {
            memory = new SpeakerMemory();
            Speakers[speakerId] = memory;
        }

        return memory;
    }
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
        "Opens a keyword/topic conversation; play waits for `ask <keyword>`, `topics`, or `bye` / `leave`.",
        [
            new("text", new TextKind(), true, "Prompt shown when the conversation opens."),
            new("speaker", new TextKind(), false, "Optional speaker name shown on the dialogue panel."),
            new("speaker_id", new TextKind(), false, "Optional persistent speaker memory key (defaults to the actor or roaming party talked to)."),
            new("topic_tables", new ListKind(new ReferenceKind("topic-table")), false, "Optional reusable topic-table definitions merged with local topics."),
            new("suggested", new ListKind(new TextKind()), false, "Starter topic chips offered immediately (for example [\"name\", \"job\", \"health\"])."),
            new("topics", new ListKind(DefinitionTypes.AskTopicFieldKind), false, "Keyword topics the player may ask about (optional when topic_tables is provided)."),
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
        domain.BehaviorOwner(new Sdk.Scripts.BehaviorOwner(
            Kernel.Modules.ScriptBehavior.BoardObjectOwner,
            "A grid board object: an area.objects entry or one spawn_object made. Its key is board_object:<area>@<object>; self.owner has kind, key, area, object, object_kind, name, x, y and here (whether the party is in its area). Verbs aimed at it (use, open, push, light, ...) reach its behaviors first.",
            (context, id) => context is CampaignContext campaign ? campaign.Runner.Board.BehaviorOwnerView(id) : null));
        domain.Kind(new DefinitionKind("event", Ask, RunAsk));
        domain.Command(new AskCommand("ask"));
        domain.Command(new AskCommand("tell"));
        domain.Command(new TopicsCommand());
        domain.Command(new ByeCommand());
        const string dialogueSliceType = "{ speaker_id: string | null; speaker_name: string | null; faction: string | null; roaming_party_id: string | null; attitude: number; known_topics: string[]; asked_topics: string[]; speakers: Record<string, { attitude: number; meetings: number; last_area: string | null; last_step: number; asked_topics: string[]; once_topics: string[] }> }";
        domain.ProjectionSlice(new ProjectionSlice("dialogue", context => CampaignContext.Of(context).Runner.Asking.ProjectDialogue(), dialogueSliceType));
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
        if (Systemic.SystemicDomain.TryDispatchRaw(campaign.Runner, command, context.Dice) is List<PlayFact> systemicFacts)
        {
            campaign.FactSink.AddRange(systemicFacts);
            campaign.Runner.PartyStatus.EnsureEmptyPartyWipeFallback(campaign.Campaign.Area, context.Dice, campaign.FactSink);
            return true;
        }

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

        public override bool Extensible => true;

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
    /// <summary><c>topics</c>: lists available conversation topics and campaign-wide known topics.</summary>
    private sealed class TopicsCommand : Command<bool>
    {
        public override string Verb => "topics";

        public override bool CostsTime(IReadOnlyList<string> words) => false;

        public override IReadOnlyList<string> Syntax => ["topics"];

        public override string Description => "Lists available topics in the current conversation and known campaign dialogue topics.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out bool payload)
        {
            payload = true;
            return words.Count == 1;
        }

        public override void Run(DomainContext context, bool payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Asking.ListTopics(campaign.FactSink);
        }
    }

    private sealed class ByeCommand : Command<bool>
    {
        public override string Verb => "bye";

        public override bool CostsTime(IReadOnlyList<string> words) => false;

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

        public override bool Extensible => true;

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
            string? target = words.Count >= 2 ? string.Join(" ", words.Skip(1)) : null;
            campaign.Runner.Interactions.Interact(target, context.Dice, campaign.FactSink);
            campaign.Runner.PartyStatus.EnsureEmptyPartyWipeFallback(campaign.Campaign.Area, context.Dice, campaign.FactSink);
        }
    }

    /// <summary><c>look at</c> an object or actor here.</summary>
    private sealed class LookAtCommand : Command<string>
    {
        public override string Verb => "look";

        public override bool CostsTime(IReadOnlyList<string> words) => false;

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

        public override bool Extensible => true;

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
                    if (SpellAccess.HasSpell(campaign.Rules, campaign.Campaign, ch, spell))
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

        public override bool Extensible => true;

        public override IReadOnlyList<string> Syntax => ["give <item> to <target>"];

        public override string Description => "Gives an item to an actor or object here.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out string payload)
        {
            payload = string.Join(" ", words);
            if (context.State.Find(ShopDomain.Section)?.Open is not null)
            {
                if (words.Count == 2 && int.TryParse(words[1], out _))
                {
                    return true;
                }

                if (words.Count == 3
                    && int.TryParse(words[1], out _)
                    && CampaignRunner.TryResolveMemberToken(CampaignContext.Of(context).Campaign.Party, words[2], out _))
                {
                    return true;
                }

                return false;
            }

            return words.Count >= 3;
        }

        public override void Run(DomainContext context, string payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            if (context.State.Find(ShopDomain.Section)?.Open is not null)
            {
                string[] parts = CampaignRunner.SplitWords(payload);
                int itemNum = int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture);
                int member = parts.Length >= 3 && CampaignRunner.TryResolveMemberToken(campaign.Campaign.Party, parts[2], out int resolved)
                    ? resolved
                    : 0;
                campaign.Runner.Shop.GiveToMerchant(itemNum, member, context.Dice, campaign.FactSink);
                return;
            }

            if (campaign.Campaign.PendingAsk is not null)
            {
                campaign.Campaign.PendingAsk = null;
                campaign.Campaign.DiscoveredAskKeywords.Clear();
            }

            if (VerbNoun(context, payload))
            {
                return;
            }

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
    private static readonly string[] Fields = ["event", "keywords", "active_speaker", "known_topics", "speakers"];

    public override string Id => "ask";

    public override int Version => 1;

    public override AskWait Create() => new();

    public override void Write(Utf8JsonWriter writer, AskWait state)
    {
        if (state.Event is Definition ask)
        {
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

        if (state.ActiveSpeakerId is not null)
        {
            writer.WriteStartObject("active_speaker");
            writer.WriteString("id", state.ActiveSpeakerId);
            if (state.ActiveSpeakerName is not null)
            {
                writer.WriteString("name", state.ActiveSpeakerName);
            }

            if (state.ActiveSpeakerFaction is not null)
            {
                writer.WriteString("faction", state.ActiveSpeakerFaction);
            }

            if (state.ActiveRoamingPartyId is not null)
            {
                writer.WriteString("roaming_party", state.ActiveRoamingPartyId);
            }

            writer.WriteEndObject();
        }

        if (state.KnownTopics.Count > 0)
        {
            writer.WriteStartArray("known_topics");
            foreach (string topic in state.KnownTopics.Order(StringComparer.OrdinalIgnoreCase))
            {
                writer.WriteStringValue(topic);
            }

            writer.WriteEndArray();
        }

        if (state.Speakers.Count > 0)
        {
            writer.WriteStartObject("speakers");
            foreach ((string id, SpeakerMemory mem) in state.Speakers.OrderBy(e => e.Key, StringComparer.Ordinal))
            {
                writer.WriteStartObject(id);
                writer.WriteNumber("attitude", mem.Attitude);
                writer.WriteNumber("meetings", mem.Meetings);
                if (mem.LastArea is not null)
                {
                    writer.WriteString("last_area", mem.LastArea);
                }

                writer.WriteNumber("last_step", mem.LastStep);
                if (mem.AskedTopics.Count > 0)
                {
                    writer.WriteStartArray("asked");
                    foreach (string t in mem.AskedTopics.Order(StringComparer.OrdinalIgnoreCase))
                    {
                        writer.WriteStringValue(t);
                    }

                    writer.WriteEndArray();
                }

                if (mem.OnceTopics.Count > 0)
                {
                    writer.WriteStartArray("once");
                    foreach (string t in mem.OnceTopics.Order(StringComparer.OrdinalIgnoreCase))
                    {
                        writer.WriteStringValue(t);
                    }

                    writer.WriteEndArray();
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }
    }

    public override AskWait Read(JsonElement json, StateReadContext context)
    {
        AskWait wait = new();
        if (json.ValueKind != JsonValueKind.Object)
        {
            context.Error("$", "The ask state must be an object { \"event\"?, \"keywords\"?, \"known_topics\"?, \"speakers\"? }.");
            return wait;
        }

        foreach (JsonProperty property in json.EnumerateObject().Where(property => !Fields.Contains(property.Name)))
        {
            context.Error($"$.{property.Name}", $"'{property.Name}' is not an ask field. Fields: {string.Join(", ", Fields)}.");
        }

        if (json.TryGetProperty("active_speaker", out JsonElement activeEl) && activeEl.ValueKind == JsonValueKind.Object)
        {
            wait.ActiveSpeakerId = activeEl.TryGetProperty("id", out JsonElement sid) && sid.ValueKind == JsonValueKind.String ? sid.GetString() : null;
            wait.ActiveSpeakerName = activeEl.TryGetProperty("name", out JsonElement sname) && sname.ValueKind == JsonValueKind.String ? sname.GetString() : null;
            wait.ActiveSpeakerFaction = activeEl.TryGetProperty("faction", out JsonElement sfac) && sfac.ValueKind == JsonValueKind.String ? sfac.GetString() : null;
            wait.ActiveRoamingPartyId = activeEl.TryGetProperty("roaming_party", out JsonElement srp) && srp.ValueKind == JsonValueKind.String ? srp.GetString() : null;
        }

        if (json.TryGetProperty("known_topics", out JsonElement knownEl) && knownEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in knownEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                {
                    wait.KnownTopics.Add(item.GetString()!.Trim());
                }
            }
        }

        if (json.TryGetProperty("speakers", out JsonElement speakersEl) && speakersEl.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty entry in speakersEl.EnumerateObject())
            {
                if (entry.Value.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                JsonElement obj = entry.Value;
                SpeakerMemory mem = wait.GetOrCreateSpeaker(entry.Name);
                mem.Attitude = obj.TryGetProperty("attitude", out JsonElement attEl) && attEl.TryGetInt32(out int att) ? att : 0;
                mem.Meetings = obj.TryGetProperty("meetings", out JsonElement mtEl) && mtEl.TryGetInt32(out int mt) ? mt : 0;
                mem.LastArea = obj.TryGetProperty("last_area", out JsonElement laEl) && laEl.ValueKind == JsonValueKind.String ? laEl.GetString() : null;
                mem.LastStep = obj.TryGetProperty("last_step", out JsonElement lsEl) && lsEl.TryGetInt64(out long ls) ? ls : 0;
                if (obj.TryGetProperty("asked", out JsonElement askedEl) && askedEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement t in askedEl.EnumerateArray())
                    {
                        if (t.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(t.GetString()))
                        {
                            mem.AskedTopics.Add(t.GetString()!.Trim());
                        }
                    }
                }

                if (obj.TryGetProperty("once", out JsonElement onceEl) && onceEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement t in onceEl.EnumerateArray())
                    {
                        if (t.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(t.GetString()))
                        {
                            mem.OnceTopics.Add(t.GetString()!.Trim());
                        }
                    }
                }
            }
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
