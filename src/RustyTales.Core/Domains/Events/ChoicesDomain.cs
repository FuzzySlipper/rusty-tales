using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Modules;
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

    /// <summary>A typed-answer prompt event waiting for an answer or cancellation.</summary>
    public Definition? Prompt { get; set; }

    /// <summary>Whether any choice waits.</summary>
    public bool Waiting => Menu is not null || Check is not null || Pay is not null || Prompt is not null;
}

/// <summary>
/// An event chain's choices: the menu and pay event kinds, a member-chosen
/// check's wait, and the <c>choose</c> command that answers them.
/// </summary>
public sealed class ChoicesDomain : ITalesDomain
{
    /// <summary>The waiting choice, saved.</summary>
    public static ChoiceSection Section { get; } = new();

    /// <summary>The menu event kind: options the player chooses between.</summary>
    public static DefinitionType Menu { get; } = new(
        "menu",
        "Asks the party to choose; play waits for a choose command.",
        [
            new("text", new TextKind(), true, "The question."),
            new("options", new ListKind(new ObjectKind(
            [
                new("label", new TextKind(), true, "What the option says."),
                new("when", EventTypes.Guard, false, "Offered only when this is true."),
                new("next", new ReferenceKind("event"), false, "The event if chosen; without it, the chain ends."),
            ])), true, "The options, in order; choose takes the number shown."),
            EventTypes.Picture,
            EventTypes.Sound,
            EventTypes.Music,
        ],
        """{ "type": "event", "id": "gate_choice", "kind": "menu", "text": "Force the gate?", "options": [ { "label": "Force it", "next": "forced" }, { "label": "Leave it" } ] }""");

    /// <summary>The pay event kind: a payment from the party or a member.</summary>
    public static DefinitionType Pay { get; } = new(
        "pay",
        "Requests a currency payment and/or item hand-in from the party or a chosen active member (FRUA Who Pays). Follows on_success (or next) when paid, or on_failure when unaffordable.",
        [
            new("text", new TextKind(), false, "Optional narration shown before the payment."),
            new("member", new MemberSelectorKind(AllowChoose: true, AllowSelected: true, AllowParty: true), false, "Who pays: \"party\" (default; pooled across the active party), a 1-based party slot, \"choose\" (prompts the player to pick one member with choose <n>), or \"selected\" (reuses the last chosen/checked member)."),
            new("prompt", new TextKind(), false, "Prompt shown when member is \"choose\"."),
            new("currency", new ReferenceKind("currency"), false, "Currency requested; required with amount."),
            new("amount", new ExpressionKind(ExprType.Number, Roots.Campaign | Roots.Area), false, "Amount of currency requested; required with currency."),
            new("item", new ReferenceKind("item"), false, "Optional item requested."),
            new("count", new ExpressionKind(ExprType.Number, Roots.Campaign | Roots.Area), false, "How many copies of item are requested (defaults to 1 when item is given)."),
            new("on_success", new ReferenceKind("event"), false, "Event run when the payment succeeds (falls back to next)."),
            new("on_failure", new ReferenceKind("event"), false, "Event run when the chosen member or party cannot pay."),
            EventTypes.Next, EventTypes.Picture, EventTypes.Sound, EventTypes.Music,
        ],
        """{ "type": "event", "id": "bridge_toll", "kind": "pay", "member": "choose", "prompt": "Who pays the 10 gold bridge toll?", "currency": "classic:gold", "amount": "10", "on_success": "cross_bridge", "on_failure": "turned_away" }""");

