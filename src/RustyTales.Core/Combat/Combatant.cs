using System.Text.Json;
using RustyTales.Core.Characters;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;

namespace RustyTales.Core.Combat;

/// <summary>Definition and JSON path that supplied one compiled parameter expression for a <see cref="UseOption"/>.</summary>
public sealed record ParameterSource(Definition Owner, string Path);

/// <summary>An action a combatant can take, with the parameters it is used with.</summary>
/// <param name="Spell">When the use casts a spell, the spell, whose cost it also spends.</param>
/// <param name="FromItem">The authored item kind that supplied missing parameters, when this use came from equipment.</param>
/// <param name="ItemKey">The <see cref="CombatItemCopy.Key"/> consumed when this use comes from an item's <c>combat_use</c>.</param>
/// <param name="Item">The item definition whose <c>combat_use</c> produced this option.</param>
/// <param name="ParameterSources">Authored definition + JSON path provenance for each entry in <paramref name="Parameters"/>.</param>
public sealed record UseOption(
    Definition Action,
    string Name,
    IReadOnlyDictionary<string, CompiledExpression> Parameters,
    Definition? Spell = null,
    string? FromItem = null,
    string? ItemKey = null,
    Definition? Item = null,
    IReadOnlyDictionary<string, ParameterSource>? ParameterSources = null,
    ItemCopy? ItemCopy = null,
    Definition? DeviceSpell = null,
    bool DeviceIgnoreKnown = true,
    bool DeviceIgnoreCosts = true);

/// <summary>One carried or equipped item copy tracked through a combat for charges, consumption and decay.</summary>
public sealed class CombatItemCopy
{
    public required string Key { get; init; }

    /// <summary>The copy as it stands in this fight, with its per-copy state.</summary>
    public required ItemCopy Copy { get; set; }

    public Definition Item => Copy.Item;

    public bool Identified => Copy.Identified;

    public bool Cursed => Copy.Cursed;

    public int? Charges => Copy.Charges;

    public bool Consumed { get; set; }

    public bool IsEquipped { get; init; }

    /// <summary>Its place in the equipment or pack it came from, or -1 for one taken during the fight.</summary>
    public int SlotIndex { get; init; }

    public bool IsSharedPack { get; init; }

    public string DisplayName => Copy.DisplayName;

    public ItemCopy ToItemCopy() => Copy;
}

/// <summary>Runtime backup kept on a <see cref="Combatant"/> while transformed into another monster definition.</summary>
internal sealed class CombatTransformRecord
{
    public required string TransformedMonsterId { get; init; }

    public required string DisplayName { get; init; }

    public string? OriginalMonsterId { get; init; }

    public required Dictionary<string, decimal> OriginalValues { get; init; }

    public required Dictionary<string, decimal?> OriginalTrackMaximums { get; init; }

    public required string TracksMode { get; init; }

    public int? RemainingRounds { get; set; }

    public bool AppliedThisTurn { get; set; }
}

/// <summary>A creature in a fight: its side, state for this combat, and the actions it can take.</summary>
public sealed class Combatant(string name, Creature creature, IReadOnlyList<UseOption> uses, string? id = null)
{
    public string Name { get; } = name;

    /// <summary>
    /// Stable combat identity. It is intentionally separate from <see cref="Name"/>:
    /// encounters can contain repeated display names and a save can restore the
    /// same member after a campaign roster changes.
    /// </summary>
    public string Id { get; internal set; } = id ?? string.Empty;

    public Creature Creature { get; } = creature;

    /// <summary>The persistent character behind this combatant, when it is a party member.</summary>
    public Character? Character { get; init; }

    /// <summary>Whether this member's next turn is supplied by the live caller or the automatic policy.</summary>
    public CombatControlMode Controller { get; set; } = CombatControlMode.Automatic;

    /// <summary>What it can take, in order of preference; the fight adds its combat definition's actions every creature has.</summary>
    public List<UseOption> Uses { get; } = uses.ToList();

    /// <summary>The reactions the creature has, each with the use it reacts with.</summary>
    public List<(Definition Reaction, UseOption Use)> Reactions { get; } = [];

    public int Side { get; set; }

