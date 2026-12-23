using RustyTales.Core.Conditions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Combat;
using RustyTales.Core.Modules;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Modules;
using RustyTales.Sdk;
using RustyTales.Sdk.Presentation;

namespace RustyTales.Core.Characters;

/// <summary>A module the character was made under, recorded so it isn't loaded under a different set.</summary>
public sealed record ModuleStamp(string Id, ModuleVersion Version);

/// <summary>
/// How a character's figure looks: the sheet drawn instead of its class
/// figure's (a body type), when it names one, and the wardrobe choices it
/// wears by param, such as head "braided", and the colours it paints its
/// model's palette zones, such as primary "#5f6e44".
/// </summary>
public sealed record CharacterLook(Definition? Sprite, IReadOnlyDictionary<string, string> Choices, IReadOnlyDictionary<string, string>? Palette = null)
{
    /// <summary>Its palette, empty when it paints nothing.</summary>
    public IReadOnlyDictionary<string, string> Colors => Palette ?? FigurePalette.Empty;
}

/// <summary>
/// One character level: the class it was taken in, what the level track
/// gained then from the level's hp (its hp_bonus, if any, is added as the
/// character is now), and the features and boosts chosen at it.
/// </summary>
public sealed record LevelTaken(Definition? Class, decimal Gain, IReadOnlyList<Definition> Features)
{
    /// <summary>The attributes boosted at this level, in the order chosen (already in the character's scores).</summary>
    public IReadOnlyList<string> Boosts { get; init; } = [];

    /// <summary>Optional attribute snapshot captured when conditional grants were evaluated at this level.</summary>
    public IReadOnlyDictionary<string, decimal>? Attributes { get; init; }
}

/// <summary>A recorded 2D6 or existing-check result during a career term.</summary>
public sealed record LifepathRoll(string Kind, decimal Roll, decimal Modifier, decimal Total, decimal Target, bool Success);

/// <summary>
/// One immutable entry in a character's prior-history ledger. The choices and
/// results are kept so a saved character can explain how its current skills,
/// characteristics, gear and money were gained.
/// </summary>
public sealed record LifepathTerm(
    string Career,
    int Number,
    int AgeBefore,
    int AgeAfter,
    int RankBefore,
    int RankAfter,
    LifepathRoll? Qualification,
    LifepathRoll? Survival,
    LifepathRoll? Commission,
    LifepathRoll? Advancement,
    LifepathRoll? Aging,
    bool Ended,
    bool BenefitsLost,
    IReadOnlyList<string> Choices,
    IReadOnlyList<string> Results);

/// <summary>
/// The module-authored perception mode a character resolved for an
/// expedition.  Both fields are opaque campaign data: Core stores them so a
/// member keeps the same view across rooms and saves, but it does not name or
/// interpret any particular mode.
/// </summary>
public sealed record PerceptionState(string Scope, string Mode);

/// <summary>One ranked skill entry on a character: numeric level (&gt;= 1) and mastery tier rank (1 = Normal, 2 = Expert, 3 = Master, 4 = Grandmaster, ...).</summary>
public sealed record RankedSkill(int Level, int Tier);

/// <summary>The class and level a character without levels acts at, as its definition or whoever placed it says. Either may be missing.</summary>
public sealed record ActingLevel(Definition? Class, int? Level);

/// <summary>Anyone in a campaign: their choices, scores, condition and belongings under a rule set.</summary>
public sealed class Character
{
    /// <summary>Optional domain-owned state attached to this character.</summary>
    public CharacterCapabilityValues Capabilities { get; } = new();

    /// <summary>The permanent ID the campaign gave this character (see <see cref="CharacterIds"/>); empty until one does.</summary>
    public string Id { get; set; } = "";

    public required string Name { get; set; }

    public required IReadOnlyList<ModuleStamp> Modules { get; set; }

    public required Definition? Race { get; set; }

    /// <summary>The character-creation definition the character was made with, or null for fixed avatars / creationless rulesets.</summary>
    public Definition? Creation { get; set; }

    /// <summary>The optional ruleset-owned term-by-term career procedure used to make this character.</summary>
    public Definition? Lifepath { get; set; }

    /// <summary>Age in years after the recorded career terms; zero means the character has no lifepath.</summary>
    public int Age { get; set; }

    /// <summary>Career terms in order, including a failed term that ended prior history.</summary>
    public List<LifepathTerm> CareerTerms { get; } = [];

