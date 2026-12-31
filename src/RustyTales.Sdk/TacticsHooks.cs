using RustyTales.Kernel.Expressions;

namespace RustyTales.Sdk;

/// <summary>
/// The decisions the real-time tactics domain leaves to hooks. A module's
/// script answers first, then C# hooks, the last registered first, and the
/// domain's own data rules (an action's <c>interruptible</c> phases and
/// <c>interrupts</c>, its <c>follow_ups</c>), registered first, answer last.
/// </summary>
public static class TacticsHooks
{
    /// <summary>Continuous 3D world position { x, y, z } in Tales coordinates (X east, Y south, Z up).</summary>
    public static ScriptRecord Point3D { get; } = new(
        "Point3D",
        "Continuous 3D world position [x, y, z] in Tales coordinates (X east, Y south, Z up).",
        [
            new("x", ExprType.Number, "World X coordinate (east)."),
            new("y", ExprType.Number, "World Y coordinate (south)."),
            new("z", ExprType.Number, "World Z coordinate (elevation)."),
        ]);

    /// <summary>Builds a <see cref="Point3D"/> script argument rounded to 4 decimal places.</summary>
    public static ScriptArg Point3DArg(double x, double y, double z) => ScriptArg.Record(
        ("x", ScriptArg.Of((decimal)Math.Round(x, 4))),
        ("y", ScriptArg.Of((decimal)Math.Round(y, 4))),
        ("z", ScriptArg.Of((decimal)Math.Round(z, 4))));

    /// <summary>Raised when a member of a tactical body takes damage and survives.</summary>
    public static EventPoint<MemberDamagedRaised> MemberDamaged { get; } = new(
        "tactics.member_damaged",
        "A member of a tactical body took damage from a hit and survived: raised before pain-stagger/on_damaged.",
        [
            new("area", ExprType.Text, "The area (module:id).", "area"),
            new("body", ExprType.Text, "The member's body."),
            new("member", ExprType.Text, "The member's character ID."),
            new("party", ExprType.Boolean, "Whether it is a party member."),
            new("definition", ExprType.Text, "The character definition the member was made from (module:id); empty for a party member.", "character"),
            new("by", ExprType.Text, "The body whose blow struck it; empty when no body struck."),
            new("by_actor", ExprType.Text, "Who in that body struck; empty with by."),
            new("damage", ExprType.Number, "Primary-track damage dealt by the hit."),
            ScriptField.RecordOf("pos", Point3D, "3D world position { x, y, z } of the struck body (cell center in grid areas)."),
            new("now_ms", ExprType.Number, "The game time, in milliseconds."),
        ],
        raised =>
        [
            ("area", ScriptArg.Of(raised.Area)),
            ("body", ScriptArg.Of(raised.Body)),
            ("member", ScriptArg.Of(raised.Member)),
            ("party", ScriptArg.Of(raised.Party)),
            ("definition", ScriptArg.Of(raised.Definition)),
            ("by", ScriptArg.Of(raised.By)),
            ("by_actor", ScriptArg.Of(raised.ByActor)),
            ("damage", ScriptArg.Of(raised.Damage)),
            ("pos", Point3DArg(raised.X, raised.Y, raised.Z)),
            ("now_ms", ScriptArg.Of(raised.NowMs)),
        ]);

    /// <summary>Raised when a member of a tactical body is down.</summary>
    public static EventPoint<MemberDownRaised> MemberDown { get; } = new(
        "tactics.member_down",
        "A member of a tactical body is down (the combat's defeated rule holds for it after a hit): raised after it falls, before its body or the party is defeated.",
        [
            new("area", ExprType.Text, "The area (module:id).", "area"),
            new("body", ExprType.Text, "The member's body (for a party member, the party body)."),
            new("member", ExprType.Text, "The member's character ID."),
            new("party", ExprType.Boolean, "Whether it is a party member."),
            new("definition", ExprType.Text, "The character definition the member was made from (module:id); empty for a party member.", "character"),
            new("by", ExprType.Text, "The body whose blow downed it; empty when no body struck (an event's projectile)."),
            new("by_actor", ExprType.Text, "Who in that body struck: a character ID, or the body's ID when it acts as itself; empty with by."),
            ScriptField.RecordOf("pos", Point3D, "3D world position { x, y, z } of the downed member's body (cell center in grid areas)."),
            new("now_ms", ExprType.Number, "The game time, in milliseconds."),
        ],
        raised =>
        [
            ("area", ScriptArg.Of(raised.Area)),
            ("body", ScriptArg.Of(raised.Body)),
            ("member", ScriptArg.Of(raised.Member)),
            ("party", ScriptArg.Of(raised.Party)),
            ("definition", ScriptArg.Of(raised.Definition)),
            ("by", ScriptArg.Of(raised.By)),
            ("by_actor", ScriptArg.Of(raised.ByActor)),
            ("pos", Point3DArg(raised.X, raised.Y, raised.Z)),
            ("now_ms", ScriptArg.Of(raised.NowMs)),
        ]);

