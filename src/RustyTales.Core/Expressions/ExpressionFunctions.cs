using RustyTales.Core.Definitions;
using RustyTales.Kernel.Expressions;

namespace RustyTales.Core.Expressions;

/// <summary>
/// One argument of a function. <see cref="Type"/> null takes text or a number.
/// <see cref="Inside"/> is what the function gives the argument to read as it goes over
/// classes, items or members, besides what the field itself may read.
/// </summary>
public sealed record ExpressionArgument(ExprType? Type, Roots Inside = Roots.None);

/// <summary>
/// A function expressions can call: how it is described, and everything the checker needs to
/// know about a call. The last <paramref name="Optional"/> arguments may be left out, and with
/// <paramref name="Repeats"/> the last one may be given again. A field that may not read
/// <paramref name="Needs"/> can't call it, because it <paramref name="Reading"/>.
/// <paramref name="Returns"/> is null only for <c>table()</c>, whose table decides.
/// </summary>
public sealed record ExpressionFunction(
    string Name,
    string Signature,
    string Description,
    ExprType? Returns,
    IReadOnlyList<ExpressionArgument> Arguments,
    int Optional = 0,
    bool Repeats = false,
    Roots Needs = Roots.None,
    string Reading = "")
{
    public int MinArguments => Arguments.Count - Optional;

    public int MaxArguments => Repeats ? int.MaxValue : Arguments.Count;

    public string ArgumentCountText => this switch
    {
        { Repeats: true } => $"{MinArguments} or more arguments",
        { MaxArguments: 0 } => "no arguments",
        { Optional: 0 } => $"{MinArguments} argument{(MinArguments == 1 ? "" : "s")}",
        _ => $"{MinArguments} to {MaxArguments} arguments",
    };
}

public static class ExpressionFunctions
{
    private static readonly ExpressionArgument Number = new(ExprType.Number);
    private static readonly ExpressionArgument Text = new(ExprType.Text);
    private static readonly ExpressionArgument Boolean = new(ExprType.Boolean);
    private static readonly ExpressionArgument TextOrNumber = new(null);

