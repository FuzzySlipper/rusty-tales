using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;

namespace RustyTales.Core.Definitions;

/// <summary>
/// The fixed vocabulary of campaign event kinds. An event definition's
/// <c>kind</c> picks one; its other fields are that kind's. Events chain by
/// naming the next event; any choice can be guarded by an expression.
/// </summary>
public static class EventTypes
{
    internal static readonly ExpressionKind Guard = new(ExprType.Boolean, Roots.Self | Roots.Campaign | Roots.Area);
    internal static readonly Field Next = new("next", new ReferenceKind("event"), false, "The event that follows; without it, the chain ends and the party can move again.");
    internal static readonly Field Picture = new("picture", new ReferenceKind("asset", "picture"), false, "A picture shown with the event, any visual media; it stays until the party moves or another event shows one.");
    internal static readonly Field Sound = new("sound", new ReferenceKind("asset", "sound"), false, "Audio played once as the event begins.");
    internal static readonly Field Music = new("music", new ReferenceKind("asset", "music"), false, "Audio that loops from this event on, until another event's music replaces it.");
    private static readonly Field Views = new("views", new ListKind(new ObjectKind(
    [
        new("mode", new TextKind(), true, "The opaque mode selected by a member's persisted perception result."),
        new("text", new TextKind(), true, "What a member in this mode sees or hears."),
        new("picture", new ReferenceKind("asset", "picture"), false, "The logical picture shown for this mode."),
    ])), false, "Presentation alternatives selected by the existing view <member> command; modes must be distinct.");

    public static DefinitionType Text { get; } = new(
        "text",
        "Shows text.",
        [
            new("text", new TextKind(), true, "What the party sees or hears when no member-specific view is selected."),
            new("message_id", new TextKind(), false, "Optional stable message identifier preserved on emitted TextFact and canonical traces."),
            new("page_wait", new BooleanKind(), false, "Optional page-wait pause flag preserved on emitted TextFact and canonical traces (default false)."),
            Next, Picture, Sound, Music, Views,
        ],
        """{ "type": "event", "id": "gate", "kind": "text", "text": "A rusted gate bars the way.", "picture": "crypt-art:gate", "sound": "crypt-art:creak", "next": "gate_choice", "views": [ { "mode": "truth", "text": "The gate is real." }, { "mode": "glamour", "text": "The gate is an archway." } ] }""");