    /// <summary>The prompt event kind: free-text typed answer compared against accepted answers.</summary>
    public static DefinitionType Prompt { get; } = new(
        "prompt",
        "Prompts the player for free text (`answer <text>`), normalizes case and whitespace, compares against accepted answers without leaking hints, and branches to on_success (or next) or on_failure (with optional retry and cancellation).",
        [
            new("text", new TextKind(), true, "Prompt text shown to the player. Accepted answers are never shown in the prompt."),
            new("answers", new ListKind(new TextKind()), true, "One or more accepted answers; compared case-insensitively with leading/trailing whitespace trimmed and internal whitespace collapsed."),
            new("on_success", new ReferenceKind("event"), false, "Event run when the typed answer matches (falls back to next)."),
            new("on_failure", new ReferenceKind("event"), false, "Event run when the typed answer does not match."),
            new("retry", new BooleanKind(), false, "If true, a wrong answer keeps the prompt open for another try (after optional failure_text and on_failure, unless on_failure ends play or opens another wait). Defaults to false."),
            new("failure_text", new TextKind(), false, "Optional narration emitted when the typed answer does not match."),
            new("allow_cancel", new BooleanKind(), false, "If true (default), the player may back out with cancel, leave or bye."),
            new("on_cancel", new ReferenceKind("event"), false, "Optional event run when the player cancels."),
            new("cancel_text", new TextKind(), false, "Optional narration emitted when the player cancels."),
            EventTypes.Next, EventTypes.Picture, EventTypes.Sound, EventTypes.Music,
        ],
        """{ "type": "event", "id": "riddle_door", "kind": "prompt", "text": "The stone face asks: Speak the name of the founder.", "answers": ["aldric", "king aldric"], "on_success": "door_opens", "on_failure": "riddle_wrong", "retry": true, "allow_cancel": true }""");

    /// <summary>The input_number event kind: prompts for an integer and stores it in a declared numeric variable.</summary>
    public static DefinitionType InputNumber { get; } = new(
        "input_number",
        "Prompts the player for an integer (`answer <number>`), validates optional min/max bounds, stores the entered number in a declared campaign or area variable, and chains to next (or on_cancel when cancelled).",
        [
            new("text", new TextKind(), true, "Prompt text shown to the player."),
            new("bind", new ReferenceKind("variable"), true, "Campaign or area variable (value_type \"number\") to store the entered integer into."),
            new("min", new IntegerKind(), false, "Optional minimum accepted integer (inclusive)."),
            new("max", new IntegerKind(), false, "Optional maximum accepted integer (inclusive)."),
            new("default", new IntegerKind(), false, "Optional default integer used when the player submits an empty answer."),
            new("allow_cancel", new BooleanKind(), false, "If true (default), the player may back out with cancel, leave or bye."),
            new("on_cancel", new ReferenceKind("event"), false, "Optional event run when the player cancels."),
            new("cancel_text", new TextKind(), false, "Optional narration emitted when the player cancels."),
            EventTypes.Next, EventTypes.Picture, EventTypes.Sound, EventTypes.Music,
        ],
        """{ "type": "event", "id": "ask_wager", "kind": "input_number", "text": "How many coins do you wager?", "bind": "wager", "min": 0, "max": 99, "default": 10, "next": "check_wager" }""");

    /// <summary>The input_text event kind: prompts for an arbitrary string and stores it in a declared text variable.</summary>
    public static DefinitionType InputText { get; } = new(
        "input_text",
        "Prompts the player for an arbitrary string (`answer <text>`), validates optional max_length, stores the entered text in a declared campaign or area variable, and chains to next (or on_cancel when cancelled).",
        [
            new("text", new TextKind(), true, "Prompt text shown to the player."),
            new("bind", new ReferenceKind("variable"), true, "Campaign or area variable (value_type \"text\") to store the entered string into."),
            new("max_length", new IntegerKind(), false, "Optional maximum character length (>= 1)."),
            new("allow_empty", new BooleanKind(), false, "If true, an empty answer is accepted as \"\" when no default is given (default false)."),
            new("default", new TextKind(), false, "Optional default text used when the player submits an empty answer."),
            new("allow_cancel", new BooleanKind(), false, "If true (default), the player may back out with cancel, leave or bye."),
            new("on_cancel", new ReferenceKind("event"), false, "Optional event run when the player cancels."),
            new("cancel_text", new TextKind(), false, "Optional narration emitted when the player cancels."),
            EventTypes.Next, EventTypes.Picture, EventTypes.Sound, EventTypes.Music,
        ],
        """{ "type": "event", "id": "ask_name", "kind": "input_text", "text": "What name shall we inscribe?", "bind": "inscription", "max_length": 24, "next": "show_inscription" }""");