    /// <summary>Raised when a tactical body's last member is down and the body is defeated.</summary>
    public static EventPoint<BodyDefeatedRaised> BodyDefeated { get; } = new(
        "tactics.body_defeated",
        "A tactical body other than the party is defeated, its last member down: raised after it has left the area, the party has been paid its spoils and its on_defeat event has run, so handlers run last.",
        [
            new("area", ExprType.Text, "The area (module:id).", "area"),
            new("body", ExprType.Text, "The body's ID in the area's tactics."),
            new("faction", ExprType.Text, "The body's faction."),
            new("definitions", ExprType.Text, "The character definitions its members were made from (module:id), one per member; empty for a body with no members.", "character", List: true),
            ScriptField.RecordOf("at", FormationHooks.Point, "Grid cell [x, y] where the body was defeated."),
            ScriptField.RecordOf("pos", Point3D, "3D world position { x, y, z } where the body was defeated (cell center in grid areas)."),
            new("now_ms", ExprType.Number, "The game time, in milliseconds."),
        ],
        raised =>
        [
            ("area", ScriptArg.Of(raised.Area)),
            ("body", ScriptArg.Of(raised.Body)),
            ("faction", ScriptArg.Of(raised.Faction)),
            ("definitions", ScriptArg.List(raised.Definitions)),
            ("at", FormationHooks.Arg(new BoardPoint(raised.CellX, raised.CellY))),
            ("pos", Point3DArg(raised.X, raised.Y, raised.Z)),
            ("now_ms", ScriptArg.Of(raised.NowMs)),
        ]);

    /// <summary>Raised when a tactical body completes a step/dodge or is halted by an obstacle or contact.</summary>
    public static EventPoint<BodyMovedRaised> BodyMoved { get; } = new(
        "tactics.body_moved",
        "A tactical body completed a step or dodge, or was halted by an obstacle or contact.",
        [
            new("area", ExprType.Text, "The tactical area.", "area"),
            new("body", ExprType.Text, "The body's ID in the area's tactics."),
            new("party", ExprType.Boolean, "True for the party body."),
            ScriptField.RecordOf("from", FormationHooks.Point, "The cell the step started from."),
            ScriptField.RecordOf("to", FormationHooks.Point, "The cell the body now stands in."),
            new("facing", ExprType.Text, "The body's facing (north, east, south, west)."),
            new("blocked", ExprType.Boolean, "True when the step was halted/cancelled instead of arriving."),
            new("contact_body", ExprType.Text, "ID of a non-allied body occupying the cell ahead along facing (or blocking the intended cell), or null.", Nullable: true),
            new("now_ms", ExprType.Number, "Game clock time in milliseconds."),
        ],
        raised =>
        [
            ("area", ScriptArg.Of(raised.Area)),
            ("body", ScriptArg.Of(raised.Body)),
            ("party", ScriptArg.Of(raised.Party)),
            ("from", FormationHooks.Arg(raised.From)),
            ("to", FormationHooks.Arg(raised.To)),
            ("facing", ScriptArg.Of(raised.Facing)),
            ("blocked", ScriptArg.Of(raised.Blocked)),
            ("contact_body", raised.ContactBody is string contact ? ScriptArg.Of(contact) : ScriptArg.Null),
            ("now_ms", ScriptArg.Of(raised.NowMs)),
        ]);

