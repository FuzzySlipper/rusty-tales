using RustyTales.Core.Characters;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;

namespace RustyTales.Core.Definitions;

public static partial class DefinitionTypes
{
    /// <summary>One stop of a party's route.</summary>
    internal static readonly ObjectKind RouteStopFieldKind = new(
    [
        new("area", new ReferenceKind("area"), true, "Area this route stop lies in."),
        new("at", new ListKind(new IntegerKind(), 2), true, "Its cell [x, y] in that area."),
        new("wait", new IntegerKind(), false, "Number of its turns the party waits at this stop before it goes on (whole number >= 1; defaults to 1). A turn is an hour unless the campaign sets roaming_turn_minutes."),
        new("when", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), false, "The party goes to this stop only while this is true."),
        new("arrive", new ReferenceKind("event"), false, "Event run when the party arrives here while the player is in the same area."),
        new("depart", new ReferenceKind("event"), false, "Event run when the party leaves here while the player is in the same area."),
    ]);

    /// <summary>Some characters who belong together (<see cref="CharacterParty"/>).</summary>
    public static DefinitionType Party { get; } = new(
        "party",
        "Characters who belong together, such as a wolf pack, a patrol or a merchant's crew. It is made when a campaign starts, or when a save is first played with a module that adds it, with the ID <module>.<id>. Its members are characters like any other: each keeps its own ID, wounds and belongings, can be hurt, talked to or recruited, and is in at most one party. The player's own party isn't written here; see the campaign's starting_party.",
        [
            new("name", new TextKind(), true, "What the party is called."),
            new("members", new ListKind(new ObjectKind(
            [
                new("character", new ReferenceKind("character"), true, "The character."),
                new("count", new IntegerKind(), false, "How many to make from the definition, each a new character with a numbered ID. Without it, the member is the one character the definition describes, with the ID <module>.<id>."),
            ])), true, "Its members in order. The first who can act leads it: they speak for it, and while it travels together it moves as their behavior says."),
            new("position", Domains.Placing.Kind, false, "Where it starts, with its area. Without it, at the first stop of its route; without that either, on no map."),
            new("together", new BooleanKind(), false, "Whether it travels as one, with one position for everyone (the default). If false, each member stands and moves by themselves."),
            new("fallen", new EnumKind(["carried", "left"]), false, "What happens to its dead: \"carried\" (the default) keeps them as members who can't act; \"left\" takes them out of the party, lying where they fell with their belongings."),
            new("formation", new ReferenceKind("formation"), false, "The formation its members stand in when they fight on boards, filled in their order."),
            new("items", new ListKind(new ReferenceKind("item")), false, "What it carries in common, in its stash."),
            new("money", new MapKind(new ReferenceKind("currency"), new NumberKind()), false, "Money it holds in common, by currency."),
            new("location", new TextKind(), false, "Where it is in the module's own idea of the world, such as a node of a travel graph. Scripts read and set it; no rule does."),
            new("target_location", new TextKind(), false, "Where it is going in the module's own idea of the world."),
            new("route", new ListKind(RouteStopFieldKind), false, "Stops in order, in one area or several, which it goes round as the calendar passes."),
            new("talk", new ReferenceKind("event"), false, "The event or scene that talking to it runs. Without it, its leader's services.talk."),
            new("on_contact", new BooleanKind(), false, "Whether it starts talking by itself when it is beside the player's party, or fighting when it is hostile and has nothing to say. Without it, as its leader's behavior says."),
            new("combat", new ReferenceKind("combat"), false, "The combat used when it fights the player's party away from the map. Without it, the ruleset's."),
            new("sprite", new ReferenceKind("asset", "figure"), false, "The figure it is drawn with while it travels together. Without it, its leader's."),
        ],
        """
        { "type": "party", "id": "wolf_pack", "name": "Wolf pack", "members": [ { "character": "wolf", "count": 3 } ], "position": { "area": "woods", "at": [4, 7] }, "fallen": "left" }
        """);
}
