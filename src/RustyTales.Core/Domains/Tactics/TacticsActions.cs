using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;
using RustyTales.Sdk;
using RustyTales.Core.Campaigns;

namespace RustyTales.Core.Domains.Tactics;

/// <summary>The tactics domain's action types: a timed action and the interrupt event.</summary>
public static class TacticsActionTypes
{
    /// <summary>The four phases of every timed action, in order.</summary>
    public static IReadOnlyList<string> Phases { get; } = ["windup", "commit", "effect", "recovery"];

    private const Roots Reads = Roots.Self | Roots.Item | Roots.Campaign | Roots.Area | Roots.Action;

    private static readonly string[] Operations = ["damage", "heal", "kill", "revive", "set_attitude", "apply_condition", "remove_condition", "set_item_state", "alter_stat", "check", "if"];

    private static ExpressionKind Duration => new(ExprType.Number, Reads);

    public static DefinitionType TimedAction { get; } = new(
        "timed_action",
        "Something an actor in a tactical area does over time: a swing, a shot, a reload. It runs four phases on the game clock: windup (preparing; nothing has happened yet), commit (the point of no return: its costs are paid and its cooldowns start), effect (its effect operations and event run as it starts) and recovery (the actor can't start another action until it ends). Each phase's length is a number expression in game milliseconds, worked out when the action starts. An action in a phase it lists as interruptible can be cut short by another action that names it in interrupts, a knockback, an interrupt event or the interrupt command; it then has no effect and starts no cooldown. When it ends, the first of its follow_ups that holds and is ready starts on its own. A party member acts as its own actor, with its stats as self and the item it uses as item; any other body acts as itself, with no self or item. Bodies list the actions they may take (body.actions). An action with a target aims when it starts, at a body in the shape it reaches from where its body faces, and strikes as its effect starts: at once, or as a shot that flies a cell at a time when the target gives cell_ms.",
        [
            new("name", new TextKind(), true, "What the action is called in facts."),
            new("uses", new TextKind(), false, "An item tag: a party member acts with its first equipped item carrying the tag (item in its expressions and operations) and can't start the action without one. Bodies that aren't the party can't take such an action."),
            new("requires", new ExpressionKind(ExprType.Boolean, Reads), false, "Whether the actor may start it now, for example \"item.state.loaded\"; checked when it starts."),
            new("unready", new TextKind(), false, "Why it can't start when requires doesn't hold, as a clause after \"<actor> can't <action>:\" (default \"not ready\")."),
            new("windup_ms", Duration, false, "How long it takes to prepare (default 0). With hold_windup: true, serves as the default full_charge_ms when full_charge_ms is omitted."),
            new("hold_windup", new BooleanKind(), false, "If true, windup stays held until the actor releases it (`release [actor]`) or max_hold_ms elapses, exposing action.charge (0..1) and action.held_ms in downstream expressions and operations."),
            new("full_charge_ms", Duration, false, "With hold_windup: true, milliseconds held in windup to reach full charge (action.charge == 1; defaults to windup_ms when > 0, else 1000)."),
            new("max_hold_ms", Duration, false, "With hold_windup: true, optional maximum milliseconds before the held windup auto-releases (0 or omitted: hold indefinitely until released)."),
            new("hold_move_speed_scale", new ExpressionKind(ExprType.Number, Reads), false, "With hold_windup: true, optional movement speed multiplier while holding windup (reading self, item, action.charge; clamped to [0.05, 2.0])."),
            new("commit_ms", Duration, false, "How long its commit lasts (default 0)."),
            new("effect_ms", Duration, false, "How long its effect lasts (default 0)."),
            new("recovery_ms", Duration, false, "How long the actor recovers afterwards (default 0)."),
            new("cooldown_ms", Duration, false, "How long after it commits before this actor may start this action again (default 0)."),
            new("actor_cooldown_ms", Duration, false, "How long after it commits before this actor may start any action (default 0)."),
            new("noise", new ExpressionKind(ExprType.Number, Reads), false, "Sound radius in steps emitted when the effect starts, alerting non-allied bodies with a tactical_behavior within noise (or their hearing) steps regardless of walls or facing (default 0: silent)."),
            new("interruptible", new ListKind(new EnumKind(["windup", "commit", "effect", "recovery"])), false, "The phases in which it can be cut short (default [\"windup\"])."),
            new("interrupts", new ListKind(new ReferenceKind("timed_action")), false, "Actions in progress this action cuts short when the same actor starts it, if they are in an interruptible phase; otherwise the actor is busy."),
            new("commit", new ListKind(new OperationKind(Reads, Operations)), false, "Operations run on the actor as the commit starts: its costs (spend a round with set_item_state, tire with alter_stat). Not for a body with no members."),
            new("effect", new ListKind(new OperationKind(Reads, Operations)), false, "Operations run on the actor as the effect starts. Not for a body with no members."),
            new("event", new ReferenceKind("event"), false, "An event run as the effect starts, after the effect operations (narration, a knockback)."),
            new("follow_ups", new ListKind(new ObjectKind(
            [
                new("action", new ReferenceKind("timed_action"), true, "The action to start."),
                new("when", new ExpressionKind(ExprType.Boolean, Reads), false, "Whether to offer it, read with this action's actor and item (default true)."),
            ])), false, "Actions the actor starts on its own when this one ends, in the order they are offered; the first whose when holds and that the actor may start is chosen (a hook may choose another). An action that took no time starts no follow-up."),
            TacticsTargeting.Target,
            TacticsTargeting.Hit,
            new("combat_action", new ReferenceKind("action"), false, "Optional ruleset combat action executed on hit with attacker as self, struck creature as target, and acting weapon as item/use (runs check, outcomes, damage, damage_type, armor absorption, and conditions). It strikes once, with no turns: an action with portions, swings, check_target_bonus or hit locations, an operation only a turn-based fight runs, or a condition counted in rounds is refused."),
            TacticsTargeting.OnHit,
        ],
        """{ "type": "timed_action", "id": "fire", "name": "Fire", "uses": "musket", "requires": "item.state.loaded", "unready": "the musket isn't loaded", "windup_ms": "300", "effect_ms": "100", "recovery_ms": "400", "commit": [ { "op": "set_item_state", "state": "loaded", "value": "false" } ], "follow_ups": [ { "action": "reload", "when": "not item.state.loaded" } ], "target": { "shape": "lane", "range": 5, "select": "centre" }, "on_hit": "stagger" }""");