    /// <summary>Raised when a ranged/melee timed action, flying projectile, or blast strikes world geometry (wall/floor).</summary>
    public static EventPoint<WorldHitRaised> WorldHit { get; } = new(
        "tactics.world_hit",
        "A ranged/melee timed action, flying projectile, or blast struck world geometry (wall or floor), with exact 3D impact coordinates.",
        [
            new("area", ExprType.Text, "The tactical area.", "area"),
            new("body", ExprType.Text, "The acting/source body's ID, or empty string if none."),
            new("actor", ExprType.Text, "The acting member or actor ID, or empty string if none."),
            new("action", ExprType.Text, "The timed action or blast event ID (module:id)."),
            ScriptField.RecordOf("pos", Point3D, "Exact 3D world impact position { x, y, z }."),
            ScriptField.RecordOf("at", FormationHooks.Point, "Grid cell [x, y] containing the impact point."),
            new("reason", ExprType.Text, "Impact kind (\"wall\" or \"blast\")."),
            new("now_ms", ExprType.Number, "Game clock time in milliseconds."),
        ],
        raised =>
        [
            ("area", ScriptArg.Of(raised.Area)),
            ("body", ScriptArg.Of(raised.Body)),
            ("actor", ScriptArg.Of(raised.Actor)),
            ("action", ScriptArg.Of(raised.Action)),
            ("pos", Point3DArg(raised.X, raised.Y, raised.Z)),
            ("at", FormationHooks.Arg(new BoardPoint(raised.CellX, raised.CellY))),
            ("reason", ScriptArg.Of(raised.Reason)),
            ("now_ms", ScriptArg.Of(raised.NowMs)),
        ]);

    /// <summary>Raised when an actor's timed action completes its recovery or is interrupted.</summary>
    public static EventPoint<ActionCompletedRaised> ActionCompleted { get; } = new(
        "tactics.action_completed",
        "An actor's timed action completed its recovery or was cut short (interrupted).",
        [
            new("area", ExprType.Text, "The tactical area.", "area"),
            new("body", ExprType.Text, "The body the actor belongs to."),
            new("actor", ExprType.Text, "The actor: a character ID, or the ID of a body acting as itself."),
            new("action", ExprType.Text, "The timed action (module:id).", "timed_action"),
            new("outcome", ExprType.Text, "\"completed\" or \"interrupted\"."),
            new("cause", ExprType.Text, "Interruption cause (action, knockback, event, order, item, down), or null when completed.", Nullable: true),
            new("now_ms", ExprType.Number, "Game clock time in milliseconds."),
        ],
        raised =>
        [
            ("area", ScriptArg.Of(raised.Area)),
            ("body", ScriptArg.Of(raised.Body)),
            ("actor", ScriptArg.Of(raised.Actor)),
            ("action", ScriptArg.Of(raised.Action)),
            ("outcome", ScriptArg.Of(raised.Outcome)),
            ("cause", raised.Cause is string cause ? ScriptArg.Of(cause) : ScriptArg.Null),
            ("now_ms", ScriptArg.Of(raised.NowMs)),
        ]);

    /// <summary>Raised when a behaving tactical body transitions from one behavior state to another.</summary>
    public static EventPoint<BehaviorStateChangedRaised> BehaviorStateChanged { get; } = new(
        "tactics.behavior_state_changed",
        "A tactical body running a tactical_behavior transitioned from one state to another.",
        [
            new("area", ExprType.Text, "The tactical area.", "area"),
            new("body", ExprType.Text, "The body's ID in the area's tactics."),
            new("behavior", ExprType.Text, "The tactical_behavior definition (module:id)."),
            new("from", ExprType.Text, "The previous state name."),
            new("to", ExprType.Text, "The new state name."),
            new("target", ExprType.Text, "The target body ID the body is focused on, or null.", Nullable: true),
            ScriptField.RecordOf("pos", Point3D, "3D world position { x, y, z } of the body (cell center in grid areas)."),
            new("now_ms", ExprType.Number, "Game clock time in milliseconds."),
        ],
        raised =>
        [
            ("area", ScriptArg.Of(raised.Area)),
            ("body", ScriptArg.Of(raised.Body)),
            ("behavior", ScriptArg.Of(raised.Behavior)),
            ("from", ScriptArg.Of(raised.From)),
            ("to", ScriptArg.Of(raised.To)),
            ("target", raised.Target is string target ? ScriptArg.Of(target) : ScriptArg.Null),
            ("pos", Point3DArg(raised.X, raised.Y, raised.Z)),
            ("now_ms", ScriptArg.Of(raised.NowMs)),
        ]);

