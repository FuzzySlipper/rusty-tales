namespace RustyTales.Core.Expressions;

/// <summary>A function expressions can call.</summary>
public sealed record ExpressionFunction(string Name, string Signature, string Description, int MinArguments, int MaxArguments)
{
    public string ArgumentCountText => MinArguments == MaxArguments
        ? $"{MinArguments} argument{(MinArguments == 1 ? "" : "s")}"
        : MaxArguments == int.MaxValue ? $"{MinArguments} or more arguments" : $"{MinArguments} to {MaxArguments} arguments";
}

public static class ExpressionFunctions
{
    public static IReadOnlyList<ExpressionFunction> All { get; } =
    [
        new("min", "min(a, b, ...)", "The smallest of two or more numbers.", 2, int.MaxValue),
        new("max", "max(a, b, ...)", "The largest of two or more numbers.", 2, int.MaxValue),
        new("floor", "floor(x)", "x rounded down to a whole number.", 1, 1),
        new("ceil", "ceil(x)", "x rounded up to a whole number.", 1, 1),
        new("abs", "abs(x)", "x without its sign.", 1, 1),
        new("roll", "roll(count, sides)", "Rolls count dice with the given number of sides and adds them; for counts that aren't fixed, like roll(self.level, 4).", 2, 2),
        new("random_below", "random_below(max)", "A whole number from 0 to max-1, each equally likely; max must be 1 or more, like random_below(self.skill) for a Wizardry skill-improvement roll.", 1, 1),
        new("roll_keep", "roll_keep(count, sides, keep)", "Rolls count dice and adds the highest keep of them: roll_keep(4, 6, 3) is 4d6 dropping the lowest.", 3, 3),
        new("roll_count", "roll_count(count, sides, at_least)", "Rolls count dice and counts the faces of at_least or more, for dice pools: roll_count(5, 10, 8).", 3, 3),
        new("roll_explode", "roll_explode(count, sides, again)", "Rolls count dice and adds every face, where each face of again or more rolls another die too: roll_explode(1, 6, 6) is an open-ended d6. again must be 2 or more.", 3, 3),
        new("roll_fudge", "roll_fudge(count)", "Rolls count Fudge dice, each -1, 0 or +1, and adds them: roll_fudge(4) is 4dF, -4 to +4.", 1, 1),
        new("roll_pool", "roll_pool(count, sides, at_least, again, cancel)", "A dice pool: counts the faces of at_least or more, less the faces of cancel or lower, where each face of again or more rolls another die. Use again above sides for no rerolls and cancel 0 for none: roll_pool(5, 10, 8, 10, 0) rerolls tens; roll_pool(5, 10, 6, 11, 1) has ones cancel successes, so it can go below 0.", 5, 5),
        new("class_min", "class_min(x)", "The smallest of x worked out once for each class self has, reading that class as class.id and class.level: class_min(table(thac0, class.id, class.level)) is the best attack table of a multi-classed character.", 1, 1),
        new("class_max", "class_max(x)", "The largest of x worked out once for each class self has (class.id, class.level).", 1, 1),
        new("class_sum", "class_sum(x)", "The total of x worked out once for each class self has (class.id, class.level).", 1, 1),
        new("equipped", "equipped(x)", "How many of the items self has equipped x holds for, reading each as item.id, item.kind, item.weight, item.cost, item.tag.<tag> and item.state.<key>: equipped(item.kind == 'shield') > 0 needs a shield, equipped(item.tag.fire_resist) > 0 checks for fire-warding gear.", 1, 1),
        new("equipped_sum", "equipped_sum(x)", "The sum of numeric expression x over every item self has equipped, reading each as item.id, item.kind, item.weight, item.cost, item.tag.<tag> and item.state.<key>: equipped_sum(if item.kind == 'armour' then item.weight else 0) totals armour weight.", 1, 1),
        new("carried", "carried(x)", "How many party-owned items x holds for, including carried inventory and members' equipment, but excluding absent NPCs. Reads each as item.id, item.kind, item.weight, item.cost, item.tag.<tag> and item.state.<key>: carried(item.id == 'dagger') > 0 tests possession, carried(item.tag.quest) > 0 checks tagged items. Available in campaign expressions.", 1, 1),
        new("party_count", "party_count(x)", "How many active party members x holds for, reading each member as self: party_count(self.condition.water_walk) > 0 tests whether any member has a condition, party_count(self.tag.swimming) > 0 tests for a skill or tag. Available in campaign expressions.", 1, 1),
        new("party_size", "party_size()", "The number of active members in the current campaign party. It is read when the expression is evaluated, so join and dismiss events are reflected immediately.", 0, 0),
        new("party_facing", "party_facing()", "The direction the active party is currently facing in a campaign area (\"north\", \"east\", \"south\", or \"west\").", 0, 0),
        new("actor_present", "actor_present(id[, area])", "True when actor id is currently present in area (or the current area when area is omitted), following active cross-area schedules and returning false when absent or sleeping. Available in campaign expressions.", 1, 2),
        new("actor_area", "actor_area(id)", "The ID of the area where actor id is currently present (following active cross-area schedules), or \"\" when absent or sleeping. Available in campaign expressions.", 1, 1),
        new("actor_position", "actor_position(id)", "The current cell of actor id as \"x,y\" (following active cross-area schedules), or \"\" when absent or sleeping. Available in campaign expressions.", 1, 1),
        new("actor_x", "actor_x(id)", "The current cell X coordinate of actor id, or -1 when absent or sleeping. Available in campaign expressions.", 1, 1),
        new("actor_y", "actor_y(id)", "The current cell Y coordinate of actor id, or -1 when absent or sleeping. Available in campaign expressions.", 1, 1),
        new("owner_of", "owner_of(target)", "The owner string of a world object, door, actor or cell in the current area (\"object:<id>\", \"door:<id>\", \"actor:<id>\", \"cell:<x>,<y>\", or bare \"<id>\"), or \"none\" when unowned. Available in campaign expressions.", 1, 1),
        new("owned_by_party", "owned_by_party(target)", "True when owner_of(target) is \"party\". Available in campaign expressions.", 1, 1),
        new("owned_by_faction", "owned_by_faction(target, faction)", "True when owner_of(target) matches \"faction:<faction>\" or \"<faction>\". Available in campaign expressions.", 2, 2),
        new("witnesses", "witnesses(radius[, los])", "Number of currently present, aware actors in the current area within Manhattan distance radius of the party (and in line of sight when los is omitted or true). Available in campaign expressions.", 1, 2),
        new("in_sight", "in_sight(actor_id)", "True when actor_id is currently present, aware, and has unobstructed line of sight to the party in the current area. Available in campaign expressions.", 1, 1),
        new("actor_state", "actor_state(actor_or_faction, key)", "Reads a persistent numeric per-actor or per-faction memory value (0 when unset). Available in campaign expressions.", 2, 2),
        new("actor_flag", "actor_flag(actor_or_faction, key)", "Reads a persistent boolean per-actor or per-faction memory flag (false when unset). Available in campaign expressions.", 2, 2),
        new("actor_note", "actor_note(actor_or_faction, key)", "Reads a persistent text per-actor or per-faction memory value (\"\" when unset). Available in campaign expressions.", 2, 2),
        new("fault_count", "fault_count([filter])", "Total persisted witnessed faults across the campaign (optionally filtered by fault kind, owner, or subject actor ID). Available in campaign expressions.", 0, 1),
        new("speaker_id", "speaker_id()", "Persistent speaker ID of the active conversation (actor ID or roaming party ID, or \"\" outside a conversation). Available in campaign expressions.", 0, 0),
        new("speaker_faction", "speaker_faction()", "Faction ID of the active speaker (or \"\" when none). Available in campaign expressions.", 0, 0),
        new("speaker_roaming_party", "speaker_roaming_party()", "Roaming party ID of the active speaker (or \"\" when not a roaming party). Available in campaign expressions.", 0, 0),
        new("speaker_attitude", "speaker_attitude([speaker_id])", "Persisted numeric attitude of speaker_id (or the active speaker when omitted; 0 when unset). Available in campaign expressions.", 0, 1),
        new("topic_asked", "topic_asked(topic[, speaker_id])", "True if topic was previously asked of speaker_id (or the active speaker when omitted). Available in campaign expressions.", 1, 2),
        new("topic_known", "topic_known(topic)", "True if topic is in the party's campaign-wide known dialogue topics. Available in campaign expressions.", 1, 1),
        new("tile_at", "tile_at(x, y[, area])", "Single-character glyph of the current tilemap cell at [x, y] in area (or the current area when omitted), honoring runtime set_tile mutations (\"\" if out of bounds or non-tilemap). Available in campaign expressions.", 2, 3),
        new("tile_name_at", "tile_name_at(x, y[, area])", "Display name of the current tilemap cell at [x, y] in area (or the current area when omitted), honoring runtime set_tile mutations (\"\" if out of bounds or non-tilemap). Available in campaign expressions.", 2, 3),
        new("tile_at_dir", "tile_at_dir(direction[, distance])", "Single-character glyph of the current tilemap cell distance steps (default 1) from the party in direction (\"north\", \"east\", \"south\", \"west\", \"facing\", \"back\", \"left\", \"right\", or \"here\"), honoring runtime set_tile mutations. Available in campaign expressions.", 1, 2),
        new("tile_name_at_dir", "tile_name_at_dir(direction[, distance])", "Display name of the current tilemap cell distance steps (default 1) from the party in direction, honoring runtime set_tile mutations. Available in campaign expressions.", 1, 2),
        new("object_at", "object_at(x, y[, area])", "ID of the blocking (or first) active board object covering [x, y] in area (or the current area when omitted), or \"\" if none. Available in campaign expressions.", 2, 3),
        new("object_kind_at", "object_kind_at(x, y[, area])", "Logical kind of the blocking (or first) active board object covering [x, y] in area (or the current area when omitted), or \"\" if none. Available in campaign expressions.", 2, 3),
        new("object_has_tag", "object_has_tag(id, tag[, area])", "True if active board object id in area (or current area) carries tag. Available in campaign expressions.", 2, 3),
        new("object_state", "object_state(id, key[, area])", "String state value key on active board object id in area (or current area), or \"\" if unset. Available in campaign expressions.", 2, 3),
        new("attached_count", "attached_count()", "Number of board objects currently attached/carried by the party in the current area. Available in campaign expressions.", 0, 0),
        new("is_attached", "is_attached(id)", "True if board object id is currently attached/carried by the party in the current area. Available in campaign expressions.", 1, 1),
        new("has_group", "has_group(kind_or_tag, min_size[, area])", "True if a 4-connected group of at least min_size active board objects matching kind_or_tag exists in area (or current area); multi-cell footprints count once. Available in campaign expressions.", 2, 3),
        new("group_count", "group_count(kind_or_tag[, min_size[, area]])", "Number of 4-connected groups of active board objects matching kind_or_tag with at least min_size objects (default 1) in area (or current area). Available in campaign expressions.", 1, 3),
        new("largest_group", "largest_group(kind_or_tag[, area])", "Object count of the largest 4-connected group matching kind_or_tag in area (or current area; 0 if none). Available in campaign expressions.", 1, 2),
        new("actor_behavior_state", "actor_behavior_state(actor_id[, area])", "Current persisted behavior state name of actor_id in area (or current area; \"default\" when unset). Available in campaign expressions.", 1, 2),
        new("actor_has_tag", "actor_has_tag(actor_id, tag[, area])", "True if area actor actor_id in area (or current area) carries tag (authored on area.actors[].tags or added via set_actor_state). Available in campaign expressions.", 2, 3),
        new("script_state", "script_state(module_id, field)", "Reads a module script's declared state field as text (converting numbers/booleans to text, or \"\" when unset). Ideal for campaign.hud readouts and text expressions.", 2, 2),
        new("script_number", "script_number(module_id, field)", "Reads a numeric module script state field (0 when unset or non-numeric). Available in campaign expressions.", 2, 2),
        new("script_flag", "script_flag(module_id, field)", "Reads a boolean module script state field (false when unset or non-boolean). Available in campaign expressions.", 2, 2),
        new("map_get", "map_get(scope, map, key[, default])", "Reads a signed numeric value from a persistent scoped keyed map (\"campaign\", \"area\", \"area:<id>\", \"faction:<id>\", \"character\", \"character:<id>\", or \"auto\"), returning default (or 0) when unset. Accepts text or number keys. Available in campaign expressions.", 3, 4),
        new("map_has", "map_has(scope, map, key)", "True when key (text or number) exists in a persistent scoped keyed map. Available in campaign expressions.", 3, 3),
        new("map_count", "map_count(scope, map)", "Number of entries in a persistent scoped keyed map. Available in campaign expressions.", 2, 2),
        new("bit_test", "bit_test(scope, bitset, index)", "True when non-negative integer bit index is set in a persistent scoped bitset. Available in campaign expressions.", 3, 3),
        new("bit_count", "bit_count(scope, bitset)", "Number of set bits in a persistent scoped bitset. Available in campaign expressions.", 2, 2),
        new("bit_first", "bit_first(scope, bitset)", "Lowest set bit index in a persistent scoped bitset, or -1 if empty. Available in campaign expressions.", 2, 2),
        new("spell_slots", "spell_slots(level)", "Spells per day of a spell level that self's classes give at their levels (their spell_slots), added over its classes: the maximum for a track of spell slots.", 1, 1),
        new("skill_level", "skill_level(id)", "The current ranked skill level of skill id on self (0 when unlearned): skill_level('sword') >= 4.", 1, 1),
        new("skill_tier", "skill_tier(id)", "The current ranked skill mastery tier rank of skill id on self (0 when unlearned, 1 Normal, 2 Expert, 3 Master, 4 Grandmaster): skill_tier('sword') >= 3.", 1, 1),
        new("pool_current", "pool_current(pool)", "The current value of a named resource pool on self (0 when absent): pool_current('fire') >= 4.", 1, 1),
        new("pool_max", "pool_max(pool)", "The maximum value of a named resource pool on self (0 when absent): pool_max('fire') > 0.", 1, 1),
        new("table", "table(id, key, ...)", "Looks up a table definition by its keys; gives the table's value type.", 2, int.MaxValue),
    ];

    public static ExpressionFunction? Find(string name) => All.FirstOrDefault(function => function.Name == name);
}