    /// <summary>Whether prior history has ended and no further career terms may be taken.</summary>
    public bool LifepathEnded { get; set; }

    /// <summary>Every level the character has, first to last; a new character has one.</summary>
    public List<LevelTaken> Levels { get; } = [];

    /// <summary>The class of the character's first level, or null in classless characters.</summary>
    public Definition? Class => Levels.Count > 0 ? Levels[0].Class : null;

    /// <summary>General-purpose string tags carried directly on this character (persisted across saves and readable in expressions and scripts).</summary>
    public HashSet<string> Tags { get; } = new(StringComparer.Ordinal);

    /// <summary>First-class persisted character traits (for example <c>gender</c>, <c>alignment</c>), readable via <c>self.trait.&lt;id&gt;</c> and script queries.</summary>
    public SortedDictionary<string, string> Traits { get; } = new(StringComparer.Ordinal);

    /// <summary>The faction it belongs to wherever it is, or null: then it has the faction of the body it is in.</summary>
    public string? Faction { get; set; }

    /// <summary>
    /// Where it stands by itself, or null when it is on no map or travels with others. The campaign keeps it, not the
    /// character's own file, and copies start without one. Set by <see cref="CharacterCollection.Place"/>.
    /// </summary>
    public CharacterPosition? Position { get; internal set; }

    /// <summary>The party it is in, or null. The campaign keeps it, and copies start without one. Set by <see cref="CharacterList"/>.</summary>
    public CharacterParty? Party { get; internal set; }

    /// <summary>
    /// Whether it stays in the campaign when it is dead and its body is gone, or null for the ordinary answer: those
    /// with an ID of their own and whoever was in the player's party stay.
    /// </summary>
    public bool? Keep { get; set; }

    /// <summary>Whether it waits for the player's party to fetch it. The campaign keeps it, and copies start without it.</summary>
    public Waiting Waits { get; internal set; }

    /// <summary>Whether it has anything to lose. Someone made from a definition without <c>vitals</c> hasn't, and is never down.</summary>
    public bool HasVitals => Template is not Definition definition || definition.TryGet("vitals", out _);

    /// <summary>The attitudes it has of its own, by whom they are toward (see <see cref="Characters.Attitudes"/>).</summary>
    public SortedList<string, PersonalAttitude> Attitudes { get; } = new(StringComparer.Ordinal);

    /// <summary>What <c>set_service</c> has changed of its definition's services, by service.</summary>
    public SortedList<string, Domains.ServiceChange> Services { get; } = new(StringComparer.Ordinal);

    /// <summary>Optional imported campaign story flags carried from pre-game legacy import to campaign start.</summary>
    public SortedDictionary<string, Value> StoryFlags { get; } = new(StringComparer.Ordinal);

    /// <summary>Persistent character-scoped keyed numeric maps (e.g. per-character affinity, custom counters) carried across reorders, roster swaps, and saves.</summary>
    public Dictionary<string, SortedDictionary<string, decimal>> Maps { get; } = new(StringComparer.Ordinal);

    /// <summary>Persistent character-scoped integer-indexed bitsets (e.g. action/knowledge flags) carried across reorders, roster swaps, and saves.</summary>
    public Dictionary<string, SortedSet<int>> Bitsets { get; } = new(StringComparer.Ordinal);

    /// <summary>The character's total level over all its classes.</summary>
    public int Level => Levels.Count;

    /// <summary>With experience split between classes: each class's own experience.</summary>
    public Dictionary<Definition, decimal> ClassExperience { get; } = [];

    /// <summary>Classes the character left by changing class (dual-classing); they no longer advance.</summary>
    public List<Definition> LeftClasses { get; } = [];

    /// <summary>The classes the character still advances in, in the order taken.</summary>
    public List<Definition> AdvancingClasses() => ClassLevels().Keys.Where(characterClass => !LeftClasses.Contains(characterClass)).ToList();

    /// <summary>
    /// Whether a class left by changing class still waits for the new classes
    /// to pass its level (its abilities work only if the character calls on
    /// them, <see cref="UsesFormerClasses"/>).
    /// </summary>
    public bool HasDormantClasses()
    {
        Dictionary<Definition, int> levels = ClassLevels();
        int advancing = levels.Where(entry => !LeftClasses.Contains(entry.Key)).Select(entry => entry.Value).DefaultIfEmpty(0).Max();
        return levels.Any(entry => LeftClasses.Contains(entry.Key) && entry.Value >= advancing);
    }