    public static IReadOnlyList<ExpressionFunction> All { get; } =
    [
        new("min", "min(a, b, ...)", "The smallest of two or more numbers.", ExprType.Number, [Number, Number], Repeats: true),
        new("max", "max(a, b, ...)", "The largest of two or more numbers.", ExprType.Number, [Number, Number], Repeats: true),
        new("floor", "floor(x)", "x rounded down to a whole number.", ExprType.Number, [Number]),
        new("ceil", "ceil(x)", "x rounded up to a whole number.", ExprType.Number, [Number]),
        new("abs", "abs(x)", "x without its sign.", ExprType.Number, [Number]),
        new("roll", "roll(count, sides)", "Rolls count dice with the given number of sides and adds them; for counts that aren't fixed, like roll(self.level, 4).", ExprType.Number, [Number, Number]),
        new("random_below", "random_below(max)", "A whole number from 0 to max-1, each equally likely; max must be 1 or more, like random_below(self.skill) for a Wizardry skill-improvement roll.", ExprType.Number, [Number]),
        new("roll_keep", "roll_keep(count, sides, keep)", "Rolls count dice and adds the highest keep of them: roll_keep(4, 6, 3) is 4d6 dropping the lowest.", ExprType.Number, [Number, Number, Number]),
        new("roll_count", "roll_count(count, sides, at_least)", "Rolls count dice and counts the faces of at_least or more, for dice pools: roll_count(5, 10, 8).", ExprType.Number, [Number, Number, Number]),
        new("roll_explode", "roll_explode(count, sides, again)", "Rolls count dice and adds every face, where each face of again or more rolls another die too: roll_explode(1, 6, 6) is an open-ended d6. again must be 2 or more.", ExprType.Number, [Number, Number, Number]),
        new("roll_fudge", "roll_fudge(count)", "Rolls count Fudge dice, each -1, 0 or +1, and adds them: roll_fudge(4) is 4dF, -4 to +4.", ExprType.Number, [Number]),
        new("roll_pool", "roll_pool(count, sides, at_least, again, cancel)", "A dice pool: counts the faces of at_least or more, less the faces of cancel or lower, where each face of again or more rolls another die. Use again above sides for no rerolls and cancel 0 for none: roll_pool(5, 10, 8, 10, 0) rerolls tens; roll_pool(5, 10, 6, 11, 1) has ones cancel successes, so it can go below 0.", ExprType.Number, [Number, Number, Number, Number, Number]),
        new("class_min", "class_min(x)", "The smallest of x worked out once for each class self has, reading that class as class.id and class.level: class_min(table(thac0, class.id, class.level)) is the best attack table of a multi-classed character.", ExprType.Number, [Each(Number, Roots.Class)], Needs: Roots.Self, Reading: "goes over self's classes"),
        new("class_max", "class_max(x)", "The largest of x worked out once for each class self has (class.id, class.level).", ExprType.Number, [Each(Number, Roots.Class)], Needs: Roots.Self, Reading: "goes over self's classes"),
        new("class_sum", "class_sum(x)", "The total of x worked out once for each class self has (class.id, class.level).", ExprType.Number, [Each(Number, Roots.Class)], Needs: Roots.Self, Reading: "goes over self's classes"),
        new("class_level", "class_level(id)", "Self's current level in class id (0 if self does not have that class); works for single-class and multi-class characters: class_level('cleric') > 0.", ExprType.Number, [Text], Needs: Roots.Self, Reading: "reads self's classes"),
        new("equipped", "equipped(x)", "How many of the items self has equipped x holds for, reading each as item.id, item.kind, item.weight, item.cost, item.tag.<tag> and item.state.<key>: equipped(item.kind == 'shield') > 0 needs a shield, equipped(item.tag.fire_resist) > 0 checks for fire-warding gear.", ExprType.Number, [Each(Boolean, Roots.Item)], Needs: Roots.Self, Reading: "goes over self's equipment"),
        new("equipped_sum", "equipped_sum(x)", "The sum of numeric expression x over every item self has equipped, reading each as item.id, item.kind, item.weight, item.cost, item.tag.<tag> and item.state.<key>: equipped_sum(if item.kind == 'armour' then item.weight else 0) totals armour weight.", ExprType.Number, [Each(Number, Roots.Item)], Needs: Roots.Self, Reading: "goes over self's equipment"),
        new("carried", "carried(x)", "How many party-owned items x holds for, including carried inventory and members' equipment, but excluding absent characters. Reads each as item.id, item.kind, item.weight, item.cost, item.tag.<tag> and item.state.<key>: carried(item.id == 'dagger') > 0 tests possession, carried(item.tag.quest) > 0 checks tagged items. Available in campaign expressions.", ExprType.Number, [Each(Boolean, Roots.Item)], Needs: Roots.Campaign, Reading: "reads the party's items"),
        new("party_count", "party_count(x)", "How many active party members x holds for, reading each member as self: party_count(self.condition.water_walk) > 0 tests whether any member has a condition, party_count(self.tag.swimming) > 0 tests for a skill or tag. Available in campaign expressions.", ExprType.Number, [Each(Boolean, Roots.Self)], Needs: Roots.Campaign, Reading: "reads the active campaign party"),
        new("party_sum", "party_sum(x)", "The sum of numeric expression x over every active party member, reading each member as self (for example party_sum(if self.dead then 0 else self.max_hp + class_level('cleric') * 4)). Available in campaign expressions.", ExprType.Number, [Each(Number, Roots.Self)], Needs: Roots.Campaign, Reading: "reads the active campaign party"),
        new("balance", "balance(currency)", "How much of currency self carries (0 when none). Works in derived stats, character rules, and campaign expressions with self.", ExprType.Number, [Text], Needs: Roots.Self, Reading: "reads self's currency balances"),
        new("party_balance", "party_balance(currency)", "Total amount of currency carried across all active party members (0 when none). Available in campaign expressions.", ExprType.Number, [Text], Needs: Roots.Campaign, Reading: "reads the active campaign party's currency balances"),
        new("party_size", "party_size()", "The number of active members in the current campaign party. It is read when the expression is evaluated, so join and dismiss events are reflected immediately.", ExprType.Number, [], Needs: Roots.Campaign, Reading: "reads the active campaign party"),
        new("party_facing", "party_facing()", "The direction the active party is currently facing in a campaign area (\"north\", \"east\", \"south\", or \"west\").", ExprType.Text, [], Needs: Roots.Campaign, Reading: "reads the active campaign party facing"),
        new("character_present", "character_present(id[, area])", "True when the character stands in area (the current one when it is left out). A party member stands where the party does, and someone with a schedule where it has them now; someone taken off the map or fast asleep stands nowhere.", ExprType.Boolean, [Text, Text], Optional: 1, Needs: Roots.Campaign, Reading: "reads where characters are"),
        new("character_area", "character_area(id)", "The ID of the area the character is in, or \"\" when it is nowhere.", ExprType.Text, [Text], Needs: Roots.Campaign, Reading: "reads where characters are"),
        new("character_position", "character_position(id)", "The cell the character is in, as \"x,y\", or \"\" when it is nowhere.", ExprType.Text, [Text], Needs: Roots.Campaign, Reading: "reads where characters are"),
        new("character_x", "character_x(id)", "The X coordinate of the cell the character is in, or -1 when it is nowhere.", ExprType.Number, [Text], Needs: Roots.Campaign, Reading: "reads where characters are"),
        new("character_y", "character_y(id)", "The Y coordinate of the cell the character is in, or -1 when it is nowhere.", ExprType.Number, [Text], Needs: Roots.Campaign, Reading: "reads where characters are"),
        new("owner_of", "owner_of(target)", "Who owns a world object, door, character or cell in the current area (\"object:<id>\", \"door:<id>\", \"character:<id>\", \"cell:<x>,<y>\", or bare \"<id>\"), or \"none\" when unowned. Available in campaign expressions.", ExprType.Text, [Text], Needs: Roots.Campaign, Reading: "reads world ownership"),
        new("owned_by_party", "owned_by_party(target)", "True when owner_of(target) is \"party\". Available in campaign expressions.", ExprType.Boolean, [Text], Needs: Roots.Campaign, Reading: "reads world ownership"),
        new("owned_by_faction", "owned_by_faction(target, faction)", "True when owner_of(target) matches \"faction:<faction>\" or \"<faction>\". Available in campaign expressions.", ExprType.Boolean, [Text, Text], Needs: Roots.Campaign, Reading: "reads world ownership"),
        new("witnesses", "witnesses(radius[, los])", "How many aware people outside the party are within radius cells of it, counted in steps on a grid (and in line of sight when los is omitted or true). Available in campaign expressions.", ExprType.Number, [Number, Boolean], Optional: 1, Needs: Roots.Campaign, Reading: "reads campaign area witnesses"),
        new("in_sight", "in_sight(id)", "True when the character stands by itself in the current area, is aware, and has a clear line of sight to the party.", ExprType.Boolean, [Text], Needs: Roots.Campaign, Reading: "reads who can see the party"),
        new("memory", "memory(who, key)", "The number a character (by ID) or a faction (\"faction:<id>\") remembers under key, or 0. set_memory and an observe event's witness_state write it.", ExprType.Number, [Text, Text], Needs: Roots.Campaign, Reading: "reads what characters and factions remember"),
        new("memory_flag", "memory_flag(who, key)", "Whether a character or faction remembers true under key.", ExprType.Boolean, [Text, Text], Needs: Roots.Campaign, Reading: "reads what characters and factions remember"),
        new("memory_note", "memory_note(who, key)", "The text a character or faction remembers under key, or \"\".", ExprType.Text, [Text, Text], Needs: Roots.Campaign, Reading: "reads what characters and factions remember"),
        new("fault_count", "fault_count([filter])", "Total persisted witnessed faults across the campaign (optionally filtered by fault kind, owner, or the ID of whoever it was done to). Available in campaign expressions.", ExprType.Number, [Text], Optional: 1, Needs: Roots.Campaign, Reading: "reads campaign faults"),
        new("speaker_id", "speaker_id()", "Persistent speaker ID of the active conversation (the character's ID, or \"\" outside a conversation). Available in campaign expressions.", ExprType.Text, [], Needs: Roots.Campaign, Reading: "reads active speaker context"),
        new("speaker_faction", "speaker_faction()", "Faction ID of the active speaker (or \"\" when none). Available in campaign expressions.", ExprType.Text, [], Needs: Roots.Campaign, Reading: "reads active speaker context"),
        new("speaker_party", "speaker_party()", "ID of the party the active speaker is in (or \"\" when in none). Available in campaign expressions.", ExprType.Text, [], Needs: Roots.Campaign, Reading: "reads active speaker context"),
        new("speaker_attitude", "speaker_attitude([speaker_id])", "Persisted numeric attitude of speaker_id (or the active speaker when omitted; 0 when unset). Available in campaign expressions.", ExprType.Number, [Text], Optional: 1, Needs: Roots.Campaign, Reading: "reads persisted speaker attitude"),
        new("topic_asked", "topic_asked(topic[, speaker_id])", "True if topic was previously asked of speaker_id (or the active speaker when omitted). Available in campaign expressions.", ExprType.Boolean, [Text, Text], Optional: 1, Needs: Roots.Campaign, Reading: "reads per-speaker topic memory"),
        new("topic_known", "topic_known(topic)", "True if topic is in the party's campaign-wide known dialogue topics. Available in campaign expressions.", ExprType.Boolean, [Text], Needs: Roots.Campaign, Reading: "reads known dialogue topics"),
        new("tile_at", "tile_at(x, y[, area])", "Single-character glyph of the current tilemap cell at [x, y] in area (or the current area when omitted), honoring runtime set_tile mutations (\"\" if out of bounds or non-tilemap). Available in campaign expressions.", ExprType.Text, [Number, Number, Text], Optional: 1, Needs: Roots.Campaign, Reading: "reads grid cells"),
        new("tile_name_at", "tile_name_at(x, y[, area])", "Display name of the current tilemap cell at [x, y] in area (or the current area when omitted), honoring runtime set_tile mutations (\"\" if out of bounds or non-tilemap). Available in campaign expressions.", ExprType.Text, [Number, Number, Text], Optional: 1, Needs: Roots.Campaign, Reading: "reads grid cells"),
        new("tile_at_dir", "tile_at_dir(direction[, distance])", "Single-character glyph of the current tilemap cell distance steps (default 1) from the party in direction (\"north\", \"east\", \"south\", \"west\", \"facing\", \"back\", \"left\", \"right\", or \"here\"), honoring runtime set_tile mutations. Available in campaign expressions.", ExprType.Text, [Text, Number], Optional: 1, Needs: Roots.Campaign, Reading: "reads tilemap cells"),
        new("tile_name_at_dir", "tile_name_at_dir(direction[, distance])", "Display name of the current tilemap cell distance steps (default 1) from the party in direction, honoring runtime set_tile mutations. Available in campaign expressions.", ExprType.Text, [Text, Number], Optional: 1, Needs: Roots.Campaign, Reading: "reads tilemap cells"),
        new("object_at", "object_at(x, y[, area])", "ID of the blocking (or first) active board object covering [x, y] in area (or the current area when omitted), or \"\" if none. Available in campaign expressions.", ExprType.Text, [Number, Number, Text], Optional: 1, Needs: Roots.Campaign, Reading: "reads grid cells"),
        new("object_kind_at", "object_kind_at(x, y[, area])", "Logical kind of the blocking (or first) active board object covering [x, y] in area (or the current area when omitted), or \"\" if none. Available in campaign expressions.", ExprType.Text, [Number, Number, Text], Optional: 1, Needs: Roots.Campaign, Reading: "reads grid cells"),
        new("object_has_tag", "object_has_tag(id, tag[, area])", "True if active board object id in area (or current area) carries tag. Available in campaign expressions.", ExprType.Boolean, [Text, Text, Text], Optional: 1, Needs: Roots.Campaign, Reading: "reads board objects"),
        new("object_state", "object_state(id, key[, area])", "String state value key on active board object id in area (or current area), or \"\" if unset. Available in campaign expressions.", ExprType.Text, [Text, Text, Text], Optional: 1, Needs: Roots.Campaign, Reading: "reads board objects"),
        new("attached_count", "attached_count()", "Number of board objects currently attached/carried by the party in the current area. Available in campaign expressions.", ExprType.Number, [], Needs: Roots.Campaign, Reading: "reads carried board objects"),
        new("is_attached", "is_attached(id)", "True if board object id is currently attached/carried by the party in the current area. Available in campaign expressions.", ExprType.Boolean, [Text], Needs: Roots.Campaign, Reading: "reads carried board objects"),
        new("has_group", "has_group(kind_or_tag, min_size[, area])", "True if a 4-connected group of at least min_size active board objects matching kind_or_tag exists in area (or current area); multi-cell footprints count once. Available in campaign expressions.", ExprType.Boolean, [Text, Number, Text], Optional: 1, Needs: Roots.Campaign, Reading: "reads board groups"),
        new("group_count", "group_count(kind_or_tag[, min_size[, area]])", "Number of 4-connected groups of active board objects matching kind_or_tag with at least min_size objects (default 1) in area (or current area). Available in campaign expressions.", ExprType.Number, [Text, Number, Text], Optional: 2, Needs: Roots.Campaign, Reading: "reads board groups"),
        new("largest_group", "largest_group(kind_or_tag[, area])", "Object count of the largest 4-connected group matching kind_or_tag in area (or current area; 0 if none). Available in campaign expressions.", ExprType.Number, [Text, Text], Optional: 1, Needs: Roots.Campaign, Reading: "reads board groups"),
        new("behavior_state", "behavior_state(id)", "The name of what the character is doing, from its behavior's initial_state or set_behavior (\"default\" when nothing says).", ExprType.Text, [Text], Needs: Roots.Campaign, Reading: "reads what characters are doing"),
        new("balance_at", "balance_at(place, currency)", "The money at a place, \"character:<id>\" or \"object:<area>@<id>\", such as a shop's till (0 when there is none).", ExprType.Number, [Text, Text], Needs: Roots.Campaign, Reading: "reads the money people and objects have"),
        new("character_has_tag", "character_has_tag(id, tag)", "True when the character has the tag, from its definition or set_character_tag.", ExprType.Boolean, [Text, Text], Needs: Roots.Campaign, Reading: "reads character tags"),
        new("script_state", "script_state(module_id, field)", "Reads a module script's declared state field as text (converting numbers/booleans to text, or \"\" when unset). Ideal for campaign.hud readouts and text expressions.", ExprType.Text, [Text, Text], Needs: Roots.Campaign, Reading: "reads module script state"),
        new("script_number", "script_number(module_id, field)", "Reads a numeric module script state field (0 when unset or non-numeric). Available in campaign expressions.", ExprType.Number, [Text, Text], Needs: Roots.Campaign, Reading: "reads module script state"),
        new("script_flag", "script_flag(module_id, field)", "Reads a boolean module script state field (false when unset or non-boolean). Available in campaign expressions.", ExprType.Boolean, [Text, Text], Needs: Roots.Campaign, Reading: "reads module script state"),
        new("map_get", "map_get(scope, map, key[, default])", "Reads a signed numeric value from a persistent scoped keyed map (\"campaign\", \"area\", \"area:<id>\", \"faction:<id>\", \"character\", \"character:<id>\", or \"auto\"), returning default (or 0) when unset. Accepts text or number keys. Available in campaign expressions.", ExprType.Number, [Text, Text, TextOrNumber, Number], Optional: 1, Needs: Roots.Campaign, Reading: "reads persistent campaign keyed state"),
        new("map_has", "map_has(scope, map, key)", "True when key (text or number) exists in a persistent scoped keyed map. Available in campaign expressions.", ExprType.Boolean, [Text, Text, TextOrNumber], Needs: Roots.Campaign, Reading: "reads persistent campaign keyed state"),
        new("map_count", "map_count(scope, map)", "Number of entries in a persistent scoped keyed map. Available in campaign expressions.", ExprType.Number, [Text, Text], Needs: Roots.Campaign, Reading: "reads persistent campaign keyed state"),
        new("bit_test", "bit_test(scope, bitset, index)", "True when non-negative integer bit index is set in a persistent scoped bitset. Available in campaign expressions.", ExprType.Boolean, [Text, Text, Number], Needs: Roots.Campaign, Reading: "reads persistent campaign keyed state"),
        new("bit_count", "bit_count(scope, bitset)", "Number of set bits in a persistent scoped bitset. Available in campaign expressions.", ExprType.Number, [Text, Text], Needs: Roots.Campaign, Reading: "reads persistent campaign keyed state"),
        new("bit_first", "bit_first(scope, bitset)", "Lowest set bit index in a persistent scoped bitset, or -1 if empty. Available in campaign expressions.", ExprType.Number, [Text, Text], Needs: Roots.Campaign, Reading: "reads persistent campaign keyed state"),
        new("spell_slots", "spell_slots(level)", "Spells per day of a spell level that self's classes give at their levels (their spell_slots), added over its classes: the maximum for a track of spell slots.", ExprType.Number, [Number], Needs: Roots.Self, Reading: "reads self's classes"),
        new("skill_level", "skill_level(id)", "The current ranked skill level of skill id on self (0 when unlearned): skill_level('sword') >= 4.", ExprType.Number, [Text], Needs: Roots.Self, Reading: "reads self's ranked skills"),
        new("skill_tier", "skill_tier(id)", "The current ranked skill mastery tier rank of skill id on self (0 when unlearned, 1 Normal, 2 Expert, 3 Master, 4 Grandmaster): skill_tier('sword') >= 3.", ExprType.Number, [Text], Needs: Roots.Self, Reading: "reads self's ranked skills"),
        new("pool_current", "pool_current(pool)", "The current value of a named resource pool on self (0 when absent): pool_current('fire') >= 4.", ExprType.Number, [Text], Needs: Roots.Self, Reading: "reads self's resource pools"),
        new("pool_max", "pool_max(pool)", "The maximum value of a named resource pool on self (0 when absent): pool_max('fire') > 0.", ExprType.Number, [Text], Needs: Roots.Self, Reading: "reads self's resource pools"),

        // Checked against the table it names: its keys and value have the types the table declares.
        new("table", "table(id, key, ...)", "Looks up a table definition by its keys; gives the table's value type.", null, [TextOrNumber, TextOrNumber], Repeats: true),
    ];

    private static readonly Dictionary<string, ExpressionFunction> ByName = All.ToDictionary(function => function.Name, StringComparer.Ordinal);

    public static ExpressionFunction? Find(string name) => ByName.GetValueOrDefault(name);

    private static ExpressionArgument Each(ExpressionArgument argument, Roots inside) => argument with { Inside = inside };
}