    /// <summary>An <c>interrupt</c> event: cuts short what a body's actors are doing, where their actions allow it.</summary>
    public static DefinitionType Interrupt { get; } = new(
        "interrupt",
        "Cuts short the actions of a body in the current tactical area (a shout, a blow, a tremor), each only if it is in a phase its action lists as interruptible (a hook may decide otherwise).",
        [
            new("body", new TextKind(), true, "The body's ID in the area's tactics."),
            new("actor", new TextKind(), false, "One actor of it: a character ID (default: every actor of the body)."),
            new("text", new TextKind(), false, "Narration first."),
            EventTypes.Next,
        ],
        """{ "type": "event", "id": "tremor", "kind": "interrupt", "body": "party", "text": "The floor lurches underfoot." }""");

    /// <summary>The <c>actions</c> field bodies take.</summary>
    public static Field BodyActions { get; } = new(
        "actions",
        new ListKind(new ReferenceKind("timed_action")),
        false,
        "The timed actions its actors may take (for the party body, each party member; see `tales schema timed_action`).");
}

/// <summary>A timed action read from its definition.</summary>
public sealed record TimedAction(
    Definition Definition,
    string Name,
    string? Uses,
    IReadOnlyList<string> Interruptible,
    IReadOnlyList<string> Interrupts,
    IReadOnlyList<TimedAction.FollowUp> FollowUps,
    bool RunsOperations,
    TargetShape? Target,
    bool HoldWindup = false)
{
    /// <summary>A follow-up: the action, and its index in follow_ups (for its <c>when</c>).</summary>
    public sealed record FollowUp(Definition Action, int Index, bool HasWhen);

    public string Id => Definition.QualifiedId;

    private static readonly ConditionalWeakTable<IDefinitionLookup, ConcurrentDictionary<IDefinition, TimedAction>> ActionCache = [];
    private static readonly ConditionalWeakTable<IDefinitionLookup, ConcurrentDictionary<IDefinition, IReadOnlyList<TimedAction>>> BodyActionsCache = [];

    public static TimedAction Read(IDefinitionLookup definitions, IDefinition definition)
    {
        ConcurrentDictionary<IDefinition, TimedAction> byDef = ActionCache.GetValue(definitions, static _ => new());
        return byDef.GetOrAdd(definition, static (def, lookup) => Parse(lookup, def), definitions);
    }

    private static TimedAction Parse(IDefinitionLookup definitions, IDefinition definition)
    {
        JsonElement json = definition.Json;
        List<string> interruptible = json.TryGetProperty("interruptible", out JsonElement phases)
            ? phases.EnumerateArray().Select(phase => phase.GetString()!).ToList()
            : ["windup"];
        List<string> interrupts = [];
        if (json.TryGetProperty("interrupts", out JsonElement interruptsEl))
        {
            for (int index = 0; index < interruptsEl.GetArrayLength(); index++)
            {
                interrupts.Add(definitions.Reference(definition, $"$.interrupts[{index}]").QualifiedId);
            }
        }

        List<FollowUp> followUps = [];
        if (json.TryGetProperty("follow_ups", out JsonElement followEl))
        {
            int index = 0;
            foreach (JsonElement entry in followEl.EnumerateArray())
            {
                followUps.Add(new FollowUp((Definition)definitions.Reference(definition, $"$.follow_ups[{index}].action"), index, entry.TryGetProperty("when", out _)));
                index++;
            }
        }

        return new TimedAction(
            (Definition)definition,
            DefinitionJson.Text(definition, "name")!,
            DefinitionJson.Text(definition, "uses"),
            interruptible,
            interrupts,
            followUps,
            json.TryGetProperty("commit", out _) || json.TryGetProperty("effect", out _),
            TargetShape.Of(definition),
            json.TryGetProperty("hold_windup", out JsonElement holdEl) && holdEl.GetBoolean());
    }

    /// <summary>The actions <paramref name="body"/> lists, read once per rule set.</summary>
    public static IReadOnlyList<TimedAction> Of(IDefinitionLookup definitions, IDefinition body)
    {
        ConcurrentDictionary<IDefinition, IReadOnlyList<TimedAction>> byBody = BodyActionsCache.GetValue(definitions, static _ => new());
        return byBody.GetOrAdd(body, static (def, lookup) =>
        {
            List<TimedAction> actions = [];
            if (def.Json.TryGetProperty("actions", out JsonElement list))
            {
                for (int index = 0; index < list.GetArrayLength(); index++)
                {
                    actions.Add(Read(lookup, lookup.Reference(def, $"$.actions[{index}]")));
                }
            }

            return actions;
        }, definitions);
    }
}