    /// <summary>Original side at the start of combat, kept stable while mind control / charm temporarily changes <see cref="Side"/>.</summary>
    public int OriginalSide { get; internal set; } = -1;

    /// <summary>Controller saved before a temporary side switch changed <see cref="Controller"/>.</summary>
    public CombatControlMode? OriginalController { get; internal set; }

    /// <summary>Turns left for a temporary side switch; null means no timed expiry.</summary>
    public int? SideOverrideRounds { get; internal set; }

    /// <summary>Whether the side switch was applied during this combatant's own current turn.</summary>
    public bool SideOverrideAppliedThisTurn { get; internal set; }

    /// <summary>Active polymorph/transformation snapshot when this combatant has been transformed mid-combat.</summary>
    internal CombatTransformRecord? ActiveTransform { get; set; }

    /// <summary>Encounter group index on its side (0, 1, ...), synced to <see cref="Creature.Group"/>.</summary>
    public int Group
    {
        get => Creature.Group;
        set => Creature.Group = value;
    }

    /// <summary>The line it stands on in its side's board, counted back from the leading line (1); synced to <see cref="Creature.Row"/>.</summary>
    public int Row
    {
        get => Creature.Row;
        set => Creature.Row = value;
    }

    /// <summary>How many of its side still in the fight stand straight ahead of it on the board; synced to <see cref="Creature.Depth"/>.</summary>
    public int Depth
    {
        get => Creature.Depth;
        set => Creature.Depth = value;
    }

    /// <summary>
    /// Where it stands on its side's board, in local coordinates (x to the side's right, y
    /// toward its rear), in a fight whose combat sets a board width; null otherwise.
    /// </summary>
    public (int X, int Y)? Board { get; set; }

    /// <summary>The line an encounter, partner or summon names for it (1 the leading line), or for a party member the line of its formation position.</summary>
    public int? ExplicitRow { get; set; }

    /// <summary>Whether this combatant's true identity is known to the party.</summary>
    public bool Identified { get; set; } = true;

    /// <summary>Display name shown while <see cref="Identified"/> is false.</summary>
    public string? UnknownName { get; set; }

    /// <summary>True when spawned mid-combat by a <c>summon</c> operation.</summary>
    public bool Summoned { get; set; }

    /// <summary>Player-facing name: true name once identified, otherwise <see cref="UnknownName"/>.</summary>
    public string DisplayName => ActiveTransform is { } transform
        ? transform.DisplayName
        : Identified || string.IsNullOrWhiteSpace(UnknownName) ? Name : UnknownName;

    /// <summary>Optional authored unknown name on a monster definition.</summary>
    public static string? MonsterUnknownName(Definition monster) =>
        monster.Json.TryGetProperty("unknown_name", out JsonElement unknown) && unknown.ValueKind == JsonValueKind.String
            ? unknown.GetString()
            : null;

    /// <summary>Out of the fight: felled (by the combat's defeated rule) or escaped.</summary>
    public bool Defeated { get; set; }

    /// <summary>Fled the field: out of the fight, though not felled, and back in it never.</summary>
    public bool Escaped { get; set; }

    /// <summary>Active conditions held by this combatant.</summary>
    public Conditions.ConditionSet ActiveConditions => Creature.ActiveConditions;

    /// <summary>Timed conditions applied during this creature's own current turn; they start counting at its next turn's end.</summary>
    public HashSet<Definition> AppliedThisTurn { get; } = [];

    public Dictionary<string, int> Budget { get; } = [];

    public decimal SurprisedRounds { get; set; }

    /// <summary>The spells it casts only from prepared copies.</summary>
    public HashSet<Definition> Preparing { get; } = [];

    /// <summary>The prepared copies it has left; casting a spell in <see cref="Preparing"/> uses one.</summary>
    public List<Definition> Prepared { get; } = [];

    /// <summary>Casts left of spells it has a number of times a day; those cost nothing else.</summary>
    public Dictionary<Definition, int> CastsLeft => Creature.Durable.CastsLeft;

    /// <summary>Equipped and carried item copies tracked during this combat.</summary>
    public List<CombatItemCopy> Items { get; } = [];

    /// <summary>Structural stat/age/max deltas accumulated during this combat, applied to <see cref="Character"/> when combat finishes.</summary>
    public Dictionary<string, decimal> PendingStatDeltas { get; } = [];