    /// <summary>Raised when a tactical body reaches its scripted continuous movement goal (go, go_and_face, nearest, or flee).</summary>
    public static EventPoint<BodyGoalArrivedRaised> BodyGoalArrived { get; } = new(
        "tactics.body_goal_arrived",
        "A tactical body carrying an explicit set_body_goal reached its destination (or fled to safe distance).",
        [
            new("area", ExprType.Text, "The tactical area.", "area"),
            new("body", ExprType.Text, "The body's ID in the area's tactics."),
            new("goal", ExprType.Text, "The goal kind that arrived (go, go_and_face, nearest, or flee)."),
            new("point_set", ExprType.Text, "Named navigation point set ID for nearest goals, or null.", Nullable: true),
            ScriptField.RecordOf("pos", Point3D, "3D world position { x, y, z } where the body arrived."),
            new("now_ms", ExprType.Number, "Game clock time in milliseconds."),
        ],
        raised =>
        [
            ("area", ScriptArg.Of(raised.Area)),
            ("body", ScriptArg.Of(raised.Body)),
            ("goal", ScriptArg.Of(raised.Goal)),
            ("point_set", raised.PointSet is string ps ? ScriptArg.Of(ps) : ScriptArg.Null),
            ("pos", Point3DArg(raised.X, raised.Y, raised.Z)),
            ("now_ms", ScriptArg.Of(raised.NowMs)),
        ]);

    /// <summary>Whether a body may start a step, dodge or turn now (movement lock while re-forming, charging or immobilized).</summary>
    /// <remarks>Read-only: asked whenever a body tries to start a step, dodge or turn.</remarks>
    public static HookPoint<MayMoveQuery, MayMoveAnswer> MayMove { get; } = new(
        "tactics.may_move",
        "Whether a body may start a step, dodge or turn now: return null (or undefined) to allow, or a reason text to block the move (for example while re-forming or charging).",
        [
            HookField<MayMoveQuery>.Text("area", "The area (module:id).", q => q.Area, "area"),
            HookField<MayMoveQuery>.Text("body", "The body's ID in the area's tactics.", q => q.Body),
            HookField<MayMoveQuery>.Boolean("party", "Whether this is the party body.", q => q.Party),
            HookField<MayMoveQuery>.Text("kind", "The move kind: step, dodge or turn.", q => q.Kind),
            HookField<MayMoveQuery>.Text("direction", "The direction or target facing: north, east, south or west.", q => q.Direction),
            HookField<MayMoveQuery>.Boolean("reforming", "Whether the party currently has a formation change in progress.", q => q.Reforming),
            HookField<MayMoveQuery>.Number("now_ms", "The game time now, in milliseconds.", q => q.NowMs),
            HookField<MayMoveQuery>.Boolean("from_script", "True when the move was requested by a module script (op step_body) rather than player input.", q => q.FromScript),
        ],
        ExprType.Text,
        answer => new MayMoveAnswer(answer?.Text),
        answerMayBeNull: true,
        readOnly: true);

    /// <summary>Whether an actor's action in progress is cut short.</summary>
    /// <remarks>Read-only: starting an action and reporting readiness both ask it, and they must agree.</remarks>
    public static HookPoint<InterruptQuery, InterruptAnswer> Interrupt { get; } = new(
        "tactics.interrupt",
        "Whether an actor's action in progress is cut short: by another action the actor starts, a knockback, an interrupt event or an order. The query carries the data rule's verdict.",
        [
            HookField<InterruptQuery>.Text("area", "The area (module:id).", q => q.Area, "area"),
            HookField<InterruptQuery>.Text("body", "The body the actor belongs to (for a party member, the party body).", q => q.Body),
            HookField<InterruptQuery>.Text("actor", "The actor: a character ID, or the ID of a body acting as itself.", q => q.Actor),
            HookField<InterruptQuery>.Text("action", "The running action (module:id).", q => q.Action, "timed_action"),
            HookField<InterruptQuery>.Text("phase", "Its phase: windup, commit, effect or recovery.", q => q.Phase),
            HookField<InterruptQuery>.Number("phase_start_ms", "When the phase began, in game milliseconds.", q => q.PhaseStartMs),
            HookField<InterruptQuery>.Number("now_ms", "The game time now, in milliseconds.", q => q.NowMs),
            HookField<InterruptQuery>.Text("cause", "action (the actor starts `by`), knockback, event (`by` is the event) or order.", q => q.Cause),
            HookField<InterruptQuery>.Text("by", "The action or event that would cut it short (empty for a knockback or an order).", q => q.By ?? ""),
            HookField<InterruptQuery>.Boolean("by_data", "The data rule's verdict: the phase is interruptible and, for an action, the new action interrupts this one.", q => q.ByData),
        ],
        ExprType.Boolean,
        answer => new InterruptAnswer(answer!.Value.Boolean),
        readOnly: true);

