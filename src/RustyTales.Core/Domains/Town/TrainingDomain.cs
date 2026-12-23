using RustyTales.Kernel.Modules;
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
using RustyTales.Kernel.Scripts;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Core.Domains;

/// <summary>
/// The trainer: an event kind that opens it, train and reclass while it is
/// open, and the open trainer saved in its section.
/// </summary>
public sealed class TrainingDomain : ITalesDomain
{
    /// <summary>The open trainer, saved.</summary>
    public static OpenEventSection Section { get; } = new("training", "training");

    /// <summary>The training event kind.</summary>
    public static DefinitionType Kind { get; } = new(
        "training",
        "Offers the ruleset advancement's paid training and optional class-change (reclass) services. Supports optional per-trainer max_level caps and elapsed training days overrides. The level comes at the end of the lesson, if the trainee can still take it. Waits for train <member>, reclass <member> <class>, or leave.",
        [
            new("text", new TextKind(), true, "The trainer's greeting."),
            new("max_level", new NumberKind(), false, "Optional highest level this trainer can train a character up to (for example 15 in a starter town; omit for no trainer cap)."),
            new("eligible", new ExpressionKind(ExprType.Boolean, Roots.Self | Roots.Campaign | Roots.Area), false, "Optional per-member boolean eligibility expression evaluated with self bound to each active party member (for example \"class_level('cleric') > 0 or class_level('paladin') > 0\"). Non-matching members are marked ineligible and refused by train."),
            new("days", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Campaign | Roots.Area), false, "Optional expression overriding advancement.training.days for how many fictional days training at this hall takes."),
            new("interruptible", new BooleanKind(), false, "Whether what asks for the player (the interrupt operation) may stop a lesson partway (default false: it waits until the lesson ends). The party can then `continue` the lesson here with the time left and no second fee, or `abandon` it."),
            new("unfinished_event", new ReferenceKind("event"), false, "Event run when a lesson ends and the trainee can't take the level any more: down, gone from the party, or no longer ready. The fee is spent either way."),
            EventTypes.Next, EventTypes.Picture, EventTypes.Sound, EventTypes.Music,
        ],
        """{ "type": "event", "id": "trainer", "kind": "training", "text": "Train here.", "max_level": 15, "days": "7", "next": "farewell" }""");

    /// <summary><c>{ "op": "reclass_character", "member": "ada.1", "class": "classic:mage" }</c>.</summary>
    public static DefinitionType ReclassCharacterOp { get; } = new(
        "reclass_character",
        "Reclasses an active party member at an open training event through the trainer service (enforcing advancement.reclass, class_change_check, training cost, gear rules, and advancement.class_changed).",
        [
            new("member", new TextKind(), true, "The active party member's character ID."),
            new("class", new ReferenceKind("class"), true, "Target class definition (module:id)."),
            new("features", new ListKind(new ReferenceKind("feature")), false, "Optional level-1 feature choices required by the target class."),
        ],
        """{ "op": "reclass_character", "member": "ada.1", "class": "classic:mage" }""");

    public string Id => "training";

    public string Description => "Trainers: the training event kind, train and reclass while one is open, and the open trainer in saves.";

    /// <summary>The open trainer of a running campaign.</summary>
    public static OpenEvent StateOf(DomainState state) => state.Get(Section);

    public void Register(DomainRegistration domain)
    {
        domain.Kind(new DefinitionKind("event", Kind, Open));
        domain.StateSection(Section);
        domain.SetCheck("event.training", Check);
        domain.Command(new TrainCommand());
        domain.Command(new ReclassCommand());
        domain.ScriptOperation(new ScriptOperation(ReclassCharacterOp, ApplyReclassCharacterOp));
        domain.Gate(new CommandGate(
            "training",
            "Training",
            ["train", "reclass"],
            Refusal,
            state => StateOf(state).Open,
            state => StateOf(state).Open = null,
            Leave,
            context => Show(CampaignContext.Of(context))));
        domain.ProjectionSlice(new ProjectionSlice(
            "training",
            context => CampaignContext.Of(context).Runner.Trainer.Snapshot() is TextFact training ? JsonValue.Create(training.Text) : null,
            ScriptType: "string | null"));
        domain.ProjectionSlice(new ProjectionSlice(
            "reclassClasses",
            context => ProjectReclassClasses(CampaignContext.Of(context)),
            ScriptType: "readonly ({ readonly id: string; readonly name: string; })[] | null"));
    }

    private static JsonNode? ProjectReclassClasses(CampaignContext campaign)
    {
        if (StateOf(campaign.State).Open is null
            || campaign.Rules.Advancement?.Json.TryGetProperty("reclass", out _) != true)
        {
            return null;
        }

        return new JsonArray(campaign.Rules.OfType(DefinitionTypes.Class).Select(cls => (JsonNode)new JsonObject
        {
            ["id"] = cls.Id,
            ["name"] = cls.Name,
        }).ToArray());
    }

    private static void Check(IDefinitionLookup definitions, Action<ModuleDiagnostic> report)
    {
        RuleSet rules = CampaignContext.RulesOf(definitions);
        bool hasTrainingOrReclass = CharacterRules.RequiresTraining(rules) || rules.Advancement?.Json.TryGetProperty("reclass", out _) == true;

        foreach (Definition definition in rules.OfType(DefinitionTypes.Event).Where(evt => evt.Json.GetProperty("kind").GetString() == Kind.Name))
        {
            if (!hasTrainingOrReclass)
            {
                (string module, string file, string jsonPath) = definition.DiagnosticLocation("$");
                report(new ModuleDiagnostic("event.training", "A training event needs advancement.training or advancement.reclass in its ruleset.", module, file, jsonPath));
            }

            if (definition.Json.TryGetProperty("max_level", out JsonElement maxLevelEl)
                && (!maxLevelEl.TryGetInt32(out int maxLevel) || maxLevel < 1))
            {
                (string module, string file, string jsonPath) = definition.DiagnosticLocation("$.max_level");
                report(new ModuleDiagnostic("event.training.max-level", "A trainer's max_level must be a positive whole number.", module, file, jsonPath));
            }
        }
    }

    private static IDefinition? Open(DomainContext context, IDefinition evt)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        StateOf(context.State).Open = (Definition)evt;
        context.Emit(campaign.Runner.Trainer.Snapshot()!);
        return null;
    }

    private static string Refusal(DomainContext context)
    {
        bool canReclass = CampaignContext.Of(context).Rules.Advancement?.Json.TryGetProperty("reclass", out _) == true;
        return canReclass
            ? "leave the trainer first, or use train <member> or reclass <member> <class>."
            : "leave the trainer first, or use train <member> with level choices.";
    }

    private static void Leave(DomainContext context)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        OpenEvent state = StateOf(context.State);
        Definition trainer = state.Open!;
        state.Open = null;
        context.Emit(new TextFact("The party leaves the trainer."));
        if (campaign.Next(trainer, "$.next") is Definition next)
        {
            campaign.RunChain(next);
        }

        campaign.EnsureEmptyPartyWipeFallback();
    }

    private static void Show(CampaignContext context)
    {
        if (context.Runner.Trainer.Snapshot() is TextFact training)
        {
            context.Emit(training);
        }
    }

    private static void ApplyReclassCharacterOp(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        if (campaign.Campaign.PendingCombat is not null)
        {
            throw new ScriptRefusedException("reclass_character cannot run while a turn-based combat is active.");
        }

        int member = ScriptMembers.Require(campaign, json, "reclass_character");
        if (!json.TryGetProperty("class", out JsonElement classEl) || classEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(classEl.GetString()))
        {
            throw new ScriptValueException("reclass_character needs class, as non-empty text");
        }

        string classId = classEl.GetString()!.Trim();
        List<string>? features = null;
        if (json.TryGetProperty("features", out JsonElement featsEl) && featsEl.ValueKind != JsonValueKind.Null)
        {
            if (featsEl.ValueKind != JsonValueKind.Array)
            {
                throw new ScriptValueException("reclass_character features must be an array of feature IDs");
            }

            features = [];
            foreach (JsonElement entry in featsEl.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(entry.GetString()))
                {
                    throw new ScriptValueException("reclass_character features entries must be non-empty strings");
                }

                features.Add(entry.GetString()!.Trim());
            }
        }

        List<PlayFact> local = [];
        if (!campaign.Runner.Trainer.Reclass(member, classId, campaign.Dice, local, features))
        {
            string reason = local.OfType<RefusedFact>().FirstOrDefault()?.Reason ?? "reclass_character was refused.";
            throw new ScriptRefusedException(reason);
        }

        campaign.FactSink.AddRange(local);
    }

    private sealed class TrainCommand : Command<(int Member, string[] Options)>
    {
        public override string Verb => "train";

        public override IReadOnlyList<string> Syntax => ["train <member>", "train <member> <choice>..."];

        public override string Description => "Pays the open trainer to raise a member one level, with any level choices.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (int Member, string[] Options) payload)
        {
            payload = default;
            if (words.Count >= 2 && CampaignRunner.TryResolveMemberToken(CampaignContext.Of(context).Campaign.Party, words[1], out int trainee))
            {
                payload = (trainee, words.Skip(2).ToArray());
                return true;
            }

            return false;
        }

        public override void Run(DomainContext context, (int Member, string[] Options) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Trainer.Train(payload.Member, payload.Options, campaign.Dice, campaign.FactSink);
        }
    }

    private sealed class ReclassCommand : Command<(int Member, string Class, IReadOnlyList<string>? Features)>
    {
        public override string Verb => "reclass";

        public override IReadOnlyList<string> Syntax => ["reclass <member> <class> [--feature <id>]"];

        public override string Description => "Pays the open trainer to change a member's class, where the ruleset allows it.";

        public override bool TryParse(IReadOnlyList<string> words, DomainContext context, out (int Member, string Class, IReadOnlyList<string>? Features) payload)
        {
            payload = default;
            if (words.Count < 3 || !CampaignRunner.TryResolveMemberToken(CampaignContext.Of(context).Campaign.Party, words[1], out int reclassMember))
            {
                return false;
            }

            List<string>? features = null;
            for (int index = 3; index < words.Count; index++)
            {
                if (words[index].Equals("--feature", StringComparison.OrdinalIgnoreCase))
                {
                    if (index + 1 >= words.Count)
                    {
                        return false;
                    }

                    features ??= [];
                    features.AddRange(words[++index].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
                }
                else
                {
                    return false;
                }
            }

            payload = (reclassMember, words[2], features);
            return true;
        }

        public override void Run(DomainContext context, (int Member, string Class, IReadOnlyList<string>? Features) payload)
        {
            CampaignContext campaign = CampaignContext.Of(context);
            campaign.Runner.Trainer.Reclass(payload.Member, payload.Class, campaign.Dice, campaign.FactSink, payload.Features);
        }
    }
}
