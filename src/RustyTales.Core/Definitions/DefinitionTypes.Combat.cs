using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;

namespace RustyTales.Core.Definitions;

public static partial class DefinitionTypes
{
    private const Roots BehaviorRoots = Roots.Self | Roots.Target | Roots.Combat | Roots.Behavior;
    private static readonly ExpressionKind BehaviorNumber = new(ExprType.Number, BehaviorRoots);
    private static readonly ExpressionKind BehaviorBoolean = new(ExprType.Boolean, BehaviorRoots);

    private static readonly ObjectKind BehaviorDestination = new(
    [
        new("kind", new EnumKind(["toward", "away", "within", "outside"]), true,
            "How the actor should move relative to the selected target. "
            + "toward and within stop at or inside the distance; away and outside stop at or beyond it."),
        new("distance", BehaviorNumber, true,
            "The preferred distance in cells, evaluated against the actor and selected target."),
    ]);

    private static readonly ObjectKind BehaviorStep = new(
    [
        new("action", Shared.Use, true,
            "The existing action use to propose after movement, with the same parameters and legality as a human choice."),
        new("target", new EnumKind(["self", "enemy", "ally", "hurt_ally", "fallen_ally"]), false,
            "The target group to choose for this step; without it the action's own target kind and preference decide."),
        new("target_score", BehaviorNumber, false,
            "A score for one candidate in the target group; the highest wins, with listing order breaking ties."),
        new("destination", BehaviorDestination, false,
            "A preferred movement destination before this action. Movement is proposed through the shared legal resolver."),
        new("spell", new ReferenceKind("spell"), false,
            "An optional spell whose effect is the action use; its normal spell preparation and resource rules still apply."),
    ]);

    private static readonly ObjectKind BehaviorRule = new(
    [
        new("when", BehaviorBoolean, false,
            "A guard evaluated before this rule is considered; without it the rule is always eligible."),
        new("priority", BehaviorNumber, false,
            "A deterministic priority. The highest eligible priority wins; omit it when using score."),
        new("score", BehaviorNumber, false,
            "A deterministic score for eligible alternatives. The highest score wins; omit it when using priority."),
        new("commit", new EnumKind(["step", "plan"]), false,
            "Whether to reassess after each step or keep this rule's remaining steps as a short commitment while they remain legal."),
        new("steps", new ListKind(BehaviorStep), true,
            "A fixed, short sequence of existing action uses. The sequence never loops; an invalid step uses the rule fallback."),
        new("fallback", new EnumKind(["next", "end-turn", "flee"]), false,
            "What to do when a step can no longer be proposed; without it the profile fallback applies."),
    ]);

    public static DefinitionType CombatBehavior { get; } = new(
        "combat-behavior",
        "A reusable, module-authored combat policy. It selects among legal action plans with guards and priorities or scores, can move toward a target before each action, and contains fixed short sequences without scripts or loops.",
        [
            new("name", new TextKind(), true, "Display name."),
            new("parameters", new MapKind(new TextKind(), new ExpressionKind(ExprType.Number, BehaviorRoots)), false, "Named numeric defaults. Rules and action-use parameters read them as behavior.<name>; parameter expressions may read another named behavior parameter (cycles are rejected), and values are evaluated in the current actor and target context."),
            new("fallback", new EnumKind(["next", "end-turn", "flee"]), false, "What autonomous control does when no rule or step can be used; without it, end-turn."),
            new("rules", new ListKind(BehaviorRule), true, "Ordered alternatives. An eligible rule with the highest priority or score is chosen; a tie keeps definition order."),
        ],
        """
        {
          "type": "combat-behavior",
          "id": "skirmisher",
          "name": "Skirmisher",
          "parameters": { "safe_distance": 3 },
          "fallback": "end-turn",
          "rules": [
            {
              "when": "self.hit_points > 0",
              "priority": 10,
              "commit": "plan",
              "steps": [
                { "destination": { "kind": "outside", "distance": "behavior.safe_distance" }, "action": { "action": "shoot", "damage": "1d6" }, "target": "enemy" }
              ],
              "fallback": "next"
            }
          ]
        }
        """);