    /// <summary>Structural level delta accumulated during this combat (e.g. level drain), applied to <see cref="Character"/> when combat finishes.</summary>
    public int PendingLevelDelta { get; set; }

    /// <summary>Whether it has what casting the spell needs besides its cost: a cast left, or a prepared copy if the spell is one it prepares.</summary>
    public bool CanCast(Definition spell)
    {
        return CastsLeft.TryGetValue(spell, out int left) ? left > 0 : !Preparing.Contains(spell) || Prepared.Contains(spell);
    }

    /// <summary>Whether an item-backed combat use still has an unconsumed, undecayed copy with charges remaining.</summary>
    public bool CanUseItem(UseOption use)
    {
        if (use.ItemKey is null)
        {
            return true;
        }

        CombatItemCopy? copy = Items.FirstOrDefault(item => item.Key == use.ItemKey);
        int needed = use.Item is not null && use.DeviceSpell is not null
            ? ItemProperties.DeviceSpellChargesPerCast(use.Item)
            : 1;
        return copy is not null
            && !copy.Consumed
            && copy.Item == use.Item
            && (copy.Charges is null || copy.Charges >= needed);
    }

    /// <summary>Remaining charges for an item-backed use, or null when not charge-tracked.</summary>
    public int? ItemCharges(UseOption use)
    {
        if (use.ItemKey is null)
        {
            return null;
        }

        return Items.FirstOrDefault(item => item.Key == use.ItemKey)?.Charges;
    }

    /// <summary>Uses up a cast left or a prepared copy of the spell, where it has them.</summary>
    public void Cast(Definition spell)
    {
        if (CastsLeft.TryGetValue(spell, out int left))
        {
            CastsLeft[spell] = left - 1;
        }
        else if (Preparing.Contains(spell))
        {
            Prepared.Remove(spell);
        }
    }

    /// <summary>The same combatant under another name, before a fight starts.</summary>
    public Combatant Renamed(string newName)
    {
        if (newName == Name)
        {
            return this;
        }

        Creature renamed = new(newName, Creature.Durable.Copy())
        {
            Class = Creature.Class,
            Race = Creature.Race,
            Monster = Creature.Monster,
            Level = Creature.Level,
        };
        foreach ((Definition characterClass, int level) in Creature.ClassLevels)
        {
            renamed.ClassLevels[characterClass] = level;
        }

        renamed.LevelsTaken.AddRange(Creature.LevelsTaken);
        renamed.Features.AddRange(Creature.Features);

        foreach ((string id, decimal value) in Creature.Values)
        {
            renamed.Values[id] = value;
        }

        foreach ((string id, decimal bonus) in Creature.AdvancementBonuses)
        {
            renamed.AdvancementBonuses[id] = bonus;
        }

        renamed.KeyedModifiers.AddRange(Creature.KeyedModifiers);

        renamed.Equipment.AddCopies(Creature.Equipment.Copies);
        renamed.Row = Creature.Row;
        renamed.Depth = Creature.Depth;
        renamed.Group = Creature.Group;
        renamed.Age = Creature.Age;
        Combatant copy = new(newName, renamed, Uses, Id)
        {
            Character = Character,
            Controller = Controller,
            ExplicitRow = ExplicitRow,
            Board = Board,
            Identified = Identified,
            UnknownName = UnknownName,
            Summoned = Summoned,
            PendingLevelDelta = PendingLevelDelta,
        };
        foreach ((string stat, decimal delta) in PendingStatDeltas)
        {
            copy.PendingStatDeltas[stat] = delta;
        }
        copy.Reactions.AddRange(Reactions);
        copy.Preparing.UnionWith(Preparing);
        copy.Prepared.AddRange(Prepared);
        copy.Items.AddRange(Items);
        return copy;
    }

    /// <summary>Builds shared-pack <see cref="CombatItemCopy"/> entries shared by reference across party members.</summary>
    public static List<CombatItemCopy> SharedPackItems(Pack sharedPack)
    {
        List<CombatItemCopy> items = [];
        for (int cell = 0; cell < sharedPack.CopyCells.Count; cell++)
        {
            if (sharedPack.CopyAt(cell) is ItemCopy copy)
            {
                items.Add(new CombatItemCopy
                {
                    Key = $"shared:{cell}",
                    Copy = copy,
                    IsEquipped = false,
                    SlotIndex = cell,
                    IsSharedPack = true,
                });
            }
        }

        return items;
    }

