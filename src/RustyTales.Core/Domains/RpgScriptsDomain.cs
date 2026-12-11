using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Scripts;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>
/// The RPG's own script surface: the authored campaign events scripts may
/// handle, the campaign variables they may set, and the combat behavior
/// guards and ranks they may answer. The campaign runner raises the event and
/// the behavior controller asks the hooks; this domain registers them.
/// </summary>
public sealed class RpgScriptsDomain : ITalesDomain
{
    /// <summary>Raised as an authored event begins, before it does what its kind says.</summary>
    public static ScriptEvent CampaignEvent { get; } = new(
        "campaign.event",
        "An authored campaign event begins to run, before it does what its kind says (a combat event's handler runs before the fight starts).",
        [
            new("event", ExprType.Text, "The event (module:id).", "event"),
            new("kind", ExprType.Text, "Its kind: text, menu, combat, set, branch, ..."),
        ]);

    /// <summary>Whether an automatic combatant's behavior rule applies now.</summary>
    public static ScriptHook CombatGuard { get; } = new(
        "combat.guard",
        "Whether an automatic combatant's behavior rule applies now; without an answer, the rule's own when guard decides (true without one). A query: it may only read.",
        BehaviorInput(new ScriptField("guard", ExprType.Boolean, "The rule's own when guard (true without one).")),
        ExprType.Boolean,
        Query: true);

    /// <summary>The rank of an automatic combatant's behavior rule among those that apply.</summary>
    public static ScriptHook CombatRank { get; } = new(
        "combat.rank",
        "The rank of an automatic combatant's applicable behavior rule (the highest-ranked acts); without an answer, the rule's priority, else its score, else 0. A query: it may only read.",
        BehaviorInput(new ScriptField("rank", ExprType.Number, "The rule's own rank: its priority, else its score, else 0.")),
        ExprType.Number,
        Query: true);

    /// <summary><c>{ "op": "set_variable", "variable": "crypt:gate_open", "value": true }</c>.</summary>
    public static DefinitionType SetVariable { get; } = new(
        "set_variable",
        "Sets a campaign variable, as a set event does, with a variable fact; the value has the variable's value_type.",
        [
            new("variable", new ReferenceKind("variable"), true, "The variable (module:id)."),
            new("value", new ScalarKind(), true, "Its new value: a number, true or false, or text, as the variable's value_type says."),
        ],
        """{ "op": "set_variable", "variable": "crypt:gate_open", "value": true }""");

    public string Id => "rpg-scripts";

    public string Description => "The RPG's script surface: authored campaign events, campaign variables, and combat behavior guards and ranks.";

    public void Register(DomainRegistration domain)
    {
        domain.ScriptEvent(CampaignEvent);
        domain.ScriptHook(CombatGuard);
        domain.ScriptHook(CombatRank);
        domain.ScriptOperation(new ScriptOperation(SetVariable, ApplySetVariable));
    }

    private static IReadOnlyList<ScriptField> BehaviorInput(ScriptField own) =>
    [
        new("behavior", ExprType.Text, "The combat behavior (module:id).", "combat-behavior"),
        new("rule", ExprType.Number, "The rule's index in the behavior's rules, from 0."),
        new("actor", ExprType.Text, "The acting combatant's name."),
        new("target", ExprType.Text, "The name of the combatant the rule's step would target."),
        new("round", ExprType.Number, "The combat round."),
        own,
    ];

    private static void ApplySetVariable(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        string id = json.GetProperty("variable").GetString()!;
        Definition variable = campaign.Rules.Find(DefinitionTypes.Variable, id, out _)
            ?? throw new ScriptValueException($"set_variable names \"{id}\", which isn't a loaded variable");
        ExprTypes.TryParse(variable.Json.GetProperty("value_type").GetString()!, out ExprType expected);
        JsonElement given = json.GetProperty("value");
        Value value = (expected, given.ValueKind) switch
        {
            (ExprType.Number, JsonValueKind.Number) => Value.Of(given.GetDecimal()),
            (ExprType.Boolean, JsonValueKind.True or JsonValueKind.False) => Value.Of(given.GetBoolean()),
            (ExprType.Text, JsonValueKind.String) => Value.Of(given.GetString()!),
            _ => throw new ScriptValueException($"set_variable gives {id} {given.GetRawText()}, but it is {ExprTypes.Name(expected)}"),
        };
        campaign.Runner.SetVariable(variable, value, campaign.FactSink);
    }
}