    /// <summary>Whether the character calls on its dormant classes' abilities anyway, at the cost of its experience (see <see cref="ForfeitsExperience"/>).</summary>
    /// <summary>True once this character has retained spells from a former class or a ruleset-bypassed <c>learn_spell</c>.</summary>
    public bool RetainedSpells { get; set; }

    public bool UsesFormerClasses { get; set; }

    /// <summary>Whether the character has called on a dormant class this adventure, so it earns no experience until the adventure ends.</summary>
    public bool ForfeitsExperience { get; set; }

    /// <summary>
    /// The player's preferred controller for this character's next combat.
    /// Null keeps the campaign or host default; the active combatant's
    /// controller remains the authority for the current fight.
    /// </summary>
    public CombatControlMode? CombatControlPreference { get; set; }

    /// <summary>The character's level in each of its classes, in the order it took them.</summary>
    public Dictionary<Definition, int> ClassLevels()
    {
        Dictionary<Definition, int> levels = [];
        foreach (LevelTaken taken in Levels)
        {
            if (taken.Class is Definition characterClass)
            {
                levels[characterClass] = levels.GetValueOrDefault(characterClass) + 1;
            }
        }

        return levels;
    }

    /// <summary>Every feature the character has chosen, in the order chosen; a repeatable one may appear more than once.</summary>
    public IEnumerable<Definition> Features => Levels.SelectMany(level => level.Features).Concat(MilestoneFeatures);

    /// <summary>The class of the latest level: where the next level goes unless the player picks another.</summary>
    public Definition? LatestClass => Levels.Count > 0 ? Levels[^1].Class : null;

    /// <summary>The classes and levels as people write them: "Fighter 3 / Thief 2".</summary>
    public string ClassText => string.Join(" / ", ClassLevels().Select(entry => $"{entry.Key.Name} {entry.Value}"));

    public decimal Experience { get; set; }

    /// <summary>Attribute scores in the ruleset's attribute order, after racial adjustments.</summary>
    public Dictionary<string, decimal> Attributes { get; } = [];

    /// <summary>Persistent bonuses added by staged creation, milestones or improvement checks.</summary>
    public Dictionary<string, decimal> StatBonuses { get; } = [];

    /// <summary>Runtime stat and check modifiers <c>set_modifier</c> put on this character, keyed by source tag; saved with the character.</summary>
    public List<KeyedModifier> KeyedModifiers { get; } = [];

    /// <summary>Spendable ranked-skill point pool granted on level-up (or creation/events).</summary>
    public int SkillPoints { get; set; }

    /// <summary>Per-character ranked skills keyed by skill ID (level + mastery tier).</summary>
    public Dictionary<string, RankedSkill> RankedSkills { get; } = new(StringComparer.Ordinal);

    /// <summary>Ordered qualified class IDs the character has promoted through (for irreversible branching promotion ladders).</summary>
    public List<string> PromotionHistory { get; } = [];

    /// <summary>Profession and personal points already committed during staged creation.</summary>
    public Dictionary<string, SkillAllocation> SkillAllocations { get; } = [];

    /// <summary>The budgets, base values and profession eligibility rolled before staged skill choices.</summary>
    public SkillPointOptions? SkillPointData { get; set; }

    /// <summary>Whether the staged skill choices have been committed.</summary>
    public bool SkillPointsCommitted { get; set; }

    /// <summary>Whether this character still needs to commit its staged skill choices.</summary>
    public bool HasPendingSkillPoints => SkillPointData is not null && !SkillPointsCommitted;

    /// <summary>Successful uses waiting for an improvement check, by skill ID.</summary>
    public Dictionary<string, int> SkillMarks { get; } = [];

    /// <summary>Features granted outside a class level, such as a milestone stunt.</summary>
    public List<Definition> MilestoneFeatures { get; } = [];

    /// <summary>
    /// Track values by track ID: every track's current value, and the maximum
    /// for the track built from level gains.
    /// </summary>
    public Dictionary<string, TrackValue> Tracks => Durable.Tracks;

    /// <summary>Named dynamic per-character resource pools (e.g. per-realm spell point pools), persisted across saves and combat.</summary>
    public SortedDictionary<string, ResourcePoolValue> Pools => Durable.Pools;