    /// <summary>
    /// A character as a combatant: the spells it knows, then its classes'
    /// actions in the order the classes were taken, then its features' actions, with item parameters
    /// from its equipment, then combat-usable items. A use already given (the same action, name and item key) is
    /// listed once.
    /// </summary>
    /// <remarks>
    /// With <paramref name="live"/> the combatant acts on the character's own
    /// <see cref="Character.Durable"/> state, as on-map combat does; otherwise it
    /// has a copy that a fight hands back when it ends.
    /// </remarks>
    public static Combatant FromCharacter(RuleSet rules, Character character, IReadOnlyList<CombatItemCopy>? sharedItems = null, bool live = false)
    {
        Creature creature = live ? character.ToLiveCreature(character.Name) : character.ToCreature(character.Name);
        List<CombatItemCopy> items = [];
        for (int index = 0; index < character.Equipment.Count; index++)
        {
            ItemCopy copy = character.Equipment.CopyAt(index);
            items.Add(new CombatItemCopy
            {
                Key = $"equip:{index}",
                Copy = copy,
                IsEquipped = true,
                SlotIndex = index,
                IsSharedPack = false,
            });
        }

        for (int cell = 0; cell < character.Pack.CopyCells.Count; cell++)
        {
            if (character.Pack.CopyAt(cell) is ItemCopy copy)
            {
                items.Add(new CombatItemCopy
                {
                    Key = $"pack:{cell}",
                    Copy = copy,
                    IsEquipped = false,
                    SlotIndex = cell,
                    IsSharedPack = false,
                });
            }
        }

        if (sharedItems is not null)
        {
            items.AddRange(sharedItems);
        }

        // Known spells (sheet + carried spellbook items) come first, so a caster casts while it can pay.
        IReadOnlyList<Definition> effectiveSpells = Domains.SpellAccess.EffectiveCombatSpells(rules, character, items);
        List<UseOption> spells = effectiveSpells
            .SelectMany(spell => ReadSpellCombatUses(rules, spell, creature.Equipment))
            .ToList();
        List<UseOption> uses = spells;
        uses.AddRange(creature.ClassLevels.Keys
            .Concat(creature.Features.Distinct())
            .SelectMany(source => ReadUses(rules, source, "$.actions", creature.Equipment)));
        foreach (CombatItemCopy copy in items)
        {
            if (!copy.Identified || copy.Consumed || !ItemProperties.HasCombatUse(copy.Item))
            {
                continue;
            }

            uses.AddRange(ReadItemCombatUse(rules, copy));
        }

        uses = uses.DistinctBy(use => (use.Action, use.Name, use.ItemKey)).ToList();
        Combatant combatant = new(character.Name, creature, uses) { Character = character };
        combatant.Items.AddRange(items);
        if (character.Npc?.Json.TryGetProperty("control", out JsonElement control) == true
            && control.ValueKind == JsonValueKind.String)
        {
            combatant.Controller = control.GetString() switch
            {
                "automatic" => CombatControlMode.Automatic,
                "manual" => CombatControlMode.Manual,
                _ => combatant.Controller,
            };
        }
        combatant.AddReactions(rules, creature.ClassLevels.Keys.Concat(creature.Features.Distinct()));
        combatant.Preparing.UnionWith(effectiveSpells.Where(spell => CharacterRules.NeedsPreparing(rules, character, spell)));
        foreach (CombatItemCopy copy in combatant.Items)
        {
            if (ItemProperties.DeviceSpell(rules, copy.Item) is Definition devSpell
                && CharacterRules.NeedsPreparing(rules, character, devSpell))
            {
                combatant.Preparing.Add(devSpell);
            }
        }
        combatant.Prepared.AddRange(CharacterRules.PreparedLeft(rules, character));
        return combatant;
    }

