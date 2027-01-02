namespace RustyTales.Core.Expressions;

/// <summary>The expression language reference that <c>tales schema expressions</c> prints.</summary>
public static class ExpressionReference
{
    public static IReadOnlyList<(string Topic, string Text)> Topics { get; } =
    [
        ("values", "Numbers (3, 3.5), text in single or double quotes ('fighter'), true and false. Every expression has one type: number, boolean or text, checked when the module loads."),
        ("dice", "2d6, d20, 3d6 + 2. Each evaluation rolls again through Engine Random, so a seed reproduces the rolls. For a count that isn't fixed, use roll(count, sides); for kept dice, pools and dice that roll again, roll_keep, roll_count, roll_pool and roll_explode."),
        ("reads", "Each field says which of these it may read; reading another is a load error."),
        ("self, target", "A creature. self.<stat>: an attribute, a derived value, or a track (self.<id> and self.max_<id>). Built in: self.level, self.dead (whether it is dead, not only down), self.classes (how many it advances in), self.former_level, self.age, self.row, self.depth, self.group, self.equipped_weight, self.pack_weight, self.currency_weight and self.carried_weight (numbers; carried_weight includes equipped, pack and weighted currency); self.id, self.class and self.race (text; a character with no class or race reads \"\"). Use class_level(id) for a character's level in a specific class, balance(currency) for carried money, and party_sum(expr) / party_balance(currency) for party-wide aggregates. self.condition.<id> is true while it has that condition. self.tag.<tag> is true when it carries the tag itself (set_character_tag) or through its character, race, classes, features, conditions or equipped items. self.trait.<id> (text) is its trait of that ID, or \"\". self.rolled.<check> counts its rolls of that check since its latest turn began. self.combat_effect.<tag> is the power of a timed combat effect on it. target reads the same."),
        ("item", "The copy looked at in equipment rules, an item's own operations, and inside equipped(), equipped_sum() and carried(). item.id, item.name, item.unknown_name, item.display_name, item.kind and item.owner (\"none\" when nobody's) are text; item.weight, item.cost, item.count and item.level are numbers (reading per-copy overrides when set). item.tag.<tag> tests its tags. item.state.<key> reads the copy's own state: the built-in identified (boolean), cursed (boolean) and charges (number), or a key an item_state declares (`tales schema item_state`); a copy without the key reads the declared initial value. item.prop.<key> (number, default 0), item.prop_text.<key> (text, default \"\") and item.prop_flag.<key> (boolean, default false) read arbitrary per-copy props set via give_item, enchant_item, or item entries."),
        ("campaign", "campaign.var.<id> is a campaign-wide variable. campaign.steps, campaign.turns and campaign.days (elapsed), campaign.hour, campaign.minute, campaign.day, campaign.month, campaign.year and campaign.selected_member (1-based selected party slot, or 0) are numbers; campaign.is_day is a boolean; campaign.date, campaign.transport and campaign.selected_member_id are text."),
        ("area", "area.var.<id> is the current area's value of an area variable, area.id its ID (text), area.edge.<id> the state of a declared edge (text) and area.edge_open.<id> whether that edge is open."),
        ("combat", "The fight in progress. combat.round, combat.tick and combat.slot are numbers; combat.surprise_round is a boolean. combat.effect.<tag> is the power of a timed effect on the fight. combat.distance (self to target, in cells), combat.nearest (self to its nearest enemy) and combat.allies_near (self's allies within 1 cell of target) are numbers; combat.sight is whether self can see target. Side aggregates: combat.side_count, combat.side_initial, combat.side_defeated, combat.side_casualty_fraction, combat.side_hp, combat.side_max_hp, combat.side_hp_fraction, combat.foe_count, combat.foe_initial, combat.foe_defeated, combat.foe_hp, combat.foe_max_hp, combat.foe_hp_fraction (numbers) and combat.leader_down (boolean)."),
        ("check, outer", "Inside a check's tiers and outcomes, check.roll, check.total, check.target and check.margin read its result (margin: how far the total beat the target). A check made in another check's outcomes reads that outer one as outer.roll, outer.total, outer.target and outer.margin."),
        ("hit", "After a hit-location strike, hit.location (text) and hit.defense (number): where it struck and the defender's defense there."),
        ("use", "use.<parameter> (number): a parameter the action was used with, or a per-use snapshotted value from the action's shared_parameters or shared map (evaluated once per committed action use across all targets)."),
        ("action", "A timed action with hold_windup: action.charge (0 to 1) and action.held_ms (milliseconds held)."),
        ("spell", "The spell being cast: spell.power, spell.max_power and spell.level are numbers; spell.id and spell.school are text."),
        ("skill", "The ranked skill being raised, in advancement.skills.raise_cost: skill.level, skill.tier and skill.next_level."),
        ("class", "The class a modifier belongs to, or each class inside class_min(), class_max() and class_sum(): class.level (self's level in it) and class.id (text)."),
        ("condition", "condition.<value>: a value the condition was applied with, inside its own definition."),
        ("behavior", "behavior.<parameter> (number): a value the combat behavior profile gives; behavior.squad_stance is text."),
        ("gen, cell", "In generators, gen.<field> reads the canvas a layer runs on and cell.<field> the cell a per-cell rule looks at."),
        ("arithmetic", "+ - * / % on numbers, and unary minus. Division is exact; use floor() or ceil() to round. a % b is the remainder of a / b: self.level % 3 == 0 every third level."),
        ("comparison", "< <= > >= on numbers; == and != on two values of the same type. Comparisons can't be chained."),
        ("logic", "and, or, not on booleans."),
        ("conditional", "if <boolean> then <value> else <value>; both branches have the same type."),
        ("references", "Table IDs in table() are the module's own (str_to_hit) or a required module's (classic:str_to_hit)."),
        ("not allowed", "No assignment, loops, user-defined functions or side effects. State changes come from operations, not expressions."),
    ];

    public const string Example = "if self.class == 'fighter' then table(con_hp_fighter, self.con) else table(con_hp, self.con)";
}
