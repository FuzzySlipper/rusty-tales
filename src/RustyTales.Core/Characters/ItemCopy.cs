using System.Collections;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using RustyTales.Core.Conditions;
using RustyTales.Core.Definitions;
using RustyTales.Core.Rules;
using RustyTales.Kernel.Expressions;
using RustyTales.Kernel.Random;

namespace RustyTales.Core.Characters;

/// <summary>
/// One carried or equipped copy of an item and its per-copy state: one value
/// for each state key the item carries (<see cref="ItemStates"/>). The
/// built-in keys <c>identified</c>, <c>cursed</c> and <c>charges</c> are kept
/// here like any key a ruleset declares with an <c>item_state</c>.
/// </summary>
public sealed record ItemCopy
{
    public const int MaxNestingDepth = 8;

    private static readonly IReadOnlyList<ItemCopy?> EmptyContents = [];

    private static readonly IReadOnlyList<ActiveCondition> EmptyConditions = [];

    private static readonly IReadOnlyDictionary<string, Value> EmptyProps = new Dictionary<string, Value>(StringComparer.Ordinal);

    private readonly SortedDictionary<string, Value> _state;

    /// <summary>A copy holding <paramref name="state"/>, optional nested <paramref name="contents"/>, optional <paramref name="owner"/>, optional active <paramref name="conditions"/>, optional per-copy inscribed <paramref name="inscribedSpells"/>, and optional per-copy overrides (<paramref name="customName"/>, <paramref name="customUnknownName"/>, <paramref name="customCost"/>, <paramref name="customWeight"/>, <paramref name="props"/>); keys the item doesn't carry are dropped, and carried keys missing from it take the item's start values.</summary>
    public ItemCopy(
        Definition item,
        IReadOnlyDictionary<string, Value>? state = null,
        IReadOnlyList<ItemCopy?>? contents = null,
        string? owner = null,
        IReadOnlyList<ActiveCondition>? conditions = null,
        IReadOnlyList<string>? inscribedSpells = null,
        string? customName = null,
        string? customUnknownName = null,
        decimal? customCost = null,
        decimal? customWeight = null,
        IReadOnlyDictionary<string, Value>? props = null)
    {
        Item = item;
        CustomName = string.IsNullOrWhiteSpace(customName) ? null : customName.Trim();
        CustomUnknownName = string.IsNullOrWhiteSpace(customUnknownName) ? null : customUnknownName.Trim();
        CustomCost = customCost is decimal c ? Math.Max(0m, c) : null;
        CustomWeight = customWeight is decimal w ? Math.Max(0m, w) : null;
        _state = new SortedDictionary<string, Value>(StringComparer.Ordinal);
        foreach ((string key, Value start) in ItemStates.StartOf(item))
        {
            _state[key] = state is not null && state.TryGetValue(key, out Value given) ? given : start;
        }

        if (CustomUnknownName is not null && !_state.ContainsKey(ItemStates.Identified))
        {
            _state[ItemStates.Identified] = state is not null
                && state.TryGetValue(ItemStates.Identified, out Value givenId)
                && givenId.Type == ExprType.Boolean
                    ? givenId
                    : Value.Of(true);
        }

        Contents = TrimContents(contents);
        Owner = string.IsNullOrWhiteSpace(owner) ? null : owner.Trim();
        Conditions = conditions is null || conditions.Count == 0
            ? EmptyConditions
            : conditions.Select(c => c.Copy()).ToArray();
        InscribedSpells = inscribedSpells is null
            ? null
            : IsSpellbook
                ? inscribedSpells
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Select(s => s.Trim())
                    .Distinct(StringComparer.Ordinal)
                    .ToArray()
                : inscribedSpells
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Select(s => s.Trim())
                    .ToArray();
        if (props is not null && props.Count > 0)
        {
            SortedDictionary<string, Value> sortedProps = new(StringComparer.Ordinal);
            foreach ((string k, Value v) in props)
            {
                if (!string.IsNullOrWhiteSpace(k))
                {
                    sortedProps[k.Trim()] = v;
                }
            }

            Props = sortedProps.Count > 0 ? sortedProps : EmptyProps;
        }
        else
        {
            Props = EmptyProps;
        }
    }

    public Definition Item { get; }

    /// <summary>Optional per-copy identified display name override (null to use the item definition's <c>display_name</c>/<c>name</c>).</summary>
    public string? CustomName { get; }

    /// <summary>Optional per-copy unidentified display name override (null to use the item definition's <c>unknown_name</c>).</summary>
    public string? CustomUnknownName { get; }

    /// <summary>Optional per-copy unit cost override (null to use the item definition's <c>cost</c>).</summary>
    public decimal? CustomCost { get; }

    /// <summary>Optional per-copy unit weight override (null to use the item definition's <c>weight</c>).</summary>
    public decimal? CustomWeight { get; }

    /// <summary>Arbitrary per-copy scalar properties (<c>number | boolean | text</c>) carried by this copy, readable in scripts and expressions.</summary>
    public IReadOnlyDictionary<string, Value> Props { get; }

    /// <summary>Effective identified name (<see cref="CustomName"/> or <see cref="Definition.Name"/>).</summary>
    public string EffectiveName => CustomName ?? Item.Name;

    /// <summary>Effective unidentified name (<see cref="CustomUnknownName"/> or the item definition's <c>unknown_name</c>).</summary>
    public string? EffectiveUnknownName => CustomUnknownName ?? ItemProperties.UnknownName(Item);

    /// <summary>Effective unit cost (<see cref="CustomCost"/> or the item definition's <c>cost</c>).</summary>
    public decimal UnitCost => CustomCost ?? ItemProperties.UnitCost(Item);

    /// <summary>Effective unit weight (<see cref="CustomWeight"/> or the item definition's <c>weight</c>).</summary>
    public decimal UnitWeight => CustomWeight ?? Creature.WeightOf(Item);

    /// <summary>Optional owner reference for this copy (for example <c>"party"</c>, <c>"character:camp.hall.smith"</c>, or <c>"faction:britain"</c>; null when unowned).</summary>
    public string? Owner { get; }

    /// <summary>
    /// Which physical copy this is, for as long as the game runs: it survives
    /// <see cref="With"/> (a change to the copy's own state or contents) but not a new copy of the
    /// same item, so two equal copies stay apart. Not saved, and not part of equality.
    /// </summary>
    internal object Identity { get; private init; } = new();

    /// <summary>Every state key this copy's item carries, with this copy's value.</summary>
    public IReadOnlyDictionary<string, Value> State => _state;

    /// <summary>Items stored inside this container copy (by 0-based slot; empty when not a container or empty).</summary>
    public IReadOnlyList<ItemCopy?> Contents { get; }

    /// <summary>Active systemic conditions carried by this item copy (empty for default copies).</summary>
    public IReadOnlyList<ActiveCondition> Conditions { get; }

    /// <summary>
    /// Per-copy inscribed spell IDs when a spellbook's or multi-spell device/scroll's spells differ from its
    /// item definition's defaults (deduplicated for spellbooks; ordered duplicates preserved for device scrolls);
    /// null when this copy uses the item definition's declared spell list unchanged.
    /// </summary>
    public IReadOnlyList<string>? InscribedSpells { get; }

    /// <summary>Whether this item definition is marked <c>spellbook: true</c>.</summary>
    public bool IsSpellbook => Item.Json.TryGetProperty("spellbook", out JsonElement sbEl) && sbEl.ValueKind == JsonValueKind.True;

    /// <summary>All spell definitions currently stored inside this spellbook copy (empty when not a spellbook).</summary>
    public IReadOnlyList<Definition> ResolvedSpells(RuleSet rules)
    {
        if (!IsSpellbook)
        {
            return [];
        }

        List<Definition> result = [];
        HashSet<Definition> seen = [];
        if (InscribedSpells is not null)
        {
            foreach (string spellId in InscribedSpells)
            {
                if (rules.Find(DefinitionTypes.Spell, spellId, out _) is Definition spell && seen.Add(spell))
                {
                    result.Add(spell);
                }
            }

            return result;
        }

        if (Item.Json.TryGetProperty("spells", out JsonElement spellsEl) && spellsEl.ValueKind == JsonValueKind.Array)
        {
            int count = spellsEl.GetArrayLength();
            for (int i = 0; i < count; i++)
            {
                if (rules.TryReference(Item, $"$.spells[{i}]") is Definition spell && seen.Add(spell))
                {
                    result.Add(spell);
                }
            }
        }

        return result;
    }

    /// <summary>Returns a copy with <see cref="InscribedSpells"/> replaced, preserving identity, state, contents, owner, conditions, and per-copy attributes.</summary>
    public ItemCopy WithSpells(IReadOnlyList<string>? spellIds) =>
        new(Item, _state, Contents, Owner, Conditions, spellIds, CustomName, CustomUnknownName, CustomCost, CustomWeight, Props) { Identity = Identity };