    /// <summary>
    /// Rebuilds equipment- and item-derived <see cref="Uses"/> and <see cref="Reactions"/>
    /// after equipped/carried items are consumed, decayed into replacements, or restored
    /// from a combat continuation snapshot.
    /// </summary>
    internal void RefreshUsesAndReactions(RuleSet rules, Definition combat)
    {
        if (Character is not Character character)
        {
            return;
        }

        IReadOnlyList<Definition> effectiveSpells = Domains.SpellAccess.EffectiveCombatSpells(rules, character, Items);
        List<UseOption> rebuilt = effectiveSpells
            .SelectMany(spell => ReadSpellCombatUses(rules, spell, Creature.Equipment, combat))
            .ToList();
        rebuilt.AddRange(Creature.ClassLevels.Keys
            .Concat(Creature.Features.Distinct())
            .SelectMany(source => ReadUses(rules, source, "$.actions", Creature.Equipment)));
        foreach (CombatItemCopy copy in Items)
        {
            if (!copy.Identified || copy.Consumed || !ItemProperties.HasCombatUse(copy.Item))
            {
                continue;
            }

            rebuilt.AddRange(ReadItemCombatUse(rules, copy));
        }

        rebuilt = rebuilt.DistinctBy(use => (use.Action, use.Name, use.ItemKey)).ToList();
        rebuilt.AddRange(ReadUses(rules, combat, "$.actions", Creature.Equipment)
            .Where(common => !rebuilt.Any(own => own.Action == common.Action && own.Name == common.Name)));

        Uses.Clear();
        Uses.AddRange(rebuilt);
        Reactions.Clear();
        AddReactions(rules, Creature.ClassLevels.Keys.Concat(Creature.Features.Distinct()));
    }

    /// <summary>Replaces this combatant's uses and reactions with those of <paramref name="monster"/> plus combat-wide actions.</summary>
    internal void ApplyMonsterUsesAndReactions(RuleSet rules, Definition combat, Definition monster)
    {
        List<UseOption> rebuilt = [];
        if (monster.Json.TryGetProperty("spells", out JsonElement spells))
        {
            for (int index = 0; index < spells.GetArrayLength(); index++)
            {
                Definition spell = rules.Reference(monster, $"$.spells[{index}].spell");
                rebuilt.AddRange(ReadSpellCombatUses(rules, spell, [], combat));
            }
        }

        rebuilt.AddRange(ReadUses(rules, monster, "$.actions", []));
        rebuilt.AddRange(ReadUses(rules, combat, "$.actions", [])
            .Where(common => !rebuilt.Any(own => own.Action == common.Action && own.Name == common.Name)));
        Uses.Clear();
        Uses.AddRange(rebuilt);
        Reactions.Clear();
        AddReactions(rules, [monster]);
    }

    /// <summary>
    /// Binds combat-context-only spells (spells declaring <c>contexts: ["combat"]</c> without an authored
    /// <c>effect</c>) against the active fight's <paramref name="combat"/> budget rules so hook-only
    /// combat spells spend the active encounter's action budget rather than an unrelated definition's.
    /// </summary>
    internal void BindContextCombatSpells(RuleSet rules, Definition combat)
    {
        IEnumerable<Definition> candidates;
        if (Character is Character character)
        {
            candidates = Domains.SpellAccess.EffectiveCombatSpells(rules, character, Items);
        }
        else if (Creature.Monster is Definition monster && monster.Json.TryGetProperty("spells", out JsonElement spellsEl))
        {
            List<Definition> monsterSpells = [];
            for (int index = 0; index < spellsEl.GetArrayLength(); index++)
            {
                monsterSpells.Add(rules.Reference(monster, $"$.spells[{index}].spell"));
            }

            candidates = monsterSpells;
        }
        else
        {
            return;
        }

        int insertAt = 0;
        foreach (Definition spell in candidates)
        {
            if (spell.Json.TryGetProperty("effect", out _) || !Domains.SpellPower.SupportsContext(spell, "combat"))
            {
                continue;
            }

            if (Uses.Any(existing => existing.Spell == spell))
            {
                continue;
            }

            foreach (UseOption synthesized in ReadSpellCombatUses(rules, spell, Creature.Equipment, combat))
            {
                Uses.Insert(insertAt++, synthesized);
            }
        }
    }

