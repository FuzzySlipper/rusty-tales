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
        domain.Command(new ChooseCommand());
        domain.Command(new AnswerCommand());
        domain.Command(new CancelCommand());
        domain.Fact("menu", "A menu's text and the options offered, numbered as choose takes them.");
        domain.Fact("prompt", "A free-text prompt waiting for an answer (and whether it can be cancelled); never reveals accepted answers.");
        domain.Fact("answered", "The player's typed answer or cancellation of a waiting prompt.");
        domain.Fact("chose", "The option or member the player chose.");
        domain.Fact("pay", "A payment made, or refused for want of the money or items.");
        domain.SetCheck("event.pay", CheckPayments);
        domain.SetCheck("event.prompt", CheckPrompts);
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

        if (found.Json.GetProperty("kind").GetString() != kind)
        {
            context.Dropped($"$.{kind}", $"{found.QualifiedId} is no longer a {kind} event.");
            return null;
        }

        return found;
    }
}
