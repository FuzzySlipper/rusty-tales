using System.Text.Json;
using RustyTales.Core.Conditions;
using RustyTales.Core.Definitions;
using RustyTales.Kernel.Definitions;

namespace RustyTales.Core.Rules;

/// <summary>A creature's value on one track; <see cref="Max"/> is its own maximum when the track doesn't compute one.</summary>
public sealed class TrackValue
{
    public decimal? Current { get; set; }

    public decimal? Max { get; set; }
}

/// <summary>
/// A creature expressions can read: a character (classes, race, level and
/// attributes) or a character definition, plus any conditions and equipment it has.
/// </summary>
public sealed class Creature
{
    /// <param name="durable">
    /// The tracks, conditions and timers it acts on: a party member's or hostile
    /// pack member's own, so changes last, or (by default) a fresh one.
    /// </param>
    public Creature(string label, Combat.DurableCombatantState? durable = null)
    {
        Label = label;
        Durable = durable ?? new Combat.DurableCombatantState();
    }

    /// <summary>The state this creature carries between fights: tracks, conditions, their values and timers, casts left.</summary>
    public Combat.DurableCombatantState Durable { get; }

    /// <summary>How the creature is named in messages: "self" or "target".</summary>
    public string Label { get; internal set; }

    /// <summary>Stable character identity when this creature represents a <see cref="Characters.Character"/> (readable as <c>self.id</c>).</summary>
    public string? CharacterId { get; set; }

    /// <summary>What expressions read as class: its first class, or the one it acts as.</summary>
    public Definition? Class { get; set; }

    public Definition? Race { get; set; }

    public Definition? Template { get; set; }

    /// <summary>What expressions read as level: its total over its classes, or the one it acts at.</summary>
    public int? Level { get; set; }

    /// <summary>The creature's level in each of its classes, in the order taken; each class's modifiers apply at that level.</summary>
    public Dictionary<Definition, int> ClassLevels { get; } = [];

    /// <summary>Where the creature stands on the combat field, in a fight that has one.</summary>
    public Combat.Cell? Position { get; set; }

    /// <summary>Tactical footprint width in combat grid cells (minimum 1; defaults to 1).</summary>
    public int FootprintWidth { get; set; } = 1;

    /// <summary>Tactical footprint height in combat grid cells (minimum 1; defaults to 1).</summary>
    public int FootprintHeight { get; set; } = 1;

    /// <summary>All combat cells occupied by this creature when anchored at <paramref name="anchor"/>.</summary>
    public IEnumerable<Combat.Cell> OccupiedCells(Combat.Cell anchor)
    {
        int w = Math.Max(1, FootprintWidth);
        int h = Math.Max(1, FootprintHeight);
        for (int dy = 0; dy < h; dy++)
        {
            for (int dx = 0; dx < w; dx++)
            {
                yield return new Combat.Cell(anchor.X + dx, anchor.Y + dy, anchor.Floor);
            }
        }
    }

    /// <summary>All combat cells currently occupied by this creature, or empty when unplaced.</summary>
    public IEnumerable<Combat.Cell> OccupiedCells() =>
        Position is Combat.Cell pos ? OccupiedCells(pos) : [];

    /// <summary>
    /// The line a combatant stands on in its side's board in a turn-based fight with boards,
    /// counted back from the leading line (1); read as self.row / target.row. 1 without boards.
    /// </summary>
    public int Row { get; set; } = 1;

    /// <summary>
    /// How many members of its side still in the fight stand straight ahead of it on its
    /// side's board (the line cast forward); read as self.depth / target.depth. 0 without boards.
    /// </summary>
    public int Depth { get; set; }

    /// <summary>Encounter group index on its side (0, 1, ...); read as self.group / target.group.</summary>
    public int Group { get; set; }

    /// <summary>Character age in years (0 when unset); read as self.age / target.age.</summary>
    public int Age { get; set; }

    /// <summary>Total weight of unequipped pack items carried by this creature (0 for an empty pack); read as self.pack_weight.</summary>
    public decimal PackWeight { get; set; }

    /// <summary>Total weight of equipped items (including container contents) on this creature; read as self.equipped_weight.</summary>
    public decimal EquippedWeight => Equipment.Copies.Sum(copy => copy.TotalWeight);

    /// <summary>Total carried item weight (equipped + pack); evaluator adds currency weight for self.carried_weight.</summary>
    public decimal CarriedWeight => EquippedWeight + PackWeight;

    /// <summary>Money carried by this creature by local currency ID; read by balance(currency) and currency weight.</summary>
    public Dictionary<string, decimal> Balances { get; } = new(StringComparer.Ordinal);

