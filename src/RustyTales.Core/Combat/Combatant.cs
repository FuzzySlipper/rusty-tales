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
/// <param name="ItemKey">The <see cref="CombatItem.Key"/> consumed when this use comes from an item's <c>combat_use</c>.</param>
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
    bool DeviceIgnoreCosts = true,
    Definition? FromItemDef = null);

/// <summary>The form a <see cref="Combatant"/> has assumed, and what it needs to take its own again.</summary>
internal sealed class CombatTransformRecord
{
    public required Definition Form { get; init; }

    public required string DisplayName { get; init; }

    /// <summary>The stats the assumed form replaces, as they are now.</summary>
    public required Dictionary<string, decimal> FormValues { get; init; }

    public required Dictionary<string, decimal?> OriginalTrackMaximums { get; init; }

    public required string TracksMode { get; init; }

    public int? RemainingRounds { get; set; }

    public bool AppliedThisTurn { get; set; }

    /// <summary>Whether the fighter has its own track maxima back for a moment, for a change to them.</summary>
    public bool Lifted { get; set; }

    /// <summary>Remembers what permanent changes move in this record; calling the result puts it back.</summary>
    public Action Remember()
    {
        Dictionary<string, decimal> values = new(FormValues);
        Dictionary<string, decimal?> maximums = new(OriginalTrackMaximums);
        return () =>
        {
            FormValues.Clear();
            OriginalTrackMaximums.Clear();
            foreach ((string stat, decimal value) in values)
            {
                FormValues[stat] = value;
            }

            foreach ((string track, decimal? maximum) in maximums)
            {
                OriginalTrackMaximums[track] = maximum;
            }
        };
    }
}

/// <summary>A creature in a fight: its side, state for this combat, and the actions it can take.</summary>
public sealed class Combatant
{
    private Combatant(Character character)
    {
        Character = character;
        Id = character.Id;
        Name = character.Name;
        Creature = character.ToLiveCreature(character.Name);
    }

    public string Name { get; private set; }

    /// <summary>Its character's permanent ID; in a fight outside any campaign, one that says its side and place.</summary>
    public string Id { get; internal set; }

    /// <summary>Its character as expressions read it, acting on the character's own state.</summary>
    public Creature Creature { get; }

    /// <summary>Who is fighting. What happens to the fighter happens to them.</summary>
    public Character Character { get; }

    /// <summary>Tactical footprint width in grid cells (minimum 1).</summary>
    public int FootprintWidth => Math.Max(1, Creature.FootprintWidth);

    /// <summary>Tactical footprint height in grid cells (minimum 1).</summary>
    public int FootprintHeight => Math.Max(1, Creature.FootprintHeight);

    /// <summary>All grid cells occupied by this combatant when anchored at <paramref name="anchor"/>.</summary>
    public IEnumerable<Cell> OccupiedCells(Cell anchor) => Creature.OccupiedCells(anchor);

    /// <summary>All grid cells currently occupied by this combatant.</summary>
    public IEnumerable<Cell> OccupiedCells() => Creature.OccupiedCells();

    /// <summary>Whether this member's next turn is supplied by the live caller or the automatic policy.</summary>
    public CombatControlMode Controller { get; set; } = CombatControlMode.Automatic;

    /// <summary>What it can take, in order of preference; the fight adds its combat definition's actions every creature has.</summary>
    public List<UseOption> Uses { get; } = [];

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

    /// <summary>Optional authored unknown name on a character definition.</summary>
    public static string? UnknownNameOf(Definition definition) =>
        definition.Json.TryGetProperty("unknown_name", out JsonElement unknown) && unknown.ValueKind == JsonValueKind.String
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

    /// <summary>The prepared copies its character has left; casting a spell in <see cref="Preparing"/> uses one.</summary>
    public IReadOnlyList<Definition> Prepared => Character.Prepared ?? [];

    /// <summary>Casts left of spells it has a number of times a day; those cost nothing else.</summary>
    public Dictionary<Definition, int> CastsLeft => Creature.Durable.CastsLeft;

    /// <summary>The pack its character's party shares, when it does.</summary>
    public Pack? SharedPack { get; init; }