    public string Id => "choices";

    public string Description => "An event chain's choices: menus, typed-answer prompts, a check or payment whose member the player picks, and choose/answer/cancel.";

    /// <summary>The waiting choice.</summary>
    public static ChainChoice StateOf(DomainState state) => state.Get(Section);

    /// <summary>The waiting choice, or null when the module set leaves this domain out.</summary>
    public static ChainChoice? Find(DomainState state) => state.Find(Section);

    /// <summary>Whether <paramref name="domains"/> has this domain.</summary>
    public static bool IsIn(DomainRegistry domains) => domains.Sections.Contains(Section);

    public void Register(DomainRegistration domain)
    {
        domain.StateSection(Section);
        domain.Kind(new DefinitionKind("event", Menu, RunMenu));
        domain.Kind(new DefinitionKind("event", Pay, RunPay));
        domain.Kind(new DefinitionKind("event", Prompt, RunPrompt));
        domain.Kind(new DefinitionKind("event", InputNumber, RunPrompt));
        domain.Kind(new DefinitionKind("event", InputText, RunPrompt));
        domain.Command(new ChooseCommand());
        domain.Command(new AnswerCommand());
        domain.Command(new CancelCommand());
        domain.Fact("menu", "A menu's text and the options offered, numbered as choose takes them.");
        domain.Fact("prompt", "A free-text or numeric prompt waiting for an answer (and whether it can be cancelled); never reveals accepted answers.");
        domain.Fact("answered", "The player's typed answer or cancellation of a waiting prompt.");
        domain.Fact("chose", "The option or member the player chose.");
        domain.Fact("pay", "A payment made, or refused for want of the money or items.");
        domain.SetCheck("event.pay", CheckPayments);
        domain.SetCheck("event.prompt", CheckPrompts);
        domain.SetCheck("event.input", CheckInputs);
    }

    private static void CheckPayments(IDefinitionLookup definitions, Action<ModuleDiagnostic> report)
    {
        RuleSet rules = CampaignContext.RulesOf(definitions);
        foreach (Definition definition in rules.OfType(DefinitionTypes.Event).Where(evt => evt.Json.GetProperty("kind").GetString() == Pay.Name))
        {
            void Error(string path, string message)
            {
                (string module, string file, string jsonPath) = definition.DiagnosticLocation(path);
                report(new ModuleDiagnostic("event.pay", message, module, file, jsonPath));
            }

            JsonElement json = definition.Json;
            if (json.TryGetProperty("member", out JsonElement member) && member.ValueKind == JsonValueKind.Number && member.GetInt32() < 1)
            {
                Error("$.member", "A pay event member number must be a positive whole number.");
            }

            bool hasCurrency = json.TryGetProperty("currency", out _);
            bool hasAmount = json.TryGetProperty("amount", out _);
            bool hasItem = json.TryGetProperty("item", out _);
            bool hasCount = json.TryGetProperty("count", out _);
            if (hasCurrency != hasAmount)
            {
                Error("$", "A pay event needs both \"currency\" and \"amount\", or neither.");
            }

            if (hasCount && !hasItem)
            {
                Error("$.count", "count requires item on a pay event.");
            }

            if (!hasCurrency && !hasItem)
            {
                Error("$", "A pay event must request a currency+amount, an item, or both.");
            }
        }
    }

