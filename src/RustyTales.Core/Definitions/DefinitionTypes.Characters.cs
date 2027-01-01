using RustyTales.Core.Characters;
using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;

namespace RustyTales.Core.Definitions;

public static partial class DefinitionTypes
{
    public static DefinitionType Character { get; } = new(
        "character",
        "Anyone in the game: a party member, a shopkeeper, a wolf. Each block is something a character can have, and leaving a block out leaves it out. "
        + "An encounter, a tactics body, a summons or a script makes any number of new characters from one definition; a party, a join event or a roster takes the one it describes. "
        + "Values written as numbers are the same for everyone made from it; values written as expressions are worked out, and any dice rolled, when each one is made. "
        + "`tales character definition` writes a character file as a definition.",
        [
            .. CharacterDefinitions.FieldsOf(null).Select(field => field with { Required = field.Name == "name" }),
            new("unknown_name", new TextKind(), false, "Optional vague display name shown in combat until this character's group is identified (for example \"Small Humanoid\" or \"Unseen Entity\"). Characters with unknown_name start unidentified unless an encounter sets identified: true."),
            new("footprint", new ListKind(new IntegerKind(), 2), false, "Optional tactical combat footprint [width, height] in grid cells (each >= 1; defaults to [1, 1]). Multi-cell actors (such as 2x2 large monsters or 3x3 vehicles) occupy every cell of their footprint during placement, movement, doorway clearance, targeting, and AoE resolution."),
            new("modifiers", new ListKind(Shared.Modifier), false, "Modifiers this character has by nature, including damage_type resistances, immunities and vulnerabilities."),
            new("vitals", new ObjectKind([.. CharacterDefinitions.FieldsOf("vitals")]), false, "What it has to lose: tracks such as hit points, pools and conditions. Without it, it has no health and can't fight or join a party. Every track the ruleset doesn't compute a maximum for needs one here."),
            new("stats", new MapKind(new StatKind(false), new ExpressionKind(null, Roots.Self)), false, "Stat values, each of the stat's type, for example { \"might\": 12, \"ac\": \"6\", \"size\": \"'large'\" }. An attribute is the character's own from the start and can change in play; an expression is worked out once, in the order written. A derived value replaces the ruleset's own and is read as the character is now. An attribute left out has its default."),
            new("progression", new ObjectKind([.. CharacterDefinitions.FieldsOf("progression"), LevelPlan.Field]), false, "The classes and levels it has taken and how it got them. Without it, it has no level of its own; combat.acts_as lets it fight as if it did. With it, every attribute without a default must be in stats, and its choices must be ones it could have made."),
            new("belongings", new ObjectKind([.. CharacterDefinitions.FieldsOf("belongings")]), false, "What it wears and carries, and its money."),
            new("faction", new ObjectKind([.. CharacterDefinitions.FieldsOf("faction")]), false, "Whose side it is on wherever it goes, and how it feels about particular others, for example { \"id\": \"watch\", \"attitudes\": [ { \"toward\": \"party\", \"attitude\": \"neutral\", \"reason\": \"they freed her\" } ] }. Attitudes go one way. Without it, it has the faction of the tactics body it is in. An area's tactics.factions says how factions feel about each other."),
            new("spells", new ObjectKind([.. CharacterDefinitions.FieldsOf("spells")]), false, "The spells it has learned. For innate powers, see combat.spells."),
            new("position", Domains.Placing.Kind, false, "Where it lives. A campaign starts with this one character there, with the ID <module>.<id>, wherever the party is; without it, the character isn't there until something makes or places it. Give area, and at, entry or pos."),
            new("services", Domains.Services.Kind, false, "What it does for others: a conversation, a shop, a cure."),
            new("combat", new ObjectKind(
            [
                new("acts_as", new ObjectKind(
                [
                    new("class", new ReferenceKind("class"), false, "Class whose tables it uses, if the ruleset works that way; expressions see it as self.class."),
                    new("level", new IntegerKind(), false, "Level it acts at, if the ruleset uses levels; expressions see it as self.level."),
                ]), false, "The class and level it fights and saves as without having taken them, for example { \"class\": \"fighter\", \"level\": 2 }. Levels in progression take the place of this."),
                new("actions", new ListKind(Shared.Use), false, "Actions it takes in combat, in order of preference, for example { \"action\": \"melee_attack\", \"name\": \"bite\", \"damage\": \"1d3\" }. Its classes, features and items add theirs."),
                new("spells", new ListKind(new ObjectKind(
                [
                    new("spell", new ReferenceKind("spell"), true, "The spell; it needs an effect."),
                    new("per_day", new IntegerKind(), false, "Casts a day (an innate power), instead of paying the spell's cost from its tracks."),
                ])), false, "Spells it casts in combat before its actions, while it can: from its own tracks (give them in vitals.tracks, for example { \"spells_1\": \"2\" }), or a number of times a day, for example [ { \"spell\": \"bless\" }, { \"spell\": \"sleep\", \"per_day\": 1 } ]."),
                new("reactions", new ListKind(new ReferenceKind("reaction")), false, "Reactions it gives in combat."),
                new("behavior", new ReferenceKind("combat-behavior"), false, "The authored combat behavior used while it is under autonomous control; an explicit controller override wins."),
                new("control", new EnumKind(["manual", "automatic"]), false, "Its default combat controller in a party; a player's explicit choice wins and is saved with a live combat."),
                new("location_defense", new MapKind(new TextKind(), Shared.SelfNumber), false, "Optional per-hit-location armor/defense overrides keyed by location ID (for example { \"head\": \"4\", \"body\": \"6\" })."),
                new("partner", new ObjectKind(
                [
                    new("character", new ReferenceKind("character"), true, "The follow-on partner that may accompany this character as an additional group."),
                    new("count", Shared.PlainNumber, true, "How many partners appear when the roll succeeds, for example \"1d4\"."),
                    new("chance", new NumberKind(), true, "Probability from 0 to 1 that the partner group appears."),
                    new("row", new IntegerKind(), false, "The line (1 the leading line, at least 1) the partner group stands on in a fight on boards (see the combat's board_width)."),
                ]), false, "Optional probabilistic follow-on group rolled when this character appears in an encounter (chained up to 3 partner groups per entry)."),
                new("loot_table", new ReferenceKind("loot-table"), false, "Optional reusable weighted loot table rolled when this character is defeated in combat or as a tactical body's member (or deferred to a post-combat chest when the combat event sets defer_loot: true)."),
                new("xp", new IntegerKind(), false, "Experience for defeating it; without it, none."),
            ]), false, "How it fights, and what defeating it is worth."),
        ],
        """
        {
          "type": "character",
          "id": "skeleton",
          "name": "Skeleton",
          "vitals": { "tracks": { "hit_points": "1d8" } },
          "stats": { "ac": "7" },
          "combat": {
            "acts_as": { "class": "fighter", "level": 2 },
            "actions": [ { "action": "melee_attack", "name": "claw", "damage": "1d6" } ],
            "xp": 14
          }
        }
        """)
    {
        Blocks = ["vitals", "progression", "belongings", "faction", "spells", "position", "services", "services.offers", "combat", "combat.acts_as"],
    };
}