    private static IEnumerable<UseOption> ReadSpellCombatUses(RuleSet rules, Definition spell, IReadOnlyList<Definition> equipment, Definition? combat = null)
    {
        if (spell.Json.TryGetProperty("effect", out JsonElement effect))
        {
            return ReadUse(rules, spell, effect, "$.effect", equipment)
                .Select(use => use with { Name = spell.Name, Spell = spell });
        }

        if (combat is null || !Domains.SpellPower.SupportsContext(spell, "combat"))
        {
            return [];
        }

        string targetKind = "enemy";
        if (spell.Json.TryGetProperty("field", out JsonElement fieldEl)
            && fieldEl.ValueKind == JsonValueKind.Object
            && fieldEl.TryGetProperty("target", out JsonElement targetEl)
            && targetEl.ValueKind == JsonValueKind.String)
        {
            targetKind = targetEl.GetString() switch
            {
                "party" => "all_allies",
                "ally" => "ally",
                "self" or "none" => "self",
                _ => "enemy",
            };
        }

        string costJson = "{}";
        if (combat.Json.TryGetProperty("budget", out JsonElement budgetEl))
        {
            List<string> budgetIds = [];
            if (budgetEl.ValueKind == JsonValueKind.Array)
            {
                for (int i = 0; i < budgetEl.GetArrayLength(); i++)
                {
                    if (budgetEl[i].TryGetProperty("id", out JsonElement budgetIdEl)
                        && budgetIdEl.ValueKind == JsonValueKind.String
                        && !string.IsNullOrEmpty(budgetIdEl.GetString()))
                    {
                        budgetIds.Add(budgetIdEl.GetString()!);
                    }
                }
            }
            else if (budgetEl.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty entry in budgetEl.EnumerateObject())
                {
                    if (!string.IsNullOrEmpty(entry.Name))
                    {
                        budgetIds.Add(entry.Name);
                    }
                }
            }

            string? chosenBudget = budgetIds.FirstOrDefault(id =>
                    !id.Equals("move", StringComparison.OrdinalIgnoreCase)
                    && !id.Equals("movement", StringComparison.OrdinalIgnoreCase))
                ?? budgetIds.FirstOrDefault();
            if (!string.IsNullOrEmpty(chosenBudget))
            {
                costJson = $"{{\"{JsonEncodedText.Encode(chosenBudget)}\":1}}";
            }
        }

        string actionId = $"{spell.Id}__{combat.Id}__combat";
        string wrapped = $"{{\"type\":\"action\",\"id\":\"{JsonEncodedText.Encode(actionId)}\",\"name\":\"{JsonEncodedText.Encode(spell.Name)}\",\"cost\":{costJson},\"target\":\"{targetKind}\",\"always\":[]}}";
        Definition synthetic = rules.CompileInlineDefinition("action", wrapped, out string? error);
        if (error is not null)
        {
            return [];
        }

