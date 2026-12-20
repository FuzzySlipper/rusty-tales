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
/// The check and effect event kinds over <see cref="SceneEvents"/>: a member
/// makes a ruleset check and the chain branches on it, or operations run on
/// one member or the whole party. A check whose member is "choose" waits in
/// <see cref="ChoicesDomain"/>. The operations themselves are
/// <see cref="SceneOperations"/>'.
/// </summary>
public sealed class ScenesDomain : ITalesDomain
{
    /// <summary>The check event kind: a party member makes a ruleset check.</summary>
    public static DefinitionType Check { get; } = new(
        "check",
        "Resolves an authored check for one active party member (fixed 1-based number, \"choose\" to prompt the player to pick a member, or \"selected\" to reuse the last chosen member) and follows the authored success or failure event.",
        [
            new("check", new ReferenceKind("check"), true, "The check the selected party member makes."),
            new("member", new MemberSelectorKind(AllowChoose: true, AllowSelected: true), true, "The 1-based active party member who rolls, \"choose\" to pause and prompt the player to select a member, or \"selected\" to use the last chosen member."),
            new("prompt", new TextKind(), false, "Optional prompt shown when member is \"choose\", for example \"Who attempts to disarm the trap?\"."),
            new("spell", new ReferenceKind("spell"), false, "Optional spell that the chosen member must know and pay the cost of (for example Calfo trap divination or Knock); if the member cannot cast it, the check fails without rolling."),
            new("modifier", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Campaign | Roots.Area), false, "An optional extra modifier evaluated with the selected member as self."),
            new("on_success", new ReferenceKind("event"), false, "The event after a successful check."),
            new("on_failure", new ReferenceKind("event"), false, "The event after a failed check."),
        ],
        """{ "type": "event", "id": "safe_landing", "kind": "check", "check": "rules:reflex_save", "member": "choose", "prompt": "Who checks the trap?", "on_success": "continue", "on_failure": "fall" }""");

    /// <summary>The effect event kind: operations on one member or the whole party.</summary>
    public static DefinitionType Effect { get; } = new(
        "effect",
        "Applies noncombat track, condition, structural stat/level and branching operations to one active party member, the last \"selected\" member, or every active member, then follows the authored event.",
        [
            new("member", new MemberSelectorKind(AllowChoose: false, AllowSelected: true), false, "The 1-based active party member, \"selected\" for the member chosen by the latest check, or omit to apply the operations to every active member."),
            new("operations", new ListKind(new OperationKind(Roots.Self | Roots.Campaign | Roots.Area, ["damage", "heal", "set_track", "apply_condition", "remove_condition", "identify", "uncurse", "alter_stat", "set_stat", "alter_level", "advance_time", "journal_entry", "set_object_state", "set_tile", "move_party", "teleport_party", "transfer_item", "give_item", "take_item", "give_currency", "take_currency", "set_variable", "map_set", "map_add", "map_remove", "bit_set", "bit_toggle", "inscribe_spell", "set_modifier", "clear_modifier", "set_palette", "set_actor_state", "set_character_tag", "check", "if"])), true, "Non-combat track, condition, identify, uncurse, alter_stat, set_stat, alter_level, advance_time, journal_entry, set_object_state, set_tile, move_party, teleport_party, transfer_item, give_item, take_item, give_currency, take_currency, set_variable, inscribe_spell, set_modifier, clear_modifier, set_palette, set_actor_state, set_character_tag, check and if operations. Give damage, heal, and set_track an explicit track; campaign effects use non-timed conditions with their authored defaults."),
            EventTypes.Next,
        ],
        """{ "type": "event", "id": "fall", "kind": "effect", "member": "selected", "operations": [{ "op": "damage", "track": "rules:hit_points", "amount": "1d6" }, { "op": "apply_condition", "condition": "rules:shaken" }], "next": "after_fall" }""");

    public string Id => "scenes";

    public string Description => "Scene steps on party members: ruleset checks that branch the chain, and effects that run operations.";

    public void Register(DomainRegistration domain)
    {
        domain.Kind(new DefinitionKind("event", Check, RunCheck));
        domain.Kind(new DefinitionKind("event", Effect, RunEffect));
        domain.Fact("check", "A member's ruleset check in a scene: the roll, the target and whether it succeeded.");
        domain.Fact("damage", "Damage an effect (or any operation list outside combat) dealt to a member's track.");
        domain.Fact("heal", "Healing an effect (or any operation list outside combat) gave a member's track.");
        domain.Fact("condition_applied", "A condition an effect put on a member.");
        domain.Fact("condition_ended", "A condition an effect took off a member.");
        domain.Fact("stat_altered", "A stat an effect raised or lowered on a member.");
        domain.Fact("level_altered", "Levels an effect gave or drained from a member.");
        domain.Fact("item_identified", "Items an identify operation revealed.");
        domain.Fact("item_uncursed", "Items an uncurse operation freed.");
        domain.Fact("item_state", "An item copy's charges or state an item operation changed.");
        domain.SetCheck("event.check", CheckMembers);
        domain.SetCheck("event.effect", CheckEffects);
    }

    private static void CheckEffects(IDefinitionLookup definitions, Action<ModuleDiagnostic> report)
    {
        RuleSet rules = CampaignContext.RulesOf(definitions);
        foreach (Definition definition in rules.OfType(DefinitionTypes.Event).Where(evt => evt.Json.GetProperty("kind").GetString() == Effect.Name))
        {
            void Error(string path, string message)
            {
                (string module, string file, string jsonPath) = definition.DiagnosticLocation(path);
                report(new ModuleDiagnostic("event.effect", message, module, file, jsonPath));
            }

            if (definition.Json.TryGetProperty("member", out JsonElement member) && member.ValueKind == JsonValueKind.Number && member.GetInt32() < 1)
            {
                Error("$.member", "An effect member must be a positive 1-based party member number or \"selected\" when given.");
            }

            if (definition.Json.GetProperty("operations").GetArrayLength() == 0)
            {
                Error("$.operations", "An effect needs at least one operation; use a text or branch event for a no-op scene step.");
            }
        }
    }

    private static IDefinition? RunCheck(DomainContext context, IDefinition evt)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        return campaign.Runner.SceneEvents.Check((Definition)evt, context.Dice, campaign.FactSink);
    }

    private static IDefinition? RunEffect(DomainContext context, IDefinition evt)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        return campaign.Runner.SceneEvents.Effect((Definition)evt, context.Dice, campaign.FactSink);
    }

    private static void CheckMembers(IDefinitionLookup definitions, Action<ModuleDiagnostic> report)
    {
        RuleSet rules = CampaignContext.RulesOf(definitions);
        foreach (Definition definition in rules.OfType(DefinitionTypes.Event).Where(evt => evt.Json.GetProperty("kind").GetString() == Check.Name))
        {
            JsonElement member = definition.Json.GetProperty("member");
            if (member.ValueKind == JsonValueKind.Number && member.GetInt32() < 1)
            {
                (string module, string file, string jsonPath) = definition.DiagnosticLocation("$.member");
                report(new ModuleDiagnostic("event.check", "A scene check member must be a positive 1-based party member number, \"choose\", or \"selected\".", module, file, jsonPath));
            }
        }
    }
}