    /// <summary>What the character carries from fight to fight: tracks, conditions, their values and timers. Tactical play acts on it directly.</summary>
    public DurableCombatantState Durable { get; } = new();

    /// <summary>Money carried by currency ID. A ruleset with no currencies leaves this empty.</summary>
    public Dictionary<string, decimal> Balances { get; } = [];

    public ItemList Equipment { get; } = new();

    /// <summary>What the character carries but isn't wearing, when the campaign gives each member their own pack.</summary>
    public Pack Pack { get; } = new();

    /// <summary>The spells the character knows, cast in combat while it can pay for them (and, for a class that prepares spells, has a copy prepared).</summary>
    public List<Definition> Spells { get; } = [];

    /// <summary>
    /// For classes that prepare spells, the copies the character memorises
    /// each day, one entry a casting; empty means its known spells in order,
    /// as many as its tracks pay for (<see cref="CharacterRules.MemorisedPlan"/>).
    /// </summary>
    public List<Definition> Memorised { get; } = [];

    /// <summary>The prepared copies not yet cast since the last rest that prepared spells; null when all of them are left.</summary>
    public List<Definition>? Prepared { get; set; }

    public ConditionSet ActiveConditions => Durable.ActiveConditions;

    public IReadOnlyList<Definition> Conditions => Durable.Conditions;

    /// <summary>The definition it was made from, or null for one a player made.</summary>
    public Definition? Template { get; set; }

    /// <summary>The class and level whose tables it uses, when it has taken no levels of its own.</summary>
    public ActingLevel? ActsAs { get; set; }

    /// <summary>The level it acts at: its own, or without levels the one its definition gives it.</summary>
    internal int LevelNow => Levels.Count == 0 ? ActsAs?.Level ?? Level : Level;

    /// <summary>The current expedition perception result, when one was resolved.</summary>
    public PerceptionState? Perception { get; set; }

    /// <summary>A separate character with the same ID and the same state.</summary>
    public Character Copy()
    {
        Character copy = new() { Id = Id, Name = Name, Modules = Modules, Race = Race };
        CopyInto(copy);
        return copy;
    }

    /// <summary>
    /// Makes <paramref name="into"/> what this character is, in everything but its ID. Who holds
    /// <paramref name="into"/> keeps the same character, so this also takes one back to an earlier copy.
    /// </summary>
    internal void CopyInto(Character into)
    {
        into.Name = Name;
        into.Modules = Modules;
        into.Race = Race;
        into.Creation = Creation;
        into.Lifepath = Lifepath;
        into.Age = Age;
        into.LifepathEnded = LifepathEnded;
        into.Experience = Experience;
        into.Portrait = Portrait;
        into.Look = Look;
        into.Template = Template;
        into.ActsAs = ActsAs;
        into.Perception = Perception;
        into.Faction = Faction;
        into.Keep = Keep;
        into.RetainedSpells = RetainedSpells;
        into.UsesFormerClasses = UsesFormerClasses;
        into.ForfeitsExperience = ForfeitsExperience;
        into.CombatControlPreference = CombatControlPreference;
        into.SkillPoints = SkillPoints;
        into.SkillPointsCommitted = SkillPointsCommitted;
        into.SkillPointData = SkillPointData is SkillPointOptions options
            ? new SkillPointOptions(options.Profession, options.Personal, options.Skills.ToList())
            : null;
        into.Prepared = Prepared?.ToList();
        Capabilities.CopyInto(into.Capabilities);
        Durable.CopyInto(into.Durable);
        into.Equipment.Replace(Equipment.Copies);
        into.Pack.Replace(Pack);

        Replace(into.Levels, Levels);
        Replace(into.CareerTerms, CareerTerms);
        Replace(into.LeftClasses, LeftClasses);
        Replace(into.Spells, Spells);
        Replace(into.Memorised, Memorised);
        Replace(into.MilestoneFeatures, MilestoneFeatures);
        Replace(into.KeyedModifiers, KeyedModifiers);
        Replace(into.PromotionHistory, PromotionHistory);
        Replace(into.Tags, Tags);
        Replace(into.ClassExperience, ClassExperience);
        Replace(into.Attributes, Attributes);
        Replace(into.Balances, Balances);
        Replace(into.StatBonuses, StatBonuses);
        Replace(into.SkillAllocations, SkillAllocations);
        Replace(into.SkillMarks, SkillMarks);
        Replace(into.RankedSkills, RankedSkills);
        Replace(into.Traits, Traits);
        Replace(into.Attitudes, Attitudes);
        Replace(into.Services, Services);
        Replace(into.StoryFlags, StoryFlags);
        Replace(into.Maps, Maps.Select(map => KeyValuePair.Create(map.Key, new SortedDictionary<string, decimal>(map.Value, StringComparer.Ordinal))));
        Replace(into.Bitsets, Bitsets.Select(bits => KeyValuePair.Create(bits.Key, new SortedSet<int>(bits.Value))));
    }

