using RustyTales.Kernel.Definitions;
using RustyTales.Kernel.Expressions;

namespace RustyTales.Core.Definitions;

public static partial class DefinitionTypes
{
    public static DefinitionType Attribute { get; } = new(
        "attribute",
        "A rolled or assigned score every character has, such as strength. Expressions read it as self.<id>.",
        [
            new("name", new TextKind(), true, "Display name."),
            new("min", new IntegerKind(), true, "Lowest possible score."),
            new("max", new IntegerKind(), true, "Highest possible score."),
            new("default", new IntegerKind(), false, "Score used for creatures that have none, such as monsters. Without it, reading the attribute of such a creature is an error."),
        ],
        """
        { "type": "attribute", "id": "str", "name": "Strength", "min": 3, "max": 18, "default": 10 }
        """);

    public static DefinitionType Track { get; } = new(
        "track",
        "A pool that goes down and up in play: hit points, fatigue, magic points, a dying value. Expressions read it as self.<id> (current) and self.max_<id> (maximum).",
        [
            new("name", new TextKind(), true, "Display name, for example \"Hit points\"."),
            new("max", Shared.SelfNumber, false, "The maximum, for example \"self.ht\". Without it, each creature brings its own: characters from their class levels (with from_levels) and monsters from their tracks."),
            new("min", Shared.SelfNumber, false, "The lowest it can go; damage stops there. Without it, there is no floor."),
            new("restore_cap", Shared.SelfNumber, false, "The highest healing can take it; without it, the maximum."),
            new("start", Shared.SelfNumber, false, "The value a creature starts with; without it, the maximum."),
            new("start_on_combat", new ExpressionKind(ExprType.Boolean, Roots.Self | Roots.Condition), false, "When true, a zero current value is started at this track's maximum when a combat begins; useful for equipment pools whose maximum was zero before the equipment was added."),
            new("from_levels", new BooleanKind(), false, "If true, characters' class level \"hp\" gains make up this track's maximum. At most one track may have it."),
            new("absorbs", new ObjectKind(
            [
                new("track", new ReferenceKind("track"), true, "The primary track this armor/shield track protects (for example hit_points)."),
                new("ratio", Shared.SelfNumber, true, "Fraction of incoming damage (0 to 1) absorbed by this track, evaluated on the defender (for example \"0.33\" or \"self.armor_ratio\"). Absorbed damage is floor(damage * ratio) capped by this track's current value."),
                new("damage_types", new ListKind(new TextKind()), false, "Optional list of damage types absorbed by this track; omit to absorb all damage types."),
            ]), false, "Optional damage-absorption rule turning this track into an armor/shield pool that absorbs a fraction of incoming damage before it reaches another track."),
        ],
        """
        { "type": "track", "id": "hit_points", "name": "Hit points", "from_levels": true }
        """);

    public static DefinitionType Currency { get; } = new(
        "currency",
        "A named kind of money a ruleset uses. Balances are kept separately for each currency; a ruleset may declare none.",
        [
            new("name", new TextKind(), true, "Display name, for example \"Gold pieces\" or \"Credits\"."),
        ],
        """
        { "type": "currency", "id": "gold", "name": "Gold" }
        """);

    public static DefinitionType Derived { get; } = new(
        "derived",
        "A value computed from other stats, such as armour class or a to-hit bonus. Expressions read it as self.<id>; its type is inferred from the expression.",
        [
            new("name", new TextKind(), true, "Display name."),
            new("value", new ExpressionKind(null, Roots.Self), true, "How the value is computed. May read self only; derived values must not depend on each other in a loop."),
            new("show_on_sheet", new BooleanKind(), false, "Show this named derived value on the ordinary member sheet. Useful for equipment effects such as armour class; omitted values stay internal to the rules."),
        ],
        """
        { "type": "derived", "id": "thac0", "name": "To hit AC 0", "value": "table(thac0, self.class, self.level)", "show_on_sheet": true }
        """);

    public static DefinitionType Table { get; } = new(
        "table",
        "A lookup table, read in expressions with table(<id>, key, ...). Number keys may be ranges.",
        [
            new("name", new TextKind(), false, "Display name."),
            new("keys", new ListKind(new ObjectKind(
            [
                new("name", new TextKind(), true, "What the key is, for example \"level\"."),
                new("type", new EnumKind(["number", "text"]), true, "Key type."),
            ])), true, "The table's keys, in the order table() takes them."),
            new("value", new EnumKind(["number", "text", "boolean"]), true, "Type of the values."),
            new("rows", new TableRowsKind(), true, "Rows matching keys to values. Number keys in one column must not overlap for the same other keys."),
        ],
        """
        {
          "type": "table",
          "id": "str_to_hit",
          "keys": [ { "name": "strength", "type": "number" } ],
          "value": "number",
          "rows": [ [3, -3], ["4-5", -2], ["6-7", -1], ["8-16", 0], ["17+", 1] ]
        }
        """);

    public static DefinitionType Race { get; } = new(
        "race",
        "A playable race: ability adjustments and limits, the classes it may take, and ongoing modifiers.",
        [
            new("name", new TextKind(), true, "Display name."),
            new("ability_adjustments", new MapKind(new StatKind(true), new IntegerKind()), false, "Added to rolled attributes at character creation."),
            new("ability_limits", new MapKind(new StatKind(true), new ListKind(new IntegerKind(), 2)), false, "[min, max] each attribute must fall within after adjustment."),
            new("classes", new ListKind(new ReferenceKind("class")), false, "Classes characters of this race may take; without it, any class."),
            new("multiclasses", new ListKind(new ListKind(new ReferenceKind("class"))), false, "With experience \"split\": the combinations of classes a character of the race may start with together, for example [[\"fighter\", \"thief\"]]."),
            new("multiclass_equipment", new EnumKind(["any", "all"]), false, "For a character with several classes: whether an item one class allows may be equipped (\"any\", the default) or every class must allow it (\"all\")."),
            new("pools", new MapKind(new TextKind(), Shared.SelfNumber), false, "Optional starting named resource pools initialized at character creation (for example { \"fire\": \"4 + floor(self.int / 4)\" }), setting both current and max."),
            new("starting_maps", new MapKind(new TextKind(), new MapKind(new TextKind(), Shared.SelfNumber)), false, "Optional starting character-scoped keyed numeric maps initialized at character creation (for example { \"pending_picks\": { \"fire\": \"2\" } })."),
            Shared.Tags,
            new("modifiers", new ListKind(Shared.Modifier), false, "Modifiers every member of the race has."),
            Shared.Boosts,
        ],
        """
        {
          "type": "race",
          "id": "dwarf",
          "name": "Dwarf",
          "ability_adjustments": { "con": 1, "cha": -1 },
          "ability_limits": { "str": [8, 18], "con": [12, 19] },
          "classes": ["fighter", "thief"],
          "modifiers": [ { "check": "save_spell", "value": "floor(self.con / 3.5)" } ]
        }
        """);

