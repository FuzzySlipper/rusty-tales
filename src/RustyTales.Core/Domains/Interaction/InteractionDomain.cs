using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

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

    /// <summary>Persistent per-speaker custom scalar state (flags, pronouns, stages, etc.) surviving across conversations and saves.</summary>
    public Dictionary<string, Value> Data { get; } = new(StringComparer.Ordinal);
}

/// <summary>Active conversation session state for scripted/typed dialogues; preserved across same-speaker scene transitions and mid-conversation saves, cleared when the conversation ends.</summary>
public sealed class DialogueSession
{
    public string? EventId { get; set; }

    public string? SpeakerId { get; set; }

    public int Turn { get; set; }

    public string? SpeakerOverride { get; set; }

    public string? PromptOverride { get; set; }

    public List<string>? TopicsOverride { get; set; }

    public Dictionary<string, Value> Data { get; } = new(StringComparer.Ordinal);
}

/// <summary>A conversation waiting for <c>ask &lt;topic&gt;</c> or <c>bye</c>, plus persistent per-speaker dialogue memory.</summary>
public sealed class AskWait
{
    /// <summary>The ask event the party is in, or null when no conversation is open.</summary>
    public Definition? Event { get; set; }

    /// <summary>Topic keywords unlocked in this conversation, in the order they were found.</summary>
    public List<string> Keywords { get; } = [];

    /// <summary>Persistent speaker ID for the active conversation (a character's).</summary>
    public string? ActiveSpeakerId { get; set; }

    /// <summary>The ID of the character the party talks to, which an event's own <c>speaker_id</c> doesn't change; null for nobody in particular.</summary>
    public string? ActiveCharacterId { get; set; }

    /// <summary>Display name of the active speaker.</summary>
    public string? ActiveSpeakerName { get; set; }

    /// <summary>Faction of the active speaker (if any).</summary>
    public string? ActiveSpeakerFaction { get; set; }

    /// <summary>ID of the party the active speaker is in, if any.</summary>
    public string? ActivePartyId { get; set; }

    /// <summary>True when a currently pending menu/prompt was opened directly from an active speaker interaction (so choosing an option that opens a shop retains merchant speaker context).</summary>
    internal bool SpeakerBoundWait { get; set; }

    /// <summary>Active scripted/typed conversation session state, or null when no conversation session is active.</summary>
    public DialogueSession? Session { get; set; }

    /// <summary>Whether the conversation opens again once an activity begun from it has ended; what is known of it is kept until then.</summary>
    internal bool Reopens { get; set; }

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
/// parser, <c>interact</c> and sector exits, and asking characters about topics.
/// </summary>
public sealed class InteractionDomain : ITalesDomain
{
    /// <summary>The open conversation, saved.</summary>
    public static AskSection Section { get; } = new();

    /// <summary>The ask event kind: a conversation that waits for topics or scripted typed input.</summary>
    public static DefinitionType Ask { get; } = new(
        "ask",
        "Opens a keyword/topic or scripted typed-input conversation; play waits for `ask <text>`, bare free text (when scripted/allow_free_text), `topics`, or `bye` / `leave`.",
        [
            new("text", new TextKind(), true, "Prompt shown when the conversation opens."),
            new("speaker", new TextKind(), false, "Optional speaker name shown on the dialogue panel."),
            new("speaker_id", new TextKind(), false, "Optional persistent speaker memory key (defaults to the ID of the character talked to)."),
            new("scripted", new BooleanKind(), false, "If true, input is handled by `dialogue.input` script hooks (allows zero static topics/topic_tables and enables bare free-text input)."),
            new("allow_free_text", new BooleanKind(), false, "If true, players may type free-text replies directly without prefixing `ask `."),
            new("topic_tables", new ListKind(new ReferenceKind("topic-table")), false, "Optional reusable topic-table definitions merged with local topics."),
            new("suggested", new ListKind(new TextKind()), false, "Starter topic chips offered immediately (for example [\"name\", \"job\", \"health\"])."),
            new("topics", new ListKind(DefinitionTypes.AskTopicFieldKind), false, "Keyword topics the player may ask about (optional when topic_tables or scripted is provided)."),
            new("default_text", new TextKind(), false, "Fallback reply when an unknown keyword is asked."),
            new("default_next", new ReferenceKind("event"), false, "Optional fallback event when an unknown keyword is asked."),
            new("bye_text", new TextKind(), false, "Optional farewell line emitted on `bye` or `leave`."),
            new("bye_next", new ReferenceKind("event"), false, "Optional event that follows `bye` or `leave`."),
            EventTypes.Picture,
            EventTypes.Sound,
            EventTypes.Music,
        ],
        """{ "type": "event", "id": "ask_bard", "kind": "ask", "speaker": "Iolo", "text": "What wouldst thou ask?", "suggested": ["name", "job"], "topics": [{ "keywords": ["name"], "text": "Iolo: I am Iolo, keeper of the [mantra]." }, { "keywords": ["mantra"], "text": "Iolo: The mantra is MU." }], "bye_text": "Iolo: Farewell!" }""");