    /// <summary>Which follow-up action an actor starts on its own when an action ends.</summary>
    public static HookPoint<FollowUpQuery, FollowUpAnswer> FollowUp { get; } = new(
        "tactics.follow_up",
        "Which action an actor starts on its own when one ends (a reload after a shot, sheathing a blade): one of the follow-ups that are ready, or null for none.",
        [
            HookField<FollowUpQuery>.Text("area", "The area (module:id).", q => q.Area, "area"),
            HookField<FollowUpQuery>.Text("body", "The body the actor belongs to (for a party member, the party body).", q => q.Body),
            HookField<FollowUpQuery>.Text("actor", "The actor: a character ID, or the ID of a body acting as itself.", q => q.Actor),
            HookField<FollowUpQuery>.Text("action", "The action that ended (module:id).", q => q.Action, "timed_action"),
            HookField<FollowUpQuery>.Number("now_ms", "The game time now, in milliseconds.", q => q.NowMs),
            HookField<FollowUpQuery>.TextList("ready", "Its follow-ups whose conditions hold and that the actor may start now, in the order the action lists them.", q => q.Ready, "timed_action"),
        ],
        ExprType.Text,
        answer => new FollowUpAnswer(answer?.Text),
        answerMayBeNull: true);

    /// <summary>A body an action's target shape reaches, as a script answering <see cref="SelectTarget"/> sees it.</summary>
    public static ScriptRecord Candidate { get; } = new(
        "TargetCandidate",
        "A body an action's target shape reaches, placed relative to the actor's body along its facing.",
        [
            new("body", ExprType.Text, "The body's ID in the area's tactics (the answer names one)."),
            new("name", ExprType.Text, "The body's name."),
            new("faction", ExprType.Text, "The body's faction."),
            new("x", ExprType.Number, "Its cell's column."),
            new("y", ExprType.Number, "Its cell's row."),
            new("ahead", ExprType.Number, "Cells ahead of the actor's body (1 is the next cell)."),
            new("side", ExprType.Number, "Cells to the side: negative is left, 0 straight ahead, positive right."),
            new("distance", ExprType.Number, "Steps from the actor's cell (ahead plus to the side)."),
        ]);

    /// <summary>Which body an action aims at, among those its target shape reaches.</summary>
    /// <remarks>Read-only: the targets command asks it to show what an action would aim at, and aiming must agree.</remarks>
    public static HookPoint<SelectTargetQuery, SelectTargetAnswer> SelectTarget { get; } = new(
        "tactics.select_target",
        "Which body an actor's action aims at, among the candidates its target shape reaches (a tie-break such as preferring one's own lane), or null to aim at none. The query carries the data policy's choice; an answer that isn't a candidate counts as the policy's.",
        [
            HookField<SelectTargetQuery>.Text("area", "The area (module:id).", q => q.Area, "area"),
            HookField<SelectTargetQuery>.Text("body", "The body the actor belongs to (for a party member, the party body).", q => q.Body),
            HookField<SelectTargetQuery>.Text("actor", "The actor: a character ID, or the ID of a body acting as itself.", q => q.Actor),
            HookField<SelectTargetQuery>.Record("at", FormationHooks.Point, "Where the actor stands on its body's formation board, in local coordinates (x to the right, y toward the rear); 0, 0 for a body with no board.", q => FormationHooks.Arg(q.At)),
            HookField<SelectTargetQuery>.Text("action", "The action being aimed (module:id).", q => q.Action, "timed_action"),
            HookField<SelectTargetQuery>.Text("facing", "The way the actor's body faces: north, east, south or west.", q => q.Facing),
            HookField<SelectTargetQuery>.Number("now_ms", "The game time now, in milliseconds.", q => q.NowMs),
            HookField<SelectTargetQuery>.Record("candidates", Candidate, "The bodies the action's target shape reaches, nearest first (then straightest, then by ID).", q => ScriptArg.Records(q.Candidates.Select(candidate => (IReadOnlyList<(string, ScriptArg)>)
            [
                ("body", ScriptArg.Of(candidate.Body)),
                ("name", ScriptArg.Of(candidate.Name)),
                ("faction", ScriptArg.Of(candidate.Faction)),
                ("x", ScriptArg.Of(candidate.X)),
                ("y", ScriptArg.Of(candidate.Y)),
                ("ahead", ScriptArg.Of(candidate.Ahead)),
                ("side", ScriptArg.Of(candidate.Side)),
                ("distance", ScriptArg.Of(candidate.Distance)),
            ])), list: true),
            HookField<SelectTargetQuery>.Text("by_data", "The body the action's select policy picks.", q => q.ByData ?? ""),
        ],
        ExprType.Text,
        answer => new SelectTargetAnswer(answer?.Text),
        answerMayBeNull: true,
        readOnly: true);