    /// <summary>Returns a copy with <paramref name="spell"/> inscribed into this spellbook (no-op if already present), preserving identity and state.</summary>
    public ItemCopy WithInscribedSpell(RuleSet rules, Definition spell)
    {
        List<string> ids = ResolvedSpells(rules).Select(s => s.QualifiedId).ToList();
        if (!ids.Contains(spell.QualifiedId, StringComparer.Ordinal))
        {
            ids.Add(spell.QualifiedId);
        }

        return WithSpells(ids);
    }

    /// <summary>Returns a copy with one occurrence of <paramref name="spell"/> erased from its per-copy spell list (for multi-spell scrolls).</summary>
    public ItemCopy WithErasedSpell(RuleSet rules, Definition spell)
    {
        List<string> ids = ResolvedDeviceSpells(rules).Select(s => s.QualifiedId).ToList();
        int idx = ids.IndexOf(spell.QualifiedId);
        if (idx >= 0)
        {
            ids.RemoveAt(idx);
        }

        return WithSpells(ids);
    }

    /// <summary>All spells currently selectable on this device/scroll copy (preserving duplicates for scrolls holding multiple copies of one spell).</summary>
    public IReadOnlyList<Definition> ResolvedDeviceSpells(RuleSet rules)
    {
        if (InscribedSpells is not null)
        {
            List<Definition> copySpells = [];
            foreach (string spellId in InscribedSpells)
            {
                if (rules.Find(DefinitionTypes.Spell, spellId, out _) is Definition s)
                {
                    copySpells.Add(s);
                }
            }

            return copySpells;
        }

        return ItemProperties.DeviceSpells(rules, Item);
    }

    /// <summary>Builds a mutable <see cref="ConditionSet"/> snapshot of this copy's active conditions.</summary>
    public ConditionSet CopyConditionSet() => ConditionSet.Of(Conditions);

    /// <summary>Returns a copy with <see cref="Conditions"/> replaced from <paramref name="conditions"/>, preserving identity, state, contents, owner, inscribed spells, and per-copy attributes.</summary>
    public ItemCopy WithConditions(ConditionSet conditions) =>
        new(Item, _state, Contents, Owner, conditions.Entries, InscribedSpells, CustomName, CustomUnknownName, CustomCost, CustomWeight, Props) { Identity = Identity };

    /// <summary>Returns a copy with <see cref="Conditions"/> replaced, preserving identity, state, contents, owner, inscribed spells, and per-copy attributes.</summary>
    public ItemCopy WithConditions(IReadOnlyList<ActiveCondition>? conditions) =>
        new(Item, _state, Contents, Owner, conditions, InscribedSpells, CustomName, CustomUnknownName, CustomCost, CustomWeight, Props) { Identity = Identity };

    /// <summary>Returns a fresh copy with identical state, optional contents, owner, conditions, inscribed spells, and generated attributes, but a new physical <see cref="Identity"/>.</summary>
    public ItemCopy Duplicate(bool includeContents = true)
    {
        ItemCopy?[]? clonedContents = !includeContents || Contents.Count == 0
            ? null
            : Contents.Select(child => child?.Duplicate(includeContents: true)).ToArray();
        return new ItemCopy(
            Item,
            _state,
            clonedContents,
            Owner,
            Conditions,
            InscribedSpells,
            CustomName,
            CustomUnknownName,
            CustomCost,
            CustomWeight,
            Props);
    }

    /// <summary>Returns a copy with <see cref="CustomName"/> replaced (null clears the override), preserving identity and all other copy data.</summary>
    public ItemCopy WithName(string? customName) =>
        new(Item, _state, Contents, Owner, Conditions, InscribedSpells, customName, CustomUnknownName, CustomCost, CustomWeight, Props) { Identity = Identity };

    /// <summary>Returns a copy with <see cref="CustomUnknownName"/> replaced (null clears the override), preserving identity and all other copy data.</summary>
    public ItemCopy WithUnknownName(string? customUnknownName) =>
        new(Item, _state, Contents, Owner, Conditions, InscribedSpells, CustomName, customUnknownName, CustomCost, CustomWeight, Props) { Identity = Identity };

    /// <summary>Returns a copy with <see cref="CustomCost"/> replaced (null clears the override), preserving identity and all other copy data.</summary>
    public ItemCopy WithCost(decimal? customCost) =>
        new(Item, _state, Contents, Owner, Conditions, InscribedSpells, CustomName, CustomUnknownName, customCost, CustomWeight, Props) { Identity = Identity };

    /// <summary>Returns a copy with <see cref="CustomWeight"/> replaced (null clears the override), preserving identity and all other copy data.</summary>
    public ItemCopy WithWeight(decimal? customWeight) =>
        new(Item, _state, Contents, Owner, Conditions, InscribedSpells, CustomName, CustomUnknownName, CustomCost, customWeight, Props) { Identity = Identity };

    /// <summary>Returns a copy with <see cref="Props"/> replaced, preserving identity and all other copy data.</summary>
    public ItemCopy WithProps(IReadOnlyDictionary<string, Value>? props) =>
        new(Item, _state, Contents, Owner, Conditions, InscribedSpells, CustomName, CustomUnknownName, CustomCost, CustomWeight, props) { Identity = Identity };

    /// <summary>Returns a copy with <paramref name="patch"/> shallow-merged into <see cref="Props"/> (<c>null</c> removes a key), preserving identity and all other copy data.</summary>
    public ItemCopy WithMergedProps(IReadOnlyDictionary<string, Value?> patch)
    {
        if (patch.Count == 0)
        {
            return this;
        }

        Dictionary<string, Value> merged = new(Props, StringComparer.Ordinal);
        foreach ((string key, Value? value) in patch)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            string trimmed = key.Trim();
            if (value is Value scalar)
            {
                merged[trimmed] = scalar;
            }
            else
            {
                merged.Remove(trimmed);
            }
        }