    public static DefinitionType Perception { get; } = new(
        "perception",
        "Resolves one module-authored check for every active party member and persists its opaque success or failure mode for the named expedition scope. An authored reset starts a fresh resolution even when the scope is unchanged.",
        [
            new("scope", new TextKind(), true, "The expedition scope. Entering a different scope clears older member results."),
            new("check", new ReferenceKind("check"), true, "The authored check each member makes with the member as self."),
            new("modifier", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Campaign | Roots.Area), false, "An optional extra modifier evaluated separately for each member."),
            new("reset", new BooleanKind(), false, "If true, clears active and absent member results before this entry resolves, even when scope is unchanged."),
            new("success_mode", new TextKind(), true, "Opaque mode stored when the member's check succeeds."),
            new("failure_mode", new TextKind(), true, "Opaque mode stored when the member's check fails."),
            Next,
        ],
        """{ "type": "event", "id": "brugh_entry", "kind": "perception", "scope": "brugh-entry", "check": "int_save", "modifier": "-2", "reset": true, "success_mode": "truth", "failure_mode": "glamour", "next": "mirror_room" }""");

    public static DefinitionType Set { get; } = new(
        "set",
        "Sets a campaign variable.",
        [
            new("variable", new ReferenceKind("variable"), true, "The variable."),
            new("value", new ExpressionKind(null, Roots.Self | Roots.Campaign | Roots.Area), true, "Its new value, of the variable's type; may read self (the selected or leading party member), campaign.var or area.var."),
            Next,
        ],
        """{ "type": "event", "id": "forced", "kind": "set", "variable": "gate_open", "value": "true", "next": "through" }""");

    public static DefinitionType Branch { get; } = new(
        "branch",
        "Goes to the first event whose condition holds.",
        [
            new("branches", new ListKind(new ObjectKind(
            [
                new("when", Guard, true, "The condition."),
                new("next", new ReferenceKind("event"), true, "The event when it holds."),
            ])), true, "Conditions in order."),
            new("otherwise", new ReferenceKind("event"), false, "The event when none holds; without it, the chain ends."),
        ],
        """{ "type": "event", "id": "check_gate", "kind": "branch", "branches": [ { "when": "campaign.var.gate_open", "next": "through" } ], "otherwise": "gate" }""");

    public static DefinitionType Teleport { get; } = new(
        "teleport",
        "Moves the party to an entry point, in this area or another, or in an area a generator makes for this campaign. Arriving doesn't run the destination cell's event; only moving into a cell does.",
        [
            new("area", new ReferenceKind("area"), false, "The area. Give this or generator."),
            new("generator", new ReferenceKind("generator"), false, "A generator (`tales schema generator`) whose area for this campaign's seed and instance the party goes to. The first visit makes the area; later visits to the same instance return to it, and saves keep it."),
            new("instance", new ExpressionKind(null, Roots.Campaign | Roots.Area), false, "With generator: which of its areas, a whole number or text of lowercase letters, digits and underscores, such as \"campaign.var.depth\" (default \"main\"). The area's ID is the generator's emitted ID, an underscore and this key."),
            new("params", new MapKind(new TextKind(), new ExpressionKind(ExprType.Number, Roots.Campaign | Roots.Area)), false, "With generator: values for its params, evaluated when the instance is first made, such as { \"depth\": \"campaign.var.depth\" }."),
            new("entry", new TextKind(), true, "The entry point's name in that area (for a generator, a name in its emit.entries)."),
            Next,
        ],
        """{ "type": "event", "id": "stairs", "kind": "teleport", "area": "depths", "entry": "stairs_down" }""");

    public static DefinitionType Call { get; } = new(
        "call",
        "Invokes another event chain as a subroutine, pushing \"next\" (if given) onto the saved call stack so returning resumes the caller across waits and saves.",
        [
            new("event", new ReferenceKind("event"), true, "The subroutine event to call."),
            new("next", new ReferenceKind("event"), false, "The caller continuation event resumed when the subroutine finishes or runs a return event (omit for a tail call)."),
            Picture, Sound, Music,
        ],
        """{ "type": "event", "id": "visit_shrine", "kind": "call", "event": "shrine_blessing", "next": "after_shrine" }""");

    public static DefinitionType Return { get; } = new(
        "return",
        "Ends the current subroutine and resumes the top caller continuation on the saved call stack (or ends the chain if the stack is empty).",
        [Picture, Sound, Music],
        """{ "type": "event", "id": "shrine_done", "kind": "return" }""");

    public static DefinitionType PictureEvent { get; } = new(
        "picture",
        "Sets or clears the displayed event picture without emitting text or opening a wait; clearing restores the area/3D or view_2d scene.",
        [
            Picture,
            new("clear", new BooleanKind(), false, "If true, clears the current event picture and restores the area view (cannot be combined with \"picture\")."),
            Sound, Music, Next,
        ],
        """{ "type": "event", "id": "show_crest", "kind": "picture", "picture": "art:crest", "next": "set_visited" }""");

    public static DefinitionType SelectMember { get; } = new(
        "select_member",
        "Selects one active party member (interactive choose, first matching, random, highest-scoring, or explicit 1-based slot) into campaign.selected_member so downstream branch/set/menu/effect/check/combat events read self and \"member\": \"selected\".",
        [
            new("mode", new EnumKind(["choose", "first", "random", "best", "slot"]), false, "Selection strategy: \"choose\" (interactive menu, default unless member is given), \"first\" (first matching when), \"random\" (uniform random matching when), \"best\" (highest score expression), or \"slot\" (explicit 1-based member)."),
            new("member", new IntegerKind(), false, "Explicit 1-based party slot when mode is \"slot\" (or omitted)."),
            new("prompt", new TextKind(), false, "Prompt text shown when mode is \"choose\" (default \"Choose a party member:\")."),
            new("when", new ExpressionKind(ExprType.Boolean, Roots.Self | Roots.Campaign | Roots.Area), false, "Optional per-member eligibility filter evaluated with each candidate as self."),
            new("score", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Campaign | Roots.Area), false, "Numeric ranking expression used when mode is \"best\" (ties keep the earlier party slot)."),
            new("include_dead", new BooleanKind(), false, "Whether dead party members are eligible (default false)."),
            new("on_none", new ReferenceKind("event"), false, "Event chained when no party member satisfies the filter (without it, the chain ends)."),
            Next, Picture, Sound, Music,
        ],
        """{ "type": "event", "id": "pick_champion", "kind": "select_member", "mode": "choose", "prompt": "Who steps into the arena?", "next": "arena_duel" }""");

    public static DefinitionType ForEachMember { get; } = new(
        "for_each_member",
        "Iterates an event chain (body) once for each matching active party member in marching order, setting campaign.selected_member (and self) to each member in turn and persisting progress across waits and saves.",
        [
            new("body", new ReferenceKind("event"), true, "Event chain run once per matching member with that member selected."),
            new("when", new ExpressionKind(ExprType.Boolean, Roots.Self | Roots.Campaign | Roots.Area), false, "Optional per-member filter evaluated up front with each member as self."),
            new("include_dead", new BooleanKind(), false, "Whether dead party members are included (default false)."),
            new("restore_selected", new BooleanKind(), false, "Whether to restore the previous selected_member when the loop finishes (default true)."),
            Next, Picture, Sound, Music,
        ],
        """{ "type": "event", "id": "bless_all", "kind": "for_each_member", "when": "self.class == 'cleric'", "body": "grant_blessing", "next": "after_bless" }""");

    public static DefinitionType End { get; } = new(
        "end",
        "Ends the adventure.",
        [new("text", new TextKind(), true, "The closing text.")],
        """{ "type": "event", "id": "victory", "kind": "end", "text": "The crypt is quiet at last." }""");

    public static IReadOnlyList<DefinitionType> All { get; } = [Text, Perception, Set, Branch, Teleport, Call, Return, PictureEvent, SelectMember, ForEachMember, End];

    public static DefinitionType? Find(string name) => All.FirstOrDefault(kind => kind.Name == name);
}