    /// <summary>A body a behaving body sees, as a script answering a behavior hook sees it.</summary>
    public static ScriptRecord Foe { get; } = new(
        "TacticalFoe",
        "A body of another faction that a body with a behavior sees: in its sight, in view and not hidden.",
        [
            new("body", ExprType.Text, "The body's ID in the area's tactics."),
            new("name", ExprType.Text, "The body's name."),
            new("faction", ExprType.Text, "The body's faction."),
            new("x", ExprType.Number, "Its cell's column."),
            new("y", ExprType.Number, "Its cell's row."),
            new("distance", ExprType.Number, "Steps from the behaving body's cell."),
        ]);

    /// <summary>Whether a behaving body's transition to another state holds now.</summary>
    /// <remarks>Read-only: a body asks it of each transition every time it thinks, whichever it takes.</remarks>
    public static HookPoint<BehaviorGuardQuery, BehaviorGuardAnswer> BehaviorGuard { get; } = new(
        "tactics.behavior_guard",
        "Whether a body with a behavior may move from its state to another now (a guard: \"sees a foe\", \"searched long enough\"). The query carries the transition's when.",
        [.. MomentFields<BehaviorGuardQuery>(q => q.At), HookField<BehaviorGuardQuery>.Boolean("by_data", "The transition's when (true without one).", q => q.ByData)],
        ExprType.Boolean,
        answer => new BehaviorGuardAnswer(answer!.Value.Boolean),
        readOnly: true);

    /// <summary>How strongly a behaving body prefers a transition whose guard holds; the highest wins.</summary>
    /// <remarks>Read-only: asked of each transition that holds, every time the body thinks.</remarks>
    public static HookPoint<BehaviorScoreQuery, BehaviorScoreAnswer> BehaviorScore { get; } = new(
        "tactics.behavior_score",
        "How strongly a body with a behavior prefers a transition whose guard holds: the highest score wins, and a tie goes to the transition listed first. The query carries the transition's score.",
        [.. MomentFields<BehaviorScoreQuery>(q => q.At), HookField<BehaviorScoreQuery>.Number("by_data", "The transition's score (0 without one).", q => q.ByData)],
        ExprType.Number,
        answer => new BehaviorScoreAnswer(answer!.Value.Number),
        readOnly: true);

    private static List<HookField<T>> MomentFields<T>(Func<T, BehaviorMoment> moment) =>
    [
        HookField<T>.Text("area", "The area (module:id).", q => moment(q).Area, "area"),
        HookField<T>.Text("body", "The body that is thinking.", q => moment(q).Body),
        HookField<T>.Text("behavior", "Its behavior (module:id).", q => moment(q).Behavior, "tactical_behavior"),
        HookField<T>.Text("state", "The state it is in.", q => moment(q).State),
        HookField<T>.Text("to", "The state the transition leads to.", q => moment(q).To),
        HookField<T>.Number("transition", "The transition's index in the state's to list.", q => moment(q).Transition),
        HookField<T>.Number("now_ms", "The game time now, in milliseconds.", q => moment(q).NowMs),
        HookField<T>.Number("state_ms", "How long it has been in its state.", q => moment(q).StateMs),
        HookField<T>.Number("since_seen_ms", "How long since it last saw a foe (-1: never).", q => moment(q).SinceSeenMs),
        HookField<T>.Boolean("heard", "Whether it heard a loud action since it last thought.", q => moment(q).Heard),
        HookField<T>.Number("since_heard_ms", "How long since it last heard a loud action (-1: never).", q => moment(q).SinceHeardMs),
        HookField<T>.Number("distance", "Steps to the foe it is after, or to where it last saw or heard one (-1: none).", q => moment(q).Distance),
        HookField<T>.Text("target", "The foe it is after (empty: none).", q => moment(q).Target ?? ""),
        HookField<T>.Record("foes", Foe, "The foes it sees now, nearest first (then by ID).", q => ScriptArg.Records(moment(q).Foes.Select(foe => (IReadOnlyList<(string, ScriptArg)>)
        [
            ("body", ScriptArg.Of(foe.Body)),
            ("name", ScriptArg.Of(foe.Name)),
            ("faction", ScriptArg.Of(foe.Faction)),
            ("x", ScriptArg.Of(foe.X)),
            ("y", ScriptArg.Of(foe.Y)),
            ("distance", ScriptArg.Of(foe.Distance)),
        ])), list: true),
    ];
}