    /// <summary>Per-character ranked skills keyed by local skill ID; read by skill_level(id) and skill_tier(id).</summary>
    public Dictionary<string, Characters.RankedSkill> RankedSkills { get; } = new(StringComparer.Ordinal);

    /// <summary>Per-character first-class string traits (such as gender or alignment), readable as <c>self.trait.&lt;id&gt;</c> / <c>target.trait.&lt;id&gt;</c>.</summary>
    public Dictionary<string, string> Traits { get; } = new(StringComparer.Ordinal);

    /// <summary>Named dynamic resource pools carried on this creature (backed by <see cref="Durable"/>).</summary>
    public SortedDictionary<string, Combat.ResourcePoolValue> Pools => Durable.Pools;

    /// <summary>Reads an item definition's authored weight (0 when absent).</summary>
    public static decimal WeightOf(Definition item) =>
        item.Json.TryGetProperty("weight", out JsonElement w) && w.ValueKind == JsonValueKind.Number
            ? w.GetDecimal()
            : 0m;

    /// <summary>How many classes a character advances in (self.classes); without a value, its number of classes.</summary>
    public int? AdvancingClasses { get; set; }

    /// <summary>The highest level of a class the character left by changing class (self.former_level), or 0.</summary>
    public int FormerLevel { get; set; }

    /// <summary>
    /// A character's levels as (class, level in that class): each one's
    /// hp_bonus adds to the level track's own maximum, as the creature is now.
    /// Characters bring their maximum whole, so they have none.
    /// </summary>
    public List<(Definition Class, int ClassLevel)> LevelsTaken { get; } = [];

    /// <summary>Track values by track ID.</summary>
    public Dictionary<string, TrackValue> Tracks => Durable.Tracks;

    public TrackValue Track(string id)
    {
        if (!Tracks.TryGetValue(id, out TrackValue? value))
        {
            value = new TrackValue();
            Tracks[id] = value;
        }

        return value;
    }

    /// <summary>Attribute scores and stat values given directly; they replace computed values.</summary>
    public Dictionary<string, decimal> Values { get; } = [];

    /// <summary>Persistent character advancement bonuses added after authored modifiers.</summary>
    public Dictionary<string, decimal> AdvancementBonuses { get; } = [];

    /// <summary>Runtime stat and check modifiers <c>set_modifier</c> put on the character, keyed by source tag.</summary>
    public List<KeyedModifier> KeyedModifiers { get; } = [];

    public ConditionSet ActiveConditions => Durable.ActiveConditions;

    public IReadOnlyList<Definition> Conditions => Durable.Conditions;

    /// <summary>Transient values for an instant condition while its <c>on_apply</c> runs (never persisted).</summary>
    internal Dictionary<Definition, Dictionary<string, decimal>> InstantConditionValues { get; } = [];

    /// <summary>How many times the creature has rolled each check (by ID) since its latest turn began, read as self.rolled.&lt;check&gt;.</summary>
    public Dictionary<string, int> Rolled { get; } = [];

    /// <summary>A character's chosen features, repeats included.</summary>
    public List<Definition> Features { get; } = [];

    /// <summary>Equipped item copies; equipped() reads each copy's state.</summary>
    public Characters.ItemList Equipment { get; } = new();

    /// <summary>The definition, race, classes, features, conditions and equipment whose modifiers and tags apply to this creature.</summary>
    public IEnumerable<Definition> ModifierSources()
    {
        foreach ((Definition source, _) in ModifierEntries())
        {
            yield return source;
        }
    }

    /// <summary>
    /// Each modifier source paired with the equipped <see cref="Characters.ItemCopy"/> when the source
    /// comes from <see cref="Equipment"/>, so item modifiers can read per-copy <c>item.state.*</c>.
    /// </summary>
    public IEnumerable<(Definition Source, Characters.ItemCopy? Item)> ModifierEntries()
    {
        if (Template is not null)
        {
            yield return (Template, null);
        }

        if (Race is not null)
        {
            yield return (Race, null);
        }

        foreach (Definition characterClass in ClassLevels.Keys)
        {
            yield return (characterClass, null);
        }

        foreach (Definition feature in Features)
        {
            yield return (feature, null);
        }

        foreach (Definition condition in Conditions)
        {
            yield return (condition, null);
        }

        foreach (Characters.ItemCopy copy in Equipment.Copies)
        {
            yield return (copy.Item, copy);
        }
    }

    /// <summary>General-purpose string tags carried directly on this creature (for example from <see cref="Characters.Character.Tags"/>).</summary>
    public HashSet<string> Tags { get; } = new(StringComparer.Ordinal);