    private static readonly ObjectKind ActionTableCallTarget = new(
    [
        new("table", new ReferenceKind("action_table"), false, "Target action_table definition (defaults to the current table)."),
        new("subtable", new TextKind(), false, "Optional named sub-table inside the target table's `tables` map."),
        new("index", new IntegerKind(), false, "Optional 0-based start index in the called table (defaults to 0)."),
        new("label", new TextKind(), false, "Optional entry `id` label to start at in the called table."),
    ]);

    private static readonly ObjectKind ActionTableEntryKind = new(
    [
        new("id", new TextKind(), false, "Optional label for jump (`next`/`else_next`) or nested `call` targeting."),
        new("opcode", new ScalarKind(), true, "Opcode identifier (integer opcode number or string opcode name) dispatched to `action_table.opcode`."),
        new("args", new ListKind(new AnyJsonKind()), false, "Optional ordered argument list passed to `action_table.opcode` as `args`."),
        new("when", EventTypes.Guard, false, "Optional campaign expression guard; when false, skips this entry (or jumps to `else_next`)."),
        new("chance", new NumberKind(), false, "Optional deterministic 0–100 percent random gate rolled via the campaign dice stream; when failed, skips this entry (or jumps to `else_next`)."),
        new("next", new ScalarKind(), false, "Optional jump target (0-based integer index or string `id` label) executed after this entry."),
        new("else_next", new ScalarKind(), false, "Optional jump target (0-based integer index or string `id` label) when `when` or `chance` fails."),
        new("call", ActionTableCallTarget, false, "Optional nested table/sub-table call pushed onto the execution stack; returns to the next entry."),
        new("return", new BooleanKind(), false, "If true, returns from the current call frame (or halts if at top level)."),
        new("stop", new BooleanKind(), false, "If true, halts action_table execution immediately after this entry."),
    ]);

    /// <summary>Data-driven table of numbered/labeled action records executed via <c>action_table.opcode</c>.</summary>
    public static DefinitionType ActionTable { get; } = new(
        "action_table",
        "A data-driven table of numbered or labeled action records (opcodes + args, guards, deterministic random gates, jumps, and nested table calls/returns) interpreted through the `action_table.opcode` script hook.",
        [
            new("name", new TextKind(), false, "Optional display name for the action table."),
            new("entries", new ListKind(ActionTableEntryKind), false, "Ordered root list of action records (optional when `tables` is provided)."),
            new("tables", new MapKind(new TextKind(), new ListKind(ActionTableEntryKind)), false, "Optional map of named sub-tables of action records for lookup/call redirection."),
        ],
        """{ "type": "action_table", "id": "broker_actions", "name": "Broker Actions", "entries": [{ "id": "start", "opcode": 10, "args": ["greet"], "chance": 50, "else_next": "alt" }, { "opcode": 20, "args": [50], "stop": true }, { "id": "alt", "opcode": 10, "args": ["busy"] }] }""");

    /// <summary>Event kind that executes an <c>action_table</c> definition.</summary>
    public static DefinitionType ActionTableEvent { get; } = new(
        "action_table",
        "Executes a data-driven `action_table` definition (with jumps, nested calls/returns, random gates, and `action_table.opcode` script dispatch).",
        [
            new("table", new ReferenceKind("action_table"), true, "The `action_table` definition to execute."),
            new("subtable", new TextKind(), false, "Optional named sub-table inside `table.tables`."),
            new("start_index", new IntegerKind(), false, "Optional 0-based start index (defaults to 0)."),
            new("start_label", new TextKind(), false, "Optional entry `id` label to start at."),
            new("speaker_id", new TextKind(), false, "Optional speaker ID context passed to `action_table.opcode`."),
            new("state", new MapKind(new TextKind(), new ScalarKind()), false, "Optional initial runtime-only state scalars."),
            new("max_steps", new IntegerKind(), false, "Optional maximum executed steps before halting (default 256, max 4096)."),
            new("next", new ReferenceKind("event"), false, "Optional follow-up event after the table completes (when the table did not pause for input or end the game)."),
        ],
        """{ "type": "event", "id": "run_broker_table", "kind": "action_table", "table": "broker_actions", "start_label": "start" }""");

    public string Id => "interaction";