        return [new UseOption(synthetic, spell.Name, new Dictionary<string, CompiledExpression>(StringComparer.Ordinal), Spell: spell)];
    }

    private static List<UseOption> ReadItemCombatUse(RuleSet rules, CombatItemCopy copy) =>
        ReadItemCombatUse(rules, copy.Item, copy.Key, copy.DisplayName);

    internal static List<UseOption> ReadItemCombatUse(RuleSet rules, Definition item, string? itemKey, string displayName)
    {
        if (item.Json.TryGetProperty("combat_use", out JsonElement combatUse) && combatUse.ValueKind == JsonValueKind.Object)
        {
            if (combatUse.TryGetProperty("spell", out _))
            {
                Definition spell = rules.Reference(item, "$.combat_use.spell");
                return ReadUse(rules, spell, spell.Json.GetProperty("effect"), "$.effect", [])
                    .Select(use => use with { Name = displayName, Spell = null, ItemKey = itemKey, Item = item })
                    .ToList();
            }

            JsonElement action = combatUse.GetProperty("action");
            bool hasName = action.TryGetProperty("name", out _);
            return ReadUse(rules, item, action, "$.combat_use.action", [])
                .Select(use => use with
                {
                    Name = hasName ? use.Name : displayName,
                    ItemKey = itemKey,
                    Item = item,
                })
                .ToList();
        }

        if (ItemProperties.DeviceSpellAllowsContext(item, "combat")
            && ItemProperties.DeviceSpell(rules, item) is Definition devSpell
            && devSpell.Json.TryGetProperty("effect", out JsonElement devEffect))
        {
            bool ignoreKnown = ItemProperties.DeviceSpellIgnoresKnown(item);
            bool ignoreCosts = ItemProperties.DeviceSpellIgnoresCosts(item);
            return ReadUse(rules, devSpell, devEffect, "$.effect", [])
                .Select(use => use with
                {
                    Name = displayName,
                    Spell = null,
                    DeviceSpell = devSpell,
                    DeviceIgnoreKnown = ignoreKnown,
                    DeviceIgnoreCosts = ignoreCosts,
                    ItemKey = itemKey,
                    Item = item,
                })
                .ToList();
        }

        return [];
    }

    /// <summary>A monster as a combatant: its track maxima rolled, every track at its start, and its spells before its actions.</summary>
    public static Combatant FromMonster(RuleSet rules, Definition monster, string name, Evaluator evaluator, int? levelOverride = null)
    {
        Creature creature = new(name);
        creature.Become(rules, monster, levelOverride);
        if (monster.Json.TryGetProperty("tracks", out JsonElement tracks))
        {
            foreach (JsonProperty entry in tracks.EnumerateObject())
            {
                Definition track = rules.Reference(monster, $"$.tracks.{entry.Name}");
                creature.Track(track.Id).Max = evaluator.Evaluate(rules.Expression(monster, $"$.tracks.{entry.Name}"), creature, null).Number;
            }
        }

        foreach (Definition track in rules.Tracks.Values)
        {
            evaluator.StartTrack(creature, track);
        }
        List<UseOption> uses = [];
        Dictionary<Definition, int> casts = [];
        if (monster.Json.TryGetProperty("spells", out JsonElement spells))
        {
            for (int index = 0; index < spells.GetArrayLength(); index++)
            {
                Definition spell = rules.Reference(monster, $"$.spells[{index}].spell");
                uses.AddRange(ReadSpellCombatUses(rules, spell, []));
                if (spells[index].TryGetProperty("per_day", out JsonElement perDay))
                {
                    casts[spell] = perDay.GetInt32();
                }
            }
        }

        uses.AddRange(ReadUses(rules, monster, "$.actions", []));
        Combatant combatant = new(name, creature, uses);
        combatant.AddReactions(rules, [monster]);
        foreach ((Definition spell, int count) in casts)
        {
            combatant.CastsLeft[spell] = count;
        }
        return combatant;
    }

    /// <summary>
    /// Rebuilds a monster's definition-backed actions without starting any
    /// tracks or evaluating a random expression. A continuation restore calls
    /// this source builder, then overwrites every mutable combat value from
    /// its saved <see cref="CombatantState"/>. Given a <paramref name="state"/>,
    /// the combatant acts on it, as on-map combat does with a hostile pack
    /// member's own state, and its casts left are the state's.
    /// </summary>
    internal static Combatant FromMonsterState(RuleSet rules, Definition monster, string name, DurableCombatantState? state = null)
    {
        Creature creature = new(name, state);
        creature.Become(rules, monster);
        List<UseOption> uses = [];
        Dictionary<Definition, int> casts = [];
        if (monster.Json.TryGetProperty("spells", out JsonElement spells))
        {
            for (int index = 0; index < spells.GetArrayLength(); index++)
            {
                Definition spell = rules.Reference(monster, $"$.spells[{index}].spell");
                uses.AddRange(ReadSpellCombatUses(rules, spell, []));
                if (spells[index].TryGetProperty("per_day", out JsonElement perDay))
                {
                    casts[spell] = perDay.GetInt32();
                }
            }
        }

        uses.AddRange(ReadUses(rules, monster, "$.actions", []));
        Combatant combatant = new(name, creature, uses);
        combatant.AddReactions(rules, [monster]);
        if (state is null)
        {
            foreach ((Definition spell, int count) in casts)
            {
                combatant.CastsLeft[spell] = count;
            }
        }

        return combatant;
    }

    /// <summary>
    /// Adds the reactions <paramref name="sources"/> list, once each, with the
    /// use each reacts with (the first its equipment allows, for from_item).
    /// </summary>
    private void AddReactions(RuleSet rules, IEnumerable<Definition> sources)
    {
        foreach (Definition source in sources)
        {
            if (!source.Json.TryGetProperty("reactions", out JsonElement reactions))
            {
                continue;
            }

            for (int index = 0; index < reactions.GetArrayLength(); index++)
            {
                Definition reaction = rules.Reference(source, $"$.reactions[{index}]");
                if (Reactions.Any(entry => entry.Reaction == reaction))
                {
                    continue;
                }

                if (ReadUse(rules, reaction, reaction.Json.GetProperty("use"), "$.use", Creature.Equipment).FirstOrDefault() is UseOption use)
                {
                    Reactions.Add((reaction, use));
                }
            }
        }
    }

    internal static List<UseOption> ReadUses(RuleSet rules, Definition owner, string path, IReadOnlyList<Definition> equipment)
    {
        List<UseOption> options = [];
        if (!owner.Json.TryGetProperty(path[2..], out JsonElement uses))
        {
            return options;
        }

        int index = 0;
        foreach (JsonElement use in uses.EnumerateArray())
        {
            options.AddRange(ReadUse(rules, owner, use, $"{path}[{index}]", equipment));
            index++;
        }

        return options;
    }

    /// <summary>The options one use gives: itself, or with from_item one per equipped item of the kind that fills its parameters.</summary>
    private static List<UseOption> ReadUse(RuleSet rules, Definition owner, JsonElement use, string at, IReadOnlyList<Definition> equipment)
    {
        List<UseOption> options = [];
        Definition action = rules.Reference(owner, $"{at}.action");
        List<string> parameters = action.Json.TryGetProperty("parameters", out JsonElement declared)
            ? declared.EnumerateArray().Select(parameter => parameter.GetString()!).ToList()
            : [];
        Dictionary<string, CompiledExpression> given = [];
        Dictionary<string, ParameterSource> givenSources = [];
        foreach (string parameter in parameters)
        {
            string paramPath = $"{at}.{parameter}";
            if (rules.TryExpression(owner, paramPath, out CompiledExpression? expression))
            {
                given[parameter] = expression!;
                givenSources[parameter] = new ParameterSource(owner, paramPath);
            }
        }

        string name = use.TryGetProperty("name", out JsonElement named) ? named.GetString()! : action.Name;
        if (!use.TryGetProperty("from_item", out JsonElement kind))
        {
            options.Add(new UseOption(action, name, given, ParameterSources: givenSources));
            return options;
        }

        string itemKind = kind.GetString()!;

        // One option per equipped item of the kind that has every missing parameter.
        IEnumerable<(Definition Def, ItemCopy? Copy)> itemEntries = equipment is ItemList itemList
            ? itemList.Copies.Select(c => (c.Item, (ItemCopy?)c))
            : equipment.Select(d => (d, (ItemCopy?)null));
        foreach ((Definition item, ItemCopy? copy) in itemEntries.Where(entry => entry.Def.Json.GetProperty("kind").GetString() == itemKind))
        {
            Dictionary<string, CompiledExpression> filled = new(given);
            Dictionary<string, ParameterSource> filledSources = new(givenSources);
            foreach (string parameter in parameters.Where(parameter => !given.ContainsKey(parameter)))
            {
                string itemParamPath = $"$.parameters.{parameter}";
                if (rules.TryExpression(item, itemParamPath, out CompiledExpression? fromItem))
                {
                    filled[parameter] = fromItem!;
                    filledSources[parameter] = new ParameterSource(item, itemParamPath);
                }
            }

            if (filled.Count == parameters.Count)
            {
                string label = copy?.DisplayName ?? item.Name;
                string itemName = use.TryGetProperty("name", out _)
                    ? name
                    : action.Name.EndsWith($" ({label})", StringComparison.Ordinal)
                        ? action.Name
                        : $"{action.Name} ({label})";
                options.Add(new UseOption(action, itemName, filled, FromItem: itemKind, ParameterSources: filledSources, ItemCopy: copy));
            }
        }

        return options;
    }
}