    /// <summary>Whether this creature carries <paramref name="tag"/> directly or through its race, classes, features, conditions or equipped items (including <c>wearer_tags</c>).</summary>
    public bool HasTag(RuleSet rules, string tag)
    {
        if (Tags.Contains(tag))
        {
            return true;
        }

        foreach (Definition source in ModifierSources())
        {
            // A character has its definition's tags as its own from when it was made, and may have lost some since.
            if (source != Template && rules.HasTag(source, tag))
            {
                return true;
            }
        }

        foreach (Characters.ItemCopy copy in Equipment.Copies)
        {
            if (HasWearerTag(copy.Item, tag))
            {
                return true;
            }
        }

        return Class is not null && !ClassLevels.ContainsKey(Class) && rules.HasTag(Class, tag);
    }

    internal static bool HasWearerTag(Definition item, string tag)
    {
        if (!item.Json.TryGetProperty("wearer_tags", out JsonElement tags) || tags.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        foreach (JsonElement entry in tags.EnumerateArray())
        {
            if (entry.ValueKind == JsonValueKind.String && string.Equals(entry.GetString(), tag, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Reads a creature description:
    /// <c>{ "character": "skeleton" }</c>,
    /// <c>{ "class": "fighter", "race": "dwarf", "level": 5, "str": 17, "conditions": [...], "equipment": [...] }</c> or
    /// <c>{ "classes": { "fighter": 3, "thief": 2 }, ... }</c> for several classes.
    /// Any other key is a stat value. Problems are added to <paramref name="errors"/>.
    /// </summary>
    public static Creature Read(JsonElement json, string label, RuleSet rules, List<string> errors)
    {
        Creature creature = new(label);
        if (json.ValueKind != JsonValueKind.Object)
        {
            errors.Add($"{label} must be a JSON object like {{ \"class\": \"fighter\", \"level\": 5 }}.");
            return creature;
        }

        if (json.TryGetProperty("character", out JsonElement template))
        {
            if (Find(rules, DefinitionTypes.Character, template, $"{label}.character", errors) is Definition found)
            {
                rules.Prototypes[found].WriteSheet(creature);
            }
        }

        if (json.TryGetProperty("classes", out _) && (json.TryGetProperty("class", out _) || json.TryGetProperty("level", out _)))
        {
            errors.Add($"{label} gives \"classes\" and \"class\" or \"level\"; use one. \"classes\" sets the class (the first) and the level (the total).");
            return creature;
        }

        foreach (JsonProperty property in json.EnumerateObject())
        {
            string at = $"{label}.{property.Name}";
            switch (property.Name)
            {
                case "character":
                    break;
                case "classes":
                    ReadClasses(rules, property.Value, at, creature, errors);
                    break;
                case "class":
                    creature.Class = Find(rules, DefinitionTypes.Class, property.Value, at, errors) ?? creature.Class;
                    break;
                case "race":
                    creature.Race = Find(rules, DefinitionTypes.Race, property.Value, at, errors);
                    break;
                case "level":
                    if (property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetInt32(out int level))
                    {
                        creature.Level = level;
                    }
                    else
                    {
                        errors.Add($"{at} must be a whole number.");
                    }

                    break;
                case "age":
                    if (property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetInt32(out int age) && age >= 0)
                    {
                        creature.Age = age;
                    }
                    else
                    {
                        errors.Add($"{at} must be a nonnegative whole number.");
                    }

                    break;
                case "pack_weight":
                    if (property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetDecimal(out decimal pw) && pw >= 0)
                    {
                        creature.PackWeight = pw;
                    }
                    else
                    {
                        errors.Add($"{at} must be a nonnegative number.");
                    }

                    break;
                case "balances":
                    if (property.Value.ValueKind == JsonValueKind.Object)
                    {
                        foreach (JsonProperty entry in property.Value.EnumerateObject())
                        {
                            if (entry.Value.ValueKind == JsonValueKind.Number && entry.Value.TryGetDecimal(out decimal bal) && bal >= 0)
                            {
                                string key = entry.Name[(entry.Name.IndexOf(':', StringComparison.Ordinal) + 1)..];
                                creature.Balances[key] = bal;
                            }
                            else
                            {
                                errors.Add($"{at}.{entry.Name} must be a nonnegative number.");
                            }
                        }
                    }
                    else
                    {
                        errors.Add($"{at} must be an object mapping currency IDs to nonnegative amounts.");
                    }

                    break;
                case var name when rules.TryTrack(name, out Definition? track, out bool maximum):
                    if (property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetDecimal(out decimal points))
                    {
                        if (maximum)
                        {
                            creature.Track(track!.Id).Max = points;
                        }
                        else
                        {
                            creature.Track(track!.Id).Current = points;
                        }
                    }
                    else
                    {
                        errors.Add($"{at} must be a number.");
                    }

                    break;
                case "conditions":
                    List<Definition> conditions = [];
                    ReadList(rules, DefinitionTypes.Condition, property.Value, at, conditions, errors);
                    foreach (Definition cond in conditions)
                    {
                        creature.ActiveConditions.Apply(cond);
                    }
                    break;
                case "features":
                    ReadList(rules, DefinitionTypes.Feature, property.Value, at, creature.Features, errors);
                    break;
                case "equipment":
                    List<Definition> equipment = [];
                    ReadList(rules, DefinitionTypes.Item, property.Value, at, equipment, errors);
                    creature.Equipment.AddRange(equipment);
                    break;
                default:
                    ReadStat(rules, property, at, creature, errors);
                    break;
            }
        }

        if (!json.TryGetProperty("classes", out _))
        {
            creature.ClassLevels.Clear();
            if (creature.Class is not null && creature.Level is int classLevel)
            {
                creature.ClassLevels[creature.Class] = classLevel;
            }
        }

        return creature;
    }

    private static void ReadClasses(RuleSet rules, JsonElement classes, string at, Creature creature, List<string> errors)
    {
        if (classes.ValueKind != JsonValueKind.Object || !classes.EnumerateObject().Any())
        {
            errors.Add($"{at} must be an object of class levels, like {{ \"fighter\": 3, \"thief\": 2 }}.");
            return;
        }

        creature.ClassLevels.Clear();
        foreach (JsonProperty entry in classes.EnumerateObject())
        {
            Definition? characterClass = rules.Find(DefinitionTypes.Class, entry.Name, out string? problem);
            if (characterClass is null)
            {
                errors.Add($"{at}.{entry.Name}: {problem}");
            }
            else if (entry.Value.ValueKind != JsonValueKind.Number || !entry.Value.TryGetInt32(out int level) || level < 1)
            {
                errors.Add($"{at}.{entry.Name} must be a level, a whole number 1 or more.");
            }
            else
            {
                creature.ClassLevels[characterClass] = level;
            }
        }

        creature.Class = creature.ClassLevels.Keys.FirstOrDefault();
        creature.Level = creature.ClassLevels.Count > 0 ? creature.ClassLevels.Values.Sum() : null;
    }

    private static void ReadStat(RuleSet rules, JsonProperty property, string at, Creature creature, List<string> errors)
    {
        if (!rules.Stats.TryGetValue(property.Name, out Stat? stat))
        {
            string stats = string.Join(", ", rules.Stats.Keys.Order(StringComparer.Ordinal));
            string tracks = string.Join(", ", rules.Tracks.Keys.SelectMany(id => new[] { id, $"max_{id}" }));
            errors.Add($"{at}: '{property.Name}' is not a stat, track or creature field. Fields: character, class, classes, race, level, features, conditions, equipment. Tracks: {tracks}. Stats: {stats}.");
        }
        else if (stat.Type != Kernel.Expressions.ExprType.Number)
        {
            errors.Add($"{at}: stat '{property.Name}' is {Kernel.Expressions.ExprTypes.Name(stat.Type)}; only number stats can be given values.");
        }
        else if (property.Value.ValueKind != JsonValueKind.Number || !property.Value.TryGetDecimal(out decimal value))
        {
            errors.Add($"{at} must be a number no larger than {decimal.MaxValue}.");
        }
        else
        {
            creature.Values[property.Name] = value;
        }
    }

    private static void ReadList(RuleSet rules, DefinitionType type, JsonElement value, string at, List<Definition> into, List<string> errors)
    {
        if (value.ValueKind != JsonValueKind.Array)
        {
            errors.Add($"{at} must be an array of {type.Name} IDs.");
            return;
        }

        int index = 0;
        foreach (JsonElement item in value.EnumerateArray())
        {
            Definition? found = Find(rules, type, item, $"{at}[{index}]", errors);
            if (found is not null)
            {
                into.Add(found);
            }

            index++;
        }
    }

    private static Definition? Find(RuleSet rules, DefinitionType type, JsonElement value, string at, List<string> errors)
    {
        if (value.ValueKind != JsonValueKind.String)
        {
            errors.Add($"{at} must be a {type.Name} ID.");
            return null;
        }

        Definition? found = rules.Find(type, value.GetString()!, out string? problem);
        if (found is null)
        {
            errors.Add($"{at}: {problem}");
        }

        return found;
    }
}