        return WithProps(merged);
    }

    /// <summary>Whether this item definition declares a <c>container</c> block.</summary>
    public bool IsContainer => ContainerSpaces > 0;

    /// <summary>How many item slots this container holds (0 when not a container).</summary>
    public int ContainerSpaces => Item.Json.TryGetProperty("container", out JsonElement container)
        && container.TryGetProperty("spaces", out JsonElement spaces)
        ? Math.Max(0, spaces.GetInt32())
        : 0;

    /// <summary>Optional maximum weight of items inside this container (null when unbounded).</summary>
    public decimal? ContainerMaxWeight => Item.Json.TryGetProperty("container", out JsonElement container)
        && container.TryGetProperty("max_weight", out JsonElement maxW)
        ? maxW.GetDecimal()
        : null;

    /// <summary>Multiplier applied to contents' weight when computing carried weight (defaults to 1).</summary>
    public decimal ContainerWeightMultiplier => Item.Json.TryGetProperty("container", out JsonElement container)
        && container.TryGetProperty("weight_multiplier", out JsonElement mult)
        ? mult.GetDecimal()
        : 1m;

    /// <summary>Raw combined weight of every item stored inside this container (recursively).</summary>
    public decimal ContentsWeight => Contents.OfType<ItemCopy>().Sum(child => child.TotalWeight);

    /// <summary>Total carried weight of this copy: unit weight × <see cref="Count"/> plus <see cref="ContainerWeightMultiplier"/> × <see cref="ContentsWeight"/>.</summary>
    public decimal TotalWeight => UnitWeight * Count + (Contents.Count == 0 ? 0m : ContainerWeightMultiplier * ContentsWeight);

    /// <summary>Enumerates this copy followed recursively by every item copy stored inside its container slots.</summary>
    public IEnumerable<ItemCopy> AllCopiesRecursive()
    {
        yield return this;
        foreach (ItemCopy child in Contents.OfType<ItemCopy>())
        {
            foreach (ItemCopy nested in child.AllCopiesRecursive())
            {
                yield return nested;
            }
        }
    }

    /// <summary>Whether this copy or any descendant inside it has <paramref name="identity"/> (prevents container cycles).</summary>
    internal bool ContainsIdentity(object identity)
    {
        if (ReferenceEquals(Identity, identity))
        {
            return true;
        }

        foreach (ItemCopy child in Contents.OfType<ItemCopy>())
        {
            if (child.ContainsIdentity(identity))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Maximum nesting depth of containers inside this copy (0 if empty or not a container).</summary>
    public int NestingDepth()
    {
        int deepest = 0;
        foreach (ItemCopy child in Contents.OfType<ItemCopy>())
        {
            int depth = 1 + child.NestingDepth();
            if (depth > deepest)
            {
                deepest = depth;
            }
        }

        return deepest;
    }

    /// <summary>First free 0-based container slot within <see cref="ContainerSpaces"/>, or -1 if full.</summary>
    public int FreeContainerCell()
    {
        int spaces = ContainerSpaces;
        for (int index = 0; index < spaces; index++)
        {
            if (index >= Contents.Count || Contents[index] is null)
            {
                return index;
            }
        }

        return -1;
    }

    /// <summary>Returns a copy with <see cref="Contents"/> replaced, preserving identity, state, owner, conditions, inscribed spells, and per-copy attributes.</summary>
    public ItemCopy WithContents(IReadOnlyList<ItemCopy?> contents) =>
        new(Item, _state, contents, Owner, Conditions, InscribedSpells, CustomName, CustomUnknownName, CustomCost, CustomWeight, Props) { Identity = Identity };

    /// <summary>Returns a copy with <see cref="Owner"/> replaced, preserving identity, state, contents, conditions, inscribed spells, and per-copy attributes.</summary>
    public ItemCopy WithOwner(string? owner) =>
        new(Item, _state, Contents, owner, Conditions, InscribedSpells, CustomName, CustomUnknownName, CustomCost, CustomWeight, Props) { Identity = Identity };

    /// <summary>Returns a copy with container slot <paramref name="cell"/> set to <paramref name="child"/> (null empties the slot).</summary>
    public ItemCopy PutInContainer(int cell, ItemCopy? child)
    {
        List<ItemCopy?> updated = [.. Contents];
        while (updated.Count <= cell)
        {
            updated.Add(null);
        }

        updated[cell] = child;
        return WithContents(updated);
    }

    /// <summary>Whether the item carries <paramref name="key"/>.</summary>
    public bool Carries(string key) => _state.ContainsKey(key);

    /// <summary>Whether the copy is identified; an item without an unknown_name always is.</summary>
    public bool Identified => !_state.TryGetValue(ItemStates.Identified, out Value value) || value.Boolean;

    /// <summary>Whether the copy is cursed; only an item authored cursed carries a curse.</summary>
    public bool Cursed => _state.TryGetValue(ItemStates.Cursed, out Value value) && value.Boolean;

    /// <summary>Charges left, or null when the item doesn't count charges.</summary>
    public int? Charges => _state.TryGetValue(ItemStates.Charges, out Value value) ? (int)decimal.Truncate(value.Number) : null;

    /// <summary>Stack/ammo count for stackable copies (1 when not stackable).</summary>
    public int Count => _state.TryGetValue(ItemStates.Count, out Value value) ? Math.Max(1, (int)decimal.Truncate(value.Number)) : 1;

    /// <summary>Optional per-copy level/tier/overloaded numeric parameter carried by this copy, or null when not declared.</summary>
    public int? Level => _state.TryGetValue(ItemStates.Level, out Value value) ? (int)decimal.Truncate(value.Number) : null;

    /// <summary>The copy with <paramref name="key"/> set to <paramref name="value"/>; unchanged when the item doesn't carry the key.</summary>
    public ItemCopy With(string key, Value value)
    {
        if (!_state.ContainsKey(key))
        {
            return this;
        }

        Dictionary<string, Value> state = new(_state, StringComparer.Ordinal) { [key] = value };
        return new ItemCopy(Item, state, Contents, Owner, Conditions, InscribedSpells, CustomName, CustomUnknownName, CustomCost, CustomWeight, Props) { Identity = Identity };
    }

    public ItemCopy WithIdentified(bool identified) => With(ItemStates.Identified, Value.Of(identified));

    public ItemCopy WithCursed(bool cursed) => With(ItemStates.Cursed, Value.Of(cursed));

    public ItemCopy WithCharges(int charges) => With(ItemStates.Charges, Value.Of(charges));

    public ItemCopy WithCount(int count) => With(ItemStates.Count, Value.Of(Math.Max(1, count)));

    /// <summary>A copy in its item's start state, unidentified when <paramref name="identified"/> is false and the item has an unknown_name.</summary>
    public static ItemCopy Default(Definition item, bool identified = true)
    {
        ItemCopy copy = new(item);
        return identified ? copy : copy.WithIdentified(false);
    }

    /// <summary>Whether every key holds the item's start value, the container is empty, no owner/custom attributes/props are set, no conditions are active, and no custom spellbook spells are inscribed, so the copy is written as its bare ID.</summary>
    public bool IsDefault => Owner is null
        && CustomName is null
        && CustomUnknownName is null
        && CustomCost is null
        && CustomWeight is null
        && Props.Count == 0
        && Contents.Count == 0
        && Conditions.Count == 0
        && InscribedSpells is null
        && ItemStates.Changed(this) is null;

    public string DisplayName => Identified ? (CustomName ?? ItemProperties.FormatDisplayName(this)) : (EffectiveUnknownName ?? Item.Name);

    public bool Equals(ItemCopy? other)
    {
        if (other is null
            || other.Item != Item
            || !string.Equals(other.Owner, Owner, StringComparison.Ordinal)
            || !string.Equals(other.CustomName, CustomName, StringComparison.Ordinal)
            || !string.Equals(other.CustomUnknownName, CustomUnknownName, StringComparison.Ordinal)
            || other.CustomCost != CustomCost
            || other.CustomWeight != CustomWeight
            || other.Props.Count != Props.Count
            || other._state.Count != _state.Count
            || other.Contents.Count != Contents.Count
            || other.Conditions.Count != Conditions.Count
            || (other.InscribedSpells is null) != (InscribedSpells is null)
            || (InscribedSpells is not null && other.InscribedSpells!.Count != InscribedSpells.Count)
            || !_state.All(entry => other._state.TryGetValue(entry.Key, out Value value) && value == entry.Value)
            || !Props.All(entry => other.Props.TryGetValue(entry.Key, out Value value) && value == entry.Value))
        {
            return false;
        }

        if (InscribedSpells is not null)
        {
            for (int index = 0; index < InscribedSpells.Count; index++)
            {
                if (!string.Equals(InscribedSpells[index], other.InscribedSpells![index], StringComparison.Ordinal))
                {
                    return false;
                }
            }
        }

        for (int index = 0; index < Contents.Count; index++)
        {
            if (!Equals(Contents[index], other.Contents[index]))
            {
                return false;
            }
        }

        for (int index = 0; index < Conditions.Count; index++)
        {
            if (!Equals(Conditions[index], other.Conditions[index]))
            {
                return false;
            }
        }

        return true;
    }

    public override int GetHashCode()
    {
        HashCode hash = new();
        hash.Add(Item);
        hash.Add(Owner, StringComparer.Ordinal);
        hash.Add(CustomName, StringComparer.Ordinal);
        hash.Add(CustomUnknownName, StringComparer.Ordinal);
        hash.Add(CustomCost);
        hash.Add(CustomWeight);
        foreach ((string key, Value value) in Props)
        {
            hash.Add(key, StringComparer.Ordinal);
            hash.Add(value);
        }

        foreach ((string key, Value value) in _state)
        {
            hash.Add(key);
            hash.Add(value);
        }

        foreach (ItemCopy? child in Contents)
        {
            hash.Add(child);
        }

        foreach (ActiveCondition cond in Conditions)
        {
            hash.Add(cond);
        }

        if (InscribedSpells is not null)
        {
            foreach (string spellId in InscribedSpells)
            {
                hash.Add(spellId, StringComparer.Ordinal);
            }
        }

        return hash.ToHashCode();
    }

    private static IReadOnlyList<ItemCopy?> TrimContents(IReadOnlyList<ItemCopy?>? raw)
    {
        if (raw is null || raw.Count == 0)
        {
            return EmptyContents;
        }

        int last = raw.Count - 1;
        while (last >= 0 && raw[last] is null)
        {
            last--;
        }

        if (last < 0)
        {
            return EmptyContents;
        }

        ItemCopy?[] copy = new ItemCopy?[last + 1];
        for (int i = 0; i <= last; i++)
        {
            copy[i] = raw[i];
        }

        return copy;
    }
}

/// <summary>
/// Per-copy item state: the built-in keys and the start values an item's
/// copies carry. A ruleset declares more keys with <c>item_state</c>
/// definitions; an item carries the ones its <c>state</c> lists.
/// </summary>
public static class ItemStates
{
    /// <summary>Boolean, carried by an item with an unknown_name; starts true.</summary>
    public const string Identified = "identified";

    /// <summary>Boolean, carried by an item authored cursed; starts true.</summary>
    public const string Cursed = "cursed";

    /// <summary>Number, carried by an item with charges; starts at them.</summary>
    public const string Charges = "charges";

    /// <summary>Number, carried by a stackable item (stackable: true or max_stack > 1); starts at initial_count or 1.</summary>
    public const string Count = "count";

    /// <summary>Number, carried by an item declaring level (overloaded per-copy level/power/tier/ammo semantics); starts at level.</summary>
    public const string Level = "level";

    /// <summary>The built-in keys and their types.</summary>
    public static IReadOnlyDictionary<string, ExprType> BuiltIn { get; } = new Dictionary<string, ExprType>(StringComparer.Ordinal)
    {
        [Identified] = ExprType.Boolean,
        [Cursed] = ExprType.Boolean,
        [Charges] = ExprType.Number,
        [Count] = ExprType.Number,
        [Level] = ExprType.Number,
    };

    /// <summary>The keys copies of <paramref name="item"/> carry and their start values: the built-ins it has, then its declared state.</summary>
    public static IReadOnlyDictionary<string, Value> StartOf(Definition item)
    {
        return item.ItemStateStart ?? BuiltInStartOf(item);
    }

    /// <summary>The built-in keys <paramref name="item"/> carries, read from its fields.</summary>
    internal static Dictionary<string, Value> BuiltInStartOf(Definition item)
    {
        Dictionary<string, Value> start = new(StringComparer.Ordinal);
        if (ItemProperties.HasUnknownName(item))
        {
            start[Identified] = Value.Of(true);
        }

        if (item.Json.TryGetProperty("cursed", out JsonElement cursedEl) && cursedEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            start[Cursed] = Value.Of(cursedEl.GetBoolean());
        }

        if (ItemProperties.InitialCharges(item) is int charges)
        {
            start[Charges] = Value.Of(charges);
        }
        else if (ItemProperties.IsRechargeable(item))
        {
            start[Charges] = Value.Of(ItemProperties.MaxCharges(item) ?? 0);
        }

        if (ItemProperties.IsStackable(item))
        {
            start[Count] = Value.Of(ItemProperties.InitialCount(item));
        }

        if (ItemProperties.InitialLevel(item) is int level)
        {
            start[Level] = Value.Of(level);
        }

        return start;
    }

    /// <summary>The keys whose value differs from the item's start, as JSON scalars; null when the copy is in its start state.</summary>
    public static Dictionary<string, JsonElement>? Changed(ItemCopy copy)
    {
        IReadOnlyDictionary<string, Value> startMap = StartOf(copy.Item);
        Dictionary<string, JsonElement>? changed = null;
        foreach ((string key, Value value) in copy.State)
        {
            Value baseline = startMap.TryGetValue(key, out Value declaredStart)
                ? declaredStart
                : key == Identified ? Value.Of(true) : Value.Of(0m);
            if (value != baseline)
            {
                changed ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                changed[key] = value.Type switch
                {
                    ExprType.Number => JsonSerializer.SerializeToElement(value.Number, CoreJsonContext.Default.Decimal),
                    ExprType.Boolean => JsonSerializer.SerializeToElement(value.Boolean, CoreJsonContext.Default.Boolean),
                    _ => JsonSerializer.SerializeToElement(value.Text, CoreJsonContext.Default.String),
                };
            }
        }

        return changed;
    }

    /// <summary>
    /// A copy of <paramref name="item"/> with the given state values over its
    /// start values. Each key must be one the item carries and each value a
    /// JSON scalar of the key's type; problems go to <paramref name="error"/>(path, message).
    /// </summary>
    public static ItemCopy Read(
        Definition item,
        IEnumerable<KeyValuePair<string, JsonElement>> given,
        string at,
        Action<string, string> error,
        bool enforceStackBounds = false,
        string? customUnknownName = null)
    {
        return ReadWithPaths(item, given.Select(kv => (kv.Key, kv.Value, $"{at}.{kv.Key}")), error, enforceStackBounds, customUnknownName);
    }

    /// <summary>
    /// Reads an item entry's state overrides from optional nested <c>state</c> plus top-level shorthand fields
    /// (<c>level</c>, <c>charges</c>, <c>count</c>, <c>identified</c>, <c>cursed</c>), reporting exact per-field paths.
    /// Pass <paramref name="enforceStackBounds"/> = true for authoring/creation grant validation (<c>1 .. max_stack</c>).
    /// </summary>
    public static ItemCopy ReadEntry(
        Definition item,
        JsonElement entry,
        string at,
        Action<string, string> error,
        bool enforceStackBounds = false,
        string? customUnknownName = null)
    {
        List<(string Key, JsonElement Element, string Path)> entries = [];
        if (entry.TryGetProperty("state", out JsonElement state) && state.ValueKind != JsonValueKind.Null)
        {
            if (state.ValueKind != JsonValueKind.Object)
            {
                error($"{at}.state", "\"state\" must be an object mapping the item's state keys to values.");
            }
            else
            {
                foreach (JsonProperty property in state.EnumerateObject())
                {
                    entries.Add((property.Name, property.Value, $"{at}.state.{property.Name}"));
                }
            }
        }

        foreach (string shorthand in new[] { Level, Charges, Count, Identified, Cursed })
        {
            if (entry.TryGetProperty(shorthand, out JsonElement shortEl) && shortEl.ValueKind != JsonValueKind.Null)
            {
                entries.Add((shorthand, shortEl, $"{at}.{shorthand}"));
            }
        }

        return entries.Count == 0
            ? new ItemCopy(item, customUnknownName: customUnknownName)
            : ReadWithPaths(item, entries, error, enforceStackBounds, customUnknownName);
    }

    /// <summary>Validates <paramref name="entries"/> (each carrying its own diagnostic JSON path) and returns the resulting <see cref="ItemCopy"/>.</summary>
    public static ItemCopy ReadWithPaths(
        Definition item,
        IEnumerable<(string Key, JsonElement Element, string Path)> entries,
        Action<string, string> error,
        bool enforceStackBounds = false,
        string? customUnknownName = null)
    {
        IReadOnlyDictionary<string, Value> declaredStart = StartOf(item);
        bool allowIdentified = !string.IsNullOrWhiteSpace(customUnknownName);
        Dictionary<string, Value> state = new(StringComparer.Ordinal);
        foreach ((string key, JsonElement element, string fieldPath) in entries)
        {
            Value startValue;
            if (declaredStart.TryGetValue(key, out Value foundStart))
            {
                startValue = foundStart;
            }
            else if (allowIdentified && key == Identified)
            {
                startValue = Value.Of(true);
            }
            else
            {
                List<string> keys = [.. declaredStart.Keys];
                if (allowIdentified && !keys.Contains(Identified, StringComparer.Ordinal))
                {
                    keys.Add(Identified);
                }

                string carried = keys.Count == 0 ? $"{item.QualifiedId} carries no state." : $"{item.QualifiedId} carries: {string.Join(", ", keys)}.";
                error(fieldPath, $"'{key}' is not state this item carries. {carried} An item carries identified with unknown_name, cursed with cursed, charges with charges, count with stackable/max_stack, level with level, and any declared item_state in its \"state\".");
                continue;
            }

            if (ReadValue(element, startValue.Type) is not Value value)
            {
                error(fieldPath, $"'{key}' is a {ExprTypes.Name(startValue.Type)}; give a JSON {ExprTypes.Name(startValue.Type)}.");
                continue;
            }

            if (enforceStackBounds && key == Count)
            {
                if (decimal.Truncate(value.Number) != value.Number || value.Number < 1m)
                {
                    error(fieldPath, $"Stackable item '{item.QualifiedId}' count must be a whole number >= 1, got {value.Number}.");
                    continue;
                }

                if (ItemProperties.MaxStack(item) is int maxStack && value.Number > maxStack)
                {
                    error(fieldPath, $"Stackable item '{item.QualifiedId}' count {value.Number} exceeds its max_stack of {maxStack}.");
                    continue;
                }
            }

            state[key] = value;
        }

        return new ItemCopy(item, state, customUnknownName: customUnknownName);
    }

    /// <summary>Writes a value as its JSON scalar.</summary>
    public static void WriteValue(Utf8JsonWriter writer, string key, Value value)
    {
        switch (value.Type)
        {
            case ExprType.Number:
                writer.WriteNumber(key, value.Number);
                break;
            case ExprType.Boolean:
                writer.WriteBoolean(key, value.Boolean);
                break;
            default:
                writer.WriteString(key, value.Text);
                break;
        }
    }

    /// <summary>Reads any JSON scalar (<c>number | boolean | string</c>) into a <see cref="Value"/>, or null otherwise.</summary>
    public static Value? ReadScalar(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Number when element.TryGetDecimal(out decimal number) => Value.Of(number),
        JsonValueKind.True => Value.Of(true),
        JsonValueKind.False => Value.Of(false),
        JsonValueKind.String => Value.Of(element.GetString()!),
        _ => null,
    };

    /// <summary>Reads a JSON scalar of <paramref name="type"/>, or null when it is another kind of JSON value.</summary>
    public static Value? ReadValue(JsonElement element, ExprType type)
    {
        return type switch
        {
            ExprType.Number when element.ValueKind == JsonValueKind.Number => Value.Of(element.GetDecimal()),
            ExprType.Boolean when element.ValueKind is JsonValueKind.True or JsonValueKind.False => Value.Of(element.GetBoolean()),
            ExprType.Text when element.ValueKind == JsonValueKind.String => Value.Of(element.GetString()!),
            _ => null,
        };
    }
}

/// <summary>Reads authored item properties for identification, curses, charges, decay and in-combat use.</summary>
public static class ItemProperties
{
    private static readonly ConditionalWeakTable<Definition, Expr> DisplayNameExprCache = new();

    /// <summary>
    /// Formats an identified <see cref="ItemCopy"/>'s display name by evaluating its optional
    /// <c>display_name</c> expression against <paramref name="copy"/> (falling back to <c>Item.Name</c>).
    /// </summary>
    public static string FormatDisplayName(ItemCopy copy)
    {
        if (!copy.Item.Json.TryGetProperty("display_name", out JsonElement exprEl)
            || exprEl.ValueKind != JsonValueKind.String)
        {
            return copy.Item.Name;
        }

        string text = exprEl.GetString()!;
        if (string.IsNullOrWhiteSpace(text))
        {
            return copy.Item.Name;
        }

        try
        {
            Expr ast = DisplayNameExprCache.GetValue(copy.Item, def => Parser.Parse(def.Json.GetProperty("display_name").GetString()!));
            Value evaluated = EvalItemExpr(ast, copy);
            string formatted = evaluated.Type == ExprType.Text ? evaluated.Text.Trim() : evaluated.ToString();
            return string.IsNullOrWhiteSpace(formatted) ? copy.Item.Name : formatted;
        }
        catch (ExpressionException)
        {
            return copy.Item.Name;
        }
    }

    private static Value EvalItemExpr(Expr expr, ItemCopy copy) => expr switch
    {
        NumberLiteral n => Value.Of(n.Value),
        BooleanLiteral b => Value.Of(b.Value),
        TextLiteral t => Value.Of(t.Value),
        ConditionalExpr c => EvalItemExpr(c.Condition, copy).Boolean
            ? EvalItemExpr(c.Then, copy)
            : EvalItemExpr(c.Else, copy),
        UnaryExpr u => u.Operator switch
        {
            "not" => Value.Of(!EvalItemExpr(u.Operand, copy).Boolean),
            "-" => Value.Of(-EvalItemExpr(u.Operand, copy).Number),
            _ => throw new ExpressionException($"Unsupported unary operator '{u.Operator}' in display_name.", u.Column),
        },
        BinaryExpr b => EvalItemBinary(b, copy),
        PathExpr p => EvalItemPath(p, copy),
        CallExpr call => EvalItemCall(call, copy),
        _ => throw new ExpressionException("Unsupported expression in item.display_name.", expr.Column),
    };

    private static Value EvalItemBinary(BinaryExpr b, ItemCopy copy)
    {
        if (b.Operator == "and")
        {
            return Value.Of(EvalItemExpr(b.Left, copy).Boolean && EvalItemExpr(b.Right, copy).Boolean);
        }

        if (b.Operator == "or")
        {
            return Value.Of(EvalItemExpr(b.Left, copy).Boolean || EvalItemExpr(b.Right, copy).Boolean);
        }

        Value left = EvalItemExpr(b.Left, copy);
        Value right = EvalItemExpr(b.Right, copy);
        return b.Operator switch
        {
            "+" when left.Type == ExprType.Text && right.Type == ExprType.Text => Value.Of(left.Text + right.Text),
            "+" => Value.Of(left.Number + right.Number),
            "-" => Value.Of(left.Number - right.Number),
            "*" => Value.Of(left.Number * right.Number),
            "/" => Value.Of(right.Number == 0 ? 0m : left.Number / right.Number),
            "==" => Value.Of(left == right),
            "!=" => Value.Of(left != right),
            "<" => Value.Of(left.Number < right.Number),
            "<=" => Value.Of(left.Number <= right.Number),
            ">" => Value.Of(left.Number > right.Number),
            ">=" => Value.Of(left.Number >= right.Number),
            _ => throw new ExpressionException($"Unsupported binary operator '{b.Operator}' in display_name.", b.Column),
        };
    }

    private static Value EvalItemPath(PathExpr path, ItemCopy copy)
    {
        if (path.Root != "item")
        {
            throw new ExpressionException($"item.display_name only reads item.*, not {path.Root}.*", path.Column);
        }

        if (path.Key is string stateKey && path.Name == "state")
        {
            if (copy.State.TryGetValue(stateKey, out Value held))
            {
                return held;
            }

            return stateKey switch
            {
                ItemStates.Identified => Value.Of(true),
                ItemStates.Cursed => Value.Of(false),
                _ => Value.Of(0m),
            };
        }

        if (path.Key is string tag && path.Name == "tag")
        {
            bool hasTag = copy.Item.Json.TryGetProperty("tags", out JsonElement tagsEl)
                && tagsEl.ValueKind == JsonValueKind.Array
                && tagsEl.EnumerateArray().Any(e => e.ValueKind == JsonValueKind.String && string.Equals(e.GetString(), tag, StringComparison.Ordinal));
            return Value.Of(hasTag);
        }

        if (path.Key is string propKey && path.Name is "prop" or "prop_text" or "prop_flag")
        {
            return path.Name switch
            {
                "prop" => copy.Props.TryGetValue(propKey, out Value pv) && pv.Type == ExprType.Number ? pv : Value.Of(0m),
                "prop_text" => copy.Props.TryGetValue(propKey, out Value pv) && pv.Type == ExprType.Text ? pv : Value.Of(""),
                _ => copy.Props.TryGetValue(propKey, out Value pv) && pv.Type == ExprType.Boolean ? pv : Value.Of(false),
            };
        }

        return path.Name switch
        {
            "id" => Value.Of(copy.Item.Id),
            "name" => Value.Of(copy.EffectiveName),
            "unknown_name" => Value.Of(copy.EffectiveUnknownName ?? ""),
            "display_name" => Value.Of(copy.EffectiveName),
            "kind" => Value.Of(copy.Item.Json.GetProperty("kind").GetString()!),
            "owner" => Value.Of(copy.Owner ?? "none"),
            "weight" => Value.Of(copy.UnitWeight),
            "cost" => Value.Of(copy.UnitCost),
            "count" => Value.Of(copy.Count),
            "level" => Value.Of(copy.Level ?? 0),
            _ => Value.Of(""),
        };
    }

    private static Value EvalItemCall(CallExpr call, ItemCopy copy) => call.Function switch
    {
        "min" => Value.Of(call.Arguments.Select(a => EvalItemExpr(a, copy).Number).Min()),
        "max" => Value.Of(call.Arguments.Select(a => EvalItemExpr(a, copy).Number).Max()),
        "floor" => Value.Of(decimal.Floor(EvalItemExpr(call.Arguments[0], copy).Number)),
        "ceil" => Value.Of(decimal.Ceiling(EvalItemExpr(call.Arguments[0], copy).Number)),
        "round" => Value.Of(Math.Round(EvalItemExpr(call.Arguments[0], copy).Number, MidpointRounding.AwayFromZero)),
        "abs" => Value.Of(Math.Abs(EvalItemExpr(call.Arguments[0], copy).Number)),
        _ => throw new ExpressionException($"Unsupported function '{call.Function}' in display_name.", call.Column),
    };

    public static decimal UnitCost(Definition item) =>
        item.Json.TryGetProperty("cost", out JsonElement cost) && cost.ValueKind == JsonValueKind.Number && cost.TryGetDecimal(out decimal parsed)
            ? parsed
            : 0m;

    public static bool HasUnknownName(Definition item) =>
        item.Json.TryGetProperty("unknown_name", out JsonElement value)
        && value.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(value.GetString());

    public static string? UnknownName(Definition item) =>
        item.Json.TryGetProperty("unknown_name", out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    public static bool IsCursed(Definition item) =>
        item.Json.TryGetProperty("cursed", out JsonElement value) && value.ValueKind == JsonValueKind.True;

    public static int? InitialCharges(Definition item) =>
        item.Json.TryGetProperty("charges", out JsonElement value) && value.ValueKind == JsonValueKind.Number
            ? value.GetInt32()
            : null;

    public static bool IsStackable(Definition item) =>
        (item.Json.TryGetProperty("stackable", out JsonElement st) && st.ValueKind == JsonValueKind.True)
        || (item.Json.TryGetProperty("max_stack", out JsonElement ms) && ms.ValueKind == JsonValueKind.Number && ms.GetInt32() > 1)
        || (item.Json.TryGetProperty("initial_count", out JsonElement ic) && ic.ValueKind == JsonValueKind.Number && ic.GetInt32() > 1);

    public static int? MaxStack(Definition item) =>
        item.Json.TryGetProperty("max_stack", out JsonElement ms) && ms.ValueKind == JsonValueKind.Number && ms.GetInt32() >= 1
            ? ms.GetInt32()
            : null;

    public static int InitialCount(Definition item) =>
        item.Json.TryGetProperty("initial_count", out JsonElement ic) && ic.ValueKind == JsonValueKind.Number && ic.GetInt32() >= 1
            ? ic.GetInt32()
            : 1;

    public static int? InitialLevel(Definition item) =>
        item.Json.TryGetProperty("level", out JsonElement lvl) && lvl.ValueKind == JsonValueKind.Number
            ? lvl.GetInt32()
            : null;

    public static bool IsRechargeable(Definition item) =>
        item.Json.TryGetProperty("rechargeable", out JsonElement r) && r.ValueKind == JsonValueKind.True;

    public static int? MaxCharges(Definition item) =>
        item.Json.TryGetProperty("max_charges", out JsonElement mc) && mc.ValueKind == JsonValueKind.Number && mc.GetInt32() >= 1
            ? mc.GetInt32()
            : InitialCharges(item);

    /// <summary>True when two stackable copies are compatible to merge into one stack.</summary>
    public static bool CanMerge(ItemCopy target, ItemCopy source)
    {
        if (target.Item != source.Item
            || !target.Carries(ItemStates.Count)
            || !source.Carries(ItemStates.Count)
            || target.Contents.Count > 0
            || source.Contents.Count > 0
            || !string.Equals(target.Owner, source.Owner, StringComparison.Ordinal)
            || !string.Equals(target.CustomName, source.CustomName, StringComparison.Ordinal)
            || !string.Equals(target.CustomUnknownName, source.CustomUnknownName, StringComparison.Ordinal)
            || target.CustomCost != source.CustomCost
            || target.CustomWeight != source.CustomWeight
            || target.Props.Count != source.Props.Count
            || !target.Props.All(entry => source.Props.TryGetValue(entry.Key, out Value ov) && ov == entry.Value)
            || target.Conditions.Count != source.Conditions.Count
            || (target.InscribedSpells is null) != (source.InscribedSpells is null))
        {
            return false;
        }

        if (target.InscribedSpells is not null)
        {
            if (target.InscribedSpells.Count != source.InscribedSpells!.Count)
            {
                return false;
            }

            for (int index = 0; index < target.InscribedSpells.Count; index++)
            {
                if (!string.Equals(target.InscribedSpells[index], source.InscribedSpells[index], StringComparison.Ordinal))
                {
                    return false;
                }
            }
        }

        for (int index = 0; index < target.Conditions.Count; index++)
        {
            if (!Equals(target.Conditions[index], source.Conditions[index]))
            {
                return false;
            }
        }

        foreach ((string key, Value val) in target.State)
        {
            if (key == ItemStates.Count)
            {
                continue;
            }

            if (!source.State.TryGetValue(key, out Value otherVal) || otherVal != val)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Merges <paramref name="source"/> into <paramref name="target"/> respecting <c>max_stack</c>; returns merged target and optional unmerged remainder.</summary>
    public static (ItemCopy MergedTarget, ItemCopy? Remainder) Merge(ItemCopy target, ItemCopy source)
    {
        int total = checked(target.Count + source.Count);
        int? cap = MaxStack(target.Item);
        if (cap is int max && total > max)
        {
            int overflow = total - max;
            return (target.WithCount(max), source.WithCount(overflow));
        }

        return (target.WithCount(total), null);
    }

    /// <summary>Splits <paramref name="takeCount"/> units off a stackable copy into a new copy with identical state/owner/conditions.</summary>
    public static (ItemCopy Kept, ItemCopy SplitOff) Split(ItemCopy source, int takeCount)
    {
        if (!source.Carries(ItemStates.Count))
        {
            throw new InvalidOperationException($"{source.Item.Name} is not stackable.");
        }

        if (source.Contents.Count > 0)
        {
            throw new InvalidOperationException($"{source.Item.Name} holds items and cannot be split.");
        }

        if (takeCount < 1 || takeCount >= source.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(takeCount), $"Split count must be between 1 and {source.Count - 1}.");
        }

        ItemCopy kept = source.WithCount(source.Count - takeCount);
        Dictionary<string, Value> splitState = new(source.State, StringComparer.Ordinal) { [ItemStates.Count] = Value.Of(takeCount) };
        ItemCopy splitOff = new(source.Item, splitState, source.Contents, source.Owner, source.Conditions, source.InscribedSpells, source.CustomName, source.CustomUnknownName, source.CustomCost, source.CustomWeight, source.Props);
        return (kept, splitOff);
    }

    public static decimal? DecayChance(Definition item) =>
        item.Json.TryGetProperty("decay_chance", out JsonElement value) && value.ValueKind == JsonValueKind.Number
            ? value.GetDecimal()
            : null;

    public static Definition? DecayTo(RuleSet rules, Definition item) =>
        rules.TryReference(item, "$.decay_to");

    /// <summary>Ammunition and rate-of-fire specification resolved from an action and/or weapon item.</summary>
    public sealed record AmmoSpec(
        string? Kind,
        string? Tag,
        Definition? Item,
        int PerShot,
        bool SelfConsume,
        Definition? ShotsOwner,
        string? ShotsPath,
        string? LoadedState = null,
        bool DropConsumed = false,
        Definition? DropWhenOwner = null,
        string? DropWhenPath = null,
        string DropTo = "loot")
    {
        public string Label => Tag ?? Item?.Name ?? Kind ?? LoadedState ?? (SelfConsume ? "thrown" : "ammunition");

        public bool CanDropConsumed => DropConsumed || DropWhenOwner is not null;
    }

    /// <summary>Resolves an effective <see cref="AmmoSpec"/> from <paramref name="action"/> and/or <paramref name="item"/>, or null when neither declares <c>ammo</c>.</summary>
    public static AmmoSpec? ResolveAmmoSpec(RuleSet rules, Definition? item, Definition? action)
    {
        bool hasAction = action is not null && action.Json.TryGetProperty("ammo", out JsonElement actAmmo) && actAmmo.ValueKind == JsonValueKind.Object;
        bool hasItem = item is not null && item.Json.TryGetProperty("ammo", out JsonElement itemAmmo) && itemAmmo.ValueKind == JsonValueKind.Object;
        if (!hasAction && !hasItem)
        {
            return null;
        }

        // Non-attack self-targeted actions (e.g., reload, inspect) only consume ammo when the action itself declares an ammo block.
        if (!hasAction
            && action is not null
            && action.Json.TryGetProperty("target", out JsonElement tgtEl)
            && string.Equals(tgtEl.GetString(), "self", StringComparison.Ordinal))
        {
            return null;
        }

        Definition primary = hasAction ? action! : item!;
        JsonElement primaryEl = primary.Json.GetProperty("ammo");
        Definition? fallback = null;
        JsonElement fallbackEl = default;
        if (hasAction && hasItem)
        {
            // When the action only extends rate-of-fire / consumption (e.g. shots: 2, per_shot: 2)
            // without naming its own ammo source, inherit the weapon's ammo requirement;
            // when the action declares its own ammo source (e.g. a reserve-ammo reload), keep it distinct from the weapon chamber (#13370 R13370-10).
            bool actionDeclaresSource =
                (primaryEl.TryGetProperty("tag", out JsonElement aTag) && aTag.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(aTag.GetString()))
                || (primaryEl.TryGetProperty("kind", out JsonElement aKind) && aKind.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(aKind.GetString()))
                || (primaryEl.TryGetProperty("item", out JsonElement aItem) && aItem.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(aItem.GetString()))
                || (primaryEl.TryGetProperty("loaded_state", out JsonElement aLoad) && aLoad.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(aLoad.GetString()))
                || (primaryEl.TryGetProperty("self_consume", out JsonElement aSelf) && aSelf.ValueKind == JsonValueKind.True);
            if (!actionDeclaresSource)
            {
                fallback = item;
                fallbackEl = item!.Json.GetProperty("ammo");
            }
        }

        string? ReadString(string prop)
        {
            if (primaryEl.TryGetProperty(prop, out JsonElement p) && p.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(p.GetString()))
            {
                return p.GetString()!.Trim();
            }

            if (fallback is not null && fallbackEl.TryGetProperty(prop, out JsonElement f) && f.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(f.GetString()))
            {
                return f.GetString()!.Trim();
            }

            return null;
        }

        Definition? reqItem = null;
        if (primaryEl.TryGetProperty("item", out _))
        {
            reqItem = rules.TryReference(primary, "$.ammo.item");
        }
        else if (fallback is not null && fallbackEl.TryGetProperty("item", out _))
        {
            reqItem = rules.TryReference(fallback, "$.ammo.item");
        }

        int perShot = 1;
        if (primaryEl.TryGetProperty("per_shot", out JsonElement ps) && ps.ValueKind == JsonValueKind.Number)
        {
            perShot = Math.Max(1, ps.GetInt32());
        }
        else if (fallback is not null && fallbackEl.TryGetProperty("per_shot", out JsonElement fps) && fps.ValueKind == JsonValueKind.Number)
        {
            perShot = Math.Max(1, fps.GetInt32());
        }

        bool selfConsume = false;
        if (primaryEl.TryGetProperty("self_consume", out JsonElement sc) && sc.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            selfConsume = sc.GetBoolean();
        }
        else if (fallback is not null && fallbackEl.TryGetProperty("self_consume", out JsonElement fsc) && fsc.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            selfConsume = fsc.GetBoolean();
        }

        Definition? shotsOwner = null;
        string? shotsPath = null;
        if (primaryEl.TryGetProperty("shots", out _))
        {
            shotsOwner = primary;
            shotsPath = "$.ammo.shots";
        }
        else if (fallback is not null && fallbackEl.TryGetProperty("shots", out _))
        {
            shotsOwner = fallback;
            shotsPath = "$.ammo.shots";
        }

        bool dropConsumed = false;
        if (primaryEl.TryGetProperty("drop_consumed", out JsonElement dc) && dc.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            dropConsumed = dc.GetBoolean();
        }
        else if (fallback is not null && fallbackEl.TryGetProperty("drop_consumed", out JsonElement fdc) && fdc.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            dropConsumed = fdc.GetBoolean();
        }

        Definition? dropWhenOwner = null;
        string? dropWhenPath = null;
        if (primaryEl.TryGetProperty("drop_when", out _))
        {
            dropWhenOwner = primary;
            dropWhenPath = "$.ammo.drop_when";
        }
        else if (fallback is not null && fallbackEl.TryGetProperty("drop_when", out _))
        {
            dropWhenOwner = fallback;
            dropWhenPath = "$.ammo.drop_when";
        }

        string dropTo = ReadString("drop_to") ?? "loot";

        return new AmmoSpec(
            ReadString("kind"),
            ReadString("tag"),
            reqItem,
            perShot,
            selfConsume,
            shotsOwner,
            shotsPath,
            ReadString("loaded_state"),
            dropConsumed,
            dropWhenOwner,
            dropWhenPath,
            dropTo);
    }

    /// <summary>All device spells declared on <paramref name="item"/> (supporting <c>device_spells</c>, <c>device_spell.spells</c>, and <c>device_spell.spell</c>).</summary>
    public static IReadOnlyList<Definition> DeviceSpells(RuleSet rules, Definition item)
    {
        List<Definition> spells = [];
        if (item.Json.TryGetProperty("device_spells", out JsonElement topList) && topList.ValueKind == JsonValueKind.Array)
        {
            for (int i = 0; i < topList.GetArrayLength(); i++)
            {
                if (rules.TryReference(item, $"$.device_spells[{i}]") is Definition s)
                {
                    spells.Add(s);
                }
            }
        }

        if (item.Json.TryGetProperty("device_spell", out JsonElement dev) && dev.ValueKind == JsonValueKind.Object)
        {
            if (dev.TryGetProperty("spells", out JsonElement devList) && devList.ValueKind == JsonValueKind.Array)
            {
                for (int i = 0; i < devList.GetArrayLength(); i++)
                {
                    if (rules.TryReference(item, $"$.device_spell.spells[{i}]") is Definition s)
                    {
                        spells.Add(s);
                    }
                }
            }

            if (rules.TryReference(item, "$.device_spell.spell") is Definition single)
            {
                spells.Add(single);
            }
        }

        return spells;
    }

    /// <summary>True when <paramref name="item"/> declares one or more device spells (<c>device_spell</c> or <c>device_spells</c>).</summary>
    public static bool HasDeviceSpells(Definition item) =>
        (item.Json.TryGetProperty("device_spells", out JsonElement topList) && topList.ValueKind == JsonValueKind.Array && topList.GetArrayLength() > 0)
        || (item.Json.TryGetProperty("device_spell", out JsonElement dev) && dev.ValueKind == JsonValueKind.Object
            && (dev.TryGetProperty("spell", out _)
                || (dev.TryGetProperty("spells", out JsonElement devList) && devList.ValueKind == JsonValueKind.Array && devList.GetArrayLength() > 0)));

    /// <summary>True when casting a spell from <paramref name="item"/> erases only that spell from the copy instead of consuming shared charges.</summary>
    public static bool ConsumesDeviceSpell(Definition item)
    {
        if (item.Json.TryGetProperty("consume_spell", out JsonElement topCs) && topCs.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return topCs.GetBoolean();
        }

        if (item.Json.TryGetProperty("device_spell", out JsonElement dev) && dev.ValueKind == JsonValueKind.Object
            && dev.TryGetProperty("consume_spell", out JsonElement devCs) && devCs.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return devCs.GetBoolean();
        }

        // Default: multi-spell scrolls without charges erase one spell per cast; charged staves share charges.
        bool isMulti = (item.Json.TryGetProperty("device_spells", out JsonElement tl) && tl.ValueKind == JsonValueKind.Array && tl.GetArrayLength() > 0)
            || (item.Json.TryGetProperty("device_spell", out JsonElement d) && d.ValueKind == JsonValueKind.Object
                && d.TryGetProperty("spells", out JsonElement dl) && dl.ValueKind == JsonValueKind.Array && dl.GetArrayLength() > 0);
        return isMulti && !item.Json.TryGetProperty("charges", out _);
    }

    /// <summary>Spell cast by an item's <c>device_spell</c> declaration, or null.</summary>
    public static Definition? DeviceSpell(RuleSet rules, Definition item) =>
        rules.TryReference(item, "$.device_spell.spell") ?? DeviceSpells(rules, item).FirstOrDefault();

    /// <summary>Number of item charges consumed per device spell cast (defaults to 1).</summary>
    public static int DeviceSpellChargesPerCast(Definition item) =>
        item.Json.TryGetProperty("device_spell", out JsonElement dev)
        && dev.TryGetProperty("charges_per_cast", out JsonElement cpc)
        && cpc.ValueKind == JsonValueKind.Number
        && cpc.GetInt32() >= 0
            ? cpc.GetInt32()
            : 1;

    /// <summary>Whether <paramref name="item"/>'s <c>device_spell</c> skips spell knowledge checks (default true).</summary>
    public static bool DeviceSpellIgnoresKnown(Definition item) =>
        !item.Json.TryGetProperty("device_spell", out JsonElement dev)
        || !dev.TryGetProperty("ignore_known", out JsonElement ikEl)
        || ikEl.ValueKind != JsonValueKind.False;

    /// <summary>Whether <paramref name="item"/>'s <c>device_spell</c> skips caster track/pool/reagent costs (default true).</summary>
    public static bool DeviceSpellIgnoresCosts(Definition item) =>
        !item.Json.TryGetProperty("device_spell", out JsonElement dev)
        || !dev.TryGetProperty("ignore_costs", out JsonElement icEl)
        || icEl.ValueKind != JsonValueKind.False;

    /// <summary>
    /// Evaluates <c>device_spell</c> power bounds (<c>min_power</c>, <c>power</c>, <c>max_power</c>)
    /// consistently across field, direct combat, automatic combat, and two-step target selection,
    /// supporting integer literals, decimals, and <c>self</c>/<c>item</c> expressions.
    /// </summary>
    public static Domains.SpellPowerBounds ResolveDevicePowerBounds(
        RuleSet rules,
        Creature caster,
        ItemCopy copy,
        DiceRoller? dice = null)
    {
        Definition item = copy.Item;
        if (!item.Json.TryGetProperty("device_spell", out JsonElement devEl) || devEl.ValueKind != JsonValueKind.Object)
        {
            return new Domains.SpellPowerBounds(1, 1, 1, false);
        }

        Evaluator evaluator = new(rules, dice);
        Scope scope = new(caster, null, Item: copy);

        int minPower = 1;
        if (devEl.TryGetProperty("min_power", out JsonElement minEl) && minEl.ValueKind == JsonValueKind.Number)
        {
            minPower = Math.Max(1, (int)decimal.Floor(minEl.GetDecimal()));
        }

        int defaultPower = copy.Level is int lvl && lvl >= 1 ? lvl : minPower;
        if (devEl.TryGetProperty("power", out JsonElement powEl))
        {
            if (rules.TryExpression(item, "$.device_spell.power", out CompiledExpression? powExpr))
            {
                if (dice is not null || !RuleSetBuilder.ContainsDice(powExpr!.Root))
                {
                    defaultPower = Math.Max(1, (int)decimal.Floor(evaluator.Evaluate(powExpr!, scope).Number));
                }
            }
            else if (powEl.ValueKind == JsonValueKind.Number)
            {
                defaultPower = Math.Max(1, (int)decimal.Floor(powEl.GetDecimal()));
            }
        }

        int maxPower = Math.Max(defaultPower, minPower);
        if (devEl.TryGetProperty("max_power", out JsonElement maxEl))
        {
            if (rules.TryExpression(item, "$.device_spell.max_power", out CompiledExpression? maxExpr))
            {
                if (dice is not null || !RuleSetBuilder.ContainsDice(maxExpr!.Root))
                {
                    maxPower = Math.Max(minPower, (int)decimal.Floor(evaluator.Evaluate(maxExpr!, scope).Number));
                }
            }
            else if (maxEl.ValueKind == JsonValueKind.Number)
            {
                maxPower = Math.Max(minPower, (int)decimal.Floor(maxEl.GetDecimal()));
            }
        }

        defaultPower = Math.Clamp(defaultPower, minPower, maxPower);
        return new Domains.SpellPowerBounds(minPower, maxPower, defaultPower, maxPower > minPower);
    }

    /// <summary>True when <paramref name="item"/>'s device spell configuration permits casting in <paramref name="context"/>.</summary>
    public static bool DeviceSpellAllowsContext(Definition item, string context)
    {
        if (!HasDeviceSpells(item))
        {
            return false;
        }

        if (!item.Json.TryGetProperty("device_spell", out JsonElement dev) || dev.ValueKind != JsonValueKind.Object)
        {
            return true;
        }

        if (!dev.TryGetProperty("contexts", out JsonElement contexts) || contexts.ValueKind != JsonValueKind.Array || contexts.GetArrayLength() == 0)
        {
            return true;
        }

        foreach (JsonElement entry in contexts.EnumerateArray())
        {
            if (entry.ValueKind == JsonValueKind.String
                && string.Equals(entry.GetString(), context, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static bool HasCombatUse(Definition item) =>
        (item.Json.TryGetProperty("combat_use", out JsonElement value) && value.ValueKind == JsonValueKind.Object)
        || DeviceSpellAllowsContext(item, "combat");

    /// <summary>
    /// Applies one use to <paramref name="copy"/>: decrements charges if tracked,
    /// checks <c>decay_chance</c>, and returns the resulting copy (same item with
    /// updated charges, <c>decay_to</c> replacement, or <c>null</c> when consumed).
    /// </summary>
    public static (ItemCopy? Remaining, Definition? DecayedTo) ConsumeOneUse(
        RuleSet rules,
        ItemCopy copy,
        DiceRoller dice,
        int chargesToSpend = 1)
    {
        int? charges = copy.Charges;
        bool depleted = false;
        if (charges is int current)
        {
            int spend = Math.Max(0, chargesToSpend);
            charges = Math.Max(0, current - spend);
            if (charges <= 0)
            {
                if (IsRechargeable(copy.Item) && DecayChance(copy.Item) is null && DecayTo(rules, copy.Item) is null)
                {
                    return (copy.WithCharges(0), null);
                }

                depleted = true;
            }
        }

        if (charges is null && copy.Carries(ItemStates.Count) && DecayChance(copy.Item) is null)
        {
            int spend = Math.Max(1, chargesToSpend);
            if (copy.Count > spend)
            {
                return (copy.WithCount(copy.Count - spend), null);
            }

            depleted = true;
        }

        decimal? decayChance = DecayChance(copy.Item);
        if (!depleted)
        {
            if (decayChance is decimal chance)
            {
                depleted = dice.Chance(chance);
            }
            else if (charges is null)
            {
                // Plain single-use item with neither charges nor decay_chance.
                depleted = true;
            }
        }

        if (!depleted)
        {
            return (charges is int left ? copy.WithCharges(left) : copy, null);
        }

        if (DecayTo(rules, copy.Item) is Definition replacement)
        {
            return (ItemCopy.Default(replacement), replacement);
        }

        return (null, null);
    }
}

/// <summary>
/// A character's equipped items, storing one <see cref="ItemCopy"/> per worn item
/// while presenting <see cref="IList{Definition}"/> / <see cref="IReadOnlyList{Definition}"/>
/// for callers that inspect only item definitions.
/// </summary>
public sealed class ItemList : IList<Definition>, IReadOnlyList<Definition>
{
    private readonly List<ItemCopy> _copies = [];

    // Copies something holds on to while they stay in this list (a running action's
    // item), and those of them that have left it since; neither is saved.
    private HashSet<object>? _watched;
    private HashSet<object>? _left;

    /// <summary>Told of a copy that is about to be taken off or changed, and what takes its place, if anything.</summary>
    internal Action<ItemCopy, ItemCopy?>? Losing { get; set; }

    public IReadOnlyList<ItemCopy> Copies => _copies;

    public int Count => _copies.Count;

    public bool IsReadOnly => false;

    public Definition this[int index]
    {
        get => _copies[index].Item;
        set
        {
            Leaving(_copies[index]);
            Losing?.Invoke(_copies[index], null);
            _copies[index] = ItemCopy.Default(value);
        }
    }

    public ItemCopy CopyAt(int index) => _copies[index];

    public void SetCopy(int index, ItemCopy copy)
    {
        if (!ReferenceEquals(_copies[index].Identity, copy.Identity))
        {
            Leaving(_copies[index]);
        }

        Losing?.Invoke(_copies[index], copy);
        _copies[index] = copy;
    }

    /// <summary>
    /// Makes the list hold <paramref name="copies"/>, in that order: copies it held and
    /// still holds stay (they haven't left), the others leave.
    /// </summary>
    public void Replace(IEnumerable<ItemCopy> copies)
    {
        List<ItemCopy> kept = copies.ToList();
        HashSet<object> staying = kept.Select(copy => copy.Identity).ToHashSet(ReferenceEqualityComparer.Instance);
        foreach (ItemCopy copy in _copies.Where(copy => !staying.Contains(copy.Identity)))
        {
            Leaving(copy);
        }

        if (Losing is not null)
        {
            foreach (ItemCopy copy in _copies)
            {
                Losing(copy, kept.FirstOrDefault(other => ReferenceEquals(other.Identity, copy.Identity)));
            }
        }

        _copies.Clear();
        _copies.AddRange(kept);
    }

    /// <summary>Starts watching the copy with <paramref name="identity"/>: from now, <see cref="Left"/> says whether it has left the list.</summary>
    internal void Watch(object identity)
    {
        (_watched ??= new HashSet<object>(ReferenceEqualityComparer.Instance)).Add(identity);
        _left?.Remove(identity);
    }

    /// <summary>Whether the watched copy with <paramref name="identity"/> has left the list since it was watched, even if it is back.</summary>
    internal bool Left(object identity) => _left?.Contains(identity) == true;

    private void Leaving(ItemCopy copy)
    {
        if (_watched?.Contains(copy.Identity) == true)
        {
            (_left ??= new HashSet<object>(ReferenceEqualityComparer.Instance)).Add(copy.Identity);
        }
    }

    public void Add(Definition item) => _copies.Add(ItemCopy.Default(item));

    public void Add(ItemCopy copy) => _copies.Add(copy);

    public void AddRange(IEnumerable<Definition> items)
    {
        foreach (Definition item in items)
        {
            Add(item);
        }
    }

    public void AddCopies(IEnumerable<ItemCopy> copies) => _copies.AddRange(copies);

    public void Clear() => Replace([]);

    public bool Contains(Definition item) => IndexOf(item) >= 0;

    public void CopyTo(Definition[] array, int arrayIndex)
    {
        for (int index = 0; index < _copies.Count; index++)
        {
            array[arrayIndex + index] = _copies[index].Item;
        }
    }

    public int IndexOf(Definition item)
    {
        for (int index = 0; index < _copies.Count; index++)
        {
            if (_copies[index].Item == item)
            {
                return index;
            }
        }

        return -1;
    }

    public void Insert(int index, Definition item) => _copies.Insert(index, ItemCopy.Default(item));

    public void Insert(int index, ItemCopy copy) => _copies.Insert(index, copy);

    public bool Remove(Definition item)
    {
        int index = IndexOf(item);
        if (index < 0)
        {
            return false;
        }

        RemoveAt(index);
        return true;
    }

    public void RemoveAt(int index)
    {
        Leaving(_copies[index]);
        Losing?.Invoke(_copies[index], null);
        _copies.RemoveAt(index);
    }

    public IEnumerator<Definition> GetEnumerator() => _copies.Select(copy => copy.Item).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