    public static DefinitionType Reaction { get; } = new(
        "reaction",
        "Something a creature does out of turn when a trigger happens: an attack of opportunity, a shield raised before a blow lands, a riposte after a wound. It spends a combat budget, usually one refilled each turn (\"reaction\": 1), and resolves its use against the creature that triggered it. Classes, characters and features list the reactions they give. Reactions don't trigger further reactions, except counter-reactions, one level deep.",
        [
            new("name", new TextKind(), true, "Display name."),
            new("trigger", new EnumKind(["leaves_reach", "targeted", "hit", "damaged", "ally_defeated"]), true, "\"leaves_reach\": an enemy steps from within its reach to outside it (before the step). \"targeted\": an enemy's action is about to resolve against it, before any check (an interrupt). \"hit\": an attack or other damage is known to have landed, before its pending damage is applied. \"damaged\": an enemy's operation lowered its track. \"ally_defeated\": an enemy's operation put one of its allies out of the fight; the enemy is the one it reacts against (avenge), or it acts on itself (rage, rally)."),
            new("cost", new MapKind(new TextKind(), new IntegerKind()), true, "Budget spent, by budget ID from the combat definition, for example { \"reaction\": 1 }."),
            new("reach", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Combat), false, "With leaves_reach, how many cells it watches; without it, 1."),
            new("when", new ExpressionKind(ExprType.Boolean, Roots.Self | Roots.Target | Roots.Combat), false, "Whether it reacts, with target as the creature that triggered it."),
            new("physical", new BooleanKind(), false, "With trigger \"hit\", if true this reaction answers only a pending hit marked physical by its damage condition."),
            new("attack", new BooleanKind(), false, "With trigger \"hit\", if true this reaction answers only a pending hit marked as coming from a confirmed attack roll."),
            new("counter", new BooleanKind(), false, "If true, it may also be taken against an enemy's reaction (a shield raised against an attack of opportunity, a counterspell), though nothing reacts to it in turn. Without it, it only answers actions on a turn."),
            new("use", Shared.Use, true, "The action it takes against the creature that triggered it (or itself, for an action targeting self), with its parameters or from_item."),
        ],
        """
        { "type": "reaction", "id": "attack_of_opportunity", "name": "Attack of opportunity", "trigger": "leaves_reach", "cost": { "reaction": 1 }, "use": { "action": "melee_attack", "from_item": "weapon" } }
        """);

    public static DefinitionType Combat { get; } = new(
        "combat",
        "Parameters of the fixed combat loop: surprise, initiative, round length, each turn's action budget, and when a creature is out of the fight.",
        [
            new("name", new TextKind(), true, "Display name."),
            new("surprise", Shared.CombatNumber, false, "Rolled at the start: whole rounds lost (0 for none). By side, self is the side's lead and target the other side's; by creature, self is the creature and target each enemy in turn, for example \"if 1d20 + target.stealth > self.perception then 1 else 0\"."),
            new("surprise_by", new EnumKind(["side", "creature"]), false, "Whether a whole side is surprised together (the default) or each creature on its own, so only some may be."),
            new("surprise_lead", Shared.SelfNumber, false, "By side: which member the side's surprise reads as self (and the other side as target), the highest, for example \"self.perception\" for the most alert or a scout."),
            new("initiative", Shared.FightNumber, false, "Initiative roll each round. With initiative_by \"side\" it is rolled once per side and self is the side's first creature still fighting. Required for rolled mode; ignored when initiative_mode is \"elective\"."),
            new("initiative_by", new EnumKind(["side", "creature"]), false, "Whether each side or each creature rolls initiative; required for rolled mode."),
            new("initiative_order", new EnumKind(["highest-first", "lowest-first"]), false, "Which result acts first; ties keep side and listing order. Required for rolled mode."),
            new("initiative_each", new EnumKind(["round", "combat"]), false, "Whether initiative is rolled again every round or once for the whole combat. Required for rolled mode."),
            new("initiative_mode", new EnumKind(["rolled", "elective"]), false, "The default rolled order, or elective (popcorn) order where the last actor chooses the next unacted creature."),
            new("schedule", new ObjectKind(
            [
                new("mode", new EnumKind(["initiative", "action_slots"]), true, "Combat turn schedule mode: \"initiative\" (default fixed/elective loop) or \"action_slots\" (rules-driven tick timeline with per-combatant action slots, countdown/blink ticks, and combat.schedule/combat.tick/combat.order hooks)."),
                new("ticks_per_round", new IntegerKind(), false, "Number of ticks per round in action_slots mode (at least 1; default 100)."),
                new("direction", new EnumKind(["descending", "ascending"]), false, "Timeline progression direction in action_slots mode: \"descending\" (default, e.g. 100 down to 1) or \"ascending\" (1 up to ticks_per_round)."),
                new("max_slots", new IntegerKind(), false, "Default maximum action slots per combatant per round in action_slots mode (at least 1; default 4)."),
            ]), false, "Optional alternate combat schedule configuration. Omit (or use mode \"initiative\") to preserve the default initiative loop."),
            new("turns", new EnumKind(["one_by_one", "simultaneous"]), false, "Whether fighters take their turns one after another (the default) or all at once. In simultaneous turns every turn starts, then everyone gives orders for as long as they like while the clock holds, and once all are ready the orders land in one slice of round_seconds, each at its action's lands_at. What can still be done is worked out for all the orders of one moment before any is carried out, and nobody falls or gets away until all of them have been, so two equally fast killing blows both land. Conditions and timers due at that same moment come after the orders. An order that has become impossible is lost (fact order_lost) or uses the fallback given with it; reactions happen within the order they interrupt. The initiative fields aren't needed and aren't read, and neither schedule mode \"action_slots\" nor initiative_mode \"elective\" goes with it. Fights on the map follow the ruleset's first combat: with simultaneous turns, the clock holds for orders once a foe notices the party, and each round lasts round_seconds there too (the pacing command and set_tactics_pacing change that in play)."),
            new("lands_at", Shared.FightNumber, false, "In simultaneous turns, when an order lands if its action has no lands_at, in hundredths of the round: 0 as it begins, 100 as it ends; without it, 50. Worked out once every order is given, so it may roll."),
            new("initiative_score", Shared.CombatNumber, false, "Elective mode's AI policy: after an actor, score each unacted creature as target and choose the highest. Ties keep listing order; without it, choose the first."),
            new("round_seconds", new IntegerKind(), true, "Length of a round in seconds of game time. A fight on its own screen moves the campaign clock by this much each round, in equal shares as its turns play out; choosing takes none."),
            new("round_limit", new IntegerKind(), false, $"Rounds before a fight nobody can finish is called undecided (at least 1); without it, {RustyTales.Core.Combat.CombatRunner.DefaultRoundLimit}."),
            new("budget", new ListKind(new ObjectKind(
            [
                new("id", new TextKind(), true, "Budget name that action costs use, for example \"action\", \"standard\" or \"actions\"."),
                new("per_turn", Shared.FightNumber, true, "How many a creature has at the start of each turn, for example 3, \"self.actions\" so conditions can change it, or \"if combat.surprise_round then 1 else 2\"; rounded down, never below 0."),
            ])), true, "The action budget each turn, for example one action, standard + move + swift, or three actions."),
            new("track", new ReferenceKind("track"), true, "The track damage and heal act on when they don't name one, and that targeting looks at (fewest left, most missing)."),
            new("behavior", new ReferenceKind("combat-behavior"), false, "The default authored behavior for autonomous combatants that have no creature or controller override."),
            new("defeated", new ExpressionKind(ExprType.Boolean, Roots.Self), true, "When a creature is out of the fight, for example \"self.hit_points <= 0\". Checked after every operation; a creature it no longer holds for (say, after healing) is back in the fight."),
            new("dead", new ExpressionKind(ExprType.Boolean, Roots.Self, Never: true), true, "When a creature is dead, for example \"self.hit_points <= -10\", or \"never\" in a ruleset where only a kill operation kills. Once it has held, the creature stays down and past healing until a revive operation; character.died is raised with its ID."),
            new("flee", new ListKind(new ObjectKind(
            [
                new("side", new EnumKind(["party", "enemies"]), true, "The side whose creature checks this rule; side 0 is the party and side 1 is the encounter."),
                new("when", new ExpressionKind(ExprType.Boolean, Roots.Self | Roots.Combat), true, "When true at the start of that creature's turn, it flees without taking an action."),
            ])), false, "Rules that make a creature flee at the start of its turn. A side leaves only when all its creatures have fled; its combat event then follows on_flee."),
            new("morale", new ListKind(new ObjectKind(
            [
                new("side", new EnumKind(["party", "enemies"]), true, "Side evaluated by this morale rule."),
                new("when", new ExpressionKind(ExprType.Boolean, Roots.Self | Roots.Combat), true, "Trigger condition (for example \"combat.side_casualty_fraction >= 0.5 || combat.leader_down\")."),
                new("check", new ReferenceKind("check"), false, "Optional ruleset check rolled to hold morale; omitting it treats a true condition as an automatic morale break."),
                new("on_fail", new EnumKind(["flee", "rout", "surrender"]), false, "Outcome when morale breaks: \"flee\" (default: affected creature flees), \"rout\" (entire side flees), or \"surrender\" (entire side surrenders)."),
                new("scope", new EnumKind(["side", "creature"]), false, "Whether checked once for the side (\"side\", default) or per creature at turn start (\"creature\")."),
                new("once_per_round", new BooleanKind(), false, "For side-scoped rules, evaluate at most once per round (default true)."),
            ])), false, "Optional side or creature morale check rules supporting flee, full-side rout, or surrender outcomes."),
            new("interrupt_casting_on_damage", new BooleanKind(), false, "If true, taking damage before a delayed action or spell finishes casting disrupts it and cancels its pending resolution (default false)."),
            new("enemy_flee_wins", new BooleanKind(), false, "If true, all enemies fleeing ends the fight as a victory (awarding encounter loot and routing to on_win) instead of FightOutcome.Fled (default false)."),
            new("allow_surrender", new BooleanKind(), false, "If true, players may voluntarily surrender via `combat surrender` even when no morale rules or on_surrender event are declared (default false)."),
            new("allow_disengage", new BooleanKind(), false, "If true, players may disengage cleanly from combat via `combat disengage` (defaults to true for \"in_place\" layout/presentation fights and false otherwise)."),
            new("field", new ObjectKind(
            [
                new("width", new IntegerKind(), true, "Cells across; the first side starts on the left edge and the second on the right."),
                new("height", new IntegerKind(), true, "Cells down."),
                new("figure_scale", new NumberKind(), false, "Optional uniform scale multiplier applied to combatant figures on this combat field (> 0; defaults to 1.0). Terrain figures and exploration AreaScene are unaffected."),
                new("mode", new EnumKind(["grid", "zones"]), false, "A grid (the default), where one creature occupies a cell, or zones, where a cell is a shared zone and several creatures may stand together."),
                new("metric", new EnumKind(["chebyshev", "manhattan"]), false, "How distance counts: a diagonal step is 1 (chebyshev, the default) or there are only straight steps (manhattan)."),
                new("movement_unit", new EnumKind(["cells", "metres"]), false, "Unit used by combat move action distances: \"cells\" (the default, 1 unit = 1 cell cost) or \"metres\" (1 unit = 1 metre, converted via the live grid's cell_size — for example 1 metre on 0.5 m ground grants 2 cell steps while checking every intermediate barrier)."),
                new("stride", new NumberKind(), false, "Optional combat stride length in metres (> 0) when movement_unit is \"cells\": each 1 unit of move budget spans stride / cell_size cells (for example stride 1.0 on 0.5 m ground gives 2 cells per budget point)."),
                new("stride_cells", new IntegerKind(), false, "Optional explicit cell multiplier (>= 1) per unit of combat move budget when movement_unit is \"cells\" and stride is omitted."),
                new("terrain", new MapKind(new TextKind(), new ObjectKind(
                [
                    new("name", new TextKind(), true, "Display name, for example \"Pillar\"."),
                    new("passable", new BooleanKind(), false, "Whether creatures can enter it; without it, true."),
                    new("cost", new IntegerKind(), false, "Movement it takes to enter, for example 2 for rubble; without it, 1."),
                    new("blocks_sight", new BooleanKind(), false, "Whether it blocks line of sight: an action with a range can't target a creature behind it. Without it, false."),
                ])), false, "Kinds of ground an encounter's terrain rows may use, each by a one-character key other than \".\" (open ground), for example { \"#\": { \"name\": \"Pillar\", \"passable\": false, \"blocks_sight\": true }, \"~\": { \"name\": \"Mud\", \"cost\": 2 } }."),
            ]), false, "A grid the fight is on: creatures have positions, actions have a range in cells within which they need line of sight to their target, and the move operation moves them, round obstacles. In zones mode, cells are shared zones and several creatures may stand together; without a field, fights have no positions and everyone is in reach (combat.distance is 1)."),
            new("rolled", new EnumKind(["turn", "round"]), false, "What self.rolled.<check> counts: checks made since the creature's own turn began (\"turn\", the default; a multiple attack penalty) or since the round began (\"round\"; a penalty for each defence after the first in a round)."),
            new("actions", new ListKind(Shared.Use), false, "Actions every creature in these fights can take, after its own, such as attacking with any skill where a system lets anyone try anything; uses as in classes and characters."),
            new("downed_conditions", new BooleanKind(), false, "If true, a creature out of the fight still runs its conditions' start- and end-of-turn operations and counts their durations down each round, though it takes no actions (bleeding out, a save to stabilise). It does so at its place in the turn order; with initiative each round a defeated creature isn't rolled for, so it does so at the round's end, as does one out of the fight from the start. Without it, a defeated creature's conditions wait."),
            new("presentation", new EnumKind(["tactical", "first_person", "side_view", "in_place"]), false, "How the Game frames fights using this combat definition: \"tactical\" (angled 3D floor grid, the default), \"first_person\" (Wizardry / Dragon Quest style: foes arrayed facing the camera over a backdrop), \"side_view\" (JRPG style: party on the right and foes on the left in fixed formation rows), or \"in_place\" (Ultima VI-style seamless tactical combat directly on the live exploration 3D world & grid)."),
            new("first_person_backdrop", new EnumKind(["stage", "area"]), false, "Backdrop used when presentation is \"first_person\": \"stage\" (the default enclosed stage floor and backdrop wall) or \"area\" (keep the live exploration area scene — voxels, terrain, place_mesh, sky, lighting — at the party's camera pose and draw enemy figures directly in front of the camera)."),
            new("board_width", new IntegerKind(), false, "Puts each side of fights of this kind on a board (at least 1): positions at local coordinates, as a tactical formation's (see `tales schema formation`), the two sides facing each other. The party stands at its formation's positions when the campaign has one; any other side, and a party without one, stands in lines of this many, front line first, in the order it lists its members (a group of characters starts a line of its own, and an encounter's, partner's or summon's row puts it on that line). self.row is the line a combatant stands on, counted back from its side's leading line (1); self.depth is how many of its side still in the fight stand straight ahead of it, so melee that must reach from the front is self.depth == 0 and a foe it can reach is target.depth == 0. Nobody moves up when those ahead fall: their depth drops. Without it, nobody stands on a board: row 1 and depth 0 for all."),
            new("layout", new EnumKind(["open", "from_area", "in_place"]), false, "Default battlefield layout source when encounters don't specify one: \"open\" (the default open combat field), \"from_area\" (Ultima IV-style projection onto a detached arena), or \"in_place\" (Ultima VI-style seamless live-world combat sharing the exploration terrain, cube_objects, and voxel grid)."),
            new("hit_locations", new ObjectKind(
            [
                new("default_defense", Shared.SelfNumber, false, "Fallback per-location armor/defense expression when a location omits its own defense (defaults to 0)."),
                new("locations", new ListKind(new ObjectKind(
                [
                    new("id", new TextKind(), true, "Location identifier (for example \"head\", \"body\", \"legs\", \"hands\", \"feet\")."),
                    new("name", new TextKind(), true, "Display name."),
                    new("weight", Shared.CombatNumber, true, "Positive selection weight for weighted hit-location rolls."),
                    new("defense", Shared.SelfNumber, false, "Optional base defense expression for this location before location modifiers (defaults to default_defense or 0)."),
                ])), true, "Weighted hit locations rolled when an action resolves a hit location."),
            ]), false, "Optional first-class hit locations: per-location armor/defense and weighted location selection (head/body/legs/hands/feet or any ruleset-defined anatomy)."),
        ],
        """
        {
          "type": "combat",
          "id": "standard",
          "name": "Standard combat",
          "surprise": "if 1d6 <= 2 then 1 else 0",
          "initiative": "1d6",
          "initiative_by": "side",
          "initiative_order": "highest-first",
          "initiative_each": "round",
          "round_seconds": 60,
          "budget": [ { "id": "action", "per_turn": 1 } ],
          "track": "hit_points",
          "defeated": "self.hit_points <= 0",
          "dead": "never"
        }
        """);

    internal static ObjectKind ActionAreaFieldKind { get; } = new(
    [
        new("shape", new EnumKind(["radius", "circle", "square", "cone", "line"]), true, "Spatial footprint shape on the combat field: \"radius\"/\"circle\" (Euclidean blast), \"square\" (Chebyshev box), \"cone\" (directional wedge from caster), or \"line\" (ray from caster through aim)."),
        new("size", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Use | Roots.Combat | Roots.Spell), true, "Radius in cells (for radius/circle/square) or length in cells (for cone/line)."),
        new("width", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Use | Roots.Combat | Roots.Spell), false, "Optional line width in cells (default 1) or cone half-angle in degrees (default 45)."),
        new("origin", new EnumKind(["target", "self", "cell"]), false, "Anchor point for the footprint: \"target\" (target's cell; default for radius/circle/square), \"self\" (caster's cell; default for cone/line), or \"cell\" (any in-range cell via --cell x,y or target's cell)."),
        new("hits", new EnumKind(["enemies", "allies", "all", "others"]), false, "Who inside the area is affected: \"all\" (default, includes allies and caster), \"others\" (everyone except caster), \"enemies\" (opposing side only), or \"allies\" (same side only)."),
        new("blocked_by_walls", new BooleanKind(), false, "Whether sight-blocking or impassable terrain blocks the blast/cone/line (default true)."),
    ]);

    internal static ObjectKind AmmoFieldKind { get; } = new(
    [
        new("kind", new TextKind(), false, "Item kind matching ammunition (for example \"ammunition\")."),
        new("tag", new TextKind(), false, "Item tag matching ammunition (for example \"arrow\" or \"bolt\")."),
        new("item", new ReferenceKind("item"), false, "Specific ammunition item definition ID."),
        new("per_shot", new IntegerKind(), false, "Ammunition units consumed per shot/attack/swing/portion (positive whole number; default 1)."),
        new("self_consume", new BooleanKind(), false, "If true, consumes the weapon item itself on each shot (thrown daggers, darts, javelins) instead of separate ammo."),
        new("loaded_state", new TextKind(), false, "Optional item_state key on the weapon (boolean or integer count) that must be true / >= per_shot before firing; firing consumes from this weapon state rather than reserve carried ammo until reloaded."),
        new("shots", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Target | Roots.Use | Roots.Combat | Roots.Item), false, "Optional deterministic rate-of-fire expression (attacks/shots per action), automatically clamped to remaining ammunition."),
        new("drop_consumed", new BooleanKind(), false, "If true, consumed ammunition or self-consumed thrown weapon copies are recorded for post-combat recovery instead of being destroyed."),
        new("drop_when", new ExpressionKind(ExprType.Boolean, Roots.Self | Roots.Target | Roots.Use | Roots.Combat | Roots.Item), false, "Optional boolean expression evaluated against the consumed item copy (item) and actor (self) to decide whether it is recoverable (for example \"not item.magical\"). Declaring drop_when implies dropping whenever it evaluates to true."),
        new("drop_to", new EnumKind(["loot", "floor"]), false, "Where recoverable consumed items go when combat ends: \"loot\" (default: deferred post-combat loot pool or victory treasure) or \"floor\" (dropped onto the area floor at the thrower's cell in in-place fights or the party's current cell otherwise)."),
    ]);

    public static DefinitionType Action { get; } = new(
        "action",
        "Something a creature does in combat: an attack, a spell's casting, a heal. It costs budget, picks a target, may make a check, and runs operations for the outcome. Uses supply its parameters.",
        [
            new("name", new TextKind(), true, "Display name."),
            new("cost", new MapKind(new TextKind(), new IntegerKind()), true, "Budget spent, by budget ID from the combat definition, for example { \"action\": 1 }."),
            new("lands_at", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Use | Roots.Combat | Roots.Item), false, "In simultaneous turns, how far into the round it lands, in hundredths of the round, for example \"20\" for a dagger, \"use.speed\" or \"60 - self.quickness + 1d10\"; the combat's lands_at without it. Orders with the same moment land together, and a fighter's second order never lands before its first. Other fights don't read it."),
            new("delay", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Use | Roots.Combat | Roots.Spell | Roots.Item), false, "Optional numeric action/casting delay contribution applied in initiative fights (offsets landing initiative and queues resolution), simultaneous turns (added to lands_at), and action_slots fights (schedules landing tick offset by delay)."),
            new("interrupt_on_damage", new BooleanKind(), false, "Optional per-action override: when true, taking damage while this delayed action is pending disrupts it."),
            new("area", ActionAreaFieldKind, false, "Optional spatial area-of-effect footprint on a combat field (radius/circle, square, cone, or line) resolving targets deterministically with optional friendly fire and wall blocking."),
            new("ammo", AmmoFieldKind, false, "Optional ammunition requirement and per-shot consumption / rate-of-fire specification (overrides or extends an equipped weapon item's ammo block)."),
            new("target", new EnumKind(["enemy", "ally", "hurt_ally", "fallen_ally", "self", "all_enemies", "all_allies", "enemy_group", "ally_group"]), true, "Who it targets: one enemy (by default the one with the least left on the combat's track), one ally (the first, which may be itself), the ally missing the most of it, an ally out of the fight (to bring back), itself, every member of one enemy or ally group (\"enemy_group\", \"ally_group\"), or everyone on a side."),
            new("portions", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Use | Roots.Combat | Roots.Item), false, "How many times the effect resolves, worked out when the action is committed. This value must be deterministic while legal choices are inspected; random effects belong in max_targets, checks or operations after commitment. Automatic resolution chooses each portion with prefer or the target kind's default, so missiles can move on to the next foe when one falls: \"use.missiles\" or \"1 + floor((self.level - 1) / 2)\". A manual command may provide target IDs in portion order; repeated IDs are allowed only within this count and omitted portions keep the authored automatic choice."),
            new("swings", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Target | Roots.Use | Roots.Combat | Roots.Item), false, "How many sequential swings resolve against the SAME chosen target, each with its own check, hit-location roll, and damage (stops early if the target falls mid-sequence). Mutually exclusive with portions; must be deterministic while legal choices are inspected."),
            new("max_targets", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Use | Roots.Combat | Roots.Item), false, "The maximum number of legal targets, worked out once when the action is committed (for example \"2d4\"). A manual controller then chooses legal targets up to that committed cap; an automatic controller ranks them by prefer when present and takes the highest-ranked targets. With no max_targets, all_enemies and all_allies affect every legal target, while ordinary target kinds accept one."),
            new("target_budget", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Use | Roots.Combat | Roots.Item), false, "Optional total target-cost budget evaluated once when the action is committed (may roll dice, for example \"4d4\"). Candidates are accepted in order while their target_cost fits the remaining budget, skipping candidates whose cost exceeds the remainder."),
            new("target_cost", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Target | Roots.Use | Roots.Combat | Roots.Item), false, "Optional per-target cost expression used with target_budget (for example \"max(1, target.level)\"; defaults to 1 when omitted). Must be deterministic while legal choices are inspected."),
            new("target_order", new EnumKind(["default", "cheapest", "costliest", "prefer"]), false, "Optional deterministic ranking order for automatic and area target_budget allocation: \"cheapest\" (lowest target_cost first), \"costliest\" (highest target_cost first), \"prefer\" (highest prefer score first), or \"default\" (uses prefer when declared, otherwise preserves candidate or area order)."),
            new("range", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Use | Roots.Combat | Roots.Item), false, "On a combat field, the most cells away a target may be, for example \"1\" for melee or \"use.range\"; this value must be deterministic while legal choices are inspected. A target in range must also be in sight. Without it, any distance, seen or not (for moving toward an enemy)."),
            new("valid_target", new ExpressionKind(ExprType.Boolean, Roots.Self | Roots.Target | Roots.Use | Roots.Combat | Roots.Item), false, "Which candidates it may target, for example \"not target.condition.shaken\"; this value must be deterministic while legal choices are inspected. With none left, the action isn't taken."),
            new("cast", new BooleanKind(), false, "In a fight on boards (the combat's board_width), whether the action is a blow cast through them: the true line from the actor's place on its side's board to its target's on the other, the two boards facing each other across one empty line. It can't be used at a target whose line crosses a member of the actor's own side still in the fight, and it lands on the first member of the target's side still in the fight that the line crosses, passing the fallen: the target, unless someone stands in the way. Only for one enemy (target \"enemy\"). Without boards it is an ordinary action."),
            new("prefer", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Target | Roots.Use | Roots.Combat | Roots.Item), false, "For a single target, how much the creature wants each candidate; the highest is chosen, the first on a tie. Without it, the target kind's default."),
            new("score", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Target | Roots.Use | Roots.Combat | Roots.Item), false, "How much the creature wants to take it now, against the target it would pick (the first, for a whole side). When any of a creature's uses has a score, it takes the highest-scoring use it can (a use without one scores 0; the first in its list on a tie) instead of the first, for example \"if target.hit_points * 2 < target.max_hit_points then 10 else -1\" to heal only the badly hurt."),
            new("parameters", new ListKind(new TextKind()), false, "Names uses must supply (or get from an item), read as use.<name>, for example [\"damage\"]."),
            new("shared_parameters", new ListKind(new TextKind()), false, "Optional subset of parameters evaluated once per committed action use before per-target resolution (with self, combat, item, and spell, without target), so every target reads the same rolled value via use.<name>."),
            new("shared", new MapKind(new TextKind(), new ExpressionKind(ExprType.Number, Roots.Self | Roots.Use | Roots.Combat | Roots.Item | Roots.Spell | Roots.Campaign | Roots.Area)), false, "Optional named numeric expressions evaluated once per committed action use in declaration order before per-target resolution (reading self, use parameters, previously evaluated shared values, combat, item, spell, campaign, and area). Exposed as use.<name> to check_bonus, check_target_bonus, hit_location, location_outcomes, outcomes, and always."),
            new("available", new ExpressionKind(ExprType.Boolean, Roots.Self | Roots.Use | Roots.Combat | Roots.Item), false, "Whether the creature may take it now; this value must be deterministic while legal choices are inspected. Without it, always."),
            new("check", new ReferenceKind("check"), false, "The check that decides the outcome, made by the actor against the target."),
            new("check_bonus", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Target | Roots.Use | Roots.Combat | Roots.Item), false, "Added to the check's roll with the modifiers, worked out against the target: a range penalty such as \"0 - 2 * floor((combat.distance - 1) / use.increment)\", or \"4\" for a blow at a fleeing foe."),
            new("check_target_bonus", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Target | Roots.Use | Roots.Combat | Roots.Item), false, "Added to the check's target number, worked out against the target (useful for weapon hit penalties, aim, or roll-under adjustments reading use.* parameters)."),
            new("hit_location", new ObjectKind(
            [
                new("enabled", new BooleanKind(), false, "Whether to roll a weighted hit location from combat.hit_locations after the primary check (default true when this block is present)."),
                new("when", new ListKind(new TextKind()), false, "Optional outcome tiers of the primary check that trigger the hit-location roll (defaults to any succeeding tier)."),
                new("check", new ReferenceKind("check"), false, "Optional post-hit check (for example a penetration or damage-defense check) whose target/bonus reads hit.location and hit.defense."),
                new("check_bonus", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Target | Roots.Use | Roots.Combat | Roots.Hit | Roots.Item), false, "Optional roll bonus for hit_location.check."),
                new("check_target_bonus", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Target | Roots.Use | Roots.Combat | Roots.Hit | Roots.Item), false, "Optional target bonus for hit_location.check."),
                new("outcomes", new MapKind(new TextKind(), new ListKind(new OperationKind(OperationTypes.ActionRoots | Roots.Check | Roots.Outer | Roots.Hit))), false, "Operations run per outcome tier of hit_location.check (reading check as the location check, outer as the primary hit check, and hit.location/hit.defense)."),
            ]), false, "Optional hit-location resolution after a hit roll: rolls weighted location from combat.hit_locations, exposes hit.location and hit.defense, and optionally resolves a follow-up damage/penetration check."),
            new("location_outcomes", new MapKind(new TextKind(), new ListKind(new OperationKind(OperationTypes.ActionRoots | Roots.Check | Roots.Outer | Roots.Hit))), false, "Optional location-based operation branches keyed by hit location ID (for example \"head\", \"body\", or \"default\"), running without nested ad-hoc checks whenever a hit location succeeds."),
            new("outcomes", new MapKind(new TextKind(), new ListKind(new OperationKind(OperationTypes.ActionRoots | Roots.Check | Roots.Hit))), false, "Operations for each outcome tier of the check: success, failure or one of its tiers. Tiers without an entry do nothing."),
            new("always", new ListKind(new OperationKind(OperationTypes.ActionRoots)), false, "Operations that run whatever the outcome, or the whole effect of an action without a check."),
        ],
        """
        {
          "type": "action",
          "id": "melee_attack",
          "name": "Melee attack",
          "cost": { "action": 1 },
          "target": "enemy",
          "parameters": ["damage"],
          "check": "attack",
          "outcomes": { "success": [ { "op": "damage", "amount": "use.damage + self.str_damage" } ] }
        }
        """);

    public static DefinitionType Encounter { get; } = new(
        "encounter",
        "A group of characters to fight.",
        [
            new("name", new TextKind(), true, "Display name."),
            new("members", new ListKind(new ObjectKind(
            [
                new("character", new ReferenceKind("character"), true, "The character."),
                new("count", new ExpressionKind(ExprType.Number, Roots.Campaign | Roots.Area), true, "How many, for example \"2\", \"1d4 + 1\", or \"max(1, campaign.var.difficulty)\"."),
                new("when", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), false, "Optional campaign/area guard expression; this group spawns only when true."),
                new("group", new IntegerKind(), false, "Optional non-negative group index for group-targeting actions (\"enemy_group\"); without it, each entry gets its own sequential group index."),
                new("chance", new NumberKind(), false, "Optional probability from 0 to 1 that this group appears; without it, 1."),
                new("row", new IntegerKind(), false, "The line (1 the leading line, at least 1) this group stands on in a fight on boards (see the combat's board_width)."),
                new("level", new IntegerKind(), false, "Optional level override applied to characters spawned in this group."),
                new("identified", new BooleanKind(), false, "Optional override for whether this group starts identified; without it, characters with unknown_name start unidentified."),
            ])), true, "The characters and how many of each."),
            new("terrain", new ListKind(new TextKind()), false, "On a combat field, the ground it is fought on: one row of text per row of cells, \".\" for open ground and the field's terrain keys elsewhere, for example [\"..#..\", \".....\", \"..~..\"]. Its size must match every field it can be fought on. Without it, open ground."),
            new("tilemap", TilemapFieldKind, false, "Optional multi-layer 2D auto-tiled tilemap for rendering the tactical battlefield floor and driving terrain passability, movement cost, and line of sight; its dimensions must match every combat field the encounter can use."),
            new("layout", new EnumKind(["open", "from_area", "in_place"]), false, "Optional battlefield layout source: \"open\" (default), \"from_area\" (project onto a detached arena), or \"in_place\" (seamless live-world combat sharing the exploration terrain, cube_objects, and voxel grid)."),
            new("triggers", new ListKind(new ObjectKind(
            [
                new("id", new TextKind(), false, "Optional trigger identifier."),
                new("at", new ListKind(new IntegerKind(), 2), true, "Battlefield cell [x, y] where a combatant stepping activates this trigger."),
                new("side", new EnumKind(["any", "party", "enemies"]), false, "Which side activates this trigger: \"party\" (default), \"enemies\", or \"any\"."),
                new("when", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), false, "Optional campaign/area guard expression evaluated when combat runs inside a campaign."),
                new("once", new BooleanKind(), false, "If true (the default), activates only once per fight."),
                new("text", new TextKind(), false, "Optional narration emitted into the combat log when activated."),
                new("open", new ListKind(new ListKind(new IntegerKind(), 2)), false, "Battlefield wall/obstacle cells [x, y] cleared into open passable ground when stepped on."),
                new("set", new MapKind(new ReferenceKind("variable"), new ExpressionKind(null, Roots.Campaign | Roots.Area)), false, "Optional campaign or area variables to set when activated during a campaign fight."),
                new("event", new ReferenceKind("event"), false, "Optional campaign event to run after combat when activated."),
            ])), false, "Optional tactical puzzle-room floor triggers (pressure plates, switches) that clear secret walls or set switches when stepped on during combat."),
            new("loot_table", new ReferenceKind("loot-table"), false, "Optional reusable weighted loot table rolled when the party wins this encounter (or deferred to a post-combat chest when the combat event sets defer_loot: true)."),
        ],
        """
        { "type": "encounter", "id": "crypt_guard", "name": "Crypt guard", "members": [ { "character": "skeleton", "count": "1d4 + 1" } ] }
        """);
}