    /// <summary>What it wears and carries now, each item in its own place.</summary>
    public IReadOnlyList<CombatItem> Items
    {
        get
        {
            IEnumerable<CombatItem> own = CombatItem.Worn(Character.Equipment).Concat(CombatItem.Carried(Character.Pack));
            return (SharedPack is Pack shared ? own.Concat(CombatItem.Carried(shared, shared: true)) : own).ToList();
        }
    }

    /// <summary>
    /// The item <paramref name="use"/> is made with, or null when it has gone. An item keeps its use while
    /// others are taken off, though the place that names it moves up.
    /// </summary>
    internal CombatItem? ItemOf(UseOption use) => use.ItemKey is not string key
        ? null
        : Items.FirstOrDefault(item => use.ItemCopy is ItemCopy copy ? ReferenceEquals(item.Copy.Identity, copy.Identity) : item.Key == key);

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

        CombatItem? copy = ItemOf(use);
        if (copy is null || copy.Item != use.Item)
        {
            return false;
        }

        if (use.DeviceSpell is Definition devSpell && use.Item is not null && ItemProperties.ConsumesDeviceSpell(use.Item))
        {
            return copy.Copy.InscribedSpells is null
                || copy.Copy.InscribedSpells.Contains(devSpell.QualifiedId, StringComparer.Ordinal);
        }