    private static void CheckPrompts(IDefinitionLookup definitions, Action<ModuleDiagnostic> report)
    {
        RuleSet rules = CampaignContext.RulesOf(definitions);
        foreach (Definition definition in rules.OfType(DefinitionTypes.Event).Where(evt => evt.Json.GetProperty("kind").GetString() == Prompt.Name))
        {
            void Error(string path, string message)
            {
                (string module, string file, string jsonPath) = definition.DiagnosticLocation(path);
                report(new ModuleDiagnostic("event.prompt", message, module, file, jsonPath));
            }

            JsonElement json = definition.Json;
            if (string.IsNullOrWhiteSpace(json.GetProperty("text").GetString()))
            {
                Error("$.text", "A prompt event needs non-empty prompt text.");
            }

            JsonElement answers = json.GetProperty("answers");
            if (answers.GetArrayLength() == 0)
            {
                Error("$.answers", "A prompt event needs at least one accepted answer in \"answers\".");
            }
            else
            {
                int index = 0;
                foreach (JsonElement answer in answers.EnumerateArray())
                {
                    if (string.IsNullOrWhiteSpace(answer.GetString()))
                    {
                        Error($"$.answers[{index}]", "Accepted answers cannot be empty or whitespace.");
                    }

                    index++;
                }
            }

            if (json.TryGetProperty("on_success", out _) && json.TryGetProperty("next", out _))
            {
                Error("$", "Give at most one of \"on_success\" or \"next\" on a prompt event, not both.");
            }
        }
    }

    private static void CheckInputs(IDefinitionLookup definitions, Action<ModuleDiagnostic> report)
    {
        RuleSet rules = CampaignContext.RulesOf(definitions);
        foreach (Definition definition in rules.OfType(DefinitionTypes.Event))
        {
            string kind = definition.Json.GetProperty("kind").GetString()!;
            if (kind != InputNumber.Name && kind != InputText.Name)
            {
                continue;
            }

            void Error(string path, string message)
            {
                (string module, string file, string jsonPath) = definition.DiagnosticLocation(path);
                report(new ModuleDiagnostic($"event.{kind}", message, module, file, jsonPath));
            }

            JsonElement json = definition.Json;
            if (string.IsNullOrWhiteSpace(json.GetProperty("text").GetString()))
            {
                Error("$.text", $"An {kind} event needs non-empty prompt text.");
            }

            if (rules.References.TryGetValue((definition, "$.bind"), out Definition? boundVar))
            {
                string varType = boundVar.Json.GetProperty("value_type").GetString()!;
                string expectedType = kind == InputNumber.Name ? "number" : "text";
                if (varType != expectedType)
                {
                    Error("$.bind", $"{kind} requires a variable with value_type \"{expectedType}\", but '{boundVar.QualifiedId}' has value_type \"{varType}\".");
                }
            }

            if (kind == InputNumber.Name)
            {
                int? min = json.TryGetProperty("min", out JsonElement minEl) && minEl.TryGetInt32(out int lo) ? lo : null;
                int? max = json.TryGetProperty("max", out JsonElement maxEl) && maxEl.TryGetInt32(out int hi) ? hi : null;
                if (min is int loVal && max is int hiVal && loVal > hiVal)
                {
                    Error("$.min", $"min ({loVal}) cannot exceed max ({hiVal}).");
                }

                if (json.TryGetProperty("default", out JsonElement defEl) && defEl.TryGetInt32(out int defVal))
                {
                    if (min is int loBound && defVal < loBound)
                    {
                        Error("$.default", $"default ({defVal}) is below min ({loBound}).");
                    }

                    if (max is int hiBound && defVal > hiBound)
                    {
                        Error("$.default", $"default ({defVal}) is above max ({hiBound}).");
                    }
                }
            }
            else
            {
                int? maxLen = json.TryGetProperty("max_length", out JsonElement lenEl) && lenEl.TryGetInt32(out int len) ? len : null;
                if (maxLen is int ml && ml < 1)
                {
                    Error("$.max_length", "max_length must be a positive whole number.");
                }

                if (maxLen is int limit && json.TryGetProperty("default", out JsonElement defEl) && defEl.ValueKind == JsonValueKind.String
                    && defEl.GetString()!.Length > limit)
                {
                    Error("$.default", $"default text exceeds max_length ({limit}).");
                }
            }
        }
    }

