namespace RustyTales.Core.Expressions;

/// <summary>The expression language reference that <c>tales schema expressions</c> prints.</summary>
public static class ExpressionReference
{
    public static IReadOnlyList<(string Topic, string Text)> Topics { get; } =
    [
        ("values", "Numbers (3, 3.5), text in single or double quotes ('fighter'), true and false. Every expression has one type: number, boolean or text, checked when the module loads."),
        ("dice", "2d6, d20, 3d6 + 2. Each evaluation rolls again through Engine Random, so a seed reproduces the rolls. For a count that isn't fixed, use roll(count, sides); for kept dice, pools and dice that roll again, roll_keep, roll_count, roll_pool and roll_explode."),
        ("reads", "self.<stat> and target.<stat> read a creature: an attribute, a derived value, a track (<id> and max_<id>), or the built-ins level (number), class (text, the class ID), race (text, the race ID), equipped_weight, pack_weight and carried_weight (numbers). skill_level(id) and skill_tier(id) read a character's ranked skill level and mastery tier rank (0 when unlearned); inside advancement.skills.raise_cost, skill.level, skill.tier and skill.next_level read the skill being raised. self.condition.<id> and target.condition.<id> are true while the creature has that condition. self.tag.<tag> and target.tag.<tag> are true when the creature carries that tag through its monster, race, classes, features, conditions or equipped items; item.tag.<tag> tests an item's tags in equipment rules, equipped(), equipped_sum() and carried(), and item.state.<key> reads the copy's own state there and in an item's use and each_step operations: the built-in identified (boolean), cursed (boolean) and charges (number), or a key an item_state declares (`tales schema item_state`); an item that doesn't carry the key reads the declared initial value. campaign.var.<id> reads one campaign-wide variable, campaign.steps reads elapsed exploration steps (number), campaign.days reads elapsed fictional campaign days (number), and campaign.hour, campaign.minute, campaign.day, campaign.month, campaign.year, campaign.is_day and campaign.date read the unified game clock calendar; area.var.<id> reads the value belonging to the current area. party_size() reads the active party count, party_count(x) counts active party members matching a self expression, party_facing() reads the party's current facing (\"north\", \"east\", \"south\", or \"west\"), and actor_present(id[, area]), actor_area(id), actor_position(id), actor_x(id) and actor_y(id) read an NPC actor's active scheduled presence and cell (empty text or -1 when absent/sleeping) in campaign expressions. During a fight, combat.round and combat.surprise_round read the round, and after a hit-location strike hit.location (text) and hit.defense (number) read the struck location and the defender's armor/defense there. Each field says which of self, target, use, check, outer, hit, class, combat, item, skill, campaign and area it may read."),
        ("checks", "Inside a check's tiers and outcomes, check.roll, check.total, check.target and check.margin read its result (margin: how far the total beat the target). A check made in another check's outcomes reads that outer one as outer.roll, outer.total, outer.target and outer.margin."),
        ("arithmetic", "+ - * / % on numbers, and unary minus. Division is exact; use floor() or ceil() to round. a % b is the remainder of a / b: self.level % 3 == 0 every third level."),
        ("comparison", "< <= > >= on numbers; == and != on two values of the same type. Comparisons can't be chained."),
        ("logic", "and, or, not on booleans."),
        ("conditional", "if <boolean> then <value> else <value>; both branches have the same type."),
        ("references", "Table IDs in table() are the module's own (str_to_hit) or a required module's (classic:str_to_hit)."),
        ("not allowed", "No assignment, loops, user-defined functions or side effects. State changes come from operations, not expressions."),
    ];

    public const string Example = "if self.class == 'fighter' then table(con_hp_fighter, self.con) else table(con_hp, self.con)";
}
