using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Scripts;
using RustyTales.Sdk;

namespace RustyTales.Core.Domains;

/// <summary>
/// The RPG's hook and event points (<see cref="RpgHooks"/>: authored campaign
/// events, combat behavior guards and ranks), which a module's script or a
/// native module domain answers, and the <c>set_variable</c> operation. The
/// campaign runner raises the event and the behavior controller asks the
/// hooks; this domain declares them.
/// </summary>
public sealed class RpgScriptsDomain : ITalesDomain
{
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

    public string Description => "The RPG's hook and event points (authored campaign events, combat behavior guards and ranks) and the set_variable operation.";

    public void Register(DomainRegistration domain)
    {
        domain.EventPoint(RpgHooks.CampaignEvent);
        domain.EventPoint(RpgHooks.PartyDefeated);
        domain.HookPoint(RpgHooks.CombatGuard);
        domain.HookPoint(RpgHooks.CombatRank);
        domain.ScriptOperation(new ScriptOperation(SetVariable, ApplySetVariable));
    }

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