    private static void Replace<T>(ICollection<T> into, IEnumerable<T> from)
    {
        into.Clear();
        foreach (T entry in from)
        {
            into.Add(entry);
        }
    }

    /// <summary>The portrait asset the character is shown with, when one was chosen.</summary>
    public Definition? Portrait { get; set; }

    /// <summary>The character's own figure look, when one was chosen; see <see cref="CharacterFigure"/>.</summary>
    public CharacterLook? Look { get; set; }

    /// <summary>The character as a creature expressions can read, with its own copy of the character's tracks and conditions.</summary>
    public Creature ToCreature(string label = "self") => ToCreature(label, live: false);

    /// <summary>
    /// The character as a creature that acts on the character's own
    /// <see cref="Durable"/> state, so damage, conditions and timers it takes
    /// stay with the character. The rest of its sheet is read once, here;
    /// <see cref="WriteSheet"/> reads it again.
    /// </summary>
    public Creature ToLiveCreature(string label = "self") => ToCreature(label, live: true);

    private Creature ToCreature(string label, bool live)
    {
        Creature creature = new(label, live ? Durable : Durable.Copy());
        WriteSheet(creature);
        return creature;
    }

    /// <summary>
    /// Writes what expressions read of the character besides its <see cref="Durable"/> state onto
    /// <paramref name="creature"/>, over what was there: levels, scores, bonuses, features, gear and tags.
    /// </summary>
    internal void WriteSheet(Creature creature)
    {
        creature.CharacterId = Id;
        creature.Template = Template;
        creature.Race = Race;
        creature.Level = LevelNow;
        creature.Age = Age;
        creature.LevelsTaken.Clear();
        creature.ClassLevels.Clear();
        Dictionary<Definition, int> reached = [];
        foreach (LevelTaken taken in Levels.Where(taken => taken.Class is not null))
        {
            reached[taken.Class!] = reached.GetValueOrDefault(taken.Class!) + 1;
            creature.LevelsTaken.Add((taken.Class!, reached[taken.Class!]));
        }

        // A class left by changing class waits until the new classes pass its level.
        int advancing = reached.Where(entry => !LeftClasses.Contains(entry.Key)).Select(entry => entry.Value).DefaultIfEmpty(0).Max();
        foreach ((Definition characterClass, int level) in reached)
        {
            if (!LeftClasses.Contains(characterClass) || level < advancing || UsesFormerClasses)
            {
                creature.ClassLevels[characterClass] = level;
            }
        }

        if (Levels.Count == 0 && ActsAs is { Class: Definition actingClass, Level: int actingLevel })
        {
            creature.ClassLevels[actingClass] = actingLevel;
        }

        creature.Class = creature.ClassLevels.Keys.FirstOrDefault() ?? Class ?? ActsAs?.Class;
        creature.AdvancingClasses = reached.Keys.Count(characterClass => !LeftClasses.Contains(characterClass));
        creature.FormerLevel = LeftClasses.Select(characterClass => reached.GetValueOrDefault(characterClass)).DefaultIfEmpty(0).Max();

        Replace(creature.Values, Attributes);
        Replace(creature.AdvancementBonuses, StatBonuses);
        Replace(creature.KeyedModifiers, KeyedModifiers);
        Replace(creature.Features, Features);
        Replace(creature.RankedSkills, RankedSkills);
        Replace(creature.Tags, Tags);
        Replace(creature.Traits, Traits);
        creature.Equipment.Replace(Equipment.Copies);
        creature.PackWeight = Pack.Copies.Sum(copy => copy.TotalWeight);
        Replace(creature.Balances, Balances);
    }