    public string Description => "Interacting with the area: objects and their verbs, the verb-noun parser, interact and sector exits, and asking characters about topics.";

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
        domain.DefinitionType(ActionTable);
        domain.Kind(new DefinitionKind("event", Ask, RunAsk));
        domain.Kind(new DefinitionKind("event", ActionTableEvent, RunActionTableEvent));
        domain.SetCheck("action_table", CheckActionTables);
        domain.Command(new AskCommand("ask"));
        domain.Command(new AskCommand("tell"));
        domain.Command(new TopicsCommand());
        domain.Command(new ByeCommand());
        const string dialogueSliceType = "{ speaker_id: string | null; speaker_name: string | null; faction: string | null; speaker_party: string | null; attitude: number; known_topics: string[]; asked_topics: string[]; session: { event_id: string | null; turn: number; speaker: string | null; prompt: string | null; topics: string[] | null; data: Record<string, boolean | number | string> } | null; speakers: Record<string, { attitude: number; meetings: number; last_area: string | null; last_step: number; asked_topics: string[]; once_topics: string[]; data: Record<string, boolean | number | string> }> }";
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
        domain.ScriptOperation(new ScriptOperation(SetDialogueStateOp, ApplySetDialogueState));
        domain.ScriptOperation(new ScriptOperation(RunActionTableOp, ApplyRunActionTable));
        domain.ScriptQuery(new ScriptQuery(
            "dialogue_session",
            "Returns the active scripted/typed conversation session state (open, event_id, speaker identity, attitude, turn, prompt, topics, session data, and persistent speaker data), or null when no conversation session is active.",
            [],
            ScriptField.RecordOf("session", DialogueSessionInfo, "Active dialogue session and persistent speaker data, or null.", nullable: true),
            (context, _) => CampaignContext.Of(context).Runner.Asking.DialogueSessionView()));
    }

    private static readonly ScriptRecord DialogueSessionInfo = new(
        "DialogueSession",
        "Active scripted/typed conversation session state and persistent per-speaker data.",
        [
            new("open", ExprType.Boolean, "True while an ask conversation is open."),
            new("event_id", ExprType.Text, "Qualified ID of the open/active ask event, or \"\"."),
            new("speaker_id", ExprType.Text, "Resolved speaker ID, or \"\"."),
            new("character", ExprType.Text, "The ID of the character the party is talking to, whatever speaker_id the event gives its memory; null when it talks to nobody in particular.", Nullable: true),
            new("speaker_name", ExprType.Text, "Active speaker display name, or \"\"."),
            new("speaker_faction", ExprType.Text, "Active speaker faction, or \"\"."),
            new("speaker_party", ExprType.Text, "ID of the party the speaker is in, or \"\"."),
            new("attitude", ExprType.Number, "Current speaker's persisted dialogue attitude."),
            new("turn", ExprType.Number, "Number of turns taken in this conversation session."),
            new("prompt", ExprType.Text, "Current ask prompt text."),
            new("topics", ExprType.Text, "Current offered topic chips.", List: true),
            ScriptField.ScalarMap("data", "Session-scoped scalar map (aliases, pronouns, modes, etc.), saved while the conversation is open."),
            ScriptField.ScalarMap("persistent", "Speaker's persisted scalar map surviving across conversations and saves."),
        ]);

    private static readonly DefinitionType SetDialogueStateOp = new(
        "set_dialogue_state",
        "Updates active conversation session state (data, prompt, speaker, topics, clear_session, close) and/or per-speaker persistent data.",
        [
            new("speaker_id", new TextKind(), false, "Optional speaker ID for persistent data (defaults to the active speaker)."),
            new("session", new TextKind(), false, "Optional JSON object of session scalar updates (set key to null to remove)."),
            new("persistent", new TextKind(), false, "Optional JSON object of persistent per-speaker scalar updates (set key to null to remove)."),
            new("prompt", new TextKind(), false, "Optional prompt text override for the open ask conversation (empty string clears override)."),
            new("speaker", new TextKind(), false, "Optional speaker display name override for the open ask conversation (empty string clears override)."),
            new("topics", new ListKind(new TextKind()), false, "Optional override list of topic chips shown for the open ask conversation."),
            new("clear_session", new BooleanKind(), false, "If true, clears session data and prompt/speaker/topic overrides before applying new patches."),
            new("close", new BooleanKind(), false, "If true, closes the open ask conversation and clears its session."),
        ],
        """{ "op": "set_dialogue_state", "session": "{\"last_topic\":\"relic\",\"pronoun_it\":\"relic\"}", "persistent": "{\"met_stage\":2}" }""");

    private static readonly DefinitionType RunActionTableOp = new(
        "run_action_table",
        "Executes a data-driven `action_table` definition (with jumps, nested calls/returns, random gates, runtime-only state, and `action_table.opcode` dispatch).",
        [
            new("table", new ReferenceKind("action_table"), true, "Qualified ID (module:id) of the `action_table` definition to run."),
            new("subtable", new TextKind(), false, "Optional named sub-table inside `table.tables`."),
            new("start_index", new IntegerKind(), false, "Optional 0-based start index (defaults to 0)."),
            new("start_label", new TextKind(), false, "Optional entry `id` label to start at."),
            new("speaker_id", new TextKind(), false, "Optional speaker ID context passed to `action_table.opcode`."),
            new("state_json", new TextKind(), false, "Optional JSON object string of initial runtime-only state scalars."),
            new("max_steps", new IntegerKind(), false, "Optional maximum executed steps (default 256, max 4096)."),
        ],
        """{ "op": "run_action_table", "table": "my-camp:broker_actions", "start_label": "start" }""");