    private static IDefinition? RunMenu(DomainContext context, IDefinition evt)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        campaign.Runner.Choices.Open((Definition)evt, campaign.FactSink);
        return null;
    }

    private static IDefinition? RunPay(DomainContext context, IDefinition evt)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        return campaign.Runner.Payments.RunPay((Definition)evt, context.Dice, campaign.FactSink);
    }

    private static IDefinition? RunPrompt(DomainContext context, IDefinition evt)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        campaign.Runner.Choices.OpenPrompt((Definition)evt, campaign.FactSink);
        return null;
    }

    private sealed class ChooseCommand : Command<int>
    {
        public override string Verb => "choose";

        // Protected modal choice input; extending could deadlock pending menus/checks.
        public override bool Extensible => false;

        public override IReadOnlyList<string> Syntax => ["choose <n>"];

        public override string Description => "Answers the waiting menu with its option n, or a check or payment with the member who makes it.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out int payload)
        {
            payload = 0;
            return words.Count == 2 && int.TryParse(words[1], out payload);
        }

        public override void Run(DomainContext context, int payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Choices.Choose(payload, context.Dice, campaign.FactSink);
            campaign.Runner.PartyStatus.EnsureEmptyPartyWipeFallback(campaign.Campaign.Area, context.Dice, campaign.FactSink);
        }
    }

    private sealed class AnswerCommand : Command<string>
    {
        public override string Verb => "answer";

        // Protected modal text-prompt input; extending could deadlock pending prompts.
        public override bool Extensible => false;

        public override IReadOnlyList<string> Syntax => ["answer <text>"];

        public override string Description => "Submits a typed answer to the waiting text prompt.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out string payload)
        {
            payload = words.Count >= 2 ? string.Join(" ", words.Skip(1)) : "";
            return words.Count >= 1 && words[0].Equals("answer", StringComparison.OrdinalIgnoreCase);
        }

        public override void Run(DomainContext context, string payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Choices.Answer(payload, context.Dice, campaign.FactSink);
            campaign.Runner.PartyStatus.EnsureEmptyPartyWipeFallback(campaign.Campaign.Area, context.Dice, campaign.FactSink);
        }
    }

    private sealed class CancelCommand : Command<bool>
    {
        public override string Verb => "cancel";

        // Protected modal text-prompt cancellation; extending could deadlock pending prompts.
        public override bool Extensible => false;

        public override IReadOnlyList<string> Syntax => ["cancel"];

        public override string Description => "Cancels and steps back from a waiting text prompt when cancellation is allowed.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out bool payload)
        {
            payload = true;
            return words.Count == 1 && words[0].Equals("cancel", StringComparison.OrdinalIgnoreCase);
        }

        public override void Run(DomainContext context, bool payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Choices.CancelPrompt(context.Dice, campaign.FactSink);
            campaign.Runner.PartyStatus.EnsureEmptyPartyWipeFallback(campaign.Campaign.Area, context.Dice, campaign.FactSink);
        }
    }
}

/// <summary>
/// <c>{ "menu"?: event, "check"?: event, "pay"?: event, "prompt"?: event }</c>, at most one of
/// them. An event the modules no longer have, or that is no longer of its
/// kind, is dropped with a warning and the chain no longer waits there.
/// </summary>
public sealed class ChoiceSection : StateSection<ChainChoice>
{
    private static readonly string[] Fields = ["menu", "check", "pay", "prompt"];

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

        if (state.Prompt is Definition prompt)
        {
            writer.WriteString("prompt", prompt.QualifiedId);
        }
    }

    public override ChainChoice Read(JsonElement json, StateReadContext context)
    {
        ChainChoice choice = new();
        if (json.ValueKind != JsonValueKind.Object)
        {
            context.Error("$", "The choice state must be an object { \"menu\"?, \"check\"?, \"pay\"?, \"prompt\"? }.");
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
        choice.Prompt = Event(json, "prompt", rules, context);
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

        string foundKind = found.Json.GetProperty("kind").GetString()!;
        bool matches = foundKind == kind
            || (kind == "prompt" && foundKind is "input_number" or "input_text")
            || (kind == "menu" && foundKind == "select_member");
        if (!matches)
        {
            context.Dropped($"$.{kind}", $"{found.QualifiedId} is no longer a {kind} event.");
            return null;
        }

        return found;
    }
}