    /// <summary>
    /// The experience needed for the next level, or null when there is none:
    /// by character level under an advancement by character, otherwise from
    /// the class's own table (continuing via <c>xp_formula</c> when declared).
    /// </summary>
    public decimal? NextLevelExperience(RuleSet rules, Definition? forClass = null)
    {
        if (rules.AdvancementKind != "experience")
        {
            return null;
        }

        if (rules.ExperienceSplit)
        {
            return null;
        }

        // A character without a class doesn't level by experience.
        if (!rules.ExperienceByCharacter && (forClass ?? Class) is null)
        {
            return null;
        }

        int nextLevel = Level + 1;
        return rules.ExperienceByCharacter
            ? CharacterRules.CharacterLevelExperience(rules, this, nextLevel, forClass)
            : CharacterRules.ClassLevelExperience(rules, this, forClass ?? LatestClass ?? Class!, nextLevel);
    }

    /// <summary>
    /// Whether the character has the experience for its next level but hasn't
    /// taken it, because the class it levels in has no more levels.
    /// </summary>
    public bool LevelWaiting(RuleSet rules) => LatestClass is not null && NextLevelExperience(rules) is decimal needed && Experience >= needed;

    /// <summary>With experience split between classes: each advancing class's experience and what its next level needs (null at its last).</summary>
    public IReadOnlyList<(Definition Class, decimal Experience, decimal? Next)> ClassProgress(RuleSet? rules = null)
    {
        Dictionary<Definition, int> levels = ClassLevels();
        return AdvancingClasses().Select(characterClass =>
        {
            int level = levels[characterClass];
            decimal? next;
            if (rules is not null)
            {
                next = CharacterRules.ClassLevelExperience(rules, this, characterClass, level + 1);
            }
            else
            {
                System.Text.Json.JsonElement table = characterClass.Json.GetProperty("levels");
                next = level < table.GetArrayLength() && table[level].TryGetProperty("xp", out System.Text.Json.JsonElement xp) ? xp.GetDecimal() : null;
            }

            return (characterClass, ClassExperience.GetValueOrDefault(characterClass), next);
        }).ToList();
    }

    /// <summary>Spells per day by spell level for each class that has spells, at the character's level in it.</summary>
    public IReadOnlyList<(Definition Class, IReadOnlyList<int> Slots)> SpellSlots()
    {
        List<(Definition, IReadOnlyList<int>)> all = [];
        foreach ((Definition characterClass, int level) in ClassLevels())
        {
            if (SpellSlotsAt(characterClass, level) is IReadOnlyList<int> slots)
            {
                all.Add((characterClass, slots));
            }
        }

        return all;
    }

    /// <summary>A class's spells per day by spell level at a class level (its table's last row past the end), or null when it has no table.</summary>
    internal static IReadOnlyList<int>? SpellSlotsAt(Definition characterClass, int classLevel)
    {
        if (!characterClass.Json.TryGetProperty("spell_slots", out System.Text.Json.JsonElement table) || table.GetArrayLength() == 0)
        {
            return null;
        }

        int row = Math.Clamp(classLevel - 1, 0, table.GetArrayLength() - 1);
        return table[row].EnumerateArray().Select(slot => slot.GetInt32()).ToList();
    }

    public static IReadOnlyList<ModuleStamp> StampsOf(ModuleSet set)
    {
        return set.LoadOrder.Select(loaded => new ModuleStamp(loaded.Manifest.Id, loaded.Manifest.Version)).ToList();
    }

    public static IReadOnlyList<ModuleStamp> StampsOf(RuleSet rules)
    {
        return rules.ModuleRules.Modules.Select(loaded => new ModuleStamp(loaded.Manifest.Id, loaded.Manifest.Version)).ToList();
    }

    /// <summary>The baseline ruleset module of <paramref name="set"/>, or null when the set has no ruleset.</summary>
    public static ModuleStamp? RulesetStampOf(ModuleSet set)
    {
        return set.LoadOrder
            .FirstOrDefault(loaded => loaded.Manifest.Kind == ModuleKind.Ruleset) is LoadedModule ruleset
            ? new ModuleStamp(ruleset.Manifest.Id, ruleset.Manifest.Version)
            : null;
    }

    /// <summary>The baseline ruleset module of <paramref name="rules"/>, or null when the module set has no ruleset.</summary>
    public static ModuleStamp? RulesetStampOf(RuleSet rules)
    {
        return rules.ModuleRules.Modules
            .FirstOrDefault(loaded => loaded.Manifest.Kind == ModuleKind.Ruleset) is LoadedModule ruleset
            ? new ModuleStamp(ruleset.Manifest.Id, ruleset.Manifest.Version)
            : null;
    }
}