    private static void ApplySetDialogueState(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        string? speakerId = json.TryGetProperty("speaker_id", out JsonElement sidEl) && sidEl.ValueKind == JsonValueKind.String ? sidEl.GetString() : null;
        string? sessionJson = json.TryGetProperty("session", out JsonElement sessEl) && sessEl.ValueKind == JsonValueKind.String ? sessEl.GetString() : null;
        string? persistentJson = json.TryGetProperty("persistent", out JsonElement persEl) && persEl.ValueKind == JsonValueKind.String ? persEl.GetString() : null;
        string? prompt = json.TryGetProperty("prompt", out JsonElement prEl) && prEl.ValueKind == JsonValueKind.String ? prEl.GetString() : null;
        string? speaker = json.TryGetProperty("speaker", out JsonElement spkEl) && spkEl.ValueKind == JsonValueKind.String ? spkEl.GetString() : null;
        List<string>? topics = null;
        if (json.TryGetProperty("topics", out JsonElement topsEl) && topsEl.ValueKind == JsonValueKind.Array)
        {
            topics = [];
            foreach (JsonElement item in topsEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    topics.Add(item.GetString()!);
                }
            }
        }

        bool clearSession = json.TryGetProperty("clear_session", out JsonElement csEl) && csEl.ValueKind == JsonValueKind.True;
        bool close = json.TryGetProperty("close", out JsonElement clEl) && clEl.ValueKind == JsonValueKind.True;