/// <summary>
/// A body an action's target shape reaches, placed relative to the actor's body: how many
/// cells ahead (<paramref name="Ahead"/>, 1 is the next cell) and to the side
/// (<paramref name="Side"/>, negative is left, 0 is straight ahead) along its facing.
/// </summary>
/// <param name="Distance">Steps from the actor's cell (ahead plus to the side).</param>
public sealed record TargetCandidate(string Body, string Name, string Faction, int X, int Y, int Ahead, int Side, int Distance);

/// <summary>
/// <paramref name="Actor"/> of <paramref name="Body"/>, facing <paramref name="Facing"/>, aims
/// <paramref name="Action"/>. <paramref name="Candidates"/> are the bodies its target shape
/// reaches, nearest first; <paramref name="ByData"/> is the body the action's <c>select</c>
/// policy picks.
/// </summary>
/// <param name="At">The actor's position on its body's formation board.</param>
public sealed record SelectTargetQuery(string Area, string Body, string Actor, BoardPoint At, string Action, string Facing, long NowMs, IReadOnlyList<TargetCandidate> Candidates, string? ByData);

/// <summary>The body to aim at (one of the candidates), or null for none.</summary>
public sealed record SelectTargetAnswer(string? Body);

/// <summary>Whether <paramref name="Body"/> in <paramref name="Area"/> may start a <paramref name="Kind"/> toward <paramref name="Direction"/> at <paramref name="NowMs"/>.</summary>
public sealed record MayMoveQuery(string Area, string Body, bool Party, string Kind, string Direction, bool Reforming, long NowMs, bool FromScript = false);

/// <summary>Null to allow the move, or a refusal reason text to lock movement.</summary>
public sealed record MayMoveAnswer(string? Reason);

/// <summary>
/// Whether <paramref name="Actor"/>'s <paramref name="Action"/>, in <paramref name="Phase"/>
/// (windup, commit, effect or recovery) since <paramref name="PhaseStartMs"/>, is cut short.
/// </summary>
/// <param name="Body">The body the actor belongs to (for a party member, the party body).</param>
/// <param name="Actor">The actor: a character ID, or the ID of a body acting as itself.</param>
/// <param name="Cause"><c>action</c> (the actor starts <paramref name="By"/>), <c>knockback</c>, <c>event</c> (<paramref name="By"/> is the event) or <c>order</c>.</param>
/// <param name="ByData">The data rule's verdict: the phase is one the action lists as interruptible and, for an action, the new action lists this one in its interrupts.</param>
public sealed record InterruptQuery(string Area, string Body, string Actor, string Action, string Phase, long PhaseStartMs, long NowMs, string Cause, string? By, bool ByData);

public sealed record InterruptAnswer(bool Interrupt);

/// <summary>
/// <paramref name="Actor"/> finished <paramref name="Action"/> at <paramref name="NowMs"/>;
/// <paramref name="Ready"/> are its follow-ups whose conditions hold and that the actor
/// may start now, in the order the action lists them.
/// </summary>
public sealed record FollowUpQuery(string Area, string Body, string Actor, string Action, long NowMs, IReadOnlyList<string> Ready);

/// <summary>The follow-up to start (one of the ready ones), or null for none.</summary>
public sealed record FollowUpAnswer(string? Action);

/// <summary>A foe a body with a behavior sees.</summary>
/// <param name="Distance">Steps from the behaving body's cell.</param>
/// <param name="Foe">Whether the body that noticed it is hostile to it.</param>
/// <param name="Threat">Whether it is hostile to the body that noticed it.</param>
public sealed record BehaviorFoe(string Body, string Name, string Faction, int X, int Y, int Distance, bool Foe = true, bool Threat = true);