        int needed = use.Item is not null && use.DeviceSpell is not null
            ? ItemProperties.DeviceSpellChargesPerCast(use.Item)
            : 1;
        return copy.Charges is null || copy.Charges >= needed;
    }

    /// <summary>Finds every carried or equipped item copy matching <paramref name="spec"/> in deterministic priority order (equipped, personal pack, shared pack).</summary>
    internal List<CombatItem> FindAmmoItems(RuleSet rules, ItemProperties.AmmoSpec spec, ItemCopy? weaponCopy)
    {
        List<CombatItem> matches = [];
        if (spec.SelfConsume)
        {
            if (weaponCopy is not null)
            {
                CombatItem? exact = Items.FirstOrDefault(ci => ReferenceEquals(ci.Copy.Identity, weaponCopy.Identity));
                if (exact is not null)
                {
                    matches.Add(exact);
                }

                foreach (CombatItem ci in Items)
                {
                    if (ci.Item == weaponCopy.Item && (exact is null || !ReferenceEquals(ci.Copy.Identity, exact.Copy.Identity)))
                    {
                        matches.Add(ci);
                    }
                }
            }

            return matches;
        }

        if (spec.Item is null && spec.Kind is null && spec.Tag is null)
        {
            return matches;
        }

        foreach (CombatItem ci in Items)
        {
            if (weaponCopy is not null && ReferenceEquals(ci.Copy.Identity, weaponCopy.Identity))
            {
                continue;
            }

            if (spec.Item is Definition reqItem && ci.Item != reqItem)
            {
                continue;
            }

            if (spec.Kind is string reqKind
                && (!ci.Item.Json.TryGetProperty("kind", out JsonElement kindEl) || !string.Equals(kindEl.GetString(), reqKind, StringComparison.Ordinal)))
            {
                continue;
            }

            if (spec.Tag is string reqTag
                && (!rules.Tags.TryGetValue(ci.Item, out HashSet<string>? tags) || !tags.Contains(reqTag)))
            {
                continue;
            }

            if ((ci.Charges ?? ci.Copy.Count) > 0)
            {
                matches.Add(ci);
            }
        }

        return matches;
    }

    /// <summary>Finds the live <see cref="CombatItem"/> backing a weapon copy, if any.</summary>
    internal CombatItem? FindWeaponItem(ItemCopy? weaponCopy)
    {
        if (weaponCopy is null)
        {
            return null;
        }

        return Items.FirstOrDefault(ci => ReferenceEquals(ci.Copy.Identity, weaponCopy.Identity))
            ?? Items.FirstOrDefault(ci => ci.Item == weaponCopy.Item && !ci.IsSharedPack);
    }

    /// <summary>Total ammunition units available for <paramref name="use"/>, or null when the use requires no ammunition.</summary>
    internal int? AmmoRemaining(RuleSet rules, UseOption use, out ItemProperties.AmmoSpec? spec)
    {
        spec = ItemProperties.ResolveAmmoSpec(rules, use.Item ?? use.FromItemDef ?? use.ItemCopy?.Item, use.Action);
        if (spec is null)
        {
            return null;
        }

        if (spec.LoadedState is string loadedKey)
        {
            ItemCopy? liveWeapon = FindWeaponItem(use.ItemCopy)?.Copy ?? use.ItemCopy;
            if (liveWeapon is null || !liveWeapon.State.TryGetValue(loadedKey, out Kernel.Expressions.Value stateVal))
            {
                return 0;
            }

            return stateVal.Type switch
            {
                Kernel.Expressions.ExprType.Boolean => stateVal.Boolean ? spec.PerShot : 0,
                Kernel.Expressions.ExprType.Number => (int)Math.Max(0m, decimal.Floor(stateVal.Number)),
                _ => 0,
            };
        }

        int total = 0;
        foreach (CombatItem ci in FindAmmoItems(rules, spec, use.ItemCopy))
        {
            total += ci.Charges ?? ci.Copy.Count;
        }

        return total;
    }

    /// <summary>True when <paramref name="use"/> either needs no ammunition or has at least <c>per_shot</c> units available.</summary>
    internal bool CanUseAmmo(RuleSet rules, UseOption use)
    {
        int? remaining = AmmoRemaining(rules, use, out ItemProperties.AmmoSpec? spec);
        return spec is null || (remaining ?? 0) >= spec.PerShot;
    }

    /// <summary>Remaining charges for an item-backed use, or null when not charge-tracked.</summary>
    public int? ItemCharges(UseOption use)
    {
        return ItemOf(use)?.Charges;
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
            Character.Prepared!.Remove(spell);
        }
    }

    /// <summary>Gives it another name for this fight, where two fighters share one.</summary>
    internal void Rename(string name)
    {
        Name = name;
        Creature.Label = name;
    }

    /// <summary>
    /// A character as a combatant: the spells and actions its definition gives it, the spells it knows, then its
    /// classes' actions in the order the classes were taken, then its features' actions, with item parameters
    /// from its equipment, then combat-usable items. A use already given (the same action, name and item key) is
    /// listed once. It acts on the character itself: its tracks, conditions, prepared spells and items.
    /// </summary>
    /// <param name="sharedPack">The pack the character's party shares, when it does.</param>
    public static Combatant FromCharacter(RuleSet rules, Character character, Pack? sharedPack = null)
    {
        Combatant combatant = new(character) { SharedPack = sharedPack };
        combatant.RefreshUsesAndReactions(rules, null);
        if (character.Template?.TryGet("combat.control", out JsonElement control) == true
            && control.ValueKind == JsonValueKind.String)
        {
            combatant.Controller = control.GetString() switch
            {
                "automatic" => CombatControlMode.Automatic,
                "manual" => CombatControlMode.Manual,
                _ => combatant.Controller,
            };
        }

        IReadOnlyList<CombatItem> items = combatant.Items;
        IEnumerable<Definition> spells = Domains.SpellAccess.EffectiveCombatSpells(rules, character, items)
            .Concat(items.SelectMany(item => item.Copy.ResolvedDeviceSpells(rules)));
        combatant.Preparing.UnionWith(spells.Where(spell => CharacterRules.NeedsPreparing(rules, character, spell)));
        if (combatant.Preparing.Count > 0)
        {
            // The fight uses up the prepared copies themselves, so what a rest prepared is written out first.
            character.Prepared ??= CharacterRules.PreparedLeft(rules, character);
        }

        return combatant;
    }

    /// <summary>
    /// Reads its character's sheet again (levels, scores, bonuses, gear) after something changed it. A form
    /// it has assumed keeps the stats that form replaces.
    /// </summary>
    internal void RefreshSheet()
    {
        Character.WriteSheet(Creature);
        if (ActiveTransform is not CombatTransformRecord active)
        {
            return;
        }

        Creature.Template = active.Form;
        foreach ((string stat, decimal value) in active.FormValues)
        {
            Creature.Values[stat] = value;
        }
    }

    /// <summary>
    /// Rebuilds its <see cref="Uses"/> and <see cref="Reactions"/> from what its character is and has now, or
    /// from the form it has assumed. <paramref name="combat"/> adds the actions every creature has in the fight.
    /// </summary>
    internal void RefreshUsesAndReactions(RuleSet rules, Definition? combat)
    {
        // A form it has assumed fights only as that form does.
        List<UseOption> rebuilt = Creature.Template is Definition nature ? NaturalUses(rules, nature, ActiveTransform is null ? Creature.Equipment : [], combat) : [];
        // Acting at a class's level isn't having the class: only one it took gives it anything to do.
        List<Definition> learned = Character.Levels.Count > 0 ? Creature.ClassLevels.Keys.Concat(Creature.Features.Distinct()).ToList() : Creature.Features.Distinct().ToList();
        if (ActiveTransform is null)
        {
            // Known spells (sheet + carried spellbook items) come first, so a caster casts while it can pay.
            IReadOnlyList<CombatItem> items = Items;
            IEnumerable<UseOption> own = Domains.SpellAccess.EffectiveCombatSpells(rules, Character, items)
                .SelectMany(spell => ReadSpellCombatUses(rules, spell, Creature.Equipment, combat))
                .Concat(learned.SelectMany(source => ReadUses(rules, source, "$.actions", Creature.Equipment)))
                .Concat(items
                    .Where(item => item.Identified && ItemProperties.HasCombatUse(item.Item))
                    .SelectMany(item => ReadItemCombatUse(rules, item)));
            rebuilt.AddRange(own
                .DistinctBy(use => (use.Action, use.Name, use.ItemKey, use.DeviceSpell))
                .Where(use => !rebuilt.Any(given => given.Action == use.Action && given.Name == use.Name && given.ItemKey == use.ItemKey && given.DeviceSpell == use.DeviceSpell))
                .ToList());
        }

        if (combat is not null)
        {
            rebuilt.AddRange(ReadUses(rules, combat, "$.actions", Creature.Equipment)
                .Where(common => !rebuilt.Any(own => own.Action == common.Action && own.Name == common.Name))
                .ToList());
        }

        Uses.Clear();
        Uses.AddRange(rebuilt);
        Reactions.Clear();
        if (Creature.Template is Definition natural)
        {
            AddReactions(rules, [natural], "combat.reactions");
        }

        if (ActiveTransform is null)
        {
            AddReactions(rules, learned, "reactions");
        }
    }

    /// <summary>What <paramref name="definition"/> itself gives whoever is made from it, or takes its form: its spells, then its actions.</summary>
    private static List<UseOption> NaturalUses(RuleSet rules, Definition definition, IReadOnlyList<Definition> equipment, Definition? combat)
    {
        List<UseOption> uses = [];
        if (definition.TryGet("combat.spells", out JsonElement spells))
        {
            for (int index = 0; index < spells.GetArrayLength(); index++)
            {
                uses.AddRange(ReadSpellCombatUses(rules, rules.Reference(definition, $"$.combat.spells[{index}].spell"), equipment, combat));
            }
        }

        uses.AddRange(ReadUses(rules, definition, "$.combat.actions", equipment));
        return uses;
    }

    private static IEnumerable<UseOption> ReadSpellCombatUses(RuleSet rules, Definition spell, IReadOnlyList<Definition> equipment, Definition? combat = null)
    {
        if (CharacterRules.IsInertSpell(spell))
        {
            return [];
        }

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

    private static IEnumerable<UseOption> ReadItemCombatUse(RuleSet rules, CombatItem item) =>
        ReadItemCombatUse(rules, item.Item, item.Key, item.DisplayName, item.Copy).Select(use => use with { ItemCopy = item.Copy });

    internal static List<UseOption> ReadItemCombatUse(RuleSet rules, Definition item, string? itemKey, string displayName, ItemCopy? copy = null)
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

        if (ItemProperties.DeviceSpellAllowsContext(item, "combat"))
        {
            IReadOnlyList<Definition> deviceSpells = copy is not null
                ? copy.ResolvedDeviceSpells(rules)
                : ItemProperties.DeviceSpells(rules, item);
            if (deviceSpells.Count > 0)
            {
                bool ignoreKnown = ItemProperties.DeviceSpellIgnoresKnown(item);
                bool ignoreCosts = ItemProperties.DeviceSpellIgnoresCosts(item);
                bool isMultiDef = (item.Json.TryGetProperty("device_spells", out JsonElement tl) && tl.ValueKind == JsonValueKind.Array && tl.GetArrayLength() > 0)
                    || (item.Json.TryGetProperty("device_spell", out JsonElement d) && d.ValueKind == JsonValueKind.Object
                        && d.TryGetProperty("spells", out JsonElement dl) && dl.ValueKind == JsonValueKind.Array && dl.GetArrayLength() > 0);
                List<UseOption> options = [];
                HashSet<Definition> seen = [];
                foreach (Definition devSpell in deviceSpells)
                {
                    if (!seen.Add(devSpell) || !devSpell.Json.TryGetProperty("effect", out JsonElement devEffect))
                    {
                        continue;
                    }

                    string optionName = isMultiDef || deviceSpells.Count > 1
                        ? $"{displayName}: {devSpell.Name}"
                        : displayName;
                    options.AddRange(ReadUse(rules, devSpell, devEffect, "$.effect", [])
                        .Select(use => use with
                        {
                            Name = optionName,
                            Spell = null,
                            DeviceSpell = devSpell,
                            DeviceIgnoreKnown = ignoreKnown,
                            DeviceIgnoreCosts = ignoreCosts,
                            ItemKey = itemKey,
                            Item = item,
                        }));
                }

                return options;
            }
        }

        return [];
    }

    /// <summary>
    /// Builds the combat <see cref="UseOption"/>(s) for a specific device spell <paramref name="devSpell"/> cast through
    /// <paramref name="item"/>, even after the spell has been erased from the live copy or the device has been depleted (#13370 R13370-13).
    /// </summary>
    internal static IReadOnlyList<UseOption> ReadDeviceSpellCombatUse(
        RuleSet rules,
        Definition item,
        Definition devSpell,
        string? itemKey,
        string optionName)
    {
        if (!devSpell.Json.TryGetProperty("effect", out JsonElement devEffect))
        {
            return [];
        }

        bool ignoreKnown = ItemProperties.DeviceSpellIgnoresKnown(item);
        bool ignoreCosts = ItemProperties.DeviceSpellIgnoresCosts(item);
        return ReadUse(rules, devSpell, devEffect, "$.effect", [])
            .Select(use => use with
            {
                Name = optionName,
                Spell = null,
                DeviceSpell = devSpell,
                DeviceIgnoreKnown = ignoreKnown,
                DeviceIgnoreCosts = ignoreCosts,
                ItemKey = itemKey,
                Item = item,
            })
            .ToList();
    }

    /// <summary>A new character made from <paramref name="definition"/>, as a combatant.</summary>
    public static Combatant FromDefinition(RuleSet rules, Definition definition, string name, Evaluator evaluator, int? levelOverride = null) =>
        FromCharacter(rules, CharacterMaker.Make(rules, definition, name, evaluator, levelOverride));

    /// <summary>
    /// Adds the reactions <paramref name="sources"/> list, once each, with the
    /// use each reacts with (the first its equipment allows, for from_item).
    /// </summary>
    private void AddReactions(RuleSet rules, IEnumerable<Definition> sources, string field)
    {
        foreach (Definition source in sources)
        {
            if (!source.TryGet(field, out JsonElement reactions))
            {
                continue;
            }

            for (int index = 0; index < reactions.GetArrayLength(); index++)
            {
                Definition reaction = rules.Reference(source, $"$.{field}[{index}]");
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
        if (!owner.TryGet(path[2..], out JsonElement uses))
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
                options.Add(new UseOption(action, itemName, filled, FromItem: itemKind, ParameterSources: filledSources, ItemCopy: copy, FromItemDef: item));
            }
        }

        return options;
    }
}