    public static DefinitionType Class { get; } = new(
        "class",
        "A character class: requirements, hit points and experience per level, spell slots, actions, and modifiers that grow with the class's level. A character may hold levels in several classes when the advancement definition allows it.",
        [
            new("name", new TextKind(), true, "Display name."),
            new("requirements", new MapKind(new StatKind(true), new IntegerKind()), false, "Minimum attribute scores, checked when a character first takes the class."),
            new("prime_requisites", new ListKind(new StatKind(true)), false, "Attributes that matter most for the class."),
            new("levels", new ListKind(new ObjectKind(
            [
                new("xp", new IntegerKind(), false, "Experience needed for this level; the first level needs 0. Required when each class has its own experience (no advancement definition, or one with experience \"class\"); left out when the advancement definition sets experience by character level."),
                new("hp", Shared.ClassNumber, false, "Gained on reaching this level by the track with from_levels (usually hit points), for example \"1d10\" or \"3\". Rolled once and kept. Required when a track has from_levels; left out when none does."),
                new("hp_bonus", Shared.ClassNumber, false, "Added to this level's gain as the character is now, not as it was: recomputed whenever the stats it reads change, for example \"self.con_mod\" so a higher constitution raises every level's hit points. Without it, the whole gain is hp."),
                new("grants", new ListKind(new ObjectKind([Shared.GrantKind, Shared.GrantKinds, Shared.GrantCount])), false, "Features the character chooses on reaching this level of the class, for example a bonus feat."),
            ])), true, "One entry per level of the class, starting at level 1."),
            new("xp_formula", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Class), false, "Optional continuation expression evaluated when class.level exceeds levels.length to compute the cumulative experience needed for that level (e.g. \"100000 + (class.level - 10) * 50000\"). Applies when experience is \"class\" or \"split\"."),
            new("hp_formula", Shared.ClassNumber, false, "Optional continuation expression evaluated for the level-track hp gain when class.level exceeds levels.length. When omitted alongside xp_formula, repeats the last entry's hp."),
            new("hp_bonus_formula", Shared.ClassNumber, false, "Optional continuation expression evaluated for hp_bonus when class.level exceeds levels.length. When omitted, repeats the last entry's hp_bonus if any."),
            new("max_level", new IntegerKind(), false, "Optional maximum class level cap when xp_formula extends beyond levels.length."),
            new("spell_slots", new ListKind(new ListKind(new IntegerKind())), false, "Per level (same length as levels): spells per day for spell level 1, 2, ...; [] for none."),
            new("prepares_spells", new BooleanKind(), false, "If true, its spells are memorised each day: the character casts only the copies it prepared (as many as its tracks pay for), each copy once, until a rest that prepares spells; a spell that costs nothing (a cantrip) is always ready. Without it, the character casts any spell it knows while it can pay."),
            new("actions", new ListKind(Shared.Use), false, "Actions characters of the class can take in combat, in order of preference."),
            new("reactions", new ListKind(new ReferenceKind("reaction")), false, "Reactions it gives in combat."),
            new("starting", new MapKind(new ReferenceKind("currency"), Shared.SelfNumber), false, "Starting balances for a new character of this class, by currency. A class an extension adds brings its own this way when the creation does not name it."),
            new("equipment", new ExpressionKind(ExprType.Boolean, Roots.Self | Roots.Item), false, "Which items members of the class may equip, reading item.id, item.kind, item.weight, item.cost, item.tag.<tag> and item.state.<key> (the copy being equipped), for example \"item.kind != 'armour' or item.id == 'leather_armour'\". Without it, any item."),
            new("identify", new ReferenceKind("check"), false, "Optional check members of this class may roll outside combat (via `identify <member> [place]`) to identify an unidentified item."),
            new("starting_skills", new ListKind(new TextKind()), false, "Optional ranked skill IDs learned at level 1 (Normal tier) on character creation."),
            new("skill_caps", new MapKind(new TextKind(), new ObjectKind(
            [
                new("max_tier", new ScalarKind(), true, "Highest mastery tier this class can learn for this skill (tier ID like \"expert\"/\"master\"/\"grandmaster\"/\"none\" or numeric rank 0..4)."),
                new("max_level", new IntegerKind(), false, "Optional maximum skill level ceiling for this class."),
            ])), false, "Optional ranked-skill ceilings for this class, keyed by local skill ID."),
            new("promotions", new ListKind(new ObjectKind(
            [
                new("to", new ReferenceKind("class"), true, "Promoted class definition."),
                new("stage", new IntegerKind(), false, "Optional promotion tier/stage number (e.g. 1 for first promotion, 2 for second branching promotion)."),
                new("when", new ExpressionKind(ExprType.Boolean, Roots.Self | Roots.Campaign | Roots.Area), false, "Optional quest/flag/stat prerequisite guard."),
                new("cost", new NumberKind(), false, "Optional currency fee."),
                new("currency", new ReferenceKind("currency"), false, "Currency charged when cost > 0."),
                new("exclusive_group", new TextKind(), false, "Optional exclusive branch group name; promoting into one branch locks out sibling branches in the same group permanently."),
                new("text", new TextKind(), false, "Optional narration emitted when promoted."),
            ])), false, "Optional branching class promotion ladder targets reachable from this class."),
            new("pools", new MapKind(new TextKind(), Shared.SelfNumber), false, "Optional starting named resource pools initialized at character creation (for example { \"fire\": \"4 + floor(self.int / 4)\" }), setting both current and max."),
            new("starting_maps", new MapKind(new TextKind(), new MapKind(new TextKind(), Shared.SelfNumber)), false, "Optional starting character-scoped keyed numeric maps initialized at character creation (for example { \"pending_picks\": { \"fire\": \"2\" } })."),
            Shared.Tags,
            new("modifiers", new ListKind(Shared.ClassModifier), false, "Modifiers a creature with levels in the class has. They may read class.level, its level in this class, so per-class progressions add up across classes: { \"stat\": \"base_attack\", \"value\": \"floor(class.level * 3 / 4)\" }."),
            Shared.Boosts,
        ],
        """
        {
          "type": "class",
          "id": "fighter",
          "name": "Fighter",
          "requirements": { "str": 9, "con": 7 },
          "prime_requisites": ["str"],
          "levels": [ { "xp": 0, "hp": "1d10" }, { "xp": 1900, "hp": "1d10" } ],
          "modifiers": [ { "stat": "base_attack", "value": "class.level" } ]
        }
        """);

    public static DefinitionType Npc { get; } = new(
        "npc",
        "A predefined character, using character data without format or modules (the loader supplies those). Export with tales character npc; join and dismiss events use its qualified identity.",
        [
            new("character", new ObjectKind(Characters.CharacterFile.DataFields), true, "Complete character data, checked by the character reader. References must name this module or its requires. No rolling or creation happens when the NPC joins."),
            new("behavior", new ReferenceKind("combat-behavior"), false, "The authored combat behavior used when this NPC is under autonomous control; an explicit controller override wins."),
            new("control", new EnumKind(["manual", "automatic"]), false, "The NPC's default combat controller when it joins a party; a player's explicit controller choice wins and is saved with a live combat."),
            Shared.Tags,
        ],
        """{ "type": "npc", "id": "guide", "behavior": "protective", "control": "automatic", "character": { "name": "Guide", "race": "rules:folk", "creation": "rules:standard", "levels": [{ "class": "rules:scout", "gain": 4 }], "experience": 0, "attributes": { "agility": 10 }, "tracks": { "health": { "current": 4, "max": 4 } }, "balances": { "gold": 0 }, "equipment": [], "conditions": ["rules:burning"], "condition_expiry_ms": { "rules:burning": 5000 }, "condition_next_emit_ms": { "rules:burning": 2000 } } }""");

    public static DefinitionType Advancement { get; } = new(
        "advancement",
        "How characters advance. The default kind is experience, which uses class or character levels; milestone and improvement kinds provide ruleset-owned advancement without experience levels. A module set has at most one.",
        [
            new("name", new TextKind(), true, "Display name."),
            new("kind", new EnumKind(["experience", "milestone", "improvement"]), false, "The advancement procedure. Without it, an advancement with experience uses the experience procedure."),
            new("experience", new EnumKind(["class", "character", "split"]), false, "For kind experience: \"class\": each class's levels[].xp, one class per character; \"character\": the levels below, by total level, with a class chosen for each level; \"split\": experience is divided between starting classes."),
            new("class_change", new ExpressionKind(ExprType.Boolean, Roots.Self | Roots.Class), false, "With experience \"split\": whether a character may leave its classes for a new one (dual-classing), read with class.id as the new class, for example \"self.race == 'human' and self.classes == 1\". The classes left stop advancing and their modifiers and actions wait until the new class's level is higher; self.former_level is the highest of them. Without it, no class change."),
            new("levels", new ListKind(new IntegerKind()), false, "With experience \"character\": the experience needed for each character level, starting with 0 for level 1."),
            new("xp_formula", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Class), false, "With experience \"character\": optional continuation expression evaluated when class.level (the target total level) exceeds levels.length."),
            new("max_level", new IntegerKind(), false, "Optional maximum total character level cap when xp_formula extends beyond levels.length."),
            new("defer_level_up", new BooleanKind(), false, "If true, earned experience accumulates without auto-levelling on battle/XP awards and without requiring paid training; characters advance all due levels when `level <member>`, `level all`, or script op `advance_levels` runs."),
            new("training", new ObjectKind(
            [
                new("cost", Shared.SelfNumber, true, "Amount for one level in the named currency, evaluated before levelling; self.level is the current total level. Must be nonnegative and must not roll dice."),
                new("currency", new ReferenceKind("currency"), true, "Currency paid for one level."),
                new("days", Shared.SelfNumber, true, "Days spent training, evaluated before levelling; may roll dice and must be nonnegative."),
            ]), false, "When present, earned experience waits for paid training at a training event. Each payment gains one level."),
            new("reclass", new ObjectKind(
            [
                new("when", new ExpressionKind(ExprType.Boolean, Roots.Self | Roots.Class), false, "Optional guard evaluated before changing class, with class.id as the target class."),
                new("free", new BooleanKind(), false, "If true, characters may change class outside a training event via `change_class <member> <class>` with no trainer required."),
                new("keep_hp", new BooleanKind(), false, "If true (the default), the character retains its current level-track maximum after resetting to level 1 in the new class."),
                new("keep_spells", new BooleanKind(), false, "If true (the default), the character retains its previously learned spells after changing class."),
                new("unequip_all_non_cursed", new BooleanKind(), false, "If true, changing class unequips every non-cursed equipped item into the pack while leaving cursed items equipped (instead of unequipping only items the new class cannot wear; default false)."),
                new("age_years", Shared.SelfNumber, false, "Optional age increase in years applied on class change (for example \"1d4 + 3\")."),
                new("cost", Shared.SelfNumber, false, "Optional currency cost for changing class; requires currency."),
                new("currency", new ReferenceKind("currency"), false, "Currency charged for changing class; required with cost."),
            ]), false, "When present, characters meeting a class's requirements may switch into that class at level 1 at a training event (reclass <member> <class>) or freely when free is true (change_class <member> <class>)."),
            new("experience_to", new EnumKind(["survivors", "party", "each"]), false, "Who gets the experience a fight or an experience event awards in play: an even share (rounding down) to the characters still standing (\"survivors\", the default, also without an advancement definition) or to the whole party, or the whole amount to each member (\"each\")."),
            new("grants", new ListKind(new ObjectKind(
            [
                Shared.GrantKind,
                Shared.GrantKinds,
                Shared.GrantCount,
                new("when", new ExpressionKind(ExprType.Boolean, Roots.Self), true, "At which character levels, read as the character is with the new level, for example \"self.level == 1 or self.level % 3 == 0\"."),
            ])), false, "Features characters choose as their total level rises, whatever the class: feats, ability increases."),
            new("level_boosts", new ListKind(new ObjectKind(
            [
                new("count", new IntegerKind(), true, "How many boosts, each to a different attribute."),
                new("when", new ExpressionKind(ExprType.Boolean, Roots.Self), true, "At which character levels, for example \"self.level % 5 == 0\"."),
                new("amounts", new ReferenceKind("table"), true, "A table from an attribute's score to how much a boost raises it, for example [\"1-17\", 2], [\"18+\", 1]."),
            ])), false, "Boosts characters choose as their total level rises (PF2e-style), raising attribute scores for good."),
            new("milestones", new ObjectKind(
            [
                new("skill_raise", new ObjectKind([
                    new("count", new IntegerKind(), true, "How many skills a milestone may raise."),
                    new("amount", new IntegerKind(), true, "The amount each selected skill rises."),
                ]), false, "A milestone's selected skill raises."),
                new("skill_swap", new ObjectKind([
                    new("count", new IntegerKind(), true, "How many skill levels may move from one skill to another."),
                ]), false, "A milestone's selected skill swaps."),
                new("feature", new ObjectKind([
                    new("kind", new TextKind(), true, "The feature kind granted by the milestone."),
                    new("count", new IntegerKind(), true, "How many features of that kind may be chosen."),
                ]), false, "New stunt or other feature choices."),
            ]), false, "Rules for a milestone grant. Choices are supplied by a campaign event or the character CLI."),
            new("improvement", new ObjectKind([
                new("immediate", new BooleanKind(), false, "If true, practicing a skill immediately runs its improvement check instead of deferring to an `improve` command or event (Quest for Glory practice-by-doing). Defaults to false."),
                new("on_failure", new BooleanKind(), false, "If true, failed skill checks also practice the skill and trigger improvement marks or immediate checks. Defaults to false."),
                new("checks", new ListKind(new ObjectKind([
                    new("skill", new StatKind(false), true, "The practiced skill this check improves."),
                    new("when", new ExpressionKind(ExprType.Boolean, Roots.Self), true, "The improvement check, evaluated after a skill use."),
                    new("amount", new ExpressionKind(ExprType.Number, Roots.Self), true, "The amount added when the check succeeds."),
                    new("max", new ExpressionKind(ExprType.Number, Roots.Self), false, "Optional maximum total stat value for this skill (for example \"100\"); gains are clamped to this ceiling."),
                ])), true, "The improvement check for each improvable skill."),
            ]), false, "Rules for improving skills through use."),
            new("skills", new ObjectKind(
            [
                new("points_per_level", Shared.SelfNumber, false, "Ranked skill points granted to a character on each level-up (for example \"5\" or \"4 + floor(self.level / 10)\")."),
                new("raise_cost", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Skill), false, "Default point cost expression to raise a ranked skill by 1 level (default \"skill.level + 1\")."),
                new("tiers", new ListKind(new ObjectKind(
                [
                    new("id", new TextKind(), true, "Tier identifier (e.g. \"normal\", \"expert\", \"master\", \"grandmaster\")."),
                    new("name", new TextKind(), true, "Display name."),
                    new("rank", new IntegerKind(), true, "Numeric rank (>= 1)."),
                    new("min_level", new IntegerKind(), true, "Minimum skill level required to promote into this tier."),
                ])), false, "Default mastery tier ladder inherited by skill definitions."),
            ]), false, "Ruleset configuration for ranked/tiered skills: per-level point pool, raise cost formula, and default mastery tier ladder."),
        ],
        """
        {
          "type": "advancement",
          "id": "standard",
          "name": "Character levels",
          "experience": "character",
          "levels": [0, 1000, 3000, 6000, 10000],
          "grants": [ { "kind": "feat", "when": "self.level == 1 or self.level % 3 == 0" } ],
          "training": { "cost": "self.level * 20", "currency": "gold", "days": "2" }
        }
        """);

    public static DefinitionType Feature { get; } = new(
        "feature",
        "Something a character chooses: a background, heritage, feat, class feature or ability increase. Character creation, the advancement and class levels grant choices of a kind; a feature brings modifiers and actions.",
        [
            new("name", new TextKind(), true, "Display name."),
            new("kind", new TextKind(), true, "What sort of feature it is, in the ruleset's own words; grants choose by kind, for example \"feat\"."),
            new("description", new TextKind(), false, "What the feature means in play."),
            new("requirements", new ExpressionKind(ExprType.Boolean, Roots.Self), false, "What the character must be to choose it, read with the level that grants it, for example \"self.might >= 13\" or \"self.race == 'dwarf'\"."),
            new("repeatable", new BooleanKind(), false, "If true, a character may choose it more than once, and its modifiers add each time (ability increases)."),
            new("skills", new ListKind(new StatKind(false)), false, "Skills to which a staged character-creation profession may spend its profession points. Omit when the feature is not a profession or imposes no limit."),
            Shared.Tags,
            new("modifiers", new ListKind(Shared.Modifier), false, "Modifiers a character with the feature has."),
            new("actions", new ListKind(Shared.Use), false, "Actions the feature lets a character take in combat, after its classes' actions."),
            new("reactions", new ListKind(new ReferenceKind("reaction")), false, "Reactions it gives in combat."),
            Shared.Boosts,
        ],
        """
        {
          "type": "feature",
          "id": "iron_will",
          "name": "Iron will",
          "kind": "feat",
          "requirements": "self.level >= 1",
          "modifiers": [ { "check": "save_will", "value": "2" } ]
        }
        """);

    public static DefinitionType Check { get; } = new(
        "check",
        "A roll compared with a target number, such as an attack, a saving throw or a skill roll, giving an outcome tier. Roll high or roll under; tiers express criticals, degrees of success and specials.",
        [
            new("name", new TextKind(), true, "Display name."),
            new("roll", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Target | Roots.Combat | Roots.Hit), true, "The dice, for example \"1d20\", \"1d100\", \"3d6\" or \"roll_count(self.pool, 10, 8)\". Tiers read it as check.roll."),
            new("bonus", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Target | Roots.Combat | Roots.Hit), false, "Added to the roll, for example \"self.str_to_hit\". Modifiers for the check add too."),
            new("skill", new StatKind(false), false, "The skill this check uses. A successful use marks it for a ruleset's improvement procedure."),
            new("target", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Target | Roots.Combat | Roots.Hit), true, "The number the total is compared with (may read hit.location and hit.defense in post-hit location checks)."),
            new("succeeds", new EnumKind(["at-least", "at-most"]), true, "Whether the total must be at least the target (roll high) or at most it (roll under)."),
            new("tiers", new ListKind(new ObjectKind(
            [
                new("name", new TextKind(), true, "Tier name that actions branch on, for example \"critical\"."),
                new("when", new ExpressionKind(ExprType.Boolean, Roots.Self | Roots.Target | Roots.Check | Roots.Hit), true, "When this tier applies; may read check.roll, check.total, check.target, check.margin and hit.location/hit.defense."),
            ])), false, "Outcome tiers in order; the first that applies wins, otherwise the outcome is \"success\" or \"failure\"."),
            new("post_roll", new ListKind(new ObjectKind(
            [
                new("name", new TextKind(), false, "Display name in the combat transcript; without one, the effect is named +2 or reroll."),
                new("track", new ReferenceKind("track"), true, "The resource track to spend after seeing this check's roll."),
                new("cost", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Target | Roots.Check | Roots.Combat), true, "How much of the resource it spends."),
                new("bonus", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Target | Roots.Check | Roots.Combat), false, "The bonus added to the roll after it was made."),
                new("reroll", new BooleanKind(), false, "If true, roll the check's dice again and use the new result."),
                new("score", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Target | Roots.Check | Roots.Combat), true, "The deterministic policy score after the roll; the highest positive affordable option is taken, otherwise none."),
            ])), false, "Affordable options a check may take after its roll. Each spends its track and either adds a bonus or rerolls; score is read with check.roll, check.total, check.target and check.margin."),
        ],
        """
        {
          "type": "check",
          "id": "save_spell",
          "name": "Saving throw against spells",
          "roll": "1d20",
          "target": "table(saving_throws, self.class, self.level, 'spell')",
          "succeeds": "at-least",
          "tiers": [ { "name": "critical", "when": "check.roll == 20" } ]
        }
        """);

    public static DefinitionType Condition { get; } = new(
        "condition",
        "A state a creature can be in, such as blessed, with the modifiers it brings.",
        [
            new("name", new TextKind(), true, "Display name."),
            new("description", new TextKind(), false, "What the condition means in play."),
            new("slot", new TextKind(), false, "Optional exclusive slot name (for example \"thermal\"). Applying a condition in a slot replaces any other active condition occupying the same slot on that holder."),
            new("values", new MapKind(new TextKind(), new NumberKind()), false, "Numbers the condition is applied with, and their defaults, read in its own fields as condition.<name>: { \"amount\": 5 } for \"ongoing 5\". apply_condition may give others."),
            Shared.Tags,
            new("modifiers", new ListKind(new ModifierKind(Roots.Self | Roots.Condition)), false, "Stat, check, track and damage_type modifiers while the condition lasts."),
            new("prevents_actions", new BooleanKind(), false, "If true, a creature with the condition takes no actions."),
            new("each_turn", new ListKind(new OperationKind(Roots.Self | Roots.Condition | Roots.Combat)), false, "Operations at the start of each of the creature's turns, for example ongoing damage (\"to\" must be self)."),
            new("end_of_turn", new ListKind(new OperationKind(Roots.Self | Roots.Condition | Roots.Combat)), false, "Operations at the end of each of the creature's turns, for example a save that ends the condition."),
            new("each_step", new ListKind(new OperationKind(Roots.Self | Roots.Campaign | Roots.Area, ["damage", "heal", "apply_condition", "remove_condition", "identify", "uncurse"])), false, "Operations run on the character on each exploration step while this durable condition lasts (for example poison HP drain); damage and heal need an explicit track."),
            new("each_action_turn", new ListKind(new OperationKind(Roots.Self | Roots.Campaign | Roots.Area, ["damage", "heal", "apply_condition", "remove_condition", "identify", "uncurse"])), false, "Operations run on the character on each exploration action turn (move, pass, use, interact, or mutating command) while this durable condition lasts; damage and heal need an explicit track."),
            new("on_apply", new ListKind(new OperationKind(Roots.Self | Roots.Condition | Roots.Combat)), false, "Operations when the condition is applied, on its holder (\"to\" must be self), reading the values it was applied with."),
            new("rounds_end", new EnumKind(["turn_end", "turn_start"]), false, "When its rounds count down: at the end of each of the holder's turns (\"turn_end\", the default; 1 round covers the holder's next turn) or at the start (\"turn_start\"; 1 round lasts until the holder's next turn begins, as a raised shield or a dodge does)."),
            new("clear_on_rest", new BooleanKind(), false, "If true, this condition is automatically cleared from party members whenever they complete a rest event (for example temporary fountain, well, or shrine stat buffs)."),
            new("instant", new BooleanKind(), false, "If true, applying it only runs its on_apply operations: the creature never has it, and no one sees it come and go. A shared procedure such as absorbing a hit, applied with values like { \"shifts\": \"check.margin\" }."),
            new("light_radius", new NumberKind(), false, "Optional illumination radius in grid cells owned by this condition while active (one source of truth for condition-owned flame/glow; skips separate burn-down timers)."),
            new("map_glyph", new TextKind(), false, "Optional single-character glyph overlaid on terrainMap cells where this condition is active (defaults to an auto-assigned collision-free glyph)."),
            new("map_priority", new IntegerKind(), false, "Optional priority when multiple conditions occupy the same terrainMap cell (higher wins; defaults to 0)."),
            new("every_ms", new NumberKind(), false, "Optional periodic emission interval in campaign GameMs (for fast real-time systemic ticks such as fire spread). Mutually exclusive with every_seconds and every_minutes."),
            new("every_seconds", new NumberKind(), false, "Optional periodic emission interval in game seconds (mutually exclusive with every_ms and every_minutes)."),
            new("every_minutes", new NumberKind(), false, "Optional periodic emission interval in game minutes (mutually exclusive with every_ms and every_seconds)."),
            new("after_ms", new NumberKind(), false, "Optional default clock expiry duration in GameMs when applied without an explicit expiry."),
            new("after_seconds", new NumberKind(), false, "Optional default clock expiry duration in game seconds when applied without an explicit expiry."),
            new("after_minutes", new NumberKind(), false, "Optional default clock expiry duration in game minutes when applied without an explicit expiry."),
            new("after_value", new TextKind(), false, "Optional numeric condition value key (for example \"fuel_minutes\") supplying this condition's default clock expiry duration."),
            new("after_value_unit", new EnumKind(["ms", "seconds", "minutes"]), false, "Unit for after_value (defaults to \"minutes\")."),
            new("emit", new ListKind(new ObjectKind(
            [
                new("stimulus", new ReferenceKind("stimulus"), true, "Declared stimulus ID emitted on each periodic tick."),
                new("amount", new NumberKind(), true, "Positive stimulus magnitude delivered to each resolved target."),
                new("to", new EnumKind(["contents", "container", "holder", "cell", "adjacent", "touching"]), true, "Target scope resolved over the EntityPlace containment graph (self is excluded and targets are deduplicated)."),
                new("radius", new NumberKind(), false, "Optional world-unit radius for continuous-area adjacent emissions."),
                new("respect", new EnumKind(["passability", "open_edges", "line_of_sight"]), false, "Optional spatial barrier rule for `adjacent` emissions: \"passability\" (stops at walls, closed doors, and impassable tiles), \"open_edges\" (stops at closed doors/walls on cell edges), or \"line_of_sight\" (stops at opaque tiles/walls/closed doors)."),
                new("when", new ExpressionKind(ExprType.Boolean, Roots.Campaign | Roots.Area), false, "Optional boolean guard evaluated against campaign/area variables before this emission fires."),
            ])), false, "Periodic stimulus emissions delivered on the campaign clock (never inline during a delivery)."),
            new("ends", new ListKind(new ObjectKind(
            [
                new("on", new ReferenceKind("stimulus"), true, "Declared stimulus ID that ends or transitions this condition."),
                new("at_least", new NumberKind(), true, "Minimum effective post-modifier stimulus amount required (highest met at_least wins; duplicate at_least for the same stimulus fails validation)."),
                new("becomes", new ReferenceKind("condition"), false, "Optional replacement condition applied when this transition fires."),
                new("transform_to", new TextKind(), false, "Optional item or object ID to transform the holder into when this transition fires."),
                new("text", new TextKind(), false, "Optional narration emitted when this transition fires."),
            ])), false, "Stimulus-driven end or replacement transitions while this condition occupies its holder."),
            new("on_expire", new ObjectKind(
            [
                new("becomes", new ReferenceKind("condition"), false, "Optional replacement condition applied when this condition's clock timer expires (for example burning -> charred)."),
                new("transform_to", new TextKind(), false, "Optional item or object ID to transform the holder into when this condition expires."),
                new("text", new TextKind(), false, "Optional narration emitted when this condition expires."),
            ]), false, "Optional transition run when this condition's clock expiry fires."),
        ],
        """
        {
          "type": "condition",
          "id": "blessed",
          "name": "Blessed",
          "modifiers": [ { "check": "attack", "value": "1" } ]
        }
        """);

    public static DefinitionType ItemState { get; } = new(
        "item_state",
        "A value each copy of an item keeps for itself, such as loaded, bayonet_fixed, durability or fuel: declared with a type and a value, carried by the items whose \"state\" lists it, read as item.state.<id> and changed with set_item_state. Every copy also may carry the built-in identified (with unknown_name), cursed (with cursed) and charges (with charges).",
        [
            new("value_type", new EnumKind(["number", "boolean", "text"]), true, "Its type."),
            new("initial", new ExpressionKind(null, Roots.None), true, "Its value for an item that doesn't list it in its \"state\", of its type and without dice, for example \"false\" or \"0\"; item.state.<id> reads it for such an item."),
            new("description", new TextKind(), false, "What it records."),
        ],
        """
        { "type": "item_state", "id": "loaded", "value_type": "boolean", "initial": "false", "description": "Whether the weapon has a round in it." }
        """);

    public static DefinitionType Item { get; } = new(
        "item",
        "An item type: weapons, armour and gear. Modifiers apply while equipped; an optional use describes an out-of-combat consumable and combat_use describes a combat-usable scroll, potion, wand or staff.",
        [
            new("name", new TextKind(), true, "Display name."),
            new("display_name", new ExpressionKind(ExprType.Text, Roots.Item), false, "Optional text expression formatting an identified copy's display name from item.state.* and item.name (for example \"(item.state.prefix != '' ? item.state.prefix + ' ' : '') + item.name\")."),
            new("unknown_name", new TextKind(), false, "Optional display name shown while a copy of this item is unidentified, for example \"?Sword\" or \"?Staff\"."),
            new("kind", new TextKind(), true, "What sort of item it is, in the ruleset's own words, for example \"weapon\" or \"armour\". Uses with from_item match it."),
            new("cost", new NumberKind(), true, "Price, at least 0, in the currency named by \"currency\". Shops charge this and buy back at the economy's sell_fraction of it."),
            new("currency", new ReferenceKind("currency"), true, "The currency in which this item's cost is paid."),
            new("weight", new NumberKind(), true, "Weight, in the ruleset's unit."),
            new("size", new ListKind(new IntegerKind(), Count: 2), false, "Optional 2D inventory pack grid footprint [width, height] in cells (default [1, 1]; e.g. [1, 2] dagger/boots, [2, 2] helm/shield, [2, 3] sword/armor)."),
            new("container", new ObjectKind(
            [
                new("spaces", new IntegerKind(), true, "How many item slots this container holds (positive whole number)."),
                new("max_weight", new NumberKind(), false, "Optional maximum total weight of items stored inside this container (>= 0; omit for no weight limit)."),
                new("weight_multiplier", new NumberKind(), false, "Optional multiplier applied to the weight of items inside this container when computing carried weight (default 1.0; 0 for weightless bags)."),
                new("sealed", new BooleanKind(), false, "If true, blocks systemic stimulus transmission across this container boundary unless overridden by transmits or the systemic.transmit hook (default false: open containers transmit)."),
                new("transmits", new ListKind(new ReferenceKind("stimulus")), false, "Optional allowlist of stimuli permitted to cross this container boundary (overrides sealed for listed stimuli unless also in blocks_stimuli)."),
                new("blocks_stimuli", new ListKind(new ReferenceKind("stimulus")), false, "Optional denylist of stimuli blocked from crossing this container boundary."),
                new("exposed_contents", new BooleanKind(), false, "If true, external stimuli delivered directly to this container also propagate to its contents (subject to sealed/transmits/blocks_stimuli and systemic.transmit; default false)."),
            ]), false, "Marks this item as a container (pouch, sack, backpack, chest) that can hold other items, including nested containers."),
            new("cursed", new BooleanKind(), false, "If true, copies start cursed: once equipped they cannot be unequipped, moved off a worn slot, sold or discarded until uncursed."),
            new("spellbook", new BooleanKind(), false, "If true, marks this item as a physical spellbook: whoever carries it (or the party when held in shared inventory) can cast any spell stored in it, and dropping or transferring it moves those spells with the item."),
            new("spells", new ListKind(new ReferenceKind("spell")), false, "With spellbook: true, initial spells inscribed in a new copy of this spellbook item. Additional spells can be inscribed onto a carried copy at runtime via the inscribe_spell operation."),
            new("charges", new IntegerKind(), false, "Optional positive number of uses before the copy is consumed or decays into decay_to."),
            new("max_charges", new IntegerKind(), false, "Optional maximum charge capacity when recharging this item (defaults to charges)."),
            new("rechargeable", new BooleanKind(), false, "If true, marks this item as rechargeable via recharge / recharge_item services."),
            new("stackable", new BooleanKind(), false, "If true, copies carry a built-in numeric count state supporting deterministic merge/split and count-scaled weight."),
            new("max_stack", new IntegerKind(), false, "Optional maximum stack count per copy (>= 1; values > 1 imply stackable)."),
            new("initial_count", new IntegerKind(), false, "Optional initial stack count for newly created copies (default 1; values > 1 imply stackable)."),
            new("level", new IntegerKind(), false, "Optional per-copy numeric level state (carrying ruleset-defined power/tier/ammo semantics, persisted across saves and readable as item.level / item.state.level)."),
            new("device_spell", new ObjectKind(
            [
                new("spell", new ReferenceKind("spell"), true, "Spell cast through the shared spell pipeline when this device is used."),
                new("power", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Item), false, "Default cast power expression when using this device (defaults to 1)."),
                new("min_power", new IntegerKind(), false, "Minimum selectable power when casting from this device (defaults to 1)."),
                new("max_power", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Item), false, "Optional maximum selectable power when casting from this device."),
                new("charges_per_cast", new IntegerKind(), false, "Charges consumed per device cast (defaults to 1 when the item carries charges)."),
                new("contexts", new ListKind(new TextKind()), false, "Optional allowed contexts for this device (for example [\"field\", \"combat\", \"character\", \"npc\"])."),
                new("ignore_known", new BooleanKind(), false, "If true (default), the user does not need to know the spell to cast it from this device."),
                new("ignore_costs", new BooleanKind(), false, "If true (default), casting from this device does not spend the user's tracks/pools/reagents."),
            ]), false, "Optional device spellcasting configuration routing item use through the shared variable-power spell casting pipeline."),
            new("decay_chance", new NumberKind(), false, "Optional probability from 0 to 1 rolled on each use; when it triggers, the copy is consumed or replaced by decay_to."),
            new("state", new MapKind(new ReferenceKind("item_state"), new ExpressionKind(null, Roots.None)), false, "The declared item_state each copy carries, with its value for a new copy (of the state's type, without dice), for example { \"loaded\": \"true\", \"fuel\": \"600\" }. A copy whose state all holds these values is written as its bare ID."),
            new("decay_to", new ReferenceKind("item"), false, "Optional item that replaces this copy when its charges reach 0 or decay_chance triggers, for example a Staff of Montino decaying into a Staff or Broken Item."),
            new("parameters", new MapKind(new TextKind(), Shared.ItemCombatNumber), false, "Values the item gives actions used with it (uses with from_item), for example { \"damage\": \"1d8 + item.state.bonus_dmg\" }. May read self, target, combat, and item (the equipped copy)."),
            new("equip_when", new ExpressionKind(ExprType.Boolean, Roots.Self | Roots.Item), false, "Optional boolean expression gating whether a character may equip this item (for example \"skill_level('plate') >= 1\")."),
            new("equip_reason", new TextKind(), false, "Optional refusal message shown when equip_when fails."),
            new("two_handed", new BooleanKind(), false, "If true, this item requires both hands and cannot be worn alongside an item in an offhand slot or a second weapon."),
            new("two_handed_when", new ExpressionKind(ExprType.Boolean, Roots.Self | Roots.Item), false, "Optional expression determining when this item requires two hands (for example \"skill_tier('spear') < 3\")."),
            new("offhand_when", new ExpressionKind(ExprType.Boolean, Roots.Self | Roots.Item), false, "Optional expression gating when this item may be equipped in an offhand slot or as a second dual-wielded weapon (for example \"skill_tier('sword') >= 3\")."),
            Shared.Tags,
            new("wearer_tags", new ListKind(new TextKind()), false, "Optional tags granted to the wearer ONLY while this item is equipped (for example [\"smoke_filter\"] on a damp cloak). Unlike tags (which describe the item's own material identity such as [\"torch_fuel\"]), wearer_tags participate in the wearer's material bindings while equipped, revert on unequip, and persist across save/reload."),
            new("exposed", new BooleanKind(), false, "If true, external systemic stimuli reaching the wearer also propagate independently to this item while equipped (opt-in; defaults to false unless the item's equipment slot declares exposed: true)."),
            new("modifiers", new ListKind(Shared.ItemModifier), false, "Modifiers while equipped, for example armour lowering \"ac\" or reading item.state.* on the equipped copy."),
            new("each_step", new ListKind(new OperationKind(Roots.Self | Roots.Campaign | Roots.Area | Roots.Item, ["damage", "heal", "apply_condition", "remove_condition", "identify", "uncurse", "set_item_state"])), false, "Operations run on the wearer on each exploration step while this item is equipped (for example healing rings, cursed HP drain or a lamp burning fuel); damage and heal need an explicit track. They may read item (the worn copy) and set_item_state changes it."),
            new("each_turn", new ListKind(new OperationKind(Roots.Self | Roots.Campaign | Roots.Area | Roots.Item, ["damage", "heal", "apply_condition", "remove_condition", "identify", "uncurse", "set_item_state"])), false, "Operations run on the wearer on each exploration action turn (move, pass, use, interact, or mutating command) while this item is equipped; damage and heal need an explicit track. They may read item (the worn copy) and set_item_state changes it."),
            new("use", new ObjectKind(
            [
                new("target", new EnumKind(["self", "ally", "party", "none"]), false,
                    "Who the consumable affects: \"ally\" (default; a chosen party member or the user when omitted), \"self\" (only the user), \"party\" (every active party member), or \"none\" (utility items such as locate or return_to_start)."),
                new("operations", new ListKind(new OperationKind(Roots.Self | Roots.Target | Roots.Campaign | Roots.Area | Roots.Item, ["damage", "heal", "apply_condition", "remove_condition", "identify", "uncurse", "set_item_state", "alter_stat", "alter_level", "advance_time", "journal_entry", "set_tile", "move_party", "teleport_party", "give_item", "take_item", "give_currency", "take_currency", "set_variable", "map_set", "map_add", "map_remove", "bit_set", "bit_toggle", "inscribe_spell", "check", "if"])), false,
                    "Non-combat track, condition, identify, uncurse, set_item_state, alter_stat, alter_level, check and if operations performed on each recipient (self is the user, target is the recipient and item is the used copy, after this use spent its charge; damage and heal need an explicit track)."),
                new("duration_days", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Campaign | Roots.Area), false,
                    "Optional nonnegative fictional campaign-day expression for conditions applied by this item; evaluated once on use, with time advancing only through authored rest or training."),
                new("duration_steps", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Campaign | Roots.Area), false,
                    "Optional nonnegative exploration-step expression for conditions applied by this item; evaluated once on use, expiring as the party walks."),
                new("locate", new BooleanKind(), false, "If true, reports the party's current area, coordinates, facing, zone and adjacent walls/doors."),
                new("locate_stranded", new BooleanKind(), false, "If true, reports the area and coordinates of any stranded or fallen characters waiting in the dungeon for rescue."),
                new("return_to_start", new BooleanKind(), false, "If true, teleports the party back to the campaign's start area and entry point."),
                new("text", new TextKind(), false, "Optional narration printed when the item is used outside combat."),
            ]), false,
                "An out-of-combat item use via use <member> <item-id> [target]. Spends one charge, rolls decay_chance, or consumes the copy (replacing with decay_to if set); campaign use does not support combat rounds or transient condition values."),
            new("combat_use", new ObjectKind(
            [
                new("spell", new ReferenceKind("spell"), false, "A spell with a combat effect cast through this item without spending the user's spell slots or prepared copies. Give spell or action."),
                new("action", Shared.Use, false, "An action use performed through this item in combat, spending the action's turn budget. Give spell or action."),
            ]), false,
                "In-combat item use for a carried or equipped copy (scrolls, potions, wands, staves). Spends turn budget, decrements charges or rolls decay_chance, and consumes or replaces with decay_to."),
            new("viewmodel", Shared.Viewmodel, false,
                "Optional first-person held-weapon viewmodel sprite sheet and muzzle-flash overlay rendered at the bottom of the 3D viewport when equipped by the party leader (may instead be bound in a campaign or extension module via an item figure's \"viewmodel\" so the ruleset stays art-free)."),
            new("world_mesh", new ReferenceKind("asset", "mesh"), false,
                "Optional static binary glTF (.glb) mesh asset rendered when this item rests on the floor or a tabletop (may instead be bound in a campaign or extension module via an item figure's \"world_mesh\" so the ruleset stays art-free)."),
            new("world_scale", new NumberKind(), false,
                "Optional uniform scale multiplier (> 0; defaults to 1.0) for world_mesh."),
        ],
        """
        { "type": "item", "id": "healing_draught", "name": "Healing draught", "kind": "consumable", "cost": 5, "currency": "gold", "weight": 1, "use": { "operations": [ { "op": "heal", "track": "hit_points", "amount": "1d8 + 1" } ] } }
        """);

    public static DefinitionType Slot { get; } = new(
        "slot",
        "A place on the body where an equipped item goes, such as a weapon hand or the body's armour, shown as one box on the Game's paperdoll. An item goes in a slot that takes its kind; with slots declared, an item no slot takes can't be equipped, and equipping into a full slot swaps the item already there back to where the new one came from. A module set without slots equips any number of items, as a plain list. Slots are shown in declaration order, the first half left of the figure and the rest right of it.",
        [
            new("name", new TextKind(), true, "Display name, for example \"Weapon\" or \"Ring\"."),
            new("kinds", new ListKind(new TextKind()), true, "The item kinds this slot takes (an item's \"kind\"), for example [\"weapon\"] or [\"weapon\", \"shield\"]. When several slots take a kind, an item goes in the first of them with room."),
            new("count", new IntegerKind(), false, "How many items the slot holds, at least 1; without it, 1. Two ring fingers are one slot with count 2."),
            new("offhand", new BooleanKind(), false, "If true, marks this slot as an offhand/shield slot incompatible with two-handed items and checked by item.offhand_when."),
            new("exposed", new BooleanKind(), false, "If true, items equipped in this slot are exposed to external systemic stimuli reaching the wearer (for example a held light or weapon hand; default false)."),
        ],
        """
        { "type": "slot", "id": "armour", "name": "Armour", "kinds": ["armour"] }
        """);

    public static DefinitionType Economy { get; } = new(
        "economy",
        "The ruleset's shop resale policy and optional multi-currency coin exchange table. A module set has at most one; shop events need one. Purchases use each item's declared currency and pooled character balances (converting across exchange currencies when declared); proceeds are shared evenly, with the remainder to the first character.",
        [
            new("sell_fraction", new NumberKind(), true, "The fraction of item cost paid for a carried item, from 0 to 1. Prices keep fractional currency without rounding."),
            new("exchange", new MapKind(new ReferenceKind("currency"), new NumberKind()), false, "Optional positive base-unit values for convertible currencies (for example { \"cp\": 1, \"sp\": 10, \"ep\": 50, \"gp\": 100, \"pp\": 500 }). When declared, payments can convert and make change across any currencies listed here."),
        ],
        """{ "type": "economy", "id": "standard", "sell_fraction": 0.5, "exchange": { "cp": 1, "sp": 10, "gp": 100 } }""");

    public static DefinitionType Spell { get; } = new(
        "spell",
        "A spell: which class lists it is on and at what level, what casting it spends, the combat action it uses, and any out-of-combat field effect. A character casts the spells it knows (its spells list) while it can pay their cost.",
        [
            new("name", new TextKind(), true, "Display name."),
            new("school", new TextKind(), false, "Optional spell school or discipline ID used to group spells in the Spellbook UI (for example \"fire\", \"water\", \"body\", \"divine\", \"arcane\")."),
            new("tier", new IntegerKind(), false, "Optional integer ordering tier within the spell's school (1..N, ascending)."),
            new("lists", new MapKind(new ReferenceKind("class"), new IntegerKind()), true, "Spell level on each class's list."),
            new("min_level", new IntegerKind(), false, "Optional minimum character level (>= 1) required to cast this spell in both field and combat casting."),
            new("gate_by_circle", new BooleanKind(), false, "If true, requires the caster's character level to be at least this spell's circle/level from lists in both field and combat casting."),
            new("range", new TextKind(), true, "Range, as text."),
            new("duration", new TextKind(), true, "Duration, as text."),
            new("area", new TextKind(), true, "Area of effect, as text."),
            new("casting_time", new TextKind(), true, "Casting time, as text."),
            new("save", new ReferenceKind("check"), false, "The saving throw targets may make, if any."),
            new("effect", Shared.Use, false, "The action casting the spell uses, with its parameters. Without it, the spell can't be cast in combat."),
            new("field", new ObjectKind(
            [
                new("target", new EnumKind(["self", "ally", "party", "none", "direction", "argument", "object", "door", "actor", "item", "world"]), true, "Who or what the field spell affects: \"self\", \"ally\", \"party\", \"none\" (utility/global), \"direction\" (cardinal/relative direction + optional secondary argument, e.g. Blink / Dispel Field / Energy Field), \"argument\" (freeform target token, e.g. Gate entry/phase), \"object\", \"door\", \"actor\", \"item\", or \"world\"."),
                new("range", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Campaign | Roots.Area | Roots.Spell), false, "Maximum grid cell distance for world/object/door/actor targets (default 1, adjacent/same cell)."),
                new("requires_los", new BooleanKind(), false, "Whether world/object/door/actor targeting requires unobstructed line of sight (default true)."),
                new("operations", new ListKind(new OperationKind(Roots.Self | Roots.Target | Roots.Campaign | Roots.Area | Roots.Spell, ["damage", "heal", "set_track", "apply_condition", "remove_condition", "identify", "uncurse", "alter_stat", "set_stat", "alter_level", "advance_time", "journal_entry", "set_lighting", "set_lock", "detect_trap", "set_trap", "disarm_trap", "set_object_state", "move_object", "set_object_visibility", "set_tile", "move_party", "teleport_party", "transfer_item", "copy_item", "enchant_item", "grant_vision", "reveal_area", "give_item", "take_item", "give_currency", "take_currency", "set_variable", "map_set", "map_add", "map_remove", "bit_set", "bit_toggle", "inscribe_spell", "check", "if"])), false, "Operations run on each recipient or world target (damage, heal, and set_track need an explicit track; may read spell.power, spell.max_power, spell.level)."),
                new("event", new ReferenceKind("event"), false, "Optional event run after operations when cast outside combat."),
                new("duration_days", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Campaign | Roots.Area | Roots.Spell), false, "Optional nonnegative fictional campaign-day expression for durable conditions applied by this spell; evaluated once on cast."),
                new("duration_steps", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Campaign | Roots.Area | Roots.Spell), false, "Optional nonnegative exploration-step expression for durable conditions applied by this spell (such as light or ward spells); evaluated once on cast."),
                new("locate", new BooleanKind(), false, "If true, reports the party's current area, coordinates, facing, zone and adjacent walls/doors."),
                new("locate_stranded", new BooleanKind(), false, "If true, reports the area and coordinates of any stranded or fallen characters waiting in the dungeon for rescue."),
                new("return_to_start", new BooleanKind(), false, "If true, teleports the party back to the campaign's start area and entry point."),
                new("text", new TextKind(), false, "Optional narration printed when the spell is cast outside combat."),
                new("script", new BooleanKind(), false, "If true, documents that this field spell's effect is driven by a spell.field_cast or spell.cast_context script hook."),
            ]), false, "Out-of-combat casting via cast <member> <spell-id> [target] [--power <n>]. Reuses the spell's cost, known list and preparation rules."),
            new("contexts", new ListKind(new TextKind()), false, "Optional cast contexts supported by this spell (for example [\"combat\", \"field\", \"character\", \"npc\", \"treasure\"]). Enables context-specific spell.cast_context handlers without requiring a static field block."),
            new("power", new ObjectKind(
            [
                new("min", new IntegerKind(), false, "Minimum selectable cast power level (>= 1; defaults to 1)."),
                new("max", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Spell), true, "Maximum selectable cast power level (for example \"min(7, max(1, floor(self.level / 2)))\")."),
                new("default", new ExpressionKind(ExprType.Number, Roots.Self | Roots.Spell), false, "Optional default cast power when the player omits --power (defaults to min)."),
                new("success", new ExpressionKind(ExprType.Boolean, Roots.Self | Roots.Spell), false, "Optional cast success roll evaluated after spending costs (false = fizzle, skipping spell effects)."),
                new("backfire", new ExpressionKind(ExprType.Boolean, Roots.Self | Roots.Spell), false, "Optional backfire roll evaluated when success fails (true = backfire)."),
                new("backfire_operations", new ListKind(new OperationKind(Roots.Self | Roots.Campaign | Roots.Area | Roots.Spell, ["damage", "heal", "set_track", "apply_condition", "remove_condition", "alter_stat", "map_set", "map_add", "bit_set"])), false, "Optional operations applied to the caster when backfire triggers."),
            ]), false, "Optional variable per-cast power configuration: bounds, default power, success/fizzle/backfire rolls, and power-scaled costs/effects via spell.power."),
            new("cost", new MapKind(new ReferenceKind("track"), new ExpressionKind(ExprType.Number, Roots.Self | Roots.Spell)), false, "What casting spends from the caster's tracks, for example { \"spells_1\": \"1\" } or { \"stamina\": \"2 * spell.power\" }. A spell is offered only while every track can pay; tracks are restored by rest events."),
            new("pool_costs", new MapKind(new TextKind(), new ExpressionKind(ExprType.Number, Roots.Self | Roots.Spell)), false, "Optional per-cast costs paid from named character resource pools (for example { \"fire\": \"2 * spell.power\" })."),
            new("item_costs", new ListKind(new ObjectKind(
            [
                new("item", new ReferenceKind("item"), true, "Item consumed from the caster's or party's pack per cast (for example a spell reagent or material component)."),
                new("count", new IntegerKind(), false, "How many copies to consume per cast; positive whole number (defaults to 1)."),
            ])), false, "Optional per-cast item costs (reagents or material components). Casting in combat or the field refuses when any required item is missing, and consumes the required copies when cast."),
            new("skill", new StatKind(false), false, "Optional skill practiced when this spell is cast (for rulesets with improvement advancement)."),
            new("description", new TextKind(), true, "What the spell does."),
        ],
        """
        {
          "type": "spell",
          "id": "cure_light_wounds",
          "name": "Cure light wounds",
          "lists": { "cleric": 1 },
          "range": "Touch",
          "duration": "Instantaneous",
          "area": "Creature touched",
          "casting_time": "5 segments",
          "cost": { "spells_1": "1" },
          "effect": { "action": "spell_heal", "amount": "1d8" },
          "field": { "target": "ally", "operations": [ { "op": "heal", "track": "hit_points", "amount": "1d8" } ] },
          "description": "Restores 1d8 hit points, in combat or while exploring."
        }
        """);

    private static readonly ObjectKind CreationTraitOption = new(
    [
        new("id", new TextKind(), true, "Stable option ID recorded on the character (for example \"male\" or \"female\"), readable via self.trait.<trait_id>."),
        new("name", new TextKind(), true, "Display name for UI/CLI choice screens."),
        new("modifiers", new MapKind(new StatKind(true), new NumberKind()), false, "Optional attribute score adjustments applied when this option is selected (for example { \"str\": -1, \"pie\": 1 })."),
        new("tags", new ListKind(new TextKind()), false, "Optional character tags added when this option is selected."),
    ]);

    private static readonly ObjectKind CreationTrait = new(
    [
        new("id", new TextKind(), true, "Trait key (for example \"gender\" or \"alignment\"), readable via self.trait.<id>."),
        new("name", new TextKind(), true, "Display name for the trait."),
        new("required", new BooleanKind(), false, "When true, creation requires selecting one of the declared options."),
        new("default", new TextKind(), false, "Optional default option ID when the caller omits this trait."),
        new("options", new ListKind(CreationTraitOption), true, "Selectable options for this trait."),
    ]);

    private static readonly ObjectKind CreationBonusPoints = new(
    [
        new("roll", Shared.SelfNumber, true, "Formula or dice expression for the bonus attribute-point pool (for example \"1d10 + 5\")."),
        new("cap", new IntegerKind(), false, "Optional maximum attribute score reachable with bonus points (for example 18)."),
        new("auto_spend", new BooleanKind(), false, "When true, points are automatically spent from the bonus pool to meet the selected class's attribute minima before applying manual bonus allocations."),
    ]);

    private static readonly ObjectKind CreationSkillPool = new(
    [
        new("id", new TextKind(), true, "Pool identifier (for example \"weaponry\", \"physical\", \"academia\", \"personal\")."),
        new("name", new TextKind(), true, "Display name for the skill pool."),
        new("budget", Shared.SelfNumber, true, "Formula or dice expression evaluating to this pool's point budget."),
        new("cap", new NumberKind(), false, "Optional maximum points spendable on any single skill during creation."),
        new("skills", new ListKind(new TextKind()), false, "Eligible derived stat or ranked skill IDs for this pool (omit to allow any skill named by class_skills or all declared skills)."),
        new("class_skills", new MapKind(new ReferenceKind("class"), new ListKind(new TextKind())), false, "Optional per-class skill eligibility mask overriding or narrowing `skills`."),
        new("alias_pool", new TextKind(), false, "Optional pool ID this pool aliases to (for example \"personal\"): unspent points or allocations targeting aliased skills may draw from or forward to that pool."),
    ]);

    private static readonly ObjectKind CreationSpellPick = new(
    [
        new("school", new TextKind(), true, "Logical school/group identifier for this pick budget."),
        new("count", new IntegerKind(), true, "Number of starting spells to pick from `choices`."),
        new("choices", new ListKind(new ReferenceKind("spell")), true, "Eligible starting spells for this pick."),
    ]);

    private static readonly ObjectKind CreationStartingKit = new(
    [
        new("class", new ReferenceKind("class"), false, "Optional class filter: applies only to characters taking this class."),
        new("race", new ReferenceKind("race"), false, "Optional race filter: applies only to characters of this race."),
        new("traits", new MapKind(new TextKind(), new TextKind()), false, "Optional trait value filter (all named trait values must match)."),
        new("equipment", new ListKind(new ItemEntryKind()), false, "Starting equipped items granted by this kit (item IDs or { item, level?, charges?, count?, identified?, cursed?, state? } objects for per-copy state)."),
        new("pack", new ListKind(new ItemEntryKind()), false, "Starting pack items granted by this kit (item IDs or { item, level?, charges?, count?, identified?, cursed?, state? } objects for per-copy state)."),
        new("spells", new ListKind(new ReferenceKind("spell")), false, "Starting known spells automatically granted by this kit."),
        new("spell_picks", new ListKind(CreationSpellPick), false, "Optional player-chosen starting spell pick budgets granted by this kit."),
        new("portrait", new ReferenceKind("asset", "picture"), false, "Optional default portrait asset when no explicit portrait is supplied."),
    ]);

    public static DefinitionType CharacterCreation { get; } = new(
        "character-creation",
        "How new characters are made: how attribute scores are made (rolled, an arranged array, point buy or boosts), selectable traits (such as gender), bonus attribute points, staged or multi-pool skill points, starting kits/spell picks, features, and starting balances. A ruleset may offer several; one marked default is used when none is named.",
        [
            new("name", new TextKind(), true, "Display name."),
            new("attributes", new ListKind(new StatKind(true)), true, "Every attribute once, in the order rolls are taken and sheets show them."),
            new("method", new EnumKind(["roll", "array", "point-buy", "boosts"]), false, "How attribute scores are made: rolled (the default), a fixed array the player arranges, points spent from a budget, or boosts from a base. Given scores (--attributes) skip roll, array and boosts; point buy checks them."),
            new("default", new BooleanKind(), false, "With more than one character-creation definition, true marks the one used when none is named."),
            new("attribute_roll", Shared.PlainNumber, false, "Method roll: the roll for each attribute, for example \"3d6\" or \"roll_keep(4, 6, 3)\"."),
            new("attribute_rolls", new MapKind(new StatKind(true), Shared.PlainNumber), false, "Method roll: a different roll for some attributes, for example { \"siz\": \"2d6 + 6\" }; the rest use attribute_roll. Rolls are made in attribute order; with assignment arrange, an attribute's own roll stays its own."),
            new("assignment", new EnumKind(["in-order", "arrange"]), false, "Method roll: whether rolls are taken in attribute order (the default) or arranged by the player."),
            new("array", new ListKind(new IntegerKind()), false, "Method array: one score per attribute, which the player arranges by priority, for example [15, 14, 13, 12, 10, 8]."),
            new("base", new IntegerKind(), false, "Methods point-buy and boosts: the score every attribute starts at."),
            new("budget", new IntegerKind(), false, "Method point-buy: the points to spend."),
            new("costs", new ReferenceKind("table"), false, "Method point-buy: a table from a score to its total cost from the base, for example rows [8, 0], [9, 1], ..., [18, 16]."),
            new("boost", new IntegerKind(), false, "Method boosts: how much each boost raises an attribute."),
            new("boosts", Shared.Boosts.Kind, false, "Method boosts: boosts every new character has besides those of its race, creation features and class; usually free ones ({})."),
            new("traits", new ListKind(CreationTrait), false, "Optional selectable first-class character traits (for example gender) with attribute modifiers and tags, readable via self.trait.<id>."),
            new("bonus_points", CreationBonusPoints, false, "Optional rolled bonus attribute-point stage supporting class-minimum auto-spend and per-attribute caps."),
            new("starting", new MapKind(new ReferenceKind("class"), new MapKind(new ReferenceKind("currency"), Shared.SelfNumber)), false, "Starting balances for each class it names, by currency; a class it doesn't name uses its own \"starting\" map. Without either, characters start with none."),
            new("features", new ListKind(new ObjectKind([Shared.GrantKind, Shared.GrantKinds, Shared.GrantCount])), false, "Features every new character chooses, for example a background and a heritage."),
            new("skill_points", Shared.SkillPoints, false, "Optional second creation step: after attributes and feature choices, spend the profession and personal budgets on the listed derived skills. Profession points are limited by the selected profession's `skills`; personal points may use any listed skill."),
            new("skill_pools", new ListKind(CreationSkillPool), false, "Optional multiple named creation skill pools with per-class eligibility masks, caps, and optional alias_pool forwarding."),
            new("starting_kits", new ListKind(CreationStartingKit), false, "Optional ruleset-defined starting equipment, pack items, spells, spell-pick budgets, and default portraits filtered by class, race, or traits."),
            new("lifepath", new ReferenceKind("lifepath"), false, "The optional term-by-term career procedure available to this creation. The CLI or Game supplies the career, table and benefit choices.")
        ],
        """
        {
          "type": "character-creation",
          "id": "standard",
          "name": "Standard",
          "attributes": ["str", "dex", "con", "int", "wis", "cha"],
          "attribute_roll": "3d6",
          "assignment": "in-order",
          "starting": { "fighter": { "gold": "(3d6 + 2) * 10" } },
          "skill_points": {
            "profession": "250",
            "personal": "self.int * 10",
            "skills": { "sword": "15", "dodge": "self.dex * 2" }
          }
        }
        """);

    private static readonly ObjectKind LifepathDice = new(
    [
        new("count", new IntegerKind(), true, "Number of dice rolled."),
        new("sides", new IntegerKind(), true, "Number of faces on each die."),
    ]);

    private static readonly ObjectKind LifepathThrow = new(
    [
        new("stat", new StatKind(false), false, "The stat added to the configured career dice; use a derived stat when the ruleset wants a skill check."),
        new("check", new ReferenceKind("check"), false, "An existing check definition to resolve with the normal Evaluator."),
        new("target", new IntegerKind(), false, "The target for a stat throw; totals at least this number succeed."),
        new("modifier", new IntegerKind(), false, "A fixed modifier added to the throw."),
    ]);

    private static readonly ObjectKind LifepathTableEntry = new(
    [
        new("roll", new IntegerKind(), true, "The configured skill-die total that selects this entry."),
        new("kind", new EnumKind(["skill", "attribute"]), true, "Whether the result raises a skill or an attribute."),
        new("stat", new StatKind(false), true, "The skill or attribute to raise; the kind decides which is allowed."),
        new("amount", new IntegerKind(), false, "Levels or points to add; without it, 1."),
    ]);

    private static readonly ObjectKind LifepathSkillTable = new(
    [
        new("id", new TextKind(), true, "The choice ID supplied by the player, for example \"personal\"."),
        new("name", new TextKind(), true, "Display name."),
        new("entries", new ListKind(LifepathTableEntry), true, "One entry per possible configured skill-die total."),
    ]);

    private static readonly ObjectKind LifepathSkillRolls = new(
    [
        new("base", new IntegerKind(), true, "Skill rolls before commission or advancement successes."),
        new("no_commission", new IntegerKind(), true, "Skill rolls for a career without commission or advancement rules."),
        new("commission", new IntegerKind(), true, "Additional skill rolls when commission succeeds."),
        new("advancement", new IntegerKind(), true, "Additional skill rolls when advancement succeeds."),
    ]);

    private static readonly ObjectKind LifepathRank = new(
    [
        new("rank", new IntegerKind(), true, "The rank number reached."),
        new("name", new TextKind(), true, "Display name for the rank."),
        new("skill", new StatKind(false), false, "Optional skill granted when this rank is reached."),
        new("amount", new IntegerKind(), false, "Skill levels granted with skill; without it, 1."),
    ]);

    private static readonly ObjectKind LifepathCashBenefit = new(
    [
        new("roll", new IntegerKind(), true, "The configured benefit-die total that selects this benefit."),
        new("currency", new ReferenceKind("currency"), true, "Currency added to the character's balance."),
        new("amount", new IntegerKind(), true, "Amount added to the balance."),
    ]);

    private static readonly ObjectKind LifepathMaterialBenefit = new(
    [
        new("roll", new IntegerKind(), true, "The configured benefit-die total that selects this benefit."),
        new("kind", new EnumKind(["skill", "attribute", "item", "currency"]), true, "The material benefit's effect."),
        new("stat", new StatKind(false), false, "Skill or attribute raised by this benefit."),
        new("item", new ReferenceKind("item"), false, "Item granted by this benefit."),
        new("currency", new ReferenceKind("currency"), false, "Currency granted by this benefit."),
        new("amount", new IntegerKind(), false, "Levels, points or currency amount; without it, 1."),
    ]);

    private static readonly ObjectKind LifepathRankBenefit = new(
    [
        new("min_rank", new IntegerKind(), true, "Minimum final career rank for these extra benefit rolls."),
        new("count", new IntegerKind(), true, "Extra benefit rolls at or above the rank."),
    ]);

    private static readonly ObjectKind LifepathMaterialRollModifier = new(
    [
        new("min_rank", new IntegerKind(), true, "Minimum final career rank for this material-roll modifier."),
        new("amount", new IntegerKind(), true, "Added to the configured material benefit roll."),
    ]);

    private static readonly ObjectKind LifepathBenefitTables = new(
    [
        new("per_term", new IntegerKind(), true, "Benefit rolls granted for each successful career term."),
        new("rank_benefits", new ListKind(LifepathRankBenefit), true, "Additional benefit rolls selected by final rank."),
        new("material_roll_modifier", LifepathMaterialRollModifier, false, "Optional modifier to material benefit rolls at a rank."),
        new("cash", new ListKind(LifepathCashBenefit), false, "Cash benefits selected by the configured benefit die."),
        new("material", new ListKind(LifepathMaterialBenefit), false, "Material benefits selected by the configured benefit die and optional modifier."),
    ]);

    private static readonly ObjectKind LifepathCareer = new(
    [
        new("id", new TextKind(), true, "Stable career ID used by choices and the career ledger."),
        new("name", new TextKind(), true, "Display name."),
        new("qualification", LifepathThrow with { }, true, "The qualification or enlistment throw for entering the career."),
        new("survival", LifepathThrow with { }, true, "The survival throw for a term; a failed throw ends the career."),
        new("commission", LifepathThrow with { }, false, "Optional commission throw when the character is rank 0."),
        new("advancement", LifepathThrow with { }, false, "Optional advancement throw when the character already has a rank."),
        new("reenlistment", LifepathThrow with { }, true, "The throw required to continue after this term."),
        new("skill_rolls", LifepathSkillRolls, true, "Policy for base, commission and advancement skill rolls."),
        new("skills", new ListKind(LifepathSkillTable), true, "The skill and training tables available for term rolls."),
        new("ranks", new ListKind(LifepathRank), false, "Ranks and optional skill grants, indexed from 1."),
        new("benefits", LifepathBenefitTables, true, "Cash and material benefit tables used when the career ends."),
    ]);

    public static DefinitionType Lifepath { get; } = new(
        "lifepath",
        "A data-driven term-by-term career procedure: qualification, survival, optional commission and advancement, skill tables, ageing, reenlistment and mustering-out benefits. Rolls use Engine Random through the caller's DiceRoller; choices are supplied by the CLI or Game.",
        [
            new("name", new TextKind(), true, "Display name."),
            new("start_age", new IntegerKind(), true, "Age at the start of the first term."),
            new("term_years", new IntegerKind(), true, "Years added by each term."),
            new("max_terms", new IntegerKind(), true, "Maximum terms before retirement."),
            new("qualification_previous_career_modifier", new IntegerKind(), true, "Modifier applied once per distinct career already completed when qualifying for a new career."),
            new("dice", new ObjectKind([
                new("career", LifepathDice, true, "Dice for raw qualification, survival, commission, advancement and reenlistment throws."),
                new("skill", LifepathDice, true, "Dice for each skill-table selection."),
                new("aging", LifepathDice, true, "Dice for ageing effects."),
                new("benefit", LifepathDice, true, "Dice for cash and material benefits."),
            ]), true, "Dice shapes used by the lifepath's raw throws and tables; existing check definitions own their own dice."),
            new("survival_natural_failure", new IntegerKind(), false, "Optional raw career-die total that automatically fails survival."),
            new("reenlistment_natural_success", new IntegerKind(), false, "Optional raw career-die total that automatically succeeds reenlistment."),
            new("aging", new ObjectKind([
                new("start_age", new IntegerKind(), true, "Age at which ageing begins."),
                new("start_term", new IntegerKind(), true, "First term that rolls on the ageing table."),
                new("term_modifier", new IntegerKind(), true, "Modifier multiplied by the term number and added to the ageing roll."),
                new("zero_ends", new BooleanKind(), true, "Whether ageing that reduces any attribute to zero ends prior history."),
                new("effects", new ListKind(new ObjectKind([
                    new("min", new IntegerKind(), true, "Lowest modified ageing result that selects this row."),
                    new("max", new IntegerKind(), true, "Highest modified ageing result that selects this row."),
                    new("changes", new ListKind(new ObjectKind([
                        new("stat", new StatKind(true), true, "Physical or mental attribute changed by ageing."),
                        new("amount", new IntegerKind(), true, "Amount subtracted from the attribute."),
                    ])), true, "Attribute changes; an empty list means no effect."),
                ])), true, "Ageing rows selected by the configured ageing-die result."),
            ]), true, "Ageing policy; its term modifier is applied to the configured ageing die."),
            new("careers", new ListKind(LifepathCareer), true, "Careers available to choose term by term."),
        ],
        """
        {
          "type": "lifepath",
          "id": "prior_history",
          "name": "Prior history",
          "start_age": 18,
          "term_years": 4,
          "max_terms": 7,
          "qualification_previous_career_modifier": -2,
          "dice": { "career": { "count": 2, "sides": 6 }, "skill": { "count": 1, "sides": 6 }, "aging": { "count": 2, "sides": 6 }, "benefit": { "count": 1, "sides": 6 } },
          "survival_natural_failure": 2,
          "reenlistment_natural_success": 12,
          "aging": { "start_age": 34, "start_term": 4, "term_modifier": -1, "zero_ends": true, "effects": [ { "min": 1, "max": 12, "changes": [] } ] },
          "careers": [
            {
              "id": "scout",
              "name": "Scout",
              "qualification": { "stat": "int", "target": 6 },
              "survival": { "stat": "end", "target": 7 },
              "reenlistment": { "target": 6 },
              "skill_rolls": { "base": 1, "no_commission": 2, "commission": 1, "advancement": 1 },
              "skills": [ { "id": "personal", "name": "Personal development", "entries": [ { "roll": 1, "kind": "attribute", "stat": "str" }, { "roll": 2, "kind": "attribute", "stat": "dex" }, { "roll": 3, "kind": "attribute", "stat": "end" }, { "roll": 4, "kind": "skill", "stat": "gun_combat" }, { "roll": 5, "kind": "skill", "stat": "athletics" }, { "roll": 6, "kind": "skill", "stat": "melee_combat" } ] } ],
              "benefits": { "per_term": 1, "rank_benefits": [], "cash": [ { "roll": 1, "currency": "credits", "amount": 1000 } ], "material": [ { "roll": 1, "kind": "attribute", "stat": "edu" } ] }
            }
          ]
        }
        """);
}