/// <summary>
/// <paramref name="Body"/>, running <paramref name="Behavior"/> in <paramref name="State"/>,
/// weighs its transition <paramref name="Transition"/> to <paramref name="To"/>: what it knows
/// as it thinks at <paramref name="NowMs"/>.
/// </summary>
/// <param name="SinceSeenMs">How long since it last saw a foe; -1 when it never has.</param>
/// <param name="Distance">Steps to its target, or to where it last saw one; -1 when it has none.</param>
public sealed record BehaviorMoment(string Area, string Body, string Behavior, string State, string To, int Transition, long NowMs, long StateMs, long SinceSeenMs, int Distance, string? Target, IReadOnlyList<BehaviorFoe> Foes, bool Heard = false, long SinceHeardMs = -1);

/// <summary>Whether the transition in <paramref name="At"/> holds; <paramref name="ByData"/> is its when.</summary>
public sealed record BehaviorGuardQuery(BehaviorMoment At, bool ByData);

public sealed record BehaviorGuardAnswer(bool Holds);

/// <summary>How strongly the transition in <paramref name="At"/> is preferred; <paramref name="ByData"/> is its score.</summary>
public sealed record BehaviorScoreQuery(BehaviorMoment At, decimal ByData);

public sealed record BehaviorScoreAnswer(decimal Score);

/// <summary>
/// <paramref name="Member"/> of <paramref name="Body"/> in <paramref name="Area"/> is down at
/// <paramref name="NowMs"/>: a party member, or one of <paramref name="Character"/>; struck by
/// <paramref name="ByActor"/> of body <paramref name="By"/> (both empty when no body struck).
/// </summary>
public sealed record MemberDownRaised(string Area, string Body, string Member, bool Party, string Definition, string By, string ByActor, long NowMs, double X = 0, double Y = 0, double Z = 0);

/// <summary>Member <paramref name="Member"/> of <paramref name="Body"/> took <paramref name="Damage"/> damage and survived at <paramref name="NowMs"/>.</summary>
public sealed record MemberDamagedRaised(string Area, string Body, string Member, bool Party, string Definition, string By, string ByActor, decimal Damage, long NowMs, double X = 0, double Y = 0, double Z = 0);

/// <summary>Body <paramref name="Body"/> of <paramref name="Faction"/> in <paramref name="Area"/> is defeated at <paramref name="NowMs"/>, with one character per member and its last cell/world position.</summary>
public sealed record BodyDefeatedRaised(
    string Area,
    string Body,
    string Faction,
    IReadOnlyList<string> Definitions,
    long NowMs,
    double X = 0,
    double Y = 0,
    double Z = 0,
    int CellX = 0,
    int CellY = 0);

/// <summary>Body <paramref name="Body"/> completed a step or was halted at <paramref name="NowMs"/>.</summary>
public sealed record BodyMovedRaised(string Area, string Body, bool Party, BoardPoint From, BoardPoint To, string Facing, bool Blocked, string? ContactBody, long NowMs);

/// <summary>Actor <paramref name="Actor"/>'s timed action finished or was interrupted at <paramref name="NowMs"/>.</summary>
public sealed record ActionCompletedRaised(string Area, string Body, string Actor, string Action, string Outcome, string? Cause, long NowMs);

/// <summary>A ranged/melee timed action, projectile, or blast struck world geometry at (<paramref name="X"/>, <paramref name="Y"/>, <paramref name="Z"/>).</summary>
public sealed record WorldHitRaised(
    string Area,
    string Body,
    string Actor,
    string Action,
    double X,
    double Y,
    double Z,
    int CellX,
    int CellY,
    string Reason,
    long NowMs);

/// <summary>Body <paramref name="Body"/> transitioned its <c>tactical_behavior</c> from <paramref name="From"/> to <paramref name="To"/> at <paramref name="NowMs"/>.</summary>
public sealed record BehaviorStateChangedRaised(
    string Area,
    string Body,
    string Behavior,
    string From,
    string To,
    string? Target,
    double X,
    double Y,
    double Z,
    long NowMs);

/// <summary>Body <paramref name="Body"/> reached its explicit <c>set_body_goal</c> destination at <paramref name="NowMs"/>.</summary>
public sealed record BodyGoalArrivedRaised(
    string Area,
    string Body,
    string Goal,
    string? PointSet,
    double X,
    double Y,
    double Z,
    long NowMs);
