using System.Text.Json;
using RustyTales.Core.Campaigns;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Facts;
using RustyTales.Kernel.Scripts;
using RustyTales.Sdk;
using RustyTales.Sdk.Scripts;

namespace RustyTales.Core.Domains;

/// <summary>
/// The RPG's hook and event points (<see cref="RpgHooks"/>: authored campaign
/// events, combat behavior guards and ranks), which a module's script or a
/// native module domain answers; the <c>operations</c> definitions a native
/// domain or a script runs on a creature; and the script operations that act on
/// the game through the domain context (<c>set_variable</c>,
/// <c>run_operations</c>, <c>run_event</c>, <c>start_action</c>). The campaign
/// runner raises the event and the behavior controller asks the hooks; this
/// domain declares them.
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

    /// <summary>A named list of operations a native domain or a script runs on one creature.</summary>
    public static DefinitionType Operations { get; } = new(
        "operations",
        "A named list of ruleset operations a native module domain (DomainContext.RunOperations) or a script (op run_operations) runs on one creature: a party member, or a member of a body in a tactical area. Self is that creature. A creature they leave down falls as a blow would leave it.",
        [
            new("operations", new ListKind(new OperationKind(Roots.Self | Roots.Campaign | Roots.Area, ["damage", "heal", "apply_condition", "remove_condition", "alter_stat", "advance_time", "journal_entry", "check", "if"])), true,
                "Track, condition, alter_stat, check and if operations, run on the creature named (damage and heal need an explicit track)."),
        ],
        """{ "type": "operations", "id": "scald", "operations": [ { "op": "damage", "track": "hp", "amount": "1d4" }, { "op": "apply_condition", "condition": "scalded", "duration_ms": "2000" } ] }""");

    /// <summary><c>{ "op": "run_operations", "operations": "crypt:scald", "creature": "Ada" }</c>.</summary>
    public static DefinitionType RunOperationsOp { get; } = new(
        "run_operations",
        "Runs an operations definition on a creature: a party member by name, or a member of a body in the tactical area by ID (rats.1).",
        [
            new("operations", new ReferenceKind("operations"), true, "The operations definition (module:id)."),
            new("creature", new TextKind(), true, "Who they run on."),
        ],
        """{ "op": "run_operations", "operations": "crypt:scald", "creature": "Ada" }""");

    /// <summary><c>{ "op": "run_event", "event": "crypt:collapse" }</c>.</summary>
    public static DefinitionType RunEventOp { get; } = new(
        "run_event",
        "Runs an event and the chain it starts; while the game waits for the player (a menu, a choice) it is queued and runs once nothing waits.",
        [
            new("event", new ReferenceKind("event"), true, "The event (module:id)."),
        ],
        """{ "op": "run_event", "event": "crypt:collapse" }""");

    /// <summary><c>{ "op": "start_action", "actor": "Ada", "action": "rules:slash", "at": "rats" }</c>.</summary>
    public static DefinitionType StartActionOp { get; } = new(
        "start_action",
        "Starts a timed action in the tactical area as the act command would: the same readiness, costs, interrupts and hooks.",
        [
            new("actor", new TextKind(), true, "Who acts: a party member by name, or a body's member by ID."),
            new("action", new ReferenceKind("timed_action"), true, "The timed action (module:id)."),
            new("at", new TextKind(), false, "The body to aim at, by ID; without it, the action picks its own target."),
        ],
        """{ "op": "start_action", "actor": "Ada", "action": "rules:slash", "at": "rats" }""");

    /// <summary><c>{ "op": "defeat_party", "reason": "The commander has fallen." }</c>.</summary>
    public static DefinitionType DefeatPartyOp { get; } = new(
        "defeat_party",
        "Triggers the standard party defeat pipeline (party.defeat hook, wipe policy or campaign end, and party.defeated event), even when other members remain standing.",
        [
            new("reason", new TextKind(), false, "Optional narration emitted before party defeat triggers."),
        ],
        """{ "op": "defeat_party", "reason": "The commander has fallen." }""");

    public string Id => "rpg-scripts";

    public string Description => "The RPG's hook and event points (authored campaign events, combat behavior guards and ranks), operations definitions, and the script operations that act on the game: set_variable, run_operations, run_event and start_action.";

    public void Register(DomainRegistration domain)
    {
        domain.EventPoint(RpgHooks.CampaignEvent);
        domain.HookPoint(RpgHooks.PartyDefeat);
        domain.EventPoint(RpgHooks.PartyDefeated);
        domain.HookPoint(RpgHooks.CombatGuard);
        domain.HookPoint(RpgHooks.CombatRank);
        domain.HookPoint(RpgHooks.ShopTheft);
        domain.DefinitionType(Operations);
        domain.ScriptOperation(new ScriptOperation(SetVariable, ApplySetVariable));
        domain.ScriptOperation(new ScriptOperation(RunOperationsOp, (context, json) =>
            Refused(context.RunOperations(Text(json, "operations"), Text(json, "creature")))));
        domain.ScriptOperation(new ScriptOperation(RunEventOp, (context, json) => Refused(context.RunEvent(Text(json, "event")))));
        domain.ScriptOperation(new ScriptOperation(StartActionOp, (context, json) =>
            Refused(context.StartAction(Text(json, "actor"), Text(json, "action"), json.TryGetProperty("at", out JsonElement at) && at.ValueKind == JsonValueKind.String ? at.GetString() : null))));
        domain.ScriptOperation(new ScriptOperation(DefeatPartyOp, ApplyDefeatParty));
        RpgScriptReads.Register(domain);
    }

    private static string Text(JsonElement json, string field) =>
        json.TryGetProperty(field, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()!
            : throw new ScriptValueException($"the operation needs {field}, as text");

    private static void Refused(string? why)
    {
        if (why is not null)
        {
            throw new ScriptRefusedException(why);
        }
    }

    private static void ApplySetVariable(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        string id = Text(json, "variable");
        Definition variable = campaign.Rules.Find(DefinitionTypes.Variable, id, out _)
            ?? throw new ScriptValueException($"set_variable names \"{id}\", which isn't a loaded variable");
        ExprTypes.TryParse(variable.Json.GetProperty("value_type").GetString()!, out ExprType expected);
        if (!json.TryGetProperty("value", out JsonElement given))
        {
            throw new ScriptValueException("set_variable needs value");
        }

        Value value = (expected, given.ValueKind) switch
        {
            (ExprType.Number, JsonValueKind.Number) when given.TryGetDecimal(out decimal number) => Value.Of(number),
            (ExprType.Boolean, JsonValueKind.True or JsonValueKind.False) => Value.Of(given.GetBoolean()),
            (ExprType.Text, JsonValueKind.String) => Value.Of(given.GetString()!),
            _ => throw new ScriptValueException($"set_variable gives {id} {given.GetRawText()}, but it is {ExprTypes.Name(expected)}"),
        };
        campaign.Runner.SetVariable(variable, value, campaign.FactSink);
    }

    private static void ApplyDefeatParty(DomainContext context, JsonElement json)
    {
        CampaignContext campaign = CampaignContext.Of(context);
        if (campaign.Campaign.Ended)
        {
            return;
        }

        if (json.TryGetProperty("reason", out JsonElement reasonEl) && reasonEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(reasonEl.GetString()))
        {
            campaign.Emit(new TextFact(reasonEl.GetString()!));
        }

        campaign.DefeatParty();
    }
}