        campaign.Runner.Asking.ApplyDialogueStateOp(speakerId, sessionJson, persistentJson, prompt, speaker, topics, clearSession, close, campaign.FactSink);
    }

    private static void ApplyRunActionTable(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        string tableId = json.GetProperty("table").GetString()!;
        string? subtable = json.TryGetProperty("subtable", out JsonElement stEl) && stEl.ValueKind == JsonValueKind.String ? stEl.GetString() : null;
        int startIndex = json.TryGetProperty("start_index", out JsonElement siEl) && siEl.TryGetInt32(out int si) ? si : 0;
        string? startLabel = json.TryGetProperty("start_label", out JsonElement slEl) && slEl.ValueKind == JsonValueKind.String ? slEl.GetString() : null;
        string? speakerId = json.TryGetProperty("speaker_id", out JsonElement spEl) && spEl.ValueKind == JsonValueKind.String ? spEl.GetString() : null;
        string? stateJson = json.TryGetProperty("state_json", out JsonElement sjEl) && sjEl.ValueKind == JsonValueKind.String ? sjEl.GetString() : null;
        int? maxSteps = json.TryGetProperty("max_steps", out JsonElement msEl) && msEl.TryGetInt32(out int ms) ? ms : null;

        campaign.Runner.Asking.RunActionTableFromScript(tableId, subtable, startIndex, startLabel, speakerId, stateJson, maxSteps, context.Dice, campaign.FactSink);
    }

    private static IDefinition? RunAsk(DomainContext context, IDefinition evt)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        campaign.Runner.Asking.OpenAsk((Definition)evt, campaign.FactSink);
        return null;
    }

    private static IDefinition? RunActionTableEvent(DomainContext context, IDefinition evt)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        return campaign.Runner.Asking.RunActionTableEvent((Definition)evt, context.Dice, campaign.FactSink);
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

    /// <summary><c>ask</c>/<c>tell</c>: asks the open conversation, or a character here, about a topic.</summary>
    private sealed class AskCommand(string verb) : Command<string>
    {
        public override string Verb => verb;

        public override bool Extensible => true;

        public override IReadOnlyList<string> Syntax => [$"{verb} <topic>", $"{verb} <name> about <topic>"];

        public override string Description => "Asks the open conversation about a topic, or a character beside the party about one.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out string payload)
        {
            payload = string.Join(" ", words.Skip(1));
            return true;
        }

        public override void Run(DomainContext context, string payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            string rawPayload = ExtractRawAskPayload(campaign.Runner.CurrentRawCommand, verb, payload);
            if (!campaign.Runner.AreaObjects.TryAskAbout(payload, context.Dice, campaign.FactSink, rawPayload, verb))
            {
                campaign.Runner.Asking.AskTopic(rawPayload, context.Dice, campaign.FactSink, parsedKeyword: payload, verb: verb);
            }

            campaign.Runner.PartyStatus.EnsureEmptyPartyWipeFallback(campaign.Campaign.Area, context.Dice, campaign.FactSink);
        }

        private static string ExtractRawAskPayload(string? rawCommand, string verb, string fallbackPayload)
        {
            if (rawCommand is null)
            {
                return fallbackPayload;
            }

            string trimmedStart = rawCommand.TrimStart();
            if (!trimmedStart.StartsWith(verb, StringComparison.OrdinalIgnoreCase))
            {
                return fallbackPayload;
            }

            if (trimmedStart.Length == verb.Length)
            {
                return "";
            }

            if (!char.IsWhiteSpace(trimmedStart[verb.Length]))
            {
                return fallbackPayload;
            }

            return trimmedStart[verb.Length..].TrimStart();
        }
    }

    private static void CheckActionTables(IDefinitionLookup definitions, Action<ModuleDiagnostic> report)
    {
        RuleSet rules = CampaignContext.RulesOf(definitions);

        static void ReportError(Definition def, string rule, string path, string message, Action<ModuleDiagnostic> report)
        {
            (string module, string file, string jsonPath) = def.DiagnosticLocation(path);
            report(new ModuleDiagnostic(rule, message, module, file, jsonPath));
        }

        static bool TryGetEntryList(Definition table, string? subtable, out JsonElement entries, out Dictionary<string, int> labels)
        {
            labels = new Dictionary<string, int>(StringComparer.Ordinal);
            string normalizedSub = string.IsNullOrWhiteSpace(subtable) ? "" : subtable.Trim();
            if (normalizedSub.Length > 0)
            {
                if (!table.Json.TryGetProperty("tables", out JsonElement tablesEl)
                    || tablesEl.ValueKind != JsonValueKind.Object
                    || !tablesEl.TryGetProperty(normalizedSub, out entries)
                    || entries.ValueKind != JsonValueKind.Array)
                {
                    entries = default;
                    return false;
                }
            }
            else
            {
                if (!table.Json.TryGetProperty("entries", out entries) || entries.ValueKind != JsonValueKind.Array)
                {
                    entries = default;
                    return false;
                }
            }

            int count = entries.GetArrayLength();
            for (int i = 0; i < count; i++)
            {
                JsonElement item = entries[i];
                if (item.TryGetProperty("id", out JsonElement idEl)
                    && idEl.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(idEl.GetString()))
                {
                    labels.TryAdd(idEl.GetString()!.Trim(), i);
                }
            }

            return true;
        }

        void ValidateEntryList(Definition table, string? currentSubtable, JsonElement entries, string basePath)
        {
            Dictionary<string, int> labels = new(StringComparer.Ordinal);
            int count = entries.GetArrayLength();
            for (int i = 0; i < count; i++)
            {
                JsonElement item = entries[i];
                if (item.TryGetProperty("id", out JsonElement idEl)
                    && idEl.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(idEl.GetString()))
                {
                    string lbl = idEl.GetString()!.Trim();
                    if (!labels.TryAdd(lbl, i))
                    {
                        ReportError(table, "action_table.label", $"{basePath}[{i}].id", $"Duplicate action_table label '{lbl}'.", report);
                    }
                }
            }

            for (int i = 0; i < count; i++)
            {
                JsonElement entry = entries[i];
                string entryPath = $"{basePath}[{i}]";
                if (entry.TryGetProperty("chance", out JsonElement chanceEl) && chanceEl.TryGetDecimal(out decimal chance))
                {
                    if (chance < 0m || chance > 100m)
                    {
                        ReportError(table, "action_table.chance", $"{entryPath}.chance", $"action_table chance {chance} must be between 0 and 100.", report);
                    }
                }

                foreach (string jumpField in new[] { "next", "else_next" })
                {
                    if (!entry.TryGetProperty(jumpField, out JsonElement targetEl))
                    {
                        continue;
                    }

                    if (targetEl.ValueKind == JsonValueKind.Number && targetEl.TryGetInt32(out int idx))
                    {
                        if (idx < 0 || idx >= count)
                        {
                            ReportError(table, "action_table.target", $"{entryPath}.{jumpField}", $"action_table '{table.QualifiedId}' {jumpField} index {idx} is out of range (0..{Math.Max(0, count - 1)}).", report);
                        }
                    }
                    else if (targetEl.ValueKind == JsonValueKind.String)
                    {
                        string lbl = targetEl.GetString()?.Trim() ?? "";
                        if (lbl.Length == 0 || !labels.ContainsKey(lbl))
                        {
                            ReportError(table, "action_table.target", $"{entryPath}.{jumpField}", $"action_table '{table.QualifiedId}' has no label '{lbl}' for '{jumpField}'.", report);
                        }
                    }
                    else
                    {
                        ReportError(table, "action_table.target", $"{entryPath}.{jumpField}", $"action_table '{jumpField}' must be a 0-based integer index or an entry id label.", report);
                    }
                }

                if (entry.TryGetProperty("call", out JsonElement callEl) && callEl.ValueKind == JsonValueKind.Object)
                {
                    Definition targetTable = table;
                    bool explicitTable = callEl.TryGetProperty("table", out _);
                    if (explicitTable)
                    {
                        if (!rules.References.TryGetValue((table, $"{entryPath}.call.table"), out Definition? refTable))
                        {
                            continue;
                        }

                        targetTable = refTable;
                    }

                    string? targetSubtable = callEl.TryGetProperty("subtable", out JsonElement stEl) && stEl.ValueKind == JsonValueKind.String
                        ? stEl.GetString()
                        : (!explicitTable ? currentSubtable : null);
                    if (!TryGetEntryList(targetTable, targetSubtable, out JsonElement targetEntries, out Dictionary<string, int> targetLabels))
                    {
                        string desc = string.IsNullOrWhiteSpace(targetSubtable) ? "root 'entries'" : $"subtable '{targetSubtable}'";
                        ReportError(table, "action_table.target", $"{entryPath}.call", $"action_table '{targetTable.QualifiedId}' has no {desc}.", report);
                        continue;
                    }

                    int targetCount = targetEntries.GetArrayLength();
                    if (callEl.TryGetProperty("label", out JsonElement lblEl) && lblEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(lblEl.GetString()))
                    {
                        string lbl = lblEl.GetString()!.Trim();
                        if (!targetLabels.ContainsKey(lbl))
                        {
                            ReportError(table, "action_table.target", $"{entryPath}.call.label", $"action_table '{targetTable.QualifiedId}' has no label '{lbl}'.", report);
                        }
                    }
                    else if (callEl.TryGetProperty("index", out JsonElement idxEl) && idxEl.TryGetInt32(out int callIdx))
                    {
                        if (callIdx < 0 || (targetCount > 0 && callIdx >= targetCount) || (targetCount == 0 && callIdx != 0))
                        {
                            ReportError(table, "action_table.target", $"{entryPath}.call.index", $"action_table '{targetTable.QualifiedId}' call index {callIdx} is out of range.", report);
                        }
                    }
                }
            }
        }

        foreach (Definition table in rules.OfType(ActionTable))
        {
            bool hasEntries = table.Json.TryGetProperty("entries", out JsonElement entriesEl) && entriesEl.ValueKind == JsonValueKind.Array;
            bool hasTables = table.Json.TryGetProperty("tables", out JsonElement tablesEl) && tablesEl.ValueKind == JsonValueKind.Object;
            if (!hasEntries && !hasTables)
            {
                ReportError(table, "action_table.entries", "$", $"action_table '{table.QualifiedId}' must define 'entries', 'tables', or both.", report);
                continue;
            }

            if (hasEntries)
            {
                ValidateEntryList(table, null, entriesEl, "$.entries");
            }

            if (hasTables)
            {
                foreach (JsonProperty sub in tablesEl.EnumerateObject())
                {
                    if (sub.Value.ValueKind == JsonValueKind.Array)
                    {
                        ValidateEntryList(table, sub.Name, sub.Value, $"$.tables.{sub.Name}");
                    }
                }
            }
        }

        foreach (Definition evt in rules.OfType(DefinitionTypes.Event).Where(e => e.Json.GetProperty("kind").GetString() == ActionTableEvent.Name))
        {
            if (!rules.References.TryGetValue((evt, "$.table"), out Definition? targetTable))
            {
                continue;
            }

            string? subtable = evt.Json.TryGetProperty("subtable", out JsonElement stEl) && stEl.ValueKind == JsonValueKind.String
                ? stEl.GetString()
                : null;
            if (!TryGetEntryList(targetTable, subtable, out JsonElement targetEntries, out Dictionary<string, int> targetLabels))
            {
                string desc = string.IsNullOrWhiteSpace(subtable) ? "root 'entries'" : $"subtable '{subtable}'";
                ReportError(evt, "action_table.target", string.IsNullOrWhiteSpace(subtable) ? "$.table" : "$.subtable", $"action_table '{targetTable.QualifiedId}' has no {desc}.", report);
                continue;
            }

            int targetCount = targetEntries.GetArrayLength();
            if (evt.Json.TryGetProperty("start_label", out JsonElement slEl) && slEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(slEl.GetString()))
            {
                string lbl = slEl.GetString()!.Trim();
                if (!targetLabels.ContainsKey(lbl))
                {
                    ReportError(evt, "action_table.target", "$.start_label", $"action_table '{targetTable.QualifiedId}' has no label '{lbl}'.", report);
                }
            }
            else if (evt.Json.TryGetProperty("start_index", out JsonElement siEl) && siEl.TryGetInt32(out int startIdx))
            {
                if (startIdx < 0 || (targetCount > 0 && startIdx >= targetCount) || (targetCount == 0 && startIdx != 0))
                {
                    ReportError(evt, "action_table.target", "$.start_index", $"action_table '{targetTable.QualifiedId}' start_index {startIdx} is out of range.", report);
                }
            }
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
            string displayTarget = payload[(payload.IndexOf(' ') + 1)..].Trim();
            if (displayTarget.Equals("at", StringComparison.OrdinalIgnoreCase))
            {
                campaign.FactSink.Add(new RefusedFact("look at what?"));
                return;
            }

            if (displayTarget.StartsWith("at ", StringComparison.OrdinalIgnoreCase))
            {
                displayTarget = displayTarget[3..].TrimStart();
            }

            if (!VerbNoun(context, payload))
            {
                campaign.FactSink.Add(new RefusedFact($"there is nothing matching '{displayTarget}' to look at here."));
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
            if (!words.Skip(1).Any(word => aims.Contains(word, StringComparer.OrdinalIgnoreCase)))
            {
                return false;
            }

            // Yield `cast <member> <spell...> at|on <party-member>` to SpellsDomain.CastCommand unless
            // the current area defines an explicit cast rule or the spell is a world-targeted field spell.
            if (verb == "cast" && ShouldYieldCastToSpellsDomain(words, context))
            {
                return false;
            }

            return true;
        }

        private static bool ShouldYieldCastToSpellsDomain(IReadOnlyList<string> words, DomainContext context)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            IReadOnlyList<Characters.Character> party = campaign.Campaign.Party;
            if (words.Count < 4 || !CampaignRunner.TryResolveMemberToken(party, words[1], out int casterMember))
            {
                return false;
            }

            List<string> clean = [words[0], words[1]];
            for (int i = 2; i < words.Count; i++)
            {
                if ((words[i].Equals("--power", StringComparison.OrdinalIgnoreCase)
                    || words[i].Equals("-p", StringComparison.OrdinalIgnoreCase)
                    || words[i].Equals("--context", StringComparison.OrdinalIgnoreCase))
                    && i + 1 < words.Count)
                {
                    i++;
                    continue;
                }

                clean.Add(words[i]);
            }

            string cleanLine = string.Join(" ", clean);
            if (campaign.Runner.AreaObjects.HasExplicitCastRule(cleanLine))
            {
                return false;
            }

            int prepIdx = -1;
            for (int i = clean.Count - 2; i >= 3; i--)
            {
                if (clean[i].Equals("at", StringComparison.OrdinalIgnoreCase)
                    || clean[i].Equals("on", StringComparison.OrdinalIgnoreCase))
                {
                    string afterCandidate = string.Join(" ", clean.Skip(i + 1));
                    if (CampaignRunner.TryResolveMemberToken(party, afterCandidate, out _))
                    {
                        prepIdx = i;
                        break;
                    }
                }
            }

            if (prepIdx < 0)
            {
                return false;
            }

            string spellToken = string.Join(" ", clean.Skip(2).Take(prepIdx - 2));
            Characters.Character? caster = casterMember >= 1 && casterMember <= party.Count ? party[casterMember - 1] : null;
            Definition? spell = Spells.TryFindSpellByNameOrId(campaign.Rules, campaign.Campaign, caster, spellToken, out _);
            if (spell is not null
                && spell.Json.TryGetProperty("field", out System.Text.Json.JsonElement field)
                && field.TryGetProperty("target", out System.Text.Json.JsonElement targetEl)
                && WorldSpellOperations.IsWorldTargetKind(targetEl.GetString()!))
            {
                return false;
            }

            return true;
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
    private static readonly string[] Fields = ["event", "keywords", "active_speaker", "known_topics", "speakers", "session", "speaker_bound_wait", "reopens"];

    public override string Id => "ask";

    public override int Version => 1;

    public override AskWait Create() => new();

    public override void Write(Utf8JsonWriter writer, AskWait state)
    {
        if (state.Event is Definition ask)
        {
            writer.WriteString("event", ask.QualifiedId);
        }

        if (state.Reopens)
        {
            writer.WriteBoolean("reopens", true);
        }

        if ((state.Event is not null || state.Reopens) && state.Keywords.Count > 0)
        {
            writer.WriteStartArray("keywords");
            foreach (string keyword in state.Keywords)
            {
                writer.WriteStringValue(keyword);
            }

            writer.WriteEndArray();
        }

        if (state.ActiveSpeakerId is not null)
        {
            writer.WriteStartObject("active_speaker");
            writer.WriteString("id", state.ActiveSpeakerId);
            if (state.ActiveCharacterId is not null)
            {
                writer.WriteString("character", state.ActiveCharacterId);
            }

            if (state.ActiveSpeakerName is not null)
            {
                writer.WriteString("name", state.ActiveSpeakerName);
            }

            if (state.ActiveSpeakerFaction is not null)
            {
                writer.WriteString("faction", state.ActiveSpeakerFaction);
            }

            if (state.ActivePartyId is not null)
            {
                writer.WriteString("party", state.ActivePartyId);
            }

            writer.WriteEndObject();
        }

        if (state.SpeakerBoundWait)
        {
            writer.WriteBoolean("speaker_bound_wait", true);
        }

        if (state.Session is DialogueSession session && (state.Event is not null || state.Reopens || state.SpeakerBoundWait))
        {
            writer.WriteStartObject("session");
            if (session.EventId is not null)
            {
                writer.WriteString("event_id", session.EventId);
            }

            if (session.SpeakerId is not null)
            {
                writer.WriteString("speaker_id", session.SpeakerId);
            }

            writer.WriteNumber("turn", session.Turn);
            if (session.SpeakerOverride is not null)
            {
                writer.WriteString("speaker", session.SpeakerOverride);
            }

            if (session.PromptOverride is not null)
            {
                writer.WriteString("prompt", session.PromptOverride);
            }

            if (session.TopicsOverride is not null)
            {
                writer.WriteStartArray("topics");
                foreach (string topic in session.TopicsOverride)
                {
                    writer.WriteStringValue(topic);
                }

                writer.WriteEndArray();
            }

            if (session.Data.Count > 0)
            {
                WriteScalarMap(writer, "data", session.Data);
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

                if (mem.Data.Count > 0)
                {
                    WriteScalarMap(writer, "data", mem.Data);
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
            wait.ActiveCharacterId = activeEl.TryGetProperty("character", out JsonElement who) && who.ValueKind == JsonValueKind.String ? who.GetString() : null;
            wait.ActiveSpeakerName = activeEl.TryGetProperty("name", out JsonElement sname) && sname.ValueKind == JsonValueKind.String ? sname.GetString() : null;
            wait.ActiveSpeakerFaction = activeEl.TryGetProperty("faction", out JsonElement sfac) && sfac.ValueKind == JsonValueKind.String ? sfac.GetString() : null;
            wait.ActivePartyId = activeEl.TryGetProperty("party", out JsonElement srp) && srp.ValueKind == JsonValueKind.String ? srp.GetString() : null;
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

                if (obj.TryGetProperty("data", out JsonElement dataEl) && dataEl.ValueKind == JsonValueKind.Object)
                {
                    ReadScalarMap(dataEl, mem.Data);
                }
            }
        }

        if (json.TryGetProperty("speaker_bound_wait", out JsonElement sbwEl) && sbwEl.ValueKind == JsonValueKind.True)
        {
            wait.SpeakerBoundWait = true;
        }

        wait.Reopens = json.TryGetProperty("reopens", out JsonElement reopens) && reopens.ValueKind == JsonValueKind.True;
        DialogueSession? parsedSession = null;
        if (json.TryGetProperty("session", out JsonElement sessionEl) && sessionEl.ValueKind == JsonValueKind.Object)
        {
            parsedSession = new DialogueSession
            {
                EventId = sessionEl.TryGetProperty("event_id", out JsonElement evId) && evId.ValueKind == JsonValueKind.String ? evId.GetString() : null,
                SpeakerId = sessionEl.TryGetProperty("speaker_id", out JsonElement spId) && spId.ValueKind == JsonValueKind.String ? spId.GetString() : null,
                Turn = sessionEl.TryGetProperty("turn", out JsonElement turnEl) && turnEl.TryGetInt32(out int turn) ? Math.Max(0, turn) : 0,
                SpeakerOverride = sessionEl.TryGetProperty("speaker", out JsonElement spkOv) && spkOv.ValueKind == JsonValueKind.String ? spkOv.GetString() : null,
                PromptOverride = sessionEl.TryGetProperty("prompt", out JsonElement prOv) && prOv.ValueKind == JsonValueKind.String ? prOv.GetString() : null,
            };
            if (sessionEl.TryGetProperty("topics", out JsonElement topsEl) && topsEl.ValueKind == JsonValueKind.Array)
            {
                List<string> topicsList = [];
                foreach (JsonElement item in topsEl.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                    {
                        topicsList.Add(item.GetString()!.Trim());
                    }
                }

                parsedSession.TopicsOverride = topicsList;
            }

            if (sessionEl.TryGetProperty("data", out JsonElement sDataEl) && sDataEl.ValueKind == JsonValueKind.Object)
            {
                ReadScalarMap(sDataEl, parsedSession.Data);
            }
        }

        if (!json.TryGetProperty("event", out JsonElement id))
        {
            if (wait.Reopens)
            {
                ReadKeywords(json, wait, context);
            }
            else if (json.TryGetProperty("keywords", out _))
            {
                context.Error("$.keywords", "keywords belong to an open conversation; give its event.");
            }

            if ((wait.SpeakerBoundWait || wait.Reopens) && parsedSession is not null)
            {
                wait.Session = parsedSession;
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
        wait.Session = parsedSession;
        ReadKeywords(json, wait, context);
        return wait;
    }

    private static void ReadKeywords(JsonElement json, AskWait wait, StateReadContext context)
    {
        if (!json.TryGetProperty("keywords", out JsonElement keywords))
        {
            return;
        }

        if (keywords.ValueKind != JsonValueKind.Array)
        {
            context.Error("$.keywords", "keywords must be an array of keyword strings.");
            return;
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
    }

    private static void WriteScalarMap(Utf8JsonWriter writer, string propertyName, Dictionary<string, Value> map)
    {
        writer.WriteStartObject(propertyName);
        foreach ((string k, Value v) in map.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            switch (v.Type)
            {
                case ExprType.Boolean:
                    writer.WriteBoolean(k, v.Boolean);
                    break;
                case ExprType.Number:
                    writer.WriteNumber(k, v.Number);
                    break;
                default:
                    writer.WriteString(k, v.Text);
                    break;
            }
        }

        writer.WriteEndObject();
    }

    private static void ReadScalarMap(JsonElement obj, Dictionary<string, Value> target)
    {
        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            switch (prop.Value.ValueKind)
            {
                case JsonValueKind.True:
                case JsonValueKind.False:
                    target[prop.Name] = Value.Of(prop.Value.GetBoolean());
                    break;
                case JsonValueKind.Number when prop.Value.TryGetDecimal(out decimal num):
                    target[prop.Name] = Value.Of(num);
                    break;
                case JsonValueKind.String:
                    target[prop.Name] = Value.Of(prop.Value.GetString() ?? "");
                    break;
            }
        }
    }
}
